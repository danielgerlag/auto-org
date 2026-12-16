using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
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
    private const string DefaultRejectSpec = """
        org SlaRejectOrg version "1.0.0" {
          msg Ping(run_id: Id)
          msg ApprovalGranted(run_id: Id, role: Str, payload_hash: Hash)
          role TimeoutDesk { sla: 2s on_timeout -> default_reject }
          actor TimeoutProbe keyed_by(run_id: Id) {
            state { asked: Bool = false granted: Bool = false approvals: Set<Role> = {} }
            on p: Ping from Client {
              require !asked
              asked = true
              request_approval {TimeoutDesk} on_hash run_id
            }
            on sig: ApprovalGranted from TimeoutDesk {
              approvals += sig.role
              granted = true
            }
          }
        }
        """;

    private const string EscalateSpec = """
        org SlaEscalateOrg version "1.0.0" {
          msg Claim(claim_id: Id)
          msg ApprovalGranted(claim_id: Id, role: Str, payload_hash: Hash)
          role PrimaryDesk { sla: 2s on_timeout -> escalate(BackupDesk) }
          role BackupDesk  { sla: 30s on_timeout -> default_reject }
          actor Gate keyed_by(claim_id: Id) {
            state {
              asked: Bool = false
              granted: Bool = false
              approvals: Set<Role> = {}
            }
            on c: Claim from Client {
              require !asked
              asked = true
              request_approval {PrimaryDesk} on_hash claim_id
            }
            on sig: ApprovalGranted from PrimaryDesk | BackupDesk {
              approvals += sig.role
              granted = true
            }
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
            var roles = new[]
            {
                new RoleDecl("TimeoutDesk", "default_reject", null, "2m"),
                new RoleDecl("NoSlaRole", "default_reject", null, null)
            };
            IDeferredApprovalStore store = backend == "json_dir"
                ? new JsonFileDeferredApprovalStore(tmp!)
                : new InMemoryDeferredApprovalStore();
            var inbox = new DeferredApprovalInbox(store, "scope", roles: roles, timeProvider: clock);
            var events = new List<DeferredApprovalTimeoutEvent>();
            inbox.OnTimeout = events.Add;

            var parked = await inbox.RequestApprovalAsync(new HumanApprovalRequest(
                "corr-1", "TimeoutProbe", "TimeoutDesk", "run-1",
                new Dictionary<string, object?> { ["asked"] = true }, "run-1", "run_id", "eff-1"));
            Assert.True(parked.Parked);

            await inbox.RequestApprovalAsync(new HumanApprovalRequest(
                "corr-2", "TimeoutProbe", "NoSlaRole", "run-2",
                new Dictionary<string, object?> { ["asked"] = true }, "run-2", "run_id", "eff-2"));

            var before = await inbox.ListAsync();
            Assert.Equal(2, before.Count);
            var timed = Assert.Single(before, r => r.RoleName == "TimeoutDesk");
            Assert.Equal(clock.GetUtcNow() + TimeSpan.FromMinutes(2), timed.ExpiresAt);
            var untimed = Assert.Single(before, r => r.RoleName == "NoSlaRole");
            Assert.Null(untimed.ExpiresAt);

            // Advance past the 2m SLA
            clock.Advance(TimeSpan.FromMinutes(2));

            // Deciding an expired gate must fail with 404 and resolve the expiry without calling submitGranted.
            bool delivered = false;
            var httpCtx = new DefaultHttpContext();
            var security = new ServerSecurityPolicy(null);
            security.UseListenerBind("127.0.0.1");
            var decideResult = await inbox.DecideAsync(
                (_, _, _, _) => { delivered = true; return Task.CompletedTask; },
                timed.RequestId, approved: true, "op@local", "late", "", null, security, httpCtx, "127.0.0.1", CancellationToken.None);
            Assert.False(delivered);
            var statusResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(decideResult);
            Assert.Equal(StatusCodes.Status404NotFound, statusResult.StatusCode);

            var ev = Assert.Single(events);
            Assert.Equal("default_reject", ev.Action);
            Assert.Null(ev.EscalatedGate);
            Assert.Equal(timed.RequestId, ev.ExpiredGate.RequestId);

            // Expired gate is gone; role without SLA remains pending.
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
            IDeferredApprovalStore store = backend == "json_dir"
                ? new JsonFileDeferredApprovalStore(tmp!)
                : new InMemoryDeferredApprovalStore();
            var inbox = new DeferredApprovalInbox(store, spec.Name, roles: spec.Roles, timeProvider: clock);
            await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, EmptyConfig(), [], inbox);
            inbox.OnTimeout = ev => engine.RecordApprovalSlaTimeout(
                ev.ExpiredGate.CorrelationId, ev.ExpiredGate.ActorName, ev.ExpiredGate.ActorKey,
                ev.ExpiredGate.RoleName, ev.ExpiredGate.BoundHash, ev.EscalatedGate?.RoleName);

            await engine.SubmitExternalAsync("corr-esc", "Client", "Gate", "Claim",
                new Dictionary<string, object?> { ["claim_id"] = "C-1" });

            var initial = Assert.Single(await inbox.ListAsync());
            Assert.Equal("PrimaryDesk", initial.RoleName);
            Assert.Equal(clock.GetUtcNow() + TimeSpan.FromSeconds(2), initial.ExpiresAt);

            // Advance 2s -> PrimaryDesk escalates to BackupDesk (30s SLA)
            clock.Advance(TimeSpan.FromSeconds(2));
            var escalatedList = await inbox.ListAsync();
            var escalated = Assert.Single(escalatedList);
            Assert.Equal("BackupDesk", escalated.RoleName);
            Assert.NotEqual(initial.RequestId, escalated.RequestId);
            Assert.Equal(clock.GetUtcNow() + TimeSpan.FromSeconds(30), escalated.ExpiresAt);
            Assert.Contains(engine.FlightLog, f => f.EventKind == "APPROVAL_SLA_ESCALATED");

            // Approve as BackupDesk -> delivers ApprovalGranted from BackupDesk to Gate actor
            var security = new ServerSecurityPolicy(null);
            security.UseListenerBind("127.0.0.1");
            var res = await inbox.DecideAsync(
                engine, escalated.RequestId, approved: true, "backup@corp", "approved after escalation", "",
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
        var store = new InMemoryDeferredApprovalStore();
        var roles = new[] { new RoleDecl("TimeoutDesk", "default_reject", null, "10s") };
        var inbox = new DeferredApprovalInbox(store, "scope", roles: roles, timeProvider: clock);
        await inbox.RequestApprovalAsync(new HumanApprovalRequest(
            "c1", "A", "TimeoutDesk", "h1", new Dictionary<string, object?>(), "k1", "id", "e1"));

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
    public async Task DeferredInbox_RecoversStalledApprovedDecision(bool legacyWithoutSla)
    {
        var clock = new ManualTimeProvider(TimeProvider.System.GetUtcNow());
        var spec = AorgParser.Parse(DefaultRejectSpec);
        var bundle = OrgBundle.Build(spec, DefaultRejectSpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var store = new InMemoryDeferredApprovalStore();
        var inbox = new DeferredApprovalInbox(store, spec.Name, roles: spec.Roles, timeProvider: clock);
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, EmptyConfig(), [], inbox);

        await engine.SubmitExternalAsync("corr-recovery", "Client", "TimeoutProbe", "Ping",
            new Dictionary<string, object?> { ["run_id"] = "run-recovery" });
        var pending = Assert.Single(await inbox.ListAsync());
        if (legacyWithoutSla)
        {
            await store.TryRemoveAsync(spec.Name, pending.RequestId, CancellationToken.None);
            await store.UpsertAsync(pending with { Resolving = true, ClaimedDecision = true, ExpiresAt = null }, CancellationToken.None);
        }
        else
        {
            Assert.NotNull(await store.TryClaimAsync(spec.Name, pending.RequestId, approved: true, CancellationToken.None));
        }

        var envelope = new OrgEnvelope(
            DeferredApprovalInbox.GrantedEnvelopeId(pending.RequestId),
            pending.CorrelationId,
            pending.RoleName,
            pending.ActorName,
            "ApprovalGranted",
            DeferredApprovalInbox.GrantedPayload(pending));
        var handoff = await engine.SubmitExternalWithHandoffAsync(envelope, CancellationToken.None);
        await engine.DeliverPendingAsync(handoff, CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(2));
        var recovered = await inbox.RecoverStalledDecisionsAsync(engine, minimumAge: TimeSpan.FromMinutes(1));

        Assert.Equal(1, recovered);
        Assert.Null(await store.FindAsync(spec.Name, pending.RequestId, CancellationToken.None));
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
            IDeferredApprovalStore store = tmp is null
                ? new InMemoryDeferredApprovalStore()
                : new JsonFileDeferredApprovalStore(tmp);
            var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1);
            var approval = new DeferredApprovalRecord("apr_stale", "scope", "corr", "Gate", "key", "id",
                "Lead", "hash", new Dictionary<string, object?>(), cutoff, Resolving: true, ClaimedDecision: true);
            await store.UpsertAsync(approval, CancellationToken.None);
            await store.ReleaseClaimAsync(approval.Scope, approval.RequestId, CancellationToken.None);
            Assert.NotNull(await store.TryClaimAsync(approval.Scope, approval.RequestId, false, CancellationToken.None));
            Assert.Null(await store.TryStartRecoveryAsync(approval, cutoff, CancellationToken.None));
            await store.TryRemoveAsync(approval.Scope, approval.RequestId, CancellationToken.None);
            Assert.Null(await store.TryStartRecoveryAsync(approval, cutoff, CancellationToken.None));

            await store.UpsertAsync(approval, CancellationToken.None);
            Assert.NotNull(await store.TryStartRecoveryAsync(approval, cutoff, CancellationToken.None));
            await store.ReleaseClaimAsync(approval.Scope, approval.RequestId, CancellationToken.None);
            Assert.Null(await store.TryClaimAsync(approval.Scope, approval.RequestId, false, CancellationToken.None));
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
            // 1) default_reject end-to-end via HTTP
            var rejectSpecPath = Path.Combine(tmp, "reject.aorg");
            await File.WriteAllTextAsync(rejectSpecPath, DefaultRejectSpec);
            var port1 = FreePort();
            await using (var server = await StartAppliance(rejectSpecPath, port1))
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port1}") };
                using var ing = await http.PostAsync("/v1/ingress/TimeoutProbe/Ping",
                    new StringContent("""{"sender":"Client","payload":{"run_id":"to-1"}}""", Encoding.UTF8, "application/json"));
                ing.EnsureSuccessStatusCode();

                var sawPendingWithExpiry = await PollUntilAsync(async () =>
                {
                    using var doc = JsonDocument.Parse(await http.GetStringAsync("/v1/approvals/pending"));
                    var arr = doc.RootElement.GetProperty("pending");
                    return arr.GetArrayLength() == 1
                        && arr[0].TryGetProperty("expiresAt", out var expProp)
                        && expProp.ValueKind == JsonValueKind.String;
                }, TimeSpan.FromSeconds(5));
                Assert.True(sawPendingWithExpiry, "Expected parked gate with expiresAt in /v1/approvals/pending.");

                // Wait for 2s SLA to elapse and verify gate is removed from pending and flight event logged.
                var cleared = await PollUntilAsync(async () =>
                {
                    using var doc = JsonDocument.Parse(await http.GetStringAsync("/v1/approvals/pending"));
                    return doc.RootElement.GetProperty("pending").GetArrayLength() == 0;
                }, TimeSpan.FromSeconds(6));
                Assert.True(cleared, "Expired default_reject gate should be removed from /v1/approvals/pending.");

                var flightsJson = await http.GetStringAsync("/v1/flights");
                Assert.Contains("APPROVAL_SLA_TIMEOUT", flightsJson, StringComparison.Ordinal);
                await server.App.StopAsync();
            }

            // 2) escalate(BackupDesk) end-to-end via HTTP
            var escSpecPath = Path.Combine(tmp, "escalate.aorg");
            await File.WriteAllTextAsync(escSpecPath, EscalateSpec);
            var port2 = FreePort();
            await using (var server = await StartAppliance(escSpecPath, port2))
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port2}") };
                using var ing = await http.PostAsync("/v1/ingress/Gate/Claim",
                    new StringContent("""{"sender":"Client","payload":{"claim_id":"esc-1"}}""", Encoding.UTF8, "application/json"));
                ing.EnsureSuccessStatusCode();

                string? backupRequestId = null;
                var escalated = await PollUntilAsync(async () =>
                {
                    using var doc = JsonDocument.Parse(await http.GetStringAsync("/v1/approvals/pending"));
                    var arr = doc.RootElement.GetProperty("pending");
                    if (arr.GetArrayLength() == 1 && arr[0].GetProperty("roleName").GetString() == "BackupDesk")
                    {
                        backupRequestId = arr[0].GetProperty("requestId").GetString();
                        return arr[0].TryGetProperty("expiresAt", out var e) && e.ValueKind == JsonValueKind.String;
                    }
                    return false;
                }, TimeSpan.FromSeconds(6));
                Assert.True(escalated, "PrimaryDesk gate should escalate to BackupDesk after its 2s SLA.");

                using var decide = await http.PostAsync($"/v1/approvals/{backupRequestId}/decide",
                    new StringContent("""{"approved":true,"principal":"backup@corp","reason":"ok"}""", Encoding.UTF8, "application/json"));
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
        var verifier = new SignedApprovalVerifier("SlaEscalateOrg", "webhook-sla-secret");

        // 1) default_reject uses role's 200ms SLA instead of 30m default timeout
        var rejectRoles = new[] { new RoleDecl("FastReject", "default_reject", null, "200ms") };
        using (var broker = new WebhookHumanApprovalBroker(verifier, timeout: TimeSpan.FromMinutes(30), roles: rejectRoles))
        {
            var decision = await broker.RequestApprovalAsync(new HumanApprovalRequest(
                "c-rej", "TimeoutProbe", "FastReject", "h1", new Dictionary<string, object?>(), "k1", "run_id", "eff-r1"));
            Assert.False(decision.Approved);
            Assert.Equal("sla-timeout", decision.PrincipalId);
            Assert.Equal("FastReject", decision.ResolvedRole);
            Assert.Empty(broker.ListPending());
        }

        // 2) escalate(BackupDesk) re-queues for BackupDesk and delivers ApprovalGranted from BackupDesk to the actor
        var spec = AorgParser.Parse(EscalateSpec);
        var fastRoles = new[]
        {
            new RoleDecl("PrimaryDesk", "escalate", "BackupDesk", "200ms"),
            new RoleDecl("BackupDesk", "default_reject", null, "10s")
        };
        var bundle = OrgBundle.Build(spec with { Roles = fastRoles }, EscalateSpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        using var escBroker = new WebhookHumanApprovalBroker(verifier, timeout: TimeSpan.FromMinutes(30), roles: fastRoles);
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, EmptyConfig(), [], escBroker);

        var submitTask = engine.SubmitExternalAsync("c-esc", "Client", "Gate", "Claim",
            new Dictionary<string, object?> { ["claim_id"] = "W-1" });

        HumanApprovalRequest? backupGate = null;
        var sawBackup = await PollUntilAsync(() =>
        {
            backupGate = escBroker.ListPending().FirstOrDefault(r => r.RoleName == "BackupDesk");
            return Task.FromResult(backupGate is not null);
        }, TimeSpan.FromSeconds(5));
        Assert.True(sawBackup, "Webhook broker should escalate from PrimaryDesk to BackupDesk after 200ms SLA.");
        Assert.NotNull(backupGate!.ExpiresAt);

        var sig = verifier.Sign("c-esc", "Gate", "BackupDesk", "W-1", "backup@corp", approved: true);
        var accepted = escBroker.TrySubmitSignedDecision(
            new SignedApprovalDecision("c-esc", "Gate", "BackupDesk", "W-1", "backup@corp", true, "escalated ok", sig)
            {
                RequestId = backupGate.GateId,
                ActorKey = backupGate.ActorKey
            },
            out var err, out var conflict);
        Assert.True(accepted, $"Expected signed decision to succeed: {err} (conflict={conflict})");

        await submitTask.WaitAsync(TimeSpan.FromSeconds(5));
        var state = engine.GetActorState("Gate", "W-1");
        Assert.NotNull(state);
        Assert.Equal(true, state!["granted"]);
        var approvals = Assert.IsAssignableFrom<IEnumerable<string>>(state["approvals"]);
        Assert.Contains("BackupDesk", approvals);
    }

    [Fact]
    public async Task DeferredInbox_PreservesDeadlineOnRedelivery_BackfillsLegacyGates_HandlesSelfEscalation_AndAllowsHumanClaimRetry()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero));
        var tmp = NewDir();
        try
        {
            var store = new JsonFileDeferredApprovalStore(tmp);
            var roles = new[]
            {
                new RoleDecl("TimeoutDesk", "default_reject", null, "1m"),
                new RoleDecl("LoopDesk", "escalate", "LoopDesk", "1m")
            };

            // 1) Legacy gate persisted with ExpiresAt == null gets backfilled and swept after SLA.
            var legacyId = DeferredApprovalInbox.RequestIdFor("scope", "c-legacy", "Probe", "k-legacy", "TimeoutDesk", "h-legacy", "e-legacy");
            await store.UpsertAsync(new DeferredApprovalRecord(
                legacyId, "scope", "c-legacy", "Probe", "k-legacy", "id", "TimeoutDesk", "h-legacy",
                new Dictionary<string, object?>(), clock.GetUtcNow() - TimeSpan.FromMinutes(2), ExpiresAt: null, EffectId: "e-legacy"),
                CancellationToken.None);

            var inbox = new DeferredApprovalInbox(store, "scope", roles: roles, timeProvider: clock);
            var swept = await inbox.SweepExpiredAsync();
            Assert.Contains(swept, e => e.ExpiredGate.RequestId == legacyId && e.Action == "default_reject");
            Assert.Null(await store.FindAsync("scope", legacyId, CancellationToken.None));

            // 2) Redelivery of the same outbox effect preserves the original RequestedAt and ExpiresAt.
            var req = new HumanApprovalRequest("c-dup", "Probe", "TimeoutDesk", "h-dup", new Dictionary<string, object?>(), "k-dup", "id", "e-dup");
            await inbox.RequestApprovalAsync(req);
            var first = Assert.Single(await inbox.ListAsync());
            var originalExpiry = first.ExpiresAt;
            clock.Advance(TimeSpan.FromSeconds(30));
            await inbox.RequestApprovalAsync(req);
            var afterRedelivery = Assert.Single(await inbox.ListAsync());
            Assert.Equal(originalExpiry, afterRedelivery.ExpiresAt);
            Assert.Equal(first.RequestedAt, afterRedelivery.RequestedAt);

            // 3) Human decision claimed before expiry can still retry after expiry and clean up the gate.
            var claimed = await store.TryClaimAsync("scope", first.RequestId, approved: true, CancellationToken.None);
            Assert.NotNull(claimed);
            clock.Advance(TimeSpan.FromMinutes(2));
            bool delivered = false;
            var security = new ServerSecurityPolicy(null);
            security.UseListenerBind("127.0.0.1");
            var retryRes = await inbox.DecideAsync(
                (_, _, _, _) => { delivered = true; return Task.CompletedTask; },
                first.RequestId, approved: true, "op@corp", "retry", "", null, security, new DefaultHttpContext(), "127.0.0.1", CancellationToken.None);
            Assert.True(delivered);
            Assert.Null(await store.FindAsync("scope", first.RequestId, CancellationToken.None));

            // 4) Self-escalation renews the gate atomically without leaving it Resolving=true.
            await inbox.RequestApprovalAsync(new HumanApprovalRequest(
                "c-self", "Probe", "LoopDesk", "h-self", new Dictionary<string, object?>(), "k-self", "id", "e-self"));
            var selfBefore = Assert.Single(await inbox.ListAsync());
            clock.Advance(TimeSpan.FromMinutes(1));
            var selfAfterList = await inbox.ListAsync();
            var selfAfter = Assert.Single(selfAfterList);
            Assert.Equal(selfBefore.RequestId, selfAfter.RequestId);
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
        var verifier = new SignedApprovalVerifier("SlaEscalateOrg", "webhook-chain-secret");
        var roles = new[]
        {
            new RoleDecl("PrimaryDesk", "escalate", "BackupDesk", "200ms"),
            new RoleDecl("BackupDesk", "default_reject", null, "10s")
        };
        using var broker = new WebhookHumanApprovalBroker(verifier, timeout: TimeSpan.FromMinutes(30), roles: roles);
        var req = new HumanApprovalRequest("c-chain", "Gate", "PrimaryDesk", "H-1", new Dictionary<string, object?>(), "K-1", "claim_id", "eff-chain");

        var caller1 = broker.RequestApprovalAsync(req);
        var caller2 = broker.RequestApprovalAsync(req);

        HumanApprovalRequest? backupGate = null;
        Assert.True(await PollUntilAsync(() =>
        {
            backupGate = broker.ListPending().FirstOrDefault(r => r.RoleName == "BackupDesk");
            return Task.FromResult(backupGate is not null);
        }, TimeSpan.FromSeconds(5)));

        // Neither caller should have received PrimaryDesk's intermediate timeout rejection.
        Assert.False(caller1.IsCompleted);
        Assert.False(caller2.IsCompleted);

        var sig = verifier.Sign("c-chain", "Gate", "BackupDesk", "H-1", "backup@corp", approved: true);
        Assert.True(broker.TrySubmitSignedDecision(
            new SignedApprovalDecision("c-chain", "Gate", "BackupDesk", "H-1", "backup@corp", true, "ok", sig)
            {
                RequestId = backupGate!.GateId,
                ActorKey = backupGate.ActorKey
            },
            out var err, out _), err);

        var d1 = await caller1.WaitAsync(TimeSpan.FromSeconds(5));
        var d2 = await caller2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(d1.Approved);
        Assert.True(d2.Approved);
        Assert.Equal("BackupDesk", d1.ResolvedRole);
        Assert.Equal("BackupDesk", d2.ResolvedRole);
    }

    [Fact]
    public async Task OrleansAppliance_DeferredMode_EnforcesDefaultRejectAndEscalation_AndSyncsActorGrain()
    {
        var tmp = NewDir();
        try
        {
            // 1) default_reject on Orleans appliance
            var rejectSpecPath = Path.Combine(tmp, "orleans-reject.aorg");
            await File.WriteAllTextAsync(rejectSpecPath, DefaultRejectSpec);
            var port1 = FreePort();
            await using (var server = await StartOrleansAppliance(rejectSpecPath, port1))
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port1}") };
                using var ing = await http.PostAsync("/v1/ingress/TimeoutProbe/Ping",
                    new StringContent("""{"sender":"Client","payload":{"run_id":"to-orl1"}}""", Encoding.UTF8, "application/json"));
                ing.EnsureSuccessStatusCode();

                var sawPending = await PollUntilAsync(async () =>
                {
                    using var doc = JsonDocument.Parse(await http.GetStringAsync("/v1/approvals/pending"));
                    var arr = doc.RootElement.GetProperty("pending");
                    return arr.GetArrayLength() == 1
                        && arr[0].TryGetProperty("expiresAt", out var exp)
                        && exp.ValueKind == JsonValueKind.String;
                }, TimeSpan.FromSeconds(5));
                Assert.True(sawPending, "Expected parked gate with expiresAt in Orleans /v1/approvals/pending.");

                var cleared = await PollUntilAsync(async () =>
                {
                    using var doc = JsonDocument.Parse(await http.GetStringAsync("/v1/approvals/pending"));
                    return doc.RootElement.GetProperty("pending").GetArrayLength() == 0;
                }, TimeSpan.FromSeconds(8));
                Assert.True(cleared, "Expired default_reject gate should be removed from Orleans /v1/approvals/pending.");

                var grains = server.App.Services.GetRequiredService<IGrainFactory>();
                var synced = await PollUntilAsync(async () =>
                {
                    var state = await grains.GetGrain<IOrgActorGrain>("TimeoutProbe::to-orl1").InspectStateAsync();
                    return state.Escalations.Contains("TimeoutDesk:sla_default_reject")
                        && state.ResolvedApprovalGates.Values.Contains("TIMED_OUT");
                }, TimeSpan.FromSeconds(5));
                Assert.True(synced, "OrgActorGrain should record TIMED_OUT and TimeoutDesk:sla_default_reject.");
                await server.App.StopAsync();
            }

            // 2) escalate(BackupDesk) on Orleans appliance
            var escSpecPath = Path.Combine(tmp, "orleans-escalate.aorg");
            await File.WriteAllTextAsync(escSpecPath, EscalateSpec);
            var port2 = FreePort();
            await using (var server = await StartOrleansAppliance(escSpecPath, port2))
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port2}") };
                using var ing = await http.PostAsync("/v1/ingress/Gate/Claim",
                    new StringContent("""{"sender":"Client","payload":{"claim_id":"orl-esc-1"}}""", Encoding.UTF8, "application/json"));
                ing.EnsureSuccessStatusCode();

                string? backupRequestId = null;
                var escalated = await PollUntilAsync(async () =>
                {
                    using var doc = JsonDocument.Parse(await http.GetStringAsync("/v1/approvals/pending"));
                    var arr = doc.RootElement.GetProperty("pending");
                    if (arr.GetArrayLength() == 1 && arr[0].GetProperty("roleName").GetString() == "BackupDesk")
                    {
                        backupRequestId = arr[0].GetProperty("requestId").GetString();
                        return arr[0].TryGetProperty("expiresAt", out var e) && e.ValueKind == JsonValueKind.String;
                    }
                    return false;
                }, TimeSpan.FromSeconds(8));
                Assert.True(escalated, "Orleans PrimaryDesk gate should escalate to BackupDesk after its 2s SLA.");

                using var decide = await http.PostAsync($"/v1/approvals/{backupRequestId}/decide",
                    new StringContent("""{"approved":true,"principal":"backup@corp","reason":"ok"}""", Encoding.UTF8, "application/json"));
                decide.EnsureSuccessStatusCode();

                var granted = await PollUntilAsync(async () =>
                {
                    using var stateDoc = JsonDocument.Parse(await http.GetStringAsync("/v1/state/Gate/orl-esc-1"));
                    return stateDoc.RootElement.GetProperty("fields").GetProperty("granted").GetBoolean();
                }, TimeSpan.FromSeconds(5));
                Assert.True(granted, "Approving escalated BackupDesk gate should deliver ApprovalGranted to Orleans Gate actor.");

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
            ApprovalModeOverride = "deferred",
            ClusterMode = "orleans",
            OrleansUseLocalhost = true,
            OrleansSiloPort = FreePort(),
            OrleansGatewayPort = FreePort()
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
            ApprovalModeOverride = "deferred"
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

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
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
