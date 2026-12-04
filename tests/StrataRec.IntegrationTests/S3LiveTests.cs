using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using StrataRec.Artifacts.Storage;
using StrataRec.Hosting.Manifests;
using StrataRec.S3;
using StrataRec.Testing;

namespace StrataRec.IntegrationTests;

/// <summary>The artifact store contract of <see cref="S3ReleaseStore"/> against a real S3, each test under a location of its own.</summary>
public sealed class S3LiveArtifactStoreTests : ArtifactStoreContractTests, IClassFixture<S3Bucket>
{
    private readonly S3Bucket _s3;
    private readonly string _location;
    private readonly S3ReleaseStore _store;

    public S3LiveArtifactStoreTests(S3Bucket s3)
    {
        if (S3Bucket.Unavailable is { } why)
        {
            Assert.Skip(why);
        }

        _s3 = s3;
        _location = s3.NewLocation();
        _store = new S3ReleaseStore(s3.Client, _location);
    }

    protected override IArtifactStore Store => _store;

    protected override int CountBlobs() => _s3.Count(_location + "/blobs/sha256/");
}

/// <summary>The conditional writes a release's pointer is published with, against a real S3.</summary>
public sealed class S3LivePointerTests(S3Bucket s3) : IClassFixture<S3Bucket>
{
    private const string Pipeline = "home_feed";
    private const string EnvironmentName = "prod";

    [S3Fact]
    public async Task OfPublishesRacingFromThePointerTheyRead_ExactlyOneWins_AndThePointerNamesIt()
    {
        var store = new S3ReleaseStore(s3.Client, s3.NewLocation());

        var created = await RaceAsync(store, await store.ReadPointerAsync(Pipeline, EnvironmentName, Ct), "created");
        var replaced = await RaceAsync(store, await store.ReadPointerAsync(Pipeline, EnvironmentName, Ct), "replaced");

        Assert.NotEqual(created, replaced);
    }

    [S3Fact]
    public async Task AWriteRefusedForAPointerThatNamesItsManifestAlready_IsDone_AndOneThatNamesAnotherIsNot()
    {
        var store = new S3ReleaseStore(s3.Client, s3.NewLocation());
        var a = Id("a");

        Assert.True(await store.TryWritePointerAsync(Pipeline, EnvironmentName, a, default, Ct));
        var read = await store.ReadPointerAsync(Pipeline, EnvironmentName, Ct);

        Assert.True(await store.TryWritePointerAsync(Pipeline, EnvironmentName, a, default, Ct)); // as a retry finds its own write
        Assert.False(await store.TryWritePointerAsync(Pipeline, EnvironmentName, Id("b"), default, Ct));
        Assert.Equal(read, await store.ReadPointerAsync(Pipeline, EnvironmentName, Ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Id(string name) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)));

    private static async Task<string> RaceAsync(S3ReleaseStore store, PointerState read, string round)
    {
        var ids = Enumerable.Range(0, 8).Select(i => Id(round + i)).ToArray();

        var written = await Task.WhenAll(ids.Select(id => store.TryWritePointerAsync(Pipeline, EnvironmentName, id, read, Ct).AsTask()));

        var winner = Assert.Single(ids.Where((_, i) => written[i]));
        Assert.Equal(winner, await store.GetManifestIdAsync(Pipeline, EnvironmentName, Ct));
        return winner;
    }
}

/// <summary>A <see cref="FactAttribute"/> skipped, with the reason, when there is no S3 to test against (see <see cref="S3Bucket"/>).</summary>
public sealed class S3FactAttribute : FactAttribute
{
    public S3FactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (S3Bucket.Unavailable is { } why)
        {
            Skip = why;
        }
    }
}

/// <summary>
/// The S3 of the live S3 tests: <c>STRATAREC_S3</c>, an <c>s3://bucket/prefix</c> the tests write under with the client
/// the AWS SDK configures from the environment (<c>AWS_ENDPOINT_URL_S3</c>, credentials, region). Each test writes under
/// a location of its own, and every version of what the tests wrote is deleted at the end. No container is started: MinIO no longer
/// publishes an image, so a run names the store, AWS's or a local one.
/// </summary>
public sealed class S3Bucket : IAsyncLifetime
{
    public const string Variable = "STRATAREC_S3";

    private readonly string _run = "stratarec-test-" + Guid.NewGuid().ToString("N") + "/";
    private IAmazonS3? _client;
    private string _bucket = string.Empty;
    private string _root = string.Empty;

    public static string? Unavailable => Containers.Named(Variable) is null
        ? $"no S3 to test against: set {Variable}=s3://bucket/prefix and the AWS environment that reaches it (AWS_ENDPOINT_URL_S3, credentials, region)"
        : null;

    public IAmazonS3 Client => _client ?? throw new InvalidOperationException("S3 is not available: " + Unavailable);

    /// <summary>An <c>s3://</c> location no other test writes under.</summary>
    public string NewLocation() => $"s3://{_bucket}/{_root}{_run}{Guid.NewGuid():N}";

    /// <summary>The number of objects whose key starts as <paramref name="location"/>'s does.</summary>
    public int Count(string location) => List(Key(location)).Count;

    public ValueTask InitializeAsync()
    {
        if (Containers.Named(Variable) is { } named)
        {
            var location = StrataRec.S3.S3Location.Parse(named, Variable);
            (_bucket, _root) = (location.Bucket, location.Prefix);
            _client = S3Clients.Default;
        }

        return ValueTask.CompletedTask;
    }

    /// <remarks>By version: in a versioned bucket, a delete without one only adds a delete marker.</remarks>
    public async ValueTask DisposeAsync()
    {
        if (_client is null)
        {
            return;
        }

        var request = new ListVersionsRequest { BucketName = _bucket, Prefix = _root + _run };
        ListVersionsResponse page;
        do
        {
            page = await Client.ListVersionsAsync(request);
            foreach (var version in page.Versions ?? [])
            {
                await Client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = version.Key, VersionId = version.VersionId });
            }

            (request.KeyMarker, request.VersionIdMarker) = (page.NextKeyMarker, page.NextVersionIdMarker);
        }
        while (page.IsTruncated == true);
    }

    private string Key(string location) => location[$"s3://{_bucket}/".Length..];

    private List<string> List(string prefix)
    {
        var keys = new List<string>();
        var request = new ListObjectsV2Request { BucketName = _bucket, Prefix = prefix };
        ListObjectsV2Response page;
        do
        {
            page = Client.ListObjectsV2Async(request).GetAwaiter().GetResult();
            keys.AddRange((page.S3Objects ?? []).Select(o => o.Key));
            request.ContinuationToken = page.NextContinuationToken;
        }
        while (page.IsTruncated == true);

        return keys;
    }
}
