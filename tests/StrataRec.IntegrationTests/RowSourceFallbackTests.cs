using StrataRec.Core.Columns;
using StrataRec.Core.Types;
using StrataRec.Core.Values;
using StrataRec.Hosting;
using StrataRec.Hosting.Replay;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Operators;
using StrataRec.Pipeline.Operators.Standard;
using StrataRec.Pipeline.Planning;
using StrataRec.Pipeline.Replay;

namespace StrataRec.IntegrationTests;

/// <remarks>
/// The primary is <c>ServiceSource@1</c> itself, wrapped so that it fails in a given way once it has appended its
/// candidates: every failure path of a node attempt ends in the same rollback.
/// </remarks>
public sealed class RowSourceFallbackTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData("fails")]
    [InlineData("throws")]
    [InlineData("returns late")]
    [InlineData("fails to commit")]
    public async Task APrimaryThatAppendedThenFailed_LeavesNoRows_SoTheFallbackServesTheIdsItShares_AndAReplayAgrees(string how)
    {
        // seed appends 5 and 6, and drop filters 6 out. The primary appends 7, which the fallback also returns, and fails.
        // The fallback answers [6, 7, 11, 22]: 6 stays filtered, 7 is the fallback's: the primary's dead row 7 does not
        // count as seen by the fallback's dedup.
        var plan = Compile(how, seed: true, primary: "[7]", backup: "[6, 7, 11, 22]", backupQuota: 4);

        var recorded = await Execute(plan, record: true);

        Assert.True(recorded.Succeeded, recorded.Error);
        Assert.Equal(new (long, string)[] { (5, "seed"), (7, "backup"), (11, "backup"), (22, "backup") }, Items(recorded));
        var recall = recorded.Outcomes.Single(o => o.NodeId == "recall");
        Assert.Equal(("recall_backup", 1, 4), (recall.ProducedBy, recall.RowsIn, recall.RowsOut));
        Assert.Equal(Failure(how) + "; served by fallback 'recall_backup'", recall.Detail);

        var replay = RunReplay.Create(recorded.Recording!, "/runs/0");
        var replayed = await Execute(plan, replay: replay);

        Assert.Empty(replay.Gaps);
        Assert.Equal(Items(recorded), Items(replayed));
        Assert.Equal(Outcomes(recorded), Outcomes(replayed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheFallback_ReturnsItsWholeQuota_WhenThePrimarysQuotaIsSmaller(bool primaryAppended)
    {
        // The position reserves max(primary 1, fallback 3) rows.
        var plan = Compile(primaryAppended ? "fails" : null, seed: false, primary: "[7]", backup: "[11, 22, 33]", backupQuota: 3);

        var result = await Execute(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(new long[] { 11, 22, 33 }, Items(result).Select(i => i.Id));
        Assert.Equal("recall_backup", result.Outcomes.Single(o => o.NodeId == "recall").ProducedBy);
    }

    [Fact]
    public async Task AFailedRowSource_WithFeaturesPrefetchedAcrossIt_EndsAsIfOnlyItsFallbackHadRun()
    {
        var (failing, failingEngine) = await RunHomeFeed(primaryFails: true);
        var (reference, _) = await RunHomeFeed(primaryFails: false);

        Assert.True(failing.Succeeded, failing.Error);
        Assert.Equal(("extra_backup", "gave up after appending; served by fallback 'extra_backup'"),
            (failing.Trace!.Single(n => n.NodeId == "extra").ProducedBy, failing.Trace!.Single(n => n.NodeId == "extra").Detail));
        LiveRunAssert.SameNodeOutcomes(reference, failing, "extra");
        Assert.Contains(failing.Items, i => i.Id.Int64Value == 43); // the id both returned
        Assert.DoesNotContain(failing.Items, i => i.Id.Int64Value == 42); // the failed primary's own
        Assert.Equal(Served(reference.Items), Served(failing.Items));
        Assert.Equal(reference.Trace!.Select(n => (n.NodeId, n.RowsIn, n.RowsOut)), failing.Trace!.Select(n => (n.NodeId, n.RowsIn, n.RowsOut)));

        var run = failing.Recording!.Runs[0];
        var attempt = run.ServiceCalls.FindAll(c => c.Role == "recall").Single(c => c.Service == "extra_primary").Seq;
        var items = run.FeatureCalls.Where(c => c.Source == "item_store").ToList();
        var prefetched = items.Where(c => c.Seq < attempt).SelectMany(c => c.Keys.EnumerateArray().Select(k => k.GetInt64())).ToList();
        var after = items.Where(c => c.Seq > attempt).SelectMany(c => c.Keys.EnumerateArray().Select(k => k.GetInt64())).ToList();
        Assert.Equal(47, prefetched.Count); // recall's candidates
        Assert.Empty(prefetched.Intersect(new long[] { 42, 43, 45, 48, 49 }));
        Assert.Subset(after.ToHashSet(), new HashSet<long> { 43, 45, 48, 49 });
        Assert.DoesNotContain(42L, after);

        var replayed = await failingEngine.ReplayAsync(ReplayBundleFile.Parse(ReplayBundleFile.Serialize(failing.Recording!)), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(replayed.Report.Diff.Identical, ReplayTests.Describe(replayed.Report));
        Assert.Empty(replayed.Report.Gaps);
        Assert.Equal(Served(failing.Items), Served(replayed.Result.Items));
    }

    private static async Task<(RecResult Result, RecEngine Engine)> RunHomeFeed(bool primaryFails)
    {
        var host = HomeFeedTestHost.LoadModified(root =>
        {
            const string pipeline = "pipelines/home_feed.jsonc";
            ReplayTests.Edit(root, "bindings/local.jsonc", "\"services\": {", """
                "services": {
                  "extra_primary": { "client": "memory_list@1", "items": [42, 43] },
                  "extra_backup": { "client": "memory_list@1", "items": [43, 45, 48, 49] },
                """);
            ReplayTests.Edit(root, pipeline, "\"two_tower\": 40, \"popular\": 20 }", "\"two_tower\": 40, \"popular\": 20, \"extra_primary\": 2, \"extra_backup\": 4 }");
            ReplayTests.Edit(root, pipeline, "\"coarse_k\": 30,", "\"coarse_k\": 100,");
            ReplayTests.Edit(root, pipeline, "\"final_top_k\": 10,", "\"final_top_k\": 100,");
            ReplayTests.Edit(root, pipeline, "\"safety_filter\": {", primaryFails
                ? """
                  "extra": { "order": 150, "op": "FailingRecall@1", "on_failure": "fallback", "fallback": "extra_backup", "fetch_barrier": false,
                             "config": { "service": "extra_primary", "limit_param": "recall_quotas.extra_primary" } },
                  "extra_backup": { "role": "fallback", "op": "NamedSource@1", "config": { "service": "extra_backup", "limit_param": "recall_quotas.extra_backup" } },
                  "safety_filter": {
                  """
                : """
                  "extra": { "order": 150, "op": "NamedSource@1", "fetch_barrier": false,
                             "config": { "service": "extra_backup", "limit_param": "recall_quotas.extra_backup" } },
                  "safety_filter": {
                  """);
        });
        var engine = new RecEngine(new PlanEnvironment
        {
            BaseDirectory = host.Root,
            Operators = OperatorRegistry.CreateDefault().Add(new NamedSourceFactory("NamedSource")).Add(new NamedSourceFactory("FailingRecall", "fails")),
        });
        var load = engine.Load(host.Request);
        Assert.True(load.Applied, string.Join("\n", load.Diagnostics));
        var result = await engine.ExecuteAsync(new RecRequest
        {
            PipelineId = "home_feed",
            RequestId = "req-extra",
            Inputs = HomeFeedTestHost.Inputs(1001, "explore"),
            Deadline = HomeFeedTestHost.Deadline,
            TimeMs = 1_767_225_600_000,
            Debug = new DebugOptions { Record = true, Trace = true, ForceArms = ReplayTests.ControlArms },
        }).AsTask().WaitAsync(Patience);
        return (result, engine);
    }

    private static List<string> Served(IReadOnlyList<RankedItem> items) =>
        items.Select(i => $"{i.Id.Int64Value}: " + string.Join(", ", i.Columns.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"))).ToList();

    private static string Failure(string how) => how switch
    {
        "fails" => "gave up after appending",
        "throws" => "InvalidOperationException: broke after appending",
        "returns late" => "timed out after 50 ms",
        _ => "left non-nullable column 'recall.primary_source' without a value on 1 of 2 live rows",
    };

    /// <param name="how">How the primary fails once it has appended its candidates; null for a primary whose source fails, so it appends nothing.</param>
    private static ExecutionPlan Compile(string? how, bool seed, string primary, string backup, int backupQuota)
    {
        var sources = $$"""
            "seed": { "client": "memory_list@1", "items": [5, 6] },
            "primary": { "client": "memory_list@1", "items": {{primary}}{{(how is null ? ", \"fail\": true" : "")}} },
            "backup": { "client": "memory_list@1", "items": {{backup}} }
            """;
        var seedNodes = seed
            ? """
              "seed": { "order": 50, "op": "NamedSource@1", "config": { "service": "seed", "limit_param": "quotas.seed" } },
              "drop": { "order": 60, "op": "ExpressionFilter@1", "config": { "predicate": "col.entity_id != 6" } },
              """
            : string.Empty;
        var timeout = how == "returns late" ? ", \"timeout_ms\": 50" : string.Empty;
        var pipeline = $$"""
            { "pipeline_id": "p", "entity_key_type": "int64",
              "param_schema": { "quotas": { "type": "map<string,int64>" }, "k": { "type": "int64" } },
              "params": { "quotas": { "seed": 2, "primary": 1, "backup": {{backupQuota}} }, "k": 10 },
              "nodes": {
                {{seedNodes}}
                "recall": { "order": 100, "op": "{{(how is null ? "NamedSource@1" : "FailingRecall@1")}}", "on_failure": "fallback", "fallback": "recall_backup"{{timeout}},
                            "config": { "service": "primary", "limit_param": "quotas.primary" } },
                "recall_backup": { "role": "fallback", "op": "NamedSource@1", "config": { "service": "backup", "limit_param": "quotas.backup" } } },
              "output": { "limit_param": "k", "columns": { "primary": "col.recall.primary_source" } } }
            """;
        var operators = OperatorRegistry.CreateDefault().Add(new NamedSourceFactory("NamedSource")).Add(new NamedSourceFactory("FailingRecall", how ?? "fails"));
        return MiniWorkspace.Compile(sources, pipeline, operators: operators);
    }

    private static async Task<PipelineResult> Execute(ExecutionPlan plan, bool record = false, RunReplay? replay = null) =>
        await new PipelineExecutor().ExecuteAsync(plan, new PipelineRequest
        {
            RequestId = "r",
            Inputs = new RequestInputs(),
            TimeMs = 1_767_225_600_000,
            Deadline = replay is null ? TimeSpan.FromSeconds(600) : RunReplay.Deadline,
            Record = record,
            Replay = replay,
        }).AsTask().WaitAsync(Patience);

    private static List<(long Id, string Primary)> Items(PipelineResult result) =>
        result.Items.Select(i => (i.Id.Int64Value, i.Columns["primary"].AsString())).ToList();

    private static List<(string, NodeOutcomeKind, string?, string?, int, int)> Outcomes(PipelineResult result) =>
        result.Outcomes.Select(o => (o.NodeId, o.Kind, o.Detail, o.ProducedBy, o.RowsIn, o.RowsOut)).ToList();

    /// <summary>
    /// <c>ServiceSource@1</c> that also writes its service's name on the rows it appends, in non-nullable
    /// <c>recall.primary_source</c>, and then fails as <paramref name="how"/> says (null: it does not).
    /// </summary>
    internal sealed class NamedSourceFactory(string op, string? how = null) : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } =
            new(op, 1, Effects.RowSource, typeof(ServiceSourceConfig), "ServiceSource@1 that names the service of its rows, and may fail after appending.");

        public Operator? Compile(OperatorCompileContext context) =>
            new ServiceSourceFactory().Compile(context) is { } source
            && context.TryWriteColumn("recall.primary_source", "/service", ColumnType.String, out var named)
                ? new NamedSource(source, context.BindConfig<ServiceSourceConfig>()!.Service, how, named)
                : null;

        private sealed class NamedSource(Operator source, string service, string? how, OutputColumn named) : Operator
        {
            public override int GetRowLimit(ReadOnlySpan<ScalarValue> parameters) => source.GetRowLimit(parameters);

            public override async ValueTask ExecuteAsync(OperatorContext context)
            {
                var before = context.Table.PhysicalRowCount;
                await source.ExecuteAsync(context);
                var names = (StringColumn)context.Output(named);
                for (var row = before; row < context.Table.PhysicalRowCount; row++)
                {
                    names.Set(row, service);
                }

                if (how is null)
                {
                    return;
                }

                Assert.True(context.Table.PhysicalRowCount > before, "the primary appended nothing");
                Assert.Equal(before, context.Table.FindRow(context.Table.GetKey(before)));
                switch (how)
                {
                    case "fails":
                        context.Fail("gave up after appending");
                        break;
                    case "throws":
                        throw new InvalidOperationException("broke after appending");
                    case "returns late":
                        Assert.True(context.CancellationToken.WaitHandle.WaitOne(Patience));
                        break;
                    default:
                        names.SetMissing(before);
                        break;
                }
            }
        }
    }
}
