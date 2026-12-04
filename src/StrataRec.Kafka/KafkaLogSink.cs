using System.Buffers;
using System.Diagnostics;
using System.IO.Hashing;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using StrataRec.Logging;

namespace StrataRec.Kafka;

/// <summary>Settings of a <see cref="KafkaLogSink"/>.</summary>
public sealed class KafkaLogSinkOptions
{
    /// <summary>The topic the batches are written to.</summary>
    public required string Topic { get; init; }

    /// <summary>
    /// The producer's librdkafka configuration, passed as written, with at least <c>bootstrap.servers</c>. The sink sets
    /// <c>enable.idempotence</c> (so <c>acks</c> is <c>all</c>): a batch is written once it is acknowledged by every
    /// in-sync replica, and a partition's messages stay in the order they were written.
    /// </summary>
    public Dictionary<string, string> Properties { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Writes log batches to a Kafka topic, one message per batch in the JSON encoding of <see cref="LogBatchJson"/>, keyed
/// by the request id; a request's batches go to one partition. Before the first batch of a schema in a partition, the
/// partition gets the schema's record (<see cref="LogBatchJson.WriteSchema"/>), as <see cref="JsonLinesLogSink"/>
/// writes it before the first in its file.
/// </summary>
/// <remarks>
/// A write returns once its batches are acknowledged. A batch larger than the topic takes is rejected
/// (<see cref="LogBatchRejectedException"/>) once the others are written; any other failure fails the write, so durable
/// batches are written again: a reader may see a batch twice, and tells them apart by producer and sequence number.
/// Partitions added to the topic are used within five minutes.
/// </remarks>
public sealed class KafkaLogSink : ILogSink, IDisposable
{
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MetadataAge = TimeSpan.FromMinutes(5);

    private readonly string _topic;
    private readonly Lazy<IKafkaWriter> _writer;
    private readonly object _gate = new();
    private readonly HashSet<(string Schema, int Partition)> _schemas = new();
    private int _partitions;
    private long _partitionsRead;

    public KafkaLogSink(KafkaLogSinkOptions options)
        : this(options, static configuration => new ConfluentWriter(configuration))
    {
    }

    internal KafkaLogSink(KafkaLogSinkOptions options, Func<IReadOnlyList<KeyValuePair<string, string>>, IKafkaWriter> writer)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrEmpty(options.Topic))
        {
            throw new ArgumentException("Topic is empty: name the topic the batches are written to.", nameof(options));
        }

        if (!options.Properties.ContainsKey("bootstrap.servers"))
        {
            throw new ArgumentException("Properties has no 'bootstrap.servers': add the brokers to start from.", nameof(options));
        }

        _topic = options.Topic;
        var configuration = new List<KeyValuePair<string, string>>(options.Properties) { new("enable.idempotence", "true") };
        _writer = new Lazy<IKafkaWriter>(() => writer(configuration), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public async ValueTask WriteAsync(IReadOnlyList<LogBatch> batches, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batches);
        var writer = _writer.Value;
        var partitions = Partitions(writer);
        var sends = new List<(Task<DeliveryResult<byte[], byte[]>> Delivery, LogBatch? Batch, string? Schema, int Partition)>(batches.Count);
        List<LogBatch>? rejected = null;
        Exception? reason = null;
        lock (_gate) // a schema's record goes to a partition ahead of the batches after it
        {
            for (var i = 0; i < batches.Count; i++)
            {
                var batch = batches[i];
                byte[] value;
                try
                {
                    value = Utf8(json => LogBatchJson.Write(json, batch));
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
                {
                    (rejected ??= new()).Add(batch);
                    reason ??= ex;
                    continue;
                }

                var key = Encoding.UTF8.GetBytes(batch.RequestId);
                var partition = new TopicPartition(_topic, (int)(XxHash3.HashToUInt64(key) % (ulong)partitions));
                var schema = batch.Schema.Id;
                if (!_schemas.Contains((schema, partition.Partition.Value)) && !Sending(sends, schema, partition.Partition.Value))
                {
                    var record = Utf8(json => LogBatchJson.WriteSchema(json, batch.Schema));
                    sends.Add((writer.ProduceAsync(partition, new Message<byte[], byte[]> { Key = key, Value = record }, cancellationToken), null, schema, partition.Partition.Value));
                }

                sends.Add((writer.ProduceAsync(partition, new Message<byte[], byte[]> { Key = key, Value = value }, cancellationToken), batch, null, 0));
            }
        }

        Exception? failure = null;
        foreach (var (delivery, batch, schema, partition) in sends)
        {
            try
            {
                await delivery.ConfigureAwait(false);
                if (schema is not null)
                {
                    lock (_gate)
                    {
                        _schemas.Add((schema, partition));
                    }
                }
            }
            catch (ProduceException<byte[], byte[]> ex) when (batch is not null && ex.Error.Code == ErrorCode.MsgSizeTooLarge)
            {
                (rejected ??= new()).Add(batch);
                reason ??= ex;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failure ??= ex;
            }
        }

        if (failure is not null)
        {
            throw new IOException($"Writing log batches to Kafka topic {_topic} failed: {failure.Message}", failure);
        }

        if (rejected is not null)
        {
            throw new LogBatchRejectedException(rejected, reason);
        }
    }

    public void Dispose()
    {
        if (_writer.IsValueCreated)
        {
            _writer.Value.Dispose();
        }
    }

    private int Partitions(IKafkaWriter writer)
    {
        lock (_gate)
        {
            if (_partitions > 0 && Stopwatch.GetElapsedTime(_partitionsRead) < MetadataAge)
            {
                return _partitions;
            }
        }

        var partitions = writer.Partitions(_topic, MetadataTimeout);
        lock (_gate)
        {
            _partitions = partitions;
            _partitionsRead = Stopwatch.GetTimestamp();
        }

        return partitions;
    }

    private static bool Sending(List<(Task<DeliveryResult<byte[], byte[]>>, LogBatch?, string? Schema, int Partition)> sends, string schema, int partition)
    {
        foreach (var send in sends)
        {
            if (send.Schema == schema && send.Partition == partition)
            {
                return true;
            }
        }

        return false;
    }

    private static byte[] Utf8(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            write(json);
        }

        return buffer.WrittenSpan.ToArray();
    }
}

/// <summary>What <see cref="KafkaLogSink"/> writes with: Confluent's producer, or a test's.</summary>
internal interface IKafkaWriter : IDisposable
{
    /// <inheritdoc cref="IKafkaReader.Partitions"/>
    int Partitions(string topic, TimeSpan timeout);

    /// <summary>Queues <paramref name="message"/>; the task completes when it is acknowledged.</summary>
    /// <exception cref="ProduceException{TKey, TValue}">It was not written.</exception>
    Task<DeliveryResult<byte[], byte[]>> ProduceAsync(TopicPartition partition, Message<byte[], byte[]> message, CancellationToken cancellationToken);
}

internal sealed class ConfluentWriter : IKafkaWriter
{
    private readonly IProducer<byte[], byte[]> _producer;
    private readonly IAdminClient _admin;

    public ConfluentWriter(IEnumerable<KeyValuePair<string, string>> configuration)
    {
        _producer = new ProducerBuilder<byte[], byte[]>(configuration).Build();
        _admin = new DependentAdminClientBuilder(_producer.Handle).Build();
    }

    public int Partitions(string topic, TimeSpan timeout)
    {
        var metadata = _admin.GetMetadata(topic, timeout);
        var found = metadata.Topics.Count == 1 ? metadata.Topics[0] : null;
        if (found is null || found.Error.IsError || found.Partitions.Count == 0)
        {
            throw new KafkaException(found?.Error ?? new Error(ErrorCode.UnknownTopicOrPart));
        }

        return found.Partitions.Count;
    }

    public Task<DeliveryResult<byte[], byte[]>> ProduceAsync(TopicPartition partition, Message<byte[], byte[]> message, CancellationToken cancellationToken) =>
        _producer.ProduceAsync(partition, message, cancellationToken);

    public void Dispose()
    {
        _producer.Flush(TimeSpan.FromSeconds(10));
        _admin.Dispose();
        _producer.Dispose();
    }
}
