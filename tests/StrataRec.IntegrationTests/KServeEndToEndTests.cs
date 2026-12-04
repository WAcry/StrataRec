using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Inference;
using StrataRec.Hosting;
using StrataRec.KServe;
using StrataRec.Pipeline.Planning;
using StrataRec.Testing;

namespace StrataRec.IntegrationTests;

public sealed class KServeEndToEndTests
{
    /// <summary>
    /// The sample's ranker bound to a model server instead of <c>linear@1</c>: the server computes what the sample's
    /// <c>linear@1</c> does, so the requests are served exactly as the sample serves them, and every row's score came from
    /// the server (the ranker's fallback would score otherwise).
    /// </summary>
    [Fact]
    public async Task TheSampleRanker_ServedOverTheProtocol_RanksAsTheModelItStandsFor()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new FakeInferenceServer { Metadata = _ => Signature(), Infer = LinearCtr };
        var root = HomeFeedTestHost.LoadModified(root => SampleBindings.RebindService(root, "ctr_model",
            """{ "client": "kserve_v2@1", "endpoint": "http://triton.internal:8001", "model": "ctr_dnn" }""")).Root;
        await using var served = new RecEngine(new PlanEnvironment { BaseDirectory = root, Bindings = PlanEnvironment.DefaultBindings().Add(new KServeModelClientFactory(server)) });
        await using var sample = new RecEngine(new PlanEnvironment { BaseDirectory = HomeFeedTestHost.SampleRoot() });
        var load = await served.LoadAsync(CacheEngineTests.Compile(root), cancellationToken: ct);
        Assert.True(load.Applied, string.Join("\n", load.Diagnostics));
        Assert.True((await sample.LoadAsync(CacheEngineTests.Compile(HomeFeedTestHost.SampleRoot()), cancellationToken: ct)).Applied);

        foreach (var user in new long[] { 1001, 1002, 1003 })
        {
            var request = ReplayTests.Request("req-" + user, user, "home", Array.Empty<string>());
            var expected = await sample.ExecuteAsync(request, ct);
            var actual = await served.ExecuteAsync(request, ct);

            Assert.True(actual.Succeeded, actual.Error);
            Assert.Equal(Items(expected), Items(actual));
        }

        Assert.Equal("ctr_dnn", Assert.Single(server.Described).Name);
        Assert.NotEmpty(server.Inferred);
        Assert.All(server.Inferred, call =>
        {
            Assert.Equal("ctr_dnn", call.ModelName);
            Assert.Equal(["smoothed_ctr FP32", "log_followers FP32"], call.Inputs.Select(t => t.Name + " " + t.Datatype).Order(StringComparer.Ordinal).Reverse());
            Assert.Equal(["p_click"], call.Outputs.Select(o => o.Name));
        });
    }

    [Fact]
    public async Task AModelWhoseSignatureTheRankerCannotCall_IsRejectedAtItsNode_WhenThePlanLoads()
    {
        var server = new FakeInferenceServer { Metadata = _ => Signature(logFollowers: "INT64") };
        var root = HomeFeedTestHost.LoadModified(root => SampleBindings.RebindService(root, "ctr_model",
            """{ "client": "kserve_v2@1", "endpoint": "http://triton.internal:8001" }""")).Root;
        await using var engine = new RecEngine(new PlanEnvironment { BaseDirectory = root, Bindings = PlanEnvironment.DefaultBindings().Add(new KServeModelClientFactory(server)) });

        var load = await engine.LoadAsync(CacheEngineTests.Compile(root), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(load.Applied);
        var error = Assert.Single(load.Diagnostics, d => d.IsError);
        Assert.Equal(("MODEL_TENSOR_MISMATCH", "/nodes/ctr_ranker/config/inputs/log_followers"), (error.Code, error.Pointer));
        Assert.Equal("ctr_model", Assert.Single(server.Described).Name);
    }

    private static ModelMetadataResponse Signature(string logFollowers = "FP32") => new()
    {
        Name = "ctr_dnn",
        Inputs =
        {
            new ModelMetadataResponse.Types.TensorMetadata { Name = "smoothed_ctr", Datatype = "FP32", Shape = { -1 } },
            new ModelMetadataResponse.Types.TensorMetadata { Name = "log_followers", Datatype = logFollowers, Shape = { -1 } },
        },
        Outputs = { new ModelMetadataResponse.Types.TensorMetadata { Name = "p_click", Datatype = "FP32", Shape = { -1 } } },
    };

    /// <summary>The sample's <c>ctr_model</c>, as <c>linear@1</c> computes it: its weights in the order of their names, in float32.</summary>
    private static ModelInferResponse LinearCtr(ModelInferRequest request)
    {
        ReadOnlySpan<float> Input(string name)
        {
            for (var i = 0; i < request.Inputs.Count; i++)
            {
                if (request.Inputs[i].Name == name)
                {
                    return MemoryMarshal.Cast<byte, float>(request.RawInputContents[i].Span);
                }
            }

            throw new InvalidOperationException("No input " + name);
        }

        var ctr = Input("smoothed_ctr");
        var followers = Input("log_followers");
        var scores = new float[ctr.Length];
        for (var i = 0; i < scores.Length; i++)
        {
            var sum = (float)-1.5;
            sum += (float)(0.05 * followers[i]);
            sum += (float)(12.0 * ctr[i]);
            scores[i] = 1f / (1f + MathF.Exp(-sum));
        }

        var answer = new ModelInferResponse { ModelName = request.ModelName };
        answer.Outputs.Add(new ModelInferResponse.Types.InferOutputTensor { Name = "p_click", Datatype = "FP32", Shape = { scores.Length } });
        answer.RawOutputContents.Add(ByteString.CopyFrom(MemoryMarshal.AsBytes(scores.AsSpan())));
        return answer;
    }

    private static string Items(RecResult result)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            RecResultJson.WriteItems(json, result.Columns);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
