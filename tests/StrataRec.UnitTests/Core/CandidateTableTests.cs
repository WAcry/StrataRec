using StrataRec.Core.Columns;
using StrataRec.Core.Keys;
using StrataRec.Core.Memory;
using StrataRec.Core.Tables;
using StrataRec.Core.Types;

namespace StrataRec.UnitTests.Core;

public class CandidateTableTests
{
    private static CandidateTable NewTable(int capacity, out RequestMemory memory)
    {
        memory = new RequestMemory();
        var schema = new TableSchema(EntityKeyType.Int64, new[] { ColumnType.Int64, ColumnType.Float64, ColumnType.Parse("float32?") });
        return new CandidateTable(schema, capacity, memory);
    }

    [Theory]
    [InlineData(EntityKeyType.Int64)]
    [InlineData(EntityKeyType.String)]
    public void AppendRows_FromAnotherTable_TakesTheKeysOfTheGivenRows_InTheirOrder(EntityKeyType keyType)
    {
        var memory = new RequestMemory();
        var schema = new TableSchema(keyType, new[] { keyType == EntityKeyType.Int64 ? ColumnType.Int64 : ColumnType.String });
        var from = new CandidateTable(schema, 4, memory);
        var table = new CandidateTable(schema, 4, memory);
        if (keyType == EntityKeyType.Int64)
        {
            from.AppendRows(new long[] { 10, 20, 30, 40 });
            table.AppendRows(new long[] { 1 });
        }
        else
        {
            from.AppendRows(new[] { "10", "20", "30", "40" });
            table.AppendRows(new[] { "1" });
        }

        var first = table.AppendRows(from, new[] { 3, 1 });

        Assert.Equal(1, first);
        Assert.Equal(new[] { "1", "40", "20" }, table.Rows.Order.ToArray().Select(row => table.GetKey(row).ToString()));
        Assert.Throws<InvalidOperationException>(() => table.AppendRows(from, new[] { 0, 1 }));
        memory.Release();
    }

    [Theory]
    [InlineData(EntityKeyType.Int64, -1)]
    [InlineData(EntityKeyType.Int64, 2)]
    [InlineData(EntityKeyType.String, -1)]
    [InlineData(EntityKeyType.String, 2)]
    public void AppendRows_FromAnotherTable_RefusesARowItDoesNotHold_AndTakesNoRoom(EntityKeyType keyType, int row)
    {
        var memory = new RequestMemory();
        var schema = new TableSchema(keyType, new[] { keyType == EntityKeyType.Int64 ? ColumnType.Int64 : ColumnType.String });
        var from = new CandidateTable(schema, 4, memory);
        var table = new CandidateTable(schema, 2, memory);
        if (keyType == EntityKeyType.Int64)
        {
            from.AppendRows(new long[] { 10, 20 });
        }
        else
        {
            from.AppendRows(new[] { "10", "20" });
        }

        // Row 2 is within what the table has room for, and holds no key.
        Assert.Throws<ArgumentOutOfRangeException>(() => table.AppendRows(from, new[] { 0, row }));

        Assert.Equal(0, table.AppendRows(from, new[] { 1, 0 }));
        Assert.Equal(new[] { "20", "10" }, table.Rows.Order.ToArray().Select(r => table.GetKey(r).ToString()));
        memory.Release();
    }

    [Fact]
    public void Fork_RentsForTheRowsTheTableHolds_NotForTheRowsItOnceHadRoomFor()
    {
        var table = NewTable(65536, out var memory);
        table.AppendRows(new long[] { 10, 20, 30 });
        table.Rows.Replace(new[] { 2, 0 }, allowDrop: true);
        table.ReleaseRowBudget(65533);
        var rented = memory.RentedBytes;

        var fork = table.Fork();

        Assert.InRange(memory.RentedBytes - rented, 0, 4096);
        Assert.Equal(new[] { 2, 0 }, fork.Rows.Order.ToArray());
        fork.Rows.Replace(new[] { 0 }, allowDrop: true);
        Assert.Equal(new[] { 2, 0 }, table.Rows.Order.ToArray());
        Assert.False(fork.Rows.IsAlive(1));
        memory.Release();
    }

    [Fact]
    public void ATableReturnedEarly_GivesBackWhatIsItsOwn_AndNotWhatTheRequestKeeps()
    {
        var pool = new ClearingPool();
        var memory = new RequestMemory(pool);
        var schema = new TableSchema(EntityKeyType.Int64, new[] { ColumnType.Int64, ColumnType.Float64, ColumnType.Parse("float32?") });
        var table = new CandidateTable(schema, 8, memory);
        table.AppendRows(new long[] { 10, 20, 30 });
        ((ScalarColumn<double>)table.GetOrCreateSlot(1)).Set(0, 2.5);
        var fork = table.Fork();
        var adopted = (ScalarColumn<float>)fork.GetOrCreateSlot(2);
        adopted.Set(0, 1.5f);
        table.Adopt(2, adopted);
        Assert.True(fork.ContainsKey(table.GetKey(1)));
        var other = new CandidateTable(schema, 8, memory);
        other.AppendRows(new long[] { 40 });
        other.GetOrCreateSlot(1);

        fork.ReturnEarly(table);
        var byFork = pool.Returned;
        other.ReturnEarly(table);

        // The fork's ranking and key index, and nothing it shares or the request adopted: what the pool got back it cleared.
        Assert.Equal(7, byFork);
        Assert.True(pool.Returned - byFork >= 6, $"the other table gave back {pool.Returned - byFork} arrays");
        Assert.Equal((10L, 2.5, 1.5f), (table.GetKey(0).Int64Value, ((ScalarColumn<double>)table.TryGetSlot(1)!)[0], ((ScalarColumn<float>)table.TryGetSlot(2)!)[0]));
        Assert.Equal([0, 1, 2], table.Rows.Order.ToArray());
        memory.Release();
    }

    private sealed class ClearingPool : IBufferPool
    {
        public int Returned { get; private set; }

        public T[] Rent<T>(int minimumLength) => new T[Math.Max(1, minimumLength)];

        public void Return<T>(T[] array, bool clearArray)
        {
            Array.Clear(array);
            Returned++;
        }
    }

    [Fact]
    public void Append_FilterReorder_Compact_PreservesValuesAndFillState()
    {
        var table = NewTable(16, out var memory);
        table.AppendRows(new long[] { 10, 20, 30, 40, 50 });
        var score = (ScalarColumn<double>)table.GetOrCreateSlot(1);
        var feature = (ScalarColumn<float>)table.GetOrCreateSlot(2);
        var filled = table.GetFilled(2);
        for (var r = 0; r < 5; r++)
        {
            score.Set(r, r * 1.5);
            feature.Set(r, r);
            Bits.Set(filled, r);
        }

        feature.SetMissing(3);

        table.Rows.Replace(new[] { 4, 3, 0 }, allowDrop: true);
        Assert.Equal(3, table.Rows.Count);
        Assert.False(table.Rows.IsAlive(1));
        Assert.Equal(3.0 / 5.0, table.LiveRatio, 6);

        table.Compact();

        Assert.Equal(3, table.PhysicalRowCount);
        Assert.Equal(new[] { 0, 1, 2 }, table.Rows.Order.ToArray());
        Assert.Equal(new long[] { 50, 40, 10 }, new[] { table.Int64Ids[0], table.Int64Ids[1], table.Int64Ids[2] });
        score = (ScalarColumn<double>)table.TryGetSlot(1)!;
        feature = (ScalarColumn<float>)table.TryGetSlot(2)!;
        Assert.Equal(6.0, score[0]);
        Assert.Equal(4.5, score[1]);
        Assert.False(feature.IsValid(1));
        Assert.True(feature.IsValid(0));
        Assert.True(table.IsFilledForLiveRows(2));
        Assert.Equal(1, table.FindRow(EntityKey.FromInt64(40)));

        memory.Release();
        Assert.True(memory.IsReturned);
    }

    [Fact]
    public void Rollback_LeavesTheTableAsAtTheCheckpoint_AndTheReleasedRowsAreReusedClean()
    {
        var table = NewTable(6, out var memory);
        table.AppendRows(new long[] { 1, 2, 3 });
        var score = (ScalarColumn<double>)table.GetOrCreateSlot(1);
        var feature = (ScalarColumn<float>)table.GetOrCreateSlot(2);
        for (var r = 0; r < 3; r++)
        {
            score.Set(r, r);
            feature.Set(r, r);
            Bits.Set(table.GetFilled(2), r);
        }

        table.Rows.Retain(new[] { true, false, true });
        Assert.Equal(1, table.FindRow(EntityKey.FromInt64(2)));

        var checkpoint = table.Checkpoint();
        Assert.Equal(3, table.AppendRows(new long[] { 7, 8 }));
        for (var r = 3; r < 5; r++)
        {
            score.Set(r, 10 * r);
            feature.Set(r, r);
            Bits.Set(table.GetFilled(2), r);
        }

        Assert.Equal(3, table.FindRow(EntityKey.FromInt64(7)));
        table.Rows.Replace(new[] { 4, 0 }, allowDrop: true);

        table.Rollback(checkpoint);

        Assert.Equal((3, 3), (table.PhysicalRowCount, table.FreeRows));
        Assert.Equal(new[] { 0, 2 }, table.Rows.Order.ToArray());
        Assert.Equal(new[] { true, false, true, false, false }, Enumerable.Range(0, 5).Select(table.Rows.IsAlive));
        Assert.Equal(-1, table.FindRow(EntityKey.FromInt64(7)));
        Assert.Equal(-1, table.FindRow(EntityKey.FromInt64(8)));
        Assert.Equal(1, table.FindRow(EntityKey.FromInt64(2)));
        for (var r = 3; r < 5; r++)
        {
            Assert.False(score.IsValid(r));
            Assert.False(feature.IsValid(r));
            Assert.False(Bits.Get(table.GetFilled(2), r));
            Assert.False(Bits.Get(table.GetFilled(TableSchema.EntityIdSlot), r));
        }

        Assert.Equal((2.0, 2f), (score[2], feature[2]));
        Assert.True(table.IsFilledForLiveRows(2));

        Assert.Equal(3, table.AppendRows(new long[] { 8, 7, 9 }));
        Assert.Equal(new[] { 3, 4, 5 }, new long[] { 8, 7, 9 }.Select(id => table.FindRow(EntityKey.FromInt64(id))));
        for (var r = 3; r < 6; r++)
        {
            Assert.False(score.IsValid(r));
            Assert.False(Bits.Get(table.GetFilled(2), r));
        }

        Assert.False(table.IsFilledForLiveRows(2));
        Assert.Throws<InvalidOperationException>(() => table.AppendRows(new long[] { 10 }));
        memory.Release();
    }

    [Theory]
    [InlineData(5000)]
    [InlineData(500)]
    [InlineData(25)]
    public void StringIds_AppendedInBatches_AllocateNothingOnceThePoolIsWarm(int batch)
    {
        // Measured on this thread, which runs the code under test alone; the first round warms the pools.
        var ids = Enumerable.Range(0, 5000).Select(i => "id-" + i).ToArray();
        var batches = Enumerable.Range(0, (ids.Length + batch - 1) / batch)
            .Select(b => (IReadOnlyList<string>)new ArraySegment<string>(ids, b * batch, Math.Min(batch, ids.Length - (b * batch)))).ToArray();
        long Appended()
        {
            var memory = new RequestMemory();
            var table = new CandidateTable(new TableSchema(EntityKeyType.String, new[] { ColumnType.String }), ids.Length, memory);
            var before = GC.GetAllocatedBytesForCurrentThread();
            foreach (var keys in batches)
            {
                table.AppendRows(keys);
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(ids.Length, table.Rows.Count);
            Assert.Equal("id-4999", table.StringIds.Get(4999));
            memory.Release();
            return allocated;
        }

        Appended();
        var allocated = Appended();

        Assert.True(allocated < 4096, $"{allocated} B for 5,000 ids in batches of {batch}");
    }

    [Fact]
    public void Rollback_ReleasesKeysThatWereNeverLookedUp_ForStringKeysToo()
    {
        var memory = new RequestMemory();
        var table = new CandidateTable(new TableSchema(EntityKeyType.String, new[] { ColumnType.String }), 4, memory);
        table.AppendRows(new[] { "a", "b" });
        var checkpoint = table.Checkpoint();
        table.AppendRows(new[] { "c" });

        table.Rollback(checkpoint);

        Assert.Equal(-1, table.FindRow(EntityKey.FromString("c")));
        Assert.Equal(1, table.FindRow(EntityKey.FromString("b")));
        Assert.Equal(2, table.AppendRows(new[] { "c", "d" }));
        Assert.Equal((2, 3), (table.FindRow(EntityKey.FromString("c")), table.FindRow(EntityKey.FromString("d"))));
        memory.Release();
    }

    [Fact]
    public void Rollback_IsRefusedAcrossACompact_OrWithoutACheckpoint()
    {
        var table = NewTable(8, out var memory);
        table.AppendRows(new long[] { 1, 2, 3 });
        var checkpoint = table.Checkpoint();
        table.Rows.Truncate(2);
        table.Compact(); // rows moved: the checkpoint's row numbers mean something else now

        Assert.Throws<InvalidOperationException>(() => table.Rollback(checkpoint));
        Assert.Throws<InvalidOperationException>(() => table.Rollback(default));
        memory.Release();
    }

    [Fact]
    public void Replace_RejectsDeadOrDuplicateRows()
    {
        var table = NewTable(8, out _);
        table.AppendRows(new long[] { 1, 2, 3 });
        table.Rows.Truncate(2);
        Assert.Throws<InvalidOperationException>(() => table.Rows.Replace(new[] { 2 }, allowDrop: true));
        Assert.Throws<InvalidOperationException>(() => table.Rows.Replace(new[] { 0, 0 }, allowDrop: true));
        Assert.Throws<InvalidOperationException>(() => table.Rows.Replace(new[] { 1 }, allowDrop: false));
    }

    [Fact]
    public void Append_BeyondCapacity_Throws()
    {
        var table = NewTable(2, out _);
        Assert.Throws<InvalidOperationException>(() => table.AppendRows(new long[] { 1, 2, 3 }));
    }

    [Theory]
    [InlineData("float32?", StorageKind.Float32, true, 0)]
    [InlineData("list<float32,64>", StorageKind.List, false, 64)]
    [InlineData("list<bool,3>?", StorageKind.List, true, 3)]
    [InlineData("list<int64>", StorageKind.List, false, 0)]
    [InlineData("list<float32>?", StorageKind.List, true, 0)]
    [InlineData("string", StorageKind.String, false, 0)]
    public void ColumnType_ParseRoundTrips(string text, StorageKind kind, bool nullable, int length)
    {
        var t = ColumnType.Parse(text);
        Assert.Equal(kind, t.Kind);
        Assert.Equal(nullable, t.Nullable);
        Assert.Equal(length, t.FixedLength);
        Assert.Equal(text, t.ToString());
    }

    [Fact]
    public void ColumnType_RejectsUnknown() => Assert.False(ColumnType.TryParse("float16", out _, out _));

    [Fact]
    public void ADroppedKeyAFailedAttemptBroughtBack_IsFoundAtItsRowFromBeforeAgain()
    {
        var table = NewTable(8, out var memory);
        table.AppendRows(new long[] { 1, 2, 3 });
        table.Rows.Retain(new[] { true, false, true });
        var checkpoint = table.Checkpoint();
        Assert.Equal(3, table.AppendRows(new long[] { 2 }));
        Assert.Equal(3, table.FindRow(EntityKey.FromInt64(2)));

        table.Rollback(checkpoint);

        Assert.Equal(1, table.FindRow(EntityKey.FromInt64(2)));
        Assert.False(table.Rows.IsAlive(1));
        Assert.Equal(4, table.AppendRows(new long[] { 4, 2 }) + 1);
        Assert.Equal(4, table.FindRow(EntityKey.FromInt64(2)));
        memory.Release();
    }

    [Fact]
    public void FindRow_IndexesRowsAppendedAfterTheFirstLookup_ADroppedKeyBroughtBackAtItsNewRow()
    {
        var table = NewTable(16, out var memory);
        Assert.Equal(-1, table.FindRow(EntityKey.FromInt64(10)));

        table.AppendRows(new long[] { 10, 20, 30 });
        Assert.Equal(1, table.FindRow(EntityKey.FromInt64(20)));
        Assert.Equal(-1, table.FindRow(EntityKey.FromInt64(40)));

        table.Rows.Retain(new[] { true, false, true });
        table.AppendRows(new long[] { 40, 20, 50 });
        Assert.Equal(3, table.FindRow(EntityKey.FromInt64(40)));
        Assert.Equal(4, table.FindRow(EntityKey.FromInt64(20)));
        Assert.True(table.Rows.IsAlive(4));
        Assert.Equal(5, table.FindRow(EntityKey.FromInt64(50)));
        Assert.Equal(-1, table.FindRow(EntityKey.FromString("20")));

        table.Rows.Replace(new[] { 5, 0, 3 }, allowDrop: true);
        Assert.Equal(4, table.FindRow(EntityKey.FromInt64(20)));
        Assert.Equal(2, table.FindRow(EntityKey.FromInt64(30)));
        table.Compact();
        Assert.Equal(0, table.FindRow(EntityKey.FromInt64(50)));
        Assert.Equal(1, table.FindRow(EntityKey.FromInt64(10)));
        Assert.Equal(2, table.FindRow(EntityKey.FromInt64(40)));
        Assert.Equal(-1, table.FindRow(EntityKey.FromInt64(30)));
        Assert.Equal(-1, table.FindRow(EntityKey.FromInt64(20)));
        Assert.True(table.ContainsKey(EntityKey.FromInt64(20)));

        table.AppendRows(new long[] { 30, 60 });
        Assert.Equal(3, table.FindRow(EntityKey.FromInt64(30)));
        Assert.Equal(4, table.FindRow(EntityKey.FromInt64(60)));
        memory.Release();
    }

    [Theory]
    [InlineData(EntityKeyType.Int64)]
    [InlineData(EntityKeyType.String)]
    public void ContainsKey_KnowsTheKeysACompactReleased_AcrossCompactions_ButNotWhatARollbackReleased(EntityKeyType keyType)
    {
        var memory = new RequestMemory();
        var table = new CandidateTable(new TableSchema(keyType, new[] { keyType == EntityKeyType.Int64 ? ColumnType.Int64 : ColumnType.String }), 8, memory);
        EntityKey K(long n) => keyType == EntityKeyType.Int64 ? EntityKey.FromInt64(n) : EntityKey.FromString("k" + n);
        void Append(params long[] keys)
        {
            if (keyType == EntityKeyType.Int64)
            {
                table.AppendRows(keys);
            }
            else
            {
                table.AppendRows(keys.Select(k => "k" + k).ToArray());
            }
        }

        Append(1, 2, 3, 4);
        table.Rows.Retain(new[] { false, true, false, false });
        Assert.True(table.ContainsKey(K(1)));
        table.Compact();

        Assert.Equal(-1, table.FindRow(K(1)));
        Assert.True(table.ContainsKey(K(1)) && table.ContainsKey(K(3)) && table.ContainsKey(K(4)) && table.ContainsKey(K(2)));
        Assert.False(table.ContainsKey(K(5)));
        Assert.False(table.ContainsKey(keyType == EntityKeyType.Int64 ? EntityKey.FromString("k1") : EntityKey.FromInt64(1)));

        var checkpoint = table.Checkpoint();
        Append(6);
        Assert.True(table.ContainsKey(K(6)));
        table.Rollback(checkpoint);
        Assert.False(table.ContainsKey(K(6)));

        Append(5, 6);
        table.Rows.Retain(new[] { true, false, true });
        table.Compact();
        Assert.Equal(-1, table.FindRow(K(5)));
        Assert.True(table.ContainsKey(K(5)) && table.ContainsKey(K(1)) && table.ContainsKey(K(6)));
        Assert.Equal((0, 1), (table.FindRow(K(2)), table.FindRow(K(6))));
        memory.Release();
    }

    [Fact]
    public void FindRow_StringKeys()
    {
        var memory = new RequestMemory();
        var table = new CandidateTable(new TableSchema(EntityKeyType.String, new[] { ColumnType.String }), 8, memory);
        table.AppendRows(new[] { "a", "B", "A" });
        Assert.Equal(0, table.FindRow(EntityKey.FromString("a")));
        Assert.Equal(1, table.FindRow(EntityKey.FromString("B")));
        Assert.Equal(2, table.FindRow(EntityKey.FromString("A")));
        Assert.Equal(-1, table.FindRow(EntityKey.FromString("b")));
        Assert.Equal(-1, table.FindRow(EntityKey.FromInt64(0)));

        table.AppendRows(new[] { "c" });
        Assert.Equal(3, table.FindRow(EntityKey.FromString("c")));
        memory.Release();
    }

    [Fact]
    public void Compact_GivesBackTheArraysItReplaces_AtOnce_AndWhatItKeepsWithTheRequest()
    {
        var pool = new LedgerPool();
        var memory = new RequestMemory(pool);
        var table = WideTable(1_200, memory);
        AppendWritten(table, 1, 1_000);
        var scores = ((ScalarColumn<double>)table.TryGetSlot(1)!).Values;
        var validity = table.TryGetSlot(2)!.Validity!;
        var names = ((StringColumn)table.TryGetSlot(3)!).Values;

        // Doubles, floats and strings are only in the columns' values and the lists' elements.
        var replaced = pool.Out.Where(a => a is double[] or float[] or string[]).Append(validity).ToArray();
        Assert.Equal(6, replaced.Length);
        var bitmaps = pool.Out.Count(a => a.GetType() == typeof(ulong[])); // validity and fill state

        table.Rows.Replace(new[] { 700, 3, 999, 41 }, allowDrop: true);
        table.Compact();

        Assert.All(replaced, a => Assert.DoesNotContain(a, pool.Out));
        Assert.All(scores, v => Assert.Equal(unchecked((long)0xCDCDCDCDCDCDCDCD), BitConverter.DoubleToInt64Bits(v)));
        Assert.All(names, Assert.Null);
        AssertWritten(table, [701, 4, 1_000, 42]);

        Assert.Equal(bitmaps, pool.Out.Count(a => a.GetType() == typeof(ulong[])));

        // The lists written after the compaction go behind the survivors' elements, not over them.
        AppendWritten(table, 2_001, 200);
        AssertWritten(table, [701, 4, 1_000, 42, .. Enumerable.Range(2_001, 200).Select(key => (long)key)]);

        // A second compaction gives back what the first one rented.
        table.Rows.Truncate(3);
        table.Compact();
        Assert.Equal(bitmaps, pool.Out.Count(a => a.GetType() == typeof(ulong[])));
        Assert.Equal(5, pool.Out.Count(a => a is double[] or float[] or string[]));
        AssertWritten(table, [701, 4, 1_000]);

        memory.Release();
        pool.AssertEveryArrayCameBackOnce();
    }

    [Fact]
    public void Compact_WhileACallOfTheRequestIsRunning_GivesNothingBackUntilTheCallAndTheRequestHaveEnded()
    {
        var pool = new LedgerPool();
        var memory = new RequestMemory(pool);
        var table = WideTable(64, memory);
        AppendWritten(table, 1, 64);
        var scores = ((ScalarColumn<double>)table.TryGetSlot(1)!).Values;
        var seen = scores.AsSpan(0, 64).ToArray();
        var strings = pool.Out.OfType<string[]>().Count();

        memory.Hold(); // a call that may have been handed any array of the request, and reads it until it ends
        table.Rows.Truncate(2);
        table.Compact();

        Assert.Contains(scores, pool.Out);
        Assert.Equal(seen, scores.AsSpan(0, 64).ToArray());
        AssertWritten(table, [1, 2]);

        // The string column has its new values beside the old; the string lists' elements were not copied beside theirs.
        Assert.Equal(strings + 1, pool.Out.OfType<string[]>().Count());

        memory.Release();
        Assert.Contains(scores, pool.Out);
        memory.Release();
        pool.AssertEveryArrayCameBackOnce();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Compact_NeverLeavesAListsElementsInALongerArray(bool powersOfTwo)
    {
        var pool = new LedgerPool(powersOfTwo);
        var memory = new RequestMemory(pool);
        var table = new CandidateTable(new TableSchema(EntityKeyType.Int64, new[] { ColumnType.Int64, ColumnType.Parse("list<float32>") }), 128, memory);
        var first = table.AppendRows(Enumerable.Range(1, 128).Select(key => (long)key).ToArray());
        var vectors = (ListColumn<float>)table.GetOrCreateSlot(1);
        var vector = Enumerable.Range(0, 16_384).Select(i => (float)i).ToArray();
        vectors.Set(first + 100, vector);
        var before = pool.Out.OfType<float[]>().Sum(a => a.Length);
        var elements = pool.Out.OfType<float[]>().MaxBy(a => a.Length)!;

        table.Rows.Replace(new[] { first + 100 }, allowDrop: true);
        table.Compact();

        // Nothing would be freed (the dropped rows had no element, the array is no longer than needed): they stay.
        Assert.Equal(vector, vectors.Get(0).ToArray());
        Assert.True(pool.Out.OfType<float[]>().Sum(a => a.Length) <= before);
        Assert.Contains(elements, pool.Out);

        memory.Release();
        pool.AssertEveryArrayCameBackOnce();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Compact_LeavesTheRoomOfTheDroppedRowsElements_ToTheListsWrittenAfterIt(bool powersOfTwo)
    {
        var pool = new LedgerPool(powersOfTwo);
        var memory = new RequestMemory(pool);
        var table = new CandidateTable(new TableSchema(EntityKeyType.Int64, new[] { ColumnType.Int64, ColumnType.Parse("list<float32>") }), 128, memory);
        var first = table.AppendRows(Enumerable.Range(1, 64).Select(key => (long)key).ToArray());
        var vectors = (ListColumn<float>)table.GetOrCreateSlot(1);
        var vector = Enumerable.Range(0, 256).Select(i => (float)i).ToArray();
        vectors.Set(first, vector);
        vectors.Set(first + 1, vector); // the two fill the array the column started with
        var before = pool.Out.OfType<float[]>().Sum(a => a.Length);

        table.Rows.Truncate(1);
        table.Compact();
        var added = table.AppendRows(new[] { 1_000L });
        vectors.Set(added, [1f, 2f, 3f, 4f]);

        Assert.Equal(vector, vectors.Get(0).ToArray());
        Assert.Equal([1f, 2f, 3f, 4f], vectors.Get(added).ToArray());
        Assert.Equal(before, pool.Out.OfType<float[]>().Sum(a => a.Length));

        memory.Release();
        pool.AssertEveryArrayCameBackOnce();
    }

    [Theory]
    [InlineData("float64?")]
    [InlineData("string?")]
    [InlineData("list<int64>?")]
    public void AColumnGivenBackEarly_ReturnsEveryArrayItRented_ItsValidityIncluded(string type)
    {
        var pool = new LedgerPool();
        var memory = new RequestMemory(pool);
        var column = ColumnBuffer.Create(ColumnType.Parse(type), 8, memory);
        column.SetMissing(3);
        Assert.NotNull(column.Validity);

        column.ReturnEarly();

        Assert.Empty(pool.Out);
        memory.Release();
        pool.AssertEveryArrayCameBackOnce();
    }

    private static CandidateTable WideTable(int capacity, RequestMemory memory) => new(
        new TableSchema(EntityKeyType.Int64, new[]
        {
            ColumnType.Int64, ColumnType.Float64, ColumnType.Parse("float32?"), ColumnType.String,
            ColumnType.Parse("list<float32,8>"), ColumnType.Parse("list<string>"),
        }),
        capacity,
        memory);

    /// <summary>Appends keys <c>[firstKey, firstKey + count)</c> and writes every column of each from its key.</summary>
    private static void AppendWritten(CandidateTable table, long firstKey, int count)
    {
        var keys = new long[count];
        for (var i = 0; i < count; i++)
        {
            keys[i] = firstKey + i;
        }

        var first = table.AppendRows(keys);
        var score = (ScalarColumn<double>)table.GetOrCreateSlot(1);
        var feature = (ScalarColumn<float>)table.GetOrCreateSlot(2);
        var name = (StringColumn)table.GetOrCreateSlot(3);
        var vector = (ListColumn<float>)table.GetOrCreateSlot(4);
        var tags = (ListColumn<string>)table.GetOrCreateSlot(5);
        for (var i = 0; i < count; i++)
        {
            var (row, key) = (first + i, keys[i]);
            score.Set(row, key * 1.5);
            if (key % 7 != 0)
            {
                feature.Set(row, key);
            }

            name.Set(row, "n" + key);
            vector.Set(row, VectorOf(key));
            tags.Set(row, TagsOf(key));
            Bits.Set(table.GetFilled(2), row);
        }
    }

    /// <summary>The live rows, in rank order, are the rows of <paramref name="expected"/> as <see cref="AppendWritten"/> wrote them.</summary>
    private static void AssertWritten(CandidateTable table, long[] expected)
    {
        var order = table.Rows.Order;
        Assert.Equal(expected.Length, order.Length);
        var score = (ScalarColumn<double>)table.TryGetSlot(1)!;
        var feature = (ScalarColumn<float>)table.TryGetSlot(2)!;
        var name = (StringColumn)table.TryGetSlot(3)!;
        var vector = (ListColumn<float>)table.TryGetSlot(4)!;
        var tags = (ListColumn<string>)table.TryGetSlot(5)!;
        for (var rank = 0; rank < order.Length; rank++)
        {
            var (row, key) = (order[rank], expected[rank]);
            Assert.Equal(key, table.Int64Ids[row]);
            Assert.Equal((true, key * 1.5), (score.IsValid(row), score[row]));
            Assert.Equal(key % 7 != 0, feature.IsValid(row));
            Assert.True(key % 7 == 0 || feature[row] == key);
            Assert.Equal((true, "n" + key), (name.IsValid(row), name.Get(row)));
            Assert.Equal(VectorOf(key), vector.Get(row).ToArray());
            Assert.Equal(TagsOf(key), tags.Get(row).ToArray());
            Assert.True(Bits.Get(table.GetFilled(2), row));
        }
    }

    private static float[] VectorOf(long key)
    {
        var vector = new float[8];
        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] = key + (i / 8f);
        }

        return vector;
    }

    private static string[] TagsOf(long key)
    {
        var tags = new string[(int)(key % 4)];
        for (var i = 0; i < tags.Length; i++)
        {
            tags[i] = key + ":" + i;
        }

        return tags;
    }
}
