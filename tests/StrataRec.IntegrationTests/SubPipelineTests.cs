using System.Text.Json.Nodes;
using StrataRec.Artifacts.Model;
using StrataRec.Core.Values;
using StrataRec.Experiments.Compilation;
using StrataRec.Hosting;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Planning;

namespace StrataRec.IntegrationTests;

/// <summary>
/// Pipeline <c>page</c> appends the rows of its sub-pipelines: <c>organic</c> (1, 2, 3, scored by their key times the
/// shared parameter <c>boost</c>, with a tap of its own) and <c>ads</c> (11, 12, bid their key plus an input of its own,
/// <c>slots</c>). Its experiment's arm <c>boosted</c> sets <c>boost</c>, which only <c>organic</c> reads, and <c>rich</c>
/// patches a node of <c>ads</c>.
/// </summary>
public sealed class SubPipelineTests
{
    private const string Page = """
        {
          "pipeline_id": "page",
          "entity_key_type": "int64",
          "request_schema": { "user_id": { "type": "int64?" }, "country": { "type": "string?" } },
          "columns": { "is_ad": { "type": "bool?" }, "ad.bid": { "type": "float64?" }, "organic.score": { "type": "float64?" } },
          "param_schema": { "top_k": { "type": "int64", "min": 1, "max": 100 }, "boost": { "type": "float64", "min": 0.0, "max": 100.0 } },
          "params": { "top_k": 50, "boost": 1.0 },
          "funnel_groups": { "all": { "key": ["ctx.request.id"], "rate": 1.0 } },
          "pipelines": {
            "organic": {
              "columns": { "score": { "type": "float64", "default": 0.0 } },
              "nodes": {
                "given": { "order": 100, "op": "ListSource@1", "config": { "ids": "[1, 2, 3]", "max_items": 10 } },
                "score": { "order": 200, "op": "ExpressionScorer@1", "config": { "output_col": "score", "expr": "double(col.entity_id) * param.boost" } }
              },
              "log_taps": { "scored": { "group": "all", "attach": { "after": "score" }, "columns": { "score": "col.score" } } },
              "output": { "limit_param": "top_k", "columns": { "score": "col.score" } }
            },
            "ads": {
              "request_schema": { "slots": { "type": "int64" } },
              "columns": { "bid": { "type": "float64", "default": 0.0 } },
              "nodes": {
                "given": { "order": 100, "op": "ListSource@1", "config": { "ids": "[11, 12]", "max_items": 10 } },
                "bid": { "order": 200, "op": "ExpressionScorer@1", "config": { "output_col": "bid", "expr": "double(col.entity_id + ctx.request.slots)" } }
              },
              "output": { "limit_param": "top_k", "columns": { "bid": "col.bid" } }
            }
          },
          "nodes": {
            "organic": { "order": 100, "op": "PipelineSource@1", "config": { "pipeline": "organic", "limit_param": "top_k", "columns": { "organic.score": "score" } } },
            "ads": { "order": 200, "op": "PipelineSource@1",
                     "config": { "pipeline": "ads", "limit_param": "top_k", "inputs": { "slots": "2" }, "columns": { "ad.bid": "bid" }, "mark": "is_ad" } }
          },
          "log_taps": { "served": { "group": "all", "attach": { "output": true }, "columns": { "organic": "col.organic.score" } } },
          "output": { "limit_param": "top_k", "columns": { "organic": "col.organic.score", "bid": "col.ad.bid", "ad": "col.is_ad ?? false" } }
        }
        """;

    private const string Experiment = """
        { "experiment_id": "exp_page", "pipeline_id": "page", "owner": "team", "description": "Boosts and bids.", "expires_at": "2099-12-31",
          "arms": {
            "control": {},
            "boosted": { "params": { "boost": 2.0 } },
            "rich": { "pipelines": { "ads": { "nodes": { "bid": { "config": { "expr": "double(col.entity_id + ctx.request.slots) * 10.0" } } } } } }
          } }
        """;

    internal static HomeFeedTestHost Host(Func<string, string>? page = null, Func<string, string>? experiment = null, Action<string>? more = null) =>
        HomeFeedTestHost.LoadModified(root =>
        {
            File.WriteAllText(Path.Combine(root, "pipelines", "page.jsonc"), page?.Invoke(Page) ?? Page);
            File.WriteAllText(Path.Combine(root, "releases", "page.local.jsonc"), PipelineCallEndToEndTests.Releases.Replace("PIPELINE", "page", StringComparison.Ordinal));
            File.WriteAllText(Path.Combine(root, "experiments", "exp_page.jsonc"), experiment?.Invoke(Experiment) ?? Experiment);
            more?.Invoke(root);
        });

    internal static RecEngine Engine(HomeFeedTestHost host)
    {
        var diagnostics = new DiagnosticBag();
        var request = host.Workspace.CreateCompileRequest("page", "local", diagnostics);
        Assert.True(request is not null, string.Join("\n", diagnostics.Items));
        var engine = new RecEngine(new PlanEnvironment { BaseDirectory = host.Root });
        var load = engine.Load(request!);
        Assert.True(load.Applied, string.Join("\n", load.Diagnostics));
        return engine;
    }

    internal static RecRequest Request(string arm, bool captureLogs = false, string pipelineId = "page") => new()
    {
        PipelineId = pipelineId,
        RequestId = "req-page",
        Inputs = new RequestInputs().Set("user_id", 1001),
        Assignment = ["exp_page/" + arm],
        Deadline = HomeFeedTestHost.Deadline,
        TimeMs = 1_767_225_600_000,
        Debug = captureLogs ? new DebugOptions { CaptureLogs = true, Trace = true } : new DebugOptions { Trace = true },
    };

    private static async Task<RecResult> Run(RecEngine engine, string arm, bool captureLogs = false)
    {
        var result = await engine.ExecuteAsync(Request(arm, captureLogs), TestContext.Current.CancellationToken);
        Assert.True(result.Succeeded, result.Error);
        return result;
    }

    private static List<(long Id, double? Organic, double? Bid)> Rows(RecResult result) =>
        result.Items.Select(i => (i.Id.Int64Value, Value(i.Columns["organic"]), Value(i.Columns["bid"]))).ToList();

    private static double? Value(ScalarValue value) => value.IsMissing ? null : value.AsFloat64();

    [Theory]
    [InlineData("control", 1.0, 1.0)]
    [InlineData("boosted", 2.0, 1.0)]
    [InlineData("rich", 1.0, 10.0)]
    public async Task ThePipelineRunsItsSubPipelines_InItsArms_WithItsInputsAndParameters(string arm, double boost, double rich)
    {
        var result = await Run(Engine(Host()), arm);

        Assert.Equal([(1L, 1 * boost, null), (2, 2 * boost, null), (3, 3 * boost, null), (11, null, 13 * rich), (12, null, 14 * rich)], Rows(result));
        Assert.Equal(["exp_page/" + arm], result.Experiments.Assigned);
    }

    [Fact]
    public async Task WhatASubPipelineTriggers_IsThePipelinesRuns_AndItsTapsLogWithThePipelines()
    {
        var result = await Run(Engine(Host()), "boosted", captureLogs: true);

        Assert.Equal(["exp_page"], result.Experiments.Triggered); // only organic reads boost
        var batches = result.LogBatches!;
        Assert.Equal(["$experiments", "organic/scored", "served"], batches.Select(b => b.TapId).Order(StringComparer.Ordinal));
        Assert.All(batches, b => Assert.Equal("page|exp_page/boosted|exp_page", $"{b.PipelineId}|{string.Join(",", b.AssignedArms)}|{string.Join(",", b.TriggeredExperiments)}"));
        var scored = Assert.Single(batches, b => b.TapId == "organic/scored");
        Assert.Equal("page/organic#0", scored.CalledBy);
        Assert.Equal("succeeded", scored.NodeOutcomes["score"]);
        Assert.Null(Assert.Single(batches, b => b.TapId == "served").CalledBy);
    }

    [Fact]
    public async Task ASubPipelineRun_IsInTheTrace_UnderItsPipelinesName()
    {
        var result = await Run(Engine(Host()), "control");

        Assert.Equal([("page/organic#0", "page[organic]", true), ("page/ads#0", "page[ads]", true)],
            result.Calls!.Select(c => (c.CalledBy, c.PipelineId, c.Succeeded)).OrderByDescending(c => c.CalledBy, StringComparer.Ordinal));
    }

    [Fact]
    public async Task AHost_CannotRequestASubPipeline()
    {
        var result = await Engine(Host()).ExecuteAsync(Request("control", pipelineId: "organic"), TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("organic", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"boost\": 2.0 }", "\"boost\": 2.0 }, \"pipelines\": { \"adz\": { \"nodes\": {} } }", "SUB_PIPELINE_UNKNOWN", "experiment:exp_page",
        "/arms/boosted/pipelines/adz")]
    [InlineData("\"boost\": 2.0 }", "\"boost\": 2.0 }, \"pipelines\": { \"ads\": { \"request_schema\": {} } }", "SUB_PIPELINE_PATCH", "experiment:exp_page",
        "/arms/boosted/pipelines/ads/request_schema")]
    [InlineData("\"boost\": 2.0 }", "\"boost\": 2.0 }, \"pipelines\": { \"ads\": null }", "SUB_PIPELINE_PATCH", "experiment:exp_page",
        "/arms/boosted/pipelines/ads")]
    [InlineData("* 10.0\"", "* col.nope\"", "EXPR_UNKNOWN_NAME", "experiment:exp_page", "/arms/rich/pipelines/ads/nodes/bid/config/expr")]
    [InlineData("\"boost\": 2.0 }", "\"boost\": 2.0 }, \"log_taps\": { \"organic/scored\": { \"group\": \"all\", \"attach\": { \"output\": true }, \"columns\": { \"o\": \"col.organic.score\" } } }",
        "SUB_PIPELINE_TAP", "experiment:exp_page", "/arms/boosted/log_taps/organic~1scored")]
    public void AnArmThatDoesNotFitASubPipeline_IsRefusedWhereItIsWritten(string from, string to, string code, string artifact, string pointer)
    {
        Assert.Contains(from, Experiment, StringComparison.Ordinal);

        var error = Assert.Single(Errors(Host(experiment: e => e.Replace(from, to, StringComparison.Ordinal))));

        Assert.Equal((code, artifact, pointer), (error.Code, error.Artifact, error.Pointer));
    }

    [Theory]
    [InlineData("\"expr\": \"double(col.entity_id) * param.boost\"", "\"expr\": \"double(col.entity_id) * param.bost\"", "EXPR_UNKNOWN_NAME",
        "/pipelines/organic/nodes/score/config/expr")]
    [InlineData("\"request_schema\": { \"slots\": { \"type\": \"int64\" } }", "\"request_schema\": { \"slots\": { \"type\": \"int64\" }, \"user_id\": { \"type\": \"int64?\" } }",
        "SUB_PIPELINE_INPUT", "/pipelines/ads/request_schema/user_id")]
    [InlineData("\"inputs\": { \"slots\": \"2\" }, ", "", "PIPELINE_CALL_INPUT", "/nodes/ads/config/pipeline")]
    [InlineData("\"limit_param\": \"top_k\", \"columns\": { \"organic.score\": \"score\" }", "\"limit_param\": \"top_k\", \"columns\": { \"organic.score\": \"score\" }, \"cache\": {}",
        "SUB_PIPELINE_CACHE", "/nodes/organic/config/cache")]
    [InlineData("\"pipelines\": {", "\"pipelines\": { \"bad name\": { \"output\": { \"limit_param\": \"top_k\", \"columns\": {} } },", "BAD_ID", "/pipelines/bad name")]
    [InlineData("\"log_taps\": { \"served\":", "\"log_taps\": { \"organic/scored\":", "SUB_PIPELINE_TAP", "/log_taps/organic~1scored")]
    public void ASubPipelineThatDoesNotCompile_IsRefusedWhereItIsWritten(string from, string to, string code, string pointer)
    {
        Assert.Contains(from, Page, StringComparison.Ordinal);

        var errors = Errors(Host(page: p => p.Replace(from, to, StringComparison.Ordinal)));

        var error = Assert.Single(errors, e => e.Code == code);
        Assert.Equal(("pipeline:page", pointer), (error.Artifact, error.Pointer));
    }

    [Fact]
    public void ASubPipelineNoNodeCalls_IsAWarning()
    {
        var host = Host(page: p => p.Replace("\"pipelines\": {", "\"pipelines\": { \"spare\": { \"output\": { \"limit_param\": \"top_k\", \"columns\": {} } },",
            StringComparison.Ordinal));
        var diagnostics = new DiagnosticBag();

        var compilation = PlanCompiler.Compile(host.Workspace.CreateCompileRequest("page", "local", diagnostics)!, host.Environment);

        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        var warning = Assert.Single(compilation.Diagnostics, d => d.Code == "SUB_PIPELINE_UNUSED");
        Assert.Equal(("pipeline:page", "/pipelines/spare"), (warning.Artifact, warning.Pointer));
    }

    [Fact]
    public void SubPipelinesThatCallEachOther_AreACycle()
    {
        var errors = Errors(Host(page: p => p
            .Replace("\"ids\": \"[11, 12]\", \"max_items\": 10 } },",
                "\"ids\": \"[11, 12]\", \"max_items\": 10 } }, \"more\": { \"order\": 150, \"op\": \"PipelineSource@1\", \"config\": { \"pipeline\": \"organic\", \"limit_param\": \"top_k\" } },",
                StringComparison.Ordinal)
            .Replace("\"ids\": \"[1, 2, 3]\", \"max_items\": 10 } },",
                "\"ids\": \"[1, 2, 3]\", \"max_items\": 10 } }, \"more\": { \"order\": 150, \"op\": \"PipelineSource@1\", \"config\": { \"pipeline\": \"ads\", \"limit_param\": \"top_k\", \"inputs\": { \"slots\": \"1\" } } },",
                StringComparison.Ordinal)));

        Assert.Contains(errors, e => e.Code == "PIPELINE_CALL_CYCLE" && e.Pointer.StartsWith("/pipelines/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASubPipelinesName_IsLookedUpBeforeThePipelinesTheEngineServes()
    {
        var host = Host(more: root =>
        {
            File.WriteAllText(Path.Combine(root, "pipelines", "ads.jsonc"), """
                { "pipeline_id": "ads", "entity_key_type": "int64",
                  "request_schema": { "user_id": { "type": "int64?" }, "country": { "type": "string?" }, "slots": { "type": "int64" } },
                  "param_schema": { "top_k": { "type": "int64", "min": 1, "max": 100 } }, "params": { "top_k": 50 },
                  "nodes": { "given": { "order": 100, "op": "ListSource@1", "config": { "ids": "[21]", "max_items": 10 } } },
                  "output": { "limit_param": "top_k", "columns": { "bid": "100.0" } } }
                """);
            File.WriteAllText(Path.Combine(root, "releases", "ads.local.jsonc"),
                """{ "pipeline_id": "ads", "environment": "local", "catalog": "home_feed", "bindings": "local" }""");
        });
        var engine = Engine(host);
        var diagnostics = new DiagnosticBag();
        var load = engine.Load(host.Workspace.CreateCompileRequest("ads", "local", diagnostics)!);
        Assert.True(load.Applied, string.Join("\n", load.Diagnostics));

        var result = await Run(engine, "control");

        Assert.Equal([1L, 2, 3, 11, 12], result.Items.Select(i => i.Id.Int64Value));
    }

    [Fact]
    public async Task ASubPipelineThatFails_FailsTheCall_AsAPipelineThatFails()
    {
        var host = Host(page: p => p
            .Replace("\"request_schema\": { \"slots\": { \"type\": \"int64\" } }",
                "\"request_schema\": { \"slots\": { \"type\": \"int64\" }, \"bids\": { \"type\": \"list<float64>\" } }", StringComparison.Ordinal)
            .Replace("\"ids\": \"[11, 12]\", \"max_items\": 10", "\"ids\": \"[11, 12]\", \"max_items\": 10, \"values\": { \"given_bid\": \"ctx.request.bids\" }",
                StringComparison.Ordinal)
            .Replace("\"columns\": { \"bid\": { \"type\": \"float64\", \"default\": 0.0 } },",
                "\"columns\": { \"bid\": { \"type\": \"float64\", \"default\": 0.0 }, \"given_bid\": { \"type\": \"float64?\" } },", StringComparison.Ordinal)
            .Replace("\"inputs\": { \"slots\": \"2\" }", "\"inputs\": { \"slots\": \"2\", \"bids\": \"[1.0]\" }", StringComparison.Ordinal)
            .Replace("\"ads\": { \"order\": 200, \"op\": \"PipelineSource@1\",", "\"ads\": { \"order\": 200, \"op\": \"PipelineSource@1\", \"on_failure\": \"skip\",",
                StringComparison.Ordinal));

        var result = await Run(Engine(host), "control");

        Assert.Equal([1L, 2, 3], result.Items.Select(i => i.Id.Int64Value));
        Assert.Contains("sub-pipeline 'page[ads]' failed", result.Trace!.Single(n => n.NodeId == "ads").Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARecordedRequest_Replays_WithItsSubPipelinesAnsweredFromTheRecording()
    {
        var host = Host();
        var engine = Engine(host);
        var ct = TestContext.Current.CancellationToken;
        var request = Request("boosted");
        var recorded = await engine.ExecuteAsync(new RecRequest
        {
            PipelineId = request.PipelineId, RequestId = request.RequestId, Inputs = request.Inputs, Assignment = request.Assignment, Deadline = request.Deadline,
            TimeMs = request.TimeMs, Debug = new DebugOptions { Record = true },
        }, ct);
        Assert.True(recorded.Succeeded, recorded.Error);

        var outcome = await Engine(host).ReplayAsync(StrataRec.Hosting.Replay.ReplayBundleFile.Parse(StrataRec.Hosting.Replay.ReplayBundleFile.Serialize(recorded.Recording!)),
            cancellationToken: ct);

        Assert.True(outcome.Result.Succeeded, outcome.Result.Error);
        Assert.Empty(outcome.Report.Gaps);
        Assert.True(outcome.Report.Diff.Identical, ReplayTests.Describe(outcome.Report));
    }

    [Fact]
    public async Task AConfigOverride_OfAPipelineWithSubPipelines_IsRefused()
    {
        var result = await Engine(Host()).ExecuteAsync(new RecRequest
        {
            PipelineId = "page", RequestId = "req-page", Inputs = new RequestInputs(), Assignment = [], Deadline = HomeFeedTestHost.Deadline,
            Debug = new DebugOptions { ConfigOverride = new System.Text.Json.Nodes.JsonObject { ["params"] = new System.Text.Json.Nodes.JsonObject { ["boost"] = 3.0 } } },
        }, TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Equal(RecErrorKind.InvalidRequest, result.ErrorKind);
        Assert.Contains("sub-pipelines", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AReleaseRequires_WhatItsSubPipelinesUse()
    {
        var host = Host();
        var diagnostics = new DiagnosticBag();
        var request = host.Workspace.CreateCompileRequest("page", "local", diagnostics)!;

        var requirements = PlanCompiler.Requirements(request, host.Environment, diagnostics);

        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Items));
        Assert.Equal(["ExpressionScorer@1", "ListSource@1", "PipelineSource@1"], requirements!.Baseline.Where(r => r.Contains('@')).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("text", "", "sub-pipeline ads, timeline:", "ExpressionScorer@1")]
    [InlineData("text", "exp_page/rich", "sub-pipeline ads, timeline:", "* 10.0")]
    [InlineData("json", "", "\"sub_pipelines\"", "\"organic\"")]
    [InlineData("json", "exp_page/rich", "\"sub_pipelines\"", "* 10.0")]
    public async Task ExplainPlan_ShowsTheSubPipelines_InTheArmsAsked(string format, string arms, string section, string shown)
    {
        var host = Host();
        using var output = new StringWriter();
        using var errors = new StringWriter();

        var exit = await StrataRec.CommandLine.Commands.ExplainPlanCommand.RunAsync(Tool.Environment, host.Root, "local", "page", format,
            arms.Length == 0 ? [] : [arms], output, TestContext.Current.CancellationToken, errors: errors);

        Assert.True(exit == 0, errors.ToString());
        var text = output.ToString();
        Assert.Contains(section, text, StringComparison.Ordinal);
        Assert.Contains(shown, text[text.IndexOf(section, StringComparison.Ordinal)..], StringComparison.Ordinal);
    }

    [Fact]
    public void ADiff_ShowsAChangeInsideASubPipeline_WhereItIs()
    {
        var before = Compiled(Host());
        var after = Compiled(Host(page: p => p.Replace("double(col.entity_id + ctx.request.slots)\"", "double(col.entity_id + ctx.request.slots + 1)\"",
            StringComparison.Ordinal)));

        var diff = StrataRec.Hosting.Plans.PlanDiff.Compare(before, after);

        Assert.Equal(["baseline", "exp_page/boosted", "exp_page/control"], // rich replaces the expression
            diff.Combinations.Where(c => c.Changes.Any(x => x.Pointer == "/pipelines/ads/nodes/bid/config/expr")).Select(c => c.Label));
        Assert.All(diff.Combinations, c => Assert.All(c.Changes, x => Assert.StartsWith("/pipelines/ads/", x.Pointer, StringComparison.Ordinal)));

        static ExecutionPlan Compiled(HomeFeedTestHost host)
        {
            var diagnostics = new DiagnosticBag();
            var compilation = PlanCompiler.Compile(host.Workspace.CreateCompileRequest("page", "local", diagnostics)!, host.Environment);
            Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
            return compilation.Plan!;
        }
    }

    private const string OrganicGiven = "\"given\": { \"order\": 100, \"op\": \"ListSource@1\", \"config\": { \"ids\": \"[1, 2, 3]\", \"max_items\": 10 } },";

    private const string Outer = """
        { "pipeline_id": "outer", "request_schema": { "user_id": { "type": "int64?" }, "country": { "type": "string?" } },
          "param_schema": { "k": { "type": "int64", "min": 1, "max": 10 } }, "params": { "k": 10 },
          "nodes": { "take": { "order": 10, "op": "PipelineSource@1", "config": { "pipeline": "page", "limit_param": "k", "cache": { "ttl_ms": 3600000 } } } },
          "output": { "limit_param": "k", "columns": {} } }
        """;

    /// <summary>Pipeline <c>outer</c> calls <c>page</c> through a cache.</summary>
    private static void CallsPageCached(string root)
    {
        File.WriteAllText(Path.Combine(root, "pipelines", "outer.jsonc"), Outer);
        File.WriteAllText(Path.Combine(root, "releases", "outer.local.jsonc"), """{ "pipeline_id": "outer", "environment": "local", "catalog": "home_feed", "bindings": "local" }""");
        SampleBindings.BindPipeline(root, "page", """{ "cache": { "memory": { "max_bytes": "1MiB" } } }""");
    }

    [Fact]
    public async Task ACachedCallOfThePipeline_Misses_WhenWhatOnlyASubPipelineReadsIsBoundAnew()
    {
        var host = Host(page: p => p.Replace(OrganicGiven,
            "\"given\": { \"order\": 100, \"op\": \"ServiceSource@1\", \"config\": { \"service\": \"popular\", \"limit_param\": \"top_k\" } },", StringComparison.Ordinal),
            more: CallsPageCached);
        await using var rig = new PipelineCallCacheEndToEndTests.Rig(host, pipelines: ["page", "outer"]);
        var warm = await rig.Run("one", pipeline: "outer");
        Assert.True(warm.Succeeded, warm.Error);
        await rig.Cached(1, "page", "outer");
        File.WriteAllText(Path.Combine(host.Root, "fixtures", "changed-rows.json"), """{ "items": [{ "id": 998, "score": 2.0 }, { "id": 999, "score": 1.0 }] }""");
        SampleBindings.RebindService(host.Root, "popular", """{ "client": "memory_list@1", "data_file": "fixtures/changed-rows.json" }""");
        rig.Load("page");

        var direct = await rig.Run("direct", pipeline: "page");
        var called = await rig.Run("called", pipeline: "outer");

        Assert.True(direct.Succeeded && called.Succeeded, direct.Error ?? called.Error);
        Assert.Null(Assert.Single(called.Calls!, c => c.PipelineId == "page").Cached);
        Assert.Equal(direct.Items.Select(i => i.Id), called.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task ACachedCallOfThePipeline_ServesAnExposureUnderASubPipeline_Once()
    {
        var host = Host(page: p => p.Replace(OrganicGiven, OrganicGiven
            + "\"other\": { \"order\": 150, \"op\": \"PipelineSource@1\", \"config\": { \"pipeline\": \"promoted\", \"limit_param\": \"top_k\", \"inputs\": { \"slots\": \"3\" } } },",
            StringComparison.Ordinal), more: root =>
        {
            CallsPageCached(root);
            File.WriteAllText(Path.Combine(root, "pipelines", "promoted.jsonc"), PipelineCallEndToEndTests.Promoted);
            File.WriteAllText(Path.Combine(root, "releases", "promoted.local.jsonc"), PipelineCallEndToEndTests.Releases.Replace("PIPELINE", "promoted", StringComparison.Ordinal));
            File.WriteAllText(Path.Combine(root, "experiments", "exp_promoted.jsonc"), PipelineCallEndToEndTests.Experiments.Replace("PIPELINE", "promoted", StringComparison.Ordinal));
        });
        await using var rig = new PipelineCallCacheEndToEndTests.Rig(host, pipelines: ["promoted", "page", "outer"]);
        string[] arms = ["exp_page/boosted", "exp_promoted/few"];
        var warm = await rig.Run("one", pipeline: "outer", assignment: arms);
        Assert.True(warm.Succeeded, warm.Error);
        await rig.Cached(1, "page", "outer");

        var hit = await rig.Run("two", pipeline: "outer", assignment: arms, debug: new DebugOptions { CaptureLogs = true, Trace = true });

        Assert.True(hit.Succeeded, hit.Error);
        Assert.NotNull(Assert.Single(hit.Calls!).Cached);
        Assert.Equal(["outer/take#0 > page/organic#0 > page[organic]/other#0"],
            hit.LogBatches!.Where(b => b is { PipelineId: "promoted", TapId: "$experiments" }).Select(b => b.CalledBy));
    }

    /// <summary>A service that answers when the test lets it, whatever cancels the call.</summary>
    internal sealed class HeldService : StrataRec.Core.Bindings.IBindingFactory<StrataRec.Core.Services.IServiceClient>
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Type => "held@1";

        public Type SettingsType => typeof(StrataRec.Pipeline.Sources.MemoryListSettings);

        public StrataRec.Core.Services.IServiceClient Create(StrataRec.Core.Bindings.BindingContext context) => new Client(this);

        private sealed class Client(HeldService service) : StrataRec.Core.Services.IServiceClient, IDisposable
        {
            public async ValueTask<StrataRec.Core.Services.ServiceStatus> CallAsync(
                StrataRec.Core.Services.ServiceCall call, StrataRec.Core.Services.IServiceResponse response, CancellationToken cancellationToken)
            {
                service.Entered.TrySetResult();
                await service.Answer.Task.ConfigureAwait(false);
                return StrataRec.Core.Services.ServiceStatus.Ok;
            }

            public void Dispose() => service.Disposed.TrySetResult();
        }
    }

    /// <summary><c>organic</c> recalls from a service <see cref="HeldService"/> answers, and skips it after 300 ms.</summary>
    internal static HomeFeedTestHost HeldHost() => Host(page: p => p.Replace(OrganicGiven,
            "\"given\": { \"order\": 100, \"op\": \"ServiceSource@1\", \"on_failure\": \"skip\", \"timeout_ms\": 300, \"config\": { \"service\": \"popular\", \"limit_param\": \"top_k\" } },",
            StringComparison.Ordinal), more: root => SampleBindings.RebindService(root, "popular", """{ "client": "held@1" }"""));

    [Fact]
    public async Task AServiceCallASubPipelineLeftRunning_KeepsItsClient_UntilTheCallEnds()
    {
        var host = HeldHost();
        var service = new HeldService();
        await using var rig = new PipelineCallCacheEndToEndTests.Rig(host, bind: bindings => bindings.Add(service), pipelines: ["page"]);
        var instances = rig.Engine.Bindings.InstanceCount;
        try
        {
            var result = await rig.Run("held", pipeline: "page");
            Assert.True(result.Succeeded, result.Error);
            Assert.True(service.Entered.Task.IsCompleted);
            SampleBindings.RebindService(host.Root, "popular", """{ "client": "memory_list@1", "data_file": "fixtures/recall_popular.json" }""");

            rig.Load("page");

            Assert.Equal(instances + 1, rig.Engine.Bindings.InstanceCount); // the new client, and the one still called
        }
        finally
        {
            service.Answer.TrySetResult();
        }

        await service.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(instances, rig.Engine.Bindings.InstanceCount);
    }

    /// <summary>Runs sub-pipeline <c>other</c> when <see cref="RunNow"/> lets it, as the engine does.</summary>
    private sealed class LateSubPipeline(PipelineExecutor executor, ExecutionPlan plan) : StrataRec.Pipeline.Operators.IPipelineCalls
    {
        private readonly TaskCompletionSource _go = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<PipelineResult> _ran = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void RunNow()
        {
            _go.TrySetResult();
            _ran.Task.Wait(TimeSpan.FromSeconds(10));
        }

        public async ValueTask<StrataRec.Pipeline.Operators.PipelineCallResult> CallAsync(
            StrataRec.Pipeline.Operators.PipelineCallRequest call, CancellationToken cancellationToken)
        {
            await _go.Task.ConfigureAwait(false);
            var result = await executor.ExecuteAsync(plan, new PipelineRequest
            {
                SubPipelineOf = call.SubPipelines, Arms = call.SubPipelines!.Arms, Inputs = call.CallerInputs, RequestId = "late",
                Deadline = HomeFeedTestHost.Deadline, CaptureLogs = true,
            }, cancellationToken).ConfigureAwait(false);
            _ran.TrySetResult(result);
            return new StrataRec.Pipeline.Operators.PipelineCallResult(call.Call.PipelineId, result.Succeeded, result.Error, result.Columns, result.Values);
        }
    }

    [Fact]
    public async Task ASubPipelineRunThatEndsAfterItsPipelinesResult_IsNotLogged_AsItsTriggersAreNotCounted()
    {
        var host = Host(page: p => Edit(p, page =>
        {
            page["pipelines"]!["other"] = page["pipelines"]!["organic"]!.DeepClone();
            page["nodes"] = JsonNode.Parse("""{ "start": { "order": 10, "op": "LeftCall@1" } }""");
            page["log_taps"] = new JsonObject();
            page["output"]!["columns"] = new JsonObject();
        }));
        var left = new PipelineCallCacheEndToEndTests.LeftCall();
        var compilation = PlanCompiler.Compile(host.Workspace.CreateCompileRequest("page", "local", new DiagnosticBag())!,
            new PlanEnvironment { BaseDirectory = host.Root, Operators = StrataRec.Pipeline.Operators.OperatorRegistry.CreateDefault().Add(left) });
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        var plan = compilation.Plan!;
        var executor = new PipelineExecutor();
        var late = new LateSubPipeline(executor, plan.SubPipelines["other"]);

        var result = await executor.ExecuteAsync(plan, new PipelineRequest
        {
            Calls = late, Inputs = new RequestInputs().Set("user_id", 1001), RequestId = "page", Deadline = HomeFeedTestHost.Deadline,
            Arms = plan.ArmsFromIds(["exp_page/boosted"]), CaptureLogs = true,
            OnRecording = _ => late.RunNow(), // the result is built, its logs not yet published
        }, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var ran = await left.Call!;
        Assert.True(ran.Succeeded, ran.Error);
        Assert.Empty(result.TriggeredExperiments);
        Assert.DoesNotContain(result.LogBatches, b => b.TapId == "other/scored");
    }

    [Fact]
    public void WhatASubPipelineNoNodeCallsCalls_IsNotWhatThePipelineCalls()
    {
        var host = Host(page: p => p.Replace("\"pipelines\": {", "\"pipelines\": { \"spare\": { \"nodes\": { \"more\": { \"order\": 5, \"op\": \"PipelineSource@1\", "
            + "\"config\": { \"pipeline\": \"promoted\", \"limit_param\": \"top_k\", \"inputs\": { \"slots\": \"1\" } } } }, \"output\": { \"limit_param\": \"top_k\", \"columns\": {} } },",
            StringComparison.Ordinal), more: root =>
        {
            File.WriteAllText(Path.Combine(root, "pipelines", "promoted.jsonc"), PipelineCallEndToEndTests.Promoted);
            File.WriteAllText(Path.Combine(root, "releases", "promoted.local.jsonc"), """{ "pipeline_id": "promoted", "environment": "local", "catalog": "home_feed", "bindings": "local" }""");
        });

        var compilation = PlanCompiler.Compile(host.Workspace.CreateCompileRequest("page", "local", new DiagnosticBag())!, host.Environment);

        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        Assert.Empty(compilation.Plan!.Calls);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "SUB_PIPELINE_UNUSED" && d.Pointer == "/pipelines/spare");
    }

    /// <summary>Runs the sub-pipelines a plan calls as the engine does, for a plan no engine serves.</summary>
    private sealed class SubPipelineCalls(PipelineExecutor executor) : StrataRec.Pipeline.Operators.IPipelineCalls
    {
        public async ValueTask<StrataRec.Pipeline.Operators.PipelineCallResult> CallAsync(
            StrataRec.Pipeline.Operators.PipelineCallRequest call, CancellationToken cancellationToken)
        {
            var plan = call.SubPipelines!.Plan.SubPipelines[call.Call.PipelineId];
            var inputs = new RequestInputs();
            foreach (var (name, value) in call.Given ?? new RequestInputs())
            {
                inputs.Set(name, value);
            }

            foreach (var (name, value) in call.CallerInputs)
            {
                if (plan.RequestSchema.Contains(name) && !inputs.ContainsKey(name))
                {
                    inputs.Set(name, value);
                }
            }

            var result = await executor.ExecuteAsync(plan, new PipelineRequest
            {
                SubPipelineOf = call.SubPipelines, Arms = call.SubPipelines.Arms, Inputs = inputs, RequestId = "sub", Deadline = HomeFeedTestHost.Deadline, Calls = this,
            }, cancellationToken).ConfigureAwait(false);
            return new StrataRec.Pipeline.Operators.PipelineCallResult(call.Call.PipelineId, result.Succeeded, result.Error, result.Columns, result.Values);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("exp_page/control")]
    [InlineData("exp_page/boosted")]
    [InlineData("exp_page/rich")]
    public async Task EachArm_RunsAsTheCompileOfItsPatches(string arm)
    {
        var host = Host();
        var request = host.Workspace.CreateCompileRequest("page", "local", new DiagnosticBag())!;
        string[] arms = arm.Length == 0 ? [] : [arm];
        var unified = PlanCompiler.Compile(request, host.Environment);
        var merged = PlanCompiler.CompileMerged(request, arms, host.Environment);
        Assert.True(unified.Succeeded && merged.Succeeded, string.Join("\n", unified.Diagnostics.Concat(merged.Diagnostics)));
        Assert.Empty(merged.Plan!.Experiments);
        var executor = new PipelineExecutor();
        var inputs = new RequestInputs().Set("user_id", 1001);

        var actual = await executor.ExecuteAsync(unified.Plan!, new PipelineRequest
        {
            RequestId = "r", Inputs = inputs, Arms = unified.Plan!.ArmsFromIds(arms), Deadline = HomeFeedTestHost.Deadline, Calls = new SubPipelineCalls(executor),
        }, TestContext.Current.CancellationToken);
        var expected = await executor.ExecuteAsync(merged.Plan, new PipelineRequest
        {
            RequestId = "r", Inputs = inputs, Deadline = HomeFeedTestHost.Deadline, Calls = new SubPipelineCalls(executor),
        }, TestContext.Current.CancellationToken);

        Assert.True(actual.Succeeded && expected.Succeeded, actual.Error ?? expected.Error);
        Assert.Equal(Describe(expected), Describe(actual));

        static string Describe(PipelineResult result) =>
            string.Join(";", result.Items.Select(i => $"{i.Id}:{string.Join(",", i.Columns.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"))}"));
    }

    [Fact]
    public async Task ExplainPlan_ShowsTheWarningsOfThePipelineAndItsSubPipelines_AsTheCompileGivesThem()
    {
        var host = Host(page: p => p.Replace("\"pipelines\": {", "\"pipelines\": { \"spare\": { \"output\": { \"limit_param\": \"top_k\", \"columns\": {} } },",
            StringComparison.Ordinal), more: YieldsOverABid);
        using var output = new StringWriter();
        using var errors = new StringWriter();

        var exit = await StrataRec.CommandLine.Commands.ExplainPlanCommand.RunAsync(Tool.Environment, host.Root, "local", "page", "json", [], output,
            TestContext.Current.CancellationToken, errors: errors);

        Assert.True(exit == 0, errors.ToString());
        var warnings = JsonNode.Parse(output.ToString())!["warnings"]!.AsArray().Select(w => (string)w!["code"]!).ToList();
        Assert.Contains("SUB_PIPELINE_UNUSED", warnings);
        Assert.DoesNotContain("YIELD_UNUSED", warnings); // ads is where exp_page yields to two
    }

    /// <summary>Experiment <c>two</c> sets the bid of <c>ads</c> as arm <c>rich</c> of <c>exp_page</c> does, which yields to it.</summary>
    private static void YieldsOverABid(string root)
    {
        File.WriteAllText(Path.Combine(root, "experiments", "two.jsonc"), """
            { "experiment_id": "two", "pipeline_id": "page", "owner": "team", "description": "Bids.", "expires_at": "2099-12-31",
              "arms": { "big": { "pipelines": { "ads": { "nodes": { "bid": { "config": { "expr": "99.0" } } } } } } } }
            """);
        File.WriteAllText(Path.Combine(root, "releases", "page.local.jsonc"), """
            { "pipeline_id": "page", "environment": "local", "catalog": "home_feed", "bindings": "local",
              "experiments": { "exp_page": { "layer": "A", "yields_to": ["two"] }, "two": { "layer": "B" } } }
            """);
    }

    [Fact]
    public void WhatTheCompileOfASubPipelineFinds_IsWhereTheDocumentHasIt()
    {
        var inherited = Errors(Host(page: p => p.Replace("\"entity_key_type\": \"int64\"", "\"entity_key_type\": \"float32\"", StringComparison.Ordinal)));
        var deleted = Errors(Host(experiment: e => Edit(e, x => x["arms"]!["rich"] = JsonNode.Parse("""{ "pipelines": { "organic": { "nodes": { "score": null } } } }"""))));
        var conflict = Compiled(Host(experiment: e => Edit(e, x => x["arms"]!["rich"] = JsonNode.Parse("""{ "pipelines": { "ads": { "nodes": { "given": null } } } }""")),
            more: root =>
            {
                YieldsOverABid(root);
                File.WriteAllText(Path.Combine(root, "experiments", "two.jsonc"), """
                    { "experiment_id": "two", "pipeline_id": "page", "owner": "team", "description": "Ids.", "expires_at": "2099-12-31",
                      "arms": { "big": { "pipelines": { "ads": { "nodes": { "given": { "config": { "ids": "[33]" } } } } } } } }
                    """);
            }));

        Assert.Equal(["/entity_key_type"], inherited.Select(e => e.Pointer));
        Assert.Contains(deleted, e => e is { Code: "COLUMN_NO_PRODUCER", Pointer: "/pipelines/organic/output/columns/score" });
        Assert.All(deleted, e => Assert.StartsWith("/pipelines/organic/", e.Pointer, StringComparison.Ordinal));
        Assert.Equal(["PATCH_CONFLICT /pipelines/ads/nodes/given / /pipelines/ads/nodes/given/config/ids"], Assert.Single(conflict.Report.Yields).Resolves);
    }

    [Theory]
    [InlineData("boosted", "release")] // the shared parameter: only the document's owner
    [InlineData("rich", "ads,all,release")]
    public void AnArmsOwners_AreThoseOfWhatItPatches(string arm, string owners)
    {
        var compilation = Compiled(Host(more: root => File.WriteAllText(Path.Combine(root, "policy.jsonc"),
            """{ "owners": { "": ["release"], "/pipelines": ["all"], "/pipelines/ads": ["ads"], "/pipelines/organic/nodes": ["organic"] } }""")));

        Assert.Equal(owners, string.Join(",", Assert.Single(compilation.Report.Arms, a => a.Id == "exp_page/" + arm).Owners));
    }

    [Fact]
    public void AReviewedInteraction_NamesTheColumnOfOneSubPipeline()
    {
        var before = Compiled(Interacting(reviewed: null));
        var after = Compiled(Interacting(reviewed: "ads/local"));

        var warned = before.Diagnostics.Where(d => d.Code == "INTERACTION_FLOW_COLUMN").OrderBy(d => d.Pointer, StringComparer.Ordinal).ToList();
        Assert.Equal(["/arms/write/pipelines/ads/nodes/first", "/arms/write/pipelines/organic/nodes/first"], warned.Select(d => d.Pointer));
        Assert.Contains("[\"ads/local\"]", warned[0].Hint, StringComparison.Ordinal);
        Assert.Equal(["/arms/write/pipelines/organic/nodes/first"], after.Diagnostics.Where(d => d.Code == "INTERACTION_FLOW_COLUMN").Select(d => d.Pointer));
        Assert.DoesNotContain(after.Diagnostics, d => d.Code == "INTERACTION_REVIEW_UNUSED");

        // Experiments exp_page and two, in layers of their own, each add a node writing flow column local in both sub-pipelines.
        static HomeFeedTestHost Interacting(string? reviewed) => Host(page: p => Edit(p, page =>
        {
            foreach (var sub in new[] { "ads", "organic" })
            {
                page["pipelines"]![sub]!["columns"]!["local"] = JsonNode.Parse("""{ "type": "float64?", "flow": true }""");
            }
        }), experiment: e => Edit(e, x =>
        {
            x["arms"] = new JsonObject { ["write"] = Writes("first", 300) };
            if (reviewed is not null)
            {
                x["reviewed_interactions"] = new JsonObject { ["two"] = new JsonArray(reviewed) };
            }
        }), more: root =>
        {
            var two = JsonNode.Parse("""{ "experiment_id": "two", "pipeline_id": "page", "owner": "team", "description": "Writes.", "expires_at": "2099-12-31" }""")!;
            two["arms"] = new JsonObject { ["write"] = Writes("second", 400) };
            File.WriteAllText(Path.Combine(root, "experiments", "two.jsonc"), two.ToJsonString());
            File.WriteAllText(Path.Combine(root, "releases", "page.local.jsonc"), """
                { "pipeline_id": "page", "environment": "local", "catalog": "home_feed", "bindings": "local",
                  "experiments": { "exp_page": { "layer": "A" }, "two": { "layer": "B" } } }
                """);
        });

        static JsonObject Writes(string node, int order)
        {
            var subs = new JsonObject();
            foreach (var sub in new[] { "ads", "organic" })
            {
                subs[sub] = new JsonObject
                {
                    ["nodes"] = new JsonObject
                    {
                        [node] = JsonNode.Parse($$"""{ "order": {{order}}, "op": "ExpressionScorer@1", "config": { "output_col": "local", "expr": "1.0" } }"""),
                    },
                };
            }

            return new JsonObject { ["pipelines"] = subs };
        }
    }

    [Fact]
    public void ADiff_SeesAFunnelGroupOnlyASubPipelineSamplesWith()
    {
        var before = Compiled(Host(page: p => Training(p, 1.0))).Plan!;
        var after = Compiled(Host(page: p => Training(p, 0.0))).Plan!;

        var diff = StrataRec.Hosting.Plans.PlanDiff.Compare(before, after);

        Assert.NotEmpty(diff.Combinations);
        Assert.All(diff.Combinations, c => Assert.Equal(["/funnel_groups/training/rate"], c.Changes.Select(x => x.Pointer)));

        static string Training(string page, double rate) => Edit(page, p =>
        {
            p["funnel_groups"]!["training"] = new JsonObject { ["key"] = new JsonArray("ctx.request.id"), ["rate"] = rate };
            p["pipelines"]!["organic"]!["log_taps"]!["scored"]!["group"] = "training";
        });
    }

    [Fact]
    public async Task ACombination_HasTheSubPipelinesItsNodesCall()
    {
        // Only arm rich has the node that calls ads.
        var host = Host(page: p => Edit(p, page => page["nodes"]!.AsObject().Remove("ads")), experiment: e => Edit(e, x =>
            x["arms"]!["rich"] = JsonNode.Parse("""
                { "nodes": { "ads": { "order": 200, "op": "PipelineSource@1",
                  "config": { "pipeline": "ads", "limit_param": "top_k", "inputs": { "slots": "2" }, "columns": { "ad.bid": "bid" }, "mark": "is_ad" } } } }
                """)));
        var before = Compiled(host).Plan!;
        var after = Compiled(Host(page: p => Edit(p, page =>
        {
            page["nodes"]!.AsObject().Remove("ads");
            page["pipelines"]!["ads"]!["nodes"]!["given"]!["config"]!["ids"] = "[14]";
        }), experiment: e => Edit(e, x => x["arms"]!["rich"] = JsonNode.Parse(host.Workspace.Experiments["exp_page"].Value.Arms["rich"].ToJsonString())))).Plan!;

        Assert.Equal(["exp_page/rich"], StrataRec.Hosting.Plans.PlanDiff.Compare(before, after).Combinations.Select(c => c.Label));
        Assert.DoesNotContain("sub-pipeline ads", await Explained("exp_page/control"), StringComparison.Ordinal);
        Assert.Contains("sub-pipeline ads", await Explained("exp_page/rich"), StringComparison.Ordinal);

        async Task<string> Explained(string arm)
        {
            using var output = new StringWriter();
            using var errors = new StringWriter();
            var exit = await StrataRec.CommandLine.Commands.ExplainPlanCommand.RunAsync(Tool.Environment, host.Root, "local", "page", "text", [arm], output,
                TestContext.Current.CancellationToken, errors: errors);
            Assert.True(exit == 0, errors.ToString());
            return output.ToString();
        }
    }

    [Fact]
    public void AMergedCompile_ChecksAndAppliesOnlyTheArmsItIsGiven()
    {
        var host = Host(experiment: e => e.Replace("\"rich\": { \"pipelines\": { \"ads\":", "\"rich\": { \"pipelines\": { \"adss\":", StringComparison.Ordinal));
        var request = host.Workspace.CreateCompileRequest("page", "local", new DiagnosticBag())!;

        var control = PlanCompiler.CompileMerged(request, ["exp_page/control"], host.Environment);

        Assert.True(control.Succeeded, string.Join("\n", control.Diagnostics));
        Assert.DoesNotContain(control.Diagnostics, d => d.Code == "SUB_PIPELINE_UNUSED");
        Assert.Contains(PlanCompiler.CompileMerged(request, ["exp_page/rich"], host.Environment).Diagnostics, d => d.Code == "SUB_PIPELINE_UNKNOWN");
    }

    [Fact]
    public void APatchOfSubPipelines_OfAPipelineWithoutThem_IsRefusedAlone()
    {
        const string Plain = """
            { "pipeline_id": "page", "entity_key_type": "int64", "request_schema": { "user_id": { "type": "int64?" }, "country": { "type": "string?" } },
              "param_schema": { "top_k": { "type": "int64", "min": 1, "max": 100 }, "boost": { "type": "float64", "min": 0.0, "max": 100.0 } },
              "params": { "top_k": 50, "boost": 1.0 }, "funnel_groups": { "all": { "key": ["ctx.request.id"], "rate": 1.0 } },
              "nodes": { "given": { "order": 100, "op": "ListSource@1", "config": { "ids": "[1, 2, 3]", "max_items": 10 } } },
              "log_taps": { "page/served": { "group": "all", "attach": { "output": true }, "columns": { "id": "col.entity_id" } } },
              "output": { "limit_param": "top_k", "columns": {} } }
            """;
        var host = Host(page: _ => Plain, experiment: e => e.Replace("\"control\": {}", "\"control\": { \"pipelines\": {} }", StringComparison.Ordinal)
            .Replace("\"rich\": { \"pipelines\": { \"ads\": { \"nodes\": { \"bid\": { \"config\": { \"expr\": \"double(col.entity_id + ctx.request.slots) * 10.0\" } } } } } }",
                "\"rich\": {}", StringComparison.Ordinal));

        var error = Assert.Single(Errors(host)); // not SUB_PIPELINE_TAP: its taps are not those of a pipeline with sub-pipelines

        Assert.Equal(("PATCH_NOT_ALLOWED", "/arms/control/pipelines"), (error.Code, error.Pointer));
    }

    private static PlanCompilation Compiled(HomeFeedTestHost host)
    {
        var compilation = PlanCompiler.Compile(host.Workspace.CreateCompileRequest("page", "local", new DiagnosticBag())!, host.Environment);
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        return compilation;
    }

    private static string Edit(string json, Action<JsonNode> edit)
    {
        var node = JsonNode.Parse(json)!;
        edit(node);
        return node.ToJsonString();
    }

    private static List<ConfigDiagnostic> Errors(HomeFeedTestHost host)
    {
        var diagnostics = new DiagnosticBag();
        var request = host.Workspace.CreateCompileRequest("page", "local", diagnostics);
        Assert.True(request is not null, string.Join("\n", diagnostics.Items));
        var compilation = PlanCompiler.Compile(request!, host.Environment);
        Assert.False(compilation.Succeeded);
        return compilation.Diagnostics.Where(d => d.IsError).ToList();
    }
}

/// <summary>Measured with the process's meter: not beside tests that run requests of their own.</summary>
[Collection(ProcessWideListenersCollection.Name)]
public sealed class SubPipelineMetricTests
{
    [Fact]
    public async Task ASubPipelinesNodes_AreThePipelinesUnderItsName_AndItsRunsAreNotRequests()
    {
        var engine = SubPipelineTests.Engine(SubPipelineTests.Host());
        using var capture = new MetricCapture();

        var result = await engine.ExecuteAsync(SubPipelineTests.Request("control"), TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var pipeline = StrataRec.Core.Diagnostics.StrataRecTags.Pipeline;
        Assert.Equal(["page ads", "page ads/bid", "page ads/given", "page organic", "page organic/given", "page organic/score"],
            capture.Of(StrataRec.Core.Diagnostics.StrataRecMetrics.Names.NodeDuration)
                .Select(m => $"{m.Tags[pipeline]} {m.Tags[StrataRec.Core.Diagnostics.StrataRecTags.Node]}").Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(["page"], capture.Of(StrataRec.Core.Diagnostics.StrataRecMetrics.Names.RequestDuration).Select(m => (string?)m.Tags[pipeline]));
    }

    [Fact]
    public async Task AServiceCallASubPipelineLeftRunning_IsOneAbandonedOperation_ThatHoldsOnlyTheSubPipelinesRun()
    {
        var service = new SubPipelineTests.HeldService();
        await using var rig = new PipelineCallCacheEndToEndTests.Rig(SubPipelineTests.HeldHost(), bind: bindings => bindings.Add(service), pipelines: ["page"]);
        using var capture = new MetricCapture();
        try
        {
            var result = await rig.Run("held", pipeline: "page");

            Assert.True(result.Succeeded, result.Error);
            Assert.Equal([1L], capture.Of(StrataRec.Core.Diagnostics.StrataRecMetrics.Names.AbandonedIo).Select(m => Convert.ToInt64(m.Value)));
        }
        finally
        {
            service.Answer.TrySetResult();
        }
    }
}
