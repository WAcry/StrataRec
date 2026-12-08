using System.Text.Json.Nodes;
using StrataRec.Artifacts.Model;
using StrataRec.Experiments.Compilation;
using StrataRec.Pipeline.Operators;
using StrataRec.Pipeline.Planning;
using static StrataRec.IntegrationTests.GeneratedExperimentTests;

namespace StrataRec.IntegrationTests;

/// <summary>
/// The oracle of <see cref="GeneratedExperimentTests"/> past the limit, on the rules a scope is searched for, not
/// enumerated: what a reader, a tap, the output or a later row source needs of a column's writers, of the row sources
/// and of the fetches before it. Compiles only.
/// </summary>
public sealed class GeneratedDataFlowTests
{
    /// <summary>600 configs; set <c>STRATAREC_GENERATED_SEEDS</c> to run more.</summary>
    public static TheoryData<int> Seeds =>
        new(Enumerable.Range(0, int.TryParse(Environment.GetEnvironmentVariable("STRATAREC_GENERATED_SEEDS"), out var seeds) ? seeds : 600));

    [Theory]
    [MemberData(nameof(Seeds))]
    public void PastTheLimit_TheUnifiedPlan_AcceptsWhatEveryCombinationAccepts(int seed)
    {
        var host = HomeFeedTestHost.Load();
        var environment = new PlanEnvironment
        {
            BaseDirectory = host.Root, Operators = OperatorRegistry.CreateDefault().Add(new UnwrittenAndUncommittedDataTests.RowsFactory()),
        };
        var (request, layers, description) = Generate(seed, host.Request, environment);

        AcceptsWhatEveryCombinationAccepts(request, Combinations(layers), environment, description);
    }

    private static readonly string[] FlowNodes = ["p1", "p2", "p3", "w1", "w2", "w3", "w4", "s1", "s2", "r1", "r2", "n1", "n2", "n3", "q1", "f1", "f2", "f3"];

    private static readonly string[] FlowFallbacks = ["fb_w", "fb_wk", "fb_s", "fb_e", "fb_n", "fb_nk"];

    private static readonly string[] FlowTaps = ["t1", "t2"];

    private const string ReadsFeature = "(col.item.category ?? '') != 'none'";

    /// <summary>Only its own nodes: writers of a flow column, a request column and a candidate feature (w, n, f), row
    /// sources (s), readers (r, q), parents a writer may be a branch of (p), fallbacks (fb) and taps; an experiment patches nodes of its own. Two seeds in three
    /// plant what random arms seldom make (<see cref="Plant"/>): a rule only the arms of three or four layers break
    /// together, or all but one of them, which every combination accepts.</summary>
    private static (PlanCompileRequest Request, List<List<string>> Layers, string Description) Generate(
        int seed, PlanCompileRequest sample, PlanEnvironment environment)
    {
        var random = new Random(seed);
        var pipeline = sample.Pipeline;
        pipeline.Nodes.Clear();
        pipeline.LogTaps.Clear();
        pipeline.Output.Columns.Clear();
        pipeline.Output.Values.Clear();
        pipeline.Columns["g.x"] = new ColumnSpec { Type = "float64", Flow = true, Default = 0.0 };
        pipeline.RequestColumns["g.n"] = new ColumnSpec { Type = "int64", Flow = true };
        var described = new List<string>();
        var baseline = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var kind = random.Next(3) == 0 ? '-' : "wnofabcqtdpmu"[random.Next(13)];
        Plant? plant;
        for (var tries = 0; ; tries++)
        {
            foreach (var id in baseline.Keys)
            {
                pipeline.Nodes.Remove(id);
                pipeline.LogTaps.Remove(id);
            }

            pipeline.Output.Columns.Remove("gx");
            pipeline.Output.Columns.Remove("gp");
            pipeline.Output.Values.Remove("gn");
            described.Clear();
            baseline.Clear();
            plant = kind == '-' ? null : Plant.Of(kind, random);

            // After some tries, a plain writer of each first: most baselines are then valid.
            var easy = tries >= 10;
            foreach (var id in FlowNodes.Concat(FlowFallbacks))
            {
                if (plant?.Nodes.GetValueOrDefault(id) is { } planted)
                {
                    baseline[id] = planted;
                }
                else if (plant?.Without.Contains(id) != true)
                {
                    var first = easy && id is "w1" or "n1";
                    if (first || id.StartsWith("fb", StringComparison.Ordinal) || random.Next(3) != 0)
                    {
                        baseline[id] = first ? Plain(FlowNode(random, id), 600) : FlowNode(random, id);
                    }
                }

                if (baseline.TryGetValue(id, out var node))
                {
                    pipeline.Nodes[id] = ArtifactSerializer.Deserialize<NodeSpec>(node.ToJsonString());
                    described.Add($"baseline node {id}: {node.ToJsonString()}");
                }
            }

            foreach (var id in FlowTaps)
            {
                if (plant?.Taps.GetValueOrDefault(id) is { } planted)
                {
                    baseline[id] = planted;
                }
                else if (plant?.Without.Contains(id) != true && random.Next(2) == 0)
                {
                    baseline[id] = FlowTap(random);
                }

                if (baseline.TryGetValue(id, out var tap))
                {
                    pipeline.LogTaps[id] = ArtifactSerializer.Deserialize<LogTapSpec>(tap.ToJsonString());
                    described.Add($"baseline tap {id}: {tap.ToJsonString()}");
                }
            }

            if (plant?.OutputReadsColumn ?? (random.Next(2) == 0))
            {
                pipeline.Output.Columns["gx"] = "col.g.x";
                described.Add("the output reads col.g.x");
            }

            if (plant?.OutputBindsRank == true)
            {
                pipeline.Output.Columns["gp"] = "col.g.pos ?? 0";
                described.Add("the output reads col.g.pos ?? 0");
            }

            if (plant is null && random.Next(2) == 0)
            {
                pipeline.Output.Values["gn"] = "req.g.n";
                described.Add("the output reads req.g.n");
            }

            if (ValidAlone(sample, pipeline, new JsonObject(), environment))
            {
                break;
            }

            Assert.True(tries < 500, $"seed {seed}: no valid baseline");
        }

        // Mostly 4 for what is planted: three layers of one arm are 8 combinations, checked in full under a larger limit.
        var limit = plant is not null && random.Next(4) != 0 ? 4 : 4 << random.Next(5);
        var steps = plant is null ? 0 : random.Next(4) == 0 ? plant.Steps.Count - 1 : plant.Steps.Count;
        described.Add($"combinations checked in full: up to {limit}; planted: {kind}, {steps} of its {plant?.Steps.Count ?? 0} steps");
        var experiments = Math.Max(random.Next(3, 6), steps);
        var owned = new List<string>[experiments];
        for (var e = 0; e < experiments; e++)
        {
            owned[e] = [];
        }

        foreach (var id in FlowNodes.Concat(FlowFallbacks).Concat(FlowTaps))
        {
            if (plant is null || !(plant.Nodes.ContainsKey(id) || plant.Taps.ContainsKey(id)))
            {
                owned[random.Next(experiments)].Add(id);
            }
        }

        var placements = new List<ExperimentPlacement>();
        var layers = new List<List<string>>();
        for (var e = 0; e < experiments; e++)
        {
            var id = "g" + e;
            var arms = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            var armIds = new List<string>();
            var step = e < steps ? plant!.Steps[e] : e == steps && random.Next(2) == 0 ? plant?.Mends : null;
            var treatments = step is null && owned[e].Count == 0 ? 0 : random.Next(3) == 0 && owned[e].Count > 0 ? 2 : 1;
            for (var t = 0; t < treatments; t++)
            {
                var keepInvalid = random.Next(6) == 0;
                JsonObject patch;
                var tries = 0;
                do
                {
                    patch = t == 0 && step is not null ? step(random) : new JsonObject();
                    var atoms = owned[e].Count == 0 ? 0 : t == 0 && step is not null ? random.Next(2) : random.Next(1, 3);
                    for (var a = 0; a < atoms; a++)
                    {
                        var target = owned[e][random.Next(owned[e].Count)];
                        var current = baseline.GetValueOrDefault(target);
                        Merge(patch, target[0] == 't' ? Patch("log_taps", target, TapAtom(random, current)) : Patch("nodes", target, NodeAtom(random, target, current)));
                    }
                }
                while (!keepInvalid && ++tries < 10 && !ValidAlone(sample, pipeline, patch, environment));

                arms["t" + t] = patch;
                armIds.Add($"{id}/t{t}");
                described.Add($"{id}/t{t}: {patch.ToJsonString()}");
            }

            if (treatments == 0)
            {
                continue;
            }

            placements.Add(new ExperimentPlacement(Experiment(id, arms), "layer_" + id));
            layers.Add(armIds);
        }

        if (placements.Count >= 2 && random.Next(4) == 0)
        {
            var from = random.Next(placements.Count);
            var to = random.Next(placements.Count);
            if (from != to)
            {
                placements[from] = placements[from] with { YieldsTo = [placements[to].Experiment.ExperimentId] };
                described.Add($"{placements[from].Experiment.ExperimentId} yields to {placements[to].Experiment.ExperimentId}");
            }
        }

        var request = new PlanCompileRequest
        {
            Pipeline = pipeline, Catalog = sample.Catalog, Bindings = sample.Bindings, Tables = sample.Tables, Policy = sample.Policy,
            Experiments = placements, ManifestId = sample.ManifestId, ValidateArmsIndependently = false, MaxCombinationsChecked = limit,
        };
        return (request, layers, $"seed {seed}:\n  " + string.Join("\n  ", described));
    }

    /// <summary>
    /// A baseline in which several nodes each satisfy one rule, and a step per experiment that takes one of them away: the
    /// rule breaks only where every step meets. <see cref="Mends"/> adds another that satisfies it.
    /// </summary>
    private sealed record Plant(
        Dictionary<string, JsonObject> Nodes, Dictionary<string, JsonObject> Taps, List<Func<Random, JsonObject>> Steps,
        Func<Random, JsonObject>? Mends = null, bool OutputReadsColumn = false)
    {
        /// <summary>Nodes and taps the baseline is without: a row source among the readers of a feature leaves its rows without it.</summary>
        public string[] Without { get; init; } = [];

        public bool OutputBindsRank { get; init; }

        public static Plant Of(char kind, Random random)
        {
            var nodes = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            var taps = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            var steps = new List<Func<Random, JsonObject>>();
            JsonObject Tap(string after, string column, string expression) =>
                taps["t1"] = new JsonObject { ["group"] = "all", ["attach"] = new JsonObject { ["after"] = after }, ["columns"] = new JsonObject { [column] = expression } };
            void Three(string ids, Func<int, JsonObject> node, params string[] ways)
            {
                foreach (var i in ids[1..])
                {
                    var id = $"{ids[0]}{i}";
                    nodes[id] = node(i - '0');
                    steps.Add(r => Patch("nodes", id, Weakened(r, id, ways[r.Next(ways.Length)])));
                }
            }

            JsonObject Later(string predicate) => Filter(660 + random.Next(30), predicate);
            JsonObject Mend(Random r) => Patch("nodes", "w4", Scorer(600 + r.Next(40)));
            switch (kind)
            {
                case 'w': // a reader needs a writer that cannot be skipped before it
                    Three("w123", i => Scorer(600 + (10 * i) + random.Next(8)), "gone", "when", "skip", "late", "weak");
                    nodes["r1"] = Later("col.g.x >= 0.0");
                    return new Plant(nodes, taps, steps, Mend);
                case 'n': // the same of a request column
                    Three("n123", i => Count(600 + (10 * i) + random.Next(8)), "gone", "when", "skip", "late", "weak");
                    nodes["q1"] = Later("req.g.n >= 0");
                    return new Plant(nodes, taps, steps);
                case 'o': // the output needs one anywhere
                    Three("w123", i => Scorer(600 + (10 * i) + random.Next(8)), "gone", "when", "skip", "weak");
                    return new Plant(nodes, taps, steps, Mend, OutputReadsColumn: true) { Without = ["r1", "r2"] };
                case 'p': // a reader needs a column a branch wrote: the branch and its parent cannot be skipped
                case 'm': // the same of a request column
                    foreach (var i in "123")
                    {
                        var (parent, branch) = ($"p{i}", $"{(kind == 'p' ? 'w' : 'n')}{i}");
                        nodes[parent] = Parent(600 + (10 * (i - '0')) + random.Next(8));
                        nodes[branch] = BranchOf(parent, kind == 'p' ? Scorer(600) : Count(600));
                        steps.Add(r => r.Next(2) == 0
                            ? Patch("nodes", branch, Weakened(r, branch, new[] { "gone", "when", "skip", "weak" }[r.Next(4)]))
                            : Patch("nodes", parent, Weakened(r, parent, new[] { "when", "skip", "late", "weak" }[r.Next(4)])));
                    }

                    nodes[kind == 'p' ? "r1" : "q1"] = Later(kind == 'p' ? "col.g.x >= 0.0" : "req.g.n >= 0");
                    return new Plant(nodes, taps, steps, kind == 'p' ? Mend : null);
                case 'u': // a branch brings rows and writes the column: something wrote it before, for the rows already there
                    nodes["s1"] = Rows(605, writes: false);
                    nodes["p1"] = Parent(650, "ParallelSources@1");
                    nodes["s2"] = BranchOf("p1", Rows(600, writes: true));
                    Three("w123", i => Strength(random, Scorer(600 + (10 * i) + random.Next(8))), "gone", "late");
                    return new Plant(nodes, taps, steps) { Without = ["p2", "p3", "w4", "r1"] };
                case 'f': // a tap logs a feature a node that cannot be skipped read before it
                    Three("f123", i => Filter(600 + (10 * i) + random.Next(8), ReadsFeature), "gone", "when", "late", "appends", "blind");
                    nodes["r2"] = Later("true");
                    Tap("r2", "c", "col.item.category");
                    return new Plant(nodes, taps, steps) { Without = ["s1", "s2"] };
                case 'a': // a row source after the column's writer: something writes its rows again before what relies on them
                {
                    nodes["w1"] = Scorer(600);
                    var moves = random.Next(2) == 0;
                    nodes["s1"] = Rows(moves ? 595 : 610, writes: false);
                    var relies = random.Next(3);

                    // For a tap, often a writer moved past it: one that writes the rows again too late for what the tap logs.
                    // For the output, no writer turned row source: that would rely on the rows too, and be refused with it.
                    Three("w234", i => Scorer(600 + (10 * i) + random.Next(8)), relies switch
                    {
                        1 => ["late", "late", "late", "gone", "when", "skip"],
                        2 => ["gone", "when", "skip", "early", "late", "weak"],
                        _ => ["gone", "when", "skip", "early", "late", "appends", "rows", "weak"],
                    });
                    if (moves)
                    {
                        steps.Add(r => Patch("nodes", "s1", new JsonObject { ["order"] = 611 + r.Next(5) }));
                    }

                    if (relies == 0)
                    {
                        nodes["r1"] = Later("col.g.x >= 0.0");
                    }
                    else if (relies == 1)
                    {
                        nodes["r2"] = Later("true");
                        Tap("r2", "x", "col.g.x");
                    }

                    return new Plant(nodes, taps, steps, r => Patch("nodes", "w1", new JsonObject { ["order"] = 601 + r.Next(2) }), OutputReadsColumn: relies == 2)
                    {
                        // Relied on by the output alone: another reader or tap of the column would be refused with it.
                        Without = relies == 0 ? ["s2"] : relies == 1 ? ["s2", "r1"] : ["s2", "r1", "r2", "t1", "t2"],
                    };
                }

                case 'b': // a later row source writes the column: something wrote it before, for the rows of the first
                    nodes["s1"] = Rows(605, writes: false);
                    nodes["s2"] = Rows(650, writes: true);
                    Three("w123", i => Strength(random, Scorer(600 + (10 * i) + random.Next(8))), "gone", "late");
                    return new Plant(nodes, taps, steps) { Without = ["w4", "r1"] };
                case 'c': // a tap logs a column something wrote before it
                    Three("w123", i => Strength(random, Scorer(600 + (10 * i) + random.Next(8))), "gone", "late");
                    nodes["r2"] = Later("true");
                    Tap("r2", "x", "col.g.x");
                    return new Plant(nodes, taps, steps, Mend) { Without = ["s1", "s2", "r1"] };
                case 'q': // the same of a request column
                    nodes["w1"] = Scorer(600);
                    Three("n123", i => Strength(random, Count(600 + (10 * i) + random.Next(8))), "gone", "late");
                    nodes["q1"] = Later("true");
                    Tap("q1", "x", "col.g.x")["context"] = new JsonObject { ["n"] = "req.g.n" };
                    return new Plant(nodes, taps, steps) { Without = ["s1", "s2"] };
                case 'd': // a column only its writers declare: what binds it, nullable or not, needs one of them where it binds
                {
                    // Moved late it still declares for a tap and the output; skipped it declares for all three.
                    var binds = random.Next(3);
                    Three("w123", i => Ranked(600 + (10 * i) + random.Next(8)), binds == 0 ? ["gone", "gone", "late", "when"] : ["gone", "gone", "gone", "when"]);
                    if (binds == 0)
                    {
                        nodes["r1"] = Later("(col.g.pos ?? 0) >= 0");
                    }
                    else if (binds == 1)
                    {
                        nodes["r2"] = Later("true");
                        Tap("r2", "p", "col.g.pos");
                    }

                    return new Plant(nodes, taps, steps, r => Patch("nodes", "w4", Ranked(600 + r.Next(40))))
                    {
                        OutputBindsRank = binds == 2,
                        Without = ["w4", "s1", "s2", "r1", "r2", "n1", "n2", "n3", "q1", "f1", "f2", "f3", "t1", "t2"],
                    };
                }

                default: // a tap after the node that read the feature has it, unless the node's position appends rows
                    nodes["n1"] = Count(600);
                    nodes["f1"] = Filter(610, ReadsFeature);
                    nodes["fb_e"] = new JsonObject { ["role"] = "fallback", ["op"] = "ExpressionFilter@1", ["config"] = new JsonObject { ["predicate"] = "true" } };
                    taps["t1"] = new JsonObject { ["group"] = "all", ["attach"] = new JsonObject { ["after"] = "f1" }, ["context"] = new JsonObject { ["n"] = "req.g.n" } };
                    steps.Add(_ => Patch("log_taps", "t1", new JsonObject { ["columns"] = new JsonObject { ["c"] = "col.item.category" } }));
                    steps.Add(_ => Patch("nodes", "f1", new JsonObject { ["on_failure"] = "fallback", ["fallback"] = "fb_e" }));
                    steps.Add(_ => Patch("nodes", "fb_e", new JsonObject
                    {
                        ["op"] = "Rows@1", ["config"] = new JsonObject { ["predicate"] = null, ["ids"] = new JsonArray(9001, 9002) },
                    }));
                    return new Plant(nodes, taps, steps) { Without = ["w1", "w2", "w3", "w4", "s1", "s2", "r1", "r2", "f2", "f3"] };
            }
        }

        private static JsonObject Strength(Random random, JsonObject node)
        {
            switch (random.Next(3))
            {
                case 0:
                    node["when"] = "ctx.request.surface == 'home'";
                    break;
                case 1:
                    node["on_failure"] = "skip";
                    break;
            }

            return node;
        }

        /// <summary>The node no longer satisfying what needs it, alone harmless: the others still do.</summary>
        private static JsonNode? Weakened(Random random, string id, string how) => how switch
        {
            "gone" => null,
            "when" => new JsonObject { ["when"] = "ctx.request.surface == 'home'" },
            "skip" => new JsonObject { ["on_failure"] = "skip" },
            "late" => new JsonObject { ["order"] = 700 + random.Next(20) },
            "early" => new JsonObject { ["order"] = 603 + random.Next(6) },
            "weak" => new JsonObject { ["on_failure"] = "fallback", ["fallback"] = id[0] == 'n' ? "fb_nk" : "fb_wk" },
            "appends" => new JsonObject { ["on_failure"] = "fallback", ["fallback"] = id[0] == 'w' ? "fb_s" : "fb_e" },
            "blind" => new JsonObject { ["config"] = new JsonObject { ["predicate"] = "true" } },
            _ => new JsonObject { ["op"] = "Rows@1", ["config"] = new JsonObject { ["expr"] = null, ["ids"] = new JsonArray(9003), ["output_col"] = "g.x" } },
        };
    }

    private static JsonObject Plain(JsonObject node, int order)
    {
        node["order"] = order;
        node.Remove("role");
        node.Remove("of");
        node.Remove("when");
        node.Remove("on_failure");
        node.Remove("fallback");
        return node;
    }

    private static JsonObject Parent(int order, string op = "ParallelColumns@1") => new() { ["op"] = op, ["order"] = order };

    /// <summary>The node as a branch: its order is then its place among the branches.</summary>
    private static JsonObject BranchOf(string parent, JsonObject node)
    {
        node["role"] = "branch";
        node["of"] = parent;
        return node;
    }

    private static JsonObject Scorer(int? order, string value = "1.0") => Ordered(order, new JsonObject
    {
        ["op"] = "ExpressionScorer@1", ["config"] = new JsonObject { ["output_col"] = "g.x", ["expr"] = value },
    });

    private static JsonObject Rows(int? order, bool writes)
    {
        var config = new JsonObject { ["ids"] = new JsonArray(9001, 9002) };
        if (writes)
        {
            config["output_col"] = "g.x";
        }

        return Ordered(order, new JsonObject { ["op"] = "Rows@1", ["config"] = config });
    }

    /// <summary>A row source that declares the nullable column g.pos by writing it.</summary>
    private static JsonObject Ranked(int? order) => Ordered(order, new JsonObject
    {
        ["op"] = "ListSource@1", ["config"] = new JsonObject { ["ids"] = "[10]", ["max_items"] = 1, ["rank_col"] = "g.pos" },
    });

    private static JsonObject Count(int? order) => Ordered(order, new JsonObject
    {
        ["op"] = "RequestAggregate@1", ["config"] = new JsonObject { ["values"] = new JsonObject { ["g.n"] = new JsonObject { ["fn"] = "count" } } },
    });

    private static JsonObject Ordered(int? order, JsonObject node)
    {
        if (order is { } at)
        {
            node["order"] = at;
        }
        else
        {
            node["role"] = "fallback";
        }

        return node;
    }

    /// <summary>Mostly writers before readers, as a pipeline is written; a row source anywhere. Seldom the order of another node.</summary>
    private static int FlowOrder(Random random, string id) => id[0] switch
    {
        'w' or 'n' when random.Next(4) != 0 => 600 + random.Next(40),
        'r' or 'q' or 'f' when random.Next(4) != 0 => 650 + random.Next(50),
        _ => 600 + random.Next(100),
    };

    private static JsonObject FlowNode(Random random, string id)
    {
        if (id.StartsWith("fb", StringComparison.Ordinal))
        {
            var fallback = id switch
            {
                "fb_w" or "fb_wk" => Scorer(null, "2.0"),
                "fb_s" => Rows(null, writes: true),
                "fb_e" => Rows(null, writes: false),
                _ => Count(null),
            };
            if (id.EndsWith('k') || random.Next(6) == 0)
            {
                fallback["on_failure"] = "skip";
            }

            return fallback;
        }

        var order = FlowOrder(random, id);
        var node = id[0] switch
        {
            'p' => Parent(order, random.Next(4) == 0 ? "ParallelSources@1" : "ParallelColumns@1"),
            'w' or 'n' or 's' when random.Next(5) == 0 => BranchOf($"p{1 + random.Next(3)}", id[0] switch
            {
                'w' => Scorer(order),
                'n' => Count(order),
                _ => Rows(order, writes: random.Next(3) == 0),
            }),
            'w' => Scorer(order),
            's' => Rows(order, writes: random.Next(3) == 0),
            'r' => Filter(order, random.Next(4) == 0 ? "true" : "col.g.x >= 0.0"),
            'n' => Count(order),
            'q' => Filter(order, random.Next(4) == 0 ? "true" : "req.g.n >= 0"),
            _ => Filter(order, random.Next(4) == 0 ? "true" : ReadsFeature),
        };
        switch (random.Next(8))
        {
            case 0:
                node["when"] = "ctx.request.surface == 'home'";
                break;
            case 1:
                node["on_failure"] = "skip";
                break;
            case 2:
                node["on_failure"] = "fallback";
                node["fallback"] = FallbackOf(random, id, node);
                break;
        }

        if (id[0] is 'w' or 'n' or 'r' or 'q' or 'f' && random.Next(4) == 0)
        {
            node["where"] = Where(random);
        }

        return node;
    }

    /// <summary>The rows a node works on: all of them, or some by a feature the node then fetches for every row.</summary>
    private static string Where(Random random) => random.Next(3) == 0 ? "true" : ReadsFeature;

    /// <summary>A fallback with the node's outputs, mostly: a column writer's may be a row source, and that of a node writing nothing appends.</summary>
    private static string FallbackOf(Random random, string id, JsonObject node) => id[0] switch
    {
        'w' => random.Next(3) == 0 ? "fb_s" : "fb_w",
        's' when node["config"]?["output_col"] is not null => random.Next(3) == 0 ? "fb_w" : "fb_s",
        'n' => "fb_n",
        _ => "fb_e",
    };

    /// <summary>A change to a node of the baseline, or the node where the baseline has none; a null only for a member the baseline has.</summary>
    private static JsonNode? NodeAtom(Random random, string id, JsonObject? current)
    {
        if (current is null)
        {
            return FlowNode(random, id);
        }

        var fallback = id.StartsWith("fb", StringComparison.Ordinal);
        switch (random.Next(fallback ? 4 : 10))
        {
            case 0:
                return null;
            case 1:
                return current["on_failure"] is null ? new JsonObject { ["on_failure"] = "skip" } : WithoutFallback(new JsonObject { ["on_failure"] = null });
            case 2 or 3 when fallback:
                return FlowNode(random, id);
            case 2:
                return new JsonObject { ["when"] = current["when"] is null ? "ctx.request.surface == 'home'" : null };
            case 3:
                return new JsonObject { ["on_failure"] = "fallback", ["fallback"] = FallbackOf(random, id, current) };
            case 4 when current["on_failure"] is not null:
                return WithoutFallback(new JsonObject { ["on_failure"] = "skip" });
            case 5 when id[0] == 's':
                return new JsonObject { ["config"] = new JsonObject { ["output_col"] = current["config"]!["output_col"] is null ? "g.x" : null } };
            case 5 when id[0] == 'r':
                return new JsonObject { ["config"] = new JsonObject { ["predicate"] = (string?)current["config"]!["predicate"] == "true" ? "col.g.x >= 0.0" : "true" } };
            case 6 when id[0] is 'w' or 'n' or 'r' or 'q' or 'f':
                return new JsonObject { ["where"] = current["where"] is null ? Where(random) : null };
            default:
                return new JsonObject { ["order"] = FlowOrder(random, id) };
        }

        JsonObject WithoutFallback(JsonObject patch)
        {
            if (current["fallback"] is not null)
            {
                patch["fallback"] = null;
            }

            return patch;
        }
    }

    private static JsonObject FlowTap(Random random)
    {
        var tap = new JsonObject { ["group"] = "all", ["attach"] = Attach(random, null) };
        if (random.Next(3) == 0)
        {
            tap["rows"] = new JsonObject { ["scope"] = random.Next(2) == 0 ? "entered" : "dropped", ["max_rows"] = 5 };
        }

        var columns = new JsonObject();
        if (random.Next(2) == 0)
        {
            columns["x"] = "col.g.x";
        }

        if (random.Next(2) == 0 || columns.Count == 0)
        {
            columns["c"] = "col.item.category";
        }

        tap["columns"] = columns;
        if (random.Next(3) == 0)
        {
            tap["context"] = new JsonObject { ["n"] = "req.g.n" };
        }

        return tap;
    }

    private static JsonObject Attach(Random random, JsonObject? current)
    {
        var attach = random.Next(5) == 0
            ? new JsonObject { ["output"] = true }
            : new JsonObject { ["after"] = FlowNodes[random.Next(FlowNodes.Length)] };
        foreach (var member in new[] { "output", "after" })
        {
            if (current?[member] is not null && attach[member] is null)
            {
                attach[member] = null;
            }
        }

        return attach;
    }

    private static JsonNode? TapAtom(Random random, JsonObject? current)
    {
        if (current is null)
        {
            return FlowTap(random);
        }

        var columns = current["columns"]?.AsObject() ?? [];
        switch (random.Next(6))
        {
            case 0:
                return null;
            case 1 when columns["x"] is null || columns.Count > 1:
                return new JsonObject { ["columns"] = new JsonObject { ["x"] = columns["x"] is null ? "col.g.x" : null } };
            case 2 when columns["c"] is null || columns.Count > 1:
                return new JsonObject { ["columns"] = new JsonObject { ["c"] = columns["c"] is null ? "col.item.category" : null } };
            case 3:
                return new JsonObject { ["context"] = current["context"] is null ? new JsonObject { ["n"] = "req.g.n" } : null };
            default:
                return new JsonObject { ["attach"] = Attach(random, current["attach"]!.AsObject()) };
        }
    }
}
