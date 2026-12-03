using System.Buffers;

namespace StrataRec.Expressions.Vectorized;

internal static class PooledBuffer
{
    /// <summary>
    /// <paramref name="buffer"/>, replaced by a rented one of at least <paramref name="length"/> when it is shorter. The
    /// new one is rented before the old one is returned: when renting throws, the caller still holds the old one, and
    /// returns it once.
    /// </summary>
    public static T[] AtLeast<T>(ref T[]? buffer, int length)
    {
        if (buffer is null || buffer.Length < length)
        {
            var grown = ArrayPool<T>.Shared.Rent(Math.Max(16, length));
            if (buffer is not null)
            {
                ArrayPool<T>.Shared.Return(buffer);
            }

            buffer = grown;
        }

        return buffer;
    }
}
