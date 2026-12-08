using System.Diagnostics.CodeAnalysis;
using StrataRec.Artifacts.Json;
using StrataRec.Expressions;

namespace StrataRec.Pipeline.Planning;

public sealed partial class PlanBuilder
{
    /// <summary>
    /// The scope of every rule <see cref="ValidateDataFlow"/> checks, given every variant each node and tap may take:
    /// one rule applied to one subject, and the nodes and taps whose variants decide it. Nothing else does, so checking
    /// every combination of the variants of a scope's nodes and taps checks that rule as completely as checking every
    /// combination at all; a caller that cannot afford the whole space checks scope by scope.
    /// </summary>
    /// <remarks>
    /// <para>Nullability exempts a column only from the producer a reader needs; every other rule applies to it. A
    /// position runs its node or that node's fallback, so a scope holds the fallbacks of its nodes and the nodes falling
    /// back to them, unless its rule is about the nodes themselves (a pinned version, the names a node binds or declares).</para>
    /// <para>A rule many arms can touch (what a hot column's readers need of its writers) says when it cannot break
    /// (<see cref="DataFlowScope.MayBreak"/>), so its scope is searched, not enumerated. That test may only err towards
    /// "may break": it compares orders across variants (the earliest a reader runs, the latest a row source appends),
    /// not the positions of one combination.</para>
    /// </remarks>
    /// <param name="nodes">Node id → the variants it takes in some combination (timeline nodes and fallbacks).</param>
    /// <param name="taps">Tap id → the variants it takes in some combination.</param>
    /// <param name="output">The output, the same in every combination.</param>
    /// <param name="conditional">Whether a name's declaration may differ between combinations (a column without one, a name
    /// an arm adds); the declaration of another is the baseline's, the same everywhere.</param>
    public List<DataFlowScope> DataFlowScopes(
        IReadOnlyDictionary<string, List<CompiledNode>> nodes, IReadOnlyDictionary<string, List<CompiledTap>> taps, OutputPlan output,
        Func<NameRef, bool> conditional)
    {
        var schema = Schema;
        var producers = new SortedDictionary<int, SortedSet<string>>();
        var readers = new SortedDictionary<int, SortedSet<string>>(); // need the column produced
        var binders = new SortedDictionary<int, SortedSet<string>>(); // bind a column whose declaration differs between combinations
        var declarers = new SortedDictionary<int, SortedSet<string>>(); // declare the column by writing it
        var featureReaders = new Dictionary<int, SortedSet<string>>();
        var fetchedBy = new Dictionary<CompiledNode, HashSet<int>>(ReferenceEqualityComparer.Instance);
        var rowSources = new SortedSet<string>(StringComparer.Ordinal);
        var fallbacksOf = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var referrers = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var parentsOf = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal); // branch → the nodes it is a branch of in some combination
        var orders = new SortedDictionary<string, (HashSet<int> Orders, string Pointer)>(StringComparer.Ordinal);
        var bindsOther = new SortedSet<string>(StringComparer.Ordinal);
        var requestProducers = new SortedDictionary<int, SortedSet<string>>(); // by context id
        var requestReaders = new SortedDictionary<int, SortedSet<string>>(); // non-nullable reads only
        foreach (var (id, variants) in nodes)
        {
            foreach (var node in variants)
            {
                foreach (var written in node.Outputs)
                {
                    Add(producers, written.LogicalId, id);
                }

                foreach (var declared in node.Declares)
                {
                    Add(declarers, declared.Logical, id);
                }

                foreach (var written in node.RequestOutputs)
                {
                    Add(requestProducers, written.ContextId, id);
                }

                foreach (var read in node.RequestReads)
                {
                    if (!schema.ContextFields[read].Type.Nullable)
                    {
                        Add(requestReaders, read, id);
                    }
                }

                foreach (var logical in node.RequiredOutputs)
                {
                    Add(readers, logical, id);
                }

                foreach (var name in node.Requires)
                {
                    if (!conditional(name))
                    {
                        continue;
                    }

                    // A column nodes write is declared by where its writers run; any other name by the arms assigned.
                    if (name.Kind == SymbolKind.Column && schema.Columns[name.Id].Kind == ColumnKind.Output)
                    {
                        Add(binders, name.Id, id);
                    }
                    else
                    {
                        bindsOther.Add(id);
                    }
                }

                var fetched = new HashSet<int>();
                MarkWholeRowFetched(fetched, node);
                fetchedBy[node] = fetched;
                foreach (var feature in fetched)
                {
                    Add(featureReaders, feature, id);
                }

                if (IsRowSource(node))
                {
                    rowSources.Add(id);
                }

                if (node.BranchOf is { } parent)
                {
                    Add(parentsOf, id, parent);
                }

                if (node.OnFailure == FailurePolicy.Fallback && node.FallbackNodeId is { } fallback)
                {
                    Add(fallbacksOf, id, fallback);
                    Add(referrers, fallback, id);
                }

                if (node.Order is { } order)
                {
                    if (!orders.TryGetValue(id, out var entry))
                    {
                        entry = (new HashSet<int>(), node.Pointer);
                        orders[id] = entry;
                    }

                    entry.Orders.Add(order);
                }
            }
        }

        var none = new SortedSet<string>(StringComparer.Ordinal);
        var scopes = new List<DataFlowScope>();

        // Every order the node may run at, in any combination: a timeline variant's own, and for a fallback those of the
        // variants falling back to it. Empty (Earliest above Latest) when nothing may run it.
        (long Earliest, long Latest) RunsAt(string id, Func<CompiledNode, bool>? only = null, SortedSet<int>? each = null)
        {
            var earliest = long.MaxValue;
            var latest = long.MinValue;
            var asFallback = false;
            foreach (var variant in nodes.GetValueOrDefault(id) ?? [])
            {
                if (only is not null && !only(variant))
                {
                    continue;
                }

                if (variant.Order is { } order)
                {
                    At(order);
                }
                else
                {
                    asFallback = true;
                }
            }

            if (asFallback)
            {
                foreach (var referrer in referrers.GetValueOrDefault(id) ?? none)
                {
                    foreach (var variant in nodes[referrer])
                    {
                        if (variant.OnFailure == FailurePolicy.Fallback && variant.FallbackNodeId == id && variant.Order is { } order)
                        {
                            At(order);
                        }
                    }
                }
            }

            return (earliest, latest);

            void At(int order)
            {
                earliest = Math.Min(earliest, order);
                latest = Math.Max(latest, order);
                each?.Add(order);
            }
        }

        // Where a row source may append: only its variants that are one count (an arm may turn a node into a row source).
        (long Earliest, long Latest) AppendsAt(string rowSource, SortedSet<int>? each = null) => RunsAt(rowSource, IsRowSource, each);

        // The latest order of a span; one that is empty (nothing known to run it) is not known to end.
        static long Until((long Earliest, long Latest) span) => span.Earliest > span.Latest ? long.MaxValue : span.Latest;

        var appendOrders = new SortedDictionary<string, SortedSet<int>>(StringComparer.Ordinal); // row source → every order it may append at
        foreach (var rowSource in rowSources)
        {
            AppendsAt(rowSource, appendOrders[rowSource] = new SortedSet<int>());
        }

        bool Any(string id, Func<CompiledNode, bool> does)
        {
            foreach (var variant in nodes[id])
            {
                if (does(variant))
                {
                    return true;
                }
            }

            return false;
        }

        var tapAttach = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var tapReaders = new Dictionary<int, SortedSet<string>>();
        foreach (var (tapId, variants) in taps)
        {
            var attach = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var tap in variants)
            {
                if (tap.AttachAfter is { } after)
                {
                    attach.Add(after);
                }

                foreach (var logical in tap.ReadOutputs)
                {
                    if (!schema.Columns[logical].Type.Nullable)
                    {
                        Add(tapReaders, logical, tapId);
                    }
                }
            }

            tapAttach[tapId] = attach;
        }

        // The orders the variants of a tap that log something may be captured after; none logging it is an empty span.
        (long Earliest, long Latest) CapturedAt(string tapId, Func<CompiledTap, bool> logs)
        {
            var earliest = long.MaxValue;
            var latest = long.MinValue;
            foreach (var tap in taps[tapId])
            {
                if (!logs(tap))
                {
                    continue;
                }

                if (tap.AttachAfter is not { } after)
                {
                    latest = long.MaxValue; // at the output: after every order
                }
                else if (!orders.TryGetValue(after, out var at))
                {
                    return (long.MinValue, long.MaxValue); // after what is no node of the timeline: nothing is known to run before it
                }
                else
                {
                    foreach (var order in at.Orders)
                    {
                        earliest = Math.Min(earliest, order);
                        latest = Math.Max(latest, order);
                    }
                }
            }

            return (earliest, latest);
        }

        void Scope(
            string subject, string pointer, SortedSet<string> involved, string? tap = null, IReadOnlyCollection<string>? moreTaps = null,
            Func<IVariantChoice, bool>? mayBreak = null, bool alone = false)
        {
            // What a node does at its position includes its fallback's, and where a fallback runs is its referrers' to
            // decide. No further: the other nodes falling back to a node's fallback decide nothing about that node.
            // A rule their own variants decide (a pinned version: what the node writes, and its order) takes them alone.
            var closed = new SortedSet<string>(involved, StringComparer.Ordinal);
            foreach (var id in involved)
            {
                if (alone)
                {
                    break;
                }

                closed.UnionWith(fallbacksOf.GetValueOrDefault(id) ?? none);
                closed.UnionWith(referrers.GetValueOrDefault(id) ?? none);
            }

            // What a branch leaves, and whether it does, is its parent's to decide too, as for a branch's fallback.
            foreach (var id in new List<string>(closed))
            {
                if (alone)
                {
                    break;
                }

                closed.UnionWith(parentsOf.GetValueOrDefault(id) ?? none);
            }

            var scopeTaps = new SortedSet<string>(moreTaps ?? Array.Empty<string>(), StringComparer.Ordinal);
            if (tap is not null)
            {
                scopeTaps.Add(tap);
            }

            scopes.Add(new DataFlowScope(subject, pointer, closed, scopeTaps) { MayBreak = mayBreak });
        }

        SortedSet<string> With(SortedSet<string>? set, IEnumerable<string> more)
        {
            var union = new SortedSet<string>(set ?? none, StringComparer.Ordinal);
            union.UnionWith(more);
            return union;
        }

        // The tests below answer for the variants chosen so far: a node whose variant is not chosen yet rules nothing out.

        // False once a chosen variant of one of the nodes rules a break out.
        // True once a chosen node falls back to the fallback: a request of the combination may run it.
        bool FallenBackTo(IVariantChoice choice, string fallbackId)
        {
            foreach (var id in referrers.GetValueOrDefault(fallbackId) ?? none)
            {
                if (choice.TryNode(id, out var node) && node is { Order: not null, OnFailure: FailurePolicy.Fallback } && node.FallbackNodeId == fallbackId)
                {
                    return true;
                }
            }

            return false;
        }

        static bool NoneRulesOut(IVariantChoice choice, IReadOnlyCollection<string>? ids, Func<IVariantChoice, CompiledNode, bool> rulesOut)
        {
            foreach (var id in ids ?? [])
            {
                if (choice.TryNode(id, out var variant) && variant is not null && rulesOut(choice, variant))
                {
                    return false;
                }
            }

            return true;
        }

        // False once every one of the nodes is chosen and none of the chosen variants does.
        static bool SomeMay(IVariantChoice choice, IReadOnlyCollection<string>? ids, Func<CompiledNode, bool> does)
        {
            foreach (var id in ids ?? [])
            {
                if (!choice.TryNode(id, out var variant) || (variant is not null && does(variant)))
                {
                    return true;
                }
            }

            return false;
        }

        static bool NodeMay(IVariantChoice choice, string id, Func<CompiledNode, bool> does) =>
            !choice.TryNode(id, out var variant) || (variant is not null && does(variant));

        static bool TapMay(IVariantChoice choice, string id, Func<CompiledTap, bool> does) =>
            !choice.TryTap(id, out var variant) || (variant is not null && does(variant));

        // The chosen variant writes at an order before `before` and can neither be skipped nor fail without the request
        // failing (Unskippable), so whatever reads from `before` on finds what it wrote.
        // What a branch wrote is published by its parent: only one chosen that runs in every request and cannot fail
        // without the request failing leaves it there.
        static bool Published(IVariantChoice choice, CompiledNode variant) =>
            variant.BranchOf is not { } id || (choice.TryNode(id, out var parent) && parent is not null && Certain(parent));

        static bool Guarantees(IVariantChoice choice, CompiledNode variant, Func<CompiledNode, bool> writes, long before, bool request = false)
        {
            if (variant.Order is not { } order || order >= before || !writes(variant) || !Published(choice, variant))
            {
                return false;
            }

            if (!request && variant.BranchOf is not null && IsRowSource(variant))
            {
                return true; // the parent binds the columns of the rows it takes, whichever branch brought any
            }

            if (MaySkip(variant) || (!request && variant.Where is not null))
            {
                return false;
            }

            return variant.OnFailure == FailurePolicy.FailRequest
                || (variant.OnFailure == FailurePolicy.Fallback && variant.FallbackNodeId is { } id && choice.TryNode(id, out var fallback)
                    && fallback is { IsFallbackRole: true, OnFailure: FailurePolicy.FailRequest });
        }

        // As Guarantees, at an order between the two, by a position that appends no row: it writes every live row again.
        static bool Rewrites(IVariantChoice choice, CompiledNode variant, Func<CompiledNode, bool> writes, long after, long before)
        {
            if (variant.Order is not { } order || order <= after || order >= before || !writes(variant) || MaySkip(variant) || IsRowSource(variant)
                || variant.Where is not null || !Published(choice, variant))
            {
                return false;
            }

            return variant.OnFailure == FailurePolicy.FailRequest
                || (variant.OnFailure == FailurePolicy.Fallback && variant.FallbackNodeId is { } id && choice.TryNode(id, out var fallback)
                    && fallback is { IsFallbackRole: true, OnFailure: FailurePolicy.FailRequest } && !IsRowSource(fallback));
        }

        // The position of the chosen variant may append rows: its node, or a fallback not known to append none (one that
        // takes its rows from branches has none of its own).
        static bool MayAppend(IVariantChoice choice, CompiledNode variant) =>
            IsRowSource(variant) || (variant.OnFailure == FailurePolicy.Fallback
                && !(variant.FallbackNodeId is { } id && choice.TryNode(id, out var fallback) && (fallback is null || !Appends(fallback))));

        // Whether a position at an order from `from` to `until` may append rows, for the variants chosen so far: a row
        // source of the timeline at its own order, a fallback that appends rows of its own where a node falling back to it runs.
        bool MayAppendBetween(IVariantChoice choice, long from, long until)
        {
            bool FallsBackAt(CompiledNode caller, string id) =>
                caller is { Order: { } order, OnFailure: FailurePolicy.Fallback } && caller.FallbackNodeId == id && order >= from && order <= until;

            foreach (var (id, at) in appendOrders)
            {
                if (!choice.TryNode(id, out var chosen))
                {
                    foreach (var order in at)
                    {
                        if (order >= from && order <= until)
                        {
                            return true;
                        }
                    }
                }
                else if (chosen is { Order: { } order } && IsRowSource(chosen))
                {
                    if (order >= from && order <= until)
                    {
                        return true;
                    }
                }
                else if (chosen is not null && Appends(chosen))
                {
                    foreach (var referrer in referrers.GetValueOrDefault(id) ?? none)
                    {
                        if (choice.TryNode(referrer, out var caller) ? caller is not null && FallsBackAt(caller, id) : Any(referrer, v => FallsBackAt(v, id)))
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        // The position of the chosen variant may write every live row: its node, or a fallback not known to only append.
        static bool MayRewrite(IVariantChoice choice, CompiledNode variant) =>
            !IsRowSource(variant) || (variant.OnFailure == FailurePolicy.Fallback
                && !(variant.FallbackNodeId is { } id && choice.TryNode(id, out var fallback) && (fallback is null || IsRowSource(fallback))));

        // The positions among the producers: a fallback writes at the position of the node falling back to it, not its own.
        List<string> Positions(SortedSet<string> produced)
        {
            var ids = new List<string>();
            foreach (var id in produced)
            {
                if (orders.ContainsKey(id))
                {
                    ids.Add(id);
                }
            }

            return ids;
        }

        // The chosen variant of the tap is captured right after this node: what the node wrote or filled is there.
        static bool CapturedAfter(IVariantChoice choice, string tapId, CompiledNode node, [NotNullWhen(true)] out CompiledTap? tap) =>
            choice.TryTap(tapId, out tap) && tap is not null && node.Order is not null && tap.AttachAfter == node.NodeId;

        var outputReads = new HashSet<int>(); // needs a producer
        var outputRelies = new HashSet<int>(); // needs a value in every row a row source appended
        var outputFetched = new HashSet<int>(); // what a tap at the output finds fetched by the output's columns
        foreach (var (_, expression) in output.Columns)
        {
            foreach (var symbol in expression.Reads)
            {
                if (symbol is { Kind: SymbolKind.Column, FixedSlot: < 0 } && !symbol.Type.Nullable)
                {
                    outputReads.Add(symbol.Id);
                }

                if (symbol.Kind == SymbolKind.Column && !symbol.Type.Nullable && schema.Columns[symbol.Id].Kind == ColumnKind.Output)
                {
                    outputRelies.Add(symbol.Id);
                }

                if (symbol.Kind == SymbolKind.Column && schema.Columns[symbol.Id].FeatureIndex is >= 0 and var f)
                {
                    MarkFetched(outputFetched, f);
                }
            }
        }

        var outputBinds = new HashSet<int>(); // columns it names whose declaration differs between combinations
        foreach (var (_, expression) in output.Columns)
        {
            foreach (var symbol in expression.Names)
            {
                if (symbol.Kind == SymbolKind.Column && schema.Columns[symbol.Id].Kind == ColumnKind.Output && conditional(new NameRef(SymbolKind.Column, symbol.Id)))
                {
                    outputBinds.Add(symbol.Id);
                }
            }
        }

        var outputContext = new HashSet<int>(); // the features the output's expressions read
        foreach (var expression in output.Expressions())
        {
            MarkSymbols(outputContext, expression);
        }

        var columns = new SortedSet<int>(producers.Keys);
        columns.UnionWith(readers.Keys);
        columns.UnionWith(binders.Keys);
        columns.UnionWith(outputBinds);
        foreach (var logical in columns)
        {
            var column = schema.Columns[logical];
            producers.TryGetValue(logical, out var produced);
            bool Writer(CompiledNode node) => Writes(node, logical);
            if (produced is not null)
            {
                if (!column.Flow)
                {
                    // One producer per path: two positions break it, whatever the other producers are. Two that only
                    // append never do: each writes the rows it appends, and only one that writes every row is a second producer.
                    var ids = Positions(produced);
                    for (var i = 0; i < ids.Count; i++)
                    {
                        for (var j = i + 1; j < ids.Count; j++)
                        {
                            var (first, second) = (ids[i], ids[j]);
                            Scope($"the producers '{first}' and '{second}' of column '{column.Name}'", column.Pointer,
                                new SortedSet<string>(StringComparer.Ordinal) { first, second },
                                mayBreak: choice => NodeMay(choice, first, Writer) && NodeMay(choice, second, Writer)
                                    && (NodeMay(choice, first, v => Writer(v) && MayRewrite(choice, v)) || NodeMay(choice, second, v => Writer(v) && MayRewrite(choice, v))));
                        }
                    }
                }

                foreach (var declarer in declarers.GetValueOrDefault(logical) ?? none)
                {
                    Scope($"node '{declarer}' declaring column '{column.Name}'", column.Pointer, new SortedSet<string>(StringComparer.Ordinal) { declarer },
                        alone: true);
                }

                if (outputReads.Contains(logical))
                {
                    Scope($"the output reading column '{column.Name}'", column.Pointer, produced,
                        mayBreak: choice => NoneRulesOut(choice, produced, (c, v) => Guarantees(c, v, Writer, long.MaxValue)));
                }

                if (!column.Type.Nullable)
                {
                    foreach (var rowSource in rowSources)
                    {
                        RowSourceScopes(logical, column, produced, rowSource);
                    }
                }
            }

            foreach (var reader in readers.GetValueOrDefault(logical) ?? none)
            {
                var reads = RunsAt(reader, v => v.RequiredOutputs.IndexOf(logical) >= 0).Earliest;
                Scope($"column '{column.Name}' read by '{reader}'", column.Pointer, With(produced, new[] { reader }),
                    mayBreak: choice => NodeMay(choice, reader, v => v.RequiredOutputs.IndexOf(logical) >= 0)
                        && NoneRulesOut(choice, produced, (c, v) => Guarantees(c, v, Writer, reads)));
            }

            foreach (var binder in binders.GetValueOrDefault(logical) ?? none)
            {
                var name = new NameRef(SymbolKind.Column, logical);
                Declaration(logical, $"'{binder}'", column.Pointer, new[] { binder }, null, RunsAt(binder, v => v.Requires.IndexOf(name) >= 0).Earliest,
                    choice => NodeMay(choice, binder, v => v.Requires.IndexOf(name) >= 0));
            }

            if (outputBinds.Contains(logical))
            {
                Declaration(logical, "the output", column.Pointer, Array.Empty<string>(), null, long.MaxValue, static _ => true);
            }
        }

        // A column only its writers declare, or one an arm declares, is declared for what binds it where a node writing
        // it runs before (for a tap, a fallback and the output: any node of the timeline). Only a timeline variant rules
        // a break out here: whether a fallback counts depends on what binds the name.
        void Declaration(int logical, string binder, string pointer, IEnumerable<string> more, string? tap, long before, Func<IVariantChoice, bool> binds)
        {
            var declaring = declarers.GetValueOrDefault(logical);
            Scope($"the declaration of column '{schema.Columns[logical].Name}' bound by {binder}", pointer, With(declaring, more), tap,
                mayBreak: choice => binds(choice)
                    && NoneRulesOut(choice, declaring, (_, v) => v.Order is { } order && order < before && Declares(v, logical)));
        }

        static bool Declares(CompiledNode node, int logical)
        {
            foreach (var declared in node.Declares)
            {
                if (declared.Logical == logical)
                {
                    return true;
                }
            }

            return false;
        }

        // A row source and one thing that relies on a non-nullable column for every row after it: what it appends has no
        // value there unless it writes the column, or a node between the two writes every live row again in every
        // request. A later row source that writes the column relies on it so, whether or not anything wrote it before.
        // Only rows of its own: the rows a node takes from its branches are told by the branch that brought them.
        void RowSourceScopes(int logical, LogicalColumn column, SortedSet<string> produced, string rowSource)
        {
            bool Writer(CompiledNode node) => Writes(node, logical);
            if (!Any(rowSource, v => Appends(v) && !Writer(v)))
            {
                return;
            }

            // The producers that may have written it where the row source appends: without one, its rows miss nothing.
            var appends = AppendsAt(rowSource);
            var early = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var id in produced)
            {
                if (Any(id, v => v.Order is { } order && order <= appends.Latest && Writer(v)))
                {
                    early.Add(id);
                }
            }

            // `from` and `until`: the earliest and the latest order it may rely on the column at. What can only do so
            // before the first row is appended relies on none of them, whatever the arms between do.
            void Relying(
                string what, long from, long until, SortedSet<string> more, Func<IVariantChoice, bool> relies, string? tap = null, string? laterWriter = null)
            {
                if ((early.Count == 0 && laterWriter is null) || until < appends.Earliest)
                {
                    return;
                }

                Scope($"column '{column.Name}', row source '{rowSource}' and {what}", column.Pointer, With(With(produced, new[] { rowSource }), more), tap,
                    mayBreak: choice =>
                    {
                        if (!relies(choice) || !NodeMay(choice, rowSource, v => Appends(v) && !Writer(v)))
                        {
                            return false;
                        }

                        if (!NoneRulesOut(choice, produced, (c, v) => Rewrites(c, v, Writer, appends.Latest, from)
                                || (tap is not null && CapturedAfter(c, tap, v, out _) && Rewrites(c, v, Writer, appends.Latest, long.MaxValue))))
                        {
                            return false;
                        }

                        return SomeMay(choice, early, v => v.Order is { } order && order <= appends.Latest && Writer(v))
                            || (laterWriter is not null && NodeMay(choice, laterWriter, v => IsRowSource(v) && Writer(v)));
                    });
            }

            foreach (var reader in readers.GetValueOrDefault(logical) ?? none)
            {
                bool Reads(CompiledNode node) => node.RequiredOutputs.IndexOf(logical) >= 0;
                var reads = RunsAt(reader, Reads);
                Relying($"its reader '{reader}'", reads.Earliest, Until(reads), new SortedSet<string>(StringComparer.Ordinal) { reader },
                    choice => NodeMay(choice, reader, Reads));
            }

            foreach (var tapId in tapReaders.GetValueOrDefault(logical) ?? none)
            {
                bool Logs(CompiledTap tap) => tap.ReadOutputs.IndexOf(logical) >= 0;
                var captured = CapturedAt(tapId, Logs);
                Relying($"tap '{tapId}'", captured.Earliest, captured.Latest, tapAttach[tapId], choice => TapMay(choice, tapId, Logs), tapId);
            }

            if (outputRelies.Contains(logical))
            {
                Relying("the output", long.MaxValue, long.MaxValue, none, static _ => true);
            }

            foreach (var later in produced)
            {
                if (later != rowSource && rowSources.Contains(later) && Any(later, v => IsRowSource(v) && Writer(v)))
                {
                    var writes = AppendsAt(later);
                    Relying($"row source '{later}' writing it", writes.Earliest, Until(writes), none, static _ => true, laterWriter: later);
                }
            }
        }

        // A request column's producers decide in pairs one producer per path (unless it is a flow column) and, for a
        // non-nullable one the output reads, together whether it is written; a reader of a non-nullable one, with them,
        // whether it is written before.
        var outputRequestReads = new HashSet<int>();
        foreach (var expression in output.Expressions())
        {
            foreach (var symbol in expression.Reads)
            {
                if (symbol.Kind == SymbolKind.Context && schema.ContextFields[symbol.Id] is { Kind: ContextFieldKind.RequestColumn, Type.Nullable: false })
                {
                    outputRequestReads.Add(symbol.Id);
                }
            }
        }

        var requestColumns = new SortedSet<int>(requestProducers.Keys);
        requestColumns.UnionWith(requestReaders.Keys);
        foreach (var contextId in requestColumns)
        {
            var field = schema.ContextFields[contextId];
            requestProducers.TryGetValue(contextId, out var produced);
            bool Writer(CompiledNode node) => WritesRequest(node, contextId);
            if (produced is not null && !field.Flow)
            {
                var ids = Positions(produced);
                for (var i = 0; i < ids.Count; i++)
                {
                    for (var j = i + 1; j < ids.Count; j++)
                    {
                        Scope($"the producers '{ids[i]}' and '{ids[j]}' of request column '{field.Name}'", field.Pointer!,
                            new SortedSet<string>(StringComparer.Ordinal) { ids[i], ids[j] });
                    }
                }
            }

            if (produced is not null && outputRequestReads.Contains(contextId))
            {
                Scope($"the output reading request column '{field.Name}'", field.Pointer!, produced,
                    mayBreak: choice => NoneRulesOut(choice, produced, (c, v) => Guarantees(c, v, Writer, long.MaxValue, request: true)));
            }

            foreach (var reader in requestReaders.GetValueOrDefault(contextId) ?? none)
            {
                var reads = RunsAt(reader, v => v.RequestReads.IndexOf(contextId) >= 0).Earliest;
                Scope($"request column '{field.Name}' read by '{reader}'", field.Pointer!, With(produced, new[] { reader }),
                    mayBreak: choice => NodeMay(choice, reader, v => v.RequestReads.IndexOf(contextId) >= 0)
                        && NoneRulesOut(choice, produced, (c, v) => Guarantees(c, v, Writer, reads, request: true)));
            }
        }

        var ordered = new List<(string Id, HashSet<int> Orders, string Pointer)>();
        foreach (var (id, (set, pointer)) in orders)
        {
            ordered.Add((id, set, pointer));
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            for (var j = i + 1; j < ordered.Count; j++)
            {
                if (ordered[i].Orders.Overlaps(ordered[j].Orders))
                {
                    Scope($"nodes '{ordered[i].Id}' and '{ordered[j].Id}' at one order", ordered[i].Pointer + "/order",
                        new SortedSet<string>(StringComparer.Ordinal) { ordered[i].Id, ordered[j].Id });
                }
            }
        }

        foreach (var (id, _) in fallbacksOf)
        {
            Scope($"node '{id}' and its fallback", nodes[id][0].Pointer, new SortedSet<string>(StringComparer.Ordinal) { id });
        }

        foreach (var id in bindsOther)
        {
            // Whether a parameter or feature it binds is declared: by the baseline, or an arm among the node's own.
            Scope($"the names node '{id}' binds", nodes[id][0].Pointer, new SortedSet<string>(StringComparer.Ordinal) { id }, alone: true);
        }

        var pins = new HashSet<(string Reader, string Node)>();
        foreach (var (id, variants) in nodes)
        {
            foreach (var node in variants)
            {
                foreach (var read in node.VersionReads)
                {
                    if (pins.Add((id, read.Node)))
                    {
                        Scope($"node '{id}' reading the version of '{read.Node}'", node.Pointer + PinnedAt(node, read),
                            new SortedSet<string>(StringComparer.Ordinal) { id, read.Node }, alone: true);
                    }
                }
            }
        }

        foreach (var (name, read) in output.VersionReads)
        {
            Scope($"output column '{name}' reading the version of '{read.Node}'", "/output/columns/" + JsonPointer.Escape(name),
                new SortedSet<string>(StringComparer.Ordinal) { read.Node }, alone: true);
        }

        foreach (var (tapId, variants) in taps)
        {
            var attach = tapAttach[tapId];
            var pinned = new SortedSet<string>(StringComparer.Ordinal);
            var reads = new SortedSet<int>();
            var bound = new SortedSet<int>(); // columns whose declaration differs between combinations
            var features = new SortedSet<int>();
            var contextFeatures = new SortedSet<int>();
            var requestReads = new SortedSet<int>();
            var bindsArmDeclared = false;
            foreach (var tap in variants)
            {
                requestReads.UnionWith(tap.RequestReads);

                pinned.UnionWith(tap.PinnedNodes);
                reads.UnionWith(tap.ReadOutputs);
                foreach (var name in tap.Requires)
                {
                    if (name.Kind == SymbolKind.Column && schema.Columns[name.Id].Kind == ColumnKind.Output && conditional(name))
                    {
                        bound.Add(name.Id);
                    }
                    else if (conditional(name))
                    {
                        // An arm's declaration of anything else: a request column bound in a branch the optimizer may
                        // drop (whether it is declared is the tap's arms' to decide, not its writers'; a read of it has
                        // its own scope below, with them), a parameter or a feature only an arm adds.
                        bindsArmDeclared = true;
                    }
                }

                features.UnionWith(tap.ReadFeatures);
                contextFeatures.UnionWith(tap.ReadContextFeatures);
            }

            var pointer = "/log_taps/" + JsonPointer.Escape(tapId);
            if (attach.Count > 0)
            {
                Scope($"tap '{tapId}' and where it attaches", pointer + "/attach/after", new SortedSet<string>(attach, StringComparer.Ordinal), tapId);
            }
            else if (bindsArmDeclared)
            {
                Scope($"the names tap '{tapId}' binds", pointer, new SortedSet<string>(StringComparer.Ordinal), tapId);
            }

            foreach (var feature in contextFeatures)
            {
                if (outputContext.Contains(feature))
                {
                    continue;
                }

                // Fetched at request start for the whole request: who reads it matters, not where the tap attaches. A
                // fallback reads it for a request only where a node falls back to it (the scope holds those nodes too).
                var readBy = featureReaders.GetValueOrDefault(feature);
                Scope($"tap '{tapId}' reading context feature '{_features[feature].Definition.Name}'", pointer, With(readBy, Array.Empty<string>()), tapId,
                    mayBreak: choice => TapMay(choice, tapId, t => t.ReadContextFeatures.IndexOf(feature) >= 0)
                        && NoneRulesOut(choice, readBy, (c, v) => fetchedBy[v].Contains(feature) && (v.Order is not null || FallenBackTo(c, v.NodeId))));
            }

            foreach (var node in pinned)
            {
                // Captured after the node it pins: the orders of that node and of the one the tap attaches after decide it.
                Scope($"tap '{tapId}' reading the version of '{node}'", pointer, With(attach, new[] { node }), tapId, alone: true);
            }

            foreach (var logical in bound)
            {
                var name = new NameRef(SymbolKind.Column, logical);
                Declaration(logical, $"tap '{tapId}'", pointer, Array.Empty<string>(), tapId, long.MaxValue,
                    choice => TapMay(choice, tapId, t => t.Requires.IndexOf(name) >= 0));
            }

            foreach (var logical in reads)
            {
                // Produced where the tap is captured: by a node at or before the one it attaches after.
                var produced = producers.GetValueOrDefault(logical);
                var capturedFrom = CapturedAt(tapId, t => t.ReadOutputs.IndexOf(logical) >= 0).Earliest;
                Scope($"tap '{tapId}' reading '{schema.Columns[logical].Name}'", pointer, With(attach, produced ?? none), tapId,
                    mayBreak: choice => TapMay(choice, tapId, t => t.ReadOutputs.IndexOf(logical) >= 0)
                        && NoneRulesOut(choice, produced, (c, v) => v.Order is { } order && Writes(v, logical)
                            && (order < capturedFrom || CapturedAfter(c, tapId, v, out _))));
            }

            foreach (var contextId in requestReads)
            {
                var produced = requestProducers.GetValueOrDefault(contextId);
                var capturedFrom = CapturedAt(tapId, t => t.RequestReads.IndexOf(contextId) >= 0).Earliest;
                Scope($"tap '{tapId}' reading request column '{schema.ContextFields[contextId].Name}'", pointer, With(attach, produced ?? none), tapId,
                    mayBreak: choice => TapMay(choice, tapId, t => t.RequestReads.IndexOf(contextId) >= 0)
                        && NoneRulesOut(choice, produced, (c, v) => v.Order is { } order && WritesRequest(v, contextId)
                            && (order < capturedFrom || CapturedAfter(c, tapId, v, out _))));
            }

            foreach (var feature in features)
            {
                // Where a variant logging the feature may be captured: a row source that never appends before the latest
                // of them adds no row it logs.
                bool Logs(CompiledTap tap) => tap.ReadFeatures.IndexOf(feature) >= 0;
                var (capturedFrom, until) = CapturedAt(tapId, Logs);

                // What the position a tap is captured after appends is logged only by a tap of the rows that survived it;
                // no other node appends at that order (ORDER_DEPENDENCY).
                var appendsUntil = until - 1;
                foreach (var tap in variants)
                {
                    if (Logs(tap) && tap.Scope == TapScope.Survived)
                    {
                        appendsUntil = until;
                    }
                }
                var name = _features[feature].Definition.Name;
                var readBy = featureReaders.GetValueOrDefault(feature);
                var deciding = With(attach, readBy ?? none);

                // Fetched where the tap is captured when a node that cannot be skipped read it before, and no position
                // from that node to the tap may append rows: those would not have it. The node the tap is captured after
                // filled the rows that entered it, which are the live ones unless its position appends. A tap at the
                // output also finds what the output's columns read.
                Func<IVariantChoice, bool>? mayBreak = _features[feature].IsContext ? null : choice =>
                    TapMay(choice, tapId, t => Logs(t) && !(t.AttachOutput && outputFetched.Contains(feature)))
                    && NoneRulesOut(choice, readBy, (c, v) =>
                    {
                        if (v.Order is not { } order || !fetchedBy[v].Contains(feature))
                        {
                            return false;
                        }

                        // What a branch read is filled before any branch of its parent starts, wherever the parent runs
                        // them: a fill is not published by the parent, it is in the table from then on.
                        var at = v;
                        if (v.BranchOf is { } of)
                        {
                            if (MaySkip(v) || !c.TryNode(of, out var parent) || parent is null || !RunsBranches(parent))
                            {
                                return false;
                            }

                            at = parent;
                        }

                        if (CapturedAfter(c, tapId, at, out var tap))
                        {
                            return tap.Scope != TapScope.Survived || !MayAppend(c, at);
                        }

                        return order < capturedFrom && !MaySkip(at) && !MayAppendBetween(c, order, appendsUntil);
                    });
                Scope($"tap '{tapId}' reading feature '{name}'", pointer, deciding, tapId, mayBreak: mayBreak);

                // A row source between the last reader and the tap leaves the rows it appends without the feature: one
                // such position decides it with the readers. Only one that may run before the tap is captured. Orders
                // and attach points are taken across variants, not paired by combination: an arm moving both, or a
                // fallback a later node also falls back to, still counts (see docs/decisions/experiments.md).
                foreach (var rowSource in rowSources)
                {
                    if (AppendsAt(rowSource).Earliest <= until)
                    {
                        Scope($"tap '{tapId}' reading feature '{name}' and row source '{rowSource}'", pointer, With(deciding, new[] { rowSource }), tapId,
                            mayBreak: mayBreak);
                    }
                }
            }
        }

        return scopes;

        static void Add<TKey>(IDictionary<TKey, SortedSet<string>> map, TKey key, string id)
        {
            if (!map.TryGetValue(key, out var set))
            {
                set = new SortedSet<string>(StringComparer.Ordinal);
                map[key] = set;
            }

            set.Add(id);
        }
    }
}
