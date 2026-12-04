using Amazon.S3;
using Amazon.S3.Model;
using StrataRec.Artifacts.Model;
using StrataRec.Core.Bindings;
using StrataRec.Features.Local;

namespace StrataRec.S3;

/// <summary>
/// The files of a snapshot in the format of <c>snapshot_files@1</c> kept in S3: the manifest at an object, and the data
/// files it names relative to the manifest's prefix, or as <c>s3://</c> URIs.
/// </summary>
public sealed class S3SnapshotStorage : ISnapshotStorage
{
    private readonly Func<IAmazonS3> _client;
    private readonly S3Location _manifest;
    private readonly string _directory;

    /// <param name="client">The client to read with; resolved on the first read.</param>
    /// <param name="uri">The snapshot's prefix (holding <c>snapshot.json</c>), or its manifest, a key ending in
    /// <c>.json</c>: <c>s3://bucket/key</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="uri"/> is not an S3 URI.</exception>
    public S3SnapshotStorage(Func<IAmazonS3> client, string uri)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        var location = S3Location.Parse(uri, nameof(uri));
        _manifest = location.Key.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? location
            : location with { Key = location.Prefix + SnapshotFilesUpdateSource.ManifestFileName };
        var slash = _manifest.Key.LastIndexOf('/');
        _directory = slash < 0 ? string.Empty : _manifest.Key[..(slash + 1)];
        ManifestLocation = _manifest.ToString();
    }

    public string ManifestLocation { get; }

    public async Task<byte[]> ReadManifestAsync(CancellationToken cancellationToken)
    {
        using var response = await GetAsync(_manifest, cancellationToken).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        await response.ResponseStream.CopyToAsync(bytes, cancellationToken).ConfigureAwait(false);
        return bytes.ToArray();
    }

    /// <summary>
    /// The object the manifest names <paramref name="file"/>: an <c>s3://</c> URI as it is, else a key relative to the
    /// manifest's, whose <c>.</c> and <c>..</c> segments resolve as a directory's do; one starting with '/' is from the
    /// bucket's root.
    /// </summary>
    public string Locate(string file)
    {
        if (file.StartsWith(S3Location.Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return S3Location.Parse(file, nameof(file)).ToString();
        }

        var kept = new List<string>();
        foreach (var segment in (file.StartsWith('/') ? file[1..] : _directory + file).Split('/'))
        {
            if (segment == "..")
            {
                if (kept.Count == 0)
                {
                    throw new ArgumentException($"'{file}' names a key above the bucket.");
                }

                kept.RemoveAt(kept.Count - 1);
            }
            else if (segment != ".")
            {
                kept.Add(segment);
            }
        }

        return _manifest.Of(string.Join('/', kept));
    }

    public async Task<Stream> OpenAsync(string location, CancellationToken cancellationToken) =>
        (await GetAsync(S3Location.Parse(location, nameof(location)), cancellationToken).ConfigureAwait(false)).ResponseStream;

    private async Task<GetObjectResponse> GetAsync(S3Location location, CancellationToken cancellationToken)
    {
        try
        {
            return await _client().GetObjectAsync(new GetObjectRequest { BucketName = location.Bucket, Key = location.Key }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (S3Errors.IsNotFound(ex))
        {
            throw new FileNotFoundException($"There is no object {location}.", location.ToString(), ex);
        }
        catch (Exception ex) when (S3Errors.Failed(ex, cancellationToken))
        {
            throw S3Errors.Wrap(ex, "reading", location.ToString());
        }
    }
}

/// <summary>Settings of <c>s3_snapshot@1</c>.</summary>
public sealed class S3SnapshotSettings
{
    /// <summary>
    /// The snapshot's prefix (holding <c>snapshot.json</c>) or its manifest, as <c>s3://bucket/key</c>. The snapshot is in
    /// the format of <c>snapshot_files@1</c>, its data files named relative to the manifest.
    /// </summary>
    public required string Uri { get; init; }

    /// <summary>
    /// How often to look for a new snapshot, as an ISO 8601 duration such as <c>PT1H</c>, at most <c>P49D</c>; without it,
    /// the snapshot is loaded once.
    /// </summary>
    public string? Reload { get; init; }
}

/// <summary>
/// <c>s3_snapshot@1</c>: a table snapshot in the format of <c>snapshot_files@1</c>, kept in S3, loaded and reloaded as
/// <c>snapshot_files@1</c> loads its files.
/// </summary>
public sealed class S3SnapshotUpdateSourceFactory(Func<IAmazonS3> client) : BindingFactory<IFeatureUpdateSource, S3SnapshotSettings>
{
    public const string TypeName = "s3_snapshot@1";

    public override string Type => TypeName;

    protected override IFeatureUpdateSource Create(S3SnapshotSettings settings, BindingContext context)
    {
        S3SnapshotStorage storage;
        try
        {
            storage = new S3SnapshotStorage(client, settings.Uri);
        }
        catch (ArgumentException ex)
        {
            throw new BindingException("/uri", ex.Message, "write the snapshot's prefix as s3://<bucket>/<key>");
        }

        return new SnapshotFilesUpdateSource(TypeName, storage, settings.Reload is { } reload ? SnapshotFilesUpdateSource.ParseReload(reload) : null);
    }
}

/// <summary>Registers what StrataRec.S3 provides.</summary>
public static class S3Registration
{
    /// <summary>Adds <c>s3_snapshot@1</c>, reading with <paramref name="client"/>, or, when it is null, with a client
    /// configured as the AWS SDK configures itself (<see cref="S3ReleaseStore.Open"/>).</summary>
    public static BindingRegistry AddS3(this BindingRegistry registry, IAmazonS3? client = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry.Add(new S3SnapshotUpdateSourceFactory(client is null ? static () => S3Clients.Default : () => client));
    }

    /// <summary>Opens <c>s3://bucket/prefix</c> stores (<see cref="S3ReleaseStore"/>) with <paramref name="client"/>, or, when
    /// it is null, with a client configured as the AWS SDK configures itself.</summary>
    public static Hosting.Manifests.ReleaseStoreRegistry AddS3(this Hosting.Manifests.ReleaseStoreRegistry registry, IAmazonS3? client = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry.Add("s3", location => client is null ? S3ReleaseStore.Open(location) : new S3ReleaseStore(client, location));
    }
}
