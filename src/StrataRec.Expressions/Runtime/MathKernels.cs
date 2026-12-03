using System.Buffers;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace StrataRec.Expressions.Runtime;

/// <remarks>
/// <para>So that a value computed once per request (hoisted, constant-folded) is bit-identical to the same value
/// computed per row, the scalar entry points run the same SIMD kernel on a small broadcast span, and span entry points
/// shorter than <see cref="Width"/> fall back to the scalar entry point.</para>
/// </remarks>
internal static class MathKernels
{
    /// <summary>At least the widest vector (Vector512 of double), so scalar calls take the SIMD path.</summary>
    public const int Width = 8;

    /// <summary>Inputs with |x| at most this take the regular SIMD path of exp/sigmoid (the library's special-case
    /// threshold is about 708).</summary>
    public const double CleanLimit = 700.0;

    public static double Exp(double x)
    {
        Span<double> s = stackalloc double[Width];
        s.Fill(x);
        TensorPrimitives.Exp(s, s);
        return s[0];
    }

    public static double Log(double x)
    {
        Span<double> s = stackalloc double[Width];
        s.Fill(x);
        TensorPrimitives.Log(s, s);
        return s[0];
    }

    public static double Sigmoid(double x)
    {
        Span<double> s = stackalloc double[Width];
        s.Fill(x);
        TensorPrimitives.Sigmoid(s, s);
        return s[0];
    }

    /// <summary>The mean Earth radius (IUGG), in kilometres.</summary>
    private const double EarthRadiusKm = 6371.0088;

    /// <summary>
    /// Great-circle distance in kilometres by the haversine formula, between points given in degrees; NaN when a
    /// latitude is outside [-90, 90] or a longitude outside [-180, 180] (or any is NaN).
    /// </summary>
    public static double GeoDistance(double lat1, double lon1, double lat2, double lon2)
    {
        if (!(Math.Abs(lat1) <= 90 && Math.Abs(lat2) <= 90 && Math.Abs(lon1) <= 180 && Math.Abs(lon2) <= 180))
        {
            return double.NaN;
        }

        const double Radians = Math.PI / 180;
        var sinLat = Math.Sin((lat2 - lat1) * Radians / 2);
        var sinLon = Math.Sin((lon2 - lon1) * Radians / 2);
        var h = (sinLat * sinLat) + (Math.Cos(lat1 * Radians) * Math.Cos(lat2 * Radians) * sinLon * sinLon);
        return 2 * EarthRadiusKm * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    public static double Pow(double x, double y)
    {
        Span<double> s = stackalloc double[Width];
        Span<double> t = stackalloc double[Width];
        s.Fill(x);
        t.Fill(y);
        TensorPrimitives.Pow(s, t, s);
        return s[0];
    }

    public static double Log1p(double x)
    {
        var u = 1.0 + x;
        return Log1pFinish(x, u, Log(u));
    }

    private static double Log1pFinish(double x, double u, double logU)
    {
        if (u == 1.0)
        {
            return x;
        }

        if (double.IsPositiveInfinity(u))
        {
            return u;
        }

        return logU * (x / (u - 1.0));
    }

    /// <summary>Vector exp; <paramref name="destination"/> must not overlap <paramref name="x"/>.</summary>
    public static void Exp(ReadOnlySpan<double> x, Span<double> destination) => LaneIndependent(x, destination, sigmoid: false);

    public static void Log(ReadOnlySpan<double> x, Span<double> destination)
    {
        if (x.Length >= Width)
        {
            TensorPrimitives.Log(x, destination);
            return;
        }

        for (var i = 0; i < x.Length; i++)
        {
            destination[i] = Log(x[i]);
        }
    }

    /// <summary>Vector sigmoid; <paramref name="destination"/> must not overlap <paramref name="x"/>.</summary>
    public static void Sigmoid(ReadOnlySpan<double> x, Span<double> destination) => LaneIndependent(x, destination, sigmoid: true);

    /// <summary>
    /// <see cref="TensorPrimitives.Exp{T}(ReadOnlySpan{T}, Span{T})"/> (and Sigmoid, built on it) switch a whole SIMD
    /// block to a fallback path when any lane is NaN, ±∞ or beyond about ±708, which changes the last bit of the
    /// <em>other</em> lanes in that block. A row's value must not depend on its neighbours (dead rows hold garbage, and
    /// the row domain depends on the live ratio).
    /// </summary>
    private static void LaneIndependent(ReadOnlySpan<double> x, Span<double> destination, bool sigmoid)
    {
        var n = x.Length;
        if (n < Width)
        {
            for (var i = 0; i < n; i++)
            {
                destination[i] = sigmoid ? Sigmoid(x[i]) : Exp(x[i]);
            }

            return;
        }

        if (AllWithin(x, CleanLimit))
        {
            Kernel(x, destination, sigmoid);
            return;
        }

        var sanitized = ArrayPool<double>.Shared.Rent(n);
        try
        {
            var clean = sanitized.AsSpan(0, n);
            for (var i = 0; i < n; i++)
            {
                clean[i] = Math.Abs(x[i]) <= CleanLimit ? x[i] : 0.0;
            }

            Kernel(clean, destination, sigmoid);
            for (var i = 0; i < n; i++)
            {
                if (!(Math.Abs(x[i]) <= CleanLimit))
                {
                    destination[i] = sigmoid ? Sigmoid(x[i]) : Exp(x[i]);
                }
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(sanitized);
        }

        static void Kernel(ReadOnlySpan<double> x, Span<double> destination, bool sigmoid)
        {
            if (sigmoid)
            {
                TensorPrimitives.Sigmoid(x, destination);
            }
            else
            {
                TensorPrimitives.Exp(x, destination);
            }
        }
    }

    private static bool AllWithin(ReadOnlySpan<double> x, double limit)
    {
        var i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var max = Vector256.Create(limit);
            ref var r = ref MemoryMarshal.GetReference(x);
            for (; i + 4 <= x.Length; i += 4)
            {
                if (!Vector256.LessThanOrEqualAll(Vector256.Abs(Vector256.LoadUnsafe(ref r, (nuint)i)), max))
                {
                    return false;
                }
            }
        }

        for (; i < x.Length; i++)
        {
            if (!(Math.Abs(x[i]) <= limit))
            {
                return false;
            }
        }

        return true;
    }

    public static void Pow(ReadOnlySpan<double> x, ReadOnlySpan<double> y, Span<double> destination)
    {
        if (x.Length >= Width)
        {
            TensorPrimitives.Pow(x, y, destination);
            return;
        }

        for (var i = 0; i < x.Length; i++)
        {
            destination[i] = Pow(x[i], y[i]);
        }
    }

    public static void Pow(ReadOnlySpan<double> x, double y, Span<double> destination)
    {
        if (x.Length >= Width)
        {
            TensorPrimitives.Pow(x, y, destination);
            return;
        }

        for (var i = 0; i < x.Length; i++)
        {
            destination[i] = Pow(x[i], y);
        }
    }

    public static void Pow(double x, ReadOnlySpan<double> y, Span<double> destination)
    {
        if (y.Length >= Width)
        {
            TensorPrimitives.Pow(x, y, destination);
            return;
        }

        for (var i = 0; i < y.Length; i++)
        {
            destination[i] = Pow(x, y[i]);
        }
    }

    /// <summary>Vector log1p; <paramref name="destination"/> must not overlap <paramref name="x"/>.</summary>
    public static void Log1p(ReadOnlySpan<double> x, Span<double> destination)
    {
        var n = x.Length;
        if (n < Width)
        {
            for (var i = 0; i < n; i++)
            {
                destination[i] = Log1p(x[i]);
            }

            return;
        }

        var logBuffer = ArrayPool<double>.Shared.Rent(n);
        try
        {
            var u = destination[..n];
            var logU = logBuffer.AsSpan(0, n);
            TensorPrimitives.Add(x, 1.0, u);
            TensorPrimitives.Log(u, logU);
            Log1pFinish(x, u, logU);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(logBuffer);
        }
    }

    /// <summary>
    /// The same IEEE operations (no fused multiply-add) give the same bits as the scalar form.
    /// </summary>
    private static void Log1pFinish(ReadOnlySpan<double> x, Span<double> u, ReadOnlySpan<double> logU)
    {
        var n = x.Length;
        var i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var one = Vector256.Create(1.0);
            var infinity = Vector256.Create(double.PositiveInfinity);
            ref var rx = ref MemoryMarshal.GetReference(x);
            ref var ru = ref MemoryMarshal.GetReference(u[..n]);
            ref var rl = ref MemoryMarshal.GetReference(logU[..n]);
            for (; i + 4 <= n; i += 4)
            {
                var vx = Vector256.LoadUnsafe(ref rx, (nuint)i);
                var vu = Vector256.LoadUnsafe(ref ru, (nuint)i);
                var result = Vector256.LoadUnsafe(ref rl, (nuint)i) * (vx / (vu - one));
                result = Vector256.ConditionalSelect(Vector256.Equals(vu, one), vx, result);
                result = Vector256.ConditionalSelect(Vector256.Equals(vu, infinity), vu, result);
                result.StoreUnsafe(ref ru, (nuint)i);
            }
        }

        for (; i < n; i++)
        {
            u[i] = Log1pFinish(x[i], u[i], logU[i]);
        }
    }
}
