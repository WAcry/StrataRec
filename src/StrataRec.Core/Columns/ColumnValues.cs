using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using StrataRec.Core.Types;
using StrataRec.Core.Values;

namespace StrataRec.Core.Columns;

/// <summary>
/// Row-at-a-time conversion between column buffers and <see cref="ScalarValue"/>. Convenient for cold paths; hot loops
/// should use the typed buffers directly.
/// </summary>
public static class ColumnValues
{
    /// <summary>Reads a row as a promoted scalar; missing rows return <see cref="ScalarValue.Missing"/>.</summary>
    /// <remarks>Lists are copied, their elements promoted as a scalar's are: a <c>list&lt;int32&gt;</c> row is widened
    /// into a <c>long[]</c>, a <c>list&lt;float32&gt;</c> row into a <c>double[]</c> that prints as floats.</remarks>
    public static ScalarValue Get(ColumnBuffer column, int row)
    {
        if (!column.IsValid(row))
        {
            return ScalarValue.Missing;
        }

        return column switch
        {
            ScalarColumn<bool> b => ScalarValue.FromBool(b[row]),
            ScalarColumn<int> i => ScalarValue.FromInt64(i[row]),
            ScalarColumn<long> l => ScalarValue.FromInt64(l[row]),
            ScalarColumn<float> f => ScalarValue.FromFloat32(f[row]),
            ScalarColumn<double> d => ScalarValue.FromFloat64(d[row]),
            StringColumn s => ScalarValue.FromString(s.Get(row)),
            ListColumn list => GetList(list, row),
            _ => throw new NotSupportedException($"Unsupported column {column.GetType().Name}."),
        };
    }

    /// <summary>A list row as a promoted value (see <see cref="Get"/>); the row must be present.</summary>
    public static ScalarValue GetList(ListColumn column, int row) => column switch
    {
        ListColumn<bool> b => ListValue(b.Get(row)),
        ListColumn<int> i => ListValue(i.Get(row)),
        ListColumn<long> l => ListValue(l.Get(row)),
        ListColumn<float> f => ListValue(f.Get(row)),
        ListColumn<double> d => ListValue(d.Get(row)),
        ListColumn<string> s => ListValue(s.Get(row)),
        _ => throw new NotSupportedException($"Unsupported column {column.GetType().Name}."),
    };

    /// <summary>
    /// A list value of elements stored as <typeparamref name="T"/> (<c>bool</c>, <c>int</c>, <c>long</c>, <c>float</c>,
    /// <c>double</c> or <c>string</c>): copied and promoted, as a column row is read (int32 widened, float32 kept
    /// printable as floats).
    /// </summary>
    public static ScalarValue ListValue<T>(ReadOnlySpan<T> elements)
    {
        // typeof(T) tests are constants once the method is compiled for T.
        if (typeof(T) == typeof(bool))
        {
            return ScalarValue.FromBoolList(As<T, bool>(elements).ToArray());
        }

        if (typeof(T) == typeof(int))
        {
            return ScalarValue.FromInt64List(Int32Range.ToInt64Array(As<T, int>(elements)));
        }

        if (typeof(T) == typeof(long))
        {
            return ScalarValue.FromInt64List(As<T, long>(elements).ToArray());
        }

        if (typeof(T) == typeof(float))
        {
            return ScalarValue.FromFloat32List(As<T, float>(elements));
        }

        if (typeof(T) == typeof(double))
        {
            return ScalarValue.FromFloat64List(As<T, double>(elements).ToArray());
        }

        if (typeof(T) == typeof(string))
        {
            return ScalarValue.FromStringList(As<T, string>(elements).ToArray());
        }

        throw new NotSupportedException($"Lists do not store {typeof(T).Name} elements.");
    }

    /// <summary>The storage kind of list elements held as <typeparamref name="T"/>; 0 for a type no list stores.</summary>
    public static StorageKind ElementKind<T>() =>
        typeof(T) == typeof(bool) ? StorageKind.Bool
        : typeof(T) == typeof(int) ? StorageKind.Int32
        : typeof(T) == typeof(long) ? StorageKind.Int64
        : typeof(T) == typeof(float) ? StorageKind.Float32
        : typeof(T) == typeof(double) ? StorageKind.Float64
        : typeof(T) == typeof(string) ? StorageKind.String
        : 0;

    /// <summary>The same span seen as <typeparamref name="TTo"/>, which is <typeparamref name="TFrom"/> (callers test it).</summary>
    private static ReadOnlySpan<TTo> As<TFrom, TTo>(ReadOnlySpan<TFrom> span) =>
        MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<TFrom, TTo>(ref MemoryMarshal.GetReference(span)), span.Length);

    /// <summary>Writes a scalar into a row, narrowing numerics to the column's storage; missing clears validity.</summary>
    /// <remarks>For trusted values only (validated defaults, engine-produced values): an int64 that does not fit an
    /// <c>int32</c> or <c>list&lt;int32&gt;</c> column, or a list of another length than a <c>list&lt;E,N&gt;</c> column's,
    /// throws <see cref="OverflowException"/> rather than being wrapped or stored. Writers of data apply the out-of-range
    /// rule instead (<see cref="TrySet"/>).</remarks>
    public static void Set(ColumnBuffer column, int row, in ScalarValue value)
    {
        if (!TrySet(column, row, value))
        {
            throw new OverflowException($"{value} does not fit the {column.Type} column: it is {Misfit(value, column.Type)}.");
        }
    }

    /// <summary>
    /// Like <see cref="Set"/>, but returns false and leaves the row untouched when the value cannot be stored as the
    /// column's type: an int64 outside the range of an <c>int32</c> column, a <c>list&lt;int32&gt;</c> column's list
    /// with any element outside it, or a list of another length than a <c>list&lt;E,N&gt;</c> column's.
    /// </summary>
    public static bool TrySet(ColumnBuffer column, int row, in ScalarValue value)
    {
        if (value.IsMissing)
        {
            column.SetMissing(row);
            return true;
        }

        switch (column)
        {
            case ScalarColumn<bool> b: b.Set(row, value.AsBool()); break;
            case ScalarColumn<int> i:
                var wide = value.AsInt64();
                if (!Int32Range.Fits(wide))
                {
                    return false;
                }

                i.Set(row, (int)wide);
                break;
            case ScalarColumn<long> l: l.Set(row, value.AsInt64()); break;
            case ScalarColumn<float> f: f.Set(row, (float)value.AsFloat64()); break;
            case ScalarColumn<double> d: d.Set(row, value.AsFloat64()); break;
            case StringColumn s: s.Set(row, value.AsString()); break;
            case ListColumn list: return TrySetList(list, row, value);
            default: throw new NotSupportedException($"Unsupported column {column.GetType().Name}.");
        }

        return true;
    }

    /// <summary>Writes a present list value (promoted elements) into a list row, narrowing to the column's element
    /// storage; false, leaving the row untouched, for an element outside int32 storage or a length other than the
    /// column's fixed one.</summary>
    public static bool TrySetList(ListColumn column, int row, in ScalarValue value)
    {
        if (!FitsLength(value.ListLength, column.Type))
        {
            return false;
        }

        switch (column)
        {
            case ListColumn<bool> b: b.Set(row, value.AsBoolList()); break;
            case ListColumn<int> i:
                var longs = value.AsInt64List();
                if (!Int32Range.AllFit(longs))
                {
                    return false;
                }

                Int32Range.Narrow(longs, i.SetUninitialized(row, longs.Length));
                break;
            case ListColumn<long> l: l.Set(row, value.AsInt64List()); break;
            case ListColumn<float> f:
                var doubles = value.AsFloat64List();
                NarrowFloats(doubles, f.SetUninitialized(row, doubles.Length));
                break;
            case ListColumn<double> d: d.Set(row, value.AsFloat64List()); break;
            case ListColumn<string> s: s.Set(row, value.AsStringList()); break;
            default: throw new NotSupportedException($"Unsupported column {column.GetType().Name}.");
        }

        return true;
    }

    /// <summary>Copies float64 values into float32 storage, as a float32 column's write does (beyond the range is an
    /// infinity, which the non-finite rule then handles).</summary>
    public static void NarrowFloats(ReadOnlySpan<double> source, Span<float> destination)
    {
        destination = destination[..source.Length];
        for (var i = 0; i < source.Length; i++)
        {
            destination[i] = (float)source[i];
        }
    }

    /// <summary>
    /// The values of a numeric column (int32, int64, float32 or float64) at <paramref name="rows"/>, as float64:
    /// <c>values[i]</c> is the value of <c>rows[i]</c>, NaN where the row has none (a NaN or ±∞ a writer left before
    /// commit has none either, as <c>has()</c> says). An int64 beyond 2^53 is rounded to the nearest float64.
    /// </summary>
    /// <param name="values">At least one per row, and not the column's own storage.</param>
    /// <param name="present">Empty, or one flag per row: whether the row has a value.</param>
    /// <returns>How many of the rows have no value.</returns>
    /// <exception cref="InvalidOperationException">The column is not numeric.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A span is shorter than the rows; nothing was read.</exception>
    public static int ReadFloats(ColumnBuffer column, ReadOnlySpan<int> rows, Span<double> values, Span<bool> present = default)
    {
        values = values[..rows.Length];
        present = present.IsEmpty ? present : present[..rows.Length];
        switch (column)
        {
            case ScalarColumn<double> c: Widen(c.Values, rows, values); break;
            case ScalarColumn<float> c: Widen(c.Values, rows, values); break;
            case ScalarColumn<long> c: Widen(c.Values, rows, values); break;
            case ScalarColumn<int> c: Widen(c.Values, rows, values); break;
            default: throw new InvalidOperationException($"A {column.Type} column is not read as numbers: it is not int32, int64, float32 or float64.");
        }

        present.Fill(true);
        var validity = column.Validity;
        if (validity is null && (!column.Type.IsFloatStorage || AllFinite(values)))
        {
            return 0;
        }

        var missing = 0;
        for (var i = 0; i < rows.Length; i++)
        {
            if ((validity is not null && !Bits.Get(validity, rows[i])) || !double.IsFinite(values[i]))
            {
                missing++;
                values[i] = double.NaN;
                if (!present.IsEmpty)
                {
                    present[i] = false;
                }
            }
        }

        return missing;
    }

    private static void Widen<T>(T[] source, ReadOnlySpan<int> rows, Span<double> values)
        where T : unmanaged, INumber<T>
    {
        for (var i = 0; i < rows.Length; i++)
        {
            values[i] = double.CreateTruncating(source[rows[i]]);
        }
    }

    /// <summary>
    /// Writes <c>values[i]</c> to <c>rows[i]</c> of a float32 or float64 column, as the column holds it (a float32
    /// column's rounded; beyond its range is an infinity, which the non-finite rule then handles).
    /// </summary>
    /// <param name="values">At least one per row, and not the column's own storage.</param>
    /// <param name="present">Empty to write every row, or one flag per row: a row whose flag is false is left missing.</param>
    /// <exception cref="InvalidOperationException">The column is not float32 or float64.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A span is shorter than the rows; nothing was written.</exception>
    public static void WriteFloats(ColumnBuffer column, ReadOnlySpan<int> rows, ReadOnlySpan<double> values, ReadOnlySpan<bool> present = default)
    {
        values = values[..rows.Length];
        present = present.IsEmpty ? present : present[..rows.Length];
        switch (column)
        {
            case ScalarColumn<double> c:
                var doubles = c.Values;
                for (var i = 0; i < rows.Length; i++)
                {
                    doubles[rows[i]] = values[i];
                }

                break;
            case ScalarColumn<float> c:
                var floats = c.Values;
                for (var i = 0; i < rows.Length; i++)
                {
                    floats[rows[i]] = (float)values[i];
                }

                break;
            default:
                throw new InvalidOperationException($"A {column.Type} column is not written as floats: it is not float32 or float64.");
        }

        if (present.IsEmpty)
        {
            column.SetValid(rows);
            return;
        }

        for (var i = 0; i < rows.Length; i++)
        {
            column.SetValidity(rows[i], present[i]);
        }
    }

    /// <summary>True when a list of <paramref name="length"/> elements is a value of <paramref name="type"/>: any
    /// length for a list of any length (and for every other type), exactly N for a <c>list&lt;E,N&gt;</c>.</summary>
    public static bool FitsLength(int length, ColumnType type) => type.FixedLength == 0 || length == type.FixedLength;

    /// <summary>
    /// True when a present (promoted) value can be stored as <paramref name="type"/>. False only for an int64 outside
    /// the int32 range bound for <c>int32</c> storage, a finite float64 beyond the float32 range bound for <c>float32</c>
    /// storage (<see cref="Float32Range"/>), a list with such an element bound for a list of them, or a list of another
    /// length than a <c>list&lt;E,N&gt;</c>'s; missing values and every other kind fit.
    /// </summary>
    public static bool FitsStorage(in ScalarValue value, ColumnType type) =>
        (value.Kind != StorageKind.List || FitsLength(value.ListLength, type)) && FitsElements(value, type);

    /// <summary>
    /// Why a present value does not fit <paramref name="type"/> (<see cref="FitsStorage"/> is false), as the end of a
    /// sentence: <c>outside the int32 range [...]</c>, <c>a list of 3 elements, not 64</c>.
    /// </summary>
    public static string Misfit(in ScalarValue value, ColumnType type)
    {
        if (value.Kind == StorageKind.List && !FitsLength(value.ListLength, type))
        {
            var count = value.ListLength;
            return $"a list of {count} element{(count == 1 ? string.Empty : "s")}, not {type.FixedLength}";
        }

        return type.ValueKind == StorageKind.Float32
            ? $"beyond the float32 range {Float32Range.Text}"
            : $"outside the int32 range [{int.MinValue}, {int.MaxValue}]";
    }

    private static bool FitsElements(in ScalarValue value, ColumnType type) => type.ValueKind switch
    {
        StorageKind.Int32 => value.Kind switch
        {
            StorageKind.Int64 => Int32Range.Fits(value.AsInt64()),
            StorageKind.List when value.ListElement == StorageKind.Int64 => Int32Range.AllFit(value.AsInt64List()),
            _ => true,
        },
        StorageKind.Float32 => value.Kind switch
        {
            StorageKind.Float64 => Float32Range.Fits(value.AsFloat64()),
            StorageKind.List when value.ListElement == StorageKind.Float64 => Float32Range.AllFit(value.AsFloat64List()),
            _ => true,
        },
        _ => true,
    };

    /// <summary>
    /// The value as storage of <paramref name="type"/> holds it: float storage holds an integer as a float, float32
    /// storage rounds each float to float32 (one beyond the range becomes an infinity) and the value then prints as the
    /// float it is; every other type holds the promoted value unchanged. For values published without a column, such as
    /// a context-level feature or its default.
    /// </summary>
    /// <remarks>A value already in its stored form is returned as it is, without allocating.</remarks>
    public static ScalarValue AsStored(in ScalarValue value, ColumnType type)
    {
        var element = type.ValueKind;
        if (element is not (StorageKind.Float32 or StorageKind.Float64) || value.IsMissing)
        {
            return value;
        }

        var single = element == StorageKind.Float32;
        switch (value.Kind)
        {
            case StorageKind.Int64:
                // Through the double, as a candidate column's write narrows it (an int64 promoted, then rounded).
                return single ? ScalarValue.FromFloat32((float)(double)value.AsInt64()) : ScalarValue.FromFloat64(value.AsInt64());
            case StorageKind.Float64:
                return single && !value.IsFloat32 ? ScalarValue.FromFloat32((float)value.AsFloat64()) : value;
            case StorageKind.List when value.ListElement == StorageKind.Int64:
                var longs = value.AsInt64List();
                if (single)
                {
                    var narrowed = new float[longs.Length];
                    for (var i = 0; i < longs.Length; i++)
                    {
                        narrowed[i] = (float)(double)longs[i];
                    }

                    return ScalarValue.FromFloat32List(narrowed);
                }

                var widened = new double[longs.Length];
                for (var i = 0; i < longs.Length; i++)
                {
                    widened[i] = longs[i];
                }

                return ScalarValue.FromFloat64List(widened);
            case StorageKind.List when single && value.ListElement == StorageKind.Float64 && !value.IsFloat32List:
                var doubles = value.AsFloat64List();
                var floats = new float[doubles.Length];
                NarrowFloats(doubles, floats);
                return ScalarValue.FromFloat32List(floats);
            default:
                return value;
        }
    }

    /// <summary>
    /// A request-level value (a context feature's, a request column's) as storage of <paramref name="type"/> holds it
    /// (<see cref="AsStored"/>), and whether the type holds it. <see cref="StorageFit.NonFinite"/> is NaN/±∞ in float
    /// storage (a float beyond the float32 range too, which float32 storage rounds to an infinity), or a float list
    /// holding one; <see cref="StorageFit.OutOfRange"/> an integer or list element outside int32 storage, or a list of
    /// another length than a <c>list&lt;E,N&gt;</c>'s. The caller replaces such a value with its default or missing,
    /// and counts it.
    /// </summary>
    public static StorageFit Store(ref ScalarValue value, ColumnType type)
    {
        value = AsStored(value, type);
        if (value.IsMissing)
        {
            return StorageFit.Fits;
        }

        // A list of the wrong length is out of range whatever its elements are, as the column writers count it.
        if ((value.Kind != StorageKind.List || FitsLength(value.ListLength, type)) && IsNonFinite(value))
        {
            return StorageFit.NonFinite;
        }

        return FitsStorage(value, type) ? StorageFit.Fits : StorageFit.OutOfRange;
    }

    /// <summary>True for a value the non-finite rule replaces: a float that is NaN or ±∞, or a float list
    /// holding one.</summary>
    public static bool IsNonFinite(in ScalarValue value) => value.Kind switch
    {
        StorageKind.Float64 => !double.IsFinite(value.AsFloat64()),
        StorageKind.List when value.ListElement == StorageKind.Float64 => !AllFinite(value.AsFloat64List()),
        _ => false,
    };

    /// <summary>True when the column holds floating-point values that must be checked for NaN/±∞: a float
    /// column or a list of floats.</summary>
    public static bool IsFloat(ColumnBuffer column) => column.Type.IsFloatStorage;

    /// <summary>
    /// Replaces non-finite values on the given rows with <paramref name="defaultValue"/> (or marks them missing when
    /// the default is missing). Returns the number of rows changed (metric <c>stratarec.column.nonfinite</c>). A list
    /// row with one non-finite element is replaced as a whole.
    /// </summary>
    public static int SanitizeNonFinite(ColumnBuffer column, ReadOnlySpan<int> rows, in ScalarValue defaultValue)
    {
        var changed = 0;
        switch (column)
        {
            case ScalarColumn<double> d:
                foreach (var r in rows)
                {
                    if (!double.IsFinite(d[r]) && d.IsValid(r))
                    {
                        Replace(column, r, defaultValue);
                        changed++;
                    }
                }

                break;
            case ScalarColumn<float> f:
                foreach (var r in rows)
                {
                    if (!float.IsFinite(f[r]) && f.IsValid(r))
                    {
                        Replace(column, r, defaultValue);
                        changed++;
                    }
                }

                break;
            case ListColumn<double> d:
                foreach (var r in rows)
                {
                    if (!AllFinite(d.Get(r)) && d.IsValid(r))
                    {
                        Replace(column, r, defaultValue);
                        changed++;
                    }
                }

                break;
            case ListColumn<float> f:
                foreach (var r in rows)
                {
                    if (!AllFinite(f.Get(r)) && f.IsValid(r))
                    {
                        Replace(column, r, defaultValue);
                        changed++;
                    }
                }

                break;
        }

        return changed;
    }

    // IsFiniteAll answers false for an empty span; an empty list has no non-finite element.
    public static bool AllFinite(ReadOnlySpan<double> values) => values.IsEmpty || TensorPrimitives.IsFiniteAll(values);

    public static bool AllFinite(ReadOnlySpan<float> values) => values.IsEmpty || TensorPrimitives.IsFiniteAll(values);

    private static void Replace(ColumnBuffer column, int row, in ScalarValue defaultValue)
    {
        if (defaultValue.IsMissing)
        {
            column.SetMissing(row);
        }
        else
        {
            Set(column, row, defaultValue);
        }
    }
}

/// <summary>Whether a declared type holds a value (<see cref="ColumnValues.Store"/>).</summary>
public enum StorageFit : byte
{
    /// <summary>It holds it (a missing value included).</summary>
    Fits,

    /// <summary>NaN or ±∞ where floats are stored, or a float list holding one.</summary>
    NonFinite,

    /// <summary>An integer outside int32 storage, a list element outside it, or a list of another length than the type's.</summary>
    OutOfRange,
}
