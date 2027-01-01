using System.Net;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Orleans;

namespace AutoOrg.Tests;

public sealed class RoleSlaTimeoutTests
{
    private static readonly Dictionary<string, object?> ApprovedBody = new() { ["approved"] = true };
    private static readonly RoleTaskDecl ApproveDecl = new(
        "Approve", [], "Approve?", [new RoleTaskResponseFieldDecl("approved", "Bool", false, null)], new IdentExpr("approved"));
    private static readonly string ApprovedJson = JsonSerializer.Serialize(ApprovedBody);
    private static readonly string ApprovedSha = RoleTaskCodec.ComputeResponseSha256(ApproveDecl, ApprovedBody);
    private static readonly string RejectedJson = JsonSerializer.Serialize(new Dictionary<string, object?> { ["approved"] = false });
    private static readonly string RejectedSha = RoleTaskCodec.ComputeResponseSha256(ApproveDecl, new Dictionary<string, object?> { ["approved"] = false });

    private const string DefaultRejectSpec = """
        org SlaRejectOrg version "1.0.0"
          msg Ping(run_id: Id)
          task Approve() { prompt "Approve?" response { approved: Bool } authorizes when approved }
          role TimeoutDesk sla 2s timeout expire
          actor TimeoutProbe[run_id: Id] {
            state { asked: Bool = false granted: Bool = false approvals: Set<Role> = {} }
            on p: Ping from Client {
              require !asked
              asked = true
              assign Approve() -> {TimeoutDesk} on_hash run_id
            }
            on sig: Approve from TimeoutDesk {
              require sig.approved
              approvals += sig.role
              granted = true
            }
          }
        """;

    // A stalled process can miss the whole 2s in which TimeoutDesk's task is listed, so the listing is checked on PatientDesk's.
    private const string ExpirySpec = """
        org SlaExpiryOrg version "1.0.0"
          msg Ping(run_id: Id)
          task Approve() { prompt "Approve?" response { approved: Bool } authorizes when approved }
          role TimeoutDesk sla 2s timeout expire
          role PatientDesk sla 10m timeout expire
          actor TimeoutProbe[run_id: Id] {
            state { asked: Bool = false granted: Bool = false approvals: Set<Role> = {} }
            on p: Ping from Client {
              require !asked
              asked = true
              assign Approve() -> {TimeoutDesk, PatientDesk} on_hash run_id
            }
            on sig: Approve from TimeoutDesk | PatientDesk {
              require sig.approved
              approvals += sig.role
              granted = true
            }
          }
        """;

    private const string EscalateSpec = """
        org SlaEscalateOrg version "1.0.0"
          msg Claim(claim_id: Id)
          task Approve() { prompt "Approve?" response { approved: Bool } authorizes when approved }
          role PrimaryDesk sla 2s timeout escalate(BackupDesk)
          role BackupDesk sla 30s timeout expire
          actor Gate[claim_id: Id] {
            state {
              asked: Bool = false
              granted: Bool = false
              approvals: Set<Role> = {}
            }
            on c: Claim from Client {
              require !asked
              asked = true
              assign Approve() -> {PrimaryDesk} on_hash claim_id
            }
            on sig: Approve from PrimaryDesk | BackupDesk {
              require sig.approved
              approvals += sig.role
              granted = true
            }
          }
        """;

    [Theory]
    [InlineData("in_memory")]
    [InlineData("json_dir")]
    public async Task DeferredInbox_DefaultReject_ExposesExpiresAt_AndSweepsExpiredGates(string backend)
    {
        var tmp = backend == "json_dir" ? NewDir() : null;
        try
        {
            var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero));
            var spec = AorgParser.Parse(DefaultRejectSpec);
            var roles = new[]
            {
                new RoleDecl("TimeoutDesk", "expire", null, "2m"),
                new RoleDecl("NoSlaRole", "expire", null, null)
            };
            IDeferredRoleTaskStore store = backend == "json_dir"
                ? new JsonFileDeferredRoleTaskStore(tmp!)
                : new InMemoryDeferredRoleTaskStore();
            var inbox = new DeferredRoleTaskInbox(store, "scope", roles: roles, timeProvider: clock);
            var events = new List<DeferredRoleTaskTimeoutEvent>();
            inbox.OnTimeout = events.Add;

            var parked = await inbox.AssignRoleTaskAsync(new RoleTaskRequest(
                "corr-1", "TimeoutProbe", "TimeoutDesk", "Approve", "run-1",
                new Dictionary<string, object?>(), null, "run-1", "run_id", "eff-1",
                ActorStateSnapshot: new Dictionary<string, object?> { ["asked"] = true }));
            Assert.True(parked.Parked);

            await inbox.AssignRoleTaskAsync(new RoleTaskRequest(
                "corr-2", "TimeoutProbe", "NoSlaRole", "Approve", "run-2",
                new Dictionary<string, object?>(), null, "run-2", "run_id", "eff-2",
                ActorStateSnapshot: new Dictionary<string, object?> { ["asked"] = true }));

            var before = await inbox.ListAsync();
            Assert.Equal(2, before.Count);
            var timed = Assert.Single(before, r => r.RoleName == "TimeoutDesk");
            Assert.Equal(clock.GetUtcNow() + TimeSpan.FromMinutes(2), timed.ExpiresAt);
            var untimed = Assert.Single(before, r => r.RoleName == "NoSlaRole");
            Assert.Null(untimed.ExpiresAt);

            clock.Advance(TimeSpan.FromMinutes(2));

            bool delivered = false;
            var httpCtx = new DefaultHttpContext();
            var security = new ServerSecurityPolicy(null);
            security.UseListenerBind("127.0.0.1");
            var decideResult = await inbox.RespondAsync(
                spec,
                (_, _, _, _) => { delivered = true; return Task.CompletedTask; },
                timed.TaskId, ApprovedBody, "op@local", "late", "", 0, null, security, httpCtx, "127.0.0.1", CancellationToken.None);
            Assert.False(delivered);
            var statusResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(decideResult);
            Assert.Equal(StatusCodes.Status404NotFound, statusResult.StatusCode);

            var ev = Assert.Single(events);
            Assert.Equal("expire", ev.Action);
            Assert.Null(ev.EscalatedTask);
            Assert.Equal(timed.TaskId, ev.ExpiredTask.TaskId);

            var after = await inbox.ListAsync();
            var remaining = Assert.Single(after);
            Assert.Equal("NoSlaRole", remaining.RoleName);
        }
        finally
        {
            if (tmp is not null) TryDelete(tmp);
        }
    }

    [Theory]
    [InlineData("in_memory")]
    [InlineData("json_dir")]
    public async Task DeferredInbox_Escalate_ReplacesGateWithTargetRole_AndDeliversTransitionOnApproval(string backend)
    {
        var tmp = backend == "json_dir" ? NewDir() : null;
        try
        {
            var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero));
            var spec = AorgParser.Parse(EscalateSpec);
            var bundle = OrgBundle.Build(spec, EscalateSpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
            IDeferredRoleTaskStore store = backend == "json_dir"
                ? new JsonFileDeferredRoleTaskStore(tmp!)
                : new InMemoryDeferredRoleTaskStore();
            var inbox = new DeferredRoleTaskInbox(store, spec.Name, roles: spec.Roles, timeProvider: clock);
            await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, EmptyConfig(), [], inbox);
            inbox.OnTimeout = ev => engine.RecordRoleTaskSlaTimeoutAsync(
                ev.ExpiredTask.CorrelationId, ev.ExpiredTask.ActorName, ev.ExpiredTask.ActorKey,
                ev.ExpiredTask.RoleName, ev.ExpiredTask.TaskName, ev.ExpiredTask.BoundHash, ev.EscalatedTask?.RoleName).GetAwaiter().GetResult();

            await engine.SubmitExternalAsync("corr-esc", "Client", "Gate", "Claim",
                new Dictionary<string, object?> { ["claim_id"] = "C-1" });

            var initial = Assert.Single(await inbox.ListAsync());
            Assert.Equal("PrimaryDesk", initial.RoleName);
            Assert.Equal(clock.GetUtcNow() + TimeSpan.FromSeconds(2), initial.ExpiresAt);

            clock.Advance(TimeSpan.FromSeconds(2));
            var escalatedList = await inbox.ListAsync();
            var escalated = Assert.Single(escalatedList);
            Assert.Equal("BackupDesk", escalated.RoleName);
            Assert.NotEqual(initial.TaskId, escalated.TaskId);
            Assert.Equal(clock.GetUtcNow() + TimeSpan.FromSeconds(30), escalated.ExpiresAt);
            Assert.Contains(engine.FlightLog, f => f.EventKind == "ROLE_TASK_ESCALATED");

            var security = new ServerSecurityPolicy(null);
            security.UseListenerBind("127.0.0.1");
            var res = await inbox.RespondAsync(
                engine, escalated.TaskId, ApprovedBody, "backup@corp", "approved after escalation", "", 0,
                null, security, new DefaultHttpContext(), "127.0.0.1", CancellationToken.None);
            Assert.Empty(await inbox.ListAsync());

            var state = engine.GetActorState("Gate", "C-1");
            Assert.NotNull(state);
            Assert.Equal(true, state!["granted"]);
            var approvals = Assert.IsAssignableFrom<IEnumerable<string>>(state["approvals"]);
            Assert.Contains("BackupDesk", approvals);
        }
        finally
        {
            if (tmp is not null) TryDelete(tmp);
        }
    }

    [Fact]
    public async Task DeferredInbox_AtomicExpiryClaim_PreventsDuplicateResolution()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero));
        var store = new InMemoryDeferredRoleTaskStore();
        var roles = new[] { new RoleDecl("TimeoutDesk", "expire", null, "10s") };
        var inbox = new DeferredRoleTaskInbox(store, "scope", roles: roles, timeProvider: clock);
        await inbox.AssignRoleTaskAsync(new RoleTaskRequest(
            "c1", "A", "TimeoutDesk", "Approve", "h1", new Dictionary<string, object?>(), null, "k1", "id", "e1"));

        clock.Advance(TimeSpan.FromSeconds(10));
        var sweeps = await Task.WhenAll(
            inbox.SweepExpiredAsync(),
            inbox.SweepExpiredAsync(),
            inbox.SweepExpiredAsync(),
            inbox.SweepExpiredAsync());
        Assert.Equal(1, sweeps.Sum(s => s.Count));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeferredInbox_RecoversStalledApprovedDecision(bool withoutSla)
    {
        var clock = new ManualTimeProvider(TimeProvider.System.GetUtcNow());
        var spec = AorgParser.Parse(DefaultRejectSpec);
        var bundle = OrgBundle.Build(spec, DefaultRejectSpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var store = new InMemoryDeferredRoleTaskStore();
        var inbox = new DeferredRoleTaskInbox(store, spec.Name, roles: withoutSla ? [new RoleDecl("TimeoutDesk", "expire", null)] : spec.Roles, timeProvider: clock);
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, EmptyConfig(), [], inbox);

        await engine.SubmitExternalAsync("corr-recovery", "Client", "TimeoutProbe", "Ping",
            new Dictionary<string, object?> { ["run_id"] = "run-recovery" });
        var pending = Assert.Single(await inbox.ListAsync());
        Assert.Equal(withoutSla, pending.ExpiresAt is null);
        Assert.NotNull(await store.TryClaimAsync(spec.Name, pending.TaskId, ApprovedJson, "recovery@local", CancellationToken.None));

        var envelope = new OrgEnvelope(
            DeferredRoleTaskInbox.ResponseEnvelopeId(pending.TaskId),
            pending.CorrelationId,
            pending.RoleName,
            pending.ActorName,
            pending.TaskName,
            DeferredRoleTaskInbox.BuildResponsePayload(spec, pending, ApprovedBody, "recovery@local"));
        var handoff = await engine.SubmitExternalWithHandoffAsync(envelope, CancellationToken.None);
        await engine.DeliverPendingAsync(handoff, CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(2));
        var recovered = await inbox.RecoverStalledResponsesAsync(engine, minimumAge: TimeSpan.FromMinutes(1));

        Assert.Equal(1, recovered);
        Assert.Null(await store.FindAsync(spec.Name, pending.TaskId, CancellationToken.None));
        var state = engine.GetActorState("TimeoutProbe", "run-recovery");
        Assert.NotNull(state);
        Assert.Equal(true, state!["granted"]);
    }

    [Theory]
    [InlineData("in_memory")]
    [InlineData("json_dir")]
    public async Task DeferredInbox_RecoveryPinsOnlyACurrentStaleDecision(string backend)
    {
        var tmp = backend == "json_dir" ? NewDir() : null;
        try
        {
            IDeferredRoleTaskStore store = tmp is null
                ? new InMemoryDeferredRoleTaskStore()
                : new JsonFileDeferredRoleTaskStore(tmp);
            var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1);
            var approval = new DeferredRoleTaskRecord("rt_stale", "scope", "corr", "Gate", "key", "id",
                "Lead", "Approve", "hash", new Dictionary<string, object?>(), null, new Dictionary<string, object?>(), cutoff,
                Resolving: true, ClaimedResponseJson: ApprovedJson, ClaimedPrincipalId: "op@local");
            await store.UpsertAsync(approval, CancellationToken.None);
            await store.ReleaseClaimAsync(approval.Scope, approval.TaskId, CancellationToken.None);
            Assert.NotNull(await store.TryClaimAsync(approval.Scope, approval.TaskId, RejectedJson, RejectedSha, CancellationToken.None));
            Assert.Null(await store.TryStartRecoveryAsync(approval, cutoff, CancellationToken.None));
            await store.TryRemoveAsync(approval.Scope, approval.TaskId, CancellationToken.None);
            Assert.Null(await store.TryStartRecoveryAsync(approval, cutoff, CancellationToken.None));

            await store.UpsertAsync(approval, CancellationToken.None);
            Assert.NotNull(await store.TryStartRecoveryAsync(approval, cutoff, CancellationToken.None));
            await store.ReleaseClaimAsync(approval.Scope, approval.TaskId, CancellationToken.None);
            Assert.Null(await store.TryClaimAsync(approval.Scope, approval.TaskId, RejectedJson, RejectedSha, CancellationToken.None));
            Assert.NotNull(await store.TryStartRecoveryAsync(approval, cutoff, CancellationToken.None));
        }
        finally
        {
            if (tmp is not null) TryDelete(tmp);
        }
    }

    [Fact]
    public async Task ApplianceServer_DeferredMode_ExposesExpiresAt_AndEnforcesDefaultRejectAndEscalation()
    {
        var tmp = NewDir();
        try
        {
            var rejectSpecPath = Path.Combine(tmp, "reject.aorg");
            await File.WriteAllTextAsync(rejectSpecPath, ExpirySpec);
            var port1 = GetFreePort();
            await using (var server = await StartAppliance(rejectSpecPath, port1))
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port1}") };
                using var ing = await http.PostAsync("/v1/ingress/TimeoutProbe/Ping",
                    new StringContent("""{"sender":"Client","payload":{"run_id":"to-1"}}""", Encoding.UTF8, "application/json"));
                ing.EnsureSuccessStatusCode();

                var expired = await PollUntilAsync(
                    async () => (await http.GetStringAsync("/v1/flights")).Contains("ROLE_TASK_EXPIRED", StringComparison.Ordinal),
                    TimeSpan.FromSeconds(8));
                Assert.True(expired, "TimeoutDesk's task should expire after its 2s SLA.");

                var pending = "";
                var onlyPatientDeskWaits = await PollUntilAsync(async () =>
                {
                    pending = await http.GetStringAsync("/v1/role-tasks/pending");
                    using var doc = JsonDocument.Parse(pending);
                    var arr = doc.RootElement.GetProperty("pending");
                    return arr.GetArrayLength() == 1
                        && arr[0].GetProperty("roleName").GetString() == "PatientDesk"
                        && arr[0].TryGetProperty("expiresAt", out var exp)
                        && exp.ValueKind == JsonValueKind.String;
                }, TimeSpan.FromSeconds(5));
                Assert.True(onlyPatientDeskWaits, $"/v1/role-tasks/pending should list PatientDesk's task with expiresAt and drop TimeoutDesk's expired one: {pending}");
                await server.App.StopAsync();
            }

            var escSpecPath = Path.Combine(tmp, "escalate.aorg");
            await File.WriteAllTextAsync(escSpecPath, EscalateSpec);
            var port2 = GetFreePort();
            await using (var server = await StartAppliance(escSpecPath, port2))
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port2}") };
                using var ing = await http.PostAsync("/v1/ingress/Gate/Claim",
                    new StringContent("""{"sender":"Client","payload":{"claim_id":"esc-1"}}""", Encoding.UTF8, "application/json"));
                ing.EnsureSuccessStatusCode();

                string? backupTaskId = null;
                var escalated = await PollUntilAsync(async () =>
                {
                    using var doc = JsonDocument.Parse(await http.GetStringAsync("/v1/role-tasks/pending"));
                    var arr = doc.RootElement.GetProperty("pending");
                    if (arr.GetArrayLength() == 1 && arr[0].GetProperty("roleName").GetString() == "BackupDesk")
                    {
                        backupTaskId = arr[0].GetProperty("taskId").GetString();
                        return arr[0].TryGetProperty("expiresAt", out var e) && e.ValueKind == JsonValueKind.String;
                    }
                    return false;
                }, TimeSpan.FromSeconds(6));
                Assert.True(escalated, "PrimaryDesk task should escalate to BackupDesk after its 2s SLA.");

                using var decide = await http.PostAsync($"/v1/role-tasks/{backupTaskId}/respond",
                    new StringContent("""{"response":{"approved":true},"principal":"backup@corp","reason":"ok"}""", Encoding.UTF8, "application/json"));
                decide.EnsureSuccessStatusCode();

                using var stateDoc = JsonDocument.Parse(await http.GetStringAsync("/v1/state/Gate/esc-1"));
                Assert.True(stateDoc.RootElement.GetProperty("fields").GetProperty("granted").GetBoolean());
                await server.App.StopAsync();
            }
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task WebhookBroker_UsesRoleSlaDuration_AndEnforcesDefaultRejectAndEscalation()
    {
        var verifier = new SignedRoleTaskVerifier("SlaEscalateOrg", "webhook-sla-secret");

        var rejectRoles = new[] { new RoleDecl("FastReject", "expire", null, "200ms") };
        using (var broker = new WebhookRoleTaskBroker(verifier, timeout: TimeSpan.FromMinutes(30), roles: rejectRoles))
        {
            var decision = await broker.AssignRoleTaskAsync(new RoleTaskRequest(
                "c-rej", "TimeoutProbe", "FastReject", "Approve", "h1", new Dictionary<string, object?>(), null, "k1", "run_id", "eff-r1"));
            Assert.True(decision.TimedOut);
            Assert.Equal("sla-timeout", decision.PrincipalId);
            Assert.Equal("FastReject", decision.ResolvedRole);
            Assert.Empty(broker.ListPending());
        }

        var spec = AorgParser.Parse(EscalateSpec);
        var fastRoles = new[]
        {
            new RoleDecl("PrimaryDesk", "escalate", "BackupDesk", "200ms"),
            new RoleDecl("BackupDesk", "expire", null, "10s")
        };
        var bundle = OrgBundle.Build(spec with { Roles = fastRoles }, EscalateSpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        using var escBroker = new WebhookRoleTaskBroker(verifier, timeout: TimeSpan.FromMinutes(30), roles: fastRoles, spec: spec);
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, EmptyConfig(), [], escBroker);

        var submitTask = engine.SubmitExternalAsync("c-esc", "Client", "Gate", "Claim",
            new Dictionary<string, object?> { ["claim_id"] = "W-1" });

        RoleTaskRequest? backupGate = null;
        var sawBackup = await PollUntilAsync(() =>
        {
            backupGate = escBroker.ListPending().FirstOrDefault(r => r.RoleName == "BackupDesk");
            return Task.FromResult(backupGate is not null);
        }, TimeSpan.FromSeconds(5));
        Assert.True(sawBackup, "Webhook broker should escalate from PrimaryDesk to BackupDesk after 200ms SLA.");
        Assert.NotNull(backupGate!.ExpiresAt);

        var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var sig = verifier.Sign("c-esc", "Gate", backupGate.ActorKey, "BackupDesk", "Approve", "W-1", backupGate.GateId, "backup@corp", ApprovedSha, exp);
        var accepted = escBroker.TrySubmitSignedResponse(
            new SignedRoleTaskResponse("c-esc", "Gate", backupGate.ActorKey, "BackupDesk", "Approve", "W-1", backupGate.GateId, "backup@corp", ApprovedBody, ApprovedSha, exp, sig, "escalated ok"),
            out var err, out var conflict);
        Assert.True(accepted, $"Expected signed response to succeed: {err} (conflict={conflict})");

        await submitTask.WaitAsync(TimeSpan.FromSeconds(5));
        var state = engine.GetActorState("Gate", "W-1");
        Assert.NotNull(state);
        Assert.Equal(true, state!["granted"]);
        var approvals = Assert.IsAssignableFrom<IEnumerable<string>>(state["approvals"]);
        Assert.Contains("BackupDesk", approvals);
    }

    [Fact]
    public async Task DeferredInbox_InMemoryReloadCoversStaleAssignmentsAndEscalations()
    {
        var store = new InMemoryDeferredRoleTaskStore();
        await CheckStaleWriter(() => store);
    }

    [Fact]
    public async Task DeferredInbox_JsonPagesSeeOtherWritersAndKeepExpiryOrder()
    {
        var dir = NewDir();
        try
        {
            var a = new JsonFileDeferredRoleTaskStore(dir);
            var b = new JsonFileDeferredRoleTaskStore(dir);
            var now = DateTimeOffset.UtcNow;
            var task = new DeferredRoleTaskRecord("b", "scope", "corr", "Gate", "key", "id",
                "Lead", "Approve", "hash", new Dictionary<string, object?>(), null, new Dictionary<string, object?>(), now,
                ExpiresAt: now);
            await a.UpsertAsync(task, default);
            await a.UpsertAsync(task with { TaskId = "a", Resolving = true }, default);
            await a.UpsertAsync(task with { Scope = "other" }, default);
            var page = a.Page("scope", 1, 1);
            Assert.Equal(2, page.Total);
            Assert.Equal("b", Assert.Single(page.Rows).TaskId);
            Assert.Equal("b", Assert.Single(await a.ListExpiredAsync("scope", now, default)).TaskId);
            await b.TryRemoveAsync("scope", "b", default);
            await b.UpsertAsync(task with { TaskId = "c" }, default);
            Assert.Equal("c", Assert.Single(a.Page("scope", 1, 1).Rows).TaskId);
            await a.UpsertAsync(task with { TaskId = "d" }, default);
            Assert.Equal(3, b.Page("scope", 0, 1).Total);
            Assert.Empty(b.Page("scope", 3, 1).Rows);
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task DeferredInbox_JsonReloadCoversStaleAssignmentsAndEscalations()
    {
        var dir = NewDir();
        try { await CheckStaleWriter(() => new JsonFileDeferredRoleTaskStore(dir)); }
        finally { TryDelete(dir); }
    }

    [PersistenceProviderFact]
    public async Task DeferredInbox_PostgresReloadCoversStaleAssignmentsAndEscalations()
    {
        var db = PostgresConnectionSource.ForConnectionString(Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_POSTGRES")!);
        await CheckStaleWriter(() => new PostgresDeferredRoleTaskStore(db));
    }

    private static async Task CheckStaleWriter(Func<IDeferredRoleTaskStore> createStore)
    {
        var clock = new ManualTimeProvider(TimeProvider.System.GetUtcNow());
        var scope = Guid.NewGuid().ToString("N");
        var primary = new RoleDecl("Primary", "escalate", "Desk", "1m");
        var desk = new RoleDecl("Desk", "expire", null);
        var writer = new DeferredRoleTaskInbox(createStore(), scope, roles: [primary, desk], timeProvider: clock);
        var updater = new DeferredRoleTaskInbox(createStore(), scope, roles: [primary, desk], timeProvider: clock);
        var req = new RoleTaskRequest("c", "Probe", "Primary", "Approve", "h",
            new Dictionary<string, object?>(), null, "k", "id", "e");
        await writer.AssignRoleTaskAsync(req);
        await writer.AssignRoleTaskAsync(req with { CorrelationId = "before", RoleName = "Desk" });
        clock.Advance(TimeSpan.FromMinutes(2));
        await updater.UpdateRolesAsync([primary, desk with { SlaDuration = "10m" }]);
        // The old writer is still using its pre-reload roles after the store scan.
        await writer.AssignRoleTaskAsync(req with { CorrelationId = "other", RoleName = "Desk" });
        Assert.Single(await writer.SweepExpiredAsync());
        var tasks = await updater.ListAsync();
        Assert.Equal(3, tasks.Count);
        var middle = await updater.PageAsync(1, 1, default);
        Assert.Equal(3, middle.Total);
        Assert.Equal(tasks[1].TaskId, Assert.Single(middle.Rows).TaskId);
        var empty = await updater.PageAsync(3, 1, default);
        Assert.Equal(3, empty.Total);
        Assert.Empty(empty.Rows);
        Assert.All(tasks, task => Assert.Equal(task.RequestedAt.AddMinutes(10), task.ExpiresAt));
        await updater.UpdateRolesAsync([primary, desk]);
        await updater.AssignRoleTaskAsync(req with { CorrelationId = "removed", RoleName = "Desk" });
        Assert.Null(Assert.Single(await updater.ListAsync(), t => t.CorrelationId == "removed").ExpiresAt);
    }

    [Fact]
    public async Task DeferredInbox_ReloadPersistsDeadlineBeforeFirstSweep()
    {
        var dir = NewDir();
        try
        {
            var clock = new ManualTimeProvider(TimeProvider.System.GetUtcNow());
            var desk = new RoleDecl("Desk", "expire", null);
            var timed = desk with { SlaDuration = "10m" };
            var inbox = new DeferredRoleTaskInbox(new JsonFileDeferredRoleTaskStore(dir), "scope", roles: [desk], timeProvider: clock);
            await inbox.AssignRoleTaskAsync(new RoleTaskRequest("c", "Probe", "Desk", "Approve", "h",
                new Dictionary<string, object?>(), null, "k", "id", "e"));
            var original = Assert.Single(await inbox.ListAsync());
            clock.Advance(TimeSpan.FromMinutes(3));
            await inbox.UpdateRolesAsync([timed]);

            var restarted = new DeferredRoleTaskInbox(new JsonFileDeferredRoleTaskStore(dir), "scope", roles: [timed], timeProvider: clock);
            Assert.Equal(original.RequestedAt.AddMinutes(10), Assert.Single(await restarted.ListAsync()).ExpiresAt);
            clock.Advance(TimeSpan.FromMinutes(7));
            Assert.Equal(original.TaskId, Assert.Single(await restarted.SweepExpiredAsync()).ExpiredTask.TaskId);
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task DeferredInbox_OnlyAppliesChangedSlasOnLiveReload()
    {
        var clock = new ManualTimeProvider(TimeProvider.System.GetUtcNow());
        var store = new InMemoryDeferredRoleTaskStore();
        var desk = new RoleDecl("TimeoutDesk", "expire", null);
        var req = new RoleTaskRequest("c", "Probe", desk.Name, "Approve", "h", new Dictionary<string, object?>(), null, "k", "id", "e");
        var inbox = new DeferredRoleTaskInbox(store, "scope", roles: [desk], timeProvider: clock);
        await inbox.AssignRoleTaskAsync(req);
        var original = Assert.Single(await inbox.ListAsync());
        clock.Advance(TimeSpan.FromMinutes(2));

        var timed = desk with { SlaDuration = "1m" };
        var restarted = new DeferredRoleTaskInbox(store, "scope", roles: [timed], timeProvider: clock);
        Assert.Null(Assert.Single(await restarted.ListAsync()).ExpiresAt);
        await restarted.UpdateRolesAsync([timed]);
        Assert.Null(Assert.Single(await restarted.ListAsync()).ExpiresAt);

        await inbox.UpdateRolesAsync([desk with { SlaDuration = "3m" }]);
        var updated = Assert.Single(await inbox.ListAsync());
        Assert.Equal(original.RequestedAt + TimeSpan.FromMinutes(3), updated.ExpiresAt);
        await inbox.UpdateRolesAsync([timed]);
        await inbox.AssignRoleTaskAsync(req);
        Assert.Equal(updated.ExpiresAt, Assert.Single(await inbox.ListAsync()).ExpiresAt);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(original.TaskId, Assert.Single(await inbox.SweepExpiredAsync()).ExpiredTask.TaskId);
    }

    [Fact]
    public async Task DeferredInbox_PreservesDeadlineOnRedelivery_HandlesSelfEscalation_AndAllowsHumanClaimRetry()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero));
        var spec = AorgParser.Parse(DefaultRejectSpec);
        var tmp = NewDir();
        try
        {
            var store = new JsonFileDeferredRoleTaskStore(tmp);
            var roles = new[]
            {
                new RoleDecl("TimeoutDesk", "expire", null, "1m"),
                new RoleDecl("LoopDesk", "escalate", "LoopDesk", "1m")
            };

            var inbox = new DeferredRoleTaskInbox(store, "scope", roles: roles, timeProvider: clock);

            var req = new RoleTaskRequest("c-dup", "Probe", "TimeoutDesk", "Approve", "h-dup", new Dictionary<string, object?>(), null, "k-dup", "id", "e-dup");
            await inbox.AssignRoleTaskAsync(req);
            var first = Assert.Single(await inbox.ListAsync());
            var originalExpiry = first.ExpiresAt;
            clock.Advance(TimeSpan.FromSeconds(30));
            await inbox.AssignRoleTaskAsync(req);
            var afterRedelivery = Assert.Single(await inbox.ListAsync());
            Assert.Equal(originalExpiry, afterRedelivery.ExpiresAt);
            Assert.Equal(first.RequestedAt, afterRedelivery.RequestedAt);

            var claimed = await store.TryClaimAsync("scope", first.TaskId, ApprovedJson, "op@corp", CancellationToken.None);
            Assert.NotNull(claimed);
            clock.Advance(TimeSpan.FromMinutes(2));
            bool delivered = false;
            var security = new ServerSecurityPolicy(null);
            security.UseListenerBind("127.0.0.1");
            var retryRes = await inbox.RespondAsync(
                spec,
                (_, _, _, _) => { delivered = true; return Task.CompletedTask; },
                first.TaskId, ApprovedBody, "op@corp", "retry", "", 0, null, security, new DefaultHttpContext(), "127.0.0.1", CancellationToken.None);
            Assert.True(delivered);
            Assert.Null(await store.FindAsync("scope", first.TaskId, CancellationToken.None));

            await inbox.AssignRoleTaskAsync(new RoleTaskRequest(
                "c-self", "Probe", "LoopDesk", "Approve", "h-self", new Dictionary<string, object?>(), null, "k-self", "id", "e-self"));
            var selfBefore = Assert.Single(await inbox.ListAsync());
            clock.Advance(TimeSpan.FromMinutes(1));
            var selfAfterList = await inbox.ListAsync();
            var selfAfter = Assert.Single(selfAfterList);
            Assert.Equal(selfBefore.TaskId, selfAfter.TaskId);
            Assert.False(selfAfter.Resolving);
            Assert.Equal(clock.GetUtcNow() + TimeSpan.FromMinutes(1), selfAfter.ExpiresAt);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task WebhookBroker_RedeliverySharesFinalDecisionAcrossEscalationChain()
    {
        var verifier = new SignedRoleTaskVerifier("SlaEscalateOrg", "webhook-chain-secret");
        var roles = new[]
        {
            new RoleDecl("PrimaryDesk", "escalate", "BackupDesk", "200ms"),
            new RoleDecl("BackupDesk", "expire", null, "10s")
        };
        var spec = AorgParser.Parse(EscalateSpec);
        using var broker = new WebhookRoleTaskBroker(verifier, timeout: TimeSpan.FromMinutes(30), roles: roles, spec: spec);
        var req = new RoleTaskRequest("c-chain", "Gate", "PrimaryDesk", "Approve", "H-1", new Dictionary<string, object?>(), null, "K-1", "claim_id", "eff-chain");

        var caller1 = broker.AssignRoleTaskAsync(req);
        var caller2 = broker.AssignRoleTaskAsync(req);

        RoleTaskRequest? backupGate = null;
        Assert.True(await PollUntilAsync(() =>
        {
            backupGate = broker.ListPending().FirstOrDefault(r => r.RoleName == "BackupDesk");
            return Task.FromResult(backupGate is not null);
        }, TimeSpan.FromSeconds(5)));

        Assert.False(caller1.IsCompleted);
        Assert.False(caller2.IsCompleted);

        var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var sig = verifier.Sign("c-chain", "Gate", backupGate!.ActorKey, "BackupDesk", "Approve", "H-1", backupGate.GateId, "backup@corp", ApprovedSha, exp);
        Assert.True(broker.TrySubmitSignedResponse(
            new SignedRoleTaskResponse("c-chain", "Gate", backupGate.ActorKey, "BackupDesk", "Approve", "H-1", backupGate.GateId, "backup@corp", ApprovedBody, ApprovedSha, exp, sig, "ok"),
            out var err, out _), err);

        var d1 = await caller1.WaitAsync(TimeSpan.FromSeconds(5));
        var d2 = await caller2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(true, d1.Response["approved"]);
        Assert.Equal(true, d2.Response["approved"]);
        Assert.Equal("BackupDesk", d1.ResolvedRole);
        Assert.Equal("BackupDesk", d2.ResolvedRole);
    }

    [Fact]
    public async Task OrleansAppliance_DeferredMode_EnforcesDefaultRejectAndEscalation_AndSyncsActorGrain()
    {
        var tmp = NewDir();
        try
        {
            var rejectSpecPath = Path.Combine(tmp, "orleans-reject.aorg");
            await File.WriteAllTextAsync(rejectSpecPath, ExpirySpec);
            var port1 = GetFreePort();
            await using (var server = await StartOrleansAppliance(rejectSpecPath, port1))
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port1}") };
                using var ing = await http.PostAsync("/v1/ingress/TimeoutProbe/Ping",
                    new StringContent("""{"sender":"Client","payload":{"run_id":"to-orl1"}}""", Encoding.UTF8, "application/json"));
                ing.EnsureSuccessStatusCode();

                var grains = server.App.Services.GetRequiredService<IGrainFactory>();
                var synced = await PollUntilAsync(async () =>
                {
                    var state = await grains.GetGrain<IOrgActorGrain>("TimeoutProbe::to-orl1").InspectStateAsync();
                    return state.Escalations.Contains("TimeoutDesk:sla_expired")
                        && state.ResolvedRoleTaskGates.Values.Contains("TIMED_OUT");
                }, TimeSpan.FromSeconds(8));
                Assert.True(synced, "OrgActorGrain should record TIMED_OUT and TimeoutDesk:sla_expired.");

                var pending = "";
                var onlyPatientDeskWaits = await PollUntilAsync(async () =>
                {
                    pending = await http.GetStringAsync("/v1/role-tasks/pending");
                    using var doc = JsonDocument.Parse(pending);
                    var arr = doc.RootElement.GetProperty("pending");
                    return arr.GetArrayLength() == 1
                        && arr[0].GetProperty("roleName").GetString() == "PatientDesk"
                        && arr[0].TryGetProperty("expiresAt", out var exp)
                        && exp.ValueKind == JsonValueKind.String;
                }, TimeSpan.FromSeconds(5));
                Assert.True(onlyPatientDeskWaits, $"Orleans /v1/role-tasks/pending should list PatientDesk's task with expiresAt and drop TimeoutDesk's expired one: {pending}");
                await server.App.StopAsync();
            }

            var escSpecPath = Path.Combine(tmp, "orleans-escalate.aorg");
            await File.WriteAllTextAsync(escSpecPath, EscalateSpec);
            var port2 = GetFreePort();
            await using (var server = await StartOrleansAppliance(escSpecPath, port2))
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port2}") };
                using var ing = await http.PostAsync("/v1/ingress/Gate/Claim",
                    new StringContent("""{"sender":"Client","payload":{"claim_id":"orl-esc-1"}}""", Encoding.UTF8, "application/json"));
                ing.EnsureSuccessStatusCode();

                string? backupTaskId = null;
                var escalated = await PollUntilAsync(async () =>
                {
                    using var doc = JsonDocument.Parse(await http.GetStringAsync("/v1/role-tasks/pending"));
                    var arr = doc.RootElement.GetProperty("pending");
                    if (arr.GetArrayLength() == 1 && arr[0].GetProperty("roleName").GetString() == "BackupDesk")
                    {
                        backupTaskId = arr[0].GetProperty("taskId").GetString();
                        return arr[0].TryGetProperty("expiresAt", out var e) && e.ValueKind == JsonValueKind.String;
                    }
                    return false;
                }, TimeSpan.FromSeconds(8));
                Assert.True(escalated, "Orleans PrimaryDesk task should escalate to BackupDesk after its 2s SLA.");

                using var decide = await http.PostAsync($"/v1/role-tasks/{backupTaskId}/respond",
                    new StringContent("""{"response":{"approved":true},"principal":"backup@corp","reason":"ok"}""", Encoding.UTF8, "application/json"));
                decide.EnsureSuccessStatusCode();

                var granted = await PollUntilAsync(async () =>
                {
                    using var stateDoc = JsonDocument.Parse(await http.GetStringAsync("/v1/state/Gate/orl-esc-1"));
                    return stateDoc.RootElement.GetProperty("fields").GetProperty("granted").GetBoolean();
                }, TimeSpan.FromSeconds(5));
                Assert.True(granted, "Responding to escalated BackupDesk task should deliver Approve to Orleans Gate actor.");

                var grains = server.App.Services.GetRequiredService<IGrainFactory>();
                var grainState = await grains.GetGrain<IOrgActorGrain>("Gate::orl-esc-1").InspectStateAsync();
                Assert.Contains("PrimaryDesk:sla_escalated->BackupDesk", grainState.Escalations);
                await server.App.StopAsync();
            }
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    private static async Task<BuiltApplianceServer> StartOrleansAppliance(string specPath, int port)
    {
        var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = specPath,
            BindHost = "127.0.0.1",
            PodIp = "127.0.0.1",
            Port = port,
            MockTools = true,
            EnableUi = false,
            RoleTaskModeOverride = "deferred",
            ClusterMode = "orleans",
            OrleansUseLocalhost = true,
            OrleansSiloPort = GetFreePort(),
            OrleansGatewayPort = GetFreePort()
        });
        await server.App.StartAsync();
        return server;
    }

    private static OrgRuntimeConfig EmptyConfig()
        => new(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());

    private static async Task<BuiltApplianceServer> StartAppliance(string specPath, int port)
    {
        var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = specPath,
            BindHost = "127.0.0.1",
            Port = port,
            MockTools = true,
            EnableUi = false,
            RoleTaskModeOverride = "deferred"
        });
        await server.App.StartAsync();
        return server;
    }

    private static async Task<bool> PollUntilAsync(Func<Task<bool>> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await predicate()) return true;
            await Task.Delay(50);
        }
        return await predicate();
    }

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aorg-sla-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
