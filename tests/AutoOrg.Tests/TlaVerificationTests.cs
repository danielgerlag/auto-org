using AutoOrg.Core;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

public sealed class TlaVerificationTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? Directory.GetCurrentDirectory();
    }

    [Fact]
    public void RuntimeProtocolSpecs_PassRealTlcModelChecking()
    {
        if (!TlcRunner.IsAvailable()) return;

        var root = FindRepoRoot();
        var outbox = TlcRunner.VerifyFile(
            Path.Combine(root, "specs", "tla", "TwoPhaseOutbox.tla"),
            Path.Combine(root, "specs", "tla", "TwoPhaseOutbox.cfg"),
            "TwoPhaseOutbox");
        Assert.True(outbox.Passed, outbox.RawOutput);
        Assert.True(outbox.DistinctStates > 100);

        var stash = TlcRunner.VerifyFile(
            Path.Combine(root, "specs", "tla", "StashAndRoleTaskGate.tla"),
            Path.Combine(root, "specs", "tla", "StashAndRoleTaskGate.cfg"),
            "StashAndRoleTaskGate");
        Assert.True(stash.Passed, stash.RawOutput);
        Assert.True(stash.DistinctStates > 10);

        var cluster = TlcRunner.VerifyFile(
            Path.Combine(root, "specs", "tla", "ClusterOutboxProtocol.tla"),
            Path.Combine(root, "specs", "tla", "ClusterOutboxProtocol.cfg"),
            "ClusterOutboxProtocol");
        Assert.True(cluster.Passed, cluster.RawOutput);
        Assert.True(cluster.DistinctStates > 1000);

        foreach (var (name, minStates) in new[]
        {
            ("LiveBundleUpgrade", 100),
            ("RoleTaskSlaRace", 20),
            ("DistributedBudget", 100),
            ("ThreadAndQuarantine", 100),
            ("ServerEndpointSecurity", 100),
            ("RoleTaskBrokerProtocol", 10),
            ("MultiOrgControlPlane", 500),
            ("IngressInbox", 10_000),
        })
        {
            var res = TlcRunner.VerifyFile(
                Path.Combine(root, "specs", "tla", $"{name}.tla"),
                Path.Combine(root, "specs", "tla", $"{name}.cfg"),
                name);
            Assert.True(res.Passed, $"{name} failed TLC:\n{res.RawOutput}");
            Assert.True(res.DistinctStates >= minStates, $"{name} only explored {res.DistinctStates} distinct states");
        }
    }

    [Fact]
    public void TlaEmitterAndTlcRunner_ProveValidSpecCatchViolatedSpecAndUnlockStrictFormal()
    {
        if (!TlcRunner.IsAvailable()) return;

        const string deskSrc = """
            org Desk {
              msg Pay(id: Id, amount: Int)
              actor Gate keyed_by(id: Id) {
                state { total: Int = 0 }
                on p: Pay from Customer { require p.amount <= 100 total = p.amount }
              }
              verify Safety {
                bounds { Id: {"T1"} amount: {40, 250} }
                world_emit Customer : Pay -> Gate
                invariant Capped: always forall g in Gate: g.total <= 100
              }
            }
            """;
        var deskSpec = AorgParser.Parse(deskSrc);

        // 1. Valid spec passes TLC and produces a valid StrictFormal OrgBundle (TLC certificate, signed)!
        var tlcPass = TlcRunner.VerifyOrgSpec(deskSpec, deskSpec.Verifications[0]);
        Assert.True(tlcPass.Passed, tlcPass.RawOutput);
        Assert.True(tlcPass.DistinctStates > 5);

        var cert = ProofCertifier.Certify(deskSpec, "tlc").Certificate!;
        Assert.Contains("tlc", cert.Engine);
        Assert.Equal(ProofTiers.StrictFormal, cert.Tier);
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var bundle = ProofCertifier.Seal(deskSpec, deskSrc, cert, key);
        var trust = new ProofTrustOptions { TrustedKeys = [ProofVerificationKey.FromPem(key.ExportSubjectPublicKeyInfoPem())] };
        bundle.VerifyIntegrity(ProofPolicy.StrictFormal, trust);

        // 2. Broken spec (removes Manager approval gate on >$100 refund) MUST fail TLC!
        const string brokenSrc = """
            org BrokenDesk version "0.1.0" {
              msg Pay(id: Id, amount: Int)
              role Manager { sla: 1h on_timeout -> expire }
              actor PayActor keyed_by(id: Id) {
                state {
                  paid: Bool = false
                  amount: Int = 0
                  approvals: Set<Str> = {}
                }
                on ev: Pay from Customer {
                  amount = ev.amount
                  paid = true
                }
              }
              verify BrokenProof {
                bounds {
                  Id: {"T1"}
                  amount: {50, 250}
                  MaxMailboxes: {3}
                  MaxAgentSteps: {1}
                }
                world_emit Customer : Pay -> PayActor
                invariant MustHaveManagerOver100:
                  always forall p in PayActor:
                    (p.paid && p.amount > 100) implies (Manager in p.approvals)
              }
            }
            """;
        var brokenSpec = AorgParser.Parse(brokenSrc);
        var tlcFail = TlcRunner.VerifyOrgSpec(brokenSpec, brokenSpec.Verifications[0]);
        Assert.False(tlcFail.Passed);
        Assert.Contains("MustHaveManagerOver100", tlcFail.ViolatedProperty ?? tlcFail.RawOutput);
    }

    [Fact]
    public void MultisetMailbox_CatchesDuplicateInFlightDelivery()
    {
        // A emits the same Hit twice: two identical records in flight, which a set-valued mailbox would collapse into one.
        const string src = """
            org DupDelivery version "1.0" {
              msg Start(id: Id)
              msg Hit(id: Id)
              actor A keyed_by(id: Id) {
                state { started: Bool = false }
                on m: Start from Ext {
                  started = true
                  emit Hit(m.id) -> B
                  emit Hit(m.id) -> B
                }
              }
              actor B keyed_by(id: Id) {
                state { hits: Int = 0 }
                on h: Hit from A { hits = hits + 1 }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {4} MaxAgentSteps: {1} }
                world_emit Ext : Start -> A
                invariant AtMostOnce: always forall b in B: b.hits <= 1
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bfs = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(bfs.Passed);
        Assert.Contains("AtMostOnce", bfs.ViolatedProperty ?? "");

        if (!TlcRunner.IsAvailable()) return;
        var tlc = TlcRunner.VerifyOrgSpec(spec, spec.Verifications[0]);
        Assert.False(tlc.Passed, tlc.RawOutput);
        Assert.Contains("Inv_AtMostOnce", tlc.ViolatedProperty ?? tlc.RawOutput);
    }

    [Fact]
    public void ActorOutputOverflowingTheMailbox_FailsTlcWithMailboxLimitExceeded()
    {
        if (!TlcRunner.IsAvailable()) return;
        const string src = """
            org MbOverflow version "1.0" {
              msg Start(id: Id)
              msg Bad(id: Id)
              actor A keyed_by(id: Id) {
                state { s: Bool = false }
                on m: Start from Ext { s = true emit Bad(m.id) -> B emit Bad(m.id) -> B }
              }
              actor B keyed_by(id: Id) {
                state { seen: Int = 0 }
                on m: Bad from A { seen = seen + 1 }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {1} MaxAgentSteps: {1} }
                world_emit Ext : Start -> A
                invariant Fine: always forall b in B: b.seen <= 2
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var tlc = TlcRunner.VerifyOrgSpec(spec, spec.Verifications[0]);
        Assert.False(tlc.Passed, tlc.RawOutput);
        Assert.Contains("Inv_MailboxLimitExceeded", tlc.ViolatedProperty ?? tlc.RawOutput);
    }

    [Fact]
    public void PerHandlerWeakFairness_PreventsStarvationByAnotherHandlersLoop()
    {
        if (!TlcRunner.IsAvailable()) return;

        // Toggler loops forever; Target's Finish is only delivered because handler(Target, 0) is weakly fair.
        const string src = """
            org FairToggle version "1.0" {
              msg Start(id: Id)
              msg Flip(id: Id)
              msg Finish(id: Id)
              actor Kicker keyed_by(id: Id) {
                state { kicked: Bool = false }
                on m: Start from Ext {
                  kicked = true
                  emit Flip(m.id) -> Toggler
                  emit Finish(m.id) -> Target
                }
              }
              actor Toggler keyed_by(id: Id) {
                state { lit: Bool = false }
                on f: Flip from Kicker | Toggler {
                  lit = !lit
                  emit Flip(f.id) -> Toggler
                }
              }
              actor Target keyed_by(id: Id) {
                state { done: Bool = false }
                on f: Finish from Kicker { done = true }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {4} MaxAgentSteps: {1} }
                world_emit Ext : Start -> Kicker
                temporal Finishes: eventually forall t in Target: t.done
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var verify = spec.Verifications[0];

        var tla = TlaEmitter.EmitTlaModule(spec, verify);
        Assert.Contains("WF_vars(Actor_Target_H0_Finish_Step)", tla);
        Assert.Contains("Spec == Init /\\ [][Next]_vars /\\ Fairness", tla);

        var fair = TlcRunner.VerifyOrgSpec(spec, verify);
        Assert.True(fair.Passed, fair.RawOutput);

        // The same model with only whole-system weak fairness lets the Toggler loop starve Target forever.
        var dir = Path.Combine(AppContext.BaseDirectory, $"tlc-fairness-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var modName = $"{spec.Name}_{verify.Name}";
            var tlaPath = Path.Combine(dir, $"{modName}.tla");
            var cfgPath = Path.Combine(dir, $"{modName}.cfg");
            File.WriteAllText(tlaPath, tla.Replace("Spec == Init /\\ [][Next]_vars /\\ Fairness", "Spec == Init /\\ [][Next]_vars /\\ WF_vars(Next)"));
            File.WriteAllText(cfgPath, TlaEmitter.EmitTlcConfig(spec, verify));
            var unfair = TlcRunner.VerifyFile(tlaPath, cfgPath, verify.Name);
            Assert.False(unfair.Passed, unfair.RawOutput);
            Assert.Matches(@"Temporal propert(ies were|y \S+ was) violated", unfair.RawOutput);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ApprovalsUseRuntimePayload_AndUnhandledMessagesAreDroppedFairly()
    {
        if (!TlcRunner.IsAvailable()) return;

        // Declared role_task carries [order_id, role, principal, hash, approved] back to the
        // requesting instance. Rogue's Order is not accepted by Gate; until it is dropped it fills the one mailbox slot.
        const string src = """
            org UndeclaredApproval version "1.0" {
              msg Order(order_id: Id)
              role_task ApproveOrder(order_id: Id) { prompt: "Approve?" response { approved: Bool } authorizes when approved }
              role Manager { sla: 1h on_timeout -> expire }
              actor Gate keyed_by(order_id: Id) {
                state { approved: Bool = false approver: Str = "" routed: Bool = true }
                on o: Order from Ext { assign ApproveOrder(order_id) -> {Manager} on_hash "H1" }
                on sig: ApproveOrder from Manager {
                  approved = true
                  approver = sig.role
                  routed = sig.hash == "H1" && sig.order_id == order_id
                }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {1} MaxAgentSteps: {1} }
                world_emit Rogue : Order -> Gate
                world_emit Ext : Order -> Gate
                invariant RoutedBack: always forall g in Gate: g.routed && (g.approved implies g.approver == "Manager")
                temporal Resolved: eventually forall g in Gate: g.approved || g.escalated
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var verify = spec.Verifications[0];
        var tla = TlaEmitter.EmitTlaModule(spec, verify);
        Assert.Contains("Role_Task_Step", tla);
        Assert.Contains("WF_vars(Actor_Gate_Drop_Step)", tla);

        var tlc = TlcRunner.VerifyOrgSpec(spec, verify);
        Assert.True(tlc.Passed, tlc.RawOutput);
    }

    [Theory]
    [InlineData("timer", false)]
    [InlineData("reminder", true)]
    public void LosingAnEphemeralTimerIsUnfair_DurableReminderIsNot(string kind, bool expectedPass)
    {
        if (!TlcRunner.IsAvailable()) return;

        // Every class is weakly fair except losing an ephemeral timer, so only the reminder guarantees completion.
        var src = $$"""
            org TickDone version "1.0" {
              msg Start(id: Id)
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on m: Start from Ext { schedule_{{kind}} t after 10s }
                on {{kind}} t { done = true }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {4} MaxAgentSteps: {1} }
                world_emit Ext : Start -> A
                temporal Finishes: eventually forall a in A: a.done
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var tlc = TlcRunner.VerifyOrgSpec(spec, spec.Verifications[0]);
        Assert.Equal(expectedPass, tlc.Passed);
        if (!expectedPass)
            Assert.Contains("Temporal propert", tlc.ViolatedProperty ?? tlc.RawOutput);
    }

    // --- TLA+ backend parity with the BFS checker (each case once diverged: TLC failed specs BFS proves, or passed
    // ones it refutes) ---

    /// <summary>
    /// Runs both engines; TLC must reach the same verdict (and property) without a backend error. With
    /// <paramref name="sameStateSpace"/> (for specs that turn reductions off) it must also reach exactly the BFS states.
    /// </summary>
    private static void AssertTlcAgreesWithBfs(string src, bool expectedPass, string? property = null, bool sameStateSpace = false)
    {
        var spec = AorgParser.Parse(src);
        var verify = spec.Verifications[0];
        var bfs = OrgModelChecker.Verify(spec, verify);
        Assert.True(expectedPass == bfs.Passed, $"BFS: {bfs.FailureKind} {bfs.ViolatedProperty}");
        if (property is not null && !expectedPass) Assert.Equal(property, bfs.ViolatedProperty);
        if (!TlcRunner.IsAvailable()) return;

        var tlc = TlcRunner.VerifyOrgSpec(spec, verify, workers: 1);
        Assert.True(tlc.BackendError is null, tlc.BackendError);
        Assert.True(expectedPass == tlc.Passed, tlc.RawOutput);
        if (sameStateSpace) Assert.Equal(bfs.ExploredStates, tlc.DistinctStates);
        if (!expectedPass)
        {
            Assert.NotNull(tlc.Counterexample);
            if (property is not null) Assert.Equal(property, tlc.Counterexample!.AorgProperty);
        }
    }

    private static TlcRunResult TlcOnly(string src)
    {
        var spec = AorgParser.Parse(src);
        Assert.True(OrgModelChecker.Verify(spec, spec.Verifications[0]).Passed);
        return TlcRunner.VerifyOrgSpec(spec, spec.Verifications[0], workers: 1);
    }

    [Theory]
    [InlineData("m.s > 1", true)]
    [InlineData("m.s > 0", false)]
    [InlineData("min(m.s, 2) > 1", true)]
    [InlineData("max(m.s, 0) + 1 >= 1.5", false)]
    public void IntAndFloatCompareByValue(string condition, bool expectedPass)
    {
        // A Float field (milli-units in TLA+) compared with an Int literal: 0.5 > 1 used to become 500 > 1.
        AssertTlcAgreesWithBfs($$"""
            org IntVsFloat version "0.1.0" {
              msg Score(id: Id, s: Float)
              actor A keyed_by(id: Id) {
                state { high: Bool = false }
                on m: Score from W {
                  require m.s <= 1.0
                  if {{condition}} { high = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} s: {0.5} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : Score -> A
                invariant NeverHigh: always forall a in A: !a.high
              }
            }
            """, expectedPass, "NeverHigh");
    }

    [Theory]
    [InlineData(300, true)]
    [InlineData(150, false)]
    public void IntComparedWithATunable_UsesTheTunablesValue(int amount, bool expectedPass)
    {
        // `amount > tunable(100, 50..200)`: the Int side used to stay unscaled against the scaled tunable.
        AssertTlcAgreesWithBfs($$"""
            org IntVsTunable version "0.1.0" {
              msg Order(id: Id, amount: Int)
              decision Tier(amount: Int) -> Str by table(first) {
                when amount > tunable(100, 50..200) => "High"
                when true => "Low"
              }
              actor A keyed_by(id: Id) {
                state { low: Bool = false }
                on m: Order from W {
                  require m.amount >= {{amount}}
                  let v = decide Tier(m.amount)
                  if v == "Low" { low = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} amount: {{{amount}}} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : Order -> A
                invariant NeverLow: always forall a in A: !a.low
              }
            }
            """, expectedPass, "NeverLow");
    }

    [Fact]
    public void NumbersOutsideTlcsIntegers_AreABackendError_NotASilentlySaturatedValue()
    {
        // Per-spec scaling & pair encoding now handle 3e6 and 0.0005 faithfully; genuinely unrepresentable
        // magnitudes (beyond pair encoding's ~2.1e18 / scale) and sub-1e-12 fractions still refuse cleanly.
        const string bigSrc = """
            org BigFloat version "0.1.0" {
              msg Deal(id: Id, v: Float)
              actor A keyed_by(id: Id) {
                state { lo: Bool = false }
                on m: Deal from W {
                  require m.v >= 3000000.0
                  if m.v > 2500000.0 { lo = false } else { lo = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} v: {3000000.0} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : Deal -> A
                invariant NeverLo: always forall a in A: !a.lo
              }
            }
            """;
        AssertTlcAgreesWithBfs(bigSrc, expectedPass: true, "NeverLo");
        AssertTlcAgreesWithBfs(bigSrc.Replace("3000000.0", "0.001").Replace("2500000.0", "0.0005"), expectedPass: true, "NeverLo");

        var huge = AorgParser.Parse(bigSrc.Replace("3000000.0", "100000000000000000000.0").Replace("2500000.0", "50000000000000000000.0"));
        var ex = Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(huge, huge.Verifications[0]));
        Assert.Contains("32-bit", ex.Message);

        var tlc = TlcRunner.VerifyOrgSpec(huge, huge.Verifications[0]);
        Assert.False(tlc.Passed);
        Assert.Contains("32-bit", tlc.BackendError);
        Assert.Null(tlc.ViolatedProperty);
        Assert.Null(tlc.Counterexample);

        // A constant finer than the pair scale limit (1e-12) cannot be represented either; it must refuse rather than round.
        var fine = AorgParser.Parse(bigSrc.Replace("3000000.0", "0.0").Replace("2500000.0", "0.000000000000001"));
        var fineEx = Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(fine, fine.Verifications[0]));
        Assert.Contains("exactly", fineEx.Message);
    }

    [Theory]
    [InlineData("5000000.25", "5000000.0", false)]
    [InlineData("5000000.25", "5000000.5", true)]
    [InlineData("100000000.001", "100000000.0", false)]
    [InlineData("100000000.001", "100000000.002", true)]
    public void LargeAndWideFloats_UsePerSpecScaleOrPairs_AndAgreeWithBfs(string bound, string threshold, bool expectedPass)
    {
        AssertTlcAgreesWithBfs($$"""
            org WideFloat version "0.1.0" {
              msg Deal(id: Id, v: Float)
              actor A keyed_by(id: Id) {
                state { hit: Bool = false }
                on m: Deal from W {
                  if m.v > {{threshold}} { hit = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} v: {{{bound}}} AutoDomains: {false} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : Deal -> A
                invariant NoHit: always forall a in A: !a.hit
              }
            }
            """, expectedPass, "NoHit");
    }

    [Fact]
    public void FloatRoundingBoundary_RefusesRatherThanDisagreeingWithBfs_WhileSafeComparisonsAgree()
    {
        if (!TlcRunner.IsAvailable()) return;

        // 0.1 + 0.2 > 0.3 is TRUE in IEEE double (0.30000000000000004 > 0.3) and FALSE in exact decimal.
        // TLC must refuse at the exact boundary rather than silently passing when BFS fails.
        const string boundarySrc = """
            org RoundBoundary version "0.1.0" {
              msg M(id: Id, x: Float)
              actor A keyed_by(id: Id) {
                state { hit: Bool = false }
                on m: M from W {
                  if m.x + 0.2 > 0.3 { hit = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} x: {0.1} AutoDomains: {false} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : M -> A
                invariant NoHit: always forall a in A: !a.hit
              }
            }
            """;
        var bSpec = AorgParser.Parse(boundarySrc);
        var bfs = OrgModelChecker.Verify(bSpec, bSpec.Verifications[0]);
        Assert.False(bfs.Passed);
        Assert.Equal("NoHit", bfs.ViolatedProperty);

        var tlc = TlcRunner.VerifyOrgSpec(bSpec, bSpec.Verifications[0]);
        Assert.False(tlc.Passed);
        Assert.NotNull(tlc.BackendError);
        Assert.Contains("rounding", tlc.BackendError, StringComparison.OrdinalIgnoreCase);

        // Non-boundary non-dyadic comparison, dyadic boundary, and equality (1e-9 tolerance) all agree with BFS.
        AssertTlcAgreesWithBfs(boundarySrc.Replace("m.x + 0.2 > 0.3", "m.x + 0.2 > 0.25"), expectedPass: false, "NoHit");
        AssertTlcAgreesWithBfs(boundarySrc.Replace("m.x + 0.2 > 0.3", "m.x + 0.2 == 0.3"), expectedPass: false, "NoHit");
        AssertTlcAgreesWithBfs(boundarySrc.Replace("x: {0.1}", "x: {0.5}").Replace("m.x + 0.2 > 0.3", "m.x + 0.25 <= 0.75"), expectedPass: false, "NoHit");

        // SSA local assignment preserves rounding provenance (`tmp = m.x + 0.2; if tmp > 0.3`).
        var localSpec = AorgParser.Parse(boundarySrc.Replace("if m.x + 0.2 > 0.3 { hit = true }", "tmp = m.x + 0.2\n      if tmp > 0.3 { hit = true }"));
        Assert.False(OrgModelChecker.Verify(localSpec, localSpec.Verifications[0]).Passed);
        var localTlc = TlcRunner.VerifyOrgSpec(localSpec, localSpec.Verifications[0]);
        Assert.False(localTlc.Passed);
        Assert.NotNull(localTlc.BackendError);
        Assert.Contains("rounding", localTlc.BackendError, StringComparison.OrdinalIgnoreCase);

        // Magnitude-dependent binary64 precision loss: 1e8 + 1e-9 == 1e8 in binary64, so `<= m.x` is TRUE in BFS.
        var lossSpec = AorgParser.Parse(boundarySrc.Replace("x: {0.1}", "x: {100000000.0}").Replace("m.x + 0.2 > 0.3", "m.x + 0.000000001 <= m.x"));
        Assert.False(OrgModelChecker.Verify(lossSpec, lossSpec.Verifications[0]).Passed);
        var lossTlc = TlcRunner.VerifyOrgSpec(lossSpec, lossSpec.Verifications[0]);
        Assert.False(lossTlc.Passed);
        Assert.NotNull(lossTlc.BackendError);
        Assert.Contains("rounding", lossTlc.BackendError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SixteenDigitDoubles_EqualityToleranceBoundary_CentsPairConversion_AndUtilitySixDecimalRounding()
    {
        if (!TlcRunner.IsAvailable()) return;

        // 1. 16-digit distinct doubles (1000000000000001.0 vs 1000000000000000.0) must not collapse via 15-digit decimal cast.
        AssertTlcAgreesWithBfs("""
            org Exact16 version "0.1.0" {
              msg M(id: Id, x: Float)
              actor A keyed_by(id: Id) {
                state { hit: Bool = false }
                on m: M from W { if m.x > 1000000000000000.0 { hit = true } }
              }
              verify V {
                bounds { Id: {"K1"} x: {1000000000000001.0} AutoDomains: {false} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : M -> A
                invariant NoHit: always forall a in A: !a.hit
              }
            }
            """, expectedPass: false, "NoHit");

        // 2. Binary64 1e-9 equality tolerance boundary: 1.000000002 - 1.000000001 < 1e-9 in double; TLC must refuse, not falsely pass.
        var eqSpec = AorgParser.Parse("""
            org EqTol version "0.1.0" {
              msg M(id: Id, x: Float)
              actor A keyed_by(id: Id) {
                state { hit: Bool = false }
                on m: M from W { if m.x == 1.000000001 { hit = true } }
              }
              verify V {
                bounds { Id: {"K1"} x: {1.000000002} AutoDomains: {false} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : M -> A
                invariant NoHit: always forall a in A: !a.hit
              }
            }
            """);
        Assert.False(OrgModelChecker.Verify(eqSpec, eqSpec.Verifications[0]).Passed);
        var eqTlc = TlcRunner.VerifyOrgSpec(eqSpec, eqSpec.Verifications[0]);
        Assert.False(eqTlc.Passed);
        Assert.NotNull(eqTlc.BackendError);
        Assert.Contains("1e-9", eqTlc.BackendError);

        // 3. Scale 125_000_000_000 (from 0.000000000008): _ao_FOfCents must encode $0.01 exactly (not truncate to $0.008).
        AssertTlcAgreesWithBfs("""
            org FineCents version "0.1.0" {
              msg M(id: Id, x: Float)
              tool T { effect: read_only cost_usd: 0.01 op run() -> Int }
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on m: M from W {
                  if m.x > 0.000000000008 {
                    let r = call T.run()
                    done = true
                  }
                }
              }
              verify V {
                bounds { Id: {"K1"} x: {1.0} run: {1} AutoDomains: {false} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : M -> A
                invariant Budget: always correlation_cost <= 0.009
              }
            }
            """, expectedPass: false, "Budget");

        // 4. Utility score finer than 6 decimals (0.0000001 rounds to 0.0 at runtime via Math.Round(score, 6)): TLC must refuse.
        var utilSpec = AorgParser.Parse("""
            org UtilRound6 version "0.1.0" {
              msg M(id: Id, x: Float)
              decision Rank(x: Float) -> Float by utility {
                maximize 1.0 * linear(x, 0.0..1.0)
              }
              actor A keyed_by(id: Id) {
                state { hit: Bool = false }
                on m: M from W {
                  let r = decide Rank(m.x)
                  if r == 0.0 { hit = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} x: {0.0000001} AutoDomains: {false} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : M -> A
                invariant NoHit: always forall a in A: !a.hit
              }
            }
            """);
        Assert.False(OrgModelChecker.Verify(utilSpec, utilSpec.Verifications[0]).Passed);
        var utilTlc = TlcRunner.VerifyOrgSpec(utilSpec, utilSpec.Verifications[0]);
        Assert.False(utilTlc.Passed);
        Assert.NotNull(utilTlc.BackendError);
        Assert.Contains("6 decimals", utilTlc.BackendError);
    }

    [Theory]
    [InlineData("when x >= 0 => \"A\"\n when x <= 5 => \"B\"", false, "ContractViolation")]
    [InlineData("when x > 10 => \"A\"", false, "ContractViolation")]
    [InlineData("when x < 5 => \"A\"\n when x >= 5 => \"B\"", true, "NoHit")]
    public void UniqueDecisionHitPolicy_MatchesBfsOnViolationsAndValidTables(string rows, bool expectedPass, string expectedKind)
    {
        var src = $$"""
            org UniqueTable version "0.1.0" {
              msg M(id: Id, x: Int)
              decision Pick(x: Int) -> Str by table(unique) {
                {{rows}}
              }
              actor A keyed_by(id: Id) {
                state { hit: Bool = false }
                on m: M from W {
                  let r = decide Pick(m.x)
                  if r == "C" { hit = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} x: {2} AutoDomains: {false} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : M -> A
                invariant NoHit: always forall a in A: !a.hit
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bfs = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.Equal(expectedPass, bfs.Passed);
        if (!expectedPass)
        {
            Assert.Equal(expectedKind, bfs.FailureKind);
            Assert.StartsWith("EVAL_ERROR:", bfs.ViolatedProperty);
        }

        if (!TlcRunner.IsAvailable()) return;
        var tlc = TlcRunner.VerifyOrgSpec(spec, spec.Verifications[0]);
        Assert.True(tlc.BackendError is null, tlc.BackendError);
        Assert.Equal(expectedPass, tlc.Passed);
        if (!expectedPass)
        {
            Assert.Equal("ContractViolation", tlc.Counterexample?.FailureKind);
            Assert.Equal("EVAL_ERROR", tlc.Counterexample?.AorgProperty);
        }
    }

    [Theory]
    [InlineData("r > 2.0", true)]
    [InlineData("r > 0.1", false)]
    [InlineData("r < 0.0", true)]
    public void UtilityDecisions_ScoreExactlyLikeTheEvaluator(string condition, bool expectedPass)
    {
        // The score is 0.2 (or -1 when the hard constraint fails); TLA+ used to emit `""` for any utility decision.
        AssertTlcAgreesWithBfs($$"""
            org Utility version "0.1.0" {
              msg Offer(id: Id, price: Int)
              decision Rank(price: Int) -> Float by utility {
                require price >= 0
                maximize 1.0 * linear(price, 0.0..100.0)
              }
              actor A keyed_by(id: Id) {
                state { bad: Bool = false }
                on m: Offer from W {
                  require m.price == 20
                  let r = decide Rank(m.price)
                  if {{condition}} { bad = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} price: {20} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : Offer -> A
                invariant NeverBad: always forall a in A: !a.bad
              }
            }
            """, expectedPass, "NeverBad");
    }

    [Fact]
    public void UtilityScoresFinerThanAMilliUnit_StopTlcWithABackendError()
    {
        if (!TlcRunner.IsAvailable()) return;
        // 1/3 has no exact milli-unit representation: TLC must stop and say so rather than round.
        var tlc = TlcOnly("""
            org Third version "0.1.0" {
              msg Offer(id: Id, price: Int)
              decision Rank(price: Int) -> Float by utility {
                maximize 1.0 * linear(price, 0..3)
              }
              actor A keyed_by(id: Id) {
                state { bad: Bool = false }
                on m: Offer from W {
                  let r = decide Rank(m.price)
                  if r > 2.0 { bad = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} price: {1} AutoDomains: {false} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : Offer -> A
                invariant NeverBad: always forall a in A: !a.bad
              }
            }
            """);
        Assert.False(tlc.Passed);
        Assert.Contains("utility decision Rank term 1", tlc.BackendError);
        Assert.Null(tlc.Counterexample);
    }

    [Theory]
    [InlineData("require !is_empty(m.text)", "a.seen implies true", true)]
    [InlineData("require is_empty(m.text)", "!a.seen", false)]
    [InlineData("require non_empty(m.text) && len(m.text) == 2", "!a.seen", false)]
    [InlineData("require size(m.text) > 2", "!a.seen", false)]
    public void StringEmptinessAndLength_AreStringOperations(string guard, string invariant, bool expectedPass)
    {
        // is_empty/len on a Str used to be emitted as set operations, which TLC cannot evaluate on strings. The text
        // domain also holds strings of each compared length (here "xxx"), so `size(m.text) > 2` is reachable.
        AssertTlcAgreesWithBfs($$"""
            org StrOps version "0.1.0" {
              msg Note(id: Id, text: Str)
              actor A keyed_by(id: Id) {
                state { seen: Bool = false }
                on m: Note from W {
                  {{guard}}
                  seen = true
                }
              }
              verify V {
                bounds { Id: {"K1"} text: {"", "hi"} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : Note -> A
                invariant Ok: always forall a in A: {{invariant}}
              }
            }
            """, expectedPass, "Ok");
    }

    [Theory]
    [InlineData("m.tier == Gold && m.rush", false)]
    [InlineData("m.h == \"H9\" && size(m.text) == 300", false)]
    [InlineData("m.tier == Gold && m.rush && !m.rush", true)]
    public void TypedBoundsAndStringLengths_UseTheCheckersDomains(string cond, bool expectedPass)
    {
        // Bool/enum/Hash bounds add values to the type's own (TLA+ used to range over the bounds only), and lengths
        // compared with size/len derive long strings, which TLA+ measures with Len.
        AssertTlcAgreesWithBfs($$"""
            org TypedBounds version "0.1.0" {
              enum Tier { Basic, Gold }
              msg Post(id: Id, tier: Tier, rush: Bool, h: Hash, text: Str)
              actor A keyed_by(id: Id) {
                state { bad: Bool = false }
                on m: Post from W { if {{cond}} { bad = true } }
              }
              verify V {
                bounds { Id: {"K1"} tier: {Basic} rush: {false} h: {"H9"} SymmetryReduction: {false} PartialOrderReduction: {false} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : Post -> A
                invariant NeverBad: always forall a in A: !a.bad
              }
            }
            """, expectedPass, "NeverBad", sameStateSpace: expectedPass);
    }

    [Theory]
    [InlineData("Int", "result >= x + 2 && result <= x + 2", "r == m.n + 2 && m.n > 7", false)]
    [InlineData("Int", "result >= x + 2 && result <= x + 2", "r != m.n + 2", true)]
    [InlineData("Float", "result > x + 0.5 && result < x + 0.52", "r > m.n + 0.5 && m.n > 7", false)]
    [InlineData("Int", "abs(result - x) == 3", "r == m.n - 3 && m.n > 7", false)]
    public void ExternResults_IncludeTheEnsuresFlipPointsForTheActualArguments(string ret, string ensures, string cond, bool expectedPass)
    {
        // Results just inside a tight `ensures` are tried for every argument value, so the step isn't dropped.
        AssertTlcAgreesWithBfs($$"""
            org TightExtern version "0.1.0" {
              msg Req(id: Id, n: Int)
              extern fn f(x: Int) -> {{ret}}
                ensures {{ensures}}
              actor A keyed_by(id: Id) {
                state { bad: Bool = false }
                on m: Req from W {
                  let r = extern f(m.n)
                  if {{cond}} { bad = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} SymmetryReduction: {false} PartialOrderReduction: {false} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : Req -> A
                invariant NeverBad: always forall a in A: !a.bad
              }
            }
            """, expectedPass, "NeverBad", sameStateSpace: expectedPass);
    }

    [Theory]
    [InlineData("extern fn classify(x: Int) -> Verdict", "let v = extern classify(m.x)", "v == Deny", false)]
    [InlineData("tool Risk { effect: read_only op classify(x: Int) -> Verdict }", "let v = call Risk.classify(m.x)", "v == Deny", false)]
    [InlineData("extern fn classify(x: Int) -> Hash", "let v = extern classify(m.x)", "v == \"H2\"", false)]
    [InlineData("extern fn classify(x: Int) -> Verdict", "let v = extern classify(m.x)", "v == Deny && v == Approve", true)]
    public void EnumAndHashResults_RangeOverTheTypesValues(string decl, string call, string cond, bool expectedPass)
    {
        // The checker used to try only a placeholder ("extern_ok", "Passed"/"Failed") for such results, so no branch
        // testing a real value of the type was ever explored.
        AssertTlcAgreesWithBfs($$"""
            org EnumResult version "0.1.0" {
              enum Verdict { Approve, Deny }
              msg Req(id: Id, x: Int)
              {{decl}}
              actor A keyed_by(id: Id) {
                state { bad: Bool = false }
                on m: Req from W {
                  {{call}}
                  if {{cond}} { bad = true }
                }
              }
              verify V {
                bounds { Id: {"K1"} SymmetryReduction: {false} PartialOrderReduction: {false} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : Req -> A
                invariant NeverBad: always forall a in A: !a.bad
              }
            }
            """, expectedPass, "NeverBad", sameStateSpace: expectedPass);
    }

    [Fact]
    public void ExternWithNoResultSatisfyingEnsures_FailsClosedAsAContractViolation()
    {
        const string src = """
            org NoResult version "0.1.0" {
              msg Req(id: Id, n: Int)
              extern fn f(x: Int) -> Int
                ensures result > x && result < x + 1
              actor A keyed_by(id: Id) {
                state { got: Int = 0 }
                on m: Req from W {
                  let r = extern f(m.n)
                  got = r
                }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : Req -> A
                invariant Any: always forall a in A: a.got == a.got
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bfs = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.Equal("ContractViolation", bfs.FailureKind);
        Assert.StartsWith("ENSURES_UNSATISFIED:", bfs.ViolatedProperty);
        if (!TlcRunner.IsAvailable()) return;

        var tlc = TlcRunner.VerifyOrgSpec(spec, spec.Verifications[0], workers: 1);
        Assert.True(tlc.BackendError is null, tlc.BackendError);
        Assert.False(tlc.Passed);
        Assert.Equal("ContractViolation", tlc.Counterexample?.FailureKind);
        Assert.Equal("ENSURES_UNSATISFIED", tlc.Counterexample?.AorgProperty);
    }

    [Fact]
    public void TlcEvaluationErrors_AreBackendErrors_NotViolationsWithACounterexample()
    {
        if (!TlcRunner.IsAvailable()) return;
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-tlc-err-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "EvalError.tla"), """
                ---- MODULE EvalError ----
                EXTENDS Integers
                VARIABLE x
                Init == x = 0
                Next == x' = (x + 1) % 3
                Inv == x \in {"a"} \/ x < 5
                ====
                """);
            File.WriteAllText(Path.Combine(dir, "EvalError.cfg"), "INIT Init\nNEXT Next\nINVARIANT Inv\n");
            var r = TlcRunner.VerifyFile(Path.Combine(dir, "EvalError.tla"), Path.Combine(dir, "EvalError.cfg"), "EvalError");
            Assert.False(r.Passed);
            Assert.Null(r.ViolatedProperty);
            Assert.Null(r.Counterexample);
            Assert.Contains("not a property violation", r.BackendError);
            Assert.Contains("Attempted to check equality", r.BackendError);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("temporal Fires: eventually forall b in B: b.fired", true, null)]
    [InlineData("invariant NeverFired: always forall b in B: !b.fired", false, "NeverFired")]
    [InlineData("invariant NoGreeting: always forall a in A: !a.greeted", false, "NoGreeting")]
    public void ActorsKeyedByANonIdField_ReceiveTheirMessages(string property, bool expectedPass, string? name)
    {
        // A is keyed by a Str field with no explicit bound: its routing keys come from the derived payload domain, which
        // the instance domain used to miss, so messages sat unhandled and safety properties held vacuously.
        AssertTlcAgreesWithBfs($$"""
            org StrKeyed version "0.1.0" {
              msg Hello(name: Str)
              msg Done(ok: Bool)
              actor A keyed_by(name: Str) {
                state { greeted: Bool = false }
                on m: Hello from W {
                  greeted = true
                  emit Done(true) -> B
                }
              }
              actor B {
                state { fired: Bool = false }
                on d: Done from A { fired = true }
              }
              verify V {
                bounds { MaxMailboxes: {3} MaxAgentSteps: {0} }
                world_emit W : Hello -> A
                {{property}}
              }
            }
            """, expectedPass, name);
    }

    [Theory]
    [InlineData("call Pay.pay(id)\n      require m.ok", "false", true)]
    [InlineData("call Pay.pay(id)\n      require m.ok", "true", false)]
    [InlineData("call Pay.pay(id)\n      call Look.get(id)\n      require m.ok", "false", true)]
    [InlineData("call Pay.pay(id)\n      call Look.get(id)\n      require m.ok", "true", false)]
    public void IrreversibleToolCost_IsChargedOnlyWhenTheTurnCommits(string body, string ok, bool expectedPass)
    {
        // The kernel stages an irreversible call in the outbox: a guard-blocked turn never pays for it, and a turn that
        // suspends at a later pre-commit call pays for it only once it commits after resuming.
        AssertTlcAgreesWithBfs($$"""
            org IrreversibleCost version "0.1.0" {
              msg Req(id: Id, ok: Bool)
              tool Pay {
                effect: external_irreversible
                op pay(id: Id) -> Str
                cost_usd: 0.60
              }
              tool Look { effect: read_only op get(id: Id) -> Str }
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                reentrant on m: Req from W {
                  {{body}}
                  done = true
                }
              }
              verify V {
                bounds { Id: {"K1"} ok: {{{ok}}} AutoDomains: {false} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit W : Req -> A
                invariant NoSpend: always correlation_cost <= 0.50
              }
            }
            """, expectedPass, "NoSpend");
    }

    [Fact]
    public void ReentrantResume_MergesSetAdditionsIntoTheLatestState()
    {
        // While Add waits on Lookup, Mark adds "m"; the resumed Add must merge its own addition rather than overwrite the set.
        AssertTlcAgreesWithBfs("""
            org Rebase version "0.1.0" {
              msg Add(id: Id, tag: Str)
              msg Mark(id: Id)
              tool Lookup { effect: read_only op get(id: Id) -> Str }
              actor A keyed_by(id: Id) {
                state {
                  tags: Set<Str> = {}
                  marked: Bool = false
                }
                reentrant on m: Add from W {
                  tags += m.tag
                  let r = call Lookup.get(id)
                }
                on k: Mark from W {
                  tags += "m"
                  marked = true
                }
              }
              verify V {
                bounds { Id: {"K1"} tag: {"a"} MaxMailboxes: {3} MaxAgentSteps: {0} MaxWorldInputsPerKey: {1} }
                world_emit W : Add -> A
                world_emit W : Mark -> A
                invariant MarkKept: always forall a in A: a.marked implies "m" in a.tags
              }
            }
            """, expectedPass: true);
    }

    [Fact]
    public void ReentrantResume_ReappliesAWriteOfAnUnchangedValue()
    {
        // Go writes `flag = false` (already false) before waiting; Raise sets it meanwhile. RebaseState re-applies Go's
        // write, so a finished Go never leaves the flag raised. TLA+ used to skip writes that didn't change the value.
        AssertTlcAgreesWithBfs("""
            org UnchangedWrite version "0.1.0" {
              msg Go(id: Id)
              msg Raise(id: Id)
              tool T { effect: read_only op get(id: Id) -> Str }
              actor A keyed_by(id: Id) {
                state { flag: Bool = false done: Bool = false }
                reentrant on g: Go from W {
                  flag = false
                  call T.get(id)
                  done = true
                }
                on r: Raise from W {
                  require !done
                  flag = true
                }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {3} MaxAgentSteps: {0} MaxWorldInputsPerKey: {1} }
                world_emit W : Go -> A
                world_emit W : Raise -> A
                invariant Lowered: always forall a in A: a.done implies !a.flag
              }
            }
            """, expectedPass: true);
    }

    [Theory]
    [InlineData("SeenCurrent: always forall a in A: a.done implies a.seen == a.cnt", false, "SeenCurrent", "")]
    [InlineData("Bounded: always forall a in A: a.cnt <= 5", true, null, "SymmetryReduction: {false} PartialOrderReduction: {false} ")]
    public void ReentrantResume_MaySuspendAgain(string invariant, bool expectedPass, string? property, string reductions)
    {
        // Go reads `cnt` after its first wait and may suspend again at its second call, letting Bump change `cnt` before
        // Go commits. The BFS checker allows that second suspension (TLA+ used to run every resumed turn to completion),
        // and identifies a turn parked with the same continuation by different paths: the state spaces match exactly.
        AssertTlcAgreesWithBfs($$"""
            org ReYield version "0.1.0" {
              msg Go(id: Id)
              msg Bump(id: Id)
              tool T { effect: read_only op get(id: Id) -> Str }
              actor A keyed_by(id: Id) {
                state { cnt: Int = 0 seen: Int = 0 done: Bool = false }
                reentrant on g: Go from W {
                  call T.get(id)
                  seen = cnt
                  call T.get(id)
                  done = true
                }
                on b: Bump from W {
                  require !done
                  cnt = cnt + 1
                }
              }
              verify V {
                bounds { {{reductions}}Id: {"K1"} MaxMailboxes: {3} MaxAgentSteps: {0} MaxWorldInputsPerKey: {1} }
                world_emit W : Go -> A
                world_emit W : Bump -> A
                invariant {{invariant}}
              }
            }
            """, expectedPass, property, sameStateSpace: reductions.Length > 0);
    }

    [Theory]
    [InlineData("false", true)]
    [InlineData("true", false)]
    public void SuspendedTurnsKeepTheirOutboxUntilTheyCommit(string ok, bool expectedPass)
    {
        // Ping is staged before the turn waits; it is sent only if the resumed turn commits (TLA+ used to send it on suspend).
        AssertTlcAgreesWithBfs($$"""
            org StagedOutbox version "0.1.0" {
              msg Go(id: Id, ok: Bool)
              msg Ping(id: Id)
              tool T { effect: read_only op get(id: Id) -> Str }
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                reentrant on g: Go from W {
                  emit Ping(id) -> B
                  call T.get(id)
                  require g.ok
                  done = true
                }
              }
              actor B keyed_by(id: Id) {
                state { got: Bool = false }
                on p: Ping from A { got = true }
              }
              verify V {
                bounds { Id: {"K1"} ok: {{{ok}}} AutoDomains: {false} MaxMailboxes: {3} MaxAgentSteps: {0} }
                world_emit W : Go -> A
                invariant NeverPinged: always forall b in B: !b.got
              }
            }
            """, expectedPass, "NeverPinged");
    }
}