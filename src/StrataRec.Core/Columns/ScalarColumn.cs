using StrataRec.Core.Memory;
using StrataRec.Core.Types;

namespace StrataRec.Core.Columns;

/// <summary>
/// A column of fixed-size native values in one contiguous array. Used for bool, int32, int64,
/// float32 and float64.
/// </summary>
public sealed class ScalarColumn<T> : ColumnBuffer
    where T : unmanaged
{
    private T[] _values;
    private int _lease;

    public ScalarColumn(ColumnType type, int capacity, RequestMemory memory)
        : base(type, capacity, memory)
    {
        _values = memory.Rent<T>(capacity, out _lease);
    }

    /// <summary>The value array; indices are physical rows. Length may exceed <see cref="ColumnBuffer.Capacity"/>.
    /// Replaced when the table is compacted: one read before is not used afterwards.</summary>
    public T[] Values => _values;

    public Span<T> Span => _values.AsSpan(0, Capacity);

    public T this[int row]
    {
        get => _values[row];
        set => _values[row] = value;
    }

    /// <summary>Writes a present value.</summary>
    public void Set(int row, T value)
    {
        _values[row] = value;
        SetValid(row);
    }

    public override void CopyFrom(ColumnBuffer source, int sourceRow, int row)
    {
        var s = (ScalarColumn<T>)source;
        _values[row] = s._values[sourceRow];
        CopyValidityFrom(source, sourceRow, row);
    }

    protected override void GatherValues(ReadOnlySpan<int> rows, int newCapacity)
    {
        var next = Memory.Rent<T>(newCapacity, out var lease);
        for (var i = 0; i < rows.Length; i++)
        {
            next[i] = _values[rows[i]];
        }

        Replace(ref _values, ref _lease, next, lease);
    }

    private protected override void ReturnValues() => Memory.ReturnEarly(_values, _lease);
}
