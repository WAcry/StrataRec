using System.Collections.Concurrent;
using StrataRec.Artifacts.Model;
using StrataRec.Core.Bindings;
using StrataRec.Core.Diagnostics;
using StrataRec.Core.Columns;
using StrataRec.Core.Keys;
using StrataRec.Core.Types;
using StrataRec.Core.Values;
using StrataRec.Experiments.Compilation;
using StrataRec.Features.Connectors;
using StrataRec.Hosting.Workspace;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Operators;
using StrataRec.Pipeline.Planning;
using StrataRec.Pipeline.Sources;

namespace StrataRec.UnitTests.Pipeline;

public sealed class WhereTests
{
    private const string Seed = """ "seed": { "order": 100, "op": "ListSource@1", "config": { "ids": "[4, 1, 3, 2]", "max_items": 10 } } """;

    [Fact]
    public async Task AScopedWriter_WritesTheRowsWhereHoldsFor_AndTheOthersAreMissing()
    {
        var plan = Compile($$"""
            {{Seed}},
            "ads": { "order": 200, "op": "ExpressionScorer@1", "where": "col.entity_id >= 3",
                     "config": { "output_col": "c", "expr": "col.item.price * 1.0" } }
            """, """ "c": "col.c ?? -1.0" """, columns: """ "c": { "type": "float64?" } """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([4L, 1, 3, 2], Ids(result));
        Assert.Equal([400.0, -1, 300, -1], Column(result, "c"));
    }

    [Fact]
    public async Task AScopedRewrite_KeepsTheValuesOfTheOtherRows()
    {
        var plan = Compile($$"""
            {{Seed}},
            "base": { "order": 200, "op": "ExpressionScorer@1", "config": { "output_col": "score", "expr": "col.item.weight * 1.0" } },
            "boost": { "order": 300, "op": "ExpressionScorer@1", "where": "col.entity_id >= 3",
                       "config": { "output_col": "score", "expr": "col.score * 2.0" } }
            """, """ "score": "col.score", "base": "col.score@base", "boost": "col.score@boost" """,
            columns: """ "score": { "type": "float64", "flow": true, "default": 0 } """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([80.0, 10, 60, 20], Column(result, "score"));
        Assert.Equal([40.0, 10, 30, 20], Column(result, "base"));
        Assert.Equal([80.0, 10, 60, 20], Column(result, "boost"));
    }

    [Fact]
    public async Task AScopedFilter_DropsOnlyAmongItsRows_AndTheRankingStays()
    {
        var plan = Compile($$"""
            {{Seed}},
            "drop": { "order": 200, "op": "ExpressionFilter@1", "where": "col.entity_id >= 3", "config": { "predicate": "col.entity_id == 4" } }
            """, """ "w": "col.item.weight" """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([4L, 1, 2], Ids(result));
    }

    [Fact]
    public async Task AScopedRequestWriter_SeesOnlyItsRows()
    {
        var plan = Compile($$"""
            {{Seed}},
            "count": { "order": 200, "op": "RequestAggregate@1", "where": "col.item.weight >= 30",
                       "config": { "values": { "ads": { "fn": "sum", "of": "col.item.price" } } } }
            """, """ "w": "col.item.weight" """, requestColumns: """ "ads": { "type": "int64?" } """, values: """ "ads": "req.ads" """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(700, result.Values["ads"].AsInt64());
    }

    [Fact]
    public async Task TheOperatorsFeatures_AreFetchedForItsRowsOnly_AndWhatWhereReadsForEveryRow()
    {
        var connectors = new KeyLog();
        var plan = Compile($$"""
            {{Seed}},
            "ads": { "order": 200, "op": "ExpressionScorer@1", "where": "col.item.weight >= 30",
                     "config": { "output_col": "c", "expr": "col.item.price * 1.0" } }
            """, """ "c": "col.c ?? -1.0" """, columns: """ "c": { "type": "float64?" } """, connectors: connectors);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([400.0, -1, 300, -1], Column(result, "c"));
        Assert.Equal([1L, 2, 3, 4], connectors.Keys("weights"));
        Assert.Equal([3L, 4], connectors.Keys("prices"));
    }

    [Fact]
    public async Task BranchesWithWhere_FetchForTheirRowsAtOnce()
    {
        // Each fetch waits until both have started: one after the other would not end.
        var connectors = new KeyLog(meet: 2);
        var plan = Compile($$"""
            {{Seed}},
            "scores": { "order": 200, "op": "ParallelColumns@1" },
            "a": { "role": "branch", "of": "scores", "op": "ExpressionScorer@1", "where": "col.entity_id <= 2",
                   "config": { "output_col": "a", "expr": "col.item.weight * 1.0" } },
            "b": { "role": "branch", "of": "scores", "op": "ExpressionScorer@1", "where": "col.entity_id >= 3",
                   "config": { "output_col": "b", "expr": "col.item.price * 1.0" } }
            """, """ "a": "col.a ?? -1.0", "b": "col.b ?? -1.0" """, columns: """ "a": { "type": "float64?" }, "b": { "type": "float64?" } """,
            connectors: connectors);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([-1.0, 10, -1, 20], Column(result, "a"));
        Assert.Equal([400.0, -1, 300, -1], Column(result, "b"));
        Assert.Equal([1L, 2], connectors.Keys("weights"));
        Assert.Equal([3L, 4], connectors.Keys("prices"));
    }

    [Theory]
    [InlineData(", \"where\": \"col.entity_id == 4\"", new long[] { 1, 4 }, new[] { 80.0, -1, -1, -1 })]
    [InlineData("", new long[] { 1, 2, 3, 4 }, new[] { 80.0, 20, 60, 40 })] // b's fetch of every row is in flight already
    public async Task BranchesWithWhere_ThatReadOneSource_FetchTheirRowsInOneCall(string bWhere, long[] keys, double[] b)
    {
        var connectors = new KeyLog();
        var plan = Compile($$"""
            {{Seed}},
            "scores": { "order": 200, "op": "ParallelColumns@1" },
            "a": { "role": "branch", "of": "scores", "op": "ExpressionScorer@1", "where": "col.entity_id == 1",
                   "config": { "output_col": "a", "expr": "col.item.weight * 1.0" } },
            "b": { "role": "branch", "of": "scores", "op": "ExpressionScorer@1"{{bWhere}},
                   "config": { "output_col": "b", "expr": "col.item.weight * 2.0" } }
            """, """ "a": "col.a ?? -1.0", "b": "col.b ?? -1.0" """, columns: """ "a": { "type": "float64?" }, "b": { "type": "float64?" } """,
            connectors: connectors);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([-1.0, 10, -1, -1], Column(result, "a"));
        Assert.Equal(b, Column(result, "b"));
        Assert.Equal(keys, connectors.Keys("weights"));
        Assert.Equal(1, connectors.Calls("weights"));
    }

    [Fact]
    public async Task AFallback_FetchesForTheRowsOfItsNodeOnly()
    {
        var connectors = new KeyLog();
        var plan = Compile($$"""
            {{Seed}},
            "n": { "order": 200, "op": "Write@1", "where": "col.entity_id >= 3", "on_failure": "fallback", "fallback": "fb",
                   "config": { "column": "c", "value": 1, "fail": true } },
            "fb": { "role": "fallback", "op": "ExpressionScorer@1", "config": { "output_col": "c", "expr": "col.item.price * 1.0" } }
            """, """ "c": "col.c ?? -1.0" """, columns: """ "c": { "type": "float64?" } """, connectors: connectors);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([400.0, -1, 300, -1], Column(result, "c"));
        Assert.Equal([3L, 4], connectors.Keys("prices"));
    }

    [Fact]
    public async Task ANodeThatHoldsForNoRow_StillRuns_OnNone()
    {
        var plan = Compile($$"""
            {{Seed}},
            "ads": { "order": 200, "op": "ExpressionScorer@1", "where": "col.entity_id > 99",
                     "config": { "output_col": "c", "expr": "col.item.price * 1.0" } }
            """, """ "c": "col.c ?? -1.0" """, columns: """ "c": { "type": "float64?" } """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([-1.0, -1, -1, -1], Column(result, "c"));
        Assert.Equal(NodeOutcomeKind.Succeeded, Outcome(result, "ads").Kind);
    }


    [Fact]
    public async Task AWriteToRowsWhereLeavesOut_IsUndone_AndTheFallbackWorksOnTheSameRows()
    {
        var plan = Compile($$"""
            {{Seed}},
            "base": { "order": 150, "op": "ExpressionScorer@1", "config": { "output_col": "score", "expr": "col.item.weight * 1.0" } },
            "n": { "order": 200, "op": "Write@1", "where": "col.entity_id >= 3", "on_failure": "fallback", "fallback": "fb",
                   "config": { "column": "score", "value": 1, "fail": true } },
            "fb": { "role": "fallback", "op": "Write@1", "config": { "column": "score", "value": 7, "every_row": true } },
            "first": { "order": 300, "op": "Write@1", "where": "col.entity_id >= 3", "config": { "column": "c", "value": 5, "every_row": true } }
            """, """ "score": "col.score", "c": "col.c ?? -1.0" """,
            columns: """ "score": { "type": "float64", "flow": true, "default": 0 }, "c": { "type": "float64?" } """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(NodeOutcomeKind.Fallback, Outcome(result, "n").Kind);
        Assert.Equal([7.0, 10, 7, 20], Column(result, "score"));
        Assert.Equal([5.0, -1, 5, -1], Column(result, "c"));
    }

    [Theory]
    [InlineData("\"on_failure\": \"skip\"", "where could not be evaluated: feature fetch failed")]
    [InlineData("\"on_failure\": \"fallback\", \"fallback\": \"fb\"", "fallback 'fb': where could not be evaluated: feature fetch failed")]
    public async Task AWhereThatCannotBeEvaluated_RunsNeitherTheNodeNorItsFallback(string onFailure, string told)
    {
        var plan = Compile($$"""
            {{Seed}},
            "n": { "order": 200, "op": "Write@1", "where": "(col.item.lost ?? 0) > 1", {{onFailure}}, "config": { "column": "c", "value": 1 } },
            "fb": { "role": "fallback", "op": "Write@1", "on_failure": "skip", "config": { "column": "c", "value": 7 } }
            """, """ "c": "col.c ?? -1.0" """, columns: """ "c": { "type": "float64?" } """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([-1.0, -1, -1, -1], Column(result, "c"));
        var outcome = Outcome(result, "n");
        Assert.Equal(NodeOutcomeKind.Failed, outcome.Kind);
        Assert.Contains(told, outcome.Detail);
    }

    [Fact]
    public async Task AnExperimentOnWhatWhereReads_IsTriggered_EvenWhenTheNodeFailsOnItsRowsFeatures()
    {
        // Arm 'on' takes no row, so the node fetches nothing and runs; 'control' takes rows whose feature fails. Both
        // arms are exposed alike.
        var plan = Compile($$"""
            {{Seed}},
            "n": { "order": 200, "op": "ExpressionScorer@1", "where": "col.entity_id >= param.least", "on_failure": "skip",
                   "config": { "output_col": "c", "expr": "col.item.lost * 1.0" } }
            """, """ "c": "col.c ?? -1.0" """, columns: """ "c": { "type": "float64?" } """,
            experiments: [("e", """ { "params": { "least": 99 } } """)]);

        foreach (var arm in new[] { "e/control", "e/on" })
        {
            var result = await Run(plan, plan.ArmsFromIds([arm]));

            Assert.True(result.Succeeded, result.Error);
            Assert.Equal(["e"], result.TriggeredExperiments);
        }
    }

    [Fact]
    public async Task ABranchWithWhere_WritesItsRows_AndFetchesForThemOnly()
    {
        var connectors = new KeyLog();
        var plan = Compile($$"""
            {{Seed}},
            "scores": { "order": 200, "op": "ParallelColumns@1" },
            "a": { "role": "branch", "of": "scores", "op": "ExpressionScorer@1", "where": "col.entity_id >= 3",
                   "config": { "output_col": "a", "expr": "col.item.price * 1.0" } },
            "b": { "role": "branch", "of": "scores", "op": "ExpressionScorer@1", "config": { "output_col": "b", "expr": "col.item.weight * 1.0" } }
            """, """ "a": "col.a ?? -1.0", "b": "col.b ?? -1.0" """, columns: """ "a": { "type": "float64?" }, "b": { "type": "float64?" } """,
            connectors: connectors);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([400.0, -1, 300, -1], Column(result, "a"));
        Assert.Equal([40.0, 10, 30, 20], Column(result, "b"));
        Assert.Equal([3L, 4], connectors.Keys("prices"));
    }

    [Fact]
    public async Task AFilterBranchWithWhere_KeepsTheRowsItDidNotSee()
    {
        var plan = Compile($$"""
            {{Seed}},
            "filters": { "order": 200, "op": "ParallelFilters@1" },
            "f": { "role": "branch", "of": "filters", "op": "ExpressionFilter@1", "where": "col.entity_id >= 3", "config": { "predicate": "col.entity_id == 4" } },
            "g": { "role": "branch", "of": "filters", "op": "ExpressionFilter@1", "config": { "predicate": "col.entity_id != 1" } }
            """, """ "w": "col.item.weight" """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([4L, 2], Ids(result));
    }

    [Fact]
    public async Task ARowOutsideWhere_IsExplainedAsSuch_WithItsRankAmongAllRows()
    {
        var plan = Compile($$"""
            {{Seed}},
            "drop": { "order": 200, "op": "ExpressionFilter@1", "where": "col.entity_id >= 3", "config": { "predicate": "col.entity_id == 4" } }
            """, """ "w": "col.item.weight" """);

        var outside = (await Explain(plan, 2)).Steps.Single(s => s.Node == "drop");
        var dropped = (await Explain(plan, 3)).Steps.Single(s => s.Node == "drop");
        var kept = (await Explain(plan, 4)).Steps.Single(s => s.Node == "drop");

        Assert.Equal((ExplainStepKind.Skipped, "outside where: col.entity_id >= 3 is false", ExplainChange.Stayed, 4, 3),
            (outside.Kind, outside.Detail, outside.Change, outside.RankBefore, outside.Rank));
        Assert.Equal((ExplainStepKind.Ran, ExplainChange.Dropped, "dropped: col.entity_id == 4 is false"), (dropped.Kind, dropped.Change, dropped.Reason));
        Assert.Equal((ExplainStepKind.Ran, ExplainChange.Stayed, 1, 1, "kept: col.entity_id == 4 is true"),
            (kept.Kind, kept.Change, kept.RankBefore, kept.Rank, kept.Reason));
    }

    [Fact]
    public void ANonNullableRewrite_NeedsTheRowsAppendedSinceTheColumnWasWrittenCovered()
    {
        var compilation = TryCompile($$"""
            {{Seed}},
            "base": { "order": 200, "op": "ExpressionScorer@1", "config": { "output_col": "score", "expr": "col.item.weight * 1.0" } },
            "more": { "order": 250, "op": "ListSource@1", "config": { "ids": "[9]", "max_items": 1 } },
            "boost": { "order": 300, "op": "ExpressionScorer@1", "where": "col.entity_id >= 3", "config": { "output_col": "score", "expr": "col.score * 2.0" } }
            """, """ "w": "col.item.weight" """, columns: """ "score": { "type": "float64", "flow": true, "default": 0 } """);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Contains("'boost'", error.Message);
    }

    [Fact]
    public void AnArmThatAddsWhere_IsCheckedAsTheBaselineIs()
    {
        var compilation = TryCompile($$"""
            {{Seed}},
            "ads": { "order": 200, "op": "ExpressionScorer@1", "config": { "output_col": "c", "expr": "1.0" } }
            """, """ "c": "col.c" """, columns: """ "c": { "type": "float64", "default": 0 } """,
            experiments: [("e", """ { "nodes": { "ads": { "where": "col.entity_id >= 3" } } } """)]);

        Assert.Contains(compilation.Diagnostics, d => d.IsError && d.Code == "COLUMN_NO_PRODUCER");
    }

    [Theory]
    [InlineData("col.item.weight", true)]
    [InlineData("col.item.price", false)]
    public void ATapAfterANodeWithWhere_LogsOnlyWhatItFetchedForEveryRow(string logged, bool accepted)
    {
        var compilation = TryCompile($$"""
            {{Seed}},
            "ads": { "order": 200, "op": "ExpressionScorer@1", "where": "col.item.weight >= 30",
                     "config": { "output_col": "c", "expr": "col.item.price * 1.0" } }
            """, """ "c": "col.c ?? -1.0" """, columns: """ "c": { "type": "float64?" } """,
            taps: $$""" "t": { "group": "all", "attach": { "after": "ads" }, "columns": { "v": "{{logged}}" } } """);

        Assert.Equal(accepted, compilation.Succeeded);
        if (!accepted)
        {
            Assert.Equal("TAP_FEATURE_NOT_FETCHED", Assert.Single(compilation.Diagnostics, d => d.IsError).Code);
        }
    }

    [Fact]
    public async Task AnAggregateOverNoRows_InScope_CountsNone()
    {
        var plan = Compile($$"""
            {{Seed}},
            "count": { "order": 200, "op": "RequestAggregate@1", "where": "col.entity_id > 99",
                       "config": { "values": { "ads": { "fn": "count" } } } }
            """, """ "w": "col.item.weight" """, requestColumns: """ "ads": { "type": "int64" } """, values: """ "ads": "req.ads" """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(0, result.Values["ads"].AsInt64());
    }

    [Theory]
    [InlineData("""
        "fb": { "role": "fallback", "op": "ExpressionScorer@1", "where": "col.entity_id >= 3", "config": { "output_col": "c", "expr": "1.0" } },
        "n": { "order": 200, "op": "ExpressionScorer@1", "on_failure": "fallback", "fallback": "fb", "config": { "output_col": "c", "expr": "2.0" } }
        """, "/nodes/fb/where")]
    [InlineData("""
        "more": { "order": 200, "op": "ListSource@1", "where": "col.entity_id >= 3", "config": { "ids": "[9]", "max_items": 1 } }
        """, "/nodes/more/where")]
    [InlineData("""
        "top": { "order": 200, "op": "TopK@1", "where": "col.entity_id >= 3", "config": { "score_col": "item.weight", "k": 1 } }
        """, "/nodes/top/where")]
    [InlineData("""
        "all": { "order": 200, "op": "ParallelColumns@1", "where": "col.entity_id >= 3" },
        "one": { "role": "branch", "of": "all", "op": "ExpressionScorer@1", "config": { "output_col": "c", "expr": "1.0" } }
        """, "/nodes/all/where")]
    [InlineData("""
        "n": { "order": 200, "op": "ExpressionFilter@1", "where": "col.entity_id >= 3", "on_failure": "fallback", "fallback": "fb", "config": { "predicate": "true" } },
        "fb": { "role": "fallback", "op": "ListSource@1", "config": { "ids": "[9]", "max_items": 1 } }
        """, "/nodes/fb")]
    [InlineData("""
        "n": { "order": 200, "op": "ExpressionFilter@1", "where": "col.entity_id >= 3", "on_failure": "fallback", "fallback": "fb", "config": { "predicate": "true" } },
        "fb": { "role": "fallback", "op": "TopK@1", "config": { "score_col": "item.weight", "k": 2 } }
        """, "/nodes/fb")]
    public void Where_IsRefused_OnANodeThatDoesNotChooseAmongTheRows(string nodes, string pointer)
    {
        var compilation = TryCompile($"{Seed}, {nodes}", """ "w": "col.item.weight" """, columns: """ "c": { "type": "float64?" } """);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("WHERE_NOT_ALLOWED", pointer), (error.Code, error.Pointer));
    }

    [Fact]
    public void ANonNullableColumn_ThatNothingWritesBefore_IsRefused_ForTheRowsWhereLeavesOut()
    {
        var compilation = TryCompile($$"""
            {{Seed}},
            "ads": { "order": 200, "op": "ExpressionScorer@1", "where": "col.entity_id >= 3", "config": { "output_col": "c", "expr": "1.0" } }
            """, """ "w": "col.item.weight" """, columns: """ "c": { "type": "float64", "default": 0 } """);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("COLUMN_NO_PRODUCER", "/nodes/ads"), (error.Code, error.Pointer));
    }

    [Theory]
    [InlineData("col.entity_id")]
    [InlineData("(col.c@seed ?? 0.0) > 0.0")]
    [InlineData("(col.c@ads ?? 0.0) > 0.0")]
    public void AWhereThatCannotBeRead_IsRefused_AtWhere(string where)
    {
        var compilation = TryCompile($$"""
            {{Seed}},
            "ads": { "order": 200, "op": "ExpressionScorer@1", "where": "{{where}}", "config": { "output_col": "c", "expr": "1.0" } }
            """, """ "w": "col.item.weight" """, columns: """ "c": { "type": "float64?" } """);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal("/nodes/ads/where", error.Pointer);
    }

    [Fact]
    public void TooManyCombinations_ForAVersionReadOnlyInWhere_AreRefused_AtWhere()
    {
        var compilation = TryCompile($$"""
            {{Seed}},
            "w": { "order": 200, "op": "Write@1", "config": { "column": "c", "value": 1 } },
            "n": { "order": 300, "op": "ExpressionFilter@1", "where": "(col.c@w ?? 0.0) > 0.0", "config": { "predicate": "true" } }
            """, """ "w": "col.item.weight" """, columns: """ "c": { "type": "float64?" } """, experiments:
            [
                ("value", """ { "nodes": { "w": { "config": { "value": 2 } } } } """),
                ("slow", """ { "nodes": { "w": { "timeout_ms": 100 } } } """),
                ("late", """ { "nodes": { "n": { "timeout_ms": 100 } } } """),
            ], maxChecks: 4);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("COMBINATION_CHECK_LIMIT", "/nodes/n/where"), (error.Code, error.Pointer));
    }

    [Fact]
    public void AnArmThatAddsWhere_ToANodeWhoseFallbackOrdersRows_IsRefused()
    {
        var compilation = TryCompile($$"""
            {{Seed}},
            "n": { "order": 200, "op": "ExpressionFilter@1", "on_failure": "fallback", "fallback": "fb", "config": { "predicate": "true" } },
            "fb": { "role": "fallback", "op": "TopK@1", "config": { "score_col": "item.weight", "k": 2 } }
            """, """ "w": "col.item.weight" """, experiments: [("e", """ { "nodes": { "n": { "where": "col.entity_id >= 3" } } } """)]);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("WHERE_NOT_ALLOWED", "/nodes/fb"), (error.Code, error.Pointer));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(4)]
    public void ATapOfAContextFeature_ThatOnlyScopedReadsFetch_IsCheckedInEveryCombination(int? maxChecks)
    {
        // Each arm keeps one scorer from reading item.adjusted, the only reader of user.factor: with all three on, the tap reads it unfetched.
        string[] names = ["a", "b", "c"];
        var nodes = new List<string> { Seed };
        var experiments = new List<(string, string)>();
        for (var i = 0; i < names.Length; i++)
        {
            nodes.Add($$"""
                "{{names[i]}}": { "order": {{200 + i}}, "op": "ExpressionScorer@1", "where": "col.entity_id > 0",
                                 "config": { "output_col": "{{names[i]}}", "expr": "col.item.adjusted * 1.0" } }
                """);
            experiments.Add((names[i], $$""" { "nodes": { "{{names[i]}}": { "config": { "expr": "1.0" } } } } """));
        }

        var compilation = TryCompile(string.Join(", ", nodes), """ "w": "col.item.weight" """,
            columns: """ "a": { "type": "float64?" }, "b": { "type": "float64?" }, "c": { "type": "float64?" } """, experiments: [.. experiments],
            taps: """ "t": { "group": "all", "attach": { "output": true }, "columns": { "f": "ctx.user.factor" } } """, maxChecks: maxChecks);

        Assert.Contains(compilation.Diagnostics, d => d.IsError && d.Code == "TAP_FEATURE_NOT_FETCHED");
    }

    [Fact]
    public async Task AnOperatorExplainingItself_SeesTheRanksAndRowsOfItsWhere()
    {
        var plan = Compile($$"""
            {{Seed}},
            "n": { "order": 200, "op": "Write@1", "where": "col.entity_id >= 3", "config": { "column": "c", "value": 1 } },
            "after": { "order": 300, "op": "Write@1", "config": { "column": "d", "value": 2 } }
            """, """ "w": "col.item.weight" """, columns: """ "c": { "type": "float64?" }, "d": { "type": "float64?" } """);

        var result = await new PipelineExecutor().ExecuteAsync(plan, new PipelineRequest
        {
            RequestId = "r", Inputs = new RequestInputs(), Deadline = TimeSpan.FromSeconds(20), ExplainIds = [EntityKey.FromInt64(2), EntityKey.FromInt64(3)],
        }, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var outside = result.Explanation!.Candidates[0].Steps.Single(s => s.Node == "n");
        var inside = result.Explanation.Candidates[1].Steps.Single(s => s.Node == "n");
        Assert.Equal((ExplainStepKind.Skipped, (string?)null), (outside.Kind, outside.Reason));
        Assert.Equal((ExplainStepKind.Ran, 3, "rank 2 of 2; 1 target seen"), (inside.Kind, inside.Rank, inside.Reason));
        var next = result.Explanation.Candidates[0].Steps.Single(s => s.Node == "after");
        Assert.Equal((ExplainStepKind.Ran, 4, "rank 4 of 4; 2 target seen"), (next.Kind, next.Rank, next.Reason));
    }

    private static async Task<CandidateExplanation> Explain(ExecutionPlan plan, long id)
    {
        var result = await new PipelineExecutor().ExecuteAsync(plan, new PipelineRequest
        {
            RequestId = "r", Inputs = new RequestInputs(), Deadline = TimeSpan.FromSeconds(20), ExplainIds = [EntityKey.FromInt64(id)],
        }, TestContext.Current.CancellationToken);
        Assert.True(result.Succeeded, result.Error);
        return Assert.Single(result.Explanation!.Candidates);
    }

    private static double[] Column(PipelineResult result, string name) => result.Items.Select(i => i.Columns[name].AsFloat64()).ToArray();

    private static long[] Ids(PipelineResult result) => result.Items.Select(i => i.Id.Int64Value).ToArray();

    private static NodeOutcome Outcome(PipelineResult result, string node) => result.Outcomes.Single(o => o.NodeId == node);

    internal static ValueTask<PipelineResult> Run(ExecutionPlan plan, RequestArms arms = default) =>
        new PipelineExecutor().ExecuteAsync(plan, new PipelineRequest
        {
            RequestId = "r",
            Inputs = new RequestInputs(),
            Deadline = TimeSpan.FromSeconds(20),
            Arms = arms,
        });

    internal static ExecutionPlan Compile(
        string nodes, string outputColumns, string? columns = null, string? requestColumns = null, string? values = null, KeyLog? connectors = null,
        (string Id, string Patch)[]? experiments = null)
    {
        var compilation = TryCompile(nodes, outputColumns, columns, requestColumns, values, experiments, connectors);
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        return compilation.Plan!;
    }

    private static PlanCompilation TryCompile(
        string nodes, string outputColumns, string? columns = null, string? requestColumns = null, string? values = null,
        (string Id, string Patch)[]? experiments = null, KeyLog? connectors = null, string? taps = null, int? maxChecks = null)
    {
        var root = Directory.CreateTempSubdirectory("stratarec-where-").FullName;
        Write(root, "catalog/c.jsonc", """
            { "catalog_id": "c", "entities": { "item": { "key": "col.entity_id" }, "user": { "key": "ctx.request.uid" } },
              "derived_features": { "item.adjusted": { "type": "int64", "expr": "col.entity_id + ctx.user.factor" } },
              "features": { "user.factor": { "type": "int64", "source": "weights", "field": "weight", "default": 0 },
                            "item.weight": { "type": "int64", "source": "weights", "field": "weight", "default": 0 },
                            "item.price": { "type": "int64", "source": "prices", "field": "price", "default": 0 },
                            "item.lost": { "type": "int64", "source": "broken", "field": "weight" } } }
            """);
        Write(root, "bindings/local.jsonc", """
            { "environment": "local", "sources": { "weights": { "connector": "memory@1", "data_file": "fixtures/items.json", "timeout_ms": 30000 },
                                                   "prices": { "connector": "memory@1", "data_file": "fixtures/items.json", "timeout_ms": 30000 },
                                                   "broken": { "connector": "memory@1", "data_file": "fixtures/items.json", "timeout_ms": 30000, "fail": true } } }
            """);
        Write(root, "fixtures/items.json", """
            { "1": { "weight": 10, "price": 100 }, "2": { "weight": 20, "price": 200 }, "3": { "weight": 30, "price": 300 }, "4": { "weight": 40, "price": 400 } }
            """);
        Write(root, "pipelines/p.jsonc", $$"""
            { "pipeline_id": "p", "entity_key_type": "int64", "request_schema": { "uid": { "type": "int64?" } },
              "columns": { {{columns}} },
              "request_columns": { {{requestColumns}} },
              "param_schema": { "k": { "type": "int64" }, "least": { "type": "int64" } },
              "params": { "k": 100, "least": 3 },
              "nodes": { {{nodes}} },
              "funnel_groups": { "all": { "key": ["ctx.request.id"], "rate": 1.0 } },
              "log_taps": { {{taps}} },
              "output": { "limit_param": "k", "columns": { {{outputColumns}} }, "values": { {{values}} } } }
            """);
        var release = new List<string>();
        foreach (var (id, patch) in experiments ?? [])
        {
            Write(root, $"experiments/{id}.jsonc", $$"""
                { "experiment_id": "{{id}}", "pipeline_id": "p", "owner": "t", "description": "d", "expires_at": "2099-01-01",
                  "arms": { "control": {}, "on": {{patch}} } }
                """);
            release.Add($"\"{id}\": {{ \"layer\": \"{id}\" }}");
        }

        Write(root, "releases/p.local.jsonc", $$"""
            { "pipeline_id": "p", "environment": "local", "catalog": "c", "bindings": "local", "experiments": { {{string.Join(", ", release)}} } }
            """);

        var diagnostics = new DiagnosticBag();
        var request = ConfigWorkspace.Load(root, diagnostics).CreateCompileRequest("p", "local", diagnostics);
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Items));
        if (maxChecks is { } most)
        {
            request = new PlanCompileRequest
            {
                Pipeline = request!.Pipeline, Catalog = request.Catalog, Bindings = request.Bindings, Tables = request.Tables, Pipelines = request.Pipelines,
                Policy = request.Policy, Experiments = request.Experiments, ManifestId = request.ManifestId, ArtifactIds = request.ArtifactIds,
                MaxCombinationsChecked = most,
            };
        }

        var environment = new PlanEnvironment { BaseDirectory = root, Operators = OperatorRegistry.CreateDefault().Add(new WriteFactory()) };
        if (connectors is not null)
        {
            environment = environment with { Bindings = PlanEnvironment.DefaultBindings().Add(connectors) };
        }

        return PlanCompiler.Compile(request!, environment);
    }

    private static void Write(string root, string path, string content)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private sealed class WriteConfig
    {
        public required string Column { get; init; }

        public double Value { get; init; }

        public bool Fail { get; init; }

        public bool EveryRow { get; init; }
    }

    /// <summary><c>Write@1</c>: writes a value to the live rows, or to every row the table stores; or fails.</summary>
    private sealed class WriteFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("Write", 1, Effects.ColumnWriter, typeof(WriteConfig), "Writes a value.");

        public Operator? Compile(OperatorCompileContext context) =>
            context.BindConfig<WriteConfig>() is { } config && context.TryWriteColumn(config.Column, "/column", ColumnType.Float64, out var output)
                ? new Write(config, output)
                : null;

        private sealed class Write(WriteConfig config, OutputColumn output) : Operator, IExplainableOperator
        {
            public void Explain(ExplainContext context)
            {
                var seen = 0;
                for (var t = 0; t < context.Count; t++)
                {
                    seen += context.WasAlive(t) ? 1 : 0;
                }

                for (var t = 0; t < context.Count; t++)
                {
                    context.Reason(t, $"rank {context.Rank(t)} of {context.LiveRows.Length}; {seen} target seen");
                }
            }

            public override ValueTask ExecuteAsync(OperatorContext context)
            {
                if (config.Fail)
                {
                    throw new InvalidOperationException("told to fail");
                }

                var buffer = (ScalarColumn<double>)context.Output(output);
                if (config.EveryRow)
                {
                    for (var row = 0; row < context.Table.PhysicalRowCount; row++)
                    {
                        buffer.Set(row, config.Value);
                    }
                }
                else
                {
                    foreach (var row in context.LiveRows)
                    {
                        buffer.Set(row, config.Value);
                    }
                }

                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>memory@1, noting the keys each source was asked for.</summary>
    /// <param name="meet">When set, each fetch waits until this many have started (for a few seconds at most).</param>
    internal sealed class KeyLog(int meet = 0) : IBindingFactory<IFeatureSourceConnector>
    {
        private readonly MemoryFeatureConnectorFactory _inner = new();
        private readonly ConcurrentDictionary<string, ConcurrentBag<long>> _keys = new();
        private readonly ConcurrentDictionary<string, int> _calls = new();
        private readonly TaskCompletionSource _met = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;

        private bool Meets => meet > 0;

        public string Type => _inner.Type;

        public Type SettingsType => _inner.SettingsType;

        public long[] Keys(string source) => _keys.TryGetValue(source, out var keys) ? keys.Order().ToArray() : [];

        public int Calls(string source) => _calls.GetValueOrDefault(source);

        public IFeatureSourceConnector Create(BindingContext context) =>
            new Connector(_inner.Create(context), _keys.GetOrAdd(context.Name, _ => new()), this, context.Name);

        private async ValueTask Meet()
        {
            if (meet > 0)
            {
                if (Interlocked.Increment(ref _started) >= meet)
                {
                    _met.TrySetResult();
                }

                await _met.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        private sealed class Connector(IFeatureSourceConnector inner, ConcurrentBag<long> keys, KeyLog log, string source) : IFeatureSourceConnector
        {
            public string ConnectorType => inner.ConnectorType;

            public bool Supports(EntityKeyLayout layout) => inner.Supports(layout);

            public ValueTask<FetchStatus> FetchAsync(
                EntityKeyBatch batch, ReadOnlyMemory<CompiledFieldBinding> fields, IFeatureBatchWriter writer, CancellationToken cancellationToken)
            {
                for (var i = 0; i < batch.Count; i++)
                {
                    keys.Add(batch.Key(i, 0).Int64Value);
                }

                log._calls.AddOrUpdate(source, 1, static (_, n) => n + 1);
                return log.Meets ? Met(batch, fields, writer, cancellationToken) : inner.FetchAsync(batch, fields, writer, cancellationToken);
            }

            private async ValueTask<FetchStatus> Met(
                EntityKeyBatch batch, ReadOnlyMemory<CompiledFieldBinding> fields, IFeatureBatchWriter writer, CancellationToken cancellationToken)
            {
                await log.Meet();
                return await inner.FetchAsync(batch, fields, writer, cancellationToken);
            }
        }
    }
}
