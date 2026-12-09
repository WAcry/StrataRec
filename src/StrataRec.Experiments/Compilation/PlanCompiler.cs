using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StrataRec.Artifacts.Json;
using StrataRec.Artifacts.Model;
using StrataRec.Core.Diagnostics;
using StrataRec.Core.Values;
using StrataRec.Expressions;
using StrataRec.Pipeline.Planning;

namespace StrataRec.Experiments.Compilation;

/// <summary>
/// Compiles a pipeline and its experiments into one unified <see cref="ExecutionPlan"/>: parameter
/// snapshots for parameter-only arms, precompiled node variants for every arm combination of the layers that touch a
/// node, timeline positions for added, deleted and moved nodes, and trigger sites.
/// </summary>
/// <remarks>
/// With no experiments this is the plain pipeline compiler. <see cref="CompileMerged"/> compiles baseline ⊕ a set of
/// arms as a plain pipeline.
/// </remarks>
public static class PlanCompiler
{
    /// <summary>Where diagnostics of a configuration override itself point: the request (<see cref="CompileMerged"/>).</summary>
    public const string OverrideArtifact = "request";

    /// <summary>The override's place in a request file (<c>stratarec run</c>); the paths below it are those of the patch.</summary>
    public const string OverridePointer = "/config_override";

    /// <summary>
    /// How deep a configuration override may nest objects and arrays, the override itself being the first level; deeper
    /// is <c>CONFIG_OVERRIDE_INVALID</c> at the first level too deep.
    /// </summary>
    public const int OverrideMaxDepth = Jsonc.MaxDepth - 2;

    /// <param name="bindings">Where the plan's local feature tables, clients and connectors come from. Null gives ones
    /// that are never loaded, for compiling without serving (validate, build, explain): requests reading such a table
    /// fail the features, and model signatures that need a loaded client are checked when an engine loads the
    /// plan.</param>
    public static PlanCompilation Compile(PlanCompileRequest request, PlanEnvironment? environment = null, IPlanBindings? bindings = null)
    {
        var started = Stopwatch.GetTimestamp();
        var compilation = SubPipelines.Apply(request)
            ? SubPipelines.Compile(request, environment ?? new PlanEnvironment(), bindings ?? new UnloadedBindings())
            : new UnifiedCompilation(request, environment ?? new PlanEnvironment(), PatchableView.Create(request.Pipeline, request.Catalog), new DiagnosticBag(),
                buildPlan: true, bindings ?? new UnloadedBindings()).Run();
        StrataRecMetrics.PlanCompileDuration.Record(
            Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>(StrataRecTags.Pipeline, request.Pipeline.PipelineId));
        return compilation;
    }

    private static bool YieldsToAny(ExperimentPlacement placement, HashSet<string> experiments)
    {
        foreach (var to in placement.YieldsTo)
        {
            if (to != placement.Experiment.ExperimentId && experiments.Contains(to))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Compiles the baseline with the patches of <paramref name="armIds"/> (<c>experiment/arm</c>) applied in layer
    /// order, as a plain pipeline without experiments. Running it equals running the unified plan with those arms: an
    /// arm whose experiment yields to the experiment of another of them is left out.
    /// </summary>
    /// <param name="configOverride">A request's configuration override, applied after the arms, so it wins over them:
    /// an RFC 7396 merge patch of the patchable view (<see cref="PatchableView.Sections"/>), checked as the baseline
    /// is, not by the experiment policy. Its own mistakes are reported at <see cref="OverrideArtifact"/>,
    /// <see cref="OverridePointer"/>, and so is what the compile finds at a value it sets or within an object it
    /// patches. It is read once, by its check, and compiled as read
    /// (<see cref="PlanCompilation.ConfigOverride"/>).</param>
    public static PlanCompilation CompileMerged(
        PlanCompileRequest request, IReadOnlyList<string> armIds, PlanEnvironment? environment = null, IPlanBindings? bindings = null,
        JsonObject? configOverride = null)
    {
        environment ??= new PlanEnvironment();
        bindings ??= new UnloadedBindings();
        if (!SubPipelines.Apply(request))
        {
            return Merged(request, armIds, environment, bindings, configOverride);
        }

        if (configOverride is null)
        {
            return SubPipelines.Compile(request, environment, bindings, armIds);
        }

        var refused = new DiagnosticBag();
        refused.Error("CONFIG_OVERRIDE_SUB_PIPELINES", OverrideArtifact, OverridePointer,
            $"Pipeline '{request.Pipeline.PipelineId}' has sub-pipelines, and a configuration override of such a pipeline is not supported.",
            "force the arms of an experiment that makes the change (debug.force_arms), or run a workspace changed as the override would");
        return new PlanCompilation { Diagnostics = refused.Items, Report = UnifiedCompilation.EmptyReport };
    }

    /// <summary><see cref="CompileMerged"/> of one pipeline: with sub-pipelines, of each of them and then of the pipeline.</summary>
    internal static PlanCompilation Merged(
        PlanCompileRequest request, IReadOnlyList<string> armIds, PlanEnvironment environment, IPlanBindings bindings, JsonObject? configOverride)
    {
        var diagnostics = new DiagnosticBag();
        var view = PatchableView.Create(request.Pipeline, request.Catalog);
        var selected = new List<(string Layer, string Id, JsonObject Patch)>();
        foreach (var id in armIds)
        {
            var found = false;
            foreach (var placement in request.Experiments)
            {
                var e = placement.Experiment;
                if (id.StartsWith(e.ExperimentId + "/", StringComparison.Ordinal)
                    && e.Arms.TryGetValue(id[(e.ExperimentId.Length + 1)..], out var patch))
                {
                    selected.Add((placement.Layer, id, patch));
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                throw new ArgumentException($"Unknown arm '{id}'. Arms are named 'experiment/arm'.", nameof(armIds));
            }
        }

        // Judged on the arms given, not on those left, so the order does not matter.
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, id, _) in selected)
        {
            present.Add(id[..id.IndexOf('/')]);
        }

        for (var i = selected.Count - 1; i >= 0; i--)
        {
            var experiment = selected[i].Id[..selected[i].Id.IndexOf('/')];
            foreach (var placement in request.Experiments)
            {
                if (placement.Experiment.ExperimentId == experiment && YieldsToAny(placement, present))
                {
                    selected.RemoveAt(i);
                    break;
                }
            }
        }

        selected.Sort(static (a, b) => string.CompareOrdinal(a.Layer, b.Layer));
        foreach (var (_, id, patch) in selected)
        {
            var merged = view.Apply(patch, diagnostics, "experiment:" + id[..id.IndexOf('/')], "/arms/" + id[(id.IndexOf('/') + 1)..]);
            if (merged is null)
            {
                return new PlanCompilation { Diagnostics = diagnostics.Items, Report = UnifiedCompilation.EmptyReport };
            }

            view = merged;
        }

        JsonObject? checkedOverride = null;
        if (configOverride is not null)
        {
            // Everything below reads the copy the check made, never the host's tree, which would write its CLR values
            // again, perhaps differently.
            if (StrictJson.Check(configOverride, OverrideMaxDepth, out var read) is { } invalid)
            {
                diagnostics.Error("CONFIG_OVERRIDE_INVALID", OverrideArtifact, OverridePointer + invalid.Pointer, invalid.Message, invalid.Hint);
                return new PlanCompilation { Diagnostics = diagnostics.Items, Report = UnifiedCompilation.EmptyReport };
            }

            checkedOverride = read!.AsObject();
            var known = true;
            foreach (var (section, _) in checkedOverride)
            {
                if (Array.IndexOf(PatchableView.Sections, section) < 0)
                {
                    diagnostics.Error("CONFIG_OVERRIDE_UNKNOWN_SECTION", OverrideArtifact, OverridePointer + "/" + JsonPointer.Escape(section),
                        $"'{section}' is not a section a configuration override can patch.",
                        $"patch one of {string.Join(", ", PatchableView.Sections)}, as an experiment arm does");
                    known = false;
                }
            }

            // The compiler hashes the definitions it builds (RFC 8785).
            try
            {
                JsonCanonicalizer.CanonicalizeToString(checkedOverride);
            }
            catch (JsonCanonicalizationException ex)
            {
                diagnostics.Error("CONFIG_OVERRIDE_NOT_CANONICAL", OverrideArtifact, OverridePointer + ex.Pointer.ToString(), ex.Reason,
                    ex.Hint ?? "write the value so that RFC 8785 holds it exactly");
                known = false;
            }

            if (!known || view.Apply(checkedOverride, diagnostics, OverrideArtifact, OverridePointer) is not { } overridden)
            {
                return new PlanCompilation { Diagnostics = diagnostics.Items, Report = UnifiedCompilation.EmptyReport };
            }

            view = overridden;
        }

        var plain = UnifiedCompilation.WithoutExperiments(request);
        var start = diagnostics.Count;
        var compilation = new UnifiedCompilation(plain, environment, view, diagnostics, buildPlan: true, bindings).Run();
        if (checkedOverride is not null && diagnostics.Count > start)
        {
            // The compilation's diagnostics are the bag's: moved in place, they are what it reports.
            var pipeline = "pipeline:" + request.Pipeline.PipelineId;
            var catalog = "catalog:" + request.Catalog.CatalogId;
            foreach (var d in diagnostics.RemoveFrom(start))
            {
                diagnostics.Add((d.Artifact == pipeline || d.Artifact == catalog) && InOverride(checkedOverride, d.Pointer)
                    ? d with { Artifact = OverrideArtifact, Pointer = OverridePointer + d.Pointer }
                    : d);
            }
        }

        compilation.ConfigOverride = checkedOverride;
        return compilation;
    }

    /// <summary>
    /// Whether <paramref name="pointer"/> (in the patchable view) is at or under a value
    /// <paramref name="configOverride"/> sets, or an object it patches into: a diagnostic there moves to the override.
    /// Names compare by ordinal, as RFC 7396 merging does.
    /// </summary>
    private static bool InOverride(JsonObject configOverride, string pointer)
    {
        if (!JsonPointer.TryParse(pointer, out var parsed) || parsed.Depth == 0)
        {
            return false;
        }

        JsonNode? node = configOverride;
        foreach (var token in parsed.Tokens)
        {
            if (node is not JsonObject patched)
            {
                return true; // under a value the override sets whole
            }

            if (!TryGetMember(patched, token, out node))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryGetMember(JsonObject obj, string name, out JsonNode? value)
    {
        foreach (var (key, member) in obj)
        {
            if (string.Equals(key, name, StringComparison.Ordinal))
            {
                value = member;
                return true;
            }
        }

        value = null;
        return false;
    }

    /// <summary>
    /// What a release of <paramref name="request"/> needs of a binary: the baseline's needs, and for each experiment
    /// what it adds. No plan is built and nothing is loaded. Null after reporting the errors of a compile that failed;
    /// its warnings are the full compile's to report.
    /// </summary>
    /// <remarks>
    /// <para>Too much is possible (a need no single removal ends goes to the baseline), too little is not.</para>
    /// </remarks>
    public static ReleaseRequirements? Requirements(PlanCompileRequest request, PlanEnvironment? environment, DiagnosticBag diagnostics)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(diagnostics);
        var compiles = new RequirementCompiles(request, environment ?? new PlanEnvironment(), diagnostics);
        var all = new List<ExperimentPlacement>(request.Experiments);
        if (compiles.Needs([]) is not { } baselineNeeds)
        {
            return null;
        }

        var baseline = new SortedSet<string>(baselineNeeds, StringComparer.Ordinal);
        var alone = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var extra = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var placement in all)
        {
            if (compiles.Needs([placement]) is not { } needs)
            {
                return null;
            }

            var own = new SortedSet<string>(needs, StringComparer.Ordinal);
            own.ExceptWith(baseline);
            alone[placement.Experiment.ExperimentId] = own;
            extra.UnionWith(own);
        }

        if (all.Count > 1)
        {
            if (compiles.Needs(all) is not { } full)
            {
                return null;
            }

            extra.UnionWith(full);
            extra.ExceptWith(baseline);
        }

        var requires = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var placement in all)
        {
            requires[placement.Experiment.ExperimentId] = new SortedSet<string>(StringComparer.Ordinal);
        }

        foreach (var capability in extra)
        {
            var holders = new List<ExperimentPlacement>();
            var rest = new List<ExperimentPlacement>();
            foreach (var placement in all)
            {
                (alone[placement.Experiment.ExperimentId].Contains(capability) ? holders : rest).Add(placement);
            }

            if (compiles.Needs(rest) is not { } restNeeds)
            {
                return null;
            }

            if (restNeeds.Contains(capability))
            {
                var ends = false;
                foreach (var placement in rest)
                {
                    if (compiles.Needs(Without(rest, placement)) is not { } without)
                    {
                        return null;
                    }

                    if (!without.Contains(capability))
                    {
                        holders.Add(placement);
                        ends = true;
                    }
                }

                if (!ends)
                {
                    baseline.Add(capability);
                    continue;
                }
            }

            foreach (var holder in holders)
            {
                requires[holder.Experiment.ExperimentId].Add(capability);
            }
        }

        var experiments = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (id, needs) in requires)
        {
            experiments[id] = new List<string>(needs);
        }

        return new ReleaseRequirements(new List<string>(baseline), experiments);
    }

    private static List<ExperimentPlacement> Without(List<ExperimentPlacement> placements, ExperimentPlacement removed)
    {
        var rest = new List<ExperimentPlacement>(placements.Count - 1);
        foreach (var placement in placements)
        {
            if (!ReferenceEquals(placement, removed))
            {
                rest.Add(placement);
            }
        }

        return rest;
    }

    private sealed class RequirementCompiles(PlanCompileRequest request, PlanEnvironment environment, DiagnosticBag diagnostics)
    {
        private readonly PatchableView _view = PatchableView.Create(request.Pipeline, request.Catalog);
        private readonly Dictionary<string, SortedSet<string>> _needs = new(StringComparer.Ordinal);

        public SortedSet<string>? Needs(List<ExperimentPlacement> placements)
        {
            var key = new System.Text.StringBuilder();
            foreach (var placement in placements)
            {
                key.Append(placement.Experiment.ExperimentId).Append('\n');
            }

            if (_needs.TryGetValue(key.ToString(), out var known))
            {
                return known;
            }

            var compile = new DiagnosticBag();
            var compiled = placements.Count == 0 ? UnifiedCompilation.WithoutExperiments(request) : UnifiedCompilation.With(request, placements);
            PlanCompilation compilation;
            if (SubPipelines.Apply(compiled))
            {
                // Its sub-pipelines' plans are what its calls of them are checked against.
                compilation = SubPipelines.Compile(compiled, environment, new UnloadedBindings());
                compile.AddRange(compilation.Diagnostics);
            }
            else
            {
                compilation = new UnifiedCompilation(compiled, environment, _view, compile, buildPlan: false, new UnloadedBindings()).Run();
            }

            if (compile.HasErrors)
            {
                foreach (var d in compile.Items)
                {
                    if (d.IsError)
                    {
                        diagnostics.Add(d);
                    }
                }

                return null;
            }

            var needs = new SortedSet<string>(compilation.Requires, StringComparer.Ordinal);
            _needs[key.ToString()] = needs;
            return needs;
        }
    }
}

/// <summary>The state of one compile. Not thread-safe; one instance per compile.</summary>
internal sealed partial class UnifiedCompilation
{
    internal static readonly PlanReport EmptyReport = new() { Nodes = Array.Empty<NodeVariantReport>(), Arms = Array.Empty<ArmReport>() };

    private readonly PlanCompileRequest _request;
    private readonly PlanEnvironment _environment;
    private readonly PatchableView _view;
    private readonly DiagnosticBag _diagnostics;
    private readonly bool _buildPlan;
    private readonly IPlanBindings _bindings;
    private readonly PlanBuilder _builder;
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private readonly string _pipelineLabel;

    private readonly List<string> _layers = new();
    private readonly List<(string Id, int Layer, ImmutableArray<int> Arms)> _experiments = new();

    private readonly Dictionary<string, (string Artifact, Dictionary<string, List<string>> Columns)> _reviewed = new(StringComparer.Ordinal);

    /// <summary>The reviewed interactions an interaction matched: (experiment, other experiment, column).</summary>
    private readonly HashSet<(string, string, string)> _reviewUsed = new();

    private ArmYields _yields = ArmYields.None;

    private readonly List<(int From, int To, string Release, string Pointer)> _yieldDeclarations = new();

    /// <summary>Per pair of experiments (lower index first) that never run together because one yields: what that resolves.</summary>
    private readonly SortedDictionary<(int, int), SortedSet<string>> _yieldResolves = new();

    /// <summary>Each <c>NAME_NOT_DECLARED</c> found with one arm assigned, before it is attributed: its reader and the arm.</summary>
    private readonly List<(string Reader, ArmPatch Arm)> _undeclared = new();
    private readonly List<ArmPatch> _arms = new();
    private readonly SortedDictionary<string, NodeVariants> _variants = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, TapVariants> _taps = new(StringComparer.Ordinal);

    /// <summary>Union of add-only additions: section → name → (value, first arm).</summary>
    private readonly Dictionary<string, SortedDictionary<string, (JsonNode Value, ArmPatch Arm)>> _additions = new(StringComparer.Ordinal);

    /// <param name="bindings">One for the whole compile, its validation passes included: they compile the same nodes, so
    /// they share its clients and signatures. Only a compilation that builds the plan builds the feature plan, so only it
    /// acquires tables and connectors.</param>
    public UnifiedCompilation(
        PlanCompileRequest request, PlanEnvironment environment, PatchableView view, DiagnosticBag diagnostics, bool buildPlan, IPlanBindings bindings)
    {
        _request = request;
        _environment = environment;
        _view = view;
        _diagnostics = diagnostics;
        _buildPlan = buildPlan;
        _bindings = bindings;
        _builder = new PlanBuilder(environment, diagnostics, bindings);
        _pipelineLabel = "pipeline:" + request.Pipeline.PipelineId;
    }

    public static PlanCompileRequest With(PlanCompileRequest r, IReadOnlyList<ExperimentPlacement> experiments) => new()
    {
        Pipeline = r.Pipeline,
        Catalog = r.Catalog,
        Bindings = r.Bindings,
        Tables = r.Tables,
        Policy = r.Policy,
        Pipelines = r.Pipelines,
        Experiments = experiments,
        ManifestId = r.ManifestId,
        ValidateArmsIndependently = false,
        MaxCombinationsPerNode = r.MaxCombinationsPerNode,
        MaxCombinationsChecked = r.MaxCombinationsChecked,
        SubPipeline = r.SubPipeline,
        SubPipelinePlans = r.SubPipelinePlans,
    };

    public static PlanCompileRequest WithoutExperiments(PlanCompileRequest r) => new()
    {
        Pipeline = r.Pipeline,
        Catalog = r.Catalog,
        Bindings = r.Bindings,
        Tables = r.Tables,
        Policy = r.Policy,
        Pipelines = r.Pipelines,
        ManifestId = r.ManifestId,
        ValidateArmsIndependently = false,
        MaxCombinationsPerNode = r.MaxCombinationsPerNode,
        MaxCombinationsChecked = r.MaxCombinationsChecked,
        Today = r.Today,
        SubPipeline = r.SubPipeline,
        SubPipelinePlans = r.SubPipelinePlans,
    };

    public PlanCompilation Run()
    {
        var start = _diagnostics.Count;
        DefineExperiments();
        DefineYields();
        Settle(start, Array.Empty<ArmPatch>());

        start = _diagnostics.Count;
        var sources = BuildSchemaSources();
        _builder.DefineSchema(sources);
        SettleAdditions(start);

        start = _diagnostics.Count;
        var parameters = BuildParams(out var leafExperiments);
        Settle(start, Array.Empty<ArmPatch>());

        CompileVariants();

        // After the nodes: operators declare implicit columns (e.g. recall.*) that the output may read.
        start = _diagnostics.Count;
        var output = _builder.CompileOutput();
        Settle(start, Array.Empty<ArmPatch>());
        CompileTapVariants();
        var (timeline, fallbacks) = BuildSlots();

        var report = new CombinationReport();
        if (output is not null)
        {
            ValidateCombinations(timeline, fallbacks, output, report);
        }

        ValidatePairs();
        ValidateReviewedInteractions();
        ValidateBaselineAlone();
        if (_request.ValidateArmsIndependently)
        {
            ValidateArmsIndependently();
        }

        ValidateYields(timeline, fallbacks, output);

        start = _diagnostics.Count;
        AssignTriggerSites(timeline, fallbacks, output, leafExperiments);
        Settle(start, Array.Empty<ArmPatch>());

        ExecutionPlan? plan = null;
        if (_buildPlan)
        {
            start = _diagnostics.Count;
            var features = _builder.BuildFeaturePlan();
            SettleAdditions(start);
            if (!_diagnostics.HasErrors && output is not null)
            {
                plan = _builder.Build(_request.ManifestId, features, timeline, fallbacks, output, parameters, LayerInfos(), ExperimentInfos(), ArmInfos(), BuildLogPlan());
                plan = _diagnostics.HasErrors ? null : plan;
            }

            _builder.ReportDeprecatedReads(_request.Pipeline.PipelineId);
        }

        return new PlanCompilation
        {
            Plan = plan,
            Diagnostics = _diagnostics.Items,
            Requires = new List<string>(_builder.RequiredCapabilities()),
            Report = new PlanReport
            {
                Nodes = NodeReports(),
                Arms = ArmReports(),
                CombinationsChecked = report.Checked,
                CombinationCheckExhaustive = report.Exhaustive,
                Yields = YieldReports(),
            },
        };
    }

    private void DefineExperiments()
    {
        var placements = new List<ExperimentPlacement>(_request.Experiments);
        placements.Sort(static (a, b) =>
        {
            var c = string.CompareOrdinal(a.Layer, b.Layer);
            return c != 0 ? c : string.CompareOrdinal(a.Experiment.ExperimentId, b.Experiment.ExperimentId);
        });

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var placement in placements)
        {
            var e = placement.Experiment;
            var artifact = "experiment:" + e.ExperimentId;
            if (!seen.Add(e.ExperimentId))
            {
                _diagnostics.Error("EXPERIMENT_DUPLICATE", artifact, "/experiment_id", $"Experiment '{e.ExperimentId}' is listed twice.");
                continue;
            }

            if (!ArmAnalyzer.IsValidId(e.ExperimentId))
            {
                _diagnostics.Error("BAD_ID", artifact, "/experiment_id", $"'{e.ExperimentId}' is not a valid experiment id.",
                    "ids start with a letter or '_' and contain letters, digits, '_', '.' or '-'");
            }

            if (!string.Equals(e.PipelineId, _request.Pipeline.PipelineId, StringComparison.Ordinal))
            {
                _diagnostics.Error("EXPERIMENT_WRONG_PIPELINE", artifact, "/pipeline_id",
                    $"Experiment targets pipeline '{e.PipelineId}', not '{_request.Pipeline.PipelineId}'.");
            }

            if (!DateOnly.TryParseExact(e.ExpiresAt, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires))
            {
                _diagnostics.Error("EXPERIMENT_BAD_EXPIRY", artifact, "/expires_at", $"'{e.ExpiresAt}' is not a date.", "use yyyy-MM-dd");
            }
            else if (_request.Today is { } today && expires < today)
            {
                _diagnostics.Error("EXPERIMENT_EXPIRED", artifact, "/expires_at", $"Experiment expired on {e.ExpiresAt}.",
                    "graduate the winning arm into the baseline or remove the experiment");
            }
            else if (_request.Today is { } now && expires.DayNumber - now.DayNumber <= PlanCompileRequest.ExpiryWarningDays)
            {
                var days = expires.DayNumber - now.DayNumber;
                _diagnostics.Warning("EXPERIMENT_EXPIRING", artifact, "/expires_at",
                    $"Experiment expires on {e.ExpiresAt}, {(days == 0 ? "today" : days == 1 ? "in 1 day" : $"in {days} days")}; after that it cannot be built into a release.",
                    "graduate the winning arm into the baseline, remove the experiment, or move expires_at");
            }

            if (e.Arms.Count == 0)
            {
                _diagnostics.Error("EXPERIMENT_NO_ARMS", artifact, "/arms", "An experiment needs at least one arm.");
                continue;
            }

            var layer = _layers.IndexOf(placement.Layer);
            if (layer < 0)
            {
                layer = _layers.Count;
                _layers.Add(placement.Layer);
            }

            var experimentIndex = _experiments.Count;
            var armNames = new List<string>(e.Arms.Keys);
            armNames.Sort(StringComparer.Ordinal);
            var armIndices = new int[armNames.Count];
            for (var i = 0; i < armNames.Count; i++)
            {
                var name = armNames[i];
                var arm = new ArmPatch
                {
                    Index = _arms.Count,
                    Id = e.ExperimentId + "/" + name,
                    ArmName = name,
                    ExperimentIndex = experimentIndex,
                    ExperimentId = e.ExperimentId,
                    LayerIndex = layer,
                    Patch = e.Arms[name],
                    Artifact = artifact,
                    PointerPrefix = "/arms/" + JsonPointer.Escape(name),
                };
                if (!ArmAnalyzer.IsValidId(name))
                {
                    _diagnostics.Error("BAD_ID", artifact, arm.PointerPrefix, $"'{name}' is not a valid arm name.",
                        "arm names start with a letter or '_' and contain letters, digits, '_', '.' or '-'");
                    arm.Valid = false;
                }

                ArmAnalyzer.Analyze(arm, _view, _diagnostics);
                armIndices[i] = arm.Index;
                _arms.Add(arm);
            }

            _experiments.Add((e.ExperimentId, layer, ImmutableCollectionsMarshal.AsImmutableArray(armIndices)));
            if (e.ReviewedInteractions is { Count: > 0 } reviewed)
            {
                _reviewed[e.ExperimentId] = (artifact, reviewed);
            }
        }
    }

    private void DefineYields()
    {
        var byId = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < _experiments.Count; i++)
        {
            byId[_experiments[i].Id] = i;
        }

        var yieldsTo = new SortedSet<int>?[_experiments.Count];
        var declared = new Dictionary<(int, int), (string Release, string Pointer)>();
        foreach (var placement in _request.Experiments)
        {
            var id = placement.Experiment.ExperimentId;
            if (!byId.TryGetValue(id, out var from))
            {
                continue; // a duplicate or an experiment without arms: reported where it was defined
            }

            for (var i = 0; i < placement.YieldsTo.Count; i++)
            {
                var name = placement.YieldsTo[i];
                var pointer = "/experiments/" + JsonPointer.Escape(id) + "/yields_to/" + i;
                if (name is null || !byId.TryGetValue(name, out var to))
                {
                    continue;
                }

                if (to == from)
                {
                    _diagnostics.Error("YIELD_SELF", placement.Release, pointer, $"'{id}' yields to itself.", "remove the entry");
                }
                else if (_experiments[to].Layer == _experiments[from].Layer)
                {
                    _diagnostics.Warning("YIELD_SAME_LAYER", placement.Release, pointer,
                        $"'{id}' yields to '{name}', but both are in layer '{_layers[_experiments[from].Layer]}': a request is never in both.",
                        "remove the entry (arms of one layer never run together)");
                }
                else if ((yieldsTo[from] ??= new SortedSet<int>()).Add(to))
                {
                    declared[(from, to)] = (placement.Release, pointer);
                    _yieldDeclarations.Add((from, to, placement.Release, pointer));
                }
            }
        }

        var state = new byte[_experiments.Count]; // 0 unvisited, 1 on the path, 2 done
        var path = new List<int>();
        for (var start = 0; start < _experiments.Count; start++)
        {
            FindCycles(start);
        }

        var arrays = new ImmutableArray<int>[_experiments.Count];
        for (var i = 0; i < arrays.Length; i++)
        {
            arrays[i] = yieldsTo[i] is { } set ? [.. set] : [];
        }

        var experimentOfArm = new int[_arms.Count];
        foreach (var arm in _arms)
        {
            experimentOfArm[arm.Index] = arm.ExperimentIndex;
        }

        var layerOfExperiment = new int[_experiments.Count];
        for (var i = 0; i < layerOfExperiment.Length; i++)
        {
            layerOfExperiment[i] = _experiments[i].Layer;
        }

        _yields = ArmYields.Create(experimentOfArm, layerOfExperiment, arrays);

        void FindCycles(int experiment)
        {
            if (state[experiment] == 2)
            {
                return;
            }

            state[experiment] = 1;
            path.Add(experiment);
            foreach (var to in yieldsTo[experiment] ?? [])
            {
                if (state[to] == 1)
                {
                    var names = new List<string>();
                    for (var i = path.IndexOf(to); i < path.Count; i++)
                    {
                        names.Add(_experiments[path[i]].Id);
                    }

                    names.Add(_experiments[to].Id);
                    var (release, pointer) = declared[(experiment, to)];
                    _diagnostics.Error("YIELD_CYCLE", release, pointer,
                        $"Yields go round in a cycle: {string.Join(" yields to ", names)}.",
                        "a yield gives one experiment priority over another: remove one of these entries");
                }
                else
                {
                    FindCycles(to);
                }
            }

            path.RemoveAt(path.Count - 1);
            state[experiment] = 2;
        }
    }

    private SchemaSources BuildSchemaSources()
    {
        foreach (var section in ArmAnalyzer.SchemaSections)
        {
            _additions[section] = new SortedDictionary<string, (JsonNode, ArmPatch)>(StringComparer.Ordinal);
        }

        var extraLeaves = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var arm in _arms)
        {
            if (!arm.Valid)
            {
                continue;
            }

            foreach (var leaf in arm.ExtraParamLeaves)
            {
                extraLeaves.Add(leaf);
            }

            foreach (var (section, entries) in arm.Additions)
            {
                if (!_additions.TryGetValue(section, out var union))
                {
                    continue;
                }

                foreach (var (name, (value, pointer)) in entries)
                {
                    if (!union.TryGetValue(name, out var existing))
                    {
                        union[name] = (value, arm);
                    }
                    else if (!ArmAnalyzer.JsonEquals(existing.Value, value))
                    {
                        _diagnostics.Error("ADD_CONFLICT", arm.Artifact, pointer,
                            $"'/{section}/{name}' is also added by '{existing.Arm.Id}' with a different definition.",
                            "an added name has one meaning everywhere: use identical definitions or different names");
                    }
                }
            }
        }

        var columns = ReadAdditions<ColumnSpec>("columns");
        var requestColumns = ReadAdditions<ColumnSpec>("request_columns");
        var paramSchema = ReadAdditions<ParamSpec>("param_schema");
        var features = new Dictionary<string, FeatureSpec>(_view.Catalog.Features, StringComparer.Ordinal);
        foreach (var (name, spec) in ReadAdditions<FeatureSpec>("features"))
        {
            features[name] = spec;
        }

        var derived = new Dictionary<string, DerivedFeatureSpec>(_view.Catalog.DerivedFeatures, StringComparer.Ordinal);
        foreach (var (name, spec) in ReadAdditions<DerivedFeatureSpec>("derived_features"))
        {
            derived[name] = spec;
        }

        var funnelGroups = ReadAdditions<FunnelGroupSpec>("funnel_groups");

        foreach (var (id, _) in _view.Nodes)
        {
            if (!ArmAnalyzer.IsValidNodeId(id))
            {
                _diagnostics.Error("BAD_ID", _pipelineLabel, "/nodes/" + JsonPointer.Escape(id), $"'{id}' is not a valid node id.", ArmAnalyzer.NodeIdHint);
            }
        }

        return new SchemaSources
        {
            Pipeline = _view.Pipeline,
            Catalog = new FeatureCatalogArtifact
            {
                CatalogId = _view.Catalog.CatalogId,
                Description = _view.Catalog.Description,
                Entities = _view.Catalog.Entities,
                Features = features,
                DerivedFeatures = derived,
            },
            Bindings = _request.Bindings,
            Tables = _request.Tables,
            Pipelines = _request.Pipelines,
            SubPipeline = _request.SubPipeline,
            SubPipelines = _request.SubPipelinePlans,
            ExtraColumns = columns,
            ExtraRequestColumns = requestColumns,
            ExtraParamSchema = paramSchema,
            ExtraParamLeaves = extraLeaves,
            ExtraFunnelGroups = funnelGroups,
        };
    }

    private Dictionary<string, T> ReadAdditions<T>(string section)
        where T : class
    {
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var (name, (value, arm)) in _additions[section])
        {
            if (ArtifactSerializer.TryBind<T>(value, $"entry '{name}' of '{section}'", out var entry, out var error))
            {
                result[name] = entry;
            }
            else
            {
                _diagnostics.Error("PATCH_SCHEMA", arm.Artifact, arm.PointerPrefix + "/" + section + "/" + JsonPointer.Escape(name) + error.Pointer,
                    error.Message, error.Hint ?? "a new entry must be a complete definition");
            }
        }

        return result;
    }

    private ParamTable BuildParams(out Dictionary<int, SortedSet<int>> leafExperiments)
    {
        var schema = _builder.Schema;
        var baseline = new ScalarValue[schema.Params.Count];
        for (var i = 0; i < baseline.Length; i++)
        {
            baseline[i] = schema.Params[i].Baseline;
        }

        leafExperiments = new Dictionary<int, SortedSet<int>>();
        var overrides = new ImmutableArray<(int, ScalarValue)>[_arms.Count];
        foreach (var arm in _arms)
        {
            var list = new List<(int, ScalarValue)>();
            foreach (var ov in arm.ParamOverrides)
            {
                // A parameter declared with an error is reported at its declaration: a value for it is checked against nothing.
                if (schema.IsUnusable("param." + ov.Leaf))
                {
                    continue;
                }

                if (!schema.TryGetParam(ov.Leaf, out var leaf))
                {
                    // An invalid arm's own declarations were dropped with it, and its leaves were checked against them already.
                    if (arm.Valid)
                    {
                        var declared = new List<string>(schema.Params.Count);
                        foreach (var p in schema.Params)
                        {
                            declared.Add(p.Name);
                        }

                        _diagnostics.Error("PARAM_UNKNOWN", arm.Artifact, ov.Pointer, $"Parameter leaf '{ov.Leaf}' is not declared.",
                            NameSuggestions.DidYouMean(ov.Leaf, declared) ?? "declare it under /param_schema of the pipeline or of this arm");
                    }

                    continue;
                }

                if (_builder.TryParamValue(leaf, ov.Value, arm.Artifact, ov.Pointer, out var value))
                {
                    list.Add((leaf.Id, value));
                    if (!leafExperiments.TryGetValue(leaf.Id, out var set))
                    {
                        set = new SortedSet<int>();
                        leafExperiments[leaf.Id] = set;
                    }

                    set.Add(arm.ExperimentIndex);
                }
            }

            overrides[arm.Index] = [.. list];
        }

        return new ParamTable(ImmutableCollectionsMarshal.AsImmutableArray(baseline), ImmutableCollectionsMarshal.AsImmutableArray(overrides));
    }

    /// <summary>
    /// The arm combinations of the layers that touch one node or tap: per touching layer, "not
    /// modified" plus each arm that modifies it, indexed mixed-radix exactly like <see cref="TimelineSlot.Select"/>.
    /// </summary>
    internal class VariantSpace
    {
        /// <summary>Touching layers L(n), ascending (patches apply in this order).</summary>
        public required ImmutableArray<int> Layers { get; init; }

        /// <summary>Per touching layer: the arms modifying the item; local index = position + 1.</summary>
        public required int[][] LocalArms { get; init; }

        /// <summary>Per touching layer: global arm index → local index. Shared with the item's slots in the plan.</summary>
        public required ImmutableArray<FrozenDictionary<int, int>> LocalIndex { get; init; }

        public required ImmutableArray<int> Radix { get; init; }

        public int IndexOf(in RequestArms arms)
        {
            var index = 0;
            for (var i = 0; i < Layers.Length; i++)
            {
                var arm = arms.ArmIn(Layers[i]);
                var local = arm >= 0 && LocalIndex[i].TryGetValue(arm, out var l) ? l : 0;
                index = (index * Radix[i]) + local;
            }

            return index;
        }

        public int IndexOfArms(IReadOnlyList<ArmPatch> arms)
        {
            var index = 0;
            for (var i = 0; i < Layers.Length; i++)
            {
                var local = 0;
                foreach (var arm in arms)
                {
                    if (arm.LayerIndex == Layers[i] && LocalIndex[i].TryGetValue(arm.Index, out var l))
                    {
                        local = l;
                    }
                }

                index = (index * Radix[i]) + local;
            }

            return index;
        }

        public List<int> ArmsOf(int combination)
        {
            var arms = new List<int>();
            for (var i = Layers.Length - 1; i >= 0; i--)
            {
                var local = combination % Radix[i];
                combination /= Radix[i];
                if (local > 0)
                {
                    arms.Add(LocalArms[i][local - 1]);
                }
            }

            arms.Reverse();
            return arms;
        }
    }

    internal sealed class NodeVariants : VariantSpace
    {
        public required string NodeId { get; init; }

        public required JsonObject?[] Definitions { get; init; }

        public required CompiledNode?[] Variants { get; init; }

        public required bool[] Failed { get; init; }

        public bool IsFallback { get; set; }

        public bool IsBranch { get; set; }

        /// <summary>For a branch, per combination: the node it is a branch of and that node's order there; null where it has none.</summary>
        public (string Id, int Order)?[]? Parents { get; set; }
    }

    /// <summary>Variants of one log tap; taps vary independently of the node they attach to.</summary>
    internal sealed class TapVariants : VariantSpace
    {
        public required string TapId { get; init; }

        public required CompiledTap?[] Variants { get; init; }

        public required bool[] Failed { get; init; }
    }

    private readonly record struct Space(
        ImmutableArray<int> Layers, int[][] LocalArms, ImmutableArray<FrozenDictionary<int, int>> LocalIndex, ImmutableArray<int> Radix, int Count);

    private Space? BuildSpace(Func<ArmPatch, bool> touches, string what, string pointer)
    {
        var byLayer = new SortedDictionary<int, List<int>>();
        foreach (var arm in _arms)
        {
            if (arm.Valid && touches(arm))
            {
                if (!byLayer.TryGetValue(arm.LayerIndex, out var list))
                {
                    list = new List<int>();
                    byLayer[arm.LayerIndex] = list;
                }

                list.Add(arm.Index);
            }
        }

        var layers = new int[byLayer.Count];
        var localArms = new int[byLayer.Count][];
        var localIndex = new FrozenDictionary<int, int>[byLayer.Count];
        var radix = new int[byLayer.Count];
        long combinations = 1;
        var li = 0;
        foreach (var (layer, arms) in byLayer)
        {
            layers[li] = layer;
            localArms[li] = arms.ToArray();
            var local = new Dictionary<int, int>();
            for (var i = 0; i < arms.Count; i++)
            {
                local[arms[i]] = i + 1;
            }

            localIndex[li] = local.ToFrozenDictionary();

            radix[li] = arms.Count + 1;

            combinations = combinations > long.MaxValue / radix[li] ? long.MaxValue : combinations * radix[li];
            li++;
        }

        if (combinations > _request.MaxCombinationsPerNode)
        {
            var names = new List<string>();
            foreach (var layer in layers)
            {
                names.Add(_layers[layer]);
            }

            var count = combinations == long.MaxValue ? $"more than {long.MaxValue}" : combinations.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _diagnostics.Error("NODE_TOO_MANY_COMBINATIONS", _pipelineLabel, pointer,
                $"{what} is modified by arms in layers {string.Join(", ", names)}: {count} combinations exceed the limit of {_request.MaxCombinationsPerNode}.",
                "move some of these experiments into the same layer (their arms then exclude each other), or graduate one");
            return null;
        }

        return new Space(
            ImmutableCollectionsMarshal.AsImmutableArray(layers), localArms, ImmutableCollectionsMarshal.AsImmutableArray(localIndex),
            ImmutableCollectionsMarshal.AsImmutableArray(radix), (int)combinations);
    }

    /// <summary>Baseline definition with each assigned arm's <c>/section/id</c> patch applied in layer order.</summary>
    private static JsonNode? Merge(JsonNode? baseline, List<ArmPatch> arms, string section, string id)
    {
        var definition = baseline;
        foreach (var arm in arms)
        {
            if (arm.Patch[section] is JsonObject entries && entries.TryGetPropertyValue(id, out var part))
            {
                definition = JsonMergePatch.Apply(definition, part);
            }
        }

        return definition;
    }

    private void CompileVariants()
    {
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (id, _) in _view.Nodes)
        {
            ids.Add(id);
        }

        foreach (var arm in _arms)
        {
            if (arm.Valid)
            {
                ids.UnionWith(arm.AddedNodes);
            }
        }

        // Each distinct definition compiles at its own place on the timeline (CompiledNode.CompareTimeline: its order,
        // a branch at its parent's and before it; fallbacks after the timeline; ties by id), so a reader knows the
        // columns an earlier writer declares implicitly (GroupAggregate@1's) in every combination.
        var timeline = new List<NodeDefinition>();
        foreach (var id in ids)
        {
            if (DefineNodeVariants(id) is { } variants)
            {
                AddDistinctDefinitions(variants, timeline);
            }
        }

        timeline.Sort(static (a, b) => CompiledNode.CompareTimeline(a.Place, b.Place) is not 0 and var place ? place : a.Combinations[0].CompareTo(b.Combinations[0]));
        foreach (var definition in timeline)
        {
            var variants = definition.Variants;
            var first = definition.Combinations[0];
            var start = _diagnostics.Count;
            var compiled = _builder.CompileNode(variants.NodeId, variants.Definitions[first]!, _pipelineLabel, variants.Parents?[first]?.Order);
            foreach (var c in definition.Combinations)
            {
                variants.Variants[c] = compiled;
                variants.Failed[c] = compiled is null;
            }

            Settle(start, Running(ArmPatches(variants.ArmsOf(first))));
        }
    }

    /// <summary>
    /// A node definition's order as it binds (<see cref="NodeSpec.Order"/>): an integer JSON number, however the tree
    /// holds it.
    /// </summary>
    internal static int? OrderOf(JsonNode? node) =>
        node is JsonObject definition && definition["order"] is JsonValue value
            ? value.TryGetValue<int>(out var order) ? order
            : value.GetValueKind() == JsonValueKind.Number && int.TryParse(value.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out order) ? order
            : null
            : null;

    /// <param name="Place">Where it compiles: its order (its parent's for a branch, after every order for a fallback), the
    /// node it is a branch of, and its own order among that node's branches.</param>
    private sealed record NodeDefinition(NodeVariants Variants, (long Order, string? BranchOf, int BranchOrder, string NodeId) Place, List<int> Combinations);

    private static void AddDistinctDefinitions(NodeVariants variants, List<NodeDefinition> timeline)
    {
        var byHash = new Dictionary<string, NodeDefinition>(StringComparer.Ordinal);
        for (var c = 0; c < variants.Definitions.Length; c++)
        {
            if (variants.Definitions[c] is not { } node || variants.Failed[c])
            {
                continue;
            }

            // A branch compiles once for each order its parent has: its place on the timeline is its parent's.
            var parent = variants.Parents?[c];
            var hash = parent is { } at ? ContentHash.Compute(node) + "@" + at.Order.ToString(CultureInfo.InvariantCulture) : ContentHash.Compute(node);
            if (!byHash.TryGetValue(hash, out var definition))
            {
                definition = new NodeDefinition(variants, variants.IsBranch
                    ? (parent?.Order ?? long.MaxValue, parent?.Id, OrderOf(node) ?? 0, variants.NodeId)
                    : (OrderOf(node) ?? long.MaxValue, null, 0, variants.NodeId), new List<int>());
                byHash[hash] = definition;
                timeline.Add(definition);
            }

            definition.Combinations.Add(c);
        }
    }

    /// <summary>
    /// The nodes <paramref name="nodeId"/> may be a branch of: what its baseline definition and every arm's patch of it
    /// name in <c>"of"</c>. Its place on the timeline is its parent's, so an arm that touches one of them is an arm that
    /// may move it.
    /// </summary>
    private SortedSet<string> ParentsNamed(string nodeId)
    {
        var parents = new SortedSet<string>(StringComparer.Ordinal);
        Add(_view.Nodes[nodeId]);
        foreach (var arm in _arms)
        {
            if (arm.Valid && arm.Patch["nodes"] is JsonObject entries && entries.TryGetPropertyValue(nodeId, out var part))
            {
                Add(part);
            }
        }

        return parents;

        void Add(JsonNode? definition)
        {
            if (ParentOf(definition) is { } parent)
            {
                parents.Add(parent);
            }
        }
    }

    /// <summary>
    /// Whether the arm may change where one of <paramref name="parents"/> is: it adds or removes the node, or patches
    /// its <c>order</c> or <c>role</c>. Any other patch of a parent leaves its branches where they are.
    /// </summary>
    private static bool MayMove(ArmPatch arm, SortedSet<string> parents)
    {
        if (parents.Count == 0 || arm.Patch["nodes"] is not JsonObject entries)
        {
            return false;
        }

        foreach (var parent in parents)
        {
            if (entries.TryGetPropertyValue(parent, out var part)
                && (part is not JsonObject patch || patch.ContainsKey("order") || patch.ContainsKey("role") || arm.AddedNodes.Contains(parent)))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ParentOf(JsonNode? definition) =>
        definition is JsonObject node && node["of"] is JsonValue of && of.TryGetValue<string>(out var parent) ? parent : null;

    private static string? RoleOf(JsonNode? definition) =>
        definition is JsonObject node && node["role"] is JsonValue role && role.TryGetValue<string>(out var r) ? r : null;

    private NodeVariants? DefineNodeVariants(string nodeId)
    {
        var pointer = "/nodes/" + JsonPointer.Escape(nodeId);
        var parents = ParentsNamed(nodeId);
        if (BuildSpace(arm => arm.TouchedNodes.Contains(nodeId) || MayMove(arm, parents), $"Node '{nodeId}'", pointer) is not { } space)
        {
            return null;
        }

        var variants = new NodeVariants
        {
            NodeId = nodeId,
            Layers = space.Layers,
            LocalArms = space.LocalArms,
            LocalIndex = space.LocalIndex,
            Radix = space.Radix,
            Definitions = new JsonObject?[space.Count],
            Variants = new CompiledNode?[space.Count],
            Failed = new bool[space.Count],
        };
        _variants[nodeId] = variants;

        var baseline = _view.Nodes[nodeId]?.DeepClone();
        string? role = null;
        var first = true;
        for (var c = 0; c < space.Count; c++)
        {
            var armsInCombination = Running(ArmPatches(variants.ArmsOf(c)));
            var definition = Merge(baseline, armsInCombination, "nodes", nodeId);
            if (definition is null)
            {
                continue;
            }

            var start = _diagnostics.Count;
            if (definition is not JsonObject node)
            {
                _diagnostics.Error("NODE_INVALID", _pipelineLabel, pointer, "A node must be an object.");
                variants.Failed[c] = true;
                Settle(start, armsInCombination);
                continue;
            }

            variants.Definitions[c] = node;
            var here = RoleOf(node) is "fallback" or "branch" ? RoleOf(node) : null;
            if (!first && !string.Equals(role, here, StringComparison.Ordinal))
            {
                _diagnostics.Error("NODE_ROLE_CHANGED", _pipelineLabel, pointer + "/role",
                    $"Experiments cannot turn '{nodeId}' between a timeline node, a fallback and a branch.", "add a new node id instead");
                variants.Failed[c] = true;
                Settle(start, armsInCombination);
                continue;
            }

            role = here;
            first = false;
            if (here == "branch" && ParentOf(node) is { } parent)
            {
                PlaceBranch(variants, c, nodeId, parent, pointer, armsInCombination);
                Settle(start, armsInCombination);
            }
        }

        variants.IsFallback = role == "fallback";
        variants.IsBranch = role == "branch";
        return variants;
    }

    /// <summary>
    /// A branch has its parent's place in each combination: the parent must be a timeline node there. A parent whose
    /// own definition does not compile reports that itself, and the branch is left out with it.
    /// </summary>
    private void PlaceBranch(NodeVariants variants, int combination, string nodeId, string parent, string pointer, List<ArmPatch> arms)
    {
        var definition = Merge(_view.Nodes[parent]?.DeepClone(), arms, "nodes", parent);
        if (definition is null)
        {
            var ids = new List<string>();
            foreach (var (id, _) in _view.Nodes)
            {
                ids.Add(id);
            }

            // The node is in the pipeline, and an arm of this combination removed it: its name is not what is wrong.
            var hint = _view.Nodes[parent] is not null
                ? $"the arm that removes '{parent}' removes its branches in the same patch (\"{nodeId}\": null); to switch the group off and keep it, give '{parent}' a 'when'"
                : NameSuggestions.DidYouMean(parent, ids) ?? "name a node of this pipeline in 'of'; an arm that adds a node adds its branches with it";
            _diagnostics.Error("BRANCH_PARENT_UNKNOWN", _pipelineLabel, pointer + "/of", $"Node '{nodeId}' is a branch of '{parent}', which does not exist.", hint);
            variants.Failed[combination] = true;
        }
        else if (RoleOf(definition) is "fallback" or "branch")
        {
            _diagnostics.Error("BRANCH_PARENT_ROLE", _pipelineLabel, pointer + "/of",
                $"Node '{nodeId}' is a branch of '{parent}', which is itself a {RoleOf(definition)}: branches have one level.",
                "name a node that has an 'order'; to group branches further, call a pipeline from a branch (PipelineSource@1)");
            variants.Failed[combination] = true;
        }
        else if (OrderOf(definition) is { } order)
        {
            (variants.Parents ??= new (string, int)?[variants.Definitions.Length])[combination] = (parent, order);
        }
        else
        {
            variants.Failed[combination] = true;
        }
    }

    /// <summary>Runs after the nodes: <c>columns_from</c> needs them.</summary>
    private void CompileTapVariants()
    {
        var taps = (JsonObject)_view.Document["log_taps"]!;
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (id, _) in taps)
        {
            ids.Add(id);
        }

        foreach (var arm in _arms)
        {
            if (arm.Valid)
            {
                ids.UnionWith(arm.TouchedTaps);
            }
        }

        foreach (var tapId in ids)
        {
            var pointer = "/log_taps/" + JsonPointer.Escape(tapId);

            // columns_from logs a model node's inputs: the tap must vary with every layer that changes that node, or a
            // treatment would serve one input contract while its training log records another.
            var models = ColumnsFromNodes(tapId, taps[tapId] as JsonObject);
            if (BuildSpace(arm => arm.TouchedTaps.Contains(tapId) || TouchesAny(arm, models), $"Tap '{tapId}'", pointer) is not { } space)
            {
                continue;
            }

            var variants = new TapVariants
            {
                TapId = tapId,
                Layers = space.Layers,
                LocalArms = space.LocalArms,
                LocalIndex = space.LocalIndex,
                Radix = space.Radix,
                Variants = new CompiledTap?[space.Count],
                Failed = new bool[space.Count],
            };
            _taps[tapId] = variants;
            var baseline = taps[tapId]?.DeepClone();
            var byHash = new Dictionary<string, (CompiledTap? Tap, bool Failed)>(StringComparer.Ordinal);
            for (var c = 0; c < space.Count; c++)
            {
                var armsInCombination = Running(ArmPatches(variants.ArmsOf(c)));
                var definition = Merge(baseline, armsInCombination, "log_taps", tapId);
                if (definition is null)
                {
                    continue;
                }

                var start = _diagnostics.Count;
                if (definition is not JsonObject tap)
                {
                    _diagnostics.Error("TAP_INVALID", _pipelineLabel, pointer, "A tap must be an object.");
                    variants.Failed[c] = true;
                    Settle(start, armsInCombination);
                    continue;
                }

                var key = ContentHash.Compute(tap);
                foreach (var model in models)
                {
                    key += "|" + model + ":" + (_variants.TryGetValue(model, out var mv) ? mv.IndexOfArms(armsInCombination) : -1);
                }

                if (!byHash.TryGetValue(key, out var compiled))
                {
                    var result = _builder.CompileTap(tapId, tap, _pipelineLabel, nodeId => ResolveVariant(nodeId, armsInCombination));
                    // A node no combination has. One that only some combinations have is judged in each
                    // (PlanBuilder.ValidateDataFlow).
                    if (result?.AttachAfter is { } after && !_variants.ContainsKey(after))
                    {
                        _diagnostics.Error("TAP_UNKNOWN_NODE", _pipelineLabel, pointer + "/attach/after", $"Tap '{tapId}' attaches after unknown node '{after}'.",
                            NameSuggestions.DidYouMean(after, _variants.Keys) ?? "attach after a node id from /nodes, or use {\"output\": true}");
                        result = null;
                    }

                    compiled = (result, result is null);
                    byHash[key] = compiled;
                }

                variants.Variants[c] = compiled.Tap;
                variants.Failed[c] = compiled.Failed;
                Settle(start, armsInCombination);
            }
        }
    }

    private SortedSet<string> ColumnsFromNodes(string tapId, JsonObject? baseline)
    {
        var nodes = new SortedSet<string>(StringComparer.Ordinal);
        Add(baseline);
        foreach (var arm in _arms)
        {
            if (arm.Valid && arm.TouchedTaps.Contains(tapId) && arm.Patch["log_taps"] is JsonObject patched)
            {
                Add(patched[tapId] as JsonObject);
            }
        }

        return nodes;

        void Add(JsonObject? tap)
        {
            if (tap?["columns_from"] is JsonValue value && value.TryGetValue<string>(out var from) && from.EndsWith(".inputs", StringComparison.Ordinal))
            {
                nodes.Add(from[..^7]);
            }
        }
    }

    private static bool TouchesAny(ArmPatch arm, SortedSet<string> nodes)
    {
        foreach (var node in nodes)
        {
            if (arm.TouchedNodes.Contains(node))
            {
                return true;
            }
        }

        return false;
    }

    private CompiledNode? ResolveVariant(string nodeId, IReadOnlyList<ArmPatch> arms) =>
        _variants.TryGetValue(nodeId, out var variants) ? variants.Variants[variants.IndexOfArms(arms)] : null;

    private LogPlan BuildLogPlan()
    {
        var slots = new List<TapSlot>();
        foreach (var (tapId, v) in _taps)
        {
            slots.Add(new TapSlot
            {
                TapId = tapId,
                TouchingLayers = v.Layers,
                LocalIndex = v.LocalIndex,
                Radix = v.Radix,
                Variants = ImmutableArray.Create(v.Variants),
            });
        }

        var groups = new CompiledFunnelGroup[_builder.FunnelGroups.Count];
        for (var i = 0; i < groups.Length; i++)
        {
            groups[i] = _builder.FunnelGroups[i];
        }

        return new LogPlan { Groups = ImmutableCollectionsMarshal.AsImmutableArray(groups), Taps = [.. slots] };
    }

    private (ImmutableArray<TimelineSlot> Timeline, Dictionary<string, TimelineSlot> Fallbacks) BuildSlots()
    {
        var timeline = new List<TimelineSlot>();
        var fallbacks = new Dictionary<string, TimelineSlot>(StringComparer.Ordinal);
        foreach (var (nodeId, v) in _variants)
        {
            if (v.IsFallback)
            {
                fallbacks[nodeId] = NewSlot(v, 0, ImmutableArray.Create(v.Variants));
                continue;
            }

            // One position for each place the node has in some combination: its order, and for a branch its parent too.
            var places = new SortedSet<(int Order, string? BranchOf)>();
            foreach (var node in v.Variants)
            {
                if (node?.Order is { } order)
                {
                    places.Add((order, node.BranchOf));
                }
            }

            foreach (var (order, branchOf) in places)
            {
                var selected = new CompiledNode?[v.Variants.Length];
                for (var i = 0; i < selected.Length; i++)
                {
                    selected[i] = v.Variants[i] is { } node && node.Order == order && string.Equals(node.BranchOf, branchOf, StringComparison.Ordinal) ? node : null;
                }

                timeline.Add(NewSlot(v, order, ImmutableCollectionsMarshal.AsImmutableArray(selected), branchOf));
            }
        }

        timeline.Sort(TimelineSlot.Compare);
        return ([.. timeline], fallbacks);
    }

    private static TimelineSlot NewSlot(NodeVariants v, int order, ImmutableArray<CompiledNode?> variants, string? branchOf = null) => new()
    {
        Order = order,
        NodeId = v.NodeId,
        BranchOf = branchOf,
        TouchingLayers = v.Layers,
        LocalIndex = v.LocalIndex,
        Radix = v.Radix,
        Variants = variants,
    };

    private void AssignTriggerSites(
        ImmutableArray<TimelineSlot> timeline, Dictionary<string, TimelineSlot> fallbacks, OutputPlan? output, Dictionary<int, SortedSet<int>> leafExperiments)
    {
        foreach (var slot in timeline)
        {
            AssignSite(slot);
        }

        foreach (var (_, slot) in fallbacks)
        {
            AssignSite(slot);
        }

        foreach (var node in _builder.Nodes)
        {
            node.ParamExperiments = ExperimentsReading(node.ReadParams, leafExperiments);
            node.WhereParamExperiments = ExperimentsReading(node.WhereParams, leafExperiments);
        }

        if (output is not null)
        {
            var reads = new List<int> { output.Limit.Id };
            foreach (var expression in output.Expressions())
            {
                foreach (var symbol in expression.Reads)
                {
                    if (symbol.Kind == SymbolKind.Param)
                    {
                        reads.Add(symbol.Id);
                    }
                }
            }

            output.ParamExperiments = ExperimentsReading(reads, leafExperiments);
        }
    }

    private static ImmutableArray<int> ExperimentsReading(IReadOnlyList<int> leaves, Dictionary<int, SortedSet<int>> leafExperiments)
    {
        SortedSet<int>? result = null;
        foreach (var leaf in leaves)
        {
            if (leafExperiments.TryGetValue(leaf, out var set))
            {
                (result ??= new SortedSet<int>()).UnionWith(set);
            }
        }

        return result is null ? [] : ImmutableCollectionsMarshal.AsImmutableArray(ToArray(result));
    }

    /// <summary>
    /// The experiments whose site includes a position: those with an arm that modifies, adds, removes or
    /// moves the node here. Whether reaching it triggers one is decided per request from its arms' nodes
    /// (<see cref="TimelineSlot.SelectWith"/>), since the other layers' arms of the request decide which node each arm has.
    /// </summary>
    private void AssignSite(TimelineSlot slot)
    {
        // A branch's variants also follow the arms that touch its parent; those are the parent's site.
        var experiments = new SortedSet<int>();
        foreach (var arms in _variants[slot.NodeId].LocalArms)
        {
            foreach (var arm in arms)
            {
                if (_arms[arm].TouchedNodes.Contains(slot.NodeId))
                {
                    experiments.Add(_arms[arm].ExperimentIndex);
                }
            }
        }

        slot.SiteExperiments = [.. experiments];
    }

    private RequestArms OnlyArm(int armIndex)
    {
        var byLayer = new int[_layers.Count];
        Array.Fill(byLayer, -1);
        byLayer[_arms[armIndex].LayerIndex] = armIndex;
        return new RequestArms(byLayer);
    }

    private int[] Running(int[] combination)
    {
        if (_yields.IsEmpty)
        {
            return combination;
        }

        var yielded = new List<int>();
        _yields.Resolve(new RequestArms(combination), yielded);
        if (yielded.Count == 0)
        {
            return combination;
        }

        var running = (int[])combination.Clone();
        foreach (var arm in yielded)
        {
            running[_arms[arm].LayerIndex] = -1;
        }

        return running;
    }

    private List<ArmPatch> Running(List<ArmPatch> arms)
    {
        if (_yields.IsEmpty || arms.Count < 2)
        {
            return arms;
        }

        var combination = NewCombination();
        foreach (var arm in arms)
        {
            combination[arm.LayerIndex] = arm.Index;
        }

        var yielded = new List<int>();
        _yields.Resolve(new RequestArms(combination), yielded);
        if (yielded.Count == 0)
        {
            return arms;
        }

        var running = new List<ArmPatch>(arms.Count);
        foreach (var arm in arms)
        {
            if (!yielded.Contains(arm.Index))
            {
                running.Add(arm);
            }
        }

        return running;
    }

    private List<ArmPatch> ArmPatches(List<int> indices)
    {
        var list = new List<ArmPatch>(indices.Count);
        foreach (var i in indices)
        {
            list.Add(_arms[i]);
        }

        return list;
    }

    private void Settle(int start, IReadOnlyList<ArmPatch> arms)
    {
        if (_diagnostics.Count == start)
        {
            return;
        }

        foreach (var d in _diagnostics.RemoveFrom(start))
        {
            Report(d, arms);
        }
    }

    /// <summary>
    /// Reports a diagnostic once per root cause. The dedupe key is (owning arm, code, view pointer, message), so the
    /// same baseline problem seen again under arm combinations, or an arm's problem found by both the unified and the
    /// per-arm reference compile, is reported once.
    /// </summary>
    private void Report(ConfigDiagnostic d, IReadOnlyList<ArmPatch> arms)
    {
        if (d.Code == "NAME_NOT_DECLARED" && arms.Count == 1)
        {
            _undeclared.Add((d.Pointer, arms[0]));
        }

        var (key, final) = Attribute(d, arms);
        if (_reported.Add(key))
        {
            _diagnostics.Add(final);
        }
    }

    /// <summary>The diagnostic as reported (in the file of the arm it is about, or the pipeline's with the arms it was
    /// found with) and its dedupe key.</summary>
    private (string Key, ConfigDiagnostic Final) Attribute(ConfigDiagnostic d, IReadOnlyList<ArmPatch> arms)
    {
        var owner = string.Empty;
        var viewPointer = d.Pointer;
        var final = d;
        if (d.Artifact.StartsWith("experiment:", StringComparison.Ordinal))
        {
            owner = d.Artifact;
            foreach (var arm in _arms)
            {
                if (d.Artifact == arm.Artifact && (d.Pointer == arm.PointerPrefix || d.Pointer.StartsWith(arm.PointerPrefix + "/", StringComparison.Ordinal)))
                {
                    owner = arm.Id;
                    viewPointer = d.Pointer[arm.PointerPrefix.Length..];
                    break;
                }
            }
        }
        else if (arms.Count > 0)
        {
            ArmPatch? match = null;
            var matches = 0;
            foreach (var arm in arms)
            {
                if (arm.Relates(d.Pointer))
                {
                    match = arm;
                    matches++;
                }
            }

            var ids = new List<string>();
            foreach (var arm in arms)
            {
                if (matches != 1 || arm != match)
                {
                    ids.Add(arm.Id);
                }
            }

            if (matches == 1)
            {
                owner = match!.Id;
                var together = ids.Count == 0 ? string.Empty : $" (together with {string.Join(", ", ids)})";
                final = d with
                {
                    Artifact = match.Artifact, Pointer = match.PointerPrefix + d.Pointer, Message = d.Message + together,
                    Brief = d.Brief is null ? null : d.Brief + together,
                };
            }
            else
            {
                final = d with { Artifact = $"{d.Artifact} with {string.Join(" + ", ids)}" };
            }
        }

        return (owner + "\n" + d.Code + "\n" + viewPointer + "\n" + d.Message, final);
    }

    private void SettleAdditions(int start)
    {
        if (_diagnostics.Count == start)
        {
            return;
        }

        foreach (var d in _diagnostics.RemoveFrom(start))
        {
            ArmPatch? arm = null;
            if (JsonPointer.TryParse(d.Pointer, out var pointer) && pointer.Depth >= 2
                && _additions.TryGetValue(pointer.Tokens[0], out var entries) && entries.TryGetValue(pointer.Tokens[1], out var added))
            {
                arm = added.Arm;
            }

            Report(arm is null ? d : d with { Artifact = arm.Artifact, Pointer = arm.PointerPrefix + d.Pointer }, Array.Empty<ArmPatch>());
        }
    }

    /// <summary>
    /// The arm to report the subject of a rule in when the pipeline does not have it: one whose patch adds the node, tap or
    /// column <paramref name="pointer"/> is in, and of those one that writes that location.
    /// </summary>
    private ArmPatch? SubjectAddedBy(string pointer)
    {
        if (!JsonPointer.TryParse(pointer, out var parsed))
        {
            return null;
        }

        ArmPatch? adding = null;
        foreach (var arm in _arms)
        {
            foreach (var op in arm.Footprint)
            {
                if (arm.Valid && op.Kind == PatchOpKind.Add && op.Path.IsPrefixOf(parsed))
                {
                    if (parsed.TryEvaluate(arm.Patch, out _))
                    {
                        return arm;
                    }

                    adding ??= arm;
                }
            }
        }

        return adding;
    }

    private ImmutableArray<LayerInfo> LayerInfos()
    {
        var layers = new LayerInfo[_layers.Count];
        for (var i = 0; i < layers.Length; i++)
        {
            layers[i] = new LayerInfo(i, _layers[i]);
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(layers);
    }

    private ImmutableArray<ExperimentInfo> ExperimentInfos()
    {
        var experiments = new ExperimentInfo[_experiments.Count];
        for (var i = 0; i < experiments.Length; i++)
        {
            var (id, layer, arms) = _experiments[i];
            experiments[i] = new ExperimentInfo(i, id, layer, arms) { YieldsTo = _yields.YieldsOf(i) };
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(experiments);
    }

    private ImmutableArray<ArmInfo> ArmInfos()
    {
        var arms = new ArmInfo[_arms.Count];
        foreach (var arm in _arms)
        {
            arms[arm.Index] = new ArmInfo(arm.Index, arm.Id, arm.ArmName, arm.ExperimentIndex, arm.LayerIndex);
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(arms);
    }

    private List<NodeVariantReport> NodeReports()
    {
        var reports = new List<NodeVariantReport>();
        foreach (var (nodeId, v) in _variants)
        {
            var layers = new List<string>();
            foreach (var layer in v.Layers)
            {
                layers.Add(_layers[layer]);
            }

            var distinct = new HashSet<CompiledNode>(ReferenceEqualityComparer.Instance);
            var orders = new SortedSet<int>();
            foreach (var node in v.Variants)
            {
                if (node is not null)
                {
                    distinct.Add(node);
                    if (node.Order is { } order)
                    {
                        orders.Add(order);
                    }
                }
            }

            reports.Add(new NodeVariantReport(nodeId, layers, v.Variants.Length, distinct.Count, ToArray(orders)));
        }

        return reports;
    }

    private List<ArmReport> ArmReports()
    {
        var reports = new List<ArmReport>();
        foreach (var arm in _arms)
        {
            var paths = new List<string>();
            foreach (var op in arm.Footprint)
            {
                paths.Add(op.ToString());
            }

            var leaves = new List<string>();
            foreach (var ov in arm.ParamOverrides)
            {
                leaves.Add(ov.Leaf);
            }

            var owners = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var (prefix, teams) in _request.Policy.Owners)
            {
                if (arm.Relates(prefix))
                {
                    owners.UnionWith(teams);
                }
            }

            reports.Add(new ArmReport(arm.Id, _layers[arm.LayerIndex], paths, leaves, new List<string>(arm.TouchedNodes), new List<string>(owners)));
        }

        return reports;
    }

    private static int[] ToArray(SortedSet<int> set)
    {
        var array = new int[set.Count];
        set.CopyTo(array);
        return array;
    }
}
