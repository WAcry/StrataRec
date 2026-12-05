using System.Text.Json.Nodes;
using StrataRec.Experiments.Compilation;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Planning;
using static StrataRec.IntegrationTests.CombinationLimitTests;

namespace StrataRec.IntegrationTests;

/// <summary>
/// The sample without the baseline's reader of the region chain (<c>ctx.region.boost</c>: geo_store, then region_store
/// keyed by what it answered), so only what a test adds reads it. A request's run records the calls it made.
/// </summary>
public sealed class RequestPrefetchTests
{
    private const string ReadsRegion =
        """{ "order": 475, "op": "ExpressionScorer@1", "config": { "output_col": "score.final", "expr": "col.score.final * ctx.region.boost" } }""";

    private static readonly string[] Chain = ["geo_store", "region_store"];

    [Theory]
    [InlineData($$"""{ "nodes": { "regional": {{ReadsRegion}} } }""")]
    [InlineData("""{ "nodes": { "engagement_boost": { "when": "ctx.region.boost > 1.0" } } }""")]
    public async Task WhatOnlyAnArmReads_IsFetchedOnlyForRequestsInTheArm(string patch)
    {
        var host = Host();
        var plan = Plan(host, With(host.Request, [Treatment("e", patch)]));

        Assert.Empty(RegionCalls(await Run(plan)));
        Assert.Equal(Chain, RegionCalls(await Run(plan, arms: ["e/t"])));
    }

    [Fact]
    public async Task ARequestInAnotherArmOfTheExperiment_ReadsTheArmsCondition_ToRecordItsTrigger()
    {
        var host = Host();
        var arms = new JsonObject
        {
            ["control"] = new JsonObject(),
            ["t"] = JsonNode.Parse("""{ "nodes": { "author_cap": { "when": "ctx.request.surface == 'home' || ctx.region.boost > 1.0" } } }"""),
        };
        var plan = Plan(host, With(host.Request, [new ExperimentPlacement(Experiment("e", arms), "layer_e")]));

        // On another surface the control's node is skipped; the treatment's runs where the region's weight is above 1.
        var outside = await Run(plan, surface: "search");
        var control = await Run(plan, surface: "search", arms: ["e/control"]);
        var unweighted = await Run(plan, surface: "search", country: "MX", arms: ["e/control"]);

        Assert.Empty(RegionCalls(outside));
        Assert.Empty(outside.TriggeredExperiments);
        Assert.Equal(Chain, RegionCalls(control));
        Assert.Equal(["e"], control.TriggeredExperiments);
        Assert.Empty(unweighted.TriggeredExperiments);
    }

    /// <summary>The control's node has no condition: it runs, so the experiment is triggered whatever the other arm's says.</summary>
    [Theory]
    [InlineData("a_control", "z_test")]
    [InlineData("z_control", "a_test")]
    public async Task ARequestInAnArmWhoseNodeHasNoCondition_IsTriggered_WithoutReadingAnotherArmsCondition(string control, string test)
    {
        var host = Host();
        var arms = new JsonObject
        {
            [control] = new JsonObject(),
            [test] = JsonNode.Parse("""{ "nodes": { "engagement_boost": { "when": "ctx.region.boost > 1.0" } } }"""),
        };
        var plan = Plan(host, With(host.Request, [new ExperimentPlacement(Experiment("e", arms), "layer_e")]));

        var inControl = await Run(plan, arms: ["e/" + control]);

        Assert.Empty(RegionCalls(inControl));
        Assert.Equal(["e"], inControl.TriggeredExperiments);
        Assert.Equal(Chain, RegionCalls(await Run(plan, arms: ["e/" + test])));
    }

    /// <summary>
    /// At the first node the control has no condition, so the experiment is triggered there: at the later node, where
    /// both arms have one, nobody looks at the other arm's any more.
    /// </summary>
    [Fact]
    public async Task OnceAnExperimentIsTriggeredForCertain_ItsLaterConditionsAreNotRead()
    {
        var host = Host();
        var arms = new JsonObject
        {
            ["control"] = new JsonObject(),
            ["t"] = JsonNode.Parse("""
                { "nodes": { "safety_filter": { "when": "ctx.request.surface == 'home'" }, "author_cap": { "when": "ctx.region.boost > 1.0" } } }
                """),
        };
        var plan = Plan(host, With(host.Request, [new ExperimentPlacement(Experiment("e", arms), "layer_e")]));

        var control = await Run(plan, surface: "search", arms: ["e/control"]);

        Assert.Empty(RegionCalls(control));
        Assert.Equal(["e"], control.TriggeredExperiments);
        Assert.Equal(Chain, RegionCalls(await Run(plan, surface: "search", arms: ["e/t"])));
    }

    [Fact]
    public async Task WhatOnlyAFallbackReads_IsFetchedWhereTheNodeThatFallsBackToItRuns()
    {
        var host = Host(pipeline => pipeline["nodes"]!["ctr_backup"]!["config"]!["expr"] = "col.item.smoothed_ctr * ctx.region.boost");
        var plan = Plan(host, With(host.Request,
        [
            Treatment("e", """
                {
                  "nodes": {
                    "ctr_ranker": null,
                    "ctr_plain": { "order": 400, "op": "ExpressionScorer@1", "config": { "output_col": "score.ctr", "expr": "col.item.smoothed_ctr" } }
                  },
                  "log_taps": { "ranker_inputs": null }
                }
                """),
        ]));

        Assert.Equal(Chain, RegionCalls(await Run(plan)));
        Assert.Empty(RegionCalls(await Run(plan, arms: ["e/t"])));
    }

    [Fact]
    public async Task AnArmThatYields_FetchesNothing()
    {
        var host = HomeFeedTestHost.LoadModified(root =>
        {
            WithoutRegion(root);
            InteractionWarningTests.Experiment(root, "exp_region", "regional", $$"""{ "nodes": { "regional": {{ReadsRegion}} } }""");
            ReplayTests.Edit(root, "releases/home_feed.local.jsonc",
                "\"exp_region\": { \"layer\": \"exp_region\" }", "\"exp_region\": { \"layer\": \"exp_region\", \"yields_to\": [\"exp_quality_weight\"] }");
        });
        var plan = host.Plan();

        var alone = await Run(plan, arms: ["exp_region/regional"]);
        var yielded = await Run(plan, arms: ["exp_region/regional", "exp_quality_weight/strong"]);

        Assert.Equal(Chain, RegionCalls(alone));
        Assert.Equal(["exp_quality_weight/strong"], yielded.AssignedArms);
        Assert.Empty(RegionCalls(yielded));
    }

    private static void WithoutRegion(string root, Action<JsonObject>? edit = null) =>
        PlanFeatureClosureTests.EditJson(root, "pipelines/home_feed.jsonc", pipeline =>
        {
            pipeline["nodes"]!["fusion"]!["config"]!["multipliers"]!.AsObject().Remove("region");
            edit?.Invoke(pipeline);
        });

    private static HomeFeedTestHost Host(Action<JsonObject>? edit = null) => HomeFeedTestHost.LoadModified(root => WithoutRegion(root, edit));

    private static ExecutionPlan Plan(HomeFeedTestHost host, PlanCompileRequest request)
    {
        var compilation = host.Compile(request);
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        return compilation.Plan!;
    }

    private static async Task<PipelineResult> Run(ExecutionPlan plan, string surface = "home", string country = "CA", string[]? arms = null)
    {
        var result = await new PipelineExecutor().ExecuteAsync(plan, new PipelineRequest
        {
            RequestId = "req-" + string.Join("+", arms ?? []),
            Inputs = HomeFeedTestHost.Inputs(1001, surface).Set("country", country),
            Arms = plan.ArmsFromIds(arms ?? []),
            Deadline = HomeFeedTestHost.Deadline,
            TimeMs = 1_767_225_600_000,
            Record = true,
        }, TestContext.Current.CancellationToken);
        Assert.True(result.Succeeded, result.Error);
        return result;
    }

    private static List<string> RegionCalls(PipelineResult result) =>
        result.Recording!.FeatureCalls.Select(c => c.Source).Where(s => Chain.Contains(s)).Order(StringComparer.Ordinal).ToList();
}
