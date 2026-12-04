using StrataRec.Hosting.Manifests;
using StrataRec.Testing;

namespace StrataRec.UnitTests.Hosting;

public sealed class FileSystemReleaseStoreTests : IDisposable
{
    private const string IdA = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string IdB = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private readonly string _root = Directory.CreateTempSubdirectory("stratarec-pointers-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task NoPointer_IsNull_EvenWithoutTheDirectory()
    {
        var source = new FileSystemReleaseStore(Path.Combine(_root, "nothing-here"));

        Assert.Null(await source.GetManifestIdAsync("home_feed", "prod", CancellationToken.None));
    }

    [Fact]
    public async Task APointer_IsWrittenWhereNodesLook_AndReplacedWholly()
    {
        var source = new FileSystemReleaseStore(_root);

        await source.PointAsync("home_feed", "prod", IdA, TestContext.Current.CancellationToken);
        var path = Path.Combine(_root, "pointers", "prod", "home_feed.json");
        Assert.Equal(path, source.PointerLocation("home_feed", "prod"));
        Assert.Equal($"{{ \"manifest\": \"{IdA}\" }}\n", File.ReadAllText(path));
        Assert.Equal(IdA, await source.GetManifestIdAsync("home_feed", "prod", CancellationToken.None));
        Assert.Null(await source.GetManifestIdAsync("home_feed", "staging", CancellationToken.None));

        await source.PointAsync("home_feed", "prod", IdB, TestContext.Current.CancellationToken);
        Assert.Equal(IdB, await source.GetManifestIdAsync("home_feed", "prod", CancellationToken.None));
        Assert.Equal([".home_feed.json.lock", "home_feed.json"], Directory.GetFiles(Path.GetDirectoryName(path)!).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task OtherMembers_AreIgnored()
    {
        var source = new FileSystemReleaseStore(_root);
        Write(source, $$"""{ "published_by": "ci", "manifest": "{{IdA}}", "at": 1 }""");

        Assert.Equal(IdA, await source.GetManifestIdAsync("p", "e", CancellationToken.None));
    }

    [Theory]
    [InlineData("", "is not valid: ")]
    [InlineData("{ \"manifest\": \"" + IdA + "\", }", "is not valid: ")]
    [InlineData("// a comment\n{ \"manifest\": \"" + IdA + "\" }", "is not valid: ")]
    [InlineData("[\"" + IdA + "\"]", "it is a JSON array, not an object")]
    [InlineData("{ \"id\": \"" + IdA + "\" }", "it has no string member 'manifest'")]
    [InlineData("{ \"manifest\": 42 }", "it has no string member 'manifest'")]
    [InlineData("{ \"manifest\": \"sha256:ABC\" }", "'sha256:ABC' is not a manifest content id")]
    public async Task AMalformedPointer_IsAnError_NamingTheFile(string text, string reason)
    {
        var source = new FileSystemReleaseStore(_root);
        var path = Write(source, text);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => source.GetManifestIdAsync("p", "e", CancellationToken.None).AsTask());

        Assert.StartsWith($"The manifest pointer {path} is not valid: ", error.Message, StringComparison.Ordinal);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        Assert.EndsWith("as 'stratarec publish' writes it.", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../escape", "e")]
    [InlineData("a/b", "e")]
    [InlineData("a\\b", "e")]
    [InlineData("p", "..")]
    [InlineData("p", ".")]
    [InlineData("", "e")]
    public void NamesThatAreNotPlainFileNames_AreRefused(string pipelineId, string environment)
    {
        var source = new FileSystemReleaseStore(_root);

        Assert.ThrowsAny<ArgumentException>(() => source.PointerLocation(pipelineId, environment));
    }

    [Theory]
    [InlineData("p", ".preview")]
    [InlineData(".p", "e")]
    [InlineData("p", "..x")]
    public async Task NamesStartingWithADot_AreRefusedEverywhere(string pipelineId, string environment)
    {
        var source = new FileSystemReleaseStore(_root);

        var refused = Assert.Throws<ArgumentException>(() => source.PointerLocation(pipelineId, environment));
        await Assert.ThrowsAsync<ArgumentException>(() => source.TryWritePointerAsync(pipelineId, environment, IdA, default, TestContext.Current.CancellationToken).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => source.GetManifestIdAsync(pipelineId, environment, CancellationToken.None).AsTask());

        Assert.Contains("starts with '.'", refused.Message, StringComparison.Ordinal);
        Assert.Equal(pipelineId.StartsWith('.') ? "pipelineId" : "environment", refused.ParamName);
        Assert.False(Directory.Exists(Path.Combine(_root, "pointers")));
        if (environment.StartsWith('.'))
        {
            await Assert.ThrowsAsync<ArgumentException>(async () => await source.ListPointersAsync(environment, CancellationToken.None));
        }
    }

    [Fact]
    public async Task OnlyAnotherWritersLock_IsAConflict_NotACancellationOrAFailure()
    {
        var store = new FileSystemReleaseStore(_root);
        var ct = TestContext.Current.CancellationToken;
        var pointer = store.PointerLocation("p", "e");
        Directory.CreateDirectory(Path.GetDirectoryName(pointer)!);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var tooLong = new string('a', 245); // a pointer file name can hold it, its lock file's cannot

        using (new FileStream(Path.Combine(Path.GetDirectoryName(pointer)!, ".p.json.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(await store.TryWritePointerAsync("p", "e", IdA, default, ct));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await store.TryWritePointerAsync("p", "e", IdA, default, cancelled.Token));
        }

        await Assert.ThrowsAnyAsync<IOException>(async () => await store.TryWritePointerAsync(tooLong, "e", IdA, default, ct));
        Assert.True(await store.TryWritePointerAsync("p", "e", IdA, default, ct));
    }

    [Fact]
    public async Task OnlyContentIds_ArePointedAt()
    {
        var source = new FileSystemReleaseStore(_root);

        await Assert.ThrowsAsync<ArgumentException>(() => source.TryWritePointerAsync("p", "e", "sha256:nope", default, TestContext.Current.CancellationToken).AsTask());
        Assert.Null(await source.GetManifestIdAsync("p", "e", CancellationToken.None));
    }

    private static string Write(FileSystemReleaseStore source, string text)
    {
        var path = source.PointerLocation("p", "e");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }
}
