using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>
/// Differential soundness and edge-case regression suite for `OrgModelChecker`, `TlaEmitter` + `TLC`,
/// `CompositionalVerifier`, `DecisionIntervalProver`, `ExprEvaluator`, `AorgParser`, and `SymbolicBackends`.
/// Every case below corresponds to a real verifier bug uncovered during the 355-scenario battle test.
/// </summary>
public sealed class FormalProofSoundnessTests
{
    private static void AssertBfsAndTlc(string source, bool expectedSafe, string? expectedViolation = null)
    {
        var spec = AorgParser.Parse(source);
        var verify = spec.Verifications[0];

        var bfs = OrgModelChecker.Verify(spec, verify);
        Assert.Equal(expectedSafe, bfs.Passed);
        if (!expectedSafe && expectedViolation is not null)
            Assert.Contains(expectedViolation, bfs.ViolatedProperty ?? "", StringComparison.Ordinal);

        if (TlcRunner.IsAvailable())
        {
            var tlc = TlcRunner.VerifyOrgSpec(spec, verify, timeoutSeconds: 45);
            Assert.Equal(expectedSafe, tlc.Passed);
            if (!expectedSafe && expectedViolation is not null)
                Assert.Contains(expectedViolation, tlc.ViolatedProperty ?? tlc.RawOutput, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void BuiltinFunctions_And_NegativeBounds_WorkInBfsAndTlc()
    {
        const string src = """
            org BuiltinsAndNegBounds version "1.0"
              msg Calc(id: Id, x: Int)
              extern clamped(x: Int) -> Int ensures result >= 0
              actor A[id: Id] {
                state { v: Int = 0 tags: Set<Str> = {} done: Bool = false }
                on m: Calc from Ext {
                  let r = extern clamped(m.x)
                  v = min(max(r, 0), 10)
                  tags += "ok"
                  done = true
                }
              }
              verify V {
                bounds { Id: {"K1"} x: {-5, 5} clamped: {-5, 0, 5} max_mailboxes: 3 max_agent_steps: 1 }
                input Ext: Calc -> A
                invariant BoundsAndSet: forall a in A: a.v >= 0 && a.v <= 10 && size(a.tags) <= 1 && (a.done implies not_empty(a.tags))
              }
            """;
        AssertBfsAndTlc(src, expectedSafe: true);
    }

    [Theory]
    [InlineData("Str", """if "admin" in m.tags { bad = true }""", false)]
    [InlineData("Str", """if "admin" in m.tags && !("admin" in m.tags) { bad = true }""", true)]
    [InlineData("Str", """if m.tags subset_of m.tags && size(m.tags) == 2 { bad = true }""", false)]
    // The runtime compares members by their string form, so integer elements match an integer member.
    [InlineData("Int", "if 7 in m.tags { bad = true }", false)]
    [InlineData("Bool", """if "True" in m.tags { bad = true }""", false)]
    public void ListMembership_IsCheckedOnTheListElementsInBfsAndTlc(string element, string body, bool safe)
    {
        var src = $$"""
            org ListMembership version "1.0"
              msg Go(id: Id, tags: List<{{element}}>)
              actor A[id: Id] {
                state { bad = false }
                on m: Go from Ext {
                  {{body}}
                }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 2 }
                input Ext: Go -> A
                invariant Never: forall a in A: !a.bad
              }
            """;
        AssertBfsAndTlc(src, expectedSafe: safe);
    }

    [Fact]
    public void ReentrantDoubleSpend_CaughtByBothBfsAndTlc_AndFixedByPostYieldRequire()
    {
        const string buggy = """
            org ReentBug version "1.0"
              msg Withdraw(id: Id, amt: Int)
              sandboxed tool FraudApi { check(id: Id) -> Str }
              reentrant actor Wallet[id: Id] {
                state { bal: Int = 100 }
                on w: Withdraw from Ext {
                  require bal >= w.amt
                  let r = call FraudApi.check(w.id)
                  bal = bal - w.amt
                }
              }
              verify V {
                bounds { Id: {"W1"} amt: {60, 70} check: {"OK"} max_mailboxes: 4 max_agent_steps: 1 }
                input Ext: Withdraw -> Wallet
                invariant NonNeg: forall w in Wallet: w.bal >= 0
              }
            """;
        AssertBfsAndTlc(buggy, expectedSafe: false, expectedViolation: "NonNeg");

        const string fixedSrc = """
            org ReentFixed version "1.0"
              msg Withdraw(id: Id, amt: Int)
              sandboxed tool FraudApi { check(id: Id) -> Str }
              reentrant actor Wallet[id: Id] {
                state { bal: Int = 100 }
                on w: Withdraw from Ext {
                  require bal >= w.amt
                  let r = call FraudApi.check(w.id)
                  require bal >= w.amt
                  bal = bal - w.amt
                }
              }
              verify V {
                bounds { Id: {"W1"} amt: {60, 70} check: {"OK"} max_mailboxes: 4 max_agent_steps: 1 }
                input Ext: Withdraw -> Wallet
                invariant NonNeg: forall w in Wallet: w.bal >= 0
              }
            """;
        AssertBfsAndTlc(fixedSrc, expectedSafe: true);
    }

    [Fact]
    public void ReentrantPreYieldDraftDoesNotLeak_And_ExternEnsuresRespectedOnResume()
    {
        const string src = """
            org ReentDraftAndExtern version "1.0"
              msg Go(id: Id)
              extern pos() -> Int ensures result >= 0
              reentrant actor A[id: Id] {
                state { dirty: Bool = false v: Int = 0 }
                on g: Go from Ext {
                  dirty = true
                  let r = extern pos()
                  v = r
                  require false
                }
              }
              verify V {
                bounds { Id: {"K1"} pos: {-10, 5} max_mailboxes: 3 max_agent_steps: 1 }
                input Ext: Go -> A
                invariant CleanAndNonNeg: forall a in A: !a.dirty && a.v >= 0
              }
            """;
        AssertBfsAndTlc(src, expectedSafe: true);
    }

    [Fact]
    public async Task RepeatedWorldInput_UsesFreshEnvelopesUpToTheCap_InBfsTlcAndReplay()
    {
        foreach (int cap in new[] { 1, 2 })
        {
            var source = $$"""
                org Repeat version "1.0"
                  msg Ping(id: Id)
                  actor A[id: Id] {
                    state { n: Int = 0 }
                    on p: Ping from Client { n = n + 1 }
                  }
                  verify V {
                    bounds { Id: {"K"} max_world_inputs_per_key: {{cap}} }
                    input Client: Ping -> A
                    invariant Once: forall a in A: a.n <= 1
                  }
                """;
            var spec = AorgParser.Parse(source);
            var verify = spec.Verifications.Single();
            var bfs = OrgModelChecker.Verify(spec, verify);
            Assert.Equal(cap == 1, bfs.Passed);
            if (cap == 2)
            {
                Assert.Equal("Once", bfs.ViolatedProperty);
                var inputs = bfs.CounterexampleTrace!.Select(s => s.Event).OfType<WorldInputEvent>().ToList();
                Assert.Equal(2, inputs.Count);
                Assert.All(inputs, w => Assert.Equal("K", w.Message.Payload["id"]));
                var scenario = CounterexampleScenario.FromReport(bfs, spec.Name, null, source);
                var replay = await CounterexampleReplayer.ReplayAsync(spec, CounterexampleScenario.FromJson(scenario.ToJson()));
                Assert.True(replay.Reproduced, replay.Describe());
                Assert.Empty(replay.Divergences);
            }

            if (!TlcRunner.IsAvailable()) continue;
            foreach (bool typed in new[] { false, true })
            {
                var tlc = TlcRunner.VerifyOrgSpec(spec, verify, workers: 1, snowcatTyped: typed);
                Assert.Null(tlc.BackendError);
                Assert.Equal(bfs.Passed, tlc.Passed);
                if (cap == 2)
                {
                    Assert.Equal("Once", tlc.Counterexample?.AorgProperty);
                    Assert.Equal(2, tlc.Counterexample!.Steps.Count(s => s.Principal == "World:Client"));
                }
            }
        }
    }

    [Fact]
    public void WorldFairness_ExhaustsEachDeclarationAndKey_ButDoesNotForceDistinctValues()
    {
        const string src = """
            org Inputs version "1.0"
              msg Ping(id: Id, mark: Bool)
              actor A[id: Id] {
                state { n: Int = 0 marked: Bool = false }
                on p: Ping from Client | Other { n = n + 1 if p.mark { marked = true } }
              }
              verify V {
                bounds { Id: {"K1", "K2"} max_world_inputs_per_key: 2 max_mailboxes: 1 }
                input Client: Ping -> A
                input Other: Ping -> A
                invariant Cap: forall a in A: a.n <= 4
                temporal Full: eventually forall a in A: a.n == 4
              }
            """;
        AssertBfsAndTlc(src, expectedSafe: true);
        var spec = AorgParser.Parse(src.Replace("a.n == 4", "a.marked"));
        var verify = spec.Verifications.Single();
        var report = OrgModelChecker.Verify(spec, verify);
        Assert.Equal("TemporalLiveness", report.FailureKind);
        Assert.Equal("Full", report.ViolatedProperty);
        if (TlcRunner.IsAvailable())
            Assert.Equal("Full", TlcRunner.VerifyOrgSpec(spec, verify).Counterexample?.AorgProperty);
    }

    [Fact]
    public void OptionalWorldInputsStillExploreEverySafetyTransition()
    {
        const string source = """
            org Inputs version "1"
              msg Ping(id: Id)
              actor A[id: Id] {
                state { n: Int = 0 }
                on p: Ping from Client { n = n + 1 }
              }
              verify V {
                bounds { Id: {"A", "B"} }
                input Client: Ping -> A optional
                invariant Once: forall a in A: a.n <= 1
              }
            """;
        AssertBfsAndTlc(source, expectedSafe: false, "Once");
        var spec = AorgParser.Parse(source.Replace("a.n <= 1", "a.n <= 2"));
        var verify = spec.Verifications.Single();
        var optional = OrgModelChecker.Verify(spec, verify);
        var fair = OrgModelChecker.Verify(spec, verify with { ExternalEmits = [verify.ExternalEmits.Single() with { Optional = false }] });
        Assert.True(optional.Passed && fair.Passed);
        Assert.Equal((fair.ExploredStates, fair.TransitionsExplored), (optional.ExploredStates, optional.TransitionsExplored));
        Assert.Equal(fair.Reductions, optional.Reductions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OptionalWorldInputPermitsSilenceAtAStopOrOnAFairCycle(bool spin)
    {
        string source = $$"""
            org Jobs version "1"
              msg Begin(id: Id)
              msg Spin(id: Id)
              msg Finish(id: Id)
              actor Job[id: Id] {
                state { started: Bool = false done: Bool = false }
                on b: Begin from Client { started = true {{(spin ? "emit Spin(b.id) -> Job" : "")}} }
                on s: Spin from Job { emit Spin(s.id) -> Job }
                on f: Finish from Client { done = true }
              }
              verify V {
                bounds { Id: {"A"} max_world_inputs_per_key: 1 }
                input Client: Begin -> Job fair
                input Client: Finish -> Job optional
                temporal Completes: eventually forall j in Job: j.done
              }
            """;
        foreach (bool optional in new[] { false, true })
        {
            var text = optional ? source : source.Replace("optional", "fair");
            var spec = AorgParser.Parse(text);
            var verify = spec.Verifications.Single();
            var bfs = OrgModelChecker.Verify(spec, verify, failOnVacuity: true);
            Assert.Equal(!optional, bfs.Passed);
            if (optional)
            {
                Assert.Equal("Completes", bfs.ViolatedProperty);
                Assert.Equal(spin, bfs.LoopStartIndex.HasValue);
                Assert.Equal("Begin", Assert.Single(bfs.CounterexampleTrace!.Select(s => s.Event).OfType<WorldInputEvent>()).Message.MsgType);
                if (!spin) Assert.Contains(bfs.Warnings!, w => w.Contains("only optional steps"));
            }
            if (TlcRunner.IsAvailable())
            {
                var tlc = TlcRunner.VerifyOrgSpec(spec, verify, workers: 1, snowcatTyped: spin);
                Assert.Null(tlc.BackendError);
                Assert.Equal(bfs.Passed, tlc.Passed);
                if (optional) Assert.Equal("Completes", tlc.Counterexample?.AorgProperty);
            }

            var response = AorgParser.Parse(text.Replace("eventually forall j in Job: j.done", "forall j in Job: whenever j.started eventually j.done"));
            var pending = OrgModelChecker.Verify(response, response.Verifications.Single(), failOnVacuity: true);
            Assert.Equal(!optional, pending.Passed);
            if (optional)
            {
                Assert.Equal("Job[A]", pending.MonitorViolation!.Instance);
                Assert.Equal(spin, pending.LoopStartIndex.HasValue);
                if (!spin) Assert.Contains(pending.Warnings!, w => w.Contains("only optional steps"));
            }
            else Assert.Equal(1, pending.Coverage!.TriggerCounts["Completes"]);
        }
    }

    [Fact]
    public void RepeatedWorldInput_TwoIdenticalParkedTurnsMustBothResume()
    {
        var spec = AorgParser.Parse("""
            org Parked version "1.0"
              msg Ping(id: Id)
              readonly tool Probe { check(id: Id) -> Bool }
              reentrant actor A[id: Id] {
                state { n: Int = 0 }
                on p: Ping from Client { call Probe.check(p.id) n = n + 1 }
              }
              verify V {
                bounds { Id: {"K"} max_world_inputs_per_key: 2 }
                input Client: Ping -> A
                temporal Both: eventually forall a in A: a.n == 2
              }
            """);
        var verify = spec.Verifications.Single();
        Assert.True(OrgModelChecker.Verify(spec, verify).Passed);
        if (!TlcRunner.IsAvailable()) return;
        foreach (bool typed in new[] { false, true })
        {
            var tlc = TlcRunner.VerifyOrgSpec(spec, verify, snowcatTyped: typed);
            Assert.True(tlc.Passed, tlc.BackendError ?? tlc.RawOutput);
        }
    }

    [Fact]
    public void WorldEmitExploresAllPayloadsAndKeys_CatchingMultiKeyBudgetAndRaceBugs()
    {
        const string multiKeyCostBug = """
            org MultiKeyCost version "1.0"
              msg Run(id: Id)
              irreversible tool PaidApi { exec(id: Id) -> Str cost_usd: 0.60 }
              actor Desk[id: Id] {
                state { ran: Bool = false }
                on r: Run from Ext { require !ran call PaidApi.exec(r.id) ran = true }
              }
              verify V {
                bounds { Id: {"K1", "K2"} max_mailboxes: 4 max_agent_steps: 1 }
                input Ext: Run -> Desk
                invariant Under1: correlation_cost <= 0.50
              }
            """;
        AssertBfsAndTlc(multiKeyCostBug, expectedSafe: false, expectedViolation: "Under1");
        // Each key's request is its own correlation, so the two $0.60 calls never add up to one $1.20 correlation.
        // (The TLA+ backend still sums spend across requests; see the per-correlation follow-up.)
        Assert.True(VerifyBfs(multiKeyCostBug.Replace("<= 0.50", "<= 1.00")).Passed);

        const string multiKeyLiveness = """
            org MultiKeyLive version "1.0"
              msg Go(id: Id)
              actor A[id: Id] {
                state { done: Bool = false }
                on g: Go from Ext { done = true }
              }
              verify V {
                bounds { Id: {"K1", "K2"} max_mailboxes: 4 max_agent_steps: 1 }
                input Ext: Go -> A
                temporal AllDone: eventually forall a in A: a.done
              }
            """;
        AssertBfsAndTlc(multiKeyLiveness, expectedSafe: true);
    }

    [Fact]
    public void InlineJudgeThresholds_ScoreMidLevels_ChoiceConfidence_And_FloatMath_AreSound()
    {
        const string inlineJudgeBug = """
            org InlineJudgeBug version "1.0"
              msg Sub(id: Id, txt: Str)
              judge RiskJ(txt: Str) {
                model: decision_tier("fast")
                questions {
                  risk: noul("risk")
                  sev: score ["None", "Low", "Med", "High"]
                  cat: choice { A: "a", B: "b" }
                }
              }
              actor A[id: Id] {
                state { bad: Bool = false }
                on s: Sub from Ext {
                  let j = judge RiskJ(s.txt)
                  if j.risk > 0.95 || j.sev.score == 2 || (j.cat.value == "B" && j.cat.confidence < 0.40) { bad = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 3 max_agent_steps: 1 }
                input Ext: Sub -> A
                invariant NoBad: forall a in A: !a.bad
              }
            """;
        AssertBfsAndTlc(inlineJudgeBug, expectedSafe: false, expectedViolation: "NoBad");

        const string floatArithBug = """
            org FloatMathBug version "1.0"
              msg Step(id: Id)
              actor A[id: Id] {
                state { score: Float = 0.3 }
                on s: Step from Ext { score = score + 0.3 }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 2 max_agent_steps: 1 }
                input Ext: Step -> A
                invariant BelowHalf: forall a in A: a.score <= 0.5
              }
            """;
        AssertBfsAndTlc(floatArithBug, expectedSafe: false, expectedViolation: "BelowHalf");
    }

    [Fact]
    public async Task ScoreJudgeQuestion_ConfidenceAndScoreShape_MatchAcrossBfsTlcAndRuntimeReplay()
    {
        const string unsafeProbe = """
            org ScoreConfidenceProbe version "1.0"
              msg Sub(id: Id, txt: Str)
              judge SevJ(txt: Str) {
                model: decision_tier("fast")
                questions {
                  sev: score ["None", "Low", "Med", "High"]
                }
              }
              actor A[id: Id] {
                state { bad: Bool = false }
                on s: Sub from Ext {
                  let j = judge SevJ(s.txt)
                  if j.sev.score == 2 && j.sev.confidence < 0.35 { bad = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 3 max_agent_steps: 1 }
                input Ext: Sub -> A
                invariant NoBad: forall a in A: !a.bad
              }
            """;
        AssertBfsAndTlc(unsafeProbe, expectedSafe: false, expectedViolation: "NoBad");

        var spec = AorgParser.Parse(unsafeProbe);
        var verify = spec.Verifications[0];
        var bfs = OrgModelChecker.Verify(spec, verify);
        Assert.False(bfs.Passed);
        Assert.NotNull(bfs.CounterexampleTrace);
        Assert.NotEmpty(bfs.CounterexampleTrace);
        var scenario = new CounterexampleScenario(
            spec.Name, verify.Name, bfs.ViolatedProperty!, bfs.FailureKind ?? "SafetyInvariant",
            bfs.CounterexampleTrace, SpecSource: unsafeProbe);
        var replay = await CounterexampleReplayer.ReplayAsync(spec, scenario);
        Assert.True(replay.Reproduced, replay.Describe());
        Assert.Empty(replay.Divergences);

        const string stickyFlags = """
            org ScoreConfidenceSafe version "1.0"
              msg Sub(id: Id, txt: Str)
              judge SevJ(txt: Str) {
                model: decision_tier("fast")
                questions {
                  sev: score ["None", "Low", "Med", "High"]
                }
              }
              actor A[id: Id] {
                state {
                  auto_approved: Bool = false
                  low_conf_seen: Bool = false
                }
                on s: Sub from Ext {
                  let j = judge SevJ(s.txt)
                  if j.sev.confidence < 0.35 {
                    low_conf_seen = true
                  } else {
                    if j.sev.score >= 2 { auto_approved = true }
                  }
                }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 3 max_agent_steps: 1 }
                input Ext: Sub -> A
                invariant NeverAutoApproveOnLowConfidence: forall a in A: !(a.auto_approved && a.low_conf_seen)
              }
            """;
        // Two answers for the same submission can otherwise set both sticky flags.
        AssertBfsAndTlc(stickyFlags, expectedSafe: false, expectedViolation: "NeverAutoApproveOnLowConfidence");
        AssertBfsAndTlc(stickyFlags.Replace("let j = judge", "require !auto_approved && !low_conf_seen let j = judge"), expectedSafe: true);
    }

    [Fact]
    public void EmittedSetPayload_IsSnapshotAtEmitTime()
    {
        const string src = """
            org EmitAlias version "1.0"
              msg Go(id: Id)
              msg Snap(id: Id, tags: Set<Str>)
              actor A[id: Id] {
                state { tags: Set<Str> = {} }
                on g: Go from Ext {
                  tags = {}
                  tags += "a"
                  emit Snap(g.id, tags) -> B
                  tags += "b"
                }
              }
              actor B[id: Id] {
                state { seen: Int = 0 }
                on s: Snap from A { seen = size(s.tags) }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 4 max_agent_steps: 1 }
                input Ext: Go -> A
                invariant SnapshotAtEmit: forall b in B: b.seen <= 1
                temporal Delivered: eventually forall b in B: b.seen == 1
              }
            """;
        var spec = AorgParser.Parse(src);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(report.Passed, report.ViolatedProperty);
    }

    [Fact]
    public void StatesDifferingOnlyInSetPayloads_AreNotMergedByFingerprint()
    {
        const string src = """
            org SetPayloadFingerprint version "1.0"
              msg Go(id: Id)
              msg Snap(id: Id, tags: Set<Str>)
              pure tool Oracle { pick(id: Id) -> Str }
              actor A[id: Id] {
                state { done: Bool = false }
                on g: Go from Ext {
                  let r = call Oracle.pick(g.id)
                  emit Snap(g.id, {r}) -> B
                  done = true
                }
              }
              actor B[id: Id] {
                state { bad: Bool = false }
                on s: Snap from A { bad = "y" in s.tags }
              }
              verify V {
                bounds { Id: {"K1"} pick: {"x", "y"} max_mailboxes: 4 max_agent_steps: 1 }
                input Ext: Go -> A
                invariant NeverY: forall b in B: !b.bad
              }
            """;
        var spec = AorgParser.Parse(src);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(report.Passed);
        Assert.Contains("NeverY", report.ViolatedProperty ?? "");
    }

    [Fact]
    public void SetPayloadsWithCommaElements_AreNotMergedByFingerprint()
    {
        const string src = """
            org CommaSetFingerprint version "1.0"
              msg Go(id: Id)
              msg Snap(id: Id, tags: Set<Str>)
              pure tool Oracle { pick(id: Id) -> Str }
              actor A[id: Id] {
                state { done: Bool = false }
                on g: Go from Ext {
                  let r = call Oracle.pick(g.id)
                  if r == "a" { emit Snap(g.id, {r, "b"}) -> B } else { emit Snap(g.id, {r}) -> B }
                  done = true
                }
              }
              actor B[id: Id] {
                state { bad: Bool = false }
                on s: Snap from A { bad = size(s.tags) == 1 }
              }
              verify V {
                bounds { Id: {"K1"} pick: {"a", "a,b"} max_mailboxes: 4 max_agent_steps: 1 }
                input Ext: Go -> A
                invariant NeverSingleton: forall b in B: !b.bad
              }
            """;
        var spec = AorgParser.Parse(src);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(report.Passed);
        Assert.Contains("NeverSingleton", report.ViolatedProperty ?? "");
    }

    [Fact]
    public void TunableEnvelope_And_IncompleteDecisionTable_AreSoundInBothVerifiers()
    {
        const string tunableBug = """
            org TunableBug version "1.0"
              msg Check(id: Id, risk: Float)
              decision GateDec(r: Float) -> Str first {
                r >= tunable(0.50, 0.20..0.90) => "Block"
                else => "Allow"
              }
              actor Gate[id: Id] {
                state { allowed_risk: Float = 0.0 allowed: Bool = false }
                on c: Check from Ext {
                  let d = GateDec(c.risk)
                  if d == "Allow" { allowed = true allowed_risk = c.risk }
                }
              }
              verify V {
                bounds { Id: {"K1"} risk: {0.30, 0.70} max_mailboxes: 3 max_agent_steps: 1 }
                input Ext: Check -> Gate
                invariant MaxRisk: forall g in Gate: g.allowed implies g.allowed_risk < 0.60
              }
            """;
        AssertBfsAndTlc(tunableBug, expectedSafe: false, expectedViolation: "MaxRisk");

        const string partialDecisionBug = """
            org PartialDecBug version "1.0"
              msg Go(id: Id, x: Int)
              decision Partial(x: Int) -> Str first {
                x == 1 => "One"
              }
              actor A[id: Id] {
                state { res: Str = "init" }
                on g: Go from Ext { let r = Partial(g.x) res = r }
              }
              verify V {
                bounds { Id: {"K1"} x: {1, 2} max_mailboxes: 3 max_agent_steps: 1 }
                input Ext: Go -> A
                invariant AlwaysOne: forall a in A: a.res == "init" || a.res == "One"
              }
            """;
        AssertBfsAndTlc(partialDecisionBug, expectedSafe: false, expectedViolation: "AlwaysOne");
    }

    [Fact]
    public void LivelockWithEscapeEdge_And_CyclicSlaEscalation_FailLiveness()
    {
        const string livelock = """
            org LivelockEsc version "1.0"
              msg Spin(id: Id)
              sandboxed tool Coin { flip(id: Id) -> Str }
              actor A[id: Id] {
                state { done: Bool = false }
                on s: Spin from Ext | A {
                  let r = call Coin.flip(s.id)
                  if r == "Heads" { done = true } else { emit Spin(s.id) -> A }
                }
              }
              verify V {
                bounds { Id: {"K1"} flip: {"Heads", "Tails"} max_mailboxes: 3 max_agent_steps: 1 }
                input Ext: Spin -> A
                temporal AlwaysDone: eventually forall a in A: a.done
              }
            """;
        AssertBfsAndTlc(livelock, expectedSafe: false);

        const string cyclicSla = """
            org CyclicSla version "1.0"
              msg Pay(id: Id)
              task ApprovePay(id: Id) { prompt "Approve?" response { approved: Bool } authorizes when approved }
              role RoleA sla 1h timeout escalate(RoleB)
              role RoleB sla 1h timeout escalate(RoleA)
              actor Gate[id: Id] {
                state { paid: Bool = false }
                on p: Pay from Ext { assign ApprovePay(id) -> {RoleA} on_hash "H1" }
                on ap: ApprovePay from RoleA | RoleB { require ap.approved paid = true }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 4 max_agent_steps: 1 }
                input Ext: Pay -> Gate
                temporal Terminates: eventually forall g in Gate: g.paid || g.escalated
              }
            """;
        AssertBfsAndTlc(cyclicSla, expectedSafe: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StashAfterTool_PreservesTheWaitingBranchAndChargesRetries(bool reentrant)
    {
        var source = $$"""
            org Deferred
              msg Go(id: Id)
              msg Open(id: Id)
              sandboxed tool Probe { ready(id: Id) -> Bool cost_usd: 0.60 }
              {{(reentrant ? "reentrant " : "")}}actor Worker[id: Id] {
                state { opened: Bool = false done: Bool = false }
                on g: Go from Ext {
                  let ok = call Probe.ready(g.id)
                  stash_until ok
                  done = true
                }
                on o: Open from Ext { opened = true }
              }
              verify V {
                bounds { Id: {"K"} ready: {true, false} max_world_inputs_per_key: 1 }
                input Ext: Go -> Worker
                temporal Completes: eventually forall w in Worker: w.done
              }
            """;
        var result = ProofCertifier.Certify(AorgParser.Parse(source), failOnVacuity: true);
        Assert.Null(result.Certificate);
        var report = result.FailedModel!.Value.Report;
        Assert.Equal("TemporalLiveness", report.FailureKind);
        var last = Assert.IsType<ActorTurnEvent>(report.CounterexampleTrace!.Last().Event);
        Assert.Equal(TurnOutcome.Stashed, last.Outcome);
        if (TlcRunner.IsAvailable())
        {
            var spec = AorgParser.Parse(source);
            foreach (bool typed in new[] { false, true })
            {
                var tlc = TlcRunner.VerifyOrgSpec(spec, spec.Verifications.Single(), snowcatTyped: typed);
                Assert.Null(tlc.BackendError);
                Assert.Equal("Completes", tlc.Counterexample?.AorgProperty);
            }
        }

        var retry = source.Replace("stash_until ok", "stash_until opened")
            .Replace("temporal Completes: eventually forall w in Worker: w.done",
                "input Ext: Open -> Worker invariant Cheap: correlation_cost <= 1.00");
        AssertBfsAndTlc(retry, expectedSafe: false, "Cheap");
        AssertBfsAndTlc(retry.Replace("1.00", "1.20"), expectedSafe: true);
    }

    [Fact]
    public void FourOverlappingTurns_ExposeRaceOrFailClosedAtSuspensionLimit()
    {
        const string source = """
            org Overlap
              msg Go(id: Id)
              sandboxed tool Probe { ready(id: Id) -> Bool }
              reentrant actor Worker[id: Id] {
                state { n: Int = 0 }
                on g: Go from Ext {
                  require n == 0
                  let ok = call Probe.ready(g.id)
                  n = n + 1
                }
              }
              verify V {
                bounds { Id: {"K"} max_world_inputs_per_key: 4 }
                input Ext: Go -> Worker
                invariant AtMostThree: forall w in Worker: w.n <= 3
              }
            """;
        AssertBfsAndTlc(source, expectedSafe: false, "AtMostThree");
        var safe = source.Replace("<= 3", "<= 4");
        var cert = ProofCertifier.Certify(AorgParser.Parse(safe)).Certificate!;
        Assert.Equal("4", cert.Bounds.Single().EffectiveLimits!["MaxSuspendedTurns"]);
        var limited = AorgParser.Parse(safe.Replace("bounds {", "bounds { max_suspended_turns: 2"));
        var result = ProofCertifier.Certify(limited);
        Assert.Null(result.Certificate);
        Assert.Equal("StateLimitExceeded", result.FailedModel!.Value.Report.FailureKind);
        Assert.Contains("MaxSuspendedTurns=2", result.FailedModel.Value.Report.ViolatedProperty);
        if (!TlcRunner.IsAvailable()) return;
        foreach (bool typed in new[] { false, true })
        {
            var tlc = TlcRunner.VerifyOrgSpec(limited, limited.Verifications[0], snowcatTyped: typed);
            Assert.Null(tlc.BackendError);
            Assert.Contains("SuspensionLimitExceeded", tlc.ViolatedProperty);
        }
    }

    [Fact]
    public void MultiWorldEmitStashUntil_PreservesMsgTypeSenderAndLiveness()
    {
        const string src = """
            org StashExact version "1.0"
              msg Unlock(id: Id)
              msg Act(id: Id)
              actor A[id: Id] {
                state { ready: Bool = false adminRan: Bool = false userRan: Bool = false }
                on m: Unlock from Ext { ready = true }
                on m: Act from Admin { adminRan = true }
                on m: Act from User {
                  stash_until ready
                  userRan = true
                }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 4 max_agent_steps: 1 }
                input User: Act -> A
                input Ext: Unlock -> A
                invariant NoAdminSpoof: forall a in A: !a.adminRan
                temporal UserRuns: eventually forall a in A: a.userRan
              }
            """;
        AssertBfsAndTlc(src, expectedSafe: true);
    }

    [Fact]
    public void AgentPreservesTimersAndReminders_And_EnforcesBudgetsAndMaxSteps()
    {
        const string agentTimerBug = """
            org AgentKeepsTimer version "1.0"
              msg Start(id: Id)
              msg Done(id: Id)
              role Ops sla 1h timeout expire
              agent Bot {
                model "m" turns 2
                receives Start
                emits Done -> Gate
                escalates Ops
                "work"
              }
              actor Gate[id: Id] {
                state { agent_done: Bool = false boom: Bool = false }
                on s: Start from Ext { timer late after 1m emit Start(s.id) -> Bot }
                on d: Done from Bot { agent_done = true }
                on timer late { if agent_done { boom = true } }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 4 max_agent_steps: 2 }
                input Ext: Start -> Gate
                invariant NoBoom: forall g in Gate: !g.boom
              }
            """;
        AssertBfsAndTlc(agentTimerBug, expectedSafe: false, expectedViolation: "NoBoom");

        const string budgetCapSafe = """
            org BudgetCapTlc version "1.0"
              msg Loop(id: Id)
              role Ops sla 1h timeout expire
              budget Tight { max_usd_per_correlation: 0.50 on_exceeded: escalate(Ops) }
              agent Bot {
                model "m" turns 5
                receives Loop
                emits Loop -> Gate
                escalates Ops
                "loop"
              }
              actor Gate[id: Id] {
                state { n: Int = 0 }
                on l: Loop from Ext | Bot { n = n + 1 emit Loop(l.id) -> Bot }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 4 max_agent_steps: 5 }
                input Ext: Loop -> Gate
                invariant UnderCap: correlation_cost <= 0.50 && agent_steps <= 5
              }
            """;
        AssertBfsAndTlc(budgetCapSafe, expectedSafe: true);
    }

    [Fact]
    public void RepeatingReminders_ExploreMultipleTicks_And_CancelInOnMHandler()
    {
        const string twoTickBug = """
            org Repeat2Bug version "1.0"
              msg Open(id: Id)
              actor A[id: Id] {
                state { ticks: Int = 0 }
                on m: Open from Ext { reminder hb after 1m every 1m }
                on reminder hb { ticks = ticks + 1 }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 3 max_agent_steps: 1 }
                input Ext: Open -> A
                invariant AtMostOne: forall a in A: a.ticks <= 1
              }
            """;
        AssertBfsAndTlc(twoTickBug, expectedSafe: false, expectedViolation: "AtMostOne");

        const string cancelOnM = """
            org CancelOnMSafe version "1.0"
              msg Open(id: Id)
              msg Close(id: Id)
              actor A[id: Id] {
                state { ticks: Int = 0 closed: Bool = false }
                on m: Open from Ext { reminder hb after 1m every 1m }
                on m: Close from Ext { closed = true cancel reminder hb }
                on reminder hb {
                  ticks = ticks + 1
                  if ticks >= 2 { cancel reminder hb }
                }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 4 max_agent_steps: 1 }
                input Ext: Open -> A
                input Ext: Close -> A
                temporal Terminates: eventually forall a in A: a.closed || a.ticks == 2
              }
            """;
        AssertBfsAndTlc(cancelOnM, expectedSafe: true);
    }

    [Fact]
    public void TlaEmitter_HandlesKeywords_InternalNames_ZeroFieldMsgs_ReassignedLocals_And_ApalacheTypes()
    {
        const string src = """
            org AdversarialTla version "1.0"
              msg Ping()
              msg Go(id: Id, DOMAIN: Int)
              actor S {
                state { hits: Int = 0 }
                on msg: Ping from Ext { hits = hits + 1 }
              }
              actor A[id: Id] {
                state { DOMAIN: Int = 0 }
                on key: Go from Ext {
                  require key.DOMAIN <= 2
                  tmp = key.DOMAIN
                  tmp = tmp + 1
                  DOMAIN = tmp
                }
              }
              verify V {
                bounds { Id: {"K1"} DOMAIN: {1, 2} max_mailboxes: 4 max_agent_steps: 1 }
                input Ext: Ping -> S
                input Ext: Go -> A
                invariant SafeA: forall k in A: k.DOMAIN <= 3
                invariant SafeS: forall s in S: s.hits <= 1
              }
            """;
        AssertBfsAndTlc(src, expectedSafe: false, expectedViolation: "SafeS");
        AssertBfsAndTlc(src.Replace("hits = hits + 1", "require hits == 0 hits = hits + 1"), expectedSafe: true);

        var spec = AorgParser.Parse(src);
        var typed = SymbolicBackends.EmitTypedTlaModule(spec, spec.Verifications[0]);
        Assert.Contains("@type: Int -> Int;\nVARIABLE worldFired", typed.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void MailboxLimitExceeded_And_UninstantiatedKeyedActors_FailClosed()
    {
        const string mbOverflow = """
            org MbOverflow version "1.0"
              msg Start(id: Id)
              msg Bad(id: Id)
              actor A[id: Id] {
                state { s: Bool = false }
                on m: Start from Ext { s = true emit Bad(m.id) -> B emit Bad(m.id) -> B }
              }
              actor B[id: Id] {
                state { bad: Bool = false }
                on m: Bad from A { bad = true }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 1 max_agent_steps: 1 }
                input Ext: Start -> A
                invariant NeverBad: forall b in B: !b.bad
              }
            """;
        var spec = AorgParser.Parse(mbOverflow);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(rep.Passed);
        Assert.Equal("MailboxLimitExceeded", rep.FailureKind);

        const string dormantBad = """
            org DormantBad version "1.0"
              msg Go(id: Id)
              actor Active[id: Id] { state { ok: Bool = true } on g: Go from Ext { ok = true } }
              actor Dormant[id: Id] { state { bad: Bool = true } on g: Go from Active { bad = false } }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 2 max_agent_steps: 1 }
                input Ext: Go -> Active
                invariant DormantClean: forall d in Dormant: !d.bad
              }
            """;
        AssertBfsAndTlc(dormantBad, expectedSafe: false, expectedViolation: "DormantClean");
    }

    [Fact]
    public void CompositionalVerifier_RejectsCycles_AgentViolations_SplitBudgetBreach_And_OrphanActors()
    {
        // 1. Circular assume-guarantee
        const string circular = """
            org CompCycle version "1.0"
              msg In(id: Id)
              actor A1[id: Id] { state { x: Int = 0 } on m: In from Ext { x = 1 } }
              actor A2[id: Id] { state { x: Int = 0 } on m: In from Ext { x = 1 } }
              domain D1 { actors: [A1] assumes: [G2] guarantees: [G1] }
              domain D2 { actors: [A2] assumes: [G1] guarantees: [G2] }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 3 max_agent_steps: 1 }
                input Ext: In -> A1
                input Ext: In -> A2
                invariant Ok: forall a in A1: a.x <= 1
              }
            """;
        var s1 = AorgParser.Parse(circular);
        var r1 = CompositionalVerifier.Verify(s1, s1.Verifications[0]);
        Assert.False(r1.Passed);
        Assert.Contains(r1.UnmatchedAssumptions, u => u.Contains("Circular", StringComparison.OrdinalIgnoreCase));

        // 2. Cross-domain summed cost exceeds global cap
        const string splitCost = """
            org CompSplitCost version "1.0"
              msg In(id: Id)
              msg Mid(id: Id)
              sandboxed tool T1 { a(id: Id) -> Str cost_usd: 0.80 }
              sandboxed tool T2 { b(id: Id) -> Str cost_usd: 0.80 }
              actor A1[id: Id] { state { d: Bool = false } on m: In from Ext { call T1.a(m.id) d = true emit Mid(m.id) -> A2 } }
              actor A2[id: Id] { state { d: Bool = false } on m: Mid from A1 { call T2.b(m.id) d = true } }
              domain D1 { actors: [A1] exports: [Mid] guarantees: [G1] }
              domain D2 { actors: [A2] imports: [Mid] assumes: [G1] }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 4 max_agent_steps: 1 }
                input Ext: In -> A1
                invariant Under1: correlation_cost <= 1.00
              }
            """;
        var s2 = AorgParser.Parse(splitCost);
        var r2 = CompositionalVerifier.Verify(s2, s2.Verifications[0]);
        Assert.False(r2.Passed);
        Assert.True(r2.Inconclusive);
        Assert.Empty(r2.UnmatchedAssumptions);
        Assert.Contains(r2.InconclusiveReasons, u => u.Contains("Under1", StringComparison.Ordinal));

        // 3. Unassigned actor invariant checked via residual pass
        const string orphan = """
            org CompOrphan version "1.0"
              msg In(id: Id)
              actor Good[id: Id] { state { ok: Bool = true } on m: In from Ext { ok = true } }
              actor Rogue[id: Id] { state { bad: Bool = false } on m: In from Ext { bad = true } }
              domain D1 { actors: [Good] guarantees: [G1] }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 3 max_agent_steps: 1 }
                input Ext: In -> Good
                input Ext: In -> Rogue
                invariant NoBad: forall r in Rogue: !r.bad
              }
            """;
        var s3 = AorgParser.Parse(orphan);
        var r3 = CompositionalVerifier.Verify(s3, s3.Verifications[0]);
        Assert.False(r3.Passed);
        Assert.Contains(r3.Domains, d => d.DomainName == "__unassigned__" && !d.Passed);
    }

    // Issue #260: domain projections over-approximate the org, so they must never reject a spec the whole-org check passes.
    private static readonly Dictionary<string, string> CorrectDomainSpecs = new()
    {
        ["PredicateAssume"] = """
            org Cmp1 version "1.0"
            msg Order(id: Id, amount: Int)
            msg Approved(id: Id, amount: Int)
            actor Intake[id: Id] {
              state { done: Bool = false }
              on o: Order from Customer {
                require !done && o.amount > 0
                done = true
                emit Approved(id, o.amount) -> Ship
              }
            }
            actor Ship[id: Id] {
              state { shipped: Int = 1 }
              on a: Approved from Intake { shipped = a.amount }
            }
            domain D1 {
              exports: [Approved]
              actors: [Intake]
              guarantee Pos: forall m in Approved: m.amount > 0
            }
            domain D2 {
              imports: [Approved]
              actors: [Ship]
              assume PosIn: forall m in Approved: m.amount > 0
            }
            verify V {
              input Customer: Order -> Intake
              invariant ShippedPos: forall s in Ship: s.shipped > 0
            }
            """,
        ["SummedBudgets"] = """
            org CSum version "1.0"
            msg Ask(id: Id, q: Str)
            msg AskB(id: Id, q: Str)
            msg Done(id: Id)
            role Boss sla 1h timeout expire
            agent G1 { model "fast" turns 1 receives Ask emits Done -> External escalates Boss "a" }
            agent G2 { model "fast" turns 1 receives AskB emits Done -> External escalates Boss "b" }
            domain D1 { agents: [G1] }
            domain D2 { agents: [G2] }
            verify V {
              bounds { max_agent_steps: 1 }
              input Ext: Ask -> G1
              input Ext: AskB -> G2
              invariant Cost: correlation_cost <= 0.25
              invariant Steps: agent_steps <= 1
            }
            """,
        ["OutsideMailbox"] = """
            org Stuck version "1.0"
            msg Start(id: Id)
            msg X(id: Id)
            msg Ack(id: Id)
            msg Y(id: Id)
            actor A[id: Id] {
              state { n: Int = 0 }
              on s: Start from Ext { emit X(id) -> P }
              on a: Ack from P { emit Y(id) -> P  emit Y(id) -> P }
            }
            actor P[id: Id] {
              state { n: Int = 0 }
              on x: X from A { emit Ack(id) -> A }
              on y: Y from A { n = 1 }
            }
            domain D1 { actors: [A] exports: [X, Y] imports: [Ack] }
            domain D2 { actors: [P] exports: [Ack] imports: [X, Y] }
            verify V {
              bounds { max_mailboxes: 2 max_world_inputs_per_key: 1 }
              input Ext: Start -> A
              invariant T: forall p in P: p.n <= 1
            }
            """,
        ["UndeclaredImport"] = """
            org Cmp2 version "1.0"
            msg Order(id: Id)
            msg Bill(id: Id)
            actor Intake[id: Id] {
              state { done: Bool = false }
              on o: Order from Customer { done = true emit Bill(id) -> Ledger }
            }
            actor Ledger[id: Id] {
              state { arrived: Bool = false }
              on b: Bill from Intake { arrived = true }
            }
            domain D1 { actors: [Intake] }
            domain D2 { actors: [Ledger] }
            verify V {
              input Customer: Order -> Intake
              temporal Arrives: eventually forall l in Ledger: l.arrived
            }
            """
    };

    private static async Task<(int Verify, int Build, string Output)> VerifyAndBuild(string source)
    {
        var path = Path.Combine(Path.GetTempPath(), $"comp-{Guid.NewGuid():N}.aorg");
        var bundle = Path.ChangeExtension(path, ".json");
        File.WriteAllText(path, source);
        try
        {
            using var output = new StringWriter();
            int verify = await AorgCliRunner.RunAsync(["verify", path], output, output);
            int build = await AorgCliRunner.RunAsync(["build", path, "-o", bundle], output, output);
            return (verify, build, output.ToString());
        }
        finally
        {
            File.Delete(path);
            File.Delete(bundle);
        }
    }

    [Theory]
    [InlineData("PredicateAssume")]
    [InlineData("SummedBudgets")]
    [InlineData("OutsideMailbox")]
    [InlineData("UndeclaredImport")]
    public async Task DomainComposition_NeverRejectsASpecTheWholeOrgPasses(string name)
    {
        var spec = AorgParser.Parse(CorrectDomainSpecs[name]);
        var comp = CompositionalVerifier.Verify(spec, spec.Verifications[0]);
        Assert.True(comp.Passed || comp.Inconclusive, comp.FailureSummary);
        Assert.Empty(comp.UnmatchedAssumptions);
        Assert.True(OrgModelChecker.Verify(spec, spec.Verifications[0]).Passed);

        var (verify, build, output) = await VerifyAndBuild(CorrectDomainSpecs[name]);
        Assert.True(verify == 0, output);
        Assert.True(build == 0, output);
        Assert.DoesNotContain("unmatched assumptions", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DomainComposition_FiltersAssumedPayloads_DropsOutsideMessages_AndStubsEmitRoutes()
    {
        var assumed = AorgParser.Parse(CorrectDomainSpecs["PredicateAssume"]);
        var assumedReport = CompositionalVerifier.Verify(assumed, assumed.Verifications[0]);
        Assert.True(assumedReport.Inconclusive, assumedReport.FailureSummary);
        Assert.All(assumedReport.Domains, d => Assert.True(d.Passed));
        Assert.Contains(assumedReport.InconclusiveReasons, r => r.Contains("PosIn", StringComparison.Ordinal));

        var outside = AorgParser.Parse(CorrectDomainSpecs["OutsideMailbox"]);
        Assert.True(CompositionalVerifier.Verify(outside, outside.Verifications[0]).Passed);

        var summed = AorgParser.Parse(CorrectDomainSpecs["SummedBudgets"]);
        var sumReport = CompositionalVerifier.Verify(summed, summed.Verifications[0]);
        Assert.True(sumReport.Inconclusive);
        Assert.All(sumReport.Domains, d => Assert.True(d.Passed));
        Assert.Contains(sumReport.InconclusiveReasons, r => r.Contains("'Cost'", StringComparison.Ordinal));

        var routed = AorgParser.Parse(CorrectDomainSpecs["UndeclaredImport"]);
        var routedReport = CompositionalVerifier.Verify(routed, routed.Verifications[0]);
        // D2 cannot assume Intake ever sends Bill (peer stubs are not fair), so the whole-org check decides `Arrives`.
        Assert.True(routedReport.Inconclusive, routedReport.FailureSummary);
        Assert.Contains(routedReport.InconclusiveReasons, r => r.Contains("Arrives", StringComparison.Ordinal));
        Assert.Contains(routedReport.Warnings, w => w.Contains("D2 receives Bill from Intake", StringComparison.Ordinal)
            && w.Contains("imports", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DomainComposition_StillFailsRealWholeOrgViolations_AndNamesTheProperty()
    {
        var unguarded = CorrectDomainSpecs["PredicateAssume"].Replace("require !done && o.amount > 0", "require !done");
        var (verify, build, _) = await VerifyAndBuild(unguarded);
        Assert.Equal(1, verify);
        Assert.Equal(1, build);

        var ledgerBad = CorrectDomainSpecs["UndeclaredImport"]
            .Replace("temporal Arrives: eventually forall l in Ledger: l.arrived", "invariant Never: forall l in Ledger: !l.arrived");
        var spec = AorgParser.Parse(ledgerBad);
        var comp = CompositionalVerifier.Verify(spec, spec.Verifications[0]);
        Assert.True(comp.Inconclusive);
        Assert.Contains("Never", comp.FailureSummary, StringComparison.Ordinal);
        (verify, build, _) = await VerifyAndBuild(ledgerBad);
        Assert.Equal(1, verify);
        Assert.Equal(1, build);
    }

    private const string ShipDomains = """
        domain D1 {
          exports: [Approved]
          actors: [Intake, Audit]
          guarantee Pos: forall m in Approved: m.amount >= 0
        }
        domain D2 {
          imports: [Approved]
          actors: [Ship]
          assume PosIn: forall m in Approved: m.amount > 0
        }
        """;

    private static OrgSpec ShipOrg(string shipHandlers, string auditEmit, string inputs, string intakeOp = ">") => AorgParser.Parse($$"""
        org Ship1 version "1.0"
        msg Order(id: Id, amount: Int)
        msg Approved(id: Id, amount: Int)
        actor Intake[id: Id] {
          state { done: Bool = false }
          on o: Order from Customer {
            require !done && o.amount {{intakeOp}} 0
            done = true
            emit Approved(id, o.amount) -> Ship
          }
        }
        actor Audit[id: Id] {
          state { done: Bool = false }
          on o: Order from Auditor { require !done done = true {{auditEmit}} }
        }
        actor Ship[id: Id] {
          state { shipped: Int = 1 }
          {{shipHandlers}}
        }
        {{ShipDomains}}
        verify V {
          input Customer: Order -> Intake
          input Auditor: Order -> Audit
          {{inputs}}
          invariant ShippedPos: forall s in Ship: s.shipped > 0
        }
        """);

    [Fact]
    public void DomainComposition_UnprovenAssumption_IsNeverAPass()
    {
        // Peer guarantees `amount >= 0` but the consumer assumes `amount > 0`: a zero payload breaks the whole org.
        var spec = ShipOrg("on a: Approved from Intake { shipped = a.amount }", "", "", intakeOp: ">=");
        Assert.False(OrgModelChecker.Verify(spec, spec.Verifications[0]).Passed);
        var comp = CompositionalVerifier.Verify(spec, spec.Verifications[0]);
        Assert.False(comp.Passed);
        Assert.True(comp.Inconclusive, comp.FailureSummary);
        Assert.False(SymbolicBackends.RunZ3Symbolic(spec, spec.Verifications[0]).Passed);
    }

    [Fact]
    public void DomainComposition_AssumptionsDoNotFilterDeclaredWorldInputs()
    {
        // Only Intake's deliveries are covered by the peer guarantee; the client's negative payloads must still arrive.
        var spec = ShipOrg("on a: Approved from Intake | Client { shipped = a.amount }", "", "input Client: Approved -> Ship");
        Assert.False(OrgModelChecker.Verify(spec, spec.Verifications[0]).Passed);
        var comp = CompositionalVerifier.Verify(spec, spec.Verifications[0]);
        Assert.False(comp.Passed);
        Assert.Contains(comp.Domains, d => d.DomainName == "D2" && !d.Passed && d.ViolatedProperty == "ShippedPos");
        Assert.False(SymbolicBackends.RunZ3Symbolic(spec, spec.Verifications[0]).Passed);
    }

    [Theory]
    [InlineData("on a: Approved from Intake { shipped = 1 }", "")]
    [InlineData("on a: Approved from Client { shipped = 1 }", "input Client: Approved -> Ship")]
    public void DomainComposition_StubsEverySenderOfAMessage(string firstHandler, string inputs)
    {
        // Audit's Approved selects a different handler than Intake's (or the client's), so it needs its own stub.
        var spec = ShipOrg(firstHandler + "\n  on a: Approved from Audit { shipped = 0 }", "emit Approved(id, 1) -> Ship", inputs);
        Assert.False(OrgModelChecker.Verify(spec, spec.Verifications[0]).Passed);
        var comp = CompositionalVerifier.Verify(spec, spec.Verifications[0]);
        Assert.False(comp.Passed);
        Assert.Contains(comp.Domains, d => d.DomainName == "D2" && !d.Passed && d.ViolatedProperty == "ShippedPos");
        Assert.False(SymbolicBackends.RunZ3Symbolic(spec, spec.Verifications[0]).Passed);
    }

    [Fact]
    public void DomainComposition_OutsideEmitStillEvaluatesItsArguments()
    {
        // The emit's target is outside D1, but its overflowing argument is an EVAL_ERROR the projection must keep.
        var spec = AorgParser.Parse("""
            org Ovf version "1.0"
            msg Start(id: Id)
            msg X(id: Id, v: Int)
            actor A[id: Id] {
              state { n: Int = 2147483647 }
              on s: Start from Ext { emit X(id, n + 1) -> P }
            }
            actor P[id: Id] {
              state { got: Bool = false }
              on x: X from A { got = true }
            }
            domain D1 { actors: [A] exports: [X] }
            domain D2 { actors: [P] imports: [X] }
            verify V {
              input Ext: Start -> A
              invariant T: forall p in P: p.got || !p.got
            }
            """);
        Assert.False(OrgModelChecker.Verify(spec, spec.Verifications[0]).Passed);
        var comp = CompositionalVerifier.Verify(spec, spec.Verifications[0]);
        Assert.False(comp.Passed, comp.FailureSummary);
        Assert.Contains(comp.Domains, d => d.DomainName == "D1" && !d.Passed);
        Assert.False(SymbolicBackends.RunZ3Symbolic(spec, spec.Verifications[0]).Passed);
    }

    [Fact]
    public void DomainComposition_PeerStubsAreNotFairInputs()
    {
        // A emits X only when s.go, so a run whose every Start has go=false never sets done. P's projection must not
        // assume that X always arrives.
        var spec = AorgParser.Parse("""
            org Cond version "1.0"
            msg Start(id: Id, go: Bool)
            msg X(id: Id)
            actor A[id: Id] {
              on s: Start from Ext { if s.go { emit X(id) -> P } }
            }
            actor P[id: Id] {
              state { done: Bool = false }
              on x: X from A { done = true }
            }
            domain D1 { actors: [A] exports: [X] }
            domain D2 { actors: [P] imports: [X] }
            verify V {
              bounds { Id: {"K1"} }
              input Ext: Start -> A
              temporal Done: eventually forall p in P: p.done
            }
            """);
        Assert.False(OrgModelChecker.Verify(spec, spec.Verifications[0]).Passed);
        var comp = CompositionalVerifier.Verify(spec, spec.Verifications[0]);
        Assert.False(comp.Passed, comp.FailureSummary);
        Assert.Contains(comp.Domains, d => d.DomainName == "D2" && !d.Passed);
        Assert.False(SymbolicBackends.RunZ3Symbolic(spec, spec.Verifications[0]).Passed);
    }
    // ---- Tier 0: fail closed (auto-derived domains, judge dataflow + status, agent model, coverage/vacuity) ----

    private const string ExpenseGateTemplate = """
        org ExpenseGate version "0.1.0"
          msg ReceiptParsed(claim_id: Id, amount_usd: Int)
          task ApproveExpense(claim_id: Id) { prompt "Approve?" response { approved: Bool } authorizes when approved }
          role FinanceLead sla 8h timeout expire
          agent A {
            model "fast-llm" turns 4
            receives ReceiptParsed
            emits ReceiptParsed -> Gate
            escalates FinanceLead
            "x"
          }
          actor Gate[claim_id: Id] {
            state { paid: Bool = false  paid_usd: Int = 0  pending_usd: Int = 0  approvals: Set<Role> = {} }
            on p: ReceiptParsed from A {
              require !paid && p.amount_usd > 0
              if p.amount_usd <= 100 {
                paid = true
                paid_usd = p.amount_usd
              } else {
                pending_usd = p.amount_usd
                assign ApproveExpense(claim_id) -> {FinanceLead} on_hash claim_id
              }
            }
            on sig: ApproveExpense from FinanceLead {
              require !paid && pending_usd > 0 && sig.approved
              approvals += sig.role
              paid = true
              paid_usd = pending_usd
            }
          }
          verify V {
            bounds { Id: {"C1"} __BOUNDS__ max_mailboxes: 4 max_agent_steps: 2 }
            input Employee: ReceiptParsed -> A
            invariant Over50NeedsLead: forall e in Gate: (e.paid && e.paid_usd > 50) implies (FinanceLead in e.approvals)
          }
        """;

    [Fact]
    public void BoundsCannotHideBoundaryValues_DomainsAreDerivedFromComparedConstants()
    {
        // `amount_usd: {25, 500}` skips the (50, 100] region where the gate pays without approval ($75 bug).
        AssertBfsAndTlc(ExpenseGateTemplate.Replace("__BOUNDS__", "amount_usd: {25, 500}"), expectedSafe: false, expectedViolation: "Over50NeedsLead");

        var spec = AorgParser.Parse(ExpenseGateTemplate.Replace("__BOUNDS__", "amount_usd: {25, 500}"));
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.Contains("51", rep.DerivedDomains!["msg:ReceiptParsed.amount_usd"], StringComparison.Ordinal);
    }

    [Fact]
    public void UnboundedNumericField_GetsDerivedDomain_InsteadOfCrashing()
    {
        AssertBfsAndTlc(ExpenseGateTemplate.Replace("__BOUNDS__", ""), expectedSafe: false, expectedViolation: "Over50NeedsLead");
    }

    [Fact]
    public void AutoDomainsFalse_RestoresBoundsOnlyDomains_AndSaysSo()
    {
        var spec = AorgParser.Parse(ExpenseGateTemplate.Replace("__BOUNDS__", "amount_usd: {25, 500} auto_domains: false"));
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed);
        Assert.Contains(rep.Warnings!, w => w.Contains("AutoDomains disabled", StringComparison.Ordinal));
    }

    private const string JudgeTemplate = """
        org JudgeFlow version "0.1.0"
          msg Doc(doc_id: Id, body: Str)
          role Lead sla 8h timeout expire
          judge Screen(body: Str) {
            model: decision_tier("fast-judge")
            questions { risk: noul("is risky") }
          }
          decision Route(r: Float) -> Str first {
            r > 0.99 => "Block"
            else => "Allow"
          }
          actor Gate[doc_id: Id] {
            state { blocked: Bool = false  allowed: Bool = false  uncertain_allowed: Bool = false }
            on d: Doc from World {
              require !blocked && !allowed
              let j = judge Screen(d.body)
              __BODY__
            }
          }
          verify V {
            bounds { Id: {"D1"} max_mailboxes: 2 }
            input World: Doc -> Gate
            invariant NeverBlocked: forall g in Gate: !g.blocked
            invariant NeverUncertainAllow: forall g in Gate: !g.uncertain_allowed
          }
        """;

    [Fact]
    public void UnrelatedTunableCannotSuppressAnExactJudgeBoundary()
    {
        var src = JudgeTemplate.Replace("__BODY__", "blocked = j.risk == 0.6");
        var withTunable = src.Replace("decision Route", """
            decision Unrelated(x: Float) -> Bool first {
              x > tunable(0.6, 0.4..0.8) => true
              else => false
            }
            decision Route
            """);
        foreach (var source in new[] { src, withTunable })
        {
            var spec = AorgParser.Parse(source);
            var verify = spec.Verifications.Single();
            Assert.Contains(0.6, ValueDomains.For(spec, verify).JudgeProbabilitySamples("Screen", "risk", "risk"));
            Assert.Contains("Judge_Screen_Cells", TlaEmitter.EmitTlaModule(spec, verify));
            AssertBfsAndTlc(source, expectedSafe: false, expectedViolation: "NeverBlocked");
        }
    }

    [Theory]
    [InlineData("bad = m.x > 0.6 && m.x == 0.6")]
    [InlineData("let j = judge Risk(\"t\")\n bad = j.danger < 0.6 && j.danger == 0.6")]
    [InlineData("let j = judge Risk(\"t\")\n let r = Gate(j.danger)\n bad = r")]
    public void NumericEqualityCellsIncludeTheInteriorOnEitherSideOfAnOrderBoundary(string body)
    {
        var src = DomainProbe("x: Float", "bad: Bool = false", body, "!p.bad", extra: """
            judge Risk(txt: Str) {
              model: decision_tier("fast-judge")
              questions { danger: noul("Is it dangerous") }
            }
            decision Gate(p: Float) -> Bool first {
              p > 0.6 && p == 0.6 => true
              else => false
            }
            """);
        AssertBfsAndTlc(src, expectedSafe: false, expectedViolation: "Prop");
    }

    [Fact]
    public void ReturnedTunable_InheritsEqualityCutsFromTheCaller()
    {
        var src = DomainProbe("x: Int", "bad: Bool = false", """
            let p = Limit(m.x)
            bad = p > 0.7 && p == 0.7
            """, "!p.bad", extra: """
            decision Limit(x: Int) -> Float first {
              else => tunable(0.5, 0.0..1.0)
            }
            """);
        AssertBfsAndTlc(src, expectedSafe: false, expectedViolation: "Prop");
    }

    [Fact]
    public void JudgeDecision_CanMatchItsOwnTunableExactly()
    {
        var src = DomainProbe("txt: Str", "bad: Bool = false", """
            let j = judge Risk(m.txt)
            let r = Gate(j)
            bad = r
            """, "!p.bad", extra: """
            judge Risk(txt: Str) {
              model: decision_tier("fast-judge")
              questions { danger: noul("Is it dangerous") }
            }
            decision Gate(j: Judgment) -> Bool first {
              j.danger == tunable(0.6, 0.4..0.8) => true
              else => false
            }
            """);
        var rep = VerifyBfs(src);
        Assert.Equal("Prop", rep.ViolatedProperty);
        var spec = AorgParser.Parse(src);
        var verify = spec.Verifications.Single();
        var samples = ValueDomains.For(spec, verify).JudgeProbabilitySamples("Risk", "danger", "danger");
        foreach (var cut in new[] { 0.4, 0.6, 0.8 }) Assert.Contains(cut, samples);
    }

    [Fact]
    public void UnrepresentableJudgeEqualityCell_IsNotRoundedToASafeVerdict()
    {
        var src = JudgeTemplate.Replace("__BODY__", "blocked = j.risk > 0.6 && j.risk < 0.6000000000001 && j.risk == 0.6");
        Assert.Equal("NeverBlocked", VerifyBfs(src).ViolatedProperty);
        var spec = AorgParser.Parse(src);
        Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(spec, spec.Verifications.Single()));
    }

    [Fact]
    public void JudgeThreshold_ReachedThroughDecisionParam_IsPartitioned()
    {
        // The `r > 0.99` row only sees the judge output via `Route(j.risk)`, not a `.risk` member comparison.
        var src = JudgeTemplate.Replace("__BODY__", """
              let route = Route(j.risk)
              if route == "Block" { blocked = true } else { allowed = true }
            """);
        AssertBfsAndTlc(src, expectedSafe: false, expectedViolation: "NeverBlocked");
    }

    [Fact]
    public void JudgeUncertainStatus_IsExploredLikeRuntimeDrivers()
    {
        var src = JudgeTemplate.Replace("__BODY__", """
              if j.status == "Uncertain" { uncertain_allowed = true } else { allowed = true }
            """);
        AssertBfsAndTlc(src, expectedSafe: false, expectedViolation: "NeverUncertainAllow");
    }

    private const string TriageTemplate = """
        org TriageMultiEmit version "0.1.0"
          msg Alert(alert_id: Id)
          msg Report(alert_id: Id, exploit: Bool)
          role Commander sla 4h timeout expire
          agent Triage {
            model "ops-llm" turns 6
            receives Alert
            emits Report -> Gate
            escalates Commander
            "x"
          }
          actor Gate[alert_id: Id] {
            state { closed: Bool = false  needs_security: Bool = false  requested: Bool = false }
            on a: Alert from Monitoring { require !closed && !requested requested = true emit Alert(alert_id) -> Triage }
            on r: Report from Triage {
              require !closed
              if r.exploit { needs_security = true } else { closed = true }
            }
          }
          verify V {
            bounds { Id: {"I1"} max_mailboxes: 5 max_agent_steps: 3 __BOUNDS__ }
            input Monitoring: Alert -> Gate
            invariant NeverClosedWhileSecurityPending: forall g in Gate: g.closed implies !g.needs_security
          }
        """;

    [Fact]
    public void AgentActivation_MayEmitSeveralMessages_LikeTheRuntime()
    {
        // An exploit report followed by a benign report from the SAME activation closes the incident unchecked.
        AssertBfsAndTlc(TriageTemplate.Replace("__BOUNDS__", ""), expectedSafe: false, expectedViolation: "NeverClosedWhileSecurityPending");
        // A single emit is sufficient only if repeated alerts cannot start another activation.
        var single = TriageTemplate.Replace("__BOUNDS__", "max_agent_emits_per_activation: 1");
        var limited = VerifyBfs(single);
        Assert.True(limited.Passed);
        Assert.Contains(limited.Warnings!, warning => warning.Contains("`max_agent_emits_per_activation`") && warning.Contains("`turns`"));
        Assert.Equal("NeverClosedWhileSecurityPending", VerifyBfs(single.Replace(" && !requested", "")).ViolatedProperty);
    }

    private const string KeyPinTemplate = """
        org KeyPinning version "0.1.0"
          msg Req(id: Id)
          msg Done(id: Id)
          role Lead sla 8h timeout expire
          agent Worker {
            model "fast-llm" turns 3
            receives Req
            emits Done -> Gate
            escalates Lead
            "x"
          }
          actor Gate[id: Id] {
            state { requested: Bool = false  done: Bool = false }
            on r: Req from World { require !requested requested = true emit Req(id) -> Worker }
            on d: Done from Worker { done = true }
          }
          verify V {
            bounds { Id: {"K1", "K2"} max_mailboxes: 4 max_agent_steps: 1 __BOUNDS__ }
            input World: Req -> Gate
            invariant OnlyRequestedWorkIsDone: forall g in Gate: g.done implies g.requested
          }
        """;

    [Fact]
    public void AgentCorrelationKeys_ArePinnedByDefault_AndFreeWhenRuntimePinningIsOff()
    {
        AssertBfsAndTlc(KeyPinTemplate.Replace("__BOUNDS__", ""), expectedSafe: true);
        AssertBfsAndTlc(KeyPinTemplate.Replace("__BOUNDS__", "agent_key_pinning: false"), expectedSafe: false, expectedViolation: "OnlyRequestedWorkIsDone");
    }

    private const string AgentToolSpend = """
        org AgentToolSpend version "0.1.0"
          msg Task(id: Id)
          msg Result(id: Id)
          readonly tool Search { query(q: Str) -> Str cost_usd: 0.30 }
          role Lead sla 8h timeout expire
          agent Researcher {
            model "fast-llm" turns 3
            tools Search
            receives Task
            emits Result -> External
            escalates Lead
            "x"
          }
          verify V {
            bounds { Id: {"K1"} max_mailboxes: 2 max_world_inputs_per_key: 1 max_agent_steps: 1 agent_step_cost_usd: 0.10 }
            input Client: Task -> Researcher
            invariant CheapCorrelation: correlation_cost <= 0.5
          }
        """;

    [Fact]
    public void AgentPricedToolCalls_CountAgainstCorrelationCost()
    {
        // One activation may call Search twice (turns - 1) before emitting: 0.10 + 2 * 0.30 > 0.5.
        AssertBfsAndTlc(AgentToolSpend, expectedSafe: false, expectedViolation: "CheapCorrelation");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void AgentPricedToolCalls_RaisingMaxTurnsCannotHideOneCall(int turns)
    {
        var src = AgentToolSpend.Replace("turns 3", $"turns {turns}").Replace("<= 0.5", "!= 0.40");
        var result = ProofCertifier.Certify(AorgParser.Parse(src));
        Assert.Null(result.Certificate);
        Assert.Equal("CheapCorrelation", result.FailedModel?.Report.ViolatedProperty);
        AssertBfsAndTlc(src, expectedSafe: false, expectedViolation: "CheapCorrelation");
    }

    [Theory]
    [InlineData("0.17", 0.07)]
    [InlineData("0.47", 0.37)]
    public async Task AgentPricedToolCalls_MixedSpendReplaysOnRuntime(string total, double spend)
    {
        var src = AgentToolSpend
            .Replace("role Lead", "readonly tool Read { fetch() -> Str cost_usd: 0.07 } role Lead")
            .Replace("tools Search", "tools Search, Read")
            .Replace("<= 0.5", $"!= {total}");
        AssertBfsAndTlc(src, expectedSafe: false, expectedViolation: "CheapCorrelation");
        var spec = AorgParser.Parse(src);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        var emit = Assert.IsType<AgentEmitEvent>(report.CounterexampleTrace![^1].Event);
        Assert.Equal(spend, emit.ToolSpendUsd);
        var scenario = CounterexampleScenario.FromReport(report, spec.Name, null, src);
        var replay = await CounterexampleReplayer.ReplayAsync(spec, scenario);
        Assert.True(replay.Reproduced, replay.Describe());
        Assert.Empty(replay.Divergences);
    }

    [Fact]
    public void AgentPricedToolCalls_EmitsAndCallsShareOneActivationBudget()
    {
        var src = AgentToolSpend.Replace("max_agent_steps: 1", "max_agent_steps: 2")
            .Replace("correlation_cost <= 0.5", "agent_steps == 2 implies correlation_cost <= 0.50");
        // With two emits only one call fits. A fourth turn admits a second call.
        AssertBfsAndTlc(src, expectedSafe: true);
        var fourTurns = src.Replace("turns 3", "turns 4");
        AssertBfsAndTlc(fourTurns, expectedSafe: false, expectedViolation: "CheapCorrelation");
        if (TlcRunner.IsAvailable())
        {
            var spec = AorgParser.Parse(fourTurns);
            var typed = TlcRunner.VerifyOrgSpec(spec, spec.Verifications[0], snowcatTyped: true);
            Assert.True(typed.BackendError is null, typed.BackendError);
            Assert.Contains("CheapCorrelation", typed.ViolatedProperty);
        }
    }

    [Fact]
    public void AgentPricedToolCalls_ExcessiveSpendDomainFailsClosed()
    {
        var src = AgentToolSpend.Replace("turns 3", "turns 2147483647")
            .Replace("<= 0.5", ">= 0.0");
        var spec = AorgParser.Parse(src);
        var result = ProofCertifier.Certify(spec);
        Assert.Null(result.Certificate);
        Assert.Equal("StateLimitExceeded", result.FailedModel?.Report.FailureKind);
        Assert.Contains("Researcher", Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(spec, spec.Verifications[0])).Message);
    }

    [Fact]
    public void AgentPricedToolCalls_TlaRefusesSubCentIntermediateEvenWhenMaximumIsExact()
    {
        var spec = AorgParser.Parse(AgentToolSpend.Replace("0.30", "0.005").Replace("<= 0.5", "!= 0.105"));
        Assert.Equal("CheapCorrelation", OrgModelChecker.Verify(spec, spec.Verifications[0]).ViolatedProperty);
        Assert.Contains("tool spend", Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(spec, spec.Verifications[0])).Message);
    }

    [Fact]
    public void AgentPricedToolCalls_UnrepresentablePricesDoNotSilentlyRoundToZero()
    {
        var spec = AorgParser.Parse(AgentToolSpend.Replace("0.30", "0.0000004").Replace("<= 0.5", ">= 0.0"));
        var result = ProofCertifier.Certify(spec);
        Assert.Null(result.Certificate);
        Assert.Equal("Unsupported", result.FailedModel?.Report.FailureKind);
        Assert.Contains("Search", result.FailedModel?.Report.ViolatedProperty);
    }

    [Fact]
    public void CoverageReport_FlagsVacuousInvariants_UnexercisedHandlers_AndUntakenBranches()
    {
        const string src = """
            org Vacuous version "0.1.0"
              msg Pay(id: Id, usd: Int)
              msg Refund(id: Id)
              actor Gate[id: Id] {
                state { paid: Bool = false  paid_usd: Int = 0  refunded: Bool = false }
                on p: Pay from Ext {
                  require !paid && p.usd > 0 && p.usd <= 50
                  if p.usd > 100 { refunded = true }
                  paid = true
                  paid_usd = p.usd
                }
                on r: Refund from Bank { refunded = true }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 2 }
                input Ext: Pay -> Gate
                invariant BigPaymentsAudited: forall g in Gate: (g.paid && g.paid_usd > 100) implies g.refunded
              }
            """;
        var spec = AorgParser.Parse(src);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed);
        var cov = rep.Coverage!;
        Assert.Contains(cov.VacuousInvariants, v => v.StartsWith("BigPaymentsAudited", StringComparison.Ordinal));
        Assert.Contains(cov.Findings, f => f.Contains("handler never exercised: Gate.on Refund", StringComparison.Ordinal));
        Assert.Contains(cov.Findings, f => f.Contains("`if p.usd > 100` was never true", StringComparison.Ordinal));
        Assert.Equal(1, cov.HandlersCompleted);

        var strict = OrgModelChecker.Verify(spec, spec.Verifications[0], failOnVacuity: true);
        Assert.False(strict.Passed);
        Assert.Equal("Vacuity", strict.FailureKind);
        Assert.StartsWith("BigPaymentsAudited", strict.ViolatedProperty, StringComparison.Ordinal);
    }

    [Fact]
    public void CoverageReport_FlagsDecisionRowsNeverSelected()
    {
        const string src = """
            org DeadRow version "0.1.0"
              msg Req(id: Id, usd: Int)
              decision Tier(usd: Int) -> Str first {
                usd <= 1000 => "Auto"
                usd > 5000 => "Board"
                else => "Manager"
              }
              actor Gate[id: Id] {
                state { tier: Str = "" }
                on r: Req from Ext {
                  require r.usd >= 0 && r.usd <= 2000
                  let t = Tier(r.usd)
                  tier = t
                }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 2 }
                input Ext: Req -> Gate
                invariant Known: forall g in Gate: g.tier != "Unknown"
              }
            """;
        var spec = AorgParser.Parse(src);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed);
        Assert.Contains(rep.Coverage!.Findings, f => f.Contains("Tier row 2", StringComparison.Ordinal));
        Assert.DoesNotContain(rep.Coverage.Findings, f => f.Contains("Tier row 1", StringComparison.Ordinal) || f.Contains("Tier row 3", StringComparison.Ordinal));
    }

    [Theory]
    // Two Str fields compared with each other must be able to be equal (shared "other" values).
    [InlineData("""
        msg Claim(id: Id, claimant: Str)
        msg Release(id: Id, releaser: Str)
        actor A[id: Id] {
          state { owner: Str = ""  hit: Bool = false }
          on c: Claim from Ext { require c.claimant != "" owner = c.claimant }
          on r: Release from Ext { require owner != "" require owner == r.releaser hit = true }
        }
        """, "Claim", "Release")]
    // Literals added to a set must be tried as `in` elements.
    [InlineData("""
        msg Invite(id: Id)
        msg Post(id: Id, author: Str)
        actor A[id: Id] {
          state { members: Set<Str> = {}  hit: Bool = false }
          on i: Invite from Ext { members += "alice" }
          on p: Post from Ext { require p.author in members hit = true }
        }
        """, "Invite", "Post")]
    // Non-literal (negative) state defaults are boundaries too.
    [InlineData("""
        msg M(id: Id, x: Int)
        msg N(id: Id)
        actor A[id: Id] {
          state { floor: Int = -5  hit: Bool = false }
          on m: M from Ext { require m.x <= floor hit = true }
          on n: N from Ext { hit = hit }
        }
        """, "M", "N")]
    // `k - field` thresholds map to the opposite region of the field.
    [InlineData("""
        msg M(id: Id, x: Int)
        msg N(id: Id)
        actor A[id: Id] {
          state { hit: Bool = false }
          on m: M from Ext { require 10 - m.x < 3 hit = true }
          on n: N from Ext { hit = hit }
        }
        """, "M", "N")]
    public void DerivedDomains_ReachEveryRegionTheSpecDistinguishes(string body, string msg1, string msg2)
    {
        var src = $$"""
            org Regions version "0.1.0"
              {{body}}
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 3 max_agent_steps: 1 }
                input Ext: {{msg1}} -> A
                input Ext: {{msg2}} -> A
                invariant NeverHit: forall a in A: !a.hit
              }
            """;
        AssertBfsAndTlc(src, expectedSafe: false, expectedViolation: "NeverHit");
    }

    [Fact]
    public void ContinuingAgentActivation_DoesNotCountAgainstMailboxLimit()
    {
        const string src = """
            org BusyWorker version "0.1.0"
              msg Task(id: Id)
              msg Done(id: Id)
              role Lead sla 8h timeout expire
              agent Worker {
                model "fast-llm" turns 3
                receives Task
                emits Done -> Sink
                escalates Lead
                "x"
              }
              actor Sink[id: Id] {
                state { done: Int = 0 }
                on d: Done from Worker { done = done + 1 }
              }
              verify V {
                bounds { Id: {"K1", "K2"} max_mailboxes: 3 max_agent_steps: 3 }
                input Client: Task -> Worker
                invariant Bounded: forall s in Sink: s.done <= 4
              }
            """;
        // Four tasks across two keys can fill three slots before a continuing activation emits again.
        AssertBfsAndTlc(src, expectedSafe: false, expectedViolation: "MailboxLimitExceeded");
        // Each task becomes at most two Done messages, so eight slots hold every real pending message even while
        // activations are still in progress.
        AssertBfsAndTlc(src.Replace("max_mailboxes: 3", "max_mailboxes: 8"), expectedSafe: true);
    }

    private static VerificationReport VerifyBfs(string source)
    {
        var spec = AorgParser.Parse(source);
        return OrgModelChecker.Verify(spec, spec.Verifications[0]);
    }

    /// <summary>One keyed actor fed by a world input; `__STATE__`, `__BODY__` and `__INV__` fill in the scenario.</summary>
    private static string DomainProbe(string msgFields, string state, string body, string invariant, string extra = "", string bounds = "") => $$"""
        org DomainProbe version "0.1.0"
          enum Tier { Basic, Gold }
          msg In(pid: Id, {{msgFields}})
          {{extra}}
          actor P[pid: Id] {
            state { {{state}} }
            on m: In from Src { {{body}} }
          }
          verify V {
            bounds { Id: {"K1"} max_mailboxes: 2 max_agent_steps: 0 max_world_inputs_per_key: 1 {{bounds}} }
            input Src: In -> P
            invariant Prop: forall p in P: {{invariant}}
          }
        """;

    [Theory]
    // `a > b + 5` only holds when the two fields are more than 5 apart.
    [InlineData("a: Int, b: Int", "bad: Bool = false", "if m.a > m.b + 5 { bad = true }", "!p.bad")]
    [InlineData("a: Int, b: Int", "bad: Bool = false", "if m.a - 5 >= m.b { bad = true }", "!p.bad")]
    // Opposite signs constrain the sum: `a > 5 - b` means a + b > 5.
    [InlineData("a: Int, b: Int", "bad: Bool = false", "if m.a > 5 - m.b { bad = true }", "!p.bad")]
    // The same gap stated as an invariant over state copied from the message.
    [InlineData("a: Int, b: Int", "a: Int = 0 b: Int = 0", "a = m.a b = m.b", "p.a <= p.b + 5")]
    public void TwoVariableOffsetComparisons_TryValuesTheOffsetApart(string fields, string state, string body, string invariant)
    {
        var rep = VerifyBfs(DomainProbe(fields, state, body, invariant));
        Assert.False(rep.Passed);
        Assert.Equal("Prop", rep.ViolatedProperty);
    }

    [Theory]
    [InlineData("bad: Bool = false", "if size(m.text) > 280 { bad = true }", "!p.bad")]
    [InlineData("bad: Bool = false", "if len(m.text) == 3 { bad = true }", "!p.bad")]
    [InlineData("text: Str = \"\"", "text = m.text", "count(p.text) <= 280")]
    public void LengthComparisons_TryStringsOfEveryComparedLength(string state, string body, string invariant)
    {
        var rep = VerifyBfs(DomainProbe("text: Str", state, body, invariant));
        Assert.False(rep.Passed);
        Assert.Equal("Prop", rep.ViolatedProperty);
    }

    [Theory]
    // The "any other string" placeholder for `s` is "s_val"; when the spec compares with that very literal, the
    // domain used to hold only "s_val", so `!=` never held.
    [InlineData("s: Str", "if m.s != \"s_val\" { bad = true }")]
    // Fields compared with each other share "str_a"/"str_b"; literals with those names left no third value.
    [InlineData("a: Str, b: Str", "if m.a != m.b && m.a != \"str_a\" && m.a != \"str_b\" { bad = true }")]
    public void OtherStringRepresentatives_NeverEqualAComparedLiteral(string fields, string body)
    {
        var src = DomainProbe(fields, "bad: Bool = false", body, "!p.bad");
        var rep = VerifyBfs(src);
        Assert.False(rep.Passed);
        Assert.Equal("Prop", rep.ViolatedProperty);
        AssertBfsAndTlc(src, expectedSafe: false);
    }

    [Theory]
    [InlineData("bad: Bool = false", "if abs(m.d) > 5 { if m.d < 0 { bad = true } }", "!p.bad")]
    [InlineData("d: Int = 0", "d = m.d", "abs(p.d) <= 5 || p.d >= 0")]
    // The boundary below zero is shifted by the offset inside `abs`: d - 3 == -5 at d == -2.
    [InlineData("bad: Bool = false", "if abs(m.d - 3) == 5 && m.d < 0 { bad = true }", "!p.bad")]
    [InlineData("bad: Bool = false", "if abs(m.d) + 1 > 6 && m.d < 0 { bad = true }", "!p.bad")]
    public void AbsComparisons_TryBothSignsOfTheBoundary(string state, string body, string invariant)
    {
        var rep = VerifyBfs(DomainProbe("d: Int", state, body, invariant));
        Assert.False(rep.Passed);
        Assert.Equal("Prop", rep.ViolatedProperty);
    }

    [Theory]
    // The midpoint of 0 and 1e-7 used to be rounded to 6 decimals, i.e. onto 0.
    [InlineData("if m.x > 0.0 && m.x < 0.0000001 { bad = true }")]
    // Constants were rounded to 9 decimals, so 1e-10 and 2e-10 both became 0.
    [InlineData("if m.x > 0.0000000001 && m.x < 0.0000000002 { bad = true }")]
    // A judge cut at 0.999999 left no sample above it (its midpoint with 1.0 rounded to 1.0).
    [InlineData("let j = judge Risk(\"t\")\n if j.danger > 0.999999 { bad = true }")]
    public void FloatRegionsNarrowerThanAMicroUnit_AreStillExplored(string body)
    {
        var src = DomainProbe("x: Float", "bad: Bool = false", body, "!p.bad", extra: """
            judge Risk(txt: Str) {
              model: decision_tier("fast-judge")
              questions { danger: noul("Is it dangerous") }
            }
            """);
        var rep = VerifyBfs(src);
        Assert.False(rep.Passed);
        Assert.Equal("Prop", rep.ViolatedProperty);
        if (!TlcRunner.IsAvailable()) return;

        // Per-spec scaling and pair encoding represent sub-micro-unit regions faithfully, so TLC agrees with BFS.
        var spec = AorgParser.Parse(src);
        var tlc = TlcRunner.VerifyOrgSpec(spec, spec.Verifications[0], workers: 1);
        Assert.True(tlc.BackendError is null, tlc.BackendError);
        Assert.False(tlc.Passed);
        Assert.Contains("Inv_Prop", tlc.ViolatedProperty ?? tlc.RawOutput);
    }

    [Fact]
    public void JudgeThreshold_ReachedThroughStateField_IsPartitioned()
    {
        // 0.99 only reaches `j.danger` through the `limit` state field; samples {0.02, 0.5, 0.98} never exceed it.
        var src = DomainProbe("txt: Str", "limit: Float = 0.99  flagged: Bool = false", """
            let j = judge Risk(m.txt)
            if j.danger > limit { flagged = true }
            """, "!p.flagged", extra: """
            judge Risk(txt: Str) {
              model: decision_tier("fast-judge")
              questions { danger: noul("Is it dangerous") }
            }
            """);
        var rep = VerifyBfs(src);
        Assert.False(rep.Passed);
        Assert.Equal("Prop", rep.ViolatedProperty);
    }

    [Fact]
    public void ExternEnsures_TriesResultsRelativeToItsArguments()
    {
        // For the largest `n` in its domain no value of the shared derived domain exceeds it, which used to drop the turn.
        var src = DomainProbe("n: Int", "bad: Bool = false  got: Int = 0", """
            let r = extern bump(m.n)
            got = r
            if m.n > 10 { bad = true }
            """, "!p.bad", extra: "extern bump(x: Int) -> Int ensures result > x");
        var rep = VerifyBfs(src);
        Assert.False(rep.Passed);
        Assert.Equal("Prop", rep.ViolatedProperty);

        // A result just past the argument must be tried even when the static domain skips over it.
        var gap = DomainProbe("n: Int", "bad: Bool = false", """
            let r = extern bump(m.n)
            if m.n == 5 && r < 10 { bad = true }
            """, "!p.bad", extra: "extern bump(x: Int) -> Int ensures result > x");
        Assert.Equal("Prop", VerifyBfs(gap).ViolatedProperty);
    }

    [Fact]
    public void ExternEnsures_ThatNoResultSatisfies_FailsInsteadOfDroppingTheTurn()
    {
        var src = DomainProbe("n: Int", "bad: Bool = false", """
            let r = extern clamp(m.n)
            bad = true
            """, "p.bad implies true", extra: "extern clamp(x: Int) -> Int ensures result >= 0 && result <= x");
        var rep = VerifyBfs(src);
        Assert.False(rep.Passed);
        Assert.Equal("ContractViolation", rep.FailureKind);
        Assert.Contains("ENSURES_UNSATISFIED", rep.ViolatedProperty, StringComparison.Ordinal);

        // Guarding the call so a result always exists makes it pass.
        var guarded = src.Replace("let r = extern clamp(m.n)", "require m.n >= 0\n    let r = extern clamp(m.n)", StringComparison.Ordinal);
        Assert.True(VerifyBfs(guarded).Passed);
    }

    [Theory]
    [InlineData("tier: Tier, rush: Bool", "if m.tier == Gold && m.rush { bad = true }", "tier: {Basic} rush: {false}")]
    [InlineData("tier: Tier, rush: Bool", "if m.tier == Gold && m.rush { bad = true }", "Tier: {Basic} Bool: {false}")]
    [InlineData("h: Hash", "if m.h == \"H2\" { bad = true }", "h: {\"H1\"}")]
    public void BoundsOnBoolEnumAndHashFields_AddValuesButNeverRemoveThem(string fields, string body, string bounds)
    {
        var rep = VerifyBfs(DomainProbe(fields, "bad: Bool = false", body, "!p.bad", bounds: bounds));
        Assert.False(rep.Passed);
        Assert.Equal("Prop", rep.ViolatedProperty);

        // `auto_domains: false` keeps the explicit, reported bounds-only scope.
        var legacy = VerifyBfs(DomainProbe(fields, "bad: Bool = false", body, "!p.bad", bounds: bounds + " auto_domains: false"));
        Assert.True(legacy.Passed);
    }

    [Fact]
    public async Task NonIdKeyedActor_ReportsKeyCountsInCoverageCliAndCertificate()
    {
        const string src = """
            org NonIdKeys version "1.0"
              msg Credit(name: Str, amt: Int)
              actor Ledger[name: Str] {
                state { total: Int = 0 }
                on c: Credit from Client {
                  if c.name == "vip" { total = total + c.amt }
                  else { total = total + 1 }
                }
              }
              verify V {
                bounds { max_mailboxes: 2 max_agent_steps: 0 max_world_inputs_per_key: 1 Keys_Ledger: {"alice", "bob"} }
                input Client: Credit -> Ledger
                invariant NonNeg: forall l in Ledger: l.total >= 0
              }
            """;

        var spec = AorgParser.Parse(src);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed);
        Assert.NotNull(rep.Coverage?.ActorKeyCounts);
        Assert.Equal(2, rep.Coverage!.ActorKeyCounts!["Ledger"]);

        var cert = ProofCertifier.Certify(spec);
        Assert.True(cert.Passed);
        Assert.NotNull(cert.Certificate?.Bounds[0].ActorKeyCounts);
        Assert.Equal(2, cert.Certificate!.Bounds[0].ActorKeyCounts!["Ledger"]);

        var tmp = Path.Combine(Path.GetTempPath(), $"aorg_keys_{Guid.NewGuid():N}.aorg");
        try
        {
            File.WriteAllText(tmp, src);
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var exit = await AutoOrg.Cli.AorgCliRunner.RunAsync(["verify", tmp, "--show-domains"], stdout, stderr);
            Assert.Equal(0, exit);
            var output = stdout.ToString();
            Assert.Contains("keys=Ledger:2", output, StringComparison.Ordinal);
            Assert.Contains("[KEYS]", output, StringComparison.Ordinal);
            Assert.Contains("Ledger = 2", output, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void NonIdKeyedActor_ExplicitKeysBound_PinsKeyUniverseInBfsAndTlc()
    {
        const string template = """
            org KeyBound version "1.0"
              msg Ping(name: Str)
              actor Ledger[name: Str] {
                state { saw_admin: Bool = false }
                on p: Ping from Client {
                  if p.name == "admin" { saw_admin = true }
                }
              }
              verify V {
                bounds { max_mailboxes: 2 max_agent_steps: 0 max_world_inputs_per_key: 1 {{extra}} }
                input Client: Ping -> Ledger
                invariant NoAdmin: forall l in Ledger: !l.saw_admin
              }
            """;

        // Without an explicit Keys_Ledger bound, domain derivation includes "admin" and finds the violation.
        var derived = template.Replace("{{extra}}", "", StringComparison.Ordinal);
        Assert.False(VerifyBfs(derived).Passed);
        AssertBfsAndTlc(derived, expectedSafe: false);

        // With Keys_Ledger: {"alice", "bob"}, both BFS and TLC restrict Ledger's key universe to those 2 keys.
        var pinned = template.Replace("{{extra}}", "Keys_Ledger: {\"alice\", \"bob\"}", StringComparison.Ordinal);
        var rep = VerifyBfs(pinned);
        Assert.True(rep.Passed);
        Assert.Equal(2, rep.Coverage!.ActorKeyCounts!["Ledger"]);
        AssertBfsAndTlc(pinned, expectedSafe: true);
    }

    [Fact]
    public void Tunable_FixedOncePerExploration_TwoUsesOfSameTunableNeverPickDifferentValues()
    {
        const string src = """
            org TunableConsistency version "1.0"
              msg Check(id: Id)
              decision Gate(x: Int) -> Str first {
                x > tunable(50, 0..100) => "High"
                else => "Low"
              }
              actor Checker[id: Id] {
                state {
                  first: Str = ""
                  same_turn_inconsistent: Bool = false
                  cross_turn_inconsistent: Bool = false
                }
                on c: Check from Client {
                  let a = Gate(50)
                  let b = Gate(50)
                  if a != b { same_turn_inconsistent = true }
                  if first != "" && first != a { cross_turn_inconsistent = true }
                  first = a
                }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 2 max_agent_steps: 0 max_world_inputs_per_key: 2 }
                input Client: Check -> Checker
                invariant SameTurnConsistent: forall p in Checker: !p.same_turn_inconsistent
                invariant CrossTurnConsistent: forall p in Checker: !p.cross_turn_inconsistent
              }
            """;

        // Both within a single turn (`a != b`) and across two turns (`first != a`), the tunable is fixed once per run.
        var rep = VerifyBfs(src);
        Assert.True(rep.Passed, rep.ViolatedProperty);
        AssertBfsAndTlc(src, expectedSafe: true);

        var spec = AorgParser.Parse(src);
        var ind = AutoOrg.Verify.Induction.InductiveInvariantProver.Prove(spec);
        if (ind.SolverAvailable)
        {
            Assert.Contains(ind.Obligations, o => o.Subject == "Checker.SameTurnConsistent" && o.Status == AutoOrg.Verify.Induction.InductionStatus.Proved);
            Assert.DoesNotContain(ind.Obligations, o => o.Status == AutoOrg.Verify.Induction.InductionStatus.Violated);
        }
    }

    [Fact]
    public async Task Tunable_FixedOncePerExploration_RealViolation_IsFoundAndReplayedWithoutDivergence()
    {
        const string src = """
            org TunableBug version "1.0"
              msg Check(id: Id)
              decision Gate(x: Int) -> Str first {
                x > tunable(50, 0..100) => "High"
                else => "Low"
              }
              actor Checker[id: Id] {
                state { both_high: Bool = false }
                on c: Check from Client {
                  let a = Gate(50)
                  let b = Gate(50)
                  if a == "High" && b == "High" { both_high = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 2 max_agent_steps: 0 max_world_inputs_per_key: 1 }
                input Client: Check -> Checker
                invariant NeverBothHigh: forall p in Checker: !p.both_high
              }
            """;

        var spec = AorgParser.Parse(src);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(rep.Passed);
        Assert.Equal("NeverBothHigh", rep.ViolatedProperty);
        Assert.NotNull(rep.CounterexampleTunables);
        Assert.Equal(0.0, rep.CounterexampleTunables!["Gate#0"]);
        AssertBfsAndTlc(src, expectedSafe: false);

        var scenario = AutoOrg.Cli.CounterexampleScenario.FromReport(rep, spec.Name, null, src);
        var roundtripped = AutoOrg.Cli.CounterexampleScenario.FromJson(scenario.ToJson());
        Assert.Equal(0.0, roundtripped.Tunables!["Gate#0"]);

        var replay = await AutoOrg.Cli.CounterexampleReplayer.ReplayAsync(spec, roundtripped);
        Assert.True(replay.Reproduced, replay.Describe());
        Assert.Empty(replay.Divergences);
    }

    [Fact]
    public void Tunable_CanSeparateTwoInputsInsideTheSameOrderedInterval()
    {
        var src = DomainProbe("x: Float, y: Float", "bad: Bool = false", """
            require m.x > 0.0 && m.y < 1.0
            let a = Gate(m.x)
            let b = Gate(m.y)
            bad = !a && b
            """, "!p.bad", extra: """
            decision Gate(x: Float) -> Bool first {
              x > tunable(0.7, 0.0..1.0) => true
              else => false
            }
            """);
        AssertBfsAndTlc(src, expectedSafe: false, expectedViolation: "Prop");
    }

    [Fact]
    public async Task Tunable_CrossCallIntermediateValue_IsExploredInBfsTlcAndReplay()
    {
        const string src = """
            org TunableMidpoint version "1.0"
              msg Check(id: Id)
              decision Gate(x: Int) -> Str first {
                x > tunable(50, 0..100) => "High"
                else => "Low"
              }
              actor Checker[id: Id] {
                state { split: Bool = false }
                on c: Check from Client {
                  let a = Gate(10)
                  let b = Gate(20)
                  if a == "Low" && b == "High" { split = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} max_mailboxes: 2 max_agent_steps: 0 max_world_inputs_per_key: 1 }
                input Client: Check -> Checker
                invariant NoSplit: forall p in Checker: !p.split
              }
            """;

        var spec = AorgParser.Parse(src);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(rep.Passed);
        Assert.Equal("NoSplit", rep.ViolatedProperty);
        Assert.NotNull(rep.CounterexampleTunables);
        Assert.InRange(rep.CounterexampleTunables!["Gate#0"], 10.0, 20.0);
        AssertBfsAndTlc(src, expectedSafe: false);

        var scenario = AutoOrg.Cli.CounterexampleScenario.FromReport(rep, spec.Name, null, src);
        var replay = await AutoOrg.Cli.CounterexampleReplayer.ReplayAsync(spec, scenario);
        Assert.True(replay.Reproduced, replay.Describe());
        Assert.Empty(replay.Divergences);
    }

    [Fact]
    public void NonIdKeyedActor_ExplicitKeysBound_DoesNotLeakToUnrelatedActors()
    {
        const string src = """
            org ScopedKeyBounds version "1.0"
              msg Ping(name: Str)
              msg AuditMsg(name: Str)
              actor Ledger[name: Str] {
                state { saw_admin: Bool = false }
                on p: Ping from Client {
                  if p.name == "admin" { saw_admin = true }
                }
              }
              actor Audit {
                state { saw_admin: Bool = false }
                on a: AuditMsg from Client {
                  if a.name == "admin" { saw_admin = true }
                }
              }
              verify V {
                bounds { max_mailboxes: 2 max_agent_steps: 0 max_world_inputs_per_key: 1 Keys_Ledger: {"alice"} }
                input Client: Ping -> Ledger
                input Client: AuditMsg -> Audit
                invariant LedgerNoAdmin: forall l in Ledger: !l.saw_admin
                invariant AuditNoAdmin: forall a in Audit: !a.saw_admin
              }
            """;

        var rep = VerifyBfs(src);
        Assert.False(rep.Passed);
        Assert.Equal("AuditNoAdmin", rep.ViolatedProperty);
        AssertBfsAndTlc(src, expectedSafe: false);
    }

    [Fact]
    public void NonIdKeyedActor_ViolationOnNewlyCreatedKey_IsCountedInActorKeyCounts()
    {
        const string src = """
            org NewKeyViolation version "1.0"
              msg Ping(name: Str)
              actor Ledger[name: Str] {
                state { bad: Bool = false }
                on p: Ping from Client {
                  if p.name == "admin" { bad = true }
                }
              }
              verify V {
                bounds { max_mailboxes: 2 max_agent_steps: 0 max_world_inputs_per_key: 1 }
                input Client: Ping -> Ledger
                invariant NoBad: forall l in Ledger: !l.bad
              }
            """;

        var rep = VerifyBfs(src);
        Assert.False(rep.Passed);
        Assert.Equal("NoBad", rep.ViolatedProperty);
        Assert.NotNull(rep.Coverage?.ActorKeyCounts);
        // Initial key "K1" plus newly created violating key "admin".
        Assert.True(rep.Coverage!.ActorKeyCounts!["Ledger"] >= 2);
    }

    [Fact]
    public void ManyTunables_RespectsMaxStatesWithoutAllocatingFullCartesianProduct()
    {
        var rows = string.Join("\n", Enumerable.Range(0, 15).Select(i => $"    x == {i} && y > tunable(1, 0..2) => \"R{i}\""));
        var src = $$"""
            org ManyTunables version "1.0"
              msg Go(id: Id, x: Int, y: Int)
              decision Big(x: Int, y: Int) -> Str collect {
            {{rows}}
              }
              actor Worker[id: Id] {
                state { done: Bool = false }
                on g: Go from Client {
                  let r = Big(g.x, g.y)
                  done = true
                }
              }
              verify V {
                bounds { Id: {"K1"} x: {0} y: {1} max_mailboxes: 2 max_agent_steps: 0 max_world_inputs_per_key: 1 max_states: 1 }
                input Client: Go -> Worker
                invariant Ok: forall w in Worker: w.done || !w.done
              }
            """;

        var spec = AorgParser.Parse(src);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0], maxStatesCap: 1);
        Assert.False(rep.Passed);
        Assert.Equal("StateLimitExceeded", rep.FailureKind);
    }
}
