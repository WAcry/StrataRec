using StrataRec.Core.Memory;

namespace StrataRec.UnitTests.Core;

/// <summary>
/// Test runs poison returned buffers, in Release as in Debug: the guard against one request reading another's
/// data must run where CI runs, which is the Release build.
/// </summary>
public sealed class BufferPoisoningTests
{
    [Fact]
    public void TestRuns_TurnPoisoningOn()
    {
        Assert.True(RequestMemory.PoisonReturnedBuffers, "every test project sets the StrataRec.PoisonReturnedBuffers runtime switch");
    }

    [Fact]
    public void AReturnedBuffer_IsFilledWithThePoisonByte_AndOneOfReferences_IsLeftToThePool()
    {
        var pool = new KeepingPool();
        var memory = new RequestMemory(pool);
        var numbers = memory.Rent<long>(4);
        numbers.AsSpan().Fill(42);
        var strings = memory.Rent<string>(2);
        strings[0] = "kept";

        memory.Release();

        Assert.All(numbers, n => Assert.Equal(unchecked((long)0xCDCDCDCDCDCDCDCD), n));
        Assert.Equal(2, pool.Returned.Count);
        Assert.Contains((Array)strings, pool.Returned);
    }

    [Fact]
    public void AScratchBuffer_GoesBackAtOnce_Poisoned_AndNotAgainWithTheRequest()
    {
        var pool = new KeepingPool();
        var memory = new RequestMemory(pool);
        var held = memory.Rent<int>(8);
        var scratch = memory.RentScratch<long>(4);
        scratch.AsSpan().Fill(42);

        Assert.Equal(8 * sizeof(int), memory.RentedBytes);
        memory.ReturnScratch(scratch);
        Assert.All(scratch, n => Assert.Equal(unchecked((long)0xCDCDCDCDCDCDCDCD), n));
        Assert.Equal(new Array[] { scratch }, pool.Returned);

        memory.Release();
        Assert.Equal(new Array[] { scratch, held }, pool.Returned);
    }

    [Fact]
    public void ABufferGivenBackEarly_GoesBackOnce_AndOneThatIsNotAtItsLease_StaysUntilTheRequestEnds()
    {
        var pool = new KeepingPool();
        var memory = new RequestMemory(pool);
        var first = memory.Rent<long>(4, out var firstLease);
        var second = memory.RentCleared<long>(4, out var secondLease);
        first.AsSpan().Fill(42);

        memory.ReturnEarly(first, secondLease);
        memory.ReturnEarly(first, secondLease + 1);
        memory.ReturnEarly(first, -1);
        Assert.Empty(pool.Returned);
        Assert.All(first, n => Assert.Equal(42, n));

        memory.ReturnEarly(first, firstLease);
        Assert.Equal(new Array[] { first }, pool.Returned);
        Assert.All(first, n => Assert.Equal(unchecked((long)0xCDCDCDCDCDCDCDCD), n));
        Assert.Equal(2 * 4 * sizeof(long), memory.RentedBytes);

        memory.ReturnEarly(first, firstLease);
        memory.Release();
        Assert.Equal(new Array[] { first, second }, pool.Returned);
    }

    [Fact]
    public void ALease_IsWhereItWas_AfterTheLedgerHasGrown_AndOnePastTheLastIsNoLease()
    {
        var pool = new LedgerPool();
        var memory = new RequestMemory(pool);
        var rented = new (long[] Buffer, int Lease)[200];
        for (var i = 0; i < rented.Length; i++)
        {
            rented[i] = (memory.Rent<long>(1, out var lease), lease);
            memory.ReturnEarly(rented[0].Buffer, lease + 1);
        }

        Assert.Equal(rented.Length, pool.Out.Length);

        memory.ReturnEarly(rented[0].Buffer, rented[0].Lease);
        memory.ReturnEarly(rented[100].Buffer, rented[100].Lease);
        memory.ReturnEarly(rented[199].Buffer, rented[199].Lease);
        Assert.Equal(rented.Length - 3, pool.Out.Length);
        Assert.DoesNotContain(rented[100].Buffer, pool.Out);

        memory.Release();
        pool.AssertEveryArrayCameBackOnce();
    }

    private sealed class KeepingPool : IBufferPool
    {
        public List<Array> Returned { get; } = new();

        public T[] Rent<T>(int minimumLength) => new T[minimumLength];

        public void Return<T>(T[] array, bool clearArray) => Returned.Add(array);
    }
}
