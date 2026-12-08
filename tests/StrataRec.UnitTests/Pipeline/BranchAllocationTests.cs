using StrataRec.Core.Values;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Planning;

namespace StrataRec.UnitTests.Pipeline;

[Collection(AllocationMeasurement.Name)]
public sealed class BranchAllocationTests
{
    [Theory]
    [InlineData("int64", "ParallelSources@1")]
    [InlineData("string", "ParallelSources@1")]
    [InlineData("int64", "Turns@1")]
    [InlineData("string", "Turns@1")]
    public async Task ARunWithBranches_AllocatesNoMoreWithMoreCandidates(string keyType, string recall)
    {
        var few = await Measure(Plan(250, keyType, recall));
        var many = await Measure(Plan(4000, keyType, recall));

        // 3,750 more candidates: a byte for each in a view, a merge or a publish would be seen.
        Assert.InRange(many - few, long.MinValue, 3000);
    }

    [Theory]
    [InlineData("int64", false)]
    [InlineData("string", false)]
    [InlineData("int64", true)]
    [InlineData("string", true)]
    public async Task ARecallOfBranches_HoldsNoMoreAfterItThanOneSourceOfTheSameRows(string keyType, bool oneFails)
    {
        string Ids(int first, int count) => "[" + string.Join(", ", Enumerable.Range(first, count).Select(i => keyType == "string" ? $"'k{i}'" : $"{i}")) + "]";
        // 'z' appends a row to its view, sized for 4,000 as the request's table is, then fails on a list of another length.
        var failing = oneFails
            ? $$""", "z": { "role": "branch", "of": "recall", "on_failure": "skip", "op": "ListSource@1", "config": { "ids": "{{Ids(1, 1)}}", "max_items": 4000, "values": { "w": "[0.5, 0.6]" } } }"""
            : "";
        var branches = await HeldAfterTheRecall(keyType, $$"""
            "recall": { "order": 100, "op": "ParallelSources@1" },
            "x": { "role": "branch", "of": "recall", "op": "ListSource@1", "config": { "ids": "{{Ids(1, 4000)}}", "max_items": 4000, "rank_col": "pos" } },
            "y": { "role": "branch", "of": "recall", "op": "ListSource@1", "config": { "ids": "{{Ids(2001, 4000)}}", "max_items": 4000, "rank_col": "pos" } }{{failing}}
            """);
        var one = await HeldAfterTheRecall(keyType, $$"""
            "recall": { "order": 100, "op": "ListSource@1", "config": { "ids": "{{Ids(1, 6000)}}", "max_items": {{(oneFails ? 12000 : 8000)}}, "rank_col": "pos" } }
            """);

        // The same 6,000 rows in a table of the same size: a view the request kept, or an index of its keys, is tens of kilobytes.
        Assert.InRange(branches - one, long.MinValue, 2048);
    }

    private static async Task<long> HeldAfterTheRecall(string keyType, string recall)
    {
        var scale = new BranchNodeTests.Scale();
        var plan = BranchNodeTests.Compile(
            recall + $$""", "weigh": { "order": 200, "op": "Weigh@1", "config": { "scale": "{{scale.Name}}" } }""", """ "pos": "col.pos ?? 0" """, keyType: keyType);

        var result = await new PipelineExecutor(scale).ExecuteAsync(plan, new PipelineRequest
        {
            RequestId = "r", Inputs = new RequestInputs(), Deadline = TimeSpan.FromSeconds(20),
        }, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(6000, result.Outcomes.Single(o => o.NodeId == "recall").RowsOut);
        return scale.Weighed;
    }

    private static ExecutionPlan Plan(int candidates, string keyType, string recall)
    {
        string Ids(int first) => "[" + string.Join(", ", Enumerable.Range(first, candidates).Select(i => keyType == "string" ? $"'k{i}'" : $"{i}")) + "]";
        static string Branch(string id, string parent, string op, string config) =>
            $$""" "{{id}}": { "role": "branch", "of": "{{parent}}", "op": "{{op}}", "config": {{config}} } """;
        return BranchNodeTests.Compile($$"""
            "recall": { "order": 100, "op": "{{recall}}" }, "scores": { "order": 200, "op": "ParallelColumns@1" },
            "filters": { "order": 300, "op": "ParallelFilters@1" },
            {{Branch("x", "recall", "ListSource@1", $$$"""{ "ids": "{{{Ids(1)}}}", "max_items": {{{candidates}}}, "rank_col": "pos" }""")}},
            {{Branch("y", "recall", "ListSource@1", $$$"""{ "ids": "{{{Ids(candidates / 2)}}}", "max_items": {{{candidates}}}, "rank_col": "pos" }""")}},
            {{Branch("a", "scores", "ExpressionScorer@1", """{ "output_col": "s.a", "expr": "(col.pos ?? 0) * 2.0" }""")}},
            {{Branch("b", "scores", "ExpressionScorer@1", """{ "output_col": "s.b", "expr": "(col.pos ?? 0) + 0.5" }""")}},
            {{Branch("odd", "filters", "ExpressionFilter@1", """{ "predicate": "(col.pos ?? 0) % 7 != 0" }""")}},
            {{Branch("low", "filters", "ExpressionFilter@1", """{ "predicate": "(col.pos ?? 0) % 5 != 0" }""")}}
            """, """ "a": "col.s.a", "b": "col.s.b" """,
            columns: """ "s.a": { "type": "float64", "default": 0.0 }, "s.b": { "type": "float64", "default": 0.0 } """, keyType: keyType);
    }

    private static async Task<long> Measure(ExecutionPlan plan)
    {
        for (var i = 0; i < 5; i++)
        {
            Assert.True((await BranchNodeTests.Run(plan)).Succeeded);
        }

        var best = long.MaxValue;
        for (var round = 0; round < 7; round++)
        {
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var result = await BranchNodeTests.Run(plan);
            best = Math.Min(best, GC.GetTotalAllocatedBytes(precise: true) - before);
            Assert.Equal(100, result.Items.Count);
        }

        return best;
    }
}
