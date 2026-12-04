using Confluent.Kafka;
using StrataRec.Kafka;

namespace StrataRec.UnitTests.Kafka;

public sealed class KafkaTopicTests
{
    [Theory]
    [InlineData(false, ErrorCode.NoError, 0, ErrorCode.UnknownTopicOrPart)]
    [InlineData(true, ErrorCode.TopicAuthorizationFailed, 3, ErrorCode.TopicAuthorizationFailed)]
    [InlineData(true, ErrorCode.NoError, 0, ErrorCode.LeaderNotAvailable)]
    [InlineData(true, ErrorCode.NoError, 3, ErrorCode.NoError)]
    public void ATopicsPartitions_AreOneOrMore_OrTheReasonThereAreNone(bool listed, ErrorCode error, int partitions, ErrorCode expected)
    {
        var parts = new List<PartitionMetadata>();
        for (var p = 0; p < partitions; p++)
        {
            parts.Add(new PartitionMetadata(p, 1, [1], [1], new Error(ErrorCode.NoError)));
        }

        var metadata = new Metadata([], listed ? [new TopicMetadata("updates", parts, new Error(error))] : [], 1, "broker");

        if (expected == ErrorCode.NoError)
        {
            Assert.Equal(partitions, KafkaTopic.Partitions(metadata));
        }
        else
        {
            Assert.Equal(expected, Assert.Throws<KafkaException>(() => KafkaTopic.Partitions(metadata)).Error.Code);
        }
    }
}
