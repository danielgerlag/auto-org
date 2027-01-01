using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public sealed class OutboxLeaseAndApprovalGateTests
{
    private static string ReadSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx")))
            dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir!.FullName, "tests", "fixtures", "ingress", "lease-gate.aorg"));
    }

    private static OrgFabricEngine Engine(IActorStateStore store, IRoleTaskHandler handler)
    {
        var source = ReadSource();
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        return new OrgFabricEngine(bundle, ProofPolicy.DevBfs,
            new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()),
            [], handler, actorStateStore: store);
    }

    private static OrgEnvelope Start(string id = "start")
        => new(id, "corr", "Caller", "Gate", "Start", new Dictionary<string, object?> { ["id"] = "A" });

    private sealed class PendingDecision : IRoleTaskHandler
    {
        public TaskCompletionSource<RoleTaskRequest> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<RoleTaskResponse> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public async Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            Entered.TrySetResult(request);
            return await Decision.Task.WaitAsync(ct);
        }
    }

    [Fact]
    public async Task RecoveredGateRestoresDeclaredContextTypes()
    {
        var path = Path.GetFullPath($"gate-{Guid.NewGuid():N}");
        var handler = new PendingDecision();
        handler.Decision.SetResult(new RoleTaskResponse(new Dictionary<string, object?> { ["approved"] = true }, "lead"));
        try
        {
            await using (var owner = Engine(new JsonDirActorStateStore(path), handler))
                await owner.SubmitExternalWithHandoffAsync(Start());

            await using var replica = Engine(new JsonDirActorStateStore(path), handler);
            Assert.Equal(1, await replica.RecoverPendingOutboxesAsync());
            var request = await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Lead", Assert.Single(Assert.IsType<HashSet<string>>(request.ContextArgs["reviewers"])));
            Assert.Equal(2.0, Assert.IsType<double>(request.ContextArgs["weight"]));
        }
        finally
        {
            Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentReapersAndStaleSnapshotDoNotDuplicateAParkedGate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var store = new InMemoryActorStateStore();
        var handler = new PendingDecision();
        await using var owner = Engine(store, handler);
        await using var replica = Engine(store, handler);
        var snapshot = await owner.SubmitExternalWithHandoffAsync(Start(), timeout.Token);
        var delivery = owner.DeliverPendingAsync(snapshot, timeout.Token);
        var request = await handler.Entered.Task.WaitAsync(timeout.Token);
        try
        {
            Assert.Equal("start", request.RootEnvelopeId);
            Assert.Equal("corr", request.CorrelationId);
            Assert.Equal(2.0, Assert.IsType<double>(request.ContextArgs["weight"]));
            Assert.Equal(Assert.Single(Assert.Single(snapshot.Pending).Batch.Effects).EffectId, request.GateId);
            Assert.Equal(0, await owner.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero, timeout.Token));
            Assert.Equal(0, await replica.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero, timeout.Token));
        }
        finally
        {
            handler.Decision.TrySetResult(new RoleTaskResponse(new Dictionary<string, object?>(), "deferred") { Parked = true });
        }
        Assert.True(await delivery);
        Assert.False(await replica.DeliverPendingAsync(snapshot, timeout.Token));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(false, owner.GetActorState("Gate", "A")!["granted"]);
        Assert.Equal(InboxOutcome.DuplicateIgnored, (await owner.SubmitExternalWithHandoffAsync(Start())).Outcome);
        Assert.Equal(InboxOutcome.GuardBlocked, (await owner.SubmitExternalWithHandoffAsync(Start("next"))).Outcome);
    }

    [Fact]
    public async Task LeaseTakeoverCancelsPendingHandlerAndRecoveryKeepsTheGateIdentity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var store = new InMemoryActorStateStore();
        var first = new PendingDecision();
        await using var owner = Engine(store, first);
        owner.OutboxLeaseDuration = TimeSpan.FromSeconds(1);
        var handoff = await owner.SubmitExternalWithHandoffAsync(Start(), timeout.Token);
        var batchId = Assert.Single(handoff.Pending).Batch.BatchId;
        var delivery = owner.DeliverPendingAsync(handoff, timeout.Token);
        var original = await first.Entered.Task.WaitAsync(timeout.Token);

        var next = new PendingDecision();
        await using var replica = Engine(store, next);
        Assert.True(await store.TryClaimBatchAsync("Gate", "A", batchId, owner.OutboxLeaseOwner, TimeSpan.Zero));
        Assert.True(await store.TryClaimBatchAsync("Gate", "A", batchId, replica.OutboxLeaseOwner, TimeSpan.FromMinutes(1)));
        Assert.False(await delivery);
        Assert.Equal(0, await owner.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero, timeout.Token));
        next.Decision.SetResult(new RoleTaskResponse(new Dictionary<string, object?> { ["approved"] = true }, "lead"));
        Assert.Equal(1, await replica.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero, timeout.Token));
        var recovered = await next.Entered.Task.WaitAsync(timeout.Token);
        Assert.Equal((original.GateId, original.RootEnvelopeId), (recovered.GateId, recovered.RootEnvelopeId));
        Assert.Equal(true, replica.GetActorState("Gate", "A")!["granted"]);
        Assert.Empty((await store.LoadOneAsync("Gate", "A", replica.ActiveBundle.Spec.Actors[0]))!.PendingBatches);
    }
}
