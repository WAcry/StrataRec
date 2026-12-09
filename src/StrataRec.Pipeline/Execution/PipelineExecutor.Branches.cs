using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using StrataRec.Artifacts.Model;
using StrataRec.Core.Diagnostics;
using StrataRec.Core.Tables;
using StrataRec.Features.Runtime;
using StrataRec.Pipeline.Operators;
using StrataRec.Pipeline.Planning;
using StrataRec.Pipeline.Replay;

namespace StrataRec.Pipeline.Execution;

internal sealed partial class PipelineExecutor
{
    /// <summary>
    /// Runs the branches the node has in this request at the same time, each on a view of its own, and returns them in
    /// their order once all ended, with the failure that fails the node. Triggers, conditions, fills, the replay's
    /// decisions and every fallback stay on the caller's flow: only it touches the request's table.
    /// </summary>
    /// <param name="keptMs">The time the node keeps for its own fallback: no branch counts on it.</param>
    private static async ValueTask<(List<BranchResult> Runs, string? Failure)> RunBranchesAsync(
        RequestState state, CompiledNode parent, int keptMs, CancellationToken cancellationToken)
    {
        var plan = state.Plan;
        var runs = new List<BranchResult>();
        foreach (var position in plan.BranchPositionsOf(parent.NodeId))
        {
            var slot = plan.Timeline[position];
            if (slot.Order != parent.Order)
            {
                continue;
            }

            // Reached, whichever arm the request has: one whose arm has no branch here is exposed to the arm that has.
            await RecordSiteTriggersAsync(state, slot, fallback: false, cancellationToken).ConfigureAwait(false);
            if (state.Variants[position] is { } node)
            {
                runs.Add(new BranchResult(node, position));
            }
        }

        runs.Sort(static (a, b) => CompiledNode.CompareTimeline(a.Node, b.Node));

        double reserve = 0;
        foreach (var run in runs)
        {
            var node = run.Node;
            run.Started = Stopwatch.GetTimestamp();
            run.RowsIn = run.RowsOut = (node.Effects & Effects.RowSource) != 0 ? 0 : state.Table.Rows.Count;
            if (!await EvaluateWhenAsync(state, run.Position, node, cancellationToken).ConfigureAwait(false))
            {
                run.End(NodeOutcomeKind.SkippedWhen, WhenIsFalse(state, run.Position));
                continue;
            }

            if (node.MinRemainingMs is not null || state.Recorder is not null)
            {
                var remainingMs = state.Replay?.RemainingMs(node.NodeId) ?? state.Remaining.TotalMilliseconds;
                run.RemainingMs = remainingMs;
                if (node.MinRemainingMs is { } minRemaining && remainingMs < minRemaining)
                {
                    run.End(NodeOutcomeKind.SkippedDeadline, $"less than {minRemaining} ms remaining");
                    continue;
                }
            }

            if (node.OnFailure == FailurePolicy.Fallback && plan.SelectFallback(node, state.Arms) is { } fallback)
            {
                reserve = Math.Max(reserve, node.FallbackReserveMs ?? fallback.TimeoutMs ?? 0);
            }

            var (unmet, fill, scope) = await DecideInputsAsync(state, node, null, cancellationToken).ConfigureAwait(false);
            run.Fill = fill;
            run.Scope = scope;
            if (unmet is { } ended)
            {
                run.Stop(ended);
            }
        }

        // The branches fill one after another; what their rows need is sent first, so the waits overlap.
        List<ScopedFill>? scoped = null;
        foreach (var run in runs)
        {
            if (!run.Ended && run.Scope is { Inside: > 0 } scope)
            {
                (scoped ??= []).Add(scope.FillOf(run.Node.FilledFeatures));
            }
        }

        if (scoped is not null)
        {
            state.Features.Prefetch(scoped, cancellationToken);
        }

        foreach (var run in runs)
        {
            if (run.Ended)
            {
                continue;
            }

            var (unmet, fill, _) = await FillInputsAsync(state, run.Node, run.Scope, cancellationToken).ConfigureAwait(false);
            run.Fill = fill;
            if (unmet is { } ended)
            {
                run.Stop(ended);
            }
        }

        // Every fill is in the table before the first view of it is made, and no branch starts before that: a fill
        // creates the feature's slot. The time kept for a fallback is kept by all of them: it runs after the last ended.
        Exception? aborted = null;
        try
        {
            foreach (var run in runs)
            {
                if (run.Ended || run.Attempt is not null)
                {
                    continue;
                }

                var node = run.Node;
                var admitted = Admit(state, node, state.Remaining.TotalMilliseconds - keptMs - reserve, Attempts(state, run));
                run.BudgetMs = admitted.BudgetMs;
                if (admitted.Ended is { } refused)
                {
                    run.Stop(refused);
                    continue;
                }

                // Started on this thread: each branch runs until its first await, then the next starts, so calls go out
                // at once and a request whose branches all complete synchronously completes synchronously.
                run.View = NewView(state, run, node);
                run.Running = RunBranchAsync(run, run.View, node, admitted.BudgetMs, Stopwatch.GetTimestamp(), cancellationToken);
            }
        }
        catch (Exception ex)
        {
            // A defect (a view that could not be made): thrown, as when the caller gives up, once every branch that
            // started has ended and what each did is recorded.
            aborted = ex;
        }

        foreach (var run in runs)
        {
            if (run.Running is not { } running)
            {
                continue;
            }

            try
            {
                var ran = await running.ConfigureAwait(false);
                run.Attempt = Take(state, run, run.Node, ran);
            }
            catch (Exception ex)
            {
                aborted ??= ex;
            }
        }

        string? failure = null;
        foreach (var run in runs)
        {
            if (run.Ended)
            {
                Unstarted(state, run, run.Node, skipped: true, run.Detail);
                continue;
            }

            if (run.Attempt is not { } attempt)
            {
                run.End(NodeOutcomeKind.Aborted, AbortReason(aborted!));
                continue;
            }

            var node = run.Node;
            if (run.Explainer is null)
            {
                Unstarted(state, run, node, attempt.Kind == AttemptKind.Skipped, attempt.Detail);
            }

            switch (attempt.Kind)
            {
                case AttemptKind.Succeeded:
                    run.End(NodeOutcomeKind.Succeeded, attempt.Detail, node);
                    break;
                case AttemptKind.Degraded:
                    run.End(NodeOutcomeKind.Degraded, attempt.Detail, node);
                    break;
                case AttemptKind.Skipped:
                    run.End(NodeOutcomeKind.SkippedInput, attempt.Detail);
                    break;
                case AttemptKind.Failed when node.OnFailure == FailurePolicy.Skip:
                    run.End(NodeOutcomeKind.Failed, attempt.Detail + " (skipped)");
                    break;
                case AttemptKind.Failed when aborted is null && node.OnFailure == FailurePolicy.Fallback && plan.SelectFallback(node, state.Arms) is { } fallback:
                    Attempt served;
                    try
                    {
                        served = await FallBackAsync(state, run, fallback, keptMs, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        aborted = ex;
                        run.End(NodeOutcomeKind.Aborted, AbortReason(ex));
                        break;
                    }

                    if (served.Kind is AttemptKind.Succeeded or AttemptKind.Degraded)
                    {
                        run.End(NodeOutcomeKind.Fallback, $"{attempt.Detail}; served by fallback '{fallback.NodeId}'", fallback);
                    }
                    else if (fallback.OnFailure == FailurePolicy.Skip || served.Kind == AttemptKind.Skipped)
                    {
                        run.End(NodeOutcomeKind.Failed, $"{attempt.Detail}; fallback '{fallback.NodeId}': {served.Detail} (skipped)");
                    }
                    else
                    {
                        run.End(NodeOutcomeKind.Failed, $"{attempt.Detail}; fallback '{fallback.NodeId}': {served.Detail}");
                        failure ??= $"branch '{node.NodeId}' failed ({attempt.Detail}) and its fallback '{fallback.NodeId}' failed ({served.Detail})";
                    }

                    break;
                default:
                    run.End(NodeOutcomeKind.Failed, attempt.Detail);
                    failure ??= $"branch '{node.NodeId}' failed: {attempt.Detail}";
                    break;
            }
        }

        if (aborted is not null)
        {
            EmitBranchOutcomes(state, parent, runs, published: false);
            ExceptionDispatchInfo.Throw(aborted);
        }

        if (state.Explainer is { } explainer)
        {
            foreach (var run in runs)
            {
                explainer.Take(run.Explainer!);
            }
        }

        return (runs, failure);
    }

    /// <summary>
    /// What a node's span says of its place (<see cref="Record"/>, <see cref="EndNodeSpan"/>), on the span of one attempt
    /// of a branch or of its fallback: how the attempt ended, before its parent took anything.
    /// </summary>
    private static void TagAttempt(Activity span, RequestState view, BranchResult run, CompiledNode node, NodeOutcomeKind outcome, string? detail)
    {
        span.SetTag(StrataRecTags.Outcome, NodeOutcomeNames.Name(outcome));
        span.SetTag(StrataRecTags.RowsIn, run.RowsIn);
        span.SetTag(StrataRecTags.RowsOut, view.Table.Rows.Count);
        if (detail is not null)
        {
            span.SetTag(StrataRecTags.OutcomeDetail, detail);
        }

        if (outcome is NodeOutcomeKind.Failed or NodeOutcomeKind.Aborted)
        {
            span.SetStatus(ActivityStatusCode.Error, detail);
        }

        TagExperiments(span, view, view.Plan.Timeline[run.Position], run.Node, node == run.Node ? null : node);
    }

    private static List<ReplayAttemptRecord>? Attempts(RequestState state, BranchResult run) =>
        state.Recorder is null ? null : run.Attempts ??= new List<ReplayAttemptRecord>();

    /// <summary>
    /// A branch that appends rows starts from none, in a table sized for what it may bring; any other reads the rows
    /// and columns the request has now, and changes a ranking and slots of its own (<see cref="CandidateTable.Fork"/>).
    /// </summary>
    private static RequestState NewView(RequestState state, BranchResult run, CompiledNode node)
    {
        var appends = (node.Effects & Effects.RowSource) != 0;
        var explainer = run.Explainer = state.Explainer?.ForBranch(run.Node.BranchOf!, appends, run.Explainer);
        if (!appends)
        {
            var view = state.View(state.Table.Fork(), new OutputBindings(state.Bindings, state.Memory), explainer);
            view.Scope = run.Scope;
            return view;
        }

        var rows = (int)Math.Min(RowLimit(node, state.Params), int.MaxValue);
        return state.View(
            new CandidateTable(state.Plan.TableSchema, rows, state.Memory), new OutputBindings(state.Plan.Schema.Columns.Count, state.Memory), explainer);
    }

    private static async Task<RanAttempt> RunBranchAsync(
        BranchResult run, RequestState view, CompiledNode node, double budgetMs, long started, CancellationToken cancellationToken)
    {
        using var span = view.TraceNodes ? StartNodeSpan(node) : null;
        RanAttempt ran;
        try
        {
            ran = await RunAttemptAsync(view, node, budgetMs, started, null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (span is { IsAllDataRequested: true })
            {
                TagAttempt(span, view, run, node, NodeOutcomeKind.Aborted, AbortReason(ex));
            }

            throw;
        }

        if (span is { IsAllDataRequested: true })
        {
            // As Take will judge it, the features the branch read included.
            var judged = Judge(ran, run.Fill);
            TagAttempt(span, view, run, node, judged.Kind switch
            {
                AttemptKind.Failed => NodeOutcomeKind.Failed,
                AttemptKind.Degraded => NodeOutcomeKind.Degraded,
                _ => NodeOutcomeKind.Succeeded,
            }, judged.Detail);
        }

        if (ran.Failure is null)
        {
            view.Explainer?.Ran(view, node);
        }
        else
        {
            view.Explainer?.RolledBack(node.NodeId, ran.Failure);
        }

        return ran;
    }

    /// <summary>What the run takes of an attempt that ended on a view: its record, and what the view counted for itself.</summary>
    private static Attempt Take(RequestState state, BranchResult run, CompiledNode node, in RanAttempt ran)
    {
        var view = run.View!;
        state.NonFinite += view.NonFinite;
        state.CallsUnanswered |= view.CallsUnanswered;
        run.EndedAt = ran.Ended;
        run.RowsOut = view.Table.Rows.Count;
        run.Context = ran.Context;
        return Settle(state, node, ran, run.BudgetMs, run.Fill, Attempts(state, run));
    }

    /// <summary>
    /// Runs the fallback of a branch that failed, on the caller's flow: no branch is running, so its features are
    /// filled in the request's table first, and its view is made after that.
    /// </summary>
    private static async ValueTask<Attempt> FallBackAsync(RequestState state, BranchResult run, CompiledNode fallback, int keptMs, CancellationToken cancellationToken)
    {
        if (state.Plan.Fallbacks.TryGetValue(fallback.NodeId, out var slot))
        {
            await RecordSiteTriggersAsync(state, slot, fallback: true, cancellationToken).ConfigureAwait(false);
        }

        var (unmet, fill, _) = await EnsureInputsAsync(state, fallback, run.Scope, cancellationToken).ConfigureAwait(false);
        if (unmet is { } ended)
        {
            Unstarted(state, run, fallback, ended.Kind == AttemptKind.Skipped, ended.Detail);
            return ended;
        }

        var admitted = Admit(state, fallback, state.Remaining.TotalMilliseconds - keptMs, Attempts(state, run));
        if (admitted.Ended is { } refused)
        {
            Unstarted(state, run, fallback, skipped: false, refused.Detail);
            return refused;
        }

        run.View?.Table.ReturnEarly(state.Table);
        run.View = NewView(state, run, fallback);
        run.Fill = fill;
        run.BudgetMs = admitted.BudgetMs;
        var ran = await RunBranchAsync(run, run.View, fallback, admitted.BudgetMs, Stopwatch.GetTimestamp(), cancellationToken).ConfigureAwait(false);
        return Take(state, run, fallback, ran);
    }

    /// <summary>The step of an attempt of the branch that ended before its operator started, after the steps of the attempts before it.</summary>
    private static void Unstarted(RequestState state, BranchResult run, CompiledNode node, bool skipped, string? detail)
    {
        if (state.Explainer is not { } explainer)
        {
            return;
        }

        // An attempt that ended without committing left the candidates as they were: the next one starts from there too.
        var steps = run.Explainer ??= explainer.ForBranch(run.Node.BranchOf!, (node.Effects & Effects.RowSource) != 0, null);
        if (skipped)
        {
            steps.Skipped(node.NodeId, detail);
        }
        else
        {
            steps.RolledBack(node.NodeId, detail);
        }
    }

    private static string WhenIsFalse(RequestState state, int position) => (state.WhenFills?[position] ?? default) switch
    {
        { State: FeatureState.Degraded } fill => "when is false, on degraded features: " + fill.Error,
        { State: FeatureState.Failed } fill => "when is false, on features that failed: " + fill.Error,
        _ => "when is false",
    };

    /// <summary>
    /// The first non-nullable column of a branch that appends rows without a value in a row the request has now: a
    /// row its parent took from another branch. Null when every one is covered. A branch that appends none was checked
    /// on its own view, whose rows the request's are among.
    /// </summary>
    private static string? UncoveredBranchColumn(RequestState state, ImmutableArray<BranchResult> branches)
    {
        var table = state.Table;
        foreach (var run in branches)
        {
            if ((run.Node.Effects & Effects.RowSource) == 0)
            {
                continue;
            }

            foreach (var output in run.Node.Outputs)
            {
                if (!output.Type.Nullable && table.CountMissingLiveRows(table.GetOrCreateSlot(state.OutputSlot(Effects.RowSource, output))) is > 0 and var missing)
                {
                    return $"branch '{run.Node.NodeId}' left non-nullable column '{output.Name}' without a value on {missing} of {table.Rows.Count} live rows";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// With nothing left to fail: the columns of the rows the parent took are bound, whichever branch brought any; the
    /// buffers of every other branch that succeeded become the request's, as the version of the node that wrote them
    /// (the branch, or the fallback that ran in its place); and the request values they staged are published.
    /// </summary>
    private static void PublishBranches(RequestState state, CompiledNode parent, ImmutableArray<BranchResult> branches)
    {
        var table = state.Table;
        foreach (var run in branches)
        {
            if ((run.Node.Effects & Effects.RowSource) != 0)
            {
                foreach (var output in run.Node.Outputs)
                {
                    if (state.OutputSlot(Effects.RowSource, output) == output.Slot)
                    {
                        state.Bindings.Commit(output.LogicalId, output.Slot, parent.Index);
                    }
                }
            }
            else if (run.Ran is { } wrote)
            {
                foreach (var output in wrote.Outputs)
                {
                    table.Adopt(output.Slot, run.View!.Table.TryGetSlot(output.Slot)!);
                    state.Bindings.Commit(output.LogicalId, output.Slot, wrote.Index);
                }
            }

            if (run.Ran is { } ran && run.Context is { } context)
            {
                for (var p = 0; p < ran.RequestOutputs.Length; p++)
                {
                    state.Context[ran.RequestOutputs[p].ContextId] = context.StagedRequestValue(p);
                }
            }
        }
    }

    /// <summary>
    /// The outcomes of a node's branches, in their order, once its attempt is settled and before its own: a branch
    /// produced something for the request only when the parent committed.
    /// </summary>
    private static void EmitBranchOutcomes(RequestState state, CompiledNode parent, List<BranchResult>? branches, bool published)
    {
        foreach (var run in branches ?? [])
        {
            var node = run.Node;
            var detail = run.Detail;
            if (!published && run.Ran is not null)
            {
                detail = (detail is null ? "" : detail + "; ") + $"not applied: '{parent.NodeId}' did not commit";
            }

            var elapsed = Stopwatch.GetElapsedTime(run.Started, run.EndedAt);
            var outcome = new NodeOutcome(node.NodeId, run.Outcome, detail, published ? run.Ran?.NodeId : null, elapsed.TotalMilliseconds, run.RowsIn, run.RowsOut);
            state.Outcomes.Add(outcome);
            state.Degraded |= run.Outcome is not (NodeOutcomeKind.Succeeded or NodeOutcomeKind.SkippedWhen);
            state.Recorder?.Branch(outcome, NodeOutcomeNames.Name(run.Outcome), run.RemainingMs, run.Attempts);
            Measure(state, node, outcome, elapsed);

            // The parent has taken what it needs. What the view holds of its own (a table sized for all a branch that
            // appends rows could bring; a ranking, and columns the request did not take) would otherwise stay rented
            // while the rest of the request runs.
            run.View?.Table.ReturnEarly(state.Table);
            run.Scope?.Return();
            run.Scope = null;
        }
    }

    /// <summary>Whether the parent of the branch at <paramref name="position"/> may still run it: false once its own condition is known to be false.</summary>
    private static async ValueTask<bool> ParentMayRunAsync(RequestState state, int position, CancellationToken cancellationToken)
    {
        var slot = state.Plan.Timeline[position];
        for (var i = position + 1; i < state.Variants.Length && state.Plan.Timeline[i].Order == slot.Order; i++)
        {
            if (state.Plan.Timeline[i].BranchOf is null && state.Plan.Timeline[i].NodeId == slot.BranchOf)
            {
                return state.Variants[i] is { } parent
                    && (parent.When is null || parent.WhenReadsRequest || await EvaluateWhenAsync(state, i, parent, cancellationToken).ConfigureAwait(false));
            }
        }

        return false;
    }
}
