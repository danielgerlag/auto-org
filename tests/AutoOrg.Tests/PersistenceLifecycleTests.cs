using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Server;
using Xunit;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

/// <summary>Runs timing- and stack-sensitive tests without parallel CPU starvation.</summary>
[CollectionDefinition(nameof(SerialTimingCollection), DisableParallelization = true)]
public sealed class SerialTimingCollection;

[Collection(nameof(SerialTimingCollection))]
public sealed class PersistenceLifecycleTests
{
    private const string Source = """
        org PersistenceLifecycle version "1.0"
          msg Increment(id: Id)
          msg Open(id: Id)
          role Reviewer sla 1h timeout expire
          task Approve() { prompt "Approve?" response { approved: Bool } authorizes when approved }
          actor Counter[id: Id] {
            state { ready: Bool = false count: Int = 0 }
            on m: Increment from Caller {
              stash_until ready
              count = count + 1
            }
            on m: Open from Caller { ready = true }
            on r: Approve from Reviewer { require r.approved }
          }
        """;
    private static OrgBundle Bundle()
        => OrgBundle.Build(AorgParser.Parse(Source), Source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
    private static OrgRuntimeConfig Config => new(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());

    [Fact]
    public async Task IdenticalConservationRefreshDoesNotOverwriteANewerReplicaCommit()
    {
        const string source = """
            org Replica
              actor Account[id: Id] { state { sent: Int = 0 received: Int = 0 } }
              verify V { conservation Balance: sum(Account.sent) == sum(Account.received) }
            """;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source);
        var actor = bundle.Spec.Actors.Single();
        var store = new InMemoryActorStateStore();
        var state = ActorInstanceState.CreateInitial(actor);
        await store.CommitAsync(actor.Name, "k", state);
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, Config, [], new AutoRespondRoleTaskHandler(), actorStateStore: store);
        Assert.Equal(0, engine.GetActorState(actor.Name, "k")!["sent"]);
        state.Fields["sent"] = state.Fields["received"] = 7;
        await store.CommitAsync(actor.Name, "k", state);
        Assert.Equal(0, await engine.UpgradeBundleAsync(bundle));
        Assert.Equal(7, (await store.LoadOneAsync(actor.Name, "k", actor))!.State.Fields["sent"]);
    }

    [Fact]
    public async Task RecoveryReplaysTimerAndReminderEffectsFromSharedBatchFormat()
    {
        var bundle = Bundle();
        var actor = bundle.Spec.Actors[0];
        var state = ActorInstanceState.CreateInitial(actor);
        var batch = ActorStateCodec.Materialize(bundle.Spec.Name, actor, "k",
            new("schedule-input", "original-correlation", "Caller", actor.Name, "Open", new Dictionary<string, object?>()),
            bundle.LawSha256, [], state,
            [new ScheduleTimerOutbox("warm", "1h"), new CancelTimerOutbox("warm"),
             new ScheduleReminderOutbox("follow", "1h", "1m"), new CancelReminderOutbox("cancelled")], []);
        var store = new InMemoryActorStateStore();
        await store.CommitAsync(actor.Name, "k", state, batch);
        var reminders = new InMemoryReminderStore();
        await reminders.ScheduleAsync(actor.Name, "k", "cancelled", "old-correlation", TimeSpan.FromHours(1));
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, Config, [], new AutoRespondRoleTaskHandler(), actorStateStore: store, reminderStore: reminders);
        Assert.Equal(4, await engine.RecoverPendingOutboxesAsync());
        var active = Assert.Single(await reminders.ListActiveAsync());
        Assert.Equal("follow", active.ReminderName);
        Assert.Equal("original-correlation", active.CorrelationId);
        Assert.Equal(TimeSpan.FromMinutes(1), active.Period);
        Assert.Empty((await store.LoadOneAsync(actor.Name, "k", actor))!.PendingBatches);
        Assert.Equal(0, await engine.RecoverPendingOutboxesAsync());
    }

    [Fact]
    public async Task DurableUnstashSurvivesCrashBetweenCommitAndReplay()
    {
        var bundle = Bundle();
        var store = new InMemoryActorStateStore();
        await using (var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, Config, [], new AutoRespondRoleTaskHandler(),
            actorStateStore: new CrashAfterReplayCommit(store)))
        {
            await engine.SubmitExternalAsync("original-correlation", "Caller", "Counter", "Increment", new() { ["id"] = "k" }, "original-stash");
            await Assert.ThrowsAsync<IOException>(() => engine.SubmitExternalAsync("opener-correlation", "Caller", "Counter", "Open", new() { ["id"] = "k" }, "opener"));
        }
        var persisted = (await store.LoadOneAsync("Counter", "k", bundle.Spec.Actors[0]))!;
        var batch = Assert.Single(persisted.PendingBatches);
        Assert.Empty(batch.Effects);
        Assert.Equal("original-stash", Assert.Single(batch.ReplayEnvelopes).EnvelopeId);
        Assert.Equal("original-correlation", batch.ReplayEnvelopes[0].CorrelationId);
        Assert.Empty(persisted.State.StashedEnvelopes);
        await using var recovered = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, Config, [], new AutoRespondRoleTaskHandler(), actorStateStore: store);
        Assert.Equal(1, await recovered.RecoverPendingOutboxesAsync());
        Assert.Equal(1, recovered.GetActorState("Counter", "k")!["count"]);
        Assert.Empty((await store.LoadOneAsync("Counter", "k", bundle.Spec.Actors[0]))!.PendingBatches);
        Assert.Equal(0, await recovered.RecoverPendingOutboxesAsync());
    }

    [Fact]
    public async Task RecoveryUsesOriginalApprovalContextAndRetainsSuspendedBatch()
    {
        var bundle = Bundle();
        var actor = bundle.Spec.Actors[0];
        var store = new InMemoryActorStateStore();
        var state = ActorInstanceState.CreateInitial(actor);
        state.Fields["count"] = 1;
        var batch = ActorStateCodec.Materialize(bundle.Spec.Name, actor, "k",
            new("approval-input", "original-correlation", "Caller", "Counter", "Open", new Dictionary<string, object?>()),
            "original-law", ["original-group"], state, [new RoleTaskOutbox("Reviewer", "Approve", new Dictionary<string, object?>(), "original-bound-hash")], []);
        await store.CommitAsync("Counter", "k", state, batch);
        state.Fields["count"] = 2;
        await store.CommitAsync("Counter", "k", state);
        var approval = new CapturingApproval();
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, Config, [], approval, actorStateStore: store);
        approval.Suspend = true;
        await Assert.ThrowsAsync<IOException>(() => engine.RecoverPendingOutboxesAsync());
        Assert.Equal(batch.BatchId, Assert.Single((await store.LoadOneAsync("Counter", "k", actor))!.PendingBatches).BatchId);
        approval.Suspend = false;
        Assert.Equal(1, await engine.RecoverPendingOutboxesAsync());
        Assert.Equal(1, approval.Seen!.ActorStateSnapshot!["count"]);
        Assert.Equal("original-correlation", approval.Seen.CorrelationId);
        Assert.Equal("original-bound-hash", approval.Seen.BoundHash);
        Assert.Equal(2, (await store.LoadOneAsync("Counter", "k", actor))!.State.Fields["count"]);
    }

    [Fact]
    public async Task ReceiverCommitOnlyReturnsBeforeDescendantDeliveryAndRecoveryCompletes()
    {
        const string source = """
            org DescendantDelivery version "1.0"
              msg Start(id: Id)
              msg Next(id: Id)
              msg Done(id: Id)
              actor A[id: Id] {
                state { turns: Int = 0 }
                on m: Start from Caller { turns = turns + 1 emit Next(m.id) -> B }
              }
              actor B[id: Id] {
                state { turns: Int = 0 }
                on m: Next from A { turns = turns + 1 emit Done(m.id) -> External }
              }
            """;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var store = new InMemoryActorStateStore();
        await using var sender = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, Config, [], new AutoRespondRoleTaskHandler());
        await using var receiver = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, Config, [], new AutoRespondRoleTaskHandler(), actorStateStore: store);
        sender.ClusterActorForwarder = async (hop, ct) =>
        {
            if (hop.ActorName != "B") return null;
            Assert.True(hop.ReceiverCommitOnly);
            var envelope = hop.Envelope;
            await receiver.SubmitExternalAsync(envelope.CorrelationId, envelope.Sender, envelope.Target, envelope.MsgType,
                new(envelope.Payload), envelope.EnvelopeId, ct, receiverCommitOnly: hop.ReceiverCommitOnly);
            return new ActorForwardResult();
        };
        await sender.SubmitExternalAsync("corr", "Caller", "A", "Start", new() { ["id"] = "k" });
        Assert.Equal(1, receiver.GetActorState("B", "k")!["turns"]);
        Assert.Empty(receiver.GetExternalOutputs("corr"));
        Assert.Empty((await sender.ActorStore.LoadOneAsync("A", "k", bundle.Spec.Actors[0]))!.PendingBatches);
        Assert.Single((await store.LoadOneAsync("B", "k", bundle.Spec.Actors[1]))!.PendingBatches);
        Assert.Equal(1, await receiver.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero));
        Assert.Single(receiver.GetExternalOutputs("corr"));

        await using var local = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, Config, [], new AutoRespondRoleTaskHandler());
        local.DeliverExternalOutput += (_, _) => throw new IOException("descendant external delivery failed");
        await Assert.ThrowsAsync<IOException>(() => local.SubmitExternalAsync("local", "Caller", "A", "Start", new() { ["id"] = "k" }));
        Assert.Empty((await local.ActorStore.LoadOneAsync("A", "k", bundle.Spec.Actors[0]))!.PendingBatches);
        Assert.Single((await local.ActorStore.LoadOneAsync("B", "k", bundle.Spec.Actors[1]))!.PendingBatches);
    }

    [Fact]
    public async Task LongSelfDeliveryChainUsesBoundedCallStack()
    {
        const string source = """
            org SelfDelivery version "1.0"
              msg Start(id: Id)
              msg Next(id: Id)
              actor Counter[id: Id] {
                state { turns: Int = 0 }
                on m: Start from Caller { emit Next(m.id) -> Counter }
                on m: Next from Counter {
                  turns = turns + 1
                  if turns < 2048 { emit Next(m.id) -> Counter }
                }
              }
            """;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, Config, [], new AutoRespondRoleTaskHandler());
        engine.OnActorTurnExecuted = (_, _, _, _, _) => System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await engine.SubmitExternalAsync("chain", "Caller", "Counter", "Start", new() { ["id"] = "k" }, ct: timeout.Token);
        Assert.Equal(2048, engine.GetActorState("Counter", "k")!["turns"]);
        Assert.Empty((await engine.ActorStore.LoadOneAsync("Counter", "k", bundle.Spec.Actors[0]))!.PendingBatches);
    }

    [Fact]
    public async Task NamespaceWrapperPreservesBatchIdentityAndIsolation()
    {
        var inner = new InMemoryActorStateStore();
        IActorStateStore first = new NamespacedActorStateStore("first", inner);
        IActorStateStore other = new NamespacedActorStateStore("other", inner);
        await PersistenceContractTests.AssertActorMutations(first);
        await other.CommitAsync("Counter", "k", PersistenceContractTests.State(20), PersistenceContractTests.Batch("other"));
        Assert.Equal(5, (await first.LoadOneAsync("Counter", "k", PersistenceContractTests.Actor))!.State.Fields["count"]);
        Assert.Equal(20, (await other.LoadOneAsync("Counter", "k", PersistenceContractTests.Actor))!.State.Fields["count"]);
    }

    /// <summary>Finds one batch without reading the whole actor, and opens turns that are not its lock handle.</summary>
    private sealed class ProjectingStore() : ForwardingActorStateStore(new InMemoryActorStateStore())
    {
        public List<string> TurnsOpened { get; } = [];
        public override Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default)
            => throw new InvalidOperationException("The whole actor was read.");
        public override Task<IActorTurn> OpenTurnAsync(string actorName, string key, CancellationToken ct = default)
        {
            TurnsOpened.Add(actorName);
            return base.OpenTurnAsync(actorName, key, ct);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamespaceWrapperUsesTheInnerStoresTurnsAndBatchLookups(bool shared)
    {
        var inner = new ProjectingStore();
        IActorStateStore store = new NamespacedActorStateStore("org", inner) { Share = shared ? new TurnShare(1) : null };
        var batch = PersistenceContractTests.Batch("projected");
        await using (var turn = await store.OpenTurnAsync("Counter", "k"))
            await turn.CommitAsync(PersistenceContractTests.State(1), batch);

        Assert.Equal(["org::Counter"], inner.TurnsOpened);
        var found = await store.LoadPendingBatchAsync("Counter", "k", PersistenceContractTests.Actor, batch.BatchId);
        Assert.Equal(batch.BatchId, found!.BatchId);
    }

    private const string ToolSource = """
        org UnlockedDelivery version "1.0"
          msg Increment(id: Id)
          msg Callback(id: Id)
          irreversible tool CallbackApi {
            run(id: Id) -> Str
          }
          actor Counter[id: Id] {
            state { count: Int = 0 }
            on m: Increment from Caller {
              count = count + 1
              call CallbackApi.run(m.id)
            }
            on m: Callback from CallbackService { count = count + 1 }
          }
        """;
    private static OrgBundle ToolBundle()
        => OrgBundle.Build(AorgParser.Parse(ToolSource), ToolSource, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));

    [Fact]
    public async Task LocalToolCallbackCanReenterSameActorAndCorrelation()
    {
        OrgFabricEngine? engine = null;
        var tool = new CallbackTool(async (context, args, ct) =>
        {
            await engine!.SubmitExternalAsync(context.CorrelationId, "CallbackService", "Counter", "Callback",
                new() { ["id"] = args["id"] }, "callback", ct);
        });
        await using var runtime = new OrgFabricEngine(ToolBundle(), ProofPolicy.DevBfs, Config, [tool], new AutoRespondRoleTaskHandler());
        engine = runtime;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await runtime.SubmitExternalAsync("same-correlation", "Caller", "Counter", "Increment", new() { ["id"] = "k" }, "start", timeout.Token);
        Assert.Equal(2, runtime.GetActorState("Counter", "k")!["count"]);
        Assert.Empty((await runtime.ActorStore.LoadOneAsync("Counter", "k", PersistenceContractTests.Actor))!.PendingBatches);
    }

    [Fact]
    public async Task OlderDeliveryAckCannotEraseOverlappingFailedTurn()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var tool = new CallbackTool(async (_, _, ct) =>
        {
            if (Interlocked.Increment(ref calls) != 1) throw new IOException("second delivery failed");
            entered.SetResult();
            await release.Task.WaitAsync(ct);
        });
        var bundle = ToolBundle();
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, Config, [tool], new AutoRespondRoleTaskHandler());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = engine.SubmitExternalAsync("same-correlation", "Caller", "Counter", "Increment", new() { ["id"] = "k" }, "first", timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        // Turn 2 can commit while turn 1's effect is in flight. Its tool must now wait for that effect's ack.
        IngressHandoff second;
        try
        {
            second = await engine.SubmitExternalWithHandoffAsync(new OrgEnvelope("second", "same-correlation",
                "Caller", "Counter", "Increment", new Dictionary<string, object?> { ["id"] = "k" }), timeout.Token);
            Assert.Equal(2, (await engine.ActorStore.LoadOneAsync("Counter", "k", bundle.Spec.Actors[0]))!.PendingBatches.Count);
        }
        finally { release.SetResult(); }
        await first;
        await Assert.ThrowsAsync<IOException>(() => engine.DeliverPendingAsync(second, timeout.Token));
        var current = (await engine.ActorStore.LoadOneAsync("Counter", "k", bundle.Spec.Actors[0]))!;
        Assert.Equal(2, current.State.Fields["count"]);
        Assert.Equal("second", Assert.Single(current.PendingBatches).InputEnvelopeId);
    }

    [Fact]
    public async Task WebhookFailureKeepsSourceBatchAndRetryUsesSameEnvelopeId()
    {
        var reservation = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((System.Net.IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var received = new List<string>();
        var serve = Task.Run(async () =>
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var request = await listener.GetContextAsync().WaitAsync(timeout.Token);
                using var reader = new StreamReader(request.Request.InputStream);
                using var body = System.Text.Json.JsonDocument.Parse(await reader.ReadToEndAsync(timeout.Token));
                received.Add(body.RootElement.GetProperty("envelope_id").GetString()!);
                request.Response.StatusCode = attempt == 0 ? 503 : 200;
                request.Response.Close();
            }
        });
        var store = new InMemoryActorStateStore();
        var batch = PersistenceContractTests.Batch("webhook");
        await store.CommitAsync("Counter", "k", PersistenceContractTests.State(1), batch);
        await using var engine = new OrgFabricEngine(Bundle(), ProofPolicy.DevBfs, Config, [], new AutoRespondRoleTaskHandler(), actorStateStore: store);
        using var webhook = new WebhookEgressDispatcher(engine, $"http://127.0.0.1:{port}/", maxRetries: 1);
        await Assert.ThrowsAsync<HttpRequestException>(() => engine.RecoverPendingOutboxesAsync(timeout.Token));
        Assert.Single((await store.LoadOneAsync("Counter", "k", PersistenceContractTests.Actor))!.PendingBatches);
        Assert.Empty(engine.GetExternalOutputs(batch.CorrelationId));
        Assert.Equal(1, await engine.RecoverPendingOutboxesAsync(timeout.Token));
        await serve.WaitAsync(timeout.Token);
        Assert.Equal([batch.Effects[0].Envelope!.EnvelopeId, batch.Effects[0].Envelope!.EnvelopeId], received);
        Assert.Empty((await store.LoadOneAsync("Counter", "k", PersistenceContractTests.Actor))!.PendingBatches);
    }

    private sealed class CallbackTool(Func<OrgCallContext, IReadOnlyDictionary<string, object?>, CancellationToken, Task> invoke) : IOrgToolAdapter
    {
        public string ToolName => "CallbackApi";
        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            await invoke(ctx, args, ct);
            return "ok";
        }
    }

    private sealed class CapturingApproval : IRoleTaskHandler
    {
        public RoleTaskRequest? Seen { get; private set; }
        public bool Suspend { get; set; }
        public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct = default)
        {
            Seen = request;
            if (Suspend) throw new IOException("role task suspended");
            return Task.FromResult(new RoleTaskResponse(new Dictionary<string, object?> { ["approved"] = false }, "reviewer", Reason: "rejected"));
        }
    }

    private sealed class CrashAfterReplayCommit(IActorStateStore inner) : ForwardingActorStateStore(inner)
    {
        public override async Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
        {
            await base.CommitAsync(actorName, key, state, batch, ct);
            if (batch?.ReplayEnvelopes.Count > 0) throw new IOException("crash after durable unstash commit");
        }
    }
}
