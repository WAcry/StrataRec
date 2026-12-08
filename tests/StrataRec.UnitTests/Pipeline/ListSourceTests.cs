using StrataRec.Artifacts.Model;
using StrataRec.Core.Values;
using StrataRec.Experiments.Compilation;
using StrataRec.Hosting.Workspace;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Planning;

namespace StrataRec.UnitTests.Pipeline;

public sealed class ListSourceTests
{
    private const string Given = """
        { "op": "ListSource@1", "order": 200, "config": { "ids": "ctx.request.candidate_ids", "max_items": 10,
          "rank_col": "given.rank", "values": { "given.score": "ctx.request.candidate_scores" } } }
        """;

    [Fact]
    public async Task TheCallersIds_BecomeRows_InTheirOrder_WithTheirPositionsAndValues()
    {
        var plan = Compile(("given", Given));

        var result = await Run(plan, new RequestInputs()
            .Set("candidate_ids", [30L, 10, 20])
            .Set("candidate_scores", [0.3, 0.1, 0.2]));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([30L, 10, 20], result.Items.Select(item => item.Id.Int64Value));
        Assert.Equal([1L, 2, 3], result.Items.Select(item => item.Columns["rank"].AsInt64()));
        Assert.Equal([0.3f, 0.1f, 0.2f], result.Items.Select(item => (float)item.Columns["score"].AsFloat64()));
    }

    [Fact]
    public async Task EveryValuesList_IsWritten_AndAnInt32RankColumnHoldsThePositions()
    {
        var plan = Compile(("given", """
            { "op": "ListSource@1", "order": 200, "config": { "ids": "ctx.request.candidate_ids", "max_items": 10, "rank_col": "given.small",
              "values": { "given.count": "ctx.request.candidate_counts", "given.score": "ctx.request.candidate_scores" } } }
            """));

        var result = await Run(plan, new RequestInputs()
            .Set("candidate_ids", [30L, 10])
            .Set("candidate_scores", [0.3, 0.1])
            .Set("candidate_counts", [3L, 1]));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(NodeOutcomeKind.Succeeded, result.Outcomes.Single(o => o.NodeId == "given").Kind);
        Assert.Equal([1L, 2], result.Items.Select(item => item.Columns["small"].AsInt64()));
        Assert.Equal([3L, 1], result.Items.Select(item => item.Columns["count"].AsInt64()));
        Assert.Equal([0.3f, 0.1f], result.Items.Select(item => (float)item.Columns["score"].AsFloat64()));
    }

    [Fact]
    public async Task IdsTheTableHas_AndRepeatedIds_AreSkipped_AndKeepTheirPositions()
    {
        var plan = Compile(("recall", Recall), ("given", Given));

        var result = await Run(plan, new RequestInputs()
            .Set("candidate_ids", [5L, 1, 6, 5, 7])
            .Set("candidate_scores", [0.5, 0.1, 0.6, 0.55, 0.7]));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([1L, 2, 5, 6, 7], result.Items.Select(item => item.Id.Int64Value));
        var rows = result.Items.ToDictionary(item => item.Id.Int64Value, item => item.Columns);
        Assert.True(rows[1]["rank"].IsMissing);
        Assert.True(rows[2]["score"].IsMissing);
        Assert.Equal((1L, 0.5f), (rows[5]["rank"].AsInt64(), (float)rows[5]["score"].AsFloat64()));
        Assert.Equal((3L, 0.6f), (rows[6]["rank"].AsInt64(), (float)rows[6]["score"].AsFloat64()));
        Assert.Equal((5L, 0.7f), (rows[7]["rank"].AsInt64(), (float)rows[7]["score"].AsFloat64()));
    }

    [Fact]
    public async Task AListWrittenInTheConfiguration_AppendsItsIds()
    {
        var plan = Compile(("pinned", """{ "op": "ListSource@1", "order": 200, "config": { "ids": "[9, 8, 9]", "max_items": 5 } }"""));

        var result = await Run(plan, new RequestInputs());

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([9L, 8], result.Items.Select(item => item.Id.Int64Value));
    }

    [Fact]
    public async Task AMissingList_AppendsNothing_AndMissingValues_LeaveTheColumnMissing()
    {
        var plan = Compile(("recall", Recall), ("given", Given));

        var none = await Run(plan, new RequestInputs());
        var noScores = await Run(plan, new RequestInputs().Set("candidate_ids", [7L]));

        Assert.True(none.Succeeded, none.Error);
        Assert.Equal([1L, 2], none.Items.Select(item => item.Id.Int64Value));
        Assert.True(noScores.Succeeded, noScores.Error);
        var row = Assert.Single(noScores.Items, item => item.Id.Int64Value == 7);
        Assert.Equal(1L, row.Columns["rank"].AsInt64());
        Assert.True(row.Columns["score"].IsMissing);
    }

    [Fact]
    public async Task NewIdsAfterMaxItems_AreCut_AndTheNodeIsDegraded()
    {
        var plan = Compile(("recall", Recall), ("given", Given.Replace("\"max_items\": 10", "\"max_items\": 2", StringComparison.Ordinal)));

        var result = await Run(plan, new RequestInputs().Set("candidate_ids", [1L, 5, 2, 6, 7, 8]));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([1L, 2, 5, 6], result.Items.Select(item => item.Id.Int64Value));
        var outcome = result.Outcomes.Single(o => o.NodeId == "given");
        Assert.Equal(NodeOutcomeKind.Degraded, outcome.Kind);
        Assert.Contains("more than 2 new ids", outcome.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { 5L, 6 }, new[] { 0.1 }, "has 1 elements and the ids 2")]
    [InlineData(new[] { 5L, 6 }, new[] { 0.1, 0.2, 0.3 }, "has 3 elements and the ids 2")]
    [InlineData(new long[0], new[] { 0.1 }, "has 1 elements and the ids 0")]
    public async Task ValuesOfAnotherLength_FailTheNode_AndAppendNothing(long[] ids, double[] scores, string message)
    {
        var plan = Compile(("recall", Recall), ("given", Given.Replace("\"order\": 200,", "\"order\": 200, \"on_failure\": \"skip\",", StringComparison.Ordinal)));

        var result = await Run(plan, new RequestInputs().Set("candidate_ids", ids).Set("candidate_scores", scores));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([1L, 2], result.Items.Select(item => item.Id.Int64Value));
        var outcome = result.Outcomes.Single(o => o.NodeId == "given");
        Assert.Contains(message, outcome.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AValueOutsideItsColumnsWidth_FailsTheNode()
    {
        var plan = Compile(("given", """
            { "op": "ListSource@1", "order": 200, "on_failure": "skip", "config": { "ids": "ctx.request.candidate_ids", "max_items": 10,
              "values": { "given.small": "ctx.request.candidate_counts" } } }
            """));

        var result = await Run(plan, new RequestInputs().Set("candidate_ids", [5L, 6]).Set("candidate_counts", [1L, 1L << 40]));

        Assert.True(result.Succeeded, result.Error);
        Assert.Empty(result.Items);
        Assert.Contains("element 2", result.Outcomes.Single(o => o.NodeId == "given").Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AContextFeaturesIds_AreRead_OnceTheFeatureIsStored()
    {
        var plan = Compile(("recent", """{ "op": "ListSource@1", "order": 200, "config": { "ids": "ctx.user.recent", "max_items": 10, "rank_col": "given.rank" } }"""));

        var result = await Run(plan, new RequestInputs().Set("user_id", 1L));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([4L, 3], result.Items.Select(item => item.Id.Int64Value));
    }

    [Fact]
    public async Task StringKeys_ComeFromAListOfStrings_WithTheSameSkipsAndCut()
    {
        var root = Directory.CreateTempSubdirectory("stratarec-list-source-").FullName;
        Write(root, "catalog/c.jsonc", """{ "catalog_id": "c" }""");
        Write(root, "bindings/local.jsonc", """{ "environment": "local" }""");
        Write(root, "pipelines/p.jsonc", """
            { "pipeline_id": "p", "entity_key_type": "string",
              "request_schema": { "names": { "type": "list<string>" } },
              "param_schema": { "k": { "type": "int64" } }, "params": { "k": 10 },
              "nodes": {
                "first": { "op": "ListSource@1", "order": 100, "config": { "ids": "[\"c\"]", "max_items": 1 } },
                "given": { "op": "ListSource@1", "order": 200, "config": { "ids": "ctx.request.names", "max_items": 2 } } },
              "output": { "limit_param": "k", "columns": {} } }
            """);

        var result = await Run(CompileAt(root).Plan!, new RequestInputs().Set("names", ["b", "c", "a", "b", "d"]));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["c", "b", "a"], result.Items.Select(item => item.Id.StringValue));
        Assert.Equal(NodeOutcomeKind.Degraded, result.Outcomes.Single(o => o.NodeId == "given").Kind);
    }

    [Theory]
    [InlineData("""{ "ids": "ctx.request.names", "max_items": 5 }""", "/ids", "COLUMN_TYPE_MISMATCH")]
    [InlineData("""{ "ids": "ctx.request.surface", "max_items": 5 }""", "/ids", "COLUMN_TYPE_MISMATCH")]
    [InlineData("""{ "ids": "[col.entity_id]", "max_items": 5 }""", "/ids", null)]
    [InlineData("""{ "ids": "[1]", "max_items": 0 }""", "/max_items", "LIST_SOURCE_MAX_ITEMS")]
    [InlineData("""{ "ids": "[1]", "max_items": 2147483647 }""", "/max_items", "LIST_SOURCE_MAX_ITEMS")]
    [InlineData("""{ "ids": "[1]", "max_items": 5, "rank_col": "" }""", "/rank_col", "COLUMN_NAME")]
    [InlineData("""{ "ids": "[1]", "max_items": 5, "values": { "given.": "[1]" } }""", "/values/given.", "COLUMN_NAME")]
    [InlineData("""{ "ids": "[1]", "max_items": 5, "rank_col": "declared.rank" }""", "/rank_col", "COLUMN_TYPE_MISMATCH")]
    [InlineData("""{ "ids": "[1]", "max_items": 5, "values": { "declared.rank": "[1]" } }""", "/values/declared.rank", "COLUMN_TYPE_MISMATCH")]
    [InlineData("""{ "ids": "[1]", "max_items": 5, "values": { "given.flag": "ctx.request.surface" } }""", "/values/given.flag", "COLUMN_TYPE_MISMATCH")]
    [InlineData("""{ "ids": "[1]", "max_items": 5, "values": { "declared.ratio": "ctx.request.candidate_ids" } }""", "/values/declared.ratio", "COLUMN_TYPE_MISMATCH")]
    public void Refused_AtItsPlace(string config, string pointer, string? code)
    {
        var compilation = TryCompile(("given", $$"""{ "op": "ListSource@1", "order": 200, "config": {{config}} }"""));

        Assert.False(compilation.Succeeded);
        var error = Assert.Single(compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.StartsWith("/nodes/given/config" + pointer, error.Pointer, StringComparison.Ordinal);
        if (code is not null)
        {
            Assert.Equal(code, error.Code);
        }
    }

    private const string Recall = """{ "op": "ServiceSource@1", "order": 100, "config": { "service": "s", "limit_param": "quotas.s" } }""";

    private static ValueTask<PipelineResult> Run(ExecutionPlan plan, RequestInputs inputs) => new PipelineExecutor().ExecuteAsync(plan, new PipelineRequest
    {
        RequestId = "r",
        Inputs = inputs,
        Deadline = TimeSpan.FromSeconds(30),
    });

    private static ExecutionPlan Compile(params (string Name, string Node)[] nodes)
    {
        var compilation = TryCompile(nodes);
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        return compilation.Plan!;
    }

    private static PlanCompilation TryCompile(params (string Name, string Node)[] nodes)
    {
        var root = Directory.CreateTempSubdirectory("stratarec-list-source-").FullName;
        Write(root, "catalog/c.jsonc", """
            { "catalog_id": "c",
              "entities": { "user": { "key": "ctx.request.user_id" } },
              "features": { "user.recent": { "type": "list<int64>", "source": "users", "field": "recent" } } }
            """);
        Write(root, "bindings/local.jsonc", """
            { "environment": "local",
              "sources": { "users": { "connector": "memory@1", "data_file": "fixtures/users.json", "timeout_ms": 30000 } },
              "services": { "s": { "client": "memory_list@1", "items": [1, 2] } } }
            """);
        Write(root, "fixtures/users.json", """{ "1": { "recent": [4, 3, 4] } }""");
        Write(root, "pipelines/p.jsonc", $$"""
            { "pipeline_id": "p", "entity_key_type": "int64",
              "request_schema": {
                "user_id": { "type": "int64?" }, "surface": { "type": "string?" }, "names": { "type": "list<string>?" },
                "candidate_ids": { "type": "list<int64>?" }, "candidate_scores": { "type": "list<float32>?" },
                "candidate_counts": { "type": "list<int64>?" } },
              "columns": { "declared.rank": { "type": "int64", "default": 0 }, "given.small": { "type": "int32?" }, "declared.ratio": { "type": "float32?" } },
              "param_schema": { "quotas": { "type": "map<string,int64>" }, "k": { "type": "int64" } },
              "params": { "quotas": { "s": 10 }, "k": 100 },
              "nodes": { {{string.Join(",\n", nodes.Select(n => $"\"{n.Name}\": {n.Node}"))}} },
              "output": { "limit_param": "k", "columns": {{Outputs(nodes)}} } }
            """);
        return CompileAt(root);
    }

    private static string Outputs((string Name, string Node)[] nodes)
    {
        var all = string.Join(" ", nodes.Select(n => n.Node));
        var columns = new List<string>();
        foreach (var (output, column) in new[] { ("rank", "given.rank"), ("score", "given.score"), ("small", "given.small"), ("count", "given.count") })
        {
            if (all.Contains($"\"{column}\"", StringComparison.Ordinal))
            {
                columns.Add($"\"{output}\": \"col.{column}\"");
            }
        }

        return "{ " + string.Join(", ", columns) + " }";
    }

    private static PlanCompilation CompileAt(string root)
    {
        var diagnostics = new DiagnosticBag();
        var request = ConfigWorkspace.Load(root, diagnostics).CreateCompileRequest("p", "local", diagnostics);
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Items));
        return PlanCompiler.Compile(request!, new PlanEnvironment { BaseDirectory = root });
    }

    private static void Write(string root, string path, string content)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}
