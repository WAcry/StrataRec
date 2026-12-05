using StrataRec.Core.Columns;
using StrataRec.Core.Keys;
using StrataRec.Core.Types;
using StrataRec.Core.Values;
using StrataRec.Features.Connectors;
using StrataRec.Features.Runtime;
using StrataRec.UnitTests.Core;

namespace StrataRec.UnitTests.Features;

/// <summary>
/// <see cref="StrataRec.Core.Memory.RequestMemory.RentedBytes"/> counts the ledger only.
/// </summary>
public class FillTemporariesTests
{
    [Fact]
    public async Task AFillOrPrefetchWithNothingLeftToDo_PutsNothingOnTheLedger()
    {
        var rig = new FeatureTestRig().Source("item_store", ScriptedConnector.Values((key, _) => key));
        var @base = rig.Physical("item.base", FeatureTestRig.Item, ColumnType.Int64, "item_store", ScalarValue.FromInt64(0));
        var copy = rig.Derived("item.copy", FeatureTestRig.Item, ColumnType.Int64.AsNullable(), TestExpression.CopyInt64("item.base", rig.SlotOf(@base)), [@base]);
        rig.Build();
        var request = rig.NewRequest([1, 2, 3]);
        await request.EnsureAsync(copy);
        var ledger = request.Memory.RentedBytes;

        await request.EnsureAsync(copy);
        await request.Fetcher.EnsureAsync([copy], [2, 0], CancellationToken.None);
        request.Fetcher.Prefetch([@base], CancellationToken.None);

        Assert.Equal(ledger, request.Memory.RentedBytes);
    }

    [Fact]
    public async Task ASecondLocalReadOfAsManyRows_PutsNothingMoreOnTheLedger()
    {
        const int Rows = 1_000;
        var rig = new FeatureTestRig().LocalSource("item_store", writer =>
        {
            for (var id = 1; id <= 2 * Rows; id++)
            {
                var record = writer.Begin(id, 1);
                record.Set(writer.Schema.FieldIndex("score"), ScalarValue.FromFloat64(id * 0.5));
                record.Set(writer.Schema.FieldIndex("clicks"), ScalarValue.FromInt64(id));
                Assert.True(record.Commit());
            }
        });
        var score = rig.Physical("item.score", FeatureTestRig.Item, ColumnType.Float64, "item_store");
        var clicks = rig.Physical("item.clicks", FeatureTestRig.Item, ColumnType.Int64, "item_store", ScalarValue.FromInt64(0));
        rig.Build();
        var request = rig.NewRequest(Enumerable.Range(1, 2 * Rows).Select(i => (long)i).ToArray());
        await request.Fetcher.EnsureAsync([score, clicks], Enumerable.Range(0, Rows).ToArray(), CancellationToken.None);
        var ledger = request.Memory.RentedBytes;

        await request.Fetcher.EnsureAsync([score, clicks], Enumerable.Range(Rows, Rows).ToArray(), CancellationToken.None);

        Assert.Equal(ledger, request.Memory.RentedBytes);
        Assert.Equal(2 * Rows * 0.5, request.Value(score, (2 * Rows) - 1).AsFloat64());
        Assert.Equal(Rows + 1, request.Value(clicks, Rows).AsInt64());
    }

    [Fact]
    public async Task AFetch_KeepsWhatItRentedUntilItIsBackfilled_AndThenTheRequestHoldsOnlyTheColumns()
    {
        var rig = new FeatureTestRig().Source(
            "item_store",
            ScriptedConnector.Values((key, field) => field switch
            {
                "score" => key * 0.5,
                "tag" => "t" + key,
                _ => new[] { key, key + 0.5f },
            }),
            maxBatch: 2);
        var score = rig.Physical("item.score", FeatureTestRig.Item, ColumnType.Float64, "item_store");
        var tag = rig.Physical("item.tag", FeatureTestRig.Item, ColumnType.String, "item_store");
        var vector = rig.Physical("item.vector", FeatureTestRig.Item, ColumnType.List(StorageKind.Float32), "item_store");
        rig.Build();
        var pool = new LedgerPool();
        var request = rig.NewRequest([1, 2, 3, 4, 5], pool: pool);
        var table = pool.Out;

        // A prefetch nobody has read yet: its answer is in its staging, which the fill that needs it reads.
        request.Fetcher.Prefetch([score, tag, vector], CancellationToken.None);
        Assert.Single(pool.Out.Except(table).OfType<double[]>());
        Assert.NotEmpty(pool.Out.OfType<EntityKey[]>());

        Assert.Equal(FeatureState.Ok, (await request.EnsureAsync(score, tag, vector)).State);

        // Doubles, strings and floats are only in the three columns; the keys asked for and their index (longs) are back.
        var filled = pool.Out.Except(table).ToArray();
        Assert.Single(filled.OfType<double[]>());
        Assert.Single(filled.OfType<string[]>());
        Assert.Single(filled.OfType<float[]>());
        Assert.DoesNotContain(filled, a => a.GetType() == typeof(long[])); // by its exact type: a ulong[] is a long[] to the runtime
        Assert.Empty(filled.OfType<EntityKey[]>());
        for (var row = 0; row < 5; row++)
        {
            long key = row + 1;
            Assert.Equal(key * 0.5, request.Value(score, row).AsFloat64());
            Assert.Equal("t" + key, request.Value(tag, row).AsString());
            Assert.Equal([key, key + 0.5f], ((ListColumn<float>)request.Table.TryGetSlot(rig.SlotOf(vector))!).Get(row).ToArray());
        }

        request.Fetcher.EndRequest();
        request.Memory.Release();
        pool.AssertEveryArrayCameBackOnce();
    }

    [Fact]
    public async Task WhileAChunkTheFetchGaveUpOnIsRunning_WhatTheFetchRentedStaysRented_UntilTheFillAfterTheChunkEnds()
    {
        var late = new TaskCompletionSource<FetchStatus>(); // continuations inline: the call lets go of the memory where it answers
        Action? writeLate = null;
        var connector = new ScriptedConnector((keys, fields, writer, _) =>
        {
            if (keys.Key(0, 0).Int64Value == 1)
            {
                writeLate = () => ScriptedConnector.WriteAll(keys, fields, writer, (_, _) => -1.0);
                return new ValueTask<FetchStatus>(late.Task);
            }

            ScriptedConnector.WriteAll(keys, fields, writer, (key, _) => key * 0.5);
            return ValueTask.FromResult(FetchStatus.Ok);
        });
        var rig = new FeatureTestRig()
            .Source("item_store", connector, maxBatch: 2)
            .Source("other_store", ScriptedConnector.Values((key, _) => key * 2.0));
        var score = rig.Physical("item.score", FeatureTestRig.Item, ColumnType.Float64, "item_store");
        var other = rig.Physical("item.other", FeatureTestRig.Item, ColumnType.Float32, "other_store", ScalarValue.FromFloat64(0));
        rig.Build();
        var pool = new LedgerPool();
        var request = rig.NewRequest([1, 2, 3, 4], pool: pool);
        using var caller = new CancellationTokenSource();

        var fill = request.Fetcher.EnsureAsync(new[] { score }, caller.Token).AsTask();
        caller.Cancel();
        Assert.Equal(FeatureState.Degraded, (await fill).State);

        // The chunk of keys 1 and 2 runs on in its connector, and writes where it was told to: the staging beside the column.
        Assert.Equal(2, pool.Out.OfType<double[]>().Count());
        writeLate!();
        Assert.Equal(2, pool.Out.OfType<double[]>().Count());
        Assert.True(request.Value(score, 0).IsMissing);
        Assert.Equal(1.5, request.Value(score, 2).AsFloat64());

        late.SetResult(FetchStatus.Ok);
        Assert.Equal(FeatureState.Ok, (await request.EnsureAsync(other)).State);

        // Both fetches are backfilled and no call is running: the request holds the two columns.
        Assert.Single(pool.Out.OfType<double[]>());
        Assert.Single(pool.Out.OfType<float[]>());
        Assert.Empty(pool.Out.OfType<EntityKey[]>());
        Assert.Equal(1.5, request.Value(score, 2).AsFloat64());
        Assert.Equal(8f, request.Value(other, 3).AsFloat32());

        request.Fetcher.EndRequest();
        request.Memory.Release();
        pool.AssertEveryArrayCameBackOnce();
    }
}
