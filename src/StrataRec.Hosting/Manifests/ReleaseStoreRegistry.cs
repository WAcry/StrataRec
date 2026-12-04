namespace StrataRec.Hosting.Manifests;

/// <summary>
/// Opens the release store a command's <c>--store</c> names: a local directory (a path, or a <c>file://</c> URI) or a
/// URI of a scheme a package registered, such as <c>s3://</c> (StrataRec.S3's <c>AddS3</c>).
/// </summary>
public sealed class ReleaseStoreRegistry
{
    private readonly Dictionary<string, Func<string, IReleaseStore>> _schemes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A registry that opens local directories; a new one each call, for a binary to add its schemes to.</summary>
    public static ReleaseStoreRegistry CreateDefault() => new();

    /// <summary>The schemes added, besides local directories.</summary>
    public IReadOnlyCollection<string> Schemes => _schemes.Keys;

    /// <summary>
    /// Opens a location <c>&lt;scheme&gt;://…</c> with <paramref name="open"/>, which receives the whole location and throws
    /// <see cref="ArgumentException"/> when it cannot name a store.
    /// </summary>
    /// <exception cref="ArgumentException">The scheme is not a URI scheme, is <c>file</c>, or is added already.</exception>
    public ReleaseStoreRegistry Add(string scheme, Func<string, IReleaseStore> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        if (!Uri.CheckSchemeName(scheme) || scheme.Equals("file", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{scheme}' is not a scheme to add: a URI scheme other than file.", nameof(scheme));
        }

        if (!_schemes.TryAdd(scheme, open))
        {
            throw new ArgumentException($"Scheme '{scheme}' is added already.", nameof(scheme));
        }

        return this;
    }

    /// <summary>Opens the store at <paramref name="location"/>; nothing is read until the store is used.</summary>
    /// <exception cref="ArgumentException">The location is empty, has a scheme nothing added, or does not name a store; the
    /// message says what this registry opens.</exception>
    public IReleaseStore Open(string location)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        var separator = location.IndexOf("://", StringComparison.Ordinal);
        if (separator <= 0 || !Uri.CheckSchemeName(location[..separator]))
        {
            return new FileSystemReleaseStore(location);
        }

        var scheme = location[..separator];
        if (scheme.Equals("file", StringComparison.OrdinalIgnoreCase))
        {
            return Uri.TryCreate(location, UriKind.Absolute, out var uri) && uri.IsFile
                ? new FileSystemReleaseStore(uri.LocalPath)
                : throw new ArgumentException($"'{location}' is not a file URI.", nameof(location));
        }

        if (!_schemes.TryGetValue(scheme, out var open))
        {
            var known = new List<string>(_schemes.Keys);
            known.Sort(StringComparer.Ordinal);
            throw new ArgumentException(
                $"This binary opens no '{scheme}://' store: it opens directories" + (known.Count == 0 ? string.Empty : " and " + string.Join(", ", known.ConvertAll(static k => k + "://"))) +
                ". A binary adds a scheme with ReleaseStoreRegistry.Add, as StrataRec.S3 adds s3://.", nameof(location));
        }

        return open(location);
    }
}
