using System.Collections.Immutable;
using System.Text.Json;
using StrataRec.Core.Types;
using StrataRec.Expressions;
using StrataRec.Pipeline.Operators;

namespace StrataRec.Pipeline.Planning;

public enum FailurePolicy : byte
{
    FailRequest = 1,
    Skip,
    Fallback,
}

/// <summary>When the engine compacts the table after a row-set node.</summary>
public enum CompactMode : byte
{
    Auto = 1,
    Always,
    Never,
}

/// <summary>
/// A read of one node's own version of a column, <c>col.x@node</c>.
/// </summary>
/// <param name="Node">The pinned node's id.</param>
/// <param name="Logical">The column's logical id.</param>
public readonly record struct VersionRead(string Node, int Logical);

/// <summary>
/// A name a node, tap or the output binds (<see cref="CompiledNode.Requires"/>): a column, a parameter leaf or a context
/// field, by its id in the plan schema.
/// </summary>
public readonly record struct NameRef(SymbolKind Kind, int Id);

/// <summary>
/// A column a node's write declares where nothing else has (<see cref="CompiledNode.Declares"/>), with the type it
/// declares it as: the unified plan's schema may hold an arm's declaration instead, which a combination without that arm
/// does not have.
/// </summary>
/// <param name="Logical">The column's logical id.</param>
/// <param name="Type">The type the write declares it as.</param>
public readonly record struct ColumnDeclaration(int Logical, ColumnType Type);

/// <summary>
/// One compiled variant of a node. Immutable and shared by all requests of a plan.
/// </summary>
public sealed class CompiledNode
{
    public required string NodeId { get; init; }

    /// <summary>Plan-wide index, used for lineage (<c>column_producers</c>) and outcomes.</summary>
    public required int Index { get; init; }

    /// <summary>Where the node's definition lives, e.g. <c>/nodes/fusion</c>.</summary>
    public required string Pointer { get; init; }

    /// <summary>
    /// The fully merged definition this variant was compiled from. A read-only element, since every request and host
    /// shares it; <c>JsonObject.Create(Definition)</c> gives a tree of one's own to edit.
    /// </summary>
    public required JsonElement Definition { get; init; }

    /// <summary>RFC 8785 hash of <see cref="Definition"/>; equal hashes share a variant.</summary>
    public required string DefinitionHash { get; init; }

    public required OperatorDescriptor Descriptor { get; init; }

    public required Operator Operator { get; init; }

    public Effects Effects => Descriptor.Effects;

    /// <summary>Timeline order, for a branch its parent's; null for fallback-only nodes.</summary>
    public int? Order { get; init; }

    public bool IsFallbackRole { get; init; }

    /// <summary>The node this one is a branch of (<c>"of"</c>); null for a node that is not a branch.</summary>
    public string? BranchOf { get; init; }

    /// <summary>A branch's place among the branches of its parent (its own <c>"order"</c>, 0 without one); ties by node id.</summary>
    public int BranchOrder { get; init; }

    /// <summary>The node whose position this one runs at: its parent for a branch, itself otherwise.</summary>
    public string Group => BranchOf ?? NodeId;

    public CompiledExpression? When { get; init; }

    /// <summary>The rows the node works on (<c>where</c>); null for all of them.</summary>
    public CompiledExpression? Where { get; init; }

    /// <summary>The features <see cref="Where"/> reads, ascending: filled for every live row before it is evaluated.</summary>
    public ImmutableArray<int> WhereFeatures { get; init; } = [];

    /// <summary>The parameters <see cref="Where"/> reads, ascending.</summary>
    public ImmutableArray<int> WhereParams { get; init; } = [];

    /// <summary>
    /// What an attempt that works on some rows only (its <see cref="Where"/>, or that of the node it stands in for) fills
    /// for every live row: <see cref="WhereFeatures"/> and the context features of <see cref="FilledFeatures"/>. The rest
    /// of <see cref="FilledFeatures"/> is filled for the rows it works on.
    /// </summary>
    internal ImmutableArray<int> WholeRowFeatures { get; set; } = [];

    public int? TimeoutMs { get; init; }

    public int? MinRemainingMs { get; init; }

    public FailurePolicy OnFailure { get; init; } = FailurePolicy.FailRequest;

    /// <summary>Fallback node id; its variant is selected per request from <see cref="ExecutionPlan.Fallbacks"/>.</summary>
    public string? FallbackNodeId { get; init; }

    /// <summary>Time left to the fallback; null leaves the fallback's own <see cref="TimeoutMs"/>.</summary>
    public int? FallbackReserveMs { get; init; }

    /// <summary>True when the node ends a fetch segment.</summary>
    public bool FetchBarrier { get; init; }

    public CompactMode Compact { get; init; } = CompactMode.Auto;

    /// <summary>Logical columns read (features, outputs, entity id).</summary>
    public required ImmutableArray<int> ReadColumns { get; init; }

    /// <summary>
    /// The columns of <see cref="ReadColumns"/> read at their current version, not only pinned (<c>col.x@node</c>): what
    /// a writer added before the node changes for it.
    /// </summary>
    public ImmutableArray<int> CurrentReads { get; init; } = [];

    /// <summary>
    /// Feature indices read directly, including the context features the operator waits for itself
    /// (<see cref="Operators.OperatorCompileContext.CompileAwaitedExpression"/>).
    /// </summary>
    public required ImmutableArray<int> ReadFeatures { get; init; }

    /// <summary>
    /// The features filled before the node runs: <see cref="ReadFeatures"/> but those only awaited expressions read, which
    /// the operator waits for call by call while it runs (a recall source's query).
    /// </summary>
    public required ImmutableArray<int> FilledFeatures { get; init; }

    /// <summary>
    /// The context features among <see cref="ReadFeatures"/> and what those are computed from or keyed by, ascending:
    /// what a request that may run the node prefetches for it (<see cref="ExecutionPlan.ContextFeaturesOf"/>).
    /// </summary>
    internal ImmutableArray<int> ContextFeatures { get; set; } = [];

    /// <summary><see cref="ContextFeatures"/> of what <see cref="When"/> alone reads.</summary>
    internal ImmutableArray<int> WhenContextFeatures { get; set; } = [];

    /// <summary>Non-nullable output columns read through bindings; must be produced before the node runs.</summary>
    public required ImmutableArray<int> RequiredOutputs { get; init; }

    public required ImmutableArray<int> ReadParams { get; init; }

    /// <summary>Pinned versions the node reads (<c>col.x@node</c>), other than its own.</summary>
    public ImmutableArray<VersionRead> VersionReads { get; init; } = [];

    public required ImmutableArray<OutputColumn> Outputs { get; init; }

    /// <summary>The request columns the node writes (<see cref="Effects.RequestWriter"/>), published when it commits.</summary>
    public ImmutableArray<RequestOutput> RequestOutputs { get; init; } = [];

    /// <summary>The pipelines the node's operator declared it calls (<see cref="OperatorCompileContext.TryCallPipeline"/>).</summary>
    public ImmutableArray<PipelineCall> Calls { get; init; } = [];

    /// <summary>
    /// The request columns the node reads (<c>req.*</c>), by <see cref="ContextField.Id"/>, in its config and its
    /// <c>when</c>: each has its value as of the position, and a non-nullable one must have a producer that cannot be
    /// skipped before it.
    /// </summary>
    public ImmutableArray<int> RequestReads { get; init; } = [];

    /// <summary>
    /// The node's <c>when</c> reads a request column: it is evaluated at the node's position, when what the nodes
    /// before it wrote is there.
    /// </summary>
    public bool WhenReadsRequest { get; init; }

    /// <summary>
    /// The names the node binds: every column, parameter and context field it resolves (in a branch the optimizer drops
    /// too, and a column it writes but cannot declare). A compile of one arm combination alone knows a name only once it
    /// is declared there: by the baseline, by an arm in it, or (a column without a declaration) by a node compiled before.
    /// A write of the node itself does not declare what it reads: it reads the version committed before it ran.
    /// </summary>
    public ImmutableArray<NameRef> Requires { get; init; } = [];

    /// <summary>The columns the node writes with a type of its own (an implicit output), so its write declares an undeclared one.</summary>
    public ImmutableArray<ColumnDeclaration> Declares { get; init; } = [];

    /// <summary>
    /// Experiments whose arms override a parameter this node reads (trigger sites).
    /// </summary>
    public ImmutableArray<int> ParamExperiments { get; internal set; } = [];

    /// <summary>
    /// The experiments of <see cref="ParamExperiments"/> whose parameters <see cref="Where"/> reads: triggered when it is
    /// evaluated, since the rows the node works on, and what it fetches for them, depend on the arm from there.
    /// </summary>
    public ImmutableArray<int> WhereParamExperiments { get; internal set; } = [];

    public bool HasRowEffects => (Effects & (Effects.RowSource | Effects.RowFilter | Effects.RowOrder)) != 0;

    public bool IsRowSetNode => (Effects & (Effects.RowSource | Effects.RowFilter)) != 0;

    /// <summary>
    /// Timeline order of the nodes of one arm combination: by order, the branches of a node right before it (by their
    /// own order, then id), nodes that share an order by id. Fallback-only nodes have no place in it.
    /// </summary>
    public static int CompareTimeline(CompiledNode a, CompiledNode b) =>
        CompareTimeline((a.Order!.Value, a.BranchOf, a.BranchOrder, a.NodeId), (b.Order!.Value, b.BranchOf, b.BranchOrder, b.NodeId));

    /// <summary><see cref="CompareTimeline(CompiledNode, CompiledNode)"/> on the keys of a place, for what has no compiled node of its own.</summary>
    internal static int CompareTimeline(
        (long Order, string? BranchOf, int BranchOrder, string NodeId) a, (long Order, string? BranchOf, int BranchOrder, string NodeId) b)
    {
        if (a.Order != b.Order)
        {
            return a.Order.CompareTo(b.Order);
        }

        var group = string.CompareOrdinal(a.BranchOf ?? a.NodeId, b.BranchOf ?? b.NodeId);
        if (group != 0)
        {
            return group;
        }

        if ((a.BranchOf is null) != (b.BranchOf is null))
        {
            return a.BranchOf is null ? 1 : -1;
        }

        return a.BranchOrder != b.BranchOrder ? a.BranchOrder.CompareTo(b.BranchOrder) : string.CompareOrdinal(a.NodeId, b.NodeId);
    }

    public override string ToString() => $"{NodeId} ({Descriptor.Id})";
}
