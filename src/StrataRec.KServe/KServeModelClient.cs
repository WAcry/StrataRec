using System.Text.RegularExpressions;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Inference;
using StrataRec.Artifacts.Model;
using StrataRec.Core.Bindings;
using StrataRec.Core.Services;

namespace StrataRec.KServe;

/// <summary>
/// <c>kserve_v2@1</c>: a model served over the Open Inference Protocol (KServe v2) by gRPC: Triton, KServe, MLServer and
/// other servers of the protocol. Its signature is the server's model metadata; a call sends each input as a tensor of
/// its declared type in raw form and reads the outputs the caller asks for.
/// </summary>
/// <remarks>
/// <para>The protocol's BOOL, INT32, INT64, FP32, FP64 and BYTES are the element types bool, int32, int64, float32,
/// float64 and string: a model with a tensor of another datatype (FP16, UINT8, …) fails its signature lookup, at the
/// node that calls it. Nothing is converted. A call's version is the model version it asks for. A missing input or a
/// text fails the call: the protocol has neither.</para>
/// <para>Calls add no items: a recall reads items from a client of its own.</para>
/// </remarks>
public sealed class KServeModelClient : IServiceClient, ILoadable, IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly GRPCInferenceService.GRPCInferenceServiceClient _server;
    private readonly HeaderHandler _headers;
    private readonly IReadOnlyList<(string Name, string? Value, SecretReference? Secret)> _headerSettings;

    internal KServeModelClient(Uri endpoint, string model, IReadOnlyList<(string Name, string? Value, SecretReference? Secret)> headers, HttpMessageHandler? transport = null)
    {
        Endpoint = endpoint;
        Model = model;
        _headerSettings = headers;
        _headers = new HeaderHandler(transport ?? new SocketsHttpHandler
        {
            // More connections past 100 concurrent calls; renewed every few minutes, so a server's new address or replicas are
            // reached; pinged when idle, so a connection a network dropped fails at once, not at the next call's timeout.
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
        });
        _channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
        {
            HttpHandler = _headers, MaxReceiveMessageSize = null, DisposeHttpClient = true, ThrowOperationCanceledOnCancellation = true,
        });
        _server = new GRPCInferenceService.GRPCInferenceServiceClient(_channel);
    }

    /// <summary>The server's gRPC endpoint.</summary>
    public Uri Endpoint { get; }

    /// <summary>The model's name on the server.</summary>
    public string Model { get; }

    /// <summary>Resolves the secrets the headers name.</summary>
    public async ValueTask LoadAsync(CancellationToken cancellationToken)
    {
        var headers = new (string, string)[_headerSettings.Count];
        for (var i = 0; i < headers.Length; i++)
        {
            var (name, value, secret) = _headerSettings[i];
            if (secret is not null)
            {
                value = (await secret.ResolveAsync(cancellationToken).ConfigureAwait(false)).Reveal();
                KServeModelClientFactory.CheckHeaderValue(name, value);
            }

            headers[i] = (name, value!);
        }

        _headers.Set(headers);
    }

    /// <summary>The server's metadata of the model at <paramref name="version"/> (its default when null).</summary>
    /// <exception cref="BindingException">The server has no such model or version, or a tensor of a datatype no column type is.</exception>
    /// <exception cref="IOException">The server did not answer.</exception>
    public async ValueTask<ServiceSignature> DescribeAsync(string service, string? version, CancellationToken cancellationToken)
    {
        ModelMetadataResponse metadata;
        try
        {
            metadata = await _server.ModelMetadataAsync(new ModelMetadataRequest { Name = Model, Version = version ?? string.Empty }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.NotFound or StatusCode.InvalidArgument)
        {
            throw new BindingException("/model", $"The server at {Endpoint} has no model '{Model}'{Of(version)}: {ex.Status.Detail}",
                "set 'model' to the model's name on the server (without it, the service's name), and ask for a version the server serves, or none for its default", ex);
        }
        catch (RpcException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"The server at {Endpoint} did not give the metadata of model '{Model}'{Of(version)}: {ex.StatusCode}: {ex.Status.Detail}", ex);
        }

        return new ServiceSignature(Specs(metadata.Inputs, "input"), Specs(metadata.Outputs, "output"));
    }

    public async ValueTask<ServiceStatus> CallAsync(ServiceCall call, IServiceResponse response, CancellationToken cancellationToken)
    {
        if (call.Limit > 0)
        {
            return ServiceStatus.Failed($"kserve_v2@1 serves model '{Model}', which adds no items: bind the recall to a client that returns items.");
        }

        if (BuildRequest(call, out var inputError) is not { } request)
        {
            return ServiceStatus.Failed(inputError!);
        }

        ModelInferResponse answer;
        try
        {
            answer = await _server.ModelInferAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RpcException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return ServiceStatus.Failed($"Model '{Model}'{Of(call.Version)} at {Endpoint}: {ex.StatusCode}: {ex.Status.Detail}");
        }

        // Only the answer says which version ran: a server may serve its default whatever the version asked (KServe's
        // Python server does), and the metadata's versions need not be model versions (MLServer's are its dependencies').
        if (call.Version is { } asked && !string.Equals(answer.ModelVersion, asked, StringComparison.Ordinal))
        {
            return ServiceStatus.Failed(answer.ModelVersion.Length == 0
                ? $"Model '{Model}'{Of(call.Version)} at {Endpoint} answered without naming its version, so the version it ran is not known."
                : $"Model '{Model}'{Of(call.Version)} at {Endpoint} answered from version '{answer.ModelVersion}'.");
        }

        return Read(call, answer, response) is { } error ? ServiceStatus.Failed(error) : ServiceStatus.Ok;
    }

    public void Dispose() => _channel.Dispose();

    private ModelInferRequest? BuildRequest(ServiceCall call, out string? error)
    {
        var inputs = call.Inputs.Span;
        var total = 0;
        foreach (var input in inputs)
        {
            error = input.IsMissing
                ? $"Input '{input.Name}' of model '{Model}' is missing: the protocol has no missing values, so the model needs a value in every call."
                : input.ElementType == TensorElementType.Text
                    ? $"Input '{input.Name}' of model '{Model}' is a text: kserve_v2@1 sends tensors (a string tensor is BYTES)."
                    : null;
            if (error is null && KServeTensors.RawLength(input.Values) is { } length)
            {
                total = checked(total + length);
                continue;
            }

            error ??= $"Input '{input.Name}' of model '{Model}' has an element that is not Unicode (half of a surrogate pair): BYTES are sent as UTF-8.";
            return null;
        }

        error = null;
        var request = new ModelInferRequest { ModelName = Model, ModelVersion = call.Version ?? string.Empty, Id = call.RequestId };

        // One array of the call's own: a call abandoned at its timeout may still be sending it after the inputs went back.
        var raw = GC.AllocateUninitializedArray<byte>(total);
        var at = 0;
        foreach (var input in inputs)
        {
            var tensor = new ModelInferRequest.Types.InferInputTensor { Name = input.Name, Datatype = KServeTensors.Datatype(input.ElementType) };
            foreach (var dimension in input.Shape)
            {
                tensor.Shape.Add(dimension);
            }

            var length = KServeTensors.WriteRaw(input.Values, raw.AsSpan(at));
            request.Inputs.Add(tensor);
            request.RawInputContents.Add(UnsafeByteOperations.UnsafeWrap(raw.AsMemory(at, length)));
            at += length;
        }

        foreach (var output in call.Outputs.Span)
        {
            request.Outputs.Add(new ModelInferRequest.Types.InferRequestedOutputTensor { Name = output });
        }

        return request;
    }

    private string? Read(ServiceCall call, ModelInferResponse answer, IServiceResponse response)
    {
        var hasRaw = answer.RawOutputContents.Count > 0;
        if (hasRaw && answer.RawOutputContents.Count != answer.Outputs.Count)
        {
            return $"Model '{Model}' answered {answer.Outputs.Count} output(s) with {answer.RawOutputContents.Count} raw contents: the protocol has one per output.";
        }

        foreach (var name in call.Outputs.Span)
        {
            var index = -1;
            for (var i = 0; i < answer.Outputs.Count; i++)
            {
                if (string.Equals(answer.Outputs[i].Name, name, StringComparison.Ordinal))
                {
                    index = i;
                    break;
                }
            }

            if (index < 0)
            {
                return $"Model '{Model}' answered without output '{name}'.";
            }

            var output = answer.Outputs[index];
            if (!KServeTensors.TryParse(output.Datatype, out var type))
            {
                return $"Model '{Model}' answered output '{name}' as {output.Datatype}: kserve_v2@1 reads {KServeTensors.Supported}.";
            }

            long elements = 1;
            foreach (var dimension in output.Shape)
            {
                if (dimension < 0)
                {
                    return $"Model '{Model}' answered output '{name}' with a negative dimension ({dimension}).";
                }

                elements = dimension == 0 || elements == 0 ? 0 : elements > Array.MaxLength / dimension ? Array.MaxLength + 1L : elements * dimension;
            }

            if (call.Items.Length > 0 && (output.Shape.Count == 0 || output.Shape[0] != call.Items.Length))
            {
                return $"Model '{Model}' answered output '{name}' with shape [{string.Join(",", output.Shape)}] for {call.Items.Length} items: "
                    + "the first dimension of a per-item output is the number of items.";
            }

            var raw = hasRaw ? answer.RawOutputContents[index].Span : default;
            if (KServeTensors.Read(name, type, elements, raw, hasRaw, output.Contents, response) is { } error)
            {
                return $"Model '{Model}': {error}";
            }
        }

        return null;
    }

    private List<TensorSpec> Specs(Google.Protobuf.Collections.RepeatedField<ModelMetadataResponse.Types.TensorMetadata> tensors, string kind)
    {
        var specs = new List<TensorSpec>(tensors.Count);
        foreach (var tensor in tensors)
        {
            if (!KServeTensors.TryParse(tensor.Datatype, out var type))
            {
                throw new BindingException("/model", $"Model '{Model}' at {Endpoint} has {kind} '{tensor.Name}' of datatype {tensor.Datatype}, which no column type is.",
                    $"serve the model with tensors of {KServeTensors.Supported} (a cast in the model, or its server's configuration)");
            }

            var shape = new int[tensor.Shape.Count];
            for (var d = 0; d < shape.Length; d++)
            {
                shape[d] = tensor.Shape[d] is >= -1 and <= int.MaxValue and var dimension
                    ? (int)dimension
                    : throw new BindingException("/model", $"Model '{Model}' at {Endpoint} declares {kind} '{tensor.Name}' with dimension {tensor.Shape[d]}.",
                        "a dimension is -1 (any) or a length up to 2^31 - 1");
            }

            specs.Add(new TensorSpec(tensor.Name, type, shape));
        }

        return specs;
    }

    private static string Of(string? version) => version is null ? string.Empty : $" version '{version}'";

    /// <summary>Adds the binding's headers to every request of the channel.</summary>
    private sealed class HeaderHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private (string Name, string Value)[] _headers = [];

        public void Set((string Name, string Value)[] headers) => Volatile.Write(ref _headers, headers);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            foreach (var (name, value) in Volatile.Read(ref _headers))
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary>Settings of <c>kserve_v2@1</c>.</summary>
public sealed class KServeSettings
{
    /// <summary>
    /// The server's gRPC endpoint: <c>http://host:port</c> (HTTP/2 without TLS, as Triton's 8001) or
    /// <c>https://host:port</c>.
    /// </summary>
    public required string Endpoint { get; init; }

    /// <summary>The model's name on the server; without it, the service's name in the bindings.</summary>
    public string? Model { get; init; }

    /// <summary>
    /// Headers of every request, e.g. <c>{ "authorization": "secret://triton_token" }</c>: a value written
    /// <c>secret://name</c> is the secret's whole value, resolved from the host's secret store at load (for a bearer
    /// token, <c>Bearer …</c>); <c>authorization</c> and <c>proxy-authorization</c> take only such a reference. Names are
    /// lowercase request headers; the protocol's own (<c>content-type</c>, <c>te</c>, <c>grpc-…</c>) cannot be set.
    /// </summary>
    public Dictionary<string, string>? Headers { get; init; }
}

/// <summary>Factory for <c>kserve_v2@1</c>; register it with <see cref="KServeRegistration.AddKServe"/>.</summary>
public sealed partial class KServeModelClientFactory : BindingFactory<IServiceClient, KServeSettings>
{
    public const string TypeName = "kserve_v2@1";

    private readonly HttpMessageHandler? _transport;

    public KServeModelClientFactory()
    {
    }

    internal KServeModelClientFactory(HttpMessageHandler transport) => _transport = transport;

    public override string Type => TypeName;

    protected override IServiceClient Create(KServeSettings settings, BindingContext context)
    {
        // The value is not repeated in a message: it may hold a credential.
        const string Endpoint = "write it as http://host:port (HTTP/2 without TLS, e.g. Triton's http://triton.internal:8001) or https://host:port, without a path";
        if (!Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
        {
            throw new BindingException("/endpoint", "'endpoint' is not an http:// or https:// URI.", Endpoint) { Confidential = true };
        }

        if (endpoint.UserInfo.Length > 0 || endpoint.Query.Length > 0 || endpoint.Fragment.Length > 0)
        {
            throw new BindingException("/endpoint", "'endpoint' has a user name, a query or a fragment: a credential is not written in the endpoint.",
                Endpoint + ", and send a credential as a header from the host's secret store: \"headers\": { \"authorization\": \"secret://<name>\" }")
            {
                Confidential = true,
            };
        }

        if (endpoint.AbsolutePath != "/")
        {
            throw new BindingException("/endpoint", "'endpoint' has a path.", Endpoint) { Confidential = true };
        }

        if (settings.Model is { Length: 0 })
        {
            throw new BindingException("/model", "'model' must not be empty.", "name the model as the server knows it, or leave 'model' out to use the service's name");
        }

        var headers = new List<(string, string?, SecretReference?)>();
        if (settings.Headers is { } given)
        {
            var names = new List<string>(given.Keys);
            names.Sort(StringComparer.Ordinal);
            foreach (var name in names)
            {
                var pointer = "/headers/" + BindingContext.EscapePointerToken(name);
                if (!HeaderName().IsMatch(name) || name is "content-type" or "te" || name.StartsWith("grpc-", StringComparison.Ordinal))
                {
                    throw new BindingException(pointer, $"'{name}' is not a header kserve_v2@1 can set.",
                        "name a header in lowercase letters, digits and '-', other than content-type, te and grpc-…, which the protocol sets");
                }

                if (name is "connection" or "keep-alive" or "proxy-connection" or "transfer-encoding" or "upgrade")
                {
                    throw new BindingException(pointer, $"'{name}' is a header of an HTTP/1 connection, which HTTP/2 does not carry.",
                        "drop it: gRPC runs over HTTP/2 (RFC 9113 section 8.2.2)");
                }

                using (var probe = new HttpRequestMessage())
                {
                    if (!probe.Headers.TryAddWithoutValidation(name, string.Empty))
                    {
                        throw new BindingException(pointer, $"'{name}' is not a request header: it describes a body, which the protocol writes.",
                            "set a request header (e.g. authorization, x-…), not a content-… header");
                    }
                }

                var value = given[name];
                if (value.StartsWith(SecretReference.Scheme, StringComparison.Ordinal) || name is "authorization" or "proxy-authorization")
                {
                    using var document = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(value));
                    headers.Add((name, null, context.SecretReference(document.RootElement, pointer)));
                }
                else
                {
                    CheckHeaderValue(name, value);
                    headers.Add((name, value, null));
                }
            }
        }

        return new KServeModelClient(endpoint, settings.Model ?? context.Name, headers, _transport);
    }

    /// <exception cref="BindingException">The value would end the header; the message does not repeat it.</exception>
    internal static void CheckHeaderValue(string name, string value)
    {
        if (value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
        {
            throw new BindingException("/headers/" + BindingContext.EscapePointerToken(name), $"Header '{name}' holds a line break or a NUL.", "write the value on one line");
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex HeaderName();
}

/// <summary>Registers <c>kserve_v2@1</c>.</summary>
public static class KServeRegistration
{
    /// <summary>Adds <c>kserve_v2@1</c> to the binding types a host's plans may use, for models served over the Open Inference Protocol.</summary>
    public static BindingRegistry AddKServe(this BindingRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry.Add(new KServeModelClientFactory());
    }
}
