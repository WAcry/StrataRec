using System.Text;
using System.Text.Json;
using StrataRec.Artifacts.Json;

namespace StrataRec.Hosting.Manifests;

/// <summary>
/// The layout every <see cref="IReleaseStore"/> has under its root, whatever holds it: blobs at
/// <c>blobs/sha256/&lt;64 hex digits&gt;</c>, and the pointer of a pipeline in an environment at
/// <c>pointers/&lt;environment&gt;/&lt;pipeline_id&gt;.json</c>, holding <c>{ "manifest": "sha256:…" }</c>. A store copied
/// from one storage to another, such as a directory synced to a bucket, is the same store.
/// </summary>
public static class ReleaseStoreLayout
{
    private const string ManifestMember = "manifest";

    /// <summary>How to name a pipeline or an environment whose pointer a store keeps (<see cref="PointerKey"/>).</summary>
    public const string NameHint =
        "pipeline ids and environment names name pointers in the store: use letters, digits, '_', '-' and '.', and do not start with '.'; " +
        "to move a release an earlier version published under such a name, choose a new environment name nothing uses yet, " +
        "copy releases/<pipeline>.<old name>.jsonc to releases/<pipeline>.<new name>.jsonc with its \"environment\" set to the new name " +
        "and bindings for that environment, leave out of it each experiment the old release revoked (in the store, " +
        "pointers/<old name>/<pipeline>.json names the manifest sha256:<hex>, blobs/sha256/<hex> holds it, and those experiments are " +
        "under its \"revoked\" and not under its \"experiments\"), then build and publish it and point the hosts at the new name";

    /// <summary>The key of a blob under the root: <c>blobs/sha256/&lt;hex&gt;</c>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="contentId"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="contentId"/> is not a content id.</exception>
    public static string BlobKey(string contentId)
    {
        ArgumentNullException.ThrowIfNull(contentId);
        if (!ContentHash.TryGetHexDigest(contentId, out var hex))
        {
            throw new ArgumentException($"'{contentId}' is not a content id (sha256:<64 lowercase hex digits>).", nameof(contentId));
        }

        return "blobs/sha256/" + hex;
    }

    /// <summary>
    /// The key of a pointer under the root: <c>pointers/&lt;environment&gt;/&lt;pipeline_id&gt;.json</c>. Each name is a
    /// segment of the key, so it must be a plain file name, and one that does not start with '.' (listings skip those).
    /// </summary>
    /// <exception cref="ArgumentException">A name is empty, starts with '.', or holds a path separator or a character a
    /// file name cannot have; <see cref="ArgumentException.ParamName"/> says which.</exception>
    public static string PointerKey(string pipelineId, string environment) =>
        EnvironmentKey(environment) + "/" + Segment(pipelineId, nameof(pipelineId)) + ".json";

    /// <summary>The key under the root that an environment's pointers are in: <c>pointers/&lt;environment&gt;</c>.</summary>
    /// <exception cref="ArgumentException">The name cannot name pointers (<see cref="PointerKey"/>).</exception>
    public static string EnvironmentKey(string environment) => "pointers/" + Segment(environment, nameof(environment));

    /// <summary>
    /// What a listing found at <paramref name="environment"/>/<paramref name="fileName"/> under <c>pointers/</c>: null
    /// when it is no pointer (not a <c>.json</c> file, or a name starting with '.', as lock and temporary files have),
    /// else the pointer, with <see cref="PointerFile.Error"/> when its names cannot be a pointer's.
    /// </summary>
    public static PointerFile? ListedPointer(string environment, string fileName, string location)
    {
        if (environment.StartsWith('.') || fileName.StartsWith('.') || !fileName.EndsWith(".json", StringComparison.Ordinal))
        {
            return null;
        }

        var pipeline = fileName[..^".json".Length];
        return new PointerFile(pipeline, environment, location, NameError(pipeline) ?? NameError(environment));
    }

    /// <summary>The content of a pointer naming <paramref name="manifestId"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="manifestId"/> is not a content id.</exception>
    public static byte[] PointerContent(string manifestId) => ContentHash.IsValid(manifestId)
        ? Encoding.UTF8.GetBytes($"{{ \"{ManifestMember}\": \"{manifestId}\" }}\n")
        : throw new ArgumentException($"'{manifestId}' is not a content id (sha256:<64 lowercase hex digits>).", nameof(manifestId));

    /// <summary>
    /// The manifest id a pointer names. A pointer is strict JSON: an object whose <c>manifest</c> is a content id; other
    /// members are ignored.
    /// </summary>
    /// <exception cref="InvalidDataException">The content is not a pointer; the message names <paramref name="location"/>.</exception>
    public static string ReadPointer(ReadOnlyMemory<byte> content, string location)
    {
        string? id;
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw Invalid(location, $"it is a JSON {document.RootElement.ValueKind.ToString().ToLowerInvariant()}, not an object");
            }

            if (!document.RootElement.TryGetProperty(ManifestMember, out var manifest) || manifest.ValueKind != JsonValueKind.String)
            {
                throw Invalid(location, $"it has no string member '{ManifestMember}'");
            }

            id = manifest.GetString();
        }
        catch (JsonException ex)
        {
            throw Invalid(location, ex.Message, ex);
        }
        catch (InvalidOperationException ex)
        {
            // A string JsonDocument accepts and cannot decode, as an unpaired surrogate escape.
            throw Invalid(location, $"its '{ManifestMember}' is not a valid string ({ex.Message})", ex);
        }

        return ContentHash.IsValid(id) ? id : throw Invalid(location, $"'{id}' is not a manifest content id (sha256:<64 lowercase hex digits>)");
    }

    private static InvalidDataException Invalid(string location, string reason, Exception? inner = null) =>
        new($"The manifest pointer {location} is not valid: {reason}. A pointer is {{ \"{ManifestMember}\": \"sha256:<hex>\" }}, as 'stratarec publish' writes it.", inner);

    private static string? NameError(string name)
    {
        try
        {
            Segment(name, nameof(name));
            return null;
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }
    }

    private static string Segment(string name, string parameter)
    {
        ArgumentException.ThrowIfNullOrEmpty(name, parameter);
        if (name.StartsWith('.'))
        {
            throw new ArgumentException(
                $"'{name}' cannot name a pointer: it starts with '.', which marks the temporary and hidden files that listing pointers skips.", parameter);
        }

        if (name.Contains('/') || name.Contains('\\') || name.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException($"'{name}' cannot name a pointer: it must be a plain file name, without path separators.", parameter);
        }

        return name;
    }
}
