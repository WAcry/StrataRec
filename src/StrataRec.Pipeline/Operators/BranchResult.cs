using StrataRec.Artifacts.Model;
using StrataRec.Core.Columns;
using StrataRec.Core.Tables;
using StrataRec.Core.Types;
using StrataRec.Features.Runtime;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Planning;

namespace StrataRec.Pipeline.Operators;

/// <summary>
/// What one branch of a node did in this request (<see cref="OperatorContext.Branches"/>): how it ended, and the view
/// it ran on, as it left it.
/// </summary>
/// <remarks>
/// <para>A branch that appends rows ran on a table of its own that started empty: <see cref="Table"/> holds the rows it
/// brought, and the node takes the ones it wants with
/// <see cref="OperatorContext.AppendRows(BranchResult, ReadOnlySpan{int})"/>. Any other branch ran on the request's rows
/// as they were before the node: its <see cref="Table"/> has the same physical rows, in the ranking the branch left,
/// so a row it dropped is not alive there.</para>
/// <para>Nothing a branch did is in the request's table yet. The columns and request columns of every branch that
/// succeeded are published when the node's attempt commits, and none when it fails; which rows stay is the node's to
/// decide.</para>
/// </remarks>
public sealed class BranchResult
{
    internal BranchResult(CompiledNode node, int position)
    {
        Node = node;
        Position = position;
    }

    /// <summary>The branch's node id.</summary>
    public string NodeId => Node.NodeId;

    /// <summary>
    /// How the branch ended: as a node of the timeline does (<c>succeeded</c>, <c>degraded</c>, <c>fallback</c> when its
    /// fallback ran in its place, <c>skipped_*</c>, <c>failed</c>).
    /// </summary>
    public NodeOutcomeKind Outcome { get; private set; }

    /// <summary>Why it was skipped, failed or degraded; null when it succeeded whole.</summary>
    public string? Detail { get; private set; }

    /// <summary>The branch, or its fallback, ran and committed on its view: <see cref="Table"/> and <see cref="Read"/> give what it left.</summary>
    public bool Succeeded => Ran is not null;

    /// <summary>The view the branch ran on, as it left it: valid until the attempt of the node it belongs to ends.</summary>
    /// <exception cref="InvalidOperationException">The branch did not succeed.</exception>
    public CandidateTableView Table => Ran is null ? throw NotSucceeded() : new(View!.Table);

    /// <summary>The live rows of <see cref="Table"/> in rank order; empty when the branch did not succeed.</summary>
    public ReadOnlySpan<int> LiveRows => Ran is null ? default : View!.Table.Rows.Order;

    /// <summary>
    /// The version of a column the branch wrote (or the fallback that ran in its place), indexed by the rows of
    /// <see cref="Table"/>. Null when it wrote none: what the table held before the node is the node's own to read.
    /// </summary>
    /// <exception cref="InvalidOperationException">The branch did not succeed.</exception>
    public ColumnBuffer? Read(in ColumnRef column)
    {
        var wrote = Ran ?? throw NotSucceeded();
        if (column.FixedSlot < 0)
        {
            foreach (var output in wrote.Outputs)
            {
                if (output.LogicalId == column.LogicalId)
                {
                    return View!.ReadColumn(column.FixedSlot, column.LogicalId);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The values of a numeric column the branch wrote, at <paramref name="rows"/> of <see cref="Table"/>, as float64.
    /// A row without a value reads as NaN with its flag false, as does every row of a column the branch did not
    /// write.
    /// </summary>
    /// <param name="values">At least one per row.</param>
    /// <param name="present">One flag per row: whether the row has a value.</param>
    /// <exception cref="InvalidOperationException">The branch did not succeed, or the column is not numeric.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A span is shorter than the rows; nothing was read.</exception>
    public void ReadFloats(in ColumnRef column, ReadOnlySpan<int> rows, Span<double> values, Span<bool> present)
    {
        if (!column.Type.IsOneOf(StorageKinds.Number))
        {
            throw new InvalidOperationException($"Column '{column.Name}' is {column.Type}: it cannot be read as numbers.");
        }

        if (Read(column) is { } buffer)
        {
            ColumnValues.ReadFloats(buffer, rows, values, present[..rows.Length]);
            return;
        }

        values[..rows.Length].Fill(double.NaN);
        present[..rows.Length].Clear();
    }

    internal CompiledNode Node { get; }

    internal int Position { get; }

    /// <summary>The node whose writes the view holds: the branch, or the fallback that ran in its place; null when neither succeeded.</summary>
    internal CompiledNode? Ran { get; private set; }

    internal RequestState? View { get; set; }

    /// <summary>The steps of the explained candidates the attempts of the branch and of its fallback recorded, once one ended; null when none is explained.</summary>
    internal CandidateExplainer? Explainer { get; set; }

    /// <summary>The context of the attempt that succeeded, which holds the request values it staged.</summary>
    internal OperatorContext? Context { get; set; }

    internal bool Ended { get; private set; }

    internal Task<PipelineExecutor.RanAttempt>? Running { get; set; }

    internal PipelineExecutor.Attempt? Attempt { get; set; }

    internal FeatureFillResult Fill { get; set; }

    /// <summary>The rows the branch works on, when it has <c>where</c>: decided before any branch of its parent started.</summary>
    internal WhereScope? Scope { get; set; }

    internal double BudgetMs { get; set; }

    internal double? RemainingMs { get; set; }

    internal List<ReplayAttemptRecord>? Attempts { get; set; }

    internal long Started { get; set; }

    internal long EndedAt { get; set; }

    internal int RowsIn { get; set; }

    internal int RowsOut { get; set; }

    /// <summary>The attempt ended without an operator having run: its inputs were not there, or it had no time.</summary>
    internal void Stop(PipelineExecutor.Attempt attempt)
    {
        Attempt = attempt;
        EndedAt = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    internal void End(NodeOutcomeKind outcome, string? detail, CompiledNode? ran = null)
    {
        if (EndedAt == 0)
        {
            EndedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        Outcome = outcome;
        Detail = detail;
        Ran = ran;
        Ended = true;
        if (ran is null)
        {
            Context = null;
        }
    }

    private InvalidOperationException NotSucceeded() =>
        new($"Branch '{NodeId}' did not succeed ({NodeOutcomeNames.Name(Outcome)}): check Succeeded before reading what it left.");
}
