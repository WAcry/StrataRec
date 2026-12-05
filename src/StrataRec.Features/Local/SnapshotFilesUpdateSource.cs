using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using StrataRec.Artifacts.Json;
using StrataRec.Artifacts.Model;
using StrataRec.Core.Bindings;
using StrataRec.Core.Columns;
using StrataRec.Core.Keys;
using StrataRec.Core.Types;
using StrataRec.Features.Runtime;

namespace StrataRec.Features.Local;

/// <summary>
/// <c>snapshot_files@1</c>: loads a table snapshot from local files, and with <c>reload</c> loads it again
/// periodically, swapping each complete load in whole; a load that fails leaves the previous version in place and
/// throws. The same format kept elsewhere is read through an <see cref="ISnapshotStorage"/> (StrataRec.S3's
/// <c>s3_snapshot@1</c>).
/// </summary>
/// <remarks>
/// <para>The manifest, <c>snapshot.json</c>, names its data files relative to itself and the update-stream position
/// they cover (<see cref="UpdatePosition"/>; omit it for a source without a stream). Publish a snapshot by writing its
/// data files, then replacing the manifest (write and rename).</para>
/// <code>
/// { "format": "jsonl", "position": { "0": 1200, "1": 980 }, "files": ["part-0000.jsonl", "part-0001.jsonl"] }
/// </code>
/// <para>Data files are JSON Lines. <c>key</c> has each part as its type says (an int64 part a JSON integer, a string
/// part a JSON string): the value for a one-part key, an array of exactly that many in the entity's declared order
/// otherwise. <c>version</c> is a JSON integer (int64). <c>fields</c> uses physical field names, <c>null</c> is
/// missing, an absent field keeps the earlier value, and floats also accept <c>"NaN"</c>, <c>"Infinity"</c> and
/// <c>"-Infinity"</c>.</para>
/// <code>
/// {"key": 10042, "version": 17, "fields": {"i_clk_7d": 12.0, "i_emb_v3": [0.1, 0.2], "i_age_h": null}}
/// {"key": [10042, "US"], "version": 3, "deleted": true}
/// </code>
/// </remarks>
public sealed class SnapshotFilesUpdateSource : IFeatureUpdateSource
{
    public const string Type = "snapshot_files@1";

    /// <summary>The manifest's name inside a snapshot directory.</summary>
    public const string ManifestFileName = "snapshot.json";

    /// <summary>A <c>snapshot_files@1</c> source of the manifest at <paramref name="manifestPath"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reload"/> is not positive, or longer than 49 days.</exception>
    public SnapshotFilesUpdateSource(string manifestPath, TimeSpan? reload = null)
        : this(Type, new LocalSnapshotStorage(manifestPath), reload)
    {
    }

    /// <summary>A source of type <paramref name="sourceType"/> that reads the snapshot from <paramref name="storage"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reload"/> is not positive, or longer than 49 days.</exception>
    public SnapshotFilesUpdateSource(string sourceType, ISnapshotStorage storage, TimeSpan? reload = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceType);
        ArgumentNullException.ThrowIfNull(storage);
        if (reload is { } period && (period <= TimeSpan.Zero || period > MaxReload))
        {
            throw new ArgumentOutOfRangeException(nameof(reload), reload, "The reload period must be positive and at most 49 days, the longest wait a timer takes.");
        }

        SourceType = sourceType;
        Storage = storage;
        Reload = reload;
    }

    public string SourceType { get; }

    /// <summary>Where the snapshot is read from; for <c>snapshot_files@1</c>, the manifest's absolute path is fixed when the
    /// source is created.</summary>
    public ISnapshotStorage Storage { get; }

    /// <summary>How often to look for a new snapshot; null to load once.</summary>
    public TimeSpan? Reload { get; }

    public async Task RunAsync(UpdatePosition from, IFeatureTableWriter writer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(writer);
        byte[]? loaded = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifest = await SnapshotManifest.ReadAsync(Storage, cancellationToken).ConfigureAwait(false);

            var unchanged = loaded is not null
                ? manifest.Digest.AsSpan().SequenceEqual(loaded)
                : !from.IsEmpty && manifest.Position.Equals(from);
            if (!unchanged)
            {
                await LoadAsync(manifest, writer, cancellationToken).ConfigureAwait(false);
            }

            loaded = manifest.Digest;
            if (Reload is not { } period)
            {
                return;
            }

            await Task.Delay(period, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Loads the current snapshot once, as one reload of the table, and returns the position it covers.</summary>
    public async Task<UpdatePosition> LoadAsync(IFeatureTableWriter writer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        cancellationToken.ThrowIfCancellationRequested();
        var manifest = await SnapshotManifest.ReadAsync(Storage, cancellationToken).ConfigureAwait(false);
        await LoadAsync(manifest, writer, cancellationToken).ConfigureAwait(false);
        return manifest.Position;
    }

    /// <summary>
    /// The reload period <paramref name="value"/>, an ISO 8601 duration from a binding's <c>reload</c>, for a source of
    /// this format kept elsewhere.
    /// </summary>
    /// <exception cref="BindingException">It is not a duration, not positive, or longer than <c>P49D</c>.</exception>
    public static TimeSpan ParseReload(string value)
    {
        const string Hint = "write an ISO 8601 duration such as \"PT1H\" (1 hour), \"PT15M\" or \"P1D\"";
        TimeSpan period;
        try
        {
            period = XmlConvert.ToTimeSpan(value);
        }
        catch (FormatException)
        {
            throw new BindingException("/reload", $"'{value}' is not an ISO 8601 duration.", Hint);
        }
        catch (OverflowException)
        {
            period = TimeSpan.MaxValue;
        }

        if (period <= TimeSpan.Zero)
        {
            throw new BindingException("/reload", $"'reload' must be positive, got '{value}'.", Hint);
        }

        if (period > MaxReload)
        {
            // Task.Delay waits at most uint.MaxValue - 1 ms (49.7 days); a longer period would fail after the first load.
            throw new BindingException("/reload", $"'reload' must be at most P49D, the longest wait a timer takes, got '{value}'.",
                "write \"P49D\" or less: a reload that finds the same manifest loads nothing, so checking more often costs little");
        }

        return period;
    }

    private static readonly TimeSpan MaxReload = TimeSpan.FromDays(49);

    /// <remarks>
    /// Cancellation is checked before the reload starts, before every file and right before the swap: a cancelled load
    /// aborts its reload and never publishes, however small the snapshot, so the table keeps its version and its
    /// position.
    /// </remarks>
    private async Task LoadAsync(SnapshotManifest manifest, IFeatureTableWriter writer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reader = new JsonLinesSnapshotReader(writer);
        writer.BeginReload();
        try
        {
            for (var i = 0; i < manifest.Files.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = manifest.Files[i];
                Stream stream;
                try
                {
                    stream = await Storage.OpenAsync(file, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    throw new FeatureUpdateException(file, string.Empty, $"Cannot read the data file: {ex.Message}",
                        "the manifest names a file that is missing; publish the data files before the manifest", ex);
                }

                try
                {
                    await reader.LoadAsync(stream, file, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await Close(stream, file, cancellationToken, quietly: true).ConfigureAwait(false);
                    throw;
                }

                await Close(stream, file, cancellationToken, quietly: false).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            writer.CompleteReload(manifest.Position);
        }
        catch
        {
            writer.AbortReload();
            throw;
        }
        finally
        {
            reader.Dispose();
        }
    }

    /// <param name="quietly">Reading already failed: that error is the one reported.</param>
    private static async ValueTask Close(Stream stream, string file, CancellationToken cancellationToken, bool quietly)
    {
        try
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (quietly || ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (!quietly)
            {
                throw new FeatureUpdateException(file, string.Empty, $"Cannot close the data file: {ex.Message}",
                    "the storage failed after the file was read; the table keeps its version", ex);
            }
        }
    }
}

/// <summary>
/// Where the files of a snapshot in the format of <c>snapshot_files@1</c> are kept: the manifest, and the data files it
/// names relative to itself. <see cref="SnapshotFilesUpdateSource"/> reads one; StrataRec.S3 implements it over a
/// bucket, a host over any other storage.
/// </summary>
/// <remarks>A failure to read is any exception but cancellation; the source reports it as a
/// <see cref="FeatureUpdateException"/> naming the location.</remarks>
public interface ISnapshotStorage
{
    /// <summary>The manifest's location, as messages name it.</summary>
    string ManifestLocation { get; }

    /// <summary>Reads the manifest whole.</summary>
    Task<byte[]> ReadManifestAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Where the data file the manifest names <paramref name="file"/> is, as messages name it and
    /// <see cref="OpenAsync"/> takes it.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="file"/> cannot name a data file here; the message says why.</exception>
    string Locate(string file);

    /// <summary>Opens the data file at <paramref name="location"/> (from <see cref="Locate"/>) to read it from its start.</summary>
    Task<Stream> OpenAsync(string location, CancellationToken cancellationToken);
}

/// <summary>Settings of <c>snapshot_files@1</c>.</summary>
public sealed class SnapshotFilesSettings
{
    /// <summary>
    /// The snapshot directory (holding <c>snapshot.json</c>) or the manifest itself: a path relative to the configuration
    /// directory, an absolute path, or a <c>file://</c> URI.
    /// </summary>
    public required LocalFile Uri { get; init; }

    /// <summary>
    /// How often to look for a new snapshot, as an ISO 8601 duration such as <c>PT1H</c>, at most <c>P49D</c>; without it,
    /// the snapshot is loaded once.
    /// </summary>
    public string? Reload { get; init; }
}

/// <summary>Factory for <c>snapshot_files@1</c>.</summary>
public sealed class SnapshotFilesUpdateSourceFactory : BindingFactory<IFeatureUpdateSource, SnapshotFilesSettings>
{
    public override string Type => SnapshotFilesUpdateSource.Type;

    /// <summary>
    /// The manifest's path is fixed now, absolute (the <c>uri</c> is resolved against the pinned base directory when the
    /// settings are bound), so a malformed <c>uri</c> is a configuration error that <c>validate</c>, which reads no
    /// snapshot file, finds.
    /// </summary>
    protected override IFeatureUpdateSource Create(SnapshotFilesSettings settings, BindingContext context)
    {
        var path = settings.Uri.Path;
        var manifest = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? path : Path.Combine(path, SnapshotFilesUpdateSource.ManifestFileName);
        return new SnapshotFilesUpdateSource(manifest, settings.Reload is { } reload ? SnapshotFilesUpdateSource.ParseReload(reload) : null);
    }
}

internal sealed class LocalSnapshotStorage : ISnapshotStorage
{
    private readonly string _directory;

    public LocalSnapshotStorage(string manifestPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(manifestPath);
        ManifestLocation = Path.GetFullPath(manifestPath);
        _directory = Path.GetDirectoryName(ManifestLocation) ?? ".";
    }

    public string ManifestLocation { get; }

    public Task<byte[]> ReadManifestAsync(CancellationToken cancellationToken) => File.ReadAllBytesAsync(ManifestLocation, cancellationToken);

    public string Locate(string file) => Path.IsPathRooted(file) ? file : Path.GetFullPath(Path.Combine(_directory, file));

    public Task<Stream> OpenAsync(string location, CancellationToken cancellationToken) =>
        Task.FromResult<Stream>(new FileStream(location, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.SequentialScan));
}

internal sealed class SnapshotManifest
{
    private SnapshotManifest(UpdatePosition position, string[] files, byte[] digest)
    {
        Position = position;
        Files = files;
        Digest = digest;
    }

    public UpdatePosition Position { get; }

    /// <summary>The data files, located (<see cref="ISnapshotStorage.Locate"/>).</summary>
    public string[] Files { get; }

    public byte[] Digest { get; }

    public static async Task<SnapshotManifest> ReadAsync(ISnapshotStorage storage, CancellationToken cancellationToken)
    {
        var path = storage.ManifestLocation;
        byte[] bytes;
        try
        {
            bytes = await storage.ReadManifestAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new FeatureUpdateException(path, string.Empty, $"Cannot read the snapshot manifest: {ex.Message}",
                "the snapshot directory must contain snapshot.json; a snapshot job writes it after the data files", ex);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes);
        }
        catch (JsonException ex)
        {
            throw new FeatureUpdateException(path, string.Empty, $"The manifest is not valid JSON: {ex.Message}", null, ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new FeatureUpdateException(path, string.Empty, "The manifest must be a JSON object.",
                    "write {\"files\": [\"part-0000.jsonl\"], \"position\": {\"0\": 1200}}");
            }

            var position = UpdatePosition.Empty;
            string[]? files = null;
            foreach (var member in root.EnumerateObject())
            {
                switch (member.Name)
                {
                    case "format":
                        if (member.Value.ValueKind != JsonValueKind.String || member.Value.GetString() != "jsonl")
                        {
                            throw new FeatureUpdateException(path, "/format", $"Unsupported snapshot format {member.Value.GetRawText()}.",
                                "the snapshot sources read \"jsonl\" (JSON Lines) snapshots");
                        }

                        break;
                    case "position":
                        try
                        {
                            position = UpdatePosition.FromJson(member.Value, "/position");
                        }
                        catch (FormatException ex)
                        {
                            var colon = ex.Message.IndexOf(": ", StringComparison.Ordinal);
                            throw new FeatureUpdateException(path, ex.Message[..colon], ex.Message[(colon + 2)..],
                                "position maps each partition number to the offset of the first update the snapshot does not include");
                        }

                        break;
                    case "files":
                        files = ReadFiles(member.Value, path, storage);
                        break;
                    default:
                        throw new FeatureUpdateException(path, "/" + JsonPointer.Escape(member.Name), $"Unknown manifest member '{member.Name}'.",
                            "a snapshot manifest has 'files', and optionally 'position' and 'format'");
                }
            }

            if (files is null)
            {
                throw new FeatureUpdateException(path, string.Empty, "The manifest has no 'files'.",
                    "list the data files, relative to the manifest: \"files\": [\"part-0000.jsonl\"]");
            }

            return new SnapshotManifest(position, files, SHA256.HashData(bytes));
        }
    }

    private static string[] ReadFiles(JsonElement value, string path, ISnapshotStorage storage)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new FeatureUpdateException(path, "/files", "files must be an array of paths.", "\"files\": [\"part-0000.jsonl\"]");
        }

        var files = new string[value.GetArrayLength()];
        var i = 0;
        foreach (var item in value.EnumerateArray())
        {
            var pointer = "/files/" + i.ToString(CultureInfo.InvariantCulture);
            var name = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (string.IsNullOrEmpty(name))
            {
                throw new FeatureUpdateException(path, pointer, "Each file is a non-empty path string.", "paths are relative to the manifest's directory");
            }

            try
            {
                files[i++] = storage.Locate(name);
            }
            catch (ArgumentException ex)
            {
                throw new FeatureUpdateException(path, pointer, ex.Message, "paths are relative to the manifest's directory");
            }
        }

        return files;
    }
}

internal sealed class JsonLinesSnapshotReader : IDisposable
{
    private const int CancellationCheckLines = 4096;
    private static readonly JsonReaderOptions Strict = new() { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false };

    private readonly IFeatureTableWriter _writer;
    private readonly LocalTableSchema _schema;
    private readonly byte[][] _names;
    private readonly bool[] _seen;
    private byte[] _buffer = [];
    private char[] _chars = new char[256];
    private char[] _key = new char[64];
    private readonly EntityKey[] _parts;
    private readonly StringDedup _keyStrings = new();
    private string? _path; // null for a record that is no line of a file
    private long _line;
    private int _cursor;

    public JsonLinesSnapshotReader(IFeatureTableWriter writer)
    {
        _writer = writer;
        _schema = writer.Schema;
        _names = new byte[_schema.FieldCount][];
        for (var i = 0; i < _names.Length; i++)
        {
            _names[i] = System.Text.Encoding.UTF8.GetBytes(_schema.Fields[i].Name);
        }

        _seen = new bool[_schema.FieldCount];
        _parts = new EntityKey[_schema.Key.PartCount];
    }

    /// <summary>Reads <paramref name="stream"/> to its end.</summary>
    public async Task LoadAsync(Stream stream, string path, CancellationToken cancellationToken)
    {
        if (_buffer.Length == 0)
        {
            _buffer = ArrayPool<byte>.Shared.Rent(1 << 16);
        }

        long line = 0;
        var start = 0;
        var end = 0;
        var eof = false;
        while (true)
        {
            var newline = _buffer.AsSpan(start, end - start).IndexOf((byte)'\n');
            if (newline < 0)
            {
                if (eof)
                {
                    if (end > start)
                    {
                        Line(_buffer.AsSpan(start, end - start), path, ++line);
                    }

                    return;
                }

                if (start > 0)
                {
                    _buffer.AsSpan(start, end - start).CopyTo(_buffer);
                    end -= start;
                    start = 0;
                }

                if (end == _buffer.Length)
                {
                    var grown = ArrayPool<byte>.Shared.Rent(_buffer.Length * 2);
                    _buffer.AsSpan(0, end).CopyTo(grown);
                    ArrayPool<byte>.Shared.Return(_buffer);
                    _buffer = grown;
                }

                int read;
                try
                {
                    read = await stream.ReadAsync(_buffer.AsMemory(end, _buffer.Length - end), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    throw new FeatureUpdateException(path + ":" + (line + 1).ToString(CultureInfo.InvariantCulture), string.Empty,
                        $"Cannot read the data file after line {line.ToString(CultureInfo.InvariantCulture)}: {ex.Message}",
                        "the storage failed while the file was read; the table keeps its version", ex);
                }

                eof = read == 0;
                end += read;
                continue;
            }

            Line(_buffer.AsSpan(start, newline), path, ++line);
            start += newline + 1;
            if (line % CancellationCheckLines == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    public void Dispose()
    {
        if (_buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = Array.Empty<byte>();
        }
    }

    private void Line(ReadOnlySpan<byte> line, string path, long number)
    {
        if (number == 1 && line.StartsWith("\uFEFF"u8))
        {
            line = line[3..]; // UTF-8 byte order mark
        }

        if (!line.IsEmpty && line[^1] == (byte)'\r')
        {
            line = line[..^1];
        }

        if (line.Trim(" \t"u8).IsEmpty)
        {
            return;
        }

        _path = path;
        _line = number;
        Parse(line);
    }

    /// <summary>Writes one record that is no line of a file: errors have no location.</summary>
    public void Write(ReadOnlySpan<byte> record)
    {
        _path = null;
        Parse(record);
    }

    private void Parse(ReadOnlySpan<byte> record)
    {
        try
        {
            Record(record);
        }
        catch (JsonException ex)
        {
            throw Error(string.Empty, $"Invalid JSON at byte {ex.BytePositionInLine?.ToString(CultureInfo.InvariantCulture) ?? "?"}: {ex.Message}",
                "a record is one JSON object: {\"key\": …, \"version\": …, \"fields\": {…}}");
        }
        catch (InvalidOperationException ex) when (ex is not LocalTableFullException && NotText(record)) // the table's fault, not the record's
        {
            throw Error(string.Empty, "A string or a member name is not UTF-8 text: it has an invalid byte sequence, or escapes half of a surrogate pair.",
                "write the record's text in UTF-8");
        }
    }

    /// <summary>Whether a string or member name of the record cannot be decoded, as the reader then throws.</summary>
    private static bool NotText(ReadOnlySpan<byte> record)
    {
        var reader = new Utf8JsonReader(record, Strict);
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName)
                {
                    reader.GetString();
                }
            }
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        catch (JsonException)
        {
        }

        return false;
    }

    private void Record(ReadOnlySpan<byte> line)
    {
        var reader = new Utf8JsonReader(line, Strict);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw Error(string.Empty, "A record must be a JSON object.", "write {\"key\": …, \"version\": …, \"fields\": {…}}");
        }

        var hasKey = false;
        long intKey = 0;
        var keyLength = 0;
        long? version = null;
        bool? deleted = null;
        var fieldsStart = -1;
        var fieldsEnd = -1;
        var builder = default(RecordBuilder);
        var begun = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("key"u8))
            {
                Once(hasKey, "/key");
                reader.Read();
                hasKey = true;
                if (_schema.Key.PartCount > 1)
                {
                    KeyParts(ref reader);
                }
                else if (_schema.KeyType == EntityKeyType.Int64)
                {
                    if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out intKey))
                    {
                        throw Error("/key", $"The key must be an int64 number, got {Raw(ref reader)}.",
                            $"table {_schema.Source}/{_schema.Entity} is keyed by int64: write the key as a JSON number");
                    }
                }
                else
                {
                    if (reader.TokenType != JsonTokenType.String)
                    {
                        throw Error("/key", $"The key must be a string, got {Raw(ref reader)}.",
                            $"table {_schema.Source}/{_schema.Entity} is keyed by string: write the key as a JSON string");
                    }

                    keyLength = CopyString(ref reader, ref _key);
                }
            }
            else if (reader.ValueTextEquals("version"u8))
            {
                Once(version.HasValue, "/version");
                reader.Read();
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out var v))
                {
                    throw Error("/version", $"The version must be an int64 number, got {Raw(ref reader)}.",
                        "use the update's event version (e.g. its source timestamp or sequence number)");
                }

                version = v;
            }
            else if (reader.ValueTextEquals("deleted"u8))
            {
                Once(deleted.HasValue, "/deleted");
                reader.Read();
                if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                {
                    throw Error("/deleted", $"deleted must be true or false, got {Raw(ref reader)}.",
                        "write \"deleted\": true for a tombstone, or leave it out");
                }

                deleted = reader.TokenType == JsonTokenType.True;
            }
            else if (reader.ValueTextEquals("fields"u8))
            {
                Once(fieldsStart >= 0, "/fields");
                reader.Read();
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    throw Error("/fields", $"fields must be an object of field values, got {Raw(ref reader)}.",
                        "write \"fields\": {\"<field>\": <value>, …} with the store's field names");
                }

                fieldsStart = (int)reader.TokenStartIndex;
                if (hasKey && version is { } known && deleted != true)
                {
                    // The usual order (key and version first): decode the fields in this pass instead of tokenizing them twice.
                    builder = Begin(intKey, keyLength, known);
                    begun = true;
                    Fields(ref reader, builder);
                }
                else
                {
                    reader.Skip();
                    fieldsEnd = (int)reader.BytesConsumed;
                }
            }
            else
            {
                throw Error("/" + Escape(reader.GetString()!), $"Unknown member '{reader.GetString()}'.",
                    "a record has 'key', 'version', 'fields' and, for a tombstone, \"deleted\": true");
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject || reader.CurrentDepth != 0 || reader.Read())
        {
            throw Error(string.Empty, "The record is not one complete JSON object.", "write one JSON object per record");
        }

        if (!hasKey)
        {
            throw Error(string.Empty, "The record has no 'key'.", "every record names its entity: \"key\": 10042");
        }

        if (version is not { } recordVersion)
        {
            throw Error(string.Empty, "The record has no 'version'.", "every record carries its event version: \"version\": 17");
        }

        if (deleted == true)
        {
            if (fieldsStart >= 0)
            {
                throw Error("/fields", "A tombstone (\"deleted\": true) has no fields.", "drop 'fields', or drop 'deleted' to write values");
            }

            _ = _schema.Key.PartCount > 1 ? _writer.Delete(_parts, recordVersion)
                : _schema.KeyType == EntityKeyType.Int64 ? _writer.Delete(intKey, recordVersion)
                : _writer.Delete(_key.AsSpan(0, keyLength), recordVersion);
            return;
        }

        if (!begun)
        {
            builder = Begin(intKey, keyLength, recordVersion);
            if (fieldsStart >= 0)
            {
                var fields = new Utf8JsonReader(line[fieldsStart..fieldsEnd], Strict);
                fields.Read(); // the object's start; the first pass checked the shape
                Fields(ref fields, builder);
            }
        }

        builder.Commit();
    }

    private RecordBuilder Begin(long intKey, int keyLength, long version) =>
        _schema.Key.PartCount > 1 ? _writer.Begin(_parts, version)
        : _schema.KeyType == EntityKeyType.Int64 ? _writer.Begin(intKey, version)
        : _writer.Begin(_key.AsSpan(0, keyLength), version);

    private void KeyParts(ref Utf8JsonReader reader)
    {
        var layout = _schema.Key;
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw Error("/key", $"The key must be an array of its {layout.PartCount} parts, got {Raw(ref reader)}.", KeyHint());
        }

        var p = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (p == layout.PartCount)
            {
                throw Error("/key", $"The key has more than {layout.PartCount} parts.", KeyHint());
            }

            if (layout[p].Type == EntityKeyType.Int64)
            {
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out var value))
                {
                    throw Error("/key/" + p.ToString(CultureInfo.InvariantCulture),
                        $"Key part {p} ({layout[p].Reference}) must be an int64 number, got {Raw(ref reader)}.", KeyHint());
                }

                _parts[p] = EntityKey.FromInt64(value);
            }
            else
            {
                if (reader.TokenType != JsonTokenType.String)
                {
                    throw Error("/key/" + p.ToString(CultureInfo.InvariantCulture),
                        $"Key part {p} ({layout[p].Reference}) must be a string, got {Raw(ref reader)}.", KeyHint());
                }

                var length = CopyString(ref reader, ref _key);
                _parts[p] = EntityKey.FromString(_keyStrings.Intern(_key.AsSpan(0, length)));
            }

            p++;
        }

        if (p != layout.PartCount)
        {
            throw Error("/key", $"The key has {p} part(s); the table is keyed by {layout.PartCount}.", KeyHint());
        }
    }

    private string KeyHint() =>
        $"table {_schema.Source}/{_schema.Entity} is keyed by {_schema.Key.TypeText}: write the key as {_schema.KeyHint()}";

    /// <summary>Decodes a fields object; <paramref name="reader"/> is on its start and is left on its end.</summary>
    private void Fields(ref Utf8JsonReader reader, RecordBuilder builder)
    {
        Array.Clear(_seen);
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var field = Match(ref reader);
            reader.Read();
            if (field < 0)
            {
                reader.Skip();
                continue;
            }

            if (_seen[field])
            {
                throw Error(Pointer(field), $"Field '{_schema.Fields[field].Name}' appears twice.", "write each field once per record");
            }

            _seen[field] = true;
            if (reader.TokenType == JsonTokenType.Null)
            {
                builder.SetMissing(field);
                continue;
            }

            Value(ref reader, field, builder);
        }
    }

    /// <summary>Lines usually list fields in the same order, so the field after the last match is tried
    /// first.</summary>
    private int Match(ref Utf8JsonReader reader)
    {
        var count = _names.Length;
        for (var i = 0; i < count; i++)
        {
            var candidate = _cursor + i < count ? _cursor + i : _cursor + i - count;
            if (reader.ValueTextEquals(_names[candidate]))
            {
                _cursor = candidate + 1 < count ? candidate + 1 : 0;
                return candidate;
            }
        }

        return -1;
    }

    private void Value(ref Utf8JsonReader reader, int field, RecordBuilder builder)
    {
        var type = _schema.Fields[field].Type;
        switch (type.Kind)
        {
            case StorageKind.Bool:
                if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                {
                    throw Mismatch(ref reader, field, -1, type);
                }

                builder.SetBool(field, reader.TokenType == JsonTokenType.True);
                break;
            case StorageKind.Int32:
                builder.SetInt32(field, Int32(ref reader, field, -1, type));
                break;
            case StorageKind.Int64:
                builder.SetInt64(field, Int64(ref reader, field, -1, type));
                break;
            case StorageKind.Float32:
                builder.SetFloat32(field, Float32(ref reader, field, -1, type));
                break;
            case StorageKind.Float64:
                builder.SetFloat64(field, Float64(ref reader, field, -1, type));
                break;
            case StorageKind.String:
                if (reader.TokenType != JsonTokenType.String)
                {
                    throw Mismatch(ref reader, field, -1, type);
                }

                builder.SetString(field, Chars(ref reader));
                break;
            case StorageKind.List:
            {
                if (reader.TokenType != JsonTokenType.StartArray)
                {
                    throw Mismatch(ref reader, field, -1, type);
                }

                builder.StartList(field);
                var element = type.ElementType;
                var n = 0;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    switch (element.Kind)
                    {
                        case StorageKind.Bool:
                            if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                            {
                                throw Mismatch(ref reader, field, n, element);
                            }

                            builder.AddBoolItem(field, reader.TokenType == JsonTokenType.True);
                            break;
                        case StorageKind.Int32: builder.AddInt32Item(field, Int32(ref reader, field, n, element)); break;
                        case StorageKind.Int64: builder.AddInt64Item(field, Int64(ref reader, field, n, element)); break;
                        case StorageKind.Float32: builder.AddFloat32Item(field, Float32(ref reader, field, n, element)); break;
                        case StorageKind.Float64: builder.AddFloat64Item(field, Float64(ref reader, field, n, element)); break;
                        default:
                            if (reader.TokenType != JsonTokenType.String)
                            {
                                throw Error(Pointer(field, n), $"A list<string> item must be a string, got {Raw(ref reader)}.", "list items cannot be null");
                            }

                            builder.AddStringItem(field, Chars(ref reader));
                            break;
                    }

                    n++;
                }

                // A list of another length is data the type cannot hold, a load error at the line, rather than a record
                // every read would replace.
                if (!ColumnValues.FitsLength(n, type))
                {
                    throw Error(Pointer(field), $"Expected {type.FixedLength} elements for {type}, got {n}.",
                        $"write exactly {type.FixedLength} elements, or declare the feature as {ColumnType.List(type.Element)} for lists of any length");
                }

                break;
            }

            default:
                throw new InvalidOperationException($"Unsupported field type {type}.");
        }
    }

    private int Int32(ref Utf8JsonReader reader, int field, int element, ColumnType type)
    {
        if (reader.TokenType != JsonTokenType.Number)
        {
            throw Mismatch(ref reader, field, element, type);
        }

        if (!reader.TryGetInt32(out var value))
        {
            throw Error(Pointer(field, element), $"{Raw(ref reader)} is not an int32 in [{int.MinValue}, {int.MaxValue}].",
                "fix the data, or declare the feature with an int64 type");
        }

        return value;
    }

    private long Int64(ref Utf8JsonReader reader, int field, int element, ColumnType type)
    {
        if (reader.TokenType != JsonTokenType.Number)
        {
            throw Mismatch(ref reader, field, element, type);
        }

        if (!reader.TryGetInt64(out var value))
        {
            throw Error(Pointer(field, element), $"{Raw(ref reader)} is not an int64.", "integers are written without a fraction or exponent, within the int64 range");
        }

        return value;
    }

    private float Float32(ref Utf8JsonReader reader, int field, int element, ColumnType type)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return (float)NonFinite(ref reader, field, element, type);
        }

        if (reader.TokenType != JsonTokenType.Number)
        {
            throw Mismatch(ref reader, field, element, type);
        }

        // A number beyond the float32 range reads as ±∞; the read path then replaces it like any non-finite value.
        if (!reader.TryGetSingle(out var value))
        {
            throw Error(Pointer(field, element), $"{Raw(ref reader)} is not a float32 number.", "write a JSON number");
        }

        return value;
    }

    private double Float64(ref Utf8JsonReader reader, int field, int element, ColumnType type)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return NonFinite(ref reader, field, element, type);
        }

        if (reader.TokenType != JsonTokenType.Number)
        {
            throw Mismatch(ref reader, field, element, type);
        }

        if (!reader.TryGetDouble(out var value))
        {
            throw Error(Pointer(field, element), $"{Raw(ref reader)} is not a float64 number.", "write a JSON number");
        }

        return value;
    }

    private double NonFinite(ref Utf8JsonReader reader, int field, int element, ColumnType type)
    {
        if (reader.ValueTextEquals("NaN"u8))
        {
            return double.NaN;
        }

        if (reader.ValueTextEquals("Infinity"u8))
        {
            return double.PositiveInfinity;
        }

        if (reader.ValueTextEquals("-Infinity"u8))
        {
            return double.NegativeInfinity;
        }

        throw Error(Pointer(field, element), $"Expected a {type} number, got {Raw(ref reader)}.",
            "the only strings a float field accepts are \"NaN\", \"Infinity\" and \"-Infinity\"");
    }

    /// <summary>The current string token's chars, decoded into the reused buffer (valid until the next decode).</summary>
    private ReadOnlySpan<char> Chars(ref Utf8JsonReader reader)
    {
        // Decode first, then take the span: CopyString may replace _chars, and a span taken from the field before the
        // call would point into the old, smaller buffer.
        var length = CopyString(ref reader, ref _chars);
        return _chars.AsSpan(0, length);
    }

    private static int CopyString(ref Utf8JsonReader reader, ref char[] buffer)
    {
        // The unescaped value has at most as many chars as its escaped UTF-8 form has bytes.
        var bound = reader.HasValueSequence ? checked((int)reader.ValueSequence.Length) : reader.ValueSpan.Length;
        if (bound > buffer.Length)
        {
            buffer = new char[Math.Max(bound, buffer.Length * 2)];
        }

        return reader.CopyString(buffer);
    }

    private void Once(bool seen, string pointer)
    {
        if (seen)
        {
            throw Error(pointer, $"'{pointer[1..]}' appears twice.", "write each member once per record");
        }
    }

    private FeatureUpdateException Mismatch(ref Utf8JsonReader reader, int field, int element, ColumnType type) =>
        Error(Pointer(field, element), $"Expected a value of type {type}, got {Raw(ref reader)}.",
            element < 0 ? $"write a {type} value, or null for no value" : $"write a {type} value");

    private FeatureUpdateException Error(string pointer, string message, string? hint = null) =>
        new(_path is null ? string.Empty : _path + ":" + _line.ToString(CultureInfo.InvariantCulture), pointer, message, hint);

    private string Pointer(int field, int element = -1) =>
        "/fields/" + Escape(_schema.Fields[field].Name) + (element < 0 ? string.Empty : "/" + element.ToString(CultureInfo.InvariantCulture));

    private static string Raw(ref Utf8JsonReader reader)
    {
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            return reader.TokenType == JsonTokenType.StartObject ? "an object" : "an array";
        }

        var span = reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan.ToArray();
        var text = System.Text.Encoding.UTF8.GetString(span, 0, Math.Min(span.Length, 64));
        return reader.TokenType == JsonTokenType.String ? "\"" + text + "\"" : text;
    }

    private static string Escape(string token) => token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
