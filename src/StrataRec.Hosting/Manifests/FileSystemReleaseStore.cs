using System.Text.Json.Nodes;
using StrataRec.Artifacts.Storage;

namespace StrataRec.Hosting.Manifests;

/// <summary>
/// A release store in a local directory (<see cref="ReleaseStoreLayout"/>): the blobs of a
/// <see cref="FileSystemArtifactStore"/> with the same root, and the pointers as files next to them.
/// </summary>
/// <remarks>
/// A pointer is replaced atomically (written aside, then renamed), so a reader sees the old pointer or the new one.
/// <see cref="TryWritePointerAsync"/> compares and replaces under a lock file next to the pointer, held open exclusively
/// (an advisory lock on Unix, which the system releases with the process): writers on machines that share the
/// directory over a network file system are not ordered.
/// </remarks>
public sealed class FileSystemReleaseStore : IReleaseStore
{
    private readonly FileSystemArtifactStore _blobs;

    /// <exception cref="ArgumentException"><paramref name="root"/> is empty or whitespace.</exception>
    public FileSystemReleaseStore(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
        _blobs = new FileSystemArtifactStore(Root);
    }

    /// <summary>The absolute root directory.</summary>
    public string Root { get; }

    public string Location => Root;

    /// <summary>The pointer file of a pipeline in an environment, whether or not it exists.</summary>
    /// <exception cref="ArgumentException">A name cannot name a pointer (<see cref="ReleaseStoreLayout.PointerKey"/>).</exception>
    public string PointerLocation(string pipelineId, string environment) =>
        Path.Combine(Root, ReleaseStoreLayout.PointerKey(pipelineId, environment).Replace('/', Path.DirectorySeparatorChar));

    public ValueTask<byte[]?> TryGetAsync(string contentId, CancellationToken cancellationToken = default) => _blobs.TryGetAsync(contentId, cancellationToken);

    public ValueTask<string> PutAsync(JsonNode artifact, CancellationToken cancellationToken = default) => _blobs.PutAsync(artifact, cancellationToken);

    /// <inheritdoc/>
    /// <exception cref="InvalidDataException">The pointer file is not a valid pointer; the message names the file.</exception>
    public async ValueTask<string?> GetManifestIdAsync(string pipelineId, string environment, CancellationToken cancellationToken) =>
        (await ReadPointerAsync(pipelineId, environment, cancellationToken).ConfigureAwait(false)).ManifestId;

    /// <inheritdoc/>
    /// <remarks>The version is the manifest id.</remarks>
    public async ValueTask<PointerState> ReadPointerAsync(string pipelineId, string environment, CancellationToken cancellationToken)
    {
        var path = PointerLocation(pipelineId, environment);
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return default;
        }

        var id = ReleaseStoreLayout.ReadPointer(bytes, path);
        return new PointerState(id, id);
    }

    public async ValueTask<bool> TryWritePointerAsync(
        string pipelineId, string environment, string manifestId, PointerState expected, CancellationToken cancellationToken)
    {
        var content = ReleaseStoreLayout.PointerContent(manifestId);
        var path = PointerLocation(pipelineId, environment);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        FileStream turn;
        try
        {
            turn = new FileStream(Path.Combine(directory, "." + Path.GetFileName(path) + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        using (turn)
        {
            if ((await ReadPointerAsync(pipelineId, environment, cancellationToken).ConfigureAwait(false)).ManifestId != expected.ManifestId)
            {
                return false;
            }

            await ReplaceAsync(path, content, cancellationToken).ConfigureAwait(false);
            return true;
        }
    }

    /// <summary>
    /// Points the pipeline in the environment at <paramref name="manifestId"/> whatever the pointer names now, replacing it
    /// atomically; for a host or a test that sets up a store. Checks nothing about the manifest.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="manifestId"/> is not a content id, or a name cannot name a pointer.</exception>
    public Task WritePointerAsync(string pipelineId, string environment, string manifestId, CancellationToken cancellationToken = default)
    {
        var content = ReleaseStoreLayout.PointerContent(manifestId);
        var path = PointerLocation(pipelineId, environment);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return ReplaceAsync(path, content, cancellationToken);
    }

    /// <inheritdoc/>
    /// <exception cref="DirectoryNotFoundException">The root directory does not exist.</exception>
    public ValueTask<IReadOnlyList<PointerFile>> ListPointersAsync(string? environment, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Root))
        {
            throw new DirectoryNotFoundException($"There is no directory '{Root}'.");
        }

        var pointers = new List<PointerFile>();
        var directory = Path.Combine(Root, "pointers");
        var environments = new List<string>();
        if (environment is not null)
        {
            environments.Add(Path.GetDirectoryName(PointerLocation("pipeline", environment))!);
        }
        else
        {
            // Enumerated, not asked whether it exists: a directory that cannot be traversed does not exist to Exists, and
            // would read as nothing published.
            try
            {
                environments.AddRange(Directory.EnumerateDirectories(directory));
            }
            catch (DirectoryNotFoundException)
            {
                if (NotADirectory(directory) is { } file)
                {
                    pointers.Add(new PointerFile(string.Empty, string.Empty, directory, file));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                pointers.Add(new PointerFile(string.Empty, string.Empty, directory, ex.Message));
            }
        }

        foreach (var environmentDirectory in environments)
        {
            var name = Path.GetFileName(environmentDirectory);
            if (name.StartsWith('.'))
            {
                continue;
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(environmentDirectory))
                {
                    if (ReleaseStoreLayout.ListedPointer(name, Path.GetFileName(file), file) is { } pointer)
                    {
                        pointers.Add(pointer);
                    }
                }
            }
            catch (DirectoryNotFoundException)
            {
                if (NotADirectory(environmentDirectory) is { } file)
                {
                    pointers.Add(new PointerFile(string.Empty, name, environmentDirectory, file));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                pointers.Add(new PointerFile(string.Empty, name, environmentDirectory, ex.Message));
            }
        }

        pointers.Sort(static (a, b) =>
        {
            var byEnvironment = string.CompareOrdinal(a.Environment, b.Environment);
            return byEnvironment != 0 ? byEnvironment : string.CompareOrdinal(a.PipelineId, b.PipelineId);
        });
        return ValueTask.FromResult<IReadOnlyList<PointerFile>>(pointers);
    }

    /// <summary>
    /// The system says "not found" for both (ENOTDIR), and a store whose pointers cannot be listed is not one that
    /// publishes nothing.
    /// </summary>
    private string? NotADirectory(string directory)
    {
        for (var path = directory; path.Length >= Root.Length; path = Path.GetDirectoryName(path) ?? string.Empty)
        {
            if (File.Exists(path))
            {
                return $"'{path}' is a file where a directory of pointers belongs";
            }
        }

        return null;
    }

    private static async Task ReplaceAsync(string path, byte[] content, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path)!;
        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous };
            await using (var stream = new FileStream(temporary, options))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: a leftover dot-prefixed temporary file is harmless.
            }
        }
    }
}
