using StrataRec.Core.Columns;
using StrataRec.Core.Memory;
using StrataRec.Core.Tables;
using StrataRec.Features.Runtime;

namespace StrataRec.Pipeline.Execution;

/// <summary>
/// The rows a node with <c>where</c> works on, decided once at its place from the ranking it entered with; its fallback
/// works on the same rows. An attempt restricts the ranking of the table it runs on to them (<see cref="Restrict"/>),
/// and its commit gives the other rows back with the values they had (<see cref="Widen"/>, <see cref="Carry"/>).
/// </summary>
internal sealed class WhereScope
{
    private readonly RequestMemory? _memory;
    private readonly int[] _entered;
    private readonly bool[] _inside;
    private readonly int[] _rows;
    private readonly ulong[] _bits;

    private WhereScope(string source, string failure, FeatureFillResult fill)
    {
        Source = source;
        Failure = failure;
        Fill = fill;
        _entered = _rows = [];
        _inside = [];
        _bits = [];
    }

    private WhereScope(string source, RequestMemory memory, ReadOnlySpan<int> entered, ScalarColumn<bool> holds, int capacity, FeatureFillResult fill)
    {
        Source = source;
        _memory = memory;
        Fill = fill;
        Count = entered.Length;
        _entered = memory.RentScratch<int>(Math.Max(1, Count));
        _inside = memory.RentScratch<bool>(Math.Max(1, Count));
        _rows = memory.RentScratch<int>(Math.Max(1, Count));
        var words = Bits.WordCount(Math.Max(1, capacity));
        _bits = memory.RentScratch<ulong>(words);
        _bits.AsSpan(0, words).Clear();
        entered.CopyTo(_entered);
        for (var i = 0; i < Count; i++)
        {
            var row = entered[i];
            if (_inside[i] = holds[row])
            {
                _rows[Inside++] = row;
                Bits.Set(_bits, row);
            }
        }
    }

    /// <summary>A scope that holds for the rows of <paramref name="entered"/> where <paramref name="holds"/> is true.</summary>
    public static WhereScope Of(
        string source, RequestMemory memory, ReadOnlySpan<int> entered, ScalarColumn<bool> holds, int capacity, FeatureFillResult fill) =>
        new(source, memory, entered, holds, capacity, fill);

    /// <summary>The predicate could not be evaluated: neither the node nor its fallback runs.</summary>
    public static WhereScope Undecided(string source, string failure, FeatureFillResult fill) => new(source, failure, fill);

    /// <summary>The predicate, as written.</summary>
    public string Source { get; }

    /// <summary>Why the rows could not be decided; null when they were.</summary>
    public string? Failure { get; }

    /// <summary>The fill of what the predicate reads.</summary>
    public FeatureFillResult Fill { get; }

    /// <summary>The rows live when the scope was decided.</summary>
    public int Count { get; }

    /// <summary>How many of them the predicate holds for.</summary>
    public int Inside { get; }

    /// <summary>The rows the predicate holds for, in rank order.</summary>
    public ReadOnlySpan<int> Rows => _rows.AsSpan(0, Inside);

    public bool Contains(int row) => Failure is null && (uint)row < (uint)(_bits.Length * 64) && Bits.Get(_bits, row);

    /// <summary>Leaves live only the rows the predicate holds for, in their order.</summary>
    public void Restrict(CandidateTable table)
    {
        if (table.Rows.Count != Count)
        {
            throw new InvalidOperationException($"The scope was decided on {Count} live rows; the table has {table.Rows.Count}.");
        }

        table.Rows.Retain(_inside.AsSpan(0, Count));
    }

    /// <summary>Gives the rows the predicate does not hold for back, at their places, after the attempt worked on the others.</summary>
    public void Widen(CandidateTable table) => table.Rows.Widen(_entered.AsSpan(0, Count), _inside.AsSpan(0, Count));

    /// <summary>
    /// Gives every row the predicate does not hold for the value it has in <paramref name="previous"/> (the version bound
    /// when the attempt started), or missing without one: whatever the attempt wrote to such a row.
    /// </summary>
    public void Carry(ColumnBuffer? previous, ColumnBuffer written)
    {
        if (ReferenceEquals(previous, written))
        {
            return;
        }

        for (var i = 0; i < Count; i++)
        {
            if (_inside[i])
            {
                continue;
            }

            var row = _entered[i];
            if (previous is null || row >= previous.Capacity || !previous.IsValid(row))
            {
                written.SetMissing(row);
            }
            else
            {
                written.CopyFrom(previous, row, row);
            }
        }
    }

    /// <summary>Gives the arrays back; the scope is not used afterwards.</summary>
    public void Return()
    {
        if (_memory is not { } memory)
        {
            return;
        }

        memory.ReturnScratch(_entered);
        memory.ReturnScratch(_inside);
        memory.ReturnScratch(_rows);
        memory.ReturnScratch(_bits);
    }
}
