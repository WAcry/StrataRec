using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using StrataRec.Core.Bindings;
using StrataRec.Core.Keys;
using StrataRec.Core.Types;
using StrataRec.Features.Local;
using StrataRec.Kafka;
using StrataRec.Logging;

namespace StrataRec.IntegrationTests;

/// <summary><c>kafka@1</c> and <see cref="KafkaLogSink"/> against a real broker, each test on topics of its own.</summary>
public sealed class KafkaLiveTests(KafkaBroker kafka) : IClassFixture<KafkaBroker>, IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);
    private readonly string _snapshot = Directory.CreateTempSubdirectory("stratarec-kafka-live-").FullName;

    public void Dispose() => Directory.Delete(_snapshot, recursive: true);

    [KafkaFact]
    public async Task ATopicLoadsFromItsStart_ThenALaterMessageUpdatesTheServedTable()
    {
        var topic = await kafka.CreateTopicAsync(partitions: 2);
        await kafka.ProduceAsync(topic, 0, Record(1, 1, 1.0), Record(2, 1, 2.0));
        await kafka.ProduceAsync(topic, 1, Record(3, 1, 3.0));
        var table = Table();

        await using var run = Run(Source(topic), table);
        await run.LoadedAsync(table);

        Assert.Equal((1.0, 2.0, 3.0), (Score(table, 1), Score(table, 2), Score(table, 3)));
        Assert.Equal(Position(2, 1), table.Position);

        await kafka.ProduceAsync(topic, 1, Record(1, 2, 10.0));

        Assert.True(SpinWait.SpinUntil(() => table.Position.Equals(Position(2, 2)), Wait), "the position is " + table.Position);
        Assert.Equal(10.0, Score(table, 1));
    }

    [KafkaFact]
    public async Task ATransactionalProducersTopic_LoadsToItsEnd_PastTheControlRecords_WithoutTheAbortedMessages()
    {
        var topic = await kafka.CreateTopicAsync(partitions: 1);
        using (var producer = kafka.TransactionalProducer())
        {
            producer.InitTransactions(Wait);
            producer.BeginTransaction();
            await producer.ProduceAsync(topic, new Message<byte[]?, byte[]> { Value = Record(1, 1, 1.0) }, Ct);
            await producer.ProduceAsync(topic, new Message<byte[]?, byte[]> { Value = Record(2, 1, 2.0) }, Ct);
            producer.CommitTransaction(Wait);
            producer.BeginTransaction();
            await producer.ProduceAsync(topic, new Message<byte[]?, byte[]> { Value = Record(3, 1, 3.0) }, Ct);
            producer.AbortTransaction(Wait);
        }

        var table = Table();

        await using var run = Run(Source(topic), table);
        await run.LoadedAsync(table);

        Assert.Equal((1.0, 2.0, (double?)null), (Score(table, 1), Score(table, 2), Score(table, 3)));
        Assert.Equal(Position(5), table.Position); // two messages, the commit's marker, the aborted message, the abort's marker
    }

    [KafkaFact]
    public async Task ATableWhoseOffsetTheTopicDeleted_ReloadsTheSnapshot_AndWithoutOneTheSourceFails()
    {
        var topic = await kafka.CreateTopicAsync(partitions: 1);
        await kafka.ProduceAsync(topic, 0, Record(1, 1, 1.0), Record(2, 1, 2.0), Record(1, 2, 3.0), Record(3, 1, 4.0));
        await kafka.DeleteRecordsAsync(topic, 0, before: 3);
        Snapshot("""{"0": 3}""", Record(1, 2, 3.0), Record(4, 1, 5.0));

        var failure = await Assert.ThrowsAsync<FeatureUpdateException>(() => Source(topic).RunAsync(Position(0), Table().Writer, Ct).WaitAsync(Wait, Ct));
        var table = Table();
        await using var run = Run(Source(topic, snapshot: true), table, from: Position(1));
        await run.LoadedAsync(table);

        Assert.StartsWith($"topic {topic} partition 0: The topic no longer has offset 0, where the table is", failure.Message, StringComparison.Ordinal);
        Assert.Equal((3.0, (double?)null, 4.0, 5.0), (Score(table, 1), Score(table, 2), Score(table, 3), Score(table, 4)));
        Assert.Equal(Position(4), table.Position);
    }

    [KafkaFact]
    public async Task ASnapshotAheadOfTheTopicsEnd_FailsTheSource_AndTheTableServesWhatItHad()
    {
        var topic = await kafka.CreateTopicAsync(partitions: 1);
        await kafka.ProduceAsync(topic, 0, Record(1, 1, 1.0), Record(2, 1, 2.0));
        Snapshot("""{"0": 9}""", Record(1, 5, 50.0), Record(7, 1, 70.0));
        var table = Table();
        await using (var first = Run(Source(topic), table))
        {
            await first.LoadedAsync(table);
        }

        var loads = table.Completions;

        var failure = await Assert.ThrowsAsync<FeatureUpdateException>(() =>
            Source(topic, snapshot: true).RunAsync(UpdatePosition.Empty, table.Writer, Ct).WaitAsync(Wait, Ct));

        Assert.StartsWith($"topic {topic} partition 0: The snapshot covers the partition up to offset 9, but the topic ends at 2.", failure.Message, StringComparison.Ordinal);
        Assert.Equal((1.0, 2.0, (double?)null), (Score(table, 1), Score(table, 2), Score(table, 7)));
        Assert.Equal((loads, Position(2)), (table.Completions, table.Position));
        Assert.False(table.Writer.IsReloading);
    }

    [KafkaFact]
    public async Task APartitionAddedWhileTheTableIsServed_IsRead()
    {
        var topic = await kafka.CreateTopicAsync(partitions: 1);
        await kafka.ProduceAsync(topic, 0, Record(1, 1, 1.0));
        var factory = new KafkaUpdateSourceFactory(
            Snapshots(), null, static configuration => new ConfluentReader(configuration), TimeSpan.Zero, TimeSpan.FromMilliseconds(200));
        var table = Table();

        await using var run = Run(factory.Create(Context(Settings(topic, snapshot: false))), table);
        await run.LoadedAsync(table);
        await kafka.AddPartitionsAsync(topic, 2);
        await kafka.ProduceAsync(topic, 1, Record(3, 1, 3.0), Record(4, 1, 4.0));

        Assert.True(SpinWait.SpinUntil(() => table.Position.Equals(Position(1, 2)), Wait), "the position is " + table.Position);
        Assert.Equal((1.0, 3.0, 4.0), (Score(table, 1), Score(table, 3), Score(table, 4)));
    }

    [KafkaFact]
    public async Task TheLogSink_WritesEachBatchAfterItsSchemasRecord_AndRejectsOnlyTheBatchTooLargeForTheTopic()
    {
        var topic = await kafka.CreateTopicAsync(partitions: 2, ("max.message.bytes", "1024"));
        var served = new LogSchema("sha256:served", "served", [], []);
        var debug = new LogSchema("sha256:debug", "debug", [], []);
        var batches = Enumerable.Range(0, 8).Select(i => Batch(i % 2 == 0 ? served : debug, "req-" + i, rows: 1)).ToList();
        var large = Batch(served, "req-large", rows: 400);
        var options = new KafkaLogSinkOptions { Topic = topic };
        options.Properties["bootstrap.servers"] = kafka.BootstrapServers;

        LogBatchRejectedException rejected;
        using (var sink = new KafkaLogSink(options))
        {
            await sink.WriteAsync(batches, Ct);
            rejected = await Assert.ThrowsAsync<LogBatchRejectedException>(async () => await sink.WriteAsync([large, Batch(served, "req-small", rows: 1)], Ct));
        }

        Assert.True(Encoding.UTF8.GetByteCount(LogBatchJson.Encode(large, indented: false)) > 1024);
        Assert.Same(large, Assert.Single(rejected.Batches));
        var written = new List<string>();
        foreach (var partition in kafka.ReadAll(topic, partitions: 2))
        {
            var schemas = new List<string>();
            foreach (var message in partition)
            {
                using var json = JsonDocument.Parse(message.Value);
                if (json.RootElement.TryGetProperty("request_id", out var request))
                {
                    Assert.Contains(json.RootElement.GetProperty("schema").GetString(), schemas);
                    Assert.Equal(request.GetString(), Encoding.UTF8.GetString(message.Key!));
                    written.Add(request.GetString()!);
                }
                else
                {
                    schemas.Add(json.RootElement.GetProperty("log_schema").GetProperty("id").GetString()!);
                }
            }

            Assert.Equal(schemas.Distinct().Count(), schemas.Count);
        }

        string[] expected = [.. batches.Select(b => b.RequestId), "req-small"];
        Assert.Equal(expected.Order(StringComparer.Ordinal), written.Order(StringComparer.Ordinal));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LocalFeatureTable Table() =>
        new(new LocalTableSchema("item_store", "item", EntityKeyType.Int64, LocalTableMode.Local, [new LocalTableField("f64", ColumnType.Float64)]));

    private static double? Score(LocalFeatureTable table, long key)
    {
        var version = table.Pin();
        var record = version.Find(EntityKey.FromInt64(key));
        return record.Found ? version.Read(0, record).AsFloat64() : null;
    }

    private static UpdatePosition Position(params long[] offsets) => new(offsets.Select((o, p) => new PartitionOffset(p, o)));

    private static byte[] Record(long key, long version, double score) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { key, version, fields = new { f64 = score } }));

    private static LogBatch Batch(LogSchema schema, string requestId, int rows) => new()
    {
        TapId = schema.TapId,
        RequestId = requestId,
        PipelineId = "feed",
        ManifestId = "sha256:test",
        Schema = schema,
        TimeMs = 1_767_225_600_000,
        Delivery = LogDelivery.Durable,
        RequestProbability = 1,
        Int64EntityIds = [.. Enumerable.Range(10_000, rows).Select(i => (long)i)],
        Ranks = [.. Enumerable.Range(1, rows)],
        RowProbability = 1,
        Columns = [],
        Context = [],
    };

    private void Snapshot(string position, params byte[][] records)
    {
        File.WriteAllLines(Path.Combine(_snapshot, "part-0.jsonl"), records.Select(r => Encoding.UTF8.GetString(r)));
        File.WriteAllText(Path.Combine(_snapshot, "snapshot.json"), $$"""{ "position": {{position}}, "files": ["part-0.jsonl"] }""");
    }

    private static BindingRegistry Snapshots() => new BindingRegistry().Add(new SnapshotFilesUpdateSourceFactory());

    private IFeatureUpdateSource Source(string topic, bool snapshot = false) =>
        new KafkaUpdateSourceFactory(Snapshots()).Create(Context(Settings(topic, snapshot)));

    private string Settings(string topic, bool snapshot) =>
        $$"""{ "topic": "{{topic}}", "properties": { "bootstrap.servers": {{JsonSerializer.Serialize(kafka.BootstrapServers)}} }"""
        + (snapshot ? $$""", "snapshot": { "source": "snapshot_files@1", "uri": {{JsonSerializer.Serialize(_snapshot)}} } }""" : " }");

    private static BindingContext Context(string json)
    {
        using var document = JsonDocument.Parse(json);
        var settings = new Dictionary<string, JsonElement>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            settings[property.Name] = property.Value.Clone();
        }

        return new BindingContext("item_store", settings, BindingContext.PinBaseDirectory(null), null);
    }

    private static Running Run(IFeatureUpdateSource source, LocalFeatureTable table, UpdatePosition? from = null)
    {
        var stop = new CancellationTokenSource();
        return new Running(source.RunAsync(from ?? UpdatePosition.Empty, table.Writer, stop.Token), stop);
    }

    private sealed class Running(Task run, CancellationTokenSource stop) : IAsyncDisposable
    {
        /// <summary>Waits for the table's first load; the source's failure, when it failed first.</summary>
        public async Task LoadedAsync(LocalFeatureTable table)
        {
            await Task.WhenAny(run, table.WhenLoaded).WaitAsync(Wait, Ct);
            if (run.IsCompleted)
            {
                await run;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Wait));
            stop.Dispose();
        }
    }
}

/// <summary>A <see cref="FactAttribute"/> skipped, with the reason, when there is no Kafka to test against (see <see cref="KafkaBroker"/>).</summary>
public sealed class KafkaFactAttribute : FactAttribute
{
    public KafkaFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (KafkaBroker.Unavailable is { } why)
        {
            Skip = why;
        }
    }
}

/// <summary>
/// The Kafka of <see cref="KafkaLiveTests"/>: <c>STRATAREC_KAFKA</c> (its bootstrap servers) when set, else a single
/// KRaft broker in an <c>apache/kafka</c> container on a free loopback port, removed when the tests end. A test creates
/// the topics it uses, deleted at the end.
/// </summary>
public sealed class KafkaBroker : IAsyncLifetime
{
    public const string Variable = "STRATAREC_KAFKA";
    private const string Image = "apache/kafka:4.1.0";

    private readonly Containers _containers = new();
    private readonly List<string> _topics = new();
    private IAdminClient? _admin;

    public static string? Unavailable => Containers.Unavailable(Variable, "Kafka", "host:port of a broker", Image);

    public string BootstrapServers { get; private set; } = string.Empty;

    private IAdminClient Admin => _admin ?? throw new InvalidOperationException("Kafka is not available: " + Unavailable);

    public async ValueTask InitializeAsync()
    {
        if (Unavailable is not null)
        {
            return;
        }

        if (Containers.Named(Variable) is { } servers)
        {
            BootstrapServers = servers;
        }
        else
        {
            // The broker reaches itself at the address it gives clients (a transactional write is checked with its
            // coordinator there): the port is the same inside the container and out.
            var port = Containers.FreePort();
            BootstrapServers = _containers.Start(Image, port, port,
            [
                "KAFKA_NODE_ID=1", "KAFKA_PROCESS_ROLES=broker,controller", "KAFKA_CONTROLLER_QUORUM_VOTERS=1@localhost:9093",
                $"KAFKA_LISTENERS=PLAINTEXT://:{port},CONTROLLER://:9093", $"KAFKA_ADVERTISED_LISTENERS=PLAINTEXT://127.0.0.1:{port}",
                "KAFKA_CONTROLLER_LISTENER_NAMES=CONTROLLER", "KAFKA_LISTENER_SECURITY_PROTOCOL_MAP=CONTROLLER:PLAINTEXT,PLAINTEXT:PLAINTEXT",
                "KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR=1", "KAFKA_TRANSACTION_STATE_LOG_REPLICATION_FACTOR=1", "KAFKA_TRANSACTION_STATE_LOG_MIN_ISR=1",
            ]);
        }

        _admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).SetLogHandler((_, _) => { }).Build();
        await Containers.ReadyAsync(() => Task.FromResult(_admin.GetMetadata(TimeSpan.FromSeconds(2)).Brokers.Count), TimeSpan.FromMinutes(2));
    }

    public async ValueTask DisposeAsync()
    {
        if (_admin is not null)
        {
            if (_topics.Count > 0)
            {
                try
                {
                    await _admin.DeleteTopicsAsync(_topics);
                }
                catch (KafkaException)
                {
                }
            }

            _admin.Dispose();
        }

        _containers.Dispose();
    }

    public async Task<string> CreateTopicAsync(int partitions, params (string Name, string Value)[] configuration)
    {
        var topic = "stratarec-test-" + Guid.NewGuid().ToString("N");
        var specification = new TopicSpecification { Name = topic, NumPartitions = partitions, ReplicationFactor = 1, Configs = new() };
        foreach (var (name, value) in configuration)
        {
            specification.Configs[name] = value;
        }

        await Admin.CreateTopicsAsync([specification]);
        _topics.Add(topic);
        return topic;
    }

    /// <summary>Writes the messages to the partition in their order, with a producer that learns the topic's partitions now.</summary>
    public async Task ProduceAsync(string topic, int partition, params byte[][] values)
    {
        using var producer = new ProducerBuilder<byte[]?, byte[]>(new ProducerConfig { BootstrapServers = BootstrapServers }).Build();
        foreach (var value in values)
        {
            await producer.ProduceAsync(new TopicPartition(topic, partition), new Message<byte[]?, byte[]> { Value = value });
        }
    }

    public IProducer<byte[]?, byte[]> TransactionalProducer() =>
        new ProducerBuilder<byte[]?, byte[]>(new ProducerConfig { BootstrapServers = BootstrapServers, TransactionalId = "stratarec-test-" + Guid.NewGuid().ToString("N") }).Build();

    public Task DeleteRecordsAsync(string topic, int partition, long before) =>
        Admin.DeleteRecordsAsync([new TopicPartitionOffset(topic, partition, before)]);

    public async Task AddPartitionsAsync(string topic, int increaseTo)
    {
        await Admin.CreatePartitionsAsync([new PartitionsSpecification { Topic = topic, IncreaseTo = increaseTo }]);
        Assert.True(SpinWait.SpinUntil(() => Admin.GetMetadata(topic, TimeSpan.FromSeconds(5)).Topics[0].Partitions.Count == increaseTo, TimeSpan.FromSeconds(30)));
    }

    /// <summary>Each partition's messages, from its first to its end.</summary>
    public List<List<Message<byte[]?, byte[]>>> ReadAll(string topic, int partitions)
    {
        using var consumer = new ConsumerBuilder<byte[]?, byte[]>(
            new ConsumerConfig { BootstrapServers = BootstrapServers, GroupId = "stratarec-test", EnablePartitionEof = true }).Build();
        consumer.Assign(Enumerable.Range(0, partitions).Select(p => new TopicPartitionOffset(topic, p, Offset.Beginning)));
        var read = Enumerable.Range(0, partitions).Select(_ => new List<Message<byte[]?, byte[]>>()).ToList();
        var ended = 0;
        while (ended < partitions)
        {
            var result = consumer.Consume(TimeSpan.FromSeconds(30)) ?? throw new TimeoutException($"topic {topic} ended in {ended} of {partitions} partitions");
            if (result.IsPartitionEOF)
            {
                ended++;
            }
            else
            {
                read[result.Partition.Value].Add(result.Message);
            }
        }

        return read;
    }
}
