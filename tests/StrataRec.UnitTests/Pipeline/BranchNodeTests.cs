using System.Collections.Concurrent;
using System.Diagnostics;
using StrataRec.Artifacts.Model;
using StrataRec.Core.Diagnostics;
using StrataRec.Core.Keys;
using StrataRec.Core.Memory;
using StrataRec.Core.Services;
using StrataRec.Core.Types;
using StrataRec.Core.Values;
using StrataRec.Experiments.Compilation;
using StrataRec.Hosting.Workspace;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Operators;
using StrataRec.Pipeline.Planning;
using StrataRec.Pipeline.Replay;

namespace StrataRec.UnitTests.Pipeline;

public sealed class BranchNodeTests
{
    private const string Seed = """ "seed": { "order": 100, "op": "ListSource@1", "config": { "ids": "[1, 2, 3, 4]", "max_items": 10 } } """;

    private const string Nullable = """ "s.a": { "type": "float64?" }, "s.b": { "type": "float64?" }, "s.c": { "type": "float64?" } """;

    private static string Branch(string id, string column, double value, string node = "", string config = "", string group = "") => $$"""
        "{{id}}": { "role": "branch", "of": "scores", "op": "Meet@1",
                    "config": { "column": "{{column}}", "value": {{value}}, "group": "{{group}}" {{config}} } {{node}} }
        """;

    private static string Scores(string parent = "", string a = "", string aConfig = "", string group = "") => $$"""
        {{Seed}}, "scores": { "order": 200, "op": "ParallelColumns@1" {{parent}} },
        {{Branch("a", "s.a", 1, a, aConfig, group)}}, {{Branch("b", "s.b", 2, group: group)}}
        """;

    [Fact]
    public async Task BranchesOfOneNode_RunAtTheSameTime_AndTheirColumnsAreThereAfterIt()
    {
        // Each branch waits until both have started: one after the other would never end.
        var plan = Compile(Scores(group: Meeting.Of(2)), """ "a": "col.s.a", "b": "col.s.b" """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([1.0, 1.0, 1.0, 1.0], Column(result, "a"));
        Assert.Equal([2.0, 2.0, 2.0, 2.0], Column(result, "b"));
        Assert.Equal(["seed", "a", "b", "scores"], result.Outcomes.Select(o => o.NodeId));
        Assert.All(result.Outcomes, o => Assert.Equal(NodeOutcomeKind.Succeeded, o.Kind));
        Assert.Equal("a", Outcome(result, "a").ProducedBy);
    }

    [Fact]
    public async Task ABranchThatFails_FailsItsParent_AndNothingOfItsSiblingsIsPublished()
    {
        var plan = Compile(
            Scores(parent: """, "on_failure": "skip" """, aConfig: """, "fail": true """),
            """ "a": "col.s.a ?? -1.0", "b": "col.s.b ?? -1.0", "pinned": "col.s.b@b ?? -1.0" """, columns: Nullable);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([-1.0, -1.0, -1.0, -1.0], Column(result, "b"));
        Assert.Equal([-1.0, -1.0, -1.0, -1.0], Column(result, "pinned"));
        Assert.Equal(NodeOutcomeKind.Failed, Outcome(result, "a").Kind);
        Assert.Equal(NodeOutcomeKind.Succeeded, Outcome(result, "b").Kind);
        Assert.Null(Outcome(result, "b").ProducedBy);
        Assert.Contains("not applied", Outcome(result, "b").Detail);
        Assert.Equal(NodeOutcomeKind.Failed, Outcome(result, "scores").Kind);
        Assert.Contains("branch 'a' failed", Outcome(result, "scores").Detail);
    }

    [Fact]
    public async Task ABranchSkippedOnFailure_LeavesItsSiblings_AndTheParentIsDegraded()
    {
        var plan = Compile(
            Scores(a: """, "on_failure": "skip" """, aConfig: """, "fail": true """),
            """ "a": "col.s.a ?? -1.0", "b": "col.s.b ?? -1.0" """, columns: Nullable);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([-1.0, -1.0, -1.0, -1.0], Column(result, "a"));
        Assert.Equal([2.0, 2.0, 2.0, 2.0], Column(result, "b"));
        Assert.Equal(NodeOutcomeKind.Failed, Outcome(result, "a").Kind);
        Assert.Equal(NodeOutcomeKind.Degraded, Outcome(result, "scores").Kind);
    }

    [Fact]
    public async Task ABranchsFallback_RunsInItsPlace_AndItsVersionIsTheOnePublished()
    {
        var plan = Compile(Scores(a: """, "on_failure": "fallback", "fallback": "a_backup" """, aConfig: """, "fail": true """) + """
            , "a_backup": { "role": "fallback", "op": "Meet@1", "config": { "column": "s.a", "value": 7.0 } }
            """, """ "a": "col.s.a", "of_fallback": "col.s.a@a_backup ?? -1.0", "of_branch": "col.s.a@a ?? -1.0", "b": "col.s.b" """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([7.0, 7.0, 7.0, 7.0], Column(result, "a"));
        Assert.Equal([7.0, 7.0, 7.0, 7.0], Column(result, "of_fallback"));
        Assert.Equal([-1.0, -1.0, -1.0, -1.0], Column(result, "of_branch"));
        Assert.Equal(NodeOutcomeKind.Fallback, Outcome(result, "a").Kind);
        Assert.Equal("a_backup", Outcome(result, "a").ProducedBy);
    }

    [Fact]
    public async Task ABranchWhoseConditionIsFalse_IsSkipped_AndItsSiblingsRun()
    {
        var plan = Compile(Scores(a: """, "when": "(ctx.request.user ?? '') == 'x'" """), """ "a": "col.s.a ?? -1.0", "b": "col.s.b ?? -1.0" """, columns: Nullable);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([-1.0, -1.0, -1.0, -1.0], Column(result, "a"));
        Assert.Equal([2.0, 2.0, 2.0, 2.0], Column(result, "b"));
        Assert.Equal(NodeOutcomeKind.SkippedWhen, Outcome(result, "a").Kind);
        Assert.Equal(NodeOutcomeKind.Succeeded, Outcome(result, "scores").Kind);
    }

    [Fact]
    public async Task ABranchPastItsTimeout_TimesOut_WhileItsSiblingsFinish()
    {
        var plan = Compile(
            Scores(a: """, "timeout_ms": 20, "on_failure": "skip" """, aConfig: """, "hang": true """),
            """ "a": "col.s.a ?? -1.0", "b": "col.s.b ?? -1.0" """, columns: Nullable);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([2.0, 2.0, 2.0, 2.0], Column(result, "b"));
        Assert.Equal(NodeOutcomeKind.Failed, Outcome(result, "a").Kind);
        Assert.Contains("timed out after 20 ms", Outcome(result, "a").Detail);
    }

    [Fact]
    public async Task ARequestColumnABranchWrites_IsPublishedWithItsParent()
    {
        var plan = Compile($$"""
            {{Seed}}, "scores": { "order": 200, "op": "ParallelColumns@1" },
            "note": { "role": "branch", "of": "scores", "op": "Note@1", "config": { "column": "decision", "text": "kept" } }
            """, """ "id": "col.entity_id" """, requestColumns: """ "decision": { "type": "string" } """, values: """ "decision": "req.decision" """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("kept", result.Values["decision"].AsString());
    }

    [Fact]
    public async Task ParallelFilters_KeepsTheRowsEveryBranchKept_AndAFailedBranchDropsNone()
    {
        var plan = Compile($$"""
            {{Seed}}, "filters": { "order": 200, "op": "ParallelFilters@1" },
            "odd": { "role": "branch", "of": "filters", "op": "Drop@1", "config": { "ids": [1, 3], "group": "{{Meeting.Of(2)}}" } },
            "low": { "role": "branch", "of": "filters", "op": "Drop@1", "config": { "ids": [1, 2], "group": "{{Meeting.Last}}" } },
            "broken": { "role": "branch", "of": "filters", "on_failure": "skip", "op": "Drop@1", "config": { "ids": [4], "fail": true } }
            """, """ "id": "col.entity_id" """);

        // Fresh arrays: scratch a pool hands out again may hold anything, which would hide a mask the node did not set.
        var result = await Run(plan, pool: new Scale());

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([4L], Ids(result));
        Assert.Equal(NodeOutcomeKind.Degraded, Outcome(result, "filters").Kind);
        Assert.Equal((4, 2), (Outcome(result, "odd").RowsIn, Outcome(result, "odd").RowsOut));
        Assert.Equal((4, 1), (Outcome(result, "filters").RowsIn, Outcome(result, "filters").RowsOut));
    }

    private const string Recall = """
        "recall": { "order": 200, "op": "ParallelSources@1", "config": { "source_col": "from" } },
        "hot": { "role": "branch", "of": "recall", "order": 2, "op": "ListSource@1",
                 "config": { "ids": "[30, 2, 31]", "max_items": 10, "values": { "w": "[0.3, 0.2, 0.31]" } } },
        "new": { "role": "branch", "of": "recall", "order": 1, "op": "ListSource@1",
                 "config": { "ids": "[40, 30, 1]", "max_items": 10, "values": { "w": "[0.4, 0.33, 0.1]" } } }
        """;

    [Fact]
    public async Task ParallelSources_AppendsEachBranchsRowsInBranchOrder_SkippingKeysAlreadySeen()
    {
        // 'new' comes first by its order, whatever the node ids: it keeps 30. Keys 1 and 2 are the request's already.
        var plan = Compile(Seed + ", " + Recall, """ "from": "col.from ?? 'seed'", "w": "col.w ?? 0.0" """, columns: """ "from": { "type": "string?" } """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([1L, 2, 3, 4, 40, 30, 31], Ids(result));
        Assert.Equal(["seed", "seed", "seed", "seed", "new", "new", "hot"], result.Items.Select(i => i.Columns["from"].AsString()));
        Assert.Equal([0.0, 0.0, 0.0, 0.0, 0.4, 0.33, 0.31], Column(result, "w"));
        Assert.Equal(["seed", "new", "hot", "recall"], result.Outcomes.Select(o => o.NodeId));
        Assert.Equal((0, 3), (Outcome(result, "hot").RowsIn, Outcome(result, "hot").RowsOut));
        Assert.Equal((4, 7), (Outcome(result, "recall").RowsIn, Outcome(result, "recall").RowsOut));
    }

    [Theory]
    [InlineData("take", new long[] { 1, 2, 9, 10, 12 })]
    [InlineData("quotas.off", new long[] { 12 })]
    public async Task ParallelSources_TakesNoMoreThanItsLimit_AndAFailedBranchBringsNothing(string limit, long[] ids)
    {
        // 'tail' leaves room in the table after the node: the limit, not the room, stops it. A limit without a value takes none.
        var plan = Compile($$"""
            "recall": { "order": 200, "op": "ParallelSources@1", "config": { "limit_param": "{{limit}}" } },
            "x": { "role": "branch", "of": "recall", "op": "ListSource@1", "config": { "ids": "[1, 2, 3]", "max_items": 2 } },
            "y": { "role": "branch", "of": "recall", "on_failure": "skip", "op": "ListSource@1",
                   "config": { "ids": "[7, 8]", "max_items": 5, "values": { "w": "[0.1]" } } },
            "z": { "role": "branch", "of": "recall", "op": "ListSource@1", "config": { "ids": "[2, 9, 10, 11]", "max_items": 4 } },
            "tail": { "order": 300, "op": "ListSource@1", "config": { "ids": "[12]", "max_items": 1 } }
            """, """ "id": "col.entity_id" """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(ids, Ids(result));
        Assert.Equal(NodeOutcomeKind.Failed, Outcome(result, "y").Kind);
        Assert.Equal(NodeOutcomeKind.Degraded, Outcome(result, "recall").Kind);
    }

    [Fact]
    public async Task ParallelSources_FillsTheRowOfAKeySeveralBranchesBring_WithWhatTheOthersWrote()
    {
        // 30 is the row 'new' brought; 'hot' fills its 'h', not its 'w'. Key 1 was the request's before the node: not filled.
        var plan = Compile(Seed + "," + """
            "recall": { "order": 200, "op": "ParallelSources@1", "config": { "source_col": "from" } },
            "hot": { "role": "branch", "of": "recall", "order": 2, "op": "ListSource@1",
                     "config": { "ids": "[30, 31, 1]", "max_items": 10, "values": { "h": "[0.3, 0.31, 0.1]", "w": "[3.0, 4.0, 5.0]" } } },
            "new": { "role": "branch", "of": "recall", "order": 1, "op": "ListSource@1",
                     "config": { "ids": "[40, 30]", "max_items": 10, "values": { "n": "[0.4, 0.33]", "w": "[1.0, 2.0]" } } }
            """, """ "from": "col.from ?? 'seed'", "n": "col.n ?? -1.0", "h": "col.h ?? -1.0", "w": "col.w ?? -1.0" """,
            columns: """ "from": { "type": "string?" }, "n": { "type": "float64?" }, "h": { "type": "float64?" } """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([1L, 2, 3, 4, 40, 30, 31], Ids(result));
        Assert.Equal(["seed", "seed", "seed", "seed", "new", "new", "hot"], result.Items.Select(i => i.Columns["from"].AsString()));
        Assert.Equal([-1.0, -1.0, -1.0, -1.0, 0.4, 0.33, -1.0], Column(result, "n"));
        Assert.Equal([-1.0, -1.0, -1.0, -1.0, -1.0, 0.3, 0.31], Column(result, "h"));
        Assert.Equal([-1.0, -1.0, -1.0, -1.0, 1.0, 2.0, 4.0], Column(result, "w"));
        Assert.Equal((4, 7), (Outcome(result, "recall").RowsIn, Outcome(result, "recall").RowsOut));
    }

    [Theory]
    [InlineData("""{ "role": "branch", "of": "recall", "when": "(ctx.request.user ?? '') == 'x'", "op": "ListSource@1", "config": { "ids": "[7]", "max_items": 5 } }""", "Failed")]
    [InlineData("""{ "role": "branch", "of": "recall", "on_failure": "skip", "op": "ListSource@1", "config": { "ids": "[7]", "max_items": 5, "values": { "w": "[0.1, 0.2]" } } }""", "Failed")]
    [InlineData("""{ "role": "branch", "of": "recall", "op": "ServiceSource@1", "config": { "service": "s", "limit_param": "none" } }""", "Failed")]
    [InlineData("""{ "role": "branch", "of": "recall", "op": "ListSource@1", "config": { "ids": "[7]", "max_items": 5 } }""", "Degraded")]
    public async Task ParallelSources_Fails_WhenItsBranchesBroughtNoRow_AndOneFailed(string other, string outcome)
    {
        var plan = Compile($$"""
            {{Seed}},
            "recall": { "order": 200, "op": "ParallelSources@1", "on_failure": "skip" },
            "x": { "role": "branch", "of": "recall", "on_failure": "skip", "op": "ListSource@1", "config": { "ids": "[9]", "max_items": 5, "values": { "w": "[0.1, 0.2]" } } },
            "y": {{other}}
            """, """ "id": "col.entity_id" """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(Enum.Parse<NodeOutcomeKind>(outcome), Outcome(result, "recall").Kind);
        Assert.Equal(outcome == "Failed" ? [1L, 2, 3, 4] : [1L, 2, 3, 4, 7], Ids(result));
        Assert.Contains(outcome == "Failed" ? "brought no row, and 'x' failed: " : "branch 'x': ", Outcome(result, "recall").Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AServicesRows_JoinOtherSources_AsABranch_WithItsRanksOnTheKeysTheyShare()
    {
        var plan = Compile("""
            "recall": { "order": 100, "op": "ParallelSources@1", "config": { "source_col": "from" } },
            "picked": { "role": "branch", "of": "recall", "order": 1, "op": "ListSource@1", "config": { "ids": "[2, 50]", "max_items": 5 } },
            "services": { "role": "branch", "of": "recall", "order": 2, "op": "ServiceSource@1",
                          "config": { "service": "s", "limit_param": "quotas.s", "rank_col": "s.rank" } }
            """, """ "from": "col.from", "rank": "col.s.rank ?? 0" """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([2L, 50, 7, 8], Ids(result));
        Assert.Equal(["picked", "picked", "services", "services"], result.Items.Select(i => i.Columns["from"].AsString()));
        Assert.Equal([2L, 0, 1, 3], result.Items.Select(i => i.Columns["rank"].AsInt64()));
    }

    [Fact]
    public async Task AParentThatFails_LeavesNoRowOfItsBranches()
    {
        var plan = Compile($$"""
            {{Seed}},
            "recall": { "order": 200, "op": "ParallelSources@1", "on_failure": "skip" },
            "x": { "role": "branch", "of": "recall", "op": "ListSource@1", "config": { "ids": "[7, 8]", "max_items": 5 } },
            "y": { "role": "branch", "of": "recall", "op": "ListSource@1", "config": { "ids": "[9]", "max_items": 5, "values": { "w": "[0.1, 0.2]" } } }
            """, """ "id": "col.entity_id" """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([1L, 2, 3, 4], Ids(result));
        Assert.Equal(NodeOutcomeKind.Failed, Outcome(result, "recall").Kind);
    }

    [Fact]
    public async Task ABranchsTime_IsItsOwn_AndItsParentsTimeoutIsItsOperators()
    {
        var plan = Compile(
            Scores(parent: """, "timeout_ms": 250 """, a: """, "timeout_ms": 500, "on_failure": "skip" """, aConfig: """, "hang": true """),
            """ "a": "col.s.a ?? -1.0", "b": "col.s.b ?? -1.0" """, columns: Nullable);

        var result = await Run(plan);

        Assert.Contains("timed out after 500 ms", Outcome(result, "a").Detail);
        Assert.Equal(NodeOutcomeKind.Degraded, Outcome(result, "scores").Kind);
        Assert.Equal([2.0, 2.0, 2.0, 2.0], Column(result, "b"));
    }

    [Theory]
    [InlineData("""
        "x": { "order": 200, "op": "ListSource@1", "on_failure": "fallback", "fallback": "none", "config": { "ids": "[9]", "max_items": 1 } },
        "none": { "role": "fallback", "op": "ParallelSources@1" }
        """)]
    [InlineData("""
        "recall": { "order": 200, "op": "ParallelSources@1" },
        "x": { "role": "branch", "of": "recall", "op": "ListSource@1", "config": { "ids": "[9]", "max_items": 1 } },
        "none": { "role": "branch", "of": "recall", "op": "ParallelSources@1" }
        """)]
    public async Task AnOperatorThatTakesBranches_BringsNoRows_WhereItHasNone(string nodes)
    {
        // ParallelSources@1 without a limit takes whatever its branches bring: as a fallback or a branch it has none.
        var plan = Compile(Seed + ", " + nodes, """ "id": "col.entity_id" """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([1L, 2, 3, 4, 9], Ids(result));
    }

    [Fact]
    public async Task AnOperatorOfTheUsers_TakesTheRowsItChooses_ByAColumnItsBranchesWrote()
    {
        var plan = Compile($$"""
            {{Seed}}, "recall": { "order": 200, "op": "BestOf@1", "config": { "score_col": "w" } },
            "hot": { "role": "branch", "of": "recall", "op": "ListSource@1",
                     "config": { "ids": "[30, 31, 32]", "max_items": 10, "values": { "w": "[0.3, 0.9, 0.1]" } } },
            "new": { "role": "branch", "of": "recall", "op": "ListSource@1",
                     "config": { "ids": "[32, 31, 40]", "max_items": 10, "values": { "w": "[0.5, 0.2, 0.4]" } } }
            """, """ "w": "col.w ?? 0.0" """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([1L, 2, 3, 4, 30, 31, 32, 40], Ids(result));
        Assert.Equal([0.0, 0.0, 0.0, 0.0, 0.3, 0.9, 0.5, 0.4], Column(result, "w"));
    }

    [Fact]
    public async Task AFeatureFilledForABranch_StaysFilled_WhenItsParentFails()
    {
        var plan = Compile($$"""
            {{Seed}}, "scores": { "order": 200, "op": "ParallelColumns@1", "on_failure": "skip" },
            "a": { "role": "branch", "of": "scores", "op": "ExpressionScorer@1", "config": { "output_col": "s.a", "expr": "col.item.weight * 1.0" } },
            {{Branch("b", "s.b", 2, config: """, "fail": true """)}}
            """, """ "weight": "col.item.weight", "a": "col.s.a ?? -1.0" """, columns: Nullable);

        var result = await Run(plan, record: true);

        Assert.Equal([10L, 20, 30, 40], result.Items.Select(i => i.Columns["weight"].AsInt64()));
        Assert.Equal([-1.0, -1.0, -1.0, -1.0], Column(result, "a"));
        Assert.Single(result.Recording!.FeatureCalls);
    }

    [Fact]
    public async Task ABranch_ReadsTheVersionAnEarlierNodeWrote_OfAColumnAnotherBranchWritesAgain()
    {
        var plan = Compile($$"""
            {{Seed}}, "old": { "order": 150, "op": "ExpressionScorer@1", "config": { "output_col": "s", "expr": "1.0" } },
            "scores": { "order": 200, "op": "ParallelColumns@1" },
            "again": { "role": "branch", "of": "scores", "op": "ExpressionScorer@1", "config": { "output_col": "s", "expr": "5.0" } },
            "copy": { "role": "branch", "of": "scores", "op": "ExpressionScorer@1", "config": { "output_col": "t", "expr": "(col.s@old ?? 0.0) + 0.5" } }
            """, """ "s": "col.s", "t": "col.t" """, columns: """ "s": { "type": "float64", "default": 0.0, "flow": true }, "t": { "type": "float64", "default": 0.0 } """);

        var result = await Run(plan);

        Assert.Equal([5.0, 5.0, 5.0, 5.0], Column(result, "s"));
        Assert.Equal([1.5, 1.5, 1.5, 1.5], Column(result, "t"));
    }

    [Fact]
    public async Task AReplay_GivesEachBranchTheAttemptsRecordedForIt_AndRunsNoneThatTimedOut()
    {
        var plan = Compile(Scores(a: """, "timeout_ms": 20, "on_failure": "fallback", "fallback": "a_backup" """, aConfig: """, "hang": true """) + """
            , "a_backup": { "role": "fallback", "op": "Meet@1", "config": { "column": "s.a", "value": 7.0 } }
            """, """ "a": "col.s.a", "b": "col.s.b" """);
        var recorded = await Run(plan, record: true);

        var replayed = await Run(plan, replay: RunReplay.Create(recorded.Recording!, "/runs/0"));

        Assert.Equal(NodeOutcomeKind.Fallback, Outcome(recorded, "a").Kind);
        Assert.Equal(Told(recorded), Told(replayed));
        Assert.Equal([7.0, 7.0, 7.0, 7.0], Column(replayed, "a"));
        Assert.Equal([2.0, 2.0, 2.0, 2.0], Column(replayed, "b"));
    }

    [Theory]
    [InlineData(2, 1, new[] { ReplayTiming.TimedOut, ReplayTiming.Ran })]
    // The attempt before the one skipped took its answer: the one skipped passes over its own.
    [InlineData(3, 2, new[] { ReplayTiming.Ran, ReplayTiming.TimedOut, ReplayTiming.Ran })]
    public async Task AReplayThatSkipsATimedOutAttempt_SkipsTheServiceAnswersItGot(int nodes, int unanswered, string[] timings)
    {
        // One fallback for several nodes, each attempt asking the same thing: only which attempt got an answer tells
        // them apart. The one whose call is cut off at its budget times out.
        var failing = string.Join(", ", Enumerable.Range(1, nodes).Select(i =>
            $$""" "n{{i}}": { "order": {{i + 1}}00, "op": "Drop@1", "on_failure": "fallback", "fallback": "asks", "config": { "ids": [], "fail": true } } """));
        var plan = Compile($$"""
            {{Seed}}, {{failing}},
            "asks": { "role": "fallback", "op": "Asks@1", "timeout_ms": 100, "on_failure": "skip", "config": { "unanswered": {{unanswered}} } }
            """, """ "id": "col.entity_id" """);
        var recorded = await Run(plan, record: true);
        Assert.Equal(timings, recorded.Recording!.Nodes.SelectMany(n => n.Attempts).Where(a => a.Node == "asks").Select(a => a.Timing));

        var replay = RunReplay.Create(recorded.Recording, "/runs/0");
        var replayed = await Run(plan, replay: replay);

        Assert.Equal([1L], Ids(recorded));
        Assert.Equal(Told(recorded), Told(replayed));
        Assert.Empty(replay.Gaps);
    }

    [Fact]
    public async Task AReplayOfAParentThatTimedOut_ReplaysItsBranches_AndFailsItAsRecorded()
    {
        // The parent's attempt is not run again; its branches ran before it, and each is replayed by its own record.
        var plan = Compile($$"""
            {{Seed}}, "scores": { "order": 200, "op": "Stuck@1", "timeout_ms": 30, "on_failure": "skip" },
            {{Branch("a", "s.a", 1)}}, {{Branch("b", "s.b", 2, node: """, "on_failure": "skip" """, config: """, "fail": true """)}}
            """, """ "a": "col.s.a ?? -1.0" """, columns: Nullable);
        var recorded = await Run(plan, record: true);

        var replayed = await Run(plan, replay: RunReplay.Create(recorded.Recording!, "/runs/0"));

        Assert.Equal(
            [
                "seed 0>4: Succeeded", "a 4>4: Succeeded (not applied: 'scores' did not commit)", "b 4>4: Failed (InvalidOperationException: told to fail (skipped))",
                "scores 4>4: Failed (timed out after 30 ms (skipped))",
            ],
            Told(recorded));
        Assert.Equal(Told(recorded), Told(replayed));
        Assert.Equal([-1.0, -1.0, -1.0, -1.0], Column(replayed, "a"));
    }

    private static string[] Told(PipelineResult result) => result.Outcomes
        .Select(o => $"{o.NodeId} {o.RowsIn}>{o.RowsOut}: {o.Kind}{(o.Detail is null ? "" : $" ({o.Detail})")}{(o.ProducedBy is null || o.ProducedBy == o.NodeId ? "" : " by " + o.ProducedBy)}")
        .ToArray();

    [Theory]
    [InlineData("""{ "role": "branch", "of": "nowhere", "op": "Meet@1", "config": { "column": "s.a" } }""", "BRANCH_PARENT_UNKNOWN")]
    [InlineData("""{ "role": "branch", "of": "b", "op": "Meet@1", "config": { "column": "s.a" } }""", "BRANCH_PARENT_ROLE")]
    [InlineData("""{ "role": "branch", "of": "seed", "op": "Meet@1", "config": { "column": "s.a" } }""", "BRANCH_PARENT_OPERATOR")]
    [InlineData("""{ "role": "branch", "of": "scores", "op": "Drop@1", "config": { "ids": [1] } }""", "BRANCH_EFFECTS")]
    [InlineData("""{ "role": "branch", "of": "scores", "op": "ListSource@1", "config": { "ids": "[9]", "max_items": 1 } }""", "BRANCH_EFFECTS")]
    [InlineData("""{ "role": "branch", "op": "Meet@1", "config": { "column": "s.a" } }""", "NODE_BRANCH_OF")]
    [InlineData("""{ "order": 150, "of": "scores", "op": "Meet@1", "config": { "column": "s.a" } }""", "NODE_BRANCH_OF")]
    [InlineData("""{ "role": "branch", "of": "scores", "compact": "always", "op": "Meet@1", "config": { "column": "s.a" } }""", "NODE_BRANCH_KEY")]
    [InlineData("""{ "role": "branch", "of": "scores", "op": "Meet@1", "config": { "column": "s.b" } }""", "BRANCH_DEPENDENCY")]
    [InlineData("""{ "role": "branch", "of": "scores", "op": "Meet@1", "config": { "column": "s.a", "reads": "s.b" } }""", "BRANCH_DEPENDENCY")]
    [InlineData("""{ "role": "branch", "of": "scores", "op": "Meet@1", "config": { "column": "s.a", "reads": "s.d" } }""", "BRANCH_DEPENDENCY")]
    public void ABranchThatDoesNotFitItsParent_IsRefused_WithOneError(string a, string code)
    {
        var compilation = TryCompile($$"""
            {{Seed}}, "scores": { "order": 200, "op": "ParallelColumns@1" },
            "a": {{a}},
            "b": { "role": "branch", "of": "scores", "op": "Meet@1", "config": { "column": "s.b", "value": 2.0 } },
            "d": { "role": "branch", "of": "scores", "op": "Meet@1", "config": { "column": "s.d", "value": 2.0 } }
            """, """ "id": "col.entity_id" """, columns: Nullable + """, "s.d": { "type": "float64", "default": 0.0 } """);

        Assert.Equal(code, Assert.Single(compilation.Diagnostics, d => d.IsError).Code);
    }

    [Fact]
    public void ABranch_CannotReadTheVersionAnotherBranchWrites()
    {
        var compilation = TryCompile($$"""
            {{Seed}}, "scores": { "order": 200, "op": "ParallelColumns@1" }, {{Branch("a", "s.a", 1)}},
            {{Branch("z", "s.z", 2, config: """, "reads": "s.a@a" """)}}
            """, """ "id": "col.entity_id" """);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("BRANCH_DEPENDENCY", "/nodes/z"), (error.Code, error.Pointer));
    }

    [Theory]
    [InlineData(""" "x": { "role": "branch", "of": "recall", "op": "Bring@1", "config": { "ids": [9], "reads": "col.entity_id" } } """, "/nodes/x")]
    [InlineData("""
        "x": { "role": "branch", "of": "recall", "op": "Bring@1", "on_failure": "fallback", "fallback": "more", "config": { "ids": [9] } },
        "more": { "role": "fallback", "op": "Bring@1", "config": { "ids": [8], "reads": "col.entity_id" } }
        """, "/nodes/more")]
    public void ABranchThatAppendsRows_AndItsFallback_CannotReadTheCandidates(string nodes, string pointer)
    {
        var compilation = TryCompile($$""" {{Seed}}, "recall": { "order": 200, "op": "ParallelSources@1" }, {{nodes}} """, """ "id": "col.entity_id" """);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("BRANCH_READS_ROWS", pointer), (error.Code, error.Pointer));
    }

    [Theory]
    [InlineData("Bring@1", """{ "ids": [7], "column": "w" }""")]
    [InlineData("ParallelSources@1", """{ "source_col": "w" }""")]
    public void ANonNullableColumnOneBranchBrings_MustBeBroughtByEveryBranch_AndIsToldOnce(string op, string config)
    {
        // The second 'x' takes branches and has none: it brings no rows, and its column is still one of the rows 'y'
        // brings. 'later' writes the column for its own rows: the rows of 'y' are not reported for it again.
        var compilation = TryCompile($$"""
            "recall": { "order": 200, "op": "ParallelSources@1" },
            "x": { "role": "branch", "of": "recall", "op": "{{op}}", "config": {{config}} },
            "y": { "role": "branch", "of": "recall", "op": "Bring@1", "config": { "ids": [9] } },
            "later": { "order": 300, "op": "{{op}}", "config": {{config}} }
            """, """ "id": "col.entity_id" """);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal("BRANCH_COLUMN_MISSING", error.Code);
        Assert.Equal("/nodes/y", error.Pointer);
    }

    [Theory]
    [InlineData("""
        "p": { "order": 200, "op": "ParallelColumns@1", "on_failure": "fallback", "fallback": "f" },
        "b": { "role": "branch", "of": "p", "op": "Meet@1", "config": { "column": "x" } },
        "f": { "role": "fallback", "op": "Bring@1", "config": { "ids": [9] } }
        """, "/nodes/f")]
    [InlineData("""
        "seed": { "order": 100, "op": "Bring@1", "config": { "ids": [1] } },
        "n": { "order": 200, "op": "Meet@1", "on_failure": "skip", "config": { "column": "x" } }
        """, "/nodes/seed")]
    public void ARowSourceThatWritesAColumn_NeedsItInTheRowsBeforeIt_WhenItsWriterThereMayNotHaveRun(string nodes, string pointer)
    {
        var compilation = TryCompile($$"""
            {{nodes}}, "q": { "order": 300, "op": "Bring@1", "config": { "ids": [10], "column": "x" } }
            """, """ "id": "col.entity_id" """, columns: """ "x": { "type": "float64", "default": 0.0, "flow": true } """);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("ROW_SOURCE_BEFORE_COLUMN", pointer), (error.Code, error.Pointer));
    }

    [Theory]
    [InlineData(""" "n": { "order": 200, "op": "Meet@1", "config": { "column": "x", "value": 3 } } """)]
    [InlineData("""
        "p": { "order": 200, "op": "ParallelColumns@1" },
        "b": { "role": "branch", "of": "p", "op": "Meet@1", "config": { "column": "x", "value": 3 } }
        """)]
    public async Task ARowSourceThatWritesAColumn_FindsItInTheRowsBeforeIt_WhenItsWriterThereRunsInEveryRequest(string writer)
    {
        var plan = Compile($$"""
            "seed": { "order": 100, "op": "Bring@1", "config": { "ids": [1] } }, {{writer}},
            "q": { "order": 300, "op": "Bring@1", "config": { "ids": [10], "column": "x" } }
            """, """ "x": "col.x" """, columns: """ "x": { "type": "float64", "default": 0.0, "flow": true } """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([3.0, 10.0], Column(result, "x"));
    }

    [Fact]
    public void ARowSourceBetweenTwoThatWriteAColumn_IsToldOnce_ThatItsRowsLackIt()
    {
        var compilation = TryCompile("""
            "first": { "order": 100, "op": "Bring@1", "config": { "ids": [1], "column": "x" } },
            "between": { "order": 200, "op": "Bring@1", "config": { "ids": [2] } },
            "last": { "order": 300, "op": "Bring@1", "config": { "ids": [3], "column": "x" } }
            """, """ "id": "col.entity_id" """);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("ROW_SOURCE_AFTER_COLUMN", "/nodes/between"), (error.Code, error.Pointer));
    }

    [Theory]
    [InlineData(false, 7L)]
    [InlineData(true, 8L)]
    public async Task TheFallbackOfAParent_NeedNotWriteWhatItsBranchesWrite_WhenNothingAfterNeedsIt(bool fail, long id)
    {
        var plan = Compile($$"""
            "recall": { "order": 200, "op": "ParallelSources@1", "on_failure": "fallback", "fallback": "plain" },
            "x": { "role": "branch", "of": "recall", "op": "Bring@1", "config": { "ids": [7], "column": "w", "fail": {{(fail ? "true" : "false")}} } },
            "plain": { "role": "fallback", "op": "Bring@1", "config": { "ids": [8] } }
            """, """ "id": "col.entity_id" """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([id], Ids(result));
    }

    [Theory]
    [InlineData(""", "when": "(ctx.request.user ?? '') == 'x'" """)]
    [InlineData(""", "on_failure": "skip" """)]
    [InlineData(""", "on_failure": "fallback", "fallback": "nothing" """)]
    public void WhatABranchWrote_IsNotGuaranteed_WhenItsParentMaySkipOrFallBack(string parent)
    {
        var compilation = TryCompile(Scores(parent) + """
            , "nothing": { "role": "fallback", "op": "ParallelColumns@1" }
            """, """ "a": "col.s.a" """);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal("COLUMN_NO_PRODUCER", error.Code);
        Assert.Contains("its producer 'a' is a branch of 'scores'", error.Message);
        Assert.StartsWith("let 'scores' run in every request", error.Hint);
    }

    [Fact]
    public void ATapAfterABranch_IsRefused_WithTheParentToAttachTo()
    {
        var compilation = TryCompile(Scores(), """ "a": "col.s.a" """, taps: """
            "t": { "attach": { "after": "a" }, "group": "all", "columns": { "a": "col.s.a" } }
            """);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal("TAP_UNKNOWN_NODE", error.Code);
        Assert.Contains("attach after 'scores'", error.Hint);
    }

    [Fact]
    public async Task AnArmThatAddsABranch_TouchesOnlyThatNode_AndItsRequestsRunIt()
    {
        var compilation = TryCompile(Scores(), """ "a": "col.s.a", "c": "col.s.c ?? -1.0" """, columns: """ "s.c": { "type": "float64?" } """, experiments: [("more", """
            { "nodes": { "c": { "role": "branch", "of": "scores", "op": "Meet@1", "config": { "column": "s.c", "value": 3.0 } } } }
            """)]);
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        var plan = compilation.Plan!;

        var control = await Run(plan, Arms(plan, "more/control"));
        var treated = await Run(plan, Arms(plan, "more/on"));

        Assert.Equal([-1.0, -1.0, -1.0, -1.0], Column(control, "c"));
        Assert.Equal([3.0, 3.0, 3.0, 3.0], Column(treated, "c"));
        Assert.Single(plan.Timeline.Single(s => s.NodeId == "scores").Variants.Distinct());
        Assert.Contains("more", control.TriggeredExperiments);
        Assert.Contains("more", treated.TriggeredExperiments);
    }

    [Fact]
    public async Task AnArmThatMovesTheParent_MovesItsBranches()
    {
        var compilation = TryCompile(Scores() + """
            , "double": { "order": 300, "op": "ExpressionScorer@1", "config": { "output_col": "s.twice", "expr": "col.s.a * 2.0" } }
            """, """ "twice": "col.s.twice" """, columns: """ "s.twice": { "type": "float64", "default": 0.0 } """, experiments: [("late", """ { "nodes": { "scores": { "order": 250 } } } """)]);
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        var plan = compilation.Plan!;

        var moved = await Run(plan, Arms(plan, "late/on"));

        Assert.Equal([2.0, 2.0, 2.0, 2.0], Column(moved, "twice"));
        Assert.Equal([(200, "a"), (200, "b"), (200, "scores"), (250, "a"), (250, "b"), (250, "scores")],
            plan.Timeline.Where(s => s.Order is 200 or 250).Select(s => (s.Order, s.NodeId)));
    }

    [Fact]
    public void AnArmThatMovesTheParentPastAReaderOfItsBranch_IsRefused()
    {
        var compilation = TryCompile(Scores() + """
            , "double": { "order": 300, "op": "ExpressionScorer@1", "config": { "output_col": "s.twice", "expr": "col.s.a * 2.0" } }
            """, """ "twice": "col.s.twice" """, columns: """ "s.a": { "type": "float64", "default": 0.0 }, "s.twice": { "type": "float64", "default": 0.0 } """,
            experiments: [("late", """ { "nodes": { "scores": { "order": 350 } } } """)]);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal("COLUMN_NO_PRODUCER", error.Code);
        Assert.Contains("its producer 'a' runs later (order 350, after 300)", error.Message);
        Assert.Equal("give 'double' an order above 350, or 'scores' one below 300", error.Hint);
    }

    [Fact]
    public void ThreeArmsThatEachGateOneParent_AreRefusedTogether_ThoughEveryPairIsFine()
    {
        // The only guaranteed writer left in any pair is a branch of the third parent: all three gated, none is.
        string Parent(int i) => $$"""
            "p{{i}}": { "order": {{i}}00, "op": "ParallelColumns@1" },
            "w{{i}}": { "role": "branch", "of": "p{{i}}", "op": "Note@1", "config": { "column": "decision", "text": "w{{i}}" } }
            """;
        (string, string) Gate(int i) => ($"gate{i}", $$""" { "nodes": { "p{{i}}": { "min_remaining_ms": 1 } } } """);

        var compilation = TryCompile($"{Seed}, {Parent(2)}, {Parent(3)}, {Parent(4)}", """ "id": "col.entity_id" """,
            requestColumns: """ "decision": { "type": "string", "flow": true } """, values: """ "decision": "req.decision" """,
            experiments: [Gate(2), Gate(3), Gate(4)], maxCombinationsChecked: 4);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal("COLUMN_NO_PRODUCER", error.Code);
    }

    [Fact]
    public void ThreeArmsThatEachGateOneWriter_AreRefusedTogether_ForTheRowsALaterRowSourceFindsWithoutAValue()
    {
        // A writer that runs in every request gives the row of 'seed' a value before 'q' writes its own: all three gated, none does.
        string Writer(int i) => $$""" "n{{i}}": { "order": {{i}}00, "op": "Meet@1", "config": { "column": "x", "value": {{i}} } } """;
        (string, string) Gate(int i) => ($"gate{i}", $$""" { "nodes": { "n{{i}}": { "min_remaining_ms": 1 } } } """);

        var compilation = TryCompile($$"""
            "seed": { "order": 100, "op": "Bring@1", "config": { "ids": [1] } }, {{Writer(2)}}, {{Writer(3)}}, {{Writer(4)}},
            "q": { "order": 500, "op": "Bring@1", "config": { "ids": [10], "column": "x" } }
            """, """ "id": "col.entity_id" """, columns: """ "x": { "type": "float64", "default": 0.0, "flow": true } """,
            experiments: [Gate(2), Gate(3), Gate(4)], maxCombinationsChecked: 4);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("ROW_SOURCE_BEFORE_COLUMN", "/nodes/seed"), (error.Code, error.Pointer));
    }

    [Fact]
    public void ANodeThatTakesRowsFromBranches_HasNoRowsOfItsOwn_ThatTheArmsOfLaterRowSourcesDecide()
    {
        // 'empty' appends only what its branches bring, and it has none: nothing it appends can lack 'x'.
        string Source(int i) => $$""" "s{{i}}": { "order": {{200 + i}}, "op": "Bring@1", "config": { "ids": [{{i}}], "column": "x" } } """;
        (string, string) Trial(int i) => ($"trial{i}", $$""" { "nodes": { "s{{i}}": { "config": { "ids": [{{10 + i}}] } } } } """);

        var compilation = TryCompile($$"""
            "empty": { "order": 100, "op": "ParallelSources@1" },
            "optional": { "order": 150, "op": "Meet@1", "on_failure": "skip", "config": { "column": "x", "fail": true } },
            {{Source(1)}}, {{Source(2)}}, {{Source(3)}}
            """, """ "id": "col.entity_id" """, columns: """ "x": { "type": "float64", "default": 0.0, "flow": true } """,
            experiments: [Trial(1), Trial(2), Trial(3)], maxCombinationsChecked: 4);

        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
    }

    private const string Origin = """ "origin": { "type": "string", "flow": true } """;

    private const string FallsBack = """ "on_failure": "fallback", "fallback": "empty" """;

    private const string Empty = """ "empty": { "role": "fallback", "op": "ParallelSources@1", "config": { "source_col": "origin" } } """;

    private static string Paints(string id, int order, string node = "") => $$"""
        "{{id}}": { "order": {{order}}, "op": "ExpressionScorer@1", "config": { "output_col": "origin", "expr": "'{{id}}'" } {{node}} }
        """;

    [Fact]
    public void AFallbackThatTakesItsRowsFromBranches_NeedsTheColumnItWritesInTheRowsBeforeIt()
    {
        // It has no branch as a fallback and appends no row, and still says it writes the column for the rows it appends.
        var compilation = TryCompile($$"""{{Seed}}, {{Paints("color", 200, ", " + FallsBack)}}, {{Empty}}""", """ "id": "col.entity_id" """, columns: Origin);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal(("ROW_SOURCE_BEFORE_COLUMN", "/nodes/seed"), (error.Code, error.Pointer));
    }

    [Fact]
    public void ThreeArmsThatLeaveTheRowsBeforeARowSourceFallback_WithoutItsColumn_AreRefusedTogether()
    {
        var compilation = TryCompile($$"""{{Paints("paint", 150)}}, {{Paints("color", 200)}}""", """ "id": "col.entity_id" """, columns: Origin,
            experiments:
            [
                ("rows", $$"""{ "nodes": { {{Seed}} } }"""),
                ("gate", """{ "nodes": { "paint": { "min_remaining_ms": 1 } } }"""),
                ("backup", $$"""{ "nodes": { "color": { {{FallsBack}} }, {{Empty}} } }"""),
            ], maxCombinationsChecked: 4);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal("ROW_SOURCE_BEFORE_COLUMN", error.Code);
        Assert.Contains("'seed'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ThreeArmsThatEachGateOneBranchThatAppendsRows_AreRefusedTogether_ForTheRequestColumnTheyWrite()
    {
        // The columns of the rows a parent takes are there whichever branch brought any; a request column is its writer's.
        string Source(int i) => $$"""
            "p{{i}}": { "order": {{i}}00, "op": "ParallelSources@1" },
            "x{{i}}": { "role": "branch", "of": "p{{i}}", "op": "Bring@1", "config": { "ids": [{{i}}0], "note": "decision" } }
            """;
        (string, string) Gate(int i) => ($"gate{i}", $$""" { "nodes": { "x{{i}}": { "min_remaining_ms": 1 } } } """);

        var compilation = TryCompile($"{Source(1)}, {Source(2)}, {Source(3)}",
            """ "id": "col.entity_id" """, requestColumns: """ "decision": { "type": "string", "flow": true } """, values: """ "decision": "req.decision" """,
            experiments: [Gate(1), Gate(2), Gate(3)], maxCombinationsChecked: 4);

        Assert.Equal("COLUMN_NO_PRODUCER", Assert.Single(compilation.Diagnostics, d => d.IsError).Code);
    }

    [Fact]
    public async Task ABranchThatCannotStart_IsThrown_OnceTheBranchesThatStartedHaveEnded()
    {
        var hold = new Hold(rows: 333);
        var plan = Compile($$"""
            "recall": { "order": 200, "op": "ParallelSources@1" },
            "a": { "role": "branch", "of": "recall", "op": "Held@1", "config": { "hold": "{{hold.Name}}" } },
            "b": { "role": "branch", "of": "recall", "op": "ListSource@1", "config": { "ids": "[7]", "max_items": 333 } }
            """, """ "id": "col.entity_id" """);
        ReplayRunRecord? recording = null;

        // The pool refuses the buffer of the second view once the first branch is in its operator.
        await Assert.ThrowsAsync<InvalidOperationException>(() => new PipelineExecutor(pool: hold).ExecuteAsync(plan, new PipelineRequest
        {
            RequestId = "r", Inputs = new RequestInputs(), Deadline = TimeSpan.FromSeconds(20), OnEnd = hold, Record = true, OnRecording = r => recording = r,
        }, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(1, hold.ExitedWhenTheRequestEnded);
        Assert.Equal(["a succeeded", "b aborted", "recall aborted"], recording!.Nodes.Select(n => $"{n.Node} {n.Outcome}"));
    }

    [Theory]
    [InlineData(""", "hang": true """, """, "hang": true """, "a aborted", "b aborted")]
    // Its features failed before any branch started: it failed before the caller gave up.
    [InlineData(""", "reads": "item.broken" """, """, "hang": true """, "a failed", "b aborted")]
    // One that saw the caller give up and returned as if it had not.
    [InlineData(""", "reads": "item.broken" """, """, "ends_once_cancelled": true """, "a failed", "b aborted")]
    public async Task BranchesTheCallerGaveUpOn_AreRecordedAsTheyEnded_AndNoFallbackRuns(string aConfig, string bConfig, string a, string b)
    {
        var started = Meeting.Of(1);
        var plan = Compile($$"""
            {{Seed}}, "scores": { "order": 200, "op": "ParallelColumns@1" },
            {{Branch("a", "s.a", 1, node: """, "on_failure": "fallback", "fallback": "a_backup" """, config: aConfig)}},
            {{Branch("b", "s.b", 2, config: bConfig, group: started)}},
            "a_backup": { "role": "fallback", "op": "Meet@1", "config": { "column": "s.a", "value": 7.0 } }
            """, """ "id": "col.entity_id" """, columns: Nullable);

        var recorded = await RecordedUntilTheCallerGaveUp(plan, started);

        Assert.Equal(["seed succeeded", a, b, "scores aborted"], recorded);
    }

    [Theory]
    // In the fallback of a branch.
    [InlineData(""" "op": "ParallelColumns@1" """, """, "on_failure": "fallback", "fallback": "a_backup" """, """, "fail": true """, "a aborted")]
    // In the operator of the parent.
    [InlineData(""" "op": "Stuck@1", "config": { "group": "{0}" } """, "", "", "a succeeded")]
    public async Task BranchesThatEndedBeforeTheCallerGaveUp_AreRecordedToo(string parent, string aNode, string aConfig, string a)
    {
        var started = Meeting.Of(1);
        var plan = Compile($$"""
            {{Seed}}, "scores": { "order": 200, {{parent.Replace("{0}", started, StringComparison.Ordinal)}} },
            {{Branch("a", "s.a", 1, node: aNode, config: aConfig)}}, {{Branch("b", "s.b", 2)}},
            "a_backup": { "role": "fallback", "op": "Meet@1", "config": { "column": "s.a", "value": 7.0, "group": "{{started}}", "hang": true } }
            """, """ "id": "col.entity_id" """, columns: Nullable);

        var recorded = await RecordedUntilTheCallerGaveUp(plan, started);

        Assert.Equal(["seed succeeded", a, "b succeeded", "scores aborted"], recorded);
    }

    [Theory]
    // A node whose operator returned as if it had not seen the caller give up.
    [InlineData("""
        "scores": { "order": 200, "op": "Meet@1", "config": { "column": "s.a", "group": "{0}", "ends_once_cancelled": true } }
        """, "scores aborted")]
    // One that failed: its fallback does not start.
    [InlineData("""
        "scores": { "order": 200, "op": "Meet@1", "on_failure": "fallback", "fallback": "backup",
                    "config": { "column": "s.a", "group": "{0}", "ends_once_cancelled": true, "fail": true } },
        "backup": { "role": "fallback", "op": "Meet@1", "config": { "column": "s.a", "group": "{1}" } }
        """, "scores aborted")]
    // A parent after its branches ended: what they wrote is not published either.
    [InlineData("""
        "scores": { "order": 200, "op": "Stuck@1", "config": { "group": "{0}", "then": "returns" } },
        "a": { "role": "branch", "of": "scores", "op": "Meet@1", "config": { "column": "s.a" } }
        """, "a succeeded, scores aborted")]
    [InlineData("""
        "scores": { "order": 200, "op": "Stuck@1", "on_failure": "fallback", "fallback": "backup", "config": { "group": "{0}", "then": "fails" } },
        "a": { "role": "branch", "of": "scores", "op": "Meet@1", "config": { "column": "s.a" } },
        "backup": { "role": "fallback", "op": "Drop@1", "config": { "ids": [], "group": "{1}" } }
        """, "a succeeded, scores aborted")]
    // The fallback of a branch: the fallback of the next one does not start.
    [InlineData("""
        "scores": { "order": 200, "op": "ParallelColumns@1" },
        "a": { "role": "branch", "of": "scores", "op": "Meet@1", "on_failure": "fallback", "fallback": "a_backup", "config": { "column": "s.a", "fail": true } },
        "b": { "role": "branch", "of": "scores", "op": "Meet@1", "on_failure": "fallback", "fallback": "b_backup", "config": { "column": "s.b", "fail": true } },
        "a_backup": { "role": "fallback", "op": "Meet@1", "config": { "column": "s.a", "group": "{0}", "ends_once_cancelled": true } },
        "b_backup": { "role": "fallback", "op": "Meet@1", "config": { "column": "s.b", "group": "{1}" } }
        """, "a aborted, b failed, scores aborted")]
    public async Task AnAttemptThatEndsAfterTheCallerGaveUp_CommitsNothing_AndNothingStartsAfterIt(string nodes, string recorded)
    {
        var (started, after) = (Meeting.Of(1), Meeting.Of(1));
        var plan = Compile($"{Seed}, {nodes.Replace("{0}", started, StringComparison.Ordinal).Replace("{1}", after, StringComparison.Ordinal)}",
            """ "id": "col.entity_id" """, columns: Nullable);

        Assert.Equal(["seed succeeded", .. recorded.Split(", ")], await RecordedUntilTheCallerGaveUp(plan, started));
        Assert.False(Meeting.Everyone(after).IsCompleted, "an attempt started after the caller gave up");
    }

    [Fact]
    public async Task ANodeTheCallerGaveUpOn_IsRecordedWithTheRowsItWasGiven()
    {
        // It dropped every row before it returned: none of that was committed.
        var started = Meeting.Of(1);
        var plan = Compile($$"""
            {{Seed}}, "pos": { "order": 200, "op": "Drop@1", "config": { "ids": [1, 2, 3, 4], "group": "{{started}}", "ends_once_cancelled": true } }
            """, """ "id": "col.entity_id" """);

        Assert.Equal(["seed succeeded 0>4", "pos aborted 4>4"], await RecordedUntilTheCallerGaveUp(plan, started, n => $" {n.RowsIn}>{n.RowsOut}"));
    }

    [Theory]
    // The parent's operator.
    [InlineData("""
        "scores": { "order": 200, "op": "Stuck@1", "config": { "group": "{1}", "param": "take" } },
        "a": { "role": "branch", "of": "scores", "op": "Meet@1", "config": { "column": "s.a" } }
        """, "a succeeded")]
    // The fallback of the branch.
    [InlineData("""
        "scores": { "order": 200, "op": "ParallelColumns@1" },
        "a": { "role": "branch", "of": "scores", "op": "Meet@1", "on_failure": "fallback", "fallback": "back", "config": { "column": "s.a", "fail": true } },
        "back": { "role": "fallback", "op": "Meet@1", "config": { "column": "s.a", "group": "{1}", "param": "take" } }
        """, "a aborted")]
    public async Task ACallerWhoGivesUpAsTheLastBranchEnds_StartsNothingAfterIt(string nodes, string a)
    {
        var after = Meeting.Of(1);
        var compilation = TryCompile($"{Seed}, {nodes.Replace("{1}", after, StringComparison.Ordinal)}", """ "id": "col.entity_id" """, columns: Nullable,
            experiments: [("trial", """ { "params": { "take": 2 } } """)]);
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        using var caller = new CancellationTokenSource();
        ReplayRunRecord? recording = null;

        // The span of 'a' stops once its attempt has ended, before the run goes on.
        using (new TracedFlow(stopped: span => { if (span == "a") caller.Cancel(); }))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new PipelineExecutor().ExecuteAsync(compilation.Plan!, new PipelineRequest
            {
                RequestId = "r", Inputs = new RequestInputs(), Deadline = TimeSpan.FromSeconds(20), Arms = Arms(compilation.Plan!, "trial/on"),
                Record = true, OnRecording = r => recording = r,
            }, caller.Token).AsTask());
        }

        Assert.False(Meeting.Everyone(after).IsCompleted, "an attempt started after the caller gave up");
        Assert.Equal(["seed succeeded", a, "scores aborted"], recording!.Nodes.Select(n => $"{n.Node} {n.Outcome}"));

        // Only the attempt that did not start reads the parameter the arm sets.
        Assert.Empty(recording.Result.TriggeredExperiments);
    }

    [Fact]
    public async Task TheSpansOfABranchAndOfItsFallback_StopOnTheirOwnFlow_TaggedAsTheirAttemptsEnded()
    {
        var plan = Compile("""
            "recall": { "order": 100, "op": "ParallelSources@1" },
            "a": { "role": "branch", "of": "recall", "order": 1, "op": "ListSource@1", "on_failure": "fallback", "fallback": "rescue",
                   "config": { "ids": "[1]", "max_items": 1, "values": { "w": "[1, 2]" } } },
            "b": { "role": "branch", "of": "recall", "order": 2, "op": "ListSource@1", "config": { "ids": "[2]", "max_items": 1 } },
            "rescue": { "role": "fallback", "op": "ListSource@1", "config": { "ids": "[3]", "max_items": 1, "values": { "w": "[3]" } } }
            """, """ "id": "col.entity_id" """);
        var current = new ConcurrentDictionary<string, string?>();
        using var flow = new TracedFlow(stopped: span => current[span] = Activity.Current?.OperationName);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([3L, 2], Ids(result));
        string[] attempts = ["a", "b", "rescue"];
        Assert.Equal(["failed", "succeeded", "succeeded"], attempts.Select(n => Assert.Single(flow.Named(n)).GetTagItem(StrataRecTags.Outcome)));
        var recall = Assert.Single(flow.Named("recall"));
        Assert.All(attempts, n => Assert.Equal(recall.SpanId, Assert.Single(flow.Named(n)).ParentSpanId));

        // What a host logs as a span stops is under that span, as for any node.
        Assert.All(attempts, n => Assert.Equal(n, current[n]));
    }

    [Fact]
    public async Task AnAbortWhoseExceptionCannotTellItsMessage_ReachesTheCaller_AndStopsTheBranchsSpan()
    {
        var plan = Compile("""
            "recall": { "order": 100, "op": "ParallelSources@1" },
            "bad": { "role": "branch", "of": "recall", "op": "ListSource@1", "config": { "ids": "[2]", "max_items": 1 } }
            """, """ "id": "col.entity_id" """);
        using var flow = new TracedFlow();

        // Not Record.ExceptionAsync: it reads the message.
        Exception? error = null;
        try
        {
            await Run(plan, pool: new RefusingWithin("bad"));
        }
        catch (Exception ex)
        {
            error = ex;
        }

        Assert.Equal(typeof(UnreadableFault), error?.GetType());
        var bad = Assert.Single(flow.Named("bad"));
        Assert.True(bad.IsStopped);
        Assert.Equal(("aborted", ActivityStatusCode.Error), (bad.GetTagItem(StrataRecTags.Outcome), bad.Status));
    }

    /// <summary>Refuses every rent within the span of <paramref name="span"/>: its first is the attempt's checkpoint, before the operator runs.</summary>
    private sealed class RefusingWithin(string span) : IBufferPool
    {
        public T[] Rent<T>(int minimumLength) => Activity.Current?.OperationName == span ? throw new UnreadableFault() : new T[Math.Max(1, minimumLength)];

        public void Return<T>(T[] array, bool clearArray)
        {
        }
    }

    private sealed class UnreadableFault : Exception
    {
        public override string Message => throw new InvalidOperationException("its message");
    }

    [Theory]
    // It ends once its budget ran out, whatever it does then: a replay does not run it again.
    [InlineData(""", "ends_once_cancelled": true """, "timed out after 20 ms", ReplayTiming.TimedOut)]
    [InlineData(""", "ends_once_cancelled": true, "fail": true """, "timed out after 20 ms", ReplayTiming.TimedOut)]
    // It gives up on its own within its budget: a failure like any other.
    [InlineData(""", "cancels": true """, "OperationCanceledException: gave up", ReplayTiming.Ran)]
    // Its exception cannot tell its message.
    [InlineData(""", "unreadable": true """,
        "UnreadableException: StrataRec.UnitTests.Pipeline.BranchNodeTests+UnreadableException (reading its message threw)", ReplayTiming.Ran)]
    [InlineData(""", "ends_once_cancelled": true, "unreadable": true """, "timed out after 20 ms", ReplayTiming.TimedOut)]
    public async Task AnAttempt_TimesOut_OnlyWhenItsBudgetRunsOut(string config, string detail, string timing)
    {
        var plan = Compile($$"""
            {{Seed}}, "pos": { "order": 200, "op": "Meet@1", "timeout_ms": 20, "on_failure": "skip", "config": { "column": "s.a" {{config}} } }
            """, """ "id": "col.entity_id" """, columns: Nullable);

        var result = await Run(plan, record: true);

        Assert.Equal($"{detail} (skipped)", Outcome(result, "pos").Detail);
        Assert.Equal(timing, Assert.Single(result.Recording!.Nodes.Single(n => n.Node == "pos").Attempts).Timing);
    }

    private static async Task<IEnumerable<string>> RecordedUntilTheCallerGaveUp(ExecutionPlan plan, string started, Func<ReplayNodeRecord, string>? more = null)
    {
        ReplayRunRecord? recording = null;
        using var caller = new CancellationTokenSource();
        var run = new PipelineExecutor().ExecuteAsync(plan, new PipelineRequest
        {
            RequestId = "r", Inputs = new RequestInputs(), Deadline = TimeSpan.FromSeconds(20), Record = true, OnRecording = r => recording = r,
        }, caller.Token).AsTask();
        await Meeting.Everyone(started);

        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        return recording!.Nodes.Select(n => $"{n.Node} {n.Outcome}{more?.Invoke(n)}");
    }

    [Fact]
    public async Task TheTimeAParentKeepsForItsFallback_IsKeptFromItsBranchesToo()
    {
        var plan = Compile(
            Scores(parent: """, "on_failure": "fallback", "fallback": "nothing", "fallback_reserve_ms": 5000 """,
                a: """, "on_failure": "fallback", "fallback": "a_backup" """, aConfig: """, "fail": true """) + """
            , "nothing": { "role": "fallback", "op": "ParallelColumns@1" },
            "a_backup": { "role": "fallback", "op": "Meet@1", "config": { "column": "s.a", "value": 7.0 } }
            """, """ "a": "col.s.a ?? -1.0" """, columns: Nullable);

        var result = await Run(plan, record: true);

        // The request has 20 s: no attempt of a branch may count on the 5 s kept for 'nothing'.
        var attempts = result.Recording!.Nodes.Where(n => n.Node is "a" or "b").SelectMany(n => n.Attempts).ToArray();
        Assert.Equal(["a", "a_backup", "b"], attempts.Select(a => a.Node));
        Assert.All(attempts, a => Assert.InRange(a.BudgetMs ?? double.MaxValue, 0, 15_000));
    }

    [Fact]
    public async Task AParentReadsFromABranch_OnlyWhatThatBranchWrote()
    {
        var plan = Compile($$"""
            {{Seed}}, "before": { "order": 150, "op": "Meet@1", "config": { "column": "x", "value": 40 } },
            "sum": { "order": 200, "op": "SumOf@1", "config": { "column": "x", "into": "sum" } },
            "writes": { "role": "branch", "of": "sum", "op": "Meet@1", "config": { "column": "x", "value": 2 } },
            "other": { "role": "branch", "of": "sum", "op": "Meet@1", "config": { "column": "y", "value": 7 } }
            """, """ "sum": "col.sum" """, columns: """ "x": { "type": "float64", "default": 0.0, "flow": true } """);

        var result = await Run(plan);

        // 'other' ran on the 40 an earlier node wrote, and wrote no x of its own.
        Assert.Equal([2.0, 2.0, 2.0, 2.0], Column(result, "sum"));
    }

    [Fact]
    public void AnArmThatRemovesAParent_IsToldToRemoveItsBranches()
    {
        var compilation = TryCompile(Scores(), """ "id": "col.entity_id" """, columns: Nullable, experiments: [("trial", """{ "nodes": { "scores": null } }""")]);

        var errors = compilation.Diagnostics.Where(d => d.IsError).ToArray();
        Assert.Equal(["BRANCH_PARENT_UNKNOWN", "BRANCH_PARENT_UNKNOWN"], errors.Select(e => e.Code));
        Assert.All(errors, e => Assert.DoesNotContain("did you mean", e.Hint));
        Assert.Contains("\"a\": null", errors[0].Hint);
    }

    [Theory]
    [InlineData(""" "op": "ParallelColumns@1", "when": "(ctx.request.user ?? '') == ''" """, """ "attach": { "after": "scores" } """)]
    [InlineData(""" "op": "ParallelColumns@1", "when": "(ctx.request.user ?? '') == ''" """, """ "attach": { "after": "scores" }, "rows": { "scope": "entered", "max_rows": 10 } """)]
    [InlineData(""" "op": "ParallelColumns@1", "on_failure": "skip" """, """ "attach": { "after": "scores" } """)]
    [InlineData(""" "op": "ParallelColumns@1", "on_failure": "skip" """, """ "attach": { "output": true } """)]
    [InlineData(""" "op": "ParallelColumns@1", "on_failure": "fallback", "fallback": "nothing" """, """ "attach": { "after": "scores" } """)]
    [InlineData(""" "op": "SumOf@1", "config": { "column": "s.a", "into": "s.b", "reads": "col.item.price > 0" } """, """ "attach": { "output": true } """)]
    // What the parent reads it waits for itself: nothing it fills before its branches can fail.
    [InlineData(""" "op": "Awaits@1", "on_failure": "skip" """, """ "attach": { "output": true } """)]
    public async Task ATap_LogsAFeatureABranchRead_WhereTheBranchHasRun(string scores, string attach)
    {
        var compilation = TryCompile(TapOfABranchFeature(scores), """ "id": "col.entity_id" """, columns: Nullable, taps: $$"""
            "t": { {{attach}}, "group": "all", "columns": { "w": "col.item.weight" } }
            """);
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));

        var result = await new PipelineExecutor().ExecuteAsync(compilation.Plan!, new PipelineRequest
        {
            RequestId = "r", Inputs = new RequestInputs(), Deadline = TimeSpan.FromSeconds(20), CaptureLogs = true,
        }, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(new long[] { 10, 20, 30, 40 }, (long[])Assert.Single(Assert.Single(result.LogBatches).Columns).Values);
    }

    [Theory]
    [InlineData("entered", new long[] { 10, 20, 30, 40 })]
    [InlineData("dropped", new long[0])]
    public async Task ATapOfTheRowsThatEnteredAParent_LogsWhatWasFilledBeforeItsBranchesBroughtRows(string scope, long[] logged)
    {
        var compilation = TryCompile($$"""
            {{Seed}}, "weigh": { "order": 150, "op": "ExpressionScorer@1", "config": { "output_col": "s.a", "expr": "col.item.weight * 1.0" } },
            "recall": { "order": 200, "op": "ParallelSources@1" },
            "more": { "role": "branch", "of": "recall", "op": "ListSource@1", "config": { "ids": "[9]", "max_items": 1 } }
            """, """ "id": "col.entity_id" """, columns: Nullable, taps: $$"""
            "t": { "attach": { "after": "recall" }, "rows": { "scope": "{{scope}}", "max_rows": 10 }, "group": "all", "columns": { "w": "col.item.weight" } }
            """);
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));

        var result = await new PipelineExecutor().ExecuteAsync(compilation.Plan!, new PipelineRequest
        {
            RequestId = "r", Inputs = new RequestInputs(), Deadline = TimeSpan.FromSeconds(20), CaptureLogs = true,
        }, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(logged, (long[])Assert.Single(Assert.Single(result.LogBatches).Columns).Values);
    }

    [Theory]
    [InlineData(""" "op": "ParallelColumns@1" """, "", """ "after": "seed" """, "attach the tap after 'scores'")]
    // Only a tap after the parent is captured when the parent ran.
    [InlineData(""" "op": "ParallelColumns@1", "when": "(ctx.request.user ?? '') == ''" """, "", """ "output": true """, "attach the tap after 'scores'")]
    [InlineData(""" "op": "ParallelColumns@1" """, """, "when": "(ctx.request.user ?? '') == ''" """, """ "after": "scores" """, "make 'a'")]
    [InlineData(""" "op": "ParallelColumns@1" """, """, "when": "(ctx.request.user ?? '') == ''" """, """ "output": true """, "make 'a'")]
    [InlineData(""" "op": "ParallelColumns@1", "when": "(ctx.request.user ?? '') == ''" """, """, "when": "(ctx.request.user ?? '') == ''" """, """ "after": "scores" """, "make 'a'")]
    // The parent fills a feature of its own first: where that fails and is skipped, its branches never ran.
    [InlineData(""" "op": "SumOf@1", "config": { "column": "s.a", "into": "s.b", "reads": "col.item.price > 0" }, "on_failure": "skip" """, "",
        """ "output": true """, "make 'a'")]
    // The fallback of the parent appends rows the branch never saw.
    [InlineData(""" "op": "ParallelColumns@1", "on_failure": "fallback", "fallback": "more" """, "", """ "after": "seed" """,
        "attach the tap after a node after 'scores' that reads 'item.weight'")]
    // One that takes its rows from branches appends none of its own.
    [InlineData(""" "op": "ParallelColumns@1", "on_failure": "fallback", "fallback": "takes" """, "", """ "after": "seed" """, "attach the tap after 'scores'")]
    public void ATap_IsRefusedAFeatureABranchRead_WhereTheBranchMayNotHaveRun(string scores, string branch, string attach, string hint)
    {
        var compilation = TryCompile(TapOfABranchFeature(scores, branch), """ "id": "col.entity_id" """, columns: Nullable, taps: $$"""
            "t": { "attach": { {{attach}} }, "group": "all", "columns": { "w": "col.item.weight" } }
            """);

        var error = Assert.Single(compilation.Diagnostics, d => d.IsError);
        Assert.Equal("TAP_FEATURE_NOT_FETCHED", error.Code);
        Assert.StartsWith(hint, error.Hint);
    }

    private static string TapOfABranchFeature(string scores, string branch = "") => $$"""
        {{Seed}}, "scores": { "order": 200, {{scores}} },
        "a": { "role": "branch", "of": "scores", "op": "ExpressionScorer@1", "config": { "output_col": "s.a", "expr": "col.item.weight * 1.0" } {{branch}} },
        "nothing": { "role": "fallback", "op": "ParallelColumns@1" },
        "more": { "role": "fallback", "op": "ListSource@1", "config": { "ids": "[8]", "max_items": 1 } },
        "takes": { "role": "fallback", "op": "ParallelSources@1" }
        """;

    [Theory]
    // The parents run in every request: each branch filled the feature before the output.
    [InlineData(Columns + """, "on_failure": "skip" """, """ "output": true """)]
    // The parents may be skipped: the branch of the last one filled it where the tap after it is captured.
    [InlineData(Columns + """, "when": "(ctx.request.user ?? '') == ''" """, """ "after": "p4" """)]
    // A fallback that takes its rows from branches appends none of its own.
    [InlineData(Columns + """, "on_failure": "fallback", "fallback": "takes{i}" """, """ "output": true """)]
    [InlineData(Columns + """, "when": "(ctx.request.user ?? '') == ''", "on_failure": "fallback", "fallback": "takes{i}" """, """ "after": "p4" """)]
    public void ArmsThatChangeOnlyHowBranchesScore_LeaveTheFeatureATapLogsFilled_WithoutCheckingEveryCombination(string parent, string attach)
    {
        var compilation = TryCompile(ThreeScoringParents(parent), """ "id": "col.entity_id" """, columns: ThreeScores, taps: $$"""
            "t": { "attach": { {{attach}} }, "group": "all", "columns": { "w": "col.item.weight" } }
            """, experiments: Arms(Doubles), maxCombinationsChecked: 4);

        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
    }

    [Theory]
    // A branch that runs in every request fills the feature before the output: all three gated, none does.
    [InlineData(Columns, """ "r{i}": { "min_remaining_ms": 1 } """, """ "output": true """)]
    // So does the branch of a parent that runs in every request.
    [InlineData(Columns, """ "p{i}": { "min_remaining_ms": 1 } """, """ "output": true """)]
    // And of a parent whose own fill cannot fail without failing the request.
    [InlineData(Sums, """ "p{i}": { "on_failure": "skip" } """, """ "output": true """)]
    public void ArmsThatTakeAwayWhatABranchFilled_AreRefused_ForTheFeatureATapLogs(string parent, string patch, string attach)
    {
        var compilation = TryCompile(ThreeScoringParents(parent), """ "id": "col.entity_id" """, columns: ThreeScores, taps: $$"""
            "t": { "attach": { {{attach}} }, "group": "all", "columns": { "w": "col.item.weight" } }
            """, experiments: Arms(patch), maxCombinationsChecked: 4);

        Assert.Equal("TAP_FEATURE_NOT_FETCHED", Assert.Single(compilation.Diagnostics, d => d.IsError).Code);
    }

    private const string Doubles = """ "r{i}": { "config": { "expr": "col.item.weight * 2.0" } } """;

    /// <summary>One experiment per parent, each patching its nodes ({i}).</summary>
    private static (string, string)[] Arms(string patch) =>
        [.. Enumerable.Range(2, 3).Select(i => ($"arm{i}", $$""" { "nodes": { {{patch.Replace("{i}", $"{i}", StringComparison.Ordinal)}} } } """))];

    private const string Columns = """ "op": "ParallelColumns@1" """;

    private const string Sums = """ "op": "SumOf@1", "config": { "column": "s{i}", "into": "t{i}", "reads": "col.item.price > 0" } """;

    private const string ThreeScores = """
        "s2": { "type": "float64?" }, "s3": { "type": "float64?" }, "s4": { "type": "float64?" },
        "t2": { "type": "float64?" }, "t3": { "type": "float64?" }, "t4": { "type": "float64?" }
        """;

    private static string ThreeScoringParents(string parent) => $"{Seed}, {Scoring(2, parent)}, {Scoring(3, parent)}, {Scoring(4, parent)}";

    private static string Scoring(int i, string parent) => $$"""
        "p{{i}}": { "order": {{i}}00, {{parent.Replace("{i}", $"{i}", StringComparison.Ordinal)}} },
        "r{{i}}": { "role": "branch", "of": "p{{i}}", "op": "ExpressionScorer@1", "config": { "output_col": "s{{i}}", "expr": "col.item.weight * 1.0" } },
        "takes{{i}}": { "role": "fallback", "op": "ParallelSources@1" }
        """;

    [Fact]
    public void AnOperatorThatAppendsRows_TakesNoBranchesThatDoNot()
    {
        var error = Assert.Throws<ArgumentException>(() => new OperatorRegistry().Add(new OwnRowsFactory()));

        Assert.Contains("add Effects.RowSource to Branches", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACandidatesExplanation_HasAStepForEachBranch_BeforeTheStepOfItsParent()
    {
        var plan = Compile($$"""
            {{Seed}}, "scores": { "order": 200, "op": "ParallelColumns@1" },
            "a": { "role": "branch", "of": "scores", "op": "CompositeMultiplierScorer@1",
                   "config": { "output_col": "s.a", "base_expr": "col.item.weight * 2.0", "addends": { "one": "1.0" } } },
            {{Branch("a2", "s.c", 3, node: """, "on_failure": "fallback", "fallback": "a2_backup" """, config: """, "fail": true """)}},
            "a2_backup": { "role": "fallback", "op": "Meet@1", "config": { "column": "s.c", "value": 4.0 } },
            {{Branch("b", "s.b", 2, node: """, "when": "(ctx.request.user ?? '') == 'x'" """)}}
            """, """ "a": "col.s.a" """, columns: Nullable);

        var steps = (await Explain(plan, 1)).Steps;

        // The fallback of 'a2' ran after 'b' ended: the steps of a branch stay together, in branch order.
        Assert.Equal(["seed", "a of scores", "a2 of scores", "a2_backup of scores", "b of scores", "scores"], steps.Select(Name));
        Assert.Equal(["item.weight=10", "s.a=21"], steps[1].Values.Select(v => $"{v.Name}={v.Value}"));
        Assert.Equal(["base=20", "addend.one=1"], steps[1].Terms.Select(v => $"{v.Name}={v.Value}"));
        Assert.Equal((ExplainStepKind.Skipped, 0), (steps[4].Kind, steps[4].Values.Count));
        Assert.Empty(steps[5].Values);
    }

    [Fact]
    public async Task ACandidatesExplanation_SaysWhichBranchDroppedIt_AndWhy()
    {
        var plan = Compile($$"""
            {{Seed}}, "filters": { "order": 200, "op": "ParallelFilters@1" },
            "any": { "role": "branch", "of": "filters", "op": "ExpressionFilter@1", "config": { "predicate": "col.item.weight > 0" } },
            "light": { "role": "branch", "of": "filters", "op": "ExpressionFilter@1", "config": { "predicate": "col.item.weight < 30" } }
            """, """ "id": "col.entity_id" """);

        var candidate = await Explain(plan, 4);

        Assert.Equal((ExplainVerdict.Dropped, "filters"), (candidate.Verdict, candidate.DroppedBy));
        Assert.Equal(
            ["seed Entered", "any of filters Stayed kept: col.item.weight > 0 is true", "light of filters Dropped dropped: col.item.weight < 30 is false", "filters Dropped"],
            candidate.Steps.Select(s => $"{Name(s)} {s.Change} {s.Reason}".TrimEnd()));
    }

    [Theory]
    // The time 'a' keeps for its fallback is more than the request has: 'a' never starts, its fallback does.
    [InlineData("", """, "fallback_reserve_ms": 30000 """, "", "",
        "a of scores RolledBack: deadline exceeded", "a_backup of scores Ran", "scores Ran")]
    // The time 'scores' keeps for its fallback is kept from its branches and their fallbacks too: none starts.
    [InlineData(""", "on_failure": "fallback", "fallback": "nothing", "fallback_reserve_ms": 30000 """, "", "", "",
        "a of scores RolledBack: deadline exceeded", "a_backup of scores RolledBack: deadline exceeded", "scores RolledBack: branch 'a' failed", "nothing Ran")]
    // 'a' fails, and its fallback cannot fetch the feature it reads.
    [InlineData(""", "on_failure": "fallback", "fallback": "nothing" """, "", """, "fail": true """, """, "reads": "item.broken" """,
        "a of scores RolledBack: InvalidOperationException: told to fail", "a_backup of scores RolledBack: feature fetch failed", "scores RolledBack", "nothing Ran")]
    public async Task ACandidatesExplanation_HasAStepForEachAttemptOfABranch_ThatEndedBeforeItsOperatorStarted(
        string parent, string a, string aConfig, string backup, params string[] expected)
    {
        var plan = Compile($$"""
            {{Seed}}, "scores": { "order": 200, "op": "ParallelColumns@1" {{parent}} },
            {{Branch("a", "s.a", 1, node: """, "on_failure": "fallback", "fallback": "a_backup" """ + a, config: aConfig)}},
            "a_backup": { "role": "fallback", "op": "Meet@1", "config": { "column": "s.a", "value": 7.0 {{backup}} } },
            "nothing": { "role": "fallback", "op": "ParallelColumns@1" }
            """, """ "id": "col.entity_id" """, columns: Nullable);

        var steps = (await Explain(plan, 1)).Steps.Skip(1).Select(s => $"{Name(s)} {s.Kind}: {s.Detail}").ToArray();

        Assert.Equal(expected.Length, steps.Length);
        Assert.All(expected.Zip(steps), step => Assert.StartsWith(step.First, step.Second, StringComparison.Ordinal));
    }

    [Theory]
    // A row the fallback of a branch brought: both write the column, and it is told once, by the one whose row this is.
    [InlineData(8, "seed Ran Absent  0", "x of recall Ran Absent  0", "y of recall RolledBack Absent  0", "z of recall Ran Entered 4 1", "recall Ran Entered 9 0")]
    // A row the request had: the branch that brings it again starts from no rows, and its parent leaves the row as it was.
    [InlineData(3, "seed Ran Entered 3 0", "x of recall Ran Entered 1 1", "y of recall RolledBack Absent  0", "z of recall Ran Absent  0", "recall Ran Stayed 3 0")]
    public async Task ACandidatesExplanation_ShowsARow_InTheBranchThatBroughtIt(long id, params string[] expected)
    {
        var plan = Compile($$"""
            {{Seed}}, "recall": { "order": 200, "op": "ParallelSources@1" },
            "x": { "role": "branch", "of": "recall", "op": "Bring@1", "config": { "ids": [3, 9], "column": "w" } },
            "y": { "role": "branch", "of": "recall", "op": "Bring@1", "config": { "ids": [8], "column": "w", "fail": true }, "on_failure": "fallback", "fallback": "z" },
            "z": { "role": "fallback", "op": "Bring@1", "config": { "ids": [5, 6, 7, 8], "column": "w" } }
            """, """ "id": "col.entity_id" """, columns: """ "w": { "type": "float64?" } """);

        var steps = (await Explain(plan, id)).Steps;

        Assert.Equal(expected, steps.Select(s => $"{Name(s)} {s.Kind} {s.Change} {s.Rank} {s.Values.Count}"));
    }

    private static string Name(ExplainStep step) => step.BranchOf is null ? step.Node : $"{step.Node} of {step.BranchOf}";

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

    private static RequestArms Arms(ExecutionPlan plan, params string[] ids) => plan.ArmsFromIds(ids);

    internal static ValueTask<PipelineResult> Run(
        ExecutionPlan plan, RequestArms arms = default, bool record = false, RunReplay? replay = null, IBufferPool? pool = null) =>
        new PipelineExecutor(pool).ExecuteAsync(plan, new PipelineRequest
        {
            RequestId = "r",
            Inputs = new RequestInputs(),
            Deadline = TimeSpan.FromSeconds(20),
            Arms = arms,
            Record = record,
            Replay = replay,
        });

    internal static ExecutionPlan Compile(
        string nodes, string outputColumns, string? columns = null, string? requestColumns = null, string? values = null, string keyType = "int64")
    {
        var compilation = TryCompile(nodes, outputColumns, columns, requestColumns, values, keyType: keyType);
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        return compilation.Plan!;
    }

    private static PlanCompilation TryCompile(
        string nodes, string outputColumns, string? columns = null, string? requestColumns = null, string? values = null, string? taps = null,
        (string Id, string Patch)[]? experiments = null, int? maxCombinationsChecked = null, string keyType = "int64")
    {
        var root = Directory.CreateTempSubdirectory("stratarec-branches-").FullName;
        Write(root, "catalog/c.jsonc", """
            { "catalog_id": "c", "entities": { "item": { "key": "col.entity_id" }, "user": { "key": "ctx.request.user" } },
              "features": { "item.weight": { "type": "int64", "source": "items", "field": "weight", "default": 0 },
                            "user.weight": { "type": "int64", "source": "items", "field": "weight", "default": 0 },
                            "item.price": { "type": "int64", "source": "items", "field": "price", "default": 0 },
                            "item.broken": { "type": "int64", "source": "broken", "field": "weight", "default": 0 } } }
            """);
        Write(root, "bindings/local.jsonc", """
            { "environment": "local", "sources": { "items": { "connector": "memory@1", "data_file": "fixtures/items.json", "timeout_ms": 30000 },
                                                   "broken": { "connector": "memory@1", "data_file": "fixtures/items.json", "timeout_ms": 30000, "fail": true } },
              "services": { "s": { "client": "memory_list@1", "data_file": "fixtures/ids.json" } } }
            """);
        Write(root, "fixtures/ids.json", """ { "items": [7, 2, 8] } """);
        Write(root, "fixtures/items.json", """ { "1": { "weight": 10 }, "2": { "weight": 20 }, "3": { "weight": 30 }, "4": { "weight": 40 } } """);
        Write(root, "pipelines/p.jsonc", $$"""
            { "pipeline_id": "p", "entity_key_type": "{{keyType}}",
              "request_schema": { "user": { "type": "string?" } },
              "columns": { {{columns}} },
              "request_columns": { {{requestColumns}} },
              "param_schema": { "k": { "type": "int64" }, "take": { "type": "int64" }, "none": { "type": "int64" }, "quotas": { "type": "map<string,int64>" } },
              "params": { "k": 100, "take": 4, "none": 0, "quotas": { "s": 10, "off": null } },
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
        if (maxCombinationsChecked is { } limit)
        {
            request = new PlanCompileRequest
            {
                Pipeline = request!.Pipeline, Catalog = request.Catalog, Bindings = request.Bindings, Policy = request.Policy,
                Experiments = request.Experiments, ManifestId = request.ManifestId, ArtifactIds = request.ArtifactIds,
                ValidateArmsIndependently = false, MaxCombinationsChecked = limit,
            };
        }

        var operators = OperatorRegistry.CreateDefault()
            .Add(new MeetFactory()).Add(new DropFactory()).Add(new NoteFactory()).Add(new BringFactory()).Add(new StuckFactory()).Add(new BestOfFactory())
            .Add(new SumOfFactory()).Add(new HeldFactory()).Add(new TurnsFactory()).Add(new AwaitsFactory()).Add(new AsksFactory())
            .Add(new WeighFactory());
        return PlanCompiler.Compile(request!, new PlanEnvironment { BaseDirectory = root, Operators = operators });
    }

    private static void Write(string root, string path, string content)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    /// <summary>A place operators wait at until a number of them have arrived: only operators that run at the same time get past it.</summary>
    private sealed class Meeting(int parties)
    {
        private static readonly ConcurrentDictionary<string, Meeting> All = new();
        private static int _next;
        private readonly TaskCompletionSource _everyone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int _parties = parties;
        private int _arrived;

        public static string Last { get; private set; } = "";

        public static string Of(int parties)
        {
            var name = "m" + Interlocked.Increment(ref _next);
            All[name] = new Meeting(parties);
            return Last = name;
        }

        public static Task Everyone(string name) => All[name]._everyone.Task;

        public static Task Join(string? name, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(name))
            {
                return Task.CompletedTask;
            }

            var meeting = All[name];
            if (Interlocked.Increment(ref meeting._arrived) >= meeting._parties)
            {
                meeting._everyone.TrySetResult();
            }

            return meeting._everyone.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class MeetConfig
    {
        public required string Column { get; init; }

        public double Value { get; init; }

        public string? Group { get; init; }

        public string? Reads { get; init; }

        public bool Fail { get; init; }

        public bool Hang { get; init; }

        public bool EndsOnceCancelled { get; init; }

        public bool Cancels { get; init; }

        public bool Unreadable { get; init; }

        public string? Param { get; init; }
    }

    private sealed class UnreadableException : OperationCanceledException
    {
        public override string Message => throw new OperationCanceledException("its message");
    }

    /// <summary><c>Meet@1</c>: writes one value on every live row, after the operators of its group have all started.</summary>
    private sealed class MeetFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("Meet", 1, Effects.ColumnWriter, typeof(MeetConfig), "Writes a value on every row.");

        public Operator? Compile(OperatorCompileContext context)
        {
            if (context.BindConfig<MeetConfig>() is not { } config || !context.TryWriteColumn(config.Column, "/column", ColumnType.Float64, out var output))
            {
                return null;
            }

            return (config.Reads is null || context.TryReadColumn(config.Reads, "/reads", out _)) && (config.Param is null || context.TryParam(config.Param, "/param", out _))
                ? new Meet(config, output)
                : null;
        }

        private sealed class Meet(MeetConfig config, OutputColumn output) : Operator
        {
            public override async ValueTask ExecuteAsync(OperatorContext context)
            {
                await Meeting.Join(config.Group, context.CancellationToken);
                if (config.Hang)
                {
                    await Task.Delay(Timeout.Infinite, context.CancellationToken);
                }

                if (config.EndsOnceCancelled)
                {
                    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    await using var _ = context.CancellationToken.Register(() => cancelled.TrySetResult());
                    await cancelled.Task;
                }

                if (config.Fail)
                {
                    throw new InvalidOperationException("told to fail");
                }

                if (config.Cancels)
                {
                    throw new OperationCanceledException("gave up");
                }

                if (config.Unreadable)
                {
                    throw new UnreadableException();
                }

                var rows = context.LiveRows.ToArray();
                var values = new double[rows.Length];
                Array.Fill(values, config.Value);
                context.WriteFloats(output, rows, values);
            }
        }
    }

    private sealed class DropConfig
    {
        public required long[] Ids { get; init; }

        public string? Group { get; init; }

        public bool Fail { get; init; }

        public bool EndsOnceCancelled { get; init; }
    }

    /// <summary><c>Drop@1</c>: drops the rows of the given ids.</summary>
    private sealed class DropFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("Drop", 1, Effects.RowFilter, typeof(DropConfig), "Drops the rows of the given ids.");

        public Operator? Compile(OperatorCompileContext context) => context.BindConfig<DropConfig>() is { } config ? new Drop(config) : null;

        private sealed class Drop(DropConfig config) : Operator
        {
            public override async ValueTask ExecuteAsync(OperatorContext context)
            {
                await Meeting.Join(config.Group, context.CancellationToken);
                var rows = context.LiveRows.ToArray();
                var keep = rows.Select(row => !config.Ids.Contains(context.Table.GetKey(row).Int64Value)).ToArray();
                context.Retain(keep);
                if (config.EndsOnceCancelled)
                {
                    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    await using (context.CancellationToken.Register(() => cancelled.TrySetResult()))
                    {
                        await cancelled.Task;
                    }
                }

                if (config.Fail)
                {
                    throw new InvalidOperationException("told to fail");
                }
            }
        }
    }

    private sealed class NoteConfig
    {
        public required string Column { get; init; }

        public required string Text { get; init; }
    }

    /// <summary><c>Note@1</c>: writes a request column.</summary>
    private sealed class NoteFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("Note", 1, Effects.RequestWriter, typeof(NoteConfig), "Writes a request column.");

        public Operator? Compile(OperatorCompileContext context) =>
            context.BindConfig<NoteConfig>() is { } config && context.TryWriteRequestColumn(config.Column, "/column", out var output) ? new Note(config, output) : null;

        private sealed class Note(NoteConfig config, RequestOutput output) : Operator
        {
            public override ValueTask ExecuteAsync(OperatorContext context)
            {
                context.SetRequestValue(output, ScalarValue.FromString(config.Text));
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class NoConfig;

    private sealed class StuckConfig
    {
        public string? Group { get; init; }

        public string? Then { get; init; }

        public string? Param { get; init; }
    }

    /// <summary>
    /// <c>Stuck@1</c>: takes branches and waits for the caller to give up; then throws, returns as if it had not seen it
    /// (<c>"then": "returns"</c>) or reports a failure (<c>"fails"</c>).
    /// </summary>
    private sealed class StuckFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("Stuck", 1, Effects.None, typeof(StuckConfig), "Takes branches and waits for the caller to give up.")
        {
            Branches = Effects.ColumnWriter,
        };

        public Operator? Compile(OperatorCompileContext context) =>
            context.BindConfig<StuckConfig>() is { } config && (config.Param is null || context.TryParam(config.Param, "/param", out _)) ? new Stuck(config) : null;

        private sealed class Stuck(StuckConfig config) : Operator
        {
            public override async ValueTask ExecuteAsync(OperatorContext context)
            {
                await Meeting.Join(config.Group, context.CancellationToken);
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using (context.CancellationToken.Register(() => cancelled.TrySetResult()))
                {
                    await cancelled.Task;
                }

                if (config.Then == "fails")
                {
                    context.Fail("told to fail");
                }
                else if (config.Then != "returns")
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                }
            }
        }
    }

    private sealed class AsksConfig
    {
        public int Unanswered { get; init; }
    }

    /// <summary>
    /// <c>Asks@1</c>: calls a service that never answers its call number <c>unanswered</c> (cut off at the node's budget)
    /// and answers the others; once answered, keeps the first row.
    /// </summary>
    private sealed class AsksFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("Asks", 1, Effects.RowFilter, typeof(AsksConfig), "Asks a service, then keeps one row.");

        public Operator? Compile(OperatorCompileContext context) =>
            context.BindConfig<AsksConfig>() is { } config ? new Asks(new BoundService("s", new AllBut(config.Unanswered), IoRoles.Model, null)) : null;

        private sealed class Asks(BoundService service) : Operator
        {
            public override async ValueTask ExecuteAsync(OperatorContext context)
            {
                await context.CallAsync(service, new ServiceCall { Service = "s" }, new ServiceResponse(context.Memory));
                context.Truncate(1);
            }
        }

        private sealed class AllBut(int unanswered) : IServiceClient
        {
            private int _calls;

            public ValueTask<ServiceStatus> CallAsync(ServiceCall call, IServiceResponse response, CancellationToken cancellationToken) =>
                Interlocked.Increment(ref _calls) == unanswered ? new(Unanswered(cancellationToken)) : new(ServiceStatus.Ok);

            private static async Task<ServiceStatus> Unanswered(CancellationToken cancellationToken)
            {
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using (cancellationToken.Register(() => cancelled.TrySetResult()))
                {
                    await cancelled.Task;
                }

                cancellationToken.ThrowIfCancellationRequested();
                return ServiceStatus.Ok;
            }
        }
    }

    /// <summary><c>Awaits@1</c>: takes branches and waits itself for a context feature, which nothing fills before them.</summary>
    private sealed class AwaitsFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("Awaits", 1, Effects.None, typeof(NoConfig), "Takes branches and waits for a feature itself.")
        {
            Branches = Effects.ColumnWriter,
        };

        public Operator? Compile(OperatorCompileContext context) =>
            context.CompileAwaitedExpression("ctx.user.weight", "") is { } read ? new Awaits(context.AwaitedReadsOf([read])) : null;

        private sealed class Awaits(AwaitedReads reads) : Operator
        {
            public override ValueTask ExecuteAsync(OperatorContext context) => context.WhenEachReadyAsync([reads], (_, _) => { });
        }
    }

    private sealed class OwnRowsFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("OwnRows", 1, Effects.RowSource, typeof(NoConfig), "Appends rows of its own after branches that write columns.")
        {
            Branches = Effects.ColumnWriter,
        };

        public Operator? Compile(OperatorCompileContext context) => null;
    }

    private sealed class BestOfConfig
    {
        public required string ScoreCol { get; init; }
    }

    /// <summary><c>BestOf@1</c>: of the rows its branches brought for a key, takes the one with the highest score.</summary>
    private sealed class BestOfFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("BestOf", 1, Effects.RowSource, typeof(BestOfConfig), "Takes the best scored row of each key from its branches.")
        {
            Branches = Effects.RowSource,
        };

        public Operator? Compile(OperatorCompileContext context) =>
            context.BindConfig<BestOfConfig>() is { } config && context.TryReadBranchColumn(config.ScoreCol, "/score_col", StorageKinds.Number, out var score)
                ? new BestOf(score)
                : null;

        private sealed class BestOf(ColumnRef score) : Operator
        {
            public override int GetRowLimit(ReadOnlySpan<ScalarValue> parameters) => int.MaxValue;

            public override ValueTask ExecuteAsync(OperatorContext context)
            {
                var best = new Dictionary<long, (BranchResult Branch, int Row, double Score)>();
                foreach (var branch in context.Branches)
                {
                    if (!branch.Succeeded)
                    {
                        continue;
                    }

                    var rows = branch.LiveRows;
                    var scores = new double[rows.Length];
                    branch.ReadFloats(score, rows, scores, new bool[rows.Length]);
                    for (var i = 0; i < rows.Length; i++)
                    {
                        if (context.Table.ContainsKey(branch.Table.GetKey(rows[i])))
                        {
                            continue;
                        }

                        var key = branch.Table.GetKey(rows[i]).Int64Value;
                        if (!best.TryGetValue(key, out var held) || scores[i] > held.Score)
                        {
                            best[key] = (branch, rows[i], scores[i]);
                        }
                    }
                }

                foreach (var branch in context.Branches)
                {
                    var mine = best.Values.Where(b => b.Branch == branch).Select(b => b.Row).Order().ToArray();
                    if (mine.Length > 0)
                    {
                        context.AppendRows(branch, mine);
                    }
                }

                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class BringConfig
    {
        public long[] Ids { get; init; } = [];

        public string? Column { get; init; }

        public string? Reads { get; init; }

        public string? Note { get; init; }

        public bool Fail { get; init; }
    }

    /// <summary><c>Bring@1</c>: a row source that appends the given ids, with a value in a non-nullable column for each, and notes its ids in a request column.</summary>
    private sealed class BringFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("Bring", 1, Effects.RowSource | Effects.RequestWriter, typeof(BringConfig), "Appends the given ids.");

        public Operator? Compile(OperatorCompileContext context)
        {
            if (context.BindConfig<BringConfig>() is not { } config
                || (config.Reads is not null && context.CompileExpression(config.Reads, "/reads", StrataRec.Expressions.CompileOptions.Any) is null))
            {
                return null;
            }

            RequestOutput? note = null;
            if (config.Note is not null)
            {
                if (!context.TryWriteRequestColumn(config.Note, "/note", out var written))
                {
                    return null;
                }

                note = written;
            }

            if (config.Column is null)
            {
                return new Bring(config, null, note);
            }

            return context.TryWriteColumn(config.Column, "/column", ColumnType.Float64, out var output) ? new Bring(config, output, note) : null;
        }

        private sealed class Bring(BringConfig config, OutputColumn? output, RequestOutput? note) : Operator
        {
            public override int GetRowLimit(ReadOnlySpan<ScalarValue> parameters) => config.Ids.Length;

            public override ValueTask ExecuteAsync(OperatorContext context)
            {
                if (note is { } told)
                {
                    context.SetRequestValue(told, ScalarValue.FromString(string.Join(",", config.Ids)));
                }

                if (config.Fail)
                {
                    throw new InvalidOperationException("told to fail");
                }

                var first = context.AppendRows(config.Ids);
                if (output is { } column)
                {
                    context.WriteFloats(column, Enumerable.Range(first, config.Ids.Length).ToArray(), config.Ids.Select(id => (double)id).ToArray());
                }

                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class SumOfConfig
    {
        public required string Column { get; init; }

        public required string Into { get; init; }

        public string? Reads { get; init; }
    }

    /// <summary><c>SumOf@1</c>: writes, for every row, the sum of a column over the branches that wrote it.</summary>
    private sealed class SumOfFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("SumOf", 1, Effects.ColumnWriter, typeof(SumOfConfig), "Sums a column its branches wrote.")
        {
            Branches = Effects.ColumnWriter,
        };

        public Operator? Compile(OperatorCompileContext context) =>
            context.BindConfig<SumOfConfig>() is { } config && context.TryReadBranchColumn(config.Column, "/column", StorageKinds.Number, out var read)
            && context.TryWriteColumn(config.Into, "/into", ColumnType.Float64, out var output)
            && (config.Reads is null || context.CompileExpression(config.Reads, "/reads", StrataRec.Expressions.CompileOptions.Any) is not null)
                ? new SumOf(read, output)
                : null;

        private sealed class SumOf(ColumnRef read, OutputColumn output) : Operator
        {
            public override ValueTask ExecuteAsync(OperatorContext context)
            {
                var rows = context.LiveRows.ToArray();
                var sums = new double[rows.Length];
                var values = new double[rows.Length];
                var present = new bool[rows.Length];
                foreach (var branch in context.Branches)
                {
                    if (!branch.Succeeded)
                    {
                        continue;
                    }

                    branch.ReadFloats(read, rows, values, present);
                    for (var i = 0; i < rows.Length; i++)
                    {
                        sums[i] += present[i] ? values[i] : 0;
                    }
                }

                context.WriteFloats(output, rows, sums);
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary><c>Turns@1</c>: takes one row of each branch in turn, a row at a time.</summary>
    private sealed class TurnsFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("Turns", 1, Effects.RowSource, typeof(NoConfig), "Takes a row of each branch in turn.")
        {
            Branches = Effects.RowSource,
        };

        public Operator? Compile(OperatorCompileContext context) => new Turns();

        private sealed class Turns : Operator
        {
            public override int GetRowLimit(ReadOnlySpan<ScalarValue> parameters) => int.MaxValue;

            public override ValueTask ExecuteAsync(OperatorContext context)
            {
                for (var turn = 0; ; turn++)
                {
                    var any = false;
                    foreach (var branch in context.Branches)
                    {
                        var rows = branch.LiveRows;
                        if (turn < rows.Length)
                        {
                            any = true;
                            if (!context.Table.ContainsKey(branch.Table.GetKey(rows[turn])))
                            {
                                context.AppendRows(branch, rows.Slice(turn, 1));
                            }
                        }
                    }

                    if (!any)
                    {
                        return ValueTask.CompletedTask;
                    }
                }
            }
        }
    }

    private sealed class WeighConfig
    {
        public required string Scale { get; init; }
    }

    /// <summary><c>Weigh@1</c>: notes what its request's <see cref="Scale"/> has out when it runs.</summary>
    private sealed class WeighFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("Weigh", 1, Effects.None, typeof(WeighConfig), "Notes the bytes its request has rented and not given back.");

        public Operator? Compile(OperatorCompileContext context) => context.BindConfig<WeighConfig>() is { } config ? new Weigh(config.Scale) : null;

        private sealed class Weigh(string scale) : Operator
        {
            public override ValueTask ExecuteAsync(OperatorContext context)
            {
                Scale.Of(scale).Weigh();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>A pool that knows the bytes it has out, and what they were when a <c>Weigh@1</c> ran.</summary>
    internal sealed class Scale : IBufferPool
    {
        private static readonly ConcurrentDictionary<string, Scale> All = new();
        private static int _next;
        private readonly Dictionary<object, long> _out = new(ReferenceEqualityComparer.Instance);
        private long _bytes;

        public Scale() => All[Name] = this;

        public string Name { get; } = "scale" + Interlocked.Increment(ref _next);

        public long Weighed { get; private set; } = -1;

        public static Scale Of(string name) => All[name];

        public void Weigh()
        {
            lock (_out)
            {
                Weighed = _bytes;
            }
        }

        public T[] Rent<T>(int minimumLength)
        {
            var array = new T[Math.Max(1, minimumLength)];
            var bytes = (long)array.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
            lock (_out)
            {
                _out[array] = bytes;
                _bytes += bytes;
            }

            return array;
        }

        public void Return<T>(T[] array, bool clearArray)
        {
            lock (_out)
            {
                if (_out.Remove(array, out var bytes))
                {
                    _bytes -= bytes;
                }
            }
        }
    }

    private sealed class HeldConfig
    {
        public required string Hold { get; init; }
    }

    /// <summary><c>Held@1</c>: a row source that stays in its operator until its <see cref="Hold"/> lets it go.</summary>
    private sealed class HeldFactory : IOperatorFactory
    {
        public OperatorDescriptor Descriptor { get; } = new("Held", 1, Effects.RowSource, typeof(HeldConfig), "Stays in its operator until let go.");

        public Operator? Compile(OperatorCompileContext context) => context.BindConfig<HeldConfig>() is { } config ? new Held(Hold.Of(config.Hold)) : null;

        private sealed class Held(Hold hold) : Operator
        {
            public override int GetRowLimit(ReadOnlySpan<ScalarValue> parameters) => 1;

            public override async ValueTask ExecuteAsync(OperatorContext context) => await hold.StayAsync();
        }
    }

    /// <summary>
    /// The pool and the end of a request whose first branch is a <c>Held@1</c>: the pool refuses the buffer of a view of
    /// <paramref name="rows"/> rows once that branch is in its operator, and the branch leaves only after that.
    /// </summary>
    private sealed class Hold(int rows) : IBufferPool, IRequestEndObserver
    {
        private static readonly ConcurrentDictionary<string, Hold> All = new();
        private static int _next;
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _refused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _ended;
        private int _exited;
        private string? _name;

        public string Name
        {
            get
            {
                if (_name is null)
                {
                    All[_name = "h" + Interlocked.Increment(ref _next)] = this;
                }

                return _name;
            }
        }

        /// <summary>How many held operators had left when the request ended; -1 while it has not.</summary>
        public int ExitedWhenTheRequestEnded { get; private set; } = -1;

        public static Hold Of(string name) => All[name];

        public T[] Rent<T>(int minimumLength)
        {
            if (typeof(T) == typeof(int) && minimumLength == rows)
            {
                Assert.True(_entered.Task.Wait(TimeSpan.FromSeconds(20)));
                _refused.TrySetResult();
                throw new InvalidOperationException("no buffer for the view");
            }

            return SharedArrayBufferPool.Instance.Rent<T>(minimumLength);
        }

        public void Return<T>(T[] array, bool clearArray) => SharedArrayBufferPool.Instance.Return(array, clearArray);

        public void RequestEnded()
        {
            ExitedWhenTheRequestEnded = Volatile.Read(ref _exited);
            _ended = true;
        }

        public async Task StayAsync()
        {
            _entered.TrySetResult();
            await _refused.Task;

            // A request that ended without waiting for this operator is seen here before the operator leaves.
            for (var i = 0; i < 10_000 && !_ended; i++)
            {
                await Task.Yield();
            }

            Interlocked.Increment(ref _exited);
        }
    }
}
