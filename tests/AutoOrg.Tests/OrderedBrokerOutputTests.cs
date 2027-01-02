using System.Collections.Concurrent;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public sealed class OrderedBrokerOutputTests : IDisposable
{
    private const string Source = """
        org StressOrders version "1.0"
        msg OrderReceived(order_id: Id, seq: Int)
        msg OrderConfirmed(order_id: Id, seq: Int, count: Int)
        actor OrderManager[order_id: Id] {
          state { count = 0 }
          on m: OrderReceived from Client {
            count = count + 1
            emit OrderConfirmed(m.order_id, m.seq, count) -> External
          }
        }
        """;

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("aorg-broker-order-");
    private readonly OrgBundle _bundle = OrgBundle.Build(AorgParser.Parse(Source), Source,
        new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed record Sent(string Key, int Seq, int Count, string Id);

    private sealed class Broker(string name) : IMessagingProviderFactory, IMessagingProvider
    {
        public string Provider => name;
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Second { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> Admit { get; private set; } = null!;
        public ConcurrentQueue<Sent> Attempts { get; } = new();
        public ConcurrentQueue<Sent> Confirmed { get; } = new();
        public bool HoldFirst { get; init; }
        public bool FailFirst { get; set; }
        public IMessagingProvider Create(MessagingConnection connection) => this;

        public Task RunAsync(MessagingInput input, Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit, CancellationToken cancellationToken)
        {
            Admit = admit;
            Ready.TrySetResult();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public async Task SendAsync(MessagingOutput output, BrokerMessage message, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(message.Body);
            var payload = json.RootElement;
            var key = payload.GetProperty("order_id").GetString()!;
            var seq = payload.GetProperty("seq").GetInt32();
            var sent = new Sent(key, seq, payload.GetProperty("count").GetInt32(), message.Id);
            Assert.Equal(key, message.Key);
            Attempts.Enqueue(sent);
            if (key == "A" && seq == 1)
            {
                First.TrySetResult();
                if (HoldFirst) await Release.Task.WaitAsync(cancellationToken);
                if (FailFirst) { FailFirst = false; throw new IOException("unconfirmed"); }
            }
            if (key == "A" && seq == 2) Second.TrySetResult();
            Confirmed.Enqueue(sent);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private OrgRuntimeConfig Config(string provider) => OrgRuntimeConfig.FromParsed(OrgBindingsLoader.Parse($$"""
        [actors]
        backend = "json_dir"
        [messaging.bus]
        provider = "{{provider}}"
        [inputs.orders]
        connection = "bus"
        message = "OrderReceived"
        target = "OrderManager"
        sender = "Client"
        [outputs.confirmed]
        connection = "bus"
        message = "OrderConfirmed"
        key = "payload.order_id"
        """), _bundle.Spec, _directory.FullName);

    private Task<MessagingHost> Open(string provider, Broker broker, OrgRuntimeConfig config)
        => MessagingHost.OpenAsync(_bundle.Spec, config.Messaging!,
            new Dictionary<string, IMessagingProviderFactory> { [provider] = broker });

    private OrgFabricEngine Engine(MessagingHost host, OrgRuntimeConfig config)
        => new(host, _bundle, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler());

    private static OrgEnvelope Input(int seq, string key = "A") => new($"{key}-{seq}", $"{key}-{seq}", "Client", "OrderManager",
        "OrderReceived", new Dictionary<string, object?> { ["order_id"] = key, ["seq"] = seq });

    private static Task<AdmissionDisposition> Admit(Broker broker, int seq, CancellationToken ct)
        => broker.Admit(new BrokerMessage($"message-{seq}", JsonSerializer.SerializeToUtf8Bytes(new { order_id = "A", seq }),
            new Dictionary<string, string>(), new Dictionary<string, string>(), "A"), ct);

    private static async Task Until(Func<bool> condition, CancellationToken ct)
    {
        while (!condition()) await Task.Delay(10, ct);
    }

    [Theory]
    [InlineData("kafka")]
    [InlineData("amqp")]
    public async Task BurstHoldsTheFirstConfirmationBeforePublishingTheSecond(string provider)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var config = Config(provider);
        var broker = new Broker(provider) { HoldFirst = true };
        await using var host = await Open(provider, broker, config);
        await using var engine = Engine(host, config);
        await using var inbox = new IngressInbox(engine, InboxStoreFactory.Create(config.ActorBinding, config.BaseDirectory), null, ownsStore: true);
        inbox.Start();
        var consumer = host.RunAsync(inbox, ct);
        await broker.Ready.Task.WaitAsync(ct);
        try
        {
            Assert.Equal(AdmissionDisposition.Accept, await Admit(broker, 1, ct));
            await broker.First.Task.WaitAsync(ct);
            for (var seq = 2; seq <= 30; seq++)
                Assert.Equal(AdmissionDisposition.Accept, await Admit(broker, seq, ct));
            await Until(() => engine.GetActorState("OrderManager", "A")?["count"] is 30, ct);
            await Task.WhenAny(broker.Second.Task, Task.Delay(150, ct));
            Assert.False(broker.Second.Task.IsCompleted);
            Assert.Equal([1], broker.Attempts.Select(s => s.Seq));
            Assert.Empty(broker.Confirmed);
        }
        finally { broker.Release.TrySetResult(); }
        await Task.WhenAny(Until(() => broker.Confirmed.Count == 30, ct), Task.Delay(5000, ct));
        Assert.True(broker.Confirmed.Count == 30,
            $"confirmed={string.Join(",", broker.Confirmed.Select(s => s.Seq))}; attempts={string.Join(",", broker.Attempts.Select(s => s.Seq))}; " +
            $"pending={string.Join(",", (await engine.ActorStore.LoadOneAsync("OrderManager", "A", _bundle.Spec.Actors[0], ct))!.PendingBatches.Select(b => b.InputEnvelopeId))}; " +
            $"flights={string.Join(",", engine.FlightLog.Where(f => f.EventKind.Contains("OUTBOX")).Select(f => f.Detail))}");
        await Task.WhenAll(Enumerable.Range(1, 30).Select(seq =>
            inbox.WaitForTerminalAsync($"mb_{InboxEntryCodec.Sha256Hex(IngressLane.EncodeLengthPrefixed("StressOrders", "bus", "orders", $"message-{seq}"))}",
                TimeSpan.FromSeconds(10), ct)));
        Assert.Equal(Enumerable.Range(1, 30), broker.Confirmed.Select(s => s.Seq));
        Assert.Equal(Enumerable.Range(1, 30), broker.Confirmed.Select(s => s.Count));
        Assert.Equal(30, broker.Confirmed.Select(s => s.Id).Distinct().Count());
        timeout.Cancel();
        await consumer;
    }

    [Theory]
    [InlineData("kafka")]
    [InlineData("amqp")]
    public async Task FailedOutputBlocksItsFollowersButNotAnotherActorKeyAndRetriesTheSameId(string provider)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var config = Config(provider);
        var broker = new Broker(provider) { FailFirst = true };
        await using var host = await Open(provider, broker, config);
        await using var engine = Engine(host, config);
        engine.OutboxRetry = OutboxRetryTests.WithoutWaiting(3);
        engine.InternalDelivery.AutomaticDeferredRetries = false;
        var first = await engine.SubmitExternalWithHandoffAsync(Input(1), ct);
        var failure = await Record.ExceptionAsync(() => engine.DeliverPendingAsync(first, ct));
        Assert.IsAssignableFrom<ITemporaryFailure>(failure);
        var second = await engine.SubmitExternalWithHandoffAsync(Input(2), ct);
        var other = await engine.SubmitExternalWithHandoffAsync(Input(1, "B"), ct);
        Assert.False(await engine.DeliverPendingAsync(second, ct));
        Assert.Equal(["A:1"], broker.Attempts.Select(s => $"{s.Key}:{s.Seq}"));
        Assert.True(await engine.DeliverPendingAsync(other, ct));
        broker.FailFirst = false;
        Assert.Equal(2, await engine.RecoverPendingOutboxesAsync(ct));
        Assert.Equal(["B:1", "A:1", "A:2"], broker.Confirmed.Select(s => $"{s.Key}:{s.Seq}"));
        Assert.Equal(["A:1", "B:1", "A:1", "A:2"], broker.Attempts.Select(s => $"{s.Key}:{s.Seq}"));
        Assert.Equal(broker.Attempts.First().Id, broker.Attempts.ElementAt(2).Id);
        Assert.Empty((await engine.ActorStore.LoadOneAsync("OrderManager", "A", _bundle.Spec.Actors[0], ct))!.PendingBatches);
        Assert.Equal(2, engine.GetActorState("OrderManager", "A")!["count"]);
    }

    [Theory]
    [InlineData("kafka")]
    [InlineData("amqp")]
    public async Task DeadOutputHoldsFollowersUntilItIsRequeuedInPlace(string provider)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var config = Config(provider);
        var broker = new Broker(provider) { FailFirst = true };
        await using var host = await Open(provider, broker, config);
        await using var engine = Engine(host, config);
        engine.OutboxRetry = OutboxRetryTests.WithoutWaiting(3);
        engine.InternalDelivery.AutomaticDeferredRetries = false;
        var first = await engine.SubmitExternalWithHandoffAsync(Input(1), ct);
        Assert.IsAssignableFrom<ITemporaryFailure>(await Record.ExceptionAsync(() => engine.DeliverPendingAsync(first, ct)));
        var head = Assert.Single(first.Pending).Batch.BatchId;
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await engine.StopRetryingOutboxBatchAsync(head, ct: ct)).Change);
        var second = await engine.SubmitExternalWithHandoffAsync(Input(2), ct);
        Assert.False(await engine.DeliverPendingAsync(second, ct));
        Assert.Equal(0, await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero, ct));
        Assert.Equal(["A:1"], broker.Attempts.Select(s => $"{s.Key}:{s.Seq}"));
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await engine.RequeueDeadOutboxBatchAsync(head, ct: ct)).Change);
        Assert.Equal(2, await engine.RecoverPendingOutboxesAsync(ct));
        Assert.Equal([1, 2], broker.Confirmed.Select(s => s.Seq));
        Assert.Equal(broker.Attempts.First().Id, broker.Attempts.ElementAt(1).Id);
    }
}
