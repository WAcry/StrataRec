using StrataRec.Artifacts.Model;
using StrataRec.Experiments.Compilation;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Planning;
using static StrataRec.IntegrationTests.CombinationLimitTests;

namespace StrataRec.IntegrationTests;

public sealed class ArmAddedSourceTests
{
    // First of the branches, so the rows it brings are its own.
    private const string Branch = """
        { "role": "branch", "of": "recall", "order": 0, "on_failure": "skip", "op": "ServiceSource@1",
          "config": { "service": "aaa", "limit_param": "recall_quotas.aaa" } }
        """;

    [Fact]
    public async Task ASourceAnArmAdds_AsABranchWithItsQuota_RunsOnlyWhereThatArmIs()
    {
        var host = Host();
        host.Request.Pipeline.Output.Columns["primary"] = "col.recall.primary_source";
        var request = With(host.Request, [Treatment("a", $$"""{ "params": { "recall_quotas": { "aaa": 10 } }, "nodes": { "aaa": {{Branch}} } }""")],
            validateArmsIndependently: true);

        var unified = Loaded(host, bindings => PlanCompiler.Compile(request, host.Environment, bindings));

        foreach (var arms in new[] { Array.Empty<string>(), ["a/t"] })
        {
            var merged = Loaded(host, bindings => PlanCompiler.CompileMerged(request, arms, host.Environment, bindings));
            var (actual, ran, called) = await Run(unified, unified.ArmsFromIds(arms));
            var expected = await Run(merged, default);
            Assert.NotEmpty(expected.Items);
            Assert.Equal(expected.Items, actual);
            Assert.Equal(expected.Ran, ran);
            Assert.Equal(expected.Called, called);
            Assert.Equal(arms.Length > 0, ran.Contains("aaa"));
            Assert.Equal(arms.Length > 0, called.Contains("aaa"));
        }
    }

    [Theory]
    [InlineData($$"""{ "nodes": { "aaa": {{Branch}} } }""", "/arms/t/nodes/aaa")]
    [InlineData("""{ "nodes": { "popular": { "config": { "limit_param": "recall_quotas.aaa" } } } }""", "/arms/t/nodes/popular")]
    public void ASourcesQuota_MustBeDeclaredWhereTheArmThatNamesItIs(string patch, string pointer)
    {
        var host = Host();
        var request = With(host.Request,
        [
            Treatment("a", """{ "params": { "recall_quotas": { "aaa": 10 } } }"""),
            Treatment("b", patch),
        ]);
        Assert.Contains(PlanCompiler.CompileMerged(request, ["b/t"], host.Environment).Diagnostics, d => d.IsError && d.Code == "PARAM_UNKNOWN");
        Assert.True(PlanCompiler.CompileMerged(request, ["a/t", "b/t"], host.Environment).Succeeded);

        var unified = PlanCompiler.Compile(request, host.Environment);

        var error = Assert.Single(unified.Diagnostics, d => d.IsError);
        Assert.Equal(("NAME_NOT_DECLARED", "experiment:b", pointer), (error.Code, error.Artifact, error.Pointer));
        Assert.Contains("'param.recall_quotas.aaa'", error.Message, StringComparison.Ordinal);
    }

    private static HomeFeedTestHost Host() => HomeFeedTestHost.LoadModified(root =>
    {
        var bindings = Path.Combine(root, "bindings", "local.jsonc");
        var text = File.ReadAllText(bindings);
        const string anchor = "\"services\": {";
        Assert.Contains(anchor, text, StringComparison.Ordinal);
        File.WriteAllText(bindings, text.Replace(anchor, anchor + """
             "aaa": { "client": "memory_list@1", "data_file": "fixtures/recall_popular.json" },
            """, StringComparison.Ordinal));
    });

    private static ExecutionPlan Loaded(HomeFeedTestHost host, Func<IPlanBindings, PlanCompilation> compile)
    {
        var lease = host.Bindings.OpenLease();
        var compilation = lease.CompileAsync(compile).GetAwaiter().GetResult();
        Assert.Empty(lease.WaitLoadedAsync().GetAwaiter().GetResult());
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        return compilation.Plan!;
    }

    /// <returns>The items with the branch that brought each, the nodes that ran, and the services called.</returns>
    private static async Task<(List<string> Items, List<string> Ran, List<string> Called)> Run(ExecutionPlan plan, RequestArms arms)
    {
        var result = await new PipelineExecutor().ExecuteAsync(plan, new PipelineRequest
        {
            RequestId = "req-1001", Inputs = HomeFeedTestHost.Inputs(1001, "home"), Arms = arms, Deadline = HomeFeedTestHost.Deadline,
            TimeMs = 1_767_225_600_000, Record = true,
        }, TestContext.Current.CancellationToken);
        Assert.True(result.Succeeded, result.Error);
        return (result.Items.Select(i => $"{i.Id}:{i.Columns["primary"]}").ToList(),
            result.Outcomes.Where(o => o.Kind is not (NodeOutcomeKind.SkippedWhen or NodeOutcomeKind.SkippedDeadline or NodeOutcomeKind.SkippedInput))
                .Select(o => o.NodeId).ToList(),
            result.Recording!.ServiceCalls.Select(c => c.Service).Order(StringComparer.Ordinal).ToList());
    }
}
