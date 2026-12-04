using StrataRec.Artifacts.Model;
using StrataRec.Artifacts.Storage;
using StrataRec.Hosting.Manifests;

namespace StrataRec.CommandLine.Commands;

internal static class PublishedRelease
{
    /// <summary>
    /// The pointer of the pipeline in the environment, as read, and the manifest it names with its id; none when nothing is
    /// published. Not read, after reporting, when the pointer or that manifest cannot be, or the manifest is another
    /// pipeline's or environment's: what the caller needs of it (<paramref name="unknown"/>, as "the next sequence") is then
    /// unknown. The names are ones a pointer can have (the caller checked <see cref="IReleaseStore.PointerLocation"/>).
    /// </summary>
    internal static async Task<(bool Read, PointerState Pointer, (string Id, ReleaseManifest Manifest)? Published)> ReadAsync(
        IReleaseStore store, string pipelineId, string environment, string unknown, string? otherwise, DiagnosticBag diagnostics,
        CancellationToken cancellationToken)
    {
        var orElse = otherwise is null ? string.Empty : ", " + otherwise;
        var path = store.PointerLocation(pipelineId, environment);
        PointerState pointer;
        try
        {
            pointer = await store.ReadPointerAsync(pipelineId, environment, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            diagnostics.Error("POINTER_UNREADABLE", path, string.Empty, $"The pointer could not be read, so {unknown} is unknown: {ex.Message}",
                "fix the pointer ('stratarec publish' writes it)" + orElse);
            return (false, default, null);
        }

        if (pointer.ManifestId is not { } current)
        {
            return (true, pointer, null);
        }

        var read = new DiagnosticBag();
        if (await ManifestBuilder.ReadAsync(store, current, read, cancellationToken).ConfigureAwait(false) is not { } published)
        {
            diagnostics.AddRange(read.Items);
            diagnostics.Error("POINTER_MANIFEST_UNREADABLE", path, string.Empty,
                $"The pointer names manifest '{current}', which the store cannot read, so {unknown} is unknown.",
                "restore that manifest to the store" + orElse);
            return (false, pointer, null);
        }

        if (!ManifestBuilder.CheckIdentity(published, current, pipelineId, environment, diagnostics))
        {
            diagnostics.Error("POINTER_MANIFEST_FOREIGN", path, string.Empty,
                $"The pointer names manifest '{current}' of another pipeline or environment, so {unknown} is unknown.",
                "fix the pointer" + orElse);
            return (false, pointer, null);
        }

        return (true, pointer, (current, published));
    }

    /// <summary>Reports that the pointer at <paramref name="path"/> changed while a command that read it ran.</summary>
    internal static void Conflict(string path, string artifact, string command, DiagnosticBag diagnostics) =>
        diagnostics.Error("POINTER_CONFLICT", artifact, string.Empty,
            $"The pointer {path} changed while this {command} ran, or another publish or revoke is changing it: nothing was published.",
            $"run the {command} again: it compares with what is published then");

    internal static long? NextSeq(string id, ReleaseManifest published, DiagnosticBag diagnostics)
    {
        if (published.Seq < BuildCommand.MaxSeq)
        {
            return published.Seq + 1;
        }

        diagnostics.Error("SEQ_EXHAUSTED", "manifest:" + id, "/seq",
            $"The published manifest has sequence {published.Seq}: the next is beyond {BuildCommand.MaxSeq} (2^53 - 1), the largest safe integer, up to which a " +
            "manifest's JSON writes every integer exactly.",
            "sequence numbers end there: a controller that numbers releases by time uses milliseconds or seconds, not finer units");
        return null;
    }
}
