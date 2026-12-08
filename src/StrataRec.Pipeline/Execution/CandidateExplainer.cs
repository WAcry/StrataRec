using StrataRec.Core.Columns;
using StrataRec.Core.Diagnostics;
using StrataRec.Core.Keys;
using StrataRec.Core.Tables;
using StrataRec.Core.Types;
using StrataRec.Core.Values;
using StrataRec.Pipeline.Operators;
using StrataRec.Pipeline.Planning;

namespace StrataRec.Pipeline.Execution;

/// <remarks>
/// <para>An attempt is observed before it commits (<see cref="Observe"/>, where the operator explains itself, seeing
/// the columns it read) and recorded after (<see cref="Ran"/>, reading the values it wrote).</para>
/// </remarks>
internal sealed class CandidateExplainer
{
    private static readonly Comparison<ExplainValue> ByName = static (a, b) => string.CompareOrdinal(a.Name, b.Name);

    private readonly EntityKey[] _keys;
    private readonly List<ExplainStep>[] _steps;

    // The state after the last recorded step: physical row (-1 when not in the table), 1-based rank (0 when not live).
    private readonly int[] _rows;
    private readonly int[] _ranks;
    private readonly bool[] _present;
    private readonly string?[] _droppedBy;

    private readonly int[] _pendingRows;
    private readonly int[] _pendingRanks;
    private readonly string?[] _reasons;
    private readonly List<ExplainValue>?[] _terms;
    private readonly int[] _seen; // the rank among the rows the attempt worked on, before it: with 'where', among the rows it holds for
    private readonly bool[] _outside; // live, and not among the rows the attempt's 'where' holds for
    private bool _observed;

    private ulong[]? _marks; // target rows, set during one pass over the ranking
    private List<ColumnBuffer>? _scratch;
    private readonly string? _branchOf;

    public CandidateExplainer(IReadOnlyList<EntityKey> ids)
        : this(Distinct(ids), null)
    {
        Array.Fill(_rows, -1);
    }

    private CandidateExplainer(EntityKey[] keys, string? branchOf)
    {
        _keys = keys;
        _branchOf = branchOf;
        var n = keys.Length;
        _steps = new List<ExplainStep>[n];
        for (var t = 0; t < n; t++)
        {
            _steps[t] = new List<ExplainStep>();
        }

        _rows = new int[n];
        _pendingRows = new int[n];
        _ranks = new int[n];
        _pendingRanks = new int[n];
        _present = new bool[n];
        _droppedBy = new string?[n];
        _reasons = new string?[n];
        _terms = new List<ExplainValue>?[n];
        _seen = new int[n];
        _outside = new bool[n];
    }

    private static EntityKey[] Distinct(IReadOnlyList<EntityKey> ids)
    {
        var distinct = new List<EntityKey>(ids.Count);
        var seen = new HashSet<EntityKey>();
        for (var i = 0; i < ids.Count; i++)
        {
            if (seen.Add(ids[i]))
            {
                distinct.Add(ids[i]);
            }
        }

        return distinct.ToArray();
    }

    /// <summary>
    /// Explains one attempt of a branch of <paramref name="parent"/> on the view it runs on (one table, as the
    /// request's explainer has): from the rows the request has now, or from none for a branch that appends rows. Only
    /// the attempt uses it until it has ended; <see cref="Take"/> then adds what it recorded.
    /// </summary>
    /// <param name="before">What the branch's attempt before this one, on another view, recorded.</param>
    public CandidateExplainer ForBranch(string parent, bool appends, CandidateExplainer? before)
    {
        var branch = new CandidateExplainer(_keys, parent);
        if (before is not null)
        {
            branch.Take(before);
        }

        if (appends)
        {
            Array.Fill(branch._rows, -1);
        }
        else
        {
            _rows.CopyTo(branch._rows, 0);
            _ranks.CopyTo(branch._ranks, 0);
            _present.CopyTo(branch._present, 0);
        }

        return branch;
    }

    public void Take(CandidateExplainer branch)
    {
        for (var t = 0; t < _keys.Length; t++)
        {
            _steps[t].AddRange(branch._steps[t]);
        }
    }

    public int Count => _keys.Length;

    public EntityKey Key(int target) => _keys[target];

    /// <summary>The target's rank among the rows the attempt worked on, before it; 0 when it was not among them.</summary>
    public int SeenRank(int target) => _seen[target];

    public int PendingRow(int target) => _pendingRows[target];

    public int PendingRank(int target) => _pendingRanks[target];

    public void Skipped(string nodeId, string? detail) => Unchanged(nodeId, ExplainStepKind.Skipped, detail);

    public void RolledBack(string nodeId, string? detail)
    {
        _observed = false;
        ClearOperatorNotes();
        Unchanged(nodeId, ExplainStepKind.RolledBack, detail);
    }

    public void Observe(RequestState state, CompiledNode node)
    {
        var table = state.Table;
        var rows = table.Rows;
        var appends = (node.Effects & Effects.RowSource) != 0;
        var scope = state.Scope;
        for (var t = 0; t < _keys.Length; t++)
        {
            var row = _rows[t];
            if (appends && (row < 0 || !rows.IsAlive(row)))
            {
                // Appended, or brought back after it was dropped: the last row appended with the key. A key of the
                // other key type is never found.
                row = table.FindRow(_keys[t]);
            }

            _pendingRows[t] = row;
            _pendingRanks[t] = row >= 0 && rows.IsAlive(row) ? _ranks[t] : 0;
        }

        if (scope is null)
        {
            _ranks.CopyTo(_seen, 0);
            Array.Clear(_outside);
            if (node.HasRowEffects)
            {
                Rank(table);
            }
        }
        else
        {
            // The operator worked on the rows of the scope: its ranks, before and after, are among them.
            RankAmong(scope.Rows, _rows, _seen, table, live: false);
            Rank(table);
            for (var t = 0; t < _keys.Length; t++)
            {
                _outside[t] = _ranks[t] > 0 && _seen[t] == 0;
            }
        }

        _observed = true;
        ClearOperatorNotes();
        if (node.Operator is not IExplainableOperator explainable || !SawAny())
        {
            return;
        }

        try
        {
            explainable.Explain(new ExplainContext(state, this, node.NodeId));
        }
        catch (Exception ex)
        {
            // Explaining never changes the request: the reason says the explanation is incomplete.
            ClearOperatorNotes();
            for (var t = 0; t < _keys.Length; t++)
            {
                // ExceptionText: describing the exception must not throw past this guard.
                _reasons[t] = $"the operator could not explain itself: {ex.GetType().Name}: {ExceptionText.Of(ex)}";
            }
        }
    }

    public void Ran(RequestState state, CompiledNode node)
    {
        if (!_observed)
        {
            throw new InvalidOperationException($"Node '{node.NodeId}' was recorded without being observed.");
        }

        _observed = false;
        var scope = state.Scope;
        if (scope is not null)
        {
            // The table has every row again: the ranks it reports are over all of them.
            Rank(state.Table);
        }

        for (var t = 0; t < _keys.Length; t++)
        {
            var before = _ranks[t];
            var after = _pendingRanks[t];
            var row = _pendingRows[t];
            var change = Change(before > 0, after > 0);
            _present[t] |= row >= 0;
            if (change == ExplainChange.Dropped)
            {
                _droppedBy[t] = node.NodeId;
            }

            if (_outside[t])
            {
                _steps[t].Add(new ExplainStep
                {
                    Node = node.NodeId,
                    BranchOf = _branchOf,
                    Kind = ExplainStepKind.Skipped,
                    Detail = $"outside where: {scope!.Source} is false",
                    Change = change,
                    Present = _present[t],
                    RankBefore = before > 0 ? before : null,
                    Rank = after > 0 ? after : null,
                });
                _rows[t] = row;
                _ranks[t] = after;
                continue;
            }

            _steps[t].Add(new ExplainStep
            {
                Node = node.NodeId,
                BranchOf = _branchOf,
                Kind = ExplainStepKind.Ran,
                Change = change,
                Present = _present[t],
                RankBefore = before > 0 ? before : null,
                Rank = after > 0 ? after : null,
                Values = row >= 0 && (before > 0 || after > 0) ? Values(state, node, row) : Array.Empty<ExplainValue>(),
                Reason = _reasons[t],
                Terms = (IReadOnlyList<ExplainValue>?)_terms[t] ?? Array.Empty<ExplainValue>(),
            });
            _rows[t] = row;
            _ranks[t] = after;
        }

        ClearOperatorNotes();
    }

    /// <summary>
    /// The table was compacted: live rows moved to their rank's position, dropped rows were released. A
    /// released target stays present and dropped, with no row; a row source that brings it back gives it a new one, which
    /// <see cref="Observe"/> finds.
    /// </summary>
    public void Compacted()
    {
        for (var t = 0; t < _keys.Length; t++)
        {
            if (_rows[t] >= 0)
            {
                _rows[t] = _ranks[t] > 0 ? _ranks[t] - 1 : -1;
            }
        }
    }

    public RunExplanation Build(string pipelineId, bool succeeded, int returned)
    {
        var candidates = new CandidateExplanation[_keys.Length];
        for (var t = 0; t < _keys.Length; t++)
        {
            var rank = _ranks[t];
            var verdict = !succeeded ? ExplainVerdict.NoResult
                : !_present[t] ? ExplainVerdict.NotRecalled
                : rank == 0 ? ExplainVerdict.Dropped
                : rank <= returned ? ExplainVerdict.Returned
                : ExplainVerdict.BeyondLimit;
            candidates[t] = new CandidateExplanation
            {
                Id = _keys[t],
                Verdict = verdict,
                Rank = verdict is ExplainVerdict.Returned or ExplainVerdict.BeyondLimit ? rank : null,
                DroppedBy = verdict == ExplainVerdict.Dropped ? _droppedBy[t] : null,
                Steps = _steps[t],
            };
        }

        return new RunExplanation { PipelineId = pipelineId, Candidates = candidates };
    }

    /// <summary>A buffer for evaluating an expression on target rows, one per result type per request (the capacity never grows).</summary>
    internal ColumnBuffer Scratch(ColumnType type, CandidateTable table)
    {
        _scratch ??= new List<ColumnBuffer>();
        foreach (var buffer in _scratch)
        {
            if (buffer.Type == type)
            {
                return buffer;
            }
        }

        var created = ColumnBuffer.Create(type, Math.Max(1, table.StorageCapacity), table.Memory);
        _scratch.Add(created);
        return created;
    }

    internal void SetReason(int target, string reason) => _reasons[target] = reason;

    internal void AddTerm(int target, string name, in ScalarValue value) => (_terms[target] ??= new List<ExplainValue>()).Add(new ExplainValue(name, value));

    private void Unchanged(string nodeId, ExplainStepKind kind, string? detail)
    {
        for (var t = 0; t < _keys.Length; t++)
        {
            var rank = _ranks[t];
            _steps[t].Add(new ExplainStep
            {
                Node = nodeId,
                BranchOf = _branchOf,
                Kind = kind,
                Detail = detail,
                Change = rank > 0 ? ExplainChange.Stayed : ExplainChange.Absent,
                Present = _present[t],
                RankBefore = rank > 0 ? rank : null,
                Rank = rank > 0 ? rank : null,
            });
        }
    }

    private void Rank(CandidateTable table) => RankAmong(table.Rows.Order, _pendingRows, _pendingRanks, table, live: true);

    /// <summary>Each target's 1-based position in <paramref name="order"/>, by its row; 0 for one not in it.</summary>
    /// <param name="live">Only a live row is in <paramref name="order"/>: the table's ranking, not one from before the node.</param>
    private void RankAmong(ReadOnlySpan<int> order, int[] rows, int[] ranks, CandidateTable table, bool live)
    {
        var pending = 0;
        for (var t = 0; t < _keys.Length; t++)
        {
            var row = rows[t];
            ranks[t] = 0;
            if (row >= 0 && (!live || table.Rows.IsAlive(row)))
            {
                // Rented at the first use: the table's storage capacity never grows, so every later row fits.
                Bits.Set(_marks ??= table.Memory.RentCleared<ulong>(Bits.WordCount(Math.Max(1, table.StorageCapacity))), row);
                pending++;
            }
        }

        for (var i = 0; i < order.Length && pending > 0; i++)
        {
            var row = order[i];
            if (!Bits.Get(_marks!, row))
            {
                continue;
            }

            Bits.Clear(_marks!, row);
            pending--;
            for (var t = 0; t < _keys.Length; t++)
            {
                if (rows[t] == row)
                {
                    ranks[t] = i + 1;
                }
            }
        }

        for (var t = 0; t < _keys.Length && pending > 0; t++)
        {
            if (rows[t] >= 0 && Bits.Get(_marks!, rows[t]))
            {
                Bits.Clear(_marks!, rows[t]);
                pending--;
            }
        }
    }

    private bool SawAny()
    {
        for (var t = 0; t < _keys.Length; t++)
        {
            if (_seen[t] > 0 || _pendingRanks[t] > 0)
            {
                return true;
            }
        }

        return false;
    }

    private void ClearOperatorNotes()
    {
        Array.Clear(_reasons);
        Array.Clear(_terms);
    }

    private static ExplainChange Change(bool before, bool after) => (before, after) switch
    {
        (false, false) => ExplainChange.Absent,
        (false, true) => ExplainChange.Entered,
        (true, true) => ExplainChange.Stayed,
        (true, false) => ExplainChange.Dropped,
    };

    /// <summary>
    /// Reads are sorted by name: column ids say nothing (a feature's is the order the plan first read it in).
    /// </summary>
    private static ExplainValue[] Values(RequestState state, CompiledNode node, int row)
    {
        var schema = state.Plan.Schema;
        var columns = schema.Columns;
        var values = new List<ExplainValue>(node.ReadColumns.Length + node.Outputs.Length);
        foreach (var logical in node.CurrentReads)
        {
            if (columns[logical].Kind != ColumnKind.EntityId)
            {
                values.Add(new ExplainValue(columns[logical].Name, ValueAt(state, columns[logical].FixedSlot, logical, row)));
            }
        }

        foreach (var read in node.VersionReads)
        {
            var slot = schema.TryGetNodeSlot(read.Node, read.Logical, out var pinned) ? pinned : -1;
            values.Add(new ExplainValue($"{columns[read.Logical].Name}@{read.Node}",
                slot < 0 ? ScalarValue.Missing : ValueAt(state, slot, read.Logical, row)));
        }

        values.Sort(ByName);

        foreach (var output in node.Outputs)
        {
            if (node.CurrentReads.IndexOf(output.LogicalId) < 0)
            {
                values.Add(new ExplainValue(output.Name, ValueAt(state, columns[output.LogicalId].FixedSlot, output.LogicalId, row)));
            }
        }

        return values.ToArray();
    }

    private static ScalarValue ValueAt(RequestState state, int fixedSlot, int logical, int row) =>
        state.ReadColumn(fixedSlot, logical) is { } buffer && row < buffer.Capacity ? ColumnValues.Get(buffer, row) : ScalarValue.Missing;
}
