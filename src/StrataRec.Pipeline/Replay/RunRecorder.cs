using System.Buffers;
using System.Collections.Immutable;
using System.Text.Json;
using StrataRec.Artifacts.Model;
using StrataRec.Core.Diagnostics;
using StrataRec.Core.Keys;
using StrataRec.Core.Values;
using StrataRec.Features.Connectors;
using StrataRec.Features.Runtime;
using StrataRec.Pipeline.Execution;
using StrataRec.Pipeline.Operators;
using StrataRec.Pipeline.Planning;
using StrataRec.Core.Services;

namespace StrataRec.Pipeline.Replay;

/// <remarks>
/// <para>Calls finish on connector threads, so call records are added under a lock and ordered by their start sequence
/// when the run is built; node records come from the request's thread.</para>
/// <para>Values are copied out of pooled buffers when a call begins or finishes, while the call still holds the request
/// memory.</para>
/// </remarks>
internal sealed class RunRecorder : IFeatureCallHook
{
    private readonly object _gate = new();
    private readonly List<ReplayServiceCall> _services = new();
    private readonly List<ReplayFeatureCall> _features = new();
    private readonly List<ReplayPipelineCall> _pipelines = new();

    private readonly Dictionary<int, ReplayServiceCall> _pendingServices = new();
    private readonly Dictionary<string, int> _servicesByNode = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ReplayFeatureCall> _pendingFeatures = new();

    private readonly List<ReplayNodeRecord> _nodes = new();
    private List<ReplayAttemptRecord>? _attempts;
    private double? _remainingMs;
    private bool?[]? _sampled;
    private CompiledTap?[]? _taps;
    private int _sequence;
    private bool _built;

    public bool Replays => false;

    public int Begin(FetchGroup group, in EntityKeyBatch batch, ImmutableArray<CompiledFieldBinding> fields)
    {
        var sequence = NextSequence();
        var requested = new List<ReplayField>(fields.Length);
        foreach (var field in fields)
        {
            requested.Add(new ReplayField { Name = field.Field, Type = field.Type.ToString() });
        }

        Pending(_pendingFeatures, sequence, new ReplayFeatureCall
        {
            Seq = sequence,
            Source = group.SourceName,
            Entity = group.Entity.Name,
            Keys = ReplayJson.Keys(batch),
            Status = ReplayJson.Outstanding,
            Error = ReplayJson.OutstandingError,
            Fields = requested,
        });
        return sequence;
    }

    public void Record(in FeatureCallInfo call, IStagedFeatureValues? values)
    {
        if (Begun(_pendingFeatures, call.Sequence) is not { } begun)
        {
            return;
        }

        Dictionary<string, JsonElement>? recorded = null;
        if (values is not null)
        {
            recorded = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var row = new ScalarValue[call.Batch.Count];
            for (var f = 0; f < call.Fields.Length; f++)
            {
                for (var k = 0; k < row.Length; k++)
                {
                    row[k] = values.Get(f, k);
                }

                recorded[call.Fields[f].Field] = ReplayJson.Values(row);
            }
        }

        Finish(_pendingFeatures, _features, call.Sequence, new ReplayFeatureCall
        {
            Seq = begun.Seq,
            Source = begun.Source,
            Entity = begun.Entity,
            Keys = begun.Keys,
            Sent = call.Sent,
            Status = IoCall.OutcomeName(call.Outcome),
            Error = call.Status.Error,
            FailedKeys = call.Status.FailedKeys,
            DurationMs = call.Duration.TotalMilliseconds,
            Fields = begun.Fields,
            Values = recorded,
        });
    }

    public FetchStatus Replay(FetchGroup group, in EntityKeyBatch batch, ImmutableArray<CompiledFieldBinding> fields, IFeatureBatchWriter writer) =>
        throw new InvalidOperationException("A recorder does not replay calls.");

    /// <summary>
    /// Registers a service call about to be sent, with its input digests (taken now, before the client sees the
    /// inputs).
    /// </summary>
    public int BeginCall(in ServiceCaller caller, IoTarget target, ServiceCall call)
    {
        var sequence = NextSequence();
        var order = ServiceInputDigest.NameOrder(call);
        var items = call.Items.Span;
        var digests = new List<string>(Math.Max(1, items.Length));
        if (!items.IsEmpty)
        {
            var rows = ArrayPool<ulong>.Shared.Rent(items.Length);
            try
            {
                ServiceInputDigest.Rows(call, order, rows.AsSpan(0, items.Length));
                for (var r = 0; r < items.Length; r++)
                {
                    digests.Add(ReplayJson.Hex(rows[r]));
                }
            }
            finally
            {
                ArrayPool<ulong>.Shared.Return(rows);
            }
        }
        else
        {
            digests.Add(ReplayJson.Hex(ServiceInputDigest.Call(call, order)));
        }

        var begun = new ReplayServiceCall
        {
            Seq = sequence,
            Node = caller.Node,
            Source = caller.Source,
            Entity = caller.Entity,
            Service = target.Name,
            Role = target.Role,
            Version = call.Version,
            BatchSize = call.BatchSize,
            Limit = call.Limit,
            Status = ReplayJson.Outstanding,
            Error = ReplayJson.OutstandingError,
            Keys = items.IsEmpty ? null : ReplayJson.Keys(items),
            InputDigests = digests,
            Requested = [.. call.Outputs.Span],
        };
        lock (_gate)
        {
            if (!_built)
            {
                _pendingServices[sequence] = begun;
            }

            if (caller.Source is null && caller.Node is { } node)
            {
                _servicesByNode[node] = _servicesByNode.GetValueOrDefault(node) + 1;
            }
        }

        return sequence;
    }

    /// <summary>How many service calls the node has begun in this run, over all its attempts.</summary>
    public int ServiceCallsOf(string node)
    {
        lock (_gate)
        {
            return _servicesByNode.GetValueOrDefault(node);
        }
    }

    /// <param name="cutOff">The node's budget or the caller cut the call off: the operator was thrown cancellation, which a replay throws too.</param>
    /// <param name="response">Closed, and read only when the call answered: an abandoned client may still be writing it.</param>
    public void EndCall(
        int sequence, IoOutcome outcome, string? error, bool cutOff, TimeSpan duration, ServiceResponse response, in ServiceStatus status, string? degraded = null)
    {
        ReplayServiceCall? begun;
        lock (_gate)
        {
            begun = !_built && _pendingServices.TryGetValue(sequence, out var call) ? call : null;
        }

        if (begun is null)
        {
            return;
        }

        var answered = outcome == IoOutcome.Ok;
        var requested = begun.Requested;
        var tensors = new Dictionary<string, ReplayOutput>(StringComparer.Ordinal);
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        var scores = new List<double>(answered ? response.Count : 0);
        if (answered)
        {
            foreach (var (name, values) in response.Tensors)
            {
                if (Reads(requested, name))
                {
                    tensors[name] = ReplayJson.Tensor(values);
                }
            }

            foreach (var (name, text) in response.Texts)
            {
                if (Reads(requested, name))
                {
                    texts[name] = text;
                }
            }

            foreach (var score in response.Scores)
            {
                scores.Add(score);
            }
        }

        var record = new ReplayServiceCall
        {
            Seq = begun.Seq,
            Node = begun.Node,
            Source = begun.Source,
            Entity = begun.Entity,
            Service = begun.Service,
            Role = begun.Role,
            Version = begun.Version,
            BatchSize = begun.BatchSize,
            Limit = begun.Limit,
            Status = IoCall.OutcomeName(outcome),
            Error = error,
            Threw = cutOff,
            DurationMs = duration.TotalMilliseconds,
            Keys = begun.Keys,
            InputDigests = begun.InputDigests,
            Requested = begun.Requested,
            Outputs = tensors,
            Texts = texts,
            Ids = answered && begun.Limit > 0 ? ReplayJson.Keys(response.Keys) : null,
            Scores = scores,
            OutputTokens = status.OutputTokens,
            Truncated = status.Truncated ? true : null,
            Degraded = degraded,
            Dropped = answered && response.Dropped > 0 ? response.Dropped : null,
        };
        lock (_gate)
        {
            if (!_built && _pendingServices.Remove(sequence))
            {
                _services.Add(record);
            }
        }

        static bool Reads(List<string> requested, string name) => requested.Contains(name);
    }

    /// <summary>The time left when the current position passed its <c>when</c>.</summary>
    public void Remaining(double milliseconds) => _remainingMs = double.IsFinite(milliseconds) ? Math.Round(milliseconds, 3) : null;

    /// <param name="into">The attempts of a branch, which is recorded whole once its parent's attempt is settled
    /// (<see cref="Branch"/>); null for an attempt of the position the run is at.</param>
    public void Attempt(List<ReplayAttemptRecord>? into, string node, string timing, double budgetMs, int pipelineCalls = 0, int serviceCalls = 0) =>
        (into ?? (_attempts ??= new List<ReplayAttemptRecord>())).Add(new ReplayAttemptRecord
        {
            Node = node,
            Timing = timing,
            BudgetMs = Math.Round(budgetMs, 3),
            PipelineCalls = pipelineCalls,
            ServiceCalls = serviceCalls,
        });

    public void Position(in NodeOutcome outcome, string category)
    {
        _nodes.Add(Node(outcome, category, _remainingMs, _attempts));
        _attempts = null;
        _remainingMs = null;
    }

    /// <summary>A branch's record, while the position of its parent is still open: that one's time and attempts stay as they are.</summary>
    public void Branch(in NodeOutcome outcome, string category, double? remainingMs, List<ReplayAttemptRecord>? attempts) =>
        _nodes.Add(Node(outcome, category, remainingMs is { } ms && double.IsFinite(ms) ? Math.Round(ms, 3) : null, attempts));

    private static ReplayNodeRecord Node(in NodeOutcome outcome, string category, double? remainingMs, List<ReplayAttemptRecord>? attempts) => new()
    {
        Node = outcome.NodeId,
        Outcome = category,
        Detail = outcome.Detail,
        ProducedBy = outcome.ProducedBy,
        DurationMs = outcome.DurationMs,
        RowsIn = outcome.RowsIn,
        RowsOut = outcome.RowsOut,
        RemainingMs = remainingMs,
        Attempts = attempts ?? new List<ReplayAttemptRecord>(),
    };

    public void Sampling(bool?[] sampled, CompiledTap?[] taps)
    {
        _sampled = sampled;
        _taps = taps;
    }

    /// <summary>
    /// Call it once, while the request still holds its memory.
    /// </summary>
    public ReplayRunRecord Build(
        ExecutionPlan plan, PipelineRequest request, ScalarValue[]? parameters, PipelineResult result, string logs, bool logsConsumed, bool aborted = false)
    {
        var parameterValues = new Dictionary<string, ReplayTypedValue>(StringComparer.Ordinal);
        if (parameters is not null)
        {
            foreach (var leaf in plan.Schema.Params)
            {
                parameterValues[leaf.Name] = ReplayJson.Typed(leaf.Type, parameters[leaf.Id]);
            }
        }

        List<ReplayServiceCall> services;
        List<ReplayFeatureCall> features;
        List<ReplayPipelineCall> pipelines;
        lock (_gate)
        {
            _built = true;
            pipelines = new List<ReplayPipelineCall>(_pipelines);
            services = new List<ReplayServiceCall>(_services);
            services.AddRange(_pendingServices.Values);
            features = new List<ReplayFeatureCall>(_features);
            features.AddRange(_pendingFeatures.Values);
        }

        services.Sort(static (a, b) => a.Seq.CompareTo(b.Seq));
        features.Sort(static (a, b) => a.Seq.CompareTo(b.Seq));
        pipelines.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node) is not 0 and var byNode ? byNode : a.Seq.CompareTo(b.Seq));
        return new ReplayRunRecord
        {
            PipelineId = plan.PipelineId,
            ManifestId = plan.ManifestId,
            Role = "primary",
            Arms = new List<string>(result.AssignedArms),
            Params = parameterValues,
            Nodes = new List<ReplayNodeRecord>(_nodes),
            ServiceCalls = services,
            FeatureCalls = features,
            PipelineCalls = pipelines,
            Sampling = BuildSampling(plan, request.Arms, logs, logsConsumed),
            Result = Result(plan, result, null, aborted),
        };
    }

    /// <param name="aborted">The run or request was aborted: <paramref name="result"/> is the failure it was logged with.</param>
    public static ReplayResultRecord Result(ExecutionPlan plan, PipelineResult result, string? servedBy, bool aborted = false)
    {
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, expression) in plan.Output.Columns)
        {
            types[name] = plan.Schema.DeclaredType(expression).ToString();
        }

        var items = new List<ReplayItem>(result.Items.Count);
        foreach (var item in result.Items)
        {
            var columns = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
            foreach (var (name, value) in item.Columns)
            {
                columns[name] = value.IsMissing ? null : ReplayJson.Value(value);
            }

            items.Add(new ReplayItem { Id = ReplayJson.Key(item.Id), Rank = item.Rank, Columns = columns });
        }

        var valueTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, expression) in plan.Output.Values)
        {
            valueTypes[name] = plan.Schema.DeclaredType(expression).ToString();
        }

        var values = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
        foreach (var value in result.Values.All)
        {
            values[value.Name] = value.Value.IsMissing ? null : ReplayJson.Value(value.Value);
        }

        return new ReplayResultRecord
        {
            ServedBy = servedBy,
            Succeeded = result.Succeeded,
            Aborted = aborted,
            Error = result.Error,
            Degraded = result.Degraded,
            ElapsedMs = result.ElapsedMs,
            ColumnTypes = types,
            Items = items,
            ValueTypes = valueTypes,
            Values = values,
            TriggeredExperiments = new List<string>(result.TriggeredExperiments),
            ColumnProducers = new Dictionary<string, string>(result.ColumnProducers, StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// Records a call of another pipeline with what it returned
    /// (<see cref="Operators.OperatorContext.CallPipelineAsync"/>). A call still running when the run is built is not
    /// in the record.
    /// </summary>
    /// <param name="passed">The inputs the operator passed, taken when the call was made (<see cref="ReplayJson.Inputs"/>).</param>
    public void PipelineCall(
        string node, int sequence, string pipelineId, Dictionary<string, ReplayTypedValue> passed, Operators.PipelineCallResult result, double durationMs)
    {
        var record = new ReplayPipelineCall
        {
            Node = node,
            Seq = sequence,
            Pipeline = pipelineId,
            CalledBy = result.CalledBy,
            Inputs = passed,
            Succeeded = result.Succeeded,
            Error = result.Error,
            DurationMs = Math.Round(durationMs, 3),
            Ids = result.Succeeded ? ReplayJson.Keys(result.Columns.Ids) : null,
            Columns = ReplayJson.Columns(result.Columns),
            Values = ReplayJson.Columns(result.Values),
            Degraded = result.Degraded,
            CachedFrom = result.Cached is { } from
                ? new ReplayCachedFrom { RequestId = from.RequestId, TimeMs = from.TimeMs, CalledBy = from.CalledBy, Stale = from.Stale ? true : null }
                : null,
        };
        lock (_gate)
        {
            if (!_built)
            {
                _pipelines.Add(record);
            }
        }
    }

    private int NextSequence() => Interlocked.Increment(ref _sequence) - 1;

    private void Pending<T>(Dictionary<int, T> pending, int sequence, T begun)
    {
        lock (_gate)
        {
            if (!_built)
            {
                pending[sequence] = begun;
            }
        }
    }

    private T? Begun<T>(Dictionary<int, T> pending, int sequence)
        where T : class
    {
        lock (_gate)
        {
            return !_built && pending.TryGetValue(sequence, out var begun) ? begun : null;
        }
    }

    private void Finish<T>(Dictionary<int, T> pending, List<T> finished, int sequence, T record)
    {
        lock (_gate)
        {
            if (!_built && pending.Remove(sequence))
            {
                finished.Add(record);
            }
        }
    }

    private ReplaySamplingRecord BuildSampling(ExecutionPlan plan, in RequestArms arms, string logs, bool logsConsumed)
    {
        var log = plan.Log;
        var groups = new List<ReplayGroupSampling>(log.Groups.Length);
        foreach (var group in log.Groups)
        {
            var rate = Math.Clamp(group.Rate, 0.0, 1.0);
            groups.Add(new ReplayGroupSampling
            {
                Group = group.Name,
                Rate = group.Rate,
                EffectiveRate = logsConsumed ? rate : 0.0,
                Sampled = _sampled is { } sampled ? sampled[group.Index] : null,
            });
        }

        var taps = new List<ReplayTapSampling>(log.Taps.Length);
        for (var i = 0; i < log.Taps.Length; i++)
        {
            if (log.Taps[i].Select(arms) is not { } tap)
            {
                continue;
            }

            taps.Add(new ReplayTapSampling
            {
                Tap = tap.TapId,
                Group = log.Groups[tap.Group].Name,
                RowRate = tap.Rate,
                MaxRows = tap.MaxRows,
                Active = _taps is { } active && active[i] is not null,
            });
        }

        return new ReplaySamplingRecord { Logs = logs, Groups = groups, Taps = taps };
    }
}
