using StrataRec.Artifacts.Storage;

namespace StrataRec.Hosting.Manifests;

/// <summary>
/// Where releases are kept: the blobs of manifests and artifacts by content id, and per pipeline and environment a
/// pointer naming the manifest nodes serve, laid out as <see cref="ReleaseStoreLayout"/> says. <c>stratarec build</c>,
/// <c>publish</c>, <c>revoke</c> and <c>status</c> work on the one their <c>--store</c> names
/// (<see cref="ReleaseStoreRegistry"/>); a node reads one as its <see cref="IArtifactStore"/> and
/// <see cref="IManifestSource"/>.
/// </summary>
/// <remarks>
/// <para>Implementations must be safe for concurrent use. A storage failure is an <see cref="IOException"/> (a root that
/// does not exist a <see cref="DirectoryNotFoundException"/>) or an <see cref="UnauthorizedAccessException"/>, whose
/// message names the location; a pointer whose content is not a pointer is an <see cref="InvalidDataException"/>
/// (<see cref="ReleaseStoreLayout.ReadPointer"/>).</para>
/// </remarks>
public interface IReleaseStore : IArtifactStore, IManifestSource
{
    /// <summary>The root as messages and commands name it: a directory, or a URI such as <c>s3://bucket/prefix</c>.</summary>
    string Location { get; }

    /// <summary>Where the pointer of a pipeline in an environment is, whether or not it exists.</summary>
    /// <exception cref="ArgumentException">A name cannot name a pointer (<see cref="ReleaseStoreLayout.PointerKey"/>).</exception>
    string PointerLocation(string pipelineId, string environment);

    /// <summary>The pointer as it is now: the manifest it names (null when there is no pointer) and its version.</summary>
    /// <exception cref="ArgumentException">A name cannot name a pointer.</exception>
    ValueTask<PointerState> ReadPointerAsync(string pipelineId, string environment, CancellationToken cancellationToken);

    /// <summary>
    /// Points the pipeline in the environment at <paramref name="manifestId"/> if the pointer is still as
    /// <paramref name="expected"/> was read, replacing it whole; returns false and changes nothing when it has changed
    /// since, or another writer is changing it. A store whose write is refused may read the pointer back and return true
    /// when it names <paramref name="manifestId"/> already: an earlier attempt of the same write, whose answer was lost,
    /// got there. Checks nothing about the manifest: <c>stratarec publish</c> does, before it calls this.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="manifestId"/> is not a content id, or a name cannot name a pointer.</exception>
    ValueTask<bool> TryWritePointerAsync(string pipelineId, string environment, string manifestId, PointerState expected, CancellationToken cancellationToken);

    /// <summary>
    /// The pointers in the store, of <paramref name="environment"/> or of every environment, sorted by environment, then
    /// pipeline (ordinal); <see cref="ReleaseStoreLayout.ListedPointer"/> says which entries are pointers. Whether one's
    /// content is a valid pointer is <see cref="ReadPointerAsync"/>'s to say. What cannot be listed is listed with its
    /// <see cref="PointerFile.Error"/>, so one bad entry does not hide the others.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="environment"/> cannot name a pointer.</exception>
    ValueTask<IReadOnlyList<PointerFile>> ListPointersAsync(string? environment, CancellationToken cancellationToken);
}

/// <summary>
/// A pointer as <see cref="IReleaseStore.ReadPointerAsync"/> read it: the manifest it names, null when there is no pointer,
/// and the version <see cref="IReleaseStore.TryWritePointerAsync"/> compares with, which only the store that read it
/// understands.
/// </summary>
public readonly record struct PointerState(string? ManifestId, string? Version);

/// <summary>
/// A pointer <see cref="IReleaseStore.ListPointersAsync"/> found: its pipeline and environment, and where it is.
/// <see cref="Error"/> says why it cannot be read as a pointer of that pipeline: its environment could not be listed (the
/// pipeline is then empty, and the location the environment's), or its name is not one a pointer can have; null
/// otherwise.
/// </summary>
public readonly record struct PointerFile(string PipelineId, string Environment, string Location, string? Error);
