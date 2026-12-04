using System.Runtime.InteropServices;
using StrataRec.Core.Types;
using StrataRec.Core.Values;
using StrataRec.Expressions.Binding;

namespace StrataRec.Expressions.Ir;

internal enum IrOp : byte
{
    Const,
    Column,
    Context,
    Param,

    Neg,
    Not,
    ToFloat,

    /// <summary><c>int(x)</c> of a float64. With <see cref="Mod"/> by a divisor that may be 0, a lifted operation that
    /// can make present values missing: the result's validity is cleared on those rows, never the operands'.</summary>
    ToInt,
    Abs,
    Sqrt,
    Exp,
    Log,
    Log1p,
    Sigmoid,
    Floor,
    Ceil,
    Round,

    Add,
    Sub,
    Mul,
    Div,
    Mod,
    Pow,
    Min,
    Max,

    // Comparison (operands share one kind after promotion).
    Eq,
    Ne,
    Lt,
    Le,
    Gt,
    Ge,

    // Kleene logic and missing-value handling.
    And,
    Or,
    Conditional,
    Coalesce,
    Has,

    Size,
    Contains,
    InSet,
    Overlap,
    StartsWith,
    EndsWith,

    Dot,
    Cosine,
    L2Norm,
    L2Distance,
    GeoDistance,

    ListMin,
    ListMax,
    ListSum,

    IndexOf,
    WeightOf,
    SparseDot,

    PiecewiseLinear,
    Hash01,
    Lookup,
}

/// <summary>
/// After optimization the IR is a DAG: let bindings and common subexpressions are shared node instances. Nodes are
/// immutable.
/// </summary>
internal sealed class IrNode
{
    private static readonly IrNode[] NoArgs = Array.Empty<IrNode>();

    private IrNode(IrOp op, ExprType type, IrNode[] args, ScalarValue value, Symbol symbol, object? data, int start, int length)
    {
        Op = op;
        Type = type;
        Args = args;
        Value = value;
        Symbol = symbol;
        Data = data;
        Start = start;
        Length = length;

        var depth = 0;
        var invariant = op != IrOp.Column;
        foreach (var a in args)
        {
            depth = Math.Max(depth, a.Depth);
            invariant &= a.IsInvariant;
        }

        Depth = args.Length == 0 ? 0 : depth + 1;
        IsInvariant = invariant;
    }

    public IrOp Op { get; }

    public ExprType Type { get; }

    public IrNode[] Args { get; }

    public ScalarValue Value { get; }

    public Symbol Symbol { get; }

    /// <summary>Compile-time payload: <see cref="ConstSet"/> (InSet), <see cref="Knots"/> (PiecewiseLinear),
    /// <see cref="ILookupTable"/> (Lookup), <see cref="Float32Lists"/> (Dot, Cosine, L2Norm, L2Distance computed in float32).</summary>
    public object? Data { get; }

    public int Start { get; }

    public int Length { get; }

    public int Depth { get; }

    /// <summary>True when the subtree reads no <c>col.*</c> symbol: evaluated once per request.</summary>
    public bool IsInvariant { get; }

    /// <summary>Name of the <c>let</c> binding this node came from, used by <c>Describe()</c>.</summary>
    public string? NameHint { get; private set; }

    public bool IsConst => Op == IrOp.Const;

    /// <summary>True when the value can be NaN or ±∞, or a float list holding one, which has no value. A column read
    /// cannot: the executor replaces them when it commits a column, and the fetcher when it fills a feature.</summary>
    public bool MayBeNonFinite => Type.Kind is TypeKind.Float or TypeKind.ListFloat && Op != IrOp.Column;

    /// <summary>True when <c>has()</c> of this value can be false.</summary>
    public bool MayLackValue => Type.Nullable || MayBeNonFinite;

    public static IrNode Const(ScalarValue value, ExprType type, int start = 0, int length = 0, object? data = null) =>
        new(IrOp.Const, type.WithNullable(false), NoArgs, value, default, data, start, length);

    public static IrNode Read(Symbol symbol, ExprType type, int start, int length)
    {
        var op = symbol.Kind switch
        {
            SymbolKind.Column => IrOp.Column,
            SymbolKind.Context => IrOp.Context,
            _ => IrOp.Param,
        };
        return new IrNode(op, type, NoArgs, default, symbol, null, start, length);
    }

    public static IrNode Make(IrOp op, ExprType type, IrNode[] args, int start, int length, object? data = null) =>
        new(op, type, args, default, default, data, start, length);

    public IrNode WithArgs(IrNode[] args, ExprType type)
    {
        var node = new IrNode(Op, type, args, Value, Symbol, Data, Start, Length) { NameHint = NameHint };
        return node;
    }

    public IrNode WithNameHint(string name)
    {
        NameHint ??= name;
        return this;
    }

    /// <summary>Structural identity given canonical (already deduplicated) arguments; used for CSE.</summary>
    public bool StructurallyEquals(IrNode other)
    {
        if (Op != other.Op || Type != other.Type || Args.Length != other.Args.Length || !ReferenceEquals(Data, other.Data))
        {
            return false;
        }

        for (var i = 0; i < Args.Length; i++)
        {
            if (!ReferenceEquals(Args[i], other.Args[i]))
            {
                return false;
            }
        }

        return Op switch
        {
            IrOp.Const => ConstEquals(Value, other.Value),
            IrOp.Column or IrOp.Context or IrOp.Param => Symbol == other.Symbol,
            _ => true,
        };
    }

    public int StructuralHash()
    {
        var h = new HashCode();
        h.Add(Op);
        h.Add(Type);
        foreach (var a in Args)
        {
            h.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(a));
        }

        switch (Op)
        {
            case IrOp.Const:
                h.Add(Value.Kind);
                if (Value.Kind is StorageKind.Int64 or StorageKind.Bool)
                {
                    h.Add(Value.GetHashCode());
                }
                else if (Value.Kind == StorageKind.Float64)
                {
                    h.Add(BitConverter.DoubleToInt64Bits(Value.AsFloat64()));
                }

                break;
            case IrOp.Column or IrOp.Context or IrOp.Param:
                h.Add(Symbol.Id);
                h.Add(Symbol.FixedSlot);
                break;
        }

        return h.ToHashCode();
    }

    private static bool ConstEquals(in ScalarValue a, in ScalarValue b)
    {
        if (a.Kind != b.Kind)
        {
            return false;
        }

        // Bitwise for floats so that 0.0 and -0.0 (and NaN payloads) stay distinct, in lists too.
        if (a.Kind == StorageKind.Float64)
        {
            return BitConverter.DoubleToInt64Bits(a.AsFloat64()) == BitConverter.DoubleToInt64Bits(b.AsFloat64());
        }

        if (a.ListElement == StorageKind.Float64 || b.ListElement == StorageKind.Float64)
        {
            return a.ListElement == b.ListElement && a.IsFloat32List == b.IsFloat32List
                && MemoryMarshal.Cast<double, long>(a.AsFloat64List()).SequenceEqual(MemoryMarshal.Cast<double, long>(b.AsFloat64List()));
        }

        return a.Equals(b);
    }

    public override string ToString() => IrPrinter.Print(this);
}

/// <summary>
/// The payload of a <see cref="IrOp.Dot"/>, <see cref="IrOp.Cosine"/> or <see cref="IrOp.L2Norm"/> whose operands are
/// all declared <c>list&lt;float32&gt;</c>: it is computed in float32 (<see cref="Runtime.VectorOps"/>); without it, in
/// float64.
/// </summary>
internal sealed class Float32Lists
{
    public static readonly Float32Lists Instance = new();

    private Float32Lists()
    {
    }
}

/// <summary>Constant membership set of an <c>x in [literal list]</c> test, prepared at compile time.</summary>
internal sealed class ConstSet
{
    /// <summary>Distinct strings scanned rather than hashed: hashing reads the whole value, a scan mostly stops at its length.</summary>
    internal const int ScanStrings = 8;

    private readonly long[] _ints;
    private readonly double[] _floats;
    private readonly HashSet<string>? _strings;

    private ConstSet(TypeKind elementKind, long[] ints, double[] floats, string[] strings)
    {
        ElementKind = elementKind;
        _ints = ints;
        _floats = floats;
        Strings = strings;
        if (elementKind == TypeKind.String && strings.Length > ScanStrings)
        {
            _strings = new HashSet<string>(strings, StringComparer.Ordinal);
        }
    }

    public TypeKind ElementKind { get; }

    public string[] Strings { get; }

    public string Display { get; private init; } = string.Empty;

    public static ConstSet OfInts(ReadOnlySpan<long> values)
    {
        var sorted = values.ToArray();
        Array.Sort(sorted);
        return new ConstSet(TypeKind.Int, sorted, Array.Empty<double>(), Array.Empty<string>()) { Display = IrPrinter.FormatList(values) };
    }

    public static ConstSet OfFloats(ReadOnlySpan<double> values)
    {
        var sorted = values.ToArray();
        Array.Sort(sorted);
        return new ConstSet(TypeKind.Float, Array.Empty<long>(), sorted, Array.Empty<string>()) { Display = IrPrinter.FormatList(values) };
    }

    public static ConstSet OfStrings(ReadOnlySpan<string> values)
    {
        var distinct = new List<string>(values.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in values)
        {
            if (seen.Add(v))
            {
                distinct.Add(v);
            }
        }

        return new ConstSet(TypeKind.String, Array.Empty<long>(), Array.Empty<double>(), distinct.ToArray()) { Display = IrPrinter.FormatList(values) };
    }

    public bool Contains(long value) => Array.BinarySearch(_ints, value) >= 0;

    public bool Contains(double value) => !double.IsNaN(value) && Array.BinarySearch(_floats, value) >= 0;

    public bool Contains(string? value)
    {
        if (value is null)
        {
            return false;
        }

        if (_strings is { } set)
        {
            return set.Contains(value);
        }

        foreach (var s in Strings)
        {
            if (string.Equals(s, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Validated knots of <c>piecewise_linear(x, xs, ys)</c>: strictly ascending finite xs, finite ys.</summary>
internal sealed class Knots(double[] xs, double[] ys)
{
    public double[] Xs { get; } = xs;

    public double[] Ys { get; } = ys;

    public double Evaluate(double x)
    {
        var xs = Xs;
        var ys = Ys;
        if (double.IsNaN(x))
        {
            return double.NaN;
        }

        if (x <= xs[0])
        {
            return ys[0];
        }

        var last = xs.Length - 1;
        if (x >= xs[last])
        {
            return ys[last];
        }

        // Largest i with xs[i] <= x; i in [0, last - 1].
        int lo = 0, hi = last;
        while (hi - lo > 1)
        {
            var mid = (lo + hi) >>> 1;
            if (xs[mid] <= x)
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        var t = (x - xs[lo]) / (xs[lo + 1] - xs[lo]);
        return ys[lo] + (t * (ys[lo + 1] - ys[lo]));
    }
}
