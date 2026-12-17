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
            Step("Role:Lead", "g", new RoleTaskEvent("Lead", "Gate", "C1", "Approve", "C1", "escalate", "Boss")),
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
        Assert.Equal("Boss", ((RoleTaskEvent)back.Steps[6].Event!).EscalatedTo);
    }

    private const string GateSource = """
        org ReplayGate version "0.1.0" {
          msg Claim(claim_id: Id, note: Str)
          role_task ApproveClaim(claim_id: Id) { prompt: "Approve?" response { approved: Bool } authorizes when approved }
          role Lead { sla: 8h on_timeout -> expire }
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
                assign ApproveClaim(claim_id) -> {Lead} on_hash claim_id
              } else {
                paid = true
              }
            }
            on sig: ApproveClaim from Lead {
              require sig.approved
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
        var granted = Msg("Lead", "Gate", "ApproveClaim", ("claim_id", "C1"), ("role", "Lead"), ("principal", "role:Lead"), ("hash", "C1"), ("approved", true));
        var judged = new Dictionary<string, object?> { ["status"] = "Ok", ["risky"] = 0.9 };
        var resp = decision == "respond" ? new Dictionary<string, object?> { ["approved"] = true } : null;
        List<VerificationStep> steps =
        [
            Step("World:Client", "emit Claim", new WorldInputEvent("Client", claim)),
            Step("Gate[C1]", "on Claim", new ActorTurnEvent("Gate", "C1", claim, [new EffectResult("judge", "Screen", judged)], TurnOutcome.Committed)),
            Step("Role:Lead", decision, new RoleTaskEvent("Lead", "Gate", "C1", "ApproveClaim", "C1", decision, null, resp)),
            Step("Gate[C1]", "on ApproveClaim", new ActorTurnEvent("Gate", "C1", granted, [], TurnOutcome.Committed)),
        ];
        return new CounterexampleScenario("ReplayGate", "GateProof", "RiskyNeverPaid", "SafetyInvariant", steps);
    }

    [Fact]
    public async Task RecordedJudgmentsAndApprovalsDriveTheRuntime()
    {
        var spec = AorgParser.Parse(GateSource);

        var approved = await CounterexampleReplayer.ReplayAsync(spec, GateScenario("respond"));
        Assert.True(approved.Reproduced, approved.Describe());
        Assert.Empty(approved.UnmatchedTraceSteps);
        Assert.Contains(approved.Log, e => e.Kind == "effect" && e.Detail.Contains("judge Screen"));

        var rejected = await CounterexampleReplayer.ReplayAsync(spec, GateScenario("expire"));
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
          role Ops { sla: 1h on_timeout -> expire }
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
          role_task Approve(id: Id) { prompt: "Approve?" response { approved: Bool } authorizes when approved }
          role R { sla: 1h on_timeout -> expire }
          actor A keyed_by(id: Id) {
            state { c: Int = 0 f: Bool = false }
            on m: Go from Client {
              require !f
              c = c + 1
              assign Approve(id) -> {R} on_hash "H1"
            }
            on sig: Approve from R { require sig.approved f = true }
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
        var granted = Msg("R", "A", "Approve", ("id", "K1"), ("role", "R"), ("principal", "role:R"), ("hash", "H1"), ("approved", true));
        List<VerificationStep> steps =
        [
            Step("World:Client", "emit Go(1)", new WorldInputEvent("Client", go1)),
            Step("World:Client", "emit Go(2)", new WorldInputEvent("Client", go2)),
            Step("A[K1]", "on Go(1)", new ActorTurnEvent("A", "K1", go1, [], TurnOutcome.Committed)),
            Step("A[K1]", "on Go(2)", new ActorTurnEvent("A", "K1", go2, [], TurnOutcome.Committed)),
            Step("Role:R", "respond", new RoleTaskEvent("R", "A", "K1", "Approve", "H1", "respond", null, new Dictionary<string, object?> { ["approved"] = true })),
            Step("A[K1]", "on Approve", new ActorTurnEvent("A", "K1", granted, [], TurnOutcome.Committed)),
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
        // Both Gos are handled before B starts Work(1); the replay scheduler holds Work(2) and interleaves it while Work(1) waits on probe.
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
        Assert.Contains(result.Log, e => e.Kind == "interleave" && e.TraceStep == 6);
    }

    [Fact]
    public async Task OutOfOrderDeliveryWithinACascade_IsForcedByTheSchedulerHook()
    {
        // A emits First then Second in one turn; only delivering Second before First violates OrderSafe.
        const string src = """
            org OutOfOrder version "1.0" {
              msg Start(id: Id)
              msg First(id: Id)
              msg Second(id: Id)
              actor A keyed_by(id: Id) {
                state { sent: Bool = false }
                on s: Start from Env {
                  sent = true
                  emit First(s.id) -> B
                  emit Second(s.id) -> B
                }
              }
              actor B keyed_by(id: Id) {
                state { saw_first: Bool = false bad: Bool = false }
                on f: First from A { saw_first = true }
                on s: Second from A { if !saw_first { bad = true } }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {4} MaxAgentSteps: {0} }
                world_emit Env : Start -> A
                invariant OrderSafe: always forall b in B: !b.bad
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(report.Passed);
        var scenario = CounterexampleScenario.FromReport(report, spec.Name, null, src);

        var result = await CounterexampleReplayer.ReplayAsync(spec, scenario);

        Assert.True(result.Reproduced, result.Describe());
        Assert.Empty(result.UnmatchedTraceSteps);
        Assert.Empty(result.Divergences);
    }

    [Fact]
    public async Task LassoWithTwoParkedTurns_ReplaysAfterOneTurnRequeuesItself()
    {
        // With one mailbox slot both jobs must park before Seal can arrive. The same handler
        // can fairly resume and requeue the first job forever, leaving the other one parked.
        const string src = """
            org ParkedLoop version "1.0" {
              msg First(id: Id)
              msg Second(id: Id)
              msg Seal(id: Id)
              msg Job(id: Id, repeat: Bool)
              tool Probe { effect: read_only op check(id: Id) -> Bool }
              reentrant actor A keyed_by(id: Id) {
                state { sent: Int = 0 ready: Bool = false done: Bool = false }
                on f: First from Env { sent = sent + 1 emit Job(id, true) -> A }
                on s: Second from Env { sent = sent + 1 emit Job(id, false) -> A }
                on s: Seal from Env {
                  if sent == 2 { ready = true } else { done = true }
                }
                on j: Job from A {
                  call Probe.check(id)
                  if ready && j.repeat { emit Job(id, true) -> A } else { done = true }
                }
              }
              verify V {
                bounds { Id: {"K"} MaxMailboxes: {1} MaxWorldInputsPerKey: {1} }
                world_emit Env : First -> A
                world_emit Env : Second -> A
                world_emit Env : Seal -> A
                temporal Finishes: eventually forall a in A: a.done
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.Equal("TemporalLiveness", report.FailureKind);
        Assert.NotNull(report.LoopStartIndex);
        var scenario = CounterexampleScenario.FromReport(report, spec.Name, null, src);
        var result = await CounterexampleReplayer.ReplayAsync(spec, scenario);
        Assert.True(result.Reproduced, result.Describe());
        Assert.Empty(result.Divergences);
        Assert.Empty(result.UnmatchedTraceSteps);
    }

    [Fact]
    public async Task LassoLivenessTrace_ReplaysTheLoopForTwoIterations()
    {
        const string src = """
            org PingPongLasso version "1.0" {
              msg Start(id: Id)
              msg Ping(id: Id)
              msg Pong(id: Id)
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on s: Start from Env {
                  emit Ping(s.id) -> B
                }
                on p: Pong from B {
                  emit Ping(p.id) -> B
                }
              }
              actor B keyed_by(id: Id) {
                state { seen: Bool = false }
                on p: Ping from A {
                  seen = true
                  emit Pong(p.id) -> A
                }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {4} MaxAgentSteps: {0} }
                world_emit Env : Start -> A
                temporal Finishes: eventually forall a in A: a.done
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(report.Passed);
        Assert.NotNull(report.LoopStartIndex);
        var scenario = CounterexampleScenario.FromReport(report, spec.Name, null, src);

        var result = await CounterexampleReplayer.ReplayAsync(spec, scenario);

        Assert.True(result.Reproduced, result.Describe());
        Assert.Empty(result.UnmatchedTraceSteps);
        Assert.Empty(result.Divergences);
        Assert.Contains(result.Log, e => e.Kind == "lasso" && e.Detail.Contains("iteration 2/2"));
        Assert.Contains("ran the loop 2 time(s)", result.Explanation);

        // Once A finishes on Pong, the temporal property holds during the loop and does not reproduce.
        var fixedSrc = src.Replace("on p: Pong from B {", "on p: Pong from B { done = true", StringComparison.Ordinal);
        Assert.NotEqual(src, fixedSrc);
        var fixedResult = await CounterexampleReplayer.ReplayAsync(AorgParser.Parse(fixedSrc), scenario);
        Assert.Equal(ReplayVerdict.NotReproduced, fixedResult.Verdict);
    }

    [Fact]
    public async Task MaxAgentStepsAndBudgetEscalationTiming_MatchCheckerWithoutOvercharging()
    {
        // Budget allows 1 agent step (1000 tokens / $0.25); the 2nd activation must escalate BEFORE spending
        // so correlation_tokens stays 1000 and correlation_cost stays 0.25 (matching the checker).
        const string budgetSrc = """
            org BudgetTiming version "1.0" {
              msg Job(id: Id, n: Int)
              msg Out(id: Id)
              role Ops { sla: 1h on_timeout -> expire }
              budget Cap { max_tokens_per_correlation: 1000 on_exceeded: escalate(Ops) }
              agent Worker {
                harness { model: tier("m"), max_turns: 5 }
                memory_groups: []
                tools: []
                decisions: []
                receives: [Job]
                emits: [Out -> Sink]
                escalates_to: Ops
                directive: "work"
              }
              actor Sink keyed_by(id: Id) {
                state { count: Int = 0 }
                on o: Out from Worker { count = count + 1 }
              }
              verify V {
                bounds { Id: {"K1"} n: {1, 2} MaxMailboxes: {4} MaxWorldInputsPerKey: {2} MaxAgentSteps: {4} AgentStepTokens: {1000} AgentStepCostUsd: {0.25} }
                world_emit Env : Job -> Worker
                invariant NeverEscalates: always forall s in Sink: !s.escalated
                invariant WithinBudget: always correlation_tokens <= 1000 && correlation_cost <= 0.25
              }
            }
            """;
        var job1 = Msg("Env", "Worker", "Job", ("id", "K1"), ("n", 1));
        var job2 = Msg("Env", "Worker", "Job", ("id", "K1"), ("n", 2));
        var out1 = Msg("Worker", "Sink", "Out", ("id", "K1"));
        List<VerificationStep> budgetSteps =
        [
            Step("World:Env", "emit Job(1)", new WorldInputEvent("Env", job1)),
            Step("Agent:Worker", "emit Out", new AgentEmitEvent("Worker", job1, out1, 0, 0.0, false)),
            Step("Sink[K1]", "on Out", new ActorTurnEvent("Sink", "K1", out1, [], TurnOutcome.Committed)),
            Step("World:Env", "emit Job(2)", new WorldInputEvent("Env", job2)),
            Step("Budget:Cap", "budget_cap -> escalate(Ops)", new AgentEscalateEvent("Worker", job2, 0, "Ops", "budget:Cap")),
        ];
        var spec = AorgParser.Parse(budgetSrc);

        var escalated = await CounterexampleReplayer.ReplayAsync(spec,
            new CounterexampleScenario("BudgetTiming", "V", "NeverEscalates", "SafetyInvariant", budgetSteps, SpecSource: budgetSrc));
        Assert.True(escalated.Reproduced, escalated.Describe());
        Assert.Empty(escalated.UnmatchedTraceSteps);
        Assert.Empty(escalated.Divergences);

        // Pre-step budget projection must NOT charge the blocked 2nd step's tokens/cost.
        var withinBudget = await CounterexampleReplayer.ReplayAsync(spec,
            new CounterexampleScenario("BudgetTiming", "V", "WithinBudget", "SafetyInvariant", budgetSteps, SpecSource: budgetSrc));
        Assert.Equal(ReplayVerdict.NotReproduced, withinBudget.Verdict);
        Assert.Empty(withinBudget.UnmatchedTraceSteps);
        Assert.Empty(withinBudget.Divergences);

        // Global MaxAgentSteps=1 across an agent with max_turns=5 escalates directly via MaxAgentStepsPerCorrelation.
        const string stepCapSrc = """
            org StepCapTiming version "1.0" {
              msg Job(id: Id, n: Int)
              msg Out(id: Id)
              role Ops { sla: 1h on_timeout -> expire }
              agent Worker {
                harness { model: tier("m"), max_turns: 5 }
                memory_groups: []
                tools: []
                decisions: []
                receives: [Job]
                emits: [Out -> Sink]
                escalates_to: Ops
                directive: "work"
              }
              actor Sink keyed_by(id: Id) {
                state { count: Int = 0 }
                on o: Out from Worker { count = count + 1 }
              }
              verify V {
                bounds { Id: {"K1"} n: {1, 2} MaxMailboxes: {4} MaxWorldInputsPerKey: {2} MaxAgentSteps: {1} }
                world_emit Env : Job -> Worker
                invariant NeverEscalates: always forall s in Sink: !s.escalated
              }
            }
            """;
        List<VerificationStep> stepCapSteps =
        [
            Step("World:Env", "emit Job(1)", new WorldInputEvent("Env", job1)),
            Step("Agent:Worker", "emit Out", new AgentEmitEvent("Worker", job1, out1, 0, 0.0, false)),
            Step("Sink[K1]", "on Out", new ActorTurnEvent("Sink", "K1", out1, [], TurnOutcome.Committed)),
            Step("World:Env", "emit Job(2)", new WorldInputEvent("Env", job2)),
            Step("Harness:Worker", "max_turns_reached -> escalate Ops", new AgentEscalateEvent("Worker", job2, 0, "Ops", "max_agent_steps")),
        ];
        var stepResult = await CounterexampleReplayer.ReplayAsync(AorgParser.Parse(stepCapSrc),
            new CounterexampleScenario("StepCapTiming", "V", "NeverEscalates", "SafetyInvariant", stepCapSteps, SpecSource: stepCapSrc));

        Assert.True(stepResult.Reproduced, stepResult.Describe());
        Assert.Empty(stepResult.UnmatchedTraceSteps);
        Assert.Empty(stepResult.Divergences);
        Assert.Contains(stepResult.Log, e => e.Kind == "agent" && e.Detail.Contains("MaxAgentSteps"));
    }

    [Fact]
    public async Task AclDenyInOutbox_DoesNotAbortRemainingOutboxEffectsOrCascade()
    {
        // A emits an unhandled message to B (ACL deny), escalates R, and emits a handled message to B.
        // With the scheduler hook, A's outbox completes, the unhandled message drops cleanly without a divergence,
        // and the handled message still delivers to B.
        const string src = """
            org AclCascade version "1.0" {
              msg Go(id: Id)
              msg Bad(id: Id)
              msg Good(id: Id)
              role R { sla: 1h on_timeout -> expire }
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on g: Go from Env {
                  emit Bad(g.id) -> B
                  escalate R reason "note"
                  emit Good(g.id) -> B
                  done = true
                }
              }
              actor B keyed_by(id: Id) {
                state { hit: Bool = false }
                on g: Good from A { hit = true }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {4} MaxAgentSteps: {0} }
                world_emit Env : Go -> A
                invariant NoHit: always forall b in B: !b.hit
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var go = Msg("Env", "A", "Go", ("id", "K1"));
        var bad = Msg("A", "B", "Bad", ("id", "K1"));
        var good = Msg("A", "B", "Good", ("id", "K1"));
        List<VerificationStep> steps =
        [
            Step("World:Env", "emit Go", new WorldInputEvent("Env", go)),
            Step("A[K1]", "on Go", new ActorTurnEvent("A", "K1", go, [], TurnOutcome.Committed)),
            Step("B[K1]", "drop Bad", new ActorTurnEvent("B", "K1", bad, [], TurnOutcome.Dropped)),
            Step("B[K1]", "on Good", new ActorTurnEvent("B", "K1", good, [], TurnOutcome.Committed)),
        ];
        var scenario = new CounterexampleScenario("AclCascade", "V", "NoHit", "SafetyInvariant", steps, SpecSource: src);

        var result = await CounterexampleReplayer.ReplayAsync(spec, scenario);

        Assert.True(result.Reproduced, result.Describe());
        Assert.Empty(result.UnmatchedTraceSteps);
        Assert.Empty(result.Divergences);
        Assert.Contains(result.Log, e => e.Kind == "actor" && e.TraceStep == 3 && e.Detail.Contains("Dropped (ACL deny)"));
    }

    [Fact]
    public async Task LassoLivenessTrace_DetectsIntermediateSatisfaction_AndMissingSecondIterationDelivery()
    {
        // A sets done=true on Ping->Pong? Here A toggles done=true on Pong and resets done=false on Reset before loop end.
        const string toggleSrc = """
            org ToggleLasso version "1.0" {
              msg Start(id: Id)
              msg Ping(id: Id)
              msg Pong(id: Id)
              actor A keyed_by(id: Id) {
                state { done: Bool = false started: Bool = false }
                on s: Start from Env { require !started started = true emit Ping(s.id) -> B }
                on p: Pong from B {
                  done = false
                  emit Ping(p.id) -> B
                }
              }
              actor B keyed_by(id: Id) {
                state { seen: Bool = false }
                on p: Ping from A {
                  seen = true
                  emit Pong(p.id) -> A
                }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {4} MaxAgentSteps: {0} }
                world_emit Env : Start -> A
                temporal Finishes: eventually forall a in A: a.done
              }
            }
            """;
        var spec = AorgParser.Parse(toggleSrc);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(report.Passed);
        Assert.NotNull(report.LoopStartIndex);
        var scenario = CounterexampleScenario.FromReport(report, spec.Name, null, toggleSrc);

        // Spec variant 1: A sets done=true on Start? No, inside the loop: B sets a flag? Better: A has two handlers in loop:
        // Use a 2-step loop on A where step 1 sets done=true and step 2 resets done=false.
        const string transientSrc = """
            org TransientDone version "1.0" {
              msg Start(id: Id)
              msg Set(id: Id)
              msg Clear(id: Id)
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on s: Start from Env { emit Set(s.id) -> A }
                on x: Set from A { done = true emit Clear(x.id) -> A }
                on y: Clear from A { done = false emit Set(y.id) -> A }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {4} MaxAgentSteps: {0} }
                world_emit Env : Start -> A
                temporal Finishes: eventually forall a in A: a.done
              }
            }
            """;
        var start = Msg("Env", "A", "Start", ("id", "K1"));
        var set = Msg("A", "A", "Set", ("id", "K1"));
        var clear = Msg("A", "A", "Clear", ("id", "K1"));
        var transientScenario = new CounterexampleScenario("TransientDone", "V", "Finishes", "TemporalLiveness",
        [
            Step("World:Env", "emit Start", new WorldInputEvent("Env", start)),
            Step("A[K1]", "on Start", new ActorTurnEvent("A", "K1", start, [], TurnOutcome.Committed)),
            Step("A[K1]", "on Set", new ActorTurnEvent("A", "K1", set, [], TurnOutcome.Committed)),
            Step("A[K1]", "on Clear", new ActorTurnEvent("A", "K1", clear, [], TurnOutcome.Committed)),
        ], SpecSource: transientSrc, LoopStartIndex: 2);
        var transientResult = await CounterexampleReplayer.ReplayAsync(AorgParser.Parse(transientSrc), transientScenario);
        Assert.Equal(ReplayVerdict.NotReproduced, transientResult.Verdict);

        // Spec variant 2: A stops emitting on the 2nd iteration (count < 1 guard); iteration 2 misses deliveries -> Inconclusive, NOT Reproduced.
        const string stopsSrc = """
            org StopsLoop version "1.0" {
              msg Start(id: Id)
              msg Ping(id: Id)
              msg Pong(id: Id)
              actor A keyed_by(id: Id) {
                state { done: Bool = false n: Int = 0 started: Bool = false }
                on s: Start from Env { require !started started = true emit Ping(s.id) -> B }
                on p: Pong from B {
                  if n < 1 {
                    n = n + 1
                    emit Ping(p.id) -> B
                  }
                }
              }
              actor B keyed_by(id: Id) {
                state { seen: Bool = false }
                on p: Ping from A {
                  seen = true
                  emit Pong(p.id) -> A
                }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {4} MaxAgentSteps: {0} }
                world_emit Env : Start -> A
                temporal Finishes: eventually forall a in A: a.done
              }
            }
            """;
        var stopsResult = await CounterexampleReplayer.ReplayAsync(AorgParser.Parse(stopsSrc), scenario);
        Assert.Equal(ReplayVerdict.Inconclusive, stopsResult.Verdict);
        Assert.Contains(stopsResult.Divergences, d => d.Contains("missing expected delivery"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrossingReentrantWaits_ResumeInExactCheckerOrder(bool identical)
    {
        // The first turn must resume first, even if both inputs have identical payloads.
        const string src = """
            org CrossingReentrant version "1.0" {
              msg SetVal(id: Id, v: Int)
              tool T {
                effect: read_only
                op probe(v: Int) -> Int
              }
              reentrant actor A keyed_by(id: Id) {
                state { seq: Int = 0 }
                on m: SetVal from Client {
                  let r = call T.probe(m.v)
                  if seq == 1 { seq = seq + r } else { seq = r }
                }
              }
              verify V {
                bounds { Id: {"K1"} v: {1, 2} probe: {1, 2} MaxMailboxes: {4} MaxAgentSteps: {0} }
                world_emit Client : SetVal -> A
                invariant NeverThree: always forall a in A: a.seq != 3
              }
            }
            """;
        var m1 = Msg("Client", "A", "SetVal", ("id", "K1"), ("v", 1));
        var m2 = identical ? m1 : Msg("Client", "A", "SetVal", ("id", "K1"), ("v", 2));
        var scenario = new CounterexampleScenario("CrossingReentrant", "V", "NeverThree", "SafetyInvariant",
        [
            Step("World:Client", "emit SetVal(1)", new WorldInputEvent("Client", m1)),
            Step("World:Client", "emit second SetVal", new WorldInputEvent("Client", m2)),
            Step("A[K1]", "on SetVal(1) yields", new ActorTurnEvent("A", "K1", m1, [], TurnOutcome.Suspended)),
            Step("A[K1]", "second SetVal yields", new ActorTurnEvent("A", "K1", m2, [], TurnOutcome.Suspended)),
            Step("A[K1]", "resume SetVal(1)", new ActorResumeEvent("A", "K1", m1, [new EffectResult("tool", "T.probe", 1)], TurnOutcome.Committed)
                { SuspendedIndex = identical ? 0 : null }),
            Step("A[K1]", "resume second SetVal", new ActorResumeEvent("A", "K1", m2, [new EffectResult("tool", "T.probe", 2)], TurnOutcome.Committed)),
        ], SpecSource: src);

        var result = await CounterexampleReplayer.ReplayAsync(AorgParser.Parse(src), CounterexampleScenario.FromJson(scenario.ToJson()));

        Assert.True(result.Reproduced, result.Describe());
        Assert.Empty(result.UnmatchedTraceSteps);
        Assert.Empty(result.Divergences);
        var turns = result.Log.Where(e => e.Kind == "actor").ToList();
        Assert.Equal(2, turns.Count);
        Assert.Equal(3, turns[0].TraceStep); // T1 (started at step 3) finishes first
        Assert.Equal(4, turns[1].TraceStep); // T2 (started at step 4) finishes second and trips NeverThree
    }

    [Fact]
    public async Task ContinuingAgentActivation_InterleavesAtExecutionIndex_AndEnforcesContinuationBudgetAndStepCap()
    {
        // Budget = 1000 tokens: Worker emits at Turn=0 (1000 tokens), Sink runs in between, then Worker escalates on
        // budget at Turn=1 without charging a synthetic 2nd step (total stays 1000 tokens).
        const string src = """
            org ContAgent version "1.0" {
              msg Job(id: Id)
              msg Out(id: Id, seq: Int)
              role Ops { sla: 1h on_timeout -> expire }
              budget Cap { max_tokens_per_correlation: 1000 on_exceeded: escalate(Ops) }
              agent Worker {
                harness { model: tier("m"), max_turns: 5 }
                memory_groups: []
                tools: []
                decisions: []
                receives: [Job]
                emits: [Out -> Sink]
                escalates_to: Ops
                directive: "work"
              }
              actor Sink keyed_by(id: Id) {
                state { count: Int = 0 }
                on o: Out from Worker { count = count + 1 }
              }
              verify V {
                bounds { Id: {"K1"} seq: {1, 2} MaxMailboxes: {4} MaxAgentSteps: {4} AgentStepTokens: {1000} AgentStepCostUsd: {0.25} }
                world_emit Env : Job -> Worker
                invariant WithinBudget: always correlation_tokens <= 1000 && correlation_cost <= 0.25
                invariant NeverEscalates: always forall s in Sink: !s.escalated
              }
            }
            """;
        var job = Msg("Env", "Worker", "Job", ("id", "K1"));
        var out1 = Msg("Worker", "Sink", "Out", ("id", "K1"), ("seq", 1));
        List<VerificationStep> steps =
        [
            Step("World:Env", "emit Job", new WorldInputEvent("Env", job)),
            Step("Agent:Worker", "emit Out(1) [continues]", new AgentEmitEvent("Worker", job, out1, 0, 0.0, true)),
            Step("Sink[K1]", "on Out(1)", new ActorTurnEvent("Sink", "K1", out1, [], TurnOutcome.Committed)),
            Step("Budget:Cap", "budget_cap at turn 1", new AgentEscalateEvent("Worker", job, 1, "Ops", "budget:Cap")),
        ];
        var spec = AorgParser.Parse(src);

        var budgetCheck = await CounterexampleReplayer.ReplayAsync(spec,
            new CounterexampleScenario("ContAgent", "V", "WithinBudget", "SafetyInvariant", steps, SpecSource: src));
        Assert.Equal(ReplayVerdict.NotReproduced, budgetCheck.Verdict);
        Assert.Empty(budgetCheck.UnmatchedTraceSteps);
        Assert.Empty(budgetCheck.Divergences);

        var escCheck = await CounterexampleReplayer.ReplayAsync(spec,
            new CounterexampleScenario("ContAgent", "V", "NeverEscalates", "SafetyInvariant", steps, SpecSource: src));
        Assert.True(escCheck.Reproduced, escCheck.Describe());
        Assert.Empty(escCheck.UnmatchedTraceSteps);
        Assert.Empty(escCheck.Divergences);

        // Verify interleaved order: step 2 (Worker emit 1) -> step 3 (Sink actor turn) -> step 4 (Worker turn 1 escalation).
        var orderedSteps = escCheck.Log
            .Where(e => e.TraceStep is 2 or 3 or 4 && e.Kind is "agent" or "actor")
            .Select(e => e.TraceStep!.Value)
            .ToList();
        Assert.Equal([2, 3, 4], orderedSteps);

        // With MaxAgentSteps = 1, a continuing activation attempting a 2nd emit is denied atomically and escalates.
        var capSrc = src.Replace("budget Cap { max_tokens_per_correlation: 1000 on_exceeded: escalate(Ops) }", "", StringComparison.Ordinal)
            .Replace("MaxAgentSteps: {4}", "MaxAgentSteps: {1}", StringComparison.Ordinal);
        var out2 = Msg("Worker", "Sink", "Out", ("id", "K1"), ("seq", 2));
        List<VerificationStep> capSteps =
        [
            Step("World:Env", "emit Job", new WorldInputEvent("Env", job)),
            Step("Agent:Worker", "emit Out(1) [continues]", new AgentEmitEvent("Worker", job, out1, 0, 0.0, true)),
            Step("Sink[K1]", "on Out(1)", new ActorTurnEvent("Sink", "K1", out1, [], TurnOutcome.Committed)),
            Step("Agent:Worker", "emit Out(2)", new AgentEmitEvent("Worker", job, out2, 1, 0.0, false)),
        ];
        var capResult = await CounterexampleReplayer.ReplayAsync(AorgParser.Parse(capSrc),
            new CounterexampleScenario("ContAgent", "V", "NeverEscalates", "SafetyInvariant", capSteps, SpecSource: capSrc));
        Assert.True(capResult.Reproduced, capResult.Describe());
        Assert.Contains(capResult.Divergences, d => d.Contains("MAX_AGENT_STEPS"));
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
