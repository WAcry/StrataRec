using System.Collections.Immutable;
using System.Text.Json.Nodes;
using StrataRec.Artifacts.Json;
using StrataRec.Artifacts.Model;
using StrataRec.Pipeline.Planning;

namespace StrataRec.Experiments.Compilation;

internal sealed partial class UnifiedCompilation
{
    internal sealed class CombinationReport
    {
        public int Checked { get; set; }

        public bool Exhaustive { get; set; } = true;
    }

    private void ValidateCombinations(ImmutableArray<TimelineSlot> timeline, Dictionary<string, TimelineSlot> fallbacks, OutputPlan output, CombinationReport report)
    {
        var choices = new SortedDictionary<int, List<int>>();
        var spaces = new List<VariantSpace>();
        foreach (var (_, v) in _variants)
        {
            spaces.Add(v);
        }

        foreach (var (_, t) in _taps)
        {
            spaces.Add(t);
        }

        foreach (var v in spaces)
        {
            for (var i = 0; i < v.Layers.Length; i++)
            {
                if (!choices.TryGetValue(v.Layers[i], out var list))
                {
                    list = new List<int>();
                    choices[v.Layers[i]] = list;
                }

                foreach (var arm in v.LocalArms[i])
                {
                    if (!list.Contains(arm))
                    {
                        list.Add(arm);
                    }
                }
            }
        }

        var seen = new Dictionary<string, bool>(StringComparer.Ordinal);
        var allLayers = new List<int>(choices.Keys);
        var all = Combinations(choices, allLayers);
        if (all <= _request.MaxCombinationsChecked)
        {
            Enumerate(choices, allLayers, combination => Check(combination, timeline, fallbacks, output, seen, report));
            return;
        }

        report.Exhaustive = false;
        var refused = new List<int[]>();
        void Note(int[] combination)
        {
            if (Check(combination, timeline, fallbacks, output, seen, report))
            {
                refused.Add(Running(combination));
            }
        }

        // Every arm alone before any pair: an error an arm has alone is reported with it alone, and a pair holding
        // such an arm is not checked.
        Note(NewCombination());
        foreach (var a in _arms)
        {
            if (a.Valid && choices.ContainsKey(a.LayerIndex))
            {
                var single = NewCombination();
                single[a.LayerIndex] = a.Index;
                Note(single);
            }
        }

        foreach (var a in _arms)
        {
            if (!a.Valid || !choices.ContainsKey(a.LayerIndex))
            {
                continue;
            }

            foreach (var b in _arms)
            {
                if (b.Index > a.Index && b.Valid && b.LayerIndex != a.LayerIndex && choices.ContainsKey(b.LayerIndex))
                {
                    var pair = NewCombination();
                    pair[a.LayerIndex] = a.Index;
                    pair[b.LayerIndex] = b.Index;
                    if (!Holds(Running(pair)))
                    {
                        Note(pair);
                    }
                }
            }
        }

        // A combination of a scope with an error is reported as the fewest of its arms that still have one, once: with
        // a hundred arms on a column, the three that break it would otherwise be reported with each of the others. One
        // that holds a combination already refused is not checked: its error is that one's, or follows from it.
        bool Refused(int[] combination)
        {
            combination = Running(combination);
            if (Holds(combination))
            {
                return true;
            }

            if (!Check(combination, timeline, fallbacks, output, seen, report, quiet: true))
            {
                return false;
            }

            var least = (int[])combination.Clone();
            for (var layer = 0; layer < least.Length; layer++)
            {
                if (least[layer] < 0)
                {
                    continue;
                }

                var arm = least[layer];
                least[layer] = -1;
                if (Holds(least))
                {
                    return true;
                }

                if (!Check(least, timeline, fallbacks, output, seen, report, quiet: true))
                {
                    least[layer] = arm;
                }
            }

            Check(least, timeline, fallbacks, output, seen, report);
            refused.Add(least);
            return true;
        }

        bool Holds(int[] combination)
        {
            foreach (var known in refused)
            {
                var holds = true;
                for (var layer = 0; layer < known.Length && holds; layer++)
                {
                    holds = known[layer] < 0 || known[layer] == combination[layer];
                }

                if (holds)
                {
                    return true;
                }
            }

            return false;
        }

        // A rule depends only on the variants of its scope, so this checks it as completely as the whole space would;
        // scopes within two layers are covered by the singles and pairs above.
        var nodes = new Dictionary<string, List<CompiledNode>>(StringComparer.Ordinal);
        foreach (var (id, v) in _variants)
        {
            nodes[id] = Compiled(v.Variants);
        }

        var taps = new Dictionary<string, List<CompiledTap>>(StringComparer.Ordinal);
        foreach (var (id, t) in _taps)
        {
            taps[id] = Compiled(t.Variants);
        }

        var enumerated = new HashSet<string>(StringComparer.Ordinal);
        var counted = new Dictionary<string, long>(StringComparer.Ordinal);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scope in _builder.DataFlowScopes(nodes, taps, output, Conditional))
        {
            // Only the arms that change a node or tap of the scope: with any other, each of them is as without it.
            var changing = new SortedDictionary<int, List<int>>();
            foreach (var id in scope.Nodes)
            {
                if (_variants.TryGetValue(id, out var v))
                {
                    Changing(changing, v);
                }
            }

            foreach (var id in scope.Taps)
            {
                Changing(changing, _taps[id]);
            }

            if (changing.Count < 3)
            {
                continue;
            }

            var list = new List<int>(changing.Keys);
            long product;
            if (scope.MayBreak is not null)
            {
                if (Search(scope, changing, Refused, Holds))
                {
                    continue;
                }

                product = long.MaxValue;
            }
            else
            {
                var key = Key(changing);
                if (!counted.TryGetValue(key, out product))
                {
                    product = Combinations(changing, list);
                    counted[key] = product;
                }

                if (product <= _request.MaxCombinationsChecked)
                {
                    if (enumerated.Add(key))
                    {
                        Enumerate(changing, list, combination => Refused(combination));
                    }

                    continue;
                }
            }

            if (reported.Add(scope.Pointer))
            {
                var names = new List<string>(list.Count);
                foreach (var layer in list)
                {
                    names.Add($"{_layers[layer]} (changes {ChangedBy(layer, scope)})");
                }

                var added = SubjectAddedBy(scope.Pointer);
                _diagnostics.Error("COMBINATION_CHECK_LIMIT", added?.Artifact ?? _pipelineLabel, added?.PointerPrefix + scope.Pointer,
                    $"The data flow of {scope.Subject} depends on arms in {list.Count} layers ({string.Join("; ", names)}): " +
                    $"{(product == long.MaxValue ? "too many" : product.ToString(System.Globalization.CultureInfo.InvariantCulture))} combinations, " +
                    $"more than the {_request.MaxCombinationsChecked} that can be checked.",
                    "put experiments that change these nodes into fewer layers (arms of one layer never run together), let one yield to another "
                    + "where both are assigned, or graduate some of them");
            }
        }
    }

    private static void Changing(SortedDictionary<int, List<int>> changing, VariantSpace space)
    {
        for (var i = 0; i < space.Layers.Length; i++)
        {
            if (!changing.TryGetValue(space.Layers[i], out var arms))
            {
                arms = new List<int>();
                changing[space.Layers[i]] = arms;
            }

            foreach (var arm in space.LocalArms[i])
            {
                if (!arms.Contains(arm))
                {
                    arms.Add(arm);
                }
            }
        }
    }

    private static string Key(SortedDictionary<int, List<int>> changing)
    {
        var key = new System.Text.StringBuilder();
        foreach (var (layer, arms) in changing)
        {
            var sorted = new List<int>(arms);
            sorted.Sort();
            key.Append(layer).Append(':').AppendJoin(',', sorted).Append(';');
        }

        return key.ToString();
    }

    private readonly HashSet<string> _counted = new(StringComparer.Ordinal);

    /// <summary>How many times a search may ask whether a rule can still break, per combination it may check.</summary>
    private const int TestsPerCombination = 16;

    /// <summary>
    /// Checks the combinations of the scope's layers that may break its rule (<see cref="DataFlowScope.MayBreak"/>) and
    /// hold none already refused (<paramref name="known"/>); stops at the first with an error. Chooses next the layer
    /// that leaves the fewest choices: a node that settles the rule comes before the layers it makes irrelevant.
    /// </summary>
    /// <returns>False when the limit ran out before the search ended.</returns>
    private bool Search(DataFlowScope scope, SortedDictionary<int, List<int>> changing, Func<int[], bool> fails, Func<int[], bool> known)
    {
        var mayBreak = scope.MayBreak!;
        var combination = NewCombination();
        var open = new bool[_layers.Count];
        foreach (var layer in changing.Keys)
        {
            open[layer] = true;
        }

        var choice = new VariantChoice(this, combination, open);
        if (!mayBreak(choice))
        {
            return true;
        }

        var depths = changing.Count;
        var layerAt = new int[depths];
        var choicesAt = new List<int>[depths];
        var nextAt = new int[depths];
        var tests = (long)_request.MaxCombinationsChecked * TestsPerCombination;
        var checkedHere = 0;
        var depth = 0;
        if (!Choose(0))
        {
            return false;
        }

        while (true)
        {
            var layer = layerAt[depth];
            if (nextAt[depth] == choicesAt[depth].Count)
            {
                combination[layer] = -1;
                open[layer] = true;
                if (--depth < 0)
                {
                    return true;
                }

                continue;
            }

            combination[layer] = choicesAt[depth][nextAt[depth]++];
            open[layer] = false;
            if (depth < depths - 1)
            {
                if (!Choose(++depth))
                {
                    return false;
                }

                continue;
            }

            if (++checkedHere > _request.MaxCombinationsChecked)
            {
                return false;
            }

            if (fails((int[])combination.Clone()))
            {
                return true;
            }
        }

        // The open layer with the fewest choices that may still break the rule, and those choices (-1: not assigned).
        bool Choose(int at)
        {
            var best = -1;
            List<int>? fewest = null;
            foreach (var (layer, arms) in changing)
            {
                if (!open[layer])
                {
                    continue;
                }

                var left = new List<int>();
                open[layer] = false;
                for (var i = -1; i < arms.Count; i++)
                {
                    var arm = i < 0 ? -1 : arms[i];
                    if (arm >= 0 && !RunsWith(arm, combination))
                    {
                        continue;
                    }

                    if (--tests < 0)
                    {
                        return false;
                    }

                    combination[layer] = arm;
                    if (mayBreak(choice) && !(arm >= 0 && known(combination)))
                    {
                        left.Add(arm);
                    }
                }

                combination[layer] = -1;
                open[layer] = true;
                if (fewest is null || left.Count < fewest.Count)
                {
                    best = layer;
                    fewest = left;
                    if (left.Count == 0)
                    {
                        break;
                    }
                }
            }

            layerAt[at] = best;
            choicesAt[at] = fewest!;
            nextAt[at] = 0;
            return true;
        }
    }

    /// <summary>The variants the arms chosen so far decide: a node or tap one of whose layers is still open has none yet.</summary>
    private sealed class VariantChoice(UnifiedCompilation owner, int[] combination, bool[] open) : IVariantChoice
    {
        public bool TryNode(string nodeId, out CompiledNode? variant)
        {
            variant = null;
            if (!owner._variants.TryGetValue(nodeId, out var space))
            {
                return true;
            }

            if (!Decided(space))
            {
                return false;
            }

            variant = space.Variants[space.IndexOf(new RequestArms(combination))];
            return true;
        }

        public bool TryTap(string tapId, out CompiledTap? variant)
        {
            variant = null;
            if (!owner._taps.TryGetValue(tapId, out var space))
            {
                return true;
            }

            if (!Decided(space))
            {
                return false;
            }

            variant = space.Variants[space.IndexOf(new RequestArms(combination))];
            return true;
        }

        private bool Decided(VariantSpace space)
        {
            foreach (var layer in space.Layers)
            {
                if (open[layer])
                {
                    return false;
                }
            }

            return true;
        }
    }

    private string ChangedBy(int layer, DataFlowScope scope)
    {
        var changed = new List<string>();
        foreach (var id in scope.Nodes)
        {
            if (_variants.TryGetValue(id, out var v) && v.Layers.IndexOf(layer) >= 0)
            {
                changed.Add($"node '{id}'");
            }
        }

        foreach (var id in scope.Taps)
        {
            if (_taps[id].Layers.IndexOf(layer) >= 0)
            {
                changed.Add($"tap '{id}'");
            }
        }

        return string.Join(", ", changed);
    }

    private static List<T> Compiled<T>(T?[] variants)
        where T : class
    {
        var compiled = new List<T>();
        var seen = new HashSet<T>(ReferenceEqualityComparer.Instance);
        foreach (var variant in variants)
        {
            if (variant is not null && seen.Add(variant))
            {
                compiled.Add(variant);
            }
        }

        return compiled;
    }

    /// <param name="quiet">An error is neither reported nor remembered: the caller reports another combination for it.</param>
    /// <returns>Whether the combination has an error, also when it was checked before.</returns>
    private bool Check(
        int[] combination, ImmutableArray<TimelineSlot> timeline, Dictionary<string, TimelineSlot> fallbacks, OutputPlan output, Dictionary<string, bool> seen,
        CombinationReport report, bool quiet = false)
    {
        combination = Running(combination);
        var key = string.Join(",", combination);
        if (seen.TryGetValue(key, out var failed))
        {
            return failed;
        }

        var assigned = new List<ArmPatch>();
        foreach (var arm in combination)
        {
            if (arm >= 0)
            {
                assigned.Add(_arms[arm]);
            }
        }

        var start = _diagnostics.Count;
        var compiled = CheckArms(combination, assigned, timeline, fallbacks, output, start);
        failed = !compiled;
        var items = _diagnostics.Items;
        for (var i = start; i < items.Count && !failed; i++)
        {
            failed = items[i].IsError;
        }

        if (compiled && _counted.Add(key))
        {
            report.Checked++;
        }

        if (quiet && failed)
        {
            _diagnostics.RemoveFrom(start);
            return true;
        }

        seen[key] = failed;
        Settle(start, assigned);
        return failed;
    }

    /// <summary>Checks the variants that <paramref name="combination"/> selects, reporting from <paramref name="start"/>.</summary>
    /// <returns>False when one of them failed to compile: that was reported there, and only how the columns are declared
    /// is checked, since a compile error at a reader may come from a column this combination declares otherwise.</returns>
    private bool CheckArms(
        int[] combination, List<ArmPatch> assigned, ImmutableArray<TimelineSlot> timeline, Dictionary<string, TimelineSlot> fallbacks, OutputPlan output,
        int start)
    {
        var arms = new RequestArms(combination);
        var failed = false;
        foreach (var (_, v) in _variants)
        {
            failed |= v.Failed[v.IndexOf(arms)];
        }

        var taps = new List<CompiledTap>();
        foreach (var (_, t) in _taps)
        {
            var index = t.IndexOf(arms);
            failed |= t.Failed[index];
            if (t.Variants[index] is { } tap)
            {
                taps.Add(tap);
            }
        }

        var nodes = new List<CompiledNode>();
        foreach (var slot in timeline)
        {
            if (slot.Select(arms) is { } node)
            {
                nodes.Add(node);
            }
        }

        var selectedFallbacks = new Dictionary<string, CompiledNode>(StringComparer.Ordinal);
        foreach (var (id, slot) in fallbacks)
        {
            if (slot.Select(arms) is { } node)
            {
                selectedFallbacks[id] = node;
            }
        }

        ValidateImplicitDeclarations(nodes, selectedFallbacks, assigned);
        if (failed)
        {
            return false;
        }

        _builder.ValidateDataFlow(nodes, selectedFallbacks, output, _pipelineLabel, taps);
        if (assigned.Count > 0)
        {
            ValidateNames(nodes, selectedFallbacks, taps, output, assigned, start); // without an arm: ValidateBaselineAlone
        }

        return true;
    }

    private void ValidatePairs()
    {
        var writes = new Dictionary<int, Dictionary<int, string>>();
        var addedReads = new Dictionary<int, Dictionary<int, ArmRead>>();
        foreach (var arm in _arms)
        {
            if (arm.Valid)
            {
                DescribeArm(arm, out var w, out var r);
                writes[arm.Index] = w;
                addedReads[arm.Index] = r;
            }
        }

        foreach (var a in _arms)
        {
            foreach (var b in _arms)
            {
                if (b.Index <= a.Index || !a.Valid || !b.Valid || a.LayerIndex == b.LayerIndex)
                {
                    continue;
                }

                var resolves = _yields.Yields(a.ExperimentIndex, b.ExperimentIndex) || _yields.Yields(b.ExperimentIndex, a.ExperimentIndex)
                    ? YieldResolves(a.ExperimentIndex, b.ExperimentIndex)
                    : null;
                foreach (var conflict in MergePatchAnalyzer.FindConflicts(a.Footprint, b.Footprint))
                {
                    if (IsAddition(a, conflict.First) && IsAddition(b, conflict.Second))
                    {
                        continue; // identical re-adds are fine; different ones are ADD_CONFLICT
                    }

                    if (resolves is not null)
                    {
                        resolves.Add("PATCH_CONFLICT " + conflict.First.Path + (conflict.First.Path.Equals(conflict.Second.Path) ? string.Empty : " / " + conflict.Second.Path));
                        continue;
                    }

                    _diagnostics.Error("PATCH_CONFLICT", a.Artifact, a.PointerPrefix + conflict.First.Path,
                        $"Arms '{a.Id}' and '{b.Id}' (layers '{_layers[a.LayerIndex]}' and '{_layers[b.LayerIndex]}') can be assigned to the same request and both change '{conflict.First.Path}'"
                        + (conflict.First.Path.Equals(conflict.Second.Path) ? "." : $" / '{conflict.Second.Path}'.")
                        + (SameChange(conflict) ? " They make the same change, which still conflicts: on a request in both, each one's change is already made by the other, so an experiment whose other arms leave the path alone sees no effect of it there." : string.Empty),
                        "put the experiments in the same layer so their arms exclude each other, combine them into one experiment, "
                        + $"or let one take the other's traffic where both are assigned: {YieldHint(a, b)}");
                }

                PlaceholderConflicts(a, b, resolves);
                PlaceholderConflicts(b, a, resolves);
                Interactions(a, b, writes, addedReads, resolves);
                Interactions(b, a, writes, addedReads, resolves);
            }
        }
    }

    /// <summary>
    /// '{}' changes nothing in the baseline, but merged after <paramref name="deleting"/> deletes or replaces that object,
    /// it creates it again: which one the two arms run depends on the order of their layers.
    /// </summary>
    private void PlaceholderConflicts(ArmPatch deleting, ArmPatch naming, SortedSet<string>? resolves)
    {
        foreach (var op in deleting.Footprint)
        {
            if (op.Kind == PatchOpKind.Add)
            {
                continue;
            }

            foreach (var placeholder in naming.Placeholders)
            {
                if (!op.Path.IsPrefixOf(placeholder))
                {
                    continue;
                }

                if (resolves is not null)
                {
                    resolves.Add("PATCH_CONFLICT " + op.Path + (op.Path.Equals(placeholder) ? string.Empty : " / " + placeholder));
                }
                else
                {
                    _diagnostics.Error("PATCH_CONFLICT", naming.Artifact, naming.PointerPrefix + op.Path,
                        $"Arms '{naming.Id}' and '{deleting.Id}' (layers '{_layers[naming.LayerIndex]}' and '{_layers[deleting.LayerIndex]}') can be assigned to the same request. "
                        + $"'{naming.Id}' sets '{placeholder}' to {{}}, which changes nothing by itself, but merged after '{deleting.Id}' "
                        + $"{(op.Kind == PatchOpKind.Delete ? "deletes" : "replaces")} '{op.Path}', it creates an object there again, so what a request in both runs depends on the order of the layers.",
                        $"remove '{op.Path}' from the patch of '{naming.Id}'; or let one take the other's traffic where both are assigned: {YieldHint(naming, deleting)}");
                }

                break;
            }
        }
    }

    private static bool SameChange(FootprintConflict conflict) =>
        conflict.First.Path.Equals(conflict.Second.Path) && ArmAnalyzer.JsonEquals(conflict.First.Value, conflict.Second.Value);

    private SortedSet<string> YieldResolves(int a, int b)
    {
        var key = a < b ? (a, b) : (b, a);
        if (!_yieldResolves.TryGetValue(key, out var set))
        {
            set = new SortedSet<string>(StringComparer.Ordinal);
            _yieldResolves[key] = set;
        }

        return set;
    }

    private string YieldHint(ArmPatch a, ArmPatch b) =>
        $"in the release, \"{a.ExperimentId}\": {{ \"layer\": \"{_layers[a.LayerIndex]}\", \"yields_to\": [\"{b.ExperimentId}\"] }}";

    /// <param name="resolves">Where the interactions go when a yield keeps the two arms from running together: no
    /// warning, and no reviewed interaction is used up by them.</param>
    private void Interactions(
        ArmPatch a, ArmPatch b, Dictionary<int, Dictionary<int, string>> writes, Dictionary<int, Dictionary<int, ArmRead>> addedReads, SortedSet<string>? resolves)
    {
        foreach (var (key, node) in writes[a.Index])
        {
            var (name, flow) = Footprinted(key);
            if (a.Index < b.Index && flow && writes[b.Index].TryGetValue(key, out var otherNode) && resolves is not null)
            {
                resolves.Add("INTERACTION_FLOW_COLUMN " + name);
            }
            else if (a.Index < b.Index && flow && writes[b.Index].TryGetValue(key, out otherNode) && !Reviewed(a, b, name))
            {
                _diagnostics.Warning("INTERACTION_FLOW_COLUMN", a.Artifact, a.PointerPrefix + "/nodes/" + JsonPointer.Escape(node),
                    $"Arms '{a.Id}' ('{node}') and '{b.Id}' ('{otherNode}') can be assigned together and both add a node writing flow column '{name}'.",
                    ReviewHint(a, b, name));
            }

            if (addedReads[b.Index].TryGetValue(key, out var read) && resolves is not null)
            {
                resolves.Add("INTERACTION_READ " + name);
            }
            else if (addedReads[b.Index].TryGetValue(key, out read) && !Reviewed(a, b, name))
            {
                var reader = read.Node;
                var how = read.Fallback is { } fallback
                    ? $"As '{b.Id}' changes node '{reader}', it fails over to '{fallback}', reading '{name}'"
                    : $"Node '{reader}' added by '{b.Id}' reads '{name}'";
                _diagnostics.Warning("INTERACTION_READ", b.Artifact, b.PointerPrefix + "/nodes/" + JsonPointer.Escape(reader),
                    $"{how}, which '{a.Id}' writes in the node it adds, '{node}'; the two arms can be assigned together.",
                    ReviewHint(b, a, name));
            }
        }
    }

    /// <summary>The column as interactions and their reviews name it: a sub-pipeline's as <c>&lt;sub-pipeline&gt;/&lt;column&gt;</c>.</summary>
    private (string Name, bool Flow) Footprinted(int key)
    {
        var scope = _request.SubPipeline is { } sub ? sub + "/" : string.Empty;
        if (key >= 0)
        {
            var column = _builder.Schema.Columns[key];
            return (scope + column.Name, column.Flow);
        }

        var field = _builder.Schema.ContextFields[~key];
        return (scope + "req." + field.Name, field.Flow);
    }

    private string ReviewHint(ArmPatch a, ArmPatch b, string column) =>
        $"if the two may compose, record the review in '{a.ExperimentId}': \"reviewed_interactions\": {{ \"{b.ExperimentId}\": [\"{column}\"] }}; " +
        $"otherwise put the experiments in the same layer, or let one yield to the other where both are assigned: {YieldHint(a, b)}";

    private void ValidateYields(ImmutableArray<TimelineSlot> timeline, Dictionary<string, TimelineSlot> fallbacks, OutputPlan? output)
    {
        // With an error anywhere, conflicts and interactions are not all known (as for reviewed interactions), and checking
        // a pair would find the release's own mistakes.
        if (_diagnostics.HasErrors || output is null)
        {
            return;
        }

        foreach (var (from, to, release, pointer) in _yieldDeclarations)
        {
            var resolves = YieldResolves(from, to);
            if (resolves.Count == 0)
            {
                foreach (var a in _experiments[from].Arms)
                {
                    foreach (var b in _experiments[to].Arms)
                    {
                        FailsTogether(_arms[a], _arms[b], resolves, timeline, fallbacks, output);
                    }
                }
            }

            if (resolves.Count == 0)
            {
                _diagnostics.Warning("YIELD_UNUSED", release, pointer,
                    $"'{_experiments[from].Id}' yields to '{_experiments[to].Id}', but their arms change no node or tap in common, neither conflict nor interact, and pass the checks together: it only costs '{_experiments[from].Id}' the traffic '{_experiments[to].Id}' runs on.",
                    "remove the entry");
            }
        }
    }

    /// <summary>
    /// Adds what fails when <paramref name="a"/> and <paramref name="b"/> run together, which the yield prevents: arms can
    /// fail together without conflicting or interacting (one moves a node that a node the other adds reads). A node or tap
    /// both change has no variant compiled for the two (<c>VARIANT</c>); it is not compiled here either, since compiling
    /// one no request runs would bind and call what it names.
    /// </summary>
    private void FailsTogether(
        ArmPatch a, ArmPatch b, SortedSet<string> resolves, ImmutableArray<TimelineSlot> timeline, Dictionary<string, TimelineSlot> fallbacks, OutputPlan output)
    {
        var both = false;
        foreach (var (id, v) in _variants)
        {
            if (Changes(v, a) && Changes(v, b))
            {
                resolves.Add("VARIANT /nodes/" + JsonPointer.Escape(id));
                both = true;
            }
        }

        foreach (var (id, t) in _taps)
        {
            if (Changes(t, a) && Changes(t, b))
            {
                resolves.Add("VARIANT /log_taps/" + JsonPointer.Escape(id));
                both = true;
            }
        }

        if (both)
        {
            return; // there the slot of the two holds the variant of the one not yielding
        }

        var pair = NewCombination();
        pair[a.LayerIndex] = a.Index;
        pair[b.LayerIndex] = b.Index;
        var start = _diagnostics.Count;
        CheckArms(pair, [a, b], timeline, fallbacks, output, start);
        foreach (var d in _diagnostics.RemoveFrom(start))
        {
            if (d.IsError)
            {
                resolves.Add(d.Code + " " + d.Pointer);
            }
        }
    }

    private static bool Changes(VariantSpace space, ArmPatch arm)
    {
        var layer = space.Layers.IndexOf(arm.LayerIndex);
        return layer >= 0 && space.LocalIndex[layer].ContainsKey(arm.Index);
    }

    private List<YieldReport> YieldReports()
    {
        var reports = new List<YieldReport>(_yieldDeclarations.Count);
        foreach (var (from, to, _, _) in _yieldDeclarations)
        {
            var resolves = _yieldResolves.TryGetValue(from < to ? (from, to) : (to, from), out var set) ? new List<string>(set) : new List<string>();
            reports.Add(new YieldReport(_experiments[from].Id, _experiments[to].Id, resolves));
        }

        reports.Sort(static (x, y) => string.CompareOrdinal(x.Experiment, y.Experiment) is var c && c != 0 ? c : string.CompareOrdinal(x.To, y.To));
        return reports;
    }

    /// <summary>Whether either experiment recorded the interaction on <paramref name="column"/> as reviewed; marks what matched.</summary>
    private bool Reviewed(ArmPatch a, ArmPatch b, string column) => Reviewed(a.ExperimentId, b.ExperimentId, column) | Reviewed(b.ExperimentId, a.ExperimentId, column);

    private bool Reviewed(string experiment, string other, string column)
    {
        if (_reviewed.TryGetValue(experiment, out var reviewed) && reviewed.Columns.TryGetValue(other, out var columns) && columns.Contains(column))
        {
            _reviewUsed.Add((experiment, other, column));
            return true;
        }

        return false;
    }

    private void ValidateReviewedInteractions()
    {
        // With an error anywhere, interactions are not known: an arm whose patch or node did not compile has none to
        // find.
        if (_diagnostics.HasErrors)
        {
            return;
        }

        var placed = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (id, _, _) in _experiments)
        {
            placed[id] = placed.Count;
        }

        foreach (var (experiment, (artifact, reviewed)) in _reviewed)
        {
            foreach (var (other, columns) in reviewed)
            {
                if (!placed.TryGetValue(other, out var otherIndex))
                {
                    continue;
                }

                var index = placed[experiment];
                var hint = _yields.Yields(index, otherIndex) ? $"remove the entry: '{experiment}' yields to '{other}', so the two never run together"
                    : _yields.Yields(otherIndex, index) ? $"remove the entry: '{other}' yields to '{experiment}', so the two never run together"
                    : "remove the entry: the experiments share a layer, or neither adds a node that interacts on the column";
                for (var i = 0; i < columns.Count; i++)
                {
                    if (!_reviewUsed.Contains((experiment, other, columns[i])))
                    {
                        _diagnostics.Warning("INTERACTION_REVIEW_UNUSED", artifact, $"/reviewed_interactions/{JsonPointer.Escape(other)}/{i}",
                            $"No interaction between '{experiment}' and '{other}' on '{columns[i]}' needs a review in this release.", hint);
                    }
                }
            }
        }
    }

    private void DescribeArm(ArmPatch arm, out Dictionary<int, string> writes, out Dictionary<int, ArmRead> addedReads)
    {
        writes = new Dictionary<int, string>();
        addedReads = new Dictionary<int, ArmRead>();
        var only = OnlyArm(arm.Index);
        foreach (var nodeId in arm.TouchedNodes)
        {
            if (!_variants.TryGetValue(nodeId, out var v))
            {
                continue;
            }

            var index = v.IndexOf(only);
            var node = v.Variants[index];
            if (node is null)
            {
                continue;
            }

            // Only a read of the current version counts: a pinned one (col.x@node) does not see a writer another arm
            // adds, and a read changed from pinned to current is a new dependency.
            var baseline = arm.AddedNodes.Contains(nodeId) ? null : v.Variants[v.IndexOf(RequestArms.None)];
            foreach (var output in node.Outputs)
            {
                if (baseline is null || !Writes(baseline, output.LogicalId))
                {
                    writes.TryAdd(output.LogicalId, nodeId);
                }
            }

            foreach (var read in node.CurrentReads)
            {
                if (baseline is null || baseline.CurrentReads.IndexOf(read) < 0)
                {
                    addedReads.TryAdd(read, new ArmRead(nodeId, null));
                }
            }

            foreach (var output in node.RequestOutputs)
            {
                if (baseline is null || !WritesRequest(baseline, output.ContextId))
                {
                    writes.TryAdd(~output.ContextId, nodeId);
                }
            }

            foreach (var read in node.RequestReads)
            {
                if (baseline is null || baseline.RequestReads.IndexOf(read) < 0)
                {
                    addedReads.TryAdd(~read, new ArmRead(nodeId, null));
                }
            }

            // A node's fallback reads when the node fails: an arm that turns the fallback on, or points the node at another
            // one, adds what that fallback reads. Compared with what the baseline's node could reach (itself and
            // its own fallback), so a fallback the baseline already ran adds nothing, and one no node reaches counts nowhere.
            if (FallbackOf(node, only) is { } fallback)
            {
                var baselineFallback = baseline is null ? null : FallbackOf(baseline, RequestArms.None);
                foreach (var read in fallback.CurrentReads)
                {
                    if (baseline is null || (baseline.CurrentReads.IndexOf(read) < 0 && (baselineFallback is null || baselineFallback.CurrentReads.IndexOf(read) < 0)))
                    {
                        addedReads.TryAdd(read, new ArmRead(nodeId, fallback.NodeId));
                    }
                }

                foreach (var read in fallback.RequestReads)
                {
                    if (baseline is null || (baseline.RequestReads.IndexOf(read) < 0 && (baselineFallback is null || baselineFallback.RequestReads.IndexOf(read) < 0)))
                    {
                        addedReads.TryAdd(~read, new ArmRead(nodeId, fallback.NodeId));
                    }
                }
            }
        }

        CompiledNode? FallbackOf(CompiledNode primary, RequestArms arms) =>
            primary.OnFailure == FailurePolicy.Fallback && primary.FallbackNodeId is { } id && _variants.TryGetValue(id, out var fv)
                ? fv.Variants[fv.IndexOf(arms)]
                : null;

        static bool WritesRequest(CompiledNode node, int contextId)
        {
            foreach (var output in node.RequestOutputs)
            {
                if (output.ContextId == contextId)
                {
                    return true;
                }
            }

            return false;
        }

        static bool Writes(CompiledNode node, int logical)
        {
            foreach (var output in node.Outputs)
            {
                if (output.LogicalId == logical)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private readonly record struct ArmRead(string Node, string? Fallback);

    private static bool IsAddition(ArmPatch arm, PatchOperation op)
    {
        if (op.Kind != PatchOpKind.Add || op.Path.Depth != 2)
        {
            return false;
        }

        return arm.Additions.TryGetValue(op.Path.Tokens[0], out var entries) && entries.ContainsKey(op.Path.Tokens[1]);
    }

    private void ValidateArmsIndependently()
    {
        var plain = WithoutExperiments(_request);
        foreach (var arm in _arms)
        {
            if (!arm.Valid)
            {
                continue;
            }

            var scratch = new DiagnosticBag();
            var merged = _view.Apply(arm.Patch, scratch, arm.Artifact, arm.PointerPrefix);
            if (merged is not null)
            {
                new UnifiedCompilation(plain, _environment, merged, scratch, buildPlan: false, _bindings).Run();
            }

            var arms = new[] { arm };
            foreach (var d in scratch.Items)
            {
                if (!d.IsError || !Undeclared(d, arm))
                {
                    Report(d, arms);
                }
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="d"/> is an unknown name at or below a reader where the release reports
    /// <c>NAME_NOT_DECLARED</c> with only <paramref name="arm"/> assigned, which is what compiling the arm alone sees: a
    /// name only another arm declares is that at its reader, and an unknown name there in that compile. Compared as
    /// found, not as attributed: the reader and a site below it can be reported in different files.
    /// </summary>
    private bool Undeclared(ConfigDiagnostic d, ArmPatch arm)
    {
        if (d.Artifact != _pipelineLabel || d.Code is not ("EXPR_UNKNOWN_NAME" or "COLUMN_UNKNOWN"))
        {
            return false;
        }

        foreach (var (reader, alone) in _undeclared)
        {
            if (alone == arm && (d.Pointer == reader || d.Pointer.StartsWith(reader + "/", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Compiles the bare baseline on its own whenever there is an arm: the unified schema has whatever any arm
    /// declares, so an invalid baseline could resolve there, and removing that experiment (a revocation, which does not
    /// compile again) would publish a release no node can load.
    /// </summary>
    private void ValidateBaselineAlone()
    {
        var needed = false;
        foreach (var arm in _arms)
        {
            needed |= arm.Valid;
        }

        if (!needed)
        {
            return;
        }

        var found = new HashSet<(string, string, string)>();
        foreach (var d in _diagnostics.Items)
        {
            found.Add((d.Code, d.Artifact, d.Pointer));
        }

        var scratch = new DiagnosticBag();
        new UnifiedCompilation(WithoutExperiments(_request), _environment, _view, scratch, buildPlan: false, _bindings).Run();
        foreach (var d in scratch.Items)
        {
            if (!found.Contains((d.Code, d.Artifact, d.Pointer)))
            {
                Report(d, Array.Empty<ArmPatch>());
            }
        }
    }

    private int[] NewCombination()
    {
        var combination = new int[_layers.Count];
        Array.Fill(combination, -1);
        return combination;
    }

    private long Combinations(SortedDictionary<int, List<int>> choices, List<int> layers)
    {
        var product = Product(choices, layers);
        if (_yields.IsEmpty || product <= _request.MaxCombinationsChecked)
        {
            return product;
        }

        var count = Enumerate(choices, layers, visit: null, limit: (long)_request.MaxCombinationsChecked + 1);
        return count > _request.MaxCombinationsChecked ? long.MaxValue : count;
    }

    private static long Product(SortedDictionary<int, List<int>> choices, List<int> layers)
    {
        long product = 1;
        foreach (var layer in layers)
        {
            product *= choices[layer].Count + 1;
            if (product > int.MaxValue)
            {
                return long.MaxValue;
            }
        }

        return product;
    }

    /// <summary>
    /// Every combination of the given layers (each: not assigned, or one of its arms) that runs, in order (the first
    /// layer varying slowest, "not assigned" first).
    /// </summary>
    private long Enumerate(SortedDictionary<int, List<int>> choices, List<int> layers, Action<int[]>? visit, long limit = long.MaxValue)
    {
        // Iterative: a scope can span more layers than a thread's stack has frames for.
        var combination = NewCombination();
        if (layers.Count == 0)
        {
            visit?.Invoke(combination);
            return 1;
        }

        var digits = new int[layers.Count]; // per layer: 0 not assigned, d its choice d - 1
        long count = 0;
        var depth = 0;
        while (true)
        {
            // The layers to depth are set and run together; a deeper layer starts not assigned, which always runs.
            if (depth < layers.Count - 1)
            {
                depth++;
                continue;
            }

            count++;
            visit?.Invoke((int[])combination.Clone());
            if (count >= limit)
            {
                return count;
            }

            while (true)
            {
                var options = choices[layers[depth]];
                var next = digits[depth] + 1;
                while (next <= options.Count && !RunsWith(options[next - 1], combination, layers, depth))
                {
                    next++;
                }

                if (next <= options.Count)
                {
                    digits[depth] = next;
                    combination[layers[depth]] = options[next - 1];
                    break;
                }

                digits[depth] = 0;
                combination[layers[depth]] = -1;
                if (--depth < 0)
                {
                    return count;
                }
            }
        }
    }

    /// <summary>Whether <paramref name="arm"/> runs with every arm already in <paramref name="combination"/>.</summary>
    private bool RunsWith(int arm, int[] combination)
    {
        if (_yields.IsEmpty)
        {
            return true;
        }

        var experiment = _arms[arm].ExperimentIndex;
        foreach (var other in combination)
        {
            if (other >= 0 && other != arm && (_yields.Yields(experiment, _arms[other].ExperimentIndex) || _yields.Yields(_arms[other].ExperimentIndex, experiment)))
            {
                return false;
            }
        }

        return true;
    }

    private bool RunsWith(int arm, int[] combination, List<int> layers, int depth)
    {
        if (_yields.IsEmpty)
        {
            return true;
        }

        var experiment = _arms[arm].ExperimentIndex;
        for (var i = 0; i < depth; i++)
        {
            var other = combination[layers[i]];
            if (other >= 0 && (_yields.Yields(experiment, _arms[other].ExperimentIndex) || _yields.Yields(_arms[other].ExperimentIndex, experiment)))
            {
                return false;
            }
        }

        return true;
    }
}
