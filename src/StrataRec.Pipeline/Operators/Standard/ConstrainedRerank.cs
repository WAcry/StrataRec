using System.Globalization;
using StrataRec.Artifacts.Json;
using StrataRec.Core.Columns;
using StrataRec.Core.Memory;
using StrataRec.Core.Types;
using StrataRec.Expressions;

namespace StrataRec.Pipeline.Operators.Standard;

/// <summary>Config of <c>ConstrainedRerank@1</c>.</summary>
public sealed class ConstrainedRerankConfig
{
    /// <summary>
    /// How many leading ranks the rules hold in. Each of them takes the earliest row, in the incoming order, that breaks
    /// no rule; the rows after them keep their incoming order. Each such rank looks through the rows not placed yet, so
    /// keep it near the number of rows shown.
    /// </summary>
    public required int Ranks { get; init; }

    /// <summary>The rules, by name: an experiment adds, changes or removes one by its name.</summary>
    public Dictionary<string, RerankRule> Rules { get; init; } = new();

    /// <summary>
    /// An integer column with the rank a row is pinned to, from 1: the row takes that rank whatever the rules, and counts
    /// toward them, so the rows around it keep to the rules with it in place. Rows pinned to one rank keep their incoming
    /// order and take the ranks after it; a pin past the end of the list puts the row at the end. A missing value, or one
    /// below 1, pins nothing.
    /// </summary>
    public string? PinCol { get; init; }
}

/// <summary>A rule of <c>ConstrainedRerank@1</c>: which rows it limits, and how.</summary>
public sealed class RerankRule
{
    /// <summary>
    /// Column (int64, int32 or string) whose values are the groups the rule limits, each on its own, e.g.
    /// <c>item.author_id</c>. Rows without a value are not limited by the rule.
    /// </summary>
    public string? GroupCol { get; init; }

    /// <summary>
    /// Predicate: the rule limits only the rows where it holds, e.g. <c>col.is_ad</c>; as one group, unless
    /// <c>group_col</c> is given too.
    /// </summary>
    public string? Where { get; init; }

    /// <summary>With <c>max</c>: in any <c>window</c> consecutive ranks, at most <c>max</c> rows of a group.</summary>
    public int? Window { get; init; }

    /// <summary>The most rows of a group in any <c>window</c> consecutive ranks; less than <c>window</c>.</summary>
    public int? Max { get; init; }

    /// <summary>The first rank the rule's rows may take: 3 keeps them out of the first two ranks.</summary>
    public int? NotBefore { get; init; }

    /// <summary>
    /// A soft rule gives way when no row meets every rule: the earliest row that breaks only soft rules takes the rank. A
    /// hard rule (the default) never does: when no row can take a rank, the rows not placed yet are dropped.
    /// </summary>
    public bool Soft { get; init; }
}

/// <summary>
/// <c>ConstrainedRerank@1</c> (RowOrder, RowFilter): places the rows rank by rank under named rules (per-group caps in
/// sliding windows, a first allowed rank) and pins.
/// </summary>
/// <remarks>
/// <para>Each of the first <c>ranks</c> ranks takes, in order: the row pinned to it; else the earliest row in the
/// incoming order that breaks no rule; else the earliest that breaks only soft rules; else the next pinned row, moved up.
/// When none is left, the unpinned rows not placed yet are dropped. Later ranks take the remaining rows in their
/// incoming order, with the pinned rows at their ranks.</para>
/// <para>One node holds every rule, so a rule is checked against the ranks the others gave: ranks chosen by one node
/// and then changed by another would break the first one's rules.</para>
/// </remarks>
public sealed class ConstrainedRerankFactory : IOperatorFactory
{
    public OperatorDescriptor Descriptor { get; } = new("ConstrainedRerank", 1, Effects.RowOrder | Effects.RowFilter, typeof(ConstrainedRerankConfig),
        "Places the leading rows under named rules (per-group caps in sliding windows, a first allowed rank) and pins; rows that cannot be placed drop.");

    public Operator? Compile(OperatorCompileContext context)
    {
        var config = context.BindConfig<ConstrainedRerankConfig>();
        if (config is null)
        {
            return null;
        }

        var ok = true;
        if (config.Ranks < 1)
        {
            context.Error("/ranks", "RERANK_RANKS", $"ranks is {config.Ranks.ToString(CultureInfo.InvariantCulture)}, but it must be at least 1.",
                "give the number of leading ranks the rules hold in, about the number of rows shown");
            ok = false;
        }

        ColumnRef? pin = null;
        if (config.PinCol is not null)
        {
            if (!context.TryReadColumn(config.PinCol, "/pin_col", StorageKinds.Integer, out var pinColumn,
                    hint: $"declare '{config.PinCol}' as int64? (a missing value pins nothing), and write the rank a row is pinned to"))
            {
                ok = false;
            }
            else
            {
                pin = pinColumn;
            }
        }

        var names = new List<string>(config.Rules.Keys);
        names.Sort(StringComparer.Ordinal);
        var rules = new Rule[names.Count];
        for (var i = 0; i < names.Count; i++)
        {
            var rule = CompileRule(context, names[i], config.Rules[names[i]]);
            ok &= rule is not null;
            rules[i] = rule!;
        }

        if (names.Count == 0 && config.PinCol is null)
        {
            context.Error("/rules", "RERANK_RULE", "The node has no rule and no pin_col, so it keeps the order it is given.",
                "add a rule, e.g. \"rules\": { \"author\": { \"group_col\": \"item.author_id\", \"window\": 3, \"max\": 1 } }; " +
                "an experiment that lifts the last rule removes the node instead: \"nodes\": { \"<node>\": null }");
            ok = false;
        }

        return ok ? new ConstrainedRerank(config.Ranks, pin, rules) : null;
    }

    private static Rule? CompileRule(OperatorCompileContext context, string name, RerankRule spec)
    {
        var at = "/rules/" + JsonPointer.Escape(name);
        var ok = true;
        if (spec.GroupCol is null && spec.Where is null)
        {
            context.Error(at, "RERANK_RULE", $"Rule '{name}' limits no row: it has neither group_col nor where.",
                "give group_col to limit each group, e.g. \"item.author_id\", or where to limit the rows it holds for, e.g. \"col.is_ad\"");
            ok = false;
        }

        ColumnRef? group = null;
        if (spec.GroupCol is not null)
        {
            if (!context.TryReadColumn(spec.GroupCol, at + "/group_col", StorageKinds.Integer | StorageKinds.String, out var column,
                    hint: "group by a column that names a group, such as an id or a category"))
            {
                ok = false;
            }
            else
            {
                group = column;
            }
        }

        var where = spec.Where is null ? null : context.CompileExpression(spec.Where, at + "/where", CompileOptions.Predicate);
        ok &= spec.Where is null || where is not null;
        if ((spec.Window is null) != (spec.Max is null))
        {
            context.Error(at, "RERANK_RULE", $"Rule '{name}' gives {(spec.Window is null ? "max" : "window")} without {(spec.Window is null ? "window" : "max")}.",
                "give both: \"window\": 3, \"max\": 1 keeps at most one row of a group in any 3 consecutive ranks");
            ok = false;
        }
        else if (spec.Window is { } window && spec.Max is { } max && (max < 1 || max >= window))
        {
            context.Error(at + "/max", "RERANK_RULE",
                $"max is {max.ToString(CultureInfo.InvariantCulture)} and window {window.ToString(CultureInfo.InvariantCulture)}, but max must be at least 1 and less than window: otherwise the rule limits nothing, or every row.",
                "e.g. \"window\": 3, \"max\": 1; to lift the rule in an experiment, remove it (null)");
            ok = false;
        }

        if (spec.NotBefore is < 2)
        {
            context.Error(at + "/not_before", "RERANK_RULE", $"not_before is {spec.NotBefore.Value.ToString(CultureInfo.InvariantCulture)}, but it must be at least 2: every row may take rank 1 otherwise.",
                "give the first rank the rule's rows may take, e.g. 3");
            ok = false;
        }

        if (spec.Window is null && spec.Max is null && spec.NotBefore is null)
        {
            context.Error(at, "RERANK_RULE", $"Rule '{name}' sets no limit.",
                "give \"window\" and \"max\", \"not_before\", or both");
            ok = false;
        }

        return ok ? new Rule(group, where, spec.Window ?? 0, spec.Max ?? 0, spec.NotBefore ?? 0, spec.Soft) : null;
    }

    /// <param name="Window">0 when the rule has no window.</param>
    /// <param name="NotBefore">0 when the rule has no first rank.</param>
    private sealed record Rule(ColumnRef? Group, CompiledExpression? Where, int Window, int Max, int NotBefore, bool Soft)
    {
        public (int Window, int Max, int NotBefore, bool Soft) Limits => (Window, Max, NotBefore, Soft);
    }

    private sealed class ConstrainedRerank(int ranks, ColumnRef? pin, Rule[] rules) : Operator
    {
        private readonly (int, int, int, bool)[] _limits = Array.ConvertAll(rules, rule => rule.Limits);

        public override ValueTask ExecuteAsync(OperatorContext context)
        {
            var live = context.LiveRows;
            var n = live.Length;
            if (n == 0)
            {
                return ValueTask.CompletedTask;
            }

            var memory = context.Memory;
            var placement = new Placement(n, _limits, memory);
            try
            {
                Assign(context, live, placement);
                if (pin is { } pinColumn)
                {
                    Pin(context.Read(pinColumn), live, placement);
                }

                var count = placement.Place(ranks);
                var order = memory.RentScratch<int>(count);
                for (var i = 0; i < count; i++)
                {
                    order[i] = live[placement.Placed[i]];
                }

                context.SetOrder(order.AsSpan(0, count)); // copied
                memory.ReturnScratch(order);
            }
            finally
            {
                placement.Return(memory);
            }

            return ValueTask.CompletedTask;
        }

        private void Assign(OperatorContext context, ReadOnlySpan<int> live, Placement placement)
        {
            var memory = context.Memory;
            ScalarColumn<bool>? holds = null;
            for (var r = 0; r < rules.Length; r++)
            {
                var groups = placement.Groups(r);
                int count;
                if (rules[r].Group is { } group)
                {
                    count = RowGroups.Assign(context.Read(group), live, groups, memory);
                }
                else
                {
                    groups.Clear();
                    count = 1;
                }

                if (rules[r].Where is { } where)
                {
                    holds ??= new ScalarColumn<bool>(ColumnType.Bool, Math.Max(1, context.Table.StorageCapacity), memory);
                    where.Evaluate(context.EvalContext, live, holds);
                    for (var i = 0; i < live.Length; i++)
                    {
                        if (!holds[live[i]])
                        {
                            groups[i] = -1;
                        }
                    }
                }

                placement.Counted(r, count);
            }

            placement.Ready(memory);
        }

        private static void Pin(ColumnBuffer? ranksColumn, ReadOnlySpan<int> live, Placement placement)
        {
            for (var i = 0; i < live.Length; i++)
            {
                var row = live[i];
                if (ranksColumn is not null && ranksColumn.IsValid(row))
                {
                    placement.PinAt(i, ranksColumn is ScalarColumn<long> longs ? longs[row] : ((ScalarColumn<int>)ranksColumn)[row]);
                }
            }
        }
    }

    /// <summary>
    /// The placement of one request's rows, by their index in the incoming order: set each rule's groups
    /// (<see cref="Groups"/>, <see cref="Counted"/>, then <see cref="Ready"/>), pin rows (<see cref="PinAt"/>) and
    /// <see cref="Place"/>. Every buffer is rented from the request's memory and given back by <see cref="Return"/>.
    /// </summary>
    internal sealed class Placement
    {
        private readonly int _n;
        private readonly int _ruleCount;
        private readonly int[] _window;
        private readonly int[] _max;
        private readonly int[] _notBefore;
        private readonly bool[] _soft;

        // Row i's group under rule r is _groupOf[r * n + i], -1 when the rule does not limit it.
        private readonly int[] _groupOf;

        // The rows of group g of rule r among the last window − 1 ranks placed: _inWindow[_groupBase[r] + g].
        private readonly int[] _groupBase;
        private int[]? _inWindow;

        // _runEnd[r * n + i]: the first row after i whose group under rule r is not row i's. A rule that a row breaks at a
        // rank, every row of its run breaks there too, so the search for a row skips the run.
        private readonly int[] _runEnd;

        // Find(i): the first unpinned row from i on that is not placed yet (n when none is); _skip[n] = n.
        private readonly int[] _skip;

        // Pinned rows; in the order of their ranks, all different, once placing starts.
        private readonly bool[] _pinned;
        private readonly PinnedRow[] _pin;
        private int _pins;

        // The pins of a group under rule r, in rank order: _firstOfGroup[_groupBase[r] + g], the first not placed yet, and
        // _nextOfGroup[r * n + p], the next after pin p (_pins after the last).
        private int[]? _firstOfGroup;
        private int[]? _nextOfGroup;

        // The placed rows of a group under rule r, latest first: _lastOfGroup[_groupBase[r] + g], the rank of the last (0 for
        // none), and _previousOfGroup[r * n + rank − 1], the rank of the one placed before it.
        private int[]? _lastOfGroup;
        private int[]? _previousOfGroup;

        // OverWindow's answer for group g of rule r at a rank: _decided[_groupBase[r] + g] = rank × 2 + 1 when over, rank × 2
        // when not. The same for every row of the group (a rank is chosen once, and nothing is placed meanwhile); without it
        // each row walks the group's pins again, quadratic in the rows (2 s at 100,000 rows, half of them pinned).
        private int[]? _decided;

        /// <param name="limits">Per rule: its window (0 for none), max, first rank (0 for none) and whether it is soft.</param>
        public Placement(int n, (int Window, int Max, int NotBefore, bool Soft)[] limits, RequestMemory memory)
        {
            _n = n;
            _ruleCount = limits.Length;
            _window = new int[_ruleCount];
            _max = new int[_ruleCount];
            _notBefore = new int[_ruleCount];
            _soft = new bool[_ruleCount];
            for (var r = 0; r < _ruleCount; r++)
            {
                (_window[r], _max[r], _notBefore[r], _soft[r]) = limits[r];
                _window[r] = Math.Min(_window[r], n); // a wider window holds the same rows: the whole list
            }

            _groupBase = new int[_ruleCount + 1];
            _groupOf = memory.RentScratch<int>(Math.Max(1, n * _ruleCount));
            _runEnd = memory.RentScratch<int>(Math.Max(1, n * _ruleCount));
            _skip = memory.RentScratch<int>(n + 1);
            _pinned = memory.RentScratch<bool>(n);
            _pinned.AsSpan(0, n).Clear();
            _pin = memory.RentScratch<PinnedRow>(n);
            Placed = memory.RentScratch<int>(n);
        }

        /// <summary>The rows placed, by their index in the incoming order, best rank first.</summary>
        public int[] Placed { get; }

        /// <summary>Rule <paramref name="rule"/>'s group of each row: dense from 0, or -1 for a row the rule does not limit.</summary>
        public Span<int> Groups(int rule) => _groupOf.AsSpan(rule * _n, _n);

        /// <summary>Rule <paramref name="rule"/>'s groups are set, <paramref name="count"/> of them; rules are counted in order.</summary>
        public void Counted(int rule, int count) => _groupBase[rule + 1] = _groupBase[rule] + count;

        public void Ready(RequestMemory memory)
        {
            var groupCount = Math.Max(1, _groupBase[_ruleCount]);
            _inWindow = memory.RentScratch<int>(groupCount);
            _inWindow.AsSpan(0, _groupBase[_ruleCount]).Clear();
            _decided = memory.RentScratch<int>(groupCount);
            _decided.AsSpan(0, _groupBase[_ruleCount]).Clear();
            _firstOfGroup = memory.RentScratch<int>(groupCount);
            _lastOfGroup = memory.RentScratch<int>(groupCount);
            _nextOfGroup = memory.RentScratch<int>(Math.Max(1, _n * _ruleCount));
            _previousOfGroup = memory.RentScratch<int>(Math.Max(1, _n * _ruleCount));
            for (var r = 0; r < _ruleCount; r++)
            {
                var groups = _groupOf.AsSpan(r * _n, _n);
                var ends = _runEnd.AsSpan(r * _n, _n);
                for (var i = _n - 1; i >= 0; i--)
                {
                    ends[i] = i + 1 < _n && groups[i + 1] == groups[i] ? ends[i + 1] : i + 1;
                }
            }
        }

        /// <summary>Pins row <paramref name="row"/> to <paramref name="rank"/> (below 1: no pin), in the incoming order.</summary>
        public void PinAt(int row, long rank)
        {
            if (rank >= 1)
            {
                _pinned[row] = true;
                _pin[_pins++] = new PinnedRow(rank, row);
            }
        }

        /// <summary>Places the rows; returns how many are placed (<see cref="Placed"/>), the others dropped.</summary>
        public int Place(int ranks)
        {
            // Pins by rank, ties in the incoming order; each then takes the first rank from its own that no earlier pin took,
            // and no later than the end of the list leaves room for the pins after it: where it ends up, which the windows count.
            _pin.AsSpan(0, _pins).Sort(static (a, b) => a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : a.Row.CompareTo(b.Row));
            for (var p = 1; p < _pins; p++)
            {
                _pin[p] = _pin[p] with { Rank = Math.Max(_pin[p].Rank, _pin[p - 1].Rank + 1) };
            }

            for (var p = _pins - 1; p >= 0; p--)
            {
                _pin[p] = _pin[p] with { Rank = Math.Min(_pin[p].Rank, p == _pins - 1 ? _n : _pin[p + 1].Rank - 1) };
            }

            _firstOfGroup.AsSpan(0, _groupBase[_ruleCount]).Fill(_pins);
            _lastOfGroup.AsSpan(0, _groupBase[_ruleCount]).Clear();
            for (var r = 0; r < _ruleCount; r++)
            {
                for (var p = _pins - 1; p >= 0 && _window[r] > 0; p--)
                {
                    if (_groupOf[(r * _n) + _pin[p].Row] is var group and >= 0)
                    {
                        ref var first = ref _firstOfGroup![_groupBase[r] + group];
                        _nextOfGroup![(r * _n) + p] = first;
                        first = p;
                    }
                }
            }

            for (var i = 0; i < _n; i++)
            {
                _skip[i] = _pinned[i] ? i + 1 : i;
            }

            _skip[_n] = _n;

            var count = 0;
            var nextPin = 0;
            while (true)
            {
                var rank = count + 1;
                if (nextPin < _pins && _pin[nextPin].Rank <= rank)
                {
                    Put(_pin[nextPin++].Row, ref count);
                    continue;
                }

                var first = Find(0);
                if (first == _n)
                {
                    return count; // no pin is left: clamped from the tail, a pin's rank is never past the rows and pins before it
                }

                var chosen = rank <= ranks ? Choose(rank, nextPin) : first;
                if (chosen < 0)
                {
                    if (nextPin < _pins)
                    {
                        Put(_pin[nextPin++].Row, ref count); // moved up: nothing else can take the rank
                        continue;
                    }

                    return count; // no row can take this rank, and none could later: the rest are dropped
                }

                _skip[chosen] = chosen + 1;
                Put(chosen, ref count);
            }
        }

        /// <summary>The earliest row that breaks no rule at <paramref name="rank"/>, else the earliest that breaks only soft
        /// ones; -1 when every row breaks a hard rule.</summary>
        private int Choose(int rank, int nextPin)
        {
            var soft = -1;
            for (var i = Find(0); i < _n;)
            {
                // The end of the longest run of a rule the row breaks: hard ones, and soft ones.
                var hardEnd = 0;
                var softEnd = 0;
                for (var r = 0; r < _ruleCount; r++)
                {
                    var group = _groupOf[(r * _n) + i];
                    if (group >= 0 && (rank < _notBefore[r] || (_window[r] > 0 && OverWindow(r, group, rank, nextPin))))
                    {
                        ref var end = ref _soft[r] ? ref softEnd : ref hardEnd;
                        end = Math.Max(end, _runEnd[(r * _n) + i]);
                    }
                }

                if (hardEnd == 0 && softEnd == 0)
                {
                    return i;
                }

                if (hardEnd == 0 && soft < 0)
                {
                    soft = i;
                }

                // Once a row breaking only soft rules is found, a soft rule's run cannot hold a better one.
                i = Find(soft >= 0 ? Math.Max(hardEnd, softEnd) : hardEnd);
            }

            return soft;
        }

        private int Find(int row)
        {
            while (_skip[row] != row)
            {
                row = _skip[row] = _skip[_skip[row]];
            }

            return row;
        }

        /// <summary>Whether one more row of <paramref name="group"/> at <paramref name="rank"/> puts more than max of the group
        /// in some window of ranks: the ranks placed before it, and the pinned rows waiting for later ranks.</summary>
        private bool OverWindow(int r, int group, int rank, int nextPin)
        {
            var slot = _groupBase[r] + group;
            ref var decided = ref _decided![slot];
            if (decided >> 1 != rank)
            {
                decided = (rank << 1) | (Decide(r, slot, rank, nextPin) ? 1 : 0);
            }

            return (decided & 1) != 0;
        }

        private bool Decide(int r, int slot, int rank, int nextPin)
        {
            var window = _window[r];
            var max = _max[r];
            if (_inWindow![slot] >= max) // ranks rank − window + 1 .. rank − 1
            {
                return true;
            }

            // A later window holds more of the group only where a pin of the group enters it: the window that ends at such a
            // pin holds the rows of the group placed in it, this row, and the pins of the group up to that one.
            ref var first = ref _firstOfGroup![slot];
            while (first < nextPin)
            {
                first = _nextOfGroup![(r * _n) + first];
            }

            var pins = 0;
            for (var p = first; p < _pins && _pin[p].Rank < rank + window; p = _nextOfGroup![(r * _n) + p])
            {
                pins++;
                var start = _pin[p].Rank - window + 1;
                var placed = 0;
                for (var at = _lastOfGroup![slot]; at > 0 && at >= start; at = _previousOfGroup![(r * _n) + at - 1])
                {
                    placed++;
                }

                if (placed + 1 + pins > max)
                {
                    return true;
                }
            }

            return false;
        }

        private void Put(int row, ref int count)
        {
            Placed[count++] = row;
            var rank = count;
            for (var r = 0; r < _ruleCount; r++)
            {
                var window = _window[r];
                if (window == 0)
                {
                    continue;
                }

                var group = _groupOf[(r * _n) + row];
                if (group >= 0)
                {
                    _inWindow![_groupBase[r] + group]++;
                    ref var last = ref _lastOfGroup![_groupBase[r] + group];
                    _previousOfGroup![(r * _n) + rank - 1] = last;
                    last = rank;
                }

                // The next rank's window starts one later: the row at rank + 1 − window leaves it.
                var leaving = rank + 1 - window;
                if (leaving >= 1 && _groupOf[(r * _n) + Placed[leaving - 1]] is var left and >= 0)
                {
                    _inWindow![_groupBase[r] + left]--;
                }
            }
        }

        private readonly record struct PinnedRow(long Rank, int Row);

        public void Return(RequestMemory memory)
        {
            memory.ReturnScratch(_groupOf);
            memory.ReturnScratch(_runEnd);
            memory.ReturnScratch(_skip);
            memory.ReturnScratch(_pinned);
            memory.ReturnScratch(_pin);
            memory.ReturnScratch(Placed);
            if (_inWindow is not null)
            {
                memory.ReturnScratch(_inWindow);
                memory.ReturnScratch(_decided!);
                memory.ReturnScratch(_firstOfGroup!);
                memory.ReturnScratch(_lastOfGroup!);
                memory.ReturnScratch(_nextOfGroup!);
                memory.ReturnScratch(_previousOfGroup!);
            }
        }
    }
}
