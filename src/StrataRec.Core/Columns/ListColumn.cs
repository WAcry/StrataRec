using StrataRec.Core.Memory;
using StrataRec.Core.Types;

namespace StrataRec.Core.Columns;

/// <summary>
/// A <c>list&lt;E&gt;</c> or <c>list&lt;E,N&gt;</c> column: the rows' extents, whatever the element type. What only needs a
/// row's length (<c>size()</c>, a template's section, a copy's budget) reads it here without knowing the element type.
/// </summary>
/// <remarks>
/// <para>Unlike strict CSR offsets, rows may be written in any order, and zero-initialized rows are valid empty
/// lists.</para>
/// <para>The column does not check lengths; the writers that apply the type's rules do
/// (<see cref="ColumnValues.TrySet"/>).</para>
/// </remarks>
public abstract class ListColumn : ColumnBuffer
{
    private protected int[] _starts;
    private protected int[] _lengths;
    private protected int _startsLease;
    private protected int _lengthsLease;

    private protected ListColumn(ColumnType type, int capacity, RequestMemory memory)
        : base(type, capacity, memory)
    {
        if (!type.IsList)
        {
            throw new ArgumentException($"A list column needs a list type, got {type}.", nameof(type));
        }

        _starts = memory.RentCleared<int>(capacity, out _startsLease);
        _lengths = memory.RentCleared<int>(capacity, out _lengthsLease);
    }

    public int LengthOf(int row) => _lengths[row];

    /// <summary>
    /// Makes the row's list the elements of a row of <paramref name="source"/> at <paramref name="positions"/>, in that
    /// order: a list reordered, filtered or cut. Lists that go together element by element (a row's ids, their scores,
    /// their labels) stay aligned when each takes the same positions, whatever its element type.
    /// </summary>
    /// <param name="source">A list column of the same element storage; it may be this column, and the same row.</param>
    /// <param name="positions">Indexes into the source row's list; one may be taken more than once.</param>
    /// <exception cref="ArgumentException">The source stores another element type.</exception>
    /// <exception cref="IndexOutOfRangeException">A position is outside the source row's list; the row is then left as it was.</exception>
    public abstract void SetTaken(int row, ListColumn source, int sourceRow, ReadOnlySpan<int> positions);

    internal static ListColumn CreateList(ColumnType type, int capacity, RequestMemory memory) => type.Element switch
    {
        StorageKind.Bool => new ListColumn<bool>(type, capacity, memory),
        StorageKind.Int32 => new ListColumn<int>(type, capacity, memory),
        StorageKind.Int64 => new ListColumn<long>(type, capacity, memory),
        StorageKind.Float32 => new ListColumn<float>(type, capacity, memory),
        StorageKind.Float64 => new ListColumn<double>(type, capacity, memory),
        _ => new ListColumn<string>(type, capacity, memory),
    };
}

/// <summary>
/// A list column whose elements are stored as <typeparamref name="T"/>: <c>bool</c>, <c>int</c> (<c>list&lt;int32&gt;</c>),
/// <c>long</c>, <c>float</c> (<c>list&lt;float32&gt;</c>), <c>double</c> or <c>string</c>; created by
/// <see cref="ColumnBuffer.Create"/> from the type.
/// </summary>
public sealed class ListColumn<T> : ListColumn
{
    private T[] _arena;
    private int _arenaLease;
    private int _arenaUsed;

    public ListColumn(ColumnType type, int capacity, RequestMemory memory)
        : base(type, capacity, memory)
    {
        if (!Stores(type.Element))
        {
            throw new ArgumentException($"{type} is not stored as {typeof(T).Name} elements.", nameof(type));
        }

        _arena = memory.Rent<T>(checked((int)ArenaLength(0, capacity)), out _arenaLease);
    }

    public ReadOnlySpan<T> Get(int row) => _arena.AsSpan(_starts[row], _lengths[row]);

    public void Set(int row, ReadOnlySpan<T> value)
    {
        EnsureArena(value.Length);
        value.CopyTo(_arena.AsSpan(_arenaUsed));
        _starts[row] = _arenaUsed;
        _lengths[row] = value.Length;
        _arenaUsed += value.Length;
        SetValid(row);
    }

    /// <summary>
    /// Makes the row's value a fresh extent of <paramref name="length"/> elements, marks the row present and returns
    /// the extent to fill. The caller must write every element: the arena is rented and holds stale data.
    /// </summary>
    /// <remarks>A span read from this column before the call stays valid: a growing arena is copied into a new
    /// array and the old one stays rented until the request ends, so in-place updates may read their source while
    /// filling the result.</remarks>
    public Span<T> SetUninitialized(int row, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        EnsureArena(length);
        var extent = _arena.AsSpan(_arenaUsed, length);
        _starts[row] = _arenaUsed;
        _lengths[row] = length;
        _arenaUsed += length;
        SetValid(row);
        return extent;
    }

    public override void SetTaken(int row, ListColumn source, int sourceRow, ReadOnlySpan<int> positions)
    {
        if (source is not ListColumn<T> from)
        {
            throw new ArgumentException($"A {Type} column takes elements of a column that stores the same, not of a {source?.Type} one.", nameof(source));
        }

        var values = from.Get(sourceRow);
        foreach (var position in positions)
        {
            if ((uint)position >= (uint)values.Length)
            {
                throw new IndexOutOfRangeException($"Position {position} is outside the source row's list of {values.Length} elements.");
            }
        }

        var extent = SetUninitialized(row, positions.Length);
        for (var i = 0; i < positions.Length; i++)
        {
            extent[i] = values[positions[i]];
        }
    }

    public override void CopyFrom(ColumnBuffer source, int sourceRow, int row)
    {
        var s = (ListColumn<T>)source;
        var valid = s.IsValid(sourceRow);
        Set(row, s.Get(sourceRow));
        SetValidity(row, valid);
    }

    /// <summary>
    /// The elements move too, one row's after another's, when that frees something (the room of the dropped rows'
    /// elements, or a longer array than they need) and the array they leave goes back now; otherwise they stay where
    /// they are.
    /// </summary>
    protected override void GatherValues(ReadOnlySpan<int> rows, int newCapacity)
    {
        var used = 0L;
        foreach (var row in rows)
        {
            used += _lengths[row];
        }

        // A copy beside an array that a running call keeps rented would only add to what the request holds.
        var length = (int)Math.Min(_arena.Length, ArenaLength(used, newCapacity - rows.Length));
        var move = (used < _arenaUsed || length < _arena.Length) && Memory.NoCallRunning;
        var arenaLease = _arenaLease;
        var arena = move ? Memory.Rent<T>(length, out arenaLease) : _arena;
        var starts = Memory.RentCleared<int>(newCapacity, out var startsLease);
        var lengths = Memory.RentCleared<int>(newCapacity, out var lengthsLease);
        var next = 0;
        for (var i = 0; i < rows.Length; i++)
        {
            var (start, count) = (_starts[rows[i]], _lengths[rows[i]]);
            if (move)
            {
                _arena.AsSpan(start, count).CopyTo(arena.AsSpan(next));
                start = next;
                next += count;
            }

            starts[i] = start;
            lengths[i] = count;
        }

        Replace(ref _starts, ref _startsLease, starts, startsLease);
        Replace(ref _lengths, ref _lengthsLease, lengths, lengthsLease);
        if (move)
        {
            Replace(ref _arena, ref _arenaLease, arena, arenaLease);
            _arenaUsed = next;
        }
    }

    private protected override void ReturnValues()
    {
        Memory.ReturnEarly(_starts, _startsLease);
        Memory.ReturnEarly(_lengths, _lengthsLease);
        Memory.ReturnEarly(_arena, _arenaLease);
    }

    /// <summary>Room for <paramref name="elements"/> and for the lists of <paramref name="rows"/> rows still to be written.</summary>
    private long ArenaLength(long elements, int rows) => Math.Max(16, elements + ((long)rows * (Type.IsFixedLength ? Type.FixedLength : 4)));

    private static bool Stores(StorageKind element) => element switch
    {
        StorageKind.Bool => typeof(T) == typeof(bool),
        StorageKind.Int32 => typeof(T) == typeof(int),
        StorageKind.Int64 => typeof(T) == typeof(long),
        StorageKind.Float32 => typeof(T) == typeof(float),
        StorageKind.Float64 => typeof(T) == typeof(double),
        StorageKind.String => typeof(T) == typeof(string),
        _ => false,
    };

    private void EnsureArena(int extra)
    {
        if (_arenaUsed + extra <= _arena.Length)
        {
            return;
        }

        var next = Memory.Rent<T>(Math.Max(_arena.Length * 2, _arenaUsed + extra), out _arenaLease);
        _arena.AsSpan(0, _arenaUsed).CopyTo(next);
        _arena = next;
    }
}
