using StrataRec.Artifacts.Model;
using StrataRec.Core.Values;
using StrataRec.Experiments.Compilation;
using StrataRec.Hosting;
using StrataRec.Hosting.Replay;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Planning;

namespace StrataRec.IntegrationTests;

/// <summary>
/// <c>PipelineJoin@1</c>: pipeline <c>page</c> has three rows (the popular list's first: 5, 8, 11), each with a bid of
/// half its key, and passes the rows its <c>where</c> holds for to <c>ad_scoring</c>, which appends them with
/// <c>ListSource@1</c>, scores each twice its bid, and drops 5.
/// </summary>
public sealed class PipelineJoinEndToEndTests
{
    private const string AdScoring = """
        {
          "pipeline_id": "ad_scoring",
          "entity_key_type": "int64",
          "request_schema": { "user_id": { "type": "int64?" }, "country": { "type": "string?" },
                              "ad_ids": { "type": "list<int64>" }, "ad_bids": { "type": "list<float64>" }, "ad_kinds": { "type": "list<string>" },
                              "slot": { "type": "string" }, "flags": { "type": "list<bool>?" },
                              "more_ids": { "type": "list<int64>?" }, "most_ids": { "type": "list<int64>?" },
                              "bids32": { "type": "list<float32>?" } },
          "columns": { "score": { "type": "float64", "default": 0.0 } },
          "param_schema": { "top_k": { "type": "int64", "min": 1, "max": 100 } },
          "params": { "top_k": 50 },
          "nodes": {
            "given": { "order": 100, "op": "ListSource@1",
                       "config": { "ids": "ctx.request.ad_ids", "max_items": 100, "rank_col": "given.rank",
                                   "values": { "bid": "ctx.request.ad_bids", "kind": "ctx.request.ad_kinds" } } },
            "score": { "order": 200, "op": "ExpressionScorer@1", "config": { "output_col": "score", "expr": "(col.bid ?? 0.0) * 2.0" } },
            "drop": { "order": 300, "op": "ExpressionFilter@1", "config": { "predicate": "col.entity_id != 5" } }
          },
          "output": { "limit_param": "top_k", "columns": { "score": "col.score", "position": "col.given.rank", "slot": "ctx.request.slot", "kind": "col.kind",
                                                       "sent": "ctx.request.ad_ids" } }
        }
        """;

    private const string Page = """
        {
          "pipeline_id": "page",
          "entity_key_type": "int64",
          "request_schema": { "user_id": { "type": "int64?" }, "country": { "type": "string?" } },
          "columns": { "bid": { "type": "float32", "default": 0.0 }, "ad_score": { "type": "float64?" }, "ad_position": { "type": "int64?" },
                       "ad_slot": { "type": "string?" }, "ad_kind": { "type": "string?" }, "ad_sent": { "type": "list<float32>?" },
                       "bid32": { "type": "float32?" } },
          "param_schema": { "recall_quotas": { "type": "map<string,int64>", "min": 0, "max": 1000 }, "top_k": { "type": "int64", "min": 1, "max": 100 } },
          "params": { "recall_quotas": { "popular": 3 }, "top_k": 50 },
          "nodes": {
            "recall": { "order": 100, "op": "ServiceSource@1", "config": { "service": "popular", "limit_param": "recall_quotas.popular" } },
            "bid": { "order": 200, "op": "ExpressionScorer@1", "config": { "output_col": "bid", "expr": "col.entity_id / 2.0" } },
            "ads": { "order": 300, "op": "PipelineJoin@1", "where": "WHERE", "on_failure": "ON_FAILURE", "config": { CONFIG } }
          },
          "output": { "limit_param": "top_k",
                      "columns": { "score": "col.ad_score ?? -1.0", "position": "col.ad_position ?? -1", "slot": "col.ad_slot ?? ''", "kind": "col.ad_kind ?? ''",
                                  "sent": "col.ad_sent" } }
        }
        """;

    internal const string Config = """
        "pipeline": "ad_scoring", "inputs": { "ad_ids": "col.entity_id", "ad_bids": "col.bid", "ad_kinds": "col.item.category", "slot": "'feed'" },
        "columns": { "ad_score": "score", "ad_position": "position", "ad_slot": "slot", "ad_kind": "kind", "ad_sent": "sent" }
        """;

    internal static HomeFeedTestHost Host(string config = Config, string where = "col.entity_id != 8", string onFailure = "fail_request", string adScoring = AdScoring) =>
        HomeFeedTestHost.LoadModified(root =>
        {
            File.WriteAllText(Path.Combine(root, "pipelines", "ad_scoring.jsonc"), adScoring);
            File.WriteAllText(Path.Combine(root, "pipelines", "page.jsonc"), Page
                .Replace("CONFIG", config, StringComparison.Ordinal).Replace("WHERE", where, StringComparison.Ordinal)
                .Replace("ON_FAILURE", onFailure, StringComparison.Ordinal));
            foreach (var id in new[] { "page", "ad_scoring" })
            {
                File.WriteAllText(Path.Combine(root, "releases", id + ".local.jsonc"), PipelineCallEndToEndTests.Releases.Replace("PIPELINE", id, StringComparison.Ordinal));
                File.WriteAllText(Path.Combine(root, "experiments", "exp_" + id + ".jsonc"), PipelineCallEndToEndTests.Experiments.Replace("PIPELINE", id, StringComparison.Ordinal));
            }
        });

    internal static RecEngine Engine(HomeFeedTestHost host, params string[] pipelines)
    {
        var engine = new RecEngine(new PlanEnvironment { BaseDirectory = host.Root });
        foreach (var id in pipelines.Length == 0 ? ["ad_scoring", "page"] : pipelines)
        {
            var diagnostics = new DiagnosticBag();
            var request = host.Workspace.CreateCompileRequest(id, "local", diagnostics);
            Assert.True(request is not null, string.Join("\n", diagnostics.Items));
            var load = engine.Load(request!);
            Assert.True(load.Applied, string.Join("\n", load.Diagnostics));
        }

        return engine;
    }

    internal static RecRequest Request(DebugOptions? debug = null) => new()
    {
        PipelineId = "page",
        RequestId = "req-ads",
        Inputs = new RequestInputs().Set("user_id", 1001),
        Assignment = [],
        Deadline = HomeFeedTestHost.Deadline,
        TimeMs = 1_767_225_600_000,
        Debug = debug ?? new DebugOptions { Trace = true },
    };

    private static (long Id, double Score, long Position, string Slot, string Kind)[] Rows(RecResult result) => result.Items
        .Select(i => (i.Id.Int64Value, i.Columns["score"].AsFloat64(), i.Columns["position"].AsInt64(), i.Columns["slot"].AsString(), i.Columns["kind"].AsString()))
        .ToArray();

    [Fact]
    public async Task TheRowsOfWhere_GoInRankOrder_InOneCall_AndGetWhatThePipelineReturnsForThem()
    {
        var page = await Engine(Host()).ExecuteAsync(Request(), TestContext.Current.CancellationToken);

        Assert.True(page.Succeeded, page.Error);
        Assert.Equal([(5L, -1.0, -1L, "", ""), (8, -1, -1, "", ""), (11, 11, 2, "feed", "music")], Rows(page)); // 5 was sent first, and dropped there
        Assert.Equal(["page/ads#0"], page.Calls!.Select(c => c.CalledBy));
        var sent = page.Items.Single(i => i.Id.Int64Value == 11).Columns["sent"]; // the callee's list<int64>, held as list<float32>
        Assert.True(sent.IsFloat32List);
        Assert.Equal([5.0, 11.0], sent.AsFloat64List().ToArray());
        Assert.All(page.Items.Where(i => i.Id.Int64Value != 11), i => Assert.True(i.Columns["sent"].IsMissing));
    }

    [Fact]
    public async Task WithNoRowsToPass_NothingIsCalled()
    {
        var page = await Engine(Host(where: "col.entity_id > 99")).ExecuteAsync(Request(), TestContext.Current.CancellationToken);

        Assert.True(page.Succeeded, page.Error);
        Assert.All(Rows(page), row => Assert.Equal(-1.0, row.Score));
        Assert.Empty(page.Calls ?? []);
        Assert.Equal(NodeOutcomeKind.Succeeded, page.Trace!.Single(n => n.NodeId == "ads").Kind);
    }

    [Theory]
    [InlineData("fail_request")]
    [InlineData("skip")]
    public async Task AFailedCall_FailsTheNode(string onFailure)
    {
        var page = await Engine(Host(onFailure: onFailure), "page").ExecuteAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal(onFailure == "skip", page.Succeeded);
        if (page.Succeeded)
        {
            Assert.All(Rows(page), row => Assert.Equal(-1.0, row.Score));
            Assert.Contains("not served", page.Trace!.Single(n => n.NodeId == "ads").Detail);
        }
        else
        {
            Assert.Contains("node 'ads' failed", page.Error);
        }
    }

    [Fact]
    public async Task ARecordedPage_ReplaysFromItsBundle()
    {
        var host = Host();
        var ct = TestContext.Current.CancellationToken;
        var recorded = await Engine(host).ExecuteAsync(Request(new DebugOptions { Record = true, Trace = true }), ct);
        Assert.True(recorded.Succeeded, recorded.Error);

        var outcome = await Engine(host, "page").ReplayAsync(ReplayBundleFile.Parse(ReplayBundleFile.Serialize(recorded.Recording!)), cancellationToken: ct);

        Assert.Empty(outcome.Report.Gaps);
        Assert.True(outcome.Report.Diff.Identical, ReplayTests.Describe(outcome.Report));
        Assert.Equal(Rows(recorded), Rows(outcome.Result));
    }

    [Theory]
    [InlineData("\"ad_bids\": \"col.bid\"", "\"ad_bids\": \"col.ad_score\"", "PIPELINE_CALL_INPUT", "/nodes/ads/config/inputs/ad_bids")]
    [InlineData("\"ad_bids\": \"col.bid\"", "\"ad_bids\": \"col.entity_id > 0\"", "PIPELINE_CALL_INPUT", "/nodes/ads/config/inputs/ad_bids")]
    [InlineData("\"ad_bids\": \"col.bid\"", "\"ad_bids\": \"col.item.embedding\"", "PIPELINE_CALL_INPUT", "/nodes/ads/config/inputs/ad_bids")]
    [InlineData("\"slot\": \"'feed'\"", "\"slot\": \"col.entity_id\"", "PIPELINE_CALL_INPUT", "/nodes/ads/config/inputs/slot")]
    [InlineData("\"ad_score\": \"score\"", "\"bid\": \"score\"", "COLUMN_TYPE_MISMATCH", "/nodes/ads/config/columns/bid")]
    [InlineData("\"ad_score\": \"score\"", "\"ad_score\": \"scores\"", "PIPELINE_CALL_OUTPUT", "/nodes/ads/config/columns/ad_score")]
    [InlineData("\"ad_score\": \"score\"", "\"ad_score\": \"slot\"", "PIPELINE_CALL_OUTPUT", "/nodes/ads/config/columns/ad_score")]
    [InlineData("\"pipeline\": \"ad_scoring\"", "\"pipeline\": \"ad_score\"", "PIPELINE_CALL_UNKNOWN", "/nodes/ads/config/pipeline")]
    [InlineData("\"columns\": { \"ad_score\": \"score\", \"ad_position\": \"position\", \"ad_slot\": \"slot\", \"ad_kind\": \"kind\", \"ad_sent\": \"sent\" }", "\"columns\": { }", "PIPELINE_JOIN_CONFIG",
        "/nodes/ads/config/columns")]
    public void ACallThatDoesNotFit_IsRefusedWhereItIsWritten(string from, string to, string code, string pointer)
    {
        Assert.Contains(from, Config, StringComparison.Ordinal);

        var errors = Errors(Host(Config.Replace(from, to, StringComparison.Ordinal)));

        Assert.True(errors.Count == 1, string.Join("\n", errors));
        Assert.Equal((code, pointer), (errors[0].Code, errors[0].Pointer));
    }

    [Theory]
    [InlineData("\"ad_ids\": \"col.entity_id\"", "\"ad_ids\": \"X\"", "col.ad_position")]
    [InlineData("\"ad_bids\": \"col.bid\"", "\"ad_bids\": \"X\"", "col.ad_score")]
    [InlineData("\"ad_kinds\": \"col.item.category\"", "\"ad_kinds\": \"X\"", "col.ad_slot")]
    [InlineData("\"ad_bids\": \"col.bid\"", "\"ad_bids\": \"X\"", "col.bid32")] // '??' widens it to float64, which ad_bids takes
    [InlineData("\"slot\": \"'feed'\"", "\"slot\": \"'feed'\", \"flags\": \"X\"", "col.ad_score > 0.0")]
    public void AnInputThatMayBeMissing_IsRefused_WithADefaultOfItsType(string from, string to, string expression)
    {
        Assert.Contains(from, Config, StringComparison.Ordinal);
        string With(string value) => Config.Replace(from, to.Replace("X", value, StringComparison.Ordinal), StringComparison.Ordinal);

        var error = Assert.Single(Errors(Host(With(expression))));
        Assert.Equal("PIPELINE_CALL_INPUT", error.Code);
        var example = (error.Hint ?? "").Split("such as ")[^1].Split(',')[0];

        Assert.Empty(Errors(Host(With($"({expression}) ?? {example}"))));
    }

    [Fact]
    public void ANarrowInputThatMayBeMissing_IsPassedFromAColumnOfItsWidth()
    {
        string With(string value) => Config.Replace("\"slot\": \"'feed'\"", $"\"slot\": \"'feed'\", \"bids32\": \"{value}\"", StringComparison.Ordinal);

        var error = Assert.Single(Errors(Host(With("col.bid32"))));
        Assert.Contains("write it into a column declared float32", error.Hint, StringComparison.Ordinal);
        Assert.Equal("PIPELINE_CALL_INPUT", Assert.Single(Errors(Host(With("col.bid32 ?? 0.0")))).Code); // float64 elements
        Assert.Empty(Errors(Host(With("col.bid")))); // a float32 column
    }

    [Fact]
    public void APipelineOfOtherKeys_IsRefused_ForItsRowsAreWrittenBackByKey()
    {
        var host = Host(adScoring: AdScoring
            .Replace("\"entity_key_type\": \"int64\"", "\"entity_key_type\": \"string\"", StringComparison.Ordinal)
            .Replace("\"ad_ids\": { \"type\": \"list<int64>\" }", "\"ad_ids\": { \"type\": \"list<string>\" }", StringComparison.Ordinal)
            .Replace("col.entity_id != 5", "col.entity_id != '5'", StringComparison.Ordinal));

        Assert.Contains(Errors(host), e => (e.Code, e.Pointer) == ("PIPELINE_CALL_KEY_TYPE", "/nodes/ads/config/pipeline"));
    }

    private static List<ConfigDiagnostic> Errors(HomeFeedTestHost host)
    {
        var diagnostics = new DiagnosticBag();
        var compilation = PlanCompiler.Compile(host.Workspace.CreateCompileRequest("page", "local", diagnostics)!, host.Environment);
        return compilation.Diagnostics.Where(d => d.IsError).ToList();
    }
}

/// <summary>
/// <c>PipelineJoin@1</c> with <c>key</c>: pipeline <c>items</c> appends 101, 102, 103, 7, 9 by authors 7, 7, 9, 3, 7 (or
/// a7, a7, a9, a3, a7), then 104 without one; <c>authors</c> appends the authors it is given, rates each twice the value
/// passed for it, and drops author 3.
/// </summary>
public sealed class PipelineJoinByKeyTests
{
    private const string Authors = """
        {
          "pipeline_id": "authors",
          "entity_key_type": "KEY_TYPE",
          "request_schema": { "user_id": { "type": "int64?" }, "country": { "type": "string?" },
                              "author_ids": { "type": "list<KEY_TYPE>" }, "best": { "type": "list<float64>" } },
          "columns": { "quality": { "type": "float64", "default": 0.0 } },
          "param_schema": { "top_k": { "type": "int64", "min": 1, "max": 100 } },
          "params": { "top_k": 50 },
          "nodes": {
            "given": { "order": 100, "op": "ListSource@1", "config": { "ids": "ctx.request.author_ids", "max_items": 100, "values": { "best": "ctx.request.best" } } },
            "quality": { "order": 200, "op": "ExpressionScorer@1", "config": { "output_col": "quality", "expr": "(col.best ?? 0.0) * 2.0" } },
            "drop": { "order": 300, "op": "ExpressionFilter@1", "config": { "predicate": "col.entity_id != DROPPED" } }
          },
          "output": { "limit_param": "top_k", "columns": { "quality": "col.quality", "sent": "ctx.request.author_ids" } }
        }
        """;

    private const string Items = """
        {
          "pipeline_id": "items",
          "entity_key_type": "int64",
          "request_schema": { "user_id": { "type": "int64?" }, "country": { "type": "string?" } },
          "columns": { "author_quality": { "type": "float64?" }, "author_sent": { "type": "list<KEY_TYPE>?" } },
          "param_schema": { "top_k": { "type": "int64", "min": 1, "max": 100 } },
          "params": { "top_k": 50 },
          "nodes": {
            "given": { "order": 100, "op": "ListSource@1", "config": { "ids": "[101, 102, 103, 7, 9]", "max_items": 10,
                       "values": { "author": "[7, 7, 9, 3, 7]", "author_name": "['a7', 'a7', 'a9', 'a3', 'a7']" } } },
            "more": { "order": 110, "op": "ListSource@1", "config": { "ids": "[104]", "max_items": 10 } },
            "authors": { "order": 200, "op": "PipelineJoin@1", "where": "WHERE", "config": { CONFIG } }
          },
          "output": { "limit_param": "top_k", "columns": { "quality": "col.author_quality ?? -1.0", "sent": "col.author_sent" } }
        }
        """;

    private const string Config = """
        "pipeline": "authors", "key": "KEY", "key_input": "author_ids", "inputs": { "best": "double(col.entity_id)" },
        "columns": { "author_quality": "quality", "author_sent": "sent" }
        """;

    internal static HomeFeedTestHost Host(
        string keyType, string config = Config, string where = "col.entity_id > 0", string? calleeKeyType = null,
        Func<string, string>? authors = null, Func<string, string>? items = null) =>
        HomeFeedTestHost.LoadModified(root =>
        {
            var callee = calleeKeyType ?? keyType;
            File.WriteAllText(Path.Combine(root, "pipelines", "authors.jsonc"), (authors?.Invoke(Authors) ?? Authors)
                .Replace("KEY_TYPE", callee, StringComparison.Ordinal).Replace("DROPPED", callee == "string" ? "'a3'" : "3", StringComparison.Ordinal));
            File.WriteAllText(Path.Combine(root, "pipelines", "items.jsonc"), (items?.Invoke(Items) ?? Items)
                .Replace("CONFIG", config, StringComparison.Ordinal).Replace("WHERE", where, StringComparison.Ordinal)
                .Replace("KEY_TYPE", callee, StringComparison.Ordinal)
                .Replace("KEY", keyType == "string" ? "col.author_name" : "col.author", StringComparison.Ordinal));
            foreach (var id in new[] { "items", "authors" })
            {
                File.WriteAllText(Path.Combine(root, "releases", id + ".local.jsonc"), PipelineCallEndToEndTests.Releases.Replace("PIPELINE", id, StringComparison.Ordinal));
                File.WriteAllText(Path.Combine(root, "experiments", "exp_" + id + ".jsonc"), PipelineCallEndToEndTests.Experiments.Replace("PIPELINE", id, StringComparison.Ordinal));
            }
        });

    private static async Task<RecResult> Run(HomeFeedTestHost host)
    {
        var result = await Engine(host).ExecuteAsync(Request(trace: true), TestContext.Current.CancellationToken);
        Assert.True(result.Succeeded, result.Error);
        return result;
    }

    internal static RecEngine Engine(HomeFeedTestHost host)
    {
        var engine = new RecEngine(new PlanEnvironment { BaseDirectory = host.Root });
        foreach (var id in new[] { "authors", "items" })
        {
            var diagnostics = new DiagnosticBag();
            var request = host.Workspace.CreateCompileRequest(id, "local", diagnostics);
            Assert.True(request is not null, string.Join("\n", diagnostics.Items));
            var load = engine.Load(request!);
            Assert.True(load.Applied, string.Join("\n", load.Diagnostics));
        }

        return engine;
    }

    internal static RecRequest Request(bool trace) => new()
    {
        PipelineId = "items", RequestId = "req-authors", Inputs = new RequestInputs(), Assignment = [], Deadline = HomeFeedTestHost.Deadline,
        TimeMs = 1_767_225_600_000, Debug = trace ? new DebugOptions { Trace = true } : null,
    };

    [Theory]
    [InlineData("int64", "7,9,3")]
    [InlineData("string", "a7,a9,a3")]
    public async Task EachKeyGoesOnce_WithItsFirstRowsValues_AndEveryRowOfItGetsWhatItGot(string keyType, string sent)
    {
        var items = await Run(Host(keyType));

        // 7 is author 3's, whom the pipeline drops, and not author 7; 104 has no author, and 9 is author 7's
        Assert.Equal([(101L, 202.0), (102, 202), (103, 206), (7, -1), (9, 202), (104, -1)],
            items.Items.Select(i => (i.Id.Int64Value, i.Columns["quality"].AsFloat64())));
        var list = items.Items[0].Columns["sent"];
        Assert.Equal(sent, keyType == "string" ? string.Join(",", list.AsStringList().ToArray()) : string.Join(",", list.AsInt64List().ToArray()));
        Assert.Single(items.Calls!);
    }

    [Fact]
    public async Task WithNoKeyOnTheRows_NothingIsCalled()
    {
        var items = await Run(Host("int64", where: "col.entity_id == 104"));

        Assert.All(items.Items, i => Assert.Equal(-1.0, i.Columns["quality"].AsFloat64()));
        Assert.Empty(items.Calls ?? []);
    }

    [Theory]
    [InlineData("\"key_input\": \"author_ids\", ", "", "PIPELINE_JOIN_CONFIG", "/nodes/authors/config/key")]
    [InlineData("\"key\": \"KEY\", ", "", "PIPELINE_JOIN_CONFIG", "/nodes/authors/config/key_input")]
    [InlineData("\"key\": \"KEY\"", "\"key\": \"col.author * 1.0\"", "PIPELINE_JOIN_CONFIG", "/nodes/authors/config/key")]
    [InlineData("\"best\": \"double(col.entity_id)\"", "\"best\": \"double(col.entity_id)\", \"author_ids\": \"col.entity_id\"", "PIPELINE_CALL_INPUT",
        "/nodes/authors/config/inputs/author_ids")]
    public void AKeyThatDoesNotFit_IsRefusedWhereItIsWritten(string from, string to, string code, string pointer)
    {
        Assert.Contains(from, Config, StringComparison.Ordinal);

        var error = Assert.Single(Errors(Host("int64", Config.Replace(from, to, StringComparison.Ordinal))));

        Assert.Equal((code, pointer), (error.Code, error.Pointer));
    }

    [Fact]
    public void APipelineOfOtherKeys_IsRefused_AtTheKey()
    {
        var error = Assert.Single(Errors(Host("int64", calleeKeyType: "string")), e => e.Code == "PIPELINE_CALL_KEY_TYPE");

        Assert.Equal("/nodes/authors/config/key", error.Pointer);
    }

    /// <summary>A key input of a type the keys convert to: floats would merge keys, which a pipeline matches rows by exactly.</summary>
    [Theory]
    [InlineData("list<float32>")]
    [InlineData("list<float64>")]
    [InlineData("list<int32>")]
    public void AKeyInputOfAnotherType_IsRefusedAtKeyInput(string declared)
    {
        var host = Host("int64", authors: FloatAuthorIds(declared));

        var error = Assert.Single(Errors(host), e => e.Pointer == "/nodes/authors/config/key_input");

        Assert.Equal("PIPELINE_CALL_INPUT", error.Code);
        Assert.Contains("list<int64>", error.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AKeyInputOfAnotherType_FailsTheCall_WhenItIsCheckedThen()
    {
        var host = Host("int64", authors: FloatAuthorIds("list<float32>"));
        var engine = new RecEngine(new PlanEnvironment { BaseDirectory = host.Root });
        var diagnostics = new DiagnosticBag();
        Assert.True(engine.Load(host.Workspace.CreateCompileRequest("authors", "local", diagnostics)!).Applied, string.Join("\n", diagnostics.Items));
        var items = host.Workspace.CreateCompileRequest("items", "local", diagnostics)!;
        var load = engine.Load(new PlanCompileRequest
        {
            Pipeline = items.Pipeline, Catalog = items.Catalog, Bindings = items.Bindings, Tables = items.Tables, Policy = items.Policy, Experiments = items.Experiments,
        }); // without the workspace's pipelines: the call is checked when it is made
        Assert.True(load.Applied, string.Join("\n", load.Diagnostics));

        var result = await engine.ExecuteAsync(Request(trace: false), TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("input 'author_ids'", result.Error, StringComparison.Ordinal);
    }

    /// <summary>The pipeline declares its key input <paramref name="declared"/>, and appends fixed rows instead of it.</summary>
    private static Func<string, string> FloatAuthorIds(string declared) => authors => authors
        .Replace("\"author_ids\": { \"type\": \"list<KEY_TYPE>\" }", $"\"author_ids\": {{ \"type\": \"{declared}\" }}", StringComparison.Ordinal)
        .Replace("\"ids\": \"ctx.request.author_ids\"", "\"ids\": \"[7, 9, 3]\"", StringComparison.Ordinal)
        .Replace("\"sent\": \"ctx.request.author_ids\"", "\"sent\": \"[7, 9, 3]\"", StringComparison.Ordinal);

    internal static List<ConfigDiagnostic> Errors(HomeFeedTestHost host)
    {
        var diagnostics = new DiagnosticBag();
        var compilation = PlanCompiler.Compile(host.Workspace.CreateCompileRequest("items", "local", diagnostics)!, host.Environment);
        return compilation.Diagnostics.Where(d => d.IsError).ToList();
    }
}

/// <summary>Measured with the process's meter: not beside tests that run requests of their own.</summary>
[Collection(ProcessWideListenersCollection.Name)]
public sealed class PipelineJoinMemoryTests
{
    private const string Given = "\"ad_ids\": \"[5, 11]\", \"ad_bids\": \"[1.0, 2.0]\", \"ad_kinds\": \"['a', 'b']\", \"slot\": \"'feed'\"";

    [Theory]
    [InlineData("", ", \"more_ids\": \"col.entity_id\", \"most_ids\": \"col.entity_id\"")] // read from the column's storage
    [InlineData(", \"more_ids\": \"col.entity_id + 1\"", ", \"more_ids\": \"col.entity_id + 1\", \"most_ids\": \"col.entity_id * 2\"")] // one buffer of int64s serves both
    public async Task AnotherInputOfTheRows_RentsNoBufferOfItsOwn(string inputs, string moreInputs)
    {
        Assert.Equal(await Rented(inputs), await Rented(moreInputs));
    }

    /// <summary>One returned list, written into every row of its key, in a column of another element type.</summary>
    [Fact]
    public void OneReturnedRowWrittenIntoManyRows_IsConvertedOnce()
    {
        var small = Allocated(250);
        var large = Allocated(4_000);

        Assert.True(large - small < 4 * 1024, $"250 rows: {small} B per request, 4,000 rows: {large} B per request");
    }

    /// <summary>Every row is author 7's. The pipeline completes synchronously: its nodes have no external calls.</summary>
    private static long Allocated(int rows)
    {
        var ids = string.Join(", ", Enumerable.Range(1, rows));
        var engine = PipelineJoinByKeyTests.Engine(PipelineJoinByKeyTests.Host("int64", items: items => items
            .Replace("\"[101, 102, 103, 7, 9]\", \"max_items\": 10", $"\"[{ids}]\", \"max_items\": {rows}", StringComparison.Ordinal)
            .Replace("\"[7, 7, 9, 3, 7]\"", $"\"[{string.Join(", ", Enumerable.Repeat(7, rows))}]\"", StringComparison.Ordinal)
            .Replace("\"['a7', 'a7', 'a9', 'a3', 'a7']\"", $"\"[{string.Join(", ", Enumerable.Repeat("'a7'", rows))}]\"", StringComparison.Ordinal)
            .Replace("list<KEY_TYPE>?", "list<float64>?", StringComparison.Ordinal)));
        var request = PipelineJoinByKeyTests.Request(trace: false);
        for (var i = 0; i < 3; i++)
        {
            var warm = engine.ExecuteAsync(request).AsTask().GetAwaiter().GetResult();
            Assert.True(warm.Succeeded, warm.Error);
            Assert.Equal([7.0], warm.Items[0].Columns["sent"].AsFloat64List().ToArray());
        }

        var best = long.MaxValue;
        for (var round = 0; round < 3; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var pending = engine.ExecuteAsync(request);
            var completed = pending.IsCompletedSuccessfully;
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(completed, "the request did not complete synchronously; its allocations would be missed");
            Assert.True(pending.Result.Succeeded, pending.Result.Error);
            best = Math.Min(best, allocated);
        }

        return best;
    }

    private static async Task<double> Rented(string inputs)
    {
        const string rowInputs = "\"ad_ids\": \"col.entity_id\", \"ad_bids\": \"col.bid\", \"ad_kinds\": \"col.item.category\", \"slot\": \"'feed'\"";
        Assert.Contains(rowInputs, PipelineJoinEndToEndTests.Config, StringComparison.Ordinal);
        var config = PipelineJoinEndToEndTests.Config.Replace(rowInputs, Given + inputs, StringComparison.Ordinal);
        var engine = PipelineJoinEndToEndTests.Engine(PipelineJoinEndToEndTests.Host(config));
        using var capture = new MetricCapture();
        var page = await engine.ExecuteAsync(PipelineJoinEndToEndTests.Request(), TestContext.Current.CancellationToken);
        Assert.True(page.Succeeded, page.Error);

        return Assert.Single(capture.Of(StrataRec.Core.Diagnostics.StrataRecMetrics.Names.RequestMemoryRented),
            m => (string?)m.Tags[StrataRec.Core.Diagnostics.StrataRecTags.Pipeline] == "page").Value;
    }
}
