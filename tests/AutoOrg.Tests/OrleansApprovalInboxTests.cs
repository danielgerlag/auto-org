using System.Collections.Concurrent;
using System.Net;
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
    private static readonly OrgSpec MinimalSpec = AorgParser.Parse("""
        org LoadTestOrg version "1.0.0"
          role SecurityLead sla 1h timeout expire
          task Approve() { prompt "Approve?" response { approved: Bool } authorizes when approved }
          actor ReleaseGate[task_id: Id] {
            state { done: Bool = false }
            on r: Approve from SecurityLead { done = r.approved }
          }
        """);

    private static readonly Dictionary<string, object?> ApprovedBody = new() { ["approved"] = true };
    private static readonly string ApprovedJson = JsonSerializer.Serialize(ApprovedBody);
    private static readonly string ApprovedSha = RoleTaskCodec.ComputeResponseSha256(MinimalSpec.RoleTaskDecls[0], ApprovedBody);

    private sealed class CapturingRoleTaskDeliverer : IOrleansRoleTaskDeliverer
    {
        public ConcurrentQueue<PendingRoleTaskDto> Delivered { get; } = new();
        public Func<PendingRoleTaskDto, Task>? Handler { get; set; }

        public async Task DeliverResponseAsync(PendingRoleTaskDto task, CancellationToken ct)
        {
            if (Handler is not null)
                await Handler(task);
            Delivered.Enqueue(task);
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
        public required CapturingRoleTaskDeliverer Deliverer { get; init; }
        public IGrainFactory Grains => Host.Services.GetRequiredService<IGrainFactory>();
        public IReminderTable Reminders => Host.Services.GetRequiredService<IReminderTable>();

        public async ValueTask DisposeAsync()
        {
            try { await Host.StopAsync(); } catch { }
            Host.Dispose();
        }
    }

    private static async Task<TestSilo> StartSiloAsync()
    {
        var deliverer = new CapturingRoleTaskDeliverer();
        var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo => silo
                .UseLocalhostClustering(siloPort: GetFreePort(), gatewayPort: GetFreePort())
                .AddMemoryGrainStorage("AutoOrgStoreInner")
                .UseInMemoryReminderService())
            .ConfigureServices(services =>
            {
                services.AddOrgActorGrains(OrleansTestSettings.NoActors);
                services.AddSingleton<IOrleansRoleTaskDeliverer>(deliverer);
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

    private static DeferredRoleTaskRecord Gate(string scope, string taskId, DateTimeOffset? requestedAt = null) => new(
        taskId,
        scope,
        $"corr-{taskId}",
        "ReleaseGate",
        $"key-{taskId}",
        "task_id",
        "SecurityLead",
        "Approve",
        $"hash-{taskId}",
        new Dictionary<string, object?>(StringComparer.Ordinal),
        RoleTaskCodec.BuildSchema(MinimalSpec, MinimalSpec.RoleTaskDecls[0]),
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
    public void PendingGateRoundTripRestoresDeclaredContext()
    {
        var spec = AorgParser.Parse("""
            org LoadTestOrg
              task Approve(tags: Set<Str>, weight: Float) { prompt "Approve?" response { approved: Bool } }
            """);
        var gate = Gate("LoadTestOrg", "gate") with
        {
            ContextArgs = new Dictionary<string, object?> { ["tags"] = new HashSet<string> { "release" }, ["weight"] = 2.0 }
        };
        var dto = OrleansDeferredRoleTaskStore.ToDto(gate);
        var context = OrleansDeferredRoleTaskStore.FromDto(gate.Scope, dto, spec).ContextArgs;
        Assert.Equal("release", Assert.Single(Assert.IsType<HashSet<string>>(context["tags"])));
        Assert.Equal(2.0, Assert.IsType<double>(context["weight"]));
    }

    [Fact]
    public async Task PartitionedApprovalInbox_StoresIndividualGateRecords_DistributesAcrossShards_AndListsInOrder()
    {
        await using var silo = await StartSiloAsync();
        var store = new OrleansDeferredRoleTaskStore(silo.Grains, MinimalSpec);
        var baseTime = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

        var ids = Enumerable.Range(0, 32).Select(i => $"rt_{i:D32}").ToList();
        for (var i = 0; i < ids.Count; i++)
            await store.UpsertAsync(Gate("LoadTestOrg", ids[i], baseTime.AddMilliseconds(i)), CancellationToken.None);

        // Each task is stored as its own individual roleTask grain record, and index entries span multiple shards.
        Assert.Equal(32, silo.Storage.WrittenGrainIds["roleTask"].Count);
        Assert.True(silo.Storage.WrittenGrainIds["roleTaskShard"].Count > 1,
            $"Expected tasks to span multiple shards, got {silo.Storage.WrittenGrainIds["roleTaskShard"].Count}.");

        var pending = await store.ListAsync("LoadTestOrg", CancellationToken.None);
        Assert.Equal(ids, pending.Select(p => p.TaskId));

        // Responding to one task touches only that task's grain + its single shard, leaving the other 31 untouched.
        var targetId = ids[10];
        var otherKey = silo.Grains.GetGrain<IOrgRoleTaskGrain>(OrgRoleTaskShards.TaskKey("LoadTestOrg", ids[0])).GetGrainId().ToString();
        var otherWritesBefore = silo.Storage.WrittenGrainIds["roleTask"][otherKey];

        var claimed = await store.TryClaimAsync("LoadTestOrg", targetId, ApprovedJson, ApprovedSha, CancellationToken.None);
        Assert.NotNull(claimed);
        await store.TryRemoveAsync("LoadTestOrg", targetId, CancellationToken.None);

        Assert.Equal(otherWritesBefore, silo.Storage.WrittenGrainIds["roleTask"][otherKey]);
        Assert.Null(await store.FindAsync("LoadTestOrg", targetId, CancellationToken.None));
        var remaining = await store.ListAsync("LoadTestOrg", CancellationToken.None);
        Assert.Equal(31, remaining.Count);
        Assert.DoesNotContain(remaining, g => g.TaskId == targetId);
    }

    [Fact]
    public async Task ApprovalDecide_TransientInconsistentStateException_RetriesInternally_AndLeavesNoGhostGate()
    {
        await using var silo = await StartSiloAsync();
        var store = new OrleansDeferredRoleTaskStore(silo.Grains, MinimalSpec);
        var inbox = new DeferredRoleTaskInbox(store, "LoadTestOrg");
        var gate = Gate("LoadTestOrg", "rt_conflict_retry_1");
        await store.UpsertAsync(gate, CancellationToken.None);

        var remainingClaimFaults = 1;
        var remainingRemoveFaults = 1;
        silo.Storage.FaultOnWrite = (stateName, _, state) =>
        {
            if (stateName != "roleTask" || state is not RoleTaskGateState s) return null;
            if (s.DeliveryPending && Interlocked.Decrement(ref remainingClaimFaults) >= 0)
                return new InconsistentStateException("Version conflict (WriteState) during claim");
            if (s.Decided && !s.DeliveryPending && Interlocked.Decrement(ref remainingRemoveFaults) >= 0)
                return new InconsistentStateException("Version conflict (WriteState) during remove");
            return null;
        };

        var deliveredCount = 0;
        var (security, ctx) = AdminContext();
        var res = await inbox.RespondAsync(
            MinimalSpec,
            (_, _, _, _) => { Interlocked.Increment(ref deliveredCount); return Task.CompletedTask; },
            gate.TaskId, ApprovedBody, "ops@local", "ship", "", 0, null, security, ctx, "pod-1", CancellationToken.None);

        var (status, _, body) = await ExecuteResultAsync(res, ctx);
        Assert.Equal(200, status);
        Assert.True(body.GetProperty("resolved").GetBoolean());
        Assert.Equal(1, deliveredCount);
        Assert.Equal(2, silo.Storage.WriteFaults);

        Assert.Empty(await store.ListAsync("LoadTestOrg", CancellationToken.None));
        Assert.Null(await store.FindAsync("LoadTestOrg", gate.TaskId, CancellationToken.None));

        await store.UpsertAsync(gate, CancellationToken.None);
        Assert.Empty(await store.ListAsync("LoadTestOrg", CancellationToken.None));
    }

    [Fact]
    public async Task ApprovalDecide_FailoverDuringDelivery_NeverLeavesGhostGate_AndReminderCompletesDelivery()
    {
        await using var silo = await StartSiloAsync();
        var store = new OrleansDeferredRoleTaskStore(silo.Grains, MinimalSpec);
        var inbox = new DeferredRoleTaskInbox(store, "LoadTestOrg");
        var gate = Gate("LoadTestOrg", "rt_failover_outbox_1");
        await store.UpsertAsync(gate, CancellationToken.None);

        silo.Storage.FaultOnWrite = (stateName, _, _) =>
            stateName == "roleTaskShard" ? new InconsistentStateException("shard failover conflict") : null;

        var (security, ctx) = AdminContext();
        var result = await inbox.RespondAsync(
            MinimalSpec,
            (_, _, _, _) => throw new TimeoutException("silo stopped mid-delivery"),
            gate.TaskId, ApprovedBody, "ops@local", "ship", "", 0, null, security, ctx, "pod-1", CancellationToken.None);
        var (status, retryAfter, _) = await ExecuteResultAsync(result, ctx);
        Assert.Equal(503, status);
        Assert.NotNull(retryAfter);

        silo.Storage.FaultOnWrite = null;
        Assert.Empty(await store.ListAsync("LoadTestOrg", CancellationToken.None));

        var taskGrain = silo.Grains.GetGrain<IOrgRoleTaskGrain>(OrgRoleTaskShards.TaskKey("LoadTestOrg", gate.TaskId));
        Assert.NotNull(await silo.Reminders.ReadRow(taskGrain.GetGrainId(), OrgRoleTaskGrain.DeliverReminder));

        var tick = new TickStatus(DateTime.UtcNow, TimeSpan.FromMinutes(1), DateTime.UtcNow);
        await taskGrain.AsReference<IRemindable>().ReceiveReminder(OrgRoleTaskGrain.DeliverReminder, tick);

        Assert.Single(silo.Deliverer.Delivered, d => d.TaskId == gate.TaskId);
        Assert.Null(await silo.Reminders.ReadRow(taskGrain.GetGrainId(), OrgRoleTaskGrain.DeliverReminder));
        Assert.Null(await store.FindAsync("LoadTestOrg", gate.TaskId, CancellationToken.None));
        Assert.Empty(await store.ListAsync("LoadTestOrg", CancellationToken.None));
    }

    [Fact]
    public async Task ApprovalDecide_PersistentStorageConflict_ReturnsStructured503WithRetryAfter_AndNeverApplies()
    {
        await using var silo = await StartSiloAsync();
        var store = new OrleansDeferredRoleTaskStore(silo.Grains, MinimalSpec);
        var inbox = new DeferredRoleTaskInbox(store, "LoadTestOrg");
        var gate = Gate("LoadTestOrg", "rt_persistent_conflict_1");
        await store.UpsertAsync(gate, CancellationToken.None);

        silo.Storage.FaultOnWrite = (stateName, _, _) =>
            stateName == "roleTask" ? new InconsistentStateException("persistent ETag conflict") : null;

        var delivered = 0;
        var (security, ctx) = AdminContext();
        IResult result;
        try
        {
            result = await inbox.RespondAsync(
                MinimalSpec,
                (_, _, _, _) => { Interlocked.Increment(ref delivered); return Task.CompletedTask; },
                gate.TaskId, ApprovedBody, "ops@local", "ship", "", 0, null, security, ctx, "pod-1", CancellationToken.None);
        }
        catch (Exception ex) when (OrleansRoleTaskHttpErrors.IsTransientOrleansFailure(ex))
        {
            result = OrleansRoleTaskHttpErrors.ServiceUnavailable(ctx, forRespond: true, ex);
        }

        var (status, retryAfter, body) = await ExecuteResultAsync(result, ctx);
        Assert.Equal(503, status);
        Assert.Equal("1", retryAfter);
        Assert.False(body.GetProperty("resolved").GetBoolean());
        Assert.True(body.GetProperty("retryable").GetBoolean());
        Assert.Contains("conflict", body.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, delivered);
        silo.Storage.FaultOnWrite = null;
        Assert.Single(await store.ListAsync("LoadTestOrg", CancellationToken.None), g => g.TaskId == gate.TaskId);

        var (_, retryCtx) = AdminContext();
        var retryResult = await inbox.RespondAsync(
            MinimalSpec,
            (_, _, _, _) => { Interlocked.Increment(ref delivered); return Task.CompletedTask; },
            gate.TaskId, ApprovedBody, "ops@local", "ship", "", 0, null, security, retryCtx, "pod-1", CancellationToken.None);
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
        Assert.True(OrleansRoleTaskHttpErrors.IsTransientOrleansFailure(ex));

        var result = OrleansRoleTaskHttpErrors.ServiceUnavailable(ctx, forRespond: false, ex);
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
        var store = new OrleansDeferredRoleTaskStore(silo.Grains, MinimalSpec);
        var gate = Gate("LoadTestOrg", "rt_failed_claim_reminder_1");
        await store.UpsertAsync(gate, CancellationToken.None);

        silo.Storage.FaultOnWrite = (stateName, _, _) =>
            stateName == "roleTask" ? new InconsistentStateException("claim write failed") : null;
        await Assert.ThrowsAsync<InconsistentStateException>(() => store.TryClaimAsync("LoadTestOrg", gate.TaskId, ApprovedJson, ApprovedSha, CancellationToken.None));
        silo.Storage.FaultOnWrite = null;

        var taskGrain = silo.Grains.GetGrain<IOrgRoleTaskGrain>(OrgRoleTaskShards.TaskKey("LoadTestOrg", gate.TaskId));
        Assert.NotNull(await silo.Reminders.ReadRow(taskGrain.GetGrainId(), OrgRoleTaskGrain.DeliverReminder));

        var tick = new TickStatus(DateTime.UtcNow, TimeSpan.FromMinutes(1), DateTime.UtcNow);
        await taskGrain.AsReference<IRemindable>().ReceiveReminder(OrgRoleTaskGrain.DeliverReminder, tick);

        Assert.Null(await silo.Reminders.ReadRow(taskGrain.GetGrainId(), OrgRoleTaskGrain.DeliverReminder));
        Assert.Single(await store.ListAsync("LoadTestOrg", CancellationToken.None), g => g.TaskId == gate.TaskId);
    }

    [Fact]
    public async Task ReleaseClaim_WhenReindexFails_RetriesViaReminderUntilGateIsDiscoverableAgain()
    {
        await using var silo = await StartSiloAsync();
        var store = new OrleansDeferredRoleTaskStore(silo.Grains, MinimalSpec);
        var gate = Gate("LoadTestOrg", "rt_reindex_retry_1");
        await store.UpsertAsync(gate, CancellationToken.None);

        Assert.NotNull(await store.TryClaimAsync("LoadTestOrg", gate.TaskId, ApprovedJson, ApprovedSha, CancellationToken.None));
        Assert.Empty(await store.ListAsync("LoadTestOrg", CancellationToken.None));

        silo.Storage.FaultOnWrite = (stateName, _, _) =>
            stateName == "roleTaskShard" ? new InconsistentStateException("shard write failed") : null;
        await store.ReleaseClaimAsync("LoadTestOrg", gate.TaskId, CancellationToken.None);
        silo.Storage.FaultOnWrite = null;

        var taskGrain = silo.Grains.GetGrain<IOrgRoleTaskGrain>(OrgRoleTaskShards.TaskKey("LoadTestOrg", gate.TaskId));
        Assert.NotNull(await silo.Reminders.ReadRow(taskGrain.GetGrainId(), OrgRoleTaskGrain.DeliverReminder));

        var tick = new TickStatus(DateTime.UtcNow, TimeSpan.FromMinutes(1), DateTime.UtcNow);
        await taskGrain.AsReference<IRemindable>().ReceiveReminder(OrgRoleTaskGrain.DeliverReminder, tick);

        Assert.Null(await silo.Reminders.ReadRow(taskGrain.GetGrainId(), OrgRoleTaskGrain.DeliverReminder));
        Assert.Single(await store.ListAsync("LoadTestOrg", CancellationToken.None), g => g.TaskId == gate.TaskId);
    }
}
