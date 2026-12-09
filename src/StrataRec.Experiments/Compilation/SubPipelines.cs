using System.Collections.Frozen;
using System.Text.Json.Nodes;
using StrataRec.Artifacts.Json;
using StrataRec.Artifacts.Model;
using StrataRec.Pipeline.Operators;
using StrataRec.Pipeline.Planning;

namespace StrataRec.Experiments.Compilation;

/// <summary>
/// Compiles a pipeline with sub-pipelines (<see cref="PipelineArtifact.Pipelines"/>): each sub-pipeline as a pipeline of
/// its own sections and its pipeline's shared ones, with the experiments' arms cut to what reaches it, then the pipeline,
/// whose calls of them are checked against what they compiled to. What a sub-pipeline's compile reports is moved to
/// where its document has it, and reported once.
/// </summary>
internal sealed class SubPipelines : IPipelineDirectory
{
    private static readonly string[] OwnSections = [.. ExperimentArtifact.SubPipelineSections];

    /// <summary>What it shares with its pipeline: an arm's patch of these reaches it too.</summary>
    private static readonly string[] SharedSections = ["params", "param_schema", "funnel_groups", .. ExperimentArtifact.CatalogSections];

    /// <summary>Warnings that a compile gives for what it alone does not use: the document's when none of its compiles uses it.</summary>
    private static readonly string[] Unused = ["YIELD_UNUSED", "INTERACTION_REVIEW_UNUSED"];

    private readonly PlanCompileRequest _document;
    private readonly PlanEnvironment _environment;
    private readonly IPlanBindings _bindings;
    private readonly IReadOnlyList<string>? _merged;
    private readonly string _artifact;
    private readonly Dictionary<string, SubPipelineArtifact> _declared;
    private readonly SortedDictionary<string, PlanCompilation> _compiled = new(StringComparer.Ordinal);
    private readonly List<string> _compiling = [];

    private SubPipelines(PlanCompileRequest document, PlanEnvironment environment, IPlanBindings bindings, IReadOnlyList<string>? merged)
    {
        _document = document;
        _environment = environment;
        _bindings = bindings;
        _merged = merged;
        _artifact = "pipeline:" + document.Pipeline.PipelineId;
        _declared = document.Pipeline.Pipelines ?? [];
    }

    /// <summary>
    /// Whether <paramref name="request"/> is compiled here: its pipeline has sub-pipelines, or an arm patches some (an
    /// empty patch of none, <c>"pipelines": {}</c>, does not).
    /// </summary>
    public static bool Apply(PlanCompileRequest request)
    {
        if (request.SubPipeline is null && request.Pipeline.Pipelines is { Count: > 0 })
        {
            return true;
        }

        foreach (var placement in request.Experiments)
        {
            foreach (var (_, patch) in placement.Experiment.Arms)
            {
                if (patch.TryGetPropertyValue("pipelines", out var patched) && patched is not JsonObject { Count: 0 })
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <param name="merged">For <see cref="PlanCompiler.CompileMerged"/>: the arms whose patches each compile applies, with no
    /// experiments; null compiles the experiments.</param>
    public static PlanCompilation Compile(PlanCompileRequest request, PlanEnvironment environment, IPlanBindings bindings, IReadOnlyList<string>? merged = null)
    {
        var subs = new SubPipelines(request, environment, bindings, merged);
        var checks = new DiagnosticBag();
        subs.Check(checks);
        foreach (var name in subs.SortedNames())
        {
            subs.Find(name, request.Pipeline.PipelineId, environment);
        }

        Dictionary<string, ExecutionPlan>? plans = [];
        foreach (var (name, compilation) in subs._compiled)
        {
            if (compilation.Plan is { } plan && plans is not null)
            {
                plans[name] = plan;
            }
            else
            {
                plans = null;
            }
        }

        var owner = Request(request, Project(request.Experiments, null), request.Pipeline, request.Policy, null, subs,
            plans?.ToFrozenDictionary(StringComparer.Ordinal));
        var compiled = subs.Run(owner);
        if (compiled.Plan is { } built && plans is not null && merged is null) // one combination does not tell what the document calls
        {
            subs.CheckCalled(built, checks);
        }

        return subs.Merge(checks, compiled);
    }

    /// <summary>
    /// A sub-pipeline no node calls, in any variant, of the pipeline or of a sub-pipeline it calls, is a warning: the
    /// plan has only those it calls (<see cref="ExecutionPlan.SubPipelines"/>).
    /// </summary>
    private void CheckCalled(ExecutionPlan plan, DiagnosticBag diagnostics)
    {
        foreach (var name in SortedNames())
        {
            if (!plan.SubPipelines.ContainsKey(name))
            {
                diagnostics.Warning("SUB_PIPELINE_UNUSED", _artifact, "/pipelines/" + JsonPointer.Escape(name),
                    $"No node of pipeline '{_document.Pipeline.PipelineId}' calls sub-pipeline '{name}'.", $"call it from a node (\"pipeline\": \"{name}\"), or remove it");
            }
        }
    }

    public PipelineLookup Find(string pipelineId, string caller, PlanEnvironment environment)
    {
        if (!_declared.TryGetValue(pipelineId, out var body))
        {
            return _document.Pipelines?.Find(pipelineId, caller, environment) ?? new PipelineLookup(PipelineLookupStatus.Unchecked);
        }

        var at = _compiling.IndexOf(pipelineId);
        if (at >= 0)
        {
            return new PipelineLookup(PipelineLookupStatus.Cycle, Detail: string.Join(" → ", _compiling[at..]) + " → " + pipelineId, SubPipeline: true);
        }

        if (!_compiled.TryGetValue(pipelineId, out var compilation))
        {
            _compiling.Add(pipelineId);
            try
            {
                compilation = CompileBody(pipelineId, body);
            }
            finally
            {
                _compiling.RemoveAt(_compiling.Count - 1);
            }

            _compiled[pipelineId] = compilation;
        }

        return compilation.Plan is { } plan
            ? new PipelineLookup(PipelineLookupStatus.Known, PipelineInterface.Of(plan), SubPipeline: true)
            : new PipelineLookup(PipelineLookupStatus.Failed, SubPipeline: true);
    }

    private List<string> SortedNames()
    {
        var names = new List<string>(_declared.Keys);
        names.Sort(StringComparer.Ordinal);
        return names;
    }

    /// <summary>
    /// What the document says of its sub-pipelines that no compile of one of them sees: their names, the names of the
    /// pipeline's taps (a sub-pipeline's log as <c>&lt;name&gt;/&lt;tap&gt;</c>), and what the arms patch.
    /// </summary>
    private void Check(DiagnosticBag diagnostics)
    {
        foreach (var name in SortedNames())
        {
            if (!ArmAnalyzer.IsValidId(name))
            {
                diagnostics.Error("BAD_ID", _artifact, "/pipelines/" + JsonPointer.Escape(name), $"'{name}' is not a valid sub-pipeline name.",
                    "names start with a letter or '_' and contain letters, digits, '_', '.' or '-'");
            }
        }

        if (_declared.Count > 0)
        {
            foreach (var (tap, _) in _document.Pipeline.LogTaps)
            {
                TapName(tap, _artifact, "/log_taps/" + JsonPointer.Escape(tap));
            }
        }

        foreach (var placement in _document.Experiments)
        {
            var e = placement.Experiment;
            foreach (var (arm, patch) in e.Arms)
            {
                if (_merged is not null && !Contains(_merged, e.ExperimentId + "/" + arm))
                {
                    continue; // a merged compile applies the arms it is given, and checks those
                }

                if (_declared.Count > 0 && patch["log_taps"] is JsonObject taps)
                {
                    foreach (var (tap, value) in taps)
                    {
                        if (value is not null && !_document.Pipeline.LogTaps.ContainsKey(tap))
                        {
                            TapName(tap, "experiment:" + e.ExperimentId, "/arms/" + JsonPointer.Escape(arm) + "/log_taps/" + JsonPointer.Escape(tap));
                        }
                    }
                }

                if (!patch.TryGetPropertyValue("pipelines", out var node))
                {
                    continue;
                }

                var artifact = "experiment:" + e.ExperimentId;
                var at = "/arms/" + JsonPointer.Escape(arm) + "/pipelines";
                if (node is not JsonObject named)
                {
                    diagnostics.Error("SUB_PIPELINE_PATCH", artifact, at, "An arm patches sub-pipelines by name: 'pipelines' is an object.",
                        "write { \"<sub-pipeline>\": { \"nodes\": { ... } } }");
                    continue;
                }

                foreach (var (name, value) in named)
                {
                    var under = at + "/" + JsonPointer.Escape(name);
                    if (!_declared.ContainsKey(name))
                    {
                        diagnostics.Error("SUB_PIPELINE_UNKNOWN", artifact, under, $"Pipeline '{_document.Pipeline.PipelineId}' has no sub-pipeline '{name}'.",
                            NameSuggestions.DidYouMean(name, _declared.Keys) ?? "declare it under 'pipelines' of the pipeline: an arm patches sub-pipelines, it does not add them");
                    }
                    else if (value is not JsonObject sections)
                    {
                        diagnostics.Error("SUB_PIPELINE_PATCH", artifact, under, $"An arm patches sub-pipeline '{name}'; it does not delete or replace it.",
                            "patch its columns, request_columns, nodes or log_taps");
                    }
                    else
                    {
                        foreach (var (section, _) in sections)
                        {
                            if (Array.IndexOf(OwnSections, section) < 0)
                            {
                                diagnostics.Error("SUB_PIPELINE_PATCH", artifact, under + "/" + JsonPointer.Escape(section),
                                    $"'{section}' of sub-pipeline '{name}' is not patched by experiments.",
                                    "patch its columns, request_columns, nodes or log_taps; its request_schema, entity_key_type and output are what its callers rely on");
                            }
                        }
                    }
                }
            }
        }

        static bool Contains(IReadOnlyList<string> ids, string id)
        {
            foreach (var each in ids)
            {
                if (each == id)
                {
                    return true;
                }
            }

            return false;
        }

        void TapName(string tap, string artifact, string at)
        {
            if (tap.Contains('/', StringComparison.Ordinal))
            {
                diagnostics.Error("SUB_PIPELINE_TAP", artifact, at, $"Tap '{tap}' has a '/', which the logs of pipeline '{_document.Pipeline.PipelineId}' use for the taps of its sub-pipelines ('<sub-pipeline>/<tap>').",
                    "name it without '/'");
            }
        }
    }

    private PlanCompilation CompileBody(string name, SubPipelineArtifact body)
    {
        var owner = _document.Pipeline;
        var checks = new DiagnosticBag();
        var inputs = new Dictionary<string, RequestFieldSpec>(owner.RequestSchema);
        foreach (var (input, spec) in body.RequestSchema)
        {
            if (!inputs.TryAdd(input, spec))
            {
                checks.Error("SUB_PIPELINE_INPUT", _artifact, "/pipelines/" + JsonPointer.Escape(name) + "/request_schema/" + JsonPointer.Escape(input),
                    $"'{input}' is an input of pipeline '{owner.PipelineId}', which sub-pipeline '{name}' reads without declaring it.", "remove it here");
            }
        }

        var pipeline = new PipelineArtifact
        {
            PipelineId = owner.PipelineId,
            Description = body.Description,
            EntityKeyType = body.EntityKeyType ?? owner.EntityKeyType,
            RequestSchema = inputs,
            Columns = body.Columns,
            RequestColumns = body.RequestColumns,
            ParamSchema = owner.ParamSchema,
            Params = owner.Params,
            Nodes = body.Nodes,
            FunnelGroups = owner.FunnelGroups,
            LogTaps = body.LogTaps,
            Output = body.Output,
        };
        var request = Request(_document, Project(_document.Experiments, name), pipeline, Policy(name), name, this);
        var compilation = Run(request);
        var moved = new List<ConfigDiagnostic>(checks.Items);
        foreach (var d in compilation.Diagnostics)
        {
            moved.Add(Move(d, name, body));
        }

        return new PlanCompilation
        {
            Plan = checks.HasErrors ? null : compilation.Plan,
            Diagnostics = moved,
            Requires = compilation.Requires,
            Report = Move(compilation.Report, name, body),
        };
    }

    private PlanCompilation Run(PlanCompileRequest request) => _merged is null
        ? new UnifiedCompilation(request, _environment, PatchableView.Create(request.Pipeline, request.Catalog), new DiagnosticBag(), buildPlan: true, _bindings).Run()
        : PlanCompiler.Merged(request, _merged, _environment, _bindings, configOverride: null);

    private static PlanCompileRequest Request(
        PlanCompileRequest document, IReadOnlyList<ExperimentPlacement> experiments, PipelineArtifact pipeline, PolicyArtifact policy, string? subPipeline,
        IPipelineDirectory pipelines, FrozenDictionary<string, ExecutionPlan>? plans = null) => new()
    {
        Pipeline = pipeline,
        Catalog = document.Catalog,
        Bindings = document.Bindings,
        Tables = document.Tables,
        Pipelines = pipelines,
        Policy = policy,
        Experiments = experiments,
        ManifestId = document.ManifestId,
        ArtifactIds = document.ArtifactIds,
        ValidateArmsIndependently = document.ValidateArmsIndependently,
        MaxCombinationsPerNode = document.MaxCombinationsPerNode,
        MaxCombinationsChecked = document.MaxCombinationsChecked,
        Today = document.Today,
        SubPipeline = subPipeline,
        SubPipelinePlans = plans,
    };

    /// <summary>The experiments with each arm cut to what reaches <paramref name="name"/>, or to the pipeline's own sections for null.</summary>
    private static List<ExperimentPlacement> Project(IReadOnlyList<ExperimentPlacement> placements, string? name)
    {
        var projected = new List<ExperimentPlacement>(placements.Count);
        foreach (var placement in placements)
        {
            var e = placement.Experiment;
            var arms = new Dictionary<string, JsonObject>(e.Arms.Count, StringComparer.Ordinal);
            foreach (var (arm, patch) in e.Arms)
            {
                var cut = new JsonObject();
                foreach (var (section, value) in patch)
                {
                    if (section == "pipelines")
                    {
                        if (name is not null && value is JsonObject named && named[name] is JsonObject own)
                        {
                            foreach (var (part, patched) in own)
                            {
                                if (Array.IndexOf(OwnSections, part) >= 0)
                                {
                                    cut[part] = patched?.DeepClone();
                                }
                            }
                        }
                    }
                    else if (name is null || Array.IndexOf(SharedSections, section) >= 0)
                    {
                        cut[section] = value?.DeepClone();
                    }
                }

                arms[arm] = cut;
            }

            projected.Add(placement with
            {
                Experiment = new ExperimentArtifact
                {
                    ExperimentId = e.ExperimentId,
                    PipelineId = e.PipelineId,
                    Owner = e.Owner,
                    Description = e.Description,
                    ExpiresAt = e.ExpiresAt,
                    Arms = arms,
                    ReviewedInteractions = e.ReviewedInteractions,
                },
            });
        }

        return projected;
    }

    /// <summary>
    /// The owners of what reaches sub-pipeline <paramref name="name"/>, at its paths: an owner of the sub-pipeline (or of
    /// all of them) owns its own sections, not the shared ones its compile also sees at its root.
    /// </summary>
    private PolicyArtifact Policy(string name)
    {
        var owners = new Dictionary<JsonPointer, List<string>>();
        foreach (var (prefix, teams) in _document.Policy.Owners)
        {
            var tokens = prefix.Tokens;
            if (tokens.IsEmpty || Array.IndexOf(SharedSections, tokens[0]) >= 0)
            {
                Add(prefix, teams);
            }
            else if (tokens[0] == "pipelines" && tokens.Length > 2 && tokens[1] == name)
            {
                Add(JsonPointer.Create(tokens[2..]), teams);
            }
            else if (tokens[0] == "pipelines" && (tokens.Length == 1 || tokens[1] == name))
            {
                foreach (var section in OwnSections)
                {
                    Add(JsonPointer.Create(section), teams);
                }
            }
        }

        return new PolicyArtifact { Owners = owners };

        void Add(JsonPointer at, List<string> teams)
        {
            if (!owners.TryGetValue(at, out var all))
            {
                owners[at] = all = new List<string>();
            }

            all.AddRange(teams);
        }
    }

    /// <summary>Where a sub-pipeline's compile found <paramref name="d"/> in its document: its own sections are under <c>pipelines.&lt;name&gt;</c>.</summary>
    private ConfigDiagnostic Move(ConfigDiagnostic d, string name, SubPipelineArtifact body)
    {
        if (d.Artifact == _artifact || d.Artifact.StartsWith(_artifact + " with ", StringComparison.Ordinal)) // one in some arms' combination
        {
            return d with { Pointer = Within(d.Pointer, name, body) };
        }

        if (d.Artifact.StartsWith("experiment:", StringComparison.Ordinal) && d.Pointer.StartsWith("/arms/", StringComparison.Ordinal))
        {
            var end = d.Pointer.IndexOf('/', "/arms/".Length);
            return end < 0 ? d : d with { Pointer = d.Pointer[..end] + Within(d.Pointer[end..], name, body) };
        }

        return d;
    }

    private static string Within(string pointer, string name, SubPipelineArtifact body)
    {
        if (!JsonPointer.TryParse(pointer, out var parsed))
        {
            return pointer;
        }

        var tokens = parsed.Tokens;
        if (!tokens.IsEmpty && (Array.IndexOf(SharedSections, tokens[0]) >= 0
            || (tokens[0] == "request_schema" && tokens.Length > 1 && !body.RequestSchema.ContainsKey(tokens[1]))
            || (tokens[0] == "entity_key_type" && body.EntityKeyType is null)))
        {
            return pointer; // the pipeline's, which the sub-pipeline has as its own
        }

        return "/pipelines/" + JsonPointer.Escape(name) + pointer;
    }

    private PlanReport Move(PlanReport report, string name, SubPipelineArtifact body)
    {
        var nodes = new List<NodeVariantReport>(report.Nodes.Count);
        foreach (var node in report.Nodes)
        {
            nodes.Add(node with { NodeId = name + "/" + node.NodeId });
        }

        var arms = new List<ArmReport>(report.Arms.Count);
        foreach (var arm in report.Arms)
        {
            var paths = new List<string>(arm.Paths.Count);
            foreach (var path in arm.Paths)
            {
                paths.Add(MoveText(path, name, body));
            }

            var touched = new List<string>(arm.Nodes.Count);
            foreach (var node in arm.Nodes)
            {
                touched.Add(name + "/" + node);
            }

            arms.Add(arm with { Paths = paths, Nodes = touched });
        }

        var yields = new List<YieldReport>(report.Yields.Count);
        foreach (var y in report.Yields)
        {
            var resolves = new List<string>(y.Resolves.Count);
            foreach (var text in y.Resolves)
            {
                resolves.Add(MoveText(text, name, body));
            }

            yields.Add(y with { Resolves = resolves });
        }

        return new PlanReport
        {
            Nodes = nodes,
            Arms = arms,
            CombinationsChecked = report.CombinationsChecked,
            CombinationCheckExhaustive = report.CombinationCheckExhaustive,
            Yields = yields,
        };
    }

    /// <summary>
    /// A report's text with pointers in it (<c>add /nodes/x</c>, <c>PATCH_CONFLICT /nodes/x / /nodes/x/config/ids</c>), each
    /// moved: a word that starts with '/' and is more than the '/'.
    /// </summary>
    private static string MoveText(string text, string name, SubPipelineArtifact body)
    {
        var words = text.Split(' ');
        for (var i = 0; i < words.Length; i++)
        {
            if (words[i].Length > 1 && words[i][0] == '/')
            {
                words[i] = Within(words[i], name, body);
            }
        }

        return string.Join(' ', words);
    }

    private PlanCompilation Merge(DiagnosticBag checks, PlanCompilation owner)
    {
        var compilations = new List<PlanCompilation>(_compiled.Count + 1) { owner };
        compilations.AddRange(_compiled.Values);

        // A warning of what one compile does not use is the document's when every compile gives it.
        var unused = new Dictionary<ConfigDiagnostic, int>();
        foreach (var compilation in compilations)
        {
            var seen = new HashSet<ConfigDiagnostic>();
            foreach (var d in compilation.Diagnostics)
            {
                if (Array.IndexOf(Unused, d.Code) >= 0 && seen.Add(d))
                {
                    unused[d] = unused.GetValueOrDefault(d) + 1;
                }
            }
        }

        var diagnostics = new DiagnosticBag();
        var reported = new HashSet<ConfigDiagnostic>();
        foreach (var d in checks.Items)
        {
            Report(d);
        }

        var requires = new SortedSet<string>(StringComparer.Ordinal);
        var arms = new Dictionary<string, (ArmReport Report, SortedSet<string> Paths, SortedSet<string> Leaves, SortedSet<string> Nodes, SortedSet<string> Owners)>(StringComparer.Ordinal);
        var yields = new Dictionary<(string, string), SortedSet<string>>();
        var nodes = new List<NodeVariantReport>();
        var combinations = 0;
        var exhaustive = true;
        foreach (var compilation in compilations)
        {
            foreach (var d in compilation.Diagnostics)
            {
                if (Array.IndexOf(Unused, d.Code) < 0 || unused[d] == compilations.Count)
                {
                    Report(d);
                }
            }

            requires.UnionWith(compilation.Requires);
            nodes.AddRange(compilation.Report.Nodes);
            combinations += compilation.Report.CombinationsChecked;
            exhaustive &= compilation.Report.CombinationCheckExhaustive;
            foreach (var arm in compilation.Report.Arms)
            {
                if (!arms.TryGetValue(arm.Id, out var merged))
                {
                    arms[arm.Id] = merged = (arm, new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal));
                }

                merged.Paths.UnionWith(arm.Paths);
                merged.Leaves.UnionWith(arm.ParamLeaves);
                merged.Nodes.UnionWith(arm.Nodes);
                merged.Owners.UnionWith(arm.Owners);
            }

            foreach (var y in compilation.Report.Yields)
            {
                if (!yields.TryGetValue((y.Experiment, y.To), out var resolves))
                {
                    yields[(y.Experiment, y.To)] = resolves = new SortedSet<string>(StringComparer.Ordinal);
                }

                resolves.UnionWith(y.Resolves);
            }
        }

        var armReports = new List<ArmReport>(arms.Count);
        foreach (var arm in owner.Report.Arms)
        {
            var (report, paths, leaves, touched, owners) = arms[arm.Id];
            armReports.Add(report with { Paths = [.. paths], ParamLeaves = [.. leaves], Nodes = [.. touched], Owners = [.. owners] });
        }

        var yieldReports = new List<YieldReport>(yields.Count);
        foreach (var y in owner.Report.Yields)
        {
            yieldReports.Add(y with { Resolves = [.. yields[(y.Experiment, y.To)]] });
        }

        return new PlanCompilation
        {
            Plan = diagnostics.HasErrors ? null : owner.Plan,
            Diagnostics = diagnostics.Items,
            Requires = [.. requires],
            Report = new PlanReport { Nodes = nodes, Arms = armReports, CombinationsChecked = combinations, CombinationCheckExhaustive = exhaustive, Yields = yieldReports },
        };

        void Report(ConfigDiagnostic d)
        {
            if (reported.Add(d))
            {
                diagnostics.Add(d);
            }
        }
    }
}
