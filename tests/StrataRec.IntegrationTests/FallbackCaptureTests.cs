using StrataRec.Artifacts.Model;
using StrataRec.Core.Bindings;
using StrataRec.Experiments.Compilation;
using StrataRec.Hosting;
using StrataRec.Logging;
using StrataRec.Pipeline.Planning;
using StrataRec.Pipeline.Sources;
using StrataRec.Core.Services;

namespace StrataRec.IntegrationTests;

/// <summary>
/// Pipeline <c>primary</c> recalls (tap <c>recalled</c> captures after it), then a node whose source fails fails it;
/// <c>backup</c> serves, with an output tap.
/// </summary>
public sealed class FallbackCaptureTests
{
    [Fact]
    public async Task ACapturingRequest_GetsTheBatchesOfBothRuns_InRunOrder()
    {
        var root = Workspace();
        var sink = new InMemoryLogSink();
        RecResult written;
        RecResult captured;
        await using (var logs = new LogPipeline(sink))
        await using (var engine = new RecEngine(new PlanEnvironment { BaseDirectory = root }, logs: logs))
        {
            ServiceCollectionExtensions.LoadWorkspace(engine, root, "local", ["primary"]).ThrowIfErrors("load");
            written = await engine.ExecuteAsync(Request("written", captureLogs: false), TestContext.Current.CancellationToken);
            await logs.FlushAsync(TestContext.Current.CancellationToken);
            Assert.Equal([("backup", "served"), ("primary", "recalled")], sink.Snapshot().Where(b => b.RequestId == "written").Select(b => (b.PipelineId, b.TapId)).Order());

            captured = await engine.ExecuteAsync(Request("captured", captureLogs: true), TestContext.Current.CancellationToken);
            await logs.FlushAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(("backup", "backup"), (written.ServedBy, captured.ServedBy));
        Assert.True(captured.Succeeded, captured.Error);
        var manifests = sink.Snapshot().Where(b => b.RequestId == "written").ToDictionary(b => b.PipelineId, b => b.ManifestId);
        Assert.Equal([("primary", "recalled", manifests["primary"]), ("backup", "served", manifests["backup"])],
            captured.LogBatches!.Select(b => (b.PipelineId, b.TapId, b.ManifestId)));
        Assert.Equal(captured.ManifestId, manifests["backup"]);
        Assert.DoesNotContain(sink.Snapshot(), b => b.RequestId == "captured");
    }

    [Fact]
    public async Task ACapturingRequestCancelledInItsFallback_RecordsThatItsBatchesWentNowhere()
    {
        var root = Workspace(backupSource: BlockingSources.TypeName);
        var sources = new BlockingSources();
        await using var engine = new RecEngine(new PlanEnvironment
        {
            BaseDirectory = root,
            Bindings = PlanEnvironment.DefaultBindings().Add(sources),
        });
        ServiceCollectionExtensions.LoadWorkspace(engine, root, "local", ["primary"]).ThrowIfErrors("load");
        ReplayBundle? delivered = null;
        using var cancel = new CancellationTokenSource();

        var running = engine.ExecuteAsync(Request("cancelled", captureLogs: true, onRecording: bundle => delivered = bundle), cancel.Token).AsTask();
        await sources.Started.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.NotNull(delivered);
        Assert.Equal(["primary", "backup"], delivered.Runs.Select(r => r.PipelineId));
        Assert.All(delivered.Runs, run => Assert.Equal("none", run.Sampling.Logs));
        Assert.All(delivered.Runs, run => Assert.Contains(run.Sampling.Groups, g => g is { Group: "all", EffectiveRate: 1.0, Sampled: true }));
    }

    private static RecRequest Request(string requestId, bool captureLogs, Action<ReplayBundle>? onRecording = null) => new()
    {
        PipelineId = "primary",
        RequestId = requestId,
        Inputs = new Core.Values.RequestInputs(),
        Deadline = TimeSpan.FromSeconds(60),
        Debug = new DebugOptions { CaptureLogs = captureLogs, OnRecording = onRecording },
    };

    private static string Workspace(string backupSource = "memory_list@1")
    {
        var root = Directory.CreateTempSubdirectory("stratarec-fallback-capture-").FullName;
        foreach (var dir in new[] { "catalog", "bindings", "pipelines", "fixtures" })
        {
            Directory.CreateDirectory(Path.Combine(root, dir));
        }

        File.Copy(Path.Combine(HomeFeedTestHost.SampleRoot(), "fixtures", "recall_popular.json"), Path.Combine(root, "fixtures", "recall_popular.json"));
        File.WriteAllText(Path.Combine(root, "catalog", "c.jsonc"), """{ "catalog_id": "c" }""");
        File.WriteAllText(Path.Combine(root, "bindings", "local.jsonc"), $$"""
            { "environment": "local",
              "services": {
                "broken":  { "client": "memory_list@1", "items": [1, 2, 3], "fail": true },
                "popular": { "client": "memory_list@1", "data_file": "fixtures/recall_popular.json" },
                "backup":  { "client": "{{backupSource}}", "data_file": "fixtures/recall_popular.json" } } }
            """);
        File.WriteAllText(Path.Combine(root, "pipelines", "primary.jsonc"), """
            { "pipeline_id": "primary", "fallback_pipeline": "backup",
              "param_schema": { "quotas": { "type": "map<string,int64>" }, "more_quotas": { "type": "map<string,int64>" }, "k": { "type": "int64" } },
              "params": { "quotas": { "popular": 10 }, "more_quotas": { "broken": 10 }, "k": 5 },
              "nodes": {
                "recall": { "order": 100, "op": "ServiceSource@1", "config": { "service": "popular", "limit_param": "quotas.popular", "rank_col": "recall.rank" } },
                "more":   { "order": 200, "op": "ServiceSource@1", "config": { "service": "broken", "limit_param": "more_quotas.broken" }, "on_failure": "fail_request" } },
              "funnel_groups": { "all": { "key": ["ctx.request.id"], "rate": 1.0 } },
              "log_taps": { "recalled": { "group": "all", "attach": { "after": "recall" }, "columns": { "rank": "col.recall.rank" } } },
              "output": { "limit_param": "k", "columns": { "rank": "col.recall.rank" } } }
            """);
        File.WriteAllText(Path.Combine(root, "pipelines", "backup.jsonc"), """
            { "pipeline_id": "backup",
              "param_schema": { "quotas": { "type": "map<string,int64>" }, "k": { "type": "int64" } },
              "params": { "quotas": { "backup": 10 }, "k": 5 },
              "nodes": { "recall": { "order": 100, "op": "ServiceSource@1", "config": { "service": "backup", "limit_param": "quotas.backup", "rank_col": "recall.rank" } } },
              "funnel_groups": { "all": { "key": ["ctx.request.id"], "rate": 1.0 } },
              "log_taps": { "served": { "group": "all", "attach": { "output": true }, "columns": { "rank": "col.recall.rank" } } },
              "output": { "limit_param": "k", "columns": { "rank": "col.recall.rank" } } }
            """);
        return root;
    }

    /// <summary>A list source that says it started and then waits until its call is cancelled.</summary>
    private sealed class BlockingSources : IBindingFactory<IServiceClient>
    {
        public const string TypeName = "blocking_list@1";

        private readonly MemoryListServiceFactory _inner = new();

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Type => TypeName;

        public Type SettingsType => _inner.SettingsType;

        public IServiceClient Create(BindingContext context) => new Source(this);

        private sealed class Source(BlockingSources owner) : IServiceClient
        {
            public async ValueTask<ServiceStatus> CallAsync(ServiceCall query, IServiceResponse sink, CancellationToken cancellationToken)
            {
                owner.Started.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return ServiceStatus.Ok;
            }
        }
    }
}
