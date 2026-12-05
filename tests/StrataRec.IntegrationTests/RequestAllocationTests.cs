using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using StrataRec.Core.Bindings;
using StrataRec.Core.Diagnostics;
using StrataRec.Core.Keys;
using StrataRec.Core.Services;
using StrataRec.Hosting;
using StrataRec.Models;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Planning;

namespace StrataRec.IntegrationTests;

/// <remarks>In the listener collection: another test's listener would run its callbacks on the measuring thread.</remarks>
[Collection(ProcessWideListenersCollection.Name)]
public sealed class RequestAllocationTests
{
    [Fact]
    public void HomeFeedRequest_AllocationDoesNotGrowWithTheCandidateCount()
    {
        var small = Measure(Plan(250));
        var large = Measure(Plan(4_000));

        Assert.True(large - small < 4 * 1024, $"250 candidates: {small} B per request, 4,000 candidates: {large} B per request");
    }

    [Fact]
    public void HomeFeedRequest_CostsWhatItReads_NotWhatTheCatalogDeclares()
    {
        var lean = Plan(250);
        var wide = HomeFeedTestHost.LoadModified(root =>
        {
            Scale(root, 250);
            AddUnusedFeatures(root, 2_000);
        }).Plan();

        Assert.Equal(
            (lean.Features.Features.Count, lean.Schema.SlotCount, lean.Schema.ContextFields.Count, lean.Schema.Columns.Count),
            (wide.Features.Features.Count, wide.Schema.SlotCount, wide.Schema.ContextFields.Count, wide.Schema.Columns.Count));
        var leanBytes = Measure(lean);
        var wideBytes = Measure(wide);
        Assert.True(wideBytes - leanBytes < 256, $"the sample's catalog: {leanBytes} B per request, with 2,000 unused features: {wideBytes} B per request");
    }

    [Fact]
    public void AnExplainedRequest_CostsWhatItsTargetsAndNodesCost_NotWhatItsCandidatesCost()
    {
        // The ids are early in both recall lists.
        var smallPlan = Plan(250);
        var largePlan = Plan(4_000);
        var plain = Measure(smallPlan);
        var small = Measure(smallPlan, explain: true);
        var large = Measure(largePlan, explain: true);

        Assert.True(small > plain, $"explaining allocated nothing: {plain} B without, {small} B with");
        Assert.True(large - small < 4 * 1024, $"explained, 250 candidates: {small} B per request, 4,000 candidates: {large} B per request");
    }

    [Fact]
    public void HomeFeedRequest_WithAMeterListener_AllocatesNothingMoreAndDoesNotGrow()
    {
        var smallPlan = Plan(250);
        var largePlan = Plan(4_000);
        var quiet = Measure(smallPlan);

        long measurements = 0;
        long small, large;
        using (var listener = new MeterListener())
        {
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == StrataRecTelemetry.Name)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>((_, _, _, _) => Interlocked.Increment(ref measurements));
            listener.SetMeasurementEventCallback<double>((_, _, _, _) => Interlocked.Increment(ref measurements));
            listener.Start();
            small = Measure(smallPlan);
            large = Measure(largePlan);
        }

        Assert.True(measurements > 0);
        Assert.True(small <= quiet, $"without a listener: {quiet} B per request, with one: {small} B");
        Assert.True(large - small < 4 * 1024, $"with a listener, 250 candidates: {small} B per request, 4,000 candidates: {large} B per request");
    }

    [Fact]
    public void EngineRequest_WithAMeterListener_AllocatesNothingMore()
    {
        var host = HomeFeedTestHost.LoadModified(root => Scale(root, 250));
        var engine = new RecEngine(host.Environment);
        Assert.True(engine.Load(host.Request).Applied);
        var request = new RecRequest
        {
            PipelineId = "home_feed",
            RequestId = "req-alloc",
            Inputs = HomeFeedTestHost.Inputs(1001, "home"),
            Assignment = new[] { "exp_quality_weight/control", "exp_mmr_diversity/control" },
            Deadline = HomeFeedTestHost.Deadline,
            TimeMs = 1_767_225_600_000,
        };
        var quiet = MeasureBest(() => engine.ExecuteAsync(request), r => r.Items.Count);

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == StrataRecTelemetry.Name)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(static (_, _, _, _) => { });
        listener.SetMeasurementEventCallback<double>(static (_, _, _, _) => { });
        listener.Start();
        var observed = MeasureBest(() => engine.ExecuteAsync(request), r => r.Items.Count);

        Assert.True(observed <= quiet, $"without a listener: {quiet} B per request, with one: {observed} B");
    }

    [Fact]
    public async Task ARequestsTemporaries_AreBackInThePoolBeforeItEnds()
    {
        var pool = new PeakPool();
        var executor = new PipelineExecutor(pool);

        var result = await executor.ExecuteAsync(Plan(4_000), HomeFeedTestHost.NewRequest(), TestContext.Current.CancellationToken);

        Assert.Equal(10, result.Items.Count);
        Assert.Equal(0, pool.Outstanding);
        Assert.True(pool.PeakBytes * 100 < pool.TotalBytes * 80,
            $"at most {pool.PeakBytes} B were out at once of the {pool.TotalBytes} B rented in all");
    }

    [Fact]
    public async Task ARequestThatCutItsRows_HoldsLessWhileItCallsItsModel_ThanOneToldNotToCompact_AndNothingOfItsFetches()
    {
        var (compacted, rented) = await OutAtTheModelCall(compact: "auto");
        var (kept, _) = await OutAtTheModelCall(compact: "never");

        Assert.True(compacted * 4 < kept * 3, $"out at the model call: {compacted} B after the compaction, {kept} B without one");

        // What its fetches rented to ask for the features and to receive them went back as each was backfilled.
        Assert.True(compacted * 4 < rented, $"out at the model call: {compacted} B of the {rented} B the request rents");
    }

    /// <summary>
    /// The bytes a 4,000-candidate request has out when its model is called, after <c>coarse_top_k</c> kept 30 rows, and
    /// the bytes it rents in all.
    /// </summary>
    private static async Task<(long Out, long Rented)> OutAtTheModelCall(string compact)
    {
        var host = HomeFeedTestHost.LoadModified(root =>
        {
            Scale(root, 4_000);
            PlanFeatureClosureTests.EditJson(root, "pipelines/home_feed.jsonc", pipeline => pipeline["nodes"]!["coarse_top_k"]!["compact"] = compact);
        });
        var pool = new PeakPool();
        var models = new WatchedModels(pool);
        var engine = new RecEngine(
            new PlanEnvironment { BaseDirectory = host.Root, Bindings = TestBindings.With(models) }, executor: new PipelineExecutor(pool));
        var load = engine.Load(host.Request);
        Assert.True(load.Applied, string.Join("\n", load.Diagnostics));

        var result = await engine.ExecuteAsync(
            new RecRequest
            {
                PipelineId = "home_feed",
                RequestId = "req-held",
                Inputs = HomeFeedTestHost.Inputs(1001, "home"),
                Assignment = new[] { "exp_quality_weight/control", "exp_mmr_diversity/control" },
                Deadline = HomeFeedTestHost.Deadline,
                TimeMs = 1_767_225_600_000,
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(10, result.Items.Count);
        Assert.Equal(0, pool.Outstanding);
        return (Assert.Single(models.OutAtCalls), pool.TotalBytes);
    }

    /// <summary>The CTR model (linear@1), noting what the pool has out each time it is called.</summary>
    private sealed class WatchedModels(PeakPool pool) : IBindingFactory<IServiceClient>
    {
        private readonly LinearModelClientFactory _inner = new();

        public List<long> OutAtCalls { get; } = new();

        public string Type => _inner.Type;

        public Type SettingsType => _inner.SettingsType;

        public IServiceClient Create(BindingContext context) => context.Name == "ctr_model" ? new Client(_inner.Create(context), this, pool) : _inner.Create(context);

        private sealed class Client(IServiceClient inner, WatchedModels owner, PeakPool pool) : IServiceClient
        {
            public ValueTask<ServiceSignature> DescribeAsync(string model, string? version, CancellationToken cancellationToken) =>
                inner.DescribeAsync(model, version, cancellationToken);

            public ValueTask<ServiceStatus> CallAsync(ServiceCall call, IServiceResponse response, CancellationToken cancellationToken)
            {
                owner.OutAtCalls.Add(pool.OutBytes);
                return inner.CallAsync(call, response, cancellationToken);
            }
        }
    }

    private sealed class PeakPool : Core.Memory.IBufferPool
    {
        private readonly object _gate = new();
        private long _out;

        public int Outstanding { get; private set; }

        public long OutBytes
        {
            get
            {
                lock (_gate)
                {
                    return _out;
                }
            }
        }

        public long PeakBytes { get; private set; }

        public long TotalBytes { get; private set; }

        public T[] Rent<T>(int minimumLength)
        {
            var array = new T[Math.Max(1, minimumLength)];
            lock (_gate)
            {
                Outstanding++;
                _out += Size(array);
                TotalBytes += Size(array);
                PeakBytes = Math.Max(PeakBytes, _out);
            }

            return array;
        }

        public void Return<T>(T[] array, bool clearArray)
        {
            lock (_gate)
            {
                Outstanding--;
                _out -= Size(array);
            }
        }

        private static long Size<T>(T[] array) => (long)array.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
    }

    private static ExecutionPlan Plan(int candidates) => HomeFeedTestHost.LoadModified(root => Scale(root, candidates)).Plan();

    private static long Measure(ExecutionPlan plan, bool explain = false)
    {
        var executor = new PipelineExecutor();
        var request = HomeFeedTestHost.NewRequest();
        if (explain)
        {
            request = new PipelineRequest
            {
                RequestId = request.RequestId,
                Inputs = request.Inputs,
                Deadline = request.Deadline,
                TimeMs = request.TimeMs,
                ExplainIds = new[] { EntityKey.FromInt64(1), EntityKey.FromInt64(2), EntityKey.FromInt64(3) },
            };
        }

        return MeasureBest(() => executor.ExecuteAsync(plan, request), r => r.Items.Count);
    }

    /// <summary>
    /// The sample's in-memory sources have no latency, so the whole request runs synchronously here.
    /// </summary>
    private static long MeasureBest<T>(Func<ValueTask<T>> run, Func<T, int> items)
    {
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(10, items(run().AsTask().GetAwaiter().GetResult()));
        }

        var best = long.MaxValue;
        for (var round = 0; round < 3; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var pending = run();
            var completed = pending.IsCompletedSuccessfully;
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(completed, "the request did not complete synchronously; its allocations would be missed");
            Assert.Equal(10, items(pending.Result));
            best = Math.Min(best, allocated);
        }

        return best;
    }

    /// <summary>
    /// Everything that legitimately scales with the rows a stage keeps is held constant: one fetch chunk (max_batch),
    /// and coarse_k stays 30, so the model, the logged rows and the decoded category strings are the same at both
    /// sizes.
    /// </summary>
    private static void Scale(string root, int candidates)
    {
        var random = new Random(20261113);
        var categories = new[] { "music", "food", "sports", "travel", "tech", "news" };
        var items = new StringBuilder("{");
        for (var id = 1; id <= candidates; id++)
        {
            items.Append(id == 1 ? "\n" : ",\n").Append(CultureInfo.InvariantCulture, $$"""
                "{{id}}": { "i_age_h": {{random.NextDouble() * 500:F1}}, "i_author_id": {{100 + random.Next(300)}}, "i_category": "{{categories[random.Next(categories.Length)]}}",
                  "i_clk_7d": {{random.Next(1000)}}.0, "i_imp_7d": {{1000 + random.Next(20000)}}.0, "i_report_rate": {{random.NextDouble() * 0.06:F4}}, "i_safe": {{(random.Next(20) != 0 ? "true" : "false")}},
                  "i_emb": [0.1, 0.2, 0.3, 0.4] }
                """);
        }

        File.WriteAllText(Path.Combine(root, "fixtures", "items.json"), items.Append("\n}").ToString());

        var authors = new StringBuilder();
        for (var id = 100; id < 400; id++)
        {
            authors.Append(CultureInfo.InvariantCulture, $"{{\"key\": {id}, \"version\": 1, \"fields\": {{\"a_followers\": {random.Next(1_000_000)}.0}}}}\n");
        }

        File.WriteAllText(Path.Combine(root, "fixtures", "author_snapshot", "part-0000.jsonl"), authors.ToString());

        var twoTower = candidates * 2 / 3;
        var popular = candidates - twoTower;
        File.WriteAllText(Path.Combine(root, "fixtures", "recall_vectors.json"), RecallVectors(1, twoTower));
        File.WriteAllText(Path.Combine(root, "fixtures", "recall_popular.json"), RecallList(candidates - popular - (popular / 2) + 1, popular));

        var pipeline = Path.Combine(root, "pipelines", "home_feed.jsonc");
        File.WriteAllText(pipeline, File.ReadAllText(pipeline)
            .Replace("\"min\": 0, \"max\": 1000 }", "\"min\": 0, \"max\": 1000000 }", StringComparison.Ordinal)
            .Replace("\"two_tower\": 40, \"popular\": 20", $"\"two_tower\": {twoTower}, \"popular\": {popular}", StringComparison.Ordinal));
        var bindings = Path.Combine(root, "bindings", "local.jsonc");
        File.WriteAllText(bindings, File.ReadAllText(bindings).Replace("\"max_batch\": 25", "\"max_batch\": 10000", StringComparison.Ordinal));
    }

    internal static void AddUnusedFeatures(string root, int count)
    {
        var quarter = (count - Math.Min(20, count)) / 4;
        PlanFeatureClosureTests.EditJson(root, "catalog/home_feed.jsonc", catalog =>
        {
            var features = catalog["features"]!.AsObject();
            var derived = catalog["derived_features"]!.AsObject();
            for (var i = 0; i < quarter; i++)
            {
                features[$"item.unused_{i}"] = new JsonObject { ["type"] = "float32", ["source"] = "item_store", ["field"] = $"i_unused_{i}" };
                features[$"user.unused_{i}"] = new JsonObject { ["type"] = "float32", ["source"] = "user_store", ["field"] = $"u_unused_{i}", ["default"] = 0.0 };
                derived[$"item.unused_d{i}"] = new JsonObject { ["type"] = "float32", ["expr"] = $"(col.item.unused_{i} ?? 0.0) + col.item.clicks_7d" };
                derived[$"user.unused_d{i}"] = new JsonObject { ["type"] = "float32", ["expr"] = $"ctx.user.unused_{i} * ctx.user.tenure_days" };
            }

            for (var i = 0; i < count - (4 * quarter); i++)
            {
                features[$"author.unused_{i}"] = new JsonObject { ["type"] = "float32", ["source"] = "author_store", ["field"] = $"a_unused_{i}" };
            }
        });
    }

    /// <summary>
    /// The two-tower index: <paramref name="count"/> items from <paramref name="firstId"/>, each vector <c>[s, s, s]</c>, so
    /// every user embedding of the sample (a unit axis, or the cold-start default) retrieves them in id order, scores from 1
    /// down to above 0.5 (above the binding's <c>min_score</c>).
    /// </summary>
    private static string RecallVectors(int firstId, int count)
    {
        var items = new StringBuilder("{ \"items\": [");
        for (var i = 0; i < count; i++)
        {
            var s = (1.0 - (0.5 * i / count)).ToString("F5", CultureInfo.InvariantCulture);
            items.Append(i == 0 ? string.Empty : ", ").Append(CultureInfo.InvariantCulture, $"{{ \"id\": {firstId + i}, \"vector\": [{s}, {s}, {s}] }}");
        }

        return items.Append("] }").ToString();
    }

    private static string RecallList(int firstId, int count)
    {
        var list = new StringBuilder("{ \"items\": [");
        for (var i = 0; i < count; i++)
        {
            list.Append(i == 0 ? string.Empty : ", ").Append(CultureInfo.InvariantCulture, $"{{ \"id\": {firstId + i}, \"score\": {1.0 - (i / (double)count):F5} }}");
        }

        return list.Append("] }").ToString();
    }
}
