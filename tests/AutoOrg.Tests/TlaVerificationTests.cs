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
}
