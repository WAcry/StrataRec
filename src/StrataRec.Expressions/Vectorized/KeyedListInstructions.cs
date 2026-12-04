using System.Buffers;
using System.Runtime.CompilerServices;
using StrataRec.Expressions.Binding;
using StrataRec.Expressions.Ir;
using StrataRec.Expressions.Runtime;

namespace StrataRec.Expressions.Vectorized;

/// <summary>
/// Int and float list lanes as the int64 and float64 spans the scalar semantics (<see cref="ListOps"/>) take: as they
/// are when stored that wide, else widened into a buffer per slot, rented once per call.
/// </summary>
internal struct WideLists
{
    private long[]? _longs0;
    private long[]? _longs1;
    private double[]? _doubles0;
    private double[]? _doubles1;

    public ReadOnlySpan<long> Longs(IntListLane lane, int slot)
    {
        if (!lane.IsInt32)
        {
            return lane.Int64;
        }

        var target = PooledBuffer.AtLeast(ref slot == 0 ? ref _longs0 : ref _longs1, lane.Length).AsSpan(0, lane.Length);
        for (var i = 0; i < target.Length; i++)
        {
            target[i] = lane.Int32[i];
        }

        return target;
    }

    public ReadOnlySpan<double> Doubles(FloatListLane lane, int slot)
    {
        if (!lane.IsFloat32)
        {
            return lane.Float64;
        }

        var target = PooledBuffer.AtLeast(ref slot == 0 ? ref _doubles0 : ref _doubles1, lane.Length).AsSpan(0, lane.Length);
        for (var i = 0; i < target.Length; i++)
        {
            target[i] = lane.Float32[i];
        }

        return target;
    }

    public readonly void Return()
    {
        Return(_longs0);
        Return(_longs1);
        Return(_doubles0);
        Return(_doubles1);
    }

    private static void Return<T>(T[]? buffer)
    {
        if (buffer is not null)
        {
            ArrayPool<T>.Shared.Return(buffer);
        }
    }
}

/// <summary>
/// A request-level list of keys, sorted once per call so that each row finds a key by binary search: the positions of
/// each key in the list, ascending, as a linear scan meets them.
/// </summary>
internal readonly struct SortedKeys<TKey>
{
    private readonly TKey[] _keys;
    private readonly int[] _positions;
    private readonly int _count;
    private readonly IComparer<TKey> _comparer;

    public SortedKeys(ReadOnlySpan<TKey> keys, IComparer<TKey> comparer)
    {
        _comparer = comparer;
        _count = keys.Length;
        _keys = ArrayPool<TKey>.Shared.Rent(Math.Max(1, _count));
        _positions = ArrayPool<int>.Shared.Rent(Math.Max(1, _count));
        keys.CopyTo(_keys);
        for (var i = 0; i < _count; i++)
        {
            _positions[i] = i;
        }

        Array.Sort(_keys, _positions, 0, _count, comparer);

        // The sort is not stable: a repeated key gets its positions back in list order, the order weights are added in.
        for (var start = 0; start < _count;)
        {
            var end = start + 1;
            while (end < _count && comparer.Compare(_keys[start], _keys[end]) == 0)
            {
                end++;
            }

            if (end - start > 1)
            {
                Array.Sort(_positions, start, end - start);
            }

            start = end;
        }
    }

    public int Count => _count;

    /// <summary>The first position of <paramref name="key"/> in the list; -1 when it is not there.</summary>
    public int FindFirst(TKey key) => Run(key) is >= 0 and var run ? _positions[run] : -1;

    /// <summary>Where the run of <paramref name="key"/> starts among the sorted keys; -1 when it is not there.</summary>
    public int Run(TKey key)
    {
        var lo = LowerBound(key);
        return lo < _count && _comparer.Compare(_keys[lo], key) == 0 ? lo : -1;
    }

    /// <summary>
    /// Each key's <paramref name="weights"/> (aligned with the list) summed in list order, at its run's start: a pooled
    /// array the caller returns.
    /// </summary>
    public double[] SumRuns(ReadOnlySpan<double> weights)
    {
        var sums = ArrayPool<double>.Shared.Rent(Math.Max(1, _count));
        for (var start = 0; start < _count;)
        {
            var sum = 0.0;
            var end = start;
            do
            {
                sum += weights[_positions[end++]];
            }
            while (end < _count && _comparer.Compare(_keys[start], _keys[end]) == 0);

            sums[start] = sum;
            start = end;
        }

        return sums;
    }

    private int LowerBound(TKey key)
    {
        int lo = 0, hi = _count;
        while (lo < hi)
        {
            var mid = (int)((uint)(lo + hi) >> 1);
            if (_comparer.Compare(_keys[mid], key) < 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    public void Return()
    {
        if (_keys is not null)
        {
            ArrayPool<TKey>.Shared.Return(_keys, RuntimeHelpers.IsReferenceOrContainsReferences<TKey>());
            ArrayPool<int>.Shared.Return(_positions);
        }
    }
}

internal sealed class ListAggregateInstr(IrOp op, TypeKind listKind, ExprType type, Opnd list) : Instr(type, list)
{
    public override void Execute(ref Frame f)
    {
        var ints = listKind == TypeKind.ListInt;
        var longs = ints ? OutI(ref f) : default;
        var doubles = ints ? default : OutF(ref f);
        if (!LiftValidity(ref f, Operands))
        {
            return;
        }

        // A sum always has a value; a min or a max has none for an empty list.
        var clears = op != IrOp.ListSum && ValidReg >= 0;
        var lifted = f.Locs[Out].Valid is not null;
        var valid = clears ? OutValid(ref f) : default;
        var wide = default(WideLists);
        try
        {
            var n = f.N;
            for (var i = 0; i < n; i += 64)
            {
                ulong word = 0;
                var count = Math.Min(64, n - i);
                for (var j = 0; j < count; j++)
                {
                    var lane = i + j;
                    bool present;
                    if (ints)
                    {
                        present = ListOps.TryAggregate<long>(op, wide.Longs(Lanes.IntList(ref f, Operands[0], lane), 0), out longs[lane]);
                    }
                    else
                    {
                        present = ListOps.TryAggregate<double>(op, wide.Doubles(Lanes.FloatList(ref f, Operands[0], lane), 0), out doubles[lane]);
                    }

                    word |= present ? 1UL << j : 0;
                }

                if (clears)
                {
                    valid[i >> 6] = lifted ? valid[i >> 6] & word : word;
                }
            }
        }
        finally
        {
            wide.Return();
        }
    }
}

internal sealed class GeoDistanceInstr(ExprType type, Opnd[] operands) : Instr(type, operands)
{
    public override void Execute(ref Frame f)
    {
        var dst = OutF(ref f);
        if (!LiftValidity(ref f, Operands))
        {
            return;
        }

        for (var i = 0; i < dst.Length; i++)
        {
            dst[i] = MathKernels.GeoDistance(
                Lanes.Float(ref f, Operands[0], i), Lanes.Float(ref f, Operands[1], i), Lanes.Float(ref f, Operands[2], i), Lanes.Float(ref f, Operands[3], i));
        }
    }
}

/// <summary>A request-level list is sorted once per call (<see cref="SortedKeys{TKey}"/>); a row's own list is scanned.</summary>
internal sealed class IndexOfInstr(TypeKind listKind, ExprType type, Opnd list, Opnd element) : Instr(type, list, element)
{
    public override void Execute(ref Frame f)
    {
        Opnd l = Operands[0], x = Operands[1];
        var dst = OutI(ref f);
        if (!LiftValidity(ref f, Operands))
        {
            return;
        }

        var ints = listKind == TypeKind.ListInt;
        var indexed = l.IsScalar;
        var intKeys = indexed && ints ? new SortedKeys<long>(f.Scalar(l).AsInt64List(), Comparer<long>.Default) : default;
        var stringKeys = indexed && !ints ? new SortedKeys<string>(f.Scalar(l).AsStringList(), StringComparer.Ordinal) : default;
        try
        {
            var lifted = f.Locs[Out].Valid is not null;
            var valid = OutValid(ref f);
            var n = f.N;
            for (var i = 0; i < n; i += 64)
            {
                ulong word = 0;
                var count = Math.Min(64, n - i);
                for (var j = 0; j < count; j++)
                {
                    var lane = i + j;
                    int index;
                    if (indexed)
                    {
                        index = ints ? intKeys.FindFirst(Lanes.Int(ref f, x, lane)) : stringKeys.FindFirst(Lanes.String(ref f, x, lane));
                    }
                    else
                    {
                        index = ints
                            ? Lanes.IntList(ref f, l, lane).IndexOf(Lanes.Int(ref f, x, lane))
                            : ListOps.IndexOf(Lanes.StringList(ref f, l, lane), Lanes.String(ref f, x, lane));
                    }

                    word |= index >= 0 ? 1UL << j : 0;
                    dst[lane] = index;
                }

                valid[i >> 6] = lifted ? valid[i >> 6] & word : word;
            }
        }
        finally
        {
            intKeys.Return();
            stringKeys.Return();
        }
    }
}

internal sealed class WeightOfInstr(TypeKind keyKind, ExprType type, Opnd keys, Opnd weights, Opnd key) : Instr(type, keys, weights, key)
{
    public override void Execute(ref Frame f)
    {
        Opnd k = Operands[0], w = Operands[1], x = Operands[2];
        var dst = OutF(ref f);
        if (!LiftValidity(ref f, Operands))
        {
            return;
        }

        var ints = keyKind == TypeKind.ListInt;
        var indexed = k.IsScalar;
        var intKeys = indexed && ints ? new SortedKeys<long>(f.Scalar(k).AsInt64List(), Comparer<long>.Default) : default;
        var stringKeys = indexed && !ints ? new SortedKeys<string>(f.Scalar(k).AsStringList(), StringComparer.Ordinal) : default;
        try
        {
            var lifted = f.Locs[Out].Valid is not null;
            var valid = OutValid(ref f);
            var n = f.N;
            for (var i = 0; i < n; i += 64)
            {
                ulong word = 0;
                var count = Math.Min(64, n - i);
                for (var j = 0; j < count; j++)
                {
                    var lane = i + j;
                    int index, length;
                    if (indexed)
                    {
                        index = ints ? intKeys.FindFirst(Lanes.Int(ref f, x, lane)) : stringKeys.FindFirst(Lanes.String(ref f, x, lane));
                        length = ints ? intKeys.Count : stringKeys.Count;
                    }
                    else if (ints)
                    {
                        var list = Lanes.IntList(ref f, k, lane);
                        (index, length) = (list.IndexOf(Lanes.Int(ref f, x, lane)), list.Length);
                    }
                    else
                    {
                        var list = Lanes.StringList(ref f, k, lane);
                        (index, length) = (ListOps.IndexOf(list, Lanes.String(ref f, x, lane)), list.Length);
                    }

                    var values = Lanes.FloatList(ref f, w, lane);
                    var found = index >= 0 && length == values.Length;
                    word |= found ? 1UL << j : 0;
                    dst[lane] = found ? values.At(index) : 0;
                }

                valid[i >> 6] = lifted ? valid[i >> 6] & word : word;
            }
        }
        finally
        {
            intKeys.Return();
            stringKeys.Return();
        }
    }
}

/// <summary>
/// With request-level keys and weights first (a user's profile), the keys are sorted once per call and each row looks
/// its keys up, adding in the order <see cref="ListOps.TrySparseDot"/> defines; otherwise each row is computed by it.
/// </summary>
internal sealed class SparseDotInstr(TypeKind keyKind, ExprType type, Opnd[] operands) : Instr(type, operands)
{
    public override void Execute(ref Frame f)
    {
        var dst = OutF(ref f);
        if (!LiftValidity(ref f, Operands))
        {
            return;
        }

        Opnd keysA = Operands[0], weightsA = Operands[1], keysB = Operands[2];
        var weighted = Operands.Length == 4;
        var ints = keyKind == TypeKind.ListInt;
        var indexed = keysA.IsScalar && weightsA.IsScalar;
        var intKeys = indexed && ints ? new SortedKeys<long>(f.Scalar(keysA).AsInt64List(), Comparer<long>.Default) : default;
        var stringKeys = indexed && !ints ? new SortedKeys<string>(f.Scalar(keysA).AsStringList(), StringComparer.Ordinal) : default;
        var wide = default(WideLists);
        double[]? sums = null;
        try
        {
            var scalarWeights = indexed ? f.Scalar(weightsA).AsFloat64List() : default;
            var aMatches = indexed && (ints ? intKeys.Count : stringKeys.Count) == scalarWeights.Length;
            sums = aMatches ? (ints ? intKeys.SumRuns(scalarWeights) : stringKeys.SumRuns(scalarWeights)) : null;
            var lifted = f.Locs[Out].Valid is not null;
            var valid = OutValid(ref f);
            var n = f.N;
            for (var i = 0; i < n; i += 64)
            {
                ulong word = 0;
                var count = Math.Min(64, n - i);
                for (var j = 0; j < count; j++)
                {
                    var lane = i + j;
                    bool present;
                    var value = 0.0;
                    if (indexed)
                    {
                        var weightsB = weighted ? Lanes.FloatList(ref f, Operands[3], lane) : default;
                        present = aMatches && (ints
                            ? TryIndexed(intKeys, sums!, Lanes.IntList(ref f, keysB, lane), weightsB, weighted, out value)
                            : TryIndexed(stringKeys, sums!, Lanes.StringList(ref f, keysB, lane), weightsB, weighted, out value));
                    }
                    else
                    {
                        var weightsBWide = weighted ? wide.Doubles(Lanes.FloatList(ref f, Operands[3], lane), 1) : default;
                        present = ints
                            ? ListOps.TrySparseDot(
                                wide.Longs(Lanes.IntList(ref f, keysA, lane), 0), wide.Doubles(Lanes.FloatList(ref f, weightsA, lane), 0),
                                wide.Longs(Lanes.IntList(ref f, keysB, lane), 1), weightsBWide, weighted, out value)
                            : ListOps.TrySparseDot(
                                Lanes.StringList(ref f, keysA, lane), wide.Doubles(Lanes.FloatList(ref f, weightsA, lane), 0),
                                Lanes.StringList(ref f, keysB, lane), weightsBWide, weighted, out value);
                    }

                    word |= present ? 1UL << j : 0;
                    dst[lane] = value;
                }

                valid[i >> 6] = lifted ? valid[i >> 6] & word : word;
            }
        }
        finally
        {
            intKeys.Return();
            stringKeys.Return();
            wide.Return();
            if (sums is not null)
            {
                ArrayPool<double>.Shared.Return(sums);
            }
        }
    }

    /// <param name="sums">Each key's weights in A, summed at its run (<see cref="SortedKeys{TKey}.SumRuns"/>).</param>
    private static bool TryIndexed(in SortedKeys<long> keysA, double[] sums, IntListLane keysB, FloatListLane weightsB, bool weighted, out double result)
    {
        result = 0;
        if (weighted && weightsB.Length != keysB.Length)
        {
            return false;
        }

        for (var j = 0; j < keysB.Length; j++)
        {
            Add(keysA.Run(keysB.At(j)), sums, weighted ? weightsB.At(j) : 1, weighted, ref result);
        }

        return true;
    }

    private static bool TryIndexed(in SortedKeys<string> keysA, double[] sums, ReadOnlySpan<string> keysB, FloatListLane weightsB, bool weighted, out double result)
    {
        result = 0;
        if (weighted && weightsB.Length != keysB.Length)
        {
            return false;
        }

        for (var j = 0; j < keysB.Length; j++)
        {
            Add(keysA.Run(keysB[j]), sums, weighted ? weightsB.At(j) : 1, weighted, ref result);
        }

        return true;
    }

    private static void Add(int run, double[] sums, double weightB, bool weighted, ref double result)
    {
        if (run >= 0)
        {
            result += weighted ? weightB * sums[run] : sums[run];
        }
    }
}
