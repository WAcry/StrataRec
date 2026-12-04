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
    public async Task ASchemaRecordThatWasNotWritten_IsWrittenAgainBeforeTheNextBatch()
    {
        using var sink = Sink();
        var schema = LogPipelineTests.TestSchema;
        var batch = Batch("req-1");
        _producer.Fail = (message, _) => IsSchema(message) ? ErrorCode.Local_MsgTimedOut : null;

        await Assert.ThrowsAsync<IOException>(async () => await sink.WriteAsync([batch], Ct));
        _producer.Fail = (_, _) => null;
        await sink.WriteAsync([batch], Ct);

        Assert.Equal([true, false, true, false], _producer.Attempted.Select(IsSchema));
        Assert.Equal([false, true, false], _producer.Sent.Select(IsSchema)); // written twice: a durable write that failed is written again
    }

    [Theory]
    [InlineData("", "Topic")]
    [InlineData("logs", "bootstrap.servers")]
    public void OptionsWithoutATopicOrBrokers_AreRefused(string topic, string named)
    {
        var options = new KafkaLogSinkOptions { Topic = topic };
        if (topic.Length > 0)
        {
            options.Properties["acks"] = "all";
        }
        else
        {
            options.Properties["bootstrap.servers"] = "kafka:9092";
        }

        var error = Assert.ThrowsAny<ArgumentException>(() => new KafkaLogSink(options, _ => _producer));

        Assert.Contains(named, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneIdempotentProducerWrites_ReadingTheTopicsPartitionsOnce_AndIsFlushedWithTheSink()
    {
        var sink = Sink();

        await sink.WriteAsync([Batch("r")], Ct);
        await sink.WriteAsync([Batch("s")], Ct);
        sink.Dispose();
        Sink().Dispose();

        Assert.Contains(new KeyValuePair<string, string>("enable.idempotence", "true"), Assert.Single(_producer.Configurations));
        Assert.Contains(new KeyValuePair<string, string>("bootstrap.servers", "kafka:9092"), _producer.Configurations[0]);
        Assert.Equal((1, 1), (_producer.PartitionReads, _producer.Disposed));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LogBatch Batch(string requestId) => new()
    {
        TapId = "served",
        RequestId = requestId,
        PipelineId = "feed",
        ManifestId = "sha256:test",
        Schema = LogPipelineTests.TestSchema,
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

    private KafkaLogSink Sink()
    {
        var options = new KafkaLogSinkOptions { Topic = "logs" };
        options.Properties["bootstrap.servers"] = "kafka:9092";
        return new KafkaLogSink(options, configuration =>
        {
            _producer.Configurations.Add(configuration);
            return _producer;
        });
    }

    private sealed class FakeProducer(int partitions) : IKafkaWriter
    {
        public List<IReadOnlyList<KeyValuePair<string, string>>> Configurations { get; } = new();

        public List<(TopicPartition Partition, Message<byte[], byte[]> Message)> Attempted { get; } = new();

        public List<(TopicPartition Partition, Message<byte[], byte[]> Message)> Sent { get; } = new();

        public Func<Message<byte[], byte[]>, TopicPartition, ErrorCode?> Fail { get; set; } = (_, _) => null;

        public int PartitionReads { get; private set; }

        public int Disposed { get; private set; }

        public int Partitions(string topic, TimeSpan timeout)
        {
            PartitionReads++;
            return partitions;
        }

        public Task<DeliveryResult<byte[], byte[]>> ProduceAsync(TopicPartition partition, Message<byte[], byte[]> message, CancellationToken cancellationToken)
        {
            Attempted.Add((partition, message));
            if (Fail(message, partition) is { } code)
            {
                return Task.FromException<DeliveryResult<byte[], byte[]>>(
                    new ProduceException<byte[], byte[]>(new Error(code), new DeliveryResult<byte[], byte[]> { TopicPartitionOffset = new TopicPartitionOffset(partition, Offset.Unset), Message = message }));
            }

            Sent.Add((partition, message));
            return Task.FromResult(new DeliveryResult<byte[], byte[]> { TopicPartitionOffset = new TopicPartitionOffset(partition, Sent.Count), Message = message });
        }

        public void Dispose() => Disposed++;
    }
}
