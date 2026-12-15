using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Storage;
using Orleans.Timers;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>
/// Tests for partitioned Orleans approval inbox (#101) and failover conflict recovery / ghost-gate prevention (#102).
/// </summary>
public sealed class OrleansApprovalInboxTests
{
    private sealed class CapturingApprovalDeliverer : IOrleansApprovalDeliverer
    {
        public ConcurrentQueue<PendingApprovalGateDto> Delivered { get; } = new();
        public Func<PendingApprovalGateDto, Task>? Handler { get; set; }

        public async Task DeliverGrantedAsync(PendingApprovalGateDto gate, CancellationToken ct)
        {
            if (Handler is not null)
                await Handler(gate);
            Delivered.Enqueue(gate);
        }
    }

    private sealed class FaultyApprovalStorage(IGrainStorage inner) : IGrainStorage
    {
        public Func<string, GrainId, object?, Exception?>? FaultOnWrite { get; set; }
        public ConcurrentDictionary<string, ConcurrentDictionary<string, int>> WrittenGrainIds { get; } = new(StringComparer.Ordinal);
        public int WriteFaults;

        public Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
            => inner.ReadStateAsync(stateName, grainId, grainState);

        public Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
        {
            if (FaultOnWrite is { } fault && fault(stateName, grainId, grainState.State) is { } ex)
            {
                Interlocked.Increment(ref WriteFaults);
                throw ex;
            }
            var bucket = WrittenGrainIds.GetOrAdd(stateName, _ => new ConcurrentDictionary<string, int>(StringComparer.Ordinal));
            bucket.AddOrUpdate(grainId.ToString(), 1, (_, n) => n + 1);
            return inner.WriteStateAsync(stateName, grainId, grainState);
        }

        public Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
            => inner.ClearStateAsync(stateName, grainId, grainState);
    }

    private sealed class TestSilo : IAsyncDisposable
    {
        public required IHost Host { get; init; }
        public required FaultyApprovalStorage Storage { get; init; }
        public required CapturingApprovalDeliverer Deliverer { get; init; }
        public IGrainFactory Grains => Host.Services.GetRequiredService<IGrainFactory>();
        public IReminderTable Reminders => Host.Services.GetRequiredService<IReminderTable>();

        public async ValueTask DisposeAsync()
        {
            try { await Host.StopAsync(); } catch { }
            Host.Dispose();
        }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<TestSilo> StartSiloAsync()
    {
        var deliverer = new CapturingApprovalDeliverer();
        var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo => silo
                .UseLocalhostClustering(siloPort: GetFreePort(), gatewayPort: GetFreePort())
                .AddMemoryGrainStorage("AutoOrgStoreInner")
                .UseInMemoryReminderService())
            .ConfigureServices(services =>
            {
                services.AddSingleton<IOrleansApprovalDeliverer>(deliverer);
                services.AddKeyedSingleton<IGrainStorage>("AutoOrgStore",
                    (sp, _) => new FaultyApprovalStorage(sp.GetRequiredKeyedService<IGrainStorage>("AutoOrgStoreInner")));
            })
            .Build();
        await host.StartAsync();
        return new TestSilo
        {
            Host = host,
            Storage = (FaultyApprovalStorage)host.Services.GetRequiredKeyedService<IGrainStorage>("AutoOrgStore"),
            Deliverer = deliverer
        };
    }

    private static DeferredApprovalRecord Gate(string scope, string requestId, DateTimeOffset? requestedAt = null) => new(
        requestId,
        scope,
        $"corr-{requestId}",
        "ReleaseGate",
        $"key-{requestId}",
        "task_id",
        "SecurityLead",
        $"hash-{requestId}",
        new Dictionary<string, object?>(StringComparer.Ordinal) { ["amount"] = 1000 },
        requestedAt ?? DateTimeOffset.UtcNow);

    private static (ServerSecurityPolicy Security, DefaultHttpContext Context) AdminContext()
    {
        var security = new ServerSecurityPolicy(new ServerBindingEntry(AdminApiKey: "test-admin"));
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers["X-AutoOrg-Api-Key"] = "test-admin";
        return (security, ctx);
    }

    private static async Task<(int StatusCode, string? RetryAfter, JsonElement Body)> ExecuteResultAsync(IResult result, DefaultHttpContext ctx)
    {
        ctx.Response.Body = new MemoryStream();
        ctx.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        var retryAfter = ctx.Response.Headers.TryGetValue("Retry-After", out var v) ? v.ToString() : null;
        return (ctx.Response.StatusCode, retryAfter, doc.RootElement.Clone());
    }

    [Fact]
    public async Task PartitionedApprovalInbox_StoresIndividualGateRecords_DistributesAcrossShards_AndListsInOrder()
    {
        await using var silo = await StartSiloAsync();
        var store = new OrleansDeferredApprovalStore(silo.Grains);
        var baseTime = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

        var ids = Enumerable.Range(0, 32).Select(i => $"apr_{i:D32}").ToList();
        for (var i = 0; i < ids.Count; i++)
            await store.UpsertAsync(Gate("LoadTestOrg", ids[i], baseTime.AddMilliseconds(i)), CancellationToken.None);

        // Each gate is stored as its own individual approvalGate grain record, and index entries span multiple shards.
        Assert.Equal(32, silo.Storage.WrittenGrainIds["approvalGate"].Count);
        Assert.True(silo.Storage.WrittenGrainIds["approvalShard"].Count > 1,
            $"Expected gates to span multiple shards, got {silo.Storage.WrittenGrainIds["approvalShard"].Count}.");

        var pending = await store.ListAsync("LoadTestOrg", CancellationToken.None);
        Assert.Equal(ids, pending.Select(p => p.RequestId));

        // Deciding one gate touches only that gate's grain + its single shard, leaving the other 31 untouched.
        var targetId = ids[10];
        var otherKey = silo.Grains.GetGrain<IOrgApprovalGateGrain>(OrgApprovalShards.GateKey("LoadTestOrg", ids[0])).GetGrainId().ToString();
        var otherWritesBefore = silo.Storage.WrittenGrainIds["approvalGate"][otherKey];

        var claimed = await store.TryClaimAsync("LoadTestOrg", targetId, approved: true, CancellationToken.None);
        Assert.NotNull(claimed);
        await store.TryRemoveAsync("LoadTestOrg", targetId, CancellationToken.None);

        Assert.Equal(otherWritesBefore, silo.Storage.WrittenGrainIds["approvalGate"][otherKey]);
        Assert.Null(await store.FindAsync("LoadTestOrg", targetId, CancellationToken.None));
        var remaining = await store.ListAsync("LoadTestOrg", CancellationToken.None);
        Assert.Equal(31, remaining.Count);
        Assert.DoesNotContain(remaining, g => g.RequestId == targetId);
    }

    [Fact]
    public async Task ApprovalDecide_TransientInconsistentStateException_RetriesInternally_AndLeavesNoGhostGate()
    {
        await using var silo = await StartSiloAsync();
        var store = new OrleansDeferredApprovalStore(silo.Grains);
        var inbox = new DeferredApprovalInbox(store, "LoadTestOrg");
        var gate = Gate("LoadTestOrg", "apr_conflict_retry_1");
        await store.UpsertAsync(gate, CancellationToken.None);

        // Inject InconsistentStateException once on TryClaimAsync and once on TryRemoveAsync.
        var remainingClaimFaults = 1;
        var remainingRemoveFaults = 1;
        silo.Storage.FaultOnWrite = (stateName, _, state) =>
        {
            if (stateName != "approvalGate" || state is not ApprovalGateState s) return null;
            if (s.DeliveryPending && Interlocked.Decrement(ref remainingClaimFaults) >= 0)
                return new InconsistentStateException("Version conflict (WriteState) during claim");
            if (s.Decided && !s.DeliveryPending && Interlocked.Decrement(ref remainingRemoveFaults) >= 0)
                return new InconsistentStateException("Version conflict (WriteState) during remove");
            return null;
        };

        var deliveredCount = 0;
        var (security, ctx) = AdminContext();
        var res = await inbox.DecideAsync(
            (_, _, _, _) => { Interlocked.Increment(ref deliveredCount); return Task.CompletedTask; },
            gate.RequestId, approved: true, "ops@local", "ship", "", verifier: null, security, ctx, "pod-1", CancellationToken.None);

        var (status, _, body) = await ExecuteResultAsync(res, ctx);
        Assert.Equal(200, status);
        Assert.True(body.GetProperty("resolved").GetBoolean());
        Assert.True(body.GetProperty("approved").GetBoolean());
        Assert.Equal(1, deliveredCount);
        Assert.Equal(2, silo.Storage.WriteFaults);

        // No ghost pending gate in ListAsync or FindAsync.
        Assert.Empty(await store.ListAsync("LoadTestOrg", CancellationToken.None));
        Assert.Null(await store.FindAsync("LoadTestOrg", gate.RequestId, CancellationToken.None));

        // Even a late outbox retry calling UpsertAsync cannot resurrect the decided gate.
        await store.UpsertAsync(gate, CancellationToken.None);
        Assert.Empty(await store.ListAsync("LoadTestOrg", CancellationToken.None));
    }

    [Fact]
    public async Task ApprovalDecide_FailoverDuringDelivery_NeverLeavesGhostGate_AndReminderCompletesDelivery()
    {
        await using var silo = await StartSiloAsync();
        var store = new OrleansDeferredApprovalStore(silo.Grains);
        var inbox = new DeferredApprovalInbox(store, "LoadTestOrg");
        var gate = Gate("LoadTestOrg", "apr_failover_outbox_1");
        await store.UpsertAsync(gate, CancellationToken.None);

        // Even if removing the ID from the shard index fails during failover, the gate must not show up as pending.
        silo.Storage.FaultOnWrite = (stateName, _, _) =>
            stateName == "approvalShard" ? new InconsistentStateException("shard failover conflict") : null;

        var (security, ctx) = AdminContext();
        var result = await inbox.DecideAsync(
            (_, _, _, _) => throw new TimeoutException("silo stopped mid-delivery"),
            gate.RequestId, approved: true, "ops@local", "ship", "", verifier: null, security, ctx, "pod-1", CancellationToken.None);
        var (status, retryAfter, _) = await ExecuteResultAsync(result, ctx);
        Assert.Equal(503, status);
        Assert.NotNull(retryAfter);

        // Clear shard fault; ListAsync must NEVER return a ghost pending gate and lazily prunes the stale shard entry.
        silo.Storage.FaultOnWrite = null;
        Assert.Empty(await store.ListAsync("LoadTestOrg", CancellationToken.None));

        // The durable delivery reminder is registered and completes delivery on its tick.
        var gateGrain = silo.Grains.GetGrain<IOrgApprovalGateGrain>(OrgApprovalShards.GateKey("LoadTestOrg", gate.RequestId));
        Assert.NotNull(await silo.Reminders.ReadRow(gateGrain.GetGrainId(), OrgApprovalGateGrain.DeliverReminder));

        var tick = new TickStatus(DateTime.UtcNow, TimeSpan.FromMinutes(1), DateTime.UtcNow);
        await gateGrain.AsReference<IRemindable>().ReceiveReminder(OrgApprovalGateGrain.DeliverReminder, tick);

        Assert.Single(silo.Deliverer.Delivered, d => d.RequestId == gate.RequestId);
        Assert.Null(await silo.Reminders.ReadRow(gateGrain.GetGrainId(), OrgApprovalGateGrain.DeliverReminder));
        Assert.Null(await store.FindAsync("LoadTestOrg", gate.RequestId, CancellationToken.None));
        Assert.Empty(await store.ListAsync("LoadTestOrg", CancellationToken.None));
    }

    [Fact]
    public async Task ApprovalDecide_PersistentStorageConflict_ReturnsStructured503WithRetryAfter_AndNeverApplies()
    {
        await using var silo = await StartSiloAsync();
        var store = new OrleansDeferredApprovalStore(silo.Grains);
        var inbox = new DeferredApprovalInbox(store, "LoadTestOrg");
        var gate = Gate("LoadTestOrg", "apr_persistent_conflict_1");
        await store.UpsertAsync(gate, CancellationToken.None);

        // Persistent InconsistentStateException exceeding internal retries during TryClaimAsync.
        silo.Storage.FaultOnWrite = (stateName, _, _) =>
            stateName == "approvalGate" ? new InconsistentStateException("persistent ETag conflict") : null;

        var delivered = 0;
        var (security, ctx) = AdminContext();
        IResult result;
        try
        {
            result = await inbox.DecideAsync(
                (_, _, _, _) => { Interlocked.Increment(ref delivered); return Task.CompletedTask; },
                gate.RequestId, approved: true, "ops@local", "ship", "", verifier: null, security, ctx, "pod-1", CancellationToken.None);
        }
        catch (Exception ex) when (OrleansApprovalHttpErrors.IsTransientOrleansFailure(ex))
        {
            result = OrleansApprovalHttpErrors.ServiceUnavailable(ctx, forDecide: true, ex);
        }

        var (status, retryAfter, body) = await ExecuteResultAsync(result, ctx);
        Assert.Equal(503, status);
        Assert.Equal("1", retryAfter);
        Assert.False(body.GetProperty("resolved").GetBoolean());
        Assert.True(body.GetProperty("retryable").GetBoolean());
        Assert.Contains("conflict", body.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);

        // Failed decide must NEVER have delivered ApprovalGranted, and the gate stays pending for a client retry.
        Assert.Equal(0, delivered);
        silo.Storage.FaultOnWrite = null;
        Assert.Single(await store.ListAsync("LoadTestOrg", CancellationToken.None), g => g.RequestId == gate.RequestId);

        // Once storage recovers, retrying decide succeeds cleanly.
        var (_, retryCtx) = AdminContext();
        var retryResult = await inbox.DecideAsync(
            (_, _, _, _) => { Interlocked.Increment(ref delivered); return Task.CompletedTask; },
            gate.RequestId, approved: true, "ops@local", "ship", "", verifier: null, security, retryCtx, "pod-1", CancellationToken.None);
        var (retryStatus, _, _) = await ExecuteResultAsync(retryResult, retryCtx);
        Assert.Equal(200, retryStatus);
        Assert.Equal(1, delivered);
        Assert.Empty(await store.ListAsync("LoadTestOrg", CancellationToken.None));
    }

    [Fact]
    public async Task ApprovalList_TransientOrleansFailure_MapsToStructured503WithRetryAfter()
    {
        var ctx = new DefaultHttpContext();
        var ex = new InconsistentStateException("Version conflict on shard");
        Assert.True(OrleansApprovalHttpErrors.IsTransientOrleansFailure(ex));

        var result = OrleansApprovalHttpErrors.ServiceUnavailable(ctx, forDecide: false, ex);
        var (status, retryAfter, body) = await ExecuteResultAsync(result, ctx);

        Assert.Equal(503, status);
        Assert.Equal("1", retryAfter);
        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.True(body.GetProperty("retryable").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task DeliverReminder_OnUndecidedGateAfterFailedClaim_StopsReminderWithoutPruningShard()
    {
        await using var silo = await StartSiloAsync();
        var store = new OrleansDeferredApprovalStore(silo.Grains);
        var gate = Gate("LoadTestOrg", "apr_failed_claim_reminder_1");
        await store.UpsertAsync(gate, CancellationToken.None);

        // Fail TryClaimAsync's WriteStateAsync after it registers DeliverReminder.
        silo.Storage.FaultOnWrite = (stateName, _, _) =>
            stateName == "approvalGate" ? new InconsistentStateException("claim write failed") : null;
        await Assert.ThrowsAsync<InconsistentStateException>(() => store.TryClaimAsync("LoadTestOrg", gate.RequestId, approved: true, CancellationToken.None));
        silo.Storage.FaultOnWrite = null;

        var gateGrain = silo.Grains.GetGrain<IOrgApprovalGateGrain>(OrgApprovalShards.GateKey("LoadTestOrg", gate.RequestId));
        Assert.NotNull(await silo.Reminders.ReadRow(gateGrain.GetGrainId(), OrgApprovalGateGrain.DeliverReminder));

        // Reminder tick must stop the unused reminder WITHOUT removing the undecided gate from its shard.
        var tick = new TickStatus(DateTime.UtcNow, TimeSpan.FromMinutes(1), DateTime.UtcNow);
        await gateGrain.AsReference<IRemindable>().ReceiveReminder(OrgApprovalGateGrain.DeliverReminder, tick);

        Assert.Null(await silo.Reminders.ReadRow(gateGrain.GetGrainId(), OrgApprovalGateGrain.DeliverReminder));
        Assert.Single(await store.ListAsync("LoadTestOrg", CancellationToken.None), g => g.RequestId == gate.RequestId);
    }

    [Fact]
    public async Task ReleaseClaim_WhenReindexFails_RetriesViaReminderUntilGateIsDiscoverableAgain()
    {
        await using var silo = await StartSiloAsync();
        var store = new OrleansDeferredApprovalStore(silo.Grains);
        var gate = Gate("LoadTestOrg", "apr_reindex_retry_1");
        await store.UpsertAsync(gate, CancellationToken.None);

        // Claim removes the gate from the shard.
        Assert.NotNull(await store.TryClaimAsync("LoadTestOrg", gate.RequestId, approved: true, CancellationToken.None));
        Assert.Empty(await store.ListAsync("LoadTestOrg", CancellationToken.None));

        // Fail Shard.AddAsync during ReleaseClaimAsync.
        silo.Storage.FaultOnWrite = (stateName, _, _) =>
            stateName == "approvalShard" ? new InconsistentStateException("shard write failed") : null;
        await store.ReleaseClaimAsync("LoadTestOrg", gate.RequestId, CancellationToken.None);
        silo.Storage.FaultOnWrite = null;

        var gateGrain = silo.Grains.GetGrain<IOrgApprovalGateGrain>(OrgApprovalShards.GateKey("LoadTestOrg", gate.RequestId));
        Assert.NotNull(await silo.Reminders.ReadRow(gateGrain.GetGrainId(), OrgApprovalGateGrain.DeliverReminder));

        // Next reminder tick completes reindexing and stops the reminder.
        var tick = new TickStatus(DateTime.UtcNow, TimeSpan.FromMinutes(1), DateTime.UtcNow);
        await gateGrain.AsReference<IRemindable>().ReceiveReminder(OrgApprovalGateGrain.DeliverReminder, tick);

        Assert.Null(await silo.Reminders.ReadRow(gateGrain.GetGrainId(), OrgApprovalGateGrain.DeliverReminder));
        Assert.Single(await store.ListAsync("LoadTestOrg", CancellationToken.None), g => g.RequestId == gate.RequestId);
    }

    [Fact]
    public async Task LegacyApprovalInboxState_IsMigratedToPartitionedGatesOnFirstRead()
    {
        await using var silo = await StartSiloAsync();
        var legacyGate = Gate("LegacyOrg", "apr_legacy_upgrade_1");

        // Seed legacy per-org approvalInbox grain state directly in storage.
        var legacyGrainId = silo.Grains.GetGrain<IOrgApprovalInboxGrain>("LegacyOrg").GetGrainId();
        var legacyState = new GrainState<ApprovalInboxRecord>(new ApprovalInboxRecord
        {
            Gates = new Dictionary<string, PendingApprovalGateDto>(StringComparer.Ordinal)
            {
                [legacyGate.RequestId] = OrleansDeferredApprovalStore.ToDto(legacyGate)
            }
        });
        await silo.Storage.WriteStateAsync("approvalInbox", legacyGrainId, legacyState);

        var store = new OrleansDeferredApprovalStore(silo.Grains);
        var listed = await store.ListAsync("LegacyOrg", CancellationToken.None);
        Assert.Single(listed, g => g.RequestId == legacyGate.RequestId);
        Assert.NotNull(await store.FindAsync("LegacyOrg", legacyGate.RequestId, CancellationToken.None));
    }
}
