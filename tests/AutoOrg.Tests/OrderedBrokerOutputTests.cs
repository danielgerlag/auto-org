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

    private static OrgBundle MixedBundle(bool everyTurnCallsTool)
    {
        var source = $$"""
            org StressOrders version "1.0"
            msg OrderReceived(order_id: Id, seq: Int)
            msg OrderConfirmed(order_id: Id, seq: Int, count: Int)
            irreversible tool Log { write(n: Int) -> Str }
            actor OrderManager[order_id: Id] {
              state { count = 0 }
              on m: OrderReceived from Client {
                count = count + 1
                if {{(everyTurnCallsTool ? "m.seq > 0" : "m.seq == 1")}} { call Log.write(m.seq) }
                emit OrderConfirmed(m.order_id, m.seq, count) -> External
              }
            }
            """;
        return OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
    }

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("aorg-broker-order-");
    private readonly OrgBundle _bundle = OrgBundle.Build(AorgParser.Parse(Source), Source,
        new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed record Sent(string Key, int Seq, int Count, string Id);

    private sealed class Log(Func<int, CancellationToken, Task> write) : IOrgToolAdapter
    {
        public string ToolName => "Log";
        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            await write(Convert.ToInt32(args["n"]), ct);
            return "ok";
        }
    }

    private sealed class PausedHeadStore(IActorStateStore inner) : ForwardingActorStateStore(inner)
    {
        public string? BatchId { get; set; }
        public TaskCompletionSource Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;
        public ConcurrentDictionary<string, int> Claims { get; } = new(StringComparer.Ordinal);

        public override async Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default)
        {
            if (actorName == "Child") Claims.AddOrUpdate(batchId, 1, (_, count) => count + 1);
            return await base.TryClaimBatchAsync(actorName, key, batchId, owner, lease, ct);
        }

        public override async Task<ActorDeliveryBatch?> LoadExternalOutputBatchHeadAsync(
            string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
        {
            if (batchId == BatchId && Interlocked.Increment(ref _reads) == 1)
            {
                var stale = await base.LoadPendingBatchAsync(actorName, key, actor, batchId, ct);
                Read.TrySetResult();
                await Release.Task.WaitAsync(ct);
                return stale;
            }
            return await base.LoadExternalOutputBatchHeadAsync(actorName, key, actor, batchId, ct);
        }
    }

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

    private OrgRuntimeConfig Config(string provider, OrgBundle? bundle = null) => OrgRuntimeConfig.FromParsed(OrgBindingsLoader.Parse($$"""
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
        """), (bundle ?? _bundle).Spec, _directory.FullName);

    private Task<MessagingHost> Open(string provider, Broker broker, OrgRuntimeConfig config, OrgBundle? bundle = null)
        => MessagingHost.OpenAsync((bundle ?? _bundle).Spec, config.Messaging!,
            new Dictionary<string, IMessagingProviderFactory> { [provider] = broker });

    private OrgFabricEngine Engine(MessagingHost host, OrgRuntimeConfig config, OrgBundle? bundle = null, Log? log = null, IActorStateStore? store = null)
        => new(host, bundle ?? _bundle, ProofPolicy.DevBfs, config, log is null ? [] : [log], new AutoRespondRoleTaskHandler(), actorStateStore: store);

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
        var terminal = await Task.WhenAll(Enumerable.Range(1, 30).Select(seq =>
            inbox.WaitForTerminalAsync($"mb_{InboxEntryCodec.Sha256Hex(IngressLane.EncodeLengthPrefixed("StressOrders", "bus", "orders", $"message-{seq}"))}",
                TimeSpan.FromSeconds(10), ct)));
        Assert.All(terminal, entry => Assert.True(entry!.OutputsComplete));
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

    [Fact]
    public async Task RecoveredToolProgressFencesAPureOutputFollowerBeforeTheBrokerConfirms()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var bundle = MixedBundle(everyTurnCallsTool: false);
        var config = Config("kafka", bundle);
        var broker = new Broker("kafka") { HoldFirst = true };
        var calls = 0;
        var log = new Log((_, _) => Interlocked.Increment(ref calls) == 1
            ? Task.FromException(new IOException("tool not confirmed")) : Task.CompletedTask);
        await using var host = await Open("kafka", broker, config, bundle);
        await using var engine = Engine(host, config, bundle, log);
        engine.OutboxRetry = OutboxRetryTests.WithoutWaiting(3);
        engine.InternalDelivery.AutomaticDeferredRetries = false;
        var first = await engine.SubmitExternalWithHandoffAsync(Input(1), ct);
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => engine.DeliverPendingAsync(first, ct)));
        var sending = engine.DeliverPendingAsync(first, ct);
        await broker.First.Task.WaitAsync(ct);
        try
        {
            var stored = (await engine.ActorStore.LoadOneAsync("OrderManager", "A", bundle.Spec.Actors[0], ct))!.PendingBatches.Single();
            Assert.Equal(1, stored.DeliveredThrough);
            Assert.Null(stored.FirstFailedAtUtc);
            var second = await engine.SubmitExternalWithHandoffAsync(Input(2), ct);
            Assert.False(await engine.DeliverPendingAsync(second, ct));
            Assert.Equal([1], broker.Attempts.Select(s => s.Seq));
        }
        finally { broker.Release.TrySetResult(); }
        Assert.True(await sending);
        Assert.Equal(1, await engine.RecoverPendingOutboxesAsync(ct));
        Assert.Equal([1, 2], broker.Confirmed.Select(s => s.Seq));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task InboxCascadeWaitsForALocalOutputHeadWithoutHoldingAnInternalSlot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var config = Config("kafka");
        var broker = new Broker("kafka") { HoldFirst = true };
        await using var host = await Open("kafka", broker, config);
        await using var engine = Engine(host, config);
        var first = await engine.SubmitExternalWithHandoffAsync(Input(1), ct);
        var firstDelivery = engine.DeliverPendingAsync(first, ct, awaitForwardedCascade: true);
        await broker.First.Task.WaitAsync(ct);
        var second = await engine.SubmitExternalWithHandoffAsync(Input(2), ct);
        var secondDelivery = engine.DeliverPendingAsync(second, ct, awaitForwardedCascade: true);
        try
        {
            await Task.WhenAny(broker.Second.Task, Task.Delay(150, ct));
            Assert.False(secondDelivery.IsCompleted);
            Assert.Equal([1], broker.Attempts.Select(s => s.Seq));
        }
        finally { broker.Release.TrySetResult(); }
        Assert.True(await firstDelivery);
        Assert.True(await secondDelivery);
        Assert.Equal([1, 2], broker.Confirmed.Select(s => s.Seq));
    }

    [Fact]
    public async Task FollowerRechecksTheHeadAfterAStaleAdmissionWhileTheEarlierSendIsInFlight()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var bundle = MixedBundle(everyTurnCallsTool: false);
        var config = Config("kafka", bundle);
        var broker = new Broker("kafka") { HoldFirst = true };
        var calls = 0;
        var log = new Log((_, _) => Interlocked.Increment(ref calls) == 1
            ? Task.FromException(new IOException("tool not confirmed")) : Task.CompletedTask);
        var store = new PausedHeadStore(new JsonDirActorStateStore(Path.Combine(_directory.FullName, "actors")));
        await using var host = await Open("kafka", broker, config, bundle);
        await using var engine = Engine(host, config, bundle, log, store);
        engine.OutboxRetry = OutboxRetryTests.WithoutWaiting(3);
        engine.InternalDelivery.AutomaticDeferredRetries = false;
        var first = await engine.SubmitExternalWithHandoffAsync(Input(1), ct);
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => engine.DeliverPendingAsync(first, ct)));
        var second = await engine.SubmitExternalWithHandoffAsync(Input(2), ct);
        store.BatchId = Assert.Single(second.Pending).Batch.BatchId;
        var follower = engine.DeliverPendingAsync(second, ct);
        await store.Read.Task.WaitAsync(ct);
        var firstRetry = engine.DeliverPendingAsync(first, ct);
        await broker.First.Task.WaitAsync(ct);
        try
        {
            store.Release.TrySetResult();
            Assert.False(await follower);
            Assert.Equal([1], broker.Attempts.Select(s => s.Seq));
        }
        finally { broker.Release.TrySetResult(); }
        Assert.True(await firstRetry);
        Assert.True(await engine.DeliverPendingAsync(second, ct));
        Assert.Equal([1, 2], broker.Confirmed.Select(s => s.Seq));
    }

    [Fact]
    public async Task HeadRecheckPreservesAChildCommittedBeforeTheFollowerDefers()
    {
        const string source = """
            org StressOrders version "1.0"
            msg OrderReceived(order_id: Id, seq: Int)
            msg OrderConfirmed(order_id: Id, seq: Int, count: Int)
            actor OrderManager[order_id: Id] {
              state { count = 0 }
              on m: OrderReceived from Client {
                count = count + 1
                if m.seq == 2 { emit OrderConfirmed(m.order_id, m.seq, count) -> Child }
                emit OrderConfirmed(m.order_id, m.seq, count) -> External
              }
            }
            actor Child[order_id: Id] {
              state { seen = 0 }
              on m: OrderConfirmed from OrderManager {
                seen = m.seq
                emit OrderConfirmed(m.order_id, m.seq, m.count) -> External
              }
            }
            """;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var config = Config("kafka", bundle);
        var broker = new Broker("kafka") { HoldFirst = true };
        var store = new PausedHeadStore(new JsonDirActorStateStore(Path.Combine(_directory.FullName, "actors")));
        await using var host = await Open("kafka", broker, config, bundle);
        await using var engine = Engine(host, config, bundle, store: store);
        engine.InternalDelivery.AutomaticDeferredRetries = false;
        var first = await engine.SubmitExternalWithHandoffAsync(Input(1), ct);
        var sending = engine.DeliverPendingAsync(first, ct, awaitForwardedCascade: true);
        await broker.First.Task.WaitAsync(ct);
        var second = await engine.SubmitExternalWithHandoffAsync(Input(2), ct);
        store.BatchId = Assert.Single(second.Pending).Batch.BatchId;
        // The follower's first lookup reports it as head; the second lookup sees the first output still running.
        var follower = engine.DeliverPendingAsync(second, ct, awaitForwardedCascade: true);
        await store.Read.Task.WaitAsync(ct);
        try
        {
            store.Release.TrySetResult();
            await Task.Delay(100, ct);
            Assert.Equal([1], broker.Attempts.Select(s => s.Seq));
        }
        finally { broker.Release.TrySetResult(); }
        Assert.True(await sending);
        Assert.True(await follower);
        Assert.Equal(2, engine.GetActorState("Child", "A")!["seen"]);
        Assert.Equal([1, 2, 2], broker.Confirmed.Select(s => s.Seq));
        Assert.Equal([1], store.Claims.Values);
    }

    [Fact]
    public async Task DeferralWithoutALocalHeadQueuesEachChildOnlyOnce()
    {
        const string source = """
            org StressOrders version "1.0"
            msg OrderReceived(order_id: Id, seq: Int)
            msg OrderConfirmed(order_id: Id, seq: Int, count: Int)
            actor OrderManager[order_id: Id] {
              state { count = 0 }
              on m: OrderReceived from Client {
                count = count + 1
                if m.seq == 2 { emit OrderConfirmed(m.order_id, m.seq, count) -> Child }
                emit OrderConfirmed(m.order_id, m.seq, count) -> External
              }
            }
            actor Child[order_id: Id] {
              state { seen = 0 }
              on m: OrderConfirmed from OrderManager {
                seen = m.seq
                emit OrderConfirmed(m.order_id, m.seq, m.count) -> External
              }
            }
            """;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var config = Config("kafka", bundle);
        var broker = new Broker("kafka") { FailFirst = true };
        var store = new PausedHeadStore(new JsonDirActorStateStore(Path.Combine(_directory.FullName, "actors")));
        await using var host = await Open("kafka", broker, config, bundle);
        await using var engine = Engine(host, config, bundle, store: store);
        engine.InternalDelivery.AutomaticDeferredRetries = false;
        var first = await engine.SubmitExternalWithHandoffAsync(Input(1), ct);
        Assert.IsAssignableFrom<ITemporaryFailure>(await Record.ExceptionAsync(() => engine.DeliverPendingAsync(first, ct)));
        var second = await engine.SubmitExternalWithHandoffAsync(Input(2), ct);
        store.BatchId = Assert.Single(second.Pending).Batch.BatchId;
        var follower = engine.DeliverPendingAsync(second, ct);
        await store.Read.Task.WaitAsync(ct);
        store.Release.TrySetResult();
        Assert.False(await follower);
        Assert.Equal(2, engine.GetActorState("Child", "A")!["seen"]);
        Assert.Equal([1], store.Claims.Values);
        Assert.Equal([2], broker.Confirmed.Select(s => s.Seq));
    }

    [Fact]
    public async Task AFailedToolBatchDoesNotChooseALaterToolBatchAsItsOutputHead()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var bundle = MixedBundle(everyTurnCallsTool: true);
        var config = Config("amqp", bundle);
        var broker = new Broker("amqp");
        var calls = 0;
        var log = new Log((_, _) => Interlocked.Increment(ref calls) == 1
            ? Task.FromException(new IOException("tool not confirmed")) : Task.CompletedTask);
        await using var host = await Open("amqp", broker, config, bundle);
        await using var engine = Engine(host, config, bundle, log);
        engine.OutboxRetry = OutboxRetryTests.WithoutWaiting(3);
        engine.InternalDelivery.AutomaticDeferredRetries = false;
        var first = await engine.SubmitExternalWithHandoffAsync(Input(1), ct);
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => engine.DeliverPendingAsync(first, ct)));
        var second = await engine.SubmitExternalWithHandoffAsync(Input(2), ct);
        Assert.False(await engine.DeliverPendingAsync(second, ct));
        Assert.True(await engine.DeliverPendingAsync(first, ct));
        Assert.True(await engine.DeliverPendingAsync(second, ct));
        Assert.Equal([1, 2], broker.Confirmed.Select(s => s.Seq));
        Assert.Equal(3, calls);
    }
}
