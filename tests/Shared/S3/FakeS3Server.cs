using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Amazon.Runtime;
using Amazon.S3;

namespace StrataRec.Testing;

/// <summary>
/// An S3 endpoint over a directory, for the AWS SDK to talk to: each bucket a directory under <see cref="Root"/>, each
/// key a file. It answers GetObject, PutObject with <c>If-Match</c> and <c>If-None-Match: *</c>, and ListObjectsV2 in
/// pages of <see cref="PageSize"/>; it checks no signature.
/// </summary>
internal sealed class FakeS3Server : IDisposable
{
    private static readonly XNamespace S3 = "http://s3.amazonaws.com/doc/2006-03-01/";
    private HttpListener _listener = new();
    private readonly Lock _writes = new();
    private readonly Task _serving;

    public FakeS3Server(string root)
    {
        Root = root;
        for (var attempt = 0; ; attempt++)
        {
            var port = Random.Shared.Next(20000, 60000);
            try
            {
                _listener.Prefixes.Clear();
                _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                _listener.Start();
                Endpoint = $"http://127.0.0.1:{port}";
                break;
            }
            catch (HttpListenerException) when (attempt < 20)
            {
                _listener.Close();
                _listener = new HttpListener();
            }
        }

        _serving = Task.Run(ServeAsync);
    }

    public string Root { get; }

    public string Endpoint { get; } = string.Empty;

    public int PageSize { get; set; } = 2;

    /// <summary>The request methods and paths served, in order.</summary>
    public List<string> Requests { get; } = new();

    /// <summary>Answers every request with this status and S3 error code instead, when set.</summary>
    public (HttpStatusCode Status, string Code)? Failing { get; set; }

    /// <summary>Runs with the key of each PUT before the PUT is served: another writer that got there first.</summary>
    public Action<string>? BeforePut { get; set; }

    public IAmazonS3 Client() => new AmazonS3Client(new BasicAWSCredentials("test", "test"), new AmazonS3Config
    {
        ServiceURL = Endpoint,
        ForcePathStyle = true,
        AuthenticationRegion = "us-east-1",
        RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
        ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        MaxErrorRetry = 0,
    });

    public string PathOf(string bucket, string key) => Path.Combine(Root, bucket, key.Replace('/', Path.DirectorySeparatorChar));

    public void Dispose()
    {
        _listener.Stop();
        _listener.Close();
        try
        {
            _serving.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }
    }

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            try
            {
                Serve(context);
            }
            catch (Exception ex)
            {
                Error(context.Response, HttpStatusCode.InternalServerError, "InternalError", ex.ToString());
            }
        }
    }

    private void Serve(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var path = Uri.UnescapeDataString(request.Url!.AbsolutePath.TrimStart('/'));
        lock (Requests)
        {
            Requests.Add(request.HttpMethod + " /" + path + request.Url.Query);
        }

        if (Failing is { } failing)
        {
            Error(response, failing.Status, failing.Code, "failing on purpose");
            return;
        }

        var slash = path.IndexOf('/', StringComparison.Ordinal);
        var bucket = slash < 0 ? path : path[..slash];
        var key = slash < 0 ? string.Empty : path[(slash + 1)..];
        if (!Directory.Exists(Path.Combine(Root, bucket)))
        {
            Error(response, HttpStatusCode.NotFound, "NoSuchBucket", "The specified bucket does not exist");
            return;
        }

        switch (request.HttpMethod)
        {
            case "GET" when key.Length == 0:
                List(response, bucket, request.QueryString["prefix"] ?? string.Empty, request.QueryString["continuation-token"], request.QueryString["encoding-type"] == "url");
                return;
            case "GET":
                var file = PathOf(bucket, key);
                if (!File.Exists(file))
                {
                    Error(response, HttpStatusCode.NotFound, "NoSuchKey", "The specified key does not exist.");
                    return;
                }

                var bytes = File.ReadAllBytes(file);
                response.Headers["ETag"] = ETag(bytes);
                response.ContentType = "application/octet-stream";
                response.ContentLength64 = bytes.Length;
                response.OutputStream.Write(bytes);
                response.Close();
                return;
            case "PUT":
                if (request.Headers["x-amz-content-sha256"] is { } sha && sha.StartsWith("STREAMING", StringComparison.Ordinal))
                {
                    Error(response, HttpStatusCode.BadRequest, "NotImplemented", "chunked uploads are not served here");
                    return;
                }

                BeforePut?.Invoke(key);
                using (var body = new MemoryStream())
                {
                    request.InputStream.CopyTo(body);
                    Put(response, PathOf(bucket, key), body.ToArray(), request.Headers["If-Match"], request.Headers["If-None-Match"]);
                }

                return;
            default:
                Error(response, HttpStatusCode.MethodNotAllowed, "MethodNotAllowed", request.HttpMethod);
                return;
        }
    }

    private void Put(HttpListenerResponse response, string file, byte[] bytes, string? ifMatch, string? ifNoneMatch)
    {
        lock (_writes)
        {
            var exists = File.Exists(file);
            if (ifMatch is not null && !exists)
            {
                Error(response, HttpStatusCode.NotFound, "NoSuchKey", "The specified key does not exist."); // as S3 answers If-Match on no object
                return;
            }

            if ((ifNoneMatch == "*" && exists) || (ifMatch is not null && ETag(File.ReadAllBytes(file)) != ifMatch))
            {
                Error(response, HttpStatusCode.PreconditionFailed, "PreconditionFailed", "At least one of the pre-conditions you specified did not hold");
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, bytes);
        }

        response.Headers["ETag"] = ETag(bytes);
        response.Close();
    }

    /// <summary>Keys as S3 lists them: in XML 1.0, which cannot hold every character a key may have, unless URL-encoded.</summary>
    private void List(HttpListenerResponse response, string bucket, string prefix, string? after, bool urlEncoded)
    {
        var directory = Path.Combine(Root, bucket);
        var keys = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(directory, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && (after is null || string.CompareOrdinal(k, after) > 0))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();
        var page = keys.Take(PageSize).ToList();
        var truncated = keys.Count > page.Count;
        var result = new XElement(S3 + "ListBucketResult",
            new XElement(S3 + "Name", bucket),
            new XElement(S3 + "Prefix", prefix),
            new XElement(S3 + "KeyCount", page.Count),
            new XElement(S3 + "MaxKeys", PageSize),
            new XElement(S3 + "IsTruncated", truncated ? "true" : "false"),
            urlEncoded ? new XElement(S3 + "EncodingType", "url") : null,
            truncated ? new XElement(S3 + "NextContinuationToken", page[^1]) : null,
            page.Select(k => new XElement(S3 + "Contents",
                new XElement(S3 + "Key", urlEncoded ? WebUtility.UrlEncode(k).Replace("%2F", "/", StringComparison.Ordinal) : k),
                new XElement(S3 + "LastModified", "2026-01-01T00:00:00.000Z"),
                new XElement(S3 + "ETag", ETag(File.ReadAllBytes(PathOf(bucket, k)))),
                new XElement(S3 + "Size", new FileInfo(PathOf(bucket, k)).Length),
                new XElement(S3 + "StorageClass", "STANDARD"))));
        Xml(response, HttpStatusCode.OK, result);
    }

    private static string ETag(byte[] bytes) => "\"" + Convert.ToHexStringLower(MD5.HashData(bytes)) + "\"";

    private static void Error(HttpListenerResponse response, HttpStatusCode status, string code, string message) =>
        Xml(response, status, new XElement("Error", new XElement("Code", code), new XElement("Message", message)));

    private static void Xml(HttpListenerResponse response, HttpStatusCode status, XElement body)
    {
        var text = new StringBuilder();
        using (var writer = System.Xml.XmlWriter.Create(text, new System.Xml.XmlWriterSettings { CheckCharacters = false, OmitXmlDeclaration = true }))
        {
            body.WriteTo(writer);
        }

        // The characters XML 1.0 cannot hold go out raw, as a key holds them.
        var raw = System.Text.RegularExpressions.Regex.Replace(text.ToString(), "&#x([0-9A-Fa-f]{1,2});",
            static m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
        var bytes = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + raw);
        response.StatusCode = (int)status;
        response.ContentType = "application/xml";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes);
        response.Close();
    }
}
