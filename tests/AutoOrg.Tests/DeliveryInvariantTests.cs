using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>What one delivery must keep across retries, nested submissions, reentrant turns and cluster forwards.</summary>
public sealed class DeliveryInvariantTests
{
    private const string Source = """
        org DeliveryInvariants version "1.0.0"
          msg Start(id: Id)
          msg Nested(id: Id)
          msg First(id: Id)
          msg Second(id: Id)
          msg Ask(id: Id)
          msg Reply(id: Id)
          msg Slow(id: Id)
          msg Fast(id: Id)
          msg Done(id: Id)
          msg Pass(id: Id)
          readonly tool Lookup { peek(id: Id) -> Str }
          irreversible tool Ledger { charge(id: Id) -> Str }
          role Owner sla 1h timeout expire
          task Approve(id: Id) { prompt "Approve?" response { approved: Bool } authorizes when approved }
          actor Source[id: Id] {
            state { n: Int = 0 }
            on s: Start from Client {
              n = n + 1
              emit First(s.id) -> Sink
              call Ledger.charge(s.id)
              emit Ask(s.id) -> Helper
              emit Second(s.id) -> Sink
            }
            on s: Nested from Client { n = n + 1 emit First(s.id) -> Sink }
          }
          agent Helper {
            model "m" turns 2
            receives Ask
            emits Reply -> Sink
            escalates Owner
            "Reply."
          }
          actor Sink[id: Id] {
            state { n: Int = 0 }
            on m: First from Source { n = n + 1 emit Done(m.id) -> External }
            on m: Second from Source { n = n + 1 }
            on m: Reply from Helper { n = n + 1 }
          }
          actor Approval[id: Id] {
            state { expired: Bool = false }
            on s: Start from Client { assign Approve(s.id) -> {Owner} on_hash s.id emit Ask(s.id) -> Reporter }
            on timeout Approve { expired = true emit Done(id) -> External }
          }
          agent Reporter {
            model "m" turns 2
            receives Ask
            emits Done -> External
            escalates Owner
            "Report."
          }
          reentrant actor Inspector[id: Id] {
            state { n: Int = 0 tags: Set<Str> = {} }
            on s: Slow from Client {
              tags += "slow"
              let seen = call Lookup.peek(s.id)
              n = n + 1
            }
            on f: Fast from Client { n = n + 10 tags += "fast" }
          }
          actor Entry[id: Id] {
            state { n: Int = 0 }
            on s: Start from Client { n = n + 1 emit Pass(s.id) -> Relay }
          }
          agent Relay {
            model "m" turns 2
            receives Pass
            emits Pass -> Mirror
            emits Done -> External
            escalates Owner
            "Pass it on."
          }
          agent Mirror {
            model "m" turns 2
            receives Pass
            emits Pass -> Relay
            emits Done -> External
            escalates Owner
            "Pass it back."
          }
        """;

    private static readonly OrgBundle Bundle = OrgBundle.Build(AorgParser.Parse(Source), Source);

    private sealed class Tool(string name, Func<CancellationToken, Task<object?>> run) : IOrgToolAdapter
    {
        public string ToolName => name;
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default) => run(ct);
    }

    private sealed class EmitOnce(AgentCapabilityShell shell, params string[] tools) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            foreach (var tool in tools)
                await shell.BoundTools.OfType<AIFunction>().Single(t => t.Name == tool)
                    .InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["id"] = "k" }), cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class NeverAnswers : IRoleTaskHandler
    {
        public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct = default)
            => Task.FromResult(new RoleTaskResponse(new Dictionary<string, object?>(), "", TimedOut: true));
    }

    /// <summary>An in-memory store that makes the engine reload state for every turn, as a shared database does.</summary>
    private sealed class SharedStore() : ForwardingActorStateStore(new InMemoryActorStateStore())
    {
        private int _openTurns;
        public int OpenTurns => Volatile.Read(ref _openTurns);
        public override bool IsDistributed => true;

        public override async Task<IAsyncDisposable> AcquireDistributedLockAsync(string actorName, string key, CancellationToken ct = default)
        {
            var handle = await base.AcquireDistributedLockAsync(actorName, key, ct);
            Interlocked.Increment(ref _openTurns);
            return new OpenTurn(this, handle);
        }

        private sealed class OpenTurn(SharedStore store, IAsyncDisposable handle) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                Interlocked.Decrement(ref store._openTurns);
                return handle.DisposeAsync();
            }
        }
    }

    /// <summary>Writes what happens to the Source actor's batches to a log shared with the turns and tools of the test.</summary>
    private sealed class BatchLog(ConcurrentQueue<string> log) : ForwardingActorStateStore(new InMemoryActorStateStore())
    {
        private void Add(string actorName, string entry)
        {
            if (actorName == "Source") log.Enqueue(entry);
        }

        public override async Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default)
        {
            var claimed = await base.TryClaimBatchAsync(actorName, key, batchId, owner, lease, ct);
            Add(actorName, claimed ? "claim" : "claim refused");
            return claimed;
        }
        public override async Task<bool> TryCheckpointBatchAsync(string actorName, string key, string batchId, string owner, int deliveredThrough, CancellationToken ct = default)
        {
            var stored = await base.TryCheckpointBatchAsync(actorName, key, batchId, owner, deliveredThrough, ct);
            Add(actorName, stored ? $"checkpoint {deliveredThrough}" : "checkpoint refused");
            return stored;
        }
        public override async Task<bool> TryAcknowledgeBatchAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        {
            var acknowledged = await base.TryAcknowledgeBatchAsync(actorName, key, batchId, owner, ct);
            Add(actorName, acknowledged ? "ack" : "ack refused");
            return acknowledged;
        }
        public override async Task<ActorDeliveryBatch?> RecordClaimedBatchFailureAsync(string actorName, string key, string batchId, string owner, BatchFailure failure, CancellationToken ct = default)
        {
            var failed = await base.RecordClaimedBatchFailureAsync(actorName, key, batchId, owner, failure, ct);
            Add(actorName, failed is null ? "failure refused" : failed.Dead ? "dead" : $"failed {failed.Attempts}");
            return failed;
        }
        public override Task ReleaseBatchClaimAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        {
            Add(actorName, "release");
            return base.ReleaseBatchClaimAsync(actorName, key, batchId, owner, ct);
        }
    }

    private static OrgFabricEngine Engine(
        DeliveryBindingEntry? delivery = null, Func<CancellationToken, Task<object?>>? lookup = null,
        Func<CancellationToken, Task<object?>>? charge = null, IActorStateStore? store = null, IRoleTaskHandler? roleTasks = null)
    {
        var config = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["m"] = new("stub", "chat_completions") },
            new Dictionary<string, DecisionTierBinding>(), DeliveryBinding: delivery);
        var passes = 0;
        return new OrgFabricEngine(Bundle, ProofPolicy.UnsafeUnverified, config,
                [new Tool("Lookup", lookup ?? (_ => Task.FromResult<object?>("ok"))), new Tool("Ledger", charge ?? (_ => Task.FromResult<object?>("ok")))],
                roleTasks ?? new AutoRespondRoleTaskHandler(), actorStateStore: store)
            .RegisterExternalAgent("Helper", shell => new ChatClientAgent(new EmitOnce(shell, "emit_Reply_to_Sink"), name: shell.AgentName))
            .RegisterExternalAgent("Reporter", shell => new ChatClientAgent(new EmitOnce(shell, "emit_Done_to_External"), name: shell.AgentName))
            .RegisterExternalAgent("Relay", shell => PassOn(shell, "emit_Pass_to_Mirror"))
            .RegisterExternalAgent("Mirror", shell => PassOn(shell, "emit_Pass_to_Relay"));

        // Agents that nothing stops would overflow the stack and end the test process, so they fail after ten turns instead.
        AIAgent PassOn(AgentCapabilityShell shell, string tool) => Interlocked.Increment(ref passes) > 10
            ? throw new InvalidOperationException("Nothing stopped the agents.")
            : new ChatClientAgent(new EmitOnce(shell, tool, "emit_Done_to_External"), name: shell.AgentName);
    }

    private static OrgEnvelope Envelope(string msgType, string id, string? root = null, string target = "Source")
        => new(id, "corr", "Client", target, msgType, new Dictionary<string, object?> { ["id"] = "k" }, root);

    private static async Task AssertDrainedAsync(OrgFabricEngine engine)
        => Assert.All(await engine.ActorStore.LoadAllAsync(Bundle.Spec.Actors.ToDictionary(a => a.Name)), e => Assert.Empty(e.PendingBatches));

    [Fact]
    public async Task EffectsAndAgentEmitsReachTheirReceiversInOrder()
    {
        var turns = new ConcurrentQueue<string>();
        await using var engine = Engine(charge: _ => { turns.Enqueue("charge"); return Task.FromResult<object?>("ok"); });
        engine.OnActorTurnExecuted = (_, actor, _, msgType, _) => turns.Enqueue($"{actor}:{msgType}");

        await engine.SubmitExternalAsync("corr", "Client", "Source", "Start", new() { ["id"] = "k" }, "start");

        // The agent's reply commits before the batch moves on, so a later failure can't rerun the agent.
        Assert.Equal(["Source:Start", "Sink:First", "charge", "Sink:Reply", "Sink:Second"], turns);
        await AssertDrainedAsync(engine);
    }

    [Fact]
    public async Task DeferredBatchResumesAtItsCursorWithTheSameInboxRoot()
    {
        var charges = 0;
        await using var engine = Engine(
            new DeliveryBindingEntry(ReceiverWaitMs: 1, RetryBackoffMinMs: 1, RetryBackoffMaxMs: 5,
                Targets: new Dictionary<string, DeliveryTargetEntry> { ["Helper"] = new(MaxConcurrency: 1) }),
            charge: _ => Task.FromResult<object?>(Interlocked.Increment(ref charges)));
        var roots = new ConcurrentQueue<string?>();
        engine.OnExternalOutput += output => roots.Enqueue(output.RootEnvelopeId);
        var helperPermit = await engine.InternalDelivery.AcquireTargetPermitOrDeferAsync("Helper", isInternal: false, isRetry: false, default);

        var handoff = await engine.SubmitExternalWithHandoffAsync(Envelope("Start", "start", root: "inbox-root"));
        Assert.False(await engine.DeliverPendingAsync(handoff));
        Assert.Contains(engine.FlightLog, f => f.EventKind == "OUTBOX_DEFERRED" && f.Detail.Contains("delivered_through=2"));
        helperPermit!.Dispose();
        await engine.InternalDelivery.WaitForDeferredDeliveriesAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, charges);
        Assert.Equal(3, engine.GetActorState("Sink", "k")!["n"]);
        Assert.Equal("inbox-root", Assert.Single(roots));
        await AssertDrainedAsync(engine);
    }

    [Fact]
    public async Task ToolCanSubmitWhileItsBatchHoldsTheOnlyInternalSlot()
    {
        OrgFabricEngine? engine = null;
        await using var runtime = engine = Engine(new DeliveryBindingEntry(InternalConcurrency: 1), charge: async ct =>
        {
            await engine!.SubmitExternalAsync("corr", "Client", "Source", "Nested", new() { ["id"] = "other" }, "nested", ct);
            // The nested cascade is finished when the call returns, not left for the caller's.
            Assert.Equal(1, engine.GetActorState("Sink", "other")!["n"]);
            Assert.Single(engine.GetExternalOutputs(), o => Equals(o.Payload["id"], "other"));
            return "ok";
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await runtime.SubmitExternalAsync("corr", "Client", "Source", "Start", new() { ["id"] = "k" }, "start", timeout.Token);

        Assert.Equal(3, runtime.GetActorState("Sink", "k")!["n"]);
        await AssertDrainedAsync(runtime);
    }

    [Fact]
    public async Task ReentrantTurnReleasesTheSharedStoreAndRebasesOntoTheInterleavedCommit()
    {
        var store = new SharedStore();
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        await using var engine = Engine(store: store, lookup: async _ =>
        {
            entered.SetResult();
            await release.Task;
            return "ok";
        });

        var slow = engine.SubmitExternalAsync("corr", "Client", "Inspector", "Slow", new() { ["id"] = "k" }, "slow");
        await entered.Task;
        Assert.Equal(0, store.OpenTurns);
        await engine.SubmitExternalAsync("corr", "Client", "Inspector", "Fast", new() { ["id"] = "k" }, "fast").WaitAsync(TimeSpan.FromSeconds(10));
        release.SetResult();
        await slow;

        var saved = (await store.LoadOneAsync("Inspector", "k", Bundle.Spec.Actors.Single(a => a.Name == "Inspector")))!.State;
        Assert.Equal(11, saved.Fields["n"]);
        Assert.Equal(["fast", "slow"], ((IEnumerable<string>)saved.Fields["tags"]!).Order());
        Assert.Equal(["fast", "slow"], saved.ProcessedEnvelopeIds.Order());
        Assert.Equal(0, store.OpenTurns);
    }

    [Fact]
    public async Task ForwarderReceivesTheDeliveryItContinues()
    {
        var hops = new ConcurrentQueue<(string MsgType, int HopCount, string? Root, bool CommitOnly, bool InboxRoot)>();
        await using var engine = Engine();
        engine.ClusterActorForwarder = (hop, _) =>
        {
            hops.Enqueue((hop.Envelope.MsgType, hop.HopCount, hop.InboxRootEnvelopeId, hop.ReceiverCommitOnly, hop.InboxRoot));
            return Task.FromResult(hop.ActorName == "Sink" ? new ActorForwardResult() : null);
        };

        var handoff = await engine.SubmitExternalWithHandoffAsync(Envelope("Start", "start", root: "inbox-root"), default, awaitForwardedCascade: false, hopCount: 3);
        Assert.True(await engine.DeliverPendingAsync(handoff));

        Assert.Equal(
            [("Start", 3, "inbox-root", true, true), ("First", 4, "inbox-root", true, false), ("Reply", 4, "inbox-root", true, false), ("Second", 4, "inbox-root", true, false)],
            hops);
    }

    [Fact]
    public async Task ScheduledEnvelopeKeepsItsHopCountOnAnotherFlow()
    {
        var scheduled = new Queue<Func<CancellationToken, Task>>();
        var hops = new List<(string MsgType, int HopCount)>();
        await using var engine = Engine();
        engine.OnEnvelopeScheduled = (_, dispatch) => scheduled.Enqueue(dispatch);
        engine.ClusterActorForwarder = (hop, _) =>
        {
            hops.Add((hop.Envelope.MsgType, hop.HopCount));
            return Task.FromResult<ActorForwardResult?>(null);
        };

        await engine.SubmitExternalAsync("corr", "Client", "Source", "Start", new() { ["id"] = "k" }, "start");
        while (scheduled.TryDequeue(out var dispatch)) await dispatch(default);

        Assert.Equal([("Start", 0), ("First", 1), ("Second", 1), ("Reply", 1)], hops);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutputsKeepTheirRootWithoutTheOriginalCascade(bool scheduled)
    {
        var store = new InMemoryActorStateStore();
        await using (var stopped = Engine(store: store))
            await stopped.SubmitExternalWithHandoffAsync(Envelope("Start", "start", root: "inbox-root", target: "Approval"));

        await using var engine = Engine(store: store, roleTasks: new NeverAnswers());
        var pending = new Queue<Func<CancellationToken, Task>>();
        if (scheduled) engine.OnEnvelopeScheduled = (_, dispatch) => pending.Enqueue(dispatch);
        await engine.RecoverPendingOutboxesAsync();
        while (pending.TryDequeue(out var dispatch)) await dispatch(default);

        // The timeout's own cascade is delivered before the effect that follows the role task.
        Assert.Equal(["Approval", "Reporter"], engine.GetExternalOutputs().Select(o => o.Sender));
        Assert.All(engine.GetExternalOutputs(), output => Assert.Equal("inbox-root", output.RootEnvelopeId));
    }

    [Fact]
    public async Task ARoleTimeoutStartsANewCountOfHops()
    {
        await using var engine = Engine(new DeliveryBindingEntry(MaxHops: 2), roleTasks: new NeverAnswers());
        // The message arrives with the limit used up, so only the timeout's own cascade may still emit.
        await engine.SubmitExternalAsync("corr", "Client", "Approval", "Start", new() { ["id"] = "k" }, "start", default,
            receiverCommitOnly: false, ingressRoot: false, hopCount: 2);
        Assert.Equal(["Approval"], engine.GetExternalOutputs().Select(o => o.Sender));
        Assert.Equal(1, engine.InternalDelivery.MaxHopsExceededCount);
    }

    private static string[] Dropped(OrgFabricEngine engine)
        => [.. engine.FlightLog.Where(f => f.EventKind == "DELIVERY_MAX_HOPS_EXCEEDED").Select(f => $"{f.Principal} {f.Detail}")];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaxHopsStopsAgentsThatOnlyMessageEachOther(bool scheduled)
    {
        await using var engine = Engine(new DeliveryBindingEntry(MaxHops: 2));
        var pending = new Queue<Func<CancellationToken, Task>>();
        if (scheduled) engine.OnEnvelopeScheduled = (_, dispatch) => pending.Enqueue(dispatch);
        async Task SubmitAsync()
        {
            await engine.SubmitExternalAsync("corr", "Client", "Relay", "Pass", new() { ["id"] = "k" }, "pass");
            while (pending.TryDequeue(out var dispatch)) await dispatch(default);
        }

        await SubmitAsync();
        const string dropped = "Agent:Relay dropped emit Pass -> Mirror at hop 3 (max_hops=2)";
        Assert.Equal([dropped], Dropped(engine));
        Assert.Equal(3, engine.FlightLog.Count(f => f.EventKind == "AGENT_RUN"));
        // The last turn's other message is still delivered.
        Assert.Equal(["Mirror", "Relay", "Relay"], engine.GetExternalOutputs().Select(o => o.Sender).Order());

        // A redelivery sends the saved messages again. They keep their hops, so it ends at the same message.
        await SubmitAsync();
        Assert.Equal([dropped, dropped], Dropped(engine));
        Assert.Equal(3, engine.FlightLog.Count(f => f.EventKind == "AGENT_RUN"));
        Assert.Equal(3, engine.FlightLog.Count(f => f.EventKind == "AGENT_DUPLICATE_IGNORED"));
    }

    [Fact]
    public async Task ADeferredDeliveryToAnAgentCountsItsHopOnce()
    {
        await using var engine = Engine(new DeliveryBindingEntry(ReceiverWaitMs: 1, MaxHops: 3, RetryBackoffMinMs: 1, RetryBackoffMaxMs: 5,
            Targets: new Dictionary<string, DeliveryTargetEntry> { ["Relay"] = new(MaxConcurrency: 1) }));
        var relayPermit = await engine.InternalDelivery.AcquireTargetPermitOrDeferAsync("Relay", isInternal: false, isRetry: false, default);
        await engine.SubmitExternalAsync("corr", "Client", "Entry", "Start", new() { ["id"] = "k" }, "start");
        Assert.Contains(engine.FlightLog, f => f.EventKind == "OUTBOX_DEFERRED");
        relayPermit!.Dispose();
        await engine.InternalDelivery.WaitForDeferredDeliveriesAsync(TimeSpan.FromSeconds(10));

        // The actor's emit is hop 1, and the agents' messages are hops 2 and 3.
        Assert.Equal(["Agent:Relay dropped emit Pass -> Mirror at hop 4 (max_hops=3)"], Dropped(engine));
        Assert.Equal(3, engine.FlightLog.Count(f => f.EventKind == "AGENT_RUN"));
        await AssertDrainedAsync(engine);
    }

    /// <summary>Starts an engine whose turns and tool calls go to <paramref name="log"/>, next to the store's batch operations.</summary>
    private static OrgFabricEngine LoggedEngine(ConcurrentQueue<string> log, IActorStateStore store, Func<CancellationToken, Task<object?>>? charge = null)
    {
        var engine = Engine(store: store, charge: ct =>
        {
            log.Enqueue("charge");
            return charge is null ? Task.FromResult<object?>("ok") : charge(ct);
        });
        engine.OnActorTurnExecuted = (_, actor, _, msgType, outcome) =>
            log.Enqueue(outcome == nameof(DuplicateEnvelopeIgnored) ? $"{actor}:{msgType} ignored" : $"{actor}:{msgType}");
        return engine;
    }

    private static async Task<ActorDeliveryBatch> PendingSourceBatchAsync(IActorStateStore store)
        => Assert.Single((await store.LoadOneAsync("Source", "k", Bundle.Spec.Actors.Single(a => a.Name == "Source")))!.PendingBatches);

    [Fact]
    public async Task RestartResumesACrashedDeliveryAtItsStoredCursor()
    {
        var log = new ConcurrentQueue<string>();
        var store = new BatchLog(log);
        await using (var crashed = Engine(store: store))
            await crashed.SubmitExternalWithHandoffAsync(Envelope("Start", "start"));
        // The process died after it stored the first two effects as delivered. Its lease has expired since.
        var batchId = (await PendingSourceBatchAsync(store)).BatchId;
        Assert.True(await store.TryClaimBatchAsync("Source", "k", batchId, "crashed", TimeSpan.FromMinutes(1)));
        Assert.True(await store.TryCheckpointBatchAsync("Source", "k", batchId, "crashed", 2));
        await store.ReleaseBatchClaimAsync("Source", "k", batchId, "crashed");
        log.Clear();

        await using var restarted = LoggedEngine(log, store);
        await restarted.RecoverPendingOutboxesAsync();

        Assert.Equal(["claim", "Sink:Reply", "Sink:Second", "ack"], log);
        await AssertDrainedAsync(restarted);
    }

    [Fact]
    public async Task FailedEffectIsRetriedFromItsCursorThenDeadLetteredAndRequeued()
    {
        var log = new ConcurrentQueue<string>();
        var store = new BatchLog(log);
        var down = true;
        await using var engine = LoggedEngine(log, store, _ => down ? throw new InvalidOperationException("ledger down") : Task.FromResult<object?>("ok"));
        engine.OutboxRetry = OutboxRetryTests.WithoutWaiting(maxAttempts: 2);

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.SubmitExternalAsync("corr", "Client", "Source", "Start", new() { ["id"] = "k" }, "start"));
        Assert.Equal(["Source:Start", "claim", "Sink:First", "charge", "checkpoint 1", "failed 1", "release"], log);

        log.Clear();
        await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero);
        Assert.Equal(["claim", "charge", "dead", "release"], log.Where(e => !e.StartsWith("Sink")));
        var dead = await PendingSourceBatchAsync(store);
        Assert.Equal((true, 1), (dead.Dead, dead.DeliveredThrough));

        log.Clear();
        down = false;
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await engine.RequeueDeadOutboxBatchAsync(dead.BatchId)).Change);
        Assert.Equal(1, await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero));
        Assert.Equal(["claim", "charge", "Sink:Reply", "Sink:Second", "ack"], log);
        Assert.Equal(3, engine.GetActorState("Sink", "k")!["n"]);
        await AssertDrainedAsync(engine);
    }

    [Fact]
    public async Task CancelledDeliveryIsNotAFailureAndRecoveryRedeliversIt()
    {
        var log = new ConcurrentQueue<string>();
        var store = new BatchLog(log);
        using var stopping = new CancellationTokenSource();
        await using var engine = LoggedEngine(log, store, ct =>
        {
            stopping.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<object?>("ok");
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.SubmitExternalAsync(
            "corr", "Client", "Source", "Start", new() { ["id"] = "k" }, "start", stopping.Token));
        Assert.Equal(["Source:Start", "claim", "Sink:First", "charge", "release"], log);
        var pending = await PendingSourceBatchAsync(store);
        Assert.Equal((0, false, 0), (pending.Attempts, pending.Dead, pending.DeliveredThrough));

        log.Clear();
        await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero);
        // At-least-once: the emit goes out again under its original id, and its receiver ignores it.
        Assert.Equal(["claim", "Sink:First ignored", "charge", "Sink:Reply", "Sink:Second", "ack"], log);
        Assert.Equal(3, engine.GetActorState("Sink", "k")!["n"]);
        await AssertDrainedAsync(engine);
    }

    [Fact]
    public async Task DelivererThatLostItsLeaseCannotFinishTheBatch()
    {
        var log = new ConcurrentQueue<string>();
        var store = new BatchLog(log);
        OrgFabricEngine? engine = null;
        var taken = false;
        await using var owner = engine = LoggedEngine(log, store, async _ =>
        {
            if (taken) return "ok";
            taken = true;
            var batchId = (await PendingSourceBatchAsync(store)).BatchId;
            // Expire the lease, then let another deliverer take it.
            Assert.True(await store.TryClaimBatchAsync("Source", "k", batchId, engine!.OutboxLeaseOwner, TimeSpan.Zero));
            Assert.True(await store.TryClaimBatchAsync("Source", "k", batchId, "other", TimeSpan.FromMinutes(1)));
            return "ok";
        });

        var handoff = await owner.SubmitExternalWithHandoffAsync(Envelope("Start", "start"));
        Assert.False(await owner.DeliverPendingAsync(handoff));

        Assert.Contains("ack refused", log);
        Assert.DoesNotContain(log, e => e == "ack" || e.StartsWith("failed") || e.StartsWith("checkpoint"));
        var pending = await PendingSourceBatchAsync(store);
        Assert.Equal((0, 0), (pending.Attempts, pending.DeliveredThrough));

        await store.ReleaseBatchClaimAsync("Source", "k", pending.BatchId, "other");
        await owner.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero);
        Assert.Equal(3, owner.GetActorState("Sink", "k")!["n"]);
        await AssertDrainedAsync(owner);
    }
}
