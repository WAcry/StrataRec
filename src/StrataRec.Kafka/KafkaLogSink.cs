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
    /// in-sync replica, and a partition's messages stay in the order they were written; and <c>batch.num.messages</c>
    /// to 1, so a batch the topic refuses as too large is too large alone. It refuses those (and <c>acks</c> by any of
    /// its names), and the .NET client's <c>dotnet.producer.…</c> options.
    /// </summary>
    public Dictionary<string, string> Properties { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Writes log batches to a Kafka topic, one message per batch in the JSON encoding of <see cref="LogBatchJson"/>, keyed
/// by the request id; a request's batches go to one partition while the topic's partitions stay as many. Before the
/// first batch of a schema in a partition, the partition gets the schema's record (<see cref="LogBatchJson.WriteSchema"/>),
/// as <see cref="JsonLinesLogSink"/> writes it before the first in its file: a batch is sent once its schema's record
/// is acknowledged. The record is written again before a batch once the last one is five minutes old, so a reader that
/// starts where retention left the topic can read every batch but those of its first five minutes, whose schema's
/// record may be gone.
/// </summary>
/// <remarks>
/// A write returns once its batches are acknowledged. A batch larger than the topic takes is rejected
/// (<see cref="LogBatchRejectedException"/>) once the others are written; any other failure fails the write, so durable
/// batches are written again: a reader may see a batch twice, and tells them apart by producer and sequence number.
/// Partitions added to the topic are used within five minutes. Dispose the sink after its last write: it waits up to
/// ten seconds for what is queued.
/// </remarks>
public sealed class KafkaLogSink : ILogSink, IDisposable
{
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MetadataAge = TimeSpan.FromMinutes(5);

    private readonly string _topic;
    private readonly Lazy<IKafkaWriter> _writer;
    private readonly object _gate = new();
    private readonly Dictionary<(string Schema, int Partition), (Task Write, long Started)> _schemas = new();
    private readonly TimeSpan _schemaEvery;
    private int _partitions;
    private long _partitionsRead;
    private int _disposed;

    public KafkaLogSink(KafkaLogSinkOptions options)
        : this(options, static configuration => new ConfluentWriter(configuration), MetadataAge)
    {
    }

    internal KafkaLogSink(KafkaLogSinkOptions options, Func<IReadOnlyList<KeyValuePair<string, string>>, IKafkaWriter> writer, TimeSpan schemaEvery)
    {
        _schemaEvery = schemaEvery;
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrEmpty(options.Topic))
        {
            throw new ArgumentException("Topic is empty: name the topic the batches are written to.", nameof(options));
        }

        if (!options.Properties.ContainsKey("bootstrap.servers"))
        {
            throw new ArgumentException("Properties has no 'bootstrap.servers': add the brokers to start from.", nameof(options));
        }

        foreach (var name in options.Properties.Keys)
        {
            if (name is "enable.idempotence" or "acks" or "request.required.acks" or "topic.acks" or "topic.request.required.acks" or "batch.num.messages"
                || name.StartsWith("dotnet.producer.", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Properties sets '{name}', which the sink sets itself: drop it.", nameof(options));
            }
        }

        _topic = options.Topic;
        var configuration = new List<KeyValuePair<string, string>>(options.Properties) { new("enable.idempotence", "true"), new("batch.num.messages", "1") };
        _writer = new Lazy<IKafkaWriter>(() => writer(configuration), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public async ValueTask WriteAsync(IReadOnlyList<LogBatch> batches, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batches);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var writer = _writer.Value;
        var partitions = Partitions(writer);
        List<LogBatch>? rejected = null;
        Exception? reason = null;
        var messages = new List<(LogBatch Batch, TopicPartition Partition, Message<byte[], byte[]> Message, Task Schema)>(batches.Count);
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
            messages.Add((batch, partition, new Message<byte[], byte[]> { Key = key, Value = value }, Schema(writer, batch, partition, key)));
        }

        Exception? failure = null;
        var sends = new List<(LogBatch Batch, Task<DeliveryResult<byte[], byte[]>> Delivery)>(messages.Count);
        foreach (var (batch, partition, message, schema) in messages)
        {
            try
            {
                await schema.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ProduceException<byte[], byte[]> ex) when (ex.Error.Code == ErrorCode.MsgSizeTooLarge)
            {
                (rejected ??= new()).Add(batch);
                reason ??= ex;
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failure ??= ex;
            }

            if (failure is null)
            {
                sends.Add((batch, writer.ProduceAsync(partition, message, cancellationToken)));
            }
        }

        foreach (var (batch, delivery) in sends)
        {
            try
            {
                await delivery.ConfigureAwait(false);
            }
            catch (ProduceException<byte[], byte[]> ex) when (ex.Error.Code == ErrorCode.MsgSizeTooLarge)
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
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _writer.IsValueCreated)
        {
            _writer.Value.Dispose();
        }
    }

    /// <summary>The write of the batch's schema record to the partition, one for every write that needs it; written
    /// again after it failed, or once it is older than <see cref="_schemaEvery"/>.</summary>
    private Task Schema(IKafkaWriter writer, LogBatch batch, TopicPartition partition, byte[] key)
    {
        var at = (batch.Schema.Id, partition.Partition.Value);
        lock (_gate)
        {
            if (_schemas.TryGetValue(at, out var known) && !known.Write.IsFaulted && !known.Write.IsCanceled
                && (!known.Write.IsCompleted || Stopwatch.GetElapsedTime(known.Started) < _schemaEvery))
            {
                if (known.Write.IsCompletedSuccessfully && known.Write != Task.CompletedTask)
                {
                    _schemas[at] = (Task.CompletedTask, known.Started); // the delivery result holds the record
                }

                return known.Write;
            }

            var record = Utf8(json => LogBatchJson.WriteSchema(json, batch.Schema));
            var write = writer.ProduceAsync(partition, new Message<byte[], byte[]> { Key = key, Value = record }, CancellationToken.None);
            _schemas[at] = (write, Stopwatch.GetTimestamp());
            return write;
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
