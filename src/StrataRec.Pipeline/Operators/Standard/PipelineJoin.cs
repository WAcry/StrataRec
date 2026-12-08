using StrataRec.Artifacts.Json;
using StrataRec.Core.Columns;
using StrataRec.Core.Keys;
using StrataRec.Core.Memory;
using StrataRec.Core.Types;
using StrataRec.Core.Values;
using StrataRec.Expressions;

namespace StrataRec.Pipeline.Operators.Standard;

/// <summary>Config of <c>PipelineJoin@1</c>.</summary>
public sealed class PipelineJoinConfig
{
    /// <summary>The pipeline to call: one the engine serves, of this pipeline's <c>entity_key_type</c>.</summary>
    public required string Pipeline { get; init; }

    /// <summary>
    /// Inputs to pass: the called pipeline's input name → an expression. One that reads the row (<c>col.*</c>) is passed
    /// as a list of its values on the rows the node works on, in rank order, such as
    /// <c>{ "ad_ids": "col.entity_id", "ad_bids": "col.bid ?? 0.0" }</c>: a list has no missing elements, so such an
    /// expression may not be missing, and is not a list itself. One that does not read the row is passed as its value,
    /// such as <c>{ "slot": "'feed'" }</c>. Every other input the called pipeline declares gets this request's input of
    /// the same name, when it has one.
    /// </summary>
    public Dictionary<string, string>? Inputs { get; init; }

    /// <summary>
    /// Columns to write: this pipeline's column (declared under <c>columns</c>, nullable) → the called pipeline's output
    /// column, such as <c>{ "ad.score": "score" }</c>. A row gets the value of the returned row with its key; a row the
    /// pipeline does not return (it dropped the row, or returned fewer than it had) gets none.
    /// </summary>
    public required Dictionary<string, string> Columns { get; init; }
}

/// <summary>
/// <c>PipelineJoin@1</c> (ColumnWriter): calls another pipeline once for the rows the node works on, passing them as
/// list inputs (the called pipeline appends them, as <c>ListSource@1</c> does), and writes the output columns of the rows
/// it returns into the rows of the same keys. It adds no rows: a returned row of a key the node does not have is
/// ignored. No rows, no call. Fails when the call fails, so <c>on_failure</c> decides.
/// </summary>
public sealed class PipelineJoinFactory : IOperatorFactory
{
    public OperatorDescriptor Descriptor { get; } = new("PipelineJoin", 1, Effects.ColumnWriter, typeof(PipelineJoinConfig),
        "Passes the rows to another pipeline in one call and writes back, by key, the columns it returns for them; adds no rows.");

    public Operator? Compile(OperatorCompileContext context)
    {
        var config = context.BindConfig<PipelineJoinConfig>();
        if (config is null || !context.TryCallPipeline(config.Pipeline, "/pipeline", out var call))
        {
            return null;
        }

        var ok = context.CallReadsKeys(call, "/pipeline", context.Schema.KeyType);
        var inputs = new List<Input>();
        foreach (var name in Sorted(config.Inputs))
        {
            var key = "/inputs/" + JsonPointer.Escape(name);
            var expression = context.CompileExpression(config.Inputs![name], key, CompileOptions.Any);
            if (expression is null)
            {
                ok = false;
                continue;
            }

            var type = context.Schema.DeclaredType(expression);
            if (!expression.IsRowDependent)
            {
                ok &= context.TryCallInput(call, name, key, type);
                inputs.Add(new Input(name, expression, default, null));
            }
            else if (type.IsList)
            {
                context.Error(key, "PIPELINE_CALL_INPUT", $"Input '{name}' reads the row and is a list ({type}): it is passed as a list of its values, one per row, and a list cannot hold lists.",
                    "pass a value per row (an element, a count), or call the pipeline for each row with PipelineColumns@1");
                ok = false;
            }
            else if (type.Nullable)
            {
                context.Error(key, "PIPELINE_CALL_INPUT", $"Input '{name}' reads the row and may be missing ({type}): it is passed as a list of its values, one per row, which has no missing elements.",
                    Repair(type));
                ok = false;
            }
            else
            {
                ok &= context.TryCallInput(call, name, key, ColumnType.List(type.Kind));
                var column = expression.ColumnReference is { } symbol ? new ColumnRef(symbol.Id, symbol.FixedSlot, symbol.Type, symbol.Name) : (ColumnRef?)null;
                inputs.Add(new Input(name, expression, type, column));
            }
        }

        var columns = new List<(OutputColumn Into, string From)>();
        foreach (var name in Sorted(config.Columns))
        {
            var key = "/columns/" + JsonPointer.Escape(name);
            if (!context.TryWriteColumn(name, key, null, out var into))
            {
                ok = false;
                continue;
            }

            if (!into.Type.Nullable)
            {
                context.Error(key, "COLUMN_TYPE_MISMATCH", $"Column '{name}' is {into.Type}; a row the pipeline does not return gets no value in it.",
                    $"declare it as {{ \"type\": \"{into.Type.AsNullable()}\" }}");
                ok = false;
                continue;
            }

            ok &= context.TryCallColumn(call, config.Columns[name], key, into.Type);
            columns.Add((into, config.Columns[name]));
        }

        if (ok && columns.Count == 0)
        {
            context.Error("/columns", "PIPELINE_JOIN_CONFIG", "PipelineJoin@1 writes no column.", "map a column of this pipeline to an output column of the called one");
            ok = false;
        }

        return ok ? new PipelineJoin(call, [.. inputs], [.. columns]) : null;
    }

    private static string Repair(ColumnType type) => type.Kind switch
    {
        StorageKind.Bool => "give the rows without a value one with '??', such as false",
        StorageKind.Int64 => "give the rows without a value one with '??', such as 0",
        StorageKind.Float64 => "give the rows without a value one with '??', such as 0.0",
        StorageKind.Int32 => Narrow("0", "int64", type.AsNonNullable()),
        StorageKind.Float32 => Narrow("0.0", "float64", type.AsNonNullable()),
        _ => "give the rows without a value one with '??', such as ''",
    };

    private static string Narrow(string example, string wide, ColumnType type) =>
        $"give the rows without a value one with '??', such as {example}, which passes {wide} elements; "
        + $"to pass {type} elements, write it into a column declared {type} and pass that column";

    private static List<string> Sorted(Dictionary<string, string>? map)
    {
        var names = new List<string>();
        if (map is not null)
        {
            names.AddRange(map.Keys);
            names.Sort(StringComparer.Ordinal);
        }

        return names;
    }

    /// <param name="Element">The type of the list's elements, for an input that reads the row; the default type otherwise.</param>
    /// <param name="Column">The column an input that reads the row is, read from its storage.</param>
    private readonly record struct Input(string Name, CompiledExpression Expression, ColumnType Element, ColumnRef? Column);

    private sealed class PipelineJoin(PipelineCall call, Input[] inputs, (OutputColumn Into, string From)[] columns) : Operator
    {
        public override async ValueTask ExecuteAsync(OperatorContext context)
        {
            var count = context.LiveRows.Length;
            if (count == 0)
            {
                return;
            }

            var memory = context.Memory;
            var rows = memory.Rent<int>(count); // the span of live rows does not outlive an await
            context.LiveRows.CopyTo(rows);
            var given = Given(context, rows.AsSpan(0, count));
            if (given is null)
            {
                return;
            }

            var result = await context.CallPipelineAsync(call, given).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                context.Fail(result.Error ?? $"pipeline '{call.PipelineId}' failed");
                return;
            }

            var returned = result.Columns;
            var from = new int[columns.Length];
            var into = new ColumnBuffer[columns.Length];
            for (var c = 0; c < columns.Length; c++)
            {
                from[c] = returned.IndexOf(columns[c].From);
                if (from[c] < 0)
                {
                    context.Fail($"pipeline '{call.PipelineId}' returned no column '{columns[c].From}'");
                    return;
                }

                into[c] = context.Output(columns[c].Into);
            }

            var table = context.Table;
            var keys = new EntityKeyIndex(table.KeyType, count, memory, scratch: true);
            try
            {
                for (var i = 0; i < count; i++)
                {
                    keys.TryAdd(table.GetKey(rows[i]), i);
                }

                var ids = returned.Ids;
                for (var r = 0; r < ids.Length; r++)
                {
                    if (ids[r].IsString != (table.KeyType == EntityKeyType.String) || !keys.TryGetValue(ids[r], out var sent))
                    {
                        continue; // a row of the pipeline's own
                    }

                    for (var c = 0; c < columns.Length; c++)
                    {
                        var value = returned.Column(from[c])[r];
                        if (!value.TryConvert(into[c].Type, out var converted) || !ColumnValues.TrySet(into[c], rows[sent], converted))
                        {
                            context.Fail($"column '{columns[c].From}' of pipeline '{call.PipelineId}' returned {value}, which '{columns[c].Into.Name}' ({columns[c].Into.Type}) cannot hold");
                            return;
                        }
                    }
                }
            }
            finally
            {
                keys.ReturnArrays();
            }
        }

        /// <summary>The inputs the call passes; null after failing the node, for a row without a value.</summary>
        private RequestInputs? Given(OperatorContext context, ReadOnlySpan<int> rows)
        {
            var given = new RequestInputs(inputs.Length);
            List<ColumnBuffer>? evaluated = null;
            foreach (var (name, expression, element, column) in inputs)
            {
                if (!expression.IsRowDependent)
                {
                    given.Set(name, expression.EvaluateScalar(context.EvalContext));
                    continue;
                }

                var values = column is { } c && context.Read(c) is { } storage ? storage : Evaluate(context, expression, rows, ref evaluated);
                if (List(element, values, rows, context.Memory) is not { } list)
                {
                    context.Fail($"input '{name}' ('{expression.Source}') has no value on a row, and a list has no missing elements");
                    return null;
                }

                given.Set(name, list);
            }

            return given;
        }

        /// <summary>Evaluates into the buffer of its type: a buffer holds an input's values only until they are copied
        /// into its list, so one of a type serves every input of that type.</summary>
        private static ColumnBuffer Evaluate(OperatorContext context, CompiledExpression expression, ReadOnlySpan<int> rows, ref List<ColumnBuffer>? evaluated)
        {
            var type = expression.ResultType.AsNullable();
            ColumnBuffer? values = null;
            foreach (var buffer in evaluated ??= [])
            {
                if (buffer.Type == type)
                {
                    values = buffer;
                    break;
                }
            }

            if (values is null)
            {
                values = ColumnBuffer.Create(type, Math.Max(1, context.Table.StorageCapacity), context.Memory);
                evaluated.Add(values);
            }

            expression.Evaluate(context.EvalContext, rows, values);
            return values;
        }

        private static ScalarValue? List(ColumnType element, ColumnBuffer values, ReadOnlySpan<int> rows, RequestMemory memory)
        {
            for (var i = 0; i < rows.Length; i++)
            {
                if (!values.IsValid(rows[i]))
                {
                    return null;
                }
            }

            switch (element.Kind)
            {
                case StorageKind.Bool:
                    var bools = new bool[rows.Length];
                    for (var i = 0; i < rows.Length; i++)
                    {
                        bools[i] = ColumnValues.Get(values, rows[i]).AsBool();
                    }

                    return ScalarValue.FromBoolList(bools);
                case StorageKind.Int32 or StorageKind.Int64:
                    var longs = new long[rows.Length];
                    for (var i = 0; i < rows.Length; i++)
                    {
                        longs[i] = ColumnValues.Get(values, rows[i]).AsInt64();
                    }

                    return ScalarValue.FromInt64List(longs);
                case StorageKind.Float32:
                    var floats = memory.RentScratch<float>(rows.Length);
                    for (var i = 0; i < rows.Length; i++)
                    {
                        floats[i] = (float)ColumnValues.Get(values, rows[i]).AsFloat64();
                    }

                    var list = ScalarValue.FromFloat32List(floats.AsSpan(0, rows.Length));
                    memory.ReturnScratch(floats);
                    return list;
                case StorageKind.Float64:
                    var doubles = new double[rows.Length];
                    for (var i = 0; i < rows.Length; i++)
                    {
                        doubles[i] = ColumnValues.Get(values, rows[i]).AsFloat64();
                    }

                    return ScalarValue.FromFloat64List(doubles);
                default:
                    var strings = new string[rows.Length];
                    for (var i = 0; i < rows.Length; i++)
                    {
                        strings[i] = ColumnValues.Get(values, rows[i]).AsString();
                    }

                    return ScalarValue.FromStringList(strings);
            }
        }
    }
}
