using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using AutoOrg.Visualizer;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public class AutoOrgTests
{
    [Fact]
    public void StaticAnalyzer_DetectsIncompleteAndOverlappingUniqueDecisionTables()
    {
        const string src = """
            org TestOrg
              enum Tier { Free, Pro, Enterprise }
              decision BadUnique(t: Tier) -> Str unique {
                t == Free => "A"
                t in {Free, Pro} => "B"
              }
            """;

        var spec = AorgParser.Parse(src);
        var diags = StaticAnalyzer.Analyze(spec);
        Assert.Contains(diags, d => d.Code is "AORG010" or "AORG011");
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("(read)", true)]
    [InlineData("(propose)", false)]
    public void StaticAnalyzer_EnforcesPolicyToolFirewallAndTaintIsolation(string attenuation, bool canRead)
    {
        var src = $$"""
            org TaintOrg
              msg OutMsg(text: Str)
              irreversible tool WireTool { send() }
              memory Vault: kv Restricted
              group VaultGroup { Vault: read | propose }
              role Admin sla 1h timeout expire

              agent LeakyAgent {
                model "fast" turns 2
                memory VaultGroup{{attenuation}}
                tools WireTool
                receives OutMsg
                emits OutMsg -> External
                escalates Admin
                "test"
              }

              policy Controls {
                deny agent(*) -> tool(WireTool)
                deny classification(Restricted) ~> external
              }
            """;

        var spec = AorgParser.Parse(src);
        var diags = StaticAnalyzer.Analyze(spec);
        Assert.Contains(diags, d => d.Code == "AORG001"); // Tool firewall violation
        Assert.Equal(canRead, diags.Any(d => d.Code == "AORG003"));
    }

    [Theory]
    [InlineData("call Ghost.fire(id)", "AORG016", "undeclared tool 'Ghost'")]
    [InlineData("call Bank.missing()", "AORG013", "undeclared op 'missing'")]
    [InlineData("call Bank.ping(id, 7)", "AORG014", "expected 0")]
    [InlineData("emit Nope(id) -> External", "AORG035", "undeclared message 'Nope'")]
    [InlineData("emit Out(id) -> External", "AORG035", "expected 2")]
    [InlineData("emit Out(id, 1) -> External, Nowhere", "AORG035", "undeclared target 'Nowhere'")]
    [InlineData("append Missing(\"entry\")", "AORG036", "undeclared memory 'Missing'")]
    [InlineData("curate Missing(\"entry\")", "AORG036", "undeclared memory 'Missing'")]
    [InlineData("escalate Nobody reason \"why\"", "AORG032", "undeclared role 'Nobody'")]
    public void StaticAnalyzer_ValidatesUnreachableHandlerStatements(string statement, string code, string detail)
    {
        var spec = AorgParser.Parse($$"""
            org Checks
            msg Ask(id: Id)
            msg Out(id: Id, n: Int)
            irreversible tool Bank { ping() -> Str }
            actor X[id: Id] {
              on a: Ask from Client {
                if false {
                  {{statement}}
                }
              }
            }
            """);
        var error = Assert.Single(StaticAnalyzer.Analyze(spec), d => d.Severity == "ERROR");
        Assert.Equal(code, error.Code);
        Assert.Contains(detail, error.Message);
        Assert.Equal(8, error.Location?.Line);
        Assert.False(ProofCertifier.Certify(spec).Passed);
    }

    [Theory]
    [InlineData("actor", "actor X {}")]
    [InlineData("role", "role X sla 1h timeout expire")]
    [InlineData("memory", "memory X: kv Internal")]
    [InlineData("group", "group X {}")]
    [InlineData("judge", "judge X() {}")]
    [InlineData("extern", "extern X() -> Str")]
    [InlineData("policy", "policy X {}")]
    [InlineData("budget", "budget X { max_latency_ms: 1 }")]
    public void Parser_ReportsDuplicateDeclarationsAtTheSecondDeclaration(string kind, string declaration)
    {
        var error = Assert.Throws<FormatException>(() => AorgParser.Parse($"org Duplicate\n{declaration}\n{declaration}"));
        Assert.StartsWith($"Line 3: Duplicate {kind} declaration 'X'", error.Message);
    }

    [Fact]
    public void ScopedMemoryBroker_QuarantinesProposeWritesUntilCurated()
    {
        const string src = """
            org MemOrg
              memory Playbook: semantic Internal
              group WorkerGrp { Playbook: read | propose }
              agent AgentA { model "m" turns 1 memory WorkerGrp "Learn." }
            """;

        var spec = AorgParser.Parse(src);
        var broker = new ScopedMemoryBroker(spec);
        var bindings = new[] { new MemoryGroupBinding("WorkerGrp", null) };

        broker.Propose("AgentA", bindings, "Playbook", "Candidate lesson 1");

        // Canonical read MUST NOT see uncurated proposal!
        Assert.Empty(broker.ReadCanonical("AgentA", bindings, "Playbook"));

        // Direct append without grant MUST throw MemoryAccessDeniedException!
        Assert.Throws<MemoryAccessDeniedException>(() =>
            broker.AppendDirect("AgentA", ["WorkerGrp"], "Playbook", "Poison"));

        // After curation, canonical read sees promoted entry
        int promoted = broker.CurateStagedProposals("CuratorRole", "Playbook");
        Assert.Equal(1, promoted);
        Assert.Single(broker.ReadCanonical("AgentA", bindings, "Playbook"));
    }

    [Fact]
    public void ModelChecker_CatchesStaleApprovalTOCTOUBug_AndPassesHardenedSpec()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var exDir = Path.Combine(repoRoot, "examples", "MiniSoftwareFactory");

        var flawed = AorgParser.Parse(File.ReadAllText(Path.Combine(exDir, "flawed-factory.aorg")));
        var flawedRes = OrgModelChecker.Verify(flawed, flawed.Verifications[0]);
        Assert.False(flawedRes.Passed);
        Assert.Equal("HashIntegrityInProd", flawedRes.ViolatedProperty);
        Assert.NotEmpty(flawedRes.CounterexampleTrace!);

        var hardened = AorgParser.Parse(File.ReadAllText(Path.Combine(exDir, "factory.aorg")));
        Assert.DoesNotContain(StaticAnalyzer.Analyze(hardened), d => d.Severity == "ERROR");
        var hardenedRes = OrgModelChecker.Verify(hardened, hardened.Verifications[0], failOnVacuity: true);
        Assert.True(hardenedRes.Passed);
        Assert.Equal(1, hardenedRes.Coverage!.TriggerCounts["NoTaskWedgedSilently"]);
    }

    [Fact]
    public void MiniSoftwareFactory_ScenarioD_ReusesConfiguredBindings()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var source = File.ReadAllText(Path.Combine(repoRoot, "examples", "MiniSoftwareFactory", "maf", "Program.cs"));
        var scenarioStart = source.IndexOf("// --- Scenario D:", StringComparison.Ordinal);
        var summaryStart = source.IndexOf("// --- Summary Rollup ---", StringComparison.Ordinal);

        Assert.True(scenarioStart >= 0);
        Assert.True(summaryStart > scenarioStart);
        var scenarioD = source[scenarioStart..summaryStart];
        Assert.DoesNotContain("fastCoderConfig", scenarioD);
        Assert.DoesNotContain("new ModelTierBinding", scenarioD);
        Assert.Matches(@"ProofPolicy\.DevBfs,\s*config,", scenarioD);
    }

    [Theory]
    [InlineData("aorg.dev.toml", "foundry", "responses", "chat_completions", "DeepSeek-V4-Flash", "native_decisions")]
    [InlineData("aorg.bedrock.toml", "bedrock", "converse", "converse", "deepseek.v3-v1:0", "constrained_token")]
    [InlineData("aorg.vertex.toml", "vertex", "generate_content", "generate_content", "gemini-3.5-flash", "constrained_token")]
    public void MiniSoftwareFactory_BindingsKeepProviderSpecificTierBehaviorInToml(
        string fileName,
        string provider,
        string coderProtocol,
        string reviewerProtocol,
        string reviewerDeployment,
        string judgeMode)
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var exampleDir = Path.Combine(repoRoot, "examples", "MiniSoftwareFactory");
        var spec = AorgParser.Parse(File.ReadAllText(Path.Combine(exampleDir, "factory.aorg")));
        var config = OrgRuntimeConfig.FromBindingsFile(Path.Combine(exampleDir, "bindings", fileName), spec);

        Assert.All(config.ModelTiers.Values, tier => Assert.Equal(provider, tier.Provider));
        Assert.Equal(coderProtocol, config.ModelTiers["coding-frontier"].Protocol);
        Assert.Equal(reviewerProtocol, config.ModelTiers["adversarial-alt-family"].Protocol);
        Assert.Equal(reviewerDeployment, config.ModelTiers["adversarial-alt-family"].Deployment);
        var judge = config.DecisionTiers["fast-judge"];
        Assert.Equal(provider, judge.Provider);
        Assert.Equal(judgeMode, judge.Mode);
    }

    [Fact]
    public void Factory_UnpinnedPatchCanLeaveInitializedTaskWedged()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var source = File.ReadAllText(Path.Combine(repoRoot, "examples", "MiniSoftwareFactory", "factory.aorg"));
        var spec = AorgParser.Parse(source.Replace("Id: {\"T1\"}",
            "Id: {\"T1\"} Keys_MergeGateActor: {\"T1\", \"T2\"} agent_key_pinning: false"));
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.Equal("NoTaskWedgedSilently", report.ViolatedProperty);
        Assert.Equal("MergeGateActor[T1]", report.MonitorViolation!.Instance);
        Assert.Equal("5", report.MonitorViolation.Bindings["trigger step"]);
        Assert.Null(report.LoopStartIndex);
        var trace = report.CounterexampleTrace!;
        Assert.Equal(8, trace.Count);
        Assert.Equal(2, trace.Count(s => s.Event is WorldInputEvent));
        var patch = Assert.IsType<AgentEmitEvent>(trace[^2].Event);
        Assert.Equal("T2", patch.Emitted.Payload["task_id"]);
        Assert.Equal(TurnOutcome.GuardBlocked, Assert.IsType<ActorTurnEvent>(trace[^1].Event).Outcome);
    }

    [Fact]
    public void OrgTopologyBuilder_ExtractsNodesAndCapabilityEdgesGenerically()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var spec = AorgParser.Parse(File.ReadAllText(Path.Combine(repoRoot, "examples", "MiniSoftwareFactory", "factory.aorg")));
        var cfg = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding>
            {
                ["coding-frontier"] = new("gpt-6.2-sol", "responses"),
                ["adversarial-alt-family"] = new("DeepSeek-V4-Flash", "chat_completions")
            },
            new Dictionary<string, DecisionTierBinding>
            {
                ["fast-judge"] = new("gpt-4.1-nano")
            });

        var json = System.Text.Json.JsonSerializer.SerializeToElement(OrgTopologyBuilder.BuildTopology(spec, cfg, null));
        var nodes = json.GetProperty("nodes");
        var edges = json.GetProperty("edges");
        Assert.True(nodes.GetArrayLength() >= 14);
        Assert.True(edges.GetArrayLength() >= 20);
    }

    [Fact]
    public void OrgStepKernel_DeduplicatesAtLeastOnceEnvelopes()
    {
        const string src = """
            org DedupOrg
              msg Retry(task_id: Id)
              role Lead sla 1h timeout expire
              actor CounterActor[task_id: Id] {
                state { count: Int = 0 }
                on r: Retry from Gate {
                  count = count + 1
                }
              }
            """;

        var spec = AorgParser.Parse(src);
        var kernel = new OrgStepKernel(spec);
        var actor = spec.Actors[0];
        var state = ActorInstanceState.CreateInitial(actor);
        var env = new OrgEnvelope("env-fixed-1", "T1", "Gate", "CounterActor", "Retry",
            new Dictionary<string, object?> { ["task_id"] = "T1" });

        // First delivery commits count = 1
        var first = kernel.BeginTurn(actor, "T1", state, env).Advance();
        var committed = Assert.IsType<Committed>(first);
        Assert.Equal(1, committed.NewState.Fields["count"]);

        // Redelivery of the exact same envelope_id is ignored (count stays 1!)
        var duplicate = kernel.BeginTurn(actor, "T1", committed.NewState, env).Advance();
        Assert.IsType<DuplicateEnvelopeIgnored>(duplicate);
    }

    [Fact]
    public void OrgStepKernel_TwoPhaseOutbox_AndEnsuresRollbackBlocksIrreversibleCalls()
    {
        const string src = """
            org TwoPhaseOrg
              msg PayoutReq(tx_id: Id, captured: Int, days_used: Int)
              extern calc_refund(captured: Int, days_used: Int) -> Int ensures result <= captured
              irreversible tool WireApi {
                send_wire(tx_id: Id, amount: Int) -> Str
              }
              actor PayoutActor[tx_id: Id] {
                state { paid: Bool = false refunded: Int = 0 }
                on req: PayoutReq from Client {
                  let amt = extern calc_refund(req.captured, req.days_used)
                  paid = true
                  refunded = amt
                  call WireApi.send_wire(tx_id, amt)
                }
              }
            """;

        var spec = AorgParser.Parse(src);
        Assert.DoesNotContain(StaticAnalyzer.Analyze(spec), d => d.Severity == "ERROR");
        var kernel = new OrgStepKernel(spec);
        var actor = spec.Actors[0];
        var initial = ActorInstanceState.CreateInitial(actor);
        var env = new OrgEnvelope("env-wire-1", "TX1", "Client", "PayoutActor", "PayoutReq",
            new Dictionary<string, object?> { ["tx_id"] = "TX1", ["captured"] = 100, ["days_used"] = 10 });

        // Case 1: Buggy Plane 3 extern returns 150 (> captured 100) -> violates `ensures` -> rolled back, ZERO outbox!
        var badSession = kernel.BeginTurn(actor, "TX1", initial, env);
        var need1 = Assert.IsType<NeedPreCommitEffect>(badSession.Advance());
        Assert.IsType<InvokeExternFnEffect>(need1.Effect);
        var violated = Assert.IsType<ContractViolation>(badSession.Resume(need1.ContinuationId, 150));
        Assert.Equal("ENSURES_VIOLATION", violated.Code);
        Assert.Equal(false, initial.Fields["paid"]); // Original committed state untouched!

        // Case 2: Valid extern returns 80 (<= 100) -> commits state AND emits deterministic idempotency-keyed Outbox!
        var goodSession = kernel.BeginTurn(actor, "TX1", initial, env);
        var need2 = Assert.IsType<NeedPreCommitEffect>(goodSession.Advance());
        var committed = Assert.IsType<Committed>(goodSession.Resume(need2.ContinuationId, 80));
        Assert.Equal(true, committed.NewState.Fields["paid"]);
        Assert.Equal(80, committed.NewState.Fields["refunded"]);
        var irr = Assert.IsType<InvokeIrreversibleToolOutbox>(Assert.Single(committed.Outbox));
        Assert.Equal("TwoPhaseOrg:PayoutActor:TX1:env-wire-1:1", irr.IdempotencyKey);
        Assert.Equal(80, irr.NamedArgs["amount"]);
    }

    [Fact]
    public void StaticAnalyzer_RejectsBindingReturnFromExternalIrreversibleTool()
    {
        const string src = """
            org BadIrrOrg
              msg Go(id: Id)
              irreversible tool WireApi { send_wire(id: Id) -> Str }
              actor PayActor[id: Id] {
                on m: Go from World {
                  let r = call WireApi.send_wire(id)
                }
              }
            """;

        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        Assert.Contains(diags, d => d.Code == "AORG012");
    }

    [Fact]
    public void OrgBundle_VerifiesHashes_AndEnforcesContractHashOnHotSwap()
    {
        const string v1Src = """
            org SwapOrg version "1.0"
              enum Risk { Low, High }
              decision Gate(r: Risk) -> Str unique {
                r == Low  => "Auto"
                r == High => "Human"
              }
            """;
        // Law-only change (different decision output), identical contract surface!
        const string v2LawOnly = """
            org SwapOrg version "1.1"
              enum Risk { Low, High }
              decision Gate(r: Risk) -> Str unique {
                r == Low  => "AutoFast"
                r == High => "Human"
              }
            """;
        // Breaking contract change (added enum value)!
        const string v3ContractBreak = """
            org SwapOrg version "2.0"
              enum Risk { Low, Medium, High }
              decision Gate(r: Risk) -> Str first {
                r == Low => "Auto"
                else     => "Human"
              }
            """;

        var okAttest = new ProofAttestation("dev_bfs", true, 10, 12, ["P1"], "test");
        var b1 = OrgBundle.Build(AorgParser.Parse(v1Src), v1Src, okAttest);
        var b2 = OrgBundle.Build(AorgParser.Parse(v2LawOnly), v2LawOnly, okAttest);
        var b3 = OrgBundle.Build(AorgParser.Parse(v3ContractBreak), v3ContractBreak, okAttest);

        // Tampered hash fails integrity
        var tampered = b1 with { LawSha256 = "0000deadbeef" };
        Assert.Throws<OrgBundleIntegrityException>(() => tampered.VerifyIntegrity(ProofPolicy.DevBfs));

        // StrictFormal rejects dev_bfs attestation
        Assert.Throws<OrgBundleIntegrityException>(() => b1.VerifyIntegrity(ProofPolicy.StrictFormal));

        // Law-only hot-swap succeeds (same contract_sha256, different law_sha256)
        Assert.Equal(b1.ContractSha256, b2.ContractSha256);
        Assert.NotEqual(b1.LawSha256, b2.LawSha256);
        Assert.True(b2.CanHotSwapFrom(b1, ProofPolicy.DevBfs, out _));

        // Contract-breaking hot-swap is rejected!
        Assert.False(b3.CanHotSwapFrom(b1, ProofPolicy.DevBfs, out var reason));
        Assert.Contains("contract_sha256 changed", reason);
    }

    [OrgToolContract("DemoDeployer")]
    public interface IDemoDeployerTool
    {
        [OrgToolOp("deploy")]
        Task<string> DeployAsync(OrgCallContext ctx, string diffHash, CancellationToken ct = default);
    }

    private sealed class FakeDeployer : IDemoDeployerTool
    {
        public string? LastIdempotencyKey { get; private set; }
        public Task<string> DeployAsync(OrgCallContext ctx, string diffHash, CancellationToken ct = default)
        {
            LastIdempotencyKey = ctx.IdempotencyKey;
            return Task.FromResult($"deployed:{diffHash}");
        }
    }

    [Fact]
    public async Task TypedContractBridge_InvokesTypedMethodWithNamedArgsAndIdempotencyKey()
    {
        var impl = new FakeDeployer();
        var adapter = TypedContractBridge.AdaptTool<IDemoDeployerTool>(impl);
        var ctx = new OrgCallContext("TASK-1", "ReleaseActor", IdempotencyKey: "Org:Release:TASK-1:env1:1");
        var res = await adapter.InvokeAsync("deploy", ctx, new Dictionary<string, object?> { ["diff_hash"] = "abc123" });

        Assert.Equal("deployed:abc123", res);
        Assert.Equal("Org:Release:TASK-1:env1:1", impl.LastIdempotencyKey);
    }

    [Fact]
    public void StashUntil_FixesParallelFanOutInitializationRace_InModelCheckerAndKernel()
    {
        // Reproduces the exact parallel fan-out race from Experiment 1:
        // IntakeActor fans out to GateActor AND WorkerActor simultaneously;
        // WorkerActor's WorkDone can race ahead of IntakeActor's Init!
        // With `stash_until initialized`, BOTH OrgModelChecker AND OrgStepKernel resolve it cleanly!
        const string src = """
            org StashRaceOrg
              msg Start(task_id: Id)
              msg Init(task_id: Id)
              msg WorkDone(task_id: Id)

              actor IntakeActor[task_id: Id] {
                on s: Start from World {
                  emit Init(task_id) -> GateActor, WorkerActor
                }
              }

              actor WorkerActor[task_id: Id] {
                on i: Init from IntakeActor {
                  emit WorkDone(task_id) -> GateActor
                }
              }

              actor GateActor[task_id: Id] {
                state { initialized: Bool = false done: Bool = false }
                on i: Init from IntakeActor {
                  initialized = true
                }
                on w: WorkDone from WorkerActor {
                  stash_until initialized
                  done = true
                }
              }

              verify NoWedge {
                bounds { Id: {"T1"} max_mailboxes: 5 max_agent_steps: 1 }
                input World: Start -> IntakeActor
                temporal AlwaysFinishes:
                  eventually forall g in GateActor: g.done
              }
            """;

        var spec = AorgParser.Parse(src);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(report.Passed, $"Expected stash_until to pass liveness, failed: {report.ViolatedProperty}");

        // Also test OrgStepKernel directly: WorkDone arrives BEFORE Init -> Stashed -> Init commits -> Unstashed -> Done!
        var kernel = new OrgStepKernel(spec);
        var gate = spec.Actors.First(a => a.Name == "GateActor");
        var st0 = ActorInstanceState.CreateInitial(gate);

        var envWork = new OrgEnvelope("e1", "T1", "WorkerActor", "GateActor", "WorkDone", new Dictionary<string, object?> { ["task_id"] = "T1" });
        var stashed = Assert.IsType<Stashed>(kernel.BeginTurn(gate, "T1", st0, envWork).Advance());
        Assert.Single(stashed.UpdatedState.StashedEnvelopes);
        Assert.Equal(false, stashed.UpdatedState.Fields["done"]);

        var envInit = new OrgEnvelope("e2", "T1", "IntakeActor", "GateActor", "Init", new Dictionary<string, object?> { ["task_id"] = "T1" });
        var afterInit = Assert.IsType<Committed>(kernel.BeginTurn(gate, "T1", stashed.UpdatedState, envInit).Advance());
        Assert.Equal(true, afterInit.NewState.Fields["initialized"]);
        var replayedEnv = Assert.Single(afterInit.UnstashedToReplay);

        var afterReplay = Assert.IsType<Committed>(kernel.BeginTurn(gate, "T1", afterInit.NewState, replayedEnv).Advance());
        Assert.Equal(true, afterReplay.NewState.Fields["done"]);
    }

    [Fact]
    public void Decisions_UtilityAndProtocolDaci_ParseEvaluateAndSerializeToStructuredIr()
    {
        const string src = """
            org DecisionModesOrg
              role CFO sla 4h timeout expire
              role GC sla 4h timeout expire

              decision RankBrief(arr: Int, margin: Int, weeks: Int) -> Float utility {
                require margin >= 65
                maximize + 0.60 * linear(arr, 0..1000) + 0.40 * linear(margin, 65..95) - 0.20 * linear(weeks, 1..52)
              }

              decision RequiredRoles(high_val: Bool, custom_legal: Bool) -> Set<Role> collect {
                high_val     => {CFO}
                custom_legal => {GC}
              }

              decision ApproveDeal(high_val: Bool, custom_legal: Bool) -> Set<Role> protocol(daci) {
                approvers: RequiredRoles(high_val, custom_legal)
                vetoers: {GC}
              }
            """;

        var spec = AorgParser.Parse(src);
        var decisions = spec.Decisions.ToDictionary(d => d.Name);

        // Hard constraint veto returns -1.0
        var vetoed = ExprEvaluator.EvaluateDecision(decisions["RankBrief"],
            new Dictionary<string, object?> { ["arr"] = 1000, ["margin"] = 50, ["weeks"] = 1 });
        Assert.Equal(-1.0, vetoed);

        // High ARR + high margin + short weeks scores high
        var highScore = (double)ExprEvaluator.EvaluateDecision(decisions["RankBrief"],
            new Dictionary<string, object?> { ["arr"] = 1000, ["margin"] = 95, ["weeks"] = 1 })!;
        Assert.Equal(1.0, highScore, 4);

        // Protocol(daci) resolves composed approvers set dynamically
        var roles = Assert.IsType<HashSet<string>>(ExprEvaluator.EvaluateDecision(decisions["ApproveDeal"],
            new Dictionary<string, object?> { ["high_val"] = true, ["custom_legal"] = true },
            allDecisions: decisions));
        Assert.Contains("CFO", roles);
        Assert.Contains("GC", roles);

        // Structured IR JSON contains polymorphic AST nodes ready for Python/LangGraph!
        var bundle = OrgBundle.Build(spec, src);
        var manifest = bundle.ToManifestJson();
        Assert.Contains("\"ir\":", manifest);
        Assert.Contains("\"$type\": \"binary\"", manifest);
        Assert.Contains("\"protocolKind\": \"daci\"", manifest);
    }

    private sealed class NoopApprovalHandler : IRoleTaskHandler
    {
        public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct = default)
            => Task.FromResult(new RoleTaskResponse(new Dictionary<string, object?> { ["approved"] = false }, "noop", Reason: "unused"));
    }

    [Fact]
    public async Task OrgFabricEngine_EmitsStructuredExternalOutputEvent_ForHostedEgress()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var src = File.ReadAllText(Path.Combine(repoRoot, "examples", "learning-curve", "01-hello-actor.aorg"));
        var spec = AorgParser.Parse(src);
        var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        var bundle = OrgBundle.Build(spec, src, new ProofAttestation("dev_bfs", proof.Passed, proof.ExploredStates, proof.TransitionsExplored, ["NeverAutoApproveOver50"], "test"));

        var cfg = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding>(),
            new Dictionary<string, DecisionTierBinding>());
        var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [], new NoopApprovalHandler());

        ExternalOutputEvent? streamed = null;
        engine.OnExternalOutput += ev => streamed = ev;

        await engine.SubmitExternalAsync("C-25", "Employee", "ExpenseActor", "ExpenseClaim",
            new Dictionary<string, object?> { ["claim_id"] = "C-25", ["amount_usd"] = 25 });

        Assert.NotNull(streamed);
        Assert.Equal("ClaimDecided", streamed!.MsgType);
        Assert.Equal("ExpenseActor", streamed.Sender);
        Assert.Equal("AutoApprove", streamed.Payload["verdict"]);

        var stored = Assert.Single(engine.GetExternalOutputs("C-25"));
        Assert.Equal("C-25", stored.Payload["claim_id"]);
    }

    [Fact]
    public void ReviewRegression_StateLimitFailsClosed_StrictNumericEval_IdemEscaping_AndShortCircuitTunables()
    {
        // 1. StateLimitExceeded fails closed instead of returning Passed=true
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var specPath = Path.Combine(repoRoot, "examples", "SimpleSupportDesk", "desk.aorg");
        var deskSpec = AorgParser.Parse(File.ReadAllText(specPath));
        var truncated = OrgModelChecker.Verify(deskSpec, deskSpec.Verifications[0], maxStates: 2);
        Assert.False(truncated.Passed);
        Assert.Equal("StateLimitExceeded", truncated.FailureKind);

        // 2. Missing / non-numeric field fails closed as EVAL_ERROR instead of coercing to 0!
        var kernel = new OrgStepKernel(deskSpec);
        var gate = deskSpec.Actors.First(a => a.Name == "RefundGateActor");
        var st0 = ActorInstanceState.CreateInitial(gate);
        var badEnv = new OrgEnvelope("e-bad", "T1", "SupportAgent", "RefundGateActor", "DraftResolution",
            new Dictionary<string, object?> { ["ticket_id"] = "T1", ["reply"] = "hi", ["refund_usd"] = "not-a-number" });
        var outcome = kernel.BeginTurn(gate, "T1", st0, badEnv).Advance();
        var cv = Assert.IsType<ContractViolation>(outcome);
        Assert.Equal("EVAL_ERROR", cv.Code);

        // 3. IdempotencyKey escapes ':' so ("a:b", "c") != ("a", "b:c")
        var e1 = new OrgEnvelope("c", "a:b", "SupportAgent", "RefundGateActor", "DraftResolution",
            new Dictionary<string, object?> { ["ticket_id"] = "a:b", ["reply"] = "ok", ["refund_usd"] = 40 });
        var e2 = new OrgEnvelope("b:c", "a", "SupportAgent", "RefundGateActor", "DraftResolution",
            new Dictionary<string, object?> { ["ticket_id"] = "a", ["reply"] = "ok", ["refund_usd"] = 40 });
        var c1 = Assert.IsType<Committed>(kernel.BeginTurn(gate, "a:b", st0, e1).Advance());
        var c2 = Assert.IsType<Committed>(kernel.BeginTurn(gate, "a", st0, e2).Advance());
        var k1 = Assert.IsType<InvokeIrreversibleToolOutbox>(c1.Outbox.First(o => o is InvokeIrreversibleToolOutbox)).IdempotencyKey;
        var k2 = Assert.IsType<InvokeIrreversibleToolOutbox>(c2.Outbox.First(o => o is InvokeIrreversibleToolOutbox)).IdempotencyKey;
        Assert.NotEqual(k1, k2);

        // 4. Short-circuiting `&&` advances tunable index structurally so override #1 hits the 2nd tunable!
        const string scSrc = """
            org ShortCircuitOrg
              decision Check(a: Bool, x: Float) -> Str first {
                a && (x >= tunable(0.50, 0.10..0.90)) => "First"
                x >= tunable(0.50, 0.10..0.90)       => "Second"
                else                                 => "Fallback"
              }
            """;
        var scSpec = AorgParser.Parse(scSrc);
        var dec = scSpec.Decisions[0];
        var overrides = new Dictionary<string, double> { ["Check#0"] = 0.20, ["Check#1"] = 0.80 };
        // a=false short-circuits row 1; row 2 MUST use Check#1=0.80 (so x=0.60 -> Fallback, NOT Second!)
        var res = ExprEvaluator.EvaluateDecision(dec, new Dictionary<string, object?> { ["a"] = false, ["x"] = 0.60 }, overrides);
        Assert.Equal("Fallback", res);
    }

    [Fact]
    public async Task ReviewRegression_DotNetAuditLogDetectsDiskTamper_AndThreadKeysDoNotCollide()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var logPath = Path.Combine(tmp, "audit.jsonl");
            var log = new HashChainedJsonlLogBackend("Audit", logPath);
            log.WriteOrAppend(null, "entry-1", "test");
            log.WriteOrAppend(null, "entry-2", "test");
            Assert.True(log.VerifyHashChain());
            File.WriteAllText(logPath, File.ReadAllText(logPath).Replace("entry-1", "tampered-1"));
            Assert.False(log.VerifyHashChain());

            var ts = new JsonDirAgentThreadStore(Path.Combine(tmp, "threads"));
            await ts.SaveAsync("ChatAgent", "alice@example.com", System.Text.Json.JsonSerializer.SerializeToElement(new { v = 1 }));
            await ts.SaveAsync("ChatAgent", "alice_example_com", System.Text.Json.JsonSerializer.SerializeToElement(new { v = 2 }));
            var v1 = await ts.LoadAsync("ChatAgent", "alice@example.com");
            var v2 = await ts.LoadAsync("ChatAgent", "alice_example_com");
            Assert.Equal(1, v1!.Value.GetProperty("v").GetInt32());
            Assert.Equal(2, v2!.Value.GetProperty("v").GetInt32());
            Assert.Equal(["alice@example.com", "alice_example_com"], ts.ListThreadKeys("ChatAgent"));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }
}
