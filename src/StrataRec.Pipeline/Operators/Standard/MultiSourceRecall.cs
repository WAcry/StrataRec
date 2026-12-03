using System.Runtime.ExceptionServices;
using StrataRec.Artifacts.Json;
using StrataRec.Core.Columns;
using StrataRec.Core.Diagnostics;
using StrataRec.Core.Keys;
using StrataRec.Core.Memory;
using StrataRec.Core.Types;
using StrataRec.Core.Values;
using StrataRec.Expressions;
using StrataRec.Features.Runtime;
using StrataRec.Core.Services;

namespace StrataRec.Pipeline.Operators.Standard;

/// <summary>Config of <c>MultiSourceRecall@1</c>.</summary>
public sealed class MultiSourceRecallConfig
{
    /// <summary>Map parameter <c>source name → quota</c> (e.g. <c>recall_quotas</c>); a quota of 0 disables a source.</summary>
    public required string QuotasParam { get; init; }

    /// <summary>
    /// Merge order of sources: the listed ones first, then the others by name (all by name without it). Earlier sources
    /// win the primary source. An experiment adds a source by giving it a quota, and lists it here to move it ahead.
    /// </summary>
    public List<string>? SourceOrder { get; init; }

    /// <summary>
    /// Per source, the values its query sends, its call's only inputs: value name → a request-level
    /// expression over <c>ctx.*</c> and <c>param.*</c>, such as <c>{ "two_tower": { "user_embedding": "ctx.user.embedding" } }</c>
    /// for a two-tower service that needs the user's features to retrieve. A source waits for the context features its own
    /// query reads and for nothing else: one without a query starts at once, one reading the user's embedding as soon as
    /// it is stored (a derived feature as soon as it is computed), while the others run; sources whose features are stored
    /// together are sent in source order. The wait is within the node's budget. A source whose query reads a feature that
    /// failed is not called, as soon as that feature failed, and counts as a failed source; a degraded one degrades the
    /// node; a missing value is sent as missing.
    /// </summary>
    public Dictionary<string, Dictionary<string, string>>? Queries { get; init; }

    /// <summary>
    /// Per source, columns for what it answered about each row, missing on the rows it did not return: <c>rank</c>, the
    /// row's 1-based position in its answer (<c>int64?</c> or <c>int32?</c>), and <c>score</c>, the score it gave the row
    /// (<c>float64?</c> or <c>float32?</c>), e.g. <c>{ "bm25": { "rank": "recall.bm25_rank" }, "vector": { "rank":
    /// "recall.vector_rank" } }</c> for a reciprocal rank fusion of the two in an expression. Undeclared columns are
    /// written as <c>int64?</c> and <c>float64?</c>.
    /// </summary>
    public Dictionary<string, RecallSourceColumns>? SourceColumns { get; init; }
}

/// <summary>The columns of one source of <c>MultiSourceRecall@1</c> (<see cref="MultiSourceRecallConfig.SourceColumns"/>).</summary>
public sealed class RecallSourceColumns
{
    /// <summary>The row's 1-based position in the source's answer: <c>int64?</c> or <c>int32?</c>.</summary>
    public string? Rank { get; init; }

    /// <summary>The score the source gave the row: <c>float64?</c> or <c>float32?</c>.</summary>
    public string? Score { get; init; }
}

/// <summary>
/// <c>MultiSourceRecall@1</c> (RowSource): calls every source with a positive quota concurrently, merges results in the
/// declared source order (independent of arrival order), deduplicates by <c>entity_id</c> and appends the rows with
/// <c>recall.sources_mask</c>, <c>recall.best_rank</c>, <c>recall.best_score</c> and <c>recall.primary_source</c>.
/// Fails only if every called source fails; otherwise Degraded. Bit <c>i</c> of the mask is the <c>i</c>-th source in
/// merge order among those the request has a quota for (0 included): a source only an experiment's arm gives a quota
/// has none without that arm, and takes no bit there.
/// </summary>
/// <remarks>
/// A source sees only what its call sends: when the node gives it a query
/// (<see cref="MultiSourceRecallConfig.Queries"/>), the query's values, evaluated from the request's context (a
/// two-tower service the user's embedding or features, a request field such as <c>ctx.request.region</c>); without one,
/// no inputs. The features a query reads are not filled before the node runs: each source with a query is sent once its
/// own features are stored, so the sources without one start at once and a slow user feature delays only the sources
/// that read it. A source whose query reads a feature that failed is not sent, and counts as a failed source.
/// </remarks>
public sealed class MultiSourceRecallFactory : IOperatorFactory
{
    public OperatorDescriptor Descriptor { get; } = new("MultiSourceRecall", 1, Effects.RowSource, typeof(MultiSourceRecallConfig),
        "Concurrent multi-source retrieval with deterministic merge and entity_id dedup.");

    public Operator? Compile(OperatorCompileContext context)
    {
        // The recall columns are the same whatever the config says: declared first, the nodes that read them compile on
        // when something below is wrong (a misspelled source, an unbound one), instead of reporting them unknown.
        var declared = TryWrite(context, "recall.sources_mask", ColumnType.Int64, out var mask)
            & TryWrite(context, "recall.best_rank", ColumnType.Int64, out var bestRank)
            & TryWrite(context, "recall.best_score", ColumnType.Float64, out var bestScore)
            & TryWrite(context, "recall.primary_source", ColumnType.String, out var primary);
        var config = context.BindConfig<MultiSourceRecallConfig>();
        if (config is null)
        {
            return null;
        }

        var leaves = context.MapParam(config.QuotasParam, "/quotas_param", StorageKind.Int64);
        if (leaves.Count == 0)
        {
            return null;
        }

        var prefix = config.QuotasParam.Length + 1;
        var byName = new Dictionary<string, ParamRef>(StringComparer.Ordinal);
        foreach (var leaf in leaves)
        {
            byName[leaf.Name[prefix..]] = leaf;
        }

        var names = new List<string>();
        if (config.SourceOrder is not null)
        {
            for (var i = 0; i < config.SourceOrder.Count; i++)
            {
                var name = config.SourceOrder[i];
                if (!byName.ContainsKey(name))
                {
                    context.Error($"/source_order/{i}", "RECALL_UNKNOWN_SOURCE", $"'{name}' has no entry in parameter '{config.QuotasParam}'.",
                        Spelling.DidYouMean(name, byName.Keys) ?? $"give it a quota in '{config.QuotasParam}', or remove it from source_order");
                    return null;
                }

                if (names.Contains(name))
                {
                    context.Error($"/source_order/{i}", "RECALL_SOURCE_ORDER", $"'{name}' is listed twice in source_order.", "list each source once");
                    return null;
                }

                if (!context.TryParam(byName[name].Name, $"/source_order/{i}", out _))
                {
                    return null;
                }

                names.Add(name);
            }
        }

        var unlisted = new List<string>();
        foreach (var name in byName.Keys)
        {
            if (!names.Contains(name))
            {
                unlisted.Add(name);
            }
        }

        unlisted.Sort(StringComparer.Ordinal);
        names.AddRange(unlisted);

        if (names.Count > 64)
        {
            context.Error("/quotas_param", "RECALL_TOO_MANY_SOURCES",
                $"'{config.QuotasParam}' has {names.Count} sources with the ones experiments add, and at most 64 are supported (recall.sources_mask is an int64 bitmask).",
                "every source an arm gives a quota counts, even when those arms are never assigned together: give fewer sources a quota");
            return null;
        }

        var sources = new SourceEntry[names.Count];
        var unbound = false;
        for (var i = 0; i < names.Count; i++)
        {
            var bound = context.Service(names[i], "/quotas_param", IoRoles.Recall);
            if (bound is null)
            {
                unbound = true;
                continue;
            }

            sources[i] = new SourceEntry(names[i], bound, byName[names[i]]);
        }

        if (!CompileQueries(context, config, byName, sources) | !CompileSourceColumns(context, config, byName, sources) || !declared || unbound)
        {
            return null;
        }

        return new MultiSourceRecall(sources, mask, bestRank, bestScore, primary);
    }

    private static bool CompileQueries(
        OperatorCompileContext context, MultiSourceRecallConfig config, Dictionary<string, ParamRef> quotas, SourceEntry[] sources)
    {
        if (config.Queries is null)
        {
            return true;
        }

        var ok = true;
        foreach (var (name, values) in config.Queries)
        {
            var at = "/queries/" + JsonPointer.Escape(name);
            var index = -1;
            for (var i = 0; i < sources.Length; i++)
            {
                if (sources[i] is not null && sources[i].Name == name)
                {
                    index = i;
                }
            }

            if (index < 0)
            {
                // Not a source of the quotas, or one that could not be bound (reported already).
                if (!quotas.ContainsKey(name))
                {
                    context.Error(at, "RECALL_UNKNOWN_SOURCE", $"'{name}' has a query but no entry in parameter '{config.QuotasParam}'.",
                        Spelling.DidYouMean(name, quotas.Keys) ?? $"give it a quota in '{config.QuotasParam}', or remove its query");
                }

                ok = false;
                continue;
            }

            var names = new List<string>(values.Keys);
            names.Sort(StringComparer.Ordinal); // the order the source and a recording see, whatever the JSON's
            var types = new ColumnType[names.Count];
            var expressions = new CompiledExpression[names.Count];
            var compiled = true;
            for (var v = 0; v < names.Count; v++)
            {
                if (names[v].Length == 0)
                {
                    context.Error(at + "/", "RECALL_QUERY_NAME", $"A value of the query of '{name}' has an empty name.",
                        "name each value as the source reads it, e.g. \"user_embedding\"");
                    compiled = false;
                    continue;
                }

                if (context.CompileAwaitedExpression(values[names[v]], at + "/" + JsonPointer.Escape(names[v])) is { } expression)
                {
                    expressions[v] = expression;
                    types[v] = context.Schema.DeclaredType(expression);
                }
                else
                {
                    compiled = false;
                }
            }

            if (!compiled)
            {
                ok = false;
                continue;
            }

            sources[index] = sources[index] with { Query = new SourceQuery([.. names], types, expressions, context.AwaitedReadsOf(expressions)) };
        }

        return ok;
    }

    private static bool CompileSourceColumns(
        OperatorCompileContext context, MultiSourceRecallConfig config, Dictionary<string, ParamRef> quotas, SourceEntry[] sources)
    {
        if (config.SourceColumns is null)
        {
            return true;
        }

        var ok = true;
        foreach (var (name, columns) in config.SourceColumns)
        {
            var at = "/source_columns/" + JsonPointer.Escape(name);
            var index = Array.FindIndex(sources, source => source is not null && source.Name == name);
            if (index < 0)
            {
                if (!quotas.ContainsKey(name))
                {
                    context.Error(at, "RECALL_UNKNOWN_SOURCE", $"'{name}' has columns but no entry in parameter '{config.QuotasParam}'.",
                        Spelling.DidYouMean(name, quotas.Keys) ?? $"give it a quota in '{config.QuotasParam}', or remove its columns");
                }

                ok = false;
                continue;
            }

            if (columns.Rank is null && columns.Score is null)
            {
                context.Error(at, "RECALL_SOURCE_COLUMNS", $"Source '{name}' names no column.",
                    "give \"rank\", \"score\" or both, e.g. { \"rank\": \"recall." + name + "_rank\" }");
                ok = false;
                continue;
            }

            OutputColumn? rank = null;
            OutputColumn? score = null;
            if (columns.Rank is not null)
            {
                rank = TryWriteSourceColumn(context, columns.Rank, at + "/rank", ColumnType.Int64, "position");
                ok &= rank is not null;
            }

            if (columns.Score is not null)
            {
                score = TryWriteSourceColumn(context, columns.Score, at + "/score", ColumnType.Float64, "score");
                ok &= score is not null;
            }

            sources[index] = sources[index] with { Rank = rank, Score = score };
        }

        return ok;
    }

    private static OutputColumn? TryWriteSourceColumn(OperatorCompileContext context, string name, string at, ColumnType type, string what)
    {
        if (!context.TryWriteColumn(name, at, type.AsNullable(), out var column))
        {
            return null;
        }

        if (column.Type.IsList || !column.Type.Nullable || (type.IsInteger ? !column.Type.IsInteger : !column.Type.IsFloat))
        {
            var other = type.IsInteger ? "int32?" : "float32?";
            context.Error(at, "COLUMN_TYPE_MISMATCH",
                $"Column '{name}' is {column.Type}, but it gets the source's {what} only on the rows the source returned: it must be {type.AsNullable()} or {other}.",
                $"declare '{name}' as {type.AsNullable()} or {other}, or leave it undeclared");
            return null;
        }

        return column;
    }

    private static bool TryWrite(OperatorCompileContext context, string name, ColumnType type, out OutputColumn column)
    {
        if (!context.TryWriteColumn(name, string.Empty, type, out column))
        {
            return false;
        }

        if (column.Type.Kind == type.Kind)
        {
            return true;
        }

        context.Error(string.Empty, "COLUMN_TYPE_MISMATCH", $"{context.Descriptor.Id} writes '{name}' as {type}, but it is declared as {column.Type}.",
            $"declare it as {type} or {type.AsNullable()}, or leave it undeclared");
        return false;
    }

    private sealed record SourceEntry(string Name, BoundService Service, ParamRef Quota)
    {
        public SourceQuery? Query { get; init; }

        public OutputColumn? Rank { get; init; }

        public OutputColumn? Score { get; init; }
    }

    private sealed class SourceQuery(string[] names, ColumnType[] types, CompiledExpression[] expressions, AwaitedReads reads)
    {
        public AwaitedReads Reads { get; } = reads;

        /// <summary>
        /// The inputs of one call: its values, evaluated once their features are stored, on the operator's flow.
        /// </summary>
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

    private sealed class MultiSourceRecall(SourceEntry[] sources, OutputColumn mask, OutputColumn bestRank, OutputColumn bestScore, OutputColumn primary) : Operator
    {
        public override int GetRowLimit(ReadOnlySpan<ScalarValue> parameters)
        {
            long total = 0;
            foreach (var s in sources)
            {
                var quota = parameters[s.Quota.Id];
                total += quota.IsMissing ? 0 : Math.Clamp(quota.AsInt64(), 0, int.MaxValue); // 64 terms of at most 2^31: no overflow
            }

            return (int)Math.Min(total, int.MaxValue);
        }

        public override async ValueTask ExecuteAsync(OperatorContext context)
        {
            var calls = new Task<ServiceStatus>?[sources.Length];
            var buffers = new ServiceResponse?[sources.Length];
            var bits = context.Memory.Rent<int>(sources.Length);
            string?[]? refused = null; // per source: why it was not sent (its query read a feature that failed)
            string?[]? degraded = null; // per source: the degraded feature its query read
            ExceptionDispatchInfo? stopped = null;
            try
            {
                var bit = 0;
                List<int>? waiting = null;
                for (var i = 0; i < sources.Length; i++)
                {
                    var quotaValue = context.Param(sources[i].Quota);
                    bits[i] = quotaValue.IsMissing ? -1 : bit++;
                    var quota = quotaValue.IsMissing ? 0 : (int)Math.Clamp(quotaValue.AsInt64(), 0, int.MaxValue);
                    if (quota == 0)
                    {
                        continue;
                    }

                    buffers[i] = new ServiceResponse(context.Memory, quota);
                    if (sources[i].Query is { Reads.IsEmpty: false })
                    {
                        (waiting ??= new List<int>()).Add(i);
                        continue;
                    }

                    calls[i] = Send(context, sources[i], buffers[i]!);
                }

                if (waiting is not null)
                {
                    List<int> order = waiting;
                    var notSent = refused = new string?[sources.Length];
                    var weak = degraded = new string?[sources.Length];
                    var reads = new AwaitedReads[order.Count];
                    for (var w = 0; w < reads.Length; w++)
                    {
                        reads[w] = sources[order[w]].Query!.Reads;
                    }

                    await context.WhenEachReadyAsync(reads, (w, fill) => SendWith(context, order[w], fill, calls, buffers, notSent, weak))
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // The node's budget or the caller while sources waited, or a defect: the sources not sent yet are not sent,
                // and the ones sent are awaited below, so every call is recorded before the node's outcome is.
                stopped = ExceptionDispatchInfo.Capture(ex);
            }

            var attempted = 0;
            List<string>? failed = null;
            OperationCanceledException? cutOff = null;
            for (var i = 0; i < calls.Length; i++)
            {
                if (refused?[i] is { } reason)
                {
                    attempted++;
                    (failed ??= new List<string>()).Add($"{sources[i].Name}: {reason}");
                    continue;
                }

                if (calls[i] is null)
                {
                    continue;
                }

                attempted++;
                ServiceStatus status;
                try
                {
                    status = await calls[i]!.ConfigureAwait(false);
                }
                catch (OperationCanceledException ex)
                {
                    // The node's budget or the caller: every call is cut off by the same bound, so the others end at once.
                    // Waiting for them keeps every call recorded before the node's outcome is.
                    cutOff ??= ex;
                    buffers[i] = null;
                    continue;
                }
                catch (Exception ex)
                {
                    stopped ??= ExceptionDispatchInfo.Capture(ex);
                    buffers[i] = null;
                    continue;
                }

                if (!status.Succeeded)
                {
                    // Failed or timed out: its buffer is never read (an abandoned source may still be writing it).
                    (failed ??= new List<string>()).Add($"{sources[i].Name}: {status.Error}");
                    buffers[i] = null;
                }
            }

            if (cutOff is not null)
            {
                ExceptionDispatchInfo.Throw(cutOff);
            }

            stopped?.Throw();
            if (failed is not null && failed.Count == attempted)
            {
                context.Fail("every recall source failed (" + string.Join("; ", failed) + ")");
                return;
            }

            if (failed is not null)
            {
                context.ReportDegraded("recall sources failed: " + string.Join("; ", failed));
            }
            else if (degraded is not null && First(degraded) is { } first)
            {
                context.ReportDegraded(first);
            }

            Merge(context, buffers, bits);
        }

        private void SendWith(
            OperatorContext context, int i, FeatureFillResult fill, Task<ServiceStatus>?[] calls, ServiceResponse?[] buffers,
            string?[] refused, string?[] degraded)
        {
            if (fill.Failed)
            {
                refused[i] = $"its query reads a context feature that failed ({fill.Error})";
                buffers[i] = null;
                return;
            }

            if (fill.State == FeatureState.Degraded)
            {
                degraded[i] = $"the query of recall source '{sources[i].Name}' reads a degraded context feature ({fill.Error})";
            }

            calls[i] = Send(context, sources[i], buffers[i]!);
        }

        private static Task<ServiceStatus> Send(OperatorContext context, SourceEntry source, ServiceResponse response)
        {
            var call = new ServiceCall
            {
                Service = source.Name,
                Inputs = source.Query?.Evaluate(context) ?? [],
                Limit = response.Limit,
                RequestId = context.RequestId,
                Options = new ServiceCallOptions(Seed: context.Seed),
            };
            return context.CallAsync(source.Service, call, response);
        }

        private static string? First(string?[] reasons)
        {
            foreach (var reason in reasons)
            {
                if (reason is not null)
                {
                    return reason;
                }
            }

            return null;
        }

        /// <summary>
        /// Merges the buffers in source order: the first occurrence of a key fixes its position and primary source;
        /// later ones add their source bit, the best (lowest) rank and the best score. A source stops contributing at
        /// its first new key that no longer fits in the table.
        /// </summary>
        private void Merge(OperatorContext context, ServiceResponse?[] sinks, int[] bits)
        {
            var table = context.Table;
            var memory = context.Memory;
            var stringKeys = table.KeyType == EntityKeyType.String;
            var freeRows = table.FreeRows;
            long total = 0;
            foreach (var sink in sinks)
            {
                total += sink?.Count ?? 0;
            }

            var capacity = (int)Math.Min(total, freeRows);
            if (capacity == 0)
            {
                return;
            }

            // Everything here is over when the rows are appended and their values written (AppendRows copies the keys).
            var index = new EntityKeyIndex(table.KeyType, capacity, memory, scratch: true);
            var masks = memory.RentScratch<long>(capacity);
            var ranks = memory.RentScratch<long>(capacity);
            var scores = memory.RentScratch<double>(capacity);
            var primaries = memory.RentScratch<int>(capacity);
            Span<int> answered = stackalloc int[sources.Length]; // at most 64: checked at compile time
            var perSource = PerSource(memory, capacity, answered);
            string[]? ids = null;
            try
            {
                for (var s = 0; s < sinks.Length; s++)
                {
                    var sink = sinks[s];
                    if (sink is null)
                    {
                        continue;
                    }

                    var sinkKeys = sink.Keys;
                    var sinkScores = sink.Scores;
                    for (var r = 0; r < sinkKeys.Length; r++)
                    {
                        var key = sinkKeys[r];
                        if (key.IsString != stringKeys || table.ContainsKey(key))
                        {
                            continue;
                        }

                        int at;
                        var added = false;
                        if (index.Count >= freeRows)
                        {
                            if (!index.TryGetValue(key, out at))
                            {
                                break;
                            }
                        }
                        else
                        {
                            at = index.GetOrAdd(key, index.Count, out added);
                        }

                        if (added)
                        {
                            masks[at] = 1L << bits[s];
                            ranks[at] = r + 1;
                            scores[at] = sinkScores[r];
                            primaries[at] = s;
                        }
                        else
                        {
                            masks[at] |= 1L << bits[s];
                            ranks[at] = Math.Min(ranks[at], r + 1);
                            scores[at] = Math.Max(scores[at], sinkScores[r]);
                        }

                        if (answered[s] >= 0)
                        {
                            perSource.Note(answered[s], at, r, sinkScores[r]);
                        }
                    }
                }

                var count = index.Count;
                if (count == 0)
                {
                    return;
                }

                int first;
                if (stringKeys)
                {
                    ids = memory.RentScratch<string>(count);
                    index.StringKeys.CopyTo(ids);
                    first = context.AppendRows(new ArraySegment<string>(ids, 0, count));
                }
                else
                {
                    first = context.AppendRows(index.Int64Keys);
                }

                // The appended rows are consecutive: values are written row by row, their validity once for the whole range
                // (a bit set per row and column would wait on the store to the same word before it).
                var maskColumn = (ScalarColumn<long>)context.Output(mask);
                var rankColumn = (ScalarColumn<long>)context.Output(bestRank);
                var scoreColumn = (ScalarColumn<double>)context.Output(bestScore);
                var primaryColumn = (StringColumn)context.Output(primary);
                var maskValues = maskColumn.Values;
                var rankValues = rankColumn.Values;
                var scoreValues = scoreColumn.Values;
                var primaryValues = primaryColumn.Values;
                for (var i = 0; i < count; i++)
                {
                    var row = first + i;
                    maskValues[row] = masks[i];
                    rankValues[row] = ranks[i];
                    scoreValues[row] = scores[i];
                    primaryValues[row] = sources[primaries[i]].Name;
                }

                maskColumn.SetValid(first, count);
                rankColumn.SetValid(first, count);
                scoreColumn.SetValid(first, count);
                primaryColumn.SetValid(first, count);
                for (var s = 0; s < sources.Length; s++)
                {
                    if (answered[s] >= 0)
                    {
                        perSource.Write(context, answered[s], sources[s], first, count);
                    }
                }
            }
            finally
            {
                perSource.Return(memory);
                index.ReturnArrays();
                memory.ReturnScratch(masks);
                memory.ReturnScratch(ranks);
                memory.ReturnScratch(scores);
                memory.ReturnScratch(primaries);
                if (ids is not null)
                {
                    memory.ReturnScratch(ids);
                }
            }
        }

        /// <summary>The answers of the sources with columns: <paramref name="slots"/> gets each source's slot, or -1.</summary>
        private SourceAnswers PerSource(RequestMemory memory, int capacity, Span<int> slots)
        {
            var count = 0;
            for (var s = 0; s < sources.Length; s++)
            {
                slots[s] = sources[s].Rank is null && sources[s].Score is null ? -1 : count++;
            }

            return new SourceAnswers(memory, count, capacity);
        }
    }

    /// <summary>
    /// Per source with columns, its 1-based position (0: not returned) and score for each merged key; a key the source
    /// returned twice keeps its first answer.
    /// </summary>
    private readonly struct SourceAnswers
    {
        private readonly int _capacity;
        private readonly long[]? _ranks;
        private readonly double[]? _scores;

        public SourceAnswers(RequestMemory memory, int sources, int capacity)
        {
            _capacity = capacity;
            if (sources > 0)
            {
                _ranks = memory.RentScratch<long>(sources * capacity);
                _ranks.AsSpan(0, sources * capacity).Clear();
                _scores = memory.RentScratch<double>(sources * capacity);
            }
        }

        public void Note(int slot, int at, int position, double score)
        {
            ref var rank = ref _ranks![(slot * _capacity) + at];
            if (rank == 0)
            {
                rank = position + 1;
                _scores![(slot * _capacity) + at] = score;
            }
        }

        public void Write(OperatorContext context, int slot, SourceEntry source, int first, int count)
        {
            var ranks = _ranks.AsSpan(slot * _capacity, count);
            var scores = _scores.AsSpan(slot * _capacity, count);
            var rankColumn = source.Rank is { } r ? context.Output(r) : null;
            var scoreColumn = source.Score is { } c ? context.Output(c) : null;
            for (var i = 0; i < count; i++)
            {
                if (ranks[i] == 0)
                {
                    continue;
                }

                switch (rankColumn)
                {
                    case ScalarColumn<long> longs: longs.Set(first + i, ranks[i]); break;
                    case ScalarColumn<int> ints: ints.Set(first + i, (int)ranks[i]); break;
                }

                switch (scoreColumn)
                {
                    case ScalarColumn<double> doubles: doubles.Set(first + i, scores[i]); break;
                    case ScalarColumn<float> floats: floats.Set(first + i, (float)scores[i]); break;
                }
            }
        }

        public void Return(RequestMemory memory)
        {
            if (_ranks is not null)
            {
                memory.ReturnScratch(_ranks);
                memory.ReturnScratch(_scores!);
            }
        }
    }
}
