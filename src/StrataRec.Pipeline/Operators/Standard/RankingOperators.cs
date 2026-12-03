using System.Numerics;
using System.Numerics.Tensors;
using StrataRec.Core.Columns;
using StrataRec.Core.Memory;
using StrataRec.Core.Types;
using StrataRec.Core.Values;

namespace StrataRec.Pipeline.Operators.Standard;

/// <summary>Config of <c>TopK@1</c>.</summary>
public sealed class TopKConfig
{
    /// <summary>Numeric column to rank by.</summary>
    public required string ScoreCol { get; init; }

    /// <summary>Fixed number of rows to keep; use <see cref="KParam"/> to make it tunable.</summary>
    public int? K { get; init; }

    /// <summary>int64 parameter holding k.</summary>
    public string? KParam { get; init; }

    /// <summary>Rank lower scores first.</summary>
    public bool Ascending { get; init; }
}

/// <summary>
/// <c>TopK@1</c>: sorts by a score (missing last, ties by <c>entity_id</c>) and keeps the best k (RowOrder + RowFilter).
/// </summary>
public sealed class TopKFactory : IOperatorFactory
{
    public OperatorDescriptor Descriptor { get; } = new("TopK", 1, Effects.RowOrder | Effects.RowFilter, typeof(TopKConfig),
        "Sorts rows by a score column (missing last, ties by entity_id) and keeps the first k.");

    public Operator? Compile(OperatorCompileContext context)
    {
        var config = context.BindConfig<TopKConfig>();
        if (config is null || !context.TryReadColumn(config.ScoreCol, "/score_col", out var score))
        {
            return null;
        }

        if (!score.Type.IsNumeric)
        {
            context.Error("/score_col", "COLUMN_TYPE_MISMATCH", $"Score column '{config.ScoreCol}' must be numeric, not {score.Type}.",
                "sort by a numeric column, e.g. \"score_col\": \"score.final\"");
            return null;
        }

        if ((config.K is null) == (config.KParam is null))
        {
            context.Error(string.Empty, "TOPK_K", "Set exactly one of 'k' and 'k_param'.",
                "give \"k\": <count>, or \"k_param\": \"<an int64 parameter>\" for a count experiments can change");
            return null;
        }

        ParamRef? kParam = null;
        if (config.KParam is not null)
        {
            if (!context.TryParam(config.KParam, "/k_param", out var p, StorageKind.Int64))
            {
                return null;
            }

            kParam = p;
        }
        else if (config.K < 0)
        {
            context.Error("/k", "TOPK_K", $"k is {config.K}; the number of rows to keep is not negative.", "give the count to keep; 0 keeps none");
            return null;
        }

        return new TopK(score, config.K ?? 0, kParam, config.Ascending);
    }

    private sealed class TopK(ColumnRef score, int fixedK, ParamRef? kParam, bool ascending) : Operator, IExplainableOperator
    {
        private int K(ScalarValue parameter) => kParam is null ? fixedK : parameter.IsMissing ? 0 : (int)Math.Clamp(parameter.AsInt64(), 0, int.MaxValue);

        public void Explain(ExplainContext context)
        {
            var k = K(kParam is { } p ? context.Param(p) : default);
            var keys = context.Read(score);
            var live = context.LiveRows;
            var last = live.Length > 0 && keys is not null ? live[^1] : -1;
            var lastKey = last >= 0 ? ColumnValues.Get(keys!, last) : ScalarValue.Missing;
            ulong lastSortKey = 0;
            var lastPresent = last >= 0 && RowRanking.TryGetSortKey(keys!, last, out lastSortKey);
            for (var t = 0; t < context.Count; t++)
            {
                if (!context.WasAlive(t))
                {
                    continue;
                }

                var row = context.Row(t);
                var key = keys is null ? ScalarValue.Missing : ColumnValues.Get(keys, row);
                context.Term(t, "k", ScalarValue.FromInt64(k));
                context.Term(t, "key", key);
                context.Term(t, "last_kept_key", lastKey);
                if (context.IsAlive(t))
                {
                    context.Reason(t, $"kept: {score.Name} {key} ranks {context.Rank(t)} of the {live.Length} kept (k = {k})");
                    continue;
                }

                ulong sortKey = 0;
                var present = keys is not null && RowRanking.TryGetSortKey(keys, row, out sortKey);
                context.Reason(t, (present, lastPresent) switch
                {
                    _ when k == 0 => "cut: k = 0 keeps no row",
                    (false, _) => $"cut: no {score.Name} (missing or NaN ranks last; k = {k})",
                    (true, true) when sortKey == lastSortKey =>
                        $"cut: {score.Name} {key} ties the last kept row's; ties go by entity_id ascending (k = {k})",
                    _ => $"cut: {score.Name} {key} ranks after the last kept {lastKey} (k = {k})",
                });
            }
        }

        public override ValueTask ExecuteAsync(OperatorContext context)
        {
            var k = K(kParam is { } p ? context.Param(p) : default);
            var live = context.LiveRows;
            var rows = context.Memory.RentScratch<int>(Math.Max(1, live.Length));
            live.CopyTo(rows);
            var span = rows.AsSpan(0, live.Length);
            RowRanking.SelectTop(span, context.Read(score), context.Table, k, ascending, context.Memory);
            context.SetOrder(span[..Math.Min(k, span.Length)]); // copied
            context.Memory.ReturnScratch(rows);
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Config of <c>MmrDiversifier@1</c>.</summary>
public sealed class MmrDiversifierConfig
{
    public required string ScoreCol { get; init; }

    /// <summary>A fixed-length float list column (<c>list&lt;float32,N&gt;</c> or <c>list&lt;float64,N&gt;</c>), such as an
    /// item embedding; rows without one have zero similarity to everything.</summary>
    public required string EmbeddingCol { get; init; }

    /// <summary>Relevance weight λ in [0, 1]; use <see cref="LambdaParam"/> to make it tunable.</summary>
    public double? Lambda { get; init; }

    /// <summary>A float64 parameter for λ, declared with a min and a max within [0, 1].</summary>
    public string? LambdaParam { get; init; }

    /// <summary>Number of leading ranks to rerank; later rows keep their order. Default 50.</summary>
    public int Window { get; init; } = 50;
}

/// <summary>
/// <c>MmrDiversifier@1</c>: maximal marginal relevance rerank of the top <c>window</c> rows (RowOrder):
/// repeatedly picks <c>argmax λ·score − (1−λ)·max cosine(selected)</c>.
/// </summary>
/// <remarks>
/// The formula is real-valued, so scores are read as float64: int64 scores beyond 2^53 lose their last bits here, unlike
/// in <c>TopK@1</c>, which compares them exactly. Equal values keep their incoming rank order.
/// </remarks>
public sealed class MmrDiversifierFactory : IOperatorFactory
{
    public OperatorDescriptor Descriptor { get; } = new("MmrDiversifier", 1, Effects.RowOrder, typeof(MmrDiversifierConfig),
        "Maximal marginal relevance rerank of the leading rows using an embedding column.");

    public Operator? Compile(OperatorCompileContext context)
    {
        var config = context.BindConfig<MmrDiversifierConfig>();
        if (config is null
            || !context.TryReadColumn(config.ScoreCol, "/score_col", out var score)
            || !context.TryReadColumn(config.EmbeddingCol, "/embedding_col", out var embedding))
        {
            return null;
        }

        if (!score.Type.IsNumeric)
        {
            context.Error("/score_col", "COLUMN_TYPE_MISMATCH", $"Score column '{config.ScoreCol}' must be numeric, not {score.Type}.",
                "use the score the rows are ranked by, e.g. \"score_col\": \"score.final\"");
            return null;
        }

        // The similarity pairs rows element by element, so every row must have the same length, which only a declared
        // length guarantees: a list of any length would make a row of another length a silent zero similarity.
        if (!embedding.Type.IsList || embedding.Type.Element is not (StorageKind.Float32 or StorageKind.Float64))
        {
            context.Error("/embedding_col", "COLUMN_TYPE_MISMATCH",
                $"Embedding column '{config.EmbeddingCol}' must be a fixed-length float list (list<float32,N> or list<float64,N>), not {embedding.Type}.",
                "use an embedding column such as an item embedding from the catalog, declared e.g. list<float32,64>");
            return null;
        }

        if (!embedding.Type.IsFixedLength)
        {
            context.Error("/embedding_col", "COLUMN_TYPE_MISMATCH",
                $"Embedding column '{config.EmbeddingCol}' is {embedding.Type}, a list of any length: MMR compares rows' embeddings element by element, so their length must be declared.",
                $"declare the column with its length, e.g. {ColumnType.List(embedding.Type.Element, embedding.Type.Nullable, 64)}");
            return null;
        }

        if ((config.Lambda is null) == (config.LambdaParam is null))
        {
            context.Error(string.Empty, "MMR_LAMBDA", "Set exactly one of 'lambda' and 'lambda_param'.",
                "give \"lambda\": <0 to 1>, or \"lambda_param\": \"<a float64 parameter>\" for a value experiments can change");
            return null;
        }

        if (config.Lambda is { } fixedLambda && !(fixedLambda >= 0 && fixedLambda <= 1))
        {
            context.Error("/lambda", "MMR_LAMBDA", $"lambda must be between 0 and 1, got {fixedLambda}.", "1 ranks by score alone, 0 by diversity alone");
            return null;
        }

        ParamRef? lambdaParam = null;
        if (config.LambdaParam is not null)
        {
            if (!context.TryParam(config.LambdaParam, "/lambda_param", out var p, StorageKind.Float64, within: (0, 1)))
            {
                return null;
            }

            lambdaParam = p;
        }

        if (config.Window < 1)
        {
            context.Error("/window", "MMR_WINDOW", "window must be at least 1.");
            return null;
        }

        return new MmrDiversifier(score, embedding, config.Lambda ?? 0, lambdaParam, config.Window);
    }

    /// <param name="relevance">Each row's score; negative infinity for a row without one.</param>
    /// <param name="vectors">The embedding column: a <c>ListColumn&lt;float&gt;</c> or <c>ListColumn&lt;double&gt;</c>, or null when
    /// the request has none.</param>
    internal static void Order(ReadOnlySpan<int> rows, ReadOnlySpan<double> relevance, ListColumn? vectors, double lambda, Span<int> order, RequestMemory memory)
    {
        if (vectors is ListColumn<double> doubles)
        {
            Order(rows, relevance, doubles, lambda, order, memory);
        }
        else
        {
            Order(rows, relevance, vectors as ListColumn<float>, lambda, order, memory);
        }
    }

    private static void Order<T>(ReadOnlySpan<int> rows, ReadOnlySpan<double> relevance, ListColumn<T>? vectors, double lambda, Span<int> order, RequestMemory memory)
        where T : unmanaged, IFloatingPointIeee754<T>
    {
        var n = rows.Length;
        var similar = lambda < 1 && vectors is not null;
        var maxSim = memory.RentScratch<double>(n); // read only once a row has been picked, and only with a similarity weight
        var used = memory.RentScratch<bool>(n);
        used.AsSpan(0, n).Clear();
        var norms = memory.RentScratch<T>(n);
        var length = vectors?.Type.FixedLength ?? 0;
        for (var i = 0; i < n; i++)
        {
            // The column's writers keep every row at its length.
            norms[i] = similar && vectors!.IsValid(rows[i]) && vectors.LengthOf(rows[i]) == length ? TensorPrimitives.Norm(vectors.Get(rows[i])) : T.Zero;
        }

        var scoredLeft = 0;
        for (var i = 0; i < n; i++)
        {
            scoredLeft += double.IsNegativeInfinity(relevance[i]) ? 0 : 1;
        }

        for (var step = 0; step < n; step++)
        {
            var best = -1;
            var bestValue = double.NegativeInfinity;
            for (var i = 0; i < n; i++)
            {
                if (used[i])
                {
                    continue;
                }

                if (double.IsNegativeInfinity(relevance[i]))
                {
                    // No score: only once every row with one is picked, then in the incoming order. Not by value: a NaN
                    // similarity (vectors whose norm overflows float) compares below −∞ too.
                    if (scoredLeft == 0)
                    {
                        best = i;
                        break;
                    }

                    continue;
                }

                var value = step == 0 ? relevance[i]
                    : similar ? (lambda * relevance[i]) - ((1 - lambda) * maxSim[i])
                    : lambda * relevance[i];
                if (best < 0 || value > bestValue)
                {
                    best = i;
                    bestValue = value;
                }
            }

            used[best] = true;
            order[step] = rows[best];
            if (double.IsNegativeInfinity(relevance[best]))
            {
                continue;
            }

            scoredLeft--;
            if (!similar)
            {
                continue;
            }

            var chosen = norms[best] > T.Zero ? vectors!.Get(rows[best]) : default;
            for (var i = 0; i < n; i++)
            {
                if (!used[i])
                {
                    // The expressions' cosine to the bit: dot / (|a| |b|) in float64 over the results of T.
                    var sim = norms[best] > T.Zero && norms[i] > T.Zero
                        ? double.CreateTruncating(TensorPrimitives.Dot(chosen, vectors!.Get(rows[i])))
                          / (double.CreateTruncating(norms[best]) * double.CreateTruncating(norms[i]))
                        : 0.0;
                    maxSim[i] = step == 0 ? sim : Math.Max(maxSim[i], sim);
                }
            }
        }

        memory.ReturnScratch(maxSim);
        memory.ReturnScratch(used);
        memory.ReturnScratch(norms);
    }

    private sealed class MmrDiversifier(ColumnRef score, ColumnRef embedding, double fixedLambda, ParamRef? lambdaParam, int window) : Operator
    {
        public override ValueTask ExecuteAsync(OperatorContext context)
        {
            var lambda = lambdaParam is { } p ? context.Param(p).AsFloat64() : fixedLambda; // within [0, 1]: checked at compile time
            var live = context.LiveRows;
            var n = Math.Min(window, live.Length);
            if (n <= 1)
            {
                return ValueTask.CompletedTask;
            }

            var scores = context.Read(score);
            var memory = context.Memory;
            var relevance = memory.RentScratch<double>(n);
            for (var i = 0; i < n; i++)
            {
                relevance[i] = scores is not null && RowRanking.TryGetScore(scores, live[i], out var s) ? s : double.NegativeInfinity;
            }

            var order = memory.RentScratch<int>(live.Length);
            Order(live[..n], relevance.AsSpan(0, n), context.Read(embedding) as ListColumn, lambda, order, memory);
            live[n..].CopyTo(order.AsSpan(n));
            context.SetOrder(order.AsSpan(0, live.Length)); // copied
            memory.ReturnScratch(relevance);
            memory.ReturnScratch(order);
            return ValueTask.CompletedTask;
        }
    }
}
