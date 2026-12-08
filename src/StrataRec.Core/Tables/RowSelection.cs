using StrataRec.Core.Columns;
using StrataRec.Core.Memory;

namespace StrataRec.Core.Tables;

/// <summary>
/// The live rows of a <see cref="CandidateTable"/> and their current ranking.
/// </summary>
/// <remarks>
/// Invariants: physical rows are only appended; dropped rows never come back; ordering never moves column data.
/// </remarks>
public sealed class RowSelection
{
    private readonly int _capacity;
    private int[] _order;
    private int[] _scratch;
    private ulong[] _alive;
    private ulong[] _seen;
    private int _orderLease;
    private int _scratchLease;
    private int _aliveLease;
    private int _seenLease;

    internal RowSelection(int capacity, RequestMemory memory)
    {
        _capacity = capacity;
        _order = memory.Rent<int>(Math.Max(1, capacity), out _orderLease);
        _scratch = memory.Rent<int>(Math.Max(1, capacity), out _scratchLease);
        _alive = memory.RentCleared<ulong>(Bits.WordCount(capacity), out _aliveLease);
        _seen = memory.Rent<ulong>(Bits.WordCount(capacity), out _seenLease);
    }

    /// <summary>
    /// A selection of the same rows in the same ranking that changes apart from <paramref name="source"/>, with room
    /// for the first <paramref name="rows"/> physical rows: all the source has, and none to append.
    /// </summary>
    internal RowSelection(RowSelection source, int rows, RequestMemory memory)
        : this(rows, memory)
    {
        source.Order.CopyTo(_order);
        source._alive.AsSpan(0, Bits.WordCount(rows)).CopyTo(_alive);
        Count = source.Count;
    }

    /// <summary>Number of live rows.</summary>
    public int Count { get; private set; }

    /// <summary>Live physical rows in rank order (rank 0 first).</summary>
    public ReadOnlySpan<int> Order => _order.AsSpan(0, Count);

    /// <summary>Liveness bitmap indexed by physical row.</summary>
    public ReadOnlySpan<ulong> AliveBits => _alive.AsSpan(0, Bits.WordCount(_capacity));

    public bool IsAlive(int physicalRow) => Bits.Get(_alive, physicalRow);

    internal void AppendRange(int firstPhysicalRow, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var row = firstPhysicalRow + i;
            _order[Count + i] = row;
            Bits.Set(_alive, row);
        }

        Count += count;
    }

    /// <summary>
    /// Replaces the ranking with <paramref name="newOrder"/>, which must contain distinct live rows. Live rows that are
    /// not listed are dropped. When <paramref name="allowDrop"/> is false, <paramref name="newOrder"/> must be a
    /// permutation of the current live rows.
    /// </summary>
    public void Replace(ReadOnlySpan<int> newOrder, bool allowDrop)
    {
        if (newOrder.Length > Count || (!allowDrop && newOrder.Length != Count))
        {
            throw new InvalidOperationException(
                allowDrop
                    ? $"New order has {newOrder.Length} rows but only {Count} are live."
                    : $"A pure reorder must keep all {Count} live rows, got {newOrder.Length}.");
        }

        var words = Bits.WordCount(_capacity);
        var seen = _seen;
        seen.AsSpan(0, words).Clear();
        foreach (var row in newOrder)
        {
            if ((uint)row >= (uint)_capacity || !Bits.Get(_alive, row) || Bits.Get(seen, row))
            {
                throw new InvalidOperationException($"Row {row} is not live or appears more than once in the new order.");
            }

            Bits.Set(seen, row);
        }

        newOrder.CopyTo(_scratch);
        (_order, _scratch, _orderLease, _scratchLease) = (_scratch, _order, _scratchLease, _orderLease);
        Count = newOrder.Length;
        (_alive, _seen, _aliveLease, _seenLease) = (seen, _alive, _seenLease, _aliveLease);
    }

    /// <summary>Keeps the rows whose rank position is flagged in <paramref name="keepByRank"/>; relative order is preserved.</summary>
    public void Retain(ReadOnlySpan<bool> keepByRank)
    {
        if (keepByRank.Length != Count)
        {
            throw new ArgumentException($"Expected {Count} flags, got {keepByRank.Length}.", nameof(keepByRank));
        }

        var n = 0;
        for (var i = 0; i < Count; i++)
        {
            var row = _order[i];
            if (keepByRank[i])
            {
                _order[n++] = row;
            }
            else
            {
                Bits.Clear(_alive, row);
            }
        }

        Count = n;
    }

    /// <summary>
    /// Gives a selection that <see cref="Retain"/> restricted to the rows of <paramref name="entered"/> flagged in
    /// <paramref name="inside"/> (by rank) the other rows back, each at its place: the ranking becomes
    /// <paramref name="entered"/> less the flagged rows no longer live.
    /// </summary>
    internal void Widen(ReadOnlySpan<int> entered, ReadOnlySpan<bool> inside)
    {
        var n = 0;
        for (var i = 0; i < entered.Length; i++)
        {
            var row = entered[i];
            if (!inside[i])
            {
                Bits.Set(_alive, row);
                _scratch[n++] = row;
            }
            else if (Bits.Get(_alive, row))
            {
                _scratch[n++] = row;
            }
        }

        (_order, _scratch, _orderLease, _scratchLease) = (_scratch, _order, _scratchLease, _orderLease);
        Count = n;
    }

    /// <summary>Keeps only the first <paramref name="count"/> rows of the ranking.</summary>
    public void Truncate(int count)
    {
        if (count >= Count)
        {
            return;
        }

        for (var i = Math.Max(0, count); i < Count; i++)
        {
            Bits.Clear(_alive, _order[i]);
        }

        Count = Math.Max(0, count);
    }

    /// <summary>Copies the current ranking into <paramref name="buffer"/> (length ≥ <see cref="Count"/>) and returns the count.</summary>
    public int Capture(Span<int> buffer)
    {
        Order.CopyTo(buffer);
        return Count;
    }

    /// <summary>
    /// Restores a ranking captured by <see cref="Capture"/> with no Compact in between. Only for
    /// <see cref="CandidateTable.Rollback"/>: undoing a node attempt restores more than the ranking.
    /// </summary>
    internal void Restore(ReadOnlySpan<int> captured)
    {
        foreach (var row in Order)
        {
            Bits.Clear(_alive, row);
        }

        captured.CopyTo(_order);
        Count = captured.Length;
        foreach (var row in captured)
        {
            Bits.Set(_alive, row);
        }
    }

    internal void ResetIdentity(int count)
    {
        var words = Bits.WordCount(_capacity);
        _alive.AsSpan(0, words).Clear();
        for (var i = 0; i < count; i++)
        {
            _order[i] = i;
        }

        Bits.SetRange(_alive, 0, count);
        Count = count;
    }

    /// <summary>Gives the arrays back before the request ends (<see cref="RequestMemory.ReturnEarly{T}"/>); the selection is not used afterwards.</summary>
    internal void ReturnEarly(RequestMemory memory)
    {
        memory.ReturnEarly(_order, _orderLease);
        memory.ReturnEarly(_scratch, _scratchLease);
        memory.ReturnEarly(_alive, _aliveLease);
        memory.ReturnEarly(_seen, _seenLease);
    }
}
