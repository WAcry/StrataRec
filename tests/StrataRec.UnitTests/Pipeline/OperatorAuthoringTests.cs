using StrataRec.Artifacts.Model;
using StrataRec.Core.Columns;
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

namespace StrataRec.UnitTests.Pipeline;

public sealed class OperatorAuthoringTests
{
    private const long BeyondFloat64 = (1L << 53) + 1;

    // Item 3 has no f64 (the feature is nullable); item 4 has no f32 and gets its default, 9.
    private static readonly (long Id, double? F64, float? F32, int I32, long I64)[] Items =
    [
        (1, 0.1, 0.25f, 1, 3),
        (2, 1.5, 0.75f, 2, BeyondFloat64),
        (3, null, 1.25f, 3, -1),
        (4, -2.0, null, 4, 0),
    ];

    [Theory]
    [InlineData("item.f64", true, "float64?", new[] { 0.2, 3.0, double.NaN, -4.0 })]
    [InlineData("item.f64", true, "float32?", new[] { 0.2, 3.0, double.NaN, -4.0 })]
    [InlineData("item.f32", false, "float64", new[] { 0.5, 1.5, 2.5, 18.0 })]
    [InlineData("item.f32", false, "float32", new[] { 0.5, 1.5, 2.5, 18.0 })]
    [InlineData("item.i32", false, "float32", new[] { 2.0, 4.0, 6.0, 8.0 })]
    [InlineData("item.i64", false, "float64", new[] { 6.0, 2.0 * (1L << 53), -2.0, 0.0 })]
    public async Task ANumericColumnOfAnyWidth_IsReadAsFloat64_AndWrittenAsTheOutputColumnHoldsIt(string input, bool nullable, string output, double[] doubled)
    {
        var scale = new ScaleFactory();
        var plan = Compile(scale, $$"""{ "in": "{{input}}", "out": "x.out", "nullable": {{(nullable ? "true" : "false")}} }""",
            $$""" "x.out": { "type": "{{output}}"{{(output.EndsWith('?') ? "" : ", \"default\": 0.0")}} } """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        var narrow = ColumnType.Parse(output).Kind == StorageKind.Float32;
        for (var i = 0; i < Items.Length; i++)
        {
            var written = result.Items[i].Columns["out"];
            if (double.IsNaN(doubled[i]))
            {
                Assert.True(written.IsMissing, $"row {i} has {written}");
                Assert.True(double.IsNaN(scale.Read[i]));
                Assert.False(scale.Present[i]);
                continue;
            }

            Assert.Equal(narrow ? (float)doubled[i] : doubled[i], written.AsFloat64());
            Assert.Equal(doubled[i] / 2, scale.Read[i]);
            Assert.True(nullable ? scale.Present[i] : scale.Present.Length == 0);
        }
    }

    [Fact]
    public async Task AColumnNotProducedInTheRequest_ReadsAsMissingInEveryRow()
    {
        var scale = new ScaleFactory();
        var plan = Compile(scale, """{ "in": "x.maybe", "out": "x.out", "nullable": true }""",
            """ "x.maybe": { "type": "float64?" }, "x.out": { "type": "float64?" } """,
            """ "pre": { "order": 150, "op": "ExpressionScorer@1", "when": "(ctx.request.user ?? '') == 'nobody'", "config": { "output_col": "x.maybe", "expr": "1.0" } }, """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.All(result.Items, item => Assert.True(item.Columns["out"].IsMissing));
        Assert.All(scale.Read, value => Assert.True(double.IsNaN(value)));
        Assert.Equal(new bool[Items.Length], scale.Present);
    }

    [Theory]
    [InlineData("item.f64")]
    [InlineData("x.maybe")]
    public async Task AReadWithFewerFlagsThanRows_IsRefused_BeforeAnyValueIsRead_WhetherOrNotTheColumnWasProduced(string input)
    {
        var scale = new ScaleFactory();
        var plan = Compile(scale, $$"""{ "in": "{{input}}", "out": "x.out", "nullable": true, "short_mask": true }""",
            """ "x.maybe": { "type": "float64?" }, "x.out": { "type": "float64?" } """,
            """ "pre": { "order": 150, "op": "ExpressionScorer@1", "when": "(ctx.request.user ?? '') == 'nobody'", "config": { "output_col": "x.maybe", "expr": "1.0" } }, """);

        Assert.True((await Run(plan)).Succeeded);

        Assert.Equal([-1, -1, -1, -1], scale.Read);
    }

    [Theory]
    [InlineData("item.f64", "unchecked", "reads column 'item.f64' (float64?) without 'present'")]
    [InlineData("item.f64", "forged", "Column 'item.f64' has no value in 1 of the 4 row(s) node 'scale' reads.")]
    [InlineData("x.maybe", "forged", "Column 'x.maybe' was not produced in this request, and node 'scale' needs a value in every row.")]
    public async Task ReadingWithoutPresent_AColumnThatLacksAValue_FailsTheNode_AndNothingItWroteIsKept(string input, string how, string detail)
    {
        var plan = Compile(new ScaleFactory(), $$"""{ "in": "{{input}}", "out": "x.out", "nullable": true, "{{how}}": true }""",
            """ "x.maybe": { "type": "float64?" }, "x.out": { "type": "float64?" } """,
            """ "pre": { "order": 150, "op": "ExpressionScorer@1", "when": "(ctx.request.user ?? '') == 'nobody'", "config": { "output_col": "x.maybe", "expr": "1.0" } }, """,
            onFailure: "skip");

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        var outcome = result.Outcomes.Single(o => o.NodeId == "scale");
        Assert.Equal(NodeOutcomeKind.Failed, outcome.Kind);
        Assert.Contains(detail, outcome.Detail, StringComparison.Ordinal);
        Assert.All(result.Items, item => Assert.True(item.Columns["out"].IsMissing));
    }

    [Theory]
    [InlineData("""{ "in": "item.tag", "out": "x.out" }""", "/in",
        "Column 'item.tag' is string, but Scale@1 reads int32, int64, float32 or float64 here.", "name a column or feature of type int32, int64, float32 or float64")]
    [InlineData("""{ "in": "item.vec", "out": "x.out" }""", "/in",
        "Column 'item.vec' is list<float32,2>, but Scale@1 reads int32, int64, float32 or float64 here.", "name a column or feature of type int32, int64, float32 or float64")]
    [InlineData("""{ "in": "item.tag", "out": "x.out", "hint": "scale a score" }""", "/in",
        "Column 'item.tag' is string, but Scale@1 reads int32, int64, float32 or float64 here.", "scale a score")]
    [InlineData("""{ "in": "item.f32", "out": "x.count" }""", "/out",
        "Column 'x.count' is int64?, but Scale@1 writes float32 or float64 here.", "declare 'x.count' under /columns as float32 or float64, or name another column")]
    [InlineData("""{ "in": "item.f32", "out": "x.count", "hint": "write a score" }""", "/out",
        "Column 'x.count' is int64?, but Scale@1 writes float32 or float64 here.", "write a score")]
    public void AColumnOfAnotherTypeThanTheOperatorTakes_IsOneErrorAtItsConfigKey(string config, string key, string message, string hint)
    {
        var compilation = TryCompile(new ScaleFactory(), config, """ "x.out": { "type": "float64?" }, "x.count": { "type": "int64?" } """);

        var error = Assert.Single(compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(("COLUMN_TYPE_MISMATCH", "/nodes/scale/config" + key, message, hint), (error.Code, error.Pointer, error.Message, error.Hint));
    }

    [Fact]
    public void AColumnOfAnotherTypeRead_AndOneWritten_AreBothReported()
    {
        var compilation = TryCompile(new ScaleFactory(), """{ "in": "item.tag", "out": "x.count" }""", """ "x.count": { "type": "int64?" } """);

        Assert.Equal(["/nodes/scale/config/in", "/nodes/scale/config/out"],
            compilation.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Pointer).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AnUndeclaredColumn_IsDeclaredWithTheOperatorsType_WhichMustBeOneItSaysItWrites()
    {
        var plan = Compile(new ScaleFactory(), """{ "in": "item.f32", "out": "x.fresh", "declare": "float32?" }""", string.Empty, output: "x.fresh");

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([0.5, 1.5, 2.5, 18.0], result.Items.Select(item => item.Columns["out"].AsFloat64()));
        var wrong = Assert.Throws<ArgumentException>(
            () => TryCompile(new ScaleFactory(), """{ "in": "item.f32", "out": "x.fresh", "declare": "int64?" }""", string.Empty));
        Assert.StartsWith("Operator 'Scale@1' would declare 'x.fresh' as int64?, which is not float32 or float64.", wrong.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(StorageKinds.Float, "float32", true)]
    [InlineData(StorageKinds.Float, "float64?", true)]
    [InlineData(StorageKinds.Float, "int64", false)]
    [InlineData(StorageKinds.Float, "list<float32>", false)]
    [InlineData(StorageKinds.Integer | StorageKinds.String, "string?", true)]
    [InlineData(StorageKinds.Integer | StorageKinds.String, "int32", true)]
    [InlineData(StorageKinds.Integer | StorageKinds.String, "bool", false)]
    [InlineData(StorageKinds.Bool, "bool", true)]
    [InlineData(StorageKinds.Number, "list<int64>", false)]
    [InlineData(StorageKinds.None, "float64", false)]
    public void AType_IsOneOfTheKinds_WhenItIsAScalarOfOne(StorageKinds kinds, string type, bool expected)
    {
        Assert.Equal(expected, ColumnType.Parse(type).IsOneOf(kinds));
        Assert.False(default(ColumnType).IsOneOf(kinds));
    }

    [Theory]
    [InlineData(StorageKinds.None, "no type")]
    [InlineData(StorageKinds.String, "string")]
    [InlineData(StorageKinds.Float, "float32 or float64")]
    [InlineData(StorageKinds.Number | StorageKinds.Bool, "bool, int32, int64, float32 or float64")]
    public void Kinds_AreNamedAsTypesAreWritten(StorageKinds kinds, string names) => Assert.Equal(names, ColumnType.NamesOf(kinds));

    [Fact]
    public async Task ACallAboutRows_SendsTheirEntitiesInOrder_WithTheRequestsIdAndSeed()
    {
        var client = new FlagClient();
        var filter = new FlagFilterFactory(client, outputs: ["keep"]);
        var plan = Compile(filter, "{}", string.Empty, op: "FlagFilter@1", output: null);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([1L, 3L], result.Items.Select(item => item.Id.Int64Value));
        var (call, items) = Assert.Single(client.Calls);
        Assert.Equal(("flags", 4, 0, "r"), (call.Service, call.BatchSize, call.Limit, call.RequestId));
        Assert.Equal([1L, 2L, 3L, 4L], items);
        Assert.Equal(["keep"], call.Outputs.ToArray());
        Assert.Equal(filter.Seed, call.Options.Seed);
        Assert.Equal("weights", Assert.Single(call.Inputs.ToArray()).Name);
    }

    [Theory]
    [InlineData("other", "service 'flags' answered no output 'other'")]
    [InlineData("score", "service 'flags' answered output 'score' as float32, not bool")]
    [InlineData("short", "service 'flags' answered 3 value(s) of output 'short' for 4 row(s)")]
    [InlineData("note", "service 'flags' answered output 'note' as text, not bool")]
    public async Task AnOutputThatIsNotOneValuePerRowOfTheTypeRead_SaysWhatTheServiceAnswered(string output, string failure)
    {
        var plan = Compile(new FlagFilterFactory(new FlagClient(), outputs: [output]), "{}", string.Empty, op: "FlagFilter@1", onFailure: "skip", output: null);

        var result = await Run(plan);

        var outcome = result.Outcomes.Single(o => o.NodeId == "scale");
        Assert.Equal(NodeOutcomeKind.Failed, outcome.Kind);
        Assert.StartsWith(failure + " (", outcome.Detail, StringComparison.Ordinal);
        Assert.Equal(4, result.Items.Count);
    }

    [Fact]
    public void AStringOutputWithARowLeftUnwritten_IsNotOneValuePerRow()
    {
        var response = new ServiceResponse(new RequestMemory());
        response.GetValues<string>("tags", 3).Span[..2].Fill("ok");

        Assert.False(response.TryGetValues<string>("tags", 3, out _, out var problem));
        Assert.Equal("no value for row 2 of output 'tags'", problem);
    }

    /// <summary>The table has four rows; its storage has room for more, and row 4 of it holds no entity.</summary>
    [Theory]
    [InlineData(4)]
    [InlineData(int.MaxValue)]
    public async Task ACallAboutARowTheTableDoesNotHave_FailsThroughItsTask_AndNeverReachesTheService(int row)
    {
        var client = new FlagClient();
        var factory = new FlagFilterFactory(client, outputs: ["keep"]) { BadRow = row };
        var plan = Compile(factory, "{}", string.Empty, op: "FlagFilter@1", onFailure: "skip", output: null);

        var result = await Run(plan);

        Assert.Equal(NodeOutcomeKind.Failed, result.Outcomes.Single(o => o.NodeId == "scale").Kind);
        Assert.False(factory.ThrewBeforeTheTask);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task ACallWhoseItemsTheHostsPoolRefuses_FailsThroughItsTask_AndNeverReachesTheService()
    {
        var client = new FlagClient();
        var factory = new FlagFilterFactory(client, outputs: ["keep"]);
        var plan = Compile(factory, "{}", string.Empty, op: "FlagFilter@1", onFailure: "skip", output: null);

        var result = await Run(plan, new PipelineExecutor(new RefusingItems(factory)));

        Assert.Equal(NodeOutcomeKind.Failed, result.Outcomes.Single(o => o.NodeId == "scale").Kind);
        Assert.False(factory.ThrewBeforeTheTask);
        Assert.Empty(client.Calls);
    }

    /// <summary>Refuses the buffer the operator's call rents for its items.</summary>
    private sealed class RefusingItems(FlagFilterFactory factory) : IBufferPool
    {
        public T[] Rent<T>(int minimumLength) => factory.Calling && typeof(T) == typeof(EntityKey)
            ? throw new InvalidOperationException("No buffer for the items.")
            : SharedArrayBufferPool.Instance.Rent<T>(minimumLength);

        public void Return<T>(T[] array, bool clearArray) => SharedArrayBufferPool.Instance.Return(array, clearArray);
    }

    [Fact]
    public async Task ReadingANullableColumn_WhenNoRowIsLeft_ReadsNothing()
    {
        var plan = Compile(new ScaleFactory(), """{ "in": "item.f64", "out": "x.out", "nullable": true }""", """ "x.out": { "type": "float64?" } """,
            """ "cut": { "order": 150, "op": "ExpressionFilter@1", "config": { "predicate": "false" } }, """);

        var result = await Run(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Empty(result.Items);
    }

    [Theory]
    [InlineData("")]
    [InlineData(""" "when": "(ctx.request.user ?? '') == 'nobody'", """)]
    public async Task AColumnThatIsNoNumber_IsNotReadAsNumbers_WhetherOrNotItWasProduced(string when)
    {
        var plan = Compile(new ScaleFactory(), """{ "in": "x.text", "out": "x.out", "nullable": true, "any": true }""",
            """ "x.text": { "type": "string?" }, "x.out": { "type": "float64?" } """,
            $$""" "pre": { "order": 150, "op": "ExpressionScorer@1", {{when}} "config": { "output_col": "x.text", "expr": "'a'" } }, """,
            onFailure: "skip");

        var outcome = (await Run(plan)).Outcomes.Single(o => o.NodeId == "scale");

        Assert.Equal(NodeOutcomeKind.Failed, outcome.Kind);
        Assert.Contains("Column 'x.text' is string?: node 'scale' cannot read it as numbers.", outcome.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void APresentSpanShorterThanTheRows_IsRefusedBeforeAnythingIsReadOrWritten()
    {
        var column = new ScalarColumn<double>(ColumnType.Float64, 2, new RequestMemory());
        ColumnValues.WriteFloats(column, [0, 1], [5, 7]);

        Assert.Throws<ArgumentOutOfRangeException>(() => ColumnValues.WriteFloats(column, [0, 1], [10, 20], [false]));
        var read = new double[] { -1, -1 };
        Assert.Throws<ArgumentOutOfRangeException>(() => ColumnValues.ReadFloats(column, [0, 1], read, new bool[1]));

        Assert.Equal([-1, -1], read);
        Assert.Equal(0, ColumnValues.ReadFloats(column, [0, 1], read));
        Assert.Equal([5, 7], read);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void NaNAndInfinitiesAWriterLeftBeforeCommit_HaveNoValue_AsHasSaysOfThem(bool float32, bool nullable)
    {
        var type = float32 ? ColumnType.Float32 : ColumnType.Float64;
        var column = ColumnBuffer.Create(nullable ? type.AsNullable() : type, 4, new RequestMemory());
        ColumnValues.WriteFloats(column, [0, 1, 2, 3], [double.PositiveInfinity, 2, double.NegativeInfinity, double.NaN]);
        var values = new double[4];
        var present = new bool[4];

        var missing = ColumnValues.ReadFloats(column, [0, 1, 2, 3], values, present);

        Assert.Equal(3, missing);
        Assert.Equal([false, true, false, false], present);
        Assert.Equal([double.NaN, 2, double.NaN, double.NaN], values);
    }

    [Theory]
    [InlineData("""{ "in": "item.f32", "out": "x.flag", "writes": "bool" }""", "COLUMN_UNDECLARED", "declare it under /columns as bool")]
    [InlineData("""{ "in": "item.f33", "out": "x.out" }""", "COLUMN_UNKNOWN", "did you mean 'item.f32'?")]
    [InlineData("""{ "in": "item.tagg", "out": "x.out" }""", "COLUMN_UNKNOWN", null)]
    [InlineData("""{ "in": "item.f64", "out": "x.out" }""", "COLUMN_NULLABLE",
        "declare the column or feature with a type without '?' and a default, or derive a non-nullable feature with '??'")]
    public void TheFixOfAnError_IsOneTheOperatorsKindsAccept(string config, string code, string? hint)
    {
        // The catalog has a feature of a source nothing binds: naming a candidate for a hint refers to no feature.
        var compilation = TryCompile(new ScaleFactory(), config, """ "x.out": { "type": "float64?" } """);

        var error = Assert.Single(compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal((code, hint), (error.Code, error.Hint));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("a bit that is no kind")]
    public void AnOperatorThatNamesNoKind_IsADefectOfTheOperator_NotAnErrorOfTheConfiguration(string writes) =>
        Assert.Throws<ArgumentException>(() => TryCompile(new ScaleFactory(), $$"""{ "in": "item.f32", "out": "x.out", "writes": "{{writes}}" }""", """ "x.out": { "type": "float64?" } """));

    [Theory]
    [InlineData("MmrDiversifier@1", """{ "score_col": "item.tag", "embedding_col": "missing.vec", "lambda": 1 }""",
        new[] { "COLUMN_TYPE_MISMATCH /nodes/scale/config/score_col", "COLUMN_UNKNOWN /nodes/scale/config/embedding_col" })]
    [InlineData("TopK@1", """{ "score_col": "x.text@scale", "k": 1 }""",
        new[] { "COLUMN_TYPE_MISMATCH /nodes/scale/config/score_col", "VERSION_REF_SELF /nodes/scale/config" })]
    public void ABuiltInOperator_ReportsEachMistakeOfItsConfig_NotOnlyTheFirst(string op, string config, string[] errors)
    {
        var compilation = TryCompile(new ScaleFactory(), config, """ "x.text": { "type": "string?" } """, op: op);

        Assert.Equal(errors, compilation.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => $"{d.Code} {d.Pointer}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ACallAboutRows_WithoutAService_IsAFaultedTask()
    {
        var context = new OperatorContext(null!, "n", Effects.RowFilter, new AttemptBudget(CancellationToken.None, long.MaxValue));

        var call = context.CallAsync(null!, [], Array.Empty<string>(), new ServiceResponse(new RequestMemory()));

        Assert.Equal("service", (await Assert.ThrowsAsync<ArgumentNullException>(() => call)).ParamName);
    }

    private static ValueTask<PipelineResult> Run(ExecutionPlan plan, PipelineExecutor? executor = null) => (executor ?? new PipelineExecutor()).ExecuteAsync(plan, new PipelineRequest
    {
        RequestId = "r",
        Inputs = new RequestInputs(),
        Deadline = TimeSpan.FromSeconds(30),
    });

    private static ExecutionPlan Compile(
        IOperatorFactory factory, string config, string columns, string before = "", string op = "Scale@1", string onFailure = "fail_request", string? output = "x.out")
    {
        var compilation = TryCompile(factory, config, columns, before, op, onFailure, output);
        Assert.True(compilation.Succeeded, string.Join("\n", compilation.Diagnostics));
        return compilation.Plan!;
    }

    private static PlanCompilation TryCompile(
        IOperatorFactory factory, string config, string columns, string before = "", string op = "Scale@1", string onFailure = "fail_request", string? output = null)
    {
        var root = Directory.CreateTempSubdirectory("stratarec-operator-authoring-").FullName;
        Write(root, "catalog/c.jsonc", """
            { "catalog_id": "c",
              "entities": { "item": { "key": "col.entity_id" } },
              "features": {
                "item.f64": { "type": "float64", "source": "items", "field": "f64" },
                "item.f32": { "type": "float32", "source": "items", "field": "f32", "default": 9.0 },
                "item.i32": { "type": "int32",   "source": "items", "field": "i32", "default": 0 },
                "item.i64": { "type": "int64",   "source": "items", "field": "i64", "default": 0 },
                "item.tag": { "type": "string",  "source": "items", "field": "tag", "default": "" },
                "item.unbound": { "type": "float64", "source": "nowhere", "field": "x", "default": 0.0 },
                "item.vec": { "type": "list<float32,2>", "source": "items", "field": "vec", "default": [0.0, 0.0] } } }
            """);
        Write(root, "bindings/local.jsonc", """
            { "environment": "local",
              "sources": { "items": { "connector": "memory@1", "data_file": "fixtures/items.json", "timeout_ms": 30000 } },
              "services": { "s": { "client": "memory_list@1", "data_file": "fixtures/ids.json" } } }
            """);
        var reads = output is null ? "\"f32\": \"col.item.f32\"" : $"\"out\": \"col.{output}\"";
        Write(root, "pipelines/p.jsonc", $$"""
            { "pipeline_id": "p", "entity_key_type": "int64",
              "request_schema": { "user": { "type": "string?" } },
              "columns": { {{columns}} },
              "param_schema": { "quotas": { "type": "map<string,int64>" }, "k": { "type": "int64" } },
              "params": { "quotas": { "s": 100 }, "k": 100 },
              "nodes": {
                "recall": { "order": 100, "op": "ServiceSource@1", "config": { "service": "s", "limit_param": "quotas.s" } },
                {{before}}
                "scale": { "order": 200, "op": "{{op}}", "on_failure": "{{onFailure}}", "config": {{config}} } },
              "output": { "limit_param": "k", "columns": { {{reads}} } } }
            """);
        Write(root, "fixtures/ids.json", "{ \"items\": [" + string.Join(", ", Items.Select(i => i.Id)) + "] }");
        Write(root, "fixtures/items.json", "{ " + string.Join(", ", Items.Select(i => FormattableString.Invariant(
            $"\"{i.Id}\": {{ \"f64\": {(i.F64 is { } d ? d.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : "null")}, \"f32\": {(i.F32 is { } f ? f.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : "null")}, \"i32\": {i.I32}, \"i64\": {i.I64}, \"tag\": \"t\", \"vec\": [1.0, 2.0] }}"))) + " }");

        var diagnostics = new DiagnosticBag();
        var workspace = ConfigWorkspace.Load(root, diagnostics);
        var request = workspace.CreateCompileRequest("p", "local", diagnostics);
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Items));
        return PlanCompiler.Compile(request!, new PlanEnvironment { BaseDirectory = root, Operators = OperatorRegistry.CreateDefault().Add(factory) });
    }

    private static void Write(string root, string path, string content)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private sealed class ScaleConfig
    {
        public required string In { get; init; }

        public required string Out { get; init; }

        /// <summary>Reads with flags, and leaves a row without a value missing.</summary>
        public bool Nullable { get; init; }

        /// <summary>Reads a nullable column without flags: a defective operator.</summary>
        public bool Unchecked { get; init; }

        /// <summary>Reads through a handle whose type the operator changed to non-nullable: a defective operator.</summary>
        public bool Forged { get; init; }

        public string? Declare { get; init; }

        public string? Hint { get; init; }

        /// <summary>Resolves the input whatever its type, and reads it as numbers all the same: a defective operator.</summary>
        public bool Any { get; init; }

        /// <summary>Reads with one flag for all the rows, a defect, and keeps what the refused read left in its values.</summary>
        public bool ShortMask { get; init; }

        /// <summary>The kinds it says it writes: "bool", "none" (a defective operator), or floats.</summary>
        public string? Writes { get; init; }
    }

    /// <summary><c>Scale@1</c> doubles a numeric column into a float column.</summary>
    private sealed class ScaleFactory : IOperatorFactory
    {
        public double[] Read = [];

        public bool[] Present = [];

        public OperatorDescriptor Descriptor { get; } = new("Scale", 1, Effects.ColumnWriter, typeof(ScaleConfig), "Doubles a numeric column.");

        public Operator? Compile(OperatorCompileContext context)
        {
            if (context.BindConfig<ScaleConfig>() is not { } config)
            {
                return null;
            }

            var ok = config.Any
                ? context.TryReadColumn(config.In, "/in", out var input)
                : context.TryReadColumn(config.In, "/in", StorageKinds.Number, out input, requireNonNullable: !config.Nullable, hint: config.Hint);
            var writes = config.Writes switch { "bool" => StorageKinds.Bool, "none" => StorageKinds.None, "a bit that is no kind" => (StorageKinds)64, _ => StorageKinds.Float };
            ok &= context.TryWriteColumn(config.Out, "/out", writes, out var output, config.Declare is { } type ? ColumnType.Parse(type) : null, config.Hint);
            return ok ? new Scale(this, config, input, output) : null;
        }

        private sealed class Scale(ScaleFactory owner, ScaleConfig config, ColumnRef input, OutputColumn output) : Operator
        {
            public override ValueTask ExecuteAsync(OperatorContext context)
            {
                var rows = context.LiveRows;
                var values = new double[rows.Length];
                var present = config.Nullable && !config.Unchecked && !config.Forged ? new bool[rows.Length] : [];
                context.WriteFloats(output, rows, values); // zeros: what a failed read must leave no trace of, and the write below replaces
                if (config.ShortMask)
                {
                    values.AsSpan().Fill(-1);
                    Assert.Throws<ArgumentOutOfRangeException>(() => context.ReadFloats(input, context.LiveRows, values, new bool[1]));
                    owner.Read = [.. values];
                    return ValueTask.CompletedTask;
                }

                context.ReadFloats(config.Forged ? input with { Type = input.Type.AsNonNullable() } : input, rows, values, present);
                owner.Read = [.. values];
                owner.Present = present;
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] *= 2;
                }

                context.WriteFloats(output, rows, values, present);
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class NoConfig;

    /// <summary><c>FlagFilter@1</c> keeps the rows a service flags, asking it about the live rows.</summary>
    private sealed class FlagFilterFactory(FlagClient client, string[] outputs) : IOperatorFactory
    {
        public long Seed;

        /// <summary>Asks about this row, which the table does not have: a defective operator.</summary>
        public int? BadRow;

        public bool ThrewBeforeTheTask;

        /// <summary>Set while the operator starts its call.</summary>
        public bool Calling;

        public OperatorDescriptor Descriptor { get; } = new("FlagFilter", 1, Effects.RowFilter, typeof(NoConfig), "Keeps the rows a service flags.");

        public Operator? Compile(OperatorCompileContext context) => new FlagFilter(this, new BoundService("flags", client, IoRoles.Model, null), outputs);

        private sealed class FlagFilter(FlagFilterFactory owner, BoundService service, string[] outputs) : Operator
        {
            public override async ValueTask ExecuteAsync(OperatorContext context)
            {
                var rows = context.LiveRows;
                var count = rows.Length;
                owner.Seed = context.Seed;
                var response = new ServiceResponse(context.Memory);
                NamedInput[] inputs = [NamedInput.FromFloat32("weights", [1, 2], new float[] { 1, 2 })];
                Task<ServiceStatus> call;
                owner.Calling = true;
                try
                {
                    call = context.CallAsync(service, owner.BadRow is { } bad ? [bad] : rows, outputs, response, inputs);
                }
                catch (Exception)
                {
                    owner.ThrewBeforeTheTask = true;
                    throw;
                }
                finally
                {
                    owner.Calling = false;
                }

                var status = await call;
                if (!status.Succeeded)
                {
                    context.Fail(status.Error ?? "failed");
                }
                else if (!response.TryGetValues<bool>(outputs[0], count, out var keep, out var problem))
                {
                    context.Fail($"service '{service.Name}' answered {problem}");
                }
                else
                {
                    context.Retain(keep.Span);
                }
            }
        }
    }

    private sealed class FlagClient : IServiceClient
    {
        /// <summary>Each call with its items, copied: the call's own are the request's buffers.</summary>
        public List<(ServiceCall Call, long[] Items)> Calls { get; } = [];

        public ValueTask<ServiceStatus> CallAsync(ServiceCall call, IServiceResponse response, CancellationToken cancellationToken)
        {
            Calls.Add((call, call.Items.ToArray().Select(key => key.Int64Value).ToArray()));
            var keep = response.GetValues<bool>("keep", call.BatchSize).Span;
            for (var i = 0; i < keep.Length; i++)
            {
                keep[i] = call.Items.Span[i].Int64Value % 2 == 1;
            }

            response.GetValues<float>("score", call.BatchSize).Span.Fill(1f);
            response.GetValues<bool>("short", call.BatchSize - 1).Span.Fill(true);
            response.SetText("note", "yes");
            return ValueTask.FromResult(ServiceStatus.Ok);
        }
    }
}
