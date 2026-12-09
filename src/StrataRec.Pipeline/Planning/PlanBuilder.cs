using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using StrataRec.Artifacts.Json;
using StrataRec.Artifacts.Model;
using StrataRec.Core.Bindings;
using StrataRec.Core.Keys;
using StrataRec.Core.Types;
using StrataRec.Core.Values;
using StrataRec.Expressions;
using StrataRec.Features.Bindings;
using StrataRec.Features.Cache;
using StrataRec.Features.Catalog;
using StrataRec.Features.Connectors;
using StrataRec.Features.Local;
using StrataRec.Features.Runtime;
using StrataRec.Models;
using StrataRec.Pipeline.Operators;
using StrataRec.Pipeline.Sources;
using StrataRec.Core.Services;

namespace StrataRec.Pipeline.Planning;

/// <summary>Binary-side capabilities and environment used to compile plans.</summary>
public sealed record PlanEnvironment
{
    public OperatorRegistry Operators { get; init; } = OperatorRegistry.CreateDefault();

    /// <summary>
    /// The binding factories of this binary, of every kind: service clients, feature connectors, update
    /// sources and distributed cache stores, by the type a binding names. <see cref="DefaultBindings"/>
    /// by default; StrataRec.Redis adds <c>redis@1</c>.
    /// </summary>
    public BindingRegistry Bindings { get; init; } = DefaultBindings();

    /// <summary>The clock of <c>cache</c> tables (write times and expiry).</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Directory that relative fixture paths in bindings resolve against (the config root); null resolves them
    /// against the current directory.</summary>
    public string? BaseDirectory { get; init; }

    /// <summary>Capability ids this binary provides.</summary>
    public List<string> Capabilities()
    {
        // Only the contract is asked, not the settings type, which is the schema's (a factory may load it lazily from
        // an assembly a manifest's check never needs).
        var caps = new List<string>(Operators.Ids);
        foreach (var factory in Bindings.Factories())
        {
            foreach (var (_, contract, _) in KindContracts)
            {
                if (contract.IsInstanceOfType(factory))
                {
                    if (!caps.Contains(factory.Type))
                    {
                        caps.Add(factory.Type);
                    }

                    break;
                }
            }
        }

        caps.Sort(StringComparer.Ordinal);
        return caps;
    }

    /// <summary>
    /// The built-in binding types: <c>linear@1</c>, <c>random@1</c> and <c>fixed_text@1</c> models,
    /// <c>memory_list@1</c> and <c>memory_vectors@1</c> recall services, the <c>memory@1</c> connector and the
    /// <c>snapshot_files@1</c> update source. A new registry each call, for a host to add its own to.
    /// </summary>
    public static BindingRegistry DefaultBindings() => new BindingRegistry()
        .Add(new LinearModelClientFactory())
        .Add(new RandomModelClientFactory())
        .Add(new FixedTextModelClientFactory())
        .Add(new MemoryListServiceFactory())
        .Add(new MemoryVectorsServiceFactory())
        .Add(new MemoryFeatureConnectorFactory())
        .Add(new SnapshotFilesUpdateSourceFactory());

    /// <summary>
    /// The registered binding types as the bindings schema describes them: each with the kinds of binding that can name
    /// it, by the contract its factory creates, and the settings type it binds for that contract (a factory of two
    /// contracts may bind different settings for each). A factory of no such contract is named by no binding: neither
    /// described nor a capability.
    /// </summary>
    public List<BindingSchemaSource> BindingSchemaSources()
    {
        var sources = new List<BindingSchemaSource>();
        foreach (var factory in Bindings.Factories())
        {
            foreach (var (kind, contract, settingsOf) in KindContracts)
            {
                if (contract.IsInstanceOfType(factory))
                {
                    sources.Add(new BindingSchemaSource(kind, factory.Type, settingsOf(factory)));
                }
            }
        }

        return sources;
    }

    private static readonly (BindingKind Kind, Type Contract, Func<object, Type> SettingsOf)[] KindContracts =
    [
        (BindingKind.Service, typeof(IBindingFactory<IServiceClient>), static f => ((IBindingFactory<IServiceClient>)f).SettingsType),
        (BindingKind.Connector, typeof(IBindingFactory<IFeatureSourceConnector>), static f => ((IBindingFactory<IFeatureSourceConnector>)f).SettingsType),
        (BindingKind.UpdateSource, typeof(IBindingFactory<IFeatureUpdateSource>), static f => ((IBindingFactory<IFeatureUpdateSource>)f).SettingsType),
        (BindingKind.CacheStore, typeof(IBindingFactory<ICacheStore>), static f => ((IBindingFactory<ICacheStore>)f).SettingsType),
        (BindingKind.ServiceCacheStore, typeof(IBindingFactory<ICacheStore>), static f => ((IBindingFactory<ICacheStore>)f).SettingsType),
        (BindingKind.PipelineCacheStore, typeof(IBindingFactory<ICacheStore>), static f => ((IBindingFactory<ICacheStore>)f).SettingsType),
    ];
}

/// <summary>
/// The schema-level inputs of a plan: the baseline plus every add-only entry contributed by experiment arms
///. Collections are keyed by stable ids.
/// </summary>
public sealed class SchemaSources
{
    public required PipelineArtifact Pipeline { get; init; }

    public required FeatureCatalogArtifact Catalog { get; init; }

    public required SourceBindingArtifact Bindings { get; init; }

    public IReadOnlyList<DataTableArtifact> Tables { get; init; } = Array.Empty<DataTableArtifact>();

    /// <summary>Columns declared by arms (add-only), in addition to <c>Pipeline.Columns</c>.</summary>
    public IReadOnlyDictionary<string, ColumnSpec> ExtraColumns { get; init; } = new Dictionary<string, ColumnSpec>();

    /// <summary>Request columns declared by arms (add-only), in addition to <c>Pipeline.RequestColumns</c>.</summary>
    public IReadOnlyDictionary<string, ColumnSpec> ExtraRequestColumns { get; init; } = new Dictionary<string, ColumnSpec>();

    /// <summary>Parameter schema entries declared by arms (add-only).</summary>
    public IReadOnlyDictionary<string, ParamSpec> ExtraParamSchema { get; init; } = new Dictionary<string, ParamSpec>();

    /// <summary>Leaves only some arm sets (new keys of map parameters, arm-declared parameters).</summary>
    public IReadOnlyCollection<string> ExtraParamLeaves { get; init; } = Array.Empty<string>();

    /// <summary>Funnel groups declared by arms (add-only).</summary>
    public IReadOnlyDictionary<string, FunnelGroupSpec> ExtraFunnelGroups { get; init; } = new Dictionary<string, FunnelGroupSpec>();

    /// <summary>
    /// The pipelines the plan's nodes may call, when the compile knows them (a workspace); null when it does not, and
    /// calls are checked when they are made (<see cref="OperatorCompileContext.TryCallPipeline"/>).
    /// </summary>
    public IPipelineDirectory? Pipelines { get; init; }

    /// <summary>
    /// The sub-pipeline of <see cref="Pipeline"/> compiled (<see cref="ExecutionPlan.SubPipeline"/>), whose taps log
    /// under its name (<c>&lt;name&gt;/&lt;tap&gt;</c>); null for a pipeline.
    /// </summary>
    public string? SubPipeline { get; init; }

    /// <summary>The plans of the pipeline's sub-pipelines, which its calls of them run (<see cref="ExecutionPlan.SubPipelines"/>).</summary>
    public FrozenDictionary<string, ExecutionPlan>? SubPipelines { get; init; }
}

/// <summary>
/// Compiles configuration into the pieces of an <see cref="ExecutionPlan"/>: the schema, node variants, the output and
/// the feature plan. The unified (multi-experiment) compiler drives it; with no experiments it compiles a plain
/// pipeline.
/// </summary>
public sealed partial class PlanBuilder
{
    private readonly HashSet<NameRef> _tapNames = new();

    private readonly PlanEnvironment _environment;
    private readonly IPlanBindings _bindings;
    private readonly DiagnosticBag _diagnostics;
    private readonly List<CompiledNode> _nodes = new();
    private readonly List<FeatureRuntimeInfo> _features = new();
    private readonly HashSet<int> _awaitedFeatures = new(); // read by operators while they run (CompileAwaitedExpression)
    private readonly List<CompiledFunnelGroup> _groups = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private PlanSchema? _schema;

    /// <summary>Nodes and funnel groups declared with an error, reported where they are declared: what refers to them fails
    /// without a second error.</summary>
    private readonly HashSet<string> _failedNodes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedGroups = new(StringComparer.Ordinal);
    private IExpressionScope? _scope;
    private ClientResolver? _clients;
    private BindingResolver? _resolver;

    private readonly SortedSet<string> _operators = new(StringComparer.Ordinal);
    private SchemaSources? _sources;
    private FeatureCatalog? _catalog;
    private Dictionary<string, ContextField>? _requestInputs;

    /// <param name="bindings">Where the plan's local tables, clients and connectors come from: an
    /// engine's lease shares and loads them; null gives ones that are never loaded, for compiling without serving.</param>
    public PlanBuilder(PlanEnvironment environment, DiagnosticBag diagnostics, IPlanBindings? bindings = null)
    {
        _environment = environment;
        _diagnostics = diagnostics;
        _bindings = bindings ?? new UnloadedBindings();
    }

    public DiagnosticBag Diagnostics => _diagnostics;

    public PlanSchema Schema => _schema ?? throw new InvalidOperationException("Call DefineSchema first.");

    public IReadOnlyList<CompiledNode> Nodes => _nodes;

    public IReadOnlyList<CompiledFunnelGroup> FunnelGroups => _groups;

    private string PipelineLabel => "pipeline:" + _sources!.Pipeline.PipelineId;

    private string CatalogLabel => "catalog:" + _sources!.Catalog.CatalogId;

    private CatalogFeatures? _catalogFeatures;

    /// <summary>
    /// Builds the plan schema: request inputs, columns, parameters and lookup tables. Catalog features are not added here
    /// but when something compiled afterwards reads them (<see cref="CatalogFeatures"/>); the catalog's content is checked
    /// here, whole.
    /// </summary>
    public PlanSchema DefineSchema(SchemaSources sources)
    {
        _sources = sources;
        var pipeline = sources.Pipeline;
        var keyType = pipeline.EntityKeyType switch
        {
            "int64" => EntityKeyType.Int64,
            "string" => EntityKeyType.String,
            _ => (EntityKeyType)0,
        };
        if (keyType == 0)
        {
            _diagnostics.Error("PIPELINE_BAD_KEY_TYPE", PipelineLabel, "/entity_key_type", $"Unknown entity key type '{pipeline.EntityKeyType}'.", "use int64 or string");
            keyType = EntityKeyType.Int64;
        }

        var schema = new PlanSchema(keyType);
        _schema = schema;
        _scope = schema.CreateScope();
        _resolver = new BindingResolver(_environment.Bindings, _bindings, _environment.BaseDirectory, "bindings:" + sources.Bindings.Environment, _diagnostics);
        _clients = new ClientResolver(sources.Bindings, _resolver, _bindings, _environment.Clock);

        _requestInputs = new Dictionary<string, ContextField>(StringComparer.Ordinal);
        var inputTypes = new Dictionary<string, ColumnType>(StringComparer.Ordinal);
        var unusableInputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in Sorted(pipeline.RequestSchema.Keys))
        {
            if (!ConfigTypes.TryParse(pipeline.RequestSchema[name].Type, TypeSite.Column, out var type, out _, out var error, out var hint))
            {
                _diagnostics.Error("REQUEST_BAD_TYPE", PipelineLabel, "/request_schema/" + JsonPointer.Escape(name) + "/type", error, hint);
                schema.MarkUnusable("ctx.request." + name);
                unusableInputs.Add(name);
                continue;
            }

            if (schema.TryGetContext("request." + name, out var builtin) && builtin.Kind == ContextFieldKind.Builtin)
            {
                _diagnostics.Error("REQUEST_RESERVED_NAME", PipelineLabel, "/request_schema/" + JsonPointer.Escape(name),
                    $"'ctx.request.{name}' is built in: the engine sets it for every request ({BuiltinMeaning(name)}).",
                    $"read the built-in ctx.request.{name}, or rename this input");
                unusableInputs.Add(name);
                continue;
            }

            var field = schema.AddRequestInput(name, type);
            _requestInputs[name] = field;
            inputTypes[name] = type;
        }

        DefineFeatures(sources, inputTypes, unusableInputs);
        DefineColumns(pipeline.Columns, "/columns/", PipelineLabel, request: false);
        DefineColumns(sources.ExtraColumns, "/columns/", "arms", request: false);
        DefineColumns(pipeline.RequestColumns, "/request_columns/", PipelineLabel, request: true);
        DefineColumns(sources.ExtraRequestColumns, "/request_columns/", "arms", request: true);
        DefineParams(pipeline, sources);

        DefineFunnelGroups(pipeline.FunnelGroups, PipelineLabel);
        DefineFunnelGroups(sources.ExtraFunnelGroups, "arms");

        foreach (var table in sources.Tables)
        {
            if (DataLookupTable.Create(table, _diagnostics) is { } lookup)
            {
                schema.AddLookupTable(lookup);
            }
        }

        return schema;
    }

    /// <summary>
    /// Compiles one node definition (a fully merged <c>/nodes/&lt;id&gt;</c> object) into a variant. Returns null after
    /// reporting errors.
    /// </summary>
    /// <param name="parentOrder">For a branch (<c>"role": "branch"</c>): its parent's order in the arm combination the
    /// definition is compiled for.</param>
    public CompiledNode? CompileNode(string nodeId, JsonObject definition, string artifact, int? parentOrder = null)
    {
        var node = CompileNodeCore(nodeId, definition, artifact, parentOrder);
        if (node is null)
        {
            _failedNodes.Add(nodeId);
        }

        return node;
    }

    private CompiledNode? CompileNodeCore(string nodeId, JsonObject definition, string artifact, int? parentOrder)
    {
        var schema = Schema;
        var pointer = "/nodes/" + JsonPointer.Escape(nodeId);
        if (!ArtifactSerializer.TryBind<NodeSpec>(definition, $"node '{nodeId}'", out var spec, out var invalid))
        {
            _diagnostics.Error("NODE_INVALID", artifact, pointer + invalid.Pointer, invalid.Message,
                invalid.Hint ?? "a node needs \"op\" and \"order\" (or \"role\": \"fallback\", or \"role\": \"branch\" with \"of\"); run 'stratarec schema pipeline' for the full schema");
            return null;
        }

        if (!_environment.Operators.TryGet(spec.Op, out var factory))
        {
            _diagnostics.Error("OPERATOR_UNKNOWN", artifact, pointer + "/op", $"Operator '{spec.Op}' is not available in this binary.",
                NameSuggestions.DidYouMean(spec.Op, _environment.Operators.Ids) ?? "run 'stratarec operators' to list operators");
            return null;
        }

        _operators.Add(spec.Op);

        var ok = true;
        var isFallback = spec.Role == "fallback";
        var isBranch = spec.Role == "branch";
        if (spec.Role is not (null or "fallback" or "branch"))
        {
            _diagnostics.Error("NODE_BAD_ROLE", artifact, pointer + "/role", $"Unknown role '{spec.Role}'.", "the roles are 'fallback' and 'branch'");
            ok = false;
        }

        if (isFallback && spec.Order is not null)
        {
            _diagnostics.Error("NODE_FALLBACK_ORDER", artifact, pointer + "/order", "Fallback nodes are not on the timeline and must not have an order.");
            ok = false;
        }
        else if (!isFallback && !isBranch && spec.Order is null)
        {
            _diagnostics.Error("NODE_MISSING_ORDER", artifact, pointer, "Node needs an integer 'order'.", "orders are spaced by 100; insert between neighbours (e.g. 450)");
            ok = false;
        }

        if (isBranch && spec.Of is null)
        {
            _diagnostics.Error("NODE_BRANCH_OF", artifact, pointer, "A branch needs the node it is a branch of.",
                "add \"of\": \"<node_id>\", naming a node whose operator runs branches");
            ok = false;
        }
        else if (!isBranch && spec.Of is not null)
        {
            _diagnostics.Error("NODE_BRANCH_OF", artifact, pointer + "/of", $"'of' applies only to a branch; this node's role is '{spec.Role ?? "none"}'.",
                "add \"role\": \"branch\" (a branch has no place of its own on the timeline), or remove 'of'");
            ok = false;
        }

        if (isBranch)
        {
            foreach (var (name, set) in new[] { ("compact", spec.Compact is not null), ("fetch_barrier", spec.FetchBarrier is not null) })
            {
                if (set)
                {
                    _diagnostics.Error("NODE_BRANCH_KEY", artifact, pointer + "/" + name,
                        $"'{name}' does not apply to a branch: its parent changes the request's rows.", $"remove '{name}', or put it on '{spec.Of}'");
                    ok = false;
                }
            }
        }

        var policy = FailurePolicy.FailRequest;
        string? fallbackId = null;
        switch (spec.OnFailure)
        {
            case null or "fail_request": break;
            case "skip": policy = FailurePolicy.Skip; break;
            case "fallback":
                policy = FailurePolicy.Fallback;
                fallbackId = spec.Fallback;
                if (isFallback)
                {
                    _diagnostics.Error("NODE_NESTED_FALLBACK", artifact, pointer + "/on_failure", "Fallbacks have one level: a fallback's on_failure must be fail_request or skip.");
                    ok = false;
                }
                else if (fallbackId is null)
                {
                    _diagnostics.Error("NODE_FALLBACK_MISSING", artifact, pointer + "/on_failure", "on_failure 'fallback' needs the node to fall back to.",
                        "add \"fallback\": \"<node_id>\", naming a node declared with \"role\": \"fallback\"");
                    ok = false;
                }

                break;
            default:
                _diagnostics.Error("NODE_BAD_ON_FAILURE", artifact, pointer + "/on_failure", $"Unknown on_failure '{spec.OnFailure}'.",
                    "use fail_request, skip, or fallback with \"fallback\": \"<node_id>\"");
                ok = false;
                break;
        }

        if (spec.OnFailure is null or "fail_request" or "skip")
        {
            foreach (var (name, set) in new[] { ("fallback", spec.Fallback is not null), ("fallback_reserve_ms", spec.FallbackReserveMs is not null) })
            {
                if (set)
                {
                    _diagnostics.Error("NODE_FALLBACK_UNUSED", artifact, pointer + "/" + name,
                        $"'{name}' applies only with on_failure 'fallback'; this node's on_failure is '{spec.OnFailure ?? "fail_request"}'.",
                        $"set \"on_failure\": \"fallback\", or remove '{name}'");
                    ok = false;
                }
            }
        }

        if (isFallback)
        {
            foreach (var (name, set) in new[] { ("when", spec.When is not null), ("min_remaining_ms", spec.MinRemainingMs is not null) })
            {
                if (set)
                {
                    _diagnostics.Error("NODE_FALLBACK_CONDITION", artifact, pointer + "/" + name,
                        $"'{name}' does not apply to a fallback: it runs whenever the node that falls back to it fails.",
                        $"remove '{name}', or put it on the node that falls back to this one");
                    ok = false;
                }
            }
        }

        if (spec.Where is not null && WhereRefused(spec.Op, factory.Descriptor, isFallback) is var (why, fix) && why is not null)
        {
            _diagnostics.Error("WHERE_NOT_ALLOWED", artifact, pointer + "/where", why, fix);
            ok = false;
        }

        var compact = spec.Compact switch
        {
            null or "auto" => CompactMode.Auto,
            "always" => CompactMode.Always,
            "never" => CompactMode.Never,
            _ => (CompactMode)0,
        };
        if (compact == 0)
        {
            _diagnostics.Error("NODE_BAD_COMPACT", artifact, pointer + "/compact", $"Unknown compact mode '{spec.Compact}'.", "use auto, always or never");
            ok = false;
        }

        if (spec.TimeoutMs is <= 0)
        {
            _diagnostics.Error("NODE_BAD_TIMING", artifact, pointer + "/timeout_ms", $"timeout_ms is {spec.TimeoutMs}; a node needs time to run.",
                "give it at least 1 ms, or remove timeout_ms: the node then has what is left of the request's deadline");
            ok = false;
        }

        if (spec.MinRemainingMs is < 0 && !isFallback)
        {
            _diagnostics.Error("NODE_BAD_TIMING", artifact, pointer + "/min_remaining_ms", $"min_remaining_ms is {spec.MinRemainingMs}; the time left is never negative.",
                "give the least time the node is worth starting with, or remove min_remaining_ms to start it whatever is left");
            ok = false;
        }

        if (spec.FallbackReserveMs is < 0)
        {
            _diagnostics.Error("NODE_BAD_TIMING", artifact, pointer + "/fallback_reserve_ms", $"fallback_reserve_ms is {spec.FallbackReserveMs}; time kept for the fallback is not negative.",
                "give the time to keep for the fallback, or remove fallback_reserve_ms to keep the fallback's timeout_ms");
            ok = false;
        }

        CompiledExpression? when = null;
        if (spec.When is not null && !isFallback)
        {
            if (!ExpressionCompiler.TryCompile(spec.When, _scope!, CompileOptions.RequestCondition, out when, out var whenErrors))
            {
                ExpressionErrors.Report(_diagnostics, whenErrors, artifact, pointer + "/when", spec.When);
                ok = false;
            }
            else if (FirstParam(when) is { } param)
            {
                // A parameter an experiment overrides would decide whether the node runs before the experiment's trigger
                // is recorded (it is recorded when a running node reads it): one arm's requests triggered, another's not
                //.
                _diagnostics.Error("WHEN_READS_PARAM", artifact, pointer + "/when",
                    $"'when' reads 'param.{param}'; a condition reads only request-level values (ctx.*, req.*).",
                    "an experiment changes a node's condition by patching its 'when' (e.g. \"when\": \"ctx.user.tenure_days < 14\")");
                ok = false;
            }
        }

        var context = new OperatorCompileContext(schema, _scope!, _clients!, _diagnostics, artifact, nodeId, pointer, spec.Config ?? new JsonObject(), factory.Descriptor,
            new CallerOfPipelines(_sources!.Pipeline.PipelineId, RequestInputSchema, _sources.Pipelines, _environment));
        var op = factory.Compile(context);
        if (op is not null && !context.HasErrors)
        {
            context.CheckCalls();
        }

        var where = op is not null && !context.HasErrors && ok && spec.Where is not null ? context.CompileWhere(spec.Where) : null;
        if (op is null || context.HasErrors || !ok)
        {
            return null;
        }

        if (when is not null)
        {
            foreach (var symbol in when.Names)
            {
                context.Require(symbol);
            }

            foreach (var symbol in when.Reads)
            {
                context.RecordSymbol(symbol);
            }
        }

        var effects = factory.Descriptor.Effects;
        _awaitedFeatures.UnionWith(context.AwaitedFeatures);
        var node = new CompiledNode
        {
            NodeId = nodeId,
            Index = _nodes.Count,
            Pointer = pointer,
            Definition = JsonSerializer.SerializeToElement(definition),
            DefinitionHash = CanonicalJson.Hash(definition),
            Descriptor = factory.Descriptor,
            Operator = op,
            Order = isBranch ? parentOrder : spec.Order,
            IsFallbackRole = isFallback,
            BranchOf = isBranch ? spec.Of : null,
            BranchOrder = isBranch ? spec.Order ?? 0 : 0,
            When = when,
            Where = where,
            WhereFeatures = where is null ? [] : ToSortedArray(FeaturesOf(where)),
            WhereParams = where is null ? [] : ToSortedArray(ParamsOf(where)),
            TimeoutMs = spec.TimeoutMs,
            MinRemainingMs = spec.MinRemainingMs,
            OnFailure = policy,
            FallbackNodeId = fallbackId,
            FallbackReserveMs = spec.FallbackReserveMs,
            FetchBarrier = !isBranch && (effects & (Effects.RowSource | Effects.RowFilter)) != 0 && (spec.FetchBarrier ?? true),
            Compact = compact,
            ReadColumns = ToSortedArray(context.ReadColumns),
            CurrentReads = ToSortedArray(context.CurrentReads),
            ReadFeatures = ToSortedArray(Union(context.ReadFeatures, context.AwaitedFeatures)),
            FilledFeatures = ToSortedArray(context.ReadFeatures),
            RequiredOutputs = ToSortedArray(where is null ? context.RequiredOutputs : WithNonNullableOutputs(context.RequiredOutputs, context.Outputs)),
            ReadParams = ToSortedArray(context.ReadParams),
            VersionReads = ToSortedArray(context.VersionReads),
            Outputs = ToArray(context.Outputs),
            RequestOutputs = [.. context.RequestOutputs],
            Calls = [.. context.Calls],
            RequestReads = ToSortedArray(context.RequestReads),
            WhenReadsRequest = when is not null && ReadsRequestColumn(when) is not null,
            Requires = ToSortedArray(context.Requires),
            Declares = [.. context.Declares],
        };
        _nodes.Add(node);
        return node;
    }

    /// <summary>
    /// Compiles one log tap definition (a fully merged <c>/log_taps/&lt;id&gt;</c> object) into a variant.
    /// Call after the nodes are compiled: <c>columns_from</c> expands a compiled model node's inputs. Returns null
    /// after reporting errors.
    /// </summary>
    /// <param name="resolveNode">Resolves a node id to the variant in effect where this tap variant runs;
    /// <c>columns_from</c> expands that variant's inputs. Defaults to the only compiled node with the id.</param>
    public CompiledTap? CompileTap(string tapId, JsonObject definition, string artifact, Func<string, CompiledNode?>? resolveNode = null)
    {
        var pointer = "/log_taps/" + JsonPointer.Escape(tapId);
        if (!ArtifactSerializer.TryBind<LogTapSpec>(definition, $"log tap '{tapId}'", out var spec, out var invalid))
        {
            _diagnostics.Error("TAP_INVALID", artifact, pointer + invalid.Pointer, invalid.Message,
                invalid.Hint ?? "a tap needs \"group\" and \"attach\"; run 'stratarec schema pipeline' for the full schema");
            return null;
        }

        var ok = true;
        var group = -1;
        foreach (var g in _groups)
        {
            if (g.Name == spec.Group)
            {
                group = g.Index;
            }
        }

        if (group < 0 && _failedGroups.Contains(spec.Group))
        {
            ok = false;
        }
        else if (group < 0)
        {
            var names = new List<string>();
            foreach (var g in _groups)
            {
                names.Add(g.Name);
            }

            _diagnostics.Error("TAP_UNKNOWN_GROUP", artifact, pointer + "/group", $"Funnel group '{spec.Group}' is not declared.",
                NameSuggestions.DidYouMean(spec.Group, names) ?? $"declare it under /funnel_groups/{spec.Group}");
            ok = false;
        }

        var delivery = spec.Delivery switch
        {
            null or "best_effort" => Logging.LogDelivery.BestEffort,
            "durable" => Logging.LogDelivery.Durable,
            _ => (Logging.LogDelivery)0,
        };
        if (delivery == 0)
        {
            _diagnostics.Error("TAP_BAD_DELIVERY", artifact, pointer + "/delivery", $"Unknown delivery '{spec.Delivery}'.", "use best_effort or durable");
            ok = false;
        }

        var output = spec.Attach.Output == true;
        if (output == (spec.Attach.After is not null))
        {
            _diagnostics.Error("TAP_BAD_ATTACH", artifact, pointer + "/attach", "A tap attaches either after a node or to the output.",
                "use {\"after\": \"<node_id>\"} or {\"output\": true}");
            ok = false;
        }

        var scope = spec.Rows?.Scope switch
        {
            null or "survived" => TapScope.Survived,
            "entered" => TapScope.Entered,
            "dropped" => TapScope.Dropped,
            _ => (TapScope)0,
        };
        if (scope == 0 || (output && scope != TapScope.Survived))
        {
            _diagnostics.Error("TAP_BAD_SCOPE", artifact, pointer + "/rows/scope", $"Invalid scope '{spec.Rows?.Scope}'.",
                output ? "output taps record the returned rows; omit scope" : "use entered, survived or dropped");
            ok = false;
        }

        if (spec.Rows?.Rate is { } rate && !(rate > 0 && rate <= 1))
        {
            _diagnostics.Error("TAP_BAD_RATE", artifact, pointer + "/rows/rate", "rows.rate must be in (0, 1].");
            ok = false;
        }

        if (spec.Rows?.MaxRows is < 1)
        {
            _diagnostics.Error("TAP_BAD_MAX_ROWS", artifact, pointer + "/rows/max_rows", "rows.max_rows must be at least 1.");
            ok = false;
        }

        if (spec.FetchMissing == true)
        {
            _diagnostics.Error("TAP_FETCH_MISSING_UNSUPPORTED", artifact, pointer + "/fetch_missing",
                "fetch_missing is not supported by this binary yet.",
                "attach the tap after a node that already reads the feature, or log it from a later tap");
            ok = false;
        }

        var reads = new List<Symbol>();
        _tapNames.Clear();
        CompiledExpression? filter = null;
        if (spec.Rows?.Filter is { } filterSource)
        {
            filter = CompileTapExpression(filterSource, new CompileOptions { ExpectedType = ColumnType.Bool, AllowNullableResult = true }, artifact, pointer + "/rows/filter", reads, ref ok);
        }

        var context = new List<(string, CompiledExpression)>();
        var contextFields = new List<Logging.LogField>();
        if (spec.Context is not null)
        {
            foreach (var name in Sorted(spec.Context.Keys))
            {
                var e = CompileTapExpression(spec.Context[name], new CompileOptions { RequestLevelOnly = true, AllowNullableResult = true }, artifact, pointer + "/context/" + JsonPointer.Escape(name), reads, ref ok);
                if (e is not null)
                {
                    context.Add((name, e));
                    contextFields.Add(new Logging.LogField(name, Schema.DeclaredType(e), spec.Context[name]));
                }
            }
        }

        var sources = new SortedDictionary<string, (string Source, string Pointer)>(StringComparer.Ordinal);
        if (spec.ColumnsFrom is { } from)
        {
            var nodeId = from.EndsWith(".inputs", StringComparison.Ordinal) ? from[..^7] : null;
            CompiledNode? model = null;
            if (nodeId is not null && resolveNode is not null)
            {
                model = resolveNode(nodeId);
            }
            else
            {
                foreach (var n in _nodes)
                {
                    if (n.NodeId == nodeId)
                    {
                        model = n;
                        break;
                    }
                }
            }

            if (model is null && nodeId is not null && _failedNodes.Contains(nodeId))
            {
                ok = false;
            }
            else if (model is null || model.Operator.NamedInputs.Count == 0)
            {
                _diagnostics.Error("TAP_BAD_COLUMNS_FROM", artifact, pointer + "/columns_from", $"'{from}' does not name the inputs of a compiled node that maps expressions to named inputs.",
                    "use '<node_id>.inputs' for a node whose operator does (ModelScorer@1, PairwiseRanker@1, ListwiseReranker@1, or a custom operator's Operator.NamedInputs)");
                ok = false;
            }
            else
            {
                foreach (var (name, source) in model.Operator.NamedInputs)
                {
                    sources[name] = (source, pointer + "/columns_from");
                }
            }
        }

        if (spec.Columns is not null)
        {
            foreach (var (name, source) in spec.Columns)
            {
                if (sources.ContainsKey(name))
                {
                    _diagnostics.Error("TAP_DUPLICATE_COLUMN", artifact, pointer + "/columns/" + JsonPointer.Escape(name), $"Column '{name}' is also produced by columns_from.");
                    ok = false;
                    continue;
                }

                sources[name] = (source, pointer + "/columns/" + JsonPointer.Escape(name));
            }
        }

        var columns = new List<(string, CompiledExpression)>();
        var columnFields = new List<Logging.LogField>();
        var columnSources = new List<int>();
        var pinned = new List<string?>();
        foreach (var (name, (source, columnPointer)) in sources)
        {
            var before = reads.Count;
            var e = CompileTapExpression(source, CompileOptions.Any, artifact, columnPointer, reads, ref ok);
            if (e is null)
            {
                continue;
            }

            columns.Add((name, e));
            columnFields.Add(new Logging.LogField(name, Schema.DeclaredType(e), source));
            var direct = -1;
            string? pin = null;
            for (var i = before; i < reads.Count; i++)
            {
                if (reads[i] is { Kind: SymbolKind.Column } r && Schema.Columns[r.Id].Kind == ColumnKind.Output)
                {
                    direct = direct == -1 ? r.Id : -2;
                    var at = r.Name.LastIndexOf('@');
                    pin = r.FixedSlot >= 0 && at > 0 ? r.Name[(at + 1)..] : null;
                }
            }

            columnSources.Add(direct >= 0 ? direct : -1);
            pinned.Add(direct >= 0 ? pin : null);
        }

        var readOutputs = new SortedSet<int>();
        var readFeatures = new SortedSet<int>();
        var readContext = new SortedSet<int>();
        var requestReads = new SortedSet<int>();
        var pinnedNodes = new SortedSet<string>(StringComparer.Ordinal);
        var versionReads = new HashSet<VersionRead>();
        foreach (var symbol in reads)
        {
            if (symbol.Kind == SymbolKind.Column)
            {
                var column = Schema.Columns[symbol.Id];
                if (column.Kind == ColumnKind.Feature)
                {
                    readFeatures.Add(column.FeatureIndex);
                }
                else if (column.Kind == ColumnKind.Output)
                {
                    if (symbol.FixedSlot < 0)
                    {
                        readOutputs.Add(symbol.Id);
                    }
                    else if (symbol.Name.IndexOf('@', StringComparison.Ordinal) is > 0 and var at)
                    {
                        pinnedNodes.Add(symbol.Name[(at + 1)..]);
                        versionReads.Add(new VersionRead(symbol.Name[(at + 1)..], symbol.Id));
                    }
                }
            }
            else if (symbol.Kind == SymbolKind.Context && Schema.ContextFields[symbol.Id].FeatureIndex is >= 0 and var f)
            {
                readContext.Add(f);
            }
            else if (symbol.Kind == SymbolKind.Context && Schema.ContextFields[symbol.Id].Kind == ContextFieldKind.RequestColumn)
            {
                requestReads.Add(symbol.Id);
            }
        }

        if (!ok)
        {
            return null;
        }

        return new CompiledTap
        {
            TapId = tapId,
            Definition = JsonSerializer.SerializeToElement(definition),
            Group = group,
            Delivery = delivery,
            AttachAfter = spec.Attach.After,
            Scope = scope,
            Filter = filter,
            Rate = spec.Rows?.Rate ?? 1.0,
            MaxRows = spec.Rows?.MaxRows,
            Context = [.. context],
            Columns = [.. columns],
            Schema = Logging.LogSchema.Create(_sources?.SubPipeline is { } sub ? sub + "/" + tapId : tapId, [.. columnFields], [.. contextFields]),
            ReadOutputs = ToSortedArray(readOutputs),
            ReadFeatures = ToSortedArray(readFeatures),
            ReadContextFeatures = ToSortedArray(readContext),
            RequestReads = ToSortedArray(requestReads),
            ColumnSources = [.. columnSources],
            PinnedProducers = [.. pinned],
            PinnedNodes = [.. pinnedNodes],
            VersionReads = ToSortedArray(versionReads),
            Requires = ToSortedArray(_tapNames),
        };
    }

    private CompiledExpression? CompileTapExpression(string source, CompileOptions options, string artifact, string pointer, List<Symbol> reads, ref bool ok)
    {
        if (ExpressionCompiler.TryCompile(source, _scope!, options, out var expression, out var errors))
        {
            foreach (var symbol in expression.Reads)
            {
                reads.Add(symbol);
            }

            foreach (var symbol in expression.Names)
            {
                if (symbol.Kind is SymbolKind.Column or SymbolKind.Param or SymbolKind.Context)
                {
                    _tapNames.Add(new NameRef(symbol.Kind, symbol.Id));
                }
            }

            return expression;
        }

        ExpressionErrors.Report(_diagnostics, errors, artifact, pointer, source);
        ok = false;
        return null;
    }

    private void DefineFunnelGroups(IReadOnlyDictionary<string, FunnelGroupSpec> groups, string artifact)
    {
        foreach (var name in Sorted(groups.Keys))
        {
            var spec = groups[name];
            var pointer = "/funnel_groups/" + JsonPointer.Escape(name);
            var exists = false;
            foreach (var g in _groups)
            {
                exists |= g.Name == name;
            }

            if (exists)
            {
                continue; // identical re-add (checked by the experiment compiler)
            }

            if (!(spec.Rate >= 0 && spec.Rate <= 1))
            {
                _diagnostics.Error("FUNNEL_BAD_RATE", artifact, pointer + "/rate", "rate must be in [0, 1].",
                    "the share of requests the group samples, e.g. 0.01 for 1%, 1.0 for every request");
                _failedGroups.Add(name);
                continue;
            }

            if (spec.Key.Count == 0)
            {
                _diagnostics.Error("FUNNEL_NO_KEY", artifact, pointer + "/key", "A funnel group needs at least one key expression.", "e.g. [\"ctx.request.id\"]");
                _failedGroups.Add(name);
                continue;
            }

            var keys = new List<CompiledExpression>();
            for (var i = 0; i < spec.Key.Count; i++)
            {
                if (ExpressionCompiler.TryCompile(spec.Key[i], _scope!, new CompileOptions { RequestLevelOnly = true, AllowNullableResult = true }, out var key, out var errors))
                {
                    if (ReadsFetchedFeature(key) is { } feature)
                    {
                        _diagnostics.Error("FUNNEL_KEY_FETCHED", artifact, pointer + "/key/" + i,
                            $"Funnel group key '{spec.Key[i]}' reads fetched feature '{feature}'; keys are evaluated at request start, before any fetch.",
                            "key on request inputs, e.g. [\"ctx.request.user_id\", \"ctx.request.session_id\"]");
                        continue;
                    }

                    if (ReadsRequestColumn(key) is { } column)
                    {
                        _diagnostics.Error("FUNNEL_KEY_REQUEST_COLUMN", artifact, pointer + "/key/" + i,
                            $"Funnel group key '{spec.Key[i]}' reads request column 'req.{column}'; keys are evaluated at request start, before any node writes one.",
                            "key on request inputs, e.g. [\"ctx.request.user_id\", \"ctx.request.session_id\"]");
                        continue;
                    }

                    if (key.ResultType.Kind is not (StorageKind.Bool or StorageKind.Int32 or StorageKind.Int64 or StorageKind.Float32
                        or StorageKind.Float64 or StorageKind.String))
                    {
                        // Sampling hashes the key with the canonical scalar encoding.
                        _diagnostics.Error("FUNNEL_KEY_TYPE", artifact, pointer + "/key/" + i,
                            $"Funnel group key '{spec.Key[i]}' has type {key.ResultType}; a key must be a scalar (bool, integer, float or string).",
                            "key on a scalar request input such as ctx.request.user_id");
                        continue;
                    }

                    keys.Add(key);
                    continue;
                }

                ExpressionErrors.Report(_diagnostics, errors, artifact, pointer + "/key/" + i, spec.Key[i]);
            }

            if (keys.Count != spec.Key.Count)
            {
                _failedGroups.Add(name);
            }
            else
            {
                _groups.Add(new CompiledFunnelGroup
                {
                    Index = _groups.Count,
                    Name = name,
                    Seed = Logging.CoordinatedSampling.GroupSeed(name),
                    Rate = spec.Rate,
                    Keys = [.. keys],
                });
            }
        }
    }

    private string? ReadsFetchedFeature(CompiledExpression expression)
    {
        foreach (var symbol in expression.Reads)
        {
            if (FeatureIndexOf(symbol) is >= 0 and var f)
            {
                return _features[f].Definition.Name;
            }
        }

        return null;
    }

    private string? ReadsRequestColumn(CompiledExpression expression)
    {
        foreach (var symbol in expression.Reads)
        {
            if (symbol.Kind == SymbolKind.Context && Schema.ContextFields[symbol.Id] is { Kind: ContextFieldKind.RequestColumn } field)
            {
                return field.Name;
            }
        }

        return null;
    }

    public OutputPlan? CompileOutput()
    {
        var output = _sources!.Pipeline.Output;
        var ok = true;
        ParamRef limit = default;
        if (!Schema.TryGetParam(output.LimitParam, out var leaf) || leaf.Type.Kind != StorageKind.Int64)
        {
            if (!Schema.IsUnusable("param." + output.LimitParam))
            {
                ReportOutputLimit(output.LimitParam, leaf);
            }

            ok = false;
        }
        else
        {
            limit = new ParamRef(leaf.Id, leaf.Name, leaf.Type);
        }

        var columns = new List<(string, CompiledExpression)>();
        foreach (var name in Sorted(output.Columns.Keys))
        {
            var source = output.Columns[name];
            if (!ExpressionCompiler.TryCompile(source, _scope!, CompileOptions.Any, out var expression, out var errors))
            {
                ExpressionErrors.Report(_diagnostics, errors, PipelineLabel, "/output/columns/" + JsonPointer.Escape(name), source);

                ok = false;
                continue;
            }

            columns.Add((name, expression));
        }

        var values = new List<(string, CompiledExpression)>();
        foreach (var name in Sorted(output.Values.Keys))
        {
            var source = output.Values[name];
            if (!ExpressionCompiler.TryCompile(source, _scope!, new CompileOptions { RequestLevelOnly = true, AllowNullableResult = true }, out var expression, out var errors))
            {
                ExpressionErrors.Report(_diagnostics, errors, PipelineLabel, "/output/values/" + JsonPointer.Escape(name), source);
                ok = false;
                continue;
            }

            values.Add((name, expression));
        }

        if (!ok)
        {
            return null;
        }

        var versionReads = new List<(string, VersionRead)>();
        foreach (var (name, expression) in columns)
        {
            foreach (var symbol in expression.Reads)
            {
                if (symbol is { Kind: SymbolKind.Column, FixedSlot: >= 0 } && Schema.Columns[symbol.Id].Kind == ColumnKind.Output
                    && symbol.Name.IndexOf('@', StringComparison.Ordinal) is > 0 and var at)
                {
                    versionReads.Add((name, new VersionRead(symbol.Name[(at + 1)..], symbol.Id)));
                }
            }
        }

        return new OutputPlan { Limit = limit, Columns = [.. columns], Values = [.. values], VersionReads = [.. versionReads] };
    }

    private void ReportOutputLimit(string name, ParamLeaf? leaf)
    {
        if (leaf is not null)
        {
            _diagnostics.Error("OUTPUT_BAD_LIMIT", PipelineLabel, "/output/limit_param",
                $"Parameter '{name}' has type {leaf.Type}, but the output limit must be an int64 parameter.",
                $"declare '{name}' with \"type\": \"int64\", or name an int64 parameter");
            return;
        }

        var int64Params = new List<string>();
        foreach (var p in Schema.Params)
        {
            if (p.Type.Kind == StorageKind.Int64 && p.MapName is null)
            {
                int64Params.Add(p.Name);
            }
        }

        _diagnostics.Error("OUTPUT_BAD_LIMIT", PipelineLabel, "/output/limit_param",
            $"'{name}' is not a declared parameter; the output limit must be an int64 parameter.",
            NameSuggestions.DidYouMean(name, int64Params)
            ?? $"declare it under /param_schema, e.g. \"{name}\": {{ \"type\": \"int64\", \"min\": 1 }}, with a value under /params");
    }

    /// <summary>
    /// Static data-flow check of one fully merged node set: every non-nullable column a node reads has a producer that
    /// cannot be skipped before it; fixed columns have one producer per path; row sources keep every non-nullable
    /// column covered; nodes sharing an order are independent; every pinned version names a node of this set that
    /// writes it; taps attach after a node of this set and log only context features it reads.
    /// </summary>
    /// <remarks>
    /// Each rule here looks at a few nodes and taps; <see cref="DataFlowScopes"/> says which, for a caller that cannot
    /// check every arm combination.
    /// </remarks>
    public void ValidateDataFlow(
        IReadOnlyList<CompiledNode> timeline,
        IReadOnlyDictionary<string, CompiledNode> fallbacks,
        OutputPlan? output,
        string artifact,
        IReadOnlyList<CompiledTap>? taps = null)
    {
        var schema = Schema;
        var guaranteed = new HashSet<int>();
        var possible = new Dictionary<int, string>();
        var held = new Dictionary<int, string>(); // columns whose last writer is a branch of a node that may not commit → that node
        var versions = new Dictionary<int, string>(); // columns a node other than a row source wrote a version of → that node
        var rewritten = new Dictionary<int, int>(); // columns → where a node that runs in every request last wrote them for every live row
        var lacking = new HashSet<(string, int)>(); // (row source, column) already told that its rows lack the column
        var rowSources = new List<(CompiledNode Source, CompiledNode? Parent, int At)>();
        var fetched = new HashSet<int>();
        var ordered = new List<CompiledNode>(timeline);
        ordered.Sort(CompiledNode.CompareTimeline);
        var later = new HashSet<string>(StringComparer.Ordinal);
        var parents = new Dictionary<string, CompiledNode>(StringComparer.Ordinal);
        foreach (var node in ordered)
        {
            later.Add(node.NodeId);
            if (node.BranchOf is null)
            {
                parents[node.NodeId] = node;
            }
        }

        // A parent publishes what its branches wrote when it commits: until the walk reaches it, they are checked
        // against the state before all of them, as the parent is.
        var pending = new List<(CompiledNode Branch, CompiledNode? Appender, bool Unskippable)>();
        HashSet<int>? branchFilled = null;
        var dependent = new HashSet<(string, string)>();
        var readAfter = ReadsAfterRowSources(ordered, fallbacks, parents, output, taps);
        for (var i = 0; i < ordered.Count; i++)
        {
            var node = ordered[i];
            var parent = node.BranchOf is { } of ? parents.GetValueOrDefault(of) : null;

            var position = WithFallback(node, fallbacks);
            for (var j = i + 1; j < ordered.Count && ordered[j].Order == node.Order; j++)
            {
                var other = ordered[j];
                if (string.Equals(node.Group, other.Group, StringComparison.Ordinal))
                {
                    if (Dependent(position, WithFallback(other, fallbacks), together: true))
                    {
                        _diagnostics.Error("BRANCH_DEPENDENCY", artifact, other.Pointer,
                            $"'{node.NodeId}' and '{other.NodeId}' run together in '{node.Group}' but depend on each other: a branch sees neither its parent's writes nor another branch's.",
                            $"write different columns and read them in a node after '{node.Group}'; the version an earlier node wrote is read as col.<column>@<node>");
                    }
                }
                else if (Dependent(position, WithFallback(other, fallbacks), together: false) && dependent.Add((node.Group, other.Group)))
                {
                    _diagnostics.Error("ORDER_DEPENDENCY", artifact, parents.GetValueOrDefault(other.Group, other).Pointer + "/order",
                        $"Nodes '{node.NodeId}' and '{other.NodeId}' share order {node.Order} but depend on each other.",
                        node.BranchOf is null && other.BranchOf is null ? "give them different orders" : $"give '{node.Group}' and '{other.Group}' different orders");
                }
            }

            if (node.BranchOf is not null)
            {
                ValidateBranch(node, parent, position.Fallback, artifact);
            }

            foreach (var logical in node.RequiredOutputs)
            {
                if (!guaranteed.Contains(logical) && !WrittenTogether(ordered, i, n => Writes(n, logical)))
                {
                    var column = schema.Columns[logical];
                    var (why, hint) = MissingProducer(column.Name, logical, n => Writes(n, logical),
                        $"ExpressionScorer@1 with \"output_col\": \"{column.Name}\"", "column", node, possible, held, ordered, i);
                    _diagnostics.Error("COLUMN_NO_PRODUCER", artifact, node.Pointer, node.Where is not null && Writes(node, logical)
                        ? $"Node '{node.NodeId}' writes non-nullable column '{column.Name}' only on the rows its 'where' holds for, and every other row keeps "
                          + $"the value it had, but {why}."
                        : $"Node '{node.NodeId}' reads non-nullable column '{column.Name}', but {why}.", hint);
                }
            }

            var fallback = position.Fallback;
            if (node.OnFailure == FailurePolicy.Fallback)
            {
                if (fallback is null)
                {
                    _diagnostics.Error("FALLBACK_UNKNOWN", artifact, node.Pointer + "/fallback",
                        $"Fallback node '{node.FallbackNodeId}' does not exist or is not declared with \"role\": \"fallback\".");
                }
                else if (!SameOutputs(node, fallback))
                {
                    _diagnostics.Error("FALLBACK_OUTPUTS", artifact, fallback.Pointer,
                        $"Fallback '{fallback.NodeId}' must produce exactly the columns and request columns of '{node.NodeId}'.");
                }
                else if (node.Where is not null && WhereRefused(fallback.Descriptor.Id, fallback.Descriptor, isFallback: false) is (string why, _))
                {
                    _diagnostics.Error("WHERE_NOT_ALLOWED", artifact, fallback.Pointer,
                        $"Fallback '{fallback.NodeId}' works on the rows the 'where' of '{node.NodeId}' holds for: {why}",
                        $"fall back to a node that writes the same columns, or remove 'where' from '{node.NodeId}'");
                }
                else
                {
                    foreach (var logical in fallback.RequiredOutputs)
                    {
                        if (!guaranteed.Contains(logical))
                        {
                            _diagnostics.Error("COLUMN_NO_PRODUCER", artifact, fallback.Pointer,
                                $"Fallback '{fallback.NodeId}' (for '{node.NodeId}') reads non-nullable column '{schema.Columns[logical].Name}', which is not guaranteed to be produced before it.",
                                "make the producer unskippable, or declare the column nullable and handle missing values with '??'");
                        }
                    }
                }
            }

            // What a branch wrote is there after its parent only when the parent ran and did not fail; the columns of
            // the rows a parent takes from its branches are there whenever it committed, whichever branch brought rows.
            // A node with 'where' writes some rows only: it never makes a column certain.
            var unskippable = node.Where is null && (node.BranchOf is null ? Unskippable(node, fallback)
                : parent is not null && Certain(parent) && (IsRowSource(node) || Unskippable(node, fallback)));

            // A failed node is rolled back, so it is not the fallback's predecessor: both are checked against the state
            // before this position, and the state after it is what either may leave.
            var appender = Appends(node) ? node : fallback is not null && Appends(fallback) ? fallback : null;
            var rewriter = !IsRowSource(node) ? node : fallback is not null && !IsRowSource(fallback) ? fallback : null;
            if (appender is not null)
            {
                ValidateRowSource(appender, parent, possible, versions, rewritten, lacking, rowSources, readAfter[i], artifact);
            }
            else if ((IsRowSource(node) ? node : fallback is not null && IsRowSource(fallback) ? fallback : null) is { } taker)
            {
                // One that takes its rows from branches (a fallback has none): the columns it writes for them, as any row source's.
                ValidateRowSource(taker, null, possible, versions, rewritten, lacking, rowSources, null, artifact);
            }

            foreach (var output2 in node.Outputs)
            {
                var column = schema.Columns[output2.LogicalId];
                if (rewriter is not null && possible.TryGetValue(output2.LogicalId, out var previous) && !column.Flow)
                {
                    _diagnostics.Error("COLUMN_MULTIPLE_PRODUCERS", artifact, rewriter.Pointer,
                        $"Column '{column.Name}' is produced by both '{previous}' and '{rewriter.NodeId}' on the same path.",
                        "declare it with \"flow\": true to allow rewriting, or write a new column");
                }
            }

            if (rewriter is not null)
            {
                foreach (var o in rewriter.Outputs)
                {
                    versions[o.LogicalId] = rewriter.NodeId;
                }
            }

            if (node.BranchOf is not null)
            {
                pending.Add((node, appender, unskippable));
            }
            else
            {
                if (pending.Count > 0)
                {
                    ValidateBranchRows(node, pending, lacking, artifact);
                }

                foreach (var (branch, brings, certain) in pending)
                {
                    if (!string.Equals(branch.BranchOf, node.NodeId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    Produced(branch, certain, Certain(node) ? null : node.NodeId, everyRow: !IsRowSource(branch));
                    if (brings is not null)
                    {
                        rowSources.Add((brings, node, i));
                    }
                }

                pending.Clear();
                if (appender is not null)
                {
                    rowSources.Add((appender, null, i));
                }

                // Where a fallback that appends rows runs in the node's place, the rows before it have no value of the node's.
                Produced(node, unskippable, everyRow: !IsRowSource(node) && (fallback is null || !IsRowSource(fallback)));
            }

            void Produced(CompiledNode writer, bool certain, string? holder = null, bool everyRow = false)
            {
                foreach (var written in writer.Outputs)
                {
                    possible[written.LogicalId] = writer.NodeId;
                    held.Remove(written.LogicalId);
                    if (certain)
                    {
                        guaranteed.Add(written.LogicalId);
                        if (everyRow)
                        {
                            rewritten[written.LogicalId] = i;
                        }
                    }
                    else if (holder is not null)
                    {
                        held[written.LogicalId] = holder;
                    }
                }
            }

            if (fallback is not null)
            {
                MarkContextFetched(fetched, fallback.ReadFeatures);
            }

            // What a branch read is filled before any branch of its parent starts: there where a tap after the parent
            // is captured, and from the parent on when the parent runs in every request.
            var filled = node.BranchOf is not null && !MaySkip(node) && parent is not null && RunsBranches(parent);
            HashSet<int>? ofBranches = null;
            if (node.BranchOf is null)
            {
                (ofBranches, branchFilled) = (branchFilled, null);
            }
            else if (filled && !IsRowSource(node))
            {
                MarkWholeRowFetched(branchFilled ??= new HashSet<int>(), node);
            }

            // A fill writes the rows live when it runs, and a tap never fills. A tap of entered or dropped rows logs
            // rows that were live when the node filled, and none that this position appends.
            HashSet<int>? entered = null;
            if (AttachedTo(taps, node.NodeId, enteredOrDropped: true))
            {
                entered = [.. fetched, .. ofBranches ?? []];
                MarkWholeRowFetched(entered, node);
            }

            HashSet<int>? here = fetched;
            if (node.BranchOf is not null && IsRowSource(node))
            {
                // Its parent appends the rows it brings, and is a row source: the parent forgets what they lack, after
                // the rows that entered it.
                MarkContextFetched(fetched, node.ReadFeatures);
                here = null;
            }
            else if (appender is not null || IsRowSource(node))
            {
                ForgetCandidateFeatures(fetched);
                MarkContextFetched(fetched, node.ReadFeatures);
                here = null;
            }
            else if (MaySkip(node) || (node.BranchOf is not null && (!filled || MaySkip(parent!))))
            {
                MarkContextFetched(fetched, node.ReadFeatures);
                here = AttachedTo(taps, node.NodeId, enteredOrDropped: false) ? [.. fetched, .. ofBranches ?? []] : null;
            }

            if (here is not null)
            {
                MarkWholeRowFetched(here, node);
            }

            later.Remove(node.NodeId);
            if (taps is not null)
            {
                foreach (var tap in taps)
                {
                    if (tap.AttachAfter == node.NodeId && node.BranchOf is null)
                    {
                        ValidateTap(tap, possible, tap.Scope == TapScope.Survived ? here ?? fetched : entered!, later, ordered, fallbacks, output, artifact);
                    }
                }
            }
        }

        if (taps is not null && output is not null)
        {
            foreach (var (_, expression) in output.Columns)
            {
                foreach (var symbol in expression.Reads)
                {
                    if (symbol.Kind == SymbolKind.Column && schema.Columns[symbol.Id].FeatureIndex is >= 0 and var f)
                    {
                        MarkFetched(fetched, [f]);
                    }
                }
            }

            foreach (var tap in taps)
            {
                if (tap.AttachOutput)
                {
                    ValidateTap(tap, possible, fetched, later, ordered, fallbacks, output, artifact);
                }
            }
        }

        if (output is not null)
        {
            foreach (var (name, expression) in output.Columns)
            {
                foreach (var symbol in expression.Reads)
                {
                    if (symbol is { Kind: SymbolKind.Column, FixedSlot: < 0 } && !symbol.Type.Nullable && !guaranteed.Contains(symbol.Id))
                    {
                        var column = schema.Columns[symbol.Id].Name;
                        var nullable = "declare the column nullable and handle missing values with '??'";
                        var (why, hint) = possible.TryGetValue(symbol.Id, out var producer)
                            ? MayNotProduce(producer, held.GetValueOrDefault(symbol.Id), nullable)
                            : ("no node writes it", $"add a node that writes '{column}', or {nullable}");
                        _diagnostics.Error("COLUMN_NO_PRODUCER", artifact, "/output/columns/" + JsonPointer.Escape(name),
                            $"Output reads non-nullable column '{column}', which is not guaranteed to be produced: {why}.", hint);
                    }
                }
            }
        }

        foreach (var node in ordered)
        {
            foreach (var read in node.VersionReads)
            {
                ValidateVersionRead(read, "Node", node.NodeId, node.Pointer, PinnedAt(node, read), ordered, fallbacks, artifact);
            }
        }

        foreach (var (_, fallback) in fallbacks)
        {
            foreach (var read in fallback.VersionReads)
            {
                ValidateVersionRead(read, "Fallback", fallback.NodeId, fallback.Pointer, "/config", ordered, fallbacks, artifact);
            }
        }

        if (taps is not null)
        {
            foreach (var tap in taps)
            {
                foreach (var read in tap.VersionReads)
                {
                    ValidateVersionRead(read, "Tap", tap.TapId, "/log_taps/", JsonPointer.Escape(tap.TapId), ordered, fallbacks, artifact);
                }
            }
        }

        if (output is not null)
        {
            foreach (var (name, read) in output.VersionReads)
            {
                ValidateVersionRead(read, "Output column", name, "/output/columns/", JsonPointer.Escape(name), ordered, fallbacks, artifact);
            }
        }

        if (taps is not null)
        {
            ValidateTapDependencies(taps, ordered, fallbacks, output, artifact);
        }

        ValidateRequestColumns(ordered, fallbacks, parents, output, taps, artifact);
    }

    private static (string Why, string Hint) MissingProducer(
        string name, int id, Func<CompiledNode, bool> writes, string example, string what, CompiledNode reader, Dictionary<int, string> possible,
        Dictionary<int, string> held, List<CompiledNode> ordered, int readerIndex)
    {
        var nullable = $"declare the {what} nullable and handle missing values with '??'";
        if (possible.TryGetValue(id, out var producer))
        {
            return MayNotProduce(producer, held.GetValueOrDefault(id), nullable);
        }

        for (var j = readerIndex + 1; j < ordered.Count; j++)
        {
            if (writes(ordered[j]))
            {
                var later = ordered[j];
                return ($"its producer '{later.NodeId}' runs later (order {later.Order}, after {reader.Order})",
                    $"give '{reader.Group}' an order above {later.Order}, or '{later.Group}' one below {reader.Order}");
            }
        }

        return ("no node writes it", $"add a node before '{reader.NodeId}' that writes '{name}' (e.g. {example}), or {nullable}");
    }

    /// <param name="parent">The node the producer is a branch of, when that node is what may leave its writes out.</param>
    private static (string Why, string Hint) MayNotProduce(string producer, string? parent, string nullable) => parent is null
        ? ($"its producer '{producer}' may be skipped (when, min_remaining_ms or on_failure: skip)", $"make '{producer}' unskippable or give it a fallback, or {nullable}")
        : ($"its producer '{producer}' is a branch of '{parent}', and what a branch wrote stays only when its parent commits, which '{parent}' may not "
           + "(when, min_remaining_ms, on_failure)",
            $"let '{parent}' run in every request and fail it when it fails (no 'when', no 'min_remaining_ms', on_failure: fail_request), or {nullable}");

    /// <summary>A node that runs together with the reader (its parent, its branch, another branch of its parent) writes it: BRANCH_DEPENDENCY names the pair.</summary>
    private static bool WrittenTogether(List<CompiledNode> ordered, int reader, Func<CompiledNode, bool> writes)
    {
        var node = ordered[reader];
        for (var j = reader - 1; j >= 0 && Same(ordered[j]); j--)
        {
            if (writes(ordered[j]))
            {
                return true;
            }
        }

        for (var j = reader + 1; j < ordered.Count && Same(ordered[j]); j++)
        {
            if (writes(ordered[j]))
            {
                return true;
            }
        }

        return false;

        bool Same(CompiledNode other) => other.Order == node.Order && string.Equals(other.Group, node.Group, StringComparison.Ordinal);
    }

    private void ValidateRequestColumns(
        List<CompiledNode> ordered, IReadOnlyDictionary<string, CompiledNode> fallbacks, Dictionary<string, CompiledNode> parents, OutputPlan? output,
        IReadOnlyList<CompiledTap>? taps, string artifact)
    {
        var schema = Schema;
        if (schema.RequestColumns.Count == 0)
        {
            return;
        }

        var guaranteed = new HashSet<int>();
        var possible = new Dictionary<int, string>();
        var held = new Dictionary<int, string>(); // as in ValidateDataFlow
        var pending = new List<(CompiledNode Branch, bool Unskippable)>(); // published when the parent commits, as in ValidateDataFlow
        for (var i = 0; i < ordered.Count; i++)
        {
            var node = ordered[i];
            var (_, fallback) = WithFallback(node, fallbacks);
            RequireWritten(node, $"Node '{node.NodeId}'", i);
            if (fallback is not null && SameOutputs(node, fallback))
            {
                RequireWritten(fallback, $"Fallback '{fallback.NodeId}' (for '{node.NodeId}')", i);
            }

            foreach (var o in node.RequestOutputs)
            {
                if (possible.TryGetValue(o.ContextId, out var previous) && !schema.ContextFields[o.ContextId].Flow)
                {
                    _diagnostics.Error("COLUMN_MULTIPLE_PRODUCERS", artifact, node.Pointer,
                        $"Request column '{o.Name}' is written by both '{previous}' and '{node.NodeId}' on the same path.",
                        "declare it with \"flow\": true to allow rewriting, or write a new request column");
                }
            }

            if (node.BranchOf is { } of)
            {
                pending.Add((node, Unskippable(node, fallback) && parents.TryGetValue(of, out var parent) && Certain(parent)));
            }
            else
            {
                foreach (var (branch, certain) in pending)
                {
                    if (string.Equals(branch.BranchOf, node.NodeId, StringComparison.Ordinal))
                    {
                        Written(branch, certain, Certain(node) ? null : node.NodeId);
                    }
                }

                pending.Clear();
                Written(node, Unskippable(node, fallback));
            }

            foreach (var tap in taps ?? Array.Empty<CompiledTap>())
            {
                if (tap.AttachAfter == node.NodeId && node.BranchOf is null)
                {
                    TapReads(tap, $"'{node.NodeId}'");
                }
            }
        }

        foreach (var tap in taps ?? Array.Empty<CompiledTap>())
        {
            if (tap.AttachOutput)
            {
                TapReads(tap, "the output");
            }
        }

        foreach (var (name, expression) in output?.Columns ?? [])
        {
            OutputReads("/output/columns/", "Output column", name, expression);
        }

        foreach (var (name, expression) in output?.Values ?? [])
        {
            OutputReads("/output/values/", "Output value", name, expression);
        }

        void OutputReads(string section, string what, string name, CompiledExpression expression)
        {
            foreach (var symbol in expression.Reads)
            {
                if (symbol.Kind == SymbolKind.Context && schema.ContextFields[symbol.Id] is { Kind: ContextFieldKind.RequestColumn } field
                    && !field.Type.Nullable && !guaranteed.Contains(field.Id))
                {
                    var (why, hint) = possible.TryGetValue(field.Id, out var producer)
                        ? MayNotProduce(producer, held.GetValueOrDefault(field.Id), "declare the request column nullable and read it with '??'")
                        : ("no node writes it", $"add a node that writes '{field.Name}' (e.g. RequestAggregate@1), or declare the request column nullable");
                    _diagnostics.Error("COLUMN_NO_PRODUCER", artifact, section + JsonPointer.Escape(name),
                        $"{what} '{name}' reads non-nullable request column '{field.Name}', which is not guaranteed to be written: {why}.", hint);
                }
            }
        }

        void Written(CompiledNode writer, bool certain, string? holder = null)
        {
            foreach (var o in writer.RequestOutputs)
            {
                possible[o.ContextId] = writer.NodeId;
                held.Remove(o.ContextId);
                if (certain)
                {
                    guaranteed.Add(o.ContextId);
                }
                else if (holder is not null)
                {
                    held[o.ContextId] = holder;
                }
            }
        }

        void RequireWritten(CompiledNode reader, string subject, int position)
        {
            foreach (var id in reader.RequestReads)
            {
                var field = schema.ContextFields[id];
                if (!field.Type.Nullable && !guaranteed.Contains(id) && !WrittenTogether(ordered, position, n => WritesRequest(n, id)))
                {
                    var (why, hint) = MissingProducer(field.Name, id, n => WritesRequest(n, id), $"RequestAggregate@1 with \"values\": {{ \"{field.Name}\": ... }}",
                        "request column", ordered[position], possible, held, ordered, position);
                    _diagnostics.Error("COLUMN_NO_PRODUCER", artifact, reader.Pointer,
                        $"{subject} reads non-nullable request column '{field.Name}', but {why}.", hint);
                }
            }
        }

        void TapReads(CompiledTap tap, string where)
        {
            foreach (var id in tap.RequestReads)
            {
                if (!possible.ContainsKey(id))
                {
                    _diagnostics.Error("TAP_COLUMN_NOT_PRODUCED", artifact, "/log_taps/" + JsonPointer.Escape(tap.TapId),
                        $"Tap '{tap.TapId}' reads request column '{schema.ContextFields[id].Name}', which no node writes before {where}.",
                        tap.AttachOutput
                            ? "keep a node that writes it in every arm combination with the tap"
                            : "attach the tap after a node that writes it, or to the output");
                }
            }
        }
    }

    private void ValidateTapDependencies(
        IReadOnlyList<CompiledTap> taps, List<CompiledNode> timeline, IReadOnlyDictionary<string, CompiledNode> fallbacks, OutputPlan? output, string artifact)
    {
        HashSet<int>? read = null;
        foreach (var tap in taps)
        {
            if (tap.AttachAfter is { } after)
            {
                var found = false;
                foreach (var node in timeline)
                {
                    if (node.NodeId == after)
                    {
                        found = true;
                        if (node.BranchOf is { } parent)
                        {
                            _diagnostics.Error("TAP_UNKNOWN_NODE", artifact, "/log_taps/" + JsonPointer.Escape(tap.TapId) + "/attach/after",
                                $"Tap '{tap.TapId}' attaches after branch '{after}', which runs on a view of its own inside '{parent}'; taps fire after nodes of the timeline.",
                                $"attach after '{parent}': what its branches wrote is there");
                        }

                        break;
                    }
                }

                if (!found)
                {
                    _diagnostics.Error("TAP_UNKNOWN_NODE", artifact, "/log_taps/" + JsonPointer.Escape(tap.TapId) + "/attach/after",
                        fallbacks.ContainsKey(after)
                            ? $"Tap '{tap.TapId}' attaches after fallback '{after}', which only runs in place of another node; taps never fire after it."
                            : $"Tap '{tap.TapId}' attaches after '{after}', which is not a node of the pipeline.",
                        fallbacks.ContainsKey(after)
                            ? $"attach after the node that falls back to '{after}': its taps capture the fallback's output too"
                            : $"attach after a node that runs wherever the tap does (an arm that adds '{after}' can add the tap too), or use {{\"output\": true}}");
                }
            }

            if (tap.ReadContextFeatures.Length == 0)
            {
                continue;
            }

            if (read is null)
            {
                // The readers every request of this combination prefetches for (ExecutionPlan.ContextFeaturesOf): a
                // fallback only where a node falls back to it. What a trigger's conditions add depends on the request.
                read = new HashSet<int>();
                foreach (var node in timeline)
                {
                    MarkFetched(read, node.ReadFeatures);
                    if (WithFallback(node, fallbacks).Fallback is { } fallback)
                    {
                        MarkFetched(read, fallback.ReadFeatures);
                    }
                }

                if (output is not null)
                {
                    foreach (var expression in output.Expressions())
                    {
                        MarkSymbols(read, expression);
                    }
                }
            }

            foreach (var f in tap.ReadContextFeatures)
            {
                if (!read.Contains(f))
                {
                    _diagnostics.Error("TAP_FEATURE_NOT_FETCHED", artifact, "/log_taps/" + JsonPointer.Escape(tap.TapId),
                        $"Tap '{tap.TapId}' reads context feature '{_features[f].Definition.Name}', which no node or output column reads; taps never trigger fetches.",
                        UnusedFallbackReading(f, fallbacks) is { } unused
                            ? $"fallback '{unused}' reads it, but no node falls back to '{unused}' here, so nothing a request runs here reads it: log a context feature that a node or the output reads wherever the tap runs"
                            : "log a context feature that a node or the output reads wherever the tap runs (an arm that adds the reader can add the tap's field too)");
                }
            }
        }
    }

    /// <summary>The fallback (the first by id) that reads <paramref name="feature"/>, one no reader of the combination reads.</summary>
    private string? UnusedFallbackReading(int feature, IReadOnlyDictionary<string, CompiledNode> fallbacks)
    {
        string? unused = null;
        var reads = new HashSet<int>();
        foreach (var (id, fallback) in fallbacks)
        {
            if (unused is null || string.CompareOrdinal(id, unused) < 0)
            {
                reads.Clear();
                MarkFetched(reads, fallback.ReadFeatures);
                unused = reads.Contains(feature) ? id : unused;
            }
        }

        return unused;
    }

    /// <summary>
    /// A pinned version (<c>col.x@node</c>) read where the nodes of one combination run: the pinned node must be among
    /// them and write the column there, into a version of its own. That it may not run in a request (skipped, failed,
    /// after the reader) is the runtime's to handle: the read is missing.
    /// </summary>
    /// <param name="pointer">The reader's location with <paramref name="pointerSuffix"/>, joined only for an error: this runs for every combination.</param>
    private void ValidateVersionRead(
        VersionRead read, string kind, string reader, string pointer, string pointerSuffix, List<CompiledNode> timeline,
        IReadOnlyDictionary<string, CompiledNode> fallbacks, string artifact)
    {
        CompiledNode? pinned = null;
        foreach (var node in timeline)
        {
            if (node.NodeId == read.Node)
            {
                pinned = node;
                break;
            }
        }

        if (pinned is null && fallbacks.TryGetValue(read.Node, out var fallback))
        {
            pinned = fallback;
        }

        var unknown = pinned is null || !Writes(pinned, read.Logical);
        if (!unknown && !IsRowSource(pinned!))
        {
            return;
        }

        var column = Schema.Columns[read.Logical].Name;
        var where = pointer + pointerSuffix;
        if (unknown)
        {
            _diagnostics.Error("VERSION_REF_UNKNOWN", artifact, where,
                pinned is null
                    ? $"{kind} '{reader}' reads 'col.{column}@{read.Node}', but there is no node '{read.Node}'."
                    : $"{kind} '{reader}' reads 'col.{column}@{read.Node}', but '{read.Node}' does not write '{column}'.",
                $"pin a node that writes '{column}', or read 'col.{column}' (its latest version)");
        }
        else
        {
            _diagnostics.Error("VERSION_REF_ROW_SOURCE", artifact, where,
                $"{kind} '{reader}' reads 'col.{column}@{read.Node}', which pins a row source's output; row sources have no per-node version.",
                $"read 'col.{column}' before a later node rewrites it, or copy it to a new column with an ExpressionScorer");
        }
    }

    /// <summary>Where a node's config pins the version it reads: its <c>where</c>, or the rest of its config.</summary>
    private static string PinnedAt(CompiledNode node, VersionRead read)
    {
        foreach (var symbol in node.Where?.Reads ?? [])
        {
            if (symbol is { Kind: SymbolKind.Column, FixedSlot: >= 0 } && symbol.Id == read.Logical && symbol.Name.EndsWith("@" + read.Node, StringComparison.Ordinal))
            {
                return "/where";
            }
        }

        return "/config";
    }

    private string? FirstParam(CompiledExpression expression)
    {
        var names = expression.Names;
        for (var i = 0; i < names.Count; i++)
        {
            if (names[i].Kind == SymbolKind.Param)
            {
                return Schema.Params[names[i].Id].Name;
            }
        }

        return null;
    }

    private static bool Unskippable(CompiledNode node, CompiledNode? fallback) =>
        !MaySkip(node) && (node.OnFailure == FailurePolicy.FailRequest || (fallback is not null && fallback.OnFailure == FailurePolicy.FailRequest));

    /// <summary>
    /// The columns a node with <c>where</c> needs produced before it: what it reads, and each non-nullable column it writes,
    /// whose value the rows it leaves out keep.
    /// </summary>
    private static HashSet<int> WithNonNullableOutputs(IReadOnlyCollection<int> required, IReadOnlyList<OutputColumn> outputs)
    {
        var all = new HashSet<int>(required);
        foreach (var output in outputs)
        {
            if (!output.Type.Nullable)
            {
                all.Add(output.LogicalId);
            }
        }

        return all;
    }

    /// <summary>Why a node may not have a <c>where</c>, and the fix; null when it may.</summary>
    private static (string? Why, string? Fix) WhereRefused(string op, OperatorDescriptor descriptor, bool isFallback)
    {
        if (isFallback)
        {
            return ("'where' does not apply to a fallback: it works on the rows of the node it stands in for.",
                "remove 'where'; the node that falls back to this one says which rows");
        }

        if (descriptor.Branches is not null)
        {
            return ($"'{op}' runs branches, which choose their rows themselves.", "put 'where' on the branches that work on some of the rows");
        }

        if ((descriptor.Effects & Effects.RowSource) != 0)
        {
            return ($"'where' chooses among the rows a node finds; '{op}' appends rows.",
                "drop the rows it should not add in a node after it (ExpressionFilter@1), or say in its config what it fetches");
        }

        return (descriptor.Effects & Effects.RowOrder) != 0
            ? ($"'{op}' orders the rows: an order of some rows among the others is not one an operator can decide alone.",
                "order every row, by a score the nodes before it compute for the rows that need one")
            : (null, null);
    }

    private static HashSet<int> ParamsOf(CompiledExpression expression)
    {
        var parameters = new HashSet<int>();
        foreach (var symbol in expression.Reads)
        {
            if (symbol.Kind == SymbolKind.Param)
            {
                parameters.Add(symbol.Id);
            }
        }

        return parameters;
    }

    private HashSet<int> FeaturesOf(CompiledExpression expression)
    {
        var features = new HashSet<int>();
        foreach (var symbol in expression.Reads)
        {
            if (FeatureIndexOf(symbol) is >= 0 and var f)
            {
                features.Add(f);
            }
        }

        return features;
    }

    private static bool MaySkip(CompiledNode node) => node.When is not null || node.MinRemainingMs is not null;

    private void ForgetCandidateFeatures(HashSet<int> fetched)
    {
        List<int>? candidate = null;
        foreach (var f in fetched)
        {
            if (!_features[f].IsContext)
            {
                (candidate ??= new List<int>()).Add(f);
            }
        }

        if (candidate is not null)
        {
            foreach (var f in candidate)
            {
                fetched.Remove(f);
            }
        }
    }

    private static bool AttachedTo(IReadOnlyList<CompiledTap>? taps, string nodeId, bool enteredOrDropped)
    {
        if (taps is not null)
        {
            foreach (var tap in taps)
            {
                if (tap.AttachAfter == nodeId && (tap.Scope != TapScope.Survived) == enteredOrDropped)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// For each position that may append rows (by its node or its fallback): the non-nullable columns something after it
    /// relies on for every row, with the first that does, before an unskippable node that is not a row source writes them
    /// again for every live row. What relies on a column: a node or fallback reading it, a tap logging it, the output, and
    /// a later row source writing it (it writes into the current version and checks every live row at commit).
    /// </summary>
    private Dictionary<int, Dictionary<int, string>> ReadsAfterRowSources(
        List<CompiledNode> ordered, IReadOnlyDictionary<string, CompiledNode> fallbacks, Dictionary<string, CompiledNode> parents, OutputPlan? output,
        IReadOnlyList<CompiledTap>? taps)
    {
        var schema = Schema;
        var result = new Dictionary<int, Dictionary<int, string>>();
        var read = new Dictionary<int, string>();
        if (output is not null)
        {
            foreach (var (name, expression) in output.Columns)
            {
                foreach (var symbol in expression.Reads)
                {
                    if (symbol.Kind == SymbolKind.Column && !symbol.Type.Nullable && schema.Columns[symbol.Id].Kind == ColumnKind.Output)
                    {
                        read[symbol.Id] = $"output column '{name}'";
                    }
                }
            }
        }

        TapReads(null);
        Dictionary<int, string>? afterParent = null;
        for (var i = ordered.Count - 1; i >= 0; i--)
        {
            var (node, fallback) = WithFallback(ordered[i], fallbacks);
            TapReads(node.NodeId);
            if (node.BranchOf is null)
            {
                afterParent = i > 0 && ordered[i - 1].BranchOf == node.NodeId ? new Dictionary<int, string>(read) : null;
            }

            var appends = Appends(node) || (fallback is not null && Appends(fallback));
            if (appends)
            {
                result[i] = node.BranchOf is null ? new Dictionary<int, string>(read) : afterParent ?? new Dictionary<int, string>();
            }
            else if (!IsRowSource(node) && (node.BranchOf is { } of
                         ? Unskippable(node, fallback) && parents.TryGetValue(of, out var parent) && Certain(parent)
                         : Unskippable(node, fallback)))
            {
                // Every live row has its value after this node, whatever a row source before it appended.
                foreach (var o in node.Outputs)
                {
                    read.Remove(o.LogicalId);
                }
            }

            foreach (var runs in new[] { node, fallback })
            {
                if (runs is null)
                {
                    continue;
                }

                foreach (var logical in runs.RequiredOutputs)
                {
                    read[logical] = $"'{runs.NodeId}'";
                }

                if (IsRowSource(runs))
                {
                    foreach (var o in runs.Outputs)
                    {
                        if (!schema.Columns[o.LogicalId].Type.Nullable)
                        {
                            read[o.LogicalId] = $"row source '{runs.NodeId}' (it writes the column and checks every live row at commit)";
                        }
                    }
                }
            }
        }

        return result;

        void TapReads(string? after)
        {
            foreach (var tap in taps ?? Array.Empty<CompiledTap>())
            {
                if (string.Equals(tap.AttachAfter, after, StringComparison.Ordinal))
                {
                    foreach (var logical in tap.ReadOutputs)
                    {
                        if (!schema.Columns[logical].Type.Nullable)
                        {
                            read[logical] = $"tap '{tap.TapId}'";
                        }
                    }
                }
            }
        }
    }

    /// <param name="parent">For a branch, or the fallback of one: the node that appends the rows it brings, and writes its own columns for them.</param>
    /// <param name="rewritten">Columns → the walk position where a node that runs in every request last wrote them for every live row.</param>
    /// <param name="lacking">The (row source, column) pairs already reported: a row source is told once that its rows lack a column.</param>
    private void ValidateRowSource(
        CompiledNode node, CompiledNode? parent, Dictionary<int, string> possible, Dictionary<int, string> versions, Dictionary<int, int> rewritten,
        HashSet<(string, int)> lacking, List<(CompiledNode Source, CompiledNode? Parent, int At)> earlier, Dictionary<int, string>? readAfter, string artifact)
    {
        var schema = Schema;
        foreach (var logical in possible.Keys)
        {
            var column = schema.Columns[logical];
            if (readAfter is not null && !column.Type.Nullable && !Brings(node, parent, logical) && readAfter.TryGetValue(logical, out var reader)
                && lacking.Add((node.NodeId, logical)))
            {
                _diagnostics.Error("ROW_SOURCE_AFTER_COLUMN", artifact, node.Pointer,
                    $"Row source '{node.NodeId}' appends rows after non-nullable column '{column.Name}' is produced but does not write it, " +
                    $"and {reader} relies on it for every row.",
                    versions.TryGetValue(logical, out var writer)
                        ? $"write '{column.Name}' for the rows it appends (they join the version '{writer}' wrote), move the row source before '{writer}', or declare the column nullable and handle missing values with '??'"
                        : "write the column in the row source, move it earlier, or declare the column nullable and handle missing values with '??'");
            }
        }

        foreach (var output in node.Outputs)
        {
            var column = schema.Columns[output.LogicalId];
            if (column.Type.Nullable)
            {
                continue;
            }

            // A node between the two gave the earlier rows a value only if it runs in every request and wrote every row.
            var written = rewritten.TryGetValue(output.LogicalId, out var at) ? at : -1;
            foreach (var (before, beforeParent, appended) in earlier)
            {
                if (Brings(before, beforeParent, output.LogicalId) || written > appended || !lacking.Add((before.NodeId, output.LogicalId)))
                {
                    continue;
                }

                var between = possible.TryGetValue(output.LogicalId, out var writer) && !Writes(before, output.LogicalId) ? writer : null;
                _diagnostics.Error("ROW_SOURCE_BEFORE_COLUMN", artifact, before.Pointer,
                    $"Row source '{before.NodeId}' appends rows but does not write non-nullable column '{column.Name}', which the " +
                    $"later row source '{node.NodeId}' writes for its own rows; the rows of '{before.NodeId}' would have no value in it" +
                    (between is null ? "." : $" in a request where '{between}' wrote none (it was skipped, it failed, or its fallback ran)."),
                    $"write '{column.Name}' in '{before.NodeId}' too, or declare it nullable " +
                    $"(\"{column.Name}\": {{ \"type\": \"{column.Type.AsNullable()}\" }}) and handle missing values with '??'");
            }
        }
    }

    private static bool IsRowSource(CompiledNode node) => (node.Effects & Effects.RowSource) != 0;

    /// <summary>Appends rows of its own: a row source whose operator runs no branches (one that does appends only the rows they bring).</summary>
    private static bool Appends(CompiledNode node) => IsRowSource(node) && node.Descriptor.Branches is null;

    /// <summary>The rows a row source appends have a value in the column: it writes it, or the parent that appends its rows does.</summary>
    private static bool Brings(CompiledNode source, CompiledNode? parent, int logical) => Writes(source, logical) || (parent is not null && Writes(parent, logical));

    /// <summary>The node runs in every request and its failure fails the request: what its branches wrote is published.</summary>
    private static bool Certain(CompiledNode parent) => !MaySkip(parent) && parent.OnFailure == FailurePolicy.FailRequest;

    /// <summary>
    /// Reaching the node fills what its branches read: it fills nothing of its own before them, or the request fails
    /// when that fill does.
    /// </summary>
    private static bool RunsBranches(CompiledNode parent) => parent.FilledFeatures.IsEmpty || parent.OnFailure == FailurePolicy.FailRequest;

    /// <summary>What a branch needs of its parent: an operator that runs branches, and takes what this one may do.</summary>
    private void ValidateBranch(CompiledNode branch, CompiledNode? parent, CompiledNode? fallback, string artifact)
    {
        if (parent is null)
        {
            return;
        }

        if (parent.Descriptor.Branches is not { } accepted)
        {
            var running = new List<string>();
            foreach (var factory in _environment.Operators.Factories)
            {
                if (factory.Descriptor.Branches is not null)
                {
                    running.Add(factory.Descriptor.Id);
                }
            }

            _diagnostics.Error("BRANCH_PARENT_OPERATOR", artifact, branch.Pointer + "/of",
                $"Node '{branch.NodeId}' is a branch of '{parent.NodeId}', but {parent.Descriptor.Id} runs no branches.",
                running.Count > 0 ? $"operators that run branches: {string.Join(", ", running)}" : "give the parent an operator that runs branches");
            return;
        }

        foreach (var runs in new[] { branch, fallback })
        {
            if (runs is null)
            {
                continue;
            }

            var rows = (accepted & Effects.RowSource) != 0;
            var who = $"{(ReferenceEquals(runs, branch) ? "Branch" : $"Fallback '{runs.NodeId}' of branch")} '{branch.NodeId}' of '{parent.NodeId}' is a {runs.Descriptor.Id} ({Describe(runs.Effects)})";
            var fix = $"use an operator that fits, or make '{runs.NodeId}' a node of its own with an 'order'";
            if ((runs.Effects & ~accepted) != 0 || (rows && !IsRowSource(runs)))
            {
                _diagnostics.Error("BRANCH_EFFECTS", artifact, runs.Pointer + "/op",
                    $"{who}, but a branch of {parent.Descriptor.Id} {(rows ? "appends rows" : "may only: " + Describe(accepted))}.", fix);
            }
            else if ((runs.Effects & (Effects.RowFilter | Effects.RowOrder | Effects.RowSource)) != 0 && (runs.Effects & Effects.ColumnWriter) != 0 && !IsRowSource(runs))
            {
                // Its parent decides which rows stay: the columns it wrote for the rows it kept would miss the others.
                _diagnostics.Error("BRANCH_EFFECTS", artifact, runs.Pointer + "/op",
                    $"{who}: a branch that changes the rows of its view writes no columns.", fix);
            }
            else if (IsRowSource(runs) && runs.ReadColumns.Length > 0)
            {
                _diagnostics.Error("BRANCH_READS_ROWS", artifact, runs.Pointer,
                    $"{(ReferenceEquals(runs, branch) ? "Branch" : $"Fallback '{runs.NodeId}' of branch")} '{branch.NodeId}' appends rows and reads column "
                    + $"'{Schema.Columns[runs.ReadColumns[0]].Name}': a branch that appends rows starts from no rows, and its parent adds what it brings.",
                    $"read request-level values (ctx.*, req.*, param.*) only, or make '{branch.NodeId}' a node of its own before '{parent.NodeId}'");
            }
        }

        static string Describe(Effects effects)
        {
            var parts = new List<string>();
            foreach (var (effect, what) in new[]
                     {
                         (Effects.RowSource, "appends rows"), (Effects.RowFilter, "drops rows"), (Effects.RowOrder, "reorders rows"),
                         (Effects.ColumnWriter, "writes columns"), (Effects.RequestWriter, "writes request columns"),
                     })
            {
                if ((effects & effect) != 0)
                {
                    parts.Add(what);
                }
            }

            return parts.Count == 0 ? "changes nothing" : string.Join(", ", parts);
        }
    }

    /// <summary>
    /// The rows a parent takes from its branches join one table: a non-nullable column of a branch that appends rows
    /// (whether or not it brings any here) needs a value in the rows every other brings.
    /// </summary>
    /// <param name="lacking">As for <see cref="ValidateRowSource"/>.</param>
    private void ValidateBranchRows(
        CompiledNode parent, List<(CompiledNode Branch, CompiledNode? Appender, bool Unskippable)> branches, HashSet<(string, int)> lacking, string artifact)
    {
        var schema = Schema;
        var written = new SortedDictionary<int, string>();
        foreach (var (branch, _, _) in branches)
        {
            if (!IsRowSource(branch) || branch.BranchOf != parent.NodeId)
            {
                continue;
            }

            foreach (var output in branch.Outputs)
            {
                if (!schema.Columns[output.LogicalId].Type.Nullable && !Writes(parent, output.LogicalId))
                {
                    written.TryAdd(output.LogicalId, branch.NodeId);
                }
            }
        }

        foreach (var (logical, writer) in written)
        {
            var column = schema.Columns[logical];
            var fix = $"or declare it nullable (\"{column.Name}\": {{ \"type\": \"{column.Type.AsNullable()}\" }}) and handle missing values with '??'";
            foreach (var (branch, appender, _) in branches)
            {
                if (appender is not null && branch.BranchOf == parent.NodeId && !Writes(appender, logical) && lacking.Add((appender.NodeId, logical)))
                {
                    _diagnostics.Error("BRANCH_COLUMN_MISSING", artifact, appender.Pointer,
                        $"'{appender.NodeId}' brings rows to '{parent.NodeId}' but does not write non-nullable column '{column.Name}', which its branch '{writer}' writes; "
                        + $"the rows of '{appender.NodeId}' would have no value in it.",
                        $"write '{column.Name}' in '{appender.NodeId}' too, {fix}");
                }
            }
        }
    }

    private void ValidateTap(
        CompiledTap tap, Dictionary<int, string> possible, HashSet<int> fetched, HashSet<string> later, List<CompiledNode> ordered,
        IReadOnlyDictionary<string, CompiledNode> fallbacks, OutputPlan? output, string artifact)
    {
        var pointer = "/log_taps/" + JsonPointer.Escape(tap.TapId);
        var where = tap.AttachOutput ? "the output" : $"'{tap.AttachAfter}'";
        foreach (var pinned in tap.PinnedNodes)
        {
            if (later.Contains(pinned))
            {
                _diagnostics.Error("TAP_PINNED_NOT_PRODUCED", artifact, pointer,
                    $"Tap '{tap.TapId}' reads the version written by '{pinned}', which runs after {where}.",
                    $"attach the tap after '{pinned}', or read a version produced before {where}");
            }
        }

        foreach (var logical in tap.ReadOutputs)
        {
            if (!possible.ContainsKey(logical))
            {
                _diagnostics.Error("TAP_COLUMN_NOT_PRODUCED", artifact, pointer,
                    $"Tap '{tap.TapId}' reads '{Schema.Columns[logical].Name}', which no node produces before {where}.",
                    "attach the tap later, or log a column that exists at this point");
            }
        }

        foreach (var feature in tap.ReadFeatures)
        {
            if (!fetched.Contains(feature))
            {
                _diagnostics.Error("TAP_FEATURE_NOT_FETCHED", artifact, pointer,
                    $"Tap '{tap.TapId}' reads feature '{_features[feature].Definition.Name}', which is not fetched before {where}; taps never trigger fetches.",
                    NotFetchedHint(feature, tap.Scope, later, ordered, fallbacks, output));
            }
        }
    }

    private string NotFetchedHint(
        int feature, TapScope scope, HashSet<string> later, List<CompiledNode> ordered, IReadOnlyDictionary<string, CompiledNode> fallbacks,
        OutputPlan? output)
    {
        var name = _features[feature].Definition.Name;
        var reads = new HashSet<int>();
        string? reader = null;
        var readerMaySkip = false;
        string? appender = null;
        string? laterAppender = null;
        CompiledNode? unsure = null;
        foreach (var node in ordered)
        {
            var before = !later.Contains(node.NodeId);

            // A tap attaches after a node of the timeline: what a branch filled is there after its parent, when the
            // branch runs wherever the parent does.
            var at = node;
            if (node.BranchOf is { } of)
            {
                at = ordered.Find(n => n.BranchOf is null && n.NodeId == of);
                if (at is not null && (MaySkip(node) || !RunsBranches(at)) && ReadsWholeRow(node))
                {
                    (unsure, at) = (unsure ?? node, null);
                }
            }

            if (at is not null && ReadsWholeRow(node))
            {
                // A tap attached to a node is captured only once it ran: one that may be skipped counts there too, and
                // one whose position appends rows only for entered or dropped rows.
                if (!before)
                {
                    if (!AddsRows(at) || scope != TapScope.Survived)
                    {
                        return $"attach the tap after '{at.NodeId}', the first node after this point that reads '{name}'";
                    }

                    laterAppender = at.NodeId;
                }
                else
                {
                    (reader, readerMaySkip, appender) = (at.NodeId, MaySkip(at), null);
                }
            }

            if (before && reader is not null && appender is null && AddsRows(node))
            {
                appender = node.NodeId;
            }
        }

        // The output reads its columns' features for the rows it returns: only a survived tap may attach there.
        if (output is not null && scope == TapScope.Survived)
        {
            foreach (var (_, expression) in output.Columns)
            {
                reads.Clear();
                foreach (var symbol in expression.Reads)
                {
                    if (symbol.Kind == SymbolKind.Column && Schema.Columns[symbol.Id].FeatureIndex is >= 0 and var f)
                    {
                        MarkFetched(reads, f);
                    }
                }

                if (reads.Contains(feature))
                {
                    return $"attach the tap to the output (\"attach\": {{ \"output\": true }}), which reads '{name}'";
                }
            }
        }

        if (appender is not null && appender != reader)
        {
            return $"attach the tap after '{reader}', which reads '{name}': the rows '{appender}' or its fallback appends after it have no value for it";
        }

        if (appender is not null && scope != TapScope.Survived)
        {
            return $"attach the tap after '{reader}', which reads '{name}': a tap of {(scope == TapScope.Entered ? "entered" : "dropped")} rows there logs rows that were live when it filled them";
        }

        if (reader is not null && readerMaySkip && appender is null)
        {
            return $"attach the tap after '{reader}', which reads '{name}': its 'when' or 'min_remaining_ms' may skip it, and then nothing writes the feature for a later point";
        }

        if ((laterAppender ?? appender) is { } last)
        {
            return $"attach the tap after a node after '{last}' that reads '{name}': the rows '{last}' or its fallback appends have no value for it";
        }

        if (unsure is not null)
        {
            return $"make '{unsure.NodeId}', which reads '{name}', a node of its own and attach the tap after it: "
                + $"it does not run wherever '{unsure.BranchOf}' does, and a tap attaches after a node, not a branch";
        }

        string? fallbackReader = null;
        foreach (var (id, fallback) in fallbacks)
        {
            if ((fallbackReader is null || string.CompareOrdinal(id, fallbackReader) < 0) && Reads(fallback.ReadFeatures))
            {
                fallbackReader = id;
            }
        }

        return fallbackReader is null
            ? $"attach the tap after a node that reads '{name}'"
            : $"attach the tap after a node that reads '{name}': fallback '{fallbackReader}' reads it, but a fallback's candidate features are written only when it runs";

        bool ReadsWholeRow(CompiledNode node)
        {
            reads.Clear();
            MarkWholeRowFetched(reads, node);
            return reads.Contains(feature);
        }

        bool Reads(ImmutableArray<int> features)
        {
            reads.Clear();
            MarkFetched(reads, features);
            return reads.Contains(feature);
        }

        bool AddsRows(CompiledNode node) => IsRowSource(node) || (node.OnFailure == FailurePolicy.Fallback && node.FallbackNodeId is { } id
            && fallbacks.TryGetValue(id, out var fallback) && Appends(fallback));
    }

    private void MarkSymbols(HashSet<int> fetched, CompiledExpression? expression)
    {
        if (expression is null)
        {
            return;
        }

        foreach (var symbol in expression.Reads)
        {
            var f = FeatureIndexOf(symbol);
            if (f >= 0)
            {
                MarkFetched(fetched, [f]);
            }
        }
    }

    /// <summary>
    /// What a node fills for every live row: all it reads; with 'where', what the predicate reads, and the context
    /// features the rest is computed from or keyed by, which a request fetches once for all its rows.
    /// </summary>
    private void MarkWholeRowFetched(HashSet<int> fetched, CompiledNode node)
    {
        if (node.Where is null)
        {
            MarkFetched(fetched, node.ReadFeatures);
            return;
        }

        MarkFetched(fetched, node.WhereFeatures);
        var read = new HashSet<int>();
        MarkFetched(read, node.ReadFeatures);
        foreach (var f in read)
        {
            if (_features[f].IsContext)
            {
                fetched.Add(f);
            }
        }
    }

    /// <summary>
    /// Marks what a fallback's reads make available before the taps after its node, whether or not it runs: its context
    /// features, with what they need (<see cref="MarkFetched(HashSet{int}, int)"/>), which the context prefetch stores
    /// for every request whose node falls back to it. Its candidate features, and the candidate keys they are fetched
    /// by, are written into the table only by the fallback's own fill, when it runs; the prefetch for it never backfills.
    /// </summary>
    private void MarkContextFetched(HashSet<int> fetched, ImmutableArray<int> features)
    {
        foreach (var f in features)
        {
            if (_features[f].IsContext)
            {
                MarkFetched(fetched, f);
            }
        }
    }

    /// <summary>
    /// Marks features as fetched with what is available first for them: a derived one's inputs, and the key features of
    /// a physical one's entity along the chains (the feature plan adds key dependencies only after these checks).
    /// </summary>
    private void MarkFetched(HashSet<int> fetched, ImmutableArray<int> features)
    {
        foreach (var f in features)
        {
            MarkFetched(fetched, f);
        }
    }

    private void MarkFetched(HashSet<int> fetched, int feature)
    {
        if (!fetched.Add(feature))
        {
            return;
        }

        var info = _features[feature];
        MarkFetched(fetched, info.Dependencies);
        if (info.IsDerived)
        {
            return;
        }

        foreach (var read in info.Definition.Entity.FeatureReads)
        {
            if (Schema.RegisteredFeature(read.Feature, read.Context) is >= 0 and var key)
            {
                MarkFetched(fetched, key);
            }
        }
    }

    /// <summary>
    /// Builds the feature plan from the catalog features the compiled nodes, taps, funnel groups and output read (and
    /// what those are computed from). Call after everything that reads features is compiled: from here on the schema no
    /// longer registers features (<see cref="PlanSchema.DetachFeatures"/>), and only these sources are bound.
    /// </summary>
    public FeaturePlan BuildFeaturePlan()
    {
        Schema.DetachFeatures();
        var inputs = _requestInputs!;
        return FeaturePlan.Create(
            _features,
            _sources!.Bindings,
            _resolver!,
            name => inputs.TryGetValue(name, out var f) ? f.Id : -1,
            _bindings,
            _environment.Clock,
            CatalogLabel,
            _catalog,
            _awaitedFeatures,
            FeatureService);
    }

    private FeatureServiceSupply? FeatureService(string source, string service, string pointer)
    {
        if (_clients!.TryGetService(service, out var client, out var timeoutMs, out var cache, out var error, out var hint))
        {
            return new FeatureServiceSupply(new BoundService(service, client, Core.Diagnostics.IoRoles.Fetch, timeoutMs, cache), source);
        }

        if (error is not null)
        {
            _diagnostics.Error("SERVICE_UNBOUND", "bindings:" + _sources!.Bindings.Environment, pointer, error, hint);
        }

        return null;
    }

    private RequestSchema RequestInputSchema => _requestSchema ??= RequestSchema.FromPlan(_sources!.Pipeline.PipelineId, _requestInputs!);

    private RequestSchema? _requestSchema;

    /// <summary>
    /// The sub-pipelines a node calls, in any variant, of the pipeline or of a sub-pipeline it calls: the others run in no
    /// request, so what they read or call is not the plan's.
    /// </summary>
    private FrozenDictionary<string, ExecutionPlan> CalledSubPipelines()
    {
        if (_sources?.SubPipelines is not { Count: > 0 } declared)
        {
            return FrozenDictionary<string, ExecutionPlan>.Empty;
        }

        var reached = new Dictionary<string, ExecutionPlan>(StringComparer.Ordinal);
        foreach (var node in _nodes)
        {
            Reach(node);
        }

        return reached.ToFrozenDictionary(StringComparer.Ordinal);

        void Reach(CompiledNode node)
        {
            foreach (var call in node.Calls)
            {
                if (call.SubPipeline && declared.TryGetValue(call.PipelineId, out var plan) && reached.TryAdd(call.PipelineId, plan))
                {
                    foreach (var under in plan.Nodes)
                    {
                        Reach(under);
                    }
                }
            }
        }
    }

    private ImmutableArray<string> CalledPipelines(FrozenDictionary<string, ExecutionPlan> subPipelines, out bool callsSubPipelines)
    {
        callsSubPipelines = false;
        var called = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var node in _nodes)
        {
            foreach (var call in node.Calls)
            {
                if (call.SubPipeline)
                {
                    callsSubPipelines = true; // also in a sub-pipeline's plan, whose calls of the others its pipeline's plan runs
                }
                else
                {
                    called.Add(call.PipelineId);
                }
            }
        }

        foreach (var (_, plan) in subPipelines)
        {
            called.UnionWith(plan.Calls);
        }

        return [.. called];
    }

    /// <summary>Call after every node, the output and the feature plan are compiled.</summary>
    public ExecutionPlan Build(
        string manifestId,
        FeaturePlan features,
        ImmutableArray<TimelineSlot> timeline,
        IReadOnlyDictionary<string, TimelineSlot> fallbacks,
        OutputPlan output,
        ParamTable parameters,
        ImmutableArray<LayerInfo> layers,
        ImmutableArray<ExperimentInfo> experiments,
        ImmutableArray<ArmInfo> arms,
        LogPlan? log = null)
    {
        var schema = Schema;
        var subPipelines = CalledSubPipelines();

        log ??= LogPlan.Empty;

        // What each reader contributes to the context prefetch of a request that may run it
        // (ExecutionPlan.ContextFeaturesOf); taps contribute nothing.
        var read = new List<int>();
        foreach (var node in _nodes)
        {
            node.ContextFeatures = ContextOf(features, node.ReadFeatures);
            node.WholeRowFeatures = WholeRow(features, node);
            if (node.When is { } when)
            {
                read.Clear();
                AddFeatures(read, when);
                node.WhenContextFeatures = ContextOf(features, read);
            }
        }

        read.Clear();
        foreach (var expression in output.Expressions())
        {
            AddFeatures(read, expression);
        }

        output.ContextFeatures = ContextOf(features, read);

        var plan = new ExecutionPlan
        {
            PipelineId = _sources!.Pipeline.PipelineId,
            ManifestId = manifestId,
            Schema = schema,
            TableSchema = schema.CreateTableSchema(),
            Features = features,
            Timeline = timeline,
            Fallbacks = fallbacks,
            Nodes = [.. _nodes],
            Output = output,
            Log = log,
            Params = parameters,
            Layers = layers,
            Experiments = experiments,
            Arms = arms,
            Yields = ArmYields.Create(experiments, arms),
            CompileTime = _clock.Elapsed,
            RequestSchema = RequestInputSchema,
            Calls = CalledPipelines(subPipelines, out var callsSubPipelines),
            CallsSubPipelines = callsSubPipelines,
            SubPipeline = _sources?.SubPipeline,
            SubPipelines = subPipelines,
            ValuesIdentity = _clients?.ValuesIdentity(ReadSources()) ?? string.Empty,
        };
        _ = plan.Telemetry; // metric tags are built with the plan, not on its first request
        _ = plan.ContextFeaturesOf(RequestArms.None);
        return plan;
    }

    private void AddFeatures(List<int> features, CompiledExpression expression)
    {
        foreach (var symbol in expression.Reads)
        {
            if (FeatureIndexOf(symbol) is >= 0 and var f)
            {
                features.Add(f);
            }
        }
    }

    private static ImmutableArray<int> WholeRow(FeaturePlan features, CompiledNode node)
    {
        var whole = new SortedSet<int>(node.WhereFeatures);
        foreach (var f in node.FilledFeatures)
        {
            if (features.Features[f].IsContext)
            {
                whole.Add(f);
            }
        }

        return [.. whole];
    }

    /// <summary>The context features among <paramref name="reads"/> and what those are computed from or keyed by, ascending.</summary>
    private static ImmutableArray<int> ContextOf(FeaturePlan features, IEnumerable<int> reads)
    {
        var context = new List<int>();
        foreach (var f in features.Closure(reads))
        {
            if (features.Features[f].IsContext)
            {
                context.Add(f);
            }
        }

        context.Sort();
        return [.. context];
    }

    /// <summary>Parses a parameter value for a leaf, reporting errors at <paramref name="pointer"/>.</summary>
    public bool TryParamValue(ParamLeaf leaf, JsonNode? node, string artifact, string pointer, out ScalarValue value)
    {
        if (!ConfigValues.TryToScalar(node, leaf.Type, out value, out var error))
        {
            _diagnostics.Error("PARAM_BAD_VALUE", artifact, pointer, $"Parameter '{leaf.Name}' {error}.");
            return false;
        }

        var invalid = leaf.Validate(value);
        if (invalid is not null)
        {
            _diagnostics.Error("PARAM_OUT_OF_RANGE", artifact, pointer, $"Parameter '{leaf.Name}': {invalid}.",
                "experiments cannot widen a baseline parameter's range");
            return false;
        }

        return true;
    }

    private static string BuiltinMeaning(string name) => name switch
    {
        "id" => "the request's \"request_id\"",
        "seed" => "the seed of hash01, a hash of the request's id unless the request gives \"seed\" beside \"inputs\"",
        "time_ms" => "the request's time in Unix milliseconds, now unless the request gives \"time_ms\" beside \"inputs\"",
        _ => "a field of the engine",
    };

    private void DefineFeatures(SchemaSources sources, Dictionary<string, ColumnType> inputTypes, HashSet<string> unusableInputs)
    {
        var schema = Schema;
        var catalog = FeatureCatalog.Build(sources.Catalog, inputTypes, schema.KeyType, _diagnostics, CatalogLabel, unusableInputs);
        foreach (var name in catalog.Unusable)
        {
            // Its entity decides the namespace; one that failed has none, so both are marked.
            schema.MarkUnusable("col." + name);
            schema.MarkUnusable("ctx." + name);
        }

        var check = schema.CopyRequestFields();
        var whole = new CatalogFeatures(catalog, check, check.CreateScope(), _diagnostics, CatalogLabel, new List<FeatureRuntimeInfo>());
        check.AttachFeatures(whole);
        whole.RegisterAll();

        _catalog = catalog;
        var bindings = sources.Bindings;
        _catalogFeatures = new CatalogFeatures(
            catalog, schema, _scope!, _diagnostics, CatalogLabel, _features, (source, entity) => FeaturePlan.NeedsWholeTable(bindings, source, entity), whole.Failed);
        schema.AttachFeatures(_catalogFeatures);
    }

    /// <summary>
    /// Taken from the compile rather than from the names the configuration writes, so an operator's default (a model
    /// its config does not name) counts, and a binding nothing uses does not.
    /// </summary>
    internal SortedSet<string> RequiredCapabilities()
    {
        var required = new SortedSet<string>(_operators, StringComparer.Ordinal);
        if (_clients is null)
        {
            return required;
        }

        _clients.Bindings.AddTypes(required, ReadSources(), _clients.BoundServices, _clients.CachedPipelines);
        return required;
    }

    private HashSet<string> ReadSources()
    {
        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var feature in _features)
        {
            if (!feature.IsDerived && feature.Definition.Source is { } source)
            {
                sources.Add(source);
            }
        }

        return sources;
    }

    /// <summary>
    /// Called once, after the plan's every variant compiled, so a feature read by several nodes, arms or combinations
    /// warns once.
    /// </summary>
    internal void ReportDeprecatedReads(string pipelineId)
    {
        if (_catalogFeatures is null)
        {
            return;
        }

        foreach (var name in _catalogFeatures.DeprecatedReads)
        {
            _catalog!.TryGet(name, out var feature);
            _diagnostics.Warning("FEATURE_DEPRECATED", CatalogLabel, feature.Pointer,
                $"Feature '{name}' is deprecated, and pipeline '{pipelineId}' reads it ('{feature.ExpressionName}', directly or through a derived feature).",
                "read what replaces it (its description may say), or remove \"deprecated\" if the feature stays; 'stratarec explain-plan' lists what each node reads");
        }
    }

    private int FeatureIndexOf(in Symbol symbol)
    {
        if (symbol.Kind == SymbolKind.Column)
        {
            return Schema.Columns[symbol.Id].FeatureIndex;
        }

        return symbol.Kind == SymbolKind.Context ? Schema.ContextFields[symbol.Id].FeatureIndex : -1;
    }

    private void DefineColumns(IReadOnlyDictionary<string, ColumnSpec> columns, string pointerPrefix, string artifact, bool request)
    {
        var schema = Schema;
        var (prefix, what) = request ? ("req.", "Request column") : ("col.", "Column");
        foreach (var name in Sorted(columns.Keys))
        {
            var spec = columns[name];
            var pointer = pointerPrefix + JsonPointer.Escape(name);
            if (!PlanSchema.IsColumnName(name))
            {
                _diagnostics.Error("COLUMN_NAME", artifact, pointer, $"'{name}' cannot name a column: {PlanSchema.ColumnNameRule}.", PlanSchema.ColumnNameHint);
                schema.MarkUnusable(prefix + name);
                continue;
            }

            if (request ? schema.TryGetRequestColumn(name, out _) : schema.TryGetColumn(name, out _))
            {
                _diagnostics.Error("COLUMN_DUPLICATE", artifact, pointer, $"{what} '{name}' is already declared" + (request ? "." : " (or is a feature)."));
                continue;
            }

            if (!ConfigTypes.TryParse(spec.Type, TypeSite.Column, out var type, out _, out var error, out var hint))
            {
                _diagnostics.Error("COLUMN_BAD_TYPE", artifact, pointer + "/type", error, hint);
                schema.MarkUnusable(prefix + name);
                continue;
            }

            var hasDefault = spec.Default is not null;
            var value = ScalarValue.Missing;
            if (hasDefault && !ConfigValues.TryToScalar(spec.Default, type.AsNonNullable(), out value, out var defaultError))
            {
                _diagnostics.Error("COLUMN_BAD_DEFAULT", artifact, pointer + "/default", $"The default of '{name}' {defaultError}.");
                schema.MarkUnusable(prefix + name);
                continue;
            }

            // A value the column cannot hold (NaN or ±∞ in float storage, beyond int32 in int32 storage, either in one
            // element of a list) is replaced on write; a non-nullable column must say with what.
            if (!type.Nullable && (type.IsFloatStorage || type.IsInt32Storage) && !hasDefault)
            {
                var (replaced, example) = (type.IsFloatStorage, type.IsList) switch
                {
                    (true, false) => ("NaN/±∞ writes", "0.0"),
                    (true, true) => ("a list with a NaN/±∞ element", "[]"),
                    (false, false) => ("writes outside the int32 range", "0"),
                    (false, true) => ("a list with an element outside the int32 range", "[]"),
                };
                _diagnostics.Error("COLUMN_NEEDS_DEFAULT", artifact, pointer,
                    $"Non-nullable {what.ToLowerInvariant()} '{name}' of type {type} needs a 'default': it replaces {replaced}.",
                    $"add \"default\": {example}, or declare the type nullable");
                schema.MarkUnusable(prefix + name);
                continue;
            }

            if (request)
            {
                schema.DeclareRequestColumn(name, type, spec.Flow, hasDefault, value, pointer);
            }
            else
            {
                schema.DeclareOutputColumn(name, type, spec.Flow, hasDefault, value, pointer);
            }
        }
    }

    // An entry of a map is named `map.key`, and a key may hold dots: a parameter named so would share an entry's name.
    private static string? MapWithAnEntryNamed(string name, Dictionary<string, (ParamSpec Spec, string Artifact)> specs)
    {
        for (var dot = name.IndexOf('.'); dot >= 0; dot = name.IndexOf('.', dot + 1))
        {
            if (specs.TryGetValue(name[..dot], out var outer) && ConfigTypes.TryParse(outer.Spec.Type, TypeSite.Parameter, out _, out var isMap, out _, out _) && isMap)
            {
                return name[..dot];
            }
        }

        return null;
    }

    private void DefineParams(PipelineArtifact pipeline, SchemaSources sources)
    {
        var schema = Schema;
        var specs = new Dictionary<string, (ParamSpec Spec, string Artifact)>(StringComparer.Ordinal);
        foreach (var (name, spec) in pipeline.ParamSchema)
        {
            specs[name] = (spec, PipelineLabel);
        }

        foreach (var (name, spec) in sources.ExtraParamSchema)
        {
            if (!specs.ContainsKey(name))
            {
                specs[name] = (spec, "arms");
            }
        }

        foreach (var name in Sorted(specs.Keys))
        {
            var (spec, artifact) = specs[name];
            var pointer = "/param_schema/" + JsonPointer.Escape(name);
            if (!ConfigTypes.TryParse(spec.Type, TypeSite.Parameter, out var leafType, out var isMap, out var error, out var hint))
            {
                _diagnostics.Error("PARAM_BAD_TYPE", artifact, pointer + "/type", error, hint);
                schema.MarkUnusable("param." + name);
                continue;
            }

            if (MapWithAnEntryNamed(name, specs) is { } outer)
            {
                _diagnostics.Error("PARAM_NAME_CONFLICT", artifact, pointer,
                    $"Parameter '{name}' is named as an entry of map parameter '{outer}': 'param.{name}' would read either.",
                    $"rename it, for example '{outer}_{name[(outer.Length + 1)..]}'");
                schema.MarkUnusable("param." + name);
                continue;
            }

            List<ScalarValue>? enumValues = null;
            if (spec.Enum is not null)
            {
                enumValues = new List<ScalarValue>();
                for (var i = 0; i < spec.Enum.Count; i++)
                {
                    if (ConfigValues.TryToScalar(spec.Enum[i], leafType, out var ev, out var enumError))
                    {
                        enumValues.Add(ev);
                    }
                    else
                    {
                        _diagnostics.Error("PARAM_BAD_ENUM", artifact, pointer + "/enum/" + i, $"Each value of the enum {enumError}.",
                            "list values of the parameter's type");
                    }
                }
            }

            var value = pipeline.Params[name];
            if (isMap)
            {
                var keys = new SortedSet<string>(StringComparer.Ordinal);
                if (value is JsonObject map)
                {
                    foreach (var (key, _) in map)
                    {
                        keys.Add(key);
                    }
                }
                else if (value is not null)
                {
                    _diagnostics.Error("PARAM_BAD_VALUE", PipelineLabel, "/params/" + JsonPointer.Escape(name), $"Map parameter '{name}' needs an object value.");
                    continue;
                }

                foreach (var extra in sources.ExtraParamLeaves)
                {
                    if (extra.StartsWith(name + ".", StringComparison.Ordinal))
                    {
                        keys.Add(extra[(name.Length + 1)..]);
                    }
                }

                foreach (var key in keys)
                {
                    var leafName = name + "." + key;
                    var leaf = schema.AddParamLeaf(leafName, leafType, spec.Min, spec.Max, enumValues, ScalarValue.Missing, pointer, name);
                    var leafValue = value is JsonObject m ? m[key] : null;
                    if (leafValue is not null && TryParamValue(leaf, leafValue, PipelineLabel, "/params/" + JsonPointer.Escape(name) + "/" + JsonPointer.Escape(key), out var parsed))
                    {
                        leaf.Baseline = parsed;
                    }
                }
            }
            else
            {
                var leaf = schema.AddParamLeaf(name, leafType, spec.Min, spec.Max, enumValues, ScalarValue.Missing, pointer);
                if (value is null)
                {
                    if (artifact == PipelineLabel)
                    {
                        _diagnostics.Error("PARAM_NO_VALUE", PipelineLabel, "/params/" + JsonPointer.Escape(name), $"Parameter '{name}' is declared but has no baseline value.");
                    }
                }
                else if (TryParamValue(leaf, value, PipelineLabel, "/params/" + JsonPointer.Escape(name), out var parsed))
                {
                    leaf.Baseline = parsed;
                }
            }
        }

        foreach (var (name, _) in pipeline.Params)
        {
            if (!specs.ContainsKey(name))
            {
                _diagnostics.Error("PARAM_UNDECLARED", PipelineLabel, "/params/" + JsonPointer.Escape(name), $"Parameter '{name}' has a value but no param_schema entry.",
                    NameSuggestions.DidYouMean(name, specs.Keys) ?? $"declare it under /param_schema/{name}");
            }
        }
    }

    private static (CompiledNode Node, CompiledNode? Fallback) WithFallback(CompiledNode node, IReadOnlyDictionary<string, CompiledNode> fallbacks) =>
        (node, node.OnFailure == FailurePolicy.Fallback && fallbacks.TryGetValue(node.FallbackNodeId!, out var fallback) ? fallback : null);

    /// <param name="together">The two are a node and its branch, or two branches of one node: each runs on a view of
    /// its own, so what they do to the rows does not make them depend on each other, nor two row sources writing one
    /// column (each writes the rows it brings).</param>
    private static bool Dependent((CompiledNode Node, CompiledNode? Fallback) a, (CompiledNode Node, CompiledNode? Fallback) b, bool together)
    {
        return Either(a.Node, b.Node)
            || (a.Fallback is { } fa && (Either(fa, b.Node) || (b.Fallback is { } fb1 && Either(fa, fb1))))
            || (b.Fallback is { } fb && Either(a.Node, fb));

        bool Either(CompiledNode x, CompiledNode y) => DependsOn(x, y, together) || DependsOn(y, x, together);
    }

    private static bool DependsOn(CompiledNode reader, CompiledNode writer, bool together)
    {
        if (!together && (reader.HasRowEffects || writer.HasRowEffects))
        {
            return true;
        }

        foreach (var output in writer.Outputs)
        {
            // Together, each reads the versions from before all of them: one pinned to an earlier node is not the writer's.
            var reads = together
                ? reader.CurrentReads.IndexOf(output.LogicalId) >= 0 || reader.VersionReads.IndexOf(new VersionRead(writer.NodeId, output.LogicalId)) >= 0
                : reader.ReadColumns.IndexOf(output.LogicalId) >= 0;
            if (reads || (Writes(reader, output.LogicalId) && !(together && IsRowSource(reader) && IsRowSource(writer))))
            {
                return true;
            }
        }

        foreach (var output in writer.RequestOutputs)
        {
            if (reader.RequestReads.IndexOf(output.ContextId) >= 0 || WritesRequest(reader, output.ContextId))
            {
                return true;
            }
        }

        return false;
    }

    private static bool WritesRequest(CompiledNode node, int contextId)
    {
        foreach (var o in node.RequestOutputs)
        {
            if (o.ContextId == contextId)
            {
                return true;
            }
        }

        return false;
    }

    private static bool Writes(CompiledNode node, int logical)
    {
        foreach (var o in node.Outputs)
        {
            if (o.LogicalId == logical)
            {
                return true;
            }
        }

        return false;
    }

    private static bool SameOutputs(CompiledNode a, CompiledNode b)
    {
        if (a.Outputs.Length != b.Outputs.Length || a.RequestOutputs.Length != b.RequestOutputs.Length)
        {
            return false;
        }

        foreach (var o in a.Outputs)
        {
            if (!Writes(b, o.LogicalId))
            {
                return false;
            }
        }

        foreach (var o in a.RequestOutputs)
        {
            if (!WritesRequest(b, o.ContextId))
            {
                return false;
            }
        }

        return true;
    }

    internal static List<string> Sorted(IEnumerable<string> keys)
    {
        var list = new List<string>(keys);
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    private static HashSet<int> Union(IReadOnlyCollection<int> first, IReadOnlyCollection<int> second)
    {
        var union = new HashSet<int>(first);
        union.UnionWith(second);
        return union;
    }

    private static ImmutableArray<int> ToSortedArray(IReadOnlyCollection<int> values)
    {
        var array = new int[values.Count];
        var i = 0;
        foreach (var v in values)
        {
            array[i++] = v;
        }

        Array.Sort(array);
        return ImmutableCollectionsMarshal.AsImmutableArray(array);
    }

    private static ImmutableArray<VersionRead> ToSortedArray(IReadOnlyCollection<VersionRead> values)
    {
        if (values.Count == 0)
        {
            return [];
        }

        var array = new VersionRead[values.Count];
        var i = 0;
        foreach (var v in values)
        {
            array[i++] = v;
        }

        Array.Sort(array, static (a, b) => string.CompareOrdinal(a.Node, b.Node) is var c && c != 0 ? c : a.Logical.CompareTo(b.Logical));
        return ImmutableCollectionsMarshal.AsImmutableArray(array);
    }

    private static ImmutableArray<NameRef> ToSortedArray(IReadOnlyCollection<NameRef> values)
    {
        if (values.Count == 0)
        {
            return [];
        }

        var array = new NameRef[values.Count];
        var i = 0;
        foreach (var v in values)
        {
            array[i++] = v;
        }

        Array.Sort(array, static (a, b) => a.Kind != b.Kind ? a.Kind.CompareTo(b.Kind) : a.Id.CompareTo(b.Id));
        return ImmutableCollectionsMarshal.AsImmutableArray(array);
    }

    private static ImmutableArray<T> ToArray<T>(IReadOnlyList<T> values)
    {
        var array = new T[values.Count];
        for (var i = 0; i < array.Length; i++)
        {
            array[i] = values[i];
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(array);
    }
}

/// <summary>One data-flow rule applied to one subject, and the nodes and taps whose variants decide it (<see cref="PlanBuilder.DataFlowScopes"/>).</summary>
/// <param name="Subject">What the rule is about, for a message, e.g. <c>the producers of column 'x'</c>.</param>
/// <param name="Pointer">Where the subject is declared: a column, a node or a tap.</param>
/// <param name="Nodes">Node ids (timeline nodes and fallbacks) whose variants decide the rule.</param>
/// <param name="Taps">Tap ids whose variants decide it.</param>
public sealed record DataFlowScope(string Subject, string Pointer, IReadOnlyCollection<string> Nodes, IReadOnlyCollection<string> Taps)
{
    /// <summary>
    /// Whether a combination can still break the rule, given the variants chosen so far: false only when no combination
    /// with those variants does, whatever the nodes and taps not yet chosen take. Null when the scope has no such
    /// test: every combination of its variants may break the rule.
    /// </summary>
    internal Func<IVariantChoice, bool>? MayBreak { get; init; }
}

/// <summary>The variants a search over arm combinations has chosen so far (<see cref="DataFlowScope.MayBreak"/>).</summary>
internal interface IVariantChoice
{
    /// <returns>False while the arms chosen so far do not decide the node's variant. True with the variant, null when
    /// the node is absent.</returns>
    bool TryNode(string nodeId, out CompiledNode? variant);

    /// <returns>False while the arms chosen so far do not decide the tap's variant. True with the variant, null when
    /// the tap is absent.</returns>
    bool TryTap(string tapId, out CompiledTap? variant);
}
