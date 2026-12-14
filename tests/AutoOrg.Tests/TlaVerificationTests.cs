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
            Path.Combine(root, "specs", "tla", "StashAndApprovalGate.tla"),
            Path.Combine(root, "specs", "tla", "StashAndApprovalGate.cfg"),
            "StashAndApprovalGate");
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
            ("ApprovalSlaRace", 20),
            ("DistributedBudget", 100),
            ("ThreadAndQuarantine", 100),
            ("ServerEndpointSecurity", 100),
            ("ApprovalBrokerProtocol", 10),
            ("MultiOrgControlPlane", 500),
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

        var root = FindRepoRoot();
        var deskPath = Path.Combine(root, "examples", "SimpleSupportDesk", "desk.aorg");
        var deskSrc = File.ReadAllText(deskPath);
        var deskSpec = AorgParser.ParseFile(deskPath);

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
              role Manager { sla: 1h on_timeout -> default_reject }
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
            Assert.Contains("Temporal properties were violated", unfair.RawOutput);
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

        // No `msg ApprovalGranted` is declared: the approval still carries [order_id, role, payload_hash] back to the
        // requesting instance. Rogue's Order is not accepted by Gate; until it is dropped it fills the one mailbox slot.
        const string src = """
            org UndeclaredApproval version "1.0" {
              msg Order(order_id: Id)
              role Manager { sla: 1h on_timeout -> default_reject }
              actor Gate keyed_by(order_id: Id) {
                state { approved: Bool = false approver: Str = "" routed: Bool = true }
                on o: Order from Ext { request_approval {Manager} on_hash "H1" }
                on sig: ApprovalGranted from Manager {
                  approved = true
                  approver = sig.role
                  routed = sig.payload_hash == "H1" && sig.order_id == order_id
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
        Assert.Contains("payload |-> [order_id |-> _ao_pa.key, role |-> _ao_pa.role, payload_hash |-> _ao_pa.hash]", tla);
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
            Assert.Contains("Temporal properties", tlc.ViolatedProperty ?? tlc.RawOutput);
    }
}
