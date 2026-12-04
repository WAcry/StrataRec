using System.Text;
using System.Text.Json.Nodes;
using StrataRec.Artifacts.Json;
using StrataRec.Artifacts.Storage;
using StrataRec.Testing;

namespace StrataRec.UnitTests.Artifacts;

public sealed class InMemoryArtifactStoreTests : ArtifactStoreContractTests
{
    private readonly InMemoryArtifactStore _store = new();

    protected override IArtifactStore Store => _store;

    protected override int CountBlobs() => _store.Count;
}

public sealed class FileSystemArtifactStoreTests : ArtifactStoreContractTests, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "stratarec-tests", Guid.NewGuid().ToString("N"));
    private readonly FileSystemArtifactStore _store;

    public FileSystemArtifactStoreTests() => _store = new FileSystemArtifactStore(_root);

    protected override IArtifactStore Store => _store;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    protected override int CountBlobs() =>
        Directory.Exists(_store.BlobDirectory) ? Directory.GetFiles(_store.BlobDirectory).Length : 0;

    [Fact]
    public async Task Put_UsesBlobsSha256Layout_AndLeavesNoTemporaryFiles()
    {
        var id = await _store.PutAsync(Jsonc.Parse(Pipeline)!, TestContext.Current.CancellationToken);

        var expectedPath = Path.Combine(_root, "blobs", "sha256", id["sha256:".Length..]);
        Assert.Equal(expectedPath, _store.GetBlobPath(id));
        Assert.Equal(Path.Combine(_root, "blobs", "sha256"), _store.BlobDirectory);
        Assert.True(File.Exists(expectedPath));
        Assert.Equal(new[] { expectedPath }, Directory.GetFiles(_store.BlobDirectory));
        Assert.Equal(JsonCanonicalizer.Canonicalize(Jsonc.Parse(Pipeline)), await File.ReadAllBytesAsync(expectedPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TryGet_CorruptedBlob_ThrowsIntegrityException()
    {
        var id = await _store.PutAsync(Jsonc.Parse(Pipeline)!, TestContext.Current.CancellationToken);
        var path = _store.GetBlobPath(id);
        var bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        bytes[^2] ^= 0x01;
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);

        var ex = await Assert.ThrowsAsync<ArtifactIntegrityException>(async () => await _store.TryGetAsync(id, TestContext.Current.CancellationToken));

        Assert.Equal(id, ex.ExpectedContentId);
        Assert.Equal(ContentHash.FromCanonicalBytes(bytes), ex.ActualContentId);
        Assert.Equal(path, ex.Location);
        Assert.Contains(id, ex.Message);
    }

    [Fact]
    public async Task Put_RepairsDamagedBlob()
    {
        var artifact = Jsonc.Parse(Pipeline)!;
        var id = await _store.PutAsync(artifact, TestContext.Current.CancellationToken);
        var path = _store.GetBlobPath(id);
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("{\"truncated"), TestContext.Current.CancellationToken);

        Assert.Equal(id, await _store.PutAsync(artifact, TestContext.Current.CancellationToken));

        Assert.Equal(JsonCanonicalizer.Canonicalize(artifact), await _store.TryGetAsync(id, TestContext.Current.CancellationToken));
        Assert.Equal(1, CountBlobs());
    }

    [Fact]
    public async Task StoresSharingARoot_SeeEachOthersBlobs()
    {
        var id = await _store.PutAsync(Jsonc.Parse(Pipeline)!, TestContext.Current.CancellationToken);

        var other = new FileSystemArtifactStore(_root);

        Assert.NotNull(await other.TryGetAsync(id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TryGet_BeforeAnyPut_ReturnsNull()
    {
        Assert.False(Directory.Exists(_store.BlobDirectory));
        Assert.Null(await _store.TryGetAsync(ContentHash.Compute(new JsonObject()), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Constructor_ValidatesRoot()
    {
        Assert.Throws<ArgumentNullException>(() => new FileSystemArtifactStore(null!));
        Assert.Throws<ArgumentException>(() => new FileSystemArtifactStore("  "));
        Assert.True(Path.IsPathFullyQualified(new FileSystemArtifactStore("relative/dir").RootDirectory));
    }

    [Fact]
    public void GetBlobPath_RejectsMalformedIds()
    {
        Assert.Throws<ArgumentException>(() => _store.GetBlobPath("sha256:../../x"));
    }
}
