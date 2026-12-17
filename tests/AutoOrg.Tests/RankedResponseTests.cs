using System.Security.Cryptography;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;
using Xunit;

namespace AutoOrg.Tests;

public sealed class RankedResponseTests
{
    private static readonly string Source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
        "..", "..", "..", "..", "..", "examples", "RankedCountdown", "countdown.aorg"));
    private const string Annotation = "decreases j.remaining under fair_delivery Tick";

    private static InductionObligation Rank(string source)
    {
        var report = InductiveInvariantProver.Prove(AorgParser.Parse(source),
            new InductionOptions { Solver = SmtSolverFactAttribute.Info, Strengthen = false });
        return Assert.Single(report.Obligations, o => o.Kind == "ranked_response");
    }

    [SmtSolverFact]
    public void AssuredRankIsConditionalAndCannotReplaceTheTriggeredResponse()
    {
        var src = Source.Replace("verify Jobs", "assurance P { require verified liveness; require no_vacuity } verify Jobs");
        var spec = AorgParser.Parse(src);
        var finite = ProofCertifier.Certify(spec).Certificate!;
        Assert.DoesNotContain(finite.Properties, p => p.Kind == "ranked_response");
        var result = ProofCertifier.Certify(spec, "induction");
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var cert = result.Certificate!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trust = new ProofTrustOptions { TrustedKeys = [ProofVerificationKey.FromPem(key.ExportSubjectPublicKeyInfoPem())] };
        var bundle = ProofCertifier.Seal(spec, src, cert, key);
        OrgBundle.FromManifestJson(bundle.ToManifestJson(), ProofPolicy.DevBfs, trust, out var accepted);
        var properties = Assert.IsType<AcceptedProof.Signed>(accepted).Certificate.Properties;
        var rank = Assert.Single(properties, p => p.Kind == "ranked_response");
        var response = Assert.Single(properties, p => p.Kind == "response");
        Assert.Equal(2, response.TriggerCount);
        Assert.False(rank.FuzzValidated);
        Assert.Equal(new ResponseRanking("remaining", "Tick"), rank.Ranking);
        foreach (var invalid in new[] { rank with { FuzzValidated = true }, rank with { Ranking = new("remaining", "Other") },
                     rank with { Result = "skipped", InductionStatus = "NotInductive", FuzzValidated = null },
                     rank with { Ranking = null },
                     response with { TriggerCount = 0 }, response with { Result = "skipped" } })
        {
            var changed = cert with { Properties = cert.Properties.Select(p => p.Kind == invalid.Kind ? invalid : p).ToArray() };
            var signed = bundle with { Attestation = bundle.Attestation! with { Envelope = ProofSigning.Sign(changed, key) } };
            Assert.Throws<OrgBundleIntegrityException>(() => signed.VerifyIntegrity(ProofPolicy.DevBfs, trust));
        }
        var extra = cert with { Properties = [.. cert.Properties, rank with { Kind = "guarantee", Ranking = null }] };
        Assert.Contains(bundle.CertificateBindingErrors(extra), b => b.Contains("unsupported unbounded guarantee"));
        var unsupported = AorgParser.Parse(src.Replace("remaining = remaining - 1", "require true remaining = remaining - 1"));
        Assert.True(ProofCertifier.Certify(unsupported).Passed);
        Assert.Contains(AssurancePolicy.Blockers(unsupported, cert), b => b.Contains("unsupported unbounded ranked_response"));
        var failed = ProofCertifier.Certify(unsupported, "induction");
        Assert.False(failed.Passed);
        Assert.Contains(failed.Failures, b => b.Contains("Jobs.Drains") && b.Contains("skipped"));
    }

    [SmtSolverFact]
    public void RankedResultIsSeparateFromBoundedCoverageAndBindsTheFairnessAssumption()
    {
        var spec = AorgParser.Parse(Source);
        var result = ProofCertifier.Certify(spec, "induction");
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var cert = result.Certificate!;
        Assert.Equal(2, Assert.Single(cert.Properties, p => p.Kind == "response").TriggerCount);
        var rank = Assert.Single(cert.Properties, p => p.Kind == "ranked_response");
        Assert.Equal(("Jobs", "Drains", "proved", "unbounded", "induction"),
            (rank.Verify, rank.Name, rank.Result, rank.Scope, rank.Engine));
        Assert.Equal(new ResponseRanking("remaining", "Tick"), rank.Ranking);
        Assert.Equal("Proved", rank.InductionStatus);
        Assert.Contains("fair_delivery Tick", rank.Detail);
        Assert.False(rank.FuzzValidated);
        Assert.Equal(ProofTiers.StrictFormal, cert.Tier);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trust = new ProofTrustOptions { TrustedKeys = [ProofVerificationKey.FromPem(key.ExportSubjectPublicKeyInfoPem())] };
        OrgBundle Signed(ProofPropertyResult replacement) => ProofCertifier.Seal(spec, Source,
            cert with { Properties = cert.Properties.Select(p => p == rank ? replacement : p).ToArray() }, key);
        var loaded = OrgBundle.FromManifestJson(Signed(rank).ToManifestJson(), ProofPolicy.StrictFormal, trust);
        Assert.Equal(rank.Ranking, loaded.Spec.Verifications.Single().Responses!.Single().Ranking);
        foreach (var invalid in new[] { rank with { FuzzValidated = true }, rank with { Ranking = new("remaining", "Other") } })
            Assert.Throws<OrgBundleIntegrityException>(() => Signed(invalid).VerifyIntegrity(ProofPolicy.StrictFormal, trust));

        var plain = AorgParser.Parse(Source.Replace(Annotation, ""));
        Assert.NotEqual(OrgBundle.ComputeHashes(spec).LawSha256, OrgBundle.ComputeHashes(plain).LawSha256);
        Assert.NotEqual(OrgBundle.ComputeIrSha256(spec), OrgBundle.ComputeIrSha256(plain));
        Assert.NotEqual(OrgBundle.ComputeAbstractionSha256(spec), OrgBundle.ComputeAbstractionSha256(plain));
        Assert.Single(InductiveInvariantProver.Prove(plain).BoundedOnly);
    }

    [Theory]
    [InlineData("decreases j.typo under fair_delivery Tick")]
    [InlineData("decreases j.remaining under fair_delivery Start")]
    [InlineData("within 2 steps decreases j.remaining under fair_delivery Tick")]
    public void InvalidAnnotationsFailBinding(string annotation)
    {
        var spec = AorgParser.Parse(Source.Replace(Annotation, annotation));
        Assert.Contains(StaticAnalyzer.Analyze(spec), d => d.Code == "AORG031");
        Assert.Equal("InvalidProofReference", OrgModelChecker.Verify(spec, spec.Verifications.Single()).FailureKind);
        Assert.Contains(InductiveInvariantProver.Prove(spec).Obligations, o => o.Kind == "binding" && !o.Holds);
    }

    [SmtSolverFact]
    public void IrreversibleCallKeepsItsEffectProofButIsOutsideRankedInduction()
    {
        var source = Source
            .Replace("actor Job", "tool Log { effect: external_irreversible op record(id: Id, count: Int) -> Str } actor Job")
            .Replace("remaining = remaining - 1", "remaining = remaining - 1 call Log.record(id, remaining)")
            .Replace("temporal Drains", "effect Recorded: always on Log.record(id, count) from Job: count == state.remaining temporal Drains");
        var spec = AorgParser.Parse(source);
        var result = ProofCertifier.Certify(spec, "induction");
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var cert = result.Certificate!;
        Assert.Equal(2, Assert.Single(cert.Properties, p => p.Kind == "response").TriggerCount);
        Assert.True(cert.Bounds.Single().EffectTriggers!["Recorded"] > 0);
        Assert.Contains(cert.Properties, p => p is { Kind: "effect", Scope: "bounded", Result: "proved" });
        Assert.Contains(cert.Properties, p => p is { Kind: "effect", Scope: "unbounded", Result: "proved", FuzzValidated: false });
        var rank = Assert.Single(cert.Properties, p => p.Kind == "ranked_response");
        Assert.Equal(("skipped", "Unsupported"), (rank.Result, rank.InductionStatus));
        Assert.Contains("LetCallStmt", rank.Detail);
        Assert.Equal(new ResponseRanking("remaining", "Tick"), rank.Ranking);
        Assert.Empty(OrgBundle.Build(spec, source).CertificateBindingErrors(cert));

        var broken = AorgParser.Parse(source.Replace("call Log.record(id, remaining)", "call Log.record(id, 0)"));
        var failed = OrgModelChecker.Verify(broken, broken.Verifications.Single());
        Assert.Equal(("EffectViolation", "Recorded"), (failed.FailureKind, failed.ViolatedProperty));
    }

    [SmtSolverFact]
    public void RankedChecksExportAndReplayAlongsideInvariants()
    {
        var spec = AorgParser.Parse(Source);
        var root = Directory.CreateTempSubdirectory("aorg-ranked-");
        try
        {
            var path = Path.Combine(root.FullName, "proof");
            Assert.True(SmtProofArtifacts.Export(spec, path, 30_000).Passed);
            Assert.True(SmtProofArtifacts.Check(spec, path, 30_000).Passed);
            var manifest = File.ReadAllText(Path.Combine(path, "manifest.json"));
            Assert.Contains("ranked_response", manifest);
            Assert.Contains("Jobs.Drains", manifest);
        }
        finally { root.Delete(recursive: true); }
    }

    [SmtSolverFact]
    public void RankedWitnessUsesTheDeliveredIntPayload()
    {
        var source = Source.Replace("{0, 3}", "{0.0, 3.0}");
        var spec = AorgParser.Parse(source);
        Assert.True(OrgModelChecker.Verify(spec, spec.Verifications.Single()).Passed);
        var rank = Rank(source);
        Assert.True(rank.Holds, rank.Detail);
        var invalid = AorgParser.Parse(Source.Replace("{0, 3}", "{3.5}"));
        var error = Assert.Single(InductiveInvariantProver.Prove(invalid).Obligations);
        Assert.Equal(("binding", InductionStatus.Unsupported), (error.Kind, error.Status));
        Assert.Contains("Start.count", error.Detail);
    }

    [SmtSolverFact]
    public void RankedWitnessIncludesPrecedingWorldEmission()
    {
        var source = Source.Replace("temporal Drains",
            "temporal Ordered: Tick must_be_preceded_by Start matching id temporal Drains");
        var spec = AorgParser.Parse(source);
        Assert.True(OrgModelChecker.Verify(spec, spec.Verifications.Single()).Passed);
        var rank = Rank(source);
        Assert.True(rank.Holds, rank.Detail);
    }

    [SmtSolverFact]
    public void FailedRankConditionsAreNotReachableViolationReports()
    {
        void Reject(string oldText, string newText, InductionStatus expected, string reason)
        {
            var rank = Rank(Source.Replace(oldText, newText));
            Assert.True(rank.Status == expected && rank.Detail.Contains(reason),
                $"{oldText} -> {newText}: {rank.Status}: {rank.Detail}");
        }
        Reject("msg Tick(id: Id)", "msg Tick(other: Id)", InductionStatus.Unsupported, "Tick");
        Reject("emit Tick(id) -> Job", "if false { emit Tick(id) -> Job }", InductionStatus.NotInductive, "same-key");
        Reject("if remaining > 0 { emit Tick(id) -> Job }", "", InductionStatus.NotInductive, "same-key");
        Reject("Tick(id) -> Job", "Tick(\"B\") -> Job", InductionStatus.Unsupported, "same-key");
        Reject("remaining = remaining - 1", "require remaining < 2 remaining = remaining - 1", InductionStatus.Unsupported, "Require");
        Reject("remaining - 1", "remaining - 0", InductionStatus.NotInductive, "strictly decrease");
        Reject("remaining == 0 && s.count", "remaining >= 0 && s.count", InductionStatus.NotInductive, "increase");
        Reject("remaining - 1", "remaining + 1", InductionStatus.NotInductive, "abort");
        Reject("Int = 0", "Int = 1", InductionStatus.NotInductive, "initial");
        Reject("world_emit Client : Start -> Job", "", InductionStatus.Unknown, "witness");
        Reject("whenever j.remaining > 0", "whenever false", InductionStatus.Unknown, "witness");
        Reject("eventually j.remaining == 0", "eventually true", InductionStatus.Unknown, "witness");
        Reject("s.count > 0", "s.count > 0 && s.count < 0", InductionStatus.Unknown, "witness");
    }

    [SmtSolverFact]
    public void PendingRequiresANaturalRankAndCannotBeForgottenOrRolledBack()
    {
        var negative = Source.Replace("invariant Natural: always forall j in Job: j.remaining >= 0", "")
            .Replace("whenever j.remaining > 0", "whenever j.remaining != 0")
            .Replace("s.count > 0", "s.count != 0");
        var lost = Source.Replace("remaining: Int = 0", "remaining: Int = 0 active: Bool = false")
            .Replace("remaining = s.count", "active = true remaining = s.count")
            .Replace("remaining = remaining - 1", "active = false remaining = remaining - 1")
            .Replace("whenever j.remaining > 0", "whenever j.active");
        var rollback = Source.Replace("temporal Drains", "invariant BlockTwo: always forall j in Job: j.remaining != 2 temporal Drains");
        foreach (var (source, reason) in new[] { (negative, "negative"), (lost, "trigger"), (rollback, "invariants") })
        {
            var rank = Rank(source);
            Assert.Equal(InductionStatus.NotInductive, rank.Status);
            Assert.Contains(reason, rank.Detail);
        }
    }

    [SmtSolverFact]
    public void PassingBoundedInputsDoNotProveProgressBeyondTheBound()
    {
        var source = Source.Replace("remaining = remaining - 1", "if remaining < 100 { remaining = remaining - 1 }");
        var cert = ProofCertifier.Certify(AorgParser.Parse(source), "induction").Certificate!;
        Assert.Equal("proved", Assert.Single(cert.Properties, p => p.Kind == "response").Result);
        var rank = Assert.Single(cert.Properties, p => p.Kind == "ranked_response");
        Assert.Equal("skipped", rank.Result);
        Assert.Equal("NotInductive", rank.InductionStatus);
        Assert.Contains("strictly decrease", rank.Detail);
        var broken = AorgParser.Parse(source.Replace("{0, 3}", "{100}"));
        var failure = OrgModelChecker.Verify(broken, broken.Verifications.Single());
        Assert.False(failure.Passed);
        Assert.Equal("Drains", failure.ViolatedProperty);
    }

    [Theory]
    [InlineData(0, 37)]
    [InlineData(2, 2)]
    public async Task RuntimeDrainsBeyondBfsBoundsOnlyWithReliableDelivery(int maxHops, int expectedTicks)
    {
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(),
            DeliveryBinding: new DeliveryBindingEntry(MaxHops: maxHops));
        await using var engine = new OrgFabricEngine(OrgBundle.Build(AorgParser.Parse(Source), Source),
            ProofPolicy.UnsafeUnverified, cfg, [], new AutoRespondRoleTaskHandler());
        int ticks = 0;
        engine.OnActorTurnExecuted = (_, _, key, type, outcome) =>
        {
            if (key == "outside" && type == "Tick" && outcome == "Committed") Interlocked.Increment(ref ticks);
        };
        await engine.SubmitExternalAsync("run", "Client", "Job", "Start",
            new Dictionary<string, object?> { ["id"] = "outside", ["count"] = 37 }).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(expectedTicks, ticks);
        Assert.Equal(37 - expectedTicks, engine.GetActorState("Job", "outside")!["remaining"]);
    }
}
