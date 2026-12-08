using StrataRec.Artifacts.Model;
using StrataRec.Core.Values;
using StrataRec.Experiments.Compilation;
using StrataRec.Hosting.Workspace;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Planning;

namespace StrataRec.UnitTests.Pipeline;

public sealed class ServiceSourceTests
{
    private const string Ranked = """
        { "op": "ServiceSource@1", "order": 200, "config": { "service": "ranked", "limit_param": "k",
          "rank_col": "given.rank", "score_col": "given.score" } }
        """;

    [Fact]
    public async Task TheServicesIds_BecomeRows_InItsOrder_WithTheirPositionsAndScores()
    {
        var plan = Compile(("given", Ranked));

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(NodeOutcomeKind.Succeeded, result.Outcomes.Single(o => o.NodeId == "given").Kind);
        Assert.Equal([30L, 10, 20], result.Items.Select(item => item.Id.Int64Value));
        Assert.Equal([1L, 2, 3], result.Items.Select(item => item.Columns["rank"].AsInt64()));
        Assert.Equal([0.9, 0.5, 0.25], result.Items.Select(item => item.Columns["score"].AsFloat64()));
    }

    [Fact]
    public async Task IdsTheTableHas_AndRepeatedIds_AreSkipped_AndKeepTheirPositions()
    {
        var plan = Compile(("first", """{ "op": "ListSource@1", "order": 100, "config": { "ids": "[1, 2]", "max_items": 2 } }"""),
            ("given", Ranked.Replace("\"ranked\"", "\"repeats\"", StringComparison.Ordinal)));

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([1L, 2, 5, 6, 7], result.Items.Select(item => item.Id.Int64Value));
        var rows = result.Items.ToDictionary(item => item.Id.Int64Value, item => item.Columns);
        Assert.True(rows[1]["rank"].IsMissing);
        Assert.True(rows[2]["score"].IsMissing);
        Assert.Equal([1L, 3, 5], new[] { 5L, 6, 7 }.Select(id => rows[id]["rank"].AsInt64()));
    }

    [Theory]
    [InlineData("""{ "k": 2 }""", "k", new[] { 30L, 10 })]
    [InlineData("""{ "k": 100, "quotas": { "ranked": 1 } }""", "quotas.ranked", new[] { 30L })]
    [InlineData("""{ "k": 100, "quotas": { "ranked": 0 } }""", "quotas.ranked", new long[0])]
    public async Task TheLimit_IsTheMostIdsAskedFor(string parameters, string limit, long[] ids)
    {
        var plan = CompileWith(parameters, ("given", Ranked.Replace("\"k\"", $"\"{limit}\"", StringComparison.Ordinal)));

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(ids, result.Items.Select(item => item.Id.Int64Value));
    }

    [Fact]
    public async Task ALimitOfZero_SendsNoCall()
    {
        var plan = CompileWith("""{ "k": 100, "quotas": { "broken": 0 } }""",
            ("given", """{ "op": "ServiceSource@1", "order": 200, "config": { "service": "broken", "limit_param": "quotas.broken" } }"""));

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(NodeOutcomeKind.Succeeded, result.Outcomes.Single(o => o.NodeId == "given").Kind);
    }

    [Fact]
    public async Task AFailedCall_FailsTheNode_AndAppendsNothing()
    {
        var plan = Compile(("first", """{ "op": "ListSource@1", "order": 100, "config": { "ids": "[1]", "max_items": 1 } }"""),
            ("given", """{ "op": "ServiceSource@1", "order": 200, "on_failure": "skip", "config": { "service": "broken", "limit_param": "k" } }"""));

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([1L], result.Items.Select(item => item.Id.Int64Value));
        var outcome = result.Outcomes.Single(o => o.NodeId == "given");
        Assert.Equal(NodeOutcomeKind.Failed, outcome.Kind);
        Assert.Contains("configured to fail", outcome.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheQuery_IsSentOnceTheFeaturesItReadsAreStored()
    {
        var plan = Compile(("given", """
            { "op": "ServiceSource@1", "order": 200, "config": { "service": "by_segment", "limit_param": "k",
              "query": { "segment": "ctx.user.segment", "unused": "ctx.request.user_id + 1" } } }
            """));

        var known = await Run(plan, new RequestInputs().Set("user_id", 1L));
        var unknown = await Run(plan, new RequestInputs().Set("user_id", 2L));

        Assert.True(known.Succeeded, known.Error);
        Assert.Equal([7L, 8], known.Items.Select(item => item.Id.Int64Value));
        Assert.True(unknown.Succeeded, unknown.Error);
        Assert.Equal([9L], unknown.Items.Select(item => item.Id.Int64Value));
    }

    [Fact]
    public async Task AFeatureTheQueryReads_ThatFailed_FailsTheNode_WithoutACall()
    {
        var plan = Compile(("given", """
            { "op": "ServiceSource@1", "order": 200, "on_failure": "skip", "config": { "service": "ranked", "limit_param": "k",
              "query": { "segment": "ctx.user.lost" } } }
            """));

        var result = await Run(plan, new RequestInputs().Set("user_id", 1L));

        Assert.True(result.Succeeded, result.Error);
        Assert.Empty(result.Items);
        var outcome = result.Outcomes.Single(o => o.NodeId == "given");
        Assert.Equal(NodeOutcomeKind.Failed, outcome.Kind);
        Assert.Contains("not called", outcome.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdsOfAnotherType_FailTheNode()
    {
        var plan = Compile(("given", """{ "op": "ServiceSource@1", "order": 200, "on_failure": "skip", "config": { "service": "named", "limit_param": "k" } }"""));

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Empty(result.Items);
        Assert.Contains("entity_key_type is int64", result.Outcomes.Single(o => o.NodeId == "given").Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "service": "ranked", "limit_param": "k", "rank_col": "given.small", "score_col": "given.ratio" }""", null, null)]
    [InlineData("""{ "service": "nowhere", "limit_param": "k" }""", "/service", null)]
    [InlineData("""{ "service": "ranked", "limit_param": "nothing" }""", "/limit_param", null)]
    [InlineData("""{ "service": "ranked", "limit_param": "k", "query": { "": "1" } }""", "/query/", "SERVICE_QUERY_NAME")]
    [InlineData("""{ "service": "ranked", "limit_param": "k", "query": { "x": "col.given.rank" } }""", "/query/x", null)]
    [InlineData("""{ "service": "ranked", "limit_param": "k", "rank_col": "declared.rank" }""", "/rank_col", "COLUMN_TYPE_MISMATCH")]
    [InlineData("""{ "service": "ranked", "limit_param": "k", "rank_col": "given.ratio" }""", "/rank_col", "COLUMN_TYPE_MISMATCH")]
    [InlineData("""{ "service": "ranked", "limit_param": "k", "score_col": "given.small" }""", "/score_col", "COLUMN_TYPE_MISMATCH")]
    public void Refused_AtItsPlace(string config, string? pointer, string? code)
    {
        var compilation = TryCompile(Params, ("given", $$"""{ "op": "ServiceSource@1", "order": 200, "config": {{config}} }"""));

        if (pointer is null)
        {
            Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
            return;
        }

        Assert.False(compilation.Succeeded);
        var error = Assert.Single(compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.StartsWith("/nodes/given/config" + pointer, error.Pointer, StringComparison.Ordinal);
        if (code is not null)
        {
            Assert.Equal(code, error.Code);
        }
    }

    private const string Params = """{ "quotas": { "ranked": 3 }, "k": 100 }""";

    private static ValueTask<PipelineResult> Run(ExecutionPlan plan, RequestInputs? inputs = null) => new PipelineExecutor().ExecuteAsync(plan, new PipelineRequest
    {
        RequestId = "r",
        Inputs = inputs ?? new RequestInputs(),
        Deadline = TimeSpan.FromSeconds(30),
    });

    private static ExecutionPlan Compile(params (string Name, string Node)[] nodes) => CompileWith(Params, nodes);

    private static ExecutionPlan CompileWith(string parameters, params (string Name, string Node)[] nodes)
    {
        var compilation = TryCompile(parameters, nodes);
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        return compilation.Plan!;
    }

    private static PlanCompilation TryCompile(string parameters, params (string Name, string Node)[] nodes)
    {
        var root = Directory.CreateTempSubdirectory("stratarec-service-source-").FullName;
        Write(root, "catalog/c.jsonc", """
            { "catalog_id": "c",
              "entities": { "user": { "key": "ctx.request.user_id" } },
              "features": {
                "user.segment": { "type": "string", "source": "users", "field": "segment" },
                "user.lost": { "type": "string", "source": "broken_users", "field": "segment" } } }
            """);
        Write(root, "bindings/local.jsonc", """
            { "environment": "local",
              "sources": {
                "users": { "connector": "memory@1", "data": { "1": { "segment": "a" } }, "timeout_ms": 30000 },
                "broken_users": { "connector": "memory@1", "fail": true, "timeout_ms": 30000 } },
              "services": {
                "ranked": { "client": "memory_list@1", "items": [{ "id": 30, "score": 0.9 }, { "id": 10, "score": 0.5 }, { "id": 20, "score": 0.25 }] },
                "repeats": { "client": "memory_list@1", "items": [5, 1, 6, 5, 7] },
                "by_segment": { "client": "memory_list@1", "by_input": "segment", "lists": { "a": [7, 8], "*": [9] } },
                "named": { "client": "memory_list@1", "items": ["x"] },
                "broken": { "client": "memory_list@1", "items": [1], "fail": true } } }
            """);
        Write(root, "pipelines/p.jsonc", $$"""
            { "pipeline_id": "p", "entity_key_type": "int64",
              "request_schema": { "user_id": { "type": "int64?" } },
              "columns": { "declared.rank": { "type": "int64", "default": 0 }, "given.small": { "type": "int32?" }, "given.ratio": { "type": "float32?" } },
              "param_schema": { "quotas": { "type": "map<string,int64>" }, "k": { "type": "int64" } },
              "params": {{parameters}},
              "nodes": { {{string.Join(",\n", nodes.Select(n => $"\"{n.Name}\": {n.Node}"))}} },
              "output": { "limit_param": "k", "columns": {{Outputs(nodes)}} } }
            """);
        var diagnostics = new DiagnosticBag();
        var request = ConfigWorkspace.Load(root, diagnostics).CreateCompileRequest("p", "local", diagnostics);
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Items));
        return PlanCompiler.Compile(request!, new PlanEnvironment { BaseDirectory = root });
    }

    private static string Outputs((string Name, string Node)[] nodes)
    {
        var all = string.Join(" ", nodes.Select(n => n.Node));
        var columns = new List<string>();
        foreach (var (output, column) in new[] { ("rank", "given.rank"), ("score", "given.score") })
        {
            if (all.Contains($"\"{column}\"", StringComparison.Ordinal))
            {
                columns.Add($"\"{output}\": \"col.{column}\"");
            }
        }

        return "{ " + string.Join(", ", columns) + " }";
    }

    private static void Write(string root, string path, string content)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}
