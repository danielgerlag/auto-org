using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Server;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;

namespace AutoOrg.Tests;

public sealed class RoleTaskTests
{
    [Fact]
    public void AssignmentCannotReuseTheActorKeyAsAResponseField()
    {
        var spec = AorgParser.Parse("""
            org Review
              msg Start(id: Id)
              role Lead sla 1h timeout expire
              task Check(id: Id) { prompt "Review" response { id: Str } }
              actor Reviewer[id: Id] {
                on m: Start from Client { assign Check(m.id) -> Lead }
              }
            """);
        Assert.Contains(StaticAnalyzer.Analyze(spec), d => d.Code == "AORG030" && d.Message.Contains("actor key 'id'"));
    }

    [Fact]
    public void ResponseHandlerCannotReuseMetadataAsItsActorKeyEvenWithoutAnAssignment()
    {
        var spec = AorgParser.Parse("""
            org Review
              role Lead sla 1h timeout expire
              approval Check() { prompt "Review" }
              actor Reviewer[principal: Id] {
                state { stable: Bool = true }
                on r: Check from Lead { stable = true }
              }
              verify V { invariant Stable: forall a in Reviewer: a.stable }
            """);
        var obligation = Assert.Single(InductiveInvariantProver.Prove(spec).Obligations);
        Assert.Equal("binding", obligation.Kind);
        Assert.Contains("AORG030", obligation.Detail);
        Assert.Contains("actor key 'principal'", obligation.Detail);
    }

    [Theory]
    [InlineData("Bool", "false", false)]
    [InlineData("Int", "2147483647", int.MaxValue)]
    [InlineData("Float", "2.5", 2.5)]
    [InlineData("Int", "__singleton__", "__singleton__")]
    [InlineData("Str", "007", "007")]
    public void RoleTaskCodecsRestoreKeysWithoutChangingTheAddress(string type, string address, object expected)
    {
        var spec = AorgParser.Parse($"org Review actor Reviewer[key: {type}] {{ state {{ count: Int = 0 }} }}");
        var actor = Assert.Single(spec.Actors);
        var response = RoleTaskCodec.MaterializeResponsePayload(actor, address, "Lead", "reviewer", "digest",
            new Dictionary<string, object?> { ["approved"] = true });
        var timeout = RoleTaskCodec.MaterializeTimeoutPayload(actor, address, "Lead", "Check", "digest");
        foreach (var payload in new[] { response, timeout })
        {
            Assert.Equal(expected, payload["key"]);
            Assert.Equal(address, OrgStepKernel.ResolveEntityKey(actor, payload));
        }
    }

    [Fact]
    public void ResponseFieldsCannotOverwriteEnvelopeRouting()
    {
        var actor = Assert.Single(AorgParser.Parse("org Review actor Reviewer[id: Id] { state { count: Int = 0 } }").Actors);
        var payload = RoleTaskCodec.MaterializeResponsePayload(actor, "K", "Lead", "reviewer", "digest",
            new Dictionary<string, object?> { ["id"] = "L", ["role"] = "Other", ["principal"] = "x", ["hash"] = "y", ["note"] = "ok" });
        Assert.Equal("K", payload["id"]);
        Assert.Equal(("Lead", "reviewer", "digest", "ok"), ((string)payload["role"]!, (string)payload["principal"]!, (string)payload["hash"]!, (string)payload["note"]!));
        Assert.Equal("K", OrgStepKernel.ResolveEntityKey(actor, payload));
    }

    [Fact]
    public void KernelNormalizesPersistedRoleTaskKeysBeforeEvaluation()
    {
        var spec = AorgParser.Parse("""
            org Review
              role Lead sla 1h timeout expire
              approval Check(key: Int) { prompt "Review" }
              actor Reviewer[key: Int] {
                state { recorded: Int = 0 }
                on r: Check from Lead { recorded = r.key }
                on timeout t: Check { recorded = t.key }
              }
            """);
        var actor = Assert.Single(spec.Actors);
        var kernel = new OrgStepKernel(spec);
        foreach (var (sender, message) in new[] { ("Lead", "Check"), (OrgStepKernel.RoleTaskTimeoutSender, OrgStepKernel.RoleTaskTimeoutMsgType("Check")) })
        {
            var env = new OrgEnvelope("envelope", "correlation", sender, actor.Name, message,
                new Dictionary<string, object?> { ["key"] = "7" });
            var committed = Assert.IsType<Committed>(kernel.BeginTurn(actor, "7", ActorInstanceState.CreateInitial(actor), env).Advance());
            Assert.Equal(7, Assert.IsType<int>(committed.NewState.Fields["recorded"]));
        }
        Assert.Contains(InductionFragment.OutsideReasons(spec), reason => reason.Contains("Int key in role-task deliveries"));
    }

    private const string MultipleChoiceSpec = """
        org IncidentRouter version "1.0.0"
          enum Mitigation { Rollback, Failover, Monitor }

          msg AlertRaised(inc_id: Id, service: Str, severity: Int)
          msg MitigationDone(inc_id: Id, choice: Str)

          role OnCall sla 15m timeout escalate(SreLead)
          role SreLead sla 30m timeout expire

          task PickMitigation(inc_id: Id, service: Str, severity: Int) {
            prompt "Select the mitigation strategy for this incident"
            response {
              strategy: Mitigation
              optional note: Str = ""
            }
            authorizes when strategy == Rollback || strategy == Failover
          }

          irreversible tool ClusterOps {
            execute_action(inc_id: Id, action: Str) -> Str
          }

          actor IncidentActor[inc_id: Id] {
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
              assign PickMitigation(inc_id, a.service, a.severity) -> {OnCall} for ClusterOps.execute_action(inc_id, "Rollback")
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
              max_mailboxes: 4
              max_agent_steps: 0
            }
            input MonitorSys: AlertRaised -> IncidentActor

            effect ClusterOps.execute_action from IncidentActor { invariant RollbackRequiresOnCallOrEscalation: approved_by(OnCall) }

            invariant NeverBothResolvedAndTimedOut:
              forall i in IncidentActor: !(i.resolved && i.timed_out)
          }
        """;

    private const string OpenEndedStructuredSpec = """
        org ProductIntake version "1.0.0"
          msg FeatureIdea(idea_id: Id, summary: Str)
          msg PlanRecorded(idea_id: Id, scope: Str, target_quarter: Int)

          role ProductOwner sla 24h timeout expire

          task ClarifyRequirements(idea_id: Id, summary: Str) {
            prompt "Provide scope details and target quarter"
            response {
              scope_answer: Str
              optional target_quarter: Int = 2
              optional notes: Str = "none"
            }
          }

          actor IntakeActor[idea_id: Id] {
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
            org MultiAssign version "1.0.0"
              msg Start(id: Id)
              role Reviewer sla 1h timeout expire
              task Check(id: Id) {
                prompt "Check item"
                response { ok: Bool }
              }
              actor Counter[id: Id] {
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
                bounds { Id: {"K1"} max_mailboxes: 4 max_agent_steps: 0 }
                input Client: Start -> Counter
                invariant AtMostOne:
                  forall c in Counter: c.count <= 1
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

    private const string AgentRoleQuestionSpec = """
        org AgentRoleQuestionFlow version "1.0.0"
          msg StartTask(session_id: Id, topic: Str)
          msg AskRole(session_id: Id, question: Str)
          msg RoleAnswer(session_id: Id, answer: Str)
          msg TaskCompleted(session_id: Id, topic: Str, final_answer: Str)

          role SubjectExpert sla 1h timeout expire

          task AnswerQuestion(session_id: Id, question: Str) {
            prompt "Answer the agent's clarifying question"
            response {
              answer: Str
            }
          }

          agent ResearchAgent[session_id] {
            model "m" turns 4
            receives StartTask, RoleAnswer
            emits AskRole -> Coordinator, TaskCompleted -> Coordinator
            escalates SubjectExpert
            "Ask SubjectExpert a clarifying question via Coordinator, then complete the task using their answer."
          }

          actor Coordinator[session_id: Id] {
            state {
              asked: Bool = false
              answered: Bool = false
              completed: Bool = false
              topic: Str = ""
              last_question: Str = ""
              last_answer: Str = ""
              final_answer: Str = ""
            }

            on s: StartTask from User {
              require !asked
              topic = s.topic
              emit StartTask(session_id, s.topic) -> ResearchAgent
            }

            on q: AskRole from ResearchAgent {
              require !asked
              asked = true
              last_question = q.question
              assign AnswerQuestion(session_id, q.question) -> {SubjectExpert}
            }

            on r: AnswerQuestion from SubjectExpert {
              require asked && !answered
              answered = true
              last_answer = r.answer
              emit RoleAnswer(session_id, r.answer) -> ResearchAgent
            }

            on c: TaskCompleted from ResearchAgent {
              require answered && !completed
              completed = true
              final_answer = c.final_answer
              emit TaskCompleted(session_id, topic, c.final_answer) -> External
            }
          }
        """;

    /// <summary>
    /// Deterministic IChatClient that asks a clarifying question on StartTask, then on RoleAnswer
    /// reconstructs the original topic strictly from its resumed session history to prove the
    /// response routed back to the right agent session.
    /// </summary>
    private sealed class QuestionAskingSessionChatClient : IChatClient
    {
        public List<(string SessionId, int MessageCount, string Transcript)> Turn2Observations { get; } = [];

        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            // After our tool call returns its FunctionResultContent, finish the turn cleanly.
            if (list[^1].Contents.OfType<FunctionResultContent>().Any())
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));

            string? rememberedTopic = null;
            string? sessionId = null;
            string? roleAnswer = null;

            foreach (var msg in list.Where(m => m.Role == ChatRole.User))
            {
                var text = msg.Text ?? "";
                var jsonStart = text.IndexOf('{');
                if (jsonStart < 0) continue;
                var jsonEnd = text.LastIndexOf('}');
                if (jsonEnd <= jsonStart) continue;

                using var doc = JsonDocument.Parse(text[jsonStart..(jsonEnd + 1)]);
                var root = doc.RootElement;
                if (root.TryGetProperty("session_id", out var sid))
                    sessionId = sid.GetString();
                if (root.TryGetProperty("topic", out var topicProp))
                    rememberedTopic = topicProp.GetString();
                if (root.TryGetProperty("answer", out var ansProp))
                    roleAnswer = ansProp.GetString();
            }

            if (roleAnswer is null)
            {
                var call = new FunctionCallContent(
                    $"ask_{sessionId}",
                    "emit_AskRole_to_Coordinator",
                    new Dictionary<string, object?>
                    {
                        ["session_id"] = sessionId,
                        ["question"] = $"Which region first for {rememberedTopic}?"
                    });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])));
            }

            var transcript = string.Join("\n", list.Select(m => m.Text ?? ""));
            Turn2Observations.Add((sessionId ?? "", list.Count, transcript));

            // RoleAnswer intentionally omits `topic`; this only succeeds if the prior session was resumed.
            Assert.False(string.IsNullOrEmpty(rememberedTopic), $"Session '{sessionId}' lost Turn 1 topic from history.");
            var completeCall = new FunctionCallContent(
                $"done_{sessionId}",
                "emit_TaskCompleted_to_Coordinator",
                new Dictionary<string, object?>
                {
                    ["session_id"] = sessionId,
                    ["topic"] = rememberedTopic,
                    ["final_answer"] = $"{rememberedTopic}:{roleAnswer}"
                });
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [completeCall])));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
                yield return update;
        }
    }

    [Fact]
    public async Task AgentAsksRoleQuestion_ResponseRoutesBackToCorrectAgentSession_EndToEnd()
    {
        var spec = AorgParser.Parse(AgentRoleQuestionSpec);
        Assert.DoesNotContain(StaticAnalyzer.Analyze(spec), d => d.Severity == "Error");

        var bundle = OrgBundle.Build(spec, AgentRoleQuestionSpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var cfg = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["m"] = new("fake") },
            new Dictionary<string, DecisionTierBinding>());

        var store = new InMemoryDeferredRoleTaskStore();
        var inbox = new DeferredRoleTaskInbox(store, spec.Name, roles: spec.Roles);
        var client = new QuestionAskingSessionChatClient();

        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [], inbox);
        engine.RegisterExternalAgent("ResearchAgent", shell =>
            new ChatClientAgent(client, instructions: shell.CompiledInstructions, name: shell.AgentName, tools: shell.BoundTools));

        // 1. Start two concurrent sessions; each agent asks SubjectExpert a clarifying question and parks.
        await engine.SubmitExternalAsync("corr-s1", "User", "Coordinator", "StartTask",
            new Dictionary<string, object?> { ["session_id"] = "S1", ["topic"] = "eu-rollout" });
        await engine.SubmitExternalAsync("corr-s2", "User", "Coordinator", "StartTask",
            new Dictionary<string, object?> { ["session_id"] = "S2", ["topic"] = "apac-rollout" });

        var pending = await inbox.ListAsync();
        Assert.Equal(2, pending.Count);
        var taskS1 = Assert.Single(pending, p => p.ActorKey == "S1");
        var taskS2 = Assert.Single(pending, p => p.ActorKey == "S2");
        Assert.Equal("Which region first for eu-rollout?", taskS1.ContextArgs["question"]);
        Assert.Equal("Which region first for apac-rollout?", taskS2.ContextArgs["question"]);

        var threadKeys = engine.Threads.ListThreadKeys("ResearchAgent");
        Assert.Contains("S1", threadKeys);
        Assert.Contains("S2", threadKeys);

        // 2. Answer S2 FIRST (out of order), then S1, routing each role response back through the engine.
        var security = new ServerSecurityPolicy(null);
        security.UseListenerBind("127.0.0.1");
        Task DeliverToEngine(DeferredRoleTaskRecord record, string envelopeId, Dictionary<string, object?> payload, CancellationToken ct) =>
            engine.SubmitExternalAsync(record.CorrelationId, record.RoleName, record.ActorName, record.TaskName, payload, envelopeId, ct);

        var resS2 = await inbox.RespondAsync(
            spec, DeliverToEngine, taskS2.TaskId,
            new Dictionary<string, object?> { ["answer"] = "Japan" },
            "expert@corp.test", "APAC launch order", "", 0, null, security, new DefaultHttpContext(), "127.0.0.1", CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(resS2).StatusCode ?? StatusCodes.Status200OK);

        var resS1 = await inbox.RespondAsync(
            spec, DeliverToEngine, taskS1.TaskId,
            new Dictionary<string, object?> { ["answer"] = "Germany" },
            "expert@corp.test", "EU launch order", "", 0, null, security, new DefaultHttpContext(), "127.0.0.1", CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(resS1).StatusCode ?? StatusCodes.Status200OK);

        // 3. Verify each session resumed with its own prior turn context and zero cross-session leakage.
        Assert.Equal(2, client.Turn2Observations.Count);
        Assert.Equal("S2", client.Turn2Observations[0].SessionId);
        Assert.Equal("S1", client.Turn2Observations[1].SessionId);

        var s2Obs = client.Turn2Observations[0];
        Assert.Contains("apac-rollout", s2Obs.Transcript);
        Assert.Contains("Japan", s2Obs.Transcript);
        Assert.DoesNotContain("eu-rollout", s2Obs.Transcript);
        Assert.DoesNotContain("Germany", s2Obs.Transcript);

        var s1Obs = client.Turn2Observations[1];
        Assert.Contains("eu-rollout", s1Obs.Transcript);
        Assert.Contains("Germany", s1Obs.Transcript);
        Assert.DoesNotContain("apac-rollout", s1Obs.Transcript);
        Assert.DoesNotContain("Japan", s1Obs.Transcript);

        // 4. Verify final actor state and external outputs for both sessions.
        var stateS1 = engine.GetActorState("Coordinator", "S1")!;
        Assert.Equal(true, stateS1["completed"]);
        Assert.Equal("eu-rollout:Germany", stateS1["final_answer"]);

        var stateS2 = engine.GetActorState("Coordinator", "S2")!;
        Assert.Equal(true, stateS2["completed"]);
        Assert.Equal("apac-rollout:Japan", stateS2["final_answer"]);

        var outputs = engine.GetExternalOutputs();
        Assert.Equal(2, outputs.Count);
        var outS1 = Assert.Single(outputs, o => Equals(o.Payload["session_id"], "S1"));
        Assert.Equal("eu-rollout:Germany", outS1.Payload["final_answer"]);
        var outS2 = Assert.Single(outputs, o => Equals(o.Payload["session_id"], "S2"));
        Assert.Equal("apac-rollout:Japan", outS2.Payload["final_answer"]);

        Assert.Empty(await inbox.ListAsync());
        Assert.Empty(engine.Escalations);
    }
}
