using System.Text.Json;
using StrataRec.Core.Bindings;
using StrataRec.Core.Keys;
using StrataRec.Features.Local;
using StrataRec.S3;
using StrataRec.Testing;
using static StrataRec.UnitTests.Features.Local.LocalTableTestSupport;

namespace StrataRec.UnitTests.S3;

public sealed class S3SnapshotTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("stratarec-s3-").FullName;
    private readonly FakeS3Server _server;

    public S3SnapshotTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "features"));
        _server = new FakeS3Server(_root);
    }

    public void Dispose()
    {
        _server.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ASnapshotInABucket_LoadsAsTheSameFilesInADirectoryDo()
    {
        Put("items/2026-12-03/part-0.jsonl", """{"key": 1, "version": 1, "fields": {"i64": 10, "s": "a"}}""" + "\n" + """{"key": 2, "version": 1, "fields": {"i64": 20}}""");
        Put("elsewhere/part-1.jsonl", """{"key": 3, "version": 1, "fields": {"i64": 30}}""");
        Put("items/2026-12-03/snapshot.json", """{"position": {"0": 7}, "files": ["part-0.jsonl", "s3://features/elsewhere/part-1.jsonl"]}""");

        var source = Assert.IsType<SnapshotFilesUpdateSource>(Factory().Create(Context("""{"uri": "s3://features/items/2026-12-03/", "reload": "PT1H"}""")));
        var table = Table();
        var position = await source.LoadAsync(table.Writer, TestContext.Current.CancellationToken);

        Assert.Equal("s3_snapshot@1", source.SourceType);
        Assert.Equal("s3://features/items/2026-12-03/snapshot.json", source.Storage.ManifestLocation);
        Assert.Equal(TimeSpan.FromHours(1), source.Reload);
        Assert.Equal(UpdatePosition.Single(7), position);
        var version = table.Pin();
        Assert.Equal(3, version.RecordCount);
        Assert.Equal(10, ReadRecord(version, table.Schema, EntityKey.FromInt64(1))!["i64"].AsInt64());
        Assert.Equal("a", ReadRecord(version, table.Schema, EntityKey.FromInt64(1))!["s"].AsString());
        Assert.Equal(30, ReadRecord(version, table.Schema, EntityKey.FromInt64(3))!["i64"].AsInt64());
    }

    [Fact]
    public async Task AManifestKey_IsReadAsGiven()
    {
        Put("items/current.json", """{"files": ["a.jsonl"]}""");
        Put("items/a.jsonl", """{"key": 1, "version": 1, "fields": {"i64": 1}}""");

        var source = Assert.IsType<SnapshotFilesUpdateSource>(Factory().Create(Context("""{"uri": "s3://features/items/current.json"}""")));
        var table = Table();
        await source.LoadAsync(table.Writer, TestContext.Current.CancellationToken);

        Assert.Null(source.Reload);
        Assert.Equal(1, table.Pin().RecordCount);
    }

    [Fact]
    public async Task RelativeNames_ResolveDotSegments_AsInADirectory()
    {
        Put("items/v1/a.jsonl", """{"key": 1, "version": 1, "fields": {"i64": 1}}""");
        Put("items/shared/b.jsonl", """{"key": 2, "version": 1, "fields": {"i64": 2}}""");
        Put("items/v1/snapshot.json", """{"files": ["./a.jsonl", "../shared/b.jsonl", "../v1/./a.jsonl"]}""");
        var source = Assert.IsType<SnapshotFilesUpdateSource>(Factory().Create(Context("""{"uri": "s3://features/items/v1"}""")));
        var table = Table();

        await source.LoadAsync(table.Writer, TestContext.Current.CancellationToken);
        Put("items/v1/snapshot.json", """{"files": ["a.jsonl", "../../../a.jsonl"]}""");
        var above = await Assert.ThrowsAsync<FeatureUpdateException>(() => source.LoadAsync(table.Writer, TestContext.Current.CancellationToken));

        Assert.Equal(2, table.Pin().RecordCount);
        Assert.Equal(("s3://features/items/v1/snapshot.json", "/files/1"), (above.Location, above.Pointer));
        Assert.Contains("'../../../a.jsonl' names a key above the bucket", above.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMissingObject_IsReportedWhereItShouldBe_AndTheTableKeepsItsVersion()
    {
        var source = Assert.IsType<SnapshotFilesUpdateSource>(Factory().Create(Context("""{"uri": "s3://features/items"}""")));
        var table = Table();

        var noManifest = await Assert.ThrowsAsync<FeatureUpdateException>(() => source.LoadAsync(table.Writer, TestContext.Current.CancellationToken));
        Put("items/snapshot.json", """{"files": ["missing.jsonl"]}""");
        var noFile = await Assert.ThrowsAsync<FeatureUpdateException>(() => source.LoadAsync(table.Writer, TestContext.Current.CancellationToken));

        Assert.Equal("s3://features/items/snapshot.json", noManifest.Location);
        Assert.Contains("There is no object s3://features/items/snapshot.json", noManifest.Reason, StringComparison.Ordinal);
        Assert.Equal("s3://features/items/missing.jsonl", noFile.Location);
        Assert.False(table.Writer.IsReloading);
        Assert.Equal(0, table.Pin().RecordCount);
    }

    [Theory]
    [InlineData("""{"uri": "features/items"}""", "/uri", "s3://<bucket>/<key>")]
    [InlineData("""{"uri": "s3:///items"}""", "/uri", "s3://<bucket>/<key>")]
    [InlineData("""{"uri": "s3://features/items", "reload": "1h"}""", "/reload", "PT1H")]
    [InlineData("""{"reload": "PT1H"}""", "", "'uri': ")]
    public void SettingErrors_NameTheSetting(string settings, string pointer, string hint)
    {
        var error = Assert.Throws<BindingException>(() => Factory().Create(Context(settings)));

        Assert.Equal(pointer, error.Pointer);
        Assert.Contains(hint, error.Reason + " " + error.Hint, StringComparison.Ordinal);
    }

    private S3SnapshotUpdateSourceFactory Factory()
    {
        var client = _server.Client();
        return new S3SnapshotUpdateSourceFactory(() => client);
    }

    private void Put(string key, string content)
    {
        var path = _server.PathOf("features", key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static BindingContext Context(string json)
    {
        using var document = JsonDocument.Parse(json);
        var settings = new Dictionary<string, JsonElement>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            settings[property.Name] = property.Value.Clone();
        }

        return new BindingContext("item_store", settings, BindingContext.PinBaseDirectory(null), secrets: null);
    }
}
