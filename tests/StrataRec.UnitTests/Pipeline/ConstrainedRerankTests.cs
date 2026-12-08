using StrataRec.Artifacts.Model;
using StrataRec.Core.Values;
using StrataRec.Experiments.Compilation;
using StrataRec.Hosting.Workspace;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Planning;

namespace StrataRec.UnitTests.Pipeline;

public sealed class ConstrainedRerankTests
{
    // In the incoming order (the recall's): id, author, category, is_ad, pinned rank.
    private static readonly (long Id, long? Author, string Category, bool Ad, long? Pin)[] Items =
    [
        (1, 10, "a", false, null),
        (2, 10, "a", false, null),
        (3, 20, "a", true, null),
        (4, 30, "b", false, null),
        (5, 20, "b", true, null),
        (6, null, "c", false, null),
        (7, 40, "a", false, 1),
    ];

    [Fact]
    public async Task RulesOfSeveralKinds_HoldTogether()
    {
        var plan = Compile("""
            { "op": "ConstrainedRerank@1", "order": 200, "config": { "ranks": 10, "rules": {
                "author":   { "group_col": "item.author", "window": 2, "max": 1 },
                "category": { "group_col": "item.category", "window": 2, "max": 1 },
                "ads_first": { "where": "col.item.is_ad", "not_before": 3 } } } }
            """);

        var ids = await Ids(plan);

        // 1 a; 3 is an ad, too early; 4 b; 2 a (author 10 is out of the window again); 5 b is an ad at rank 4; 6 c; then
        // 3 a (ad, author 20 two ranks after 5) and 7 a: two a's in a row, the category rule holds them back: 7 drops.
        Assert.Equal([1L, 4, 2, 5, 6, 3], ids);
    }

    [Fact]
    public async Task ASoftRule_GivesWay_WhereAHardOneDropsTheRows()
    {
        const string Node = """
            { "op": "ConstrainedRerank@1", "order": 200, "config": { "ranks": 10, "rules": {
                "category": { "group_col": "item.category", "window": 3, "max": 1 SOFT } } } }
            """;

        var hard = await Ids(Compile(Node.Replace(" SOFT", string.Empty, StringComparison.Ordinal)));
        var soft = await Ids(Compile(Node.Replace(" SOFT", ", \"soft\": true", StringComparison.Ordinal)));

        // Rank 6 needs a category other than a and b, and only a's are left.
        Assert.Equal([1L, 4, 6, 2, 5], hard);
        Assert.Equal([1L, 4, 6, 2, 5, 3, 7], soft);
    }

    [Fact]
    public async Task ARuleWithOnlyWhere_LimitsTheRowsItHoldsFor_AsOneGroup_RequestAfterRequest()
    {
        var plan = Compile("""
            { "op": "ConstrainedRerank@1", "order": 200, "config": { "ranks": 10, "rules": {
                "ads": { "where": "col.item.is_ad", "window": 3, "max": 1 } } } }
            """);

        var first = await Ids(plan);
        var second = await Ids(plan); // on buffers the first request gave back

        Assert.Equal([1L, 2, 3, 4, 6, 5, 7], first);
        Assert.Equal([1L, 2, 3, 4, 6, 5, 7], second);
    }

    [Fact]
    public async Task OneRank_IsRuledAlone()
    {
        var plan = Compile("""
            { "op": "ConstrainedRerank@1", "order": 200, "config": { "ranks": 1, "rules": {
                "first": { "where": "col.entity_id == 1", "not_before": 2 } } } }
            """);

        var ids = await Ids(plan);

        Assert.Equal([2L, 1, 3, 4, 5, 6, 7], ids);
    }

    [Fact]
    public async Task APinnedRow_TakesItsRank_AndRanksAfterTheRuledOnesKeepTheIncomingOrder()
    {
        var plan = Compile("""
            { "op": "ConstrainedRerank@1", "order": 200, "config": { "ranks": 3, "pin_col": "item.pin", "rules": {
                "ads_gap": { "where": "col.item.is_ad", "window": 3, "max": 1 } } } }
            """);

        var ids = await Ids(plan);

        Assert.Equal([7L, 1, 2, 3, 4, 5, 6], ids);
    }

    [Theory]
    [InlineData("""{ "ranks": 0, "rules": { "x": { "where": "true", "not_before": 2 } } }""", "/ranks", "RERANK_RANKS")]
    [InlineData("""{ "ranks": 5 }""", "/rules", "RERANK_RULE")]
    [InlineData("""{ "ranks": 5, "rules": { "x": { "window": 3, "max": 1 } } }""", "/rules/x", "RERANK_RULE")]
    [InlineData("""{ "ranks": 5, "rules": { "x": { "where": "true" } } }""", "/rules/x", "RERANK_RULE")]
    [InlineData("""{ "ranks": 5, "rules": { "x": { "where": "true", "window": 3 } } }""", "/rules/x", "RERANK_RULE")]
    [InlineData("""{ "ranks": 5, "rules": { "x": { "where": "true", "window": 3, "max": 3 } } }""", "/rules/x/max", "RERANK_RULE")]
    [InlineData("""{ "ranks": 5, "rules": { "x": { "where": "true", "window": 3, "max": 0 } } }""", "/rules/x/max", "RERANK_RULE")]
    [InlineData("""{ "ranks": 5, "rules": { "x": { "where": "true", "not_before": 1 } } }""", "/rules/x/not_before", "RERANK_RULE")]
    [InlineData("""{ "ranks": 5, "rules": { "x": { "group_col": "item.score", "window": 3, "max": 1 } } }""", "/rules/x/group_col", "COLUMN_TYPE_MISMATCH")]
    [InlineData("""{ "ranks": 5, "rules": { "x": { "group_col": "item.auhtor", "window": 3, "max": 1 } } }""", "/rules/x/group_col", "COLUMN_UNKNOWN")]
    [InlineData("""{ "ranks": 5, "rules": { "x": { "where": "col.item.score", "window": 3, "max": 1 } } }""", "/rules/x/where", null)]
    [InlineData("""{ "ranks": 5, "pin_col": "item.category" }""", "/pin_col", "COLUMN_TYPE_MISMATCH")]
    public void Refused_AtItsPlace(string config, string pointer, string? code)
    {
        var compilation = CompileAt(Workspace(("rerank", $$"""{ "op": "ConstrainedRerank@1", "order": 200, "config": {{config}} }""")));

        Assert.False(compilation.Succeeded);
        var error = Assert.Single(compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("/nodes/rerank/config" + pointer, error.Pointer);
        if (code is not null)
        {
            Assert.Equal(code, error.Code);
        }
    }

    private static async Task<long[]> Ids(ExecutionPlan plan)
    {
        var result = await new PipelineExecutor().ExecuteAsync(plan, new PipelineRequest
        {
            RequestId = "r", Inputs = new RequestInputs(), Deadline = TimeSpan.FromSeconds(30),
        });
        Assert.True(result.Succeeded, result.Error);
        return [.. result.Items.Select(item => item.Id.Int64Value)];
    }

    private static ExecutionPlan Compile(string node)
    {
        var compilation = CompileAt(Workspace(("rerank", node)));
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        return compilation.Plan!;
    }

    private static string Workspace(params (string Name, string Node)[] nodes)
    {
        var root = Directory.CreateTempSubdirectory("stratarec-constrained-rerank-").FullName;
        Write(root, "catalog/c.jsonc", """
            { "catalog_id": "c",
              "entities": { "item": { "key": "col.entity_id" } },
              "features": {
                "item.author":   { "type": "int64",  "source": "items", "field": "author" },
                "item.category": { "type": "string", "source": "items", "field": "category", "default": "" },
                "item.is_ad":    { "type": "bool",   "source": "items", "field": "ad", "default": false },
                "item.pin":      { "type": "int64",  "source": "items", "field": "pin" },
                "item.score":    { "type": "float64", "source": "items", "field": "score", "default": 0.0 } } }
            """);
        Write(root, "bindings/local.jsonc", """
            { "environment": "local",
              "sources": { "items": { "connector": "memory@1", "data_file": "fixtures/items.json", "timeout_ms": 30000 } },
              "services": { "s": { "client": "memory_list@1", "data_file": "fixtures/ids.json" } } }
            """);
        Write(root, "pipelines/p.jsonc", $$"""
            { "pipeline_id": "p", "entity_key_type": "int64",
              "param_schema": { "quotas": { "type": "map<string,int64>" }, "k": { "type": "int64" } },
              "params": { "quotas": { "s": 100 }, "k": 100 },
              "nodes": {
                "recall": { "order": 100, "op": "ServiceSource@1", "config": { "service": "s", "limit_param": "quotas.s" } },
                {{string.Join(",\n", nodes.Select(n => $"\"{n.Name}\": {n.Node}"))}} },
              "output": { "limit_param": "k", "columns": {} } }
            """);
        Write(root, "fixtures/ids.json", "{ \"items\": [" + string.Join(", ", Items.Select(i => i.Id)) + "] }");
        Write(root, "fixtures/items.json", "{ " + string.Join(", ", Items.Select(i =>
            $"\"{i.Id}\": {{ \"author\": {Json(i.Author)}, \"category\": \"{i.Category}\", \"ad\": {(i.Ad ? "true" : "false")}, \"pin\": {Json(i.Pin)} }}")) + " }");
        return root;
    }

    private static PlanCompilation CompileAt(string root)
    {
        var diagnostics = new DiagnosticBag();
        var request = ConfigWorkspace.Load(root, diagnostics).CreateCompileRequest("p", "local", diagnostics);
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Items));
        return PlanCompiler.Compile(request!, new PlanEnvironment { BaseDirectory = root });
    }

    private static string Json(long? value) => value is null ? "null" : value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static void Write(string root, string path, string content)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}
