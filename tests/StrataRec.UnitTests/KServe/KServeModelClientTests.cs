using System.Runtime.InteropServices;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Inference;
using StrataRec.Core.Bindings;
using StrataRec.Core.Keys;
using StrataRec.Core.Services;
using StrataRec.KServe;
using StrataRec.Testing;

namespace StrataRec.UnitTests.KServe;

public sealed class KServeModelClientTests
{
    private readonly FakeInferenceServer _server = new();

    [Fact]
    public async Task TheSignature_IsTheServersMetadata_OfTheModelAndVersionAsked()
    {
        _server.Metadata = _ => Metadata(("FP32", [-1]), ("INT64", [-1, 8]), ("BYTES", [-1]), ("BOOL", [1, -1]), ("INT32", []), ("FP64", [-1]));

        var signature = await Create("""{ "endpoint": "http://triton:8001", "model": "ctr_dnn" }""").DescribeAsync("ctr", "3", Ct);

        var asked = Assert.Single(_server.Described);
        Assert.Equal(("ctr_dnn", "3"), (asked.Name, asked.Version));
        Assert.Equal(
            ["in0 Float32 -1", "in1 Int64 -1,8", "in2 String -1", "in3 Bool 1,-1", "in4 Int32 ", "in5 Float64 -1"],
            signature.Inputs.Select(s => $"{s.Name} {s.ElementType} {string.Join(",", s.Shape)}"));
        Assert.Equal(["out Float32 -1"], signature.Outputs.Select(s => $"{s.Name} {s.ElementType} {string.Join(",", s.Shape)}"));
    }

    [Fact]
    public async Task WithoutAModelSetting_TheModelIsTheService_AndWithoutAVersion_TheServersDefault()
    {
        _server.Metadata = _ => Metadata(("FP32", [-1]));

        await Create("""{ "endpoint": "http://triton:8001" }""").DescribeAsync("ctr", null, Ct);

        Assert.Equal(("ctr", ""), (_server.Described[0].Name, _server.Described[0].Version));
    }

    [Theory]
    [InlineData("FP16", "input 'in0' of datatype FP16")]
    [InlineData("UINT8", "input 'in0' of datatype UINT8")]
    public async Task ATensorNoColumnTypeIs_FailsTheSignature_AtTheModel(string datatype, string named)
    {
        _server.Metadata = _ => Metadata((datatype, [-1]));

        var error = await Assert.ThrowsAsync<BindingException>(async () => await Create().DescribeAsync("ctr", null, Ct));

        Assert.Equal("/model", error.Pointer);
        Assert.Contains(named, error.Reason, StringComparison.Ordinal);
        Assert.Contains("BOOL, INT32, INT64, FP32, FP64 or BYTES", error.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AModelTheServerDoesNotHave_IsABindingError_AndAServerThatDoesNotAnswer_AnIOError()
    {
        _server.Failing = (StatusCode.NotFound, "Request for unknown model: 'ctr' is not found");
        var unknown = await Assert.ThrowsAsync<BindingException>(async () => await Create().DescribeAsync("ctr", "7", Ct));
        _server.Failing = (StatusCode.InvalidArgument, "Request for unknown model: 'ctr' has no available versions");
        var namespaced = await Assert.ThrowsAsync<BindingException>(async () => await Create().DescribeAsync("ctr", null, Ct));
        _server.Failing = (StatusCode.Unavailable, "connection refused");
        var down = await Assert.ThrowsAsync<IOException>(async () => await Create().DescribeAsync("ctr", null, Ct));

        Assert.Equal(("/model", "/model"), (unknown.Pointer, namespaced.Pointer));
        Assert.Equal("The server at http://triton:8001/ has no model 'ctr' version '7': Request for unknown model: 'ctr' is not found", unknown.Reason);
        Assert.Equal("The server at http://triton:8001/ did not give the metadata of model 'ctr': Unavailable: connection refused", down.Message);
    }

    [Theory]
    [InlineData("1", "1", null)]
    [InlineData(null, "", null)]
    [InlineData(null, "4", null)]
    [InlineData("9", "1", "Model 'ctr' version '9' at http://triton:8001/ answered from version '1'.")]
    [InlineData("9", "", "Model 'ctr' version '9' at http://triton:8001/ answered without naming its version, so the version it ran is not known.")]
    public async Task AVersionAskedFor_IsServed_OnlyWhenTheAnswerNamesIt(string? asked, string answered, string? error)
    {
        _server.Metadata = _ => new ModelMetadataResponse { Name = "ctr", Versions = { "sklearn/0.20.1" } };
        _server.Infer = _ => new ModelInferResponse { ModelName = "ctr", ModelVersion = answered };
        var client = Create();

        await client.DescribeAsync("ctr", asked, Ct);
        var status = await client.CallAsync(Call([], asked), new Outputs(), Ct);

        Assert.Equal(error is null ? ServiceStatus.Ok : ServiceStatus.Failed(error), status);
    }

    [Theory]
    [InlineData("2,2", null)]
    [InlineData("2", null)]
    [InlineData("1,4", "Model 'ctr' answered output 'p' with shape [1,4] for 2 items: the first dimension of a per-item output is the number of items.")]
    [InlineData("4", "Model 'ctr' answered output 'p' with shape [4] for 2 items: the first dimension of a per-item output is the number of items.")]
    [InlineData("", "Model 'ctr' answered output 'p' with shape [] for 2 items: the first dimension of a per-item output is the number of items.")]
    public async Task AnOutputPerItem_HasARowForEachItem(string shape, string? error)
    {
        var dimensions = shape.Length == 0 ? [] : shape.Split(',').Select(long.Parse).ToArray();
        var elements = (int)dimensions.Aggregate(1L, (a, b) => a * b);
        _server.Infer = _ => Answer(["p"], ("p", "FP32", dimensions, new byte[elements * 4]));
        var call = new ServiceCall
        {
            Service = "ctr", BatchSize = 2, Items = new[] { EntityKey.FromInt64(1), EntityKey.FromInt64(2) },
            Inputs = new[] { NamedInput.FromFloat32("f", [2], new[] { 1f, 2f }) }, Outputs = new[] { "p" },
        };

        var status = await Create().CallAsync(call, new Outputs(), Ct);

        Assert.Equal(error is null ? ServiceStatus.Ok : ServiceStatus.Failed(error), status);
    }

    [Fact]
    public async Task ACall_SendsEachInputRawAtItsDeclaredType_AndReadsTheOutputsAsked()
    {
        _server.Infer = request =>
        {
            var answer = Answer(request.Outputs.Select(o => o.Name).ToArray(),
                ("p_click", "FP32", [2], MemoryMarshal.AsBytes<float>([0.25f, 0.75f]).ToArray()),
                ("ids", "INT64", [2, 1], MemoryMarshal.AsBytes<long>([7L, -1L]).ToArray()),
                ("flag", "BOOL", [2], [1, 0]),
                ("tag", "BYTES", [2], Bytes("é", "")),
                ("unasked", "FP32", [1], new byte[4]));
            answer.ModelVersion = request.ModelVersion;
            return answer;
        };
        var response = new Outputs();
        var call = new ServiceCall
        {
            Service = "ctr", Version = "3", RequestId = "req-1", BatchSize = 2,
            Inputs = new[]
            {
                NamedInput.FromFloat32("f", [2], new[] { 1.5f, -2f }),
                NamedInput.FromInt64("i", [2, 2], new long[] { 1, 2, 3, long.MinValue }),
                NamedInput.FromInt32("n", [], new[] { 9, 99 }),
                NamedInput.FromFloat64("d", [1, 2], new[] { 0.5, double.NaN }),
                NamedInput.FromBool("b", [2], new[] { true, false }),
                NamedInput.FromString("s", [2], new[] { "猫", "" }),
            },
            Outputs = new[] { "p_click", "ids", "flag", "tag" },
        };

        var status = await Create().CallAsync(call, response, Ct);

        Assert.True(status.Succeeded, status.Error);
        var sent = Assert.Single(_server.Inferred);
        Assert.Equal(("ctr", "3", "req-1"), (sent.ModelName, sent.ModelVersion, sent.Id));
        Assert.Equal(["f FP32 2", "i INT64 2,2", "n INT32 ", "d FP64 1,2", "b BOOL 2", "s BYTES 2"],
            sent.Inputs.Select(t => $"{t.Name} {t.Datatype} {string.Join(",", t.Shape)}"));
        Assert.All(sent.Inputs, t => Assert.Null(t.Contents));
        Assert.Equal(MemoryMarshal.AsBytes<float>([1.5f, -2f]).ToArray(), sent.RawInputContents[0].ToByteArray());
        Assert.Equal(MemoryMarshal.AsBytes<long>([1L, 2L, 3L, long.MinValue]).ToArray(), sent.RawInputContents[1].ToByteArray());
        Assert.Equal(MemoryMarshal.AsBytes<int>([9]).ToArray(), sent.RawInputContents[2].ToByteArray());
        Assert.Equal(MemoryMarshal.AsBytes<double>([0.5, double.NaN]).ToArray(), sent.RawInputContents[3].ToByteArray());
        Assert.Equal(new byte[] { 1, 0 }, sent.RawInputContents[4].ToByteArray());
        Assert.Equal(Bytes("猫", ""), sent.RawInputContents[5].ToByteArray());
        Assert.Equal(["p_click", "ids", "flag", "tag"], sent.Outputs.Select(o => o.Name));

        Assert.Equal(new[] { 0.25f, 0.75f }, response.Arrays["p_click"]);
        Assert.Equal(new[] { 7L, -1L }, response.Arrays["ids"]);
        Assert.Equal(new[] { true, false }, response.Arrays["flag"]);
        Assert.Equal(new[] { "é", "" }, response.Arrays["tag"]);
        Assert.False(response.Arrays.ContainsKey("unasked"));
    }

    [Fact]
    public async Task OutputsInTypedContents_AreReadAsRawOnesAre()
    {
        _server.Infer = _ =>
        {
            var answer = new ModelInferResponse();
            answer.Outputs.Add(Output("p", "FP32", [2], c => c.Fp32Contents.Add([0.5f, 1f])));
            answer.Outputs.Add(Output("n", "INT32", [1], c => c.IntContents.Add(-3)));
            answer.Outputs.Add(Output("s", "BYTES", [1], c => c.BytesContents.Add(ByteString.CopyFromUtf8("x"))));
            answer.Outputs.Add(Output("b", "BOOL", [1], c => c.BoolContents.Add(true)));
            answer.Outputs.Add(Output("d", "FP64", [1], c => c.Fp64Contents.Add(2.5)));
            answer.Outputs.Add(Output("l", "INT64", [1], c => c.Int64Contents.Add(long.MaxValue)));
            return answer;
        };
        var response = new Outputs();

        var status = await Create().CallAsync(Call(["p", "n", "s", "b", "d", "l"]), response, Ct);

        Assert.True(status.Succeeded, status.Error);
        Assert.Equal(new[] { 0.5f, 1f }, response.Arrays["p"]);
        Assert.Equal(new[] { -3 }, response.Arrays["n"]);
        Assert.Equal(new[] { "x" }, response.Arrays["s"]);
        Assert.Equal(new[] { true }, response.Arrays["b"]);
        Assert.Equal(new[] { 2.5 }, response.Arrays["d"]);
        Assert.Equal(new[] { long.MaxValue }, response.Arrays["l"]);
    }

    private static readonly Dictionary<string, (Func<ModelInferRequest, ModelInferResponse> Answer, string Error)> Bad = new()
    {
        ["no output"] = (_ => Answer(["p"], ("q", "FP32", [1], new byte[4])), "Model 'ctr' answered without output 'p'."),
        ["datatype"] = (_ => Answer(["p"], ("p", "FP16", [1], new byte[2])), "Model 'ctr' answered output 'p' as FP16: kserve_v2@1 reads BOOL, INT32, INT64, FP32, FP64 or BYTES."),
        ["raw length"] = (_ => Answer(["p"], ("p", "FP32", [2], new byte[4])), "Model 'ctr': Output 'p' has 4 bytes of raw contents, not the 2 × 4 its shape says."),
        ["bytes cut"] = (_ => Answer(["p"], ("p", "BYTES", [1], [3, 0, 0, 0, 65])),
            "Model 'ctr': Output 'p' ends within element 0 of its raw contents: a BYTES element is its length as 4 little-endian bytes, then its bytes."),
        ["bytes past"] = (_ => Answer(["p"], ("p", "BYTES", [1], [1, 0, 0, 0, 65, 66])), "Model 'ctr': Output 'p' has 1 bytes of raw contents past its 1 elements."),
        ["negative"] = (_ => Answer(["p"], ("p", "FP32", [-1], [])), "Model 'ctr' answered output 'p' with a negative dimension (-1)."),
        ["typed count"] = (_ => new ModelInferResponse { Outputs = { Output("p", "FP32", [2], c => c.Fp32Contents.Add(1f)) } },
            "Model 'ctr': Output 'p' has 1 element(s) in its contents, not the 2 its shape says (and no raw contents)."),
        ["bytes not utf-8"] = (_ => Answer(["p"], ("p", "BYTES", [2], [1, 0, 0, 0, 65, 1, 0, 0, 0, 0xFF])),
            "Model 'ctr': Output 'p' element 1 is not UTF-8: kserve_v2@1 reads a BYTES output as text."),
        ["typed bytes not utf-8"] = (_ => new ModelInferResponse { Outputs = { Output("p", "BYTES", [1], c => c.BytesContents.Add(ByteString.CopyFrom(0xC3))) } },
            "Model 'ctr': Output 'p' element 0 is not UTF-8: kserve_v2@1 reads a BYTES output as text."),
        ["bytes too few"] = (_ => Answer(["p"], ("p", "BYTES", [1_000_000_000], [1, 0, 0, 0, 65])),
            "Model 'ctr': Output 'p' has 5 bytes of raw contents, too few for its 1000000000 elements: a BYTES element is at least its 4-byte length."),
        ["raw count"] = (_ => new ModelInferResponse { Outputs = { Output("p", "FP32", [1], _ => { }), Output("q", "FP32", [1], _ => { }) }, RawOutputContents = { ByteString.CopyFrom(new byte[4]) } },
            "Model 'ctr' answered 2 output(s) with 1 raw contents: the protocol has one per output."),
    };

    public static TheoryData<string> BadAnswers => new(Bad.Keys);

    [Theory]
    [MemberData(nameof(BadAnswers))]
    public async Task AnAnswerThatIsNotWhatItSays_FailsTheCall(string label)
    {
        _server.Infer = Bad[label].Answer;

        var status = await Create().CallAsync(Call(["p"]), new Outputs(), Ct);

        Assert.Equal(ServiceStatus.Failed(Bad[label].Error), status);
    }

    [Fact]
    public async Task WhatTheProtocolCannotSend_FailsTheCall_WithoutSendingIt()
    {
        var client = Create();
        var missing = await client.CallAsync(Call(["p"], NamedInput.FromMissing("u", TensorElementType.Float32, [-1, 8])), new Outputs(), Ct);
        var text = await client.CallAsync(Call(["p"], NamedInput.FromText("prompt", "hi")), new Outputs(), Ct);
        var unpaired = await client.CallAsync(Call(["p"], NamedInput.FromString("s", [2], new[] { "ok", "a\ud800" })), new Outputs(), Ct);
        var recall = await client.CallAsync(new ServiceCall { Service = "ctr", Limit = 10 }, new Outputs(), Ct);
        _server.Failing = (StatusCode.ResourceExhausted, "queue full");
        var refused = await client.CallAsync(Call(["p"]), new Outputs(), Ct);

        Assert.Equal("Input 'u' of model 'ctr' is missing: the protocol has no missing values, so the model needs a value in every call.", missing.Error);
        Assert.Equal("Input 'prompt' of model 'ctr' is a text: kserve_v2@1 sends tensors (a string tensor is BYTES).", text.Error);
        Assert.Equal("Input 's' of model 'ctr' has an element that is not Unicode (half of a surrogate pair): BYTES are sent as UTF-8.", unpaired.Error);
        Assert.Equal("kserve_v2@1 serves model 'ctr', which adds no items: bind the recall to a client that returns items.", recall.Error);
        Assert.Equal("Model 'ctr' at http://triton:8001/: ResourceExhausted: queue full", refused.Error);
        Assert.Empty(_server.Inferred);
    }

    [Fact]
    public async Task ACancelledCall_IsCancelled_NotFailed()
    {
        _server.Hang = true;
        using var cancel = new CancellationTokenSource();
        var call = Create().CallAsync(Call(["p"]), new Outputs(), cancel.Token).AsTask();

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task Headers_AreSentWithEveryRequest_ASecretResolvedAtLoad()
    {
        _server.Metadata = _ => Metadata(("FP32", [-1]));
        var client = Create("""{ "endpoint": "https://models.internal", "headers": { "authorization": "secret://triton", "x-tenant": "rec" } }""", ("triton", "Bearer t0k3n"));

        await ((ILoadable)client).LoadAsync(Ct);
        await client.DescribeAsync("ctr", null, Ct);
        await client.CallAsync(Call([]), new Outputs(), Ct);

        Assert.Equal(2, _server.Headers.Count);
        Assert.All(_server.Headers, h =>
        {
            Assert.Equal(["Bearer t0k3n"], h.GetValues("authorization"));
            Assert.Equal(["rec"], h.GetValues("x-tenant"));
        });
    }

    [Fact]
    public async Task AHeaderFromASecret_IsCheckedAsAWrittenOneIs()
    {
        var client = Create("""{ "endpoint": "http://triton:8001", "headers": { "x-key": "secret://key" } }""", ("key", "t0k3n\r\nx-admin: 1"));

        var error = await Assert.ThrowsAsync<BindingException>(async () => await ((ILoadable)client).LoadAsync(Ct));

        Assert.Equal("/headers/x-key", error.Pointer);
        Assert.Contains("line break", error.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("t0k3n", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "endpoint": "triton:8001" }""", "/endpoint", "http://host:port")]
    [InlineData("""{ "endpoint": "grpc://triton:8001" }""", "/endpoint", "http://host:port")]
    [InlineData("""{ "endpoint": "http://triton:8001/v2" }""", "/endpoint", "without a path")]
    [InlineData("""{ "endpoint": "http://admin:p4ss@triton:8001" }""", "/endpoint", "user name")]
    [InlineData("""{ "endpoint": "http://triton:8001/?token=p4ss" }""", "/endpoint", "query")]
    [InlineData("""{ "endpoint": "http://triton:8001", "headers": { "authorization": "Bearer p4ss" } }""", "/headers/authorization", "secret://<name>")]
    [InlineData("""{ "endpoint": "http://triton:8001", "headers": { "proxy-authorization": "Basic p4ss" } }""", "/headers/proxy-authorization", "secret://<name>")]
    [InlineData("""{ "endpoint": "http://triton:8001", "headers": { "content-language": "en" } }""", "/headers/content-language", "request header")]
    [InlineData("""{ "endpoint": "http://triton:8001", "headers": { "connection": "close" } }""", "/headers/connection", "HTTP/2")]
    [InlineData("""{ "endpoint": "http://triton:8001", "headers": { "upgrade": "h2c" } }""", "/headers/upgrade", "HTTP/2")]
    [InlineData("""{ "endpoint": "http://triton:8001", "headers": { "x-a": "a\u0000b" } }""", "/headers/x-a", "one line")]
    [InlineData("""{ "endpoint": "http://triton:8001", "model": "" }""", "/model", "leave 'model' out")]
    [InlineData("""{ "endpoint": "http://triton:8001", "headers": { "Authorization": "x" } }""", "/headers/Authorization", "lowercase")]
    [InlineData("""{ "endpoint": "http://triton:8001", "headers": { "grpc-timeout": "1S" } }""", "/headers/grpc-timeout", "which the protocol sets")]
    [InlineData("""{ "endpoint": "http://triton:8001", "headers": { "te": "x" } }""", "/headers/te", "which the protocol sets")]
    [InlineData("""{ "endpoint": "http://triton:8001", "headers": { "x-a": "a\r\nb: c" } }""", "/headers/x-a", "one line")]
    [InlineData("""{ "endpoint": "http://triton:8001", "headers": { "x-a": "secret://" } }""", "/headers/x-a", "secret://<name>")]
    [InlineData("""{ "endpoint": "http://triton:8001", "timeout": 5 }""", "/timeout", "endpoint")]
    [InlineData("""{ "model": "ctr" }""", "", "'endpoint': ")]
    public void SettingErrors_NameTheSetting(string settings, string pointer, string hint)
    {
        var error = Assert.Throws<BindingException>(() => Create(settings));

        Assert.Equal(pointer, error.Pointer);
        Assert.Contains(hint, error.Reason + " " + error.Hint, StringComparison.Ordinal);
        Assert.DoesNotContain("p4ss", error.Message, StringComparison.Ordinal);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IServiceClient Create(string settings = """{ "endpoint": "http://triton:8001" }""", params (string Name, string Value)[] secrets)
    {
        using var document = JsonDocument.Parse(settings);
        var members = new Dictionary<string, JsonElement>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            members[property.Name] = property.Value.Clone();
        }

        return new KServeModelClientFactory(_server).Create(new BindingContext("ctr", members, BindingContext.PinBaseDirectory(null), new Secrets(secrets)));
    }

    private static ServiceCall Call(string[] outputs, params NamedInput[] inputs) => Call(outputs, null, inputs);

    private static ServiceCall Call(string[] outputs, string? version, params NamedInput[] inputs) => new()
    {
        Service = "ctr", Version = version, BatchSize = 1, Inputs = inputs.Length == 0 ? new[] { NamedInput.FromFloat32("f", [1], new[] { 1f }) } : inputs, Outputs = outputs,
    };

    private static ModelMetadataResponse Metadata(params (string Datatype, long[] Shape)[] inputs)
    {
        var metadata = new ModelMetadataResponse { Name = "ctr", Platform = "fake" };
        for (var i = 0; i < inputs.Length; i++)
        {
            metadata.Inputs.Add(new ModelMetadataResponse.Types.TensorMetadata { Name = "in" + i, Datatype = inputs[i].Datatype, Shape = { inputs[i].Shape } });
        }

        metadata.Outputs.Add(new ModelMetadataResponse.Types.TensorMetadata { Name = "out", Datatype = "FP32", Shape = { -1 } });
        return metadata;
    }

    private static ModelInferResponse Answer(string[] asked, params (string Name, string Datatype, long[] Shape, byte[] Raw)[] outputs)
    {
        _ = asked;
        var answer = new ModelInferResponse { ModelName = "ctr" };
        foreach (var (name, datatype, shape, raw) in outputs)
        {
            answer.Outputs.Add(new ModelInferResponse.Types.InferOutputTensor { Name = name, Datatype = datatype, Shape = { shape } });
            answer.RawOutputContents.Add(ByteString.CopyFrom(raw));
        }

        return answer;
    }

    private static ModelInferResponse.Types.InferOutputTensor Output(string name, string datatype, long[] shape, Action<InferTensorContents> fill)
    {
        var tensor = new ModelInferResponse.Types.InferOutputTensor { Name = name, Datatype = datatype, Shape = { shape }, Contents = new InferTensorContents() };
        fill(tensor.Contents);
        return tensor;
    }

    private static byte[] Bytes(params string[] texts)
    {
        var bytes = new List<byte>();
        foreach (var text in texts)
        {
            var utf8 = System.Text.Encoding.UTF8.GetBytes(text);
            bytes.AddRange(BitConverter.GetBytes(utf8.Length));
            bytes.AddRange(utf8);
        }

        return bytes.ToArray();
    }

    private sealed class Outputs : IServiceResponse
    {
        public Dictionary<string, Array> Arrays { get; } = new();

        public Memory<T> GetValues<T>(string name, int elementCount)
        {
            Assert.InRange(elementCount, 0, 1 << 20);
            var buffer = new T[elementCount];
            Arrays[name] = buffer;
            return buffer;
        }

        public void SetText(string name, string text) => throw new NotSupportedException();

        public void AddItem(long entityId, double score) => throw new NotSupportedException();

        public void AddItem(string entityId, double score) => throw new NotSupportedException();
    }

    private sealed class Secrets(params (string Name, string Value)[] secrets) : ISecretResolver
    {
        public ValueTask<string?> ResolveAsync(string name, CancellationToken cancellationToken)
        {
            foreach (var (n, v) in secrets)
            {
                if (n == name)
                {
                    return ValueTask.FromResult<string?>(v);
                }
            }

            return ValueTask.FromResult<string?>(null);
        }
    }
}
