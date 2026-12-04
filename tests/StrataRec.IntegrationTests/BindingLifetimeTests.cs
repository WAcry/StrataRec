using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using StrataRec.Artifacts.Model;
using StrataRec.Core.Bindings;
using StrataRec.Core.Diagnostics;
using StrataRec.Core.Keys;
using StrataRec.Experiments.Compilation;
using StrataRec.Features.Connectors;
using StrataRec.Features.Runtime;
using StrataRec.Hosting;
using StrataRec.Hosting.Bindings;
using StrataRec.Hosting.Replay;
using StrataRec.Hosting.Workspace;
using StrataRec.Models;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Planning;
using StrataRec.Pipeline.Sources;
using StrataRec.Core.Services;

namespace StrataRec.IntegrationTests;

public sealed class BindingLifetimeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ASwapDuringAnInFlightRequest_KeepsTheReplacedPlansClientUntilTheRequestEnds()
    {
        var models = new ScriptedModels();
        var root = Workspace(generation: 1);
        await using var engine = new RecEngine(Environment(root, models));
        Assert.True((await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken)).Applied);
        var old = Assert.Single(models.Created);
        var instances = engine.Bindings.InstanceCount;

        models.HoldCalls();
        var running = engine.ExecuteAsync(Request("req-in-flight"), TestContext.Current.CancellationToken).AsTask();
        await models.CallStarted.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);

        Rebind(root, generation: 2);
        Assert.True((await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken)).Applied);
        var current = Assert.Single(models.Created, c => c != old);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(old.Disposed.Task.IsCompleted);

        models.ReleaseCalls();
        Assert.True((await running.WaitAsync(Wait, TestContext.Current.CancellationToken)).Succeeded);
        await old.Disposed.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.False(current.Disposed.Task.IsCompleted);
        Assert.True((await engine.ExecuteAsync(Request("req-after"), TestContext.Current.CancellationToken)).Succeeded);
        Assert.Equal(instances, engine.Bindings.InstanceCount);
    }

    [Fact]
    public async Task ACallAbandonedAtItsTimeout_KeepsTheReplacedPlansClientUntilItReturns()
    {
        var models = new ScriptedModels();
        var root = Workspace(generation: 1, modelTimeoutMs: 100);
        await using var engine = new RecEngine(Environment(root, models));
        Assert.True((await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken)).Applied);
        var old = Assert.Single(models.Created);
        models.HoldCalls();

        var result = await engine.ExecuteAsync(Request("req-abandoning"), TestContext.Current.CancellationToken).AsTask().WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.True(result.Succeeded);
        Assert.Contains(result.Trace!, o => o is { NodeId: "ctr_ranker", Kind: NodeOutcomeKind.Fallback, ProducedBy: "ctr_backup" });

        Rebind(root, generation: 2);
        Assert.True((await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken)).Applied);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(old.Disposed.Task.IsCompleted);

        models.ReleaseCalls();
        await old.Disposed.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Equal(1, old.Calls);
    }

    [Fact]
    public async Task APlanWhoseClientFailsToLoad_IsRejectedAtTheBinding_AndReturnsItsLease()
    {
        var models = new ScriptedModels();
        var root = Workspace(generation: 1);
        await using var engine = new RecEngine(Environment(root, models));
        Assert.True((await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken)).Applied);
        var served = Assert.Single(models.Created);
        var instances = engine.Bindings.InstanceCount;

        models.Load = (_, _) => throw new BindingException("/model_file", "The model file 'ctr.bin' does not exist.", "check the path");
        Rebind(root, generation: 2);
        var load = await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(load.Applied);
        var error = Assert.Single(load.Diagnostics, d => d.IsError);
        Assert.Equal(("BINDING_LOAD_FAILED", "bindings:local", "/services/ctr_model/model_file", "check the path"),
            (error.Code, error.Artifact, error.Pointer, error.Hint));
        var failed = Assert.Single(models.Created, c => c != served);
        await failed.Disposed.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.False(served.Disposed.Task.IsCompleted);
        Assert.Equal(instances, engine.Bindings.InstanceCount);
        Assert.True((await engine.ExecuteAsync(Request("req-still-served"), TestContext.Current.CancellationToken)).Succeeded);
    }

    [Fact]
    public async Task AClientWhoseLoadFailureCannotBeDescribed_IsRejected_AndNeverCalled()
    {
        var models = new ScriptedModels { Load = (_, _) => throw new UnreadableException() };
        var root = Workspace(generation: 1);
        await using var engine = new RecEngine(Environment(root, models));

        var load = await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(load.Applied);
        var error = Assert.Single(load.Diagnostics, d => d.IsError);
        Assert.Equal(("BINDING_LOAD_FAILED", "bindings:local", "/services/ctr_model"), (error.Code, error.Artifact, error.Pointer));
        Assert.Contains(typeof(UnreadableException).FullName!, error.Message, StringComparison.Ordinal);
        Assert.False((await engine.ExecuteAsync(Request("req-never-served"), TestContext.Current.CancellationToken)).Succeeded);
        var client = Assert.Single(models.Created);
        Assert.Equal(0, client.Calls);
        await client.Disposed.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AnEngineDisposalDuringAClientsLoad_CancelsIt_AndDisposesTheClientOnceTheLoadReturns()
    {
        var models = new ScriptedModels();
        var loading = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        models.Load = async (_, token) =>
        {
            loading.SetResult(token);
            await finish.Task;
        };
        var root = Workspace(generation: 1);
        var engine = new RecEngine(Environment(root, models), bindingOptions: new BindingHostOptions { ShutdownTimeout = TimeSpan.FromMilliseconds(100) });
        var load = engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken);
        var token = await loading.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);

        await engine.DisposeAsync().AsTask().WaitAsync(Wait, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => load.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.True(token.IsCancellationRequested);
        var client = Assert.Single(models.Created);
        Assert.False(client.Disposed.Task.IsCompleted);

        finish.SetResult();
        await client.Disposed.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.ExecuteAsync(Request("req-late"), TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task EngineDisposalIsBounded_AndARequestStillRunningKeepsItsClientUntilItEnds()
    {
        var models = new ScriptedModels();
        var root = Workspace(generation: 1);
        var engine = new RecEngine(Environment(root, models), bindingOptions: new BindingHostOptions { ShutdownTimeout = TimeSpan.FromMilliseconds(100) });
        Assert.True((await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken)).Applied);
        var client = Assert.Single(models.Created);
        models.HoldCalls();
        var running = engine.ExecuteAsync(Request("req-at-shutdown"), TestContext.Current.CancellationToken).AsTask();
        await models.CallStarted.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);

        await engine.DisposeAsync().AsTask().WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.False(client.Disposed.Task.IsCompleted);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.ExecuteAsync(Request("req-after-shutdown"), TestContext.Current.CancellationToken).AsTask());
        models.ReleaseCalls();
        Assert.True((await running.WaitAsync(Wait, TestContext.Current.CancellationToken)).Succeeded);
        await client.Disposed.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ASignatureTheClientKnowsOnlyOnceLoaded_IsCheckedBeforeThePlanIsServed()
    {
        var models = new ScriptedModels
        {
            Signature = (client, _, _) => client.Loads == 0
                ? throw new InvalidOperationException("asked before the load")
                : new ServiceSignature(
                    [new TensorSpec("smoothed_ctr", TensorElementType.Float32, [-1])],
                    [new TensorSpec("p_click", TensorElementType.Float32, [-1])]),
        };
        var root = Workspace(generation: 1);
        await using var engine = new RecEngine(Environment(root, models));

        var load = await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(load.Applied);
        var error = Assert.Single(load.Diagnostics, d => d.Code == "SERVICE_SIGNATURE"); // and the tap that reads the node's inputs
        Assert.Equal(("pipeline:home_feed", "/nodes/ctr_ranker/config/inputs/log_followers"), (error.Artifact, error.Pointer));
        Assert.Contains("has no input 'log_followers'", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, Assert.Single(models.Created).Loads);

        var validated = PlanCompiler.Compile(Compile(root), Environment(root, models));
        Assert.True(validated.Succeeded, string.Join("\n", validated.Diagnostics));
    }

    [Fact]
    public async Task AMissingSecret_RejectsThePlanAtItsSetting()
    {
        var models = new ScriptedModels();
        var root = Workspace(generation: 1, credentials: "secret://ctr-token");
        await using var engine = new RecEngine(Environment(root, models), bindingOptions: new BindingHostOptions { Secrets = new Store() });

        var load = await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(load.Applied);
        var error = Assert.Single(load.Diagnostics, d => d.IsError);
        Assert.Equal(("BINDING_LOAD_FAILED", "bindings:local", "/services/ctr_model/credentials"), (error.Code, error.Artifact, error.Pointer));
        Assert.Contains("no secret 'ctr-token'", error.Message, StringComparison.Ordinal);
        Assert.Contains("add the secret 'ctr-token'", error.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASecretsValue_ReachesItsClient_AndNoDiagnosticLogTraceOrRecording()
    {
        const string Value = "s3cr3t-value-7f2a";
        var logs = new ListLoggerFactory();
        var models = new ScriptedModels();
        var root = Workspace(generation: 1, credentials: "secret://ctr-token");
        await using var engine = new RecEngine(Environment(root, models), loggerFactory: logs,
            bindingOptions: new BindingHostOptions { Secrets = new Store(("ctr-token", Value)) });

        var load = await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(load.Applied, string.Join("\n", load.Diagnostics));
        ReplayBundle? bundle = null;
        var result = await engine.ExecuteAsync(Request("req-secret", onRecording: b => bundle = b), TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Equal(Value, Assert.Single(models.Created).Credential!.Reveal());
        var seen = string.Join("\n", load.Diagnostics) + string.Join("\n", logs.Entries.Select(e => e.Message + " " + string.Join(",", e.State.Values)))
                   + string.Join("\n", result.Trace!.Select(o => o.ToString())) + ReplayBundleFile.Serialize(bundle!);
        Assert.DoesNotContain(Value, seen, StringComparison.Ordinal);
        Assert.Contains("secret://ctr-token", ReplayBundleFile.Serialize(bundle!) + File.ReadAllText(Path.Combine(root, "bindings", "local.jsonc")),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACredentialWrittenAsAValue_IsAConfigErrorThatQuotesItNowhere()
    {
        const string Pasted = "AKIA-pasted-by-mistake";
        var logs = new ListLoggerFactory();
        var models = new ScriptedModels();
        var root = Workspace(generation: 1, credentials: Pasted);
        await using var engine = new RecEngine(Environment(root, models), loggerFactory: logs);

        var load = await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(load.Applied);
        var error = Assert.Single(load.Diagnostics, d => d.Code == "BINDING_SETTINGS"); // and the tap that reads the node's inputs
        Assert.Equal(("BINDING_SETTINGS", "bindings:local", "/services/ctr_model/credentials", true), (error.Code, error.Artifact, error.Pointer, error.Confidential));
        Assert.DoesNotContain(Pasted, string.Join("\n", load.Diagnostics) + string.Join("\n", logs.Entries.Select(e => e.Message)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServicesAndConnectors_AreSharedWhileUnchanged_ReplacedWhenChanged_AndDisposedOnceUnused()
    {
        var models = new ScriptedModels();
        var connectors = new CountingConnectors();
        var sources = new CountingSources();
        var root = Workspace(generation: 1);
        BindCounting(root, latencyMs: null);
        var engine = new RecEngine(Environment(root, models, connectors, sources));
        Assert.True((await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken)).Applied);
        // The baseline reads one user feature, the recall query's embedding: user_store and item_store have connectors.
        Assert.Equal((1, 2, 2), (models.Created.Count, connectors.Created.Count, sources.Created.Count));
        var users = connectors.Last("user_store");
        var model = Assert.Single(models.Created);
        var items = connectors.Last("item_store");
        var popular = sources.Last("popular");

        models.HoldCalls();
        var running = engine.ExecuteAsync(Request("req-across-the-swap"), TestContext.Current.CancellationToken).AsTask();
        await models.CallStarted.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        BindCounting(root, latencyMs: 0);
        Assert.True((await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken)).Applied);
        Assert.Equal((1, 3, 3), (models.Created.Count, connectors.Created.Count, sources.Created.Count));
        Assert.Single(connectors.Created, c => c.Name == "user_store");
        Assert.Single(sources.Created, s => s.Name == "two_tower");
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(items.Disposed.Task.IsCompleted || popular.Disposed.Task.IsCompleted);

        models.ReleaseCalls();
        Assert.True((await running.WaitAsync(Wait, TestContext.Current.CancellationToken)).Succeeded);
        await Task.WhenAll(items.Disposed.Task, popular.Disposed.Task).WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.False(model.Disposed.Task.IsCompleted || users.Disposed.Task.IsCompleted);
        Assert.True((await engine.ExecuteAsync(Request("req-on-the-new-plan"), TestContext.Current.CancellationToken)).Succeeded);

        Rebind(root, generation: 2);
        Assert.True((await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken)).Applied);
        await model.Disposed.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.True((await engine.ExecuteAsync(Request("req-on-the-new-model"), TestContext.Current.CancellationToken)).Succeeded);

        await engine.DisposeAsync().AsTask().WaitAsync(Wait, TestContext.Current.CancellationToken);
        var all = models.Created.Cast<Counted>().Concat(connectors.Created).Concat(sources.Created).ToList();
        Assert.Equal(8, all.Count); // two models, three connectors (item_store replaced), three sources (popular replaced)
        await Task.WhenAll(all.Select(i => i.Disposed.Task)).WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.All(all, i => Assert.Equal((1, 0), (i.Disposals, i.LateCalls)));
        Assert.All(all, i => Assert.True(i.Calls > 0, "every instance served a request"));
        Assert.Equal(1, models.Created[0].Loads);
    }

    [Fact]
    public async Task AMetricCallbackThatThrowsAfterTheSwap_LosesItsRecord_AndTheLoadIsApplied_AndRetiresTheReplacedPlansLease()
    {
        // Only this test's second load reports this sequence, so tests running alongside are not affected.
        const long Throwing = 7_160_002;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == StrataRecTelemetry.Meter && instrument.Name == StrataRecMetrics.Names.PlanSequence)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        var thrown = 0;
        listener.SetMeasurementEventCallback<long>((_, value, _, _) =>
        {
            if (value == Throwing)
            {
                Interlocked.Increment(ref thrown);
                throw new InvalidOperationException("metric callback failed");
            }
        });
        listener.Start();
        var models = new ScriptedModels();
        var connectors = new CountingConnectors();
        var sources = new CountingSources();
        var root = Workspace(generation: 1);
        BindCounting(root, latencyMs: null);
        var engine = new RecEngine(Environment(root, models, connectors, sources));
        Assert.True((await engine.LoadAsync(Compile(root), sequence: Throwing - 1, cancellationToken: TestContext.Current.CancellationToken)).Applied);
        var old = Assert.Single(models.Created);

        Rebind(root, generation: 2);
        BindCounting(root, latencyMs: 0);
        Assert.True((await engine.LoadAsync(Compile(root), sequence: Throwing, cancellationToken: TestContext.Current.CancellationToken)).Applied);
        Assert.Equal(1, Volatile.Read(ref thrown));

        await old.Disposed.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.True((await engine.ExecuteAsync(Request("req-after-the-metric-failure"), TestContext.Current.CancellationToken)).Succeeded);
        await engine.DisposeAsync().AsTask().WaitAsync(Wait, TestContext.Current.CancellationToken);
        var all = models.Created.Cast<Counted>().Concat(connectors.Created).Concat(sources.Created).ToList();
        Assert.Equal(8, all.Count); // two models, two item_store connectors, one user_store connector, three sources
        await Task.WhenAll(all.Select(i => i.Disposed.Task)).WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.All(all, i => Assert.Equal((1, 0), (i.Disposals, i.LateCalls)));
        Assert.Equal(0, engine.Bindings.InstanceCount);
    }

    [Fact]
    public async Task ASignatureOnlyTheModelServerKnows_IsAwaitedWhenTheEngineLoads_AndLeftToTheEngineByValidate()
    {
        var root = Workspace(generation: 1);
        SampleBindings.RebindService(root, "ctr_model", $$"""
            {
              "client": "{{RemoteSignatureModels.TypeName}}",
              "outputs": { "p_click": { "bias": -1.5, "weights": { "smoothed_ctr": 12.0, "log_followers": 0.05 }, "activation": "sigmoid" } }
            }
            """);

        var served = new RemoteSignatureModels();
        await using (var engine = new RecEngine(Environment(root, served)))
        {
            var load = await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(load.Applied, string.Join("\n", load.Diagnostics));
            Assert.True(served.Lookups > 0);
            Assert.True((await engine.ExecuteAsync(Request("req-remote-signature"), TestContext.Current.CancellationToken)).Succeeded);
        }

        var renamed = new RemoteSignatureModels
        {
            Answer = new ServiceSignature(
                [new TensorSpec("smoothed_ctr", TensorElementType.Float32, [-1])],
                [new TensorSpec("p_click", TensorElementType.Float32, [-1])]),
        };
        await using var rejecting = new RecEngine(Environment(root, renamed));
        var rejected = await rejecting.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(rejected.Applied);
        var error = Assert.Single(rejected.Diagnostics, d => d.Code == "SERVICE_SIGNATURE");
        Assert.Equal(("pipeline:home_feed", "/nodes/ctr_ranker/config/inputs/log_followers"), (error.Artifact, error.Pointer));

        var validated = PlanCompiler.Compile(Compile(root), Environment(root, renamed));
        Assert.True(validated.Succeeded, string.Join("\n", validated.Diagnostics));
    }

    private static string Workspace(int generation, int? modelTimeoutMs = null, string? credentials = null) =>
        HomeFeedTestHost.LoadModified(root =>
        {
            Rebind(root, generation, credentials);
            if (modelTimeoutMs is { } timeout)
            {
                var path = Path.Combine(root, "pipelines", "home_feed.jsonc");
                var text = File.ReadAllText(path);
                var edited = text.Replace($"\"ctr_backup\", \"timeout_ms\": {HomeFeedTestHost.UntimedMs}", $"\"ctr_backup\", \"timeout_ms\": {timeout}",
                    StringComparison.Ordinal);
                Assert.NotEqual(text, edited);
                File.WriteAllText(path, edited);
            }
        }).Root;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACompileThatWaitedForASignature_ReadsTheOverrideAsItWasChecked(bool wrapped)
    {
        var root = Workspace(generation: 1);
        SampleBindings.RebindService(root, "ctr_model", $$"""
            {
              "client": "{{RemoteSignatureModels.TypeName}}",
              "outputs": { "p_click": { "bias": -1.5, "weights": { "smoothed_ctr": 12.0, "log_followers": 0.05 }, "activation": "sigmoid" } }
            }
            """);
        var remote = new RemoteSignatureModels();
        await using var engine = new RecEngine(Environment(root, remote));
        Assert.True((await engine.LoadAsync(Compile(root), cancellationToken: TestContext.Current.CancellationToken)).Applied);
        var lookups = remote.Lookups;
        var quota = new ConfigOverrideTests.CountingQuota();
        var parameters = wrapped
            ? new JsonObject { ["recall_quotas"] = JsonValue.Create(quota) }
            : new JsonObject { ["final_top_k"] = 3 };
        remote.OnLookup = () =>
        {
            if (!wrapped)
            {
                parameters["final_top_k"] = 101; // out of range
            }
        };

        var result = await engine.ExecuteAsync(new RecRequest
        {
            PipelineId = "home_feed",
            RequestId = $"pending-signature-{wrapped}",
            Inputs = HomeFeedTestHost.Inputs(1001, "home"),
            Assignment = Array.Empty<string>(),
            Deadline = HomeFeedTestHost.Deadline,
            TimeMs = 1_767_225_600_000,
            Debug = new DebugOptions { Record = true, ConfigOverride = new JsonObject { ["params"] = parameters } },
        }, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        Assert.True(remote.Lookups > lookups);
        var recorded = result.Recording!.Request.ConfigOverride!["params"]!;
        if (wrapped)
        {
            Assert.Equal(1, quota.Writes);
            Assert.Equal("21", result.Recording.Runs[0].Params["recall_quotas.popular"].Value!.Value.GetRawText());
            Assert.Equal("21", recorded["recall_quotas"]!["popular"]!.ToJsonString());
        }
        else
        {
            Assert.Equal("3", result.Recording.Runs[0].Params["final_top_k"].Value!.Value.GetRawText());
            Assert.Equal("3", recorded["final_top_k"]!.ToJsonString());
        }
    }

    /// <summary>Binds <c>ctr_model</c> to <see cref="ScriptedModels"/>; the generation makes the identity.</summary>
    private static void Rebind(string root, int generation, string? credentials = null) =>
        SampleBindings.RebindService(root, "ctr_model", $$"""
            {
              "client": "{{ScriptedModels.TypeName}}", "generation": {{generation}},
              {{(credentials is null ? string.Empty : $"\"credentials\": \"{credentials}\",")}}
              "outputs": { "p_click": { "bias": -1.5, "weights": { "smoothed_ctr": 12.0, "log_followers": 0.05 }, "activation": "sigmoid" } }
            }
            """);

    /// <summary>
    /// Binds the sample's feature sources and recall services to the counting doubles; a latency setting (any value)
    /// changes the identity of <c>item_store</c> and <c>popular</c> only.
    /// </summary>
    private static void BindCounting(string root, int? latencyMs)
    {
        var latency = latencyMs is { } ms ? $", \"latency_ms\": {ms}" : string.Empty;
        SampleBindings.Rebind(root, "user_store",
            $$"""{ "connector": "{{CountingConnectors.TypeName}}", "data_file": "fixtures/users.json", "timeout_ms": {{HomeFeedTestHost.UntimedMs}} }""");
        SampleBindings.Rebind(root, "item_store",
            $$"""{ "connector": "{{CountingConnectors.TypeName}}", "data_file": "fixtures/items.json", "timeout_ms": {{HomeFeedTestHost.UntimedMs}}, "max_batch": 25{{latency}} }""");
        // A list in place of the sample's vector index: the lifetimes, not the candidates, are tested.
        SampleBindings.RebindService(root, "two_tower", $$"""{ "client": "{{CountingSources.TypeName}}", "data_file": "fixtures/recall_popular.json" }""");
        SampleBindings.RebindService(root, "popular", $$"""{ "client": "{{CountingSources.TypeName}}", "data_file": "fixtures/recall_popular.json"{{latency}} }""");
    }

    private static PlanEnvironment Environment(string root, IBindingFactory<IServiceClient> models, IBindingFactory<IFeatureSourceConnector>? connectors = null, IBindingFactory<IServiceClient>? sources = null) => new()
    {
        BaseDirectory = root,
        Bindings = TestBindings.With(models, connectors, sources),
    };

    private static PlanCompileRequest Compile(string root)
    {
        var diagnostics = new DiagnosticBag();
        var request = ConfigWorkspace.Load(root, diagnostics).CreateCompileRequest("home_feed", "local", diagnostics);
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Items));
        return request!;
    }

    private static RecRequest Request(string requestId, Action<ReplayBundle>? onRecording = null) => new()
    {
        PipelineId = "home_feed",
        RequestId = requestId,
        Inputs = HomeFeedTestHost.Inputs(1001, "home"),
        Assignment = Array.Empty<string>(),
        Deadline = HomeFeedTestHost.Deadline,
        TimeMs = 1_767_225_600_000,
        Debug = new DebugOptions { Trace = true, OnRecording = onRecording },
    };

    private static readonly string[] LinearSettings = ["outputs", "versions", "latency_ms", "fail"];

    /// <summary>
    /// The context with only the settings the wrapped built-in client takes: the test clients' own (generation, credentials,
    /// ...) are not the built-in's, which checks its settings strictly.
    /// </summary>
    private static BindingContext Only(BindingContext context, params string[] settings)
    {
        var kept = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in context.Settings)
        {
            if (Array.IndexOf(settings, name) >= 0)
            {
                kept[name] = value;
            }
        }

        return new BindingContext(context.Name, kept, context.BaseDirectory, null);
    }

    /// <summary>
    /// Each client holds its calls while <see cref="HoldCalls"/> is in effect, ignoring their cancellation like a
    /// client stuck in I/O.
    /// </summary>
    private sealed class ScriptedModels : IBindingFactory<IServiceClient>
    {
        public const string TypeName = "scripted@1";

        private readonly LinearModelClientFactory _linear = new();
        private readonly ConcurrentQueue<Client> _created = new();
        private TaskCompletionSource? _gate;

        public string Type => TypeName;

        public Type SettingsType => _linear.SettingsType;

        public List<Client> Created => _created.ToList();

        public Func<Client, CancellationToken, Task>? Load { get; set; }

        public Func<Client, string, string?, ServiceSignature>? Signature { get; init; }

        public TaskCompletionSource CallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void HoldCalls() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseCalls() => _gate!.TrySetResult();

        public IServiceClient Create(BindingContext context)
        {
            var credentials = context.Settings.TryGetValue("credentials", out var reference) ? context.SecretReference(reference, "/credentials") : null;
            var client = new Client(this, _linear.Create(Only(context, LinearSettings)), credentials);
            _created.Enqueue(client);
            return client;
        }

        public sealed class Client(ScriptedModels owner, IServiceClient inner, SecretReference? credentials) : Counted, IServiceClient, ILoadable
        {
            private int _loads;

            public int Loads => Volatile.Read(ref _loads);

            public Secret? Credential { get; private set; }

            public async ValueTask LoadAsync(CancellationToken cancellationToken)
            {
                if (owner.Load is { } load)
                {
                    await load(this, cancellationToken);
                }

                if (credentials is not null)
                {
                    Credential = await credentials.ResolveAsync(cancellationToken);
                }

                Interlocked.Increment(ref _loads);
            }

            public ValueTask<ServiceSignature> DescribeAsync(string model, string? version, CancellationToken cancellationToken) =>
                owner.Signature is { } signature ? ValueTask.FromResult(signature(this, model, version)) : inner.DescribeAsync(model, version, cancellationToken);

            public async ValueTask<ServiceStatus> CallAsync(ServiceCall call, IServiceResponse response, CancellationToken cancellationToken)
            {
                BeginCall();
                try
                {
                    if (owner._gate is { } gate)
                    {
                        owner.CallStarted.TrySetResult();
                        await gate.Task.ConfigureAwait(false);
                    }

                    return await inner.CallAsync(call, response, CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    EndCall();
                }
            }
        }
    }

    private sealed class UnreadableException : Exception
    {
        public override string Message => throw new InvalidOperationException("the message failed");
    }

    private abstract class Counted : IDisposable
    {
        private int _calls;
        private int _inFlight;
        private int _disposals;
        private int _lateCalls;

        public int Calls => Volatile.Read(ref _calls);

        public int Disposals => Volatile.Read(ref _disposals);

        public int LateCalls => Volatile.Read(ref _lateCalls);

        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            if (Volatile.Read(ref _inFlight) > 0)
            {
                Interlocked.Increment(ref _lateCalls);
            }

            Interlocked.Increment(ref _disposals);
            Disposed.TrySetResult();
        }

        protected void BeginCall()
        {
            Interlocked.Increment(ref _inFlight);
            Interlocked.Increment(ref _calls);
            if (Disposals > 0)
            {
                Interlocked.Increment(ref _lateCalls);
            }
        }

        protected void EndCall() => Interlocked.Decrement(ref _inFlight);
    }

    private sealed class CountingConnectors : IBindingFactory<IFeatureSourceConnector>
    {
        public const string TypeName = "counting_memory@1";

        private readonly MemoryFeatureConnectorFactory _memory = new();
        private readonly ConcurrentQueue<Connector> _created = new();

        public string Type => TypeName;

        public Type SettingsType => _memory.SettingsType;

        public List<Connector> Created => _created.ToList();

        public Connector Last(string name) => Created.Last(c => c.Name == name);

        public IFeatureSourceConnector Create(BindingContext context)
        {
            var connector = new Connector(context.Name, _memory.Create(Only(context, "data", "data_file", "latency_ms", "fail")));
            _created.Enqueue(connector);
            return connector;
        }

        public sealed class Connector(string name, IFeatureSourceConnector inner) : Counted, IFeatureSourceConnector
        {
            public string Name { get; } = name;

            public string ConnectorType => TypeName;

            public bool Supports(EntityKeyLayout layout) => inner.Supports(layout);

            public async ValueTask<FetchStatus> FetchAsync(EntityKeyBatch keys, ReadOnlyMemory<CompiledFieldBinding> fields, IFeatureBatchWriter writer,
                CancellationToken cancellationToken)
            {
                BeginCall();
                try
                {
                    return await inner.FetchAsync(keys, fields, writer, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    EndCall();
                }
            }
        }
    }

    private sealed class CountingSources : IBindingFactory<IServiceClient>
    {
        public const string TypeName = "counting_list@1";

        private readonly MemoryListServiceFactory _list = new();
        private readonly ConcurrentQueue<Source> _created = new();

        public string Type => TypeName;

        public Type SettingsType => _list.SettingsType;

        public List<Source> Created => _created.ToList();

        public Source Last(string name) => Created.Last(s => s.Name == name);

        public IServiceClient Create(BindingContext context)
        {
            var source = new Source(context.Name, _list.Create(Only(context, "data_file", "items", "by_input", "lists", "latency_ms", "fail")));
            _created.Enqueue(source);
            return source;
        }

        public sealed class Source(string name, IServiceClient inner) : Counted, IServiceClient
        {
            public string Name { get; } = name;

            public async ValueTask<ServiceStatus> CallAsync(ServiceCall query, IServiceResponse sink, CancellationToken cancellationToken)
            {
                BeginCall();
                try
                {
                    return await inner.CallAsync(query, sink, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    EndCall();
                }
            }
        }
    }

    private sealed class RemoteSignatureModels : IBindingFactory<IServiceClient>
    {
        public const string TypeName = "remote_signature@1";

        private readonly LinearModelClientFactory _linear = new();
        private int _lookups;

        public string Type => TypeName;

        public Type SettingsType => _linear.SettingsType;

        public ServiceSignature? Answer { get; init; }

        /// <summary>Runs when a lookup answers, before the compile that waited for it runs again.</summary>
        public Action? OnLookup { get; set; }

        public int Lookups => Volatile.Read(ref _lookups);

        public IServiceClient Create(BindingContext context) => new Client(this, _linear.Create(Only(context, LinearSettings)));

        private sealed class Client(RemoteSignatureModels owner, IServiceClient inner) : IServiceClient
        {
            public async ValueTask<ServiceSignature> DescribeAsync(string model, string? version, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref owner._lookups);
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
                owner.OnLookup?.Invoke();
                return owner.Answer ?? await inner.DescribeAsync(model, version, cancellationToken).ConfigureAwait(false);
            }

            public ValueTask<ServiceStatus> CallAsync(ServiceCall call, IServiceResponse response, CancellationToken cancellationToken) =>
                inner.CallAsync(call, response, cancellationToken);
        }
    }

    private sealed class Store(params (string Name, string Value)[] secrets) : ISecretResolver
    {
        public ValueTask<string?> ResolveAsync(string name, CancellationToken cancellationToken)
        {
            foreach (var (n, v) in secrets)
            {
                if (n == name)
                {
                    return ValueTask.FromResult<string?>(v);
                }
            }

            return ValueTask.FromResult<string?>(null);
        }
    }
}
