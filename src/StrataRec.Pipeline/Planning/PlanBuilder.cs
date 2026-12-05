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
}

/// <summary>
/// Compiles configuration into the pieces of an <see cref="ExecutionPlan"/>: the schema, node variants, the output and
/// the feature plan. The unified (multi-experiment) compiler drives it; with no experiments it compiles a plain
/// pipeline.
/// </summary>
public sealed class PlanBuilder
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
    public CompiledNode? CompileNode(string nodeId, JsonObject definition, string artifact)
    {
        var node = CompileNodeCore(nodeId, definition, artifact);
        if (node is null)
        {
            _failedNodes.Add(nodeId);
        }

        return node;
    }

    private CompiledNode? CompileNodeCore(string nodeId, JsonObject definition, string artifact)
    {
        var schema = Schema;
        var pointer = "/nodes/" + JsonPointer.Escape(nodeId);
        if (!ArtifactSerializer.TryBind<NodeSpec>(definition, $"node '{nodeId}'", out var spec, out var invalid))
        {
            _diagnostics.Error("NODE_INVALID", artifact, pointer + invalid.Pointer, invalid.Message,
                invalid.Hint ?? "a node needs \"op\" and \"order\" (or \"role\": \"fallback\"); run 'stratarec schema pipeline' for the full schema");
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
        if (spec.Role is not (null or "fallback"))
        {
            _diagnostics.Error("NODE_BAD_ROLE", artifact, pointer + "/role", $"Unknown role '{spec.Role}'.", "the only role is 'fallback'");
            ok = false;
        }

        if (isFallback && spec.Order is not null)
        {
            _diagnostics.Error("NODE_FALLBACK_ORDER", artifact, pointer + "/order", "Fallback nodes are not on the timeline and must not have an order.");
            ok = false;
        }
        else if (!isFallback && spec.Order is null)
        {
            _diagnostics.Error("NODE_MISSING_ORDER", artifact, pointer, "Node needs an integer 'order'.", "orders are spaced by 100; insert between neighbours (e.g. 450)");
            ok = false;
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
            Order = spec.Order,
            IsFallbackRole = isFallback,
            When = when,
            TimeoutMs = spec.TimeoutMs,
            MinRemainingMs = spec.MinRemainingMs,
            OnFailure = policy,
            FallbackNodeId = fallbackId,
            FallbackReserveMs = spec.FallbackReserveMs,
            FetchBarrier = (effects & (Effects.RowSource | Effects.RowFilter)) != 0 && (spec.FetchBarrier ?? true),
            Compact = compact,
            ReadColumns = ToSortedArray(context.ReadColumns),
            CurrentReads = ToSortedArray(context.CurrentReads),
            ReadFeatures = ToSortedArray(Union(context.ReadFeatures, context.AwaitedFeatures)),
            FilledFeatures = ToSortedArray(context.ReadFeatures),
            RequiredOutputs = ToSortedArray(context.RequiredOutputs),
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
            Schema = Logging.LogSchema.Create(tapId, [.. columnFields], [.. contextFields]),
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
                    Seed = Logging.CoordinatedSampling.GroupSeed(_sources!.Pipeline.PipelineId, name),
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
        var versions = new Dictionary<int, string>(); // columns a node other than a row source wrote a version of → that node
        var rowSources = new List<CompiledNode>();
        var fetched = new HashSet<int>();
        var ordered = new List<CompiledNode>(timeline);
        ordered.Sort(static (a, b) => a.Order != b.Order ? a.Order!.Value.CompareTo(b.Order!.Value) : string.CompareOrdinal(a.NodeId, b.NodeId));
        var later = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in ordered)
        {
            later.Add(node.NodeId);
        }

        var readAfter = ReadsAfterRowSources(ordered, fallbacks, output, taps);
        for (var i = 0; i < ordered.Count; i++)
        {
            var node = ordered[i];

            var branches = Branches(node, fallbacks);
            for (var j = i + 1; j < ordered.Count && ordered[j].Order == node.Order; j++)
            {
                if (Dependent(branches, Branches(ordered[j], fallbacks)))
                {
                    _diagnostics.Error("ORDER_DEPENDENCY", artifact, ordered[j].Pointer + "/order",
                        $"Nodes '{node.NodeId}' and '{ordered[j].NodeId}' share order {node.Order} but depend on each other.",
                        "give them different orders");
                }
            }

            foreach (var logical in node.RequiredOutputs)
            {
                if (!guaranteed.Contains(logical))
                {
                    var column = schema.Columns[logical];
                    var (why, hint) = MissingProducer(column.Name, logical, n => Writes(n, logical),
                        $"ExpressionScorer@1 with \"output_col\": \"{column.Name}\"", "column", node, possible, ordered, i);
                    _diagnostics.Error("COLUMN_NO_PRODUCER", artifact, node.Pointer,
                        $"Node '{node.NodeId}' reads non-nullable column '{schema.Columns[logical].Name}', but {why}.", hint);
                }
            }

            var fallback = branches.Fallback;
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

            var unskippable = Unskippable(node, fallback);

            // A failed node is rolled back, so it is not the fallback's predecessor: both are checked against the state
            // before this position, and the state after it is what either may leave.
            var appender = IsRowSource(node) ? node : fallback is not null && IsRowSource(fallback) ? fallback : null;
            var rewriter = !IsRowSource(node) ? node : fallback is not null && !IsRowSource(fallback) ? fallback : null;
            if (appender is not null)
            {
                ValidateRowSource(appender, possible, versions, rowSources, readAfter[i], artifact);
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

            if (appender is not null)
            {
                rowSources.Add(appender);
            }

            if (rewriter is not null)
            {
                foreach (var o in rewriter.Outputs)
                {
                    versions[o.LogicalId] = rewriter.NodeId;
                }
            }

            foreach (var output2 in node.Outputs)
            {
                possible[output2.LogicalId] = node.NodeId;
                if (unskippable)
                {
                    guaranteed.Add(output2.LogicalId);
                }
            }

            if (fallback is not null)
            {
                MarkContextFetched(fetched, fallback.ReadFeatures);
            }

            // A fill writes the rows live when it runs, and a tap never fills. A tap of entered or dropped rows logs
            // rows that were live when the node filled, and none that this position appends.
            HashSet<int>? entered = null;
            if (AttachedTo(taps, node.NodeId, enteredOrDropped: true))
            {
                entered = [.. fetched];
                MarkFetched(entered, node.ReadFeatures);
            }

            HashSet<int>? here = fetched;
            if (appender is not null)
            {
                ForgetCandidateFeatures(fetched);
                MarkContextFetched(fetched, node.ReadFeatures);
                here = null;
            }
            else if (MaySkip(node))
            {
                MarkContextFetched(fetched, node.ReadFeatures);
                here = AttachedTo(taps, node.NodeId, enteredOrDropped: false) ? [.. fetched] : null;
            }

            if (here is not null)
            {
                MarkFetched(here, node.ReadFeatures);
            }

            later.Remove(node.NodeId);
            if (taps is not null)
            {
                foreach (var tap in taps)
                {
                    if (tap.AttachAfter == node.NodeId)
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
                        _diagnostics.Error("COLUMN_NO_PRODUCER", artifact, "/output/columns/" + JsonPointer.Escape(name),
                            $"Output reads non-nullable column '{schema.Columns[symbol.Id].Name}', which is not guaranteed to be produced.");
                    }
                }
            }
        }

        foreach (var node in ordered)
        {
            foreach (var read in node.VersionReads)
            {
                ValidateVersionRead(read, "Node", node.NodeId, node.Pointer, "/config", ordered, fallbacks, artifact);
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

        ValidateRequestColumns(ordered, fallbacks, output, taps, artifact);
    }

    private static (string Why, string Hint) MissingProducer(
        string name, int id, Func<CompiledNode, bool> writes, string example, string what, CompiledNode reader, Dictionary<int, string> possible,
        List<CompiledNode> ordered, int readerIndex)
    {
        var nullable = $"declare the {what} nullable and handle missing values with '??'";
        if (possible.TryGetValue(id, out var producer))
        {
            return ($"its producer '{producer}' may be skipped (when, min_remaining_ms or on_failure: skip)",
                $"make '{producer}' unskippable or give it a fallback, or {nullable}");
        }

        for (var j = readerIndex + 1; j < ordered.Count; j++)
        {
            if (writes(ordered[j]))
            {
                var later = ordered[j];
                return ($"its producer '{later.NodeId}' runs later (order {later.Order}, after {reader.Order})",
                    $"give '{reader.NodeId}' an order above {later.Order}, or '{later.NodeId}' one below {reader.Order}");
            }
        }

        return ("no node writes it", $"add a node before '{reader.NodeId}' that writes '{name}' (e.g. {example}), or {nullable}");
    }

    private void ValidateRequestColumns(
        List<CompiledNode> ordered, IReadOnlyDictionary<string, CompiledNode> fallbacks, OutputPlan? output, IReadOnlyList<CompiledTap>? taps, string artifact)
    {
        var schema = Schema;
        if (schema.RequestColumns.Count == 0)
        {
            return;
        }

        var guaranteed = new HashSet<int>();
        var possible = new Dictionary<int, string>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var node = ordered[i];
            var (_, fallback) = Branches(node, fallbacks);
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

            var unskippable = Unskippable(node, fallback);
            foreach (var o in node.RequestOutputs)
            {
                possible[o.ContextId] = node.NodeId;
                if (unskippable)
                {
                    guaranteed.Add(o.ContextId);
                }
            }

            foreach (var tap in taps ?? Array.Empty<CompiledTap>())
            {
                if (tap.AttachAfter == node.NodeId)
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
                    _diagnostics.Error("COLUMN_NO_PRODUCER", artifact, section + JsonPointer.Escape(name),
                        $"{what} '{name}' reads non-nullable request column '{field.Name}', which is not guaranteed to be written"
                        + (possible.TryGetValue(field.Id, out var producer) ? $": its producer '{producer}' may be skipped." : ": no node writes it."),
                        possible.ContainsKey(field.Id)
                            ? $"make '{producer}' unskippable or give it a fallback, or declare the request column nullable and read it with '??'"
                            : $"add a node that writes '{field.Name}' (e.g. RequestAggregate@1), or declare the request column nullable");
                }
            }
        }

        void RequireWritten(CompiledNode reader, string subject, int position)
        {
            foreach (var id in reader.RequestReads)
            {
                var field = schema.ContextFields[id];
                if (!field.Type.Nullable && !guaranteed.Contains(id))
                {
                    var (why, hint) = MissingProducer(field.Name, id, n => WritesRequest(n, id), $"RequestAggregate@1 with \"values\": {{ \"{field.Name}\": ... }}",
                        "request column", ordered[position], possible, ordered, position);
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
                    if (Branches(node, fallbacks).Fallback is { } fallback)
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

    /// <summary>
    /// The scope of every rule <see cref="ValidateDataFlow"/> checks, given every variant each node and tap may take
    ///: one rule applied to one subject, and the nodes and taps whose variants decide it. Nothing
    /// else does, so checking every combination of the variants of a scope's nodes and taps checks that rule as
    /// completely as checking every combination at all; a caller that cannot afford the whole space checks scope by scope.
    /// </summary>
    /// <remarks>
    /// <para>Nullability exempts a column only from the producer a reader needs; every other rule applies to it. A
    /// position runs its node or that node's fallback, so a scope holds both: the fallbacks of its nodes, and the nodes
    /// that fall back to a fallback in it.</para>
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
                MarkFetched(fetched, node.ReadFeatures);
                fetchedBy[node] = fetched;
                foreach (var feature in fetched)
                {
                    Add(featureReaders, feature, id);
                }

                if (IsRowSource(node))
                {
                    rowSources.Add(id);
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
        static bool Guarantees(IVariantChoice choice, CompiledNode variant, Func<CompiledNode, bool> writes, long before)
        {
            if (variant.Order is not { } order || order >= before || !writes(variant) || MaySkip(variant))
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
            if (variant.Order is not { } order || order <= after || order >= before || !writes(variant) || MaySkip(variant) || IsRowSource(variant))
            {
                return false;
            }

            return variant.OnFailure == FailurePolicy.FailRequest
                || (variant.OnFailure == FailurePolicy.Fallback && variant.FallbackNodeId is { } id && choice.TryNode(id, out var fallback)
                    && fallback is { IsFallbackRole: true, OnFailure: FailurePolicy.FailRequest } && !IsRowSource(fallback));
        }

        // The position of the chosen variant may append rows: its node, or a fallback not known to append none.
        static bool MayAppend(IVariantChoice choice, CompiledNode variant) =>
            IsRowSource(variant) || (variant.OnFailure == FailurePolicy.Fallback
                && !(variant.FallbackNodeId is { } id && choice.TryNode(id, out var fallback) && (fallback is null || !IsRowSource(fallback))));

        // Whether a position at an order from `from` to `until` may append rows, for the variants chosen so far: a row
        // source of the timeline at its own order, one that is a fallback where a node falling back to it runs.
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
                else if (chosen is not null && IsRowSource(chosen))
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
        // value there unless it writes the column, or a node between the two writes every live row again. And a row
        // source and a later one that writes the column when nothing has: the rows of the first have no value.
        void RowSourceScopes(int logical, LogicalColumn column, SortedSet<string> produced, string rowSource)
        {
            bool Writer(CompiledNode node) => Writes(node, logical);
            if (!Any(rowSource, v => IsRowSource(v) && !Writer(v)))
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
            void Relying(string what, long from, long until, SortedSet<string> more, string? tap = null, string? laterWriter = null)
            {
                if ((early.Count == 0 && laterWriter is null) || until < appends.Earliest)
                {
                    return;
                }

                Scope($"column '{column.Name}', row source '{rowSource}' and {what}", column.Pointer, With(With(produced, new[] { rowSource }), more), tap,
                    mayBreak: choice =>
                    {
                        if (!NodeMay(choice, rowSource, v => IsRowSource(v) && !Writer(v)))
                        {
                            return false;
                        }

                        var after = SomeMay(choice, early, v => v.Order is { } order && order <= appends.Latest && Writer(v))
                            && NoneRulesOut(choice, produced, (c, v) => Rewrites(c, v, Writer, appends.Latest, from)
                                || (tap is not null && CapturedAfter(c, tap, v, out _) && Rewrites(c, v, Writer, appends.Latest, long.MaxValue)));
                        return after || (laterWriter is not null
                            && NodeMay(choice, laterWriter, v => IsRowSource(v) && Writer(v))
                            && NoneRulesOut(choice, produced, (_, v) => v.NodeId != laterWriter && v.Order is { } order && order < from && Writer(v)));
                    });
            }

            foreach (var reader in readers.GetValueOrDefault(logical) ?? none)
            {
                var reads = RunsAt(reader, v => v.RequiredOutputs.IndexOf(logical) >= 0);
                Relying($"its reader '{reader}'", reads.Earliest, Until(reads), new SortedSet<string>(StringComparer.Ordinal) { reader });
            }

            foreach (var tapId in tapReaders.GetValueOrDefault(logical) ?? none)
            {
                var captured = CapturedAt(tapId, t => t.ReadOutputs.IndexOf(logical) >= 0);
                Relying($"tap '{tapId}'", captured.Earliest, captured.Latest, tapAttach[tapId], tapId);
            }

            if (outputRelies.Contains(logical))
            {
                Relying("the output", long.MaxValue, long.MaxValue, none);
            }

            foreach (var later in produced)
            {
                if (later != rowSource && rowSources.Contains(later) && Any(later, v => IsRowSource(v) && Writer(v)))
                {
                    var writes = AppendsAt(later);
                    Relying($"row source '{later}' writing it", writes.Earliest, Until(writes), none, laterWriter: later);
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
                    mayBreak: choice => NoneRulesOut(choice, produced, (c, v) => Guarantees(c, v, Writer, long.MaxValue)));
            }

            foreach (var reader in requestReaders.GetValueOrDefault(contextId) ?? none)
            {
                var reads = RunsAt(reader, v => v.RequestReads.IndexOf(contextId) >= 0).Earliest;
                Scope($"request column '{field.Name}' read by '{reader}'", field.Pointer!, With(produced, new[] { reader }),
                    mayBreak: choice => NodeMay(choice, reader, v => v.RequestReads.IndexOf(contextId) >= 0)
                        && NoneRulesOut(choice, produced, (c, v) => Guarantees(c, v, Writer, reads)));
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
                        Scope($"node '{id}' reading the version of '{read.Node}'", node.Pointer + "/config",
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
                var (capturedFrom, until) = CapturedAt(tapId, t => t.ReadFeatures.IndexOf(feature) >= 0);
                var name = _features[feature].Definition.Name;
                var readBy = featureReaders.GetValueOrDefault(feature);
                var deciding = With(attach, readBy ?? none);

                // Fetched where the tap is captured when a node that cannot be skipped read it before, and no position
                // from that node to the tap may append rows: those would not have it. The node the tap is captured after
                // filled the rows that entered it, which are the live ones unless its position appends. A tap at the
                // output also finds what the output's columns read.
                Func<IVariantChoice, bool>? mayBreak = _features[feature].IsContext ? null : choice =>
                    TapMay(choice, tapId, t => t.ReadFeatures.IndexOf(feature) >= 0 && !(t.AttachOutput && outputFetched.Contains(feature)))
                    && NoneRulesOut(choice, readBy, (c, v) =>
                    {
                        if (v.Order is not { } order || !fetchedBy[v].Contains(feature))
                        {
                            return false;
                        }

                        if (CapturedAfter(c, tapId, v, out var tap))
                        {
                            return tap.Scope != TapScope.Survived || !MayAppend(c, v);
                        }

                        return order < capturedFrom && !MaySkip(v) && !MayAppendBetween(c, order, until);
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
        List<CompiledNode> ordered, IReadOnlyDictionary<string, CompiledNode> fallbacks, OutputPlan? output, IReadOnlyList<CompiledTap>? taps)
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
        for (var i = ordered.Count - 1; i >= 0; i--)
        {
            var (node, fallback) = Branches(ordered[i], fallbacks);
            TapReads(node.NodeId);
            var appends = IsRowSource(node) || (fallback is not null && IsRowSource(fallback));
            if (appends)
            {
                result[i] = new Dictionary<int, string>(read);
            }
            else if (Unskippable(node, fallback))
            {
                // Every live row has its value after this node, whatever a row source before it appended.
                foreach (var o in node.Outputs)
                {
                    read.Remove(o.LogicalId);
                }
            }

            foreach (var branch in new[] { node, fallback })
            {
                if (branch is null)
                {
                    continue;
                }

                foreach (var logical in branch.RequiredOutputs)
                {
                    read[logical] = $"'{branch.NodeId}'";
                }

                if (IsRowSource(branch))
                {
                    foreach (var o in branch.Outputs)
                    {
                        if (!schema.Columns[o.LogicalId].Type.Nullable)
                        {
                            read[o.LogicalId] = $"row source '{branch.NodeId}' (it writes the column and checks every live row at commit)";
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

    private void ValidateRowSource(
        CompiledNode node, Dictionary<int, string> possible, Dictionary<int, string> versions, List<CompiledNode> earlier,
        Dictionary<int, string> readAfter, string artifact)
    {
        var schema = Schema;
        foreach (var logical in possible.Keys)
        {
            var column = schema.Columns[logical];
            if (!column.Type.Nullable && !Writes(node, logical) && readAfter.TryGetValue(logical, out var reader))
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
            if (!column.Type.Nullable && !possible.ContainsKey(output.LogicalId))
            {
                foreach (var before in earlier)
                {
                    if (!Writes(before, output.LogicalId))
                    {
                        _diagnostics.Error("ROW_SOURCE_BEFORE_COLUMN", artifact, before.Pointer,
                            $"Row source '{before.NodeId}' appends rows but does not write non-nullable column '{column.Name}', which the " +
                            $"later row source '{node.NodeId}' writes for its own rows; the rows of '{before.NodeId}' would have no value in it.",
                            $"write '{column.Name}' in '{before.NodeId}' too, or declare it nullable " +
                            $"(\"{column.Name}\": {{ \"type\": \"{column.Type.AsNullable()}\" }}) and handle missing values with '??'");
                    }
                }
            }
        }
    }

    private static bool IsRowSource(CompiledNode node) => (node.Effects & Effects.RowSource) != 0;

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
        foreach (var node in ordered)
        {
            var before = !later.Contains(node.NodeId);
            var appends = IsRowSource(node) || (node.OnFailure == FailurePolicy.Fallback && node.FallbackNodeId is { } id
                && fallbacks.TryGetValue(id, out var fallback) && IsRowSource(fallback));
            if (Reads(node.ReadFeatures))
            {
                // A tap attached to a node is captured only once it ran: one that may be skipped counts there too, and
                // one whose position appends rows only for entered or dropped rows.
                if (!before)
                {
                    if (!appends || scope != TapScope.Survived)
                    {
                        return $"attach the tap after '{node.NodeId}', the first node after this point that reads '{name}'";
                    }

                    laterAppender = node.NodeId;
                }
                else
                {
                    (reader, readerMaySkip, appender) = (node.NodeId, MaySkip(node), null);
                }
            }

            if (before && reader is not null && appender is null && appends)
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

        bool Reads(ImmutableArray<int> features)
        {
            reads.Clear();
            MarkFetched(reads, features);
            return reads.Contains(feature);
        }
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

    private ImmutableArray<string> CalledPipelines()
    {
        var called = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var node in _nodes)
        {
            foreach (var call in node.Calls)
            {
                called.Add(call.PipelineId);
            }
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

        log ??= LogPlan.Empty;

        // What each reader contributes to the context prefetch of a request that may run it
        // (ExecutionPlan.ContextFeaturesOf); taps contribute nothing.
        var read = new List<int>();
        foreach (var node in _nodes)
        {
            node.ContextFeatures = ContextOf(features, node.ReadFeatures);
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
            Warnings = _diagnostics.Items,
            CompileTime = _clock.Elapsed,
            RequestSchema = RequestInputSchema,
            Calls = CalledPipelines(),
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

    private static (CompiledNode Node, CompiledNode? Fallback) Branches(CompiledNode node, IReadOnlyDictionary<string, CompiledNode> fallbacks) =>
        (node, node.OnFailure == FailurePolicy.Fallback && fallbacks.TryGetValue(node.FallbackNodeId!, out var fallback) ? fallback : null);

    private static bool Dependent((CompiledNode Node, CompiledNode? Fallback) a, (CompiledNode Node, CompiledNode? Fallback) b)
    {
        return Either(a.Node, b.Node)
            || (a.Fallback is { } fa && (Either(fa, b.Node) || (b.Fallback is { } fb1 && Either(fa, fb1))))
            || (b.Fallback is { } fb && Either(a.Node, fb));

        static bool Either(CompiledNode x, CompiledNode y) => DependsOn(x, y) || DependsOn(y, x);
    }

    private static bool DependsOn(CompiledNode reader, CompiledNode writer)
    {
        if (reader.HasRowEffects || writer.HasRowEffects)
        {
            return true;
        }

        foreach (var output in writer.Outputs)
        {
            if (reader.ReadColumns.IndexOf(output.LogicalId) >= 0 || Writes(reader, output.LogicalId))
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
