using StrataRec.Artifacts.Json;
using StrataRec.Core.Columns;
using StrataRec.Core.Diagnostics;
using StrataRec.Core.Keys;
using StrataRec.Core.Services;
using StrataRec.Core.Tables;
using StrataRec.Core.Types;
using StrataRec.Core.Values;
using StrataRec.Expressions;
using StrataRec.Features.Runtime;
using StrataRec.Pipeline.Execution;

namespace StrataRec.Pipeline.Operators.Standard;

/// <summary>Config of <c>ServiceSource@1</c>.</summary>
public sealed class ServiceSourceConfig
{
    /// <summary>The service to call, as the bindings name it (under <c>services</c>): it answers ids, each with a score.</summary>
    public required string Service { get; init; }

    /// <summary>
    /// Parameter holding the most ids to ask for, the call's limit; a map's leaf too, such as <c>recall_quotas.bm25</c>,
    /// so an experiment adds a source and its quota together. 0, or a parameter without a value, sends no call and
    /// appends no row.
    /// </summary>
    public required string LimitParam { get; init; }

    /// <summary>
    /// The values the call sends, its only inputs: value name → a request-level expression over <c>ctx.*</c> and
    /// <c>param.*</c>, such as <c>{ "user_embedding": "ctx.user.embedding" }</c> for a two-tower service. The node waits,
    /// within its budget, for the context features they read and for nothing else, so of several branches only the ones
    /// reading a slow feature wait for it. A feature that failed fails the node without a call; a degraded one degrades
    /// it; a missing value is sent as missing.
    /// </summary>
    public Dictionary<string, string>? Query { get; init; }

    /// <summary>
    /// A column for each appended row's 1-based position in the answer: <c>int64?</c> or <c>int32?</c> (undeclared:
    /// <c>int64?</c>). Rows the node did not append have no value in it.
    /// </summary>
    public string? RankCol { get; init; }

    /// <summary>
    /// A column for the score the service gave each appended row: <c>float64?</c> or <c>float32?</c> (undeclared:
    /// <c>float64?</c>). A NaN or ±∞ score is none: the column's default, or missing. Rows the node did not append have
    /// no value in it.
    /// </summary>
    public string? ScoreCol { get; init; }
}

/// <summary>
/// <c>ServiceSource@1</c> (RowSource): calls a service once and appends a row for each id it answers, in its order, after
/// the rows already there. An id the request has seen keeps its row, and an id answered twice is taken once. Fails when
/// the call fails, so <c>on_failure</c> decides whether the request goes on without them. As branches of
/// <c>ParallelSources@1</c>, several services are called at once.
/// </summary>
public sealed class ServiceSourceFactory : IOperatorFactory
{
    public OperatorDescriptor Descriptor { get; } = new("ServiceSource", 1, Effects.RowSource, typeof(ServiceSourceConfig),
        "Calls a service and appends a row for each id it answers, in its order.");

    public Operator? Compile(OperatorCompileContext context)
    {
        if (context.BindConfig<ServiceSourceConfig>() is not { } config)
        {
            return null;
        }

        var ok = context.TryParam(config.LimitParam, "/limit_param", out var limit, StorageKind.Int64);
        var service = context.Service(config.Service, "/service", IoRoles.Recall);
        ok &= service is not null;
        var query = CompileQuery(context, config.Query);
        ok &= config.Query is null || query is not null;
        var rank = config.RankCol is null ? null : TryWrite(context, config.RankCol, "/rank_col", ColumnType.Int64, "position");
        var score = config.ScoreCol is null ? null : TryWrite(context, config.ScoreCol, "/score_col", ColumnType.Float64, "score");
        ok &= (config.RankCol is null || rank is not null) && (config.ScoreCol is null || score is not null);
        return ok ? new ServiceSource(config.Service, service!, limit, query, rank, score) : null;
    }

    private static Query? CompileQuery(OperatorCompileContext context, Dictionary<string, string>? values)
    {
        if (values is null)
        {
            return null;
        }

        var names = new List<string>(values.Keys);
        names.Sort(StringComparer.Ordinal); // the order the service and a recording see, whatever the JSON's
        var types = new ColumnType[names.Count];
        var expressions = new CompiledExpression[names.Count];
        var ok = true;
        for (var v = 0; v < names.Count; v++)
        {
            var at = "/query/" + JsonPointer.Escape(names[v]);
            if (names[v].Length == 0)
            {
                context.Error(at, "SERVICE_QUERY_NAME", "A value of the query has an empty name.", "name each value as the service reads it, e.g. \"user_embedding\"");
                ok = false;
            }
            else if (context.CompileAwaitedExpression(values[names[v]], at) is { } expression)
            {
                expressions[v] = expression;
                types[v] = context.Schema.DeclaredType(expression);
            }
            else
            {
                ok = false;
            }
        }

        return ok ? new Query([.. names], types, expressions, context.AwaitedReadsOf(expressions)) : null;
    }

    private static OutputColumn? TryWrite(OperatorCompileContext context, string name, string at, ColumnType type, string what)
    {
        if (!context.TryWriteColumn(name, at, type.AsNullable(), out var column))
        {
            return null;
        }

        if (column.Type.IsList || !column.Type.Nullable || (type.IsInteger ? !column.Type.IsInteger : !column.Type.IsFloat))
        {
            var other = type.IsInteger ? "int32?" : "float32?";
            context.Error(at, "COLUMN_TYPE_MISMATCH",
                $"Column '{name}' is {column.Type}, but it gets the service's {what} only on the rows the node appends: it must be {type.AsNullable()} or {other}.",
                $"declare '{name}' as {type.AsNullable()} or {other}, or leave it undeclared");
            return null;
        }

        return column;
    }

    private sealed class Query(string[] names, ColumnType[] types, CompiledExpression[] expressions, AwaitedReads reads)
    {
        public AwaitedReads Reads { get; } = reads;

        /// <summary>The call's inputs, evaluated once their features are stored.</summary>
        public NamedInput[] Evaluate(OperatorContext context)
        {
            var inputs = new NamedInput[expressions.Length];
            for (var i = 0; i < expressions.Length; i++)
            {
                inputs[i] = ServiceInputs.Create(names[i], types[i], expressions[i].EvaluateScalar(context.EvalContext), context.Memory);
            }

            return inputs;
        }
    }

    private sealed class ServiceSource(string name, BoundService service, ParamRef limit, Query? query, OutputColumn? rank, OutputColumn? score) : Operator
    {
        public override int GetRowLimit(ReadOnlySpan<ScalarValue> parameters) => Limit(parameters[limit.Id]);

        private static int Limit(in ScalarValue value) => value.IsMissing ? 0 : (int)Math.Clamp(value.AsInt64(), 0, int.MaxValue);

        public override async ValueTask ExecuteAsync(OperatorContext context)
        {
            var most = Limit(context.Param(limit));
            if (most == 0)
            {
                return;
            }

            string? degraded = null;
            if (query is { Reads.IsEmpty: false })
            {
                var fill = default(FeatureFillResult);
                await context.WhenEachReadyAsync([query.Reads], (_, result) => fill = result).ConfigureAwait(false);
                if (fill.Failed)
                {
                    context.Fail($"not called: its query reads a context feature that failed ({fill.Error})");
                    return;
                }

                if (fill.State == FeatureState.Degraded)
                {
                    degraded = $"its query reads a degraded context feature ({fill.Error})";
                }
            }

            var response = new ServiceResponse(context.Memory, most);
            var call = new ServiceCall
            {
                Service = name,
                Inputs = query?.Evaluate(context) ?? [],
                Limit = most,
                RequestId = context.RequestId,
                Options = new ServiceCallOptions(Seed: context.Seed),
            };
            var status = await context.CallAsync(service, call, response).ConfigureAwait(false);
            if (!status.Succeeded)
            {
                context.Fail(status.Error ?? "the call failed");
                return;
            }

            if (OtherKeyType(response.Keys, context.Table.KeyType) is { } wrong)
            {
                context.Fail(wrong);
                return;
            }

            if (degraded is not null)
            {
                context.ReportDegraded(degraded);
            }

            Append(context, response);
        }

        private static string? OtherKeyType(ReadOnlySpan<EntityKey> keys, EntityKeyType keyType)
        {
            var strings = keyType == EntityKeyType.String;
            foreach (var key in keys)
            {
                if (key.IsString != strings)
                {
                    var id = key.IsString ? $"the string id '{key}'" : $"the int64 id {key}";
                    return $"answered {id}, but the pipeline's entity_key_type is {ExplainTargets.Name(keyType)}: answer ids of that type, or change entity_key_type";
                }
            }

            return null;
        }

        /// <summary>The answer's new ids, in its order, as far as the table has room, with their positions and scores.</summary>
        private void Append(OperatorContext context, ServiceResponse response)
        {
            var keys = response.Keys;
            var table = context.Table;
            var room = Math.Min(keys.Length, table.FreeRows);
            if (room == 0)
            {
                return;
            }

            var memory = context.Memory;
            var seen = new EntityKeyIndex(table.KeyType, room, memory, scratch: true);
            var positions = memory.RentScratch<int>(room);
            var stringIds = table.KeyType == EntityKeyType.String ? memory.RentScratch<string>(room) : null;
            try
            {
                for (var i = 0; i < keys.Length && seen.Count < room; i++)
                {
                    var key = keys[i];
                    if (table.ContainsKey(key) || !seen.TryAdd(key, seen.Count))
                    {
                        continue;
                    }

                    if (stringIds is not null)
                    {
                        stringIds[seen.Count - 1] = key.StringValue!;
                    }

                    positions[seen.Count - 1] = i;
                }

                var count = seen.Count;
                if (count == 0)
                {
                    return;
                }

                var first = stringIds is not null
                    ? context.AppendRows(new ArraySegment<string>(stringIds, 0, count))
                    : context.AppendRows(seen.Int64Keys);
                var scores = response.Scores;
                var rankColumn = rank is { } r ? context.Output(r) : null;
                var scoreColumn = score is { } s ? context.Output(s) : null;
                for (var i = 0; i < count; i++)
                {
                    var row = first + i;
                    var at = positions[i];
                    switch (rankColumn)
                    {
                        case ScalarColumn<long> longs: longs.Set(row, at + 1); break;
                        case ScalarColumn<int> ints: ints.Set(row, at + 1); break;
                    }

                    switch (scoreColumn)
                    {
                        case ScalarColumn<double> doubles: doubles.Set(row, scores[at]); break;
                        case ScalarColumn<float> floats: floats.Set(row, (float)scores[at]); break;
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
        }
    }
}
