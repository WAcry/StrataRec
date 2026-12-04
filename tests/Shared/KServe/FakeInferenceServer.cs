using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using Google.Protobuf;
using Grpc.Core;
using Inference;

namespace StrataRec.Testing;

/// <summary>
/// The server side of the Open Inference Protocol's gRPC, as an <see cref="HttpMessageHandler"/> for the client's channel:
/// it reads each unary request's frame, answers ModelMetadata and ModelInfer with the functions given, and frames the
/// answer with its trailers, or fails with <see cref="Failing"/>.
/// </summary>
internal sealed class FakeInferenceServer : HttpMessageHandler
{
    public Func<ModelMetadataRequest, ModelMetadataResponse> Metadata { get; set; } = _ => new ModelMetadataResponse();

    public Func<ModelInferRequest, ModelInferResponse> Infer { get; set; } = _ => new ModelInferResponse();

    /// <summary>Answers every request with this status instead, when set.</summary>
    public (StatusCode Code, string Detail)? Failing { get; set; }

    /// <summary>Holds each answer until the call is cancelled, when set.</summary>
    public bool Hang { get; set; }

    public List<ModelInferRequest> Inferred { get; } = new();

    public List<ModelMetadataRequest> Described { get; } = new();

    public List<HttpRequestHeaders> Headers { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
        var message = body.AsMemory(5, BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(1)));
        lock (Headers)
        {
            Headers.Add(request.Headers);
        }

        if (Hang)
        {
            var never = new TaskCompletionSource();
            await using (cancellationToken.Register(() => never.TrySetCanceled(cancellationToken)))
            {
                await never.Task;
            }
        }

        if (Failing is { } failing)
        {
            var failed = Response([]);
            failed.Headers.Add("grpc-status", ((int)failing.Code).ToString(System.Globalization.CultureInfo.InvariantCulture));
            failed.Headers.Add("grpc-message", failing.Detail);
            return failed;
        }

        IMessage answer;
        switch (request.RequestUri!.AbsolutePath)
        {
            case "/inference.GRPCInferenceService/ModelMetadata":
                var described = ModelMetadataRequest.Parser.ParseFrom(message.Span);
                lock (Described)
                {
                    Described.Add(described);
                }

                answer = Metadata(described);
                break;
            case "/inference.GRPCInferenceService/ModelInfer":
                var inferred = ModelInferRequest.Parser.ParseFrom(message.Span);
                lock (Inferred)
                {
                    Inferred.Add(inferred);
                }

                answer = Infer(inferred);
                break;
            default:
                throw new InvalidOperationException("Not served here: " + request.RequestUri.AbsolutePath);
        }

        var bytes = answer.ToByteArray();
        var frame = new byte[5 + bytes.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), bytes.Length);
        bytes.CopyTo(frame, 5);
        var response = Response(frame);
        response.TrailingHeaders.Add("grpc-status", "0");
        return response;
    }

    private static HttpResponseMessage Response(byte[] content)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Version = HttpVersion.Version20, Content = new ByteArrayContent(content) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        return response;
    }
}
