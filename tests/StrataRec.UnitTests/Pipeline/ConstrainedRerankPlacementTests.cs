using StrataRec.Core.Memory;
using StrataRec.Pipeline.Operators.Standard;

namespace StrataRec.UnitTests.Pipeline;

public sealed class ConstrainedRerankPlacementTests
{
    private static readonly (int, int, int, bool)[] OneWindow = [(2, 1, 0, false)];

    [Theory]
    [InlineData(new[] { 0, 0, 1, 1 }, 2, 1, new[] { 0, 2, 1, 3 })]
    [InlineData(new[] { 0, 0, 0, 1 }, 2, 1, new[] { 0, 3, 1 })]
    [InlineData(new[] { 0, -1, 0, 0 }, 3, 1, new[] { 0, 1 })]
    [InlineData(new[] { 0, 0, 0, 0, 1, 1 }, 3, 2, new[] { 0, 1, 4, 2, 3, 5 })]
    [InlineData(new[] { 0, 1, 2, 0, 1, 2 }, 3, 1, new[] { 0, 1, 2, 3, 4, 5 })]
    public void AWindowRule_PlacesTheEarliestRowUnderItsMax_AndDropsWhatCannotBePlaced(int[] groups, int window, int max, int[] expected)
    {
        var rules = new[] { (window, max, 0, false) };

        Assert.Equal(expected, Place([groups], rules, [], groups.Length));
        Assert.Equal(expected, Reference([groups], rules, [], groups.Length));
    }

    [Fact]
    public void RanksAfterTheRuledOnes_KeepTheIncomingOrder()
    {
        Assert.Equal([0, 2, 1, 3, 4, 5], Place([[0, 0, 1, 1, 1, 0]], OneWindow, [], ranks: 2));
    }

    [Fact]
    public void NotBefore_KeepsTheRulesRowsOutOfTheFirstRanks_AndASoftRuleGivesWay()
    {
        int[] ads = [0, 0, -1, -1, 0];

        Assert.Equal([2, 3, 0, 1, 4], Place([ads], [(0, 0, 3, false)], [], 5));
        Assert.Equal([2, 3], Place([ads], [(0, 0, 4, false)], [], 5));       // rank 3 has no row: the ads drop
        Assert.Equal([2, 3, 0, 1, 4], Place([ads], [(0, 0, 4, true)], [], 5)); // soft: the earliest ad takes it
    }

    [Fact]
    public void Pins_TakeTheirRanks_TiesInTheIncomingOrder_AndAPinPastTheEndGoesLast()
    {
        int[] none = [-1, -1, -1, -1, -1];

        Assert.Equal([0, 3, 4, 1, 2], Place([none], [(2, 1, 0, false)], [(4, 2), (3, 2)], 5));
        Assert.Equal([0, 1, 3, 4, 2], Place([none], [(2, 1, 0, false)], [(2, 9)], 5));
    }

    [Fact]
    public void APinAhead_CountsInTheWindowsOfTheRanksBeforeIt()
    {
        // Ads (group 0) at least 3 apart: the ad pinned to rank 4 keeps the others out of ranks 1 to 7, and the last
        // one, which no rank after the first ad can take, drops.
        int[] ads = [0, 0, -1, -1, -1, -1, -1, 0, -1, -1];

        var placed = Place([ads], [(4, 1, 0, false)], [(7, 4)], 10);

        Assert.Equal([2, 3, 4, 7, 5, 6, 8, 0, 9], placed);
    }

    [Fact]
    public void APinPastTheEnd_CountsInTheWindowsWhereItEndsUp()
    {
        int[] ads = [-1, 0, 0];

        var atTheEnd = Place([ads], OneWindow, [(1, 3)], 10);

        Assert.Equal([0, 1], atTheEnd);
        Assert.Equal(atTheEnd, Place([ads], OneWindow, [(1, 99)], 10));
    }

    [Theory]
    [InlineData(20)]
    [InlineData(int.MaxValue)]
    public void AWindowWiderThanTheList_CountsThePinsAhead(int window)
    {
        Assert.Equal([2, 1], Place([[0, 0, -1]], [(window, 1, 0, false)], [(1, 2)], 10));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    public void Places_WhatTheRulesSayRankByRank_ForAnyRowsRulesAndPins(int distinct)
    {
        var random = new Random(distinct);
        for (var trial = 0; trial < 400; trial++)
        {
            var n = random.Next(0, 40);
            var ruleCount = random.Next(1, 4);
            var groups = new int[ruleCount][];
            var rules = new (int Window, int Max, int NotBefore, bool Soft)[ruleCount];
            for (var r = 0; r < ruleCount; r++)
            {
                groups[r] = new int[n];
                for (var i = 0; i < n; i++)
                {
                    // Runs of one group, shuffled stretches, and rows the rule does not limit.
                    groups[r][i] = random.Next(6) == 0 ? -1 : trial % 3 == 0 ? i * distinct / Math.Max(1, n) : random.Next(distinct);
                }

                var window = random.Next(3) == 0 ? 0 : random.Next(2, 6);
                rules[r] = (window, window == 0 ? 0 : random.Next(1, window), window == 0 || random.Next(3) == 0 ? random.Next(2, 6) : 0, random.Next(4) == 0);
            }

            var pins = new List<(int Row, long Rank)>();
            for (var i = 0; i < n; i++)
            {
                if (random.Next(8) == 0)
                {
                    pins.Add((i, random.Next(1, n + 3)));
                }
            }

            var ranks = random.Next(1, n + 2);
            Assert.Equal(Reference(groups, rules, [.. pins], ranks), Place(groups, rules, [.. pins], ranks));
        }
    }

    private static int[] Place(int[][] groups, (int, int, int, bool)[] rules, (int Row, long Rank)[] pins, int ranks)
    {
        var n = groups[0].Length;
        var pool = new StalePool();
        var memory = new RequestMemory(pool);
        try
        {
            var placement = new ConstrainedRerankFactory.Placement(n, rules, memory);
            for (var r = 0; r < rules.Length; r++)
            {
                groups[r].CopyTo(placement.Groups(r));
                placement.Counted(r, groups[r].Length == 0 ? 0 : groups[r].Max() + 1);
            }

            placement.Ready(memory);
            foreach (var (row, rank) in pins.OrderBy(p => p.Row))
            {
                placement.PinAt(row, rank);
            }

            var count = placement.Place(ranks);
            var placed = placement.Placed[..count];
            placement.Return(memory);
            Assert.Equal(0, pool.Outstanding);
            return placed;
        }
        finally
        {
            memory.Release();
        }
    }

    /// <summary>Rents what an earlier request of a longer list may have left in a buffer (a rank, a row, a count), and
    /// counts each back.</summary>
    private sealed class StalePool : IBufferPool
    {
        public int Outstanding { get; private set; }

        public T[] Rent<T>(int minimumLength)
        {
            var array = new T[Math.Max(1, minimumLength)];
            if (array is int[] ints)
            {
                ints.AsSpan().Fill(1_000_000);
            }

            Outstanding++;
            return array;
        }

        public void Return<T>(T[] array, bool clearArray) => Outstanding--;
    }

    /// <summary>The rules as written: rank by rank, every window that holds the rank counted from scratch.</summary>
    private static int[] Reference(int[][] groups, (int Window, int Max, int NotBefore, bool Soft)[] rules, (int Row, long Rank)[] pins, int ranks)
    {
        var n = groups[0].Length;
        var waiting = pins.OrderBy(p => p.Rank).ThenBy(p => p.Row).Select(p => (p.Row, p.Rank)).ToList();
        for (var p = 1; p < waiting.Count; p++)
        {
            waiting[p] = (waiting[p].Row, Math.Max(waiting[p].Rank, waiting[p - 1].Rank + 1));
        }

        for (var p = waiting.Count - 1; p >= 0; p--)
        {
            waiting[p] = (waiting[p].Row, Math.Min(waiting[p].Rank, p == waiting.Count - 1 ? n : waiting[p + 1].Rank - 1));
        }

        var unpinned = Enumerable.Range(0, n).Where(i => pins.All(p => p.Row != i)).ToList();
        var placed = new List<int>();
        while (true)
        {
            var rank = placed.Count + 1;
            if (waiting.Count > 0 && waiting[0].Rank <= rank)
            {
                placed.Add(waiting[0].Row);
                waiting.RemoveAt(0);
                continue;
            }

            if (unpinned.Count == 0)
            {
                if (waiting.Count == 0)
                {
                    return [.. placed];
                }

                placed.Add(waiting[0].Row);
                waiting.RemoveAt(0);
                continue;
            }

            var chosen = unpinned[0];
            if (rank <= ranks)
            {
                int Breaks(int row)
                {
                    var worst = 0;
                    for (var r = 0; r < rules.Length; r++)
                    {
                        var group = groups[r][row];
                        if (group < 0)
                        {
                            continue;
                        }

                        var over = rank < rules[r].NotBefore;
                        for (var start = Math.Max(1, rank - rules[r].Window + 1); rules[r].Window > 0 && start <= rank; start++)
                        {
                            var count = 0;
                            for (var at = start; at < start + rules[r].Window; at++)
                            {
                                var occupant = at < rank ? placed[at - 1] : at == rank ? row : waiting.Where(p => p.Rank == at).Select(p => p.Row).DefaultIfEmpty(-1).First();
                                count += occupant >= 0 && groups[r][occupant] == group ? 1 : 0;
                            }

                            over |= count > rules[r].Max;
                        }

                        if (over)
                        {
                            if (!rules[r].Soft)
                            {
                                return 2;
                            }

                            worst = 1;
                        }
                    }

                    return worst;
                }

                chosen = unpinned.Where(row => Breaks(row) == 0).DefaultIfEmpty(-1).First();
                if (chosen < 0)
                {
                    chosen = unpinned.Where(row => Breaks(row) == 1).DefaultIfEmpty(-1).First();
                }

                if (chosen < 0)
                {
                    if (waiting.Count == 0)
                    {
                        return [.. placed];
                    }

                    placed.Add(waiting[0].Row);
                    waiting.RemoveAt(0);
                    continue;
                }
            }

            unpinned.Remove(chosen);
            placed.Add(chosen);
        }
    }
}
