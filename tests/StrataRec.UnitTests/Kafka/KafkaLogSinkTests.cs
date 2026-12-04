using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using StrataRec.Kafka;
using StrataRec.Logging;
using StrataRec.UnitTests.Logging;

namespace StrataRec.UnitTests.Kafka;

public sealed class KafkaLogSinkTests
{
    private readonly FakeProducer _producer = new(partitions: 4);

    [Fact]
    public async Task EachBatchIsAMessageKeyedByItsRequest_AfterItsSchemasRecordInThatPartition_Once()
    {
        using var sink = Sink();
        var schema = LogPipelineTests.TestSchema;
        var batches = Enumerable.Range(0, 12).Select(i => Batch("req-" + (i % 6))).ToList();

        await sink.WriteAsync(batches[..6], Ct);
        await sink.WriteAsync(batches[6..], Ct);

        Assert.All(_producer.Sent, m => Assert.Equal("logs", m.Partition.Topic));
        var batchesSent = _producer.Sent.Where(m => !IsSchema(m)).ToList();
        Assert.Equal(batches.Select(b => b.RequestId), batchesSent.Select(m => Encoding.UTF8.GetString(m.Message.Key)));
        Assert.All(batchesSent.GroupBy(m => Encoding.UTF8.GetString(m.Message.Key)), request => Assert.Single(request.Select(m => m.Partition.Partition.Value).Distinct()));
        Assert.Equal(LogBatchJson.Encode(batches[0], indented: false), Encoding.UTF8.GetString(batchesSent[0].Message.Value));
        foreach (var partition in _producer.Sent.GroupBy(m => m.Partition.Partition.Value))
        {
            var messages = partition.ToList();
            Assert.True(IsSchema(messages[0]), "the schema's record comes first in partition " + partition.Key);
            Assert.Single(messages, IsSchema);
            Assert.Equal(LogBatchJson.EncodeSchema(schema, indented: false), Encoding.UTF8.GetString(messages[0].Message.Value));
        }
    }

    [Fact]
    public async Task ABatchTooLargeForTheTopic_IsRejected_AfterTheOthersAreWritten_AndAnyOtherFailureFailsTheWrite()
    {
        using var sink = Sink();
        var schema = LogPipelineTests.TestSchema;
        var large = Batch("req-large");
        var small = Batch("req-small");
        _producer.Fail = (message, _) => Encoding.UTF8.GetString(message.Key) == "req-large" && !IsSchema(message) ? ErrorCode.MsgSizeTooLarge : null;

        var rejected = await Assert.ThrowsAsync<LogBatchRejectedException>(async () => await sink.WriteAsync([large, small], Ct));
        _producer.Fail = (_, _) => ErrorCode.Local_MsgTimedOut;
        var failed = await Assert.ThrowsAsync<IOException>(async () => await sink.WriteAsync([small], Ct));

        Assert.Same(large, Assert.Single(rejected.Batches));
        Assert.Contains(_producer.Sent, m => Encoding.UTF8.GetString(m.Message.Key) == "req-small" && !IsSchema(m));
        Assert.StartsWith("Writing log batches to Kafka topic logs failed: ", failed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABatchIsSentOnceItsSchemasRecordIsWritten_WhichAFailedWriteWritesAgain()
    {
        using var sink = Sink();
        var batch = Batch("req-1");
        _producer.Fail = (message, _) => IsSchema(message) ? ErrorCode.Local_MsgTimedOut : null;

        await Assert.ThrowsAsync<IOException>(async () => await sink.WriteAsync([batch], Ct));
        _producer.Fail = (_, _) => null;
        await sink.WriteAsync([batch], Ct);

        Assert.Equal([true, true, false], _producer.Attempted.Select(IsSchema));
        Assert.Equal([true, false], _producer.Sent.Select(IsSchema));
    }

    [Fact]
    public async Task ASchemaTooLargeForTheTopic_RejectsTheBatchesOfIt_AndTheOthersAreWritten()
    {
        using var sink = Sink();
        var other = LogPipelineTests.TestSchema with { Id = "other" };
        var batches = new[] { Batch("req-1"), Batch("req-2", other) };
        _producer.Fail = (message, _) => IsSchema(message) && Encoding.UTF8.GetString(message.Value).Contains("\"other\"", StringComparison.Ordinal) ? ErrorCode.MsgSizeTooLarge : null;

        var rejected = await Assert.ThrowsAsync<LogBatchRejectedException>(async () => await sink.WriteAsync(batches, Ct));

        Assert.Same(batches[1], Assert.Single(rejected.Batches));
        Assert.Equal(["req-1"], _producer.Sent.Where(m => !IsSchema(m)).Select(m => Encoding.UTF8.GetString(m.Message.Key)));
    }

    [Fact]
    public async Task WritesAtOnce_ShareTheWriteOfASchemasRecord()
    {
        using var sink = Sink();
        _producer.Hold = true;

        var first = sink.WriteAsync([Batch("req-1")], Ct).AsTask();
        var second = sink.WriteAsync([Batch("req-1")], Ct).AsTask();
        var third = sink.WriteAsync([Batch("req-1")], Ct).AsTask();
        var attempted = _producer.Attempted.Select(IsSchema).ToList();
        _producer.Release();
        await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal([true], attempted); // no batch before its schema's record is acknowledged
        Assert.Equal([true, false, false, false], _producer.Sent.Select(IsSchema));
    }

    [Theory]
    [InlineData("", null, "Topic")]
    [InlineData("logs", null, "bootstrap.servers")]
    [InlineData("logs", "acks", "acks")]
    [InlineData("logs", "request.required.acks", "request.required.acks")]
    [InlineData("logs", "topic.acks", "topic.acks")]
    [InlineData("logs", "enable.idempotence", "enable.idempotence")]
    [InlineData("logs", "batch.num.messages", "batch.num.messages")]
    [InlineData("logs", "dotnet.producer.enable.delivery.reports", "dotnet.producer.enable.delivery.reports")]
    public void OptionsWithoutATopicOrBrokers_OrSettingWhatTheSinkSets_AreRefused(string topic, string? property, string named)
    {
        var options = new KafkaLogSinkOptions { Topic = topic };
        if (topic.Length == 0 || property is not null)
        {
            options.Properties["bootstrap.servers"] = "kafka:9092";
        }

        options.Properties[property ?? "linger.ms"] = "1";

        var error = Assert.ThrowsAny<ArgumentException>(() => new KafkaLogSink(options, _ => _producer, TimeSpan.FromMinutes(5)));

        Assert.Contains(named, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneIdempotentProducerWrites_ReadingTheTopicsPartitionsOnce_AndIsFlushedWithTheSink()
    {
        var sink = Sink();

        await sink.WriteAsync([Batch("r")], Ct);
        await sink.WriteAsync([Batch("s")], Ct);
        sink.Dispose();
        sink.Dispose();
        var unused = Sink();
        unused.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await unused.WriteAsync([Batch("t")], Ct));
        var configuration = Assert.Single(_producer.Configurations);
        Assert.Contains(new KeyValuePair<string, string>("enable.idempotence", "true"), configuration);
        Assert.Contains(new KeyValuePair<string, string>("batch.num.messages", "1"), configuration); // a batch too large is too large alone
        Assert.Contains(new KeyValuePair<string, string>("bootstrap.servers", "kafka:9092"), configuration);
        Assert.Equal((1, 1), (_producer.PartitionReads, _producer.Disposed));
    }

    [Fact]
    public async Task AProducerThatCouldNotBeMade_IsMadeAgainByTheNextWrite()
    {
        var options = new KafkaLogSinkOptions { Topic = "logs" };
        options.Properties["bootstrap.servers"] = "kafka:9092";
        var made = 0;
        using var sink = new KafkaLogSink(options, _ => ++made == 1 ? throw new KafkaException(ErrorCode.Local_Ssl) : _producer, TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<KafkaException>(async () => await sink.WriteAsync([Batch("r")], Ct));
        await sink.WriteAsync([Batch("r")], Ct);

        Assert.Equal(2, made);
        Assert.Contains(_producer.Sent, m => !IsSchema(m));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LogBatch Batch(string requestId, LogSchema? schema = null) => new()
    {
        TapId = "served",
        RequestId = requestId,
        PipelineId = "feed",
        ManifestId = "sha256:test",
        Schema = schema ?? LogPipelineTests.TestSchema,
        TimeMs = 1_767_225_600_000,
        Delivery = LogDelivery.Durable,
        RequestProbability = 1,
        Int64EntityIds = [10042],
        Ranks = [1],
        RowProbability = 1,
        Columns = [],
        Context = [("user_id", StrataRec.Core.Values.ScalarValue.Missing)],
    };

    private static bool IsSchema((TopicPartition Partition, Message<byte[], byte[]> Message) sent) => IsSchema(sent.Message);

    private static bool IsSchema(Message<byte[], byte[]> message)
    {
        using var document = JsonDocument.Parse(message.Value);
        return !document.RootElement.TryGetProperty("request_id", out _);
    }

    [Fact]
    public async Task ASchemasRecordIsWrittenAgain_OnceItIsOlderThanTheInterval()
    {
        using var sink = Sink(schemaEvery: TimeSpan.Zero);

        await sink.WriteAsync([Batch("req-1")], Ct);
        await sink.WriteAsync([Batch("req-1")], Ct);

        Assert.Equal([true, false, true, false], _producer.Sent.Select(IsSchema));
    }

    private KafkaLogSink Sink(TimeSpan? schemaEvery = null)
    {
        var options = new KafkaLogSinkOptions { Topic = "logs" };
        options.Properties["bootstrap.servers"] = "kafka:9092";
        return new KafkaLogSink(options, configuration =>
        {
            _producer.Configurations.Add(configuration);
            return _producer;
        }, schemaEvery ?? TimeSpan.FromMinutes(5));
    }

    private sealed class FakeProducer(int partitions) : IKafkaWriter
    {
        public List<IReadOnlyList<KeyValuePair<string, string>>> Configurations { get; } = new();

        public List<(TopicPartition Partition, Message<byte[], byte[]> Message)> Attempted { get; } = new();

        public List<(TopicPartition Partition, Message<byte[], byte[]> Message)> Sent { get; } = new();

        public Func<Message<byte[], byte[]>, TopicPartition, ErrorCode?> Fail { get; set; } = (_, _) => null;

        /// <summary>Deliveries wait for <see cref="Release"/>.</summary>
        public bool Hold { get; set; }

        private List<(TaskCompletionSource<DeliveryResult<byte[], byte[]>> Delivery, DeliveryResult<byte[], byte[]> Result)> Held { get; } = new();

        public void Release()
        {
            lock (Held)
            {
                Hold = false;
                foreach (var (delivery, result) in Held)
                {
                    Sent.Add((result.TopicPartition, result.Message));
                    delivery.SetResult(result);
                }

                Held.Clear();
            }
        }

        public int PartitionReads { get; private set; }

        public int Disposed { get; private set; }

        public int Partitions(string topic, TimeSpan timeout)
        {
            PartitionReads++;
            return partitions;
        }

        public Task<DeliveryResult<byte[], byte[]>> ProduceAsync(TopicPartition partition, Message<byte[], byte[]> message, CancellationToken cancellationToken)
        {
            lock (Held)
            {
                Attempted.Add((partition, message));
                if (Fail(message, partition) is { } code)
                {
                    return Task.FromException<DeliveryResult<byte[], byte[]>>(
                        new ProduceException<byte[], byte[]>(new Error(code), new DeliveryResult<byte[], byte[]> { TopicPartitionOffset = new TopicPartitionOffset(partition, Offset.Unset), Message = message }));
                }

                var result = new DeliveryResult<byte[], byte[]> { TopicPartitionOffset = new TopicPartitionOffset(partition, Attempted.Count), Message = message };
                if (Hold)
                {
                    var delivery = new TaskCompletionSource<DeliveryResult<byte[], byte[]>>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Held.Add((delivery, result));
                    return delivery.Task;
                }

                Sent.Add((partition, message));
                return Task.FromResult(result);
            }
        }

        public void Dispose() => Disposed++;
    }
}
