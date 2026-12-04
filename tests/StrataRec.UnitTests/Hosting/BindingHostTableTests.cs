using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using StrataRec.Artifacts.Model;
using StrataRec.Core.Bindings;
using StrataRec.Core.Keys;
using StrataRec.Core.Types;
using StrataRec.Core.Values;
using StrataRec.Features.Cache;
using StrataRec.Features.Local;
using StrataRec.Hosting.Bindings;
using StrataRec.UnitTests.Features;

namespace StrataRec.UnitTests.Hosting;

/// <summary>
/// Sources are scripted run by run and signal through task completion sources, so nothing here depends on timing.
/// </summary>
public class BindingHostTableTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task SpecsWithTheSameIdentityAndFactory_ShareOneTable_LoadedOnce()
    {
        using var host = new BindingHost();
        var factory = new FreshSources();
        using var a = host.OpenLease();
        using var b = host.OpenLease();

        var tableA = a.Acquire(Spec(factory));
        var tableB = b.Acquire(Spec(factory));
        var other = b.Acquire(Spec(factory, maxBytes: "2MiB"));

        Assert.Same(tableA, tableB);
        Assert.NotSame(tableA, other);
        Assert.Equal(2, host.TableCount);
        Assert.Empty(await a.WaitLoadedAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await b.WaitLoadedAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, factory.Created.Sum(s => s.Runs));
        Assert.Equal(1.0, Read(tableB, 1));
    }

    [Fact]
    public async Task ASourceResolvesTheSecretsItsBindingNames_WithTheHostsStore()
    {
        using var host = new BindingHost(new BindingHostOptions { Secrets = new SecretStore(("feed_token", "t0k3n")) });
        var factory = new SecretSources();
        using var lease = host.OpenLease();

        var table = lease.Acquire(Spec(factory, bootstrap: """{ "source": "secret@1", "token": "secret://feed_token" }"""));

        Assert.Empty(await lease.WaitLoadedAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["t0k3n"], factory.Resolved);
        Assert.Equal(1.0, Read(table, 1));
    }

    [Fact]
    public async Task SpecsWithTheSameIdentityFromAnotherFactory_GetATableOfTheirOwn_LoadedByTheirOwnSource()
    {
        using var host = new BindingHost();
        var mine = new ScriptedSource(Load(1));
        var theirs = new ScriptedSource(Load(2));
        using var a = host.OpenLease();
        using var b = host.OpenLease();
        var specA = Spec(new Sources(mine));
        var specB = Spec(new Sources(theirs));

        var tableA = a.Acquire(specA);
        var tableB = b.Acquire(specB);

        Assert.Equal(specA.Identity, specB.Identity);
        Assert.NotSame(tableA, tableB);
        Assert.Equal(2, host.TableCount);
        Assert.Empty(await a.WaitLoadedAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await b.WaitLoadedAsync(TestContext.Current.CancellationToken));
        Assert.Equal((1, 1), (mine.Runs, theirs.Runs));
        Assert.Equal((1.0, 2.0), (Read(tableA, 1), Read(tableB, 1)));
    }

    [Fact]
    public void CacheSpecsOfTheSameOrigin_ShareATableWithinAnEngine_AndTheTableTakesTheLimitsOfThePlanThatServes()
    {
        using var host = new BindingHost(new BindingHostOptions { Load = false });
        var engine = new object();
        var otherEngine = new object();
        using var current = host.OpenLease();
        using var next = host.OpenLease();
        using var other = host.OpenLease();
        using var moved = host.OpenLease();
        using var distributedOnly = host.OpenLease();

        var table = current.Acquire(CacheSpec(engine));
        var takenOver = next.Acquire(CacheSpec(engine, maxBytes: 2 << 20, ttlMs: 5_000));
        var own = other.Acquire(CacheSpec(otherEngine));
        var anotherOrigin = moved.Acquire(CacheSpec(engine, origin: "v.2"));
        var withoutMemory = distributedOnly.Acquire(CacheSpec(engine, memory: false));
        using var service = host.OpenLease();
        var ofAService = service.Acquire(CacheSpec(engine, kind: "service"));

        Assert.Equal(CacheSpec(engine).Identity, CacheSpec(otherEngine, maxBytes: 2 << 20, ttlMs: 5_000).Identity);
        Assert.Same(table, takenOver);
        Assert.Equal((1L << 20, 60_000L), (table.MaxBytes, table.Cache!.Policy.TtlMs));
        next.Serve();
        Assert.Equal((2L << 20, 5_000L), (table.MaxBytes, table.Cache.Policy.TtlMs));
        Assert.NotSame(table, own);
        Assert.NotSame(table, anotherOrigin);
        Assert.NotSame(table, withoutMemory);
        Assert.NotSame(table, ofAService);
        Assert.Equal(5, host.TableCount);
    }

    [Fact]
    public void APlanThatIsCompiledAndNotServed_ChangesNothingOfATableAnotherServesFrom()
    {
        using var host = new BindingHost(new BindingHostOptions { Load = false });
        var engine = new object();
        var serving = host.OpenLease();
        var table = serving.Acquire(CacheSpec(engine));
        WriteScores(table, from: 0, count: 9_000);

        var candidate = host.OpenLease();
        Assert.Same(table, candidate.Acquire(CacheSpec(engine, maxBytes: 256 << 10, ttlMs: 5_000)));
        WriteScores(table, from: 9_000, count: 1);
        candidate.Dispose();

        Assert.Equal((1L << 20, 60_000L), (table.MaxBytes, table.Cache!.Policy.TtlMs));
        Assert.Equal(9_001, table.Pin().RecordCount);

        using var next = host.OpenLease();
        next.Acquire(CacheSpec(engine, maxBytes: 256 << 10, ttlMs: 5_000));
        next.Serve();
        table.Cache.WriteQueued(table.Writer);
        Assert.Equal((256L << 10, 5_000L), (table.MaxBytes, table.Cache.Policy.TtlMs));
        Assert.InRange(table.Pin().Bytes, 1, 256 << 10);
        Assert.InRange(table.Pin().RecordCount, 1_000, 9_000);

        serving.Dispose();
        Assert.Equal((256L << 10, 1), (table.MaxBytes, host.TableCount));
    }

    [Fact]
    public void ALimitTheHeldTableCannotTake_IsRefused_AndTheTableKeepsItsOwn()
    {
        using var host = new BindingHost(new BindingHostOptions { Load = false });
        var engine = new object();
        using var current = host.OpenLease();
        using var next = host.OpenLease();
        var table = current.Acquire(CacheSpec(engine));

        Assert.Throws<ArgumentOutOfRangeException>(() => next.Acquire(CacheSpec(engine, maxBytes: 1)));

        Assert.Equal(1 << 20, table.MaxBytes);
        current.Dispose();
        Assert.Equal(0, host.TableCount);
    }

    [Fact]
    public async Task ReleasingTheLastLease_StopsTheSource()
    {
        using var host = new BindingHost();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ScriptedSource(async (_, writer, token) =>
        {
            Load(1)(UpdatePosition.Empty, writer, token).Wait(token);
            await WaitForCancellation(token, stopped);
        });
        var a = host.OpenLease();
        var b = host.OpenLease();
        a.Acquire(Spec(source));
        b.Acquire(Spec(source));
        Assert.Empty(await a.WaitLoadedAsync(TestContext.Current.CancellationToken));

        a.Dispose();
        Assert.False(stopped.Task.IsCompleted);
        Assert.Equal(1, host.TableCount);
        b.Dispose();

        await stopped.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Equal(0, host.TableCount);
    }

    [Fact]
    public async Task AFirstLoadFailure_NamesTheBindingAndTheFile_AndTheNextLeaseRetriesWithANewTable()
    {
        var logs = new ListLoggerFactory();
        using var host = new BindingHost(loggerFactory: logs);
        var source = new ScriptedSource(
            (_, writer, _) =>
            {
                writer.BeginReload();
                throw new FeatureUpdateException("/data/items/part-0000.jsonl:3", "/fields/score", "expected a number, got \"x\"", "write the field as a JSON number");
            },
            Load(7));
        using var failed = host.OpenLease();
        var failedTable = failed.Acquire(Spec(source));

        var failure = Assert.Single(await failed.WaitLoadedAsync(TestContext.Current.CancellationToken));

        Assert.Equal(("LOCAL_TABLE_LOAD_FAILED", "item_store/item", "bindings:test", "/sources/item_store"),
            (failure.Code, Assert.IsType<LocalTableLoadException>(failure.Exception).Table, failure.Artifact, failure.Pointer));
        Assert.Contains("/data/items/part-0000.jsonl:3 /fields/score: expected a number", failure.Message);
        Assert.Equal("write the field as a JSON number", failure.Hint);
        Assert.False(failedTable.IsLoaded);
        Assert.False(failedTable.Writer.IsReloading);
        Assert.Contains(logs.Entries, e => e.EventId == 1202 && e.Message.Contains("part-0000.jsonl:3", StringComparison.Ordinal));

        using var retry = host.OpenLease();
        var retried = retry.Acquire(Spec(source));
        Assert.NotSame(failedTable, retried);
        Assert.Empty(await retry.WaitLoadedAsync(TestContext.Current.CancellationToken));
        Assert.Equal(7.0, Read(retried, 1));
        Assert.Equal(2, source.Runs);
    }

    [Fact]
    public async Task AFirstLoadFailureWhoseMessageCannotBeRead_StillFailsTheLoad()
    {
        using var host = new BindingHost();
        using var lease = host.OpenLease();
        lease.Acquire(Spec(new ScriptedSource((_, _, _) => throw new UnreadableException())));

        var failure = Assert.Single(await lease.WaitLoadedAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        Assert.Equal("LOCAL_TABLE_LOAD_FAILED", failure.Code);
        Assert.Contains(typeof(UnreadableException).FullName!, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASourceThatReturnsWithoutLoading_FailsTheFirstLoad()
    {
        using var host = new BindingHost();
        using var lease = host.OpenLease();
        lease.Acquire(Spec(new ScriptedSource((_, _, _) => Task.CompletedTask)));

        var failure = Assert.Single(await lease.WaitLoadedAsync(TestContext.Current.CancellationToken));

        Assert.Contains("returned without loading the table", failure.Message);
    }

    [Fact]
    public async Task ASourceThatFailsAfterLoading_RestartsFromThePosition_WithADelayThatDoublesUntilItMakesProgress()
    {
        var logs = new ListLoggerFactory();
        var host = new BindingHost(new BindingHostOptions { RestartDelay = TimeSpan.FromMilliseconds(1), MaxRestartDelay = TimeSpan.FromMilliseconds(3) }, logs);
        var lastRun = new TaskCompletionSource<UpdatePosition>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = new ConcurrentQueue<UpdatePosition>();
        var source = new ScriptedSource(
            (from, writer, _) =>
            {
                starts.Enqueue(from);
                writer.BeginReload();
                Write(writer, 1, 1.0);
                writer.CompleteReload(UpdatePosition.Single(5));
                throw new IOException("connection reset");
            },
            Fail(starts, "still down"),
            Fail(starts, "still down"),
            Fail(starts, "still down"),
            (from, writer, _) =>
            {
                starts.Enqueue(from);
                Write(writer, 1, 2.0);
                writer.Checkpoint(UpdatePosition.Single(6));
                throw new IOException("connection reset again");
            },
            async (from, _, token) =>
            {
                lastRun.SetResult(from);
                await WaitForCancellation(token, stopped);
            });
        using var lease = host.OpenLease();
        var table = lease.Acquire(Spec(source));

        Assert.Empty(await lease.WaitLoadedAsync(TestContext.Current.CancellationToken));
        Assert.Equal(UpdatePosition.Single(6), await lastRun.Task.WaitAsync(Wait, TestContext.Current.CancellationToken));

        Assert.Equal(new[] { UpdatePosition.Empty, UpdatePosition.Single(5), UpdatePosition.Single(5), UpdatePosition.Single(5), UpdatePosition.Single(5) }, starts);
        var restarts = logs.Entries.Where(e => e.EventId == 1203).ToList();
        Assert.Equal(new[] { 1.0, 2, 3, 3, 1 }, restarts.Select(e => (double)e.Values["DelayMs"]!));
        Assert.Equal(new[] { 1, 2, 3, 4, 1 }, restarts.Select(e => (int)e.Values["Failures"]!));
        Assert.Equal(2.0, Read(table, 1));

        await host.DisposeAsync();
        await stopped.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdatesASourceDrops_AreLoggedAtTheFirstAndEveryTenfold_AndTheSourceGoesOn(bool loggerThrows)
    {
        var logs = new ListLoggerFactory(throwOn: loggerThrows ? 1207 : null);
        using var host = new BindingHost(new BindingHostOptions(), logs);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ScriptedSource((_, writer, _) =>
        {
            writer.BeginReload();
            Write(writer, 1, 1.0);
            writer.CompleteReload(UpdatePosition.Single(1));
            for (var offset = 1; offset <= 12; offset++)
            {
                writer.Begin(1, 100 + offset).Set(0, ScalarValue.FromFloat64(-1)); // decoded halfway, then found bad
                writer.Drop(new FeatureUpdateException($"items partition 0 offset {offset}", "/fields/score", "not a number"));
            }

            Write(writer, 2, 2.0);
            writer.Checkpoint(UpdatePosition.Single(14));
            done.SetResult();
            return Task.CompletedTask;
        });
        using var lease = host.OpenLease();
        var table = lease.Acquire(Spec(source));

        Assert.Empty(await lease.WaitLoadedAsync(TestContext.Current.CancellationToken));
        await done.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);

        if (loggerThrows)
        {
            Assert.True(logs.Thrown.Task.IsCompleted);
        }
        else
        {
            var dropped = logs.Entries.Where(e => e.EventId == 1207).ToList();
            Assert.Equal([1L, 10L], dropped.Select(e => (long)e.Values["Dropped"]!));
            Assert.Contains("items partition 0 offset 10 /fields/score: not a number", dropped[1].Message, StringComparison.Ordinal);
        }

        Assert.Equal((1.0, 2.0), (Read(table, 1), Read(table, 2)));
        Assert.Equal(UpdatePosition.Single(14), table.Position);
    }

    [Theory]
    [InlineData(1201)] // loaded: the plans waiting for the table must still be released
    [InlineData(1203)] // restarting: the source must still be restarted
    public async Task ALoggerThatThrows_ChangesNeitherTheLoadNorTheRestarts(int failingEvent)
    {
        var logs = new ListLoggerFactory(throwOn: failingEvent);
        var host = new BindingHost(new BindingHostOptions { RestartDelay = TimeSpan.FromMilliseconds(1) }, logs);
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ScriptedSource(
            (_, writer, _) =>
            {
                writer.BeginReload();
                Write(writer, 1, 1.0);
                writer.CompleteReload(UpdatePosition.Single(5));
                throw new IOException("connection reset");
            },
            async (_, _, token) =>
            {
                restarted.SetResult();
                await WaitForCancellation(token, stopped);
            });
        using var lease = host.OpenLease();
        var table = lease.Acquire(Spec(source));

        Assert.Empty(await lease.WaitLoadedAsync(TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken));
        await restarted.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await logs.Thrown.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Equal(1.0, Read(table, 1));

        await host.DisposeAsync();
        await stopped.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DisposingTheHost_CancelsEverySource_AndWaitsForThem()
    {
        var host = new BindingHost();
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ScriptedSource(async (_, _, token) =>
        {
            loading.SetResult();
            await WaitForCancellation(token, returned);
        });
        using var lease = host.OpenLease();
        lease.Acquire(Spec(source));
        var waiting = lease.WaitLoadedAsync(TestContext.Current.CancellationToken);
        await loading.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);

        await host.DisposeAsync();

        Assert.True(returned.Task.IsCompleted);
        var failure = Assert.Single(await waiting.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.Contains("stopped before the load completed", failure.Message);
        Assert.Throws<ObjectDisposedException>(() => host.OpenLease());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancellationCallbackThatBlocks_HoldsUpNeitherTheRelease_NorShutdownPastItsTimeout(bool releasedFirst)
    {
        var logs = new ListLoggerFactory();
        var host = new BindingHost(new BindingHostOptions { ShutdownTimeout = TimeSpan.FromMilliseconds(50) }, logs);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new ManualResetEventSlim();
        var source = new ScriptedSource(async (_, writer, token) =>
        {
            await Load(1)(UpdatePosition.Empty, writer, token);
            token.Register(() =>
            {
                entered.TrySetResult();
                gate.Wait();
            });
            await WaitForCancellation(token, returned);
        });
        var lease = host.OpenLease();
        lease.Acquire(Spec(source));
        Assert.Empty(await lease.WaitLoadedAsync(TestContext.Current.CancellationToken));
        try
        {
            // Called off the test thread, so a call that blocks fails the test instead of hanging it.
            if (releasedFirst)
            {
                await Task.Run(lease.Dispose, TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken);
                await entered.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
            }

            await Task.Run(() => host.DisposeAsync().AsTask(), TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken);

            await entered.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
            Assert.False(gate.IsSet);
            Assert.Equal(1, Assert.Single(logs.Entries, e => e.EventId == 1205).Values["Running"]);
        }
        finally
        {
            gate.Set();
        }

        await returned.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        lease.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancellationCallbackThatThrows_IsLogged_AndFailsNeitherTheReleaseNorShutdown(bool releasedFirst)
    {
        var logs = new ListLoggerFactory();
        var host = new BindingHost(loggerFactory: logs);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ScriptedSource(async (_, writer, token) =>
        {
            await Load(1)(UpdatePosition.Empty, writer, token);
            token.Register(() => throw new InvalidOperationException("cleanup failed"));
            await WaitForCancellation(token, returned);
        });
        var lease = host.OpenLease();
        lease.Acquire(Spec(source));
        Assert.Empty(await lease.WaitLoadedAsync(TestContext.Current.CancellationToken));

        if (releasedFirst)
        {
            lease.Dispose();
            await returned.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        }

        await host.DisposeAsync().AsTask().WaitAsync(Wait, TestContext.Current.CancellationToken);

        await returned.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        var failed = Assert.Single(logs.Entries, e => e.EventId == 1206);
        Assert.Contains("cleanup failed", failed.Exception!.ToString());
        Assert.DoesNotContain(logs.Entries, e => e.EventId == 1205);
        lease.Dispose();
    }

    [Fact]
    public async Task ACallbackAndItsLogBothFailing_StillLeaveShutdownWaitingForTheSource()
    {
        // The stop must still wait for the run: a shutdown that returned now would let the caller free what the source
        // is still cleaning up.
        var logs = new ListLoggerFactory(throwOn: 1206);
        var host = new BindingHost(new BindingHostOptions { ShutdownTimeout = TimeSpan.FromSeconds(30) }, logs);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ScriptedSource(async (_, writer, token) =>
        {
            await Load(1)(UpdatePosition.Empty, writer, token);
            token.Register(() => throw new InvalidOperationException("cleanup failed"));
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                await cleanup.Task;
            }
            finally
            {
                returned.TrySetResult();
            }
        });
        var lease = host.OpenLease();
        lease.Acquire(Spec(source));
        Assert.Empty(await lease.WaitLoadedAsync(TestContext.Current.CancellationToken));

        var disposal = Task.Run(() => host.DisposeAsync().AsTask(), TestContext.Current.CancellationToken);
        await cancelled.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await logs.Thrown.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.NotSame(disposal, await Task.WhenAny(disposal, Task.Delay(200, TestContext.Current.CancellationToken)));
        Assert.False(returned.Task.IsCompleted);

        cleanup.TrySetResult();
        await disposal.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.True(returned.Task.IsCompleted);
        lease.Dispose();
    }

    [Fact]
    public async Task WaitLoaded_HonoursItsToken_AlsoWhenThereIsNothingToWaitFor()
    {
        using var host = new BindingHost();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var empty = host.OpenLease();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => empty.WaitLoadedAsync(cancelled.Token));

        using var lease = host.OpenLease();
        var table = lease.Acquire(Spec(new ScriptedSource(Load(1))));
        Assert.Empty(await lease.WaitLoadedAsync(TestContext.Current.CancellationToken));
        Assert.True(table.IsLoaded);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lease.WaitLoadedAsync(cancelled.Token));

        using var unloaded = new BindingHost(new BindingHostOptions { Load = false });
        using var never = unloaded.OpenLease();
        never.Acquire(Spec(new ScriptedSource(Load(1))));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => never.WaitLoadedAsync(cancelled.Token));
    }

    [Fact]
    public async Task AHostThatDoesNotLoadTables_NeverRunsASource()
    {
        using var host = new BindingHost(new BindingHostOptions { Load = false });
        var source = new ScriptedSource(Load(1));
        using var lease = host.OpenLease();
        var table = lease.Acquire(Spec(source));

        Assert.Empty(await lease.WaitLoadedAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, source.Runs);
        Assert.False(table.IsLoaded);
    }

    private static LocalTableSpec Spec(IBindingFactory<IFeatureUpdateSource> factory, string maxBytes = "1MiB", string bootstrap = """{ "source": "scripted@1" }""")
    {
        var entity = StrataRec.Features.Catalog.EntityDefinition.Of(
            "item", StrataRec.Features.Catalog.EntityKeyPartDefinition.EntityId(EntityKeyType.Int64));
        var schema = new LocalTableSchema("item_store", entity.Name, EntityKeyType.Int64, LocalTableMode.Local, new[] { new LocalTableField("score", ColumnType.Float64) });
        var binding = ArtifactSerializer.Deserialize<FeatureSourceBinding>(
            $$"""{ "mode": "local", "max_bytes": "{{maxBytes}}", "bootstrap": {{bootstrap}} }""");
        ByteSize.TryParse(maxBytes, out var bytes);
        return LocalTableSpec.Create(
            schema, new LocalFeatureTableOptions { MaxBytes = bytes }, binding, factory, "item_store", "bindings:test", "/sources/item_store", null);
    }

    private static void WriteScores(LocalFeatureTable table, int from, int count)
    {
        var cache = table.Cache!;
        var writer = new CacheRecordWriter(cache.Layout, 64 * count);
        var records = new ReadOnlyMemory<byte>[count];
        var keys = new EntityKey[count];
        var spans = new (int Offset, int Length)[count];
        for (var i = 0; i < count; i++)
        {
            writer.Begin(cache.NowMs(), cache.Fingerprint, absent: false);
            writer.Float64(0, from + i);
            spans[i] = writer.End();
            keys[i] = EntityKey.FromInt64(from + i);
        }

        for (var i = 0; i < count; i++)
        {
            records[i] = writer.Bytes.AsMemory(spans[i].Offset, spans[i].Length);
        }

        Assert.True(cache.TryWriteBack(new CacheWriteBatch(keys, records, count)));
        cache.WriteQueued(table.Writer);
    }

    private static LocalTableSpec CacheSpec(
        object owner, string origin = "0123456789abcdef", long maxBytes = 1 << 20, long ttlMs = 60_000, bool memory = true, string kind = "source")
    {
        var schema = new LocalTableSchema("item_store", "item", EntityKeyType.Int64, LocalTableMode.Cache, new[] { new LocalTableField("score", ColumnType.Float64) });
        var options = new LocalFeatureTableOptions { MaxBytes = maxBytes, Cache = new CacheTableOptions { TtlMs = ttlMs, Origin = origin, Memory = memory } };
        return LocalTableSpec.CreateCache(schema, options, origin, kind, owner, "bindings:test", "/sources/item_store", null);
    }

    private static Func<UpdatePosition, IFeatureTableWriter, CancellationToken, Task> Load(double score) => (_, writer, _) =>
    {
        writer.BeginReload();
        Write(writer, 1, score);
        writer.CompleteReload(UpdatePosition.Empty);
        return Task.CompletedTask;
    };

    private static Func<UpdatePosition, IFeatureTableWriter, CancellationToken, Task> Fail(ConcurrentQueue<UpdatePosition> starts, string message) =>
        (from, _, _) =>
        {
            starts.Enqueue(from);
            throw new IOException(message);
        };

    private static void Write(IFeatureTableWriter writer, long key, double score)
    {
        var builder = writer.Begin(key, (long)(score * 10));
        builder.Set(0, ScalarValue.FromFloat64(score));
        builder.Commit();
    }

    private static double Read(LocalFeatureTable table, long key)
    {
        var version = table.Pin();
        return version.Read(0, version.Find(EntityKey.FromInt64(key))).AsFloat64();
    }

    private static async Task WaitForCancellation(CancellationToken token, TaskCompletionSource returned)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, token);
        }
        finally
        {
            returned.TrySetResult();
        }
    }

    private sealed class SecretStore(params (string Name, string Value)[] secrets) : ISecretResolver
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

    private sealed class SecretSettings
    {
        public required SecretReference Token { get; init; }
    }

    /// <summary>Sources that resolve their binding's secret when they run, as a stream's credentials are.</summary>
    private sealed class SecretSources : BindingFactory<IFeatureUpdateSource, SecretSettings>
    {
        public ConcurrentQueue<string> Resolved { get; } = new();

        public override string Type => "secret@1";

        protected override IFeatureUpdateSource Create(SecretSettings settings, BindingContext context) => new ScriptedSource(async (from, writer, ct) =>
        {
            Resolved.Enqueue((await settings.Token.ResolveAsync(ct)).Reveal());
            await Load(1)(from, writer, ct);
        });
    }

    private sealed class UnreadableException : Exception
    {
        public override string Message => throw new InvalidOperationException("the message failed");
    }

    private sealed class Sources(IFeatureUpdateSource source) : IBindingFactory<IFeatureUpdateSource>
    {
        public string Type => "scripted@1";

        public Type SettingsType => typeof(NoSettings);

        public IFeatureUpdateSource Create(BindingContext context) => source;
    }

    /// <summary>A new source each time, as a real factory creates them.</summary>
    private sealed class FreshSources : IBindingFactory<IFeatureUpdateSource>
    {
        public ConcurrentQueue<ScriptedSource> Created { get; } = new();

        public string Type => "scripted@1";

        public Type SettingsType => typeof(NoSettings);

        public IFeatureUpdateSource Create(BindingContext context)
        {
            var source = new ScriptedSource(Load(1));
            Created.Enqueue(source);
            return source;
        }
    }

    /// <summary>
    /// Also its own factory, so every spec of one source has one owner, and shares the table, as the specs of one
    /// engine's plans do.
    /// </summary>
    private sealed class ScriptedSource(params Func<UpdatePosition, IFeatureTableWriter, CancellationToken, Task>[] runs)
        : IFeatureUpdateSource, IBindingFactory<IFeatureUpdateSource>
    {
        private int _runs;

        public string Type => "scripted@1";

        public string SourceType => Type;

        public Type SettingsType => typeof(NoSettings);

        public IFeatureUpdateSource Create(BindingContext context) => this;

        public int Runs => Volatile.Read(ref _runs);

        public Task RunAsync(UpdatePosition from, IFeatureTableWriter writer, CancellationToken cancellationToken)
        {
            var run = Interlocked.Increment(ref _runs) - 1;
            return runs[Math.Min(run, runs.Length - 1)](from, writer, cancellationToken);
        }
    }

    private sealed class ListLoggerFactory(int? throwOn = null) : ILoggerFactory
    {
        private readonly int? _throwOn = throwOn;

        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        public TaskCompletionSource Thrown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger CreateLogger(string categoryName) => new ListLogger(this);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class ListLogger(ListLoggerFactory factory) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (eventId.Id == factory._throwOn)
                {
                    factory.Thrown.TrySetResult();
                    throw new InvalidOperationException("logger failed");
                }

                var values = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (state is IReadOnlyList<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var (key, value) in pairs)
                    {
                        values[key] = value;
                    }
                }

                factory.Entries.Enqueue(new LogEntry(eventId.Id, formatter(state, exception), values, exception));
            }
        }
    }

    private sealed record LogEntry(int EventId, string Message, Dictionary<string, object?> Values, Exception? Exception);
}
