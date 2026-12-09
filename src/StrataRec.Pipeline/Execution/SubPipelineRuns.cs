using StrataRec.Pipeline.Planning;

namespace StrataRec.Pipeline.Execution;

/// <summary>
/// The runs of a pipeline's sub-pipelines (<see cref="ExecutionPlan.SubPipelines"/>) under one run of it, directly or
/// through one another: they run in its arms, and the experiments they trigger and their log batches are the run's,
/// published with its own. Runs end on any thread; what one gives after the run closed this is dropped, as a call's
/// late result is.
/// </summary>
internal sealed class SubPipelineRuns(ExecutionPlan plan, RequestArms arms, bool[] triggered)
{
    private readonly Lock _gate = new();
    private List<Logging.LogBatch>? _batches;
    private bool _closed;

    /// <summary>The pipeline's plan, whose <see cref="ExecutionPlan.SubPipelines"/> the calls run.</summary>
    public ExecutionPlan Plan => plan;

    public RequestArms Arms => arms;

    /// <param name="ranTriggered">The experiments the sub-pipeline's run triggered, by the index they have in both plans.</param>
    public void Add(bool[] ranTriggered, List<Logging.LogBatch>? batches)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            for (var i = 0; i < ranTriggered.Length; i++)
            {
                if (ranTriggered[i])
                {
                    triggered[i] = true; // only set: the pipeline's run sets bits of the same array without the lock
                }
            }

            if (batches is not null)
            {
                (_batches ??= new List<Logging.LogBatch>()).AddRange(batches);
            }
        }
    }

    /// <summary>The batches given before the first call; nothing is taken from then on.</summary>
    public List<Logging.LogBatch>? Close()
    {
        lock (_gate)
        {
            _closed = true;
            return _batches;
        }
    }
}
