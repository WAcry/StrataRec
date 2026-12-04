using System.Buffers;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using StrataRec.Core.Bindings;
using StrataRec.Core.Services;

namespace StrataRec.Elasticsearch;

/// <summary>
/// <c>elasticsearch@1</c>: a recall source that is a search template of an Elasticsearch or OpenSearch index. A call
/// renders the template on the cluster with the call's query values and <c>size</c>, the most items the call takes,
/// and adds the hits in the order the cluster ranks them, with their <c>_score</c>.
/// </summary>
/// <remarks>
/// <para>A query value is a template parameter of the same name: a scalar is a JSON value, a list an array, a text a
/// string, and a missing value <c>null</c> (false in a Mustache section). A non-finite float fails the call: JSON has
/// none.</para>
/// <para>A hit's id is its <c>_id</c>, a string, or a field of its <c>_source</c>: a number for a pipeline keyed by
/// int64, a string for one keyed by string. A hit without a score (a sort without <c>track_scores</c>) is added with
/// NaN, no score. An answer with an error, failed shards or skipped clusters fails the call: its hits are what the
/// others had.</para>
/// </remarks>
public sealed class ElasticsearchSearchClient : IServiceClient, ILoadable, IDisposable
{
    private static readonly MediaTypeHeaderValue Json = new("application/json");
    private static readonly MediaTypeWithQualityHeaderValue AcceptJson = new("application/json");

    private readonly HttpClient _http;
    private readonly Uri _search;
    private readonly string _templateMember;
    private readonly byte[] _template;
    private readonly byte[] _idField;
    private readonly BindingHeaders _headers;
    private (string Name, string Value)[] _resolved = [];

    /// <param name="template">The member of the request that names the template, <c>source</c> or <c>id</c>, and its JSON value.</param>
    internal ElasticsearchSearchClient(
        Uri endpoint, string index, (string Member, byte[] Value) template, string idField, BindingHeaders headers, HttpMessageHandler? transport = null)
    {
        Endpoint = endpoint;
        Index = index;
        (_templateMember, _template) = template;
        _idField = idField == "_id" ? [] : Encoding.UTF8.GetBytes(idField);
        _headers = headers;
        var filter = "timed_out,_shards.failed,_shards.failures.reason,_clusters.total,_clusters.skipped,_clusters.partial,_clusters.failed,"
            + "error.type,error.reason,error.root_cause.type,error.root_cause.reason,hits.hits._id,hits.hits._score"
            + (idField == "_id" ? string.Empty : ",hits.hits._source." + idField);

        // Absolute, from the endpoint's own scheme, host and port: a path is never read as another host.
        _search = new Uri(endpoint.GetLeftPart(UriPartial.Authority) + endpoint.AbsolutePath.TrimEnd('/') + "/" + Uri.EscapeDataString(index)
            + "/_search/template?filter_path=" + Uri.EscapeDataString(filter));
        _http = new HttpClient(transport ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false }, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>The cluster's URL.</summary>
    public Uri Endpoint { get; }

    /// <summary>The index, alias or pattern searched.</summary>
    public string Index { get; }

    /// <summary>Resolves the secrets the headers name.</summary>
    public async ValueTask LoadAsync(CancellationToken cancellationToken) =>
        Volatile.Write(ref _resolved, await _headers.ResolveAsync(cancellationToken).ConfigureAwait(false));

    public async ValueTask<ServiceStatus> CallAsync(ServiceCall call, IServiceResponse response, CancellationToken cancellationToken)
    {
        if (call.Limit <= 0 || !call.Outputs.IsEmpty)
        {
            return ServiceStatus.Failed($"elasticsearch@1 searches index '{Index}' for items: call it from a recall, whose quota is the search's size.");
        }

        var body = new ArrayBufferWriter<byte>(256);
        if (Body(call, body) is { } error)
        {
            return ServiceStatus.Failed(error);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _search) { Content = new ReadOnlyMemoryContent(body.WrittenMemory) };
        request.Content.Headers.ContentType = Json;
        request.Headers.Accept.Add(AcceptJson);
        foreach (var (name, value) in Volatile.Read(ref _resolved))
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        byte[] answer;
        int length;
        int status;
        try
        {
            using var reply = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            status = (int)reply.StatusCode;
            (answer, length) = await ReadAsync(reply.Content, call.Limit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return ServiceStatus.Failed($"Index '{Index}' at {Endpoint}: {ex.Message}");
        }

        try
        {
            return ElasticsearchHits.Read(answer.AsSpan(0, length), status, _idField, response) is { } failure
                ? ServiceStatus.Failed($"Index '{Index}' at {Endpoint}: {failure}")
                : ServiceStatus.Ok;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(answer);
        }
    }

    public void Dispose() => _http.Dispose();

    /// <summary>The template request: the template, and the call's query values and size as its parameters.</summary>
    private string? Body(ServiceCall call, ArrayBufferWriter<byte> body)
    {
        using var json = new Utf8JsonWriter(body);
        json.WriteStartObject();
        json.WritePropertyName(_templateMember);
        json.WriteRawValue(_template, skipInputValidation: true);
        json.WriteStartObject("params");
        foreach (var input in call.Inputs.Span)
        {
            if (input.Name == "size")
            {
                return "A query value is named 'size', the parameter that is the call's size: rename the value.";
            }

            json.WritePropertyName(input.Name);
            if (ElasticsearchParams.Write(json, input) is { } error)
            {
                return error;
            }
        }

        json.WriteNumber("size", call.Limit);
        json.WriteEndObject();
        json.WriteEndObject();
        return null;
    }

    /// <summary>The whole answer, in a pooled array the caller returns.</summary>
    /// <exception cref="IOException">It is longer than an answer of <paramref name="limit"/> hits is read to.</exception>
    private static async Task<(byte[] Bytes, int Length)> ReadAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        var bound = (int)Math.Min(Array.MaxLength - 1, (64L << 10) + ((long)limit << 12)); // 4 KiB a hit's id and score
        var known = content.Headers.ContentLength;
        if (known > bound)
        {
            throw TooLong(bound, limit);
        }

        var bytes = ArrayPool<byte>.Shared.Rent(known is > 0 ? (int)known : 4096);
        var length = 0;
        try
        {
            await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            while (length != known)
            {
                if (length == bytes.Length)
                {
                    var grown = ArrayPool<byte>.Shared.Rent((int)Math.Min((long)length * 2, bound + 1));
                    bytes.AsSpan(0, length).CopyTo(grown);
                    ArrayPool<byte>.Shared.Return(bytes);
                    bytes = grown;
                }

                var read = await stream.ReadAsync(bytes.AsMemory(length, Math.Min(bytes.Length, bound + 1) - length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                length += read;
                if (length > bound)
                {
                    throw TooLong(bound, limit);
                }
            }

            return (bytes, length);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(bytes);
            throw;
        }
    }

    private static IOException TooLong(int bound, int limit) =>
        new(string.Create(CultureInfo.InvariantCulture,
            $"answered more than {bound} bytes, the most an answer of {limit} hits is read to (4 KiB a hit): use ids shorter than that."));
}

internal static class ElasticsearchParams
{
    /// <summary>Writes <paramref name="input"/> as a template parameter's value; null when it did, else why not.</summary>
    public static string? Write(Utf8JsonWriter json, NamedInput input)
    {
        if (input.IsMissing)
        {
            json.WriteNullValue();
            return null;
        }

        if (input.ElementType == TensorElementType.Text)
        {
            json.WriteStringValue(input.Text);
            return null;
        }

        var shape = input.Shape;
        var at = 0;
        return Write(json, input, shape, ref at);
    }

    private static string? Write(Utf8JsonWriter json, NamedInput input, ReadOnlySpan<int> shape, ref int at)
    {
        if (shape.IsEmpty)
        {
            return Element(json, input, at++);
        }

        json.WriteStartArray();
        for (var i = 0; i < shape[0]; i++)
        {
            if (Write(json, input, shape[1..], ref at) is { } error)
            {
                return error;
            }
        }

        json.WriteEndArray();
        return null;
    }

    private static string? Element(Utf8JsonWriter json, NamedInput input, int i)
    {
        switch (input.ElementType)
        {
            case TensorElementType.Bool:
                json.WriteBooleanValue(input.Bool.Span[i]);
                break;
            case TensorElementType.Int32:
                json.WriteNumberValue(input.Int32.Span[i]);
                break;
            case TensorElementType.Int64:
                json.WriteNumberValue(input.Int64.Span[i]);
                break;
            case TensorElementType.Float32:
                var f = input.Float32.Span[i];
                if (!float.IsFinite(f))
                {
                    return NotFinite(input, f.ToString(CultureInfo.InvariantCulture));
                }

                json.WriteNumberValue(f);
                break;
            case TensorElementType.Float64:
                var d = input.Float64.Span[i];
                if (!double.IsFinite(d))
                {
                    return NotFinite(input, d.ToString(CultureInfo.InvariantCulture));
                }

                json.WriteNumberValue(d);
                break;
            default:
                json.WriteStringValue(input.String.Span[i]);
                break;
        }

        return null;
    }

    private static string NotFinite(NamedInput input, string value) =>
        $"Query value '{input.Name}' holds {value}, which JSON cannot write: a template parameter is a finite number.";
}
