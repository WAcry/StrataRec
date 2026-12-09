using System.Buffers;
using StrataRec.Core.Hashing;
using StrataRec.Core.Values;

namespace StrataRec.Logging;

/// <summary>
/// Request- and row-level sampling for funnel logs. Decisions are stable hashes of the group's name, so every tap of a
/// group, and of a group of the same name in another pipeline the request runs, sees the same requests and the same row
/// priorities: sampled candidates keep complete traces across the nodes and across pipeline calls.
/// </summary>
public static class CoordinatedSampling
{
    /// <summary>
    /// Seed of a funnel group: one per group name, the same in every pipeline. Groups of one name whose key is the same
    /// value at the same place of their key lists sample the same requests, and a lower rate a subset of a higher one's.
    /// </summary>
    public static long GroupSeed(string group) => StableHash.SeedFromSalt("funnel/" + group);

    /// <summary>
    /// Request-level decision <c>hash01(seed, keyIndex, key) &lt; rate</c>. <paramref name="keyIndex"/> is the position
    /// of the first non-missing key expression.
    /// </summary>
    public static bool SampleRequest(long groupSeed, int keyIndex, in ScalarValue key, double rate)
    {
        if (rate >= 1.0)
        {
            return true;
        }

        if (rate <= 0.0 || key.IsMissing)
        {
            return false;
        }

        using var hash = new StableHash.Builder();
        hash.Add(groupSeed);
        hash.AddIndex(keyIndex);
        hash.Add(key);
        return StableHash.ToUnit(hash.Finish()) < rate;
    }

    public static long RequestHash(string requestId) => StableHash.SeedFromSalt(requestId);

    /// <summary>Row priority <c>u = hash01(groupSeed, request, entity)</c>, identical across taps of a group.</summary>
    public static double RowPriority(long groupSeed, long requestHash, long entityHash) =>
        StableHash.Hash01(groupSeed, requestHash, entityHash);

    /// <summary>
    /// Applies <c>rate</c> then bottom-k by priority. <paramref name="rows"/> and
    /// <paramref name="priorities"/> are parallel; the kept entries are moved to the front in their original order and
    /// their count is returned. <paramref name="rowProbability"/> is the inclusion probability of every kept row:
    /// <c>min(rate, τ)</c> where τ is the (k+1)-th smallest priority among eligible rows, or <c>rate</c> when at most k
    /// rows were eligible.
    /// </summary>
    public static int Select(Span<int> rows, Span<double> priorities, double rate, int? maxRows, out double rowProbability)
    {
        rowProbability = Math.Min(rate, 1.0);
        var count = 0;
        for (var i = 0; i < rows.Length; i++)
        {
            if (priorities[i] < rate)
            {
                rows[count] = rows[i];
                priorities[count] = priorities[i];
                count++;
            }
        }

        if (maxRows is not { } k || count <= k)
        {
            return count;
        }

        // τ = (k+1)-th smallest priority: keep rows with priority < τ (exactly k rows; ties have probability ~0). The
        // sorted copy is pooled scratch: a tap over the rows a node dropped can see thousands of candidates.
        var sorted = ArrayPool<double>.Shared.Rent(count);
        double tau;
        try
        {
            var copy = sorted.AsSpan(0, count);
            priorities[..count].CopyTo(copy);
            copy.Sort();
            tau = copy[k];
        }
        finally
        {
            ArrayPool<double>.Shared.Return(sorted);
        }

        var kept = 0;
        for (var i = 0; i < count && kept < k; i++)
        {
            if (priorities[i] < tau)
            {
                rows[kept] = rows[i];
                priorities[kept] = priorities[i];
                kept++;
            }
        }

        rowProbability = Math.Min(rowProbability, tau);
        return kept;
    }
}
