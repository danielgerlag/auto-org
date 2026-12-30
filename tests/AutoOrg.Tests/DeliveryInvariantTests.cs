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
        """;

    private static readonly OrgBundle Bundle = OrgBundle.Build(AorgParser.Parse(Source), Source);

    private sealed class Tool(string name, Func<CancellationToken, Task<object?>> run) : IOrgToolAdapter
    {
        public string ToolName => name;
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default) => run(ct);
    }

    private sealed class EmitOnce(AgentCapabilityShell shell, string tool) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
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
    private sealed class SharedStore : IActorStateStore
    {
        private readonly IActorStateStore _inner = new InMemoryActorStateStore();
        private int _openTurns;
        public int OpenTurns => Volatile.Read(ref _openTurns);
        public bool IsDistributed => true;
        public string Capabilities => _inner.Capabilities;

        private sealed class OpenTurn(SharedStore store, IAsyncDisposable handle) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                Interlocked.Decrement(ref store._openTurns);
                return handle.DisposeAsync();
            }
        }

        public async Task<IAsyncDisposable> AcquireDistributedLockAsync(string actorName, string key, CancellationToken ct = default)
        {
            var handle = await _inner.AcquireDistributedLockAsync(actorName, key, ct);
            Interlocked.Increment(ref _openTurns);
            return new OpenTurn(this, handle);
        }
        public Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(IReadOnlyDictionary<string, ActorDecl> actors, CancellationToken ct = default) => _inner.LoadAllAsync(actors, ct);
        public Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default) => _inner.LoadOneAsync(actorName, key, actor, ct);
        public Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default) => _inner.CommitAsync(actorName, key, state, batch, ct);
        public Task AcknowledgeAsync(string actorName, string key, string batchId, CancellationToken ct = default) => _inner.AcknowledgeAsync(actorName, key, batchId, ct);
        public Task<bool> TryAcknowledgeBatchAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default) => _inner.TryAcknowledgeBatchAsync(actorName, key, batchId, owner, ct);
        public Task<ActorDeliveryBatch?> RecordBatchFailureAsync(string actorName, string key, string batchId, string error, int maxAttempts, bool permanent = false, CancellationToken ct = default) => _inner.RecordBatchFailureAsync(actorName, key, batchId, error, maxAttempts, permanent, ct);
        public Task<ActorDeliveryBatch?> RecordClaimedBatchFailureAsync(string actorName, string key, string batchId, string owner, string error, int maxAttempts, bool permanent, CancellationToken ct = default) => _inner.RecordClaimedBatchFailureAsync(actorName, key, batchId, owner, error, maxAttempts, permanent, ct);
        public Task<bool> RequeueDeadBatchAsync(string actorName, string key, string batchId, CancellationToken ct = default) => _inner.RequeueDeadBatchAsync(actorName, key, batchId, ct);
        public Task<bool> DiscardDeadBatchAsync(string actorName, string key, string batchId, CancellationToken ct = default) => _inner.DiscardDeadBatchAsync(actorName, key, batchId, ct);
        public Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default) => _inner.TryClaimBatchAsync(actorName, key, batchId, owner, lease, ct);
        public Task ReleaseBatchClaimAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default) => _inner.ReleaseBatchClaimAsync(actorName, key, batchId, owner, ct);
        public Task<bool> TryCheckpointBatchAsync(string actorName, string key, string batchId, string owner, int deliveredThrough, CancellationToken ct = default) => _inner.TryCheckpointBatchAsync(actorName, key, batchId, owner, deliveredThrough, ct);
        public Task<OutboxBacklogStats> GetPendingOutboxStatsAsync(string? actorPrefix = null, CancellationToken ct = default) => _inner.GetPendingOutboxStatsAsync(actorPrefix, ct);
    }
    private static OrgFabricEngine Engine(
        DeliveryBindingEntry? delivery = null, Func<CancellationToken, Task<object?>>? lookup = null,
        Func<CancellationToken, Task<object?>>? charge = null, IActorStateStore? store = null, IRoleTaskHandler? roleTasks = null)
    {
        var config = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["m"] = new("stub", "chat_completions") },
            new Dictionary<string, DecisionTierBinding>(), DeliveryBinding: delivery);
        return new OrgFabricEngine(Bundle, ProofPolicy.UnsafeUnverified, config,
                [new Tool("Lookup", lookup ?? (_ => Task.FromResult<object?>("ok"))), new Tool("Ledger", charge ?? (_ => Task.FromResult<object?>("ok")))],
                roleTasks ?? new AutoRespondRoleTaskHandler(), actorStateStore: store)
            .RegisterExternalAgent("Helper", shell => new ChatClientAgent(new EmitOnce(shell, "emit_Reply_to_Sink"), name: shell.AgentName))
            .RegisterExternalAgent("Reporter", shell => new ChatClientAgent(new EmitOnce(shell, "emit_Done_to_External"), name: shell.AgentName));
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

        // One output from the role task's timeout, one from the agent.
        Assert.Equal(["Approval", "Reporter"], engine.GetExternalOutputs().Select(o => o.Sender).Order());
        Assert.All(engine.GetExternalOutputs(), output => Assert.Equal("inbox-root", output.RootEnvelopeId));
    }
}
