using System.Text;
using StrataRec.Core.Columns;
using StrataRec.Core.Memory;
using StrataRec.Core.Types;
using StrataRec.Features.Connectors;
using StrataRec.Features.Runtime;
using StrataRec.UnitTests.Core;

namespace StrataRec.UnitTests.Features;

public sealed class StagingStringTests
{
    private static readonly CompiledFieldBinding[] Fields =
    [
        new("category", 0, ColumnType.String),
        new("title", 1, ColumnType.String),
        new("tags", 2, ColumnType.List(StorageKind.String)),
    ];

    [Fact]
    public void Intern_GivesOneInstancePerDistinctValue_AcrossTheKeysOfACall()
    {
        var staging = new StagingBuffer(Fields, 100, new RequestMemory());
        for (var key = 0; key < 100; key++)
        {
            staging.SetString(0, key, staging.Intern((key % 2 == 0 ? "music" : "sports").AsSpan()));
            staging.SetString(1, key, "title " + key);
            staging.SetStringList(2, key, [staging.InternUtf8("red"u8), staging.InternUtf8(key % 2 == 0 ? "shoe"u8 : "hat"u8)]);
        }

        var category = (StringColumn)staging.Field(0);
        var tags = (ListColumn<string>)staging.Field(2);
        Assert.Equal("music", category.Get(0));
        Assert.Equal("sports", category.Get(1));
        Assert.Same(category.Get(0), category.Get(98));
        Assert.Same(category.Get(1), category.Get(99));
        Assert.Equal(["red", "hat"], tags.Get(99).ToArray());
        Assert.Same(tags.Get(0)[0], tags.Get(99)[0]);
        Assert.Same(tags.Get(0)[1], tags.Get(98)[1]);
        Assert.Equal("title 7", staging.Get(1, 7).AsString());
        Assert.True(staging.HasValue(0, 99) && staging.HasValue(1, 99) && staging.HasValue(2, 99));
    }

    [Fact]
    public void Intern_IsScopedToTheWriter_NotTheProcess()
    {
        var first = new StagingBuffer(Fields, 4, new RequestMemory());
        var second = new StagingBuffer(Fields, 4, new RequestMemory());

        var a = first.Intern("music".AsSpan());
        var b = second.InternUtf8("music"u8);

        Assert.Equal(a, b);
        Assert.NotSame(a, b);
        Assert.Same(a, first.InternUtf8("music"u8));
    }

    [Fact]
    public void Intern_StartsOverForEachCall_WhenACompletedCallsWriterIsBoundToTheNextChunk()
    {
        var memory = new RequestMemory();
        var staging = new StagingBuffer(new StagingArea(Fields, 8192, 4096, memory));
        staging.Bind(0);
        string? seven = null;
        for (var key = 0; key < 4096; key++)
        {
            var value = staging.Intern(("unique-" + key).AsSpan());
            seven ??= key == 7 ? value : null;
            staging.SetString(0, key, value);
        }

        Assert.Same(seven, staging.Intern("unique-7".AsSpan()));
        staging.Bind(1);
        var first = staging.Intern("new-category".AsSpan());
        Assert.Same(first, staging.InternUtf8("new-category"u8));
        Assert.NotSame(seven, staging.Intern("unique-7".AsSpan()));
        memory.Release();
    }

    [Fact]
    public void SetString_KeepsTheConnectorsInstance_AndRefusesNullAndAnotherFieldType()
    {
        var staging = new StagingBuffer(Fields, 4, new RequestMemory());
        var decodedAtLoad = new string("a title".AsSpan());

        staging.SetString(1, 0, decodedAtLoad);

        Assert.Same(decodedAtLoad, ((StringColumn)staging.Field(1)).Get(0));
        Assert.Throws<ArgumentNullException>(() => staging.SetString(0, 1, null!));
        var mismatch = Assert.Throws<InvalidOperationException>(() => staging.SetString(2, 1, "x"));
        Assert.Contains("list<string>", mismatch.Message, StringComparison.Ordinal);
        Assert.False(staging.HasValue(0, 1));
        Assert.False(staging.HasValue(2, 1));
    }

    [Fact]
    public void UTF8_IsDecodedAsEncodingUtf8Does_InvalidBytesAsReplacementCharacters_AndLongValuesToo()
    {
        var staging = new StagingBuffer(Fields, 4, new RequestMemory());
        var longValue = new string('x', 1000) + "é";

        staging.SetString(0, 0, staging.InternUtf8("café"u8));
        staging.SetString(0, 1, staging.InternUtf8([0x61, 0xFF, 0x62]));
        staging.SetString(1, 0, staging.InternUtf8(Encoding.UTF8.GetBytes(longValue)));
        staging.SetString(0, 2, staging.InternUtf8("café"u8));

        var category = (StringColumn)staging.Field(0);
        Assert.Equal("café", category.Get(0));
        Assert.Equal("a�b", category.Get(1));
        Assert.Same(category.Get(0), category.Get(2));
        Assert.Equal(longValue, ((StringColumn)staging.Field(1)).Get(0));
    }

    /// <summary>
    /// The difference, not an absolute count, is checked: the constant part (the writer's table, the tags' list buffer)
    /// is not what this test is about.
    /// </summary>
    [Fact]
    public void ACategoryAndTags_ThroughIntern_AllocateNothingPerKey()
    {
        byte[][] categories = ["music"u8.ToArray(), "sports"u8.ToArray(), "news"u8.ToArray()];
        byte[][] tagValues = ["red"u8.ToArray(), "blue"u8.ToArray(), "shoe"u8.ToArray(), "hat"u8.ToArray(), "sale"u8.ToArray()];
        var pair = new string[2];
        long Written(int keys)
        {
            var memory = new RequestMemory();
            var staging = new StagingBuffer(Fields, keys, memory);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var key = 0; key < keys; key++)
            {
                staging.SetString(0, key, staging.InternUtf8(categories[key % categories.Length]));
                pair[0] = staging.InternUtf8(tagValues[key % tagValues.Length]);
                pair[1] = staging.InternUtf8(tagValues[(key / 7) % tagValues.Length]);
                staging.SetStringList(2, key, pair);
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal("sports", staging.Get(0, keys - 1).AsString());
            memory.Release();
            return allocated;
        }

        Written(5_000);
        Written(50_000);
        long few = long.MaxValue, many = long.MaxValue;
        for (var round = 0; round < 3; round++)
        {
            few = Math.Min(few, Written(5_000));
            many = Math.Min(many, Written(50_000));
        }

        Assert.True(many - few < 1024, $"5,000 keys: {few} B; 50,000 keys: {many} B");
    }

    [Fact]
    public void AStagingAreaGivenBackEarly_ReturnsEveryArrayItRented_TheListsItsChunksMadeIncluded()
    {
        var pool = new LedgerPool();
        var memory = new RequestMemory(pool);
        var area = new StagingArea([.. Fields, new("score", 3, ColumnType.Float64)], keyCount: 5, chunkSize: 2, memory);
        var writer = new StagingBuffer(area);
        for (var chunk = 0; chunk < area.ChunkCount; chunk++)
        {
            writer.Bind(chunk);
            for (var key = 0; key < writer.KeyCount; key++)
            {
                writer.SetString(0, key, "music");
                writer.SetStringList(2, key, ["red", "hat"]);
                writer.GetValues<double>(3).Span[key] = key;
                writer.SetValid(3, key);
            }
        }

        memory.Hold(); // a chunk's connector may still be writing: nothing goes back
        var rented = pool.Out.Length;
        area.ReturnEarly();
        Assert.Equal(rented, pool.Out.Length);
        Assert.Equal(1, memory.Release());

        area.ReturnEarly();
        Assert.Empty(pool.Out);

        memory.Release();
        pool.AssertEveryArrayCameBackOnce();
    }
}
