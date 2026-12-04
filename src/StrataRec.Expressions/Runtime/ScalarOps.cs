using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using StrataRec.Core.Columns;
using StrataRec.Core.Hashing;
using StrataRec.Core.Tables;
using StrataRec.Core.Types;
using StrataRec.Core.Values;
using StrataRec.Expressions.Binding;
using StrataRec.Expressions.Ir;

namespace StrataRec.Expressions.Runtime;

/// <remarks>This is the single definition used by constant folding, the once-per-request scalar program and the
/// reference interpreter. The vectorized kernels must agree with it (checked by differential tests).</remarks>
internal static class ScalarOps
{
    /// <summary>What <c>has(x)</c> answers: present, and not a value a column replaces
    /// (<see cref="ColumnValues.IsNonFinite"/>).</summary>
    public static bool HasValue(in ScalarValue value) => !value.IsMissing && !ColumnValues.IsNonFinite(value);

    /// <summary>True when any missing argument makes the result missing (C#-style lifting).</summary>
    public static bool IsLifted(IrOp op) => op is not (IrOp.And or IrOp.Or or IrOp.Conditional or IrOp.Coalesce or IrOp.Has or IrOp.Lookup);

    public static ScalarValue Apply(IrNode node, ReadOnlySpan<ScalarValue> args, ExpressionCounters? counters)
    {
        switch (node.Op)
        {
            case IrOp.Const:
                return node.Value;
            case IrOp.And:
                return And(args[0], args[1]);
            case IrOp.Or:
                return Or(args[0], args[1]);
            case IrOp.Conditional:
                return args[0].IsMissing ? ScalarValue.Missing : args[0].AsBool() ? args[1] : args[2];
            case IrOp.Coalesce:
                return HasValue(args[0]) ? args[0] : args[1];
            case IrOp.Has:
                return ScalarValue.FromBool(HasValue(args[0]));
            case IrOp.Lookup:
                return Lookup((ILookupTable)node.Data!, node.Type, args[0], args[1]);
        }

        foreach (var a in args)
        {
            if (a.IsMissing)
            {
                return ScalarValue.Missing;
            }
        }

        var isInt = node.Type.Kind == TypeKind.Int;
        switch (node.Op)
        {
            case IrOp.Neg:
                return isInt ? ScalarValue.FromInt64(unchecked(-args[0].AsInt64())) : ScalarValue.FromFloat64(-args[0].AsFloat64());
            case IrOp.Not:
                return ScalarValue.FromBool(!args[0].AsBool());
            case IrOp.ToFloat:
                return ScalarValue.FromFloat64(args[0].AsFloat64());
            case IrOp.ToInt:
                return TryTruncate(args[0].AsFloat64(), out var truncated) ? ScalarValue.FromInt64(truncated) : ScalarValue.Missing;
            case IrOp.Abs:
                return isInt ? ScalarValue.FromInt64(AbsInt(args[0].AsInt64())) : ScalarValue.FromFloat64(Math.Abs(args[0].AsFloat64()));
            case IrOp.Sqrt:
                return ScalarValue.FromFloat64(Math.Sqrt(args[0].AsFloat64()));
            case IrOp.Exp:
                return ScalarValue.FromFloat64(MathKernels.Exp(args[0].AsFloat64()));
            case IrOp.Log:
                return ScalarValue.FromFloat64(MathKernels.Log(args[0].AsFloat64()));
            case IrOp.Log1p:
                return ScalarValue.FromFloat64(MathKernels.Log1p(args[0].AsFloat64()));
            case IrOp.Sigmoid:
                return ScalarValue.FromFloat64(MathKernels.Sigmoid(args[0].AsFloat64()));
            case IrOp.Floor:
                return ScalarValue.FromFloat64(Math.Floor(args[0].AsFloat64()));
            case IrOp.Ceil:
                return ScalarValue.FromFloat64(Math.Ceiling(args[0].AsFloat64()));
            case IrOp.Round:
                return ScalarValue.FromFloat64(Math.Round(args[0].AsFloat64(), MidpointRounding.AwayFromZero));
            case IrOp.GeoDistance:
                return ScalarValue.FromFloat64(MathKernels.GeoDistance(args[0].AsFloat64(), args[1].AsFloat64(), args[2].AsFloat64(), args[3].AsFloat64()));
            case IrOp.Add:
                return isInt ? ScalarValue.FromInt64(unchecked(args[0].AsInt64() + args[1].AsInt64())) : ScalarValue.FromFloat64(args[0].AsFloat64() + args[1].AsFloat64());
            case IrOp.Sub:
                return isInt ? ScalarValue.FromInt64(unchecked(args[0].AsInt64() - args[1].AsInt64())) : ScalarValue.FromFloat64(args[0].AsFloat64() - args[1].AsFloat64());
            case IrOp.Mul:
                return isInt ? ScalarValue.FromInt64(unchecked(args[0].AsInt64() * args[1].AsInt64())) : ScalarValue.FromFloat64(args[0].AsFloat64() * args[1].AsFloat64());
            case IrOp.Div:
                return ScalarValue.FromFloat64(args[0].AsFloat64() / args[1].AsFloat64());
            case IrOp.Mod:
                return args[1].AsInt64() == 0 ? ScalarValue.Missing : ScalarValue.FromInt64(Mod(args[0].AsInt64(), args[1].AsInt64()));
            case IrOp.Pow:
                return ScalarValue.FromFloat64(MathKernels.Pow(args[0].AsFloat64(), args[1].AsFloat64()));
            case IrOp.Min:
                return isInt ? ScalarValue.FromInt64(Math.Min(args[0].AsInt64(), args[1].AsInt64())) : ScalarValue.FromFloat64(Math.Min(args[0].AsFloat64(), args[1].AsFloat64()));
            case IrOp.Max:
                return isInt ? ScalarValue.FromInt64(Math.Max(args[0].AsInt64(), args[1].AsInt64())) : ScalarValue.FromFloat64(Math.Max(args[0].AsFloat64(), args[1].AsFloat64()));
            case IrOp.Eq or IrOp.Ne or IrOp.Lt or IrOp.Le or IrOp.Gt or IrOp.Ge:
                return ScalarValue.FromBool(Compare(node.Op, node.Args[0].Type.Kind, args[0], args[1]));
            case IrOp.Size:
                return ScalarValue.FromInt64(node.Args[0].Type.IsList ? args[0].ListLength : TextOps.CodePointCount(args[0].AsString()));
            case IrOp.Contains:
                return ScalarValue.FromBool(node.Args[0].Type.Kind switch
                {
                    TypeKind.ListBool => args[0].AsBoolList().Contains(args[1].AsBool()),
                    TypeKind.ListInt => args[0].AsInt64List().Contains(args[1].AsInt64()),
                    TypeKind.ListFloat => ListOps.Contains(args[0].AsFloat64List(), args[1].AsFloat64()),
                    TypeKind.ListString => ListOps.Contains(args[0].AsStringList(), args[1].AsString()),
                    _ => args[0].AsString().Contains(args[1].AsString(), StringComparison.Ordinal),
                });
            case IrOp.InSet:
            {
                var set = (ConstSet)node.Data!;
                return ScalarValue.FromBool(set.ElementKind switch
                {
                    TypeKind.Int => set.Contains(args[0].AsInt64()),
                    TypeKind.Float => set.Contains(args[0].AsFloat64()),
                    _ => set.Contains(args[0].AsString()),
                });
            }

            case IrOp.Overlap:
                return ScalarValue.FromInt64(node.Args[0].Type.Kind switch
                {
                    TypeKind.ListBool => ListOps.Overlap(args[0].AsBoolList(), args[1].AsBoolList()),
                    TypeKind.ListInt => ListOps.Overlap(args[0].AsInt64List(), args[1].AsInt64List()),
                    TypeKind.ListFloat => ListOps.Overlap(args[0].AsFloat64List(), args[1].AsFloat64List()),
                    _ => ListOps.Overlap(args[0].AsStringList(), args[1].AsStringList()),
                });
            case IrOp.StartsWith:
                return ScalarValue.FromBool(args[0].AsString().StartsWith(args[1].AsString(), StringComparison.Ordinal));
            case IrOp.EndsWith:
                return ScalarValue.FromBool(args[0].AsString().EndsWith(args[1].AsString(), StringComparison.Ordinal));
            case IrOp.Dot or IrOp.Cosine or IrOp.L2Norm or IrOp.L2Distance:
                return ListFunction(node, args);
            case IrOp.ListMin or IrOp.ListMax or IrOp.ListSum:
                return node.Type.Kind == TypeKind.Int
                    ? ListOps.TryAggregate<long>(node.Op, args[0].AsInt64List(), out var whole) ? ScalarValue.FromInt64(whole) : ScalarValue.Missing
                    : ListOps.TryAggregate<double>(node.Op, args[0].AsFloat64List(), out var real) ? ScalarValue.FromFloat64(real) : ScalarValue.Missing;
            case IrOp.IndexOf:
            {
                var index = node.Args[0].Type.Kind == TypeKind.ListInt
                    ? ListOps.IndexOf(args[0].AsInt64List(), args[1].AsInt64())
                    : ListOps.IndexOf(args[0].AsStringList(), args[1].AsString());
                return index >= 0 ? ScalarValue.FromInt64(index) : ScalarValue.Missing;
            }

            case IrOp.WeightOf:
            {
                var weights = args[1].AsFloat64List();
                var index = node.Args[0].Type.Kind == TypeKind.ListInt
                    ? ListOps.IndexOf(args[0].AsInt64List(), args[2].AsInt64())
                    : ListOps.IndexOf(args[0].AsStringList(), args[2].AsString());
                return index >= 0 && args[0].ListLength == weights.Length ? ScalarValue.FromFloat64(weights[index]) : ScalarValue.Missing;
            }

            case IrOp.SparseDot:
            {
                var weighted = args.Length == 4;
                var weightsB = weighted ? args[3].AsFloat64List() : default;
                var dot = node.Args[0].Type.Kind == TypeKind.ListInt
                    ? ListOps.TrySparseDot(args[0].AsInt64List(), args[1].AsFloat64List(), args[2].AsInt64List(), weightsB, weighted, out var product)
                    : ListOps.TrySparseDot(args[0].AsStringList(), args[1].AsFloat64List(), args[2].AsStringList(), weightsB, weighted, out product);
                return dot ? ScalarValue.FromFloat64(product) : ScalarValue.Missing;
            }

            case IrOp.PiecewiseLinear:
                return ScalarValue.FromFloat64(((Knots)node.Data!).Evaluate(args[0].AsFloat64()));
            case IrOp.Hash01:
                return ScalarValue.FromFloat64(Hash01(node, args));
            default:
                throw new InvalidOperationException($"No scalar semantics for {node.Op}.");
        }
    }

    private const int StackElements = 256;

    /// <summary>
    /// Lists are float64 here; a float32 call's lists were declared float32, so they hold float32 values, narrowed back
    /// exactly to call the function the vectorized backend calls on their storage.
    /// </summary>
    private static ScalarValue ListFunction(IrNode node, ReadOnlySpan<ScalarValue> args)
    {
        var a = args[0].AsFloat64List();
        var b = node.Op == IrOp.L2Norm ? default : args[1].AsFloat64List();
        if (node.Data is not Float32Lists)
        {
            return ListFunction(node.Op, a, b);
        }

        float[]? rentedA = null, rentedB = null;
        var a32 = Narrow(a, a.Length <= StackElements ? stackalloc float[StackElements] : rentedA = ArrayPool<float>.Shared.Rent(a.Length));
        var b32 = Narrow(b, b.Length <= StackElements ? stackalloc float[StackElements] : rentedB = ArrayPool<float>.Shared.Rent(b.Length));
        var result = ListFunction<float>(node.Op, a32, b32);
        if (rentedA is not null)
        {
            ArrayPool<float>.Shared.Return(rentedA);
        }

        if (rentedB is not null)
        {
            ArrayPool<float>.Shared.Return(rentedB);
        }

        return result;
    }

    private static ReadOnlySpan<float> Narrow(ReadOnlySpan<double> source, Span<float> buffer)
    {
        var target = buffer[..source.Length];
        for (var i = 0; i < source.Length; i++)
        {
            target[i] = (float)source[i];
        }

        return target;
    }

    private static ScalarValue ListFunction<T>(IrOp op, ReadOnlySpan<T> a, ReadOnlySpan<T> b)
        where T : unmanaged, IFloatingPointIeee754<T>
    {
        switch (op)
        {
            case IrOp.Dot:
                return VectorOps.TryDot(a, b, out var dot) ? ScalarValue.FromFloat64(dot) : ScalarValue.Missing;
            case IrOp.Cosine:
                return VectorOps.TryCosine(a, b, out var cosine) ? ScalarValue.FromFloat64(cosine) : ScalarValue.Missing;
            case IrOp.L2Distance:
                return VectorOps.TryDistance(a, b, out var distance) ? ScalarValue.FromFloat64(distance) : ScalarValue.Missing;
            default:
                return ScalarValue.FromFloat64(VectorOps.L2Norm(a));
        }
    }

    /// <summary>The int64 that truncating <paramref name="x"/> toward zero gives; false when <paramref name="x"/> is
    /// NaN, ±∞ or truncates outside <c>[-2^63, 2^63)</c> (both bounds are exact doubles, so the test is exact).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryTruncate(double x, out long value)
    {
        if (x >= -9223372036854775808.0 && x < 9223372036854775808.0)
        {
            value = (long)x;
            return true;
        }

        value = 0;
        return false;
    }

    public static ScalarValue And(in ScalarValue a, in ScalarValue b)
    {
        if ((!a.IsMissing && !a.AsBool()) || (!b.IsMissing && !b.AsBool()))
        {
            return ScalarValue.FromBool(false);
        }

        return a.IsMissing || b.IsMissing ? ScalarValue.Missing : ScalarValue.FromBool(true);
    }

    public static ScalarValue Or(in ScalarValue a, in ScalarValue b)
    {
        if ((!a.IsMissing && a.AsBool()) || (!b.IsMissing && b.AsBool()))
        {
            return ScalarValue.FromBool(true);
        }

        return a.IsMissing || b.IsMissing ? ScalarValue.Missing : ScalarValue.FromBool(false);
    }

    public static long AbsInt(long x) => x < 0 ? unchecked(-x) : x;

    /// <summary>Integer remainder of a non-zero divisor, with <c>long.MinValue % -1 = 0</c>; <c>x % 0</c> is missing, decided by the caller.</summary>
    public static long Mod(long a, long b) => b == -1 ? 0 : a % b;

    private static bool Compare(IrOp op, TypeKind kind, in ScalarValue a, in ScalarValue b)
    {
        switch (kind)
        {
            case TypeKind.Int:
            {
                long x = a.AsInt64(), y = b.AsInt64();
                return op switch
                {
                    IrOp.Eq => x == y,
                    IrOp.Ne => x != y,
                    IrOp.Lt => x < y,
                    IrOp.Le => x <= y,
                    IrOp.Gt => x > y,
                    _ => x >= y,
                };
            }

            case TypeKind.Float:
            {
                double x = a.AsFloat64(), y = b.AsFloat64();
                return op switch
                {
                    IrOp.Eq => x == y,
                    IrOp.Ne => x != y,
                    IrOp.Lt => x < y,
                    IrOp.Le => x <= y,
                    IrOp.Gt => x > y,
                    _ => x >= y,
                };
            }

            case TypeKind.Bool:
                return (a.AsBool() == b.AsBool()) == (op == IrOp.Eq);
            default:
                return string.Equals(a.AsString(), b.AsString(), StringComparison.Ordinal) == (op == IrOp.Eq);
        }
    }

    private static ScalarValue Lookup(ILookupTable table, ExprType type, in ScalarValue key, in ScalarValue fallback)
    {
        if (!key.IsMissing && table.TryGet(key, out var value) && !value.IsMissing && value.TryConvert(type.ToColumnType(), out var converted))
        {
            return converted;
        }

        return fallback;
    }

    private static double Hash01(IrNode node, ReadOnlySpan<ScalarValue> args)
    {
        var allInt = true;
        foreach (var a in node.Args)
        {
            allInt &= a.Type.Kind == TypeKind.Int;
        }

        if (allInt && args.Length == 2)
        {
            return StableHash.Hash01(args[0].AsInt64(), args[1].AsInt64());
        }

        if (allInt && args.Length == 3)
        {
            return StableHash.Hash01(args[0].AsInt64(), args[1].AsInt64(), args[2].AsInt64());
        }

        var encoder = new Hash01Encoder(stackalloc byte[128]);
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                switch (node.Args[i].Type.Kind)
                {
                    case TypeKind.Int: encoder.Add(args[i].AsInt64()); break;
                    case TypeKind.Float: encoder.Add(args[i].AsFloat64()); break;
                    case TypeKind.Bool: encoder.Add(args[i].AsBool()); break;
                    default: encoder.Add(args[i].AsString()); break;
                }
            }

            return encoder.Finish();
        }
        finally
        {
            encoder.Dispose();
        }
    }
}

internal static class ListOps
{
    /// <summary>
    /// <c>min</c>, <c>max</c> or <c>sum</c> of a list, folded from the first element on: an int sum wraps, a float
    /// min or max with a NaN element is NaN. An empty list has no min or max (false) and sums to 0.
    /// </summary>
    public static bool TryAggregate<T>(IrOp op, ReadOnlySpan<T> list, out T result)
        where T : unmanaged, INumber<T>
    {
        if (list.IsEmpty)
        {
            result = T.Zero;
            return op == IrOp.ListSum;
        }

        result = op == IrOp.ListSum ? T.Zero : list[0];
        for (var i = op == IrOp.ListSum ? 0 : 1; i < list.Length; i++)
        {
            result = op switch
            {
                IrOp.ListSum => unchecked(result + list[i]),
                IrOp.ListMin => T.Min(result, list[i]),
                _ => T.Max(result, list[i]),
            };
        }

        return true;
    }

    public static int IndexOf(ReadOnlySpan<long> list, long value) => list.IndexOf(value);

    public static int IndexOf(ReadOnlySpan<int> list, long value)
    {
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i] == value)
            {
                return i;
            }
        }

        return -1;
    }

    public static int IndexOf(ReadOnlySpan<string> list, string value)
    {
        for (var i = 0; i < list.Length; i++)
        {
            if (string.Equals(list[i], value, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// The sum, over the keys of <paramref name="keysB"/> in their order that occur in <paramref name="keysA"/>, of the
    /// key's weight in B (1 unless <paramref name="weighted"/>) times the sum of its weights in A, added in A's order.
    /// False when a list of keys and its weights differ in length. The vectorized kernel adds in the same order.
    /// </summary>
    public static bool TrySparseDot<TKey>(
        ReadOnlySpan<TKey> keysA, ReadOnlySpan<double> weightsA, ReadOnlySpan<TKey> keysB, ReadOnlySpan<double> weightsB, bool weighted, out double result)
    {
        result = 0;
        if (keysA.Length != weightsA.Length || (weighted && keysB.Length != weightsB.Length))
        {
            return false;
        }

        for (var j = 0; j < keysB.Length; j++)
        {
            var matched = false;
            var inA = 0.0;
            for (var i = 0; i < keysA.Length; i++)
            {
                if (EqualityComparer<TKey>.Default.Equals(keysA[i], keysB[j])) // a row with no value may hold null strings
                {
                    inA += weightsA[i];
                    matched = true;
                }
            }

            if (matched)
            {
                result += weighted ? weightsB[j] * inA : inA;
            }
        }

        return true;
    }

    /// <summary>float64 membership with <c>==</c>, as the language compares floats (NaN equals nothing).</summary>
    public static bool Contains(ReadOnlySpan<double> list, double value)
    {
        foreach (var v in list)
        {
            if (v == value)
            {
                return true;
            }
        }

        return false;
    }

    public static bool Contains(ReadOnlySpan<float> list, double value)
    {
        foreach (var v in list)
        {
            if (v == value)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Number of elements of <paramref name="a"/> (with multiplicity) that occur in <paramref name="b"/>.</summary>
    public static long Overlap(ReadOnlySpan<bool> a, ReadOnlySpan<bool> b)
    {
        bool hasTrue = b.Contains(true), hasFalse = b.Contains(false);
        long count = 0;
        foreach (var x in a)
        {
            if (x ? hasTrue : hasFalse)
            {
                count++;
            }
        }

        return count;
    }

    public static long Overlap(ReadOnlySpan<double> a, ReadOnlySpan<double> b)
    {
        long count = 0;
        foreach (var x in a)
        {
            if (Contains(b, x))
            {
                count++;
            }
        }

        return count;
    }

    public static bool Contains(ReadOnlySpan<string> list, string value)
    {
        foreach (var s in list)
        {
            if (string.Equals(s, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static long Overlap(ReadOnlySpan<long> a, ReadOnlySpan<long> b)
    {
        long count = 0;
        foreach (var x in a)
        {
            if (b.Contains(x))
            {
                count++;
            }
        }

        return count;
    }

    public static bool Contains(ReadOnlySpan<int> list, long value) => Int32Range.Fits(value) && list.Contains((int)value);

    public static long Overlap(ReadOnlySpan<int> a, ReadOnlySpan<int> b)
    {
        long count = 0;
        foreach (var x in a)
        {
            if (b.Contains(x))
            {
                count++;
            }
        }

        return count;
    }

    public static long Overlap(ReadOnlySpan<int> a, ReadOnlySpan<long> b)
    {
        long count = 0;
        foreach (var x in a)
        {
            if (b.Contains(x))
            {
                count++;
            }
        }

        return count;
    }

    public static long Overlap(ReadOnlySpan<long> a, ReadOnlySpan<int> b)
    {
        long count = 0;
        foreach (var x in a)
        {
            if (Contains(b, x))
            {
                count++;
            }
        }

        return count;
    }

    public static long Overlap(ReadOnlySpan<string> a, ReadOnlySpan<string> b)
    {
        long count = 0;
        foreach (var x in a)
        {
            if (Contains(b, x))
            {
                count++;
            }
        }

        return count;
    }
}

internal static class TextOps
{
    public static long CodePointCount(string? s)
    {
        if (s is null)
        {
            return 0;
        }

        long count = s.Length;
        for (var i = 0; i + 1 < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && char.IsLowSurrogate(s[i + 1]))
            {
                count--;
                i++;
            }
        }

        return count;
    }
}

internal static class ValueAccess
{
    public static ScalarValue ReadRequestValue(IrNode node, in EvalContext context)
    {
        var symbol = node.Symbol;
        var values = symbol.Kind == SymbolKind.Context ? context.Context : context.Params;
        if (values is null || (uint)symbol.Id >= (uint)values.Length)
        {
            throw new InvalidOperationException(
                $"'{symbol.Name}' has id {symbol.Id}, but the request provides {values?.Length ?? 0} {(symbol.Kind == SymbolKind.Context ? "context values" : "parameters")}.");
        }

        return Normalize(values[symbol.Id], node.Type, symbol.Name);
    }

    public static ScalarValue Normalize(in ScalarValue value, ExprType type, string name)
    {
        if (value.IsMissing)
        {
            return type.Nullable
                ? ScalarValue.Missing
                : throw new InvalidOperationException($"'{name}' is declared {type} (non-nullable) but has no value in this request; the engine must supply it.");
        }

        switch (type.Kind)
        {
            case TypeKind.Int when value.Kind == StorageKind.Int64:
            case TypeKind.Float when value.Kind == StorageKind.Float64:
            case TypeKind.Bool when value.Kind == StorageKind.Bool:
            case TypeKind.String when value.Kind == StorageKind.String:
                return value;
            case TypeKind.ListBool or TypeKind.ListInt or TypeKind.ListFloat or TypeKind.ListString
                when value.ListElement == type.ToColumnType().Element:
                return value;
            case TypeKind.ListBool or TypeKind.ListInt or TypeKind.ListFloat or TypeKind.ListString
                when value.TryConvert(type.ToColumnType(), out var list):
                return list;
            case TypeKind.Float when value.Kind == StorageKind.Int64:
                return ScalarValue.FromFloat64(value.AsInt64());
            case TypeKind.Int when value.Kind == StorageKind.Float64 && value.TryConvert(ColumnType.Int64, out var asInt):
                return asInt;
            default:
                throw new InvalidOperationException($"'{name}' is declared {type} but holds a {value.Kind} value ({value}).");
        }
    }

    public static ColumnBuffer? ResolveColumn(in EvalContext context, in Symbol symbol)
    {
        var table = context.Table;
        var slot = symbol.FixedSlot >= 0 ? symbol.FixedSlot : context.Bindings is null ? OutputBindings.NotProduced : context.Bindings.Resolve(symbol.Id);
        if (slot < 0 || table is null)
        {
            return null;
        }

        if (slot >= table.Schema.SlotCount)
        {
            throw new InvalidOperationException($"'{symbol.Name}' resolves to slot {slot}, but the table has {table.Schema.SlotCount} slots.");
        }

        return table.TryGetSlot(slot);
    }

    public static InvalidOperationException MissingNonNullableColumn(in Symbol symbol) =>
        new($"Column '{symbol.Name}' is declared non-nullable ({symbol.Type}) but has no data in this request " +
            "(unresolved slot or never written). The engine must produce it before evaluating this expression.");

    public static InvalidOperationException ColumnTypeMismatch(in Symbol symbol, ColumnBuffer buffer) =>
        new($"Column '{symbol.Name}' is declared {symbol.Type} but its buffer holds {buffer.Type}.");

    /// <summary>Non-nullable symbols ignore validity, like the vectorized backend, which never reads validity for
    /// statically non-nullable inputs.</summary>
    public static ScalarValue ReadCell(IrNode node, in EvalContext context, int row)
    {
        var symbol = node.Symbol;
        var buffer = ResolveColumn(context, symbol);
        if (buffer is null)
        {
            return node.Type.Nullable ? ScalarValue.Missing : throw MissingNonNullableColumn(symbol);
        }

        if (node.Type.Nullable && !buffer.IsValid(row))
        {
            return ScalarValue.Missing;
        }

        return (node.Type.Kind, buffer) switch
        {
            (TypeKind.Float, ScalarColumn<double> c) => ScalarValue.FromFloat64(c[row]),
            (TypeKind.Float, ScalarColumn<float> c) => ScalarValue.FromFloat64(c[row]),
            (TypeKind.Int, ScalarColumn<long> c) => ScalarValue.FromInt64(c[row]),
            (TypeKind.Int, ScalarColumn<int> c) => ScalarValue.FromInt64(c[row]),
            (TypeKind.Bool, ScalarColumn<bool> c) => ScalarValue.FromBool(MemoryMarshal.AsBytes(c.Values.AsSpan(row, 1))[0] != 0),
            (TypeKind.String, StringColumn c) => ScalarValue.FromString(c.Get(row)),
            (TypeKind.ListBool, ListColumn<bool> c) => ColumnValues.GetList(c, row),
            (TypeKind.ListInt, ListColumn<long> or ListColumn<int>) => ColumnValues.GetList((ListColumn)buffer, row),
            (TypeKind.ListFloat, ListColumn<double> or ListColumn<float>) => ColumnValues.GetList((ListColumn)buffer, row),
            (TypeKind.ListString, ListColumn<string> c) => ColumnValues.GetList(c, row),
            _ => throw ColumnTypeMismatch(symbol, buffer),
        };
    }
}
