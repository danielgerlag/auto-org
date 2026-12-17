using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Server;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public sealed class RoleTaskTests
{
    private const string MultipleChoiceSpec = """
        org IncidentRouter version "1.0.0" {
          enum Mitigation { Rollback, Failover, Monitor }

          msg AlertRaised(inc_id: Id, service: Str, severity: Int)
          msg MitigationDone(inc_id: Id, choice: Str)

          role OnCall { sla: 15m on_timeout -> escalate(SreLead) }
          role SreLead { sla: 30m on_timeout -> expire }

          role_task PickMitigation(inc_id: Id, service: Str, severity: Int) {
            prompt: "Select the mitigation strategy for this incident"
            response {
              strategy: Mitigation
              optional note: Str = ""
            }
            authorizes when strategy == Rollback || strategy == Failover
          }

          tool ClusterOps {
            effect: external_irreversible
            op execute_action(inc_id: Id, action: Str) -> Str
          }

          actor IncidentActor keyed_by(inc_id: Id) {
            state {
              assigned: Bool = false
              resolved: Bool = false
              timed_out: Bool = false
              chosen: Str = ""
              approvals: Set<Role> = {}
            }

            on a: AlertRaised from MonitorSys {
              require !assigned
              assigned = true
              assign PickMitigation(inc_id, a.service, a.severity) -> {OnCall} on_hash effect_hash("ClusterOps.execute_action", inc_id, "Rollback")
            }

            on r: PickMitigation from OnCall | SreLead {
              require assigned && !resolved && !timed_out
              resolved = true
              if r.strategy == Rollback {
                chosen = "Rollback"
                approvals += r.role
                call ClusterOps.execute_action(inc_id, "Rollback")
                emit MitigationDone(inc_id, "Rollback") -> External
              } else if r.strategy == Failover {
                chosen = "Failover"
                approvals += r.role
                emit MitigationDone(inc_id, "Failover") -> External
              } else {
                chosen = "Monitor"
                emit MitigationDone(inc_id, "Monitor") -> External
              }
            }

            on timeout t: PickMitigation {
              require assigned && !resolved && !timed_out
              timed_out = true
              chosen = "Expired"
              emit MitigationDone(inc_id, "Expired") -> External
            }
          }

          verify RouterProofs {
            bounds {
              Id: {"INC-1"}
              severity: {1}
              MaxMailboxes: {4}
              MaxAgentSteps: {0}
            }
            world_emit MonitorSys : AlertRaised -> IncidentActor

            effect RollbackRequiresOnCallOrEscalation:
              always on ClusterOps.execute_action(inc_id, action) from IncidentActor:
                approved_by(OnCall, inc_id, action)

            invariant NeverBothResolvedAndTimedOut:
              always forall i in IncidentActor: !(i.resolved && i.timed_out)
          }
        }
        """;

    private const string OpenEndedStructuredSpec = """
        org ProductIntake version "1.0.0" {
          msg FeatureIdea(idea_id: Id, summary: Str)
          msg PlanRecorded(idea_id: Id, scope: Str, target_quarter: Int)

          role ProductOwner { sla: 24h on_timeout -> expire }

          role_task ClarifyRequirements(idea_id: Id, summary: Str) {
            prompt: "Provide scope details and target quarter"
            response {
              scope_answer: Str
              optional target_quarter: Int = 2
              optional notes: Str = "none"
            }
          }

          actor IntakeActor keyed_by(idea_id: Id) {
            state {
              asked: Bool = false
              completed: Bool = false
              scope: Str = ""
              quarter: Int = 0
              notes: Str = ""
            }

            on f: FeatureIdea from User {
              require !asked
              asked = true
              assign ClarifyRequirements(idea_id, f.summary) -> {ProductOwner}
            }

            on r: ClarifyRequirements from ProductOwner {
              require asked && !completed
              completed = true
              scope = r.scope_answer
              quarter = r.target_quarter
              notes = r.notes
              emit PlanRecorded(idea_id, r.scope_answer, r.target_quarter) -> External
            }
          }
        }
        """;

    private sealed class ScriptedRoleTaskHandler(Func<RoleTaskRequest, RoleTaskResponse> respond) : IRoleTaskHandler
    {
        public RoleTaskRequest? LastRequest { get; private set; }
        public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            return Task.FromResult(respond(request));
        }
    }

    private sealed class StubClusterOps : IOrgToolAdapter
    {
        public string ToolName => "ClusterOps";
        public List<(string IncId, string Action)> Calls { get; } = [];
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            Calls.Add((args["inc_id"]?.ToString() ?? "", args["action"]?.ToString() ?? ""));
            return Task.FromResult<object?>("ok");
        }
    }

    [Fact]
    public void MultipleChoiceRoleTask_Parses_VerifiesEffectContractAcrossEscalation_AndEmitsTla()
    {
        var spec = AorgParser.Parse(MultipleChoiceSpec);
        Assert.DoesNotContain(StaticAnalyzer.Analyze(spec), d => d.Severity == "Error");

        var task = Assert.Single(spec.RoleTaskDecls);
        Assert.Equal("PickMitigation", task.Name);
        Assert.Equal(2, task.ResponseFields.Count);
        Assert.NotNull(task.AuthorizesWhen);

        var schema = RoleTaskCodec.BuildSchema(spec, task);
        Assert.Equal(["Rollback", "Failover", "Monitor"], schema.ResponseFields[0].Options);
        Assert.True(schema.ResponseFields[1].Optional);
        Assert.Equal("", schema.ResponseFields[1].DefaultValue);

        var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(proof.Passed, $"Expected proof to pass: {proof.ViolatedProperty} {proof.FailureKind}");

        var noEffectVerify = spec.Verifications[0] with { Effects = [] };
        var tla = TlaEmitter.EmitTlaModule(spec with { Verifications = [noEffectVerify] }, noEffectVerify);
        Assert.Contains("Role_Task_Step", tla);
        Assert.Contains("PickMitigation", tla);
    }

    [Fact]
    public void MultipleChoiceRoleTask_RejectsUnauthorizedOptionCallingApprovedByTool()
    {
        // Calling ClusterOps.execute_action on Monitor (which does NOT satisfy `authorizes when`) must be caught by BFS.
        var badSpec = MultipleChoiceSpec.Replace(
            "chosen = \"Monitor\"",
            "chosen = \"Monitor\"\n        call ClusterOps.execute_action(inc_id, \"Rollback\")");
        Assert.NotEqual(MultipleChoiceSpec, badSpec);

        var spec = AorgParser.Parse(badSpec);
        var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(proof.Passed);
        Assert.Equal("RollbackRequiresOnCallOrEscalation", proof.ViolatedProperty);
    }

    [Fact]
    public async Task MultipleChoiceRoleTask_ExecutesEndToEnd_IncludingTimeoutHandler()
    {
        var spec = AorgParser.Parse(MultipleChoiceSpec);
        var bundle = OrgBundle.Build(spec, MultipleChoiceSpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        var ops = new StubClusterOps();

        // 1) Valid Rollback response executes irreversible ClusterOps.execute_action
        var rollbackHandler = new ScriptedRoleTaskHandler(_ => new RoleTaskResponse(
            new Dictionary<string, object?> { ["strategy"] = "Rollback" },
            "sre@corp.test",
            Reason: "Rolling back canary"));
        await using (var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [ops], rollbackHandler))
        {
            await engine.SubmitExternalAsync("INC-1", "MonitorSys", "IncidentActor", "AlertRaised",
                new Dictionary<string, object?> { ["inc_id"] = "INC-1", ["service"] = "payments", ["severity"] = 1 });

            Assert.NotNull(rollbackHandler.LastRequest);
            Assert.Equal("PickMitigation", rollbackHandler.LastRequest!.TaskName);
            Assert.Equal("payments", rollbackHandler.LastRequest.ContextArgs["service"]);
            Assert.Equal("Rollback", engine.GetActorState("IncidentActor", "INC-1")!["chosen"]);
            Assert.Single(ops.Calls, c => c.IncId == "INC-1" && c.Action == "Rollback");
        }

        // 2) TimedOut response dispatches `on timeout t: PickMitigation`
        var timeoutHandler = new ScriptedRoleTaskHandler(_ => new RoleTaskResponse(
            new Dictionary<string, object?>(),
            "sla-timeout",
            TimedOut: true,
            Reason: "SLA expired") { ResolvedRole = "SreLead" });
        await using (var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [ops], timeoutHandler))
        {
            await engine.SubmitExternalAsync("INC-2", "MonitorSys", "IncidentActor", "AlertRaised",
                new Dictionary<string, object?> { ["inc_id"] = "INC-2", ["service"] = "payments", ["severity"] = 2 });

            var state = engine.GetActorState("IncidentActor", "INC-2")!;
            Assert.Equal(true, state["timed_out"]);
            Assert.Equal("Expired", state["chosen"]);
        }
    }

    [Fact]
    public async Task OpenEndedStructuredRoleTask_AppliesOptionalDefaults_AndValidatesRequiredFields()
    {
        var spec = AorgParser.Parse(OpenEndedStructuredSpec);
        var task = Assert.Single(spec.RoleTaskDecls);

        // Missing required `scope_answer` fails validation
        Assert.False(RoleTaskCodec.TryValidateResponse(spec, task, new Dictionary<string, object?>(), out _, out var missingErr));
        Assert.Contains("scope_answer", missingErr);

        // Valid open-ended text omits optional fields -> defaults applied
        Assert.True(RoleTaskCodec.TryValidateResponse(
            spec, task,
            new Dictionary<string, object?> { ["scope_answer"] = "Launch EU region first with feature flag" },
            out var normalized, out var err), err);
        Assert.Equal("Launch EU region first with feature flag", normalized["scope_answer"]);
        Assert.Equal(2, normalized["target_quarter"]);
        Assert.Equal("none", normalized["notes"]);

        // Execute end-to-end through OrgFabricEngine
        var bundle = OrgBundle.Build(spec, OpenEndedStructuredSpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        var handler = new ScriptedRoleTaskHandler(_ => new RoleTaskResponse(
            new Dictionary<string, object?> { ["scope_answer"] = "Launch EU region first with feature flag" },
            "pm@corp.test"));
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [], handler);
        await engine.SubmitExternalAsync("IDEA-7", "User", "IntakeActor", "FeatureIdea",
            new Dictionary<string, object?> { ["idea_id"] = "IDEA-7", ["summary"] = "EU rollout" });

        var state = engine.GetActorState("IntakeActor", "IDEA-7")!;
        Assert.Equal(true, state["completed"]);
        Assert.Equal("Launch EU region first with feature flag", state["scope"]);
        Assert.Equal(2, state["quarter"]);
        Assert.Equal("none", state["notes"]);
    }

    [Fact]
    public void SignedRoleTaskVerifier_BindsCanonicalResponseSha256_AndRejectsTampering()
    {
        var spec = AorgParser.Parse(MultipleChoiceSpec);
        var task = spec.RoleTaskDecls[0];

        var r1 = new Dictionary<string, object?> { ["strategy"] = "Failover", ["note"] = "region-b" };
        var r2 = new Dictionary<string, object?> { ["note"] = "region-b", ["strategy"] = "Failover" };
        var sha1 = RoleTaskCodec.ComputeResponseSha256(task, r1);
        var sha2 = RoleTaskCodec.ComputeResponseSha256(task, r2);
        Assert.Equal(sha1, sha2);

        var verifier = new SignedRoleTaskVerifier("IncidentRouter", "super-secret");
        var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var sig = verifier.Sign("INC-9", "IncidentActor", "INC-9", "OnCall", "PickMitigation", "h9", "rt_9", "sre@corp.test", sha1, exp);

        var signed = new SignedRoleTaskResponse("INC-9", "IncidentActor", "INC-9", "OnCall", "PickMitigation", "h9", "rt_9", "sre@corp.test", r1, sha1, exp, sig, "ok");
        Assert.True(verifier.TryVerify(signed, out var err), err);

        // Tampering the response choice invalidates the response SHA-256 / signature
        var tamperedBody = new Dictionary<string, object?> { ["strategy"] = "Rollback", ["note"] = "region-b" };
        var tamperedSha = RoleTaskCodec.ComputeResponseSha256(task, tamperedBody);
        Assert.NotEqual(sha1, tamperedSha);
        Assert.False(verifier.TryVerify(signed with { Response = tamperedBody, ResponseSha256 = tamperedSha }, out _));
    }

    [Fact]
    public void ModelChecker_PreservesUnboundRoleTaskMultiplicity_RefutesCountLeOne()
    {
        const string multiAssignSpec = """
            org MultiAssign version "1.0.0" {
              msg Start(id: Id)
              role Reviewer { sla: 1h on_timeout -> expire }
              role_task Check(id: Id) {
                prompt: "Check item"
                response { ok: Bool }
              }
              actor Counter keyed_by(id: Id) {
                state { count: Int = 0 }
                on s: Start from Client {
                  assign Check(id) -> {Reviewer}
                  assign Check(id) -> {Reviewer}
                }
                on c: Check from Reviewer {
                  count = count + 1
                }
              }
              verify MultiplicityCheck {
                bounds { Id: {"K1"} MaxMailboxes: {4} MaxAgentSteps: {0} }
                world_emit Client : Start -> Counter
                invariant AtMostOne:
                  always forall c in Counter: c.count <= 1
              }
            }
            """;
        var spec = AorgParser.Parse(multiAssignSpec);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(report.Passed);
        Assert.Equal("AtMostOne", report.ViolatedProperty);

        var tla = TlaEmitter.EmitTlaModule(spec, spec.Verifications[0]);
        Assert.Contains("roleTasks = EmptyBag", tla);
        Assert.Contains("DOMAIN roleTasks", tla);
    }

    [Fact]
    public async Task WebhookRoleTaskBroker_FailsClosed_WithoutSpecSchema()
    {
        var verifier = new SignedRoleTaskVerifier("MultiOrg", "secret-key");
        using var broker = new WebhookRoleTaskBroker(verifier, timeout: TimeSpan.FromSeconds(5));
        var req = new RoleTaskRequest("C1", "Gate", "Reviewer", "Approve", "h1", new Dictionary<string, object?>(), null, "K1", "id", "eff-1");
        var waitTask = broker.AssignRoleTaskAsync(req);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (broker.ListPending().Count == 0 && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(10);
        var pending = Assert.Single(broker.ListPending());

        var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var body = new Dictionary<string, object?> { ["approved"] = true };
        var fakeSha = new string('a', 64);
        var sig = verifier.Sign("C1", "Gate", "K1", "Reviewer", "Approve", "h1", pending.GateId, "rev@corp", fakeSha, exp);
        var accepted = broker.TrySubmitSignedResponse(
            new SignedRoleTaskResponse("C1", "Gate", "K1", "Reviewer", "Approve", "h1", pending.GateId, "rev@corp", body, fakeSha, exp, sig, "ok"),
            out var err, out var conflict);
        Assert.False(accepted);
        Assert.False(conflict);
        Assert.Contains("unavailable", err, StringComparison.OrdinalIgnoreCase);

        // Cancel wait cleanly by letting timeout expire or checking still pending
        Assert.Single(broker.ListPending());
        _ = waitTask;
    }

    [Fact]
    public async Task DeferredRoleTaskInbox_RetriesTimeoutDelivery_WhenCallbackFails()
    {
        var store = new InMemoryDeferredRoleTaskStore();
        var roles = new[] { new RoleDecl("Reviewer", "expire", null, "10ms") };
        var inbox = new DeferredRoleTaskInbox(store, "TimeoutRetryOrg", roles: roles);

        int attempts = 0;
        inbox.OnTimeoutAsync = (ev, ct) =>
        {
            attempts++;
            if (attempts == 1) throw new InvalidOperationException("transient storage outage");
            return Task.CompletedTask;
        };

        await inbox.AssignRoleTaskAsync(new RoleTaskRequest(
            "C-RT", "Gate", "Reviewer", "Approve", "h1", new Dictionary<string, object?>(), null, "K1", "id", "eff-rt"));
        await Task.Delay(30);

        // First sweep fails delivery -> row MUST remain in store and claim must be released.
        await Assert.ThrowsAsync<InvalidOperationException>(() => inbox.SweepExpiredAsync());
        var remaining = await store.ListAsync("TimeoutRetryOrg", CancellationToken.None);
        var row = Assert.Single(remaining);
        Assert.False(row.Resolving);

        // Second sweep succeeds -> row is removed only after delivery succeeds.
        var resolved = await inbox.SweepExpiredAsync();
        Assert.Single(resolved);
        Assert.Equal(2, attempts);
        Assert.Empty(await store.ListAsync("TimeoutRetryOrg", CancellationToken.None));
    }
}
