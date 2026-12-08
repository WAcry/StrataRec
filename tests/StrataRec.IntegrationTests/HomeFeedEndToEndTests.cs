using StrataRec.Artifacts.Model;
using StrataRec.Core.Values;
using StrataRec.Experiments.Compilation;
using StrataRec.Hosting;
using StrataRec.Logging;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Planning;

namespace StrataRec.IntegrationTests;

public sealed class HomeFeedEndToEndTests
{
    private static readonly string[] AllArms =
    {
        "exp_freshness_calibration/control", "exp_freshness_calibration/calibrated",
        "exp_mmr_diversity/control", "exp_mmr_diversity/mmr",
        "exp_quality_weight/control", "exp_quality_weight/strong",
    };

    [Fact]
    public void SampleCompilesWithoutDiagnostics()
    {
        var compilation = HomeFeedTestHost.Load(SampleTiming.AsWritten).Compile();

        // Its one interaction (calibration writes score.final at 470, MMR's added node reads it at 550) is
        // recorded as reviewed in exp_mmr_diversity: InteractionWarningTests has the warning without it.
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        Assert.Empty(compilation.Diagnostics);
        Assert.True(compilation.Report.CombinationCheckExhaustive);
    }

    [Fact]
    public void TimelineHasVariantsForAddedDeletedAndModifiedNodes()
    {
        var plan = HomeFeedTestHost.Load().Plan();
        var orders = plan.Timeline.Select(s => (s.Order, s.NodeId)).ToArray();

        Assert.Equal(new[]
        {
            (100, "popular"), (100, "two_tower"), (100, "recall"), (120, "recall_stats"), (200, "safety_filter"), (300, "coarse_score"), (350, "coarse_top_k"), (400, "ctr_ranker"),
            (450, "fusion"), (460, "engagement_boost"), (470, "freshness_calibration"), (500, "rank_sort"), (502, "best_score"), (512, "author_rank"),
            (515, "author_cap"), (520, "diversity_cap"), (550, "mmr_diversifier"),
        }, orders);

        var mmr = plan.ArmsFromIds(new[] { "exp_mmr_diversity/mmr" });
        var control = plan.ArmsFromIds(new[] { "exp_mmr_diversity/control" });
        Assert.Null(Slot(plan, "diversity_cap").Select(mmr));
        Assert.NotNull(Slot(plan, "diversity_cap").Select(control));
        Assert.NotNull(Slot(plan, "mmr_diversifier").Select(mmr));
        Assert.Null(Slot(plan, "mmr_diversifier").Select(control));
        Assert.Null(Slot(plan, "freshness_calibration").Select(RequestArms.None));
        Assert.Contains("ctr_backup", plan.Fallbacks.Keys);
    }

    [Fact]
    public async Task BaselineRequestReturnsDeterministicRankedItems()
    {
        var plan = HomeFeedTestHost.Load().Plan();
        var executor = new PipelineExecutor();

        var first = await executor.ExecuteAsync(plan, HomeFeedTestHost.NewRequest(), TestContext.Current.CancellationToken);
        var second = await executor.ExecuteAsync(plan, HomeFeedTestHost.NewRequest(), TestContext.Current.CancellationToken);

        Assert.True(first.Succeeded, first.Error);
        Assert.Equal(10, first.Items.Count);
        Assert.Equal(Enumerable.Range(1, 10), first.Items.Select(i => i.Rank));
        LiveRunAssert.SameNodeOutcomes(first, second);
        Assert.Equal(Describe(first), Describe(second));
        Assert.All(first.Items, item => Assert.False(item.Columns["score"].IsMissing));
        Assert.Equal("engagement_boost", first.ColumnProducers["score"]);
        Assert.All(first.Outcomes, o => Assert.True(o.Kind == NodeOutcomeKind.Succeeded || NodeOutcomeNames.IsSkipped(o.Kind), $"{o.NodeId}: {o.Kind}"));
    }

    [Fact]
    public async Task DiversityCapLimitsCategoriesPerWindowOnHome()
    {
        var plan = HomeFeedTestHost.Load().Plan();
        var result = await new PipelineExecutor().ExecuteAsync(plan, HomeFeedTestHost.NewRequest(surface: "home"), TestContext.Current.CancellationToken);

        var categories = result.Items.Select(i => i.Columns["category"].AsString()).ToArray();
        for (var i = 0; i + 2 < categories.Length; i++)
        {
            Assert.Equal(3, categories.Skip(i).Take(3).Distinct().Count());
        }
    }

    [Fact]
    public async Task UnifiedPlanMatchesThePlainCompileOfTheMergedConfigForEveryArmCombination()
    {
        var host = HomeFeedTestHost.Load();
        var unified = host.Plan();
        var executor = new PipelineExecutor();
        foreach (var fresh in new[] { "control", "calibrated" })
        {
            foreach (var mmr in new[] { "control", "mmr" })
            {
                foreach (var quality in new[] { "control", "strong" })
                {
                    var arms = new[] { $"exp_freshness_calibration/{fresh}", $"exp_mmr_diversity/{mmr}", $"exp_quality_weight/{quality}" };
                    var reference = host.CompileMerged(arms);
                    Assert.True(reference.Succeeded, string.Join("\n", reference.Diagnostics));

                    foreach (var (user, surface) in new[] { (1001L, "home"), (1002L, "explore") })
                    {
                        var actual = await executor.ExecuteAsync(unified, HomeFeedTestHost.NewRequest(user, surface, unified.ArmsFromIds(arms)), TestContext.Current.CancellationToken);
                        var expected = await executor.ExecuteAsync(reference.Plan!, HomeFeedTestHost.NewRequest(user, surface), TestContext.Current.CancellationToken);
                        Assert.True(actual.Succeeded, actual.Error);
                        LiveRunAssert.SameNodeOutcomes(expected, actual);
                        Assert.Equal(Describe(expected), Describe(actual));
                    }
                }
            }
        }
    }

    [Fact]
    public async Task ParameterOnlyArmChangesTheSnapshotAndTriggersAtTheOutput()
    {
        var plan = HomeFeedTestHost.Load().Plan();
        var strong = await new PipelineExecutor().ExecuteAsync(plan, HomeFeedTestHost.NewRequest(arms: plan.ArmsFromIds(new[] { "exp_quality_weight/strong" })), TestContext.Current.CancellationToken);
        var control = await new PipelineExecutor().ExecuteAsync(plan, HomeFeedTestHost.NewRequest(arms: plan.ArmsFromIds(new[] { "exp_quality_weight/control" })),
            TestContext.Current.CancellationToken);

        Assert.Equal(8, strong.Items.Count);
        Assert.Equal(10, control.Items.Count);
        Assert.Contains("exp_quality_weight", strong.TriggeredExperiments);
        Assert.Contains("exp_quality_weight", control.TriggeredExperiments);
    }

    [Fact]
    public async Task TriggersAreSymmetricBetweenMmrArms()
    {
        var plan = HomeFeedTestHost.Load().Plan();
        foreach (var surface in new[] { "home", "explore" })
        {
            foreach (var arm in new[] { "exp_mmr_diversity/control", "exp_mmr_diversity/mmr" })
            {
                var result = await new PipelineExecutor().ExecuteAsync(plan, HomeFeedTestHost.NewRequest(surface: surface, arms: plan.ArmsFromIds(new[] { arm })),
                    TestContext.Current.CancellationToken);
                // The site at 550 is unconditional (mmr has no `when`), so every request that reaches it triggers.
                Assert.Contains("exp_mmr_diversity", result.TriggeredExperiments);
            }
        }

        var unassigned = await new PipelineExecutor().ExecuteAsync(plan, HomeFeedTestHost.NewRequest(), TestContext.Current.CancellationToken);
        Assert.Empty(unassigned.TriggeredExperiments);
    }

    [Fact]
    public async Task FailingModelIsServedByItsFallback()
    {
        var host = HomeFeedTestHost.LoadModified(MetricsTests.FailModel);
        var plan = host.Plan();

        var result = await new PipelineExecutor().ExecuteAsync(plan, HomeFeedTestHost.NewRequest(captureLogs: true), TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var ranker = Assert.Single(result.Outcomes, o => o.NodeId == "ctr_ranker");
        Assert.Equal(NodeOutcomeKind.Fallback, ranker.Kind);
        Assert.Equal("ctr_backup", ranker.ProducedBy);

        var inputs = Assert.Single(result.LogBatches, b => b.TapId == "ranker_inputs");
        Assert.Equal("fallback", inputs.NodeOutcomes["ctr_ranker"]);
        Assert.False(inputs.NodeOutcomes.ContainsKey("ctr_backup"));
        Assert.Equal("ctr_backup", inputs.ColumnProducers["p_click"]);
    }

    [Fact]
    public async Task TapsCaptureRowsWithEnvelopeAndLineage()
    {
        var plan = HomeFeedTestHost.Load().Plan();
        var arms = plan.ArmsFromIds(new[] { "exp_freshness_calibration/calibrated" });
        var result = await new PipelineExecutor().ExecuteAsync(plan, HomeFeedTestHost.NewRequest(arms: arms, captureLogs: true), TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var served = Assert.Single(result.LogBatches, b => b.TapId == "served");
        Assert.Equal(LogDelivery.Durable, served.Delivery);
        Assert.Equal(result.Items.Select(i => i.Id.Int64Value), served.Int64EntityIds!);
        Assert.Equal(Enumerable.Range(1, 10), served.Ranks);
        Assert.Contains(served.Columns, c => c.Name == "pre_calibration");
        Assert.Contains(served.Columns, c => c.Name == "age_hours");
        Assert.Equal("freshness_calibration", served.ColumnProducers["final"]);
        Assert.Equal("fusion", served.ColumnProducers["pre_calibration"]);
        Assert.Equal(new[] { "exp_freshness_calibration/calibrated" }, served.AssignedArms);
        Assert.Contains("exp_freshness_calibration", served.TriggeredExperiments);

        var dropped = Assert.Single(result.LogBatches, b => b.TapId == "coarse_dropped");
        Assert.InRange(dropped.RowCount, 1, 5);
        // TopK reorders before truncating, so a dropped row's pre-node rank is its recall position: any valid rank.
        Assert.All(dropped.RanksBefore!, rank => Assert.InRange(rank, 1, 60));
        Assert.Equal(dropped.RanksBefore!.Length, dropped.RanksBefore!.Distinct().Count());
        Assert.All(dropped.Ranks, rank => Assert.Equal(0, rank));
        Assert.InRange(dropped.RowProbability, 0.0, 1.0);

        var ranker = Assert.Single(result.LogBatches, b => b.TapId == "ranker_inputs");
        Assert.Equal(new[] { "log_followers", "p_click", "smoothed_ctr" }, ranker.Columns.Select(c => c.Name).Order());

        Assert.Single(result.LogBatches, b => b.TapId == "$experiments");

        var baseline = await new PipelineExecutor().ExecuteAsync(plan, HomeFeedTestHost.NewRequest(captureLogs: true), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(Assert.Single(baseline.LogBatches, b => b.TapId == "served").Columns, c => c.Name == "pre_calibration");
    }

    [Fact]
    public async Task LogPipelineReceivesBatchesWithSequenceNumbers()
    {
        var plan = HomeFeedTestHost.Load().Plan();
        var sink = new InMemoryLogSink();
        await using (var logs = new LogPipeline(sink, producerId: "test/1"))
        {
            var executor = new PipelineExecutor(logs: logs);
            for (var user = 1001; user <= 1002; user++)
            {
                await executor.ExecuteAsync(plan, HomeFeedTestHost.NewRequest(user), TestContext.Current.CancellationToken);
            }

            await logs.FlushAsync(TestContext.Current.CancellationToken);
        }

        var durable = sink.Snapshot().Where(b => b.Delivery == LogDelivery.Durable).Select(b => b.Seq).Order().ToArray();
        Assert.Equal(Enumerable.Range(1, durable.Length).Select(i => (long)i), durable);
        Assert.Contains(sink.Snapshot(), b => b.TapId == "coarse_dropped" && b.Delivery == LogDelivery.BestEffort);
    }

    [Fact]
    public async Task EngineServesThePlatformsArmsThroughTheHostApi()
    {
        var host = HomeFeedTestHost.Load();
        var engine = new RecEngine(host.Environment);
        var diagnostics = ServiceCollectionExtensions.LoadWorkspace(engine, host.Root, "local");
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Items));

        var combinations = 0;
        foreach (var freshness in ArmsOf("exp_freshness_calibration"))
        {
            foreach (var mmr in ArmsOf("exp_mmr_diversity"))
            {
                foreach (var quality in ArmsOf("exp_quality_weight"))
                {
                    var arms = new[] { freshness, mmr, quality };
                    var result = await engine.ExecuteAsync(new RecRequest
                    {
                        PipelineId = "home_feed",
                        RequestId = "req-" + combinations++,
                        Inputs = HomeFeedTestHost.Inputs(1001, "home"),
                        Assignment = arms,
                        Deadline = HomeFeedTestHost.Deadline,
                    }, TestContext.Current.CancellationToken);

                    Assert.True(result.Succeeded, result.Error);
                    Assert.Equal(arms.Order(), result.Experiments.Assigned.Order());
                }
            }
        }

        Assert.Equal(8, combinations);

        var baseline = await engine.ExecuteAsync(new RecRequest
        {
            PipelineId = "home_feed", RequestId = "req-baseline", Inputs = HomeFeedTestHost.Inputs(1001, "home"), Deadline = HomeFeedTestHost.Deadline,
        }, TestContext.Current.CancellationToken);

        Assert.True(baseline.Succeeded, baseline.Error);
        Assert.Empty(baseline.Experiments.Assigned);

        static IEnumerable<string> ArmsOf(string experiment) => AllArms.Where(a => a.StartsWith(experiment + "/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingRequiredInputFailsWithAClearError()
    {
        var plan = HomeFeedTestHost.Load().Plan();
        var request = new PipelineRequest { RequestId = "r", Inputs = new RequestInputs().Set("user_id", 1001L), Deadline = TimeSpan.FromSeconds(1) };

        var result = await new PipelineExecutor().ExecuteAsync(plan, request, TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("surface", result.Error);
    }

    /// <summary>exp_quality_weight/strong sets quality_weight to 0.8; exp_mmr_diversity/mmr deletes diversity_cap.</summary>
    [Theory]
    [InlineData("""{ "params": { "quality_weight": 0.5 } }""", "/params/quality_weight", "exp_quality_weight/strong", false)]
    [InlineData("""{ "params": { "quality_weight": 0.80 } }""", "/params/quality_weight", "exp_quality_weight/strong", true)]
    [InlineData("""{ "nodes": { "diversity_cap": null } }""", "/nodes/diversity_cap", "exp_mmr_diversity/mmr", true)]
    [InlineData("""{ "nodes": { "diversity_cap": { "when": null } } }""", "/nodes/diversity_cap/when", "exp_mmr_diversity/mmr", false)]
    public void ConflictingExperimentsInDifferentLayersAreRejected_EvenWhenTheyMakeTheSameChange(string patch, string path, string other, bool same)
    {
        var host = HomeFeedTestHost.LoadModified(root =>
        {
            File.WriteAllText(Path.Combine(root, "experiments", "exp_conflict.jsonc"), $$"""
                { "experiment_id": "exp_conflict", "pipeline_id": "home_feed", "owner": "t", "description": "d", "expires_at": "2099-01-01",
                  "arms": { "control": {}, "k": {{patch}} } }
                """);
            var release = Path.Combine(root, "releases", "home_feed.local.jsonc");
            File.WriteAllText(release, File.ReadAllText(release).Replace(
                "\"exp_quality_weight\":",
                "\"exp_conflict\": { \"layer\": \"conflict\" },\n    \"exp_quality_weight\":",
                StringComparison.Ordinal));
        });

        var compilation = host.Compile();

        Assert.False(compilation.Succeeded);
        var conflict = Assert.Single(compilation.Diagnostics, d => d.Code == "PATCH_CONFLICT");
        Assert.EndsWith(path, conflict.Pointer, StringComparison.Ordinal);
        Assert.Contains(other, conflict.Message);
        Assert.Contains("exp_conflict/k", conflict.Message);
        Assert.Equal(same, conflict.Message.Contains("the same change", StringComparison.Ordinal));
        Assert.Equal(same, conflict.Message.Contains("already made by the other", StringComparison.Ordinal));
    }

    [Fact]
    public void ArmReferencingAnotherArmsAdditionViolatesIndependence()
    {
        var host = HomeFeedTestHost.LoadModified(root =>
        {
            // Reads mmr_lambda, which only exp_mmr_diversity/mmr declares.
            File.WriteAllText(Path.Combine(root, "experiments", "exp_borrow.jsonc"), """
                { "experiment_id": "exp_borrow", "pipeline_id": "home_feed", "owner": "t", "description": "d", "expires_at": "2099-01-01",
                  "arms": { "control": {}, "borrow": { "nodes": { "fusion": { "config": { "multipliers": { "lambda": "param.mmr_lambda" } } } } } } }
                """);
            var release = Path.Combine(root, "releases", "home_feed.local.jsonc");
            File.WriteAllText(release, File.ReadAllText(release).Replace(
                "\"exp_quality_weight\":",
                "\"exp_borrow\": { \"layer\": \"extra\" },\n    \"exp_quality_weight\":",
                StringComparison.Ordinal));
        });

        var compilation = host.Compile();

        Assert.False(compilation.Succeeded);
        Assert.Contains(compilation.Diagnostics, d => d.IsError && d.Artifact == "experiment:exp_borrow" && d.Pointer.StartsWith("/arms/borrow/nodes/fusion", StringComparison.Ordinal));
    }

    private static string Describe(PipelineResult result) =>
        string.Join(";", result.Items.Select(i => $"{i.Rank}:{i.Id}:{string.Join(",", i.Columns.OrderBy(c => c.Key).Select(c => $"{c.Key}={c.Value}"))}"));

    private static TimelineSlot Slot(ExecutionPlan plan, string nodeId) => plan.Timeline.Single(s => s.NodeId == nodeId);
}
