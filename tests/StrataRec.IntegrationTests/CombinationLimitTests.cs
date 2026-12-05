using System.Text.Json.Nodes;
using StrataRec.Artifacts.Model;
using StrataRec.Experiments.Compilation;
using StrataRec.Expressions;
using StrataRec.Pipeline.Operators;
using StrataRec.Pipeline.Planning;

namespace StrataRec.IntegrationTests;

public sealed class CombinationLimitTests
{
    [Fact]
    public void ANodeSpaceFarBeyondTheLimit_IsReportedAtTheNode_NotAnArithmeticOverflow()
    {
        // Ten layers of 100 arms each modify fusion, 101^10 combinations at the default limit of 1024.
        var host = HomeFeedTestHost.Load();
        var placements = new List<ExperimentPlacement>();
        for (var layer = 0; layer < 10; layer++)
        {
            var arms = new JsonObject();
            for (var arm = 0; arm < 100; arm++)
            {
                arms["a" + arm] = JsonNode.Parse($$"""{ "nodes": { "fusion": { "config": { "multipliers": { "x{{layer}}": "1.{{arm}}" } } } } }""");
            }

            placements.Add(new ExperimentPlacement(Experiment("e" + layer, arms), "layer" + layer));
        }

        var request = With(host.Request, placements);

        var compilation = PlanCompiler.Compile(request, host.Environment);

        Assert.False(compilation.Succeeded);
        var error = Assert.Single(compilation.Diagnostics, d => d.Code == "NODE_TOO_MANY_COMBINATIONS");
        Assert.Equal("/nodes/fusion", error.Pointer);
        Assert.Contains("1024", error.Message);
        Assert.NotNull(error.Hint);
    }

    /// <summary>'{}' changes nothing: eleven layers whose control arms name safety_filter with it add none of its 2^11 combinations.</summary>
    [Fact]
    public void ControlArmsNamingANodeWithAnEmptyObject_AddNoCombinationsOfIt()
    {
        var host = HomeFeedTestHost.Load();
        var placements = new List<ExperimentPlacement>();
        for (var i = 0; i < 11; i++)
        {
            placements.Add(new ExperimentPlacement(Experiment("f" + i, new JsonObject
            {
                ["control"] = JsonNode.Parse("""{ "nodes": { "safety_filter": {} } }"""),
                ["t"] = JsonNode.Parse($$"""{ "nodes": { "filter{{i}}": { "order": {{1000 + (i * 10)}}, "op": "ExpressionFilter@1", "config": { "predicate": "true" } } } }"""),
            }), "layer_f" + i));
        }

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
    }

    [Theory]
    [InlineData("a scorer after it")]
    [InlineData("a row source before it")]
    [InlineData("a row source before one whose fallback writes every row")]
    public void PastTheLimit_ANullableColumnsSecondProducer_ThatOnlyThreeArmsTogetherCreate_IsFound(string other)
    {
        // Joint writes the nullable, non-flow column x only when arms of layers a and b both switch it on; c adds
        // another writer of x. Ten more layers, each adding a harmless filter, make 2^13 combinations: past the default
        // limit of 4096.
        var (request, environment) = SecondProducerRequest(extraLayers: 10, other);
        Assert.Equal(4096, request.MaxCombinationsChecked);

        foreach (var pair in new[] { new[] { "a/t", "b/t" }, new[] { "a/t", "c/t" }, new[] { "b/t", "c/t" } })
        {
            var merged = PlanCompiler.CompileMerged(request, pair, environment);
            Assert.True(merged.Succeeded, string.Join(" + ", pair) + ": " + string.Join("\n", merged.Diagnostics));
        }

        var triple = PlanCompiler.CompileMerged(request, new[] { "a/t", "b/t", "c/t" }, environment);
        Assert.Contains(triple.Diagnostics, d => d.IsError && d.Code == "COLUMN_MULTIPLE_PRODUCERS");

        var unified = PlanCompiler.Compile(request, environment);

        Assert.False(unified.Report.CombinationCheckExhaustive);
        Assert.False(unified.Succeeded);
        var error = Assert.Single(unified.Diagnostics, d => d.IsError);
        Assert.Equal("COLUMN_MULTIPLE_PRODUCERS", error.Code);
        Assert.Contains("'x'", error.Message);
    }

    [Theory]
    [InlineData(false, "pipeline:home_feed", "/nodes/node")]
    [InlineData(true, "experiment:k", "/arms/t/nodes/node")]
    public void PastTheLimit_ARuleWhoseNodesThreeLayersDecide_CannotBeCheckedInTheLimit_IsAnErrorAtItsSubject_WhereItIsWritten(
        bool addedByTheArm, string artifact, string pointer)
    {
        // A node and its fallback are checked in every combination of the arms that change either: 8 here, with a limit of 4.
        var (request, environment) = JointFallbackRequest(extraLayers: 0, maxCombinationsChecked: 4, addedByTheArm);

        var unified = PlanCompiler.Compile(request, environment);

        var error = Assert.Single(unified.Diagnostics, d => d.IsError);
        Assert.Equal(("COMBINATION_CHECK_LIMIT", artifact, pointer), (error.Code, error.Artifact, error.Pointer));
        Assert.Contains("8 combinations", error.Message);
        Assert.Contains("layer_k (changes node 'node'); layer_l (changes node 'spare'); layer_r (changes node 'spare')", error.Message);
        Assert.Contains("layer", error.Hint);
    }

    /// <summary>
    /// Joint reads its input only with both options on, and one arm makes that input a name an arm of another layer
    /// declares: a request may get the three without the one that declares it.
    /// </summary>
    [Theory]
    [InlineData("a parameter", "param.extra", """{ "param_schema": { "extra": { "type": "float64" } }, "params": { "extra": 1.0 } }""")]
    [InlineData("a feature, in a fallback nothing falls back to", "col.item.extra ?? 0.0", """{ "derived_features": { "item.extra": { "type": "float64", "expr": "1.0" } } }""")]
    [InlineData("a context feature, in a fallback nothing falls back to", "ctx.user.extra ?? 0.0", """{ "derived_features": { "user.extra": { "type": "float64", "expr": "1.0" } } }""")]
    public void PastTheLimit_ANameAnotherLayersArmDeclares_BoundOnlyWhereThreeArmsMeet_IsRejected(string name, string input, string declaration)
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = new ColumnSpec { Type = "float64?" };
        var joint = new JsonObject { ["op"] = "Joint@1", ["config"] = new JsonObject { ["left"] = false, ["right"] = false, ["output"] = "x", ["input"] = "1.0" } };
        joint[name.Contains("fallback", StringComparison.Ordinal) ? "role" : "order"] = name.Contains("fallback", StringComparison.Ordinal) ? "fallback" : 850;
        pipeline.Nodes["joint"] = ArtifactSerializer.Deserialize<NodeSpec>(joint.ToJsonString());
        var placements = new List<ExperimentPlacement>
        {
            Treatment("a", """{ "nodes": { "joint": { "config": { "left": true } } } }"""),
            Treatment("b", """{ "nodes": { "joint": { "config": { "right": true } } } }"""),
            Treatment("c", new JsonObject { ["nodes"] = new JsonObject { ["joint"] = new JsonObject { ["config"] = new JsonObject { ["input"] = input } } } }.ToJsonString()),
            Treatment("d", declaration),
        };
        placements.AddRange(Filters(10));

        var compilation = PlanCompiler.Compile(With(host.Request, placements), JointEnvironment(host));

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        var found = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("NAME_NOT_DECLARED", "pipeline:home_feed with a/t + b/t + c/t", "/nodes/joint"), (found.Code, found.Artifact, found.Pointer));
    }

    [Fact]
    public void PastTheLimit_AnOrderDependencyThatOnlyThreeArmsTogetherCreate_IsFound()
    {
        // Only the three together put two dependent nodes at one order. y and z are nullable: no producer is needed.
        var host = HomeFeedTestHost.Load();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["y"] = new ColumnSpec { Type = "float64?" };
        pipeline.Columns["z"] = new ColumnSpec { Type = "float64?" };
        pipeline.Nodes["q"] = new NodeSpec { Order = 870, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "y", ["expr"] = "2.0" } };
        pipeline.Nodes["p"] = new NodeSpec
        {
            Order = 860, Op = "Joint@1", Config = new JsonObject { ["left"] = false, ["right"] = false, ["output"] = "z", ["input"] = "col.y ?? 0.0" },
        };
        var placements = new List<ExperimentPlacement>
        {
            Treatment("a", """{ "nodes": { "p": { "order": 870 } } }"""),
            Treatment("b", """{ "nodes": { "p": { "config": { "left": true } } } }"""),
            Treatment("c", """{ "nodes": { "p": { "config": { "right": true } } } }"""),
        };
        placements.AddRange(Filters(10));
        var request = With(host.Request, placements);
        var environment = JointEnvironment(host);

        foreach (var pair in new[] { new[] { "a/t", "b/t" }, new[] { "a/t", "c/t" }, new[] { "b/t", "c/t" } })
        {
            var merged = PlanCompiler.CompileMerged(request, pair, environment);
            Assert.True(merged.Succeeded, string.Join(" + ", pair) + ": " + string.Join("\n", merged.Diagnostics));
        }

        var triple = PlanCompiler.CompileMerged(request, new[] { "a/t", "b/t", "c/t" }, environment);
        Assert.Contains(triple.Diagnostics, d => d.IsError && d.Code == "ORDER_DEPENDENCY");

        var unified = PlanCompiler.Compile(request, environment);

        Assert.False(unified.Report.CombinationCheckExhaustive);
        Assert.False(unified.Succeeded);
        Assert.Equal("ORDER_DEPENDENCY", Assert.Single(unified.Diagnostics, d => d.IsError).Code);
    }

    /// <summary>
    /// A hundred experiments in ten layers on the sample, each adding a node on a column or feature the baseline's
    /// nodes and taps also use: 11^10 combinations, none of which can break a rule, since what each rule needs is
    /// there whatever the arms add.
    /// </summary>
    [Theory]
    [InlineData("rewrites the flow column the sort, the taps and the output read")]
    [InlineData("reads a column into one of its own")]
    [InlineData("reads a feature a tap logs where the model read it")]
    [InlineData("writes a request column a tap and the output read")]
    public void AtTheDesignScale_ArmsOfManyLayersOnOneColumn_AreAccepted_WithoutCheckingTheirCombinations(string each)
    {
        var host = HomeFeedTestHost.Load();
        var pipeline = host.Request.Pipeline;
        pipeline.RequestColumns["candidates.seen"] = new ColumnSpec { Type = "int64?", Flow = true };
        pipeline.Nodes["seen"] = new NodeSpec
        {
            Order = 130, Op = "RequestAggregate@1", Config = new JsonObject { ["values"] = new JsonObject { ["candidates.seen"] = new JsonObject { ["fn"] = "count" } } },
        };
        pipeline.LogTaps["seen"] = ArtifactSerializer.Deserialize<LogTapSpec>(
            """{ "group": "all", "attach": { "after": "seen" }, "context": { "seen": "req.candidates.seen" }, "columns": { "source": "col.recall.primary_source" } }""");
        pipeline.Output.Values["seen"] = "req.candidates.seen";
        var placements = new List<ExperimentPlacement>();
        for (var layer = 0; layer < 10; layer++)
        {
            for (var e = 0; e < 10; e++)
            {
                var id = $"{layer}_{e}";
                var order = 461 + layer;
                if (each.StartsWith("reads a column", StringComparison.Ordinal))
                {
                    pipeline.Columns["score.own_" + id] = new ColumnSpec { Type = "float32?" };
                }

                var node = each switch
                {
                    "rewrites the flow column the sort, the taps and the output read" =>
                        $$"""{ "order": {{order}}, "op": "ExpressionScorer@1", "config": { "output_col": "score.final", "expr": "col.score.final * 1.01" } }""",
                    "reads a column into one of its own" =>
                        $$"""{ "order": {{order}}, "op": "ExpressionScorer@1", "config": { "output_col": "score.own_{{id}}", "expr": "col.score.ctr * 1.01" } }""",
                    "reads a feature a tap logs where the model read it" =>
                        $$"""{ "order": {{order}}, "op": "ExpressionFilter@1", "on_failure": "skip", "config": { "predicate": "(col.author.log_followers ?? 0.0) >= 0.0" } }""",
                    _ => $$"""{ "order": {{131 + layer}}, "op": "RequestAggregate@1", "on_failure": "skip", "config": { "values": { "candidates.seen": { "fn": "count" } } } }""",
                };
                placements.Add(new ExperimentPlacement(
                    Experiment("e" + id, new JsonObject { ["t"] = JsonNode.Parse($$"""{ "nodes": { "n{{id}}": {{node}} } }""") }), "layer" + layer));
            }
        }

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics.Where(d => d.IsError).Take(5)));
        Assert.False(compilation.Report.CombinationCheckExhaustive);

        // The baseline, each arm, and each pair of arms of two layers; no scope adds a combination of three.
        Assert.Equal(BaselineArmsAndPairs, compilation.Report.CombinationsChecked);
    }

    /// <summary>
    /// Two arms each remove a writer of x, a third moves the reader before the one writer left: the reader is judged
    /// at the earliest order it reads x at, not the one it has in the other combinations.
    /// </summary>
    [Fact]
    public void PastTheLimit_AReaderMovedBeforeTheOnlyWriterTwoOtherArmsLeave_IsRejected()
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = new ColumnSpec { Type = "float64", Flow = true, Default = 0.0 };
        var placements = new List<ExperimentPlacement>();
        for (var i = 0; i < 2; i++)
        {
            pipeline.Nodes["early" + i] = new NodeSpec { Order = 10 + i, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" } };
            placements.Add(Treatment("d" + i, $$"""{ "nodes": { "early{{i}}": null } }"""));
        }

        pipeline.Nodes["kept"] = new NodeSpec { Order = 100, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" } };
        pipeline.Nodes["reader"] = new NodeSpec { Order = 400, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "col.x >= 0.0" } };
        placements.Add(Treatment("move", """{ "nodes": { "reader": { "order": 50 } } }"""));
        placements.AddRange(Filters(10));

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        var found = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("COLUMN_NO_PRODUCER", "experiment:move", "/arms/t/nodes/reader"), (found.Code, found.Artifact, found.Pointer));
    }

    /// <summary>
    /// Three unskippable writers of x before its reader, three arms each making one of them skippable, and a hundred
    /// more arms in ten layers each adding a writer that may be skipped: the reader is without x only where the three
    /// meet, one combination of 2^3 * 11^10.
    /// </summary>
    [Theory]
    [InlineData(3, "COLUMN_NO_PRODUCER")]
    [InlineData(2, null)]
    public void PastTheLimit_AReaderLeftWithoutItsColumnOnlyWhereThreeArmsMeet_IsRejected_AmongAHundredArmsWritingIt(int weakened, string? error)
    {
        var host = HomeFeedTestHost.Load();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = new ColumnSpec { Type = "float64", Flow = true, Default = 0.0 };
        var placements = new List<ExperimentPlacement>();
        for (var i = 0; i < 3; i++)
        {
            pipeline.Nodes["p" + i] = new NodeSpec { Order = 850 + i, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" } };
            if (i < weakened)
            {
                placements.Add(Treatment("w" + i, $$"""{ "nodes": { "p{{i}}": { "when": "ctx.request.surface == 'home'" } } }"""));
            }
        }

        pipeline.Nodes["reader"] = new NodeSpec { Order = 900, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "col.x >= 0.0" } };
        placements.AddRange(TenLayersOfTen((layer, _) =>
            $$"""{ "order": {{860 + layer}}, "op": "ExpressionScorer@1", "on_failure": "skip", "config": { "output_col": "x", "expr": "col.x + 1.0" } }"""));

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        if (error is null)
        {
            Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics.Where(d => d.IsError).Take(5)));
            return;
        }

        // Once, with the three alone: each of the hundred also reads x, and is without it with them.
        var found = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal((error, "pipeline:home_feed with w0/t + w1/t + w2/t", "/nodes/reader"), (found.Code, found.Artifact, found.Pointer));
    }

    /// <summary>
    /// Rows appended after x is written, and three nodes that write x again for them before what relies on it; three
    /// arms each letting one of those be skipped, and a hundred more arms in ten layers each adding a writer that may
    /// be skipped: the rows are without x only where the three meet.
    /// </summary>
    [Theory]
    [InlineData("the output", 3, true)]
    [InlineData("a reader", 3, true)]
    [InlineData("a tap", 3, true)]
    [InlineData("the output", 2, false)]
    [InlineData("a reader", 2, false)]
    [InlineData("a tap", 2, false)]
    public void PastTheLimit_RowsAppendedAfterAColumn_AndLeftWithoutItOnlyWhereThreeArmsMeet_AreRejected_AmongAHundredArmsWritingIt(
        string relying, int weakened, bool rejected)
    {
        // Only these nodes: the sample's own columns would need a value in the appended rows too.
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = new ColumnSpec { Type = "float64", Flow = true, Default = 0.0 };
        pipeline.Nodes["first"] = new NodeSpec { Order = 850, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" } };
        pipeline.Nodes["late"] = new NodeSpec { Order = 855, Op = "Rows@1", Config = new JsonObject { ["ids"] = new JsonArray(9001, 9002) } };
        var placements = new List<ExperimentPlacement>();
        for (var i = 0; i < 3; i++)
        {
            pipeline.Nodes["p" + i] = new NodeSpec { Order = 860 + i, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "2.0" } };
            if (i < weakened)
            {
                placements.Add(Treatment("w" + i, $$"""{ "nodes": { "p{{i}}": { "when": "ctx.request.surface == 'home'" } } }"""));
            }
        }

        switch (relying)
        {
            case "the output":
                pipeline.Output.Columns["x"] = "col.x";
                break;
            case "a reader":
                pipeline.Nodes["reader"] = new NodeSpec { Order = 900, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "col.x >= 0.0" } };
                break;
            default:
                pipeline.Nodes["mark"] = new NodeSpec { Order = 900, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "true" } };
                pipeline.LogTaps["tap"] = ArtifactSerializer.Deserialize<LogTapSpec>("""{ "group": "all", "attach": { "after": "mark" }, "columns": { "x": "col.x" } }""");
                break;
        }

        placements.AddRange(TenLayersOfTen((layer, _) =>
            $$"""{ "order": {{870 + layer}}, "op": "ExpressionScorer@1", "on_failure": "skip", "config": { "output_col": "x", "expr": "3.0" } }"""));

        var environment = new PlanEnvironment
        {
            BaseDirectory = host.Root, Operators = OperatorRegistry.CreateDefault().Add(new UnwrittenAndUncommittedDataTests.RowsFactory()),
        };

        var compilation = PlanCompiler.Compile(With(host.Request, placements), environment);

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        if (!rejected)
        {
            Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics.Where(d => d.IsError).Take(5)));
            return;
        }

        var found = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("ROW_SOURCE_AFTER_COLUMN", "pipeline:home_feed with w0/t + w1/t + w2/t", "/nodes/late"), (found.Code, found.Artifact, found.Pointer));
    }

    [Fact]
    public void PastTheLimit_TwoRulesBrokenByOtherArmsOfTheSameThreeLayers_AreBothReported()
    {
        // Arm t of each layer makes a writer of x skippable, arm u one of y: three t leave x unwritten, three u leave y.
        var host = HomeFeedTestHost.Load();
        var pipeline = host.Request.Pipeline;
        var arms = new[] { new JsonObject(), new JsonObject(), new JsonObject() };
        foreach (var (column, arm, order) in new[] { ("x", "t", 850), ("y", "u", 860) })
        {
            pipeline.Columns[column] = new ColumnSpec { Type = "float64", Flow = true, Default = 0.0 };
            for (var i = 0; i < 3; i++)
            {
                pipeline.Nodes[$"{column}{i}"] = new NodeSpec { Order = order + i, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = column, ["expr"] = "1.0" } };
                arms[i][arm] = JsonNode.Parse($$"""{ "nodes": { "{{column}}{{i}}": { "when": "ctx.request.surface == 'home'" } } }""");
            }

            pipeline.Nodes["reads_" + column] = new NodeSpec { Order = order + 50, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = $"col.{column} >= 0.0" } };
        }

        var placements = new List<ExperimentPlacement>();
        for (var i = 0; i < 3; i++)
        {
            placements.Add(new ExperimentPlacement(Experiment("e" + i, arms[i]), "layer" + i));
        }

        placements.AddRange(Filters(10));

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        Assert.Equal(
            [("pipeline:home_feed with e0/t + e1/t + e2/t", "/nodes/reads_x"), ("pipeline:home_feed with e0/u + e1/u + e2/u", "/nodes/reads_y")],
            compilation.Diagnostics.Where(d => d.IsError).Select(d => (d.Artifact, d.Pointer)).Order());
    }

    /// <summary>
    /// A rule the search cannot rule out though no combination breaks it: the tap logs x after 'late', and an arm
    /// moves both 'late' and the writer of x earlier. Without that arm the writer is not before every place the tap may
    /// be, so each of the nine combinations of the other two layers is checked: a limit of nine allows that.
    /// </summary>
    [Theory]
    [InlineData(9, true)]
    [InlineData(8, false)]
    public void PastTheLimit_ARuleTheSearchMustCheckInEveryCombination_IsAcceptedOnlyWhereTheLimitAllowsThemAll(int limit, bool accepted)
    {
        var host = HomeFeedTestHost.Load();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = new ColumnSpec { Type = "float64?" };
        pipeline.Nodes["writer"] = new NodeSpec { Order = 860, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" } };
        pipeline.Nodes["late"] = new NodeSpec { Order = 870, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "true" } };
        pipeline.LogTaps["tap"] = ArtifactSerializer.Deserialize<LogTapSpec>(
            """{ "group": "all", "attach": { "after": "late" }, "columns": { "x": "col.x", "final": "col.score.final" } }""");
        var placements = new List<ExperimentPlacement>
        {
            Treatment("a", """{ "nodes": { "late": { "order": 855 }, "writer": { "order": 852 } } }"""),
            new(Experiment("b", new JsonObject
            {
                ["t0"] = JsonNode.Parse("""{ "nodes": { "writer": { "config": { "expr": "2.0" } } } }"""),
                ["t1"] = JsonNode.Parse("""{ "nodes": { "writer": { "config": { "expr": "3.0" } } } }"""),
            }), "layer_b"),
            new(Experiment("c", new JsonObject
            {
                ["t0"] = JsonNode.Parse("""{ "nodes": { "late": { "config": { "predicate": "1 < 2" } } } }"""),
                ["t1"] = JsonNode.Parse("""{ "nodes": { "late": { "config": { "predicate": "2 < 3" } } } }"""),
            }), "layer_c"),
        };

        var compilation = PlanCompiler.Compile(With(host.Request, placements, maxCombinationsChecked: limit), host.Environment);

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        if (accepted)
        {
            Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics.Where(d => d.IsError)));
            return;
        }

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("COMBINATION_CHECK_LIMIT", "/log_taps/tap"), (error.Code, error.Pointer));
        Assert.Contains("tap 'tap' reading 'x'", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A rule no one layer settles: x reaches its reader by a writer that falls back, so that it is written is known
    /// only once the arms of both the writer and its fallback are chosen. Every combination is valid, and a limit of 1
    /// ends the search before it has seen that.
    /// </summary>
    [Fact]
    public void PastTheLimit_ASearchThatCannotSettleARuleInTheLimit_IsAnErrorAtItsSubject()
    {
        var host = HomeFeedTestHost.Load();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = new ColumnSpec { Type = "float64", Flow = true, Default = 0.0 };
        pipeline.Nodes["writer"] = new NodeSpec
        {
            Order = 850, Op = "ExpressionScorer@1", OnFailure = "fallback", Fallback = "backup", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" },
        };
        pipeline.Nodes["backup"] = new NodeSpec { Role = "fallback", Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "2.0" } };
        pipeline.Nodes["reader"] = new NodeSpec { Order = 900, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "col.x >= 0.0" } };
        var placements = new List<ExperimentPlacement>
        {
            Arms("a", i => $$"""{ "nodes": { "writer": { "config": { "expr": "{{i}}.5" } } } }"""),
            Arms("b", i => $$"""{ "nodes": { "backup": { "config": { "expr": "{{i}}.5" } } } }"""),
            Arms("c", i => $$"""{ "nodes": { "reader": { "order": {{901 + i}} } } }"""),
        };

        var within = PlanCompiler.Compile(With(host.Request, placements), host.Environment);
        Assert.True(within.Succeeded, string.Join("\n", within.Diagnostics.Where(d => d.IsError)));

        var compilation = PlanCompiler.Compile(With(host.Request, placements, maxCombinationsChecked: 1), host.Environment);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("COMBINATION_CHECK_LIMIT", "/columns/x"), (error.Code, error.Pointer));
        Assert.Contains("column 'x' read by 'reader'", error.Message, StringComparison.Ordinal);
        Assert.Contains("layer_a (changes node 'writer'); layer_b (changes node 'backup'); layer_c (changes node 'reader')", error.Message, StringComparison.Ordinal);

        static ExperimentPlacement Arms(string id, Func<int, string> patch) => new(Experiment(id, new JsonObject
        {
            ["t0"] = JsonNode.Parse(patch(0)), ["t1"] = JsonNode.Parse(patch(1)), ["t2"] = JsonNode.Parse(patch(2)),
        }), "layer_" + id);
    }

    /// <summary>
    /// Three list sources declare <c>pos</c> by writing it, nothing else does, and three arms each remove one: the name
    /// is declared everywhere but where the three meet. A nullable read needs no producer, only the declaration.
    /// </summary>
    [Theory]
    [InlineData("the output", 3, "NAME_NOT_DECLARED", "/output/columns/rank")]
    [InlineData("a node", 3, "NAME_NOT_DECLARED", "/nodes/reader")]
    [InlineData("a tap", 3, "TAP_COLUMN_NOT_PRODUCED", "/log_taps/audit")]
    [InlineData("a node, beside a fallback that writes it", 3, "NAME_NOT_DECLARED", "/nodes/reader")]
    [InlineData("the output", 2, null, null)]
    [InlineData("a node", 2, null, null)]
    [InlineData("a tap", 2, null, null)]
    public void PastTheLimit_AColumnOnlyItsWritersDeclare_LeftWithoutOneOnlyWhereThreeArmsMeet_IsRejected(
        string binding, int removed, string? error, string? pointer)
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        var placements = new List<ExperimentPlacement>();
        for (var i = 0; i < 3; i++)
        {
            pipeline.Nodes["s" + i] = Ranked(100 + i);
            if (i < removed)
            {
                placements.Add(Treatment("e" + i, $$"""{ "nodes": { "s{{i}}": null } }"""));
            }
        }

        Bind(pipeline, binding);
        placements.AddRange(Filters(11));

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        if (pointer is null)
        {
            Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics.Where(d => d.IsError).Take(5)));
            return;
        }

        var found = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal((error, "pipeline:home_feed with e0/t + e1/t + e2/t", pointer), (found.Code, found.Artifact, found.Pointer));
    }

    [Theory]
    [InlineData("the output")]
    [InlineData("a node")]
    [InlineData("a tap")]
    public void AtTheDesignScale_AColumnAPermanentWriterDeclares_IsBound_WhileArmsOfManyLayersAddWritersOfIt(string binding)
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Nodes["base"] = Ranked(100);
        Bind(pipeline, binding);

        var compilation = PlanCompiler.Compile(With(host.Request, TenLayersOfTen((layer, _) => RankedJson(200 + layer))), host.Environment);

        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics.Where(d => d.IsError).Take(5)));
        Assert.Equal(BaselineArmsAndPairs, compilation.Report.CombinationsChecked);
    }

    [Theory]
    [InlineData("filters that write nothing")]
    [InlineData("row sources that rank their own rows")]
    [InlineData("scorers of a column the output reads at the fallback's version")]
    [InlineData("row sources that rank their own rows, after a scorer ranked the rows before them")]
    [InlineData("filters, and an arm that makes the fallback read a parameter it declares")]
    [InlineData("filters, and an arm that makes the fallback read a feature it declares")]
    public void AtTheDesignScale_NodesOfManyLayers_FallingBackToOneFallback_AreAccepted(string nodes)
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        var (fallback, node) = nodes switch
        {
            _ when nodes.StartsWith("filters", StringComparison.Ordinal) => ("""{ "role": "fallback", "op": "ExpressionFilter@1", "config": { "predicate": "true" } }""",
                """ "op": "ExpressionFilter@1", "config": { "predicate": "true" } """),
            _ when nodes.StartsWith("row sources", StringComparison.Ordinal) => ("""{ "role": "fallback", "op": "ListSource@1", "config": { "ids": "[10]", "max_items": 1, "rank_col": "pos" } }""",
                """ "op": "ListSource@1", "config": { "ids": "[10]", "max_items": 1, "rank_col": "pos" } """),
            _ => ("""{ "role": "fallback", "op": "ExpressionScorer@1", "config": { "output_col": "x", "expr": "1.0" } }""",
                """ "op": "ExpressionScorer@1", "config": { "output_col": "x", "expr": "1.0" } """),
        };
        pipeline.Nodes["safe"] = ArtifactSerializer.Deserialize<NodeSpec>(fallback);
        if (nodes.StartsWith("scorers", StringComparison.Ordinal))
        {
            pipeline.Columns["x"] = new ColumnSpec { Type = "float64?", Flow = true };
            pipeline.Output.Columns["value"] = "col.x@safe ?? 0.0";
        }

        var placements = TenLayersOfTen((layer, e) =>
            $$"""{ "order": {{200 + (layer * 10) + e}}, "on_failure": "fallback", "fallback": "safe", {{node}} }""");
        if (nodes.EndsWith("ranked the rows before them", StringComparison.Ordinal))
        {
            pipeline.Columns["pos"] = new ColumnSpec { Type = "int64?" };
            pipeline.Nodes["seed"] = ArtifactSerializer.Deserialize<NodeSpec>("""{ "order": 5, "op": "ListSource@1", "config": { "ids": "[1]", "max_items": 1 } }""");
            pipeline.Nodes["first"] = new NodeSpec { Order = 50, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "pos", ["expr"] = "1" } };
        }
        else if (nodes.EndsWith("it declares", StringComparison.Ordinal))
        {
            placements[0] = new ExperimentPlacement(Experiment("e0_0", new JsonObject
            {
                ["t"] = JsonNode.Parse(nodes.Contains("parameter", StringComparison.Ordinal)
                    ? """{ "param_schema": { "extra": { "type": "int64" } }, "params": { "extra": 1 }, "nodes": { "safe": { "config": { "predicate": "param.extra > 0" } } } }"""
                    : """{ "derived_features": { "item.extra": { "type": "float64", "expr": "1.0" } }, "nodes": { "safe": { "config": { "predicate": "col.item.extra > 0.0" } } } }"""),
            }), "layer0");
        }

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics.Where(d => d.IsError).Take(5)));
        Assert.Equal(BaselineArmsAndPairs, compilation.Report.CombinationsChecked);
    }

    /// <summary>
    /// One arm moves the reader and changes whether it reads the column. Only where it reads counts: at 50 it binds
    /// nothing, and at 600, after the rows are appended, it no longer reads x.
    /// </summary>
    [Theory]
    [InlineData("binds a column a permanent writer declares, only where an arm moves it after that writer")]
    [InlineData("reads a column before rows are appended, and no longer where an arm moves it after them")]
    public void AtTheDesignScale_AReaderAnArmMoves_IsJudgedWhereItReads_WhileArmsOfManyLayersWriteTheColumn(string reader)
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        string moved, written;
        if (reader.StartsWith("binds", StringComparison.Ordinal))
        {
            pipeline.Nodes["base"] = Ranked(100);
            pipeline.Nodes["reader"] = new NodeSpec { Order = 50, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "true" } };
            moved = """{ "order": 400, "config": { "predicate": "(col.pos ?? 0) > 0" } }""";
            written = """ "op": "ListSource@1", "config": { "ids": "[10]", "max_items": 1, "rank_col": "pos" } """;
        }
        else
        {
            pipeline.Columns["x"] = new ColumnSpec { Type = "float64", Flow = true, Default = 0.0 };
            pipeline.Nodes["base"] = new NodeSpec { Order = 100, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" } };
            pipeline.Nodes["reader"] = new NodeSpec { Order = 400, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "col.x >= 0.0" } };
            pipeline.Nodes["tail"] = ArtifactSerializer.Deserialize<NodeSpec>("""{ "order": 500, "op": "ListSource@1", "config": { "ids": "[9001]", "max_items": 1 } }""");
            moved = """{ "order": 600, "config": { "predicate": "true" } }""";
            written = """ "op": "ExpressionScorer@1", "config": { "output_col": "x", "expr": "col.x + 1.0" } """;
        }

        var placements = TenLayersOfTen((layer, e) => $$"""{ "order": {{200 + (layer * 10) + e}}, {{written}} }""");
        placements[0] = new ExperimentPlacement(Experiment("e0_0", new JsonObject { ["t"] = JsonNode.Parse($$"""{ "nodes": { "reader": {{moved}} } }""") }), "layer0");

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics.Where(d => d.IsError).Take(5)));
        Assert.Equal(BaselineArmsAndPairs, compilation.Report.CombinationsChecked);
    }

    /// <summary>One arm moves the tap and drops x from it. Only where it logs x counts: after 400, behind the writer and before the rows.</summary>
    [Theory]
    [InlineData("before the writer of a column it no longer logs")]
    [InlineData("to the output, after rows are appended, no longer logging the column")]
    public void AtTheDesignScale_ATapAnArmMoves_IsJudgedWhereItLogsTheColumn_WhileArmsOfManyLayersWriteIt(string moved)
    {
        var late = moved.StartsWith("to the output", StringComparison.Ordinal);
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = late ? new ColumnSpec { Type = "float64", Flow = true, Default = 0.0 } : new ColumnSpec { Type = "float64?", Flow = true };
        pipeline.Nodes["base"] = new NodeSpec { Order = 100, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" } };
        pipeline.Nodes["early"] = new NodeSpec { Order = 50, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "true" } };
        pipeline.Nodes["mark"] = new NodeSpec { Order = 400, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "true" } };
        if (late)
        {
            pipeline.Nodes["tail"] = ArtifactSerializer.Deserialize<NodeSpec>("""{ "order": 500, "op": "ListSource@1", "config": { "ids": "[9001]", "max_items": 1 } }""");
        }

        pipeline.LogTaps["audit"] = ArtifactSerializer.Deserialize<LogTapSpec>(
            """{ "group": "all", "attach": { "after": "mark" }, "columns": { "x": "col.x", "id": "col.entity_id" } }""");
        var placements = TenLayersOfTen((layer, e) =>
            $$"""{ "order": {{200 + (layer * 10) + e}}, "op": "ExpressionScorer@1", "config": { "output_col": "x", "expr": "(col.x ?? 0.0) + 1.0" } }""");
        placements[0] = new ExperimentPlacement(Experiment("e0_0", new JsonObject
        {
            ["t"] = JsonNode.Parse(late
                ? """{ "log_taps": { "audit": { "attach": { "after": null, "output": true }, "columns": { "x": null } } } }"""
                : """{ "log_taps": { "audit": { "attach": { "after": "early" }, "columns": { "x": null } } } }"""),
        }), "layer0");

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics.Where(d => d.IsError).Take(5)));
        Assert.Equal(BaselineArmsAndPairs, compilation.Report.CombinationsChecked);
    }

    /// <summary>
    /// A tap at the output logs a feature a node of the baseline read. One arm appends rows after that node and reads the
    /// feature for them again; without the arm no row is appended there, with it its own reader covers them.
    /// </summary>
    [Fact]
    public void AtTheDesignScale_RowsAnArmAppendsAfterAFeaturesReader_AndReadsItForAgain_AreAccepted_WhileArmsOfManyLayersReadTheFeature()
    {
        static string Reads(int order) =>
            $$"""{ "order": {{order}}, "op": "ExpressionFilter@1", "config": { "predicate": "(col.item.category ?? '') != 'blocked'" } }""";
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Nodes["seed"] = ArtifactSerializer.Deserialize<NodeSpec>("""{ "order": 10, "op": "ListSource@1", "config": { "ids": "[1]", "max_items": 1 } }""");
        pipeline.Nodes["base"] = ArtifactSerializer.Deserialize<NodeSpec>(Reads(100));
        pipeline.LogTaps["audit"] = ArtifactSerializer.Deserialize<LogTapSpec>("""{ "group": "all", "attach": { "output": true }, "columns": { "c": "col.item.category" } }""");
        var placements = TenLayersOfTen((layer, e) => Reads(200 + (layer * 10) + e));
        placements[0] = new ExperimentPlacement(Experiment("e0_0", new JsonObject
        {
            ["t"] = JsonNode.Parse($$"""{ "nodes": { "extra": { "order": 350, "op": "ListSource@1", "config": { "ids": "[2]", "max_items": 1 } }, "refill": {{Reads(360)}} } }"""),
        }), "layer0");

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics.Where(d => d.IsError).Take(5)));
        Assert.Equal(BaselineArmsAndPairs, compilation.Report.CombinationsChecked);
    }

    /// <summary>
    /// A node and its fallback write nothing. One arm makes the node fall back to it, two more together make the fallback
    /// write x: neither of those two changes the node.
    /// </summary>
    [Fact]
    public void PastTheLimit_AFallbackThatOnlyThreeArmsTogetherLeaveWithOtherOutputsThanItsNode_IsFound()
    {
        var (request, environment) = JointFallbackRequest(extraLayers: 10);

        var compilation = PlanCompiler.Compile(request, environment);

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        var found = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("FALLBACK_OUTPUTS", "pipeline:home_feed with k/t + l/t + r/t", "/nodes/spare"), (found.Code, found.Artifact, found.Pointer));
    }

    /// <summary>
    /// One arm makes the tap log the writer's version, one moves the node it attaches after earlier, one moves the
    /// writer later: only the three together capture the tap before the writer runs.
    /// </summary>
    [Fact]
    public void PastTheLimit_ATapPinningAVersion_CapturedBeforeItsWriterOnlyWhereThreeArmsMeet_IsRejected()
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = new ColumnSpec { Type = "float64?" };
        pipeline.Nodes["writer"] = new NodeSpec { Order = 100, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" } };
        pipeline.Nodes["mark"] = new NodeSpec { Order = 400, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "true" } };
        pipeline.LogTaps["audit"] = ArtifactSerializer.Deserialize<LogTapSpec>("""{ "group": "all", "attach": { "after": "mark" }, "columns": { "id": "col.entity_id" } }""");
        var placements = new List<ExperimentPlacement>
        {
            Treatment("pin", """{ "log_taps": { "audit": { "columns": { "x": "col.x@writer" } } } }"""),
            Treatment("early", """{ "nodes": { "mark": { "order": 200 } } }"""),
            Treatment("late", """{ "nodes": { "writer": { "order": 300 } } }"""),
        };
        placements.AddRange(Filters(10));

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        var found = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("TAP_PINNED_NOT_PRODUCED", "experiment:pin", "/arms/t/log_taps/audit"), (found.Code, found.Artifact, found.Pointer));
    }

    /// <summary>
    /// Joint reads its input, the version of x that 'gate' wrote, only with both options on; a third arm makes 'gate'
    /// write another column.
    /// </summary>
    [Fact]
    public void PastTheLimit_APinnedVersion_OfANodeThatNoLongerWritesTheColumn_OnlyWhereThreeArmsMeet_IsRejected()
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = new ColumnSpec { Type = "float64?", Flow = true };
        pipeline.Columns["y"] = new ColumnSpec { Type = "float64?" };
        pipeline.Columns["z"] = new ColumnSpec { Type = "float64?" };
        pipeline.Nodes["gate"] = new NodeSpec { Order = 100, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" } };
        pipeline.Nodes["joint"] = new NodeSpec
        {
            Order = 850, Op = "Joint@1", Config = new JsonObject { ["left"] = false, ["right"] = false, ["output"] = "z", ["input"] = "col.x@gate ?? 0.0" },
        };
        var placements = new List<ExperimentPlacement>
        {
            Treatment("a", """{ "nodes": { "joint": { "config": { "left": true } } } }"""),
            Treatment("b", """{ "nodes": { "joint": { "config": { "right": true } } } }"""),
            Treatment("c", """{ "nodes": { "gate": { "config": { "output_col": "y" } } } }"""),
        };
        placements.AddRange(Filters(10));

        var compilation = PlanCompiler.Compile(With(host.Request, placements), JointEnvironment(host));

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        var found = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("VERSION_REF_UNKNOWN", "pipeline:home_feed with a/t + b/t + c/t", "/nodes/joint/config"), (found.Code, found.Artifact, found.Pointer));
    }

    /// <summary>Rows appended after everything that relies on x: the arms rewriting x before it decide nothing about them.</summary>
    [Theory]
    [InlineData("a reader")]
    [InlineData("a tap")]
    public void AtTheDesignScale_ARowSourceAfterEverythingRelyingOnAColumn_IsAccepted_WhileArmsOfManyLayersRewriteIt(string relying)
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = new ColumnSpec { Type = "float64", Flow = true, Default = 0.0 };
        pipeline.Nodes["base"] = new NodeSpec { Order = 100, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" } };
        pipeline.Nodes["reader"] = new NodeSpec
        {
            Order = 400, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = relying == "a reader" ? "col.x >= 0.0" : "true" },
        };
        if (relying == "a tap")
        {
            pipeline.LogTaps["audit"] = ArtifactSerializer.Deserialize<LogTapSpec>("""{ "group": "all", "attach": { "after": "reader" }, "columns": { "x": "col.x" } }""");
        }

        pipeline.Nodes["tail"] = ArtifactSerializer.Deserialize<NodeSpec>("""{ "order": 500, "op": "ListSource@1", "config": { "ids": "[9001]", "max_items": 1 } }""");

        var compilation = PlanCompiler.Compile(With(host.Request, TenLayersOfTen((layer, _) =>
            $$"""{ "order": {{200 + layer}}, "op": "ExpressionScorer@1", "config": { "output_col": "x", "expr": "col.x + 1.0" } }""")), host.Environment);

        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics.Where(d => d.IsError).Take(5)));
        Assert.Equal(BaselineArmsAndPairs, compilation.Report.CombinationsChecked);
    }

    /// <summary>
    /// Arm z breaks the output alone. Three other arms together leave the tap without y, and the search for that meets
    /// combinations holding z first (arm move loosens its bound).
    /// </summary>
    [Fact]
    public void PastTheLimit_AnArmThatFailsAlone_IsReportedAlone_AndDoesNotHideWhatThreeOtherArmsBreak()
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = new ColumnSpec { Type = "float64", Default = 0.0 };
        pipeline.Columns["y"] = new ColumnSpec { Type = "float64?", Flow = true };
        pipeline.Nodes["xbase"] = new NodeSpec { Order = 100, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" } };
        pipeline.Output.Columns["x"] = "col.x";
        var placements = new List<ExperimentPlacement>();
        for (var i = 0; i < 3; i++)
        {
            pipeline.Nodes["w" + i] = new NodeSpec { Order = 200 + i, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "y", ["expr"] = "1.0" } };
            placements.Add(Treatment("d" + i, $$"""{ "nodes": { "w{{i}}": null } }"""));
        }

        pipeline.Nodes["early"] = new NodeSpec { Order = 150, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "true" } };
        pipeline.Nodes["late"] = new NodeSpec { Order = 300, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "true" } };
        pipeline.LogTaps["audit"] = ArtifactSerializer.Deserialize<LogTapSpec>(
            """{ "group": "all", "attach": { "after": "late" }, "columns": { "y": "col.y", "id": "col.entity_id" } }""");
        placements.Add(Treatment("move", """{ "log_taps": { "audit": { "attach": { "after": "early" }, "columns": { "y": null } } } }"""));
        placements.Add(Treatment("z", """{ "nodes": { "xbase": null, "unused": { "order": 400, "op": "ExpressionScorer@1", "config": { "output_col": "y", "expr": "2.0" } } } }"""));
        placements.AddRange(Filters(8));

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        var errors = compilation.Diagnostics.Where(d => d.IsError).Select(d => (d.Code, d.Artifact, d.Pointer)).Order().ToList();
        Assert.Equal(
            [
                ("COLUMN_NO_PRODUCER", "pipeline:home_feed with z/t", "/output/columns/x"),
                ("TAP_COLUMN_NOT_PRODUCED", "pipeline:home_feed with d0/t + d1/t + d2/t", "/log_taps/audit"),
            ],
            errors);
    }

    [Fact]
    public void PastTheLimit_ACombinationFoundWithAnError_IsCountedOnce()
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = new ColumnSpec { Type = "float64", Flow = true, Default = 0.0 };
        pipeline.Output.Columns["x"] = "col.x";
        var placements = new List<ExperimentPlacement>();
        for (var i = 0; i < 3; i++)
        {
            pipeline.Nodes["s" + i] = new NodeSpec { Order = 100 + i, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" } };
            placements.Add(Treatment("e" + i, $$"""{ "nodes": { "s{{i}}": null } }"""));
        }

        placements.AddRange(Filters(10));

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        var found = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal("pipeline:home_feed with e0/t + e1/t + e2/t", found.Artifact);

        // The baseline, thirteen arms, their pairs, and the three together.
        Assert.Equal(1 + 13 + 78 + 1, compilation.Report.CombinationsChecked);
    }

    /// <summary>
    /// One arm appends rows after every writer of x, and with that no longer logs or reads x. Only what relies on x where
    /// the rows are appended counts.
    /// </summary>
    [Theory]
    [InlineData("a tap")]
    [InlineData("a reader")]
    public void AtTheDesignScale_AnArmAppendingRowsWithoutAColumn_AndNoLongerRelyingOnIt_IsAccepted_WhileArmsOfManyLayersRewriteIt(string relying)
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = new ColumnSpec { Type = "float64", Flow = true, Default = 0.0 };
        pipeline.Nodes["base"] = new NodeSpec { Order = 100, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" } };
        pipeline.Nodes["reader"] = new NodeSpec
        {
            Order = 400, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = relying == "a reader" ? "col.x >= 0.0" : "true" },
        };
        pipeline.LogTaps["audit"] = ArtifactSerializer.Deserialize<LogTapSpec>(relying == "a tap"
            ? """{ "group": "all", "attach": { "output": true }, "columns": { "x": "col.x", "id": "col.entity_id" } }"""
            : """{ "group": "all", "attach": { "output": true }, "columns": { "id": "col.entity_id" } }""");
        var placements = TenLayersOfTen((layer, e) =>
            $$"""{ "order": {{200 + (layer * 10) + e}}, "op": "ExpressionScorer@1", "config": { "output_col": "x", "expr": "col.x + 1.0" } }""");
        const string tail = """ "tail": { "order": 350, "op": "ListSource@1", "config": { "ids": "[9001]", "max_items": 1 } } """;
        placements[0] = new ExperimentPlacement(Experiment("e0_0", new JsonObject
        {
            ["t"] = JsonNode.Parse(relying == "a tap"
                ? $$"""{ "nodes": { {{tail}} }, "log_taps": { "audit": { "columns": { "x": null } } } }"""
                : $$"""{ "nodes": { {{tail}}, "reader": { "config": { "predicate": "true" } } } }"""),
        }), "layer0");

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics.Where(d => d.IsError).Take(5)));
        Assert.Equal(BaselineArmsAndPairs, compilation.Report.CombinationsChecked);
    }

    /// <summary>
    /// Arm a moves a row source behind the first writer of x, arm b removes the node that wrote x again for its rows, and
    /// arm c makes a tap or a node rely on x: the rows are relied on without x only where the three meet.
    /// </summary>
    [Theory]
    [InlineData("a tap")]
    [InlineData("a reader")]
    public void PastTheLimit_RowsLeftWithoutAColumn_ThatOnlyAnArmMakesSomethingRelyOn_AreRejectedWhereThreeArmsMeet(string relying)
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = new ColumnSpec { Type = "float64", Flow = true, Default = 0.0 };
        pipeline.Nodes["late"] = ArtifactSerializer.Deserialize<NodeSpec>("""{ "order": 840, "op": "ListSource@1", "config": { "ids": "[9001]", "max_items": 1 } }""");
        pipeline.Nodes["first"] = new NodeSpec { Order = 850, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "1.0" } };
        pipeline.Nodes["again"] = new NodeSpec { Order = 860, Op = "ExpressionScorer@1", Config = new JsonObject { ["output_col"] = "x", ["expr"] = "2.0" } };
        pipeline.Nodes["reader"] = new NodeSpec { Order = 900, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "true" } };
        pipeline.LogTaps["audit"] = ArtifactSerializer.Deserialize<LogTapSpec>("""{ "group": "all", "attach": { "after": "reader" }, "columns": { "id": "col.entity_id" } }""");
        var placements = new List<ExperimentPlacement>
        {
            Treatment("a", """{ "nodes": { "late": { "order": 855 } } }"""),
            Treatment("b", """{ "nodes": { "again": null } }"""),
            Treatment("c", relying == "a tap"
                ? """{ "log_taps": { "audit": { "columns": { "x": "col.x" } } } }"""
                : """{ "nodes": { "reader": { "config": { "predicate": "col.x >= 0.0" } } } }"""),
        };
        placements.AddRange(Filters(10));

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        var found = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("ROW_SOURCE_AFTER_COLUMN", "experiment:a", "/arms/t/nodes/late"), (found.Code, found.Artifact, found.Pointer));
        Assert.Contains("together with b/t, c/t", found.Message, StringComparison.Ordinal);
    }

    private static string ReadsCategory(int order) =>
        $$"""{ "order": {{order}}, "op": "ExpressionFilter@1", "config": { "predicate": "(col.item.category ?? '') != 'blocked'" } }""";

    /// <summary>
    /// A tap of the rows that entered a row source, or that it dropped, logs none of the rows it appends: a feature read
    /// before it is there for them all.
    /// </summary>
    [Theory]
    [InlineData("entered")]
    [InlineData("dropped")]
    public void AtTheDesignScale_ATapOfTheRowsThatEnteredARowSource_LogsAFeatureReadBeforeIt_WhileArmsOfManyLayersReadTheFeature(string scope)
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Nodes["seed"] = ArtifactSerializer.Deserialize<NodeSpec>("""{ "order": 10, "op": "ListSource@1", "config": { "ids": "[1]", "max_items": 1 } }""");
        pipeline.Nodes["base"] = ArtifactSerializer.Deserialize<NodeSpec>(ReadsCategory(100));
        pipeline.Nodes["more"] = ArtifactSerializer.Deserialize<NodeSpec>("""{ "order": 350, "op": "ListSource@1", "config": { "ids": "[2]", "max_items": 1 } }""");
        pipeline.LogTaps["audit"] = ArtifactSerializer.Deserialize<LogTapSpec>(
            $$"""{ "group": "all", "attach": { "after": "more" }, "rows": { "scope": "{{scope}}", "max_rows": 5 }, "columns": { "c": "col.item.category" } }""");

        var compilation = PlanCompiler.Compile(
            With(host.Request, TenLayersOfTen((layer, e) => ReadsCategory(200 + (layer * 10) + e))), host.Environment);

        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics.Where(d => d.IsError).Take(5)));
        Assert.Equal(BaselineArmsAndPairs, compilation.Report.CombinationsChecked);
    }

    /// <summary>
    /// Arm c makes the tap log a feature a node read at 100. Rows appended since are without it: by the position the tap
    /// is captured after (arms a and b make its fallback a row source), which only a tap of the surviving rows logs, or
    /// by a row source before it (arm a adds it, arm b removes the node that read the feature for its rows).
    /// </summary>
    [Theory]
    [InlineData("survived", "at the node the tap is captured after", true)]
    [InlineData("entered", "at the node the tap is captured after", false)]
    [InlineData("entered", "before the node the tap is captured after", true)]
    public void PastTheLimit_RowsAppendedAfterAFeaturesReader_AreRejectedWhereThreeArmsMeet_OnlyIfTheTapLogsThem(string scope, string appended, bool rejected)
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Nodes["seed"] = ArtifactSerializer.Deserialize<NodeSpec>("""{ "order": 10, "op": "ListSource@1", "config": { "ids": "[1]", "max_items": 1 } }""");
        pipeline.Nodes["base"] = ArtifactSerializer.Deserialize<NodeSpec>(ReadsCategory(100));
        pipeline.Nodes["refill"] = ArtifactSerializer.Deserialize<NodeSpec>(ReadsCategory(250));
        pipeline.Nodes["cap"] = new NodeSpec { Order = 300, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "true" } };
        pipeline.Nodes["spare"] = ArtifactSerializer.Deserialize<NodeSpec>("""{ "role": "fallback", "op": "ExpressionFilter@1", "config": { "predicate": "true" } }""");
        pipeline.LogTaps["audit"] = ArtifactSerializer.Deserialize<LogTapSpec>(
            $$"""{ "group": "all", "attach": { "after": "cap" }, "rows": { "scope": "{{scope}}", "max_rows": 5 }, "columns": { "id": "col.entity_id" } }""");
        var placements = appended.StartsWith("at the node", StringComparison.Ordinal)
            ? new List<ExperimentPlacement>
            {
                Treatment("a", """{ "nodes": { "spare": { "op": "ListSource@1", "config": { "predicate": null, "ids": "[2]", "max_items": 1 } } } }"""),
                Treatment("b", """{ "nodes": { "cap": { "on_failure": "fallback", "fallback": "spare" } } }"""),
            }
            : new List<ExperimentPlacement>
            {
                Treatment("a", """{ "nodes": { "extra": { "order": 200, "op": "ListSource@1", "config": { "ids": "[2]", "max_items": 1 } } } }"""),
                Treatment("b", """{ "nodes": { "refill": null } }"""),
            };
        placements.Add(Treatment("c", """{ "log_taps": { "audit": { "columns": { "c": "col.item.category" } } } }"""));
        placements.AddRange(Filters(10));

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        if (!rejected)
        {
            Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics.Where(d => d.IsError).Take(5)));
            return;
        }

        var found = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("TAP_FEATURE_NOT_FETCHED", "experiment:c"), (found.Code, found.Artifact));
        Assert.Contains("together with a/t, b/t", found.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A fallback an arm makes a row source appends wherever a node falls back to it. One does before the feature's
    /// reader; arm b makes the reader itself the second, and arm c removes the node that read the feature again.
    /// </summary>
    [Fact]
    public void PastTheLimit_AFallbackMadeARowSource_AppendingWhereASecondNodeFallsBackToIt_IsRejectedWhereThreeArmsMeet()
    {
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Nodes["seed"] = ArtifactSerializer.Deserialize<NodeSpec>("""{ "order": 10, "op": "ListSource@1", "config": { "ids": "[1]", "max_items": 1 } }""");
        pipeline.Nodes["aaa"] = ArtifactSerializer.Deserialize<NodeSpec>(
            """{ "order": 30, "op": "ExpressionFilter@1", "on_failure": "fallback", "fallback": "spare", "config": { "predicate": "true" } }""");
        pipeline.Nodes["reader"] = ArtifactSerializer.Deserialize<NodeSpec>(ReadsCategory(100));
        pipeline.Nodes["refill"] = ArtifactSerializer.Deserialize<NodeSpec>(ReadsCategory(250));
        pipeline.Nodes["spare"] = ArtifactSerializer.Deserialize<NodeSpec>("""{ "role": "fallback", "op": "ExpressionFilter@1", "config": { "predicate": "true" } }""");
        pipeline.LogTaps["audit"] = ArtifactSerializer.Deserialize<LogTapSpec>("""{ "group": "all", "attach": { "output": true }, "columns": { "c": "col.item.category" } }""");
        var placements = new List<ExperimentPlacement>
        {
            Treatment("a", """{ "nodes": { "spare": { "op": "ListSource@1", "config": { "predicate": null, "ids": "[2]", "max_items": 1 } } } }"""),
            Treatment("b", """{ "nodes": { "reader": { "on_failure": "fallback", "fallback": "spare" } } }"""),
            Treatment("c", """{ "nodes": { "refill": null } }"""),
        };
        placements.AddRange(Filters(10));

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        var found = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("TAP_FEATURE_NOT_FETCHED", "pipeline:home_feed with a/t + b/t + c/t", "/log_taps/audit"), (found.Code, found.Artifact, found.Pointer));
    }

    /// <summary>
    /// A tap logs a request column where it is captured, at 300. Arms a and b remove two of its writers before that and
    /// arm c moves the third behind it; one more writes it at 400, after the tap.
    /// </summary>
    [Fact]
    public void PastTheLimit_ATapLoggingARequestColumn_CapturedBeforeEveryWriterOnlyWhereThreeArmsMeet_IsRejected()
    {
        static NodeSpec Counts(int order) => ArtifactSerializer.Deserialize<NodeSpec>(
            $$"""{ "order": {{order}}, "op": "RequestAggregate@1", "config": { "values": { "n": { "fn": "count" } } } }""");
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.RequestColumns["n"] = new ColumnSpec { Type = "int64", Flow = true };
        pipeline.Nodes["w1"] = Counts(100);
        pipeline.Nodes["w2"] = Counts(120);
        pipeline.Nodes["w3"] = Counts(140);
        pipeline.Nodes["last"] = Counts(400);
        pipeline.Nodes["mark"] = new NodeSpec { Order = 300, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "true" } };
        pipeline.LogTaps["audit"] = ArtifactSerializer.Deserialize<LogTapSpec>("""{ "group": "all", "attach": { "after": "mark" }, "context": { "n": "req.n" } }""");
        var placements = new List<ExperimentPlacement>
        {
            Treatment("a", """{ "nodes": { "w1": null } }"""),
            Treatment("b", """{ "nodes": { "w2": null } }"""),
            Treatment("c", """{ "nodes": { "w3": { "order": 350 } } }"""),
        };
        placements.AddRange(Filters(10));

        var compilation = PlanCompiler.Compile(With(host.Request, placements), host.Environment);

        Assert.False(compilation.Report.CombinationCheckExhaustive);
        var found = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("TAP_COLUMN_NOT_PRODUCED", "pipeline:home_feed with a/t + b/t + c/t", "/log_taps/audit"), (found.Code, found.Artifact, found.Pointer));
    }

    private static (PlanCompileRequest Request, PlanEnvironment Environment) JointFallbackRequest(
        int extraLayers, int? maxCombinationsChecked = null, bool nodeAddedByTheArm = false)
    {
        const string node = """ "order": 100, "op": "ExpressionFilter@1", "config": { "predicate": "true" } """;
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        pipeline.Columns["x"] = new ColumnSpec { Type = "float64?" };
        if (!nodeAddedByTheArm)
        {
            pipeline.Nodes["node"] = ArtifactSerializer.Deserialize<NodeSpec>($$"""{ {{node}} }""");
        }

        pipeline.Nodes["spare"] = ArtifactSerializer.Deserialize<NodeSpec>("""{ "role": "fallback", "op": "Joint@1", "config": { "output": "x" } }""");
        var placements = new List<ExperimentPlacement>
        {
            Treatment("k", $$"""{ "nodes": { "node": { {{(nodeAddedByTheArm ? node + "," : string.Empty)}} "on_failure": "fallback", "fallback": "spare" } } }"""),
            Treatment("l", """{ "nodes": { "spare": { "config": { "left": true } } } }"""),
            Treatment("r", """{ "nodes": { "spare": { "config": { "right": true } } } }"""),
        };
        placements.AddRange(Filters(extraLayers));
        return (With(host.Request, placements, maxCombinationsChecked), JointEnvironment(host));
    }

    /// <summary>The sample without its nodes, taps and output: only what a test adds decides its data flow.</summary>
    private static HomeFeedTestHost Bare()
    {
        var host = HomeFeedTestHost.Load();
        var pipeline = host.Request.Pipeline;
        pipeline.Nodes.Clear();
        pipeline.LogTaps.Clear();
        pipeline.Output.Columns.Clear();
        pipeline.Output.Values.Clear();
        return host;
    }

    /// <summary>A row source that declares the nullable column <c>pos</c> by writing it.</summary>
    private static NodeSpec Ranked(int order) => ArtifactSerializer.Deserialize<NodeSpec>(RankedJson(order));

    private static string RankedJson(int order) =>
        $$"""{ "order": {{order}}, "op": "ListSource@1", "config": { "ids": "[10]", "max_items": 1, "rank_col": "pos" } }""";

    private static void Bind(PipelineArtifact pipeline, string binding)
    {
        switch (binding)
        {
            case "the output":
                pipeline.Output.Columns["rank"] = "col.pos ?? 0";
                break;
            case "a node":
                pipeline.Nodes["reader"] = new NodeSpec { Order = 900, Op = "ExpressionFilter@1", Config = new JsonObject { ["predicate"] = "(col.pos ?? 0) >= 0" } };
                break;
            case "a node, beside a fallback that writes it":
                // What a fallback writes declares nothing for a node of the timeline.
                Bind(pipeline, "a node");
                pipeline.Nodes["spare"] = ArtifactSerializer.Deserialize<NodeSpec>(
                    """{ "role": "fallback", "op": "ListSource@1", "config": { "ids": "[10]", "max_items": 1, "rank_col": "pos" } }""");
                break;
            default:
                pipeline.LogTaps["audit"] = ArtifactSerializer.Deserialize<LogTapSpec>("""{ "group": "all", "attach": { "output": true }, "columns": { "pos": "col.pos" } }""");
                break;
        }
    }

    /// <summary>
    /// What ten layers of ten arms are checked in when no rule needs more: the baseline, each arm, and each pair of arms
    /// of two layers.
    /// </summary>
    private const int BaselineArmsAndPairs = 1 + 100 + (45 * 100);

    /// <summary>Ten layers of ten experiments, each adding one node.</summary>
    private static List<ExperimentPlacement> TenLayersOfTen(Func<int, int, string> node)
    {
        var placements = new List<ExperimentPlacement>();
        for (var layer = 0; layer < 10; layer++)
        {
            for (var e = 0; e < 10; e++)
            {
                placements.Add(new ExperimentPlacement(
                    Experiment($"e{layer}_{e}", new JsonObject { ["t"] = JsonNode.Parse($$"""{ "nodes": { "n{{layer}}_{{e}}": {{node(layer, e)}} } }""") }), "layer" + layer));
            }
        }

        return placements;
    }

    private static (PlanCompileRequest Request, PlanEnvironment Environment) SecondProducerRequest(int extraLayers, string other)
    {
        // A row source writes x only for the rows it appends: the node writing every row after it is the second producer.
        var rowSource = other == "a row source before it";
        var host = Bare();
        var pipeline = host.Request.Pipeline;
        if (other.EndsWith("fallback writes every row", StringComparison.Ordinal))
        {
            // Two row sources and a fallback that is one: a adds the first, b makes the second fall back, c makes the
            // fallback a scorer, which writes x for the first one's rows as well.
            pipeline.Columns["x"] = new ColumnSpec { Type = "int64?" };
            pipeline.Nodes["late"] = ArtifactSerializer.Deserialize<NodeSpec>(RankedJson(850).Replace("pos", "x", StringComparison.Ordinal));
            pipeline.Nodes["spare"] = ArtifactSerializer.Deserialize<NodeSpec>(
                """{ "role": "fallback", "op": "ListSource@1", "config": { "ids": "[10]", "max_items": 1, "rank_col": "x" } }""");
            var arms = new List<ExperimentPlacement>
            {
                Treatment("a", $$"""{ "nodes": { "early": {{RankedJson(800).Replace("pos", "x", StringComparison.Ordinal)}} } }"""),
                Treatment("b", """{ "nodes": { "late": { "on_failure": "fallback", "fallback": "spare" } } }"""),
                Treatment("c", """{ "nodes": { "spare": { "op": "ExpressionScorer@1", "config": { "ids": null, "max_items": null, "rank_col": null, "output_col": "x", "expr": "1" } } } }"""),
            };
            arms.AddRange(Filters(extraLayers));
            return (With(host.Request, arms), JointEnvironment(host));
        }

        pipeline.Columns["x"] = new ColumnSpec { Type = rowSource ? "int64?" : "float64?" };
        pipeline.Nodes["joint"] = new NodeSpec { Order = 850, Op = "Joint@1", Config = new JsonObject { ["left"] = false, ["right"] = false, ["output"] = "x" } };
        var placements = new List<ExperimentPlacement>
        {
            Treatment("a", """{ "nodes": { "joint": { "config": { "left": true } } } }"""),
            Treatment("b", """{ "nodes": { "joint": { "config": { "right": true } } } }"""),
            Treatment("c", rowSource
                ? """{ "nodes": { "other": { "order": 800, "op": "ListSource@1", "config": { "ids": "[10]", "max_items": 1, "rank_col": "x" } } } }"""
                : """{ "nodes": { "other": { "order": 900, "op": "ExpressionScorer@1", "config": { "output_col": "x", "expr": "2.0" } } } }"""),
        };
        placements.AddRange(Filters(extraLayers));
        return (With(host.Request, placements), JointEnvironment(host));
    }

    internal static PlanEnvironment JointEnvironment(HomeFeedTestHost host) =>
        new() { BaseDirectory = host.Root, Operators = OperatorRegistry.CreateDefault().Add(new JointFactory()) };

    internal static IEnumerable<ExperimentPlacement> Filters(int count)
    {
        for (var i = 0; i < count; i++)
        {
            yield return Treatment("f" + i, $$"""{ "nodes": { "filter{{i}}": { "order": {{1000 + (i * 10)}}, "op": "ExpressionFilter@1", "config": { "predicate": "true" } } } }""");
        }
    }

    internal static ExperimentPlacement Treatment(string id, string patch) =>
        new(Experiment(id, new JsonObject { ["t"] = JsonNode.Parse(patch) }), "layer_" + id);

    public sealed class JointConfig
    {
        public bool Left { get; init; }

        public bool Right { get; init; }

        public required string Output { get; init; }

        public string? Input { get; init; }
    }

    /// <summary>
    /// A node whose data flow two options decide together, so it depends on two layers at once.
    /// </summary>
    private sealed class JointFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("Joint", 1, Effects.ColumnWriter, typeof(JointConfig), "Writes or reads when both options are on.");

        public Operator? Compile(OperatorCompileContext context)
        {
            var config = context.BindConfig<JointConfig>();
            if (config is null)
            {
                return null;
            }

            var both = config.Left && config.Right;
            if (config.Input is null && !both)
            {
                return new Joint(null, default);
            }

            if (!context.TryWriteColumn(config.Output, "/output", null, out var output))
            {
                return null;
            }

            var source = both && config.Input is { } input ? input : "1.0";
            var expression = context.CompileExpression(source, "/input", CompileOptions.Score);
            return expression is null ? null : new Joint(expression, output);
        }

        private sealed class Joint(CompiledExpression? expression, OutputColumn output) : Operator
        {
            public override ValueTask ExecuteAsync(OperatorContext context)
            {
                expression?.Evaluate(context.EvalContext, context.LiveRows, context.Output(output));
                return ValueTask.CompletedTask;
            }
        }
    }

    internal static ExperimentArtifact Experiment(string id, JsonObject arms) => ArtifactSerializer.Deserialize<ExperimentArtifact>(new JsonObject
    {
        ["experiment_id"] = id,
        ["pipeline_id"] = "home_feed",
        ["owner"] = "t",
        ["description"] = "d",
        ["expires_at"] = "2099-01-01",
        ["arms"] = arms,
    }.ToJsonString());

    internal static PlanCompileRequest With(
        PlanCompileRequest r, IReadOnlyList<ExperimentPlacement> placements, int? maxCombinationsChecked = null, bool validateArmsIndependently = false) => new()
    {
        Pipeline = r.Pipeline,
        Catalog = r.Catalog,
        Bindings = r.Bindings,
        Tables = r.Tables,
        Policy = r.Policy,
        Experiments = placements,
        ManifestId = r.ManifestId,
        ValidateArmsIndependently = validateArmsIndependently, // off by default: with a thousand arms the bound under test is the node's, not each arm's compile
        MaxCombinationsChecked = maxCombinationsChecked ?? r.MaxCombinationsChecked,
    };
}
