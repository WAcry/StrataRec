using System.Numerics;
using StrataRec.Core.Memory;

namespace StrataRec.UnitTests.Core;

/// <summary>Knows which arrays are out, and counts the ones that come back when they are not (twice, or never
/// rented): a request's last release swallows what its pool throws.</summary>
/// <param name="powersOfTwo">Whether an array is as long as the shared pool's would be, not as long as asked for.</param>
internal sealed class LedgerPool(bool powersOfTwo = false) : IBufferPool
{
    private readonly HashSet<Array> _out = new(ReferenceEqualityComparer.Instance);
    private int _strays;

    /// <summary>The arrays that are out now.</summary>
    public Array[] Out
    {
        get
        {
            lock (_out)
            {
                return [.. _out];
            }
        }
    }

    public void AssertEveryArrayCameBackOnce()
    {
        Assert.Empty(Out);
        Assert.Equal(0, Volatile.Read(ref _strays));
    }

    public T[] Rent<T>(int minimumLength)
    {
        var array = new T[powersOfTwo ? (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, minimumLength)) : Math.Max(1, minimumLength)];
        lock (_out)
        {
            _out.Add(array);
        }

        return array;
    }

    public void Return<T>(T[] array, bool clearArray)
    {
        lock (_out)
        {
            _strays += _out.Remove(array) ? 0 : 1;
        }

        if (clearArray)
        {
            Array.Clear(array);
        }
    }
}
