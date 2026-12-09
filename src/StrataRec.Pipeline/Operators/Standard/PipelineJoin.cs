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
    /// <summary>
    /// The pipeline to call: one the engine serves, whose keys are of this pipeline's <c>entity_key_type</c>, or of the
    /// type of <c>key</c>.
    /// </summary>
    public required string Pipeline { get; init; }

    /// <summary>
    /// What the rows are matched by, when not by their own keys: a row-level expression of an integer or a string, the
    /// key of the called pipeline's rows, such as <c>col.item.author_id</c>. Each value is passed once, in the rank order
    /// of its first row; every row with the value gets what the pipeline returns for it. A row without a value is not
    /// passed and gets nothing.
    /// </summary>
    public string? Key { get; init; }

    /// <summary>
    /// The called pipeline's input that gets the values of <c>key</c>, as a list (<c>list&lt;int64&gt;</c> or
    /// <c>list&lt;string&gt;</c>, as its keys are), such as <c>"author_ids"</c>. Required with <c>key</c>, and only with it.
    /// </summary>
    public string? KeyInput { get; init; }

    /// <summary>
    /// Inputs to pass: the called pipeline's input name → an expression. One that reads the row (<c>col.*</c>) is passed
    /// as a list of its values on the rows the node works on, in rank order, such as
    /// <c>{ "ad_ids": "col.entity_id", "ad_bids": "col.bid ?? 0.0" }</c>; with <c>key</c>, one value for each value of
    /// <c>key</c>, the value on its first row. A list has no missing elements, so such an
    /// expression may not be missing, and is not a list itself. One that does not read the row is passed as its value,
    /// such as <c>{ "slot": "'feed'" }</c>. Every other input the called pipeline declares gets this request's input of
    /// the same name, when it has one.
    /// </summary>
    public Dictionary<string, string>? Inputs { get; init; }

    /// <summary>
    /// Columns to write: this pipeline's column (declared under <c>columns</c>, nullable) → the called pipeline's output
    /// column, such as <c>{ "ad.score": "score" }</c>. A row gets the value of the returned row with its key (its value of
    /// <c>key</c>); a row the pipeline does not return (it dropped the row, or returned fewer than it had) gets none.
    /// </summary>
    public required Dictionary<string, string> Columns { get; init; }
}

/// <summary>
/// <c>PipelineJoin@1</c> (ColumnWriter): calls another pipeline once for the rows the node works on, passing them as
/// list inputs (the called pipeline appends them, as <c>ListSource@1</c> does), and writes the output columns of the rows
/// it returns into the rows of the same keys, or of the same values of <c>key</c>. It adds no rows: a returned row of a
/// key the node does not have is ignored. No rows, no call. Fails when the call fails, so <c>on_failure</c> decides.
/// </summary>
public sealed class PipelineJoinFactory : IOperatorFactory
{
    public OperatorDescriptor Descriptor { get; } = new("PipelineJoin", 1, Effects.ColumnWriter, typeof(PipelineJoinConfig),
        "Passes the rows to another pipeline in one call and writes back the columns it returns for them, matched by the rows' keys or another key; adds no rows.");

    public Operator? Compile(OperatorCompileContext context)
    {
        var config = context.BindConfig<PipelineJoinConfig>();
        if (config is null || !TryKey(context, config, out var by) || !context.TryCallPipeline(config.Pipeline, "/pipeline", out var call))
        {
            return null;
        }

        var ok = context.CallReadsKeys(call, by is null ? "/pipeline" : "/key", by?.Type ?? context.Schema.KeyType);
        if (ok && by is not null)
        {
            ok = context.TryCallInput(call, by.Input, "/key_input", ColumnType.List(by.Type == EntityKeyType.String ? StorageKind.String : StorageKind.Int64), exact: true);
        }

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

        return ok ? new PipelineJoin(call, [.. inputs], [.. columns], by) : null;
    }

    /// <summary>The node's <c>key</c>, null for the rows' own; false after reporting an error.</summary>
    private static bool TryKey(OperatorCompileContext context, PipelineJoinConfig config, out Key? key)
    {
        key = null;
        if (config.Key is null && config.KeyInput is null)
        {
            return true;
        }

        if (config.KeyInput is null)
        {
            context.Error("/key", "PIPELINE_JOIN_CONFIG", "'key' needs 'key_input', the input of the called pipeline that gets its values.",
                $"add \"key_input\": the name of the list input of '{config.Pipeline}' that takes the keys of its rows");
            return false;
        }

        if (config.Key is null)
        {
            context.Error("/key_input", "PIPELINE_JOIN_CONFIG", "'key_input' gets the values of 'key', and there is no 'key'.",
                "add \"key\": what the rows are matched by, such as col.item.author_id; or remove 'key_input' and pass the rows' keys in 'inputs'");
            return false;
        }

        var expression = context.CompileExpression(config.Key, "/key", CompileOptions.Any);
        if (expression is null)
        {
            return false;
        }

        var type = context.Schema.DeclaredType(expression);
        if (type.IsList || type.Kind is not (StorageKind.Int32 or StorageKind.Int64 or StorageKind.String))
        {
            context.Error("/key", "PIPELINE_JOIN_CONFIG", $"'key' is {type}, and must be an integer or a string: the key of the called pipeline's rows.",
                "match the rows by an integer or string column, such as col.item.author_id");
            return false;
        }

        var column = expression.ColumnReference is { } symbol ? new ColumnRef(symbol.Id, symbol.FixedSlot, symbol.Type, symbol.Name) : (ColumnRef?)null;
        key = new Key(expression, column, type.Kind == StorageKind.String ? EntityKeyType.String : EntityKeyType.Int64, config.KeyInput);
        return true;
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

    /// <param name="Column">The column the key is, read from its storage.</param>
    /// <param name="Input">The input that gets its values.</param>
    private sealed record Key(CompiledExpression Expression, ColumnRef? Column, EntityKeyType Type, string Input);

    private sealed class PipelineJoin(PipelineCall call, Input[] inputs, (OutputColumn Into, string From)[] columns, Key? key) : Operator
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
            List<ColumnBuffer>? evaluated = null;
            int[]? entries = null; // with a key: the entry of each row's value, -1 for none
            var passed = count;
            var keys = default(ScalarValue);
            RequestInputs? given;
            if (key is null)
            {
                given = Given(context, rows.AsSpan(0, count), ref evaluated);
            }
            else
            {
                entries = memory.Rent<int>(count);
                var firsts = memory.RentScratch<int>(count);
                try
                {
                    passed = Group(context, key, rows.AsSpan(0, count), entries, firsts, ref evaluated, out keys);
                    given = passed == 0 ? null : Given(context, firsts.AsSpan(0, passed), ref evaluated);
                    given?.Set(key.Input, keys);
                }
                finally
                {
                    memory.ReturnScratch(firsts);
                }
            }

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
            var keyType = key?.Type ?? table.KeyType;
            var index = new EntityKeyIndex(keyType, passed, memory, scratch: true);
            var matched = memory.RentScratch<int>(passed);
            var next = entries is null ? null : memory.RentScratch<int>(count + passed); // the rows of an entry, chained from count + entry
            try
            {
                for (var e = 0; e < passed; e++)
                {
                    index.TryAdd(key is null ? table.GetKey(rows[e]) : keyType == EntityKeyType.String
                        ? EntityKey.FromString(keys.AsStringList()[e]) : EntityKey.FromInt64(keys.AsInt64List()[e]), e);
                    matched[e] = -1;
                }

                var ids = returned.Ids;
                for (var r = 0; r < ids.Length; r++)
                {
                    if (ids[r].IsString == (keyType == EntityKeyType.String) && index.TryGetValue(ids[r], out var e))
                    {
                        matched[e] = r; // a row of the pipeline's own otherwise
                    }
                }

                if (next is not null)
                {
                    next.AsSpan(count, passed).Fill(-1);
                    for (var i = count - 1; i >= 0; i--)
                    {
                        if (entries![i] >= 0)
                        {
                            next[i] = next[count + entries[i]];
                            next[count + entries[i]] = i;
                        }
                    }
                }

                for (var e = 0; e < passed; e++)
                {
                    var r = matched[e];
                    for (var c = 0; r >= 0 && c < columns.Length; c++)
                    {
                        // Converted once for all the rows of the entry: a list converts into a new array.
                        var value = returned.Column(from[c])[r];
                        var fits = value.TryConvert(into[c].Type, out var converted);
                        for (var i = next is null ? e : next[count + e]; fits && i >= 0; i = next is null ? -1 : next[i])
                        {
                            fits = ColumnValues.TrySet(into[c], rows[i], converted);
                        }

                        if (!fits)
                        {
                            context.Fail($"column '{columns[c].From}' of pipeline '{call.PipelineId}' returned {value}, which '{columns[c].Into.Name}' ({columns[c].Into.Type}) cannot hold");
                            return;
                        }
                    }
                }
            }
            finally
            {
                index.ReturnArrays();
                memory.ReturnScratch(matched);
                if (next is not null)
                {
                    memory.ReturnScratch(next);
                }
            }
        }

        /// <summary>
        /// Gives each row the entry of its value of the key, numbering the values in the rank order of their first rows,
        /// which <paramref name="firsts"/> gets; the values go to <paramref name="keys"/>. Returns how many there are.
        /// </summary>
        private static int Group(OperatorContext context, Key key, ReadOnlySpan<int> rows, int[] entries, int[] firsts, ref List<ColumnBuffer>? evaluated, out ScalarValue keys)
        {
            var values = key.Column is { } c && context.Read(c) is { } storage ? storage : Evaluate(context, key.Expression, rows, ref evaluated);
            var strings = key.Type == EntityKeyType.String;
            var index = new EntityKeyIndex(key.Type, rows.Length, context.Memory, scratch: true);
            try
            {
                for (var i = 0; i < rows.Length; i++)
                {
                    if (!values.IsValid(rows[i]))
                    {
                        entries[i] = -1;
                        continue;
                    }

                    var value = ColumnValues.Get(values, rows[i]);
                    var entry = strings ? index.GetOrAdd(value.AsString(), index.Count, out var added) : index.GetOrAdd(value.AsInt64(), index.Count, out added);
                    entries[i] = entry;
                    if (added)
                    {
                        firsts[entry] = rows[i];
                    }
                }

                keys = strings ? ScalarValue.FromStringList(index.StringKeys.ToArray()) : ScalarValue.FromInt64List(index.Int64Keys.ToArray());
                return index.Count;
            }
            finally
            {
                index.ReturnArrays();
            }
        }

        /// <summary>The inputs the call passes; null after failing the node, for a row without a value.</summary>
        private RequestInputs? Given(OperatorContext context, ReadOnlySpan<int> rows, ref List<ColumnBuffer>? evaluated)
        {
            var given = new RequestInputs(inputs.Length + 1);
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
