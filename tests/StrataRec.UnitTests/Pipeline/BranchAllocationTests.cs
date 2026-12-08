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
