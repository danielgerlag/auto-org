using AutoOrg.Core;
using Confluent.Kafka;
using Moq;
using Xunit;

namespace AutoOrg.Messaging.Kafka.Tests;

public class KafkaTests
{
    private static IMessagingProvider Create(string servers) =>
        MessagingProviders.Discover([typeof(KafkaProviderFactory).Assembly])["kafka"].Create(
            new MessagingConnection("bus", "kafka", new Dictionary<string, string> { ["bootstrap_servers"] = servers }));

    [Fact]
    public async Task AdmissionExceptionRewindsAndRejectStopsWithoutCommit()
    {
        var consumer = new Mock<IConsumer<byte[], byte[]>>(MockBehavior.Strict);
        var record = new ConsumeResult<byte[], byte[]>
        {
            Topic = "events", Partition = 2, Offset = 17,
            Message = new() { Value = [1], Headers = new Headers { { "autoorg-id", "spoof"u8.ToArray() } } }
        };
        consumer.Setup(c => c.Consume(CancellationToken.None)).Returns(record);
        consumer.Setup(c => c.Seek(record.TopicPartitionOffset));
        var seen = new List<string>();
        await Assert.ThrowsAsync<InvalidDataException>(() => KafkaProvider.ConsumeAsync(consumer.Object, (m, _) =>
        {
            seen.Add(m.Id);
            if (seen.Count == 1) throw new IOException();
            return Task.FromResult(AdmissionDisposition.Reject);
        }, CancellationToken.None));
        consumer.Verify(c => c.Seek(record.TopicPartitionOffset), Times.Once);
        Assert.Equal(["kafka:events:2:17", "kafka:events:2:17"], seen);
    }

    [Fact]
    public async Task CancellationDuringPollDoesNotAdmitOrCommit()
    {
        using var stop = new CancellationTokenSource();
        var consumer = new Mock<IConsumer<byte[], byte[]>>(MockBehavior.Strict);
        consumer.Setup(c => c.Consume(stop.Token)).Callback(stop.Cancel).Returns(new ConsumeResult<byte[], byte[]>());
        var admit = new Mock<Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>>>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            KafkaProvider.ConsumeAsync(consumer.Object, admit.Object, stop.Token));
        admit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MissingGroupFailsBeforeStartingConsumer()
    {
        await using var provider = Create("localhost:9092");
        await Assert.ThrowsAsync<OrgBindingsValidationException>(() => provider.RunAsync(
            new("in", "bus", "Event", "Actor", "external", new Dictionary<string, string> { ["topic"] = "events" }),
            (_, _) => Task.FromResult(AdmissionDisposition.Accept), CancellationToken.None));
    }

    private sealed class LocalKafkaFactAttribute : FactAttribute
    {
        public LocalKafkaFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AUTOORG_KAFKA_BOOTSTRAP_SERVERS")))
                Skip = "Set AUTOORG_KAFKA_BOOTSTRAP_SERVERS to a disposable local broker.";
        }
    }

    [LocalKafkaFact]
    public async Task LocalBrokerConfirmsOutputRetriesFirstRecordAndLeavesRejectedOffset()
    {
        var servers = Environment.GetEnvironmentVariable("AUTOORG_KAFKA_BOOTSTRAP_SERVERS")!;
        var topic = $"autoorg-{Guid.NewGuid():N}";
        await using var provider = Create(servers);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var output = new MessagingOutput("out", "bus", "Event", new Dictionary<string, string> { ["topic"] = topic });
        foreach (var body in new byte[] { 1, 2 })
            await provider.SendAsync(output, new("shared", [body], new Dictionary<string, string> { ["kind"] = "test" },
                new Dictionary<string, string>(), "key"), timeout.Token);
        var input = new MessagingInput("in", "bus", "Event", "Actor", "external",
            new Dictionary<string, string> { ["topic"] = topic, ["group_id"] = topic });
        var seen = new List<BrokerMessage>();
        await Assert.ThrowsAsync<InvalidDataException>(() => provider.RunAsync(input, (m, _) =>
        {
            seen.Add(m);
            return Task.FromResult(seen.Count switch
            {
                1 => AdmissionDisposition.Retry, 2 => AdmissionDisposition.Accept, _ => AdmissionDisposition.Reject
            });
        }, timeout.Token));
        Assert.Equal(new byte[] { 1, 1, 2 }, seen.Select(m => Assert.Single(m.Body)));
        Assert.Equal(seen[0].Id, seen[1].Id);
        Assert.NotEqual(seen[1].Id, seen[2].Id);
        Assert.Equal("key", seen[0].Key);
        Assert.Equal("test", seen[0].Headers["kind"]);
        Assert.Equal("shared", seen[0].Headers["autoorg-id"]);
        using var probe = new ConsumerBuilder<byte[], byte[]>(new ConsumerConfig
            { BootstrapServers = servers, GroupId = topic, EnableAutoCommit = false }).Build();
        var partition = new TopicPartition(topic, int.Parse(seen[2].Metadata["partition"]));
        Assert.Equal(long.Parse(seen[2].Metadata["offset"]),
            probe.Committed([partition], TimeSpan.FromSeconds(5)).Single().Offset.Value);
    }
}
