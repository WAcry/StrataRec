using System.Text.Json;
using Confluent.Kafka;
using StrataRec.Artifacts.Model;
using StrataRec.Core.Bindings;
using StrataRec.Features.Local;

namespace StrataRec.Kafka;

/// <summary>Settings of <c>kafka@1</c>.</summary>
public sealed class KafkaUpdateSettings
{
    /// <summary>The topic whose messages are the table's updates; every partition of it is read.</summary>
    public required string Topic { get; init; }

    /// <summary>
    /// The consumer's librdkafka configuration, passed as written, with at least <c>bootstrap.servers</c>. A value
    /// written <c>secret://name</c> is the secret's value, resolved from the host's secret store when the source starts;
    /// a credential (a property whose name has <c>password</c>, <c>secret</c> or <c>passphrase</c> in it, or ends in
    /// <c>key.pem</c>; <c>sasl.oauthbearer.config</c>) takes only such a reference. The source sets <c>enable.auto.commit</c>,
    /// <c>enable.auto.offset.store</c>, <c>enable.partition.eof</c> and <c>auto.offset.reset</c> itself; it joins no
    /// consumer group and commits nothing.
    /// </summary>
    public required Dictionary<string, string> Properties { get; init; }

    /// <summary>
    /// The binding of the snapshot that loads the table first, e.g. <c>{ "source": "s3_snapshot@1", "uri": "s3://…" }</c>:
    /// the topic is then read from the position the snapshot covers. It is loaded once (its <c>reload</c> is not used),
    /// and again when the topic no longer has where the table is. Without it, the topic is read from its start: enough
    /// for a compacted topic whose message key is the table's key and whose every message holds the key's whole record,
    /// since compaction keeps only each key's latest message.
    /// </summary>
    public Dictionary<string, JsonElement>? Snapshot { get; init; }

    /// <summary>
    /// How messages are read: <c>json</c> (the default), a message value in the JSON form of a <c>snapshot_files@1</c>
    /// line, a delete written <c>"deleted": true</c> and a message without a value (a tombstone) skipped; or the name of a
    /// decoder the host registered (<see cref="KafkaRegistration.AddKafka"/>).
    /// </summary>
    public string? Decoder { get; init; }
}

/// <summary>
/// Reads the messages of a <c>kafka@1</c> topic into updates of the table, for a host whose messages are not JSON
/// records (Avro, Protobuf, …). Created for each run of a table's source, with the table's writer, and called on one
/// thread at a time.
/// </summary>
public interface IKafkaMessageDecoder
{
    /// <summary>
    /// Writes the update <paramref name="message"/> holds to the table's writer (a committed record or a delete), or
    /// nothing, to skip the message.
    /// </summary>
    /// <exception cref="FeatureUpdateException">The message cannot be used: the source drops it, naming the message as
    /// the location, and goes on. Any other exception fails the source.</exception>
    void Write(ConsumeResult<byte[]?, byte[]?> message);
}

/// <summary>Factory for <c>kafka@1</c>; register it with <see cref="KafkaRegistration.AddKafka"/>.</summary>
public sealed class KafkaUpdateSourceFactory : BindingFactory<IFeatureUpdateSource, KafkaUpdateSettings>
{
    public const string TypeName = "kafka@1";
    private const string Json = "json";
    private static readonly string[] Owned = ["enable.auto.commit", "enable.auto.offset.store", "enable.partition.eof", "auto.offset.reset"];

    private readonly BindingRegistry _snapshots;
    private readonly IReadOnlyDictionary<string, Func<IFeatureTableWriter, IKafkaMessageDecoder>> _decoders;
    private readonly Func<IReadOnlyList<KeyValuePair<string, string>>, IKafkaReader> _reader;
    private readonly TimeSpan _checkpointEvery;
    private readonly TimeSpan _partitionsEvery;

    /// <param name="snapshots">The update sources a binding's <c>snapshot</c> may name: those of the registry when the
    /// binding is created.</param>
    /// <param name="decoders">The decoders a binding's <c>decoder</c> may name, besides <c>json</c>.</param>
    public KafkaUpdateSourceFactory(BindingRegistry snapshots, IReadOnlyDictionary<string, Func<IFeatureTableWriter, IKafkaMessageDecoder>>? decoders = null)
        : this(snapshots, decoders, static configuration => new ConfluentReader(configuration), TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5))
    {
    }

    internal KafkaUpdateSourceFactory(
        BindingRegistry snapshots, IReadOnlyDictionary<string, Func<IFeatureTableWriter, IKafkaMessageDecoder>>? decoders,
        Func<IReadOnlyList<KeyValuePair<string, string>>, IKafkaReader> reader, TimeSpan checkpointEvery, TimeSpan partitionsEvery)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        _snapshots = snapshots;
        _decoders = decoders ?? new Dictionary<string, Func<IFeatureTableWriter, IKafkaMessageDecoder>>();
        _reader = reader;
        _checkpointEvery = checkpointEvery;
        _partitionsEvery = partitionsEvery;
    }

    public override string Type => TypeName;

    protected override IFeatureUpdateSource Create(KafkaUpdateSettings settings, BindingContext context)
    {
        if (settings.Topic.Length == 0)
        {
            throw new BindingException("/topic", "'topic' must not be empty.", "name the topic whose messages update the table");
        }

        var properties = Properties(settings.Properties, context);
        var snapshot = settings.Snapshot is { } binding ? Snapshot(binding, context) : null;
        Func<IFeatureTableWriter, IKafkaMessageDecoder> decoder;
        if (settings.Decoder is null or Json)
        {
            decoder = static writer => new JsonMessageDecoder(writer);
        }
        else if (!_decoders.TryGetValue(settings.Decoder, out decoder!))
        {
            var known = new List<string>(_decoders.Keys) { Json };
            known.Sort(StringComparer.Ordinal);
            throw new BindingException("/decoder", $"'{settings.Decoder}' is no decoder this host has.", "write one of: " + string.Join(", ", known));
        }

        var reader = _reader;
        async ValueTask<IKafkaReader> Open(CancellationToken cancellationToken)
        {
            var configuration = new List<KeyValuePair<string, string>>(properties.Count);
            foreach (var (name, value, secret) in properties)
            {
                configuration.Add(new(name, secret is null ? value! : (await secret.ResolveAsync(cancellationToken).ConfigureAwait(false)).Reveal()));
            }

            return reader(configuration);
        }

        return new KafkaUpdateSource(settings.Topic, Open, snapshot, decoder, _checkpointEvery, _partitionsEvery);
    }

    private static List<(string Name, string? Value, SecretReference? Secret)> Properties(Dictionary<string, string> given, BindingContext context)
    {
        if (!given.ContainsKey("bootstrap.servers"))
        {
            throw new BindingException("/properties", "'properties' has no 'bootstrap.servers'.", "add \"bootstrap.servers\": \"<host>:<port>,…\", the brokers to start from");
        }

        var names = new List<string>(given.Keys);
        names.Sort(StringComparer.Ordinal);
        var properties = new List<(string, string?, SecretReference?)>(names.Count + Owned.Length + 1);
        foreach (var name in names)
        {
            var pointer = "/properties/" + BindingContext.EscapePointerToken(name);
            if (Array.IndexOf(Owned, name) >= 0)
            {
                throw new BindingException(pointer, $"'{name}' is set by kafka@1.", "drop it: the source reads the partitions it assigns itself, from the table's position");
            }

            var value = given[name];
            if (value.StartsWith(SecretReference.Scheme, StringComparison.Ordinal) || IsCredential(name))
            {
                using var document = JsonDocument.Parse(JsonSerializer.Serialize(value));
                properties.Add((name, null, context.SecretReference(document.RootElement, pointer)));
            }
            else
            {
                properties.Add((name, value, null));
            }
        }

        properties.Add(("enable.auto.commit", "false", null));
        properties.Add(("enable.auto.offset.store", "false", null));
        properties.Add(("enable.partition.eof", "true", null));
        properties.Add(("auto.offset.reset", "error", null));
        if (!given.ContainsKey("group.id"))
        {
            properties.Add(("group.id", "stratarec", null)); // the client needs one; the source joins no group with it
        }

        return properties;
    }

    private static bool IsCredential(string name) =>
        name.Contains("password", StringComparison.Ordinal) || name.Contains("secret", StringComparison.Ordinal) || name.Contains("passphrase", StringComparison.Ordinal)
        || name.EndsWith("key.pem", StringComparison.Ordinal) || name == "sasl.oauthbearer.config";

    private IFeatureUpdateSource Snapshot(Dictionary<string, JsonElement> binding, BindingContext context)
    {
        var types = _snapshots.Types<IFeatureUpdateSource>();
        types.Remove(TypeName);
        var hint = "write \"source\": one of " + string.Join(", ", types);
        if (!binding.TryGetValue("source", out var source) || source.ValueKind != JsonValueKind.String)
        {
            throw new BindingException("/snapshot/source", "'snapshot' names its source in 'source'.", hint);
        }

        var type = source.GetString()!;
        if (type == TypeName || !_snapshots.TryGet<IFeatureUpdateSource>(type, out var factory))
        {
            throw new BindingException("/snapshot/source", $"'{type}' is no snapshot source this host has.", hint);
        }

        var settings = new Dictionary<string, JsonElement>(binding, StringComparer.Ordinal);
        settings.Remove("source");
        try
        {
            return factory.Create(context.Nested(settings));
        }
        catch (BindingException ex)
        {
            throw new BindingException("/snapshot" + ex.Pointer, ex.Reason, ex.Hint, ex) { Confidential = ex.Confidential };
        }
    }

    private sealed class JsonMessageDecoder(IFeatureTableWriter writer) : IKafkaMessageDecoder
    {
        private readonly JsonRecordDecoder _records = new(writer);

        public void Write(ConsumeResult<byte[]?, byte[]?> message)
        {
            if (message.Message.Value is { } value)
            {
                _records.Write(value);
            }
        }
    }
}

/// <summary>Registers what StrataRec.Kafka provides for bindings.</summary>
public static class KafkaRegistration
{
    /// <summary>
    /// Adds <c>kafka@1</c>, whose <c>snapshot</c> may name any update source of <paramref name="registry"/>, added before
    /// or after, and whose <c>decoder</c> may name <c>json</c> or one of <paramref name="decoders"/>.
    /// </summary>
    public static BindingRegistry AddKafka(this BindingRegistry registry, IReadOnlyDictionary<string, Func<IFeatureTableWriter, IKafkaMessageDecoder>>? decoders = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry.Add(new KafkaUpdateSourceFactory(registry, decoders));
    }
}
