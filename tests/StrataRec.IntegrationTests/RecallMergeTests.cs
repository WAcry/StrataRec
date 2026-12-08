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
    // Branch order b, a, c. "a" repeats 5 and is cut at its quota of 3, so its 7 never arrives.
    private const string Sources = """
        "b": { "client": "memory_list@1", "items": [ { "id": K3, "score": 0.95 }, { "id": K9, "score": 0.2 }, { "id": K7, "score": 0.6 } ] },
        "a": { "client": "memory_list@1", "items": [ { "id": K5, "score": 0.9 }, { "id": K3, "score": 0.8 }, { "id": K5, "score": 0.1 }, { "id": K7, "score": 0.5 } ] },
        "c": { "client": "memory_list@1", "items": [ { "id": K9, "score": 0.1 }, { "id": K11, "score": 0.3 } ] }
        """;

    public static TheoryData<string> KeyTypes => new() { "int64", "string" };

    [Theory]
    [MemberData(nameof(KeyTypes))]
    public async Task MergesInBranchOrder_EachRowWithTheRankAndScoreOfEverySourceThatBroughtIt(string keyType)
    {
        var plan = Compile(keyType, """
            "columns": { "recall.a_rank": { "type": "int32?" }, "recall.c_score": { "type": "float32?" } },
            """, """
            , "a_rank": "col.recall.a_rank", "a_score": "col.recall.a_score", "b_rank": "col.recall.b_rank", "b_score": "col.recall.b_score",
              "c_rank": "col.recall.c_rank", "c_score": "col.recall.c_score"
            """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        var expected = new (int Id, string Primary, long? BRank, double? BScore, long? ARank, double? AScore, long? CRank, double? CScore)[]
        {
            (3, "b", 1, 0.95, 2, 0.8, null, null),
            (9, "b", 2, 0.2, null, null, 1, 0.1f),
            (7, "b", 3, 0.6, null, null, null, null), // a's answer was cut at its quota before it
            (5, "a", null, null, 1, 0.9, null, null), // a returned it twice and keeps the first
            (11, "c", null, null, null, null, 2, 0.3f),
        };
        Assert.Equal(expected.Length, result.Items.Count);
        for (var i = 0; i < expected.Length; i++)
        {
            var item = result.Items[i];
            var columns = item.Columns;
            var e = expected[i];
            Assert.Equal(keyType == "int64" ? EntityKey.FromInt64(e.Id) : EntityKey.FromString("s" + e.Id), item.Id);
            Assert.Equal(
                (e.Primary, e.BRank, e.BScore, e.ARank, e.AScore, e.CRank, e.CScore),
                (columns["primary"].AsString(), Long(columns["b_rank"]), Double(columns["b_score"]), Long(columns["a_rank"]), Double(columns["a_score"]),
                    Long(columns["c_rank"]), Double(columns["c_score"])));
        }
    }

    [Theory]
    [InlineData("int64", "\"s11\"", "answered the string id 's11', but the pipeline's entity_key_type is int64")]
    [InlineData("string", "11", "answered the int64 id 11, but the pipeline's entity_key_type is string")]
    public async Task ASourceThatAnswersIdsOfTheOtherKeyType_Fails_AndTheOthersAreMerged(string keyType, string id, string error)
    {
        var plan = Compile(keyType, sources: Sources.Replace("{ \"id\": K11,", "{ \"id\": " + id + ",", StringComparison.Ordinal));

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        var c = Assert.Single(result.Outcomes, n => n.NodeId == "c");
        Assert.Equal(NodeOutcomeKind.Failed, c.Kind);
        Assert.StartsWith(error, c.Detail, StringComparison.Ordinal);
        var recall = Assert.Single(result.Outcomes, n => n.NodeId == "recall");
        Assert.Equal(NodeOutcomeKind.Degraded, recall.Kind);
        Assert.StartsWith("branch 'c': " + error, recall.Detail, StringComparison.Ordinal);
        Assert.Equal(["b", "b", "b", "a"], result.Items.Select(item => item.Columns["primary"].AsString()));
    }

    [Fact]
    public async Task SourceRanks_GiveAReciprocalRankFusion()
    {
        var plan = Compile("int64", """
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

    [Fact]
    public void AMisspelledService_IsTheOnlyError_ThoughItsColumnIsRead()
    {
        var compilation = TryCompile("int64", outputs: """, "a_rank": "col.recall.a_rank" """, services: ("aa", "b", "c"));

        var error = Assert.Single(compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(("SERVICE_UNBOUND", "/nodes/a/config/service"), (error.Code, error.Pointer));
    }

    /// <summary>The best finite score of the sources that scored a row; missing where none did.</summary>
    private const string Best = """
        max(col.recall.b_score ?? col.recall.a_score ?? col.recall.c_score, col.recall.a_score ?? col.recall.c_score ?? col.recall.b_score,
            col.recall.c_score ?? col.recall.b_score ?? col.recall.a_score)
        """;

    [Theory]
    [InlineData(null, "", null)]
    [InlineData("""{ "type": "float64?" }""", "", null)]
    // Above the real scores of 3 and 5: given to a source's own column instead, it would beat them.
    [InlineData(null, " ?? 0.0", 0.0)]
    public async Task AnItemASourceGaveNoScore_HasTheBestScoreAnotherSourceGave_OrMissing_OrADefaultGivenAfter(string? declared, string orElse, double? unscored)
    {
        var columns = declared is null ? string.Empty : $$""" "columns": { "recall.b_score": {{declared}} }, """;
        var best = $"({Best.ReplaceLineEndings(" ").Trim()}){orElse}";
        var plan = Compile("int64", columns: columns, outputs: $$""", "best": "{{best}}" """, sources: Unscored);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([(3L, -0.3), (9, unscored), (5, -0.5), (7, 0.0), (11, 0.1)], result.Items.Select(item => (item.Id.Int64Value, Double(item.Columns["best"]))));
        Assert.True(double.IsPositive(result.Items[3].Columns["best"].AsFloat64()), "0.0 is higher than -0.0");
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
        string keyType, string columns = "", string outputs = "", string nodes = "", string sources = Sources)
    {
        var compilation = TryCompile(keyType, columns, outputs, nodes, sources);
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        return compilation.Plan!;
    }

    /// <param name="services">The services branches a, b and c call.</param>
    private static PlanCompilation TryCompile(
        string keyType, string columns = "", string outputs = "", string nodes = "", string sources = Sources, (string A, string B, string C)? services = null)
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

        var (a, b, c) = services ?? ("a", "b", "c");
        File.WriteAllText(Path.Combine(root, "catalog", "c.jsonc"), """{ "catalog_id": "c" }""");
        File.WriteAllText(Path.Combine(root, "bindings", "local.jsonc"), $$"""{ "environment": "local", "services": { {{sources}} } }""");
        File.WriteAllText(Path.Combine(root, "pipelines", "recall.jsonc"), $$"""
            { "pipeline_id": "recall", "entity_key_type": "{{keyType}}",
              "param_schema": { "recall_quotas": { "type": "map<string,int64>" }, "k": { "type": "int64" } },
              "params": { "recall_quotas": { "a": 3, "b": 10, "c": 10 }, "k": 100 },
              {{columns}}
              "nodes": {
                "recall": { "order": 100, "op": "ParallelSources@1", "config": { "source_col": "recall.primary_source" } },
                {{Branch("b", b, 1)}}, {{Branch("a", a, 2)}}, {{Branch("c", c, 3)}} {{nodes}} },
              "output": { "limit_param": "k", "columns": { "primary": "col.recall.primary_source" {{outputs}} } } }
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

    private static string Branch(string id, string service, int order) => $$"""
        "{{id}}": { "role": "branch", "of": "recall", "order": {{order}}, "on_failure": "skip", "op": "ServiceSource@1",
                    "config": { "service": "{{service}}", "limit_param": "recall_quotas.{{id}}", "rank_col": "recall.{{id}}_rank", "score_col": "recall.{{id}}_score" } }
        """;
}
