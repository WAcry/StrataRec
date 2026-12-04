using System.Diagnostics;
using System.Globalization;
using Confluent.Kafka;
using StrataRec.Core.Diagnostics;
using StrataRec.Core.Keys;
using StrataRec.Features.Local;

namespace StrataRec.Kafka;

internal sealed class KafkaUpdateSource : IFeatureUpdateSource
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(30);

    private readonly string _topic;
    private readonly Func<CancellationToken, ValueTask<IKafkaReader>> _open;
    private readonly IFeatureUpdateSource? _snapshot;
    private readonly Func<IFeatureTableWriter, IKafkaMessageDecoder> _decoder;
    private readonly TimeSpan _checkpointEvery;

    public KafkaUpdateSource(
        string topic, Func<CancellationToken, ValueTask<IKafkaReader>> open, IFeatureUpdateSource? snapshot,
        Func<IFeatureTableWriter, IKafkaMessageDecoder> decoder, TimeSpan checkpointEvery)
    {
        _topic = topic;
        _open = open;
        _snapshot = snapshot;
        _decoder = decoder;
        _checkpointEvery = checkpointEvery;
    }

    public string SourceType => KafkaUpdateSourceFactory.TypeName;

    public async Task RunAsync(UpdatePosition from, IFeatureTableWriter writer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(writer);
        using var reader = await _open(cancellationToken).ConfigureAwait(false);
        int partitions;
        try
        {
            partitions = reader.Partitions(_topic, MetadataTimeout);
        }
        catch (KafkaException ex) when (ex.Error.Code == ErrorCode.UnknownTopicOrPart)
        {
            throw new FeatureUpdateException("topic " + _topic, string.Empty, "The topic does not exist.",
                "create the topic, or correct 'topic' in the binding", ex);
        }

        var decoder = _decoder(writer);
        var position = from;
        while (true)
        {
            var reloading = position.IsEmpty;
            if (reloading)
            {
                position = _snapshot is null ? Begin(writer) : await LoadSnapshotAsync(_snapshot, writer, cancellationToken).ConfigureAwait(false);
            }

            var start = position;
            var (gone, inReload) = await Task.Factory.StartNew(
                    () => Consume(reader, partitions, start, reloading, writer, decoder, cancellationToken),
                    cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                .ConfigureAwait(false);

            // An offset the topic no longer has: what the table missed is only in a newer snapshot.
            if (_snapshot is null || inReload)
            {
                throw Gone(gone, inReload);
            }

            position = UpdatePosition.Empty;
        }
    }

    private static UpdatePosition Begin(IFeatureTableWriter writer)
    {
        writer.BeginReload();
        return UpdatePosition.Empty;
    }

    /// <summary>Loads the snapshot into a reload it leaves open; returns the position the snapshot covers.</summary>
    private static async Task<UpdatePosition> LoadSnapshotAsync(IFeatureUpdateSource snapshot, IFeatureTableWriter writer, CancellationToken cancellationToken)
    {
        var held = new HeldReload(writer);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var run = snapshot.RunAsync(UpdatePosition.Empty, held, stop.Token);
        await Task.WhenAny(run, held.Completed).ConfigureAwait(false);
        if (!held.Completed.IsCompleted)
        {
            await run.ConfigureAwait(false);
            throw new InvalidOperationException($"{snapshot.SourceType} returned without loading a snapshot.");
        }

        await stop.CancelAsync().ConfigureAwait(false); // a snapshot source that reloads would load again
        try
        {
            await run.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }

        return await held.Completed.ConfigureAwait(false);
    }

    /// <summary>Reads the topic until cancelled; returns the partition and offset the topic no longer has, and whether
    /// the reload was still open then.</summary>
    private (TopicPartitionOffset At, bool InReload) Consume(
        IKafkaReader reader, int partitions, UpdatePosition start, bool reloading, IFeatureTableWriter writer, IKafkaMessageDecoder decoder,
        CancellationToken cancellationToken)
    {
        var next = new long[partitions];
        for (var p = 0; p < partitions; p++)
        {
            next[p] = start.OffsetOf(p);
        }

        reader.Assign(_topic, next);
        var behind = 0;
        var end = new long[reloading ? partitions : 0];
        for (var p = 0; p < end.Length; p++)
        {
            end[p] = reader.HighWatermark(_topic, p, MetadataTimeout);
            behind += next[p] < end[p] ? 1 : 0;
        }

        if (reloading && behind == 0)
        {
            writer.CompleteReload(Position(next));
            reloading = false;
        }

        KeyValuePair<string, object?>[] tags = [new(StrataRecTags.Source, writer.Schema.Source), new(StrataRecTags.Entity, writer.Schema.Entity)];
        var checkpointed = Stopwatch.GetTimestamp();
        var moved = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConsumeResult<byte[]?, byte[]?>? message;
            try
            {
                message = reader.Consume(Poll);
            }
            catch (ConsumeException ex) when (ex.Error.Code == ErrorCode.Local_AutoOffsetReset)
            {
                // The consumer may still report the offsets of an earlier assignment: only where a partition is now counts.
                if (ex.ConsumerRecord?.TopicPartitionOffset is { } at && at.Partition.Value is var p && p >= 0 && p < partitions && at.Offset.Value == next[p])
                {
                    return (at, reloading);
                }

                continue;
            }

            if (message is not null)
            {
                var p = message.Partition.Value;
                var after = message.Offset.Value;
                if (!message.IsPartitionEOF)
                {
                    Apply(message, writer, decoder, reloading ? null : tags);
                    after++;
                }

                if (after > next[p])
                {
                    var was = next[p];
                    next[p] = after;
                    moved = true;
                    if (reloading && was < end[p] && after >= end[p] && --behind == 0)
                    {
                        writer.CompleteReload(Position(next));
                        reloading = false;
                        moved = false;
                        checkpointed = Stopwatch.GetTimestamp();
                    }
                }
            }

            if (moved && !reloading && Stopwatch.GetElapsedTime(checkpointed) >= _checkpointEvery)
            {
                writer.Checkpoint(Position(next));
                moved = false;
                checkpointed = Stopwatch.GetTimestamp();
            }
        }
    }

    private void Apply(ConsumeResult<byte[]?, byte[]?> message, IFeatureTableWriter writer, IKafkaMessageDecoder decoder, KeyValuePair<string, object?>[]? lagTags)
    {
        try
        {
            decoder.Write(message);
        }
        catch (FeatureUpdateException ex)
        {
            writer.Drop(new FeatureUpdateException(
                string.Create(CultureInfo.InvariantCulture, $"topic {_topic} partition {message.Partition.Value} offset {message.Offset.Value}"),
                ex.Pointer, ex.Reason, ex.Hint, ex.InnerException));
            return;
        }

        if (lagTags is not null && message.Message.Timestamp.Type != TimestampType.NotAvailable)
        {
            var lagMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - message.Message.Timestamp.UnixTimestampMs;
            StrataRecMetrics.LocalUpdateLag.Record(Math.Max(0, lagMs) / 1000.0, lagTags);
        }
    }

    private static UpdatePosition Position(long[] next)
    {
        var offsets = new PartitionOffset[next.Length];
        for (var p = 0; p < next.Length; p++)
        {
            offsets[p] = new PartitionOffset(p, next[p]);
        }

        return new UpdatePosition(offsets);
    }

    private FeatureUpdateException Gone(TopicPartitionOffset at, bool reloading)
    {
        var where = string.Create(CultureInfo.InvariantCulture, $"topic {_topic} partition {at.Partition.Value}");
        var offset = at.Offset.Value.ToString(CultureInfo.InvariantCulture);
        return reloading && _snapshot is not null
            ? new FeatureUpdateException(where, string.Empty,
                $"The snapshot covers the topic up to offset {offset}, which the topic no longer has: the updates after the snapshot are gone.",
                "publish a newer snapshot, within what the topic keeps; or keep the topic's messages longer than snapshots are apart")
            : new FeatureUpdateException(where, string.Empty,
                $"The topic no longer has offset {offset}, where the table is: the updates after it are gone.",
                "add a snapshot to the binding, which the source then loads again; or keep the topic's messages longer (a compacted topic keeps every key's latest)");
    }

    /// <summary>Passes a snapshot source's writes to the table's writer, but holds its reload open, for the topic.</summary>
    private sealed class HeldReload(IFeatureTableWriter inner) : IFeatureTableWriter
    {
        private readonly TaskCompletionSource<UpdatePosition> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<UpdatePosition> Completed => _completed.Task;

        public LocalTableSchema Schema => inner.Schema;

        public RecordBuilder Begin(long key, long version) => inner.Begin(key, version);

        public RecordBuilder Begin(ReadOnlySpan<char> key, long version) => inner.Begin(key, version);

        public RecordBuilder Begin(in EntityKey key, long version) => inner.Begin(key, version);

        public RecordBuilder Begin(ReadOnlySpan<EntityKey> key, long version) => inner.Begin(key, version);

        public bool Delete(long key, long version) => inner.Delete(key, version);

        public bool Delete(ReadOnlySpan<char> key, long version) => inner.Delete(key, version);

        public bool Delete(in EntityKey key, long version) => inner.Delete(key, version);

        public bool Delete(ReadOnlySpan<EntityKey> key, long version) => inner.Delete(key, version);

        public void Checkpoint(UpdatePosition position) =>
            throw new InvalidOperationException("A snapshot source of kafka@1 loads the snapshot in one reload: it writes no checkpoint.");

        public void Drop(FeatureUpdateException reason) => inner.Drop(reason);

        public void BeginReload() => inner.BeginReload();

        public void CompleteReload(UpdatePosition position) => _completed.TrySetResult(position);

        public void AbortReload() => inner.AbortReload();
    }
}
