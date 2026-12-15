using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Xunit;

namespace AutoOrg.Tests;

public sealed class OutboxLeaseAndApprovalGateTests
{
    private const string GateSource = """
        org LeaseGate version "1.0" {
          msg Start(id: Id)
          msg ApprovalGranted(id: Id, role: Str, payload_hash: Hash)
          role Lead { sla: 1h on_timeout -> default_reject }
          actor Gate keyed_by(id: Id) {
            state { approved: Bool = false }
            on m: Start from Caller { request_approval {Lead} on_hash id }
            on g: ApprovalGranted from Lead { approved = true }
          }
        }
        """;

    private static OrgBundle Bundle(string source)
        => OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));

    private static OrgRuntimeConfig Config => new(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());

    private sealed class BlockingApprovals : IHumanApprovalHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HumanApprovalDecision> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<HumanApprovalDecision> RequestApprovalAsync(HumanApprovalRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            Entered.TrySetResult();
            return Decision.Task;
        }
    }

    private sealed class CountingApprovals : IHumanApprovalHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<HumanApprovalDecision> RequestApprovalAsync(HumanApprovalRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new HumanApprovalDecision(true, "lead", "ok"));
        }
    }

    /// <summary>Serves a stale-outbox snapshot captured before the batch was acknowledged.</summary>
    private sealed class StaleSnapshotStore(IActorStateStore inner, IReadOnlyList<ActorPersistedEntry> snapshot) : IActorStateStore
    {
        public bool IsDistributed => true;
        public Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(IReadOnlyDictionary<string, ActorDecl> actors, CancellationToken ct = default)
            => inner.LoadAllAsync(actors, ct);
        public Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default)
            => inner.LoadOneAsync(actorName, key, actor, ct);
        public Task<IReadOnlyList<ActorPersistedEntry>> LoadStalePendingOutboxesAsync(IReadOnlyDictionary<string, ActorDecl> actors, TimeSpan minAge, CancellationToken ct = default)
            => Task.FromResult(snapshot);
        public Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
            => inner.CommitAsync(actorName, key, state, batch, ct);
        public Task AcknowledgeAsync(string actorName, string key, string batchId, CancellationToken ct = default)
            => inner.AcknowledgeAsync(actorName, key, batchId, ct);
        public Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default)
            => inner.TryClaimBatchAsync(actorName, key, batchId, owner, lease, ct);
        public Task ReleaseBatchClaimAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
            => inner.ReleaseBatchClaimAsync(actorName, key, batchId, owner, ct);
    }

    /// <summary>Grants the first claim, then reports every renewal as taken by another deliverer.</summary>
    private sealed class StolenLeaseStore(IActorStateStore inner) : IActorStateStore
    {
        private int _claims;
        public bool IsDistributed => true;
        public Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(IReadOnlyDictionary<string, ActorDecl> actors, CancellationToken ct = default)
            => inner.LoadAllAsync(actors, ct);
        public Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default)
            => inner.LoadOneAsync(actorName, key, actor, ct);
        public Task<IReadOnlyList<ActorPersistedEntry>> LoadStalePendingOutboxesAsync(IReadOnlyDictionary<string, ActorDecl> actors, TimeSpan minAge, CancellationToken ct = default)
            => inner.LoadStalePendingOutboxesAsync(actors, minAge, ct);
        public Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
            => inner.CommitAsync(actorName, key, state, batch, ct);
        public Task AcknowledgeAsync(string actorName, string key, string batchId, CancellationToken ct = default)
            => inner.AcknowledgeAsync(actorName, key, batchId, ct);
        public Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default)
            => Task.FromResult(Interlocked.Increment(ref _claims) == 1);
        public Task ReleaseBatchClaimAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
            => inner.ReleaseBatchClaimAsync(actorName, key, batchId, owner, ct);
    }

    private sealed class CancellableBlockingApprovals : IHumanApprovalHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<HumanApprovalDecision> RequestApprovalAsync(HumanApprovalRequest request, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new HumanApprovalDecision(true, "lead", "ok");
        }
    }

    [Fact]
    public async Task LostLease_StopsDeliveryWithoutAcknowledging()
    {
        var bundle = Bundle(GateSource);
        var actor = bundle.Spec.Actors[0];
        var store = new StolenLeaseStore(new InMemoryActorStateStore());
        var approvals = new CancellableBlockingApprovals();
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, Config, [], approvals, actorStateStore: store)
        {
            OutboxLeaseDuration = TimeSpan.FromMilliseconds(300)
        };

        await engine.SubmitExternalAsync("corr", "Caller", "Gate", "Start", new() { ["id"] = "k" }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(approvals.Entered.Task.IsCompleted);
        Assert.Equal(false, engine.GetActorState("Gate", "k")!["approved"]);
        Assert.Single((await store.LoadOneAsync(actor.Name, "k", actor))!.PendingBatches);
    }

    [Fact]
    public async Task StaleReaper_SkipsBatchesStillBeingFlushed_HereOrOnAnotherReplica()
    {
        var bundle = Bundle(GateSource);
        var store = new InMemoryActorStateStore();
        var approvals = new BlockingApprovals();
        var other = new CountingApprovals();
        await using var owner = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, Config, [], approvals, actorStateStore: store);
        await using var replica = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, Config, [], other, actorStateStore: store);

        var flush = owner.SubmitExternalAsync("corr", "Caller", "Gate", "Start", new() { ["id"] = "k" });
        await approvals.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await owner.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero);
        await replica.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero);
        Assert.Equal(1, approvals.Calls);
        Assert.Equal(0, other.Calls);

        approvals.Decision.SetResult(new HumanApprovalDecision(true, "lead", "ok"));
        await flush.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(true, owner.GetActorState("Gate", "k")!["approved"]);
        Assert.Empty((await store.LoadOneAsync("Gate", "k", bundle.Spec.Actors[0]))!.PendingBatches);

        await replica.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero);
        Assert.Equal(0, other.Calls);
    }

    [Fact]
    public async Task StaleReaper_RedeliversOnlyAfterTheHoldersLeaseExpires()
    {
        var bundle = Bundle(GateSource);
        var actor = bundle.Spec.Actors[0];
        var store = new InMemoryActorStateStore();
        var state = ActorInstanceState.CreateInitial(actor);
        var batch = ActorStateCodec.Materialize(bundle.Spec.Name, actor, "k",
            new("start-1", "corr", "Caller", actor.Name, "Start", new Dictionary<string, object?> { ["id"] = "k" }),
            bundle.LawSha256, [], state, [new RequestApprovalOutbox("Lead", "k")], []);
        await store.CommitAsync(actor.Name, "k", state, batch);
        Assert.True(await ((IActorStateStore)store).TryClaimBatchAsync(actor.Name, "k", batch.BatchId, "crashed-replica", TimeSpan.FromMilliseconds(300)));

        var approvals = new CountingApprovals();
        await using var replica = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, Config, [], approvals, actorStateStore: store);
        await replica.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero);
        Assert.Equal(0, approvals.Calls);

        await Task.Delay(400);
        await replica.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero);
        Assert.Equal(1, approvals.Calls);
        Assert.Empty((await store.LoadOneAsync(actor.Name, "k", actor))!.PendingBatches);
    }

    [Fact]
    public async Task StaleReaper_DoesNotRedeliverABatchAcknowledgedAfterItsSnapshotWasTaken()
    {
        var bundle = Bundle(GateSource);
        var actor = bundle.Spec.Actors[0];
        var inner = new InMemoryActorStateStore();
        var state = ActorInstanceState.CreateInitial(actor);
        var batch = ActorStateCodec.Materialize(bundle.Spec.Name, actor, "k",
            new("start-1", "corr", "Caller", actor.Name, "Start", new Dictionary<string, object?> { ["id"] = "k" }),
            bundle.LawSha256, [], state, [new RequestApprovalOutbox("Lead", "k")], []);
        await inner.CommitAsync(actor.Name, "k", state, batch);
        var snapshot = await ((IActorStateStore)inner).LoadStalePendingOutboxesAsync(new Dictionary<string, ActorDecl> { [actor.Name] = actor }, TimeSpan.Zero);
        Assert.Single(snapshot);
        await inner.AcknowledgeAsync(actor.Name, "k", batch.BatchId);

        var approvals = new CountingApprovals();
        await using var replica = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, Config, [], approvals,
            actorStateStore: new StaleSnapshotStore(inner, snapshot));
        await replica.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero);
        Assert.Equal(0, approvals.Calls);
    }

    private const string AgentSource = """
        org AgentRedelivery version "1.0" {
          msg Job(id: Id)
          msg Result(id: Id)
          role Ops { sla: 1h on_timeout -> default_reject }
          agent Worker {
            harness { model: tier("m"), max_turns: 3 }
            memory_groups: []
            tools: []
            decisions: []
            receives: [Job]
            emits: [Result -> Sink]
            escalates_to: Ops
            directive: "emit the result"
          }
          actor Sink keyed_by(id: Id) {
            state { results: Int = 0 }
            on r: Result from Worker { results = results + 1 }
          }
        }
        """;

    private sealed class EmitOnceChatClient : IChatClient
    {
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var reply = messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any())
                ? new ChatMessage(ChatRole.Assistant, "done")
                : new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call_1", "emit_Result_to_Sink", new Dictionary<string, object?> { ["id"] = "k" })]);
            return Task.FromResult(new ChatResponse(reply));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
                yield return update;
        }
    }

    [Fact]
    public async Task RedeliveredAgentActivation_ReemitsTheSameEnvelopeIds_SoReceiversDedup()
    {
        var bundle = Bundle(AgentSource);
        var cfg = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["m"] = new("fake") },
            new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [], new AutoApproveHumanHandler());
        engine.RegisterExternalAgent("Worker", shell =>
            new ChatClientAgent(new EmitOnceChatClient(), instructions: shell.CompiledInstructions, name: shell.AgentName, tools: shell.BoundTools));

        await engine.SubmitExternalAsync("corr", "Client", "Worker", "Job", new() { ["id"] = "k" }, envelopeId: "task-1");
        await engine.SubmitExternalAsync("corr", "Client", "Worker", "Job", new() { ["id"] = "k" }, envelopeId: "task-1");
        Assert.Equal(1, engine.GetActorState("Sink", "k")!["results"]);

        await engine.SubmitExternalAsync("corr", "Client", "Worker", "Job", new() { ["id"] = "k" }, envelopeId: "task-2");
        Assert.Equal(2, engine.GetActorState("Sink", "k")!["results"]);
    }

    /// <summary>ETag-guarded lease records, like a Cosmos container or Azure table.</summary>
    private sealed class FakeLeaseRecords : IBatchLeaseRecords
    {
        private readonly Dictionary<string, BatchLeaseRecord> _rows = new();
        private int _version;
        /// <summary>Runs after a read and before the next conditional write, to stage a competing writer.</summary>
        public Action? BeforeWrite { get; set; }

        private static string Id(string a, string k, string b) => $"{a}\n{k}\n{b}";
        private string NextETag() => (++_version).ToString();
        private void Interleave() { var hook = BeforeWrite; BeforeWrite = null; hook?.Invoke(); }

        public void Put(string a, string k, string b, string owner, DateTimeOffset until) => _rows[Id(a, k, b)] = new(owner, until, NextETag());

        public Task<BatchLeaseRecord?> ReadAsync(string a, string k, string b, CancellationToken ct)
            => Task.FromResult(_rows.GetValueOrDefault(Id(a, k, b)));

        public Task<bool> TryCreateAsync(string a, string k, string b, string owner, DateTimeOffset until, CancellationToken ct)
        {
            Interleave();
            return Task.FromResult(_rows.TryAdd(Id(a, k, b), new(owner, until, NextETag())));
        }

        public Task<bool> TryReplaceAsync(string a, string k, string b, string owner, DateTimeOffset until, string etag, CancellationToken ct)
        {
            Interleave();
            if (!_rows.TryGetValue(Id(a, k, b), out var row) || row.ETag != etag) return Task.FromResult(false);
            _rows[Id(a, k, b)] = new(owner, until, NextETag());
            return Task.FromResult(true);
        }

        public Task DeleteAsync(string a, string k, string b, string? etag, CancellationToken ct)
        {
            if (_rows.TryGetValue(Id(a, k, b), out var row) && (etag is null || row.ETag == etag))
                _rows.Remove(Id(a, k, b));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ConditionalBatchLeases_ClaimRenewExpireAndReleaseLikeTheSqlClaimTable()
    {
        var clock = new ManualClock();
        var leases = new ConditionalBatchLeases(new FakeLeaseRecords(), clock);
        var lease = TimeSpan.FromSeconds(30);

        Assert.True(await leases.TryClaimAsync("A", "k", "b1", "pod-a", lease, default));
        Assert.False(await leases.TryClaimAsync("A", "k", "b1", "pod-b", lease, default));
        Assert.True(await leases.TryClaimAsync("A", "k", "b2", "pod-b", lease, default));

        clock.Now += TimeSpan.FromSeconds(20);
        Assert.True(await leases.TryClaimAsync("A", "k", "b1", "pod-a", lease, default));
        clock.Now += TimeSpan.FromSeconds(20);
        Assert.False(await leases.TryClaimAsync("A", "k", "b1", "pod-b", lease, default));
        Assert.True(await leases.IsHeldAsync("A", "k", "b1", default));

        await leases.ReleaseAsync("A", "k", "b1", "pod-b", default);
        Assert.True(await leases.IsHeldAsync("A", "k", "b1", default));
        await leases.ReleaseAsync("A", "k", "b1", "pod-a", default);
        Assert.False(await leases.IsHeldAsync("A", "k", "b1", default));
        Assert.True(await leases.TryClaimAsync("A", "k", "b1", "pod-b", lease, default));

        clock.Now += TimeSpan.FromSeconds(31);
        Assert.False(await leases.IsHeldAsync("A", "k", "b1", default));
        Assert.True(await leases.TryClaimAsync("A", "k", "b1", "pod-a", lease, default));
        Assert.False(await leases.TryClaimAsync("A", "k", "b1", "pod-b", lease, default));

        await leases.ForgetAsync("A", "k", "b1", default);
        Assert.True(await leases.TryClaimAsync("A", "k", "b1", "pod-b", lease, default));
    }

    [Fact]
    public async Task ConditionalBatchLeases_OnlyOneDelivererWinsARace()
    {
        var clock = new ManualClock();
        var records = new FakeLeaseRecords();
        var leases = new ConditionalBatchLeases(records, clock);
        var lease = TimeSpan.FromSeconds(30);

        records.BeforeWrite = () => records.Put("A", "k", "b", "pod-b", clock.Now + lease);
        Assert.False(await leases.TryClaimAsync("A", "k", "b", "pod-a", lease, default));

        records.Put("A", "k", "expired", "crashed", clock.Now - TimeSpan.FromSeconds(1));
        records.BeforeWrite = () => records.Put("A", "k", "expired", "pod-b", clock.Now + lease);
        Assert.False(await leases.TryClaimAsync("A", "k", "expired", "pod-a", lease, default));
        Assert.False(await leases.TryClaimAsync("A", "k", "expired", "pod-a", lease, default));
    }

    [Fact]
    public async Task ConditionalBatchLeases_ReaperSkipsBatchesUnderALiveLease()
    {
        var clock = new ManualClock();
        var leases = new ConditionalBatchLeases(new FakeLeaseRecords(), clock);
        var actor = Bundle(GateSource).Spec.Actors[0];
        var old = clock.Now - TimeSpan.FromMinutes(5);
        ActorDeliveryBatch Batch(string id, DateTimeOffset created) => new(id, "in-" + id, "corr", created, "law", [], new Dictionary<string, object?>(), [], []);
        var entry = new ActorPersistedEntry(actor.Name, "k", ActorInstanceState.CreateInitial(actor),
            [Batch("leased", old), Batch("free", old), Batch("fresh", clock.Now)]);
        Assert.True(await leases.TryClaimAsync(actor.Name, "k", "leased", "pod-a", TimeSpan.FromSeconds(30), default));

        var stale = Assert.Single(await leases.FilterUnleasedStaleAsync([entry], TimeSpan.FromMinutes(1), default));
        Assert.Equal("free", Assert.Single(stale.PendingBatches).BatchId);

        clock.Now += TimeSpan.FromSeconds(31);
        stale = Assert.Single(await leases.FilterUnleasedStaleAsync([entry], TimeSpan.FromMinutes(1), default));
        Assert.Equal(["leased", "free"], stale.PendingBatches.Select(b => b.BatchId));
    }
}

/// <summary>A clock tests move by hand.</summary>
internal sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(20_000);
    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed class GateBoundApprovalTests
{
    private static HumanApprovalRequest Gate(string key, string effectId)
        => new("corr", "Gate", "Lead", "hash", new Dictionary<string, object?>(), key, "id", effectId);

    private static async Task<IReadOnlyList<HumanApprovalRequest>> WaitPending(WebhookHumanApprovalBroker broker, int count)
    {
        for (var i = 0; i < 100 && broker.ListPending().Count < count; i++) await Task.Delay(20);
        return broker.ListPending();
    }

    /// <summary>A gate is listed as pending only once its approver notification was delivered, never while it is in flight.</summary>
    [Fact]
    public async Task WebhookBroker_ListsAGateOnlyOnceItsApproverWasNotified()
    {
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        }
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        await using var app = builder.Build();
        app.MapPost("/notify", async () =>
        {
            received.TrySetResult();
            await release.Task;
            return Results.Ok();
        });
        await app.StartAsync();

        var verifier = new SignedApprovalVerifier("Org", "secret");
        using var broker = new WebhookHumanApprovalBroker(verifier, $"http://127.0.0.1:{port}/notify", timeout: TimeSpan.FromSeconds(30));
        var pending = broker.RequestApprovalAsync(Gate("a", "effect_a"));
        await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(broker.ListPending());
        Assert.Empty(broker.FindPending("corr"));

        release.SetResult();
        Assert.Single(await WaitPending(broker, 1));
        Assert.Single(broker.FindPending("corr"));
        var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        Assert.True(broker.TrySubmitSignedDecision(new SignedApprovalDecision("corr", "Gate", "Lead", "hash", "lead@x", true, "ok",
            verifier.SignGate("corr", "Gate", "a", "Lead", "hash", "effect_a", "lead@x", true, exp))
            { RequestId = "effect_a", ActorKey = "a", ExpiresAtUnix = exp }, out var err, out _), err);
        Assert.True((await pending).Approved);
        Assert.Empty(broker.ListPending());
        await app.StopAsync();
    }

    [Fact]
    public async Task WebhookBroker_TracksFanOutGatesInOneCorrelation_AndDecisionsAddressOneGate()
    {
        var verifier = new SignedApprovalVerifier("Org", "secret");
        using var broker = new WebhookHumanApprovalBroker(verifier, timeout: TimeSpan.FromSeconds(30));
        var first = broker.RequestApprovalAsync(Gate("a", "effect_a"));
        var second = broker.RequestApprovalAsync(Gate("b", "effect_b"));
        var redelivered = broker.RequestApprovalAsync(Gate("a", "effect_a"));
        Assert.Equal(2, (await WaitPending(broker, 2)).Count);

        var legacy = new SignedApprovalDecision("corr", "Gate", "Lead", "hash", "lead@x", true, "ok",
            verifier.Sign("corr", "Gate", "Lead", "hash", "lead@x", true));
        Assert.False(broker.TrySubmitSignedDecision(legacy, out _, out var ambiguous));
        Assert.True(ambiguous);

        var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var forA = new SignedApprovalDecision("corr", "Gate", "Lead", "hash", "lead@x", true, "ok",
            verifier.SignGate("corr", "Gate", "a", "Lead", "hash", "effect_a", "lead@x", true, exp))
        { RequestId = "effect_a", ActorKey = "a", ExpiresAtUnix = exp };
        Assert.False(broker.TrySubmitSignedDecision(forA with { RequestId = "effect_b", ActorKey = "b" }, out _, out _));
        Assert.True(broker.TrySubmitSignedDecision(forA, out var err, out _), err);
        Assert.True((await first).Approved);
        Assert.True((await redelivered).Approved);
        Assert.False(second.IsCompleted);

        Assert.True(broker.TrySubmitSignedDecision(legacy, out err, out _), err);
        Assert.True((await second).Approved);
    }

    [Fact]
    public async Task SignedDecision_CannotBeReplayedOnALaterGate_AndExpires()
    {
        var verifier = new SignedApprovalVerifier("Org", "secret");
        using var broker = new WebhookHumanApprovalBroker(verifier, timeout: TimeSpan.FromSeconds(30));
        var legacy = new SignedApprovalDecision("corr", "Gate", "Lead", "hash", "lead@x", true, "ok",
            verifier.Sign("corr", "Gate", "Lead", "hash", "lead@x", true));

        var earlier = broker.RequestApprovalAsync(Gate("a", "effect_1"));
        await WaitPending(broker, 1);
        Assert.True(broker.TrySubmitSignedDecision(legacy, out var err, out _), err);
        Assert.True((await earlier).Approved);

        var later = broker.RequestApprovalAsync(Gate("a", "effect_2"));
        await WaitPending(broker, 1);
        Assert.False(broker.TrySubmitSignedDecision(legacy, out _, out var replay));
        Assert.True(replay);

        var past = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds();
        var expired = new SignedApprovalDecision("corr", "Gate", "Lead", "hash", "lead@x", true, "ok",
            verifier.SignGate("corr", "Gate", "a", "Lead", "hash", "effect_2", "lead@x", true, past))
        { RequestId = "effect_2", ActorKey = "a", ExpiresAtUnix = past };
        Assert.False(broker.TrySubmitSignedDecision(expired, out err, out _));
        Assert.Contains("expired", err);
        Assert.False(later.IsCompleted);
    }

    [Fact]
    public void ConsumedSignatures_AreSharedThroughTheLedger_BoundToOneGate_UntilTheDecisionExpires()
    {
        var clock = new ManualClock();
        var ledger = new InMemoryApprovalSignatureLedger();
        var replicaA = new SignedApprovalVerifier("Org", "secret", timeProvider: clock, consumedSignatures: ledger);
        var replicaB = new SignedApprovalVerifier("Org", "secret", timeProvider: clock, consumedSignatures: ledger);
        var exp = clock.Now.AddMinutes(5).ToUnixTimeSeconds();
        var decision = new SignedApprovalDecision("corr", "Gate", "Lead", "hash", "lead@x", true, "ok",
            replicaA.SignGate("corr", "Gate", "a", "Lead", "hash", "gate-1", "lead@x", true, exp))
        { RequestId = "gate-1", ActorKey = "a", ExpiresAtUnix = exp };

        Assert.True(replicaA.TryAccept(decision, out var err, out _), err);
        Assert.True(replicaB.TryAccept(decision, out err, out _), err);
        Assert.False(replicaB.TryConsume(decision with { RequestId = "gate-2" }, out _));
        Assert.True(replicaB.IsConsumed(decision));
        Assert.False(replicaB.TryAccept(decision with { SignatureHex = "00" }, out _, out var reused));
        Assert.False(reused);

        clock.Now = DateTimeOffset.FromUnixTimeSeconds(exp + 1);
        Assert.False(replicaB.IsConsumed(decision));
    }
}
