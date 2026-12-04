using StrataRec.Artifacts.Model;
using StrataRec.Core.Bindings;
using StrataRec.Core.Keys;
using StrataRec.Core.Services;
using StrataRec.Core.Values;
using StrataRec.Experiments.Compilation;
using StrataRec.Hosting.Workspace;
using StrataRec.Pipeline.Execution;

namespace StrataRec.IntegrationTests;

public sealed class RecallMergeTests
{
    // source_order b, a, c. "a" repeats 5 and is cut at its quota of 3, so its 7 never arrives.
    private const string Sources = """
        "b": { "client": "memory_list@1", "items": [ { "id": K3, "score": 0.95 }, { "id": K9, "score": 0.2 }, { "id": K7, "score": 0.6 } ] },
        "a": { "client": "memory_list@1", "items": [ { "id": K5, "score": 0.9 }, { "id": K3, "score": 0.8 }, { "id": K5, "score": 0.1 }, { "id": K7, "score": 0.5 } ] },
        "c": { "client": "memory_list@1", "items": [ { "id": K9, "score": 0.1 }, { "id": K11, "score": 0.3 } ] }
        """;

    public static TheoryData<string> KeyTypes => new() { "int64", "string" };

    [Theory]
    [MemberData(nameof(KeyTypes))]
    public async Task MergesInSourceOrder_WithMaskBestRankBestScoreAndPrimary(string keyType)
    {
        var plan = Compile(keyType);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        var expected = new (int Id, long Mask, long Rank, double Score, string Primary)[]
        {
            (3, 0b011, 1, 0.95, "b"),
            (9, 0b101, 1, 0.2, "b"),
            (7, 0b001, 3, 0.6, "b"),
            (5, 0b010, 1, 0.9, "a"),
            (11, 0b100, 2, 0.3, "c"),
        };
        Assert.Equal(expected.Length, result.Items.Count);
        for (var i = 0; i < expected.Length; i++)
        {
            var item = result.Items[i];
            var e = expected[i];
            Assert.Equal(keyType == "int64" ? EntityKey.FromInt64(e.Id) : EntityKey.FromString("s" + e.Id), item.Id);
            Assert.Equal(e.Mask, item.Columns["mask"].AsInt64());
            Assert.Equal(e.Rank, item.Columns["rank"].AsInt64());
            Assert.Equal(e.Score, item.Columns["score"].AsFloat64());
            Assert.Equal(e.Primary, item.Columns["primary"].AsString());
        }
    }

    [Theory]
    [MemberData(nameof(KeyTypes))]
    public async Task SourceColumns_HoldEachSourcesFirstAnswer_AndAreMissingWhereItReturnedNothing(string keyType)
    {
        var plan = Compile(keyType, """
            , "source_columns": { "a": { "rank": "recall.a_rank", "score": "recall.a_score" }, "b": { "rank": "recall.b_rank" },
                                  "c": { "score": "recall.c_score" } }
            """, """
            "columns": { "recall.a_rank": { "type": "int32?" }, "recall.c_score": { "type": "float32?" } },
            """, """
            , "a_rank": "col.recall.a_rank", "a_score": "col.recall.a_score", "b_rank": "col.recall.b_rank", "c_score": "col.recall.c_score"
            """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        var expected = new (long? ARank, double? AScore, long? BRank, double? CScore)[]
        {
            (2, 0.8, 1, null),     // 3
            (null, null, 2, 0.1f), // 9
            (null, null, 3, null), // 7: a's answer was cut at its quota before it
            (1, 0.9, null, null),  // 5: a returned it twice and keeps the first
            (null, null, null, 0.3f), // 11
        };
        for (var i = 0; i < expected.Length; i++)
        {
            var columns = result.Items[i].Columns;
            Assert.Equal(expected[i], (Long(columns["a_rank"]), Double(columns["a_score"]), Long(columns["b_rank"]), Double(columns["c_score"])));
        }
    }

    [Theory]
    [InlineData("int64", "\"s11\"", "c: answered the string id 's11', but the pipeline's entity_key_type is int64")]
    [InlineData("string", "11", "c: answered the int64 id 11, but the pipeline's entity_key_type is string")]
    public async Task ASourceThatAnswersIdsOfTheOtherKeyType_Fails_AndTheOthersAreMerged(string keyType, string id, string error)
    {
        var plan = Compile(keyType, sources: Sources.Replace("{ \"id\": K11,", "{ \"id\": " + id + ",", StringComparison.Ordinal));

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        var recall = Assert.Single(result.Outcomes, n => n.NodeId == "recall");
        Assert.Equal(NodeOutcomeKind.Degraded, recall.Kind);
        Assert.StartsWith("recall sources failed: " + error, recall.Detail, StringComparison.Ordinal);
        Assert.Equal(["b", "b", "b", "a"], result.Items.Select(item => item.Columns["primary"].AsString()));
    }

    [Fact]
    public async Task SourceRanks_GiveAReciprocalRankFusion()
    {
        var plan = Compile("int64", """
            , "source_columns": { "a": { "rank": "recall.a_rank" }, "b": { "rank": "recall.b_rank" } }
            """, """
            "columns": { "score.rrf": { "type": "float64", "default": 0.0 } },
            """, """
            , "rrf": "col.score.rrf"
            """, """
            , "rrf": { "order": 200, "op": "ExpressionScorer@1", "config": { "output_col": "score.rrf",
                "expr": "(1.0 / (60 + col.recall.a_rank) ?? 0.0) + (1.0 / (60 + col.recall.b_rank) ?? 0.0)" } },
              "sort": { "order": 300, "op": "TopK@1", "config": { "score_col": "score.rrf", "k": 10 } }
            """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([3L, 5, 9, 7, 11], result.Items.Select(item => item.Id.Int64Value));
        Assert.Equal((1.0 / 62) + (1.0 / 61), result.Items[0].Columns["rrf"].AsFloat64(), 12);
    }

    [Theory]
    [InlineData("""{ "d": { "rank": "recall.d_rank" } }""", "/source_columns/d", "RECALL_UNKNOWN_SOURCE")]
    [InlineData("""{ "a": {} }""", "/source_columns/a", "RECALL_SOURCE_COLUMNS")]
    [InlineData("""{ "a": { "rank": "recall.fixed" } }""", "/source_columns/a/rank", "COLUMN_TYPE_MISMATCH")]
    [InlineData("""{ "a": { "score": "recall.a_rank" } }""", "/source_columns/a/score", "COLUMN_TYPE_MISMATCH")]
    public void SourceColumns_Refused_AtTheirPlace(string columns, string pointer, string code)
    {
        var compilation = TryCompile("int64", $$""", "source_columns": {{columns}}""", """
            "columns": { "recall.fixed": { "type": "int64", "default": 0 }, "recall.a_rank": { "type": "int64?" } },
            """);

        Assert.False(compilation.Succeeded);
        var error = Assert.Single(compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal((code, "/nodes/recall/config" + pointer), (error.Code, error.Pointer));
    }

    [Fact]
    public void AMisspelledSource_IsTheOnlyError_ThoughItsColumnIsRead()
    {
        var compilation = TryCompile("int64", """, "source_columns": { "aa": { "rank": "recall.a_rank" } }""", outputs: """, "a_rank": "col.recall.a_rank" """);

        var error = Assert.Single(compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(("RECALL_UNKNOWN_SOURCE", "/nodes/recall/config/source_columns/aa"), (error.Code, error.Pointer));
    }

    [Theory]
    [InlineData("""{ "type": "float64?" }""", null)]
    [InlineData("""{ "type": "float64", "default": -1.0 }""", -1.0)]
    public async Task AnItemASourceGaveNoScore_HasTheBestScoreAnotherSourceGave_OrTheColumnsDefaultOrMissing(string declared, double? unscored)
    {
        var plan = Compile("int64", columns: $$""" "columns": { "recall.best_score": {{declared}} }, """, sources: Unscored);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([(3L, -0.3), (9, unscored), (5, -0.5), (7, 0.0), (11, 0.1)], result.Items.Select(item => (item.Id.Int64Value, Double(item.Columns["score"]))));
        Assert.True(double.IsPositive(result.Items[3].Columns["score"].AsFloat64()), "0.0 is higher than -0.0");
    }

    [Fact]
    public async Task AnItemNoSourceGaveAScore_FailsTheNode_WhenTheScoreColumnIsUndeclared_SayingHowToDeclareIt()
    {
        var result = await Run(Compile("int64", sources: Unscored));

        Assert.False(result.Succeeded);
        Assert.Equal("node 'recall' failed: left non-nullable column 'recall.best_score' without a value on 1 of 5 live rows "
                     + "(1 NaN or ±∞, and no default): declare it under /columns with a \"default\", or as float64?", result.Error);
    }

    // "b" answers like a search sorted by a field: ids without scores.
    private const string Unscored = """
        "b": { "client": "unscored@1" },
        "a": { "client": "memory_list@1", "items": [ { "id": 3, "score": -0.3 }, { "id": 5, "score": -0.5 }, { "id": 7, "score": -0.0 } ] },
        "c": { "client": "memory_list@1", "items": [ { "id": 11, "score": 0.1 }, { "id": 7, "score": 0.0 } ] }
        """;

    private sealed class UnscoredSearch : IBindingFactory<IServiceClient>, IServiceClient
    {
        public string Type => "unscored@1";

        public Type SettingsType => typeof(NoSettings);

        public IServiceClient Create(BindingContext context) => this;

        public ValueTask<ServiceStatus> CallAsync(ServiceCall call, IServiceResponse response, CancellationToken cancellationToken)
        {
            response.AddItem(3, double.NaN);
            response.AddItem(9, double.NaN);
            return ValueTask.FromResult(ServiceStatus.Ok);
        }
    }

    private sealed class NoSettings;

    private static long? Long(ScalarValue value) => value.IsMissing ? null : value.AsInt64();

    private static double? Double(ScalarValue value) => value.IsMissing ? null : value.AsFloat64();

    private static ValueTask<PipelineResult> Run(Pipeline.Planning.ExecutionPlan plan) => new PipelineExecutor().ExecuteAsync(plan, new PipelineRequest
    {
        RequestId = "r", Inputs = new RequestInputs(), Deadline = TimeSpan.FromSeconds(5),
    }, TestContext.Current.CancellationToken);

    private static Pipeline.Planning.ExecutionPlan Compile(
        string keyType, string config = "", string columns = "", string outputs = "", string nodes = "", string sources = Sources)
    {
        var compilation = TryCompile(keyType, config, columns, outputs, nodes, sources);
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        return compilation.Plan!;
    }

    private static PlanCompilation TryCompile(
        string keyType, string config = "", string columns = "", string outputs = "", string nodes = "", string sources = Sources)
    {
        var root = Directory.CreateTempSubdirectory("stratarec-recall-merge-").FullName;
        foreach (var dir in new[] { "catalog", "bindings", "pipelines" })
        {
            Directory.CreateDirectory(Path.Combine(root, dir));
        }

        foreach (var id in new[] { 11, 9, 7, 5, 3 })
        {
            sources = sources.Replace("K" + id, keyType == "int64" ? id.ToString() : $"\"s{id}\"", StringComparison.Ordinal);
        }

        File.WriteAllText(Path.Combine(root, "catalog", "c.jsonc"), """{ "catalog_id": "c" }""");
        File.WriteAllText(Path.Combine(root, "bindings", "local.jsonc"), $$"""{ "environment": "local", "services": { {{sources}} } }""");
        File.WriteAllText(Path.Combine(root, "pipelines", "recall.jsonc"), $$"""
            { "pipeline_id": "recall", "entity_key_type": "{{keyType}}",
              "param_schema": { "recall_quotas": { "type": "map<string,int64>" }, "k": { "type": "int64" } },
              "params": { "recall_quotas": { "a": 3, "b": 10, "c": 10 }, "k": 100 },
              {{columns}}
              "nodes": { "recall": { "order": 100, "op": "MultiSourceRecall@1",
                                     "config": { "quotas_param": "recall_quotas", "source_order": ["b", "a", "c"] {{config}} } } {{nodes}} },
              "output": { "limit_param": "k", "columns": {
                "mask": "col.recall.sources_mask", "rank": "col.recall.best_rank",
                "score": "col.recall.best_score", "primary": "col.recall.primary_source" {{outputs}} } } }
            """);

        var diagnostics = new DiagnosticBag();
        var workspace = ConfigWorkspace.Load(root, diagnostics);
        var request = workspace.CreateCompileRequest("recall", "local", diagnostics);
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Items));
        return PlanCompiler.Compile(request!, new Pipeline.Planning.PlanEnvironment
        {
            BaseDirectory = root, Bindings = Pipeline.Planning.PlanEnvironment.DefaultBindings().Add(new UnscoredSearch()),
        });
    }
}
