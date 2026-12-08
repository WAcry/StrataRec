using System.Collections.Immutable;
using StrataRec.Core.Columns;
using StrataRec.Core.Types;
using StrataRec.Core.Values;

namespace StrataRec.Pipeline.Operators.Standard;

/// <summary>Config of <c>ParallelSources@1</c>.</summary>
public sealed class ParallelSourcesConfig
{
    /// <summary>
    /// Parameter holding the most rows to take from all branches together. Default: every row they bring. A parameter
    /// without a value takes none.
    /// </summary>
    public string? LimitParam { get; init; }

    /// <summary>
    /// A string column written on each row with the node id of the branch that brought it. Undeclared, it is declared
    /// <c>string</c>.
    /// </summary>
    public string? SourceCol { get; init; }
}

/// <summary>
/// <c>ParallelSources@1</c> (RowSource): runs its branches, which append rows, at the same time, and appends what they
/// brought after the rows already there: branch by branch in their order (<c>order</c>, then node id), each in the order
/// it left its rows. A key the request had seen before the node is skipped. A key several branches bring has the row the
/// first brought, and the columns the others wrote fill it where it has no value: with a score column of each branch's
/// own, the row has the score of every branch that brought it. Fails when every branch that ran failed.
/// </summary>
public sealed class ParallelSourcesFactory : IOperatorFactory
{
    public OperatorDescriptor Descriptor { get; } = new("ParallelSources", 1, Effects.RowSource, typeof(ParallelSourcesConfig),
        "Runs branch nodes that append rows at the same time and appends their rows in branch order, one row for each key.")
    {
        Branches = Effects.RowSource | Effects.RequestWriter,
    };

    public Operator? Compile(OperatorCompileContext context)
    {
        if (context.BindConfig<ParallelSourcesConfig>() is not { } config)
        {
            return null;
        }

        var ok = true;
        ParamRef? limit = null;
        if (config.LimitParam is not null)
        {
            ok &= context.TryParam(config.LimitParam, "/limit_param", out var parameter, StorageKind.Int64);
            limit = parameter;
        }

        OutputColumn? source = null;
        if (config.SourceCol is not null)
        {
            if (!context.TryWriteColumn(config.SourceCol, "/source_col", ColumnType.String, out var column))
            {
                ok = false;
            }
            else if (column.Type.Kind != StorageKind.String)
            {
                context.Error("/source_col", "COLUMN_TYPE_MISMATCH", $"ParallelSources@1 writes '{config.SourceCol}' as string, but it is declared as {column.Type}.",
                    "declare it as string, or name another column");
                ok = false;
            }
            else
            {
                source = column;
            }
        }

        return ok ? new ParallelSources(limit, source) : null;
    }

    private sealed class ParallelSources(ParamRef? limit, OutputColumn? source) : Operator
    {
        public override int GetRowLimit(ReadOnlySpan<ScalarValue> parameters) => limit is { } l ? Limit(parameters[l.Id]) : int.MaxValue;

        private static int Limit(in ScalarValue value) => value.IsMissing ? 0 : (int)Math.Clamp(value.AsInt64(), 0, int.MaxValue);

        public override ValueTask ExecuteAsync(OperatorContext context)
        {
            var branches = context.Branches;
            if (AllFailed(branches) is { } failed)
            {
                context.Fail(failed);
                return ValueTask.CompletedTask;
            }

            var room = limit is { } l ? Limit(context.Param(l)) : int.MaxValue;
            var own = context.Table.PhysicalRowCount;
            foreach (var branch in branches)
            {
                if (branch.Succeeded)
                {
                    room -= Take(context, branch, Math.Min(room, context.Table.FreeRows), own);
                }
            }

            ParallelBranches.ReportFailed(context, branches);
            return ValueTask.CompletedTask;
        }

        private static string? AllFailed(ImmutableArray<BranchResult> branches)
        {
            string? failed = null;
            foreach (var branch in branches)
            {
                if (branch.Succeeded)
                {
                    return null;
                }

                if (branch.Outcome == Execution.NodeOutcomeKind.Failed)
                {
                    failed = failed is null ? "every branch that ran failed: " : failed + "; ";
                    failed += $"'{branch.NodeId}': {branch.Detail}";
                }
            }

            return failed;
        }

        /// <summary>Appends the branch's rows with new keys, and fills the rows of keys an earlier branch brought.</summary>
        /// <param name="own">The first row this attempt appended.</param>
        private int Take(OperatorContext context, BranchResult branch, int room, int own)
        {
            var rows = branch.LiveRows;
            if (rows.Length == 0)
            {
                return 0;
            }

            var memory = context.Memory;
            var take = memory.RentScratch<int>(rows.Length);
            var fill = memory.RentScratch<int>(rows.Length);
            var into = memory.RentScratch<int>(rows.Length);
            var (taken, filled) = (0, 0);
            var table = context.Table;
            var from = branch.Table;
            for (var i = 0; i < rows.Length; i++)
            {
                var key = from.GetKey(rows[i]);
                var row = table.FindRow(key);
                if (row >= own)
                {
                    fill[filled] = rows[i];
                    into[filled++] = row;
                }
                else if (taken < room && !table.ContainsKey(key))
                {
                    take[taken++] = rows[i];
                }
            }

            if (filled > 0)
            {
                context.FillRows(branch, fill.AsSpan(0, filled), into.AsSpan(0, filled));
            }

            if (taken > 0)
            {
                var first = context.AppendRows(branch, take.AsSpan(0, taken));
                if (source is { } column)
                {
                    var names = (StringColumn)context.Output(column);
                    for (var i = 0; i < taken; i++)
                    {
                        names.Set(first + i, branch.NodeId);
                    }
                }
            }

            memory.ReturnScratch(take);
            memory.ReturnScratch(fill);
            memory.ReturnScratch(into);
            return taken;
        }
    }
}

/// <summary>Config of <c>ParallelColumns@1</c>: it has no keys.</summary>
public sealed class ParallelColumnsConfig
{
}

/// <summary>
/// <c>ParallelColumns@1</c>: runs its branches, which write columns (scorers, transforms), at the same time on the rows
/// as they are. Each writes its own columns, which are there after this node for every branch that succeeded.
/// </summary>
public sealed class ParallelColumnsFactory : IOperatorFactory
{
    public OperatorDescriptor Descriptor { get; } = new("ParallelColumns", 1, Effects.None, typeof(ParallelColumnsConfig),
        "Runs branch nodes that write columns at the same time, each on the rows as they are; every branch writes its own columns.")
    {
        Branches = Effects.ColumnWriter | Effects.RequestWriter,
    };

    public Operator? Compile(OperatorCompileContext context) => context.BindConfig<ParallelColumnsConfig>() is null ? null : new ParallelColumns();

    private sealed class ParallelColumns : Operator
    {
        public override ValueTask ExecuteAsync(OperatorContext context)
        {
            ParallelBranches.ReportFailed(context, context.Branches);
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Config of <c>ParallelFilters@1</c>: it has no keys.</summary>
public sealed class ParallelFiltersConfig
{
}

/// <summary>
/// <c>ParallelFilters@1</c> (RowFilter): runs its branches, which drop rows, at the same time on the rows as they are,
/// and keeps the rows every branch that succeeded kept. A branch that was skipped or failed drops none.
/// </summary>
public sealed class ParallelFiltersFactory : IOperatorFactory
{
    public OperatorDescriptor Descriptor { get; } = new("ParallelFilters", 1, Effects.RowFilter, typeof(ParallelFiltersConfig),
        "Runs branch nodes that drop rows at the same time, each on the rows as they are, and keeps the rows all of them kept.")
    {
        Branches = Effects.RowFilter | Effects.RequestWriter,
    };

    public Operator? Compile(OperatorCompileContext context) => context.BindConfig<ParallelFiltersConfig>() is null ? null : new ParallelFilters();

    private sealed class ParallelFilters : Operator
    {
        public override ValueTask ExecuteAsync(OperatorContext context)
        {
            var branches = context.Branches;
            var rows = context.LiveRows;
            if (rows.Length > 0)
            {
                var keep = context.Memory.RentScratch<bool>(rows.Length);
                keep.AsSpan(0, rows.Length).Fill(true);
                foreach (var branch in branches)
                {
                    if (!branch.Succeeded)
                    {
                        continue;
                    }

                    var kept = branch.Table;
                    for (var i = 0; i < rows.Length; i++)
                    {
                        keep[i] &= kept.IsAlive(rows[i]);
                    }
                }

                context.Retain(keep.AsSpan(0, rows.Length));
                context.Memory.ReturnScratch(keep);
            }

            ParallelBranches.ReportFailed(context, branches);
            return ValueTask.CompletedTask;
        }
    }
}

internal static class ParallelBranches
{
    /// <summary>The node went on without a branch that failed (<c>on_failure: skip</c>): its output is not whole.</summary>
    public static void ReportFailed(OperatorContext context, ImmutableArray<BranchResult> branches)
    {
        foreach (var branch in branches)
        {
            if (branch.Outcome is Execution.NodeOutcomeKind.Failed or Execution.NodeOutcomeKind.Degraded)
            {
                context.ReportDegraded($"branch '{branch.NodeId}': {branch.Detail}");
                return;
            }
        }
    }
}
