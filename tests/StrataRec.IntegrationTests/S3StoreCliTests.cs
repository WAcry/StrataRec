using StrataRec.Artifacts.Model;
using StrataRec.CommandLine;
using StrataRec.CommandLine.Commands;
using StrataRec.Hosting;
using StrataRec.Hosting.Manifests;
using StrataRec.S3;
using StrataRec.Testing;

namespace StrataRec.IntegrationTests;

public sealed class S3StoreCliTests : IDisposable
{
    private const string Store = "s3://releases/rec";

    private readonly string _bucketRoot = Directory.CreateTempSubdirectory("stratarec-s3-").FullName;
    private readonly FakeS3Server _server;
    private readonly ReleaseStoreRegistry _stores;

    public S3StoreCliTests()
    {
        Directory.CreateDirectory(Path.Combine(_bucketRoot, "releases"));
        _server = new FakeS3Server(_bucketRoot);
        _stores = ReleaseStoreRegistry.CreateDefault().AddS3(_server.Client());
    }

    public void Dispose()
    {
        _server.Dispose();
        Directory.Delete(_bucketRoot, recursive: true);
    }

    [Fact]
    public async Task BuildPublishStatusAndRevoke_WorkOnABucket_AsOnADirectory_AndANodeServesWhatTheyLeave()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = ManifestStores.Workspace();
        var manifestFile = Path.Combine(_bucketRoot, "manifest.json");

        var (code, _, errors) = await Run(["build", "-c", root, "-e", "local", "-s", Store, "-m", manifestFile]);
        Assert.True(code == 0, errors);
        var built = ManifestBuilder.ContentId(ManifestStores.Read(manifestFile));

        (code, var published, errors) = await Run(["publish", "-s", Store, manifestFile]);
        Assert.True(code == 0, errors);
        Assert.Equal($"home_feed (local): (none) -> {built} (seq 1)\npointer {Store}/pointers/local/home_feed.json\n", published.ReplaceLineEndings("\n"));

        (code, _, errors) = await Run(["revoke", "-s", Store, "-p", "home_feed", "exp_mmr_diversity"]);
        Assert.True(code == 0, errors);

        (code, var status, errors) = await Run(["status", "-s", Store]);
        Assert.True(code == 0, errors);
        var store = new S3ReleaseStore(_server.Client(), Store);
        var current = (await store.GetManifestIdAsync("home_feed", "local", ct))!;
        Assert.NotEqual(built, current);
        Assert.Contains($"home_feed (local): {current}\n  seq          2\n  previous     {built}\n", status.ReplaceLineEndings("\n"));
        Assert.Contains("revoked      exp_mmr_diversity", status);

        var diagnostics = new DiagnosticBag();
        var manifest = await ManifestBuilder.ReadAsync(store, current, diagnostics, ct);
        Assert.True(manifest is not null, string.Join("\n", diagnostics.Items));
        await using var engine = new RecEngine(CommonOptions.ForRoot(Tool.Environment, root));
        var loaded = await engine.LoadManifestAsync(manifest, current, store, ct);
        Assert.True(loaded.Applied, loaded.Reason);
        var result = await engine.ExecuteAsync(ReplayTests.Request("req-s3", 1001, "home", Array.Empty<string>()), ct);
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(current, result.ManifestId);
    }

    [Fact]
    public async Task AStoreOfASchemeTheBinaryDoesNotOpen_IsAUsageError_ThatSaysWhatItOpens()
    {
        var output = new StringWriter();
        var errors = new StringWriter();

        var code = await StrataRecCommandLine.InvokeAsync(["status", "-s", Store], Tool.Environment, output, errors, TestContext.Current.CancellationToken);

        Assert.Equal(2, code);
        Assert.Contains("STORE_UNKNOWN", errors.ToString());
        Assert.Contains("This binary opens no 's3://' store: it opens directories.", errors.ToString());
    }

    private async Task<(int Code, string Output, string Errors)> Run(string[] args)
    {
        var output = new StringWriter();
        var errors = new StringWriter();
        var code = await StrataRecCommandLine.InvokeAsync(args, Tool.Environment, output, errors, TestContext.Current.CancellationToken, _stores);
        return (code, output.ToString(), errors.ToString());
    }
}
