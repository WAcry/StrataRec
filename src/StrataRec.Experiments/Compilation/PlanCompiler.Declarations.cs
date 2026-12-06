using System.Globalization;
using StrataRec.Artifacts.Json;
using StrataRec.Expressions;
using StrataRec.Pipeline.Planning;

namespace StrataRec.Experiments.Compilation;

internal sealed partial class UnifiedCompilation
{
    private HashSet<string>? _extraLeaves;
    private (int Start, int End) _flowErrors; // the current combination's other checks, for ReportedAt

    /// <summary>
    /// The compile order is the one <see cref="CompileVariants"/> uses.
    /// </summary>
    /// <remarks>
    /// An arm whose additions are all it changes is never part of a combination checked here: that it is not assigned
    /// is the case to check, since a reader cannot rely on an arm of another layer, which a request may not get.
    /// </remarks>
    private void ValidateNames(
        List<CompiledNode> nodes, Dictionary<string, CompiledNode> fallbacks, List<CompiledTap> taps, OutputPlan output, List<ArmPatch> assigned,
        int start)
    {
        _flowErrors = (start, _diagnostics.Count);
        var ordered = new List<CompiledNode>(nodes);
        ordered.Sort(static (a, b) => a.Order != b.Order ? a.Order!.Value.CompareTo(b.Order!.Value) : string.CompareOrdinal(a.NodeId, b.NodeId));
        var later = new List<CompiledNode>(fallbacks.Count);
        foreach (var (_, fallback) in fallbacks)
        {
            later.Add(fallback);
        }

        later.Sort(static (a, b) => string.CompareOrdinal(a.NodeId, b.NodeId));
        for (var i = 0; i < ordered.Count; i++)
        {
            var node = ordered[i];
            foreach (var name in node.Requires)
            {
                Declared(name, "Node", node.NodeId, node.Pointer, ordered, i, later, 0, assigned);
            }
        }

        for (var i = 0; i < later.Count; i++)
        {
            var fallback = later[i];
            foreach (var name in fallback.Requires)
            {
                Declared(name, "Fallback", fallback.NodeId, fallback.Pointer, ordered, ordered.Count, later, i, assigned);
            }
        }

        foreach (var tap in taps)
        {
            foreach (var name in tap.Requires)
            {
                Declared(name, "Tap", tap.TapId, "/log_taps/" + JsonPointer.Escape(tap.TapId), ordered, ordered.Count, later, later.Count, assigned);
            }
        }

        foreach (var (column, expression) in output.Columns)
        {
            foreach (var symbol in expression.Names)
            {
                if (symbol.Kind is SymbolKind.Column or SymbolKind.Param or SymbolKind.Context)
                {
                    Declared(new NameRef(symbol.Kind, symbol.Id), "Output column", column, "/output/columns/" + JsonPointer.Escape(column), ordered, ordered.Count, later, later.Count, assigned);
                }
            }
        }

        foreach (var (value, expression) in output.Values)
        {
            foreach (var symbol in expression.Names)
            {
                if (symbol.Kind is SymbolKind.Param or SymbolKind.Context)
                {
                    Declared(new NameRef(symbol.Kind, symbol.Id), "Output value", value, "/output/values/" + JsonPointer.Escape(value), ordered, ordered.Count, later, later.Count, assigned);
                }
            }
        }
    }

    private void ValidateImplicitDeclarations(List<CompiledNode> nodes, Dictionary<string, CompiledNode> fallbacks, List<ArmPatch> assigned)
    {
        foreach (var node in nodes)
        {
            ValidateImplicitDeclaration(node, "Node", assigned);
        }

        foreach (var (_, fallback) in fallbacks)
        {
            ValidateImplicitDeclaration(fallback, "Fallback", assigned);
        }
    }

    private void ValidateImplicitDeclaration(CompiledNode node, string kind, List<ArmPatch> assigned)
    {
        foreach (var declaration in node.Declares)
        {
            var column = _builder.Schema.Columns[declaration.Logical];
            if (!IsAddition("columns", column.Name) || AddedBy("columns", column.Name, assigned)
                || (declaration.Type == column.Type && !column.HasDefault && !column.Flow))
            {
                continue;
            }

            var declared = column.Type + (column.HasDefault ? " with a default" : string.Empty) + (column.Flow ? " as a flow column" : string.Empty);
            var arms = DeclaringArms("columns", column.Name, null, out var count);
            _diagnostics.Error("COLUMN_TYPE_MISMATCH", _pipelineLabel, node.Pointer,
                $"{kind} '{node.NodeId}' writes 'col.{column.Name}' as {declaration.Type}, which declares it here, but {arms} "
                + $"{(count == 1 ? "declares" : "declare")} it as {declared}, and {(count == 1 ? "it is not" : "none of them is")} assigned "
                + "with it here: a column is the same in every arm combination.",
                $"declare it in the baseline as {arms} {(count == 1 ? "does" : "do")}, so that every combination has the declaration; "
                + $"or, if no arm rewrites it, declare it in {(count == 1 ? "that arm" : "each of them")} as '{node.NodeId}' writes it: {declaration.Type}, "
                + "without a default, not as a flow column");
        }
    }

    private void Declared(
        NameRef name, string kind, string reader, string pointer, List<CompiledNode> ordered, int nodes, List<CompiledNode> later, int fallbacks,
        List<ArmPatch> assigned)
    {
        var schema = _builder.Schema;
        string written;
        string why;
        string hint;
        switch (name.Kind)
        {
            case SymbolKind.Column when schema.Columns[name.Id] is { Kind: ColumnKind.Output } column:
            {
                if (AddedBy("columns", column.Name, assigned) || (!IsAddition("columns", column.Name) && !column.Implicit)
                    || DeclaresBefore(name.Id, ordered, nodes, later, fallbacks))
                {
                    return;
                }

                string? after = null;
                for (var j = nodes; j < ordered.Count && after is null; j++)
                {
                    if (Writes(ordered[j], name.Id))
                    {
                        after = $"'{ordered[j].NodeId}' (order {ordered[j].Order?.ToString(CultureInfo.InvariantCulture)}) writes it after";
                    }
                }

                written = "col." + column.Name;
                var declaring = AddingArms("columns", column.Name, null);
                why = (declaring.Length > 0 ? declaring + "; " : "the node writing it declares it, and here ") + (after ?? "no node writes it before");
                hint = $"declare it under /columns (e.g. \"{column.Name}\": {{ \"type\": \"{column.Type.AsNullable()}\" }}) in the baseline or in the arm " +
                    $"that reads it, so that it exists wherever '{reader}' does; or keep a node that writes it before '{reader}' in every arm combination";
                break;
            }

            case SymbolKind.Column when schema.Columns[name.Id] is { Kind: ColumnKind.Feature } feature:
                if (FeatureSection(feature.Name) is not { } section || AddedBy(section, feature.Name, assigned))
                {
                    return;
                }

                written = "col." + feature.Name;
                why = AddingArms(section, feature.Name, null);
                hint = Declare(reader);
                break;
            case SymbolKind.Context when schema.ContextFields[name.Id] is { Kind: ContextFieldKind.RequestColumn } requestColumn:
                if (!IsAddition("request_columns", requestColumn.Name) || AddedBy("request_columns", requestColumn.Name, assigned))
                {
                    return;
                }

                written = "req." + requestColumn.Name;
                why = AddingArms("request_columns", requestColumn.Name, null);
                hint = Declare(reader);
                break;
            case SymbolKind.Context when schema.ContextFields[name.Id] is { FeatureIndex: >= 0 } field:
                if (FeatureSection(field.Name) is not { } contextSection || AddedBy(contextSection, field.Name, assigned))
                {
                    return;
                }

                written = "ctx." + field.Name;
                why = AddingArms(contextSection, field.Name, null);
                hint = Declare(reader);
                break;
            case SymbolKind.Param:
                var leaf = schema.Params[name.Id];
                if (!IsExtraLeaf(leaf) || LeafAddedBy(leaf, assigned))
                {
                    return;
                }

                written = "param." + leaf.Name;
                why = AddingArms("param_schema", leaf.MapName is null ? leaf.Name : null, leaf.Name);
                hint = Declare(reader);
                break;
            default:
                return; // the entity id and request fields are the baseline's
        }

        if (!ReportedAt(pointer))
        {
            _diagnostics.Error("NAME_NOT_DECLARED", _pipelineLabel, pointer, $"{kind} '{reader}' reads '{written}', which is not declared here: {why}.", hint);
        }
    }

    private bool ReportedAt(string pointer)
    {
        var items = _diagnostics.Items;
        for (var i = _flowErrors.Start; i < _flowErrors.End; i++)
        {
            var at = items[i].Pointer;
            if (items[i].IsError && at.StartsWith(pointer, StringComparison.Ordinal) && (at.Length == pointer.Length || at[pointer.Length] == '/'))
            {
                return true;
            }
        }

        return false;
    }

    private static string Declare(string reader) =>
        $"declare it in the baseline, or in the arm that adds '{reader}' or changes it to read it: an arm's own declaration exists wherever its readers do";

    private static bool DeclaresBefore(int logical, List<CompiledNode> ordered, int nodes, List<CompiledNode> later, int fallbacks)
    {
        for (var j = 0; j < nodes; j++)
        {
            if (Writes(ordered[j], logical))
            {
                return true;
            }
        }

        for (var j = 0; j < fallbacks; j++)
        {
            if (Writes(later[j], logical))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Writes(CompiledNode node, int logical)
    {
        foreach (var declaration in node.Declares)
        {
            if (declaration.Logical == logical)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a name's declaration may differ between combinations, so <see cref="ValidateNames"/> depends on which arms
    /// are assigned (<see cref="PlanBuilder.DataFlowScopes"/>): a column without a declaration, or a name an arm adds.
    /// </summary>
    private bool Conditional(NameRef name)
    {
        var schema = _builder.Schema;
        return name.Kind switch
        {
            SymbolKind.Column => schema.Columns[name.Id] is var column
                && (column.Kind == ColumnKind.Output ? column.Implicit || IsAddition("columns", column.Name) : column.Kind == ColumnKind.Feature && FeatureSection(column.Name) is not null),
            SymbolKind.Context => schema.ContextFields[name.Id] is var field
                && (field.Kind == ContextFieldKind.RequestColumn ? IsAddition("request_columns", field.Name) : field.FeatureIndex >= 0 && FeatureSection(field.Name) is not null),
            SymbolKind.Param => IsExtraLeaf(schema.Params[name.Id]),
            _ => false,
        };
    }

    private string? FeatureSection(string feature) =>
        IsAddition("features", feature) ? "features" : IsAddition("derived_features", feature) ? "derived_features" : null;

    private bool IsAddition(string section, string entry) => _additions.TryGetValue(section, out var entries) && entries.ContainsKey(entry);

    private static bool AddedBy(string section, string entry, List<ArmPatch> assigned)
    {
        foreach (var arm in assigned)
        {
            if (arm.Additions.TryGetValue(section, out var entries) && entries.ContainsKey(entry))
            {
                return true;
            }
        }

        return false;
    }

    private string AddingArms(string section, string? entry, string? leaf)
    {
        var arms = DeclaringArms(section, entry, leaf, out var count);
        return count switch
        {
            0 => string.Empty,
            1 => $"only {arms} declares it, and it is not assigned with it here",
            _ => $"only {arms} declare it, and none of them is assigned with it here",
        };
    }

    private string DeclaringArms(string section, string? entry, string? leaf, out int count)
    {
        var arms = new List<string>();
        foreach (var arm in _arms)
        {
            if (arm.Valid && ((entry is not null && arm.Additions.TryGetValue(section, out var entries) && entries.ContainsKey(entry))
                || (leaf is not null && arm.ExtraParamLeaves.Contains(leaf))))
            {
                arms.Add($"'{arm.Id}'");
            }
        }

        count = arms.Count;
        return string.Join(", ", arms);
    }

    private bool IsExtraLeaf(ParamLeaf leaf)
    {
        if (_extraLeaves is null)
        {
            _extraLeaves = new HashSet<string>(StringComparer.Ordinal);
            foreach (var arm in _arms)
            {
                if (arm.Valid)
                {
                    _extraLeaves.UnionWith(arm.ExtraParamLeaves);
                }
            }
        }

        return _extraLeaves.Contains(leaf.Name) || IsAddition("param_schema", leaf.MapName ?? leaf.Name);
    }

    // An entry of a map is declared by the arm that gives it a value; declaring the map declares none of them.
    private static bool LeafAddedBy(ParamLeaf leaf, List<ArmPatch> assigned)
    {
        foreach (var arm in assigned)
        {
            if (arm.ExtraParamLeaves.Contains(leaf.Name)
                || (leaf.MapName is null && arm.Additions.TryGetValue("param_schema", out var entries) && entries.ContainsKey(leaf.Name)))
            {
                return true;
            }
        }

        return false;
    }
}
