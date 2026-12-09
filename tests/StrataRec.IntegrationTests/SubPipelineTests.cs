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
}
