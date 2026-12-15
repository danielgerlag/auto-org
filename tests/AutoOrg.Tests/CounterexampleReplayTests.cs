using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public sealed class CounterexampleReplayTests
{
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    private static readonly string FlawedFactoryPath = Path.Combine(RepoRoot, "examples", "MiniSoftwareFactory", "flawed-factory.aorg");

    private static TraceMessage Msg(string sender, string target, string type, params (string Name, object? Value)[] fields) =>
        new(sender, target, type, fields.ToDictionary(f => f.Name, f => f.Value, StringComparer.Ordinal));

    private static VerificationStep Step(string principal, string action, TraceEvent ev) => new(principal, action, "") { Event = ev };

    /// <summary>The BFS counterexample to HashIntegrityInProd: the reviewer approves H2 while CI passed H1, and the gate merges H1.</summary>
    private static CounterexampleScenario FlawedFactoryScenario(string? specSource = null)
    {
        var issue = Msg("IssueReporter", "CoderAgent", "InboundIssue", ("task_id", "T1"), ("body", "b"));
        var patch = Msg("CoderAgent", "MergeGateActor", "PatchSubmitted", ("task_id", "T1"), ("diff_hash", "H1"));
        var toReviewer = Msg("MergeGateActor", "AdversarialReviewerAgent", "PatchSubmitted", ("task_id", "T1"), ("diff_hash", "H1"));
        var verdict = Msg("AdversarialReviewerAgent", "MergeGateActor", "ReviewVerdict", ("task_id", "T1"), ("diff_hash", "H2"), ("approved", true));
        List<VerificationStep> steps =
        [
            Step("World:IssueReporter", "emit InboundIssue(task_id=T1) -> CoderAgent", new WorldInputEvent("IssueReporter", issue)),
            Step("Agent:CoderAgent", "nondet emit PatchSubmitted(task_id=T1, diff_hash=H1) -> MergeGateActor",
                new AgentEmitEvent("CoderAgent", issue, patch, 0, 0.0, false)),
            Step("MergeGateActor[T1]", "on PatchSubmitted from CoderAgent [run_dotnet_tests=>Passed]",
                new ActorTurnEvent("MergeGateActor", "T1", patch, [new EffectResult("tool", "CISuiteRunner.run_dotnet_tests", "Passed")], TurnOutcome.Committed)),
            Step("Agent:AdversarialReviewerAgent", "nondet emit ReviewVerdict(task_id=T1, diff_hash=H2, approved=True) -> MergeGateActor",
                new AgentEmitEvent("AdversarialReviewerAgent", toReviewer, verdict, 0, 0.0, false)),
            Step("MergeGateActor[T1]", "on ReviewVerdict from AdversarialReviewerAgent",
                new ActorTurnEvent("MergeGateActor", "T1", verdict, [], TurnOutcome.Committed)),
        ];
        return new CounterexampleScenario("FlawedSoftwareFactory", "DetectTOCTOUBug", "HashIntegrityInProd", "SafetyInvariant", steps,
            SpecSource: specSource);
    }

    private static string FixedFlawedFactorySource() =>
        File.ReadAllText(FlawedFactoryPath).Replace("if rv.approved {", "if rv.approved && rv.diff_hash == current_hash {", StringComparison.Ordinal);

    [Fact]
    public async Task SafetyPropertyThatCannotBeEvaluated_IsInconclusive_NotNotReproduced()
    {
        // The invariant can never be evaluated (a number compared with a non-numeric string), so the replay never
        // established whether it holds. It used to record that as a divergence only and conclude NotReproduced, which
        // makes `aorg replay` exit 0 and the emitted regression test pass.
        const string src = """
            org EvalFails version "1.0" {
              msg Go(id: Id)
              actor A keyed_by(id: Id) {
                state { n: Int = 0 }
                on m: Go from W { n = n + 1 }
              }
              verify V {
                bounds { Id: {"K1"} }
                world_emit W : Go -> A
                invariant G: always correlation_cost >= "abc"
              }
            }
            """;
        var go = Msg("W", "A", "Go", ("id", "K1"));
        var scenario = new CounterexampleScenario("EvalFails", "V", "G", "SafetyInvariant",
        [
            Step("World:W", "emit Go(id=K1) -> A", new WorldInputEvent("W", go)),
            Step("A[K1]", "on Go from W", new ActorTurnEvent("A", "K1", go, [], TurnOutcome.Committed)),
        ], SpecSource: src);

        var result = await CounterexampleReplayer.ReplayAsync(AorgParser.Parse(src), scenario);

        Assert.Equal(ReplayVerdict.Inconclusive, result.Verdict);
        Assert.Contains("could not evaluate", result.Explanation);
    }

    [Fact]
    public async Task FlawedFactoryCounterexample_ReproducesOnTheRuntime()
    {
        var result = await CounterexampleReplayer.ReplayAsync(AorgParser.ParseFile(FlawedFactoryPath), FlawedFactoryScenario());

        Assert.True(result.Reproduced, result.Describe());
        Assert.Empty(result.UnmatchedTraceSteps);
        Assert.Empty(result.Divergences);
        Assert.Contains("INVARIANT_VIOLATION", result.Explanation);
        Assert.Contains("MergeGateActor[T1]", result.Explanation);
    }

    [Fact]
    public async Task FlawedFactoryCounterexample_DoesNotReproduceOnceTheGateChecksTheReviewedHash()
    {
        var source = FixedFlawedFactorySource();
        Assert.Contains("rv.diff_hash == current_hash", source);

        var result = await CounterexampleReplayer.ReplayAsync(AorgParser.Parse(source), FlawedFactoryScenario());

        Assert.Equal(ReplayVerdict.NotReproduced, result.Verdict);
        Assert.Empty(result.UnmatchedTraceSteps);
        Assert.Contains(result.Log, e => e.Kind == "agent" && e.TraceStep is null && e.Detail.Contains("RetryRequested"));
    }

    [Fact]
    public async Task CheckerTrace_ReplaysOnTheRuntime_WhenItCarriesEvents()
    {
        var spec = AorgParser.ParseFile(FlawedFactoryPath);
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single(v => v.Name == "DetectTOCTOUBug"));
        Assert.False(report.Passed);
        if (report.CounterexampleTrace!.Any(s => s.Event is null))
            return; // The checker doesn't record replayable events yet.

        var scenario = CounterexampleScenario.FromReport(report, spec.Name, FlawedFactoryPath, File.ReadAllText(FlawedFactoryPath));
        var result = await CounterexampleReplayer.ReplayAsync(spec, scenario);

        Assert.True(result.Reproduced, result.Describe());
    }

    [Fact]
    public void Scenario_RoundTripsEveryEventAndValueKind()
    {
        var inbound = Msg("World", "Gate", "Claim", ("id", "C1"), ("n", 3), ("whole", 2.0), ("frac", 0.25), ("ok", true),
            ("roles", new HashSet<string>(["B", "A"])), ("none", null));
        var judgeCell = new Dictionary<string, object?>
        {
            ["status"] = "Ok",
            ["risky"] = 1.0,
            ["kind"] = new Dictionary<string, object?> { ["value"] = "Bug", ["confidence"] = 0.75 }
        };
        List<VerificationStep> steps =
        [
            Step("World:World", "a", new WorldInputEvent("World", inbound)),
            Step("Gate[C1]", "b", new ActorTurnEvent("Gate", "C1", inbound,
            [
                new EffectResult("judge", "Screen", judgeCell),
                new EffectResult("decision", "Route", "Escalate", new Dictionary<string, double> { ["Route#0"] = 0.6 }),
                new EffectResult("tool", "Ci.run", 7),
                new EffectResult("decision", "Signoffs", new HashSet<string>(["Lead"]))
            ], TurnOutcome.Suspended)),
            Step("Gate[C1]", "c", new ActorResumeEvent("Gate", "C1", inbound, [new EffectResult("extern", "clamp", 4.0)], TurnOutcome.GuardBlocked)),
            Step("Gate[C1]", "d", new TickEvent("Gate", "C1", "poll", true, false, [], TurnOutcome.Dropped)),
            Step("Agent:A", "e", new AgentEmitEvent("A", inbound, Msg("A", "External", "Out", ("id", "C1")), 1, 0.5, true)),
            Step("Agent:A", "f", new AgentEscalateEvent("A", inbound, 2, null, "budget:Cap")),
            Step("Role:Lead", "g", new ApprovalEvent("Lead", "Gate", "C1", "C1", "escalate", "Boss")),
            new VerificationStep("legacy", "no event", "s"),
        ];
        var scenario = new CounterexampleScenario("Org", "V", "P", "TemporalLiveness", steps, "/specs/org.aorg", "abc", "org Org {}", 3);

        var json = scenario.ToJson();
        var back = CounterexampleScenario.FromJson(json);

        Assert.Equal(json, back.ToJson());
        Assert.Equal(3, back.LoopStartIndex);
        Assert.Equal(1, back.StepsWithoutEvent);
        var payload = ((WorldInputEvent)back.Steps[0].Event!).Message.Payload;
        Assert.IsType<int>(payload["n"]);
        Assert.Equal(2.0, Assert.IsType<double>(payload["whole"]));
        Assert.Equal(0.25, Assert.IsType<double>(payload["frac"]));
        Assert.Equal(true, payload["ok"]);
        Assert.Equal(["A", "B"], Assert.IsType<HashSet<string>>(payload["roles"]).Order());
        Assert.Null(payload["none"]);
        var turn = (ActorTurnEvent)back.Steps[1].Event!;
        var cell = Assert.IsType<Dictionary<string, object?>>(turn.Effects[0].Value);
        Assert.Equal(1.0, Assert.IsType<double>(cell["risky"]));
        Assert.Equal("Bug", Assert.IsType<Dictionary<string, object?>>(cell["kind"])["value"]);
        Assert.Equal(0.6, turn.Effects[1].Tunables!["Route#0"]);
        Assert.IsType<HashSet<string>>(turn.Effects[3].Value);
        Assert.Equal(TurnOutcome.Suspended, turn.Outcome);
        Assert.Equal(4.0, Assert.IsType<double>(((ActorResumeEvent)back.Steps[2].Event!).Effects[0].Value));
        Assert.True(((TickEvent)back.Steps[3].Event!).IsReminder);
        Assert.True(((AgentEmitEvent)back.Steps[4].Event!).ActivationContinues);
        Assert.Null(((AgentEscalateEvent)back.Steps[5].Event!).Role);
        Assert.Equal("Boss", ((ApprovalEvent)back.Steps[6].Event!).EscalatedTo);
    }

    private const string GateSource = """
        org ReplayGate version "0.1.0" {
          msg Claim(claim_id: Id, note: Str)
          msg ApprovalGranted(claim_id: Id, role: Str, payload_hash: Hash)
          role Lead { sla: 8h on_timeout -> default_reject }
          judge Screen(note: Str) {
            model: decision_tier("fast")
            questions {
              risky: noul("Is the claim risky?")
            }
          }
          actor Gate keyed_by(claim_id: Id) {
            state {
              risky: Bool = false
              paid: Bool = false
            }
            on c: Claim from Client {
              let j = judge Screen(c.note)
              if j.risky >= 0.5 {
                risky = true
                request_approval {Lead} on_hash claim_id
              } else {
                paid = true
              }
            }
            on sig: ApprovalGranted from Lead {
              paid = true
            }
          }
          verify GateProof {
            bounds { Id: {"C1"} MaxAgentSteps: {0} }
            world_emit Client : Claim -> Gate
            invariant RiskyNeverPaid:
              always forall g in Gate: g.risky implies !g.paid
          }
        }
        """;

    private static CounterexampleScenario GateScenario(string decision)
    {
        var claim = Msg("Client", "Gate", "Claim", ("claim_id", "C1"), ("note", "n"));
        var granted = Msg("Lead", "Gate", "ApprovalGranted", ("claim_id", "C1"), ("role", "Lead"), ("payload_hash", "C1"));
        var judged = new Dictionary<string, object?> { ["status"] = "Ok", ["risky"] = 0.9 };
        List<VerificationStep> steps =
        [
            Step("World:Client", "emit Claim", new WorldInputEvent("Client", claim)),
            Step("Gate[C1]", "on Claim", new ActorTurnEvent("Gate", "C1", claim, [new EffectResult("judge", "Screen", judged)], TurnOutcome.Committed)),
            Step("Role:Lead", decision, new ApprovalEvent("Lead", "Gate", "C1", "C1", decision, null)),
            Step("Gate[C1]", "on ApprovalGranted", new ActorTurnEvent("Gate", "C1", granted, [], TurnOutcome.Committed)),
        ];
        return new CounterexampleScenario("ReplayGate", "GateProof", "RiskyNeverPaid", "SafetyInvariant", steps);
    }

    [Fact]
    public async Task RecordedJudgmentsAndApprovalsDriveTheRuntime()
    {
        var spec = AorgParser.Parse(GateSource);

        var approved = await CounterexampleReplayer.ReplayAsync(spec, GateScenario("approve"));
        Assert.True(approved.Reproduced, approved.Describe());
        Assert.Empty(approved.UnmatchedTraceSteps);
        Assert.Contains(approved.Log, e => e.Kind == "effect" && e.Detail.Contains("judge Screen"));

        var rejected = await CounterexampleReplayer.ReplayAsync(spec, GateScenario("reject"));
        Assert.Equal(ReplayVerdict.NotReproduced, rejected.Verdict);
        Assert.Equal([4], rejected.UnmatchedTraceSteps);
    }

    private const string WalletSource = """
        org WalletOrg version "1.0.0" {
          msg Withdraw(acct: Id, amount: Int)
          tool FraudApi {
            effect: read_only
            op check(amount: Int) -> Str
          }
          reentrant actor Wallet keyed_by(acct: Id) {
            state { balance: Int = 100 }
            on w: Withdraw from Client {
              require balance >= w.amount
              let ok = call FraudApi.check(w.amount)
              balance = balance - w.amount
            }
          }
          verify WalletSafety {
            bounds { Id: {"A1"} amount: {60, 70} check: {"OK"} MaxMailboxes: {6} MaxAgentSteps: {0} }
            world_emit Client : Withdraw -> Wallet
            invariant NonNegativeBalance: always forall w in Wallet: w.balance >= 0
          }
        }
        """;

    [Fact]
    public async Task ReentrantTurn_GetsTheInterleavedInputDeliveredWhileItWaitsOnItsEffect()
    {
        var w60 = Msg("Client", "Wallet", "Withdraw", ("acct", "A1"), ("amount", 60));
        var w70 = Msg("Client", "Wallet", "Withdraw", ("acct", "A1"), ("amount", 70));
        var ok = new EffectResult("tool", "FraudApi.check", "OK");
        List<VerificationStep> steps =
        [
            Step("World:Client", "emit Withdraw(60)", new WorldInputEvent("Client", w60)),
            Step("Wallet[A1]", "on Withdraw(60) yields at FraudApi.check", new ActorTurnEvent("Wallet", "A1", w60, [], TurnOutcome.Suspended)),
            Step("World:Client", "emit Withdraw(70)", new WorldInputEvent("Client", w70)),
            Step("Wallet[A1]", "on Withdraw(70)", new ActorTurnEvent("Wallet", "A1", w70, [ok], TurnOutcome.Committed)),
            Step("Wallet[A1]", "resume Withdraw(60)", new ActorResumeEvent("Wallet", "A1", w60, [ok], TurnOutcome.Committed)),
        ];
        var scenario = new CounterexampleScenario("WalletOrg", "WalletSafety", "NonNegativeBalance", "SafetyInvariant", steps);

        var result = await CounterexampleReplayer.ReplayAsync(AorgParser.Parse(WalletSource), scenario);

        Assert.True(result.Reproduced, result.Describe());
        Assert.Empty(result.UnmatchedTraceSteps);
        Assert.Contains(result.Log, e => e.Kind == "interleave" && e.TraceStep == 3);
    }

    private const string LivenessSource = """
        org JobDesk version "1.0" {
          msg Job(priority: Int, job_id: Id)
          msg Result(job_id: Id, ok: Bool)
          role Ops { sla: 1h on_timeout -> default_reject }
          agent Worker {
            harness { model: tier("m"), max_turns: 3 }
            memory_groups: []
            tools: []
            decisions: []
            receives: [Job]
            emits: [Result -> Tracker]
            escalates_to: Ops
            directive: "do the job"
          }
          actor Tracker keyed_by(job_id: Id) {
            state {
              started: Bool = false
              done: Bool = false
            }
            on j: Job from Client {
              started = true
              emit Job(j.priority, job_id) -> Worker
            }
            on r: Result from Worker {
              if r.ok { done = true }
            }
          }
          verify JobsFinish {
            bounds { Id: {"J1"} }
            world_emit Client : Job -> Tracker
            temporal Finishes:
              eventually forall t in Tracker: !t.started || t.done || t.escalated
          }
        }
        """;

    private static CounterexampleScenario JobScenario(TraceEvent agentStep, params TraceEvent[] after)
    {
        var job = Msg("Client", "Tracker", "Job", ("priority", 3), ("job_id", "J1"));
        List<VerificationStep> steps =
        [
            Step("World:Client", "emit Job", new WorldInputEvent("Client", job)),
            Step("Tracker[J1]", "on Job", new ActorTurnEvent("Tracker", "J1", job, [], TurnOutcome.Committed)),
            Step("Agent:Worker", "agent", agentStep),
            .. after.Select(e => Step("x", "y", e))
        ];
        return new CounterexampleScenario("JobDesk", "JobsFinish", "Finishes", "TemporalLiveness", steps);
    }

    [Fact]
    public async Task LivenessReplay_JudgesTheQuiescentRuntimeState_AndSeesHarnessEscalations()
    {
        var spec = AorgParser.Parse(LivenessSource);
        var inbound = Msg("Tracker", "Worker", "Job", ("priority", 3), ("job_id", "J1"));
        var failed = Msg("Worker", "Tracker", "Result", ("job_id", "J1"), ("ok", false));

        var wedged = await CounterexampleReplayer.ReplayAsync(spec, JobScenario(
            new AgentEmitEvent("Worker", inbound, failed, 0, 0.0, false),
            new ActorTurnEvent("Tracker", "J1", failed, [], TurnOutcome.Committed)));
        Assert.True(wedged.Reproduced, wedged.Describe());
        Assert.Empty(wedged.UnmatchedTraceSteps);

        foreach (var reason in new[] { "voluntary", "max_agent_steps" })
        {
            var escalated = await CounterexampleReplayer.ReplayAsync(spec, JobScenario(new AgentEscalateEvent("Worker", inbound, 0, "Ops", reason)));
            Assert.Equal(ReplayVerdict.NotReproduced, escalated.Verdict);
            Assert.Empty(escalated.UnmatchedTraceSteps);
            Assert.Empty(escalated.Divergences);
        }
    }

    private const string LateInputSource = """
        org LateInput version "1.0" {
          msg Open(id: Id)
          msg Hit(id: Id, n: Int)
          actor A keyed_by(id: Id) {
            state { open: Bool = false hits: Int = 0 }
            on o: Open from Opener { open = true }
            on h: Hit from Client {
              require open
              hits = hits + 1
            }
          }
          verify V {
            bounds { Id: {"K1"} n: {1, 2} MaxMailboxes: {3} MaxAgentSteps: {0} }
            world_emit Client : Hit -> A
            world_emit Opener : Open -> A
            invariant OneHit: always forall a in A: a.hits <= 1
          }
        }
        """;

    [Fact]
    public async Task WorldInputLeftPendingByTheChecker_IsSubmittedWhenTheTraceDeliversIt()
    {
        // Hit(1) arrives first but is only delivered after Open; submitting it at step 1 would guard-block it.
        var hit1 = Msg("Client", "A", "Hit", ("id", "K1"), ("n", 1));
        var open = Msg("Opener", "A", "Open", ("id", "K1"));
        var hit2 = Msg("Client", "A", "Hit", ("id", "K1"), ("n", 2));
        List<VerificationStep> steps =
        [
            Step("World:Client", "emit Hit(1)", new WorldInputEvent("Client", hit1)),
            Step("World:Opener", "emit Open", new WorldInputEvent("Opener", open)),
            Step("A[K1]", "on Open", new ActorTurnEvent("A", "K1", open, [], TurnOutcome.Committed)),
            Step("World:Client", "emit Hit(2)", new WorldInputEvent("Client", hit2)),
            Step("A[K1]", "on Hit(1)", new ActorTurnEvent("A", "K1", hit1, [], TurnOutcome.Committed)),
            Step("A[K1]", "on Hit(2)", new ActorTurnEvent("A", "K1", hit2, [], TurnOutcome.Committed)),
        ];
        var scenario = new CounterexampleScenario("LateInput", "V", "OneHit", "SafetyInvariant", steps);

        var result = await CounterexampleReplayer.ReplayAsync(AorgParser.Parse(LateInputSource), scenario);

        Assert.True(result.Reproduced, result.Describe());
        Assert.Empty(result.Divergences);
    }

    private const string LateApprovalSource = """
        org LateApproval version "1.0" {
          msg Go(id: Id, n: Int)
          role R { sla: 1h on_timeout -> default_reject }
          actor A keyed_by(id: Id) {
            state { c: Int = 0 f: Bool = false }
            on m: Go from Client {
              require !f
              c = c + 1
              request_approval {R} on_hash "H1"
            }
            on sig: ApprovalGranted from R { f = true }
          }
          verify V {
            bounds { Id: {"K1"} n: {1, 2} MaxAgentSteps: {0} }
            world_emit Client : Go -> A
            invariant GrantedOnce: always forall a in A: !a.f || a.c <= 1
          }
        }
        """;

    [Fact]
    public async Task ApprovalDecidedAfterLaterInputs_IsGrantedAtItsTraceStep()
    {
        // The role approves only after Go(2) was handled; approving inside Go(1)'s cascade would block Go(2).
        var go1 = Msg("Client", "A", "Go", ("id", "K1"), ("n", 1));
        var go2 = Msg("Client", "A", "Go", ("id", "K1"), ("n", 2));
        var granted = Msg("R", "A", "ApprovalGranted", ("id", "K1"), ("role", "R"), ("payload_hash", "H1"));
        List<VerificationStep> steps =
        [
            Step("World:Client", "emit Go(1)", new WorldInputEvent("Client", go1)),
            Step("World:Client", "emit Go(2)", new WorldInputEvent("Client", go2)),
            Step("A[K1]", "on Go(1)", new ActorTurnEvent("A", "K1", go1, [], TurnOutcome.Committed)),
            Step("A[K1]", "on Go(2)", new ActorTurnEvent("A", "K1", go2, [], TurnOutcome.Committed)),
            Step("Role:R", "approve", new ApprovalEvent("R", "A", "K1", "H1", "approve", null)),
            Step("A[K1]", "on ApprovalGranted", new ActorTurnEvent("A", "K1", granted, [], TurnOutcome.Committed)),
        ];
        var scenario = new CounterexampleScenario("LateApproval", "V", "GrantedOnce", "SafetyInvariant", steps);

        var result = await CounterexampleReplayer.ReplayAsync(AorgParser.Parse(LateApprovalSource), scenario);

        Assert.True(result.Reproduced, result.Describe());
        Assert.Empty(result.UnmatchedTraceSteps);
    }

    private const string LateInterleaveSource = """
        org LateInterleave version "1.0" {
          msg Go(id: Id, n: Int)
          msg Work(id: Id, n: Int)
          tool T {
            effect: read_only
            op probe(n: Int) -> Int
          }
          actor A keyed_by(id: Id) {
            state { sent: Int = 0 }
            on m: Go from Client {
              sent = sent + 1
              emit Work(m.id, m.n) -> B
            }
          }
          reentrant actor B keyed_by(id: Id) {
            state { c: Int = 0 }
            on w: Work from A {
              require c < 1
              let r = call T.probe(c)
              c = c + r
            }
          }
          verify V {
            bounds { Id: {"K1"} n: {1, 2} probe: {1} MaxAgentSteps: {0} }
            world_emit Client : Go -> A
            invariant AtMostOne: always forall b in B: b.c <= 1
          }
        }
        """;

    [Fact]
    public async Task InputWhoseCascadeTheCheckerRanBeforeAResume_IsInjectedWhileTheReentrantTurnWaits()
    {
        // Both Gos are handled before B starts Work(1); on the runtime Go(2) can only get in while Work(1) waits on probe.
        var go1 = Msg("Client", "A", "Go", ("id", "K1"), ("n", 1));
        var go2 = Msg("Client", "A", "Go", ("id", "K1"), ("n", 2));
        var work1 = Msg("A", "B", "Work", ("id", "K1"), ("n", 1));
        var work2 = Msg("A", "B", "Work", ("id", "K1"), ("n", 2));
        var probe = new EffectResult("tool", "T.probe", 1);
        List<VerificationStep> steps =
        [
            Step("World:Client", "emit Go(1)", new WorldInputEvent("Client", go1)),
            Step("World:Client", "emit Go(2)", new WorldInputEvent("Client", go2)),
            Step("A[K1]", "on Go(1)", new ActorTurnEvent("A", "K1", go1, [], TurnOutcome.Committed)),
            Step("A[K1]", "on Go(2)", new ActorTurnEvent("A", "K1", go2, [], TurnOutcome.Committed)),
            Step("B[K1]", "on Work(1) yields at T.probe", new ActorTurnEvent("B", "K1", work1, [], TurnOutcome.Suspended)),
            Step("B[K1]", "on Work(2)", new ActorTurnEvent("B", "K1", work2, [probe], TurnOutcome.Committed)),
            Step("B[K1]", "resume Work(1)", new ActorResumeEvent("B", "K1", work1, [probe], TurnOutcome.Committed)),
        ];
        var scenario = new CounterexampleScenario("LateInterleave", "V", "AtMostOne", "SafetyInvariant", steps);

        var result = await CounterexampleReplayer.ReplayAsync(AorgParser.Parse(LateInterleaveSource), scenario);

        Assert.True(result.Reproduced, result.Describe());
        Assert.Empty(result.UnmatchedTraceSteps);
        Assert.Contains(result.Log, e => e.Kind == "interleave" && e.TraceStep == 2);
    }

    [Fact]
    public async Task ScenarioWithoutEvents_IsInconclusive()
    {
        var scenario = FlawedFactoryScenario() with { Steps = [new VerificationStep("World:IssueReporter", "emit", "")] };
        var result = await CounterexampleReplayer.ReplayAsync(AorgParser.ParseFile(FlawedFactoryPath), scenario);
        Assert.Equal(ReplayVerdict.Inconclusive, result.Verdict);
    }

    [Fact]
    public async Task VerifyEmitTest_WritesScenarioAndTest_AndReplayCommandReportsReproduction()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "counterexample-replay", Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var (code, stdout, _) = await RunCliAsync(["verify", FlawedFactoryPath, "--emit-test", dir, "--no-color"]);
            Assert.Equal(1, code);
            var scenarioPath = Path.Combine(dir, "FlawedSoftwareFactory_DetectTOCTOUBug.replay.json");
            var testPath = Path.Combine(dir, "FlawedSoftwareFactory_DetectTOCTOUBug_CounterexampleTests.cs");
            Assert.True(File.Exists(scenarioPath), stdout);
            Assert.True(File.Exists(testPath), stdout);
            Assert.Contains("[TEST]", stdout);

            var emitted = CounterexampleScenario.Load(scenarioPath);
            Assert.Equal("HashIntegrityInProd", emitted.ViolatedProperty);
            Assert.Equal(Path.GetFullPath(FlawedFactoryPath), emitted.SpecPath);
            Assert.Equal(CounterexampleScenario.Sha256(File.ReadAllText(FlawedFactoryPath)), emitted.SpecSha256);
            var test = File.ReadAllText(testPath);
            Assert.Contains("public sealed class FlawedSoftwareFactory_DetectTOCTOUBug_CounterexampleTests", test);
            Assert.Contains("HashIntegrityInProd_Holds_When_Counterexample_Is_Replayed", test);
            Assert.Contains("FlawedSoftwareFactory_DetectTOCTOUBug.replay.json", test);

            var handBuilt = Path.Combine(dir, "hand-built.replay.json");
            (FlawedFactoryScenario() with { SpecPath = Path.GetFullPath(FlawedFactoryPath) }).Save(handBuilt);
            var (replayCode, replayOut, _) = await RunCliAsync(["replay", handBuilt]);
            Assert.Equal(1, replayCode);
            Assert.StartsWith("REPRODUCED:", replayOut);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunCliAsync(string[] args)
    {
        var swOut = new StringWriter();
        var swErr = new StringWriter();
        int code = await AorgCliRunner.RunAsync(args, swOut, swErr);
        return (code, swOut.ToString(), swErr.ToString());
    }
}
