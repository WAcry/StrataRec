using StrataRec.Core.Memory;
using StrataRec.Core.Types;

namespace StrataRec.Core.Columns;

/// <summary>
/// Base class of every column buffer in a <see cref="Tables.CandidateTable"/>.
/// </summary>
/// <remarks>
/// <para>Rows are physical row indices in <c>[0, Capacity)</c>. A row's value is meaningful only when the row is
/// valid (<see cref="IsValid"/>) and, for feature slots, filled. Other rows may hold arbitrary data, but every
/// buffer guarantees <em>structural</em> validity for all rows: a string row holds a string or null, list extents
/// are inside the arena. Vectorized code may therefore scan whole physical ranges without bounds failures.</para>
/// <para>A buffer made directly starts with no validity bitmap, meaning every row is valid: scratch buffers are read
/// only on the rows their writer wrote. A slot of a <see cref="Tables.CandidateTable"/> always has a bitmap, and every
/// row in it is missing until something writes it; writers mark what they write, through the <c>Set</c> methods, or
/// after a bulk write through <see cref="SetValid(ReadOnlySpan{int})"/> or <see cref="SetValid(int, int)"/>.</para>
/// <para>All arrays are rented from the owning <see cref="RequestMemory"/> and returned when the request ends; the ones
/// a compaction of the table replaces go back sooner (<see cref="Tables.CandidateTable.Compact"/>).</para>
/// </remarks>
public abstract class ColumnBuffer
{
    private ulong[]? _validity;
    private int _validityLease;

    protected ColumnBuffer(ColumnType type, int capacity, RequestMemory memory)
    {
        Type = type;
        Capacity = capacity;
        Memory = memory;
    }

    public ColumnType Type { get; }

    /// <summary>Number of physical rows the buffers can hold.</summary>
    public int Capacity { get; private set; }

    protected RequestMemory Memory { get; }

    /// <summary>Validity bitmap (bit set = value present). <c>null</c> means every row is valid.</summary>
    public ulong[]? Validity => _validity;

    public bool IsValid(int row) => _validity is not { } words || (words[row >> 6] & (1UL << row)) != 0;

    /// <summary>Marks a row as missing (allocating the validity bitmap on first use).</summary>
    public void SetMissing(int row) => EnsureValidity()[row >> 6] &= ~(1UL << row);

    /// <summary>Marks a row as present. A no-op while the column has no validity bitmap.</summary>
    public void SetValid(int row)
    {
        if (_validity is { } words)
        {
            words[row >> 6] |= 1UL << row;
        }
    }

    /// <summary>
    /// Marks the given rows present, for a writer that wrote their values through <see cref="ScalarColumn{T}.Values"/>
    /// or a span. A no-op while the column has no validity bitmap.
    /// </summary>
    public void SetValid(ReadOnlySpan<int> rows)
    {
        if (_validity is not null)
        {
            Bits.SetEach(_validity, rows);
        }
    }

    /// <summary>
    /// Marks rows <c>[first, first + count)</c> present, for a writer that wrote their values in bulk. A no-op while
    /// the column has no validity bitmap.
    /// </summary>
    public void SetValid(int first, int count)
    {
        if (_validity is not null)
        {
            Bits.SetRange(_validity, first, count);
        }
    }

    public void SetValidity(int row, bool valid)
    {
        if (valid)
        {
            SetValid(row);
        }
        else
        {
            SetMissing(row);
        }
    }

    /// <summary>Returns the validity bitmap, allocating an all-valid one if necessary.</summary>
    public ulong[] EnsureValidity()
    {
        if (_validity is null)
        {
            var words = Bits.WordCount(Capacity);
            _validity = Memory.Rent<ulong>(words, out _validityLease);
            _validity.AsSpan(0, words).Fill(ulong.MaxValue);
        }

        return _validity;
    }

    /// <summary>Only for <see cref="Tables.CandidateTable"/>, which owns when a row has a value.</summary>
    internal void SetAllMissing()
    {
        var words = Bits.WordCount(Capacity);
        _validity ??= Memory.Rent<ulong>(words, out _validityLease);
        _validity.AsSpan(0, words).Clear();
    }

    /// <summary>
    /// Rewrites the column into new buffers of <paramref name="newCapacity"/> rows so that new row <c>i</c> holds old
    /// row <c>rows[i]</c>. The arrays it replaces may go back to the pool at once: an array or a span read from the
    /// column before is not used after.
    /// </summary>
    internal void Gather(ReadOnlySpan<int> rows, int newCapacity)
    {
        if (newCapacity < rows.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(newCapacity), "Capacity must hold every gathered row.");
        }

        if (_validity is { } validity)
        {
            var newValidity = Memory.RentCleared<ulong>(Bits.WordCount(newCapacity), out var lease);
            for (var i = 0; i < rows.Length; i++)
            {
                if (Bits.Get(validity, rows[i]))
                {
                    Bits.Set(newValidity, i);
                }
            }

            Replace(ref _validity!, ref _validityLease, newValidity, lease);
        }

        GatherValues(rows, newCapacity);
        Capacity = newCapacity;
    }

    /// <summary>
    /// Gives the column's arrays back before the request ends, as <see cref="RequestMemory.ReturnEarly{T}"/> does: for a
    /// column nothing reads or writes any more. The column is not used afterwards.
    /// </summary>
    internal void ReturnEarly()
    {
        if (_validity is { } validity)
        {
            Memory.ReturnEarly(validity, _validityLease);
        }

        ReturnValues();
    }

    /// <summary>Copies the value (and validity) of <paramref name="sourceRow"/> in <paramref name="source"/> into <paramref name="row"/>.</summary>
    public abstract void CopyFrom(ColumnBuffer source, int sourceRow, int row);

    /// <summary>Moves values into new buffers of <paramref name="newCapacity"/> rows; <see cref="Capacity"/> is updated afterwards.</summary>
    protected abstract void GatherValues(ReadOnlySpan<int> rows, int newCapacity);

    /// <summary>Gives back the arrays of the values (<see cref="ReturnEarly"/>); one that gives none back keeps them
    /// until the request ends.</summary>
    private protected virtual void ReturnValues()
    {
    }

    public static ColumnBuffer Create(ColumnType type, int capacity, RequestMemory memory) => type.Kind switch
    {
        StorageKind.Bool => new ScalarColumn<bool>(type, capacity, memory),
        StorageKind.Int32 => new ScalarColumn<int>(type, capacity, memory),
        StorageKind.Int64 => new ScalarColumn<long>(type, capacity, memory),
        StorageKind.Float32 => new ScalarColumn<float>(type, capacity, memory),
        StorageKind.Float64 => new ScalarColumn<double>(type, capacity, memory),
        StorageKind.String => new StringColumn(type, capacity, memory),
        StorageKind.List => ListColumn.CreateList(type, capacity, memory),
        _ => throw new ArgumentException($"Unsupported column type {type}.", nameof(type)),
    };

    protected void CopyValidityFrom(ColumnBuffer source, int sourceRow, int row) => SetValidity(row, source.IsValid(sourceRow));

    /// <summary>Puts <paramref name="next"/> in the place of an array <see cref="Gather"/> has copied out of, and gives the old one back.</summary>
    private protected void Replace<T>(ref T[] array, ref int lease, T[] next, int nextLease)
    {
        var (old, oldLease) = (array, lease);
        (array, lease) = (next, nextLease);
        Memory.ReturnEarly(old, oldLease);
    }
}
