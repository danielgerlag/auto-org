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
        consumer.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(record);
        consumer.Setup(c => c.Seek(record.TopicPartitionOffset));
        var seen = new List<string>();
        await Assert.ThrowsAsync<InvalidDataException>(() => KafkaProvider.ConsumeAsync(consumer.Object, (m, _) =>
        {
            seen.Add(m.Id);
            if (seen.Count == 1) throw new IOException();
            return Task.FromResult(AdmissionDisposition.Reject);
        }, CancellationToken.None, _ => Assert.Fail(), () => Task.CompletedTask));
        consumer.Verify(c => c.Seek(record.TopicPartitionOffset), Times.Once);
        Assert.Equal(["kafka:events:2:17", "kafka:events:2:17"], seen);
    }

    [Fact]
    public async Task CancellationDuringPollDoesNotAdmitOrCommit()
    {
        using var stop = new CancellationTokenSource();
        var consumer = new Mock<IConsumer<byte[], byte[]>>(MockBehavior.Strict);
        consumer.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Callback(stop.Cancel).Returns(new ConsumeResult<byte[], byte[]>());
        var admit = new Mock<Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>>>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            KafkaProvider.ConsumeAsync(consumer.Object, admit.Object, stop.Token, _ => Assert.Fail(), () => Task.CompletedTask));
        admit.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownDuringProbeLeavesAdminPollThreadBeforeCleanup(bool fail)
    {
        using var stop = new CancellationTokenSource();
        var consumer = new Mock<IConsumer<byte[], byte[]>>();
        var probe = new TaskCompletionSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int cleanupThread = 0;
        var run = Task.Run(async () =>
        {
            try
            {
                var loop = KafkaProvider.ConsumeAsync(consumer.Object, (_, _) => throw new InvalidOperationException(),
                    stop.Token, _ => Assert.Fail(), () => probe.Task, TimeSpan.Zero);
                started.SetResult();
                await loop;
            }
            finally { cleanupThread = Environment.CurrentManagedThreadId; }
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await stop.CancelAsync();
        // Simulate the dedicated poll thread completing its task with inline continuations.
        var poll = new Thread(() =>
        {
            if (fail) probe.SetException(new IOException("probe failed"));
            else probe.SetResult();
        });
        poll.Start();
        if (fail) await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        else await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(poll.ManagedThreadId, cleanupThread);
        consumer.Verify(c => c.Consume(It.IsAny<TimeSpan>()), Times.Once);
    }

    [Fact]
    public async Task MissingGroupFailsBeforeStartingConsumer()
    {
        await using var provider = Create("localhost:9092");
        await Assert.ThrowsAsync<OrgBindingsValidationException>(() => provider.RunAsync(
            new("in", "bus", "Event", "Actor", "external", new Dictionary<string, string> { ["topic"] = "events" }),
            (_, _) => Task.FromResult(AdmissionDisposition.Accept), CancellationToken.None));
    }

    private static readonly MessagingConnection Unreachable = new("bus", "kafka",
        new Dictionary<string, string> { ["bootstrap_servers"] = "127.0.0.1:1" });

    [Theory]
    [InlineData("topic")]
    [InlineData("group_id")]
    public void ValidateRequiresInputOptions(string missing)
    {
        var options = new Dictionary<string, string> { ["topic"] = "events", ["group_id"] = "workers" };
        options.Remove(missing);
        var input = new MessagingInput("in", "bus", "Event", "Actor", "external", options);
        var ex = Assert.Throws<OrgBindingsValidationException>(() =>
            new KafkaProviderFactory().Validate(Unreachable, [input], []));
        Assert.Contains(missing, ex.Message);
    }

    [Theory]
    [InlineData("events", "not-an-id")]
    [InlineData("events", "AAAAAAAAAAAAAAAAAAAAAB")]
    [InlineData("events", "AAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("^orders-.*", "AAAAAAAAAAAAAAAAAAAAAQ")]
    public async Task TopicPinRequiresLiteralTopicAndKafkaId(string topic, string id)
    {
        var input = new MessagingInput("in", "bus", "Event", "Actor", "external",
            new Dictionary<string, string> { ["topic"] = topic, ["group_id"] = "g", ["topic_id"] = id });
        var error = Assert.Throws<OrgBindingsValidationException>(() =>
            new KafkaProviderFactory().Validate(Unreachable, [input], []));
        Assert.Contains("topic_id", error.Message);
        await using var provider = new KafkaProviderFactory().Create(Unreachable);
        await Assert.ThrowsAsync<OrgBindingsValidationException>(() =>
            provider.RunAsync(input, (_, _) => throw new InvalidOperationException(), new CancellationToken(true)));
    }

    [Fact]
    public void ValidateRequiresOutputTopic()
    {
        var output = new MessagingOutput("out", "bus", "Event", new Dictionary<string, string>());
        var ex = Assert.Throws<OrgBindingsValidationException>(() =>
            new KafkaProviderFactory().Validate(Unreachable, [], [output]));
        Assert.Contains("topic", ex.Message);
    }

    [Fact]
    public async Task DeletedTopicWarnsAndResumesPollingWithoutAdmission()
    {
        using var stop = new CancellationTokenSource();
        var consumer = new Mock<IConsumer<byte[], byte[]>>(MockBehavior.Strict);
        var error = new Error(ErrorCode.UnknownTopicOrPart);
        consumer.SetupSequence(c => c.Consume(It.IsAny<TimeSpan>()))
            .Throws(new ConsumeException(new(), error))
            .Returns(() => { stop.Cancel(); return null!; });
        var warnings = new List<Error>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            KafkaProvider.ConsumeAsync(consumer.Object, (_, _) => throw new InvalidOperationException(),
                stop.Token, warnings.Add, () => Task.CompletedTask));
        Assert.Same(error, Assert.Single(warnings));
    }

    [Theory]
    [InlineData(false, ErrorCode.GroupCoordinatorNotAvailable)]
    [InlineData(true, ErrorCode.GroupCoordinatorNotAvailable)]
    [InlineData(false, ErrorCode.Local_State)]
    public async Task TransientCommitFailureRejoinsAtCommittedOffsetWithoutProbingRegex(bool partitionError, ErrorCode code)
    {
        const string pattern = "^orders-.*";
        var record = new ConsumeResult<byte[], byte[]>
        {
            Topic = "orders-us", Partition = 1, Offset = 7, Message = new() { Value = [1] }
        };
        var error = new Error(code);
        var first = new Mock<IConsumer<byte[], byte[]>>();
        var second = new Mock<IConsumer<byte[], byte[]>>();
        first.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(record);
        first.Setup(c => c.Commit(record)).Throws(partitionError
            ? new TopicPartitionOffsetException([new(record.TopicPartitionOffset, error)])
            : new KafkaException(error));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        second.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(record);
        second.Setup(c => c.Commit(record)).Callback(stop.Cancel);
        var consumers = new Queue<IConsumer<byte[], byte[]>>([first.Object, second.Object]);
        var seen = new List<string>();
        var warnings = new List<Error>();
        await KafkaProvider.RunSubscriptionAsync(pattern, (message, _) =>
        {
            seen.Add(message.Id);
            return Task.FromResult(AdmissionDisposition.Accept);
        }, stop.Token, warnings.Add, consumers.Dequeue);

        Assert.Equal(code == ErrorCode.Local_State ? ErrorCode.Local_AssignmentLost : code, Assert.Single(warnings).Code);
        Assert.Equal(["kafka:orders-us:1:7", "kafka:orders-us:1:7"], seen);
        foreach (var consumer in new[] { first, second })
        {
            consumer.Verify(c => c.Subscribe(pattern), Times.Once);
            consumer.VerifyGet(c => c.Handle, Times.Never);
            consumer.Verify(c => c.Consume(It.IsAny<TimeSpan>()), Times.Once);
            consumer.Verify(c => c.Commit(record), Times.Once);
            consumer.Verify(c => c.Close(), Times.Once);
        }
    }

    [Theory]
    [InlineData(ErrorCode.Local_Transport, true)]
    [InlineData(ErrorCode.GroupAuthorizationFailed, false)]
    public async Task FatalOrPermanentCommitFailureStopsConsumer(ErrorCode code, bool fatal)
    {
        var record = new ConsumeResult<byte[], byte[]>
        {
            Topic = "orders-us", Partition = 1, Offset = 7, Message = new() { Value = [1] }
        };
        var consumer = new Mock<IConsumer<byte[], byte[]>>();
        consumer.Setup(c => c.Consume(It.IsAny<TimeSpan>())).Returns(record);
        var failure = new KafkaException(new Error(code, "commit failed", fatal));
        consumer.Setup(c => c.Commit(record)).Throws(failure);
        var ex = await Assert.ThrowsAsync<KafkaException>(() => KafkaProvider.RunSubscriptionAsync(
            "^orders-.*", (_, _) => Task.FromResult(AdmissionDisposition.Accept), CancellationToken.None,
            _ => Assert.Fail(), () => consumer.Object));
        Assert.Same(failure, ex);
        consumer.Verify(c => c.Close(), Times.Once);
    }

    [Fact]
    public async Task UnreachableBrokerRaisesWarningWithTopic()
    {
        var warning = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = new KafkaProviderFactory().Create(Unreachable, message => warning.TrySetResult(message));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = provider.RunAsync(new("in", "bus", "Event", "Actor", "external",
            new Dictionary<string, string> { ["topic"] = "events", ["group_id"] = "workers" }),
            (_, _) => throw new InvalidOperationException(), stop.Token);
        try { Assert.Contains("events", await warning.Task.WaitAsync(stop.Token)); }
        finally
        {
            await stop.CancelAsync();
            try { await run; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    [Fact]
    public async Task ConcurrentSendsEnqueueBeforeFirstConfirmation()
    {
        var producer = new Mock<IProducer<byte[], byte[]>>();
        var confirmation = new TaskCompletionSource<DeliveryResult<byte[], byte[]>>();
        producer.Setup(p => p.ProduceAsync("events", It.IsAny<Message<byte[], byte[]>>(), It.IsAny<CancellationToken>()))
            .Returns(confirmation.Task);
        await using var provider = new KafkaProvider("localhost", _ => Assert.Fail(), producer.Object);
        var output = new MessagingOutput("out", "bus", "Event", new Dictionary<string, string> { ["topic"] = "events" });
        Task Send(string id) => provider.SendAsync(output, new(id, [1], new Dictionary<string, string>(),
            new Dictionary<string, string>()), CancellationToken.None);
        var sends = Task.WhenAll(Send("one"), Send("two"));
        producer.Verify(p => p.ProduceAsync("events", It.IsAny<Message<byte[], byte[]>>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        Assert.False(sends.IsCompleted);
        confirmation.SetResult(new() { Status = PersistenceStatus.Persisted });
        await sends;
    }

    [Fact]
    public async Task DisposeCancelsPendingSendAndBoundsFlush()
    {
        var warnings = new List<string>();
        var provider = new KafkaProviderFactory().Create(Unreachable, warnings.Add);
        var output = new MessagingOutput("out", "bus", "Event", new Dictionary<string, string> { ["topic"] = "missing" });
        var send = provider.SendAsync(output, new("id", [1], new Dictionary<string, string>(),
            new Dictionary<string, string>()), CancellationToken.None);
        await Task.Run(async () => await provider.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(8));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        Assert.Contains(warnings, w => w.Contains("unconfirmed"));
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
    public async Task ReplacementTopicCannotReuseAnInboxIdentity()
    {
        var servers = Environment.GetEnvironmentVariable("AUTOORG_KAFKA_BOOTSTRAP_SERVERS")!;
        var topic = $"identity-{Guid.NewGuid():N}";
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = servers }).Build();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        async Task<string> CreateTopic(string? previous)
        {
            while (true)
            {
                try
                {
                    await admin.CreateTopicsAsync([new() { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }])
                        .WaitAsync(stop.Token);
                    break;
                }
                catch (Confluent.Kafka.Admin.CreateTopicsException ex)
                    when (ex.Results.Single().Error.Code == ErrorCode.TopicAlreadyExists)
                {
                    await Task.Delay(200, stop.Token);
                }
            }
            while (true)
            {
                try
                {
                    var description = await admin.DescribeTopicsAsync(TopicCollection.OfTopicNames([topic])).WaitAsync(stop.Token);
                    var id = description.TopicDescriptions.Single().TopicId.ToString();
                    if (id != previous) return id;
                }
                catch (Confluent.Kafka.Admin.DescribeTopicsException ex)
                    when (ex.Results.TopicDescriptions.Single().Error.Code == ErrorCode.UnknownTopicOrPart) { }
                await Task.Delay(200, stop.Token);
            }
        }

        var original = await CreateTopic(null);
        var input = new MessagingInput("in", "bus", "Event", "Actor", "external",
            new Dictionary<string, string> { ["group_id"] = topic, ["topic"] = topic, ["topic_id"] = original });
        async Task Send(byte value)
        {
            await using var sender = Create(servers);
            await sender.SendAsync(new("out", "bus", "Event", input.Options),
                new("fresh", [value], new Dictionary<string, string>(), new Dictionary<string, string>()), stop.Token);
        }

        await Send(1);
        await using var provider = Create(servers);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<byte>();
        Task<AdmissionDisposition> Admit(BrokerMessage message, CancellationToken token)
        {
            seen.Add(message.Body[0]);
            first.TrySetResult();
            return Task.FromResult(AdmissionDisposition.Accept);
        }
        var running = provider.RunAsync(input, Admit, stop.Token);
        await first.Task.WaitAsync(stop.Token);
        await admin.DeleteTopicsAsync([topic]).WaitAsync(stop.Token);
        await CreateTopic(original);
        await Send(2);
        var mismatch = await Assert.ThrowsAsync<InvalidDataException>(() => running.WaitAsync(stop.Token));
        Assert.Contains("changed ID", mismatch.Message);

        // A fresh host with the persisted binding must also refuse the replacement.
        await using var restarted = Create(servers);
        await Assert.ThrowsAsync<InvalidDataException>(() => restarted.RunAsync(input, Admit, stop.Token));
        Assert.Equal(new byte[] { 1 }, seen);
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
