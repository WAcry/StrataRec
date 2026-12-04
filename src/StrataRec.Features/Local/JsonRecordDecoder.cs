namespace StrataRec.Features.Local;

/// <summary>
/// Writes records in the JSON form of a <c>snapshot_files@1</c> data line to a table, one at a time, for an update
/// source whose messages are such records: <c>{"key": 10042, "version": 17, "fields": {"i_clk_7d": 12.0}}</c>, or a
/// tombstone, <c>{"key": 10042, "version": 18, "deleted": true}</c> (the whole format is on
/// <see cref="SnapshotFilesUpdateSource"/>).
/// </summary>
/// <remarks>It has one caller at a time, as the writer has.</remarks>
public sealed class JsonRecordDecoder
{
    private readonly JsonLinesSnapshotReader _reader;

    public JsonRecordDecoder(IFeatureTableWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        _reader = new JsonLinesSnapshotReader(writer);
    }

    /// <summary>Writes the record <paramref name="record"/> holds, UTF-8 JSON.</summary>
    /// <exception cref="FeatureUpdateException">The table cannot take the record; nothing of it is committed. Its
    /// <see cref="FeatureUpdateException.Location"/> is empty: the caller knows where the record came from.</exception>
    public void Write(ReadOnlySpan<byte> record) => _reader.Write(record);
}
