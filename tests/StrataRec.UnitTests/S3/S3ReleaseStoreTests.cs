using System.Net;
using System.Text.Json.Nodes;
using Amazon.Runtime;
using StrataRec.Artifacts.Json;
using StrataRec.Artifacts.Storage;
using StrataRec.Hosting.Manifests;
using StrataRec.S3;
using StrataRec.Testing;
using StrataRec.UnitTests.Artifacts;

namespace StrataRec.UnitTests.S3;

public sealed class S3ArtifactStoreTests : ArtifactStoreContractTests, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("stratarec-s3-").FullName;
    private readonly FakeS3Server _server;
    private readonly S3ReleaseStore _store;

    public S3ArtifactStoreTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "releases"));
        _server = new FakeS3Server(_root);
        _store = new S3ReleaseStore(_server.Client(), "s3://releases/rec/stratarec");
    }

    protected override IArtifactStore Store => _store;

    protected override int CountBlobs()
    {
        var blobs = Path.Combine(_root, "releases", "rec", "stratarec", "blobs", "sha256");
        return Directory.Exists(blobs) ? Directory.GetFiles(blobs).Length : 0;
    }

    public void Dispose()
    {
        _server.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}

public sealed class S3ReleaseStoreTests : IDisposable
{
    private const string IdA = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string IdB = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private readonly string _root = Directory.CreateTempSubdirectory("stratarec-s3-").FullName;
    private readonly FakeS3Server _server;

    public S3ReleaseStoreTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "releases"));
        _server = new FakeS3Server(_root);
    }

    public void Dispose()
    {
        _server.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private S3ReleaseStore Store(string location = "s3://releases/rec/") => new(_server.Client(), location);

    [Fact]
    public async Task APointer_IsReplacedOnlyIfItIsAsRead()
    {
        var store = Store();
        var ct = TestContext.Current.CancellationToken;

        var none = await store.ReadPointerAsync("home_feed", "prod", ct);
        Assert.Equal(default, none);
        Assert.True(await store.TryWritePointerAsync("home_feed", "prod", IdA, none, ct));
        Assert.False(await store.TryWritePointerAsync("home_feed", "prod", IdB, none, ct));

        var a = await store.ReadPointerAsync("home_feed", "prod", ct);
        Assert.Equal(IdA, a.ManifestId);
        Assert.True(await store.TryWritePointerAsync("home_feed", "prod", IdB, a, ct));
        Assert.False(await store.TryWritePointerAsync("home_feed", "prod", IdA, a, ct));

        Assert.Equal(IdB, await store.GetManifestIdAsync("home_feed", "prod", ct));
        Assert.Equal("s3://releases/rec/pointers/prod/home_feed.json", store.PointerLocation("home_feed", "prod"));
        Assert.Equal("s3://releases/rec", store.Location);
        Assert.Equal($"{{ \"manifest\": \"{IdB}\" }}\n", File.ReadAllText(_server.PathOf("releases", "rec/pointers/prod/home_feed.json")));
    }

    [Fact]
    public async Task APointerWriteRefused_IsReadBack_ForTheWriteThatGotThereMayHaveBeenThisOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        var pointer = _server.PathOf("releases", "rec/pointers/prod/p.json");
        Assert.True(await store.TryWritePointerAsync("p", "prod", IdA, default, ct));
        var a = await store.ReadPointerAsync("p", "prod", ct);

        _server.BeforePut = _ => File.WriteAllBytes(pointer, ReleaseStoreLayout.PointerContent(IdB)); // as a retry finds its own write
        Assert.True(await store.TryWritePointerAsync("p", "prod", IdB, a, ct));
        _server.BeforePut = _ => File.WriteAllBytes(pointer, ReleaseStoreLayout.PointerContent(IdA));
        Assert.False(await store.TryWritePointerAsync("p", "prod", IdB, await store.ReadPointerAsync("p", "prod", ct), ct));
        _server.BeforePut = _ => File.Delete(pointer);
        Assert.False(await store.TryWritePointerAsync("p", "prod", IdB, a, ct));
    }

    [Fact]
    public async Task ABlobThatIsThereAlready_IsWrittenAgain_SoADamagedCopyIsReplaced()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        var artifact = JsonNode.Parse("""{ "a": 1 }""")!;
        var id = ContentHash.Compute(artifact);
        var blob = _server.PathOf("releases", "rec/" + ReleaseStoreLayout.BlobKey(id));
        Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
        File.WriteAllText(blob, """{"a":2}""");

        Assert.Equal(id, await store.PutAsync(artifact, ct));

        Assert.Equal(JsonCanonicalizer.Canonicalize(artifact), await store.TryGetAsync(id, ct));
    }

    [Fact]
    public async Task Listing_ReadsKeysXmlCannotHold()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        foreach (var pipeline in new[] { "a", "b\u0001c", "%41", "x y+z" })
        {
            Assert.True(await store.TryWritePointerAsync(pipeline, "prod", IdA, default, ct));
        }

        var listed = await store.ListPointersAsync(null, ct);

        Assert.Equal(["%41", "a", "b\u0001c", "x y+z"], listed.Select(p => p.PipelineId));
        Assert.Equal("s3://releases/rec/pointers/prod/b\u0001c.json", listed[2].Location);
        Assert.Equal(IdA, await store.GetManifestIdAsync(listed[2].PipelineId, "prod", ct));
    }

    [Fact]
    public async Task AStoreDirectoryCopiedToABucket_IsTheSameStore()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = new FileSystemReleaseStore(Path.Combine(_root, "releases", "copied"));
        var id = await local.PutAsync(JsonNode.Parse("""{ "pipeline_id": "p" }""")!, ct);
        await local.PointAsync("p", "prod", id, ct);

        var bucket = Store("s3://releases/copied");

        Assert.Equal(id, await bucket.GetManifestIdAsync("p", "prod", ct));
        Assert.Equal(await local.TryGetAsync(id, ct), await bucket.TryGetAsync(id, ct));
    }

    [Fact]
    public async Task Listing_ReadsEveryPage_AndKeepsOnlyPointers()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        foreach (var (pipeline, environment) in new[] { ("b", "prod"), ("a", "prod"), ("c", "prod"), ("a", "dev") })
        {
            Assert.True(await store.TryWritePointerAsync(pipeline, environment, IdA, default, ct));
        }

        foreach (var key in new[] { "rec/pointers/prod/.a.json.lock", "rec/pointers/prod/notes.txt", "rec/pointers/prod/deeper/x.json", "rec/pointers/.hidden/x.json" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_server.PathOf("releases", key))!);
            File.WriteAllText(_server.PathOf("releases", key), "{}");
        }

        var all = await store.ListPointersAsync(null, ct);
        var prod = await store.ListPointersAsync("prod", ct);

        Assert.Equal(["dev/a", "prod/a", "prod/b", "prod/c"], all.Select(p => p.Environment + "/" + p.PipelineId));
        Assert.Equal(["prod/a", "prod/b", "prod/c"], prod.Select(p => p.Environment + "/" + p.PipelineId));
        Assert.All(all, p => Assert.Null(p.Error));
        Assert.Equal("s3://releases/rec/pointers/dev/a.json", all[0].Location);
        Assert.Contains(_server.Requests, r => r.Contains("continuation-token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Failures_SayWhatFailedWhere()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        Directory.CreateDirectory(Path.GetDirectoryName(_server.PathOf("releases", "rec/pointers/prod/p.json"))!);
        File.WriteAllText(_server.PathOf("releases", "rec/pointers/prod/p.json"), "[1]");

        var invalid = await Assert.ThrowsAsync<InvalidDataException>(async () => await store.ReadPointerAsync("p", "prod", ct));
        var noBucket = await Assert.ThrowsAsync<DirectoryNotFoundException>(async () => await Store("s3://nope/rec").ListPointersAsync(null, ct));
        _server.Failing = (HttpStatusCode.Forbidden, "AccessDenied");
        var denied = await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await store.ReadPointerAsync("p", "prod", ct));
        _server.Failing = (HttpStatusCode.ServiceUnavailable, "SlowDown");
        var down = await Assert.ThrowsAsync<IOException>(async () => await store.TryWritePointerAsync("p", "prod", IdA, default, ct));

        Assert.StartsWith("The manifest pointer s3://releases/rec/pointers/prod/p.json is not valid: it is a JSON array", invalid.Message);
        Assert.Contains("s3://nope/rec/pointers/", noBucket.Message);
        Assert.StartsWith("S3 denied reading s3://releases/rec/pointers/prod/p.json", denied.Message);
        Assert.StartsWith("S3 failed writing s3://releases/rec/pointers/prod/p.json", down.Message);
    }

    [Fact]
    public async Task AClientTheSdkCannotConfigure_FailsEachUse_NotTheOpening()
    {
        var ct = TestContext.Current.CancellationToken;
        var opened = 0;
        var store = new S3ReleaseStore(() =>
        {
            opened++;
            throw new AmazonClientException("No RegionEndpoint or ServiceURL configured");
        }, "s3://releases/rec");

        Assert.Equal(0, opened);
        var listing = await Assert.ThrowsAsync<IOException>(async () => await store.ListPointersAsync(null, ct));
        var reading = await Assert.ThrowsAsync<IOException>(async () => await store.ReadPointerAsync("p", "prod", ct));
        var writing = await Assert.ThrowsAsync<IOException>(async () => await store.PutAsync(JsonNode.Parse("{}")!, ct));

        Assert.StartsWith("S3 failed listing s3://releases/rec/pointers/: No RegionEndpoint", listing.Message);
        Assert.StartsWith("S3 failed reading s3://releases/rec/pointers/prod/p.json: No RegionEndpoint", reading.Message);
        Assert.StartsWith("S3 failed writing s3://releases/rec/blobs/sha256/", writing.Message);
    }

    [Fact]
    public async Task ADamagedBlob_IsAnIntegrityError()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        var id = await store.PutAsync(JsonNode.Parse("""{ "a": 1 }""")!, ct);
        File.WriteAllText(_server.PathOf("releases", "rec/" + ReleaseStoreLayout.BlobKey(id)), """{"a":2}""");

        var error = await Assert.ThrowsAsync<ArtifactIntegrityException>(async () => await store.TryGetAsync(id, ct));

        Assert.Equal("s3://releases/rec/" + ReleaseStoreLayout.BlobKey(id), error.Location);
    }

    [Theory]
    [InlineData("s3://releases", "s3://releases")]
    [InlineData("s3://releases/", "s3://releases")]
    [InlineData("S3://releases/a/b//", "s3://releases/a/b")]
    public void Locations_AreNormalized(string location, string normalized)
    {
        Assert.Equal(normalized, Store(location).Location);
    }

    [Theory]
    [InlineData("s3://")]
    [InlineData("s3:///key")]
    [InlineData("gs://bucket")]
    public void ALocationThatIsNoS3Uri_IsRefused(string location)
    {
        Assert.Throws<ArgumentException>(() => Store(location));
    }

    [Fact]
    public void TheRegistry_OpensS3Uris_AndSaysWhichSchemesItOpens()
    {
        var stores = ReleaseStoreRegistry.CreateDefault().AddS3(_server.Client());

        Assert.IsType<S3ReleaseStore>(stores.Open("s3://releases/rec"));
        Assert.IsType<FileSystemReleaseStore>(stores.Open(_root));
        Assert.Equal(_root, Assert.IsType<FileSystemReleaseStore>(stores.Open(new Uri(_root).AbsoluteUri)).Root);
        var unknown = Assert.Throws<ArgumentException>(() => stores.Open("gs://bucket/rec"));
        Assert.Contains("opens directories and s3://", unknown.Message);
    }
}
