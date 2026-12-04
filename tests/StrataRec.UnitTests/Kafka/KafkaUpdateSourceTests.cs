using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using StrataRec.Core.Bindings;
using StrataRec.Core.Keys;
using StrataRec.Features.Local;
using StrataRec.Kafka;
using static StrataRec.UnitTests.Features.Local.LocalTableTestSupport;

namespace StrataRec.UnitTests.Kafka;

public sealed class KafkaUpdateSourceTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly string _snapshot = Directory.CreateTempSubdirectory("stratarec-kafka-").FullName;
    private readonly FakeTopic _topic = new(2);

    public void Dispose() => Directory.Delete(_snapshot, recursive: true);

    [Fact]
    public async Task WithoutASnapshot_TheTopicLoadsFromItsStartToWhereItEnded_ThenKeepsTheTableUpdated()
    {
        _topic.Append(0, Record(1, 1, 1.0), Record(2, 1, 2.0));
        _topic.Append(1, Record(3, 1, 3.0));
        var table = Table();

        await using var run = Run(Source(), table);
        await table.WhenLoaded.WaitAsync(Wait, Ct);

        Assert.Equal(Position(2, 1), table.Position);
        Assert.Equal((1.0, 2.0, 3.0), (Score(table, 1), Score(table, 2), Score(table, 3)));
        Assert.Equal([[0L, 0L]], _topic.Assigned);
        var configuration = Assert.Single(_topic.Configurations);
        Assert.Equal(
            ["auto.offset.reset=error", "bootstrap.servers=kafka:9092", "enable.auto.commit=false", "enable.auto.offset.store=false",
                "enable.partition.eof=true", "group.id=stratarec"],
            configuration.Select(p => p.Key + "=" + p.Value).Order(StringComparer.Ordinal));

        await _topic.AppendAndWaitAsync(1, Record(1, 2, 10.0));

        Assert.Equal(10.0, Score(table, 1));
        Assert.Equal(Position(2, 2), table.Position);
        Assert.Equal(1, table.Completions - 1); // one checkpoint after the load
    }

    [Fact]
    public async Task WithASnapshot_TheTopicIsReadFromThePositionItCovers_IntoTheSameReload()
    {
        Snapshot("""{"0": 1, "1": 0}""", Record(1, 1, 1.0), Record(2, 1, 2.0));
        _topic.Append(0, Record(1, 1, -1.0), Record(1, 5, 5.0));
        _topic.Append(1, Record(3, 1, 3.0));
        var table = Table();

        await using var run = Run(Source(Snapshotted(reload: true)), table);
        await table.WhenLoaded.WaitAsync(Wait, Ct);

        Assert.Equal([[1L, 0L]], _topic.Assigned);
        Assert.Equal((5.0, 2.0, 3.0), (Score(table, 1), Score(table, 2), Score(table, 3)));
        Assert.Equal(Position(2, 1), table.Position);
        Assert.Equal(1, table.Completions);
    }

    [Fact]
    public async Task RunFromAPosition_ReadsOnFromIt_WithoutTheSnapshot()
    {
        _topic.Append(0, Record(1, 1, -1.0), Record(1, 2, 2.0));
        var table = Table();

        await using var run = Run(Source(Snapshotted()), table, from: Position(1, 0)); // the snapshot's directory has no manifest
        await _topic.WhenIdleAsync();

        Assert.Equal([[1L, 0L]], _topic.Assigned);
        Assert.Equal(2.0, Score(table, 1));
        Assert.Equal(Position(2, 0), table.Position);
    }

    [Fact]
    public async Task AMessageTheTableCannotTake_IsDroppedAtItsPlace_AndTheTopicIsReadOn()
    {
        _topic.Append(0, Encoding.UTF8.GetBytes("""{"key": 1, "version": 1, "fields": {"f64": "high"}}"""), null, Record(2, 1, 2.0));
        var table = Table();
        var dropped = new List<FeatureUpdateException>();
        table.Dropped = (reason, _) => dropped.Add(reason);

        await using var run = Run(Source(), table);
        await table.WhenLoaded.WaitAsync(Wait, Ct);

        var drop = Assert.Single(dropped);
        Assert.Equal(("topic items partition 0 offset 0", "/fields/f64"), (drop.Location, drop.Pointer));
        Assert.Null(Score(table, 1));
        Assert.Equal(2.0, Score(table, 2));
        Assert.Equal(Position(3, 0), table.Position);
    }

    [Fact]
    public async Task AnOffsetTheTopicNoLongerHas_LoadsTheSnapshotAgain()
    {
        Snapshot("""{"0": 3, "1": 2}""", Record(1, 3, 3.0), Record(2, 2, 2.0));
        _topic.Append(0, Record(1, 1, 1.0), Record(1, 2, 2.0), Record(1, 3, 3.0), Record(1, 4, 4.0));
        _topic.Append(1, Record(2, 1, 1.0), Record(2, 2, 2.0), Record(2, 3, 3.0));
        _topic.Remove(0, before: 3);
        _topic.Remove(1, before: 2);
        var table = Table();

        await using var run = Run(Source(Snapshotted()), table, from: Position(1, 1));
        await table.WhenLoaded.WaitAsync(Wait, Ct);

        Assert.Equal([[1L, 1L], [3L, 2L]], _topic.Assigned);
        Assert.Equal((4.0, 3.0), (Score(table, 1), Score(table, 2)));
        Assert.Equal(Position(4, 3), table.Position);
    }

    [Theory]
    [InlineData(false, "topic items partition 0: The topic no longer has offset 1, where the table is: the updates after it are gone.")]
    [InlineData(true, "topic items partition 0: The snapshot covers the topic up to offset 1, which the topic no longer has: the updates after the snapshot are gone.")]
    public async Task AnOffsetTheTopicNoLongerHas_WithoutANewerSnapshot_FailsTheSource(bool snapshot, string error)
    {
        Snapshot("""{"0": 1}""", Record(1, 1, 1.0));
        _topic.Append(0, Record(1, 1, 1.0), Record(1, 2, 2.0));
        _topic.Remove(0, before: 2);

        var failure = await Assert.ThrowsAsync<FeatureUpdateException>(() =>
            Source(snapshot ? Snapshotted() : null).RunAsync(snapshot ? UpdatePosition.Empty : Position(1, 0), Table().Writer, Ct));

        Assert.StartsWith(error, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOffsetTheTopicDropsWhileItLoads_WithoutASnapshot_FailsTheSource()
    {
        _topic.Append(0, Record(1, 1, 1.0), Record(1, 2, 2.0), Record(1, 3, 3.0));
        var decoders = new Dictionary<string, Func<IFeatureTableWriter, IKafkaMessageDecoder>> { ["retention"] = _ => new Retention(_topic) };
        var source = Source(decoders: decoders, settings: """{ "topic": "items", "decoder": "retention", "properties": { "bootstrap.servers": "kafka:9092" } }""");

        var failure = await Assert.ThrowsAsync<FeatureUpdateException>(() => source.RunAsync(UpdatePosition.Empty, Table().Writer, Ct));

        Assert.StartsWith("topic items partition 0: The topic no longer has offset 1, where the table is", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUpdatesLag_IsRecordedInSeconds_OnceTheTableIsLoaded()
    {
        var lags = new List<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "stratarec.local.update.lag")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, lag, _, _) =>
        {
            lock (lags)
            {
                lags.Add(lag);
            }
        });
        listener.Start();
        _topic.Age = TimeSpan.FromMinutes(1);
        _topic.Append(0, Record(1, 1, 1.0));
        var table = Table();

        await using var run = Run(Source(), table);
        await table.WhenLoaded.WaitAsync(Wait, Ct);
        await _topic.AppendAndWaitAsync(0, Record(1, 2, 2.0));
        _topic.Age = -TimeSpan.FromMinutes(1); // a producer whose clock is ahead
        await _topic.AppendAndWaitAsync(0, Record(1, 3, 3.0));

        lock (lags)
        {
            Assert.Equal(2, lags.Count);
            Assert.InRange(lags[0], 60, 60 + Wait.TotalSeconds);
            Assert.Equal(0, lags[1]);
        }
    }

    [Fact]
    public async Task ATopicThatDoesNotExist_FailsTheSource_NamingIt()
    {
        _topic.Missing = true;

        var failure = await Assert.ThrowsAsync<FeatureUpdateException>(() => Source().RunAsync(UpdatePosition.Empty, Table().Writer, Ct));

        Assert.Equal(("topic items", "The topic does not exist."), (failure.Location, failure.Reason));
    }

    [Fact]
    public async Task ADecoderTheHostRegistered_ReadsTheMessages_AndASecretPropertyIsResolvedWhenTheSourceStarts()
    {
        _topic.Append(0, [7]);
        var decoders = new Dictionary<string, Func<IFeatureTableWriter, IKafkaMessageDecoder>> { ["first_byte"] = writer => new FirstByte(writer) };
        var table = Table();

        await using var run = Run(Source(decoders: decoders, settings: """
            { "topic": "items", "decoder": "first_byte",
              "properties": { "bootstrap.servers": "kafka:9092", "sasl.password": "secret://kafka_pw", "group.id": "mine" } }
            """), table);
        await table.WhenLoaded.WaitAsync(Wait, Ct);

        Assert.Equal(7.0, Score(table, 7));
        var configuration = Assert.Single(_topic.Configurations);
        Assert.Contains(new KeyValuePair<string, string>("sasl.password", "pw-value"), configuration);
        Assert.Contains(new KeyValuePair<string, string>("group.id", "mine"), configuration);
    }

    [Theory]
    [InlineData("""{ "topic": "items", "properties": {} }""", "/properties", "bootstrap.servers")]
    [InlineData("""{ "topic": "", "properties": { "bootstrap.servers": "k:9092" } }""", "/topic", "must not be empty")]
    [InlineData("""{ "topic": "items", "properties": { "bootstrap.servers": "k:9092", "enable.auto.commit": "true" } }""", "/properties/enable.auto.commit", "set by kafka@1")]
    [InlineData("""{ "topic": "items", "properties": { "bootstrap.servers": "k:9092", "auto.offset.reset": "earliest" } }""", "/properties/auto.offset.reset", "set by kafka@1")]
    [InlineData("""{ "topic": "items", "properties": { "bootstrap.servers": "k:9092", "sasl.password": "hunter2" } }""", "/properties/sasl.password", "secret://")]
    [InlineData("""{ "topic": "items", "properties": { "bootstrap.servers": "k:9092", "ssl.key.pem": "-----BEGIN hunter2" } }""", "/properties/ssl.key.pem", "secret://")]
    [InlineData("""{ "topic": "items", "properties": { "bootstrap.servers": "k:9092" }, "snapshot": { "uri": "x" } }""", "/snapshot/source", "snapshot_files@1")]
    [InlineData("""{ "topic": "items", "properties": { "bootstrap.servers": "k:9092" }, "snapshot": { "source": "kafka@1" } }""", "/snapshot/source", "no snapshot source")]
    [InlineData("""{ "topic": "items", "properties": { "bootstrap.servers": "k:9092" }, "snapshot": { "source": 1 } }""", "/snapshot/source", "snapshot_files@1")]
    [InlineData("""{ "topic": "items", "properties": { "bootstrap.servers": "k:9092" }, "snapshot": { "source": "vault@1", "token": "hunter2" } }""", "/snapshot/token", "secret://")]
    [InlineData("""{ "topic": "items", "properties": { "bootstrap.servers": "k:9092" }, "snapshot": { "source": "snapshot_files@1", "reload": "often" } }""", "/snapshot", "")]
    [InlineData("""{ "topic": "items", "properties": { "bootstrap.servers": "k:9092" }, "decoder": "avro" }""", "/decoder", "json")]
    public void SettingErrors_NameTheSetting(string settings, string pointer, string hint)
    {
        var error = Assert.Throws<BindingException>(() => Factory().Create(Context(settings)));

        Assert.StartsWith(pointer, error.Pointer, StringComparison.Ordinal);
        Assert.Contains(hint, error.Reason + " " + error.Hint, StringComparison.Ordinal);
        Assert.Equal(hint == "secret://", error.Confidential);
        Assert.DoesNotContain("kafka@1", error.Hint, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", error.Message + error.Hint, StringComparison.Ordinal);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LocalFeatureTable Table() => new(Schema(fields: [new LocalTableField("f64", StrataRec.Core.Types.ColumnType.Float64)]));

    private static double? Score(LocalFeatureTable table, long key)
    {
        var record = ReadRecord(table.Pin(), table.Schema, EntityKey.FromInt64(key));
        return record?["f64"].AsFloat64();
    }

    private static UpdatePosition Position(params long[] offsets) => new(offsets.Select((o, p) => new PartitionOffset(p, o)));

    private static byte[] Record(long key, long version, double score) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { key, version, fields = new { f64 = score } }));

    private void Snapshot(string position, params byte[][] records)
    {
        File.WriteAllLines(Path.Combine(_snapshot, "part-0.jsonl"), records.Select(r => Encoding.UTF8.GetString(r)));
        File.WriteAllText(Path.Combine(_snapshot, "snapshot.json"), $$"""{ "position": {{position}}, "files": ["part-0.jsonl"] }""");
    }

    private string Snapshotted(bool reload = false) =>
        $$""", "snapshot": { "source": "snapshot_files@1", "uri": {{JsonSerializer.Serialize(_snapshot)}}{{(reload ? ", \"reload\": \"PT1H\"" : string.Empty)}} }""";

    private IFeatureUpdateSource Source(string? snapshot = null, IReadOnlyDictionary<string, Func<IFeatureTableWriter, IKafkaMessageDecoder>>? decoders = null, string? settings = null) =>
        Factory(decoders).Create(Context(settings ?? $$"""{ "topic": "items", "properties": { "bootstrap.servers": "kafka:9092" }{{snapshot}} }"""));

    private KafkaUpdateSourceFactory Factory(IReadOnlyDictionary<string, Func<IFeatureTableWriter, IKafkaMessageDecoder>>? decoders = null) =>
        new(new BindingRegistry().Add(new SnapshotFilesUpdateSourceFactory()).Add(new VaultSnapshots()), decoders, _topic.Open, TimeSpan.Zero);

    private static BindingContext Context(string json)
    {
        using var document = JsonDocument.Parse(json);
        var settings = new Dictionary<string, JsonElement>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            settings[property.Name] = property.Value.Clone();
        }

        return new BindingContext("item_store", settings, BindingContext.PinBaseDirectory(null), new Secrets());
    }

    private static Running Run(IFeatureUpdateSource source, LocalFeatureTable table, UpdatePosition? from = null)
    {
        var stop = new CancellationTokenSource();
        return new Running(source.RunAsync(from ?? UpdatePosition.Empty, table.Writer, stop.Token), stop);
    }

    private sealed class Running(Task run, CancellationTokenSource stop) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Wait));
            stop.Dispose();
        }
    }

    private sealed class FirstByte(IFeatureTableWriter writer) : IKafkaMessageDecoder
    {
        public void Write(ConsumeResult<byte[]?, byte[]?> message)
        {
            var key = message.Message.Value![0];
            var builder = writer.Begin(key, 1);
            builder.Set(0, StrataRec.Core.Values.ScalarValue.FromFloat64(key));
            builder.Commit();
        }
    }

    private sealed class Retention(FakeTopic topic) : IKafkaMessageDecoder
    {
        public void Write(ConsumeResult<byte[]?, byte[]?> message) => topic.Remove(message.Partition.Value, before: 3);
    }

    /// <summary>A snapshot source whose settings hold a credential.</summary>
    private sealed class VaultSnapshots : IBindingFactory<IFeatureUpdateSource>
    {
        public string Type => "vault@1";

        public Type SettingsType => typeof(NoSettings);

        public IFeatureUpdateSource Create(BindingContext context)
        {
            context.SecretReference(context.Settings["token"], "/token");
            throw new InvalidOperationException("the token is a secret reference");
        }
    }

    private sealed class Secrets : ISecretResolver
    {
        public ValueTask<string?> ResolveAsync(string name, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(name == "kafka_pw" ? "pw-value" : null);
    }

    /// <summary>
    /// A topic's partitions in memory, read as librdkafka reads them: a partition's end once each time it is reached, and
    /// an offset before the partition's first (<see cref="Remove"/>) as an offset reset.
    /// </summary>
    private sealed class FakeTopic(int partitions) : IKafkaReader
    {
        private readonly object _gate = new();
        private readonly List<byte[]?>[] _messages = Enumerable.Range(0, partitions).Select(_ => new List<byte[]?>()).ToArray();
        private readonly long[] _first = new long[partitions];
        private readonly Queue<ConsumeException> _errors = new(); // as librdkafka's: an assignment does not clear them
        private long[] _next = new long[partitions];
        private bool[] _atEnd = new bool[partitions];
        private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<long[]> Assigned { get; } = new();

        public List<IReadOnlyList<KeyValuePair<string, string>>> Configurations { get; } = new();

        public bool Missing { get; set; }

        /// <summary>How long before it is read each message was written.</summary>
        public TimeSpan Age { get; set; }

        public IKafkaReader Open(IReadOnlyList<KeyValuePair<string, string>> configuration)
        {
            Configurations.Add(configuration);
            return this;
        }

        public void Append(int partition, params byte[]?[] values)
        {
            lock (_gate)
            {
                _messages[partition].AddRange(values);
                _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Monitor.PulseAll(_gate);
            }
        }

        public void Remove(int partition, long before)
        {
            lock (_gate)
            {
                _first[partition] = before;
            }
        }

        /// <summary>Completes when the reader next finds nothing to read: whatever it read before is applied.</summary>
        public Task WhenIdleAsync()
        {
            lock (_gate)
            {
                return _idle.Task.WaitAsync(Wait);
            }
        }

        public Task AppendAndWaitAsync(int partition, params byte[]?[] values)
        {
            Append(partition, values);
            return WhenIdleAsync();
        }

        public int Partitions(string topic, TimeSpan timeout) =>
            Missing ? throw new KafkaException(new Error(ErrorCode.UnknownTopicOrPart)) : _messages.Length;

        public long HighWatermark(string topic, int partition, TimeSpan timeout)
        {
            lock (_gate)
            {
                return _messages[partition].Count;
            }
        }

        public void Assign(string topic, ReadOnlySpan<long> from)
        {
            lock (_gate)
            {
                Assigned.Add(from.ToArray());
                _next = from.ToArray();
                _atEnd = new bool[_next.Length];
            }
        }

        public ConsumeResult<byte[]?, byte[]?>? Consume(TimeSpan timeout)
        {
            lock (_gate)
            {
                for (var p = 0; p < _next.Length; p++)
                {
                    if (_next[p] > 0 && _next[p] < _first[p])
                    {
                        _errors.Enqueue(new ConsumeException(
                            new ConsumeResult<byte[], byte[]> { Topic = "items", Partition = new Partition(p), Offset = new Offset(_next[p]) },
                            new Error(ErrorCode.Local_AutoOffsetReset)));
                        _next[p] = -1; // fetching stops
                    }
                }

                if (_errors.TryDequeue(out var error))
                {
                    throw error;
                }

                for (var p = 0; p < _next.Length; p++)
                {
                    if (_next[p] < 0)
                    {
                        continue;
                    }

                    if (_next[p] == 0 && _first[p] > 0)
                    {
                        _next[p] = _first[p]; // the beginning
                    }

                    if (_next[p] < _messages[p].Count)
                    {
                        var offset = _next[p]++;
                        _atEnd[p] = false;
                        return new ConsumeResult<byte[]?, byte[]?>
                        {
                            Topic = "items",
                            Partition = new Partition(p),
                            Offset = new Offset(offset),
                            Message = new Message<byte[]?, byte[]?> { Value = _messages[p][(int)offset], Timestamp = new Timestamp(DateTime.UtcNow - Age) },
                        };
                    }

                    if (!_atEnd[p])
                    {
                        _atEnd[p] = true;
                        return new ConsumeResult<byte[]?, byte[]?> { Topic = "items", Partition = new Partition(p), Offset = new Offset(_next[p]), IsPartitionEOF = true };
                    }
                }

                _idle.TrySetResult();
                Monitor.Wait(_gate, timeout);
                return null;
            }
        }

        public void Dispose()
        {
        }
    }
}
