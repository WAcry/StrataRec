using Confluent.Kafka;

namespace StrataRec.Kafka;

/// <summary>What <c>kafka@1</c> reads a topic with: Confluent's consumer, or a test's.</summary>
internal interface IKafkaReader : IDisposable
{
    /// <summary>The number of the topic's partitions, numbered from 0.</summary>
    /// <exception cref="KafkaException">The topic does not exist (<see cref="ErrorCode.UnknownTopicOrPart"/>), or the
    /// cluster did not answer.</exception>
    int Partitions(string topic, TimeSpan timeout);

    /// <summary>The partition's first offset and the offset after its last message the consumer may read.</summary>
    (long Low, long High) Watermarks(string topic, int partition, TimeSpan timeout);

    /// <summary>Reads each partition from its offset in <paramref name="from"/>; a negative one is the partition's first.</summary>
    void Assign(string topic, ReadOnlySpan<long> from);

    /// <summary>The next message or end of a partition (<see cref="ConsumeResult{TKey, TValue}.IsPartitionEOF"/>); null
    /// when none came within <paramref name="timeout"/>.</summary>
    /// <exception cref="ConsumeException">With <see cref="ErrorCode.Local_AutoOffsetReset"/>: an offset assigned is not
    /// in the partition any more.</exception>
    ConsumeResult<byte[]?, byte[]?>? Consume(TimeSpan timeout);
}

internal sealed class ConfluentReader : IKafkaReader
{
    private readonly IConsumer<byte[]?, byte[]?> _consumer;
    private readonly IAdminClient _admin;

    public ConfluentReader(IEnumerable<KeyValuePair<string, string>> configuration)
    {
        _consumer = new ConsumerBuilder<byte[]?, byte[]?>(configuration).Build();
        _admin = new DependentAdminClientBuilder(_consumer.Handle).Build();
    }

    public int Partitions(string topic, TimeSpan timeout)
    {
        var metadata = _admin.GetMetadata(topic, timeout);
        var found = metadata.Topics.Count == 1 ? metadata.Topics[0] : null;
        if (found is null || found.Error.IsError)
        {
            throw new KafkaException(found?.Error ?? new Error(ErrorCode.UnknownTopicOrPart));
        }

        return found.Partitions.Count;
    }

    public (long Low, long High) Watermarks(string topic, int partition, TimeSpan timeout)
    {
        var offsets = _consumer.QueryWatermarkOffsets(new TopicPartition(topic, partition), timeout);
        return (offsets.Low.Value, offsets.High.Value);
    }

    public void Assign(string topic, ReadOnlySpan<long> from)
    {
        var assignment = new List<TopicPartitionOffset>(from.Length);
        for (var p = 0; p < from.Length; p++)
        {
            assignment.Add(new TopicPartitionOffset(topic, p, from[p] < 0 ? Offset.Beginning : new Offset(from[p])));
        }

        _consumer.Assign(assignment);
    }

    public ConsumeResult<byte[]?, byte[]?>? Consume(TimeSpan timeout) => _consumer.Consume(timeout);

    public void Dispose()
    {
        _admin.Dispose();
        _consumer.Dispose();
    }
}
