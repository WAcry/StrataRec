using System.Globalization;
using StrataRec.Artifacts.Json;
using StrataRec.Core.Columns;
using StrataRec.Core.Keys;
using StrataRec.Core.Tables;
using StrataRec.Core.Types;
using StrataRec.Core.Values;
using StrataRec.Expressions;

namespace StrataRec.Pipeline.Operators.Standard;

/// <summary>Config of <c>ListSource@1</c>.</summary>
public sealed class ListSourceConfig
{
    /// <summary>
    /// The ids, in order: a request-level expression over <c>ctx.*</c> and <c>param.*</c> giving a list of the pipeline's
    /// key type (<c>list&lt;int64&gt;</c> or <c>list&lt;int32&gt;</c> for int64 keys, <c>list&lt;string&gt;</c> for string
    /// keys), such as <c>ctx.request.candidate_ids</c>, a context feature, or a literal <c>[9001, 9002]</c>. A missing
    /// list appends no row.
    /// </summary>
    public required string Ids { get; init; }

    /// <summary>
    /// The most rows the node appends: the first new ids of the list. It sizes the request's candidate table; a list with
    /// more new ids is cut there, and the node reports it as degraded.
    /// </summary>
    public required int MaxItems { get; init; }

    /// <summary>
    /// A column for each appended row's 1-based position in the list: <c>int64?</c> or <c>int32?</c> (undeclared:
    /// <c>int64?</c>). Ids the node skips keep their positions; rows the node did not append have no value in it.
    /// </summary>
    public string? RankCol { get; init; }

    /// <summary>
    /// Column → a request-level list expression of the same length as <see cref="Ids"/>, whose element at an id's position
    /// is written to that id's row, e.g. <c>{ "given.score": "ctx.request.candidate_scores" }</c>. Each column is nullable
    /// (undeclared: the elements' type, nullable): the rows the node did not append have no value, and neither do its own
    /// rows when the list is missing. A list of another length than the ids fails the node.
    /// </summary>
    public Dictionary<string, string>? Values { get; init; }
}

/// <summary>
/// <c>ListSource@1</c> (RowSource): appends a row for each id of a request-level list, in the list's order: candidates
/// the caller sends, a context feature's ids, or a list written in the configuration.
/// </summary>
/// <remarks>
/// An id the table already has (another node's row, or one a filter dropped) keeps its row, place and values, and an id
/// repeated in the list is taken once; both are skipped, as are the ids after the first <c>max_items</c> new ones.
/// </remarks>
public sealed class ListSourceFactory : IOperatorFactory
{
    public OperatorDescriptor Descriptor { get; } = new("ListSource", 1, Effects.RowSource, typeof(ListSourceConfig),
        "Appends a row for each id of a request-level list (the caller's candidates, a context feature, a literal list).");

    public Operator? Compile(OperatorCompileContext context)
    {
        var config = context.BindConfig<ListSourceConfig>();
        if (config is null)
        {
            return null;
        }

        var ok = true;
        var stringKeys = context.Schema.KeyType == EntityKeyType.String;
        var ids = context.CompileExpression(config.Ids, "/ids", RequestList);
        if (ids is not null && !(ids.ResultType.IsList && (stringKeys ? ids.ResultType.Element == StorageKind.String : ids.ResultType.Element == StorageKind.Int64)))
        {
            var wanted = stringKeys ? "list<string>" : "list<int64>";
            context.Error("/ids", "COLUMN_TYPE_MISMATCH",
                $"The ids are {context.Schema.DeclaredType(ids)}, and this pipeline's keys are {(stringKeys ? "strings" : "int64")}: the list must be {wanted}.",
                $"give a {wanted} expression, such as a request input declared \"candidate_ids\": {{ \"type\": \"{wanted}\" }}");
            ok = false;
        }

        ok &= ids is not null;
        if (config.MaxItems < 1)
        {
            context.Error("/max_items", "LIST_SOURCE_MAX_ITEMS", $"max_items is {config.MaxItems.ToString(CultureInfo.InvariantCulture)}, but it must be at least 1.",
                "max_items is the most rows the node appends, the first new ids of the list; it also sizes the request's candidate table");
            ok = false;
        }

        OutputColumn? rank = null;
        if (config.RankCol is not null)
        {
            rank = CompileRank(context, config.RankCol, ref ok);
        }

        var values = CompileValues(context, config.Values, ref ok);
        return ok ? new ListSource(ids!, config.MaxItems, rank, values) : null;
    }

    private static CompileOptions RequestList { get; } = new() { AllowNullableResult = true, RequestLevelOnly = true };

    private OutputColumn? CompileRank(OperatorCompileContext context, string name, ref bool ok)
    {
        if (!context.TryWriteColumn(name, "/rank_col", ColumnType.Int64.AsNullable(), out var written))
        {
            ok = false;
            return null;
        }

        if (!written.Type.IsInteger || !written.Type.Nullable)
        {
            context.Error("/rank_col", "COLUMN_TYPE_MISMATCH",
                $"Rank column '{name}' is {written.Type}, but {Descriptor.Id} writes it only for the rows it appends: it must be int64? or int32?.",
                $"declare '{name}' as int64? or int32?, or leave it undeclared to write int64?");
            ok = false;
            return null;
        }

        return written;
    }

    private (OutputColumn Column, CompiledExpression List)[] CompileValues(OperatorCompileContext context, Dictionary<string, string>? config, ref bool ok)
    {
        if (config is null || config.Count == 0)
        {
            return [];
        }

        var names = new List<string>(config.Keys);
        names.Sort(StringComparer.Ordinal);
        var values = new List<(OutputColumn, CompiledExpression)>(names.Count);
        foreach (var name in names)
        {
            var at = "/values/" + JsonPointer.Escape(name);
            var list = context.CompileExpression(config[name], at, RequestList);
            if (list is null)
            {
                ok = false;
                continue;
            }

            if (!list.ResultType.IsList)
            {
                context.Error(at, "COLUMN_TYPE_MISMATCH", $"'{config[name]}' is {context.Schema.DeclaredType(list)}, not a list.",
                    "give a list with an element for each id, in the same order, such as a request input declared list<float32>");
                ok = false;
                continue;
            }

            var declared = context.Schema.DeclaredType(list);
            var element = declared.IsList ? declared.ElementType : list.ResultType.ElementType;
            if (!context.TryWriteColumn(name, at, element.AsNullable(), out var column))
            {
                ok = false;
                continue;
            }

            if (column.Type.IsList || !column.Type.Nullable || column.Type.Promoted().Kind != element.Promoted().Kind)
            {
                context.Error(at, "COLUMN_TYPE_MISMATCH",
                    $"Column '{name}' is {column.Type}, and the node writes the elements of '{config[name]}' ({declared}) to it, on the rows it appends only: it must be {element.AsNullable()}"
                    + (element.IsInteger ? " or another nullable integer" : element.IsFloat ? " or another nullable float" : string.Empty) + ".",
                    $"declare '{name}' as {element.AsNullable()}, or leave it undeclared");
                ok = false;
                continue;
            }

            values.Add((column, list));
        }

        return [.. values];
    }

    private sealed class ListSource(CompiledExpression ids, int maxItems, OutputColumn? rank, (OutputColumn Column, CompiledExpression List)[] values) : Operator
    {
        public override int GetRowLimit(ReadOnlySpan<ScalarValue> parameters) => maxItems;

        public override ValueTask ExecuteAsync(OperatorContext context)
        {
            var list = ids.EvaluateScalar(context.EvalContext);
            if (list.IsMissing || list.ListLength == 0)
            {
                return ValueTask.CompletedTask;
            }

            var length = list.ListLength;
            var lists = values.Length == 0 ? [] : new ScalarValue[values.Length];
            for (var v = 0; v < values.Length; v++)
            {
                lists[v] = values[v].List.EvaluateScalar(context.EvalContext);
                if (!lists[v].IsMissing && lists[v].ListLength != length)
                {
                    context.Fail($"'{values[v].List.Source}' has {lists[v].ListLength} elements and the ids {length}: '{values[v].Column.Name}' needs one for each id");
                    return ValueTask.CompletedTask;
                }
            }

            var table = context.Table;
            var memory = context.Memory;

            // The planner sized the table for max_items more rows (GetRowLimit); the check only keeps a miscount from throwing.
            var limit = Math.Min(maxItems, table.FreeRows);
            var seen = new EntityKeyIndex(table.KeyType, Math.Min(length, limit), memory, scratch: true);
            var positions = memory.RentScratch<int>(Math.Max(1, Math.Min(length, limit)));
            var stringIds = table.KeyType == EntityKeyType.String ? memory.RentScratch<string>(Math.Max(1, Math.Min(length, limit))) : null;
            try
            {
                var over = Collect(list, table, limit, seen, positions, stringIds);
                var count = seen.Count;
                if (over > 0)
                {
                    context.ReportDegraded($"the list has {limit + over} new ids, and the node appended the first {limit} (max_items {maxItems})");
                }

                if (count == 0)
                {
                    return ValueTask.CompletedTask;
                }

                var first = stringIds is not null
                    ? context.AppendRows(new ArraySegment<string>(stringIds, 0, count))
                    : context.AppendRows(seen.Int64Keys);
                if (rank is { } rankColumn)
                {
                    WriteRanks(context.Output(rankColumn), first, positions.AsSpan(0, count));
                }

                for (var v = 0; v < values.Length; v++)
                {
                    if (!lists[v].IsMissing && !WriteValues(context, values[v].Column, lists[v], first, positions.AsSpan(0, count)))
                    {
                        return ValueTask.CompletedTask;
                    }
                }
            }
            finally
            {
                seen.ReturnArrays();
                memory.ReturnScratch(positions);
                if (stringIds is not null)
                {
                    memory.ReturnScratch(stringIds);
                }
            }

            return ValueTask.CompletedTask;
        }

        /// <summary>The first <paramref name="limit"/> new ids into <paramref name="seen"/> with their list positions; returns
        /// how many new ids came after them.</summary>
        private static int Collect(in ScalarValue list, CandidateTableView table, int limit, EntityKeyIndex seen, int[] positions, string[]? stringIds)
        {
            var over = 0;
            if (stringIds is not null)
            {
                var strings = list.AsStringList();
                for (var i = 0; i < strings.Length; i++)
                {
                    var id = strings[i];
                    if (table.ContainsKey(EntityKey.FromString(id)) || seen.TryGetValue(id, out _))
                    {
                        continue;
                    }

                    if (seen.Count == limit)
                    {
                        over++;
                        continue;
                    }

                    stringIds[seen.Count] = id;
                    positions[seen.Count] = i;
                    seen.TryAdd(id, seen.Count);
                }

                return over;
            }

            var longs = list.AsInt64List();
            for (var i = 0; i < longs.Length; i++)
            {
                var id = longs[i];
                if (table.ContainsKey(EntityKey.FromInt64(id)) || seen.TryGetValue(id, out _))
                {
                    continue;
                }

                if (seen.Count == limit)
                {
                    over++;
                    continue;
                }

                positions[seen.Count] = i;
                seen.TryAdd(id, seen.Count);
            }

            return over;
        }

        private static void WriteRanks(ColumnBuffer column, int first, ReadOnlySpan<int> positions)
        {
            switch (column)
            {
                case ScalarColumn<long> longs:
                    for (var i = 0; i < positions.Length; i++)
                    {
                        longs.Values[first + i] = positions[i] + 1;
                    }

                    longs.SetValid(first, positions.Length);
                    break;
                case ScalarColumn<int> ints:
                    for (var i = 0; i < positions.Length; i++)
                    {
                        ints.Values[first + i] = positions[i] + 1;
                    }

                    ints.SetValid(first, positions.Length);
                    break;
                default:
                    throw new InvalidOperationException($"Rank column of type {column.Type} is not int64? or int32?.");
            }
        }

        private static bool WriteValues(OperatorContext context, OutputColumn output, in ScalarValue list, int first, ReadOnlySpan<int> positions)
        {
            var column = context.Output(output);
            for (var i = 0; i < positions.Length; i++)
            {
                var element = Element(list, positions[i]);
                if (!ColumnValues.TrySet(column, first + i, element))
                {
                    context.Fail($"element {positions[i] + 1} of the list for '{output.Name}', {element}, does not fit its type {output.Type}");
                    return false;
                }
            }

            return true;
        }

        private static ScalarValue Element(in ScalarValue list, int index) => list.ListElement switch
        {
            StorageKind.Int64 => ScalarValue.FromInt64(list.AsInt64List()[index]),
            StorageKind.Float64 => ScalarValue.FromFloat64(list.AsFloat64List()[index]),
            StorageKind.Bool => ScalarValue.FromBool(list.AsBoolList()[index]),
            StorageKind.String => ScalarValue.FromString(list.AsStringList()[index]),
            _ => throw new InvalidOperationException($"A list of {list.ListElement} is not a list of values."),
        };
    }
}
