using System.Net;
using System.Text.Json.Nodes;
using Amazon.S3;
using Amazon.S3.Model;
using StrataRec.Artifacts.Json;
using StrataRec.Artifacts.Storage;
using StrataRec.Hosting.Manifests;

namespace StrataRec.S3;

/// <summary>
/// A release store in an S3 bucket, laid out under a prefix as <see cref="ReleaseStoreLayout"/> says: what
/// <c>stratarec build</c> and <c>publish</c> write with <c>-s s3://bucket/prefix</c>, and what a node reads as its
/// <see cref="IArtifactStore"/> and <see cref="IManifestSource"/>. S3-compatible stores (MinIO, R2, …) work the same.
/// </summary>
/// <remarks>
/// <para>A pointer is replaced by a conditional write: <c>If-Match</c> the version read, or <c>If-None-Match: *</c> when
/// there was none. So of two publishes, on any machines, that read the same pointer, one replaces it and the other is told
/// it changed. The store must honour conditional writes, as S3 (since 2024), MinIO and R2 do. A blob is written with
/// <c>If-None-Match: *</c>: one that exists already holds the same content.</para>
/// <para>A failure is an <see cref="IOException"/> naming the object; a denied request an
/// <see cref="UnauthorizedAccessException"/>, a bucket that does not exist a <see cref="DirectoryNotFoundException"/>.</para>
/// </remarks>
public sealed class S3ReleaseStore : IReleaseStore
{
    private readonly Func<IAmazonS3> _client;
    private readonly S3Location _root;

    /// <summary>A store at <paramref name="location"/>, <c>s3://bucket[/prefix]</c>, read and written with
    /// <paramref name="client"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="location"/> is not an S3 URI.</exception>
    public S3ReleaseStore(IAmazonS3 client, string location)
        : this(client is null ? throw new ArgumentNullException(nameof(client)) : () => client, location)
    {
    }

    /// <param name="client">Resolved at each use, inside the failure handling, so a client the SDK cannot configure fails
    /// the use with the location, not the opening.</param>
    internal S3ReleaseStore(Func<IAmazonS3> client, string location)
    {
        _client = client;
        var parsed = S3Location.Parse(location, nameof(location));
        _root = parsed with { Key = parsed.Prefix };
        Location = S3Location.Scheme + _root.Bucket + (_root.Key.Length == 0 ? string.Empty : "/" + _root.Key.TrimEnd('/'));
    }

    /// <summary>
    /// A store at <paramref name="location"/> read and written with a client configured as the AWS SDK configures itself:
    /// credentials, region and endpoint from the environment and the profile. A custom endpoint
    /// (<c>AWS_ENDPOINT_URL_S3</c>, for MinIO and other S3-compatible stores) is addressed by path.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="location"/> is not an S3 URI.</exception>
    public static S3ReleaseStore Open(string location) => new(static () => S3Clients.Default, location);

    public string Location { get; }

    public string PointerLocation(string pipelineId, string environment) => _root.Of(_root.Key + ReleaseStoreLayout.PointerKey(pipelineId, environment));

    public async ValueTask<byte[]?> TryGetAsync(string contentId, CancellationToken cancellationToken = default)
    {
        var key = _root.Key + ReleaseStoreLayout.BlobKey(contentId);
        var read = await ReadAsync(key, cancellationToken).ConfigureAwait(false);
        if (read is not { } blob)
        {
            return null;
        }

        if (!ContentHash.Matches(contentId, blob.Bytes))
        {
            throw new ArtifactIntegrityException(contentId, ContentHash.FromCanonicalBytes(blob.Bytes), _root.Of(key));
        }

        return blob.Bytes;
    }

    public async ValueTask<string> PutAsync(JsonNode artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = JsonCanonicalizer.Canonicalize(artifact);
        var contentId = ContentHash.FromCanonicalBytes(bytes);
        await WriteAsync(_root.Key + ReleaseStoreLayout.BlobKey(contentId), bytes, ifMatch: null, cancellationToken).ConfigureAwait(false);
        return contentId;
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidDataException">The pointer is not a valid pointer; the message names it.</exception>
    public async ValueTask<string?> GetManifestIdAsync(string pipelineId, string environment, CancellationToken cancellationToken) =>
        (await ReadPointerAsync(pipelineId, environment, cancellationToken).ConfigureAwait(false)).ManifestId;

    /// <inheritdoc/>
    /// <remarks>The version is the pointer object's ETag.</remarks>
    public async ValueTask<PointerState> ReadPointerAsync(string pipelineId, string environment, CancellationToken cancellationToken)
    {
        var key = _root.Key + ReleaseStoreLayout.PointerKey(pipelineId, environment);
        var read = await ReadAsync(key, cancellationToken).ConfigureAwait(false);
        return read is { } pointer ? new PointerState(ReleaseStoreLayout.ReadPointer(pointer.Bytes, _root.Of(key)), pointer.ETag) : default;
    }

    public async ValueTask<bool> TryWritePointerAsync(
        string pipelineId, string environment, string manifestId, PointerState expected, CancellationToken cancellationToken)
    {
        var content = ReleaseStoreLayout.PointerContent(manifestId);
        var key = _root.Key + ReleaseStoreLayout.PointerKey(pipelineId, environment);
        if (expected.ManifestId is not null && expected.Version is null)
        {
            return false; // read by another store: there is no version to compare with
        }

        return await WriteAsync(key, content, expected.ManifestId is null ? null : expected.Version, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="DirectoryNotFoundException">The bucket does not exist.</exception>
    public async ValueTask<IReadOnlyList<PointerFile>> ListPointersAsync(string? environment, CancellationToken cancellationToken)
    {
        var under = _root.Key + "pointers/";
        var prefix = environment is null ? under : _root.Key + ReleaseStoreLayout.PointerKey("pipeline", environment)[..^"pipeline.json".Length];
        var pointers = new List<PointerFile>();
        var request = new ListObjectsV2Request { BucketName = _root.Bucket, Prefix = prefix };
        do
        {
            ListObjectsV2Response response;
            try
            {
                response = await _client().ListObjectsV2Async(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (S3Errors.Failed(ex, cancellationToken))
            {
                throw S3Errors.Wrap(ex, "listing", _root.Of(prefix));
            }

            foreach (var listed in response.S3Objects ?? [])
            {
                var relative = listed.Key[under.Length..];
                var slash = relative.IndexOf('/', StringComparison.Ordinal);
                if (slash > 0 && relative.IndexOf('/', slash + 1) < 0
                    && ReleaseStoreLayout.ListedPointer(relative[..slash], relative[(slash + 1)..], _root.Of(listed.Key)) is { } pointer)
                {
                    pointers.Add(pointer);
                }
            }

            request.ContinuationToken = response.IsTruncated == true ? response.NextContinuationToken : null;
        }
        while (request.ContinuationToken is not null);

        pointers.Sort(static (a, b) =>
        {
            var byEnvironment = string.CompareOrdinal(a.Environment, b.Environment);
            return byEnvironment != 0 ? byEnvironment : string.CompareOrdinal(a.PipelineId, b.PipelineId);
        });
        return pointers;
    }

    private async Task<(byte[] Bytes, string ETag)?> ReadAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _client().GetObjectAsync(new GetObjectRequest { BucketName = _root.Bucket, Key = key }, cancellationToken)
                .ConfigureAwait(false);
            using var bytes = new MemoryStream(response.ContentLength is > 0 and <= int.MaxValue ? (int)response.ContentLength : 0);
            await response.ResponseStream.CopyToAsync(bytes, cancellationToken).ConfigureAwait(false);
            return (bytes.ToArray(), response.ETag);
        }
        catch (AmazonS3Exception ex) when (S3Errors.IsNotFound(ex))
        {
            return null;
        }
        catch (Exception ex) when (S3Errors.Failed(ex, cancellationToken))
        {
            throw S3Errors.Wrap(ex, "reading", _root.Of(key));
        }
    }

    /// <summary>
    /// Writes <paramref name="content"/> at <paramref name="key"/> if it is still at version <paramref name="ifMatch"/>,
    /// or, when that is null, if there is nothing there; false when there was something else.
    /// </summary>
    private async Task<bool> WriteAsync(string key, byte[] content, string? ifMatch, CancellationToken cancellationToken)
    {
        var request = new PutObjectRequest
        {
            BucketName = _root.Bucket,
            Key = key,
            InputStream = new MemoryStream(content, writable: false),
            ContentType = "application/json",
            UseChunkEncoding = false,
        };
        if (ifMatch is null)
        {
            request.IfNoneMatch = "*";
        }
        else
        {
            request.IfMatch = ifMatch;
        }

        try
        {
            await _client().PutObjectAsync(request, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
        {
            return false; // Conflict: another conditional write of the key is in flight
        }
        catch (Exception ex) when (S3Errors.Failed(ex, cancellationToken))
        {
            throw S3Errors.Wrap(ex, "writing", _root.Of(key));
        }
    }
}
