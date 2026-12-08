using StrataRec.Pipeline.Planning;

namespace StrataRec.UnitTests.Pipeline;

[Collection(AllocationMeasurement.Name)]
public sealed class WhereAllocationTests
{
    [Fact]
    public async Task NodesWithWhere_AllocateNoMoreWithMoreCandidates()
    {
        var few = await Measure(Plan(250));
        var many = await Measure(Plan(4000));

        // 3,750 more candidates: a byte for each in a scope, a widened ranking or a carried value would be seen.
        Assert.InRange(many - few, long.MinValue, 3000);
    }

    private static ExecutionPlan Plan(int candidates) => WhereTests.Compile($$"""
        "seed": { "order": 100, "op": "ListSource@1", "config": { "ids": "[{{string.Join(", ", Enumerable.Range(1, candidates))}}]", "max_items": {{candidates}} } },
        "base": { "order": 200, "op": "ExpressionScorer@1", "config": { "output_col": "score", "expr": "col.entity_id * 1.0" } },
        "boost": { "order": 300, "op": "ExpressionScorer@1", "where": "col.entity_id % 2 == 0", "config": { "output_col": "score", "expr": "col.score * 2.0" } },
        "half": { "order": 400, "op": "ExpressionScorer@1", "where": "col.entity_id % 3 == 0", "config": { "output_col": "c", "expr": "col.score + 1.0" } },
        "count": { "order": 500, "op": "RequestAggregate@1", "where": "col.entity_id % 5 == 0", "config": { "values": { "n": { "fn": "count" } } } },
        "drop": { "order": 600, "op": "ExpressionFilter@1", "where": "col.entity_id % 7 == 0", "config": { "predicate": "col.entity_id % 2 == 0" } },
        "scores": { "order": 700, "op": "ParallelColumns@1" },
        "a": { "role": "branch", "of": "scores", "op": "ExpressionScorer@1", "where": "col.entity_id % 4 == 0", "config": { "output_col": "a", "expr": "1.0" } }
        """, """ "score": "col.score", "c": "col.c ?? -1.0", "a": "col.a ?? -1.0" """,
        columns: """ "score": { "type": "float64", "flow": true, "default": 0 }, "c": { "type": "float64?" }, "a": { "type": "float64?" } """,
        requestColumns: """ "n": { "type": "int64" } """);

    private static async Task<long> Measure(ExecutionPlan plan)
    {
        for (var i = 0; i < 5; i++)
        {
            Assert.True((await WhereTests.Run(plan)).Succeeded);
        }

        var best = long.MaxValue;
        for (var round = 0; round < 7; round++)
        {
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var result = await WhereTests.Run(plan);
            best = Math.Min(best, GC.GetTotalAllocatedBytes(precise: true) - before);
            Assert.True(result.Succeeded, result.Error);
        }

        return best;
    }
}
