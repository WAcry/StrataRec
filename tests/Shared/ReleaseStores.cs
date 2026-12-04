using StrataRec.Hosting.Manifests;

namespace StrataRec.Testing;

internal static class ReleaseStores
{
    /// <summary>Points the pipeline in the environment at <paramref name="manifestId"/> whatever the pointer names now, as a fixture sets a store up.</summary>
    public static async Task PointAsync(this IReleaseStore store, string pipelineId, string environment, string manifestId, CancellationToken cancellationToken = default)
    {
        var now = await store.ReadPointerAsync(pipelineId, environment, cancellationToken);
        if (!await store.TryWritePointerAsync(pipelineId, environment, manifestId, now, cancellationToken))
        {
            throw new InvalidOperationException($"The pointer of {pipelineId} in {environment} changed while a fixture set it.");
        }
    }
}
