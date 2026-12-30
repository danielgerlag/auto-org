using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Tests.Fuzz;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;
using Xunit;

namespace AutoOrg.Tests;

public sealed class ProofCertificateTests
{
    private const string Spec = """
        org CertDesk version "1.0.0"
          msg Pay(id: Id, amount: Int)
          decision Route(amount: Int) -> Str first {
            amount > 100 => "Review"
            else         => "Auto"
          }
          actor PayActor[id: Id] {
            state { total: Int = 0 }
            on p: Pay from Client {
              require p.amount >= 0
              total = total + p.amount
            }
          }
          verify PayProof {
            bounds { Id: {"P1"} amount: {10, 200} max_mailboxes: 3 max_agent_steps: 0 }
            input Client: Pay -> PayActor
            invariant NonNeg: forall a in PayActor: a.total >= 0
          }
        """;

    private const string NoVerifySpec = """
        org NoProof version "1.0.0"
          msg Ping(id: Id)
          actor A[id: Id] {
            state { n: Int = 0 }
            on p: Ping from Client { n = 1 }
          }
        """;

    private const string ProgressSpec = """
        org Progress version "1.0.0"
          msg Start(id: Id)
          actor Job[id: Id] {
            state { started: Bool = false  done: Bool = false }
            on s: Start from Client { started = true }
          }
          verify Jobs {
            bounds { Id: {"J1"} }
            input Client: Start -> Job
            temporal Starts: eventually forall j in Job: j.started
            temporal Finishes: eventually forall j in Job: !j.started || j.done
          }
        """;

    private const string RecurringSpec = """
        org Payments version "1.0.0"
          msg Start(id: Id)
          msg Approved(id: Id, amount: Int)
          msg Paid(id: Id, amount: Int)
          actor Job[id: Id] {
            state { stage: Int = 0 }
            on s: Start from Client { stage = 1 emit Approved(s.id, 10) -> Job }
            on a: Approved from Job { stage = 2 emit Paid(a.id, a.amount) -> External }
          }
          verify Jobs {
            bounds { Id: {"J1"} max_world_inputs_per_key: 1 }
            input Client: Start -> Job
            invariant NonNeg: forall j in Job: j.stage >= 0
            temporal Starts: eventually forall j in Job: j.stage > 0
            temporal Resolves: forall j in Job: whenever j.stage == 1 eventually j.stage == 2 within 2 steps
            temporal Order: Paid must_be_preceded_by Approved matching id, amount
          }
        """;

    private const string JudgmentSpec = """
        org Guarded
          msg Check(id: Id)
          judge Screen(body: Str) {
            model: decision_tier("fast")
            questions { risk: noul("is risky") }
          }
          decision D(j: Judgment) -> Bool unique {
            j.risk < 0.6 => false
            j.risk > 0.6 => true
          }
          actor Gate[id: Id] {
            state { blocked: Bool = false }
            on c: Check from Client {
              let j = judge Screen(c.id)
              if j.risk < 0.6 { let result = D(j) blocked = result }
            }
          }
          verify V {
            bounds { Id: {"A"} max_world_inputs_per_key: 1 }
            input Client: Check -> Gate
            invariant Safe: forall g in Gate: !g.blocked
          }
        """;

    private static (ECDsa Key, ProofTrustOptions Trust) NewKey()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key, new ProofTrustOptions { TrustedKeys = [ProofVerificationKey.FromPem(key.ExportSubjectPublicKeyInfoPem())] });
    }

    private static string Assured(string requirements) => ProgressSpec
        .Replace("temporal Finishes: eventually forall j in Job: !j.started || j.done", "invariant Safe: forall j in Job: !j.done")
        .Replace("verify Jobs", $"assurance Production {{ {requirements} }}\n  verify Jobs");

    [Theory]
    [InlineData("")]
    [InlineData("require optional safety")]
    [InlineData("require mutation_score >= 101%")]
    [InlineData("require mutation_score >= 1.5%")]
    [InlineData("require mutation_score >= 50")]
    [InlineData("require no_vacuity; require no_vacuity")]
    [InlineData("require no_vacuity } assurance Other { require verified liveness")]
    public void InvalidAssuranceIsNotIgnored(string requirements) =>
        Assert.Throws<FormatException>(() => AorgParser.Parse(Assured(requirements)));

    [Fact]
    public void AssuranceBindsPolicyAndRequiresActualTrustedEvidenceEvenInDevelopment()
    {
        var src = Assured("require verified liveness; require no_vacuity; require mutation_score >= 95%");
        var spec = AorgParser.Parse(src);
        var result = ProofCertifier.Certify(spec);
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var cert = result.Certificate!;
        Assert.Equal(100d, cert.Mutation!.Score);
        Assert.NotEqual(cert.IrSha256, OrgBundle.ComputeIrSha256(spec with { Assurance = null }));
        Assert.NotEqual(cert.LawSha256, OrgBundle.ComputeHashes(spec with { Assurance = null }).LawSha256);
        var (key, trust) = NewKey();
        using var signingKey = key;
        var unsigned = ProofCertifier.Seal(spec, src, cert);
        var signed = ProofCertifier.Seal(spec, src, cert, key);
        var missing = cert with { Mutation = null };
        Assert.Throws<OrgBundleIntegrityException>(() => ProofCertifier.Seal(spec, src, missing, key));
        var misleading = signed with { Attestation = signed.Attestation! with { Certificate = missing } };
        OrgBundle.FromManifestJson(misleading.ToManifestJson(), ProofPolicy.DevBfs, trust, out var accepted);
        Assert.Equal(100d, Assert.IsType<AcceptedProof.Signed>(accepted).Certificate.Mutation!.Score);
        Assert.Throws<OrgBundleIntegrityException>(() => unsigned.VerifyIntegrity(ProofPolicy.UnsafeUnverified, trust));
        var wrong = signed with { Attestation = signed.Attestation! with { Envelope = ProofSigning.Sign(missing, key) } };
        var error = Assert.Throws<OrgBundleIntegrityException>(() => wrong.VerifyIntegrity(ProofPolicy.DevBfs, trust));
        Assert.Contains("mutation_score", error.Message);
        var badLocal = trust with { Reverifier = _ => missing };
        Assert.Throws<OrgBundleIntegrityException>(() => wrong.VerifyIntegrity(ProofPolicy.StrictFormal, badLocal));
        OrgBundle.FromManifestJson(wrong.ToManifestJson(), ProofPolicy.DevBfs, trust.WithReverification(), out var local);
        Assert.Equal(100d, Assert.IsType<AcceptedProof.Reverified>(local).Certificate.Mutation!.Score);
        var changed = AorgParser.Parse(src.Replace("95%", "96%"));
        Assert.False(OrgBundle.Build(changed, src).CanHotSwapFrom(signed, ProofPolicy.DevBfs, trust.WithReverification(), out _));
    }

    [Fact]
    public void NullEngineRejectsTheSignedCandidateWithoutPreventingReverification()
    {
        var src = Assured("require verified liveness");
        var spec = AorgParser.Parse(src);
        var cert = ProofCertifier.Certify(spec).Certificate!;
        var malformed = cert with { Engines = [null!, .. cert.Engines] };
        var (key, trust) = NewKey();
        using var signingKey = key;
        var signed = OrgBundle.Build(spec, src, ProofAttestation.FromCertificate(cert, ProofSigning.Sign(malformed, key)));
        var error = Assert.Throws<OrgBundleIntegrityException>(() => signed.VerifyIntegrity(ProofPolicy.DevBfs, trust));
        Assert.Contains("malformed engine", error.Message);
        Assert.NotEmpty(AssurancePolicy.Blockers(spec, malformed));
        OrgBundle.FromManifestJson(signed.ToManifestJson(), ProofPolicy.DevBfs, trust.WithReverification(), out var accepted);
        Assert.Contains("malformed engine", Assert.IsType<AcceptedProof.Reverified>(accepted).SignatureFailure);
    }

    [Fact]
    public void AssuranceChecksExactUnroundedCountsAndRejectsIncompleteEvidence()
    {
        var src = Assured("require mutation_score >= 95%");
        var spec = AorgParser.Parse(src);
        var cert = ProofCertifier.Certify(spec).Certificate!;
        var m = new MutationEvidence(true, true, 20, 19, 1, 0, 0, 95);
        Assert.Empty(AssurancePolicy.Blockers(spec, cert with { Mutation = m }));
        MutationEvidence[] invalid =
        [
            m with { Total = 10000, Killed = 9499, Survived = 501 },
            m with { Complete = false }, m with { FullScope = false }, m with { Score = null },
            m with { Inconclusive = 1 }, m with { Unsupported = 1 }, m with { Total = 21 },
            m with { Score = 100 }, m with { Total = 0, Killed = 0, Survived = 0, Score = 0 }
        ];
        foreach (var bad in invalid)
            Assert.Contains(AssurancePolicy.Blockers(spec, cert with { Mutation = bad }), b => b.Contains("mutation_score"));
        var emptyRun = ProofCertifier.Certify(AorgParser.Parse(src
            .Replace("started = true", "").Replace("temporal Starts: eventually forall j in Job: j.started", "")));
        Assert.False(emptyRun.Passed);
        Assert.Null(emptyRun.Certificate);
        Assert.Null(emptyRun.RejectedEvidence!.Mutation!.Score);
    }

    [Theory]
    [InlineData("response")]
    [InlineData("precedence")]
    public void AssuranceRequiresTriggeredBoundedMonitorsAndCountsOnlyResponseAsProgress(string kind)
    {
        var src = RecurringSpec.Replace("verify Jobs", "assurance P { require verified liveness; require no_vacuity } verify Jobs")
            .Replace("temporal Starts: eventually forall j in Job: j.stage > 0", "");
        var spec = AorgParser.Parse(src);
        var result = ProofCertifier.Certify(spec);
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var cert = result.Certificate!;
        var (key, trust) = NewKey();
        using var signingKey = key;
        var bundle = ProofCertifier.Seal(spec, src, cert, key);
        var loaded = OrgBundle.FromManifestJson(bundle.ToManifestJson(), ProofPolicy.DevBfs, trust, out var accepted);
        var monitor = Assert.Single(Assert.IsType<AcceptedProof.Signed>(accepted).Certificate.Properties, p => p.Kind == kind);
        Assert.Equal(1, monitor.TriggerCount);
        Assert.False(monitor.IsUnbounded);
        loaded.VerifyIntegrity(ProofPolicy.DevBfs, ProofTrustOptions.None.WithReverification());
        foreach (var invalid in new[] { monitor with { TriggerCount = null }, monitor with { TriggerCount = 0 },
                     monitor with { Scope = ProofScopes.Unbounded }, monitor with { Result = ProofPropertyResults.Skipped } })
        {
            var changed = cert with { Properties = cert.Properties.Select(p => p.Kind == kind ? invalid : p).ToArray() };
            var signed = bundle with { Attestation = bundle.Attestation! with { Envelope = ProofSigning.Sign(changed, key) } };
            Assert.Throws<OrgBundleIntegrityException>(() => signed.VerifyIntegrity(ProofPolicy.DevBfs, trust));
        }
        var ordering = spec with { Verifications = [spec.Verifications.Single() with { Responses = null }] };
        Assert.Contains(ProofCertifier.Certify(ordering).Failures, f => f.Contains("verified liveness"));
    }

    [Fact]
    public void AssuranceInventoryRejectsOmittedOrDuplicatedGoalsAndDoesNotRunUnrequestedMutations()
    {
        var spec = AorgParser.Parse(Assured("require verified liveness"));
        var cert = ProofCertifier.Certify(spec).Certificate!;
        Assert.Null(cert.Mutation);
        var invariant = cert.Properties.Single(p => p.Kind == "invariant");
        var forged = cert with { Properties = [invariant, invariant] };
        Assert.Contains(forged.StrictFormalBlockers(), b => b.Contains("duplicate property results"));
        Assert.Contains(OrgBundle.Build(spec, "").CertificateBindingErrors(forged), b => b.Contains("Jobs.Starts"));
        var noProgress = spec with { Verifications = [spec.Verifications.Single() with { Temporals = [] }] };
        Assert.Contains(ProofCertifier.Certify(noProgress).Failures, f => f.Contains("verified liveness"));
        var vacuous = AorgParser.Parse(ProgressSpec.Replace("verify Jobs", "assurance P { require no_vacuity } verify Jobs"));
        Assert.Contains(ProofCertifier.Certify(vacuous).Failures, f => f.Contains("no_vacuity"));
    }

    [Theory]
    [InlineData("forall j in Job: !j.done", "correlation_cost <= 1.00", "global")]
    [InlineData("state { started:", "state { seen: Set<Int> = {} started:", "state field Job.seen")]
    public void AssuranceRejectsUnsupportedSignedInduction(string find, string replace, string reason)
    {
        var source = Assured("require no_vacuity").Replace(find, replace);
        var baseline = ProofCertifier.Certify(AorgParser.Parse(source));
        Assert.True(baseline.Passed, string.Join("; ", baseline.Failures));
        var bounded = baseline.Certificate!;
        var src = source.Replace("require no_vacuity", "require unbounded safety");
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src);
        var claimed = bounded with
        {
            ContractSha256 = bundle.ContractSha256, LawSha256 = bundle.LawSha256, IrSha256 = OrgBundle.ComputeIrSha256(spec),
            Engines = [.. bounded.Engines, new("induction", true, true, true, false, 0, 0, 0, 0, "")],
            Properties = [.. bounded.Properties, new("Jobs", "Safe", "inductive_invariant", "proved", "induction",
                ProofScopes.Unbounded, true) { InductionStatus = "Proved" }]
        };
        var (key, trust) = NewKey();
        using var signingKey = key;
        var signed = bundle with { Attestation = ProofAttestation.FromCertificate(claimed, ProofSigning.Sign(claimed, key)) };
        var error = Assert.Throws<OrgBundleIntegrityException>(() => signed.VerifyIntegrity(ProofPolicy.StrictFormal, trust));
        Assert.Contains("Jobs.Safe", error.Message);
        Assert.Contains(reason, error.Message);
    }

    [SmtSolverFact]
    public void AssuranceCombinesUnboundedSafetyWithProtectedIrreversibleEffectsAndEffectHash()
    {
        const string src = """
            org GuardedPay version "1.0.0"
              msg Pay(id: Id, amount: Int)
              irreversible tool Bank { pay(id: Id, amount: Int) -> Str }
              actor Gate[id: Id] {
                state { paid: Bool = false total: Int = 0 digest: Hash = effect_hash("init") }
                on p: Pay from Client {
                  require !paid && p.amount > 0
                  total = p.amount
                  digest = effect_hash("Bank.pay", id, p.amount)
                  paid = true
                  call Bank.pay(id, p.amount)
                }
              }
              verify V {
                bounds { Id: {"P1"} amount: {10} max_mailboxes: 2 }
                input Client: Pay -> Gate
                invariant Positive: forall g in Gate: g.paid implies g.total > 0
                effect Bank.pay from Gate {
                  invariant MatchesRecord: state.paid && amount > 0 && amount == state.total
                  at_most_once OncePerId by id
                }
              }
              assurance Production {
                require unbounded safety
                require protected irreversible_effects
                require no_vacuity
              }
            """;
        var spec = AorgParser.Parse(src);
        var result = ProofCertifier.Certify(spec);
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var cert = result.Certificate!;
        Assert.Equal(ProofTiers.StrictFormal, cert.Tier);
        var run = Assert.Single(cert.Engines, e => e.Name == "induction");
        Assert.True(run.FuzzValidatedFragment, run.Detail);
        Assert.Contains(cert.Properties, p => p is { Verify: "V", Name: "Positive", Kind: "inductive_invariant", FuzzValidated: true, IsValidatedUnboundedProof: true });
        Assert.Contains(cert.Properties, p => p is { Verify: "V", Name: "MatchesRecord", Kind: "effect", Scope: ProofScopes.Unbounded, FuzzValidated: true, IsValidatedUnboundedProof: true });
        Assert.Contains(cert.Properties, p => p is { Verify: "V", Name: "OncePerId", Kind: "effect", Scope: ProofScopes.Unbounded, FuzzValidated: true, IsValidatedUnboundedProof: true });

        var (key, trust) = NewKey();
        using var signingKey = key;
        var sealedBundle = ProofCertifier.Seal(spec, src, cert, key);
        sealedBundle.VerifyIntegrity(ProofPolicy.StrictFormal, trust);

        // Unbounded fuzz-validated effect proofs still cannot rescue a vacuous bounded effect property.
        var vacuousEffect = cert with
        {
            Coverage = cert.Coverage with { VacuousProperties = ["V.MatchesRecord"], PropertiesProved = 2 },
            Properties = cert.Properties.Select(p => p is { Name: "MatchesRecord", Kind: "effect", IsUnbounded: false }
                ? p with { Result = ProofPropertyResults.Vacuous } : p).ToArray()
        };
        Assert.Contains(vacuousEffect.StrictFormalBlockers(), b => b.Contains("V.MatchesRecord"));
    }

    [SmtSolverFact]
    public void UnboundedSafetyAutomaticallyRequiresValidatedInductionForEachInvariant()
    {
        var src = Assured("require unbounded safety; require verified liveness");
        var spec = AorgParser.Parse(src);
        var result = ProofCertifier.Certify(spec);
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var cert = result.Certificate!;
        var proof = Assert.Single(cert.Properties, p => p.Kind == "inductive_invariant");
        Assert.True(proof.IsValidatedUnboundedProof);
        Assert.DoesNotContain(cert.Properties, p => p.Kind == "temporal" && p.IsUnbounded);
        var unsigned = ProofCertifier.Seal(spec, src, cert);
        unsigned.VerifyIntegrity(ProofPolicy.DevBfs, ProofTrustOptions.None.WithReverification());
        foreach (var bad in new[] { proof with { FuzzValidated = false }, proof with { InductionStatus = "Unknown" },
                     proof with { Result = "skipped" }, proof with { Name = "Starts" }, proof with { Engine = "bfs" } })
        {
            var replaced = cert with { Properties = cert.Properties.Select(p => p == proof ? bad : p).ToArray() };
            Assert.Contains(unsigned.CertificateBindingErrors(replaced), b => b.Contains("Jobs.Safe"));
        }
        var rescued = cert with
        {
            Properties = cert.Properties.Select(p => p.Kind == "invariant" ? p with { Result = "vacuous" } : p).ToArray(),
            Coverage = cert.Coverage with { VacuousProperties = ["Jobs.Safe"], PropertiesProved = 1 }
        };
        Assert.Empty(unsigned.CertificateBindingErrors(rescued));
        var strict = spec with { Assurance = spec.Assurance! with { NoVacuity = true } };
        Assert.Contains(AssurancePolicy.Blockers(strict, rescued), b => b.Contains("no_vacuity"));
    }

    [Fact]
    public async Task AssuranceCliRejectsSurvivorsAndShowsScoreWithoutIssuingBundle()
    {
        var tmp = Directory.CreateTempSubdirectory("aorg-assurance-");
        try
        {
            var path = Path.Combine(tmp.FullName, "jobs.aorg");
            var bundle = Path.ChangeExtension(path, ".orgir.json");
            await File.WriteAllTextAsync(path, Assured("require mutation_score >= 95%")
                .Replace("temporal Starts: eventually forall j in Job: j.started", ""));
            foreach (var cmd in new[] { "verify", "build" })
            {
                var (code, output, error) = await RunCliAsync([cmd, path]);
                Assert.Equal(1, code);
                Assert.Contains("mutation_score 0%", error);
                Assert.Contains("Test strength, not proof", output + error);
                Assert.Contains("Jobs.Safe", output + error);
            }
            Assert.Equal(1, (await RunCliAsync(["verify", path, "--mutate", "--allow-survivors"])).Code);
            Assert.False(File.Exists(bundle));
            await File.WriteAllTextAsync(path, Assured("require mutation_score >= 95%"));
            Assert.Equal(0, (await RunCliAsync(["verify", path])).Code);
            Assert.Equal(0, (await RunCliAsync(["build", path])).Code);
            var admitted = await RunCliAsync(["verify-bundle", bundle, "--reverify"]);
            Assert.True(admitted.Code == 0, admitted.Stderr);
            Assert.Contains("100%", admitted.Stdout);
        }
        finally { tmp.Delete(recursive: true); }
    }

    private static OrgBundle SignedBundle(ECDsa key, string src = Spec)
    {
        var spec = AorgParser.Parse(src);
        var cert = ProofCertifier.Certify(spec).Certificate!;
        return ProofCertifier.Seal(spec, src, cert, key);
    }

    [Fact]
    public void Certificate_RecordsBoundsCoverageEnginesAndVerifierBuild()
    {
        var spec = AorgParser.Parse(Spec);
        var cert = ProofCertifier.Certify(spec).Certificate!;

        Assert.Equal(ProofTiers.StrictFormal, cert.Tier);
        Assert.Empty(cert.StrictFormalBlockers());
        Assert.True(cert.Exhaustive);
        var bounds = Assert.Single(cert.Bounds);
        Assert.Equal("PayProof", bounds.Verify);
        Assert.Equal(["10", "200"], bounds.Bounds["amount"]);
        Assert.Equal(["3"], bounds.Bounds["MaxMailboxes"]);
        Assert.Equal(["Client:Pay->PayActor"], bounds.ExternalEmits);
        Assert.Equal(OrgBundle.ComputeAbstractionSha256(spec), cert.AbstractionSha256);
        Assert.Equal(1, cert.Coverage.PropertiesChecked);
        Assert.Equal(1, cert.Coverage.DecisionsTotal);
        Assert.True(cert.Coverage.ExploredStates > 0);
        Assert.Contains(cert.Properties, p => p is { Name: "NonNeg", Kind: "invariant", Result: "proved", Engine: "bfs" });
        Assert.Contains(cert.Engines, e => e is { Name: "bfs", Exhaustive: true, Completed: true });
        Assert.Equal("aorg-verify", cert.Verifier.Tool);
        Assert.False(string.IsNullOrWhiteSpace(cert.Verifier.Version));
    }

    [Fact]
    public async Task BoundedFairnessIsReportedAndRoundTripsInSignedEvidence()
    {
        const string start = "input Client: Start -> Job";
        var legacy = AorgParser.Parse(ProgressSpec);
        var explicitFair = AorgParser.Parse(ProgressSpec.Replace(start, start + " fair"));
        Assert.Equal(OrgBundle.ComputeIrSha256(legacy), OrgBundle.ComputeIrSha256(explicitFair));
        Assert.DoesNotContain("\"optional\"", OrgBundle.Build(legacy, ProgressSpec).ToManifestJson());
        var optional = AorgParser.Parse(ProgressSpec.Replace(start, start + " optional"));
        Assert.NotEqual(OrgBundle.ComputeAbstractionSha256(legacy), OrgBundle.ComputeAbstractionSha256(optional));
        var silent = OrgModelChecker.Verify(optional, optional.Verifications.Single());
        Assert.Equal("Starts", silent.ViolatedProperty);
        Assert.Empty(silent.CounterexampleTrace!);

        var source = ProgressSpec.Replace(start, $"{start} fair\n    {start} optional")
            .Replace("started = true", "started = true done = true")
            .Replace("!j.started || j.done", "j.done")
            .Replace("bounds {", "bounds { fair_delivery_per_key: true");
        var (key, trust) = NewKey();
        using var _ = key;
        var signed = SignedBundle(key, source);
        var loaded = OrgBundle.FromManifestJson(signed.ToManifestJson(), ProofPolicy.StrictFormal, trust);
        loaded.VerifyIntegrity(ProofPolicy.StrictFormal, ProofTrustOptions.None.WithReverification());
        var cert = loaded.Attestation!.Certificate!;
        var assumptions = Assert.Single(cert.Bounds).Assumptions!;
        Assert.Equal(["Client:Start->Job (fair)", "Client:Start->Job (optional)"], assumptions.WorldInputs);
        Assert.Contains("reliable unordered mailbox", assumptions.Delivery);
        Assert.Contains("per message handler and key", assumptions.Fairness);
        Assert.NotEqual(cert.AbstractionSha256,
            OrgBundle.ComputeAbstractionSha256(AorgParser.Parse(source.Replace("fair_delivery_per_key: true", ""))));

        var dir = Directory.CreateTempSubdirectory("aorg-fairness-");
        try
        {
            var path = Path.Combine(dir.FullName, "jobs.aorg");
            await File.WriteAllTextAsync(path, source);
            var result = await RunCliAsync(["verify", path, "--fail-on-vacuity"]);
            Assert.Equal(0, result.Code);
            Assert.Contains(string.Join(", ", assumptions.WorldInputs), result.Stdout);
            Assert.Contains(assumptions.Delivery, result.Stdout);
            Assert.Contains(assumptions.Fairness, result.Stdout);
            var unsupported = await RunCliAsync(["verify", path, "--emit-tla", dir.FullName]);
            Assert.Equal(1, unsupported.Code);
            Assert.Contains("not emitted", unsupported.Stdout);
            Assert.Empty(dir.GetFiles("*.tla"));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void StrictFormal_RejectsForgedUnsignedTier_FromApiOrEditedManifest()
    {
        var (key, trust) = NewKey();
        using var _ = key;
        var spec = AorgParser.Parse(Spec);

        var forged = OrgBundle.Build(spec, Spec, new ProofAttestation("strict_formal", true, 5, 5, ["NonNeg"], "TLC"));
        Assert.Throws<OrgBundleIntegrityException>(() => forged.VerifyIntegrity(ProofPolicy.StrictFormal, trust));

        var devJson = ProofCertifier.Seal(spec, Spec, ProofCertifier.Certify(spec).Certificate! with { Tier = ProofTiers.DevBfs }).ToManifestJson();
        var edited = devJson.Replace("\"dev_bfs\"", "\"strict_formal\"");
        Assert.NotEqual(devJson, edited);
        var ex = Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(edited, ProofPolicy.StrictFormal, trust));
        Assert.Contains("Unsigned tier claims are never trusted", ex.Message);
        OrgBundle.FromManifestJson(edited, ProofPolicy.DevBfs);
    }

    [Fact]
    public void StrictFormal_AcceptsSignedCertificate_AndRejectsUntrustedKey()
    {
        var (key, trust) = NewKey();
        using var _ = key;
        var json = SignedBundle(key).ToManifestJson();

        var loaded = OrgBundle.FromManifestJson(json, ProofPolicy.StrictFormal, trust);
        Assert.Equal(ProofTiers.StrictFormal, loaded.Attestation!.Certificate!.Tier);
        OrgBundle.FromManifestJson(json, ProofPolicy.DevBfs);

        var (other, otherTrust) = NewKey();
        using var __ = other;
        Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(json, ProofPolicy.StrictFormal, otherTrust));
        Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(json, ProofPolicy.StrictFormal, ProofTrustOptions.None));
    }

    [Fact]
    public void StrictFormal_RejectsTamperedIr_WithRecomputedHashes_OrChangedBounds()
    {
        var (key, trust) = NewKey();
        using var _ = key;
        var signed = JsonNode.Parse(SignedBundle(key).ToManifestJson())!.AsObject();

        // Law change with both hashes recomputed: the signed certificate still names the old law and IR.
        var src2 = Spec.Replace("amount > 100", "amount > 900");
        var b2 = OrgBundle.Build(AorgParser.Parse(src2), src2);
        var lawSwap = signed.DeepClone().AsObject();
        lawSwap["ir"] = JsonNode.Parse(b2.ToManifestJson())!["ir"]!.DeepClone();
        lawSwap["lawSha256"] = b2.LawSha256;
        lawSwap["contractSha256"] = b2.ContractSha256;
        var ex = Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(lawSwap.ToJsonString(), ProofPolicy.StrictFormal, trust));
        Assert.Contains("law_sha256 mismatch", ex.Message);

        // Bounds are outside law_sha256, so only the certificate's IR/abstraction binding catches a widened or narrowed bound.
        var boundsSwap = signed.DeepClone().AsObject();
        boundsSwap["ir"]!["verifications"]![0]!["bounds"]!["amount"] = new JsonArray(10);
        OrgBundle.FromManifestJson(boundsSwap.ToJsonString(), ProofPolicy.DevBfs);
        ex = Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(boundsSwap.ToJsonString(), ProofPolicy.StrictFormal, trust));
        Assert.Contains("abstraction_sha256 mismatch", ex.Message);

        var dupKeys = signed.ToJsonString().Replace("\"bundleVersion\"", "\"Ir\":{},\"bundleVersion\"");
        Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(dupKeys, ProofPolicy.StrictFormal, trust));

        var nullSig = signed.DeepClone().AsObject();
        nullSig["attestation"]!["envelope"]!["signatures"] = new JsonArray((JsonNode?)null);
        Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(nullSig.ToJsonString(), ProofPolicy.StrictFormal, trust));
        var badEnvelope = signed.DeepClone().AsObject();
        badEnvelope["attestation"]!["envelope"] = 5;
        Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(badEnvelope.ToJsonString(), ProofPolicy.StrictFormal, trust));
    }

    [Fact]
    public void VacuousProof_IsNeverStrict_EvenWhenSigned()
    {
        var (key, trust) = NewKey();
        using var _ = key;
        var spec = AorgParser.Parse(NoVerifySpec);
        var cert = ProofCertifier.Certify(spec).Certificate!;
        Assert.Equal(ProofTiers.DevBfs, cert.Tier);
        Assert.Contains(cert.StrictFormalBlockers(), b => b.Contains("vacuous", StringComparison.Ordinal));

        var forgedBySigner = ProofCertifier.Seal(spec, NoVerifySpec, cert with { Tier = ProofTiers.StrictFormal }, key);
        var ex = Assert.Throws<OrgBundleIntegrityException>(() => forgedBySigner.VerifyIntegrity(ProofPolicy.StrictFormal, trust));
        Assert.Contains("vacuous", ex.Message);
        Assert.Throws<OrgBundleIntegrityException>(() => forgedBySigner.VerifyIntegrity(ProofPolicy.StrictFormal, ProofTrustOptions.None.WithReverification()));
    }

    [Fact]
    public void InitialWin_PassesEventuallyButIsNotProgressEvidence()
    {
        var spec = AorgParser.Parse(ProgressSpec);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(report.Passed);
        Assert.Equal("Finishes", Assert.Single(report.Coverage!.VacuousTemporals).Name);
        Assert.Empty(report.Coverage.VacuousInvariants);
        Assert.Contains(report.Warnings!, w => w.Contains("temporal Finishes") && w.Contains("initial state"));

        var cert = ProofCertifier.Certify(spec).Certificate!;
        Assert.Equal(ProofTiers.DevBfs, cert.Tier);
        Assert.Equal(2, cert.Coverage.PropertiesChecked);
        Assert.Equal(1, cert.Coverage.PropertiesProved);
        Assert.Equal(["Jobs.Finishes"], cert.Coverage.VacuousProperties);
        Assert.Contains(cert.Properties, p => p is { Name: "Starts", Kind: "temporal", HoldsInitially: false, Result: "proved" });
        Assert.Contains(cert.Properties, p => p is { Name: "Finishes", Kind: "temporal", HoldsInitially: true, Result: "vacuous" });
        Assert.Equal(["Starts"], ProofAttestation.FromCertificate(cert).PropertiesProved);

        var (key, trust) = NewKey();
        using var _ = key;
        var claimed = cert with
        {
            Tier = ProofTiers.StrictFormal,
            Properties = [.. cert.Properties, new("Jobs", "Finishes", "inductive_invariant", "proved", "induction", ProofScopes.Unbounded, true)]
        };
        var bundle = ProofCertifier.Seal(spec, ProgressSpec, claimed, key);
        var ex = Assert.Throws<OrgBundleIntegrityException>(() => bundle.VerifyIntegrity(ProofPolicy.StrictFormal, trust));
        Assert.Contains("initial state", ex.Message);
        Assert.Throws<OrgBundleIntegrityException>(() => bundle.VerifyIntegrity(ProofPolicy.StrictFormal, ProofTrustOptions.None.WithReverification()));
    }

    [Fact]
    public void TemporalEvidence_RequiresAnInitiallyFalseGoal_EvenForSignedLegacyClaims()
    {
        var src = ProgressSpec.Replace("started = true", "started = true done = true").Replace("!j.started || j.done", "j.done");
        var (key, trust) = NewKey();
        using var _ = key;
        var signed = SignedBundle(key, src);
        OrgBundle.FromManifestJson(signed.ToManifestJson(), ProofPolicy.StrictFormal, trust);

        var cert = signed.Attestation!.Certificate!;
        var legacy = cert with { Properties = [.. cert.Properties.Select(p => p with { HoldsInitially = null })] };
        var old = ProofCertifier.Seal(signed.Spec, src, legacy, key);
        var ex = Assert.Throws<OrgBundleIntegrityException>(() => old.VerifyIntegrity(ProofPolicy.StrictFormal, trust));
        Assert.Contains("missing initial-state temporal evidence", ex.Message);
        old.VerifyIntegrity(ProofPolicy.StrictFormal, ProofTrustOptions.None.WithReverification());
    }

    [Fact]
    public void RecurringClaims_RoundTripBoundedEvidenceAndNormalizedPredicates()
    {
        var (key, trust) = NewKey();
        using var _ = key;
        var signed = SignedBundle(key, RecurringSpec);
        var loaded = OrgBundle.FromManifestJson(signed.ToManifestJson(), ProofPolicy.StrictFormal, trust);
        loaded.VerifyIntegrity(ProofPolicy.StrictFormal, ProofTrustOptions.None.WithReverification());
        var cert = loaded.Attestation!.Certificate!;
        Assert.Equal(cert.IrSha256, OrgBundle.ComputeIrSha256(loaded.Spec));
        Assert.Equal(4, cert.Coverage.PropertiesChecked);
        Assert.Equal(4, cert.Coverage.PropertiesProved);
        Assert.Equal(["NonNeg", "Starts", "Resolves", "Order"], loaded.Attestation.PropertiesProved);
        var bounds = Assert.Single(cert.Bounds);
        Assert.Equal(["Resolves"], bounds.Responses);
        Assert.Equal(["Order"], bounds.Precedences);
        Assert.Contains(cert.Properties, p => p is { Kind: "temporal", HoldsInitially: false, TriggerCount: null });
        Assert.Contains(cert.Properties, p => p is { Kind: "response", Name: "Resolves", HoldsInitially: null, TriggerCount: 1 });
        Assert.Contains(cert.Properties, p => p is { Kind: "precedence", Name: "Order", HoldsInitially: null, TriggerCount: 1 });
    }

    [Theory]
    [InlineData("whenever j.stage == 1", "whenever j.stage == 0")]
    [InlineData("eventually j.stage == 2", "eventually j.stage == 1")]
    [InlineData("within 2 steps", "")]
    [InlineData("matching id, amount", "matching id")]
    [InlineData("Paid must_be_preceded_by Approved", "Approved must_be_preceded_by Paid")]
    public void RecurringClaims_ArePartOfTheLawAndAbstraction(string find, string replacement)
    {
        var before = OrgBundle.Build(AorgParser.Parse(RecurringSpec), RecurringSpec);
        var src = RecurringSpec.Replace(find, replacement);
        var after = OrgBundle.Build(AorgParser.Parse(src), src);
        Assert.Equal(before.ContractSha256, after.ContractSha256);
        Assert.NotEqual(before.LawSha256, after.LawSha256);
        Assert.NotEqual(OrgBundle.ComputeAbstractionSha256(before.Spec), OrgBundle.ComputeAbstractionSha256(after.Spec));
    }

    [Fact]
    public void RecurringClaims_NoTriggersCannotBeDischargedByInduction()
    {
        var src = RecurringSpec.Replace("whenever j.stage == 1", "whenever j.stage == 3")
            .Replace("emit Paid(a.id, a.amount) -> External", "");
        var spec = AorgParser.Parse(src);
        var cert = ProofCertifier.Certify(spec).Certificate!;
        Assert.Equal(ProofTiers.DevBfs, cert.Tier);
        Assert.Equal(2, cert.Coverage.PropertiesProved);
        Assert.Equal(["Jobs.Resolves", "Jobs.Order"], cert.Coverage.VacuousProperties);
        Assert.Equal(["NonNeg", "Starts"], ProofAttestation.FromCertificate(cert).PropertiesProved);
        Assert.All(cert.Properties.Where(p => p.Kind is "response" or "precedence"), p =>
        {
            Assert.Equal(0, p.TriggerCount);
            Assert.Equal(ProofPropertyResults.Vacuous, p.Result);
        });
        var claimed = cert with
        {
            Tier = ProofTiers.StrictFormal,
            Properties = [.. cert.Properties.Select(p => p with { Result = "proved" }),
                new("Jobs", "Resolves", "inductive_invariant", "proved", "induction", ProofScopes.Unbounded, true)],
            Coverage = cert.Coverage with { PropertiesProved = 4, VacuousProperties = [] }
        };
        var (key, trust) = NewKey();
        using var _ = key;
        var forged = ProofCertifier.Seal(spec, src, claimed, key);
        var ex = Assert.Throws<OrgBundleIntegrityException>(() => forged.VerifyIntegrity(ProofPolicy.StrictFormal, trust));
        Assert.Contains("vacuous response", ex.Message);
        Assert.Contains("vacuous precedence", ex.Message);
    }

    [Theory]
    [InlineData("response")]
    [InlineData("precedence")]
    public void RecurringClaims_RequireEvidenceForEveryIrDeclarationEvenWhenSigned(string kind)
    {
        var (key, trust) = NewKey();
        using var _ = key;
        var signed = SignedBundle(key, RecurringSpec);
        var cert = signed.Attestation!.Certificate!;
        var missing = cert with { Properties = [.. cert.Properties.Select(p => p.Kind == kind ? p with { TriggerCount = null } : p)] };
        var old = ProofCertifier.Seal(signed.Spec, RecurringSpec, missing, key);
        var ex = Assert.Throws<OrgBundleIntegrityException>(() => old.VerifyIntegrity(ProofPolicy.StrictFormal, trust));
        Assert.Contains("missing trigger count", ex.Message);

        var bound = Assert.Single(cert.Bounds);
        var omitted = cert with
        {
            Properties = [.. cert.Properties.Where(p => p.Kind != kind)],
            Coverage = cert.Coverage with { PropertiesChecked = 3, PropertiesProved = 3 },
            Bounds = [kind == "response" ? bound with { Responses = null } : bound with { Precedences = null }]
        };
        Assert.Empty(omitted.StrictFormalBlockers());
        var forged = ProofCertifier.Seal(signed.Spec, RecurringSpec, omitted, key);
        ex = Assert.Throws<OrgBundleIntegrityException>(() => forged.VerifyIntegrity(ProofPolicy.StrictFormal, trust));
        Assert.Contains("verify claims in the IR", ex.Message);
        Assert.Throws<OrgBundleIntegrityException>(() => forged.VerifyIntegrity(ProofPolicy.StrictFormal,
            new ProofTrustOptions { Reverifier = _ => omitted }));
    }

    [Fact]
    public void TemporalVacuity_RespectsBoundAndDoesNotMaskRealFailures()
    {
        var spec = AorgParser.Parse(ProgressSpec.Replace("Id: {\"J1\"}", "fail_on_vacuity: true"));
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.Equal("Vacuity", report.FailureKind);
        Assert.StartsWith("Finishes", report.ViolatedProperty);
        Assert.Null(report.CounterexampleTrace);
        Assert.False(ProofCertifier.Certify(spec).Passed);

        var limited = OrgModelChecker.Verify(spec, spec.Verifications[0], maxStates: 1);
        Assert.Equal("StateLimitExceeded", limited.FailureKind);
        Assert.Empty(limited.Coverage!.VacuousTemporals);

        var stuck = AorgParser.Parse(ProgressSpec.Replace("Job: j.started", "Job: j.done"));
        var failed = OrgModelChecker.Verify(stuck, stuck.Verifications[0], failOnVacuity: true);
        Assert.Equal("TemporalLiveness", failed.FailureKind);
        Assert.Equal("Starts", failed.ViolatedProperty);
        Assert.Equal("Finishes", Assert.Single(failed.Coverage!.VacuousTemporals).Name);
        var results = ProofCertifier.BoundedResults(stuck.Verifications[0], failed).ToList();
        Assert.Contains(results, p => p is { Name: "Starts", Result: "violated", HoldsInitially: false });
        Assert.Contains(results, p => p is { Name: "Finishes", Result: "vacuous", HoldsInitially: true });
        Assert.All(ProofCertifier.BoundedResults(spec.Verifications[0], limited), p => Assert.Null(p.HoldsInitially));
    }

    [Fact]
    public void BoundedResults_UseTemporalDeclarationIndexRatherThanName()
    {
        var spec = AorgParser.Parse(ProgressSpec.Replace("temporal Finishes:", "temporal Starts:"));
        var verify = spec.Verifications.Single();
        var report = OrgModelChecker.Verify(spec, verify);
        Assert.Collection(ProofCertifier.BoundedResults(verify, report),
            first => Assert.True(first is { Name: "Starts", Result: "proved", HoldsInitially: false }),
            second => Assert.True(second is { Name: "Starts", Result: "vacuous", HoldsInitially: true }));
    }

    [Fact]
    public void BoundedResults_AttributeViolationToSecondSameNamedTemporal()
    {
        var spec = AorgParser.Parse(ProgressSpec.Replace("temporal Finishes:", "temporal Starts:")
            .Replace("!j.started || j.done", "j.done"));
        var verify = spec.Verifications.Single();
        var report = OrgModelChecker.Verify(spec, verify);
        Assert.Equal("TemporalLiveness", report.FailureKind);
        Assert.Collection(ProofCertifier.BoundedResults(verify, report),
            first => Assert.Equal("proved", first.Result),
            second => Assert.Equal("violated", second.Result));
        Assert.Equal("j.done", OrgModelChecker.ExplainViolation(spec, verify, report)!.Expression);
    }

    [Theory]
    [InlineData("a.total > 0")]
    [InlineData("a.total < 100")]
    public void BoundedResults_AttributeViolationToSecondSameNamedInvariant(string predicate)
    {
        var spec = AorgParser.Parse(Spec.Replace("a.total >= 0",
            $"a.total >= 0\n    invariant NonNeg: forall a in PayActor: {predicate}"));
        var verify = spec.Verifications.Single();
        var report = OrgModelChecker.Verify(spec, verify);
        Assert.Equal("SafetyInvariant", report.FailureKind);
        Assert.Collection(ProofCertifier.BoundedResults(verify, report),
            first => Assert.Equal("skipped", first.Result),
            second => Assert.Equal("violated", second.Result));
        Assert.Equal(predicate, OrgModelChecker.ExplainViolation(spec, verify, report)!.Expression);
    }

    [Fact]
    public void BoundedResults_AttributeVacuityToSecondSameNamedInvariant()
    {
        var spec = AorgParser.Parse(Spec.Replace("a.total >= 0", """
            a.total >= 0
            invariant NonNeg: forall a in PayActor: a.total < 0 implies a.total == 1
            """));
        var verify = spec.Verifications.Single();
        var report = OrgModelChecker.Verify(spec, verify);
        Assert.True(report.Passed);
        Assert.Collection(ProofCertifier.BoundedResults(verify, report),
            first => Assert.Equal("proved", first.Result),
            second => Assert.Equal("vacuous", second.Result));

        var certification = ProofCertifier.Certify(spec, "induction");
        Assert.Null(certification.Certificate);
        Assert.Contains(certification.Failures, error => error.Contains("duplicate property name 'NonNeg'"));
    }

    [Fact]
    public async Task Cli_BuildRejectsDuplicateVerifyBlocksBeforeExploration()
    {
        var tmp = Directory.CreateTempSubdirectory("aorg-duplicate-block-");
        try
        {
            var path = Path.Combine(tmp.FullName, "jobs.aorg");
            await File.WriteAllTextAsync(path, ProgressSpec.Replace("verify Jobs {", """
                verify Jobs {
                  bounds { Id: {"First"} }
                  invariant Ready: forall j in Job: !j.started
                }
                verify Jobs {
                """).Replace("!j.started || j.done", "j.done"));
            var result = await RunCliAsync(["build", path]);
            Assert.Equal(1, result.Code);
            Assert.Contains("AORG031", result.Stderr);
            Assert.Contains("duplicate verify block name", result.Stderr);
            Assert.DoesNotContain("[PROPERTY]", result.Stderr);
        }
        finally { tmp.Delete(recursive: true); }
    }

    [Fact]
    public async Task AorgCli_GlobalTemporalInitialWin_WarnsOrFailsAccordingToPolicy()
    {
        var tmp = Directory.CreateTempSubdirectory("aorg-temporal-");
        try
        {
            var path = Path.Combine(tmp.FullName, "jobs.aorg");
            var bundle = Path.Combine(tmp.FullName, "jobs.orgir.json");
            await File.WriteAllTextAsync(path, ProgressSpec.Replace("forall j in Job: !j.started || j.done", "agent_steps == 0"));
            var (code, output, _) = await RunCliAsync(["verify", path]);
            Assert.Equal(0, code);
            Assert.Contains("vacuous_temporals=1", output);
            Assert.Contains("Jobs.Starts (temporal, bfs, exhaustive finite): PROVED", output);
            Assert.Contains("Jobs.Finishes (temporal, bfs, exhaustive finite): VACUOUS", output);
            Assert.Contains("initial state", output);
            var (strict, _, error) = await RunCliAsync(["verify", path, "--fail-on-vacuity"]);
            Assert.Equal(1, strict);
            Assert.Contains("[Vacuity] Finishes", error);
            var (build, _, buildError) = await RunCliAsync(["build", path, "--strict", "-o", bundle]);
            Assert.Equal(1, build);
            Assert.Contains("Jobs.Finishes (temporal, bfs, exhaustive finite): VACUOUS", buildError);
            Assert.False(File.Exists(bundle));
        }
        finally
        {
            tmp.Delete(recursive: true);
        }
    }

    [Fact]
    public void StrictBindingDerivesAllBoundedClaimsWithoutAssurance()
    {
        var src = ProgressSpec.Replace("temporal Finishes: eventually forall j in Job: !j.started || j.done",
            "invariant Safe: forall j in Job: !j.done");
        var (key, trust) = NewKey();
        using var _ = key;
        var bundle = SignedBundle(key, src);
        var cert = bundle.Attestation!.Certificate!;
        var invariant = Assert.Single(cert.Properties, p => p.Kind == "invariant");
        var omitted = cert with
        {
            Properties = [invariant],
            Bounds = [cert.Bounds.Single() with { Temporals = [] }],
            Coverage = cert.Coverage with { PropertiesChecked = 1, PropertiesProved = 1 }
        };
        foreach (var bad in new[] { omitted, cert with { Properties = [invariant, invariant] } })
        {
            var signed = ProofCertifier.Seal(bundle.Spec, src, bad, key);
            var ex = Assert.Throws<OrgBundleIntegrityException>(() => signed.VerifyIntegrity(ProofPolicy.StrictFormal, trust));
            Assert.Contains("verify claims in the IR", ex.Message);
            Assert.Throws<OrgBundleIntegrityException>(() => signed.VerifyIntegrity(ProofPolicy.StrictFormal,
                new ProofTrustOptions { Reverifier = _ => bad }));
        }
        var plain = SignedBundle(key).Attestation!.Certificate!;
        Assert.NotEmpty((plain with { Coverage = plain.Coverage with { PropertiesChecked = 0 } }).StrictFormalBlockers());
        Assert.NotEmpty((plain with { Coverage = plain.Coverage with { PropertiesProved = 0 } }).StrictFormalBlockers());
        Assert.NotEmpty((cert with { Coverage = cert.Coverage with { PropertiesChecked = 1 } }).StrictFormalBlockers());
        Assert.NotEmpty((cert with { Properties = [invariant with { Engine = "other" }, cert.Properties.Single(p => p.Kind == "temporal")] }).StrictFormalBlockers());
    }

    [Theory]
    [InlineData(ProofPolicy.DevBfs)]
    [InlineData(ProofPolicy.StrictFormal)]
    public void BundleLoaderRejectsDuplicatePropertyResults(ProofPolicy policy)
    {
        var (key, trust) = NewKey();
        using var _ = key;
        var bundle = SignedBundle(key);
        var cert = bundle.Attestation!.Certificate!;
        var result = Assert.Single(cert.Properties, p => p.Kind == "invariant");
        var duplicate = cert with { Properties = [.. cert.Properties, result with { Detail = "another result" }] };
        var manifest = ProofCertifier.Seal(bundle.Spec, Spec, duplicate, key).ToManifestJson();

        var error = Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(manifest, policy, trust));
        Assert.Contains("duplicate property results", error.Message);
    }

    [Fact]
    public async Task GuardedJudgmentCallsAreNotUniversalDecisionProofs()
    {
        var spec = AorgParser.Parse(JudgmentSpec);
        var result = ProofCertifier.Certify(spec);
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var cert = result.Certificate!;
        Assert.Equal(ProofTiers.DevBfs, cert.Tier);
        Assert.Equal((1, 0, 1), (cert.Coverage.DecisionsTotal, cert.Coverage.DecisionsProved, cert.Coverage.DecisionsSkipped));
        var interval = Assert.Single(cert.Engines, e => e.Name == "decision-interval");
        Assert.Equal((0, 1), (interval.DecisionsChecked, interval.DecisionsSkipped));
        var skipped = cert.Properties.Where(p => p.Kind == "decision").ToList();
        Assert.Equal(["D.UniversalCompleteness", "D.UniversalMutualExclusion"], skipped.Select(p => p.Name));
        Assert.All(skipped, p => Assert.Equal("skipped", p.Result));
        Assert.Contains(cert.Properties, p => p is { Kind: "invariant", Result: "proved" });
        var promoted = cert with
        {
            Tier = ProofTiers.StrictFormal,
            Properties = cert.Properties.Select(p => p with { Result = "proved" }).ToList(),
            Coverage = cert.Coverage with { DecisionsProved = 1, DecisionsSkipped = 0 },
            Engines = cert.Engines.Select(e => e == interval ? e with { DecisionsChecked = 1, DecisionsSkipped = 0 } : e).ToList()
        };
        Assert.Contains(OrgBundle.Build(spec, JudgmentSpec).CertificateBindingErrors(promoted), b => b.Contains("unsupported Judgment"));
        var assured = AorgParser.Parse(JudgmentSpec.Replace("verify V", "assurance P { require no_vacuity } verify V"));
        Assert.False(ProofCertifier.Certify(assured).Passed);

        var tmp = Directory.CreateTempSubdirectory("aorg-judgment-");
        try
        {
            var path = Path.Combine(tmp.FullName, "guarded.aorg");
            await File.WriteAllTextAsync(path, JudgmentSpec);
            var verify = await RunCliAsync(["verify", path]);
            Assert.Equal(0, verify.Code);
            Assert.Contains("D.UniversalCompleteness: SKIPPED (bounded only)", verify.Stdout);
            var build = await RunCliAsync(["build", path, "--strict"]);
            Assert.Equal(1, build.Code);
            Assert.Contains("0/1 decision table(s) universally proved", build.Stderr);
            Assert.Contains("D.UniversalMutualExclusion (decision-interval): SKIPPED", build.Stderr);
            Assert.False(File.Exists(Path.ChangeExtension(path, ".orgir.json")));
        }
        finally { tmp.Delete(recursive: true); }
    }

    [Fact]
    public void JudgmentFallbackProvesCompletenessButNotExclusionAndLegacyOmissionsRequireRebuild()
    {
        var fallback = JudgmentSpec.Replace("j.risk > 0.6 => true", "true => false")
            .Replace("j.risk < 0.6 => false", "j.risk > 0.6 => true");
        var result = ProofCertifier.Certify(AorgParser.Parse(fallback));
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var partial = result.Certificate!;
        Assert.Contains(partial.Properties, p => p is { Name: "D.UniversalCompleteness", Result: "proved" });
        Assert.Contains(partial.Properties, p => p is { Name: "D.UniversalMutualExclusion", Result: "skipped" });
        Assert.Equal(ProofTiers.DevBfs, partial.Tier);

        var src = fallback.Replace("unique {", "first {").Replace("true => false", "else => false");
        var (key, trust) = NewKey();
        using var _ = key;
        var bundle = SignedBundle(key, src);
        OrgBundle.FromManifestJson(bundle.ToManifestJson(), ProofPolicy.StrictFormal, trust);
        var cert = bundle.Attestation!.Certificate!;
        Assert.Equal(1, cert.Coverage.DecisionsProved);
        var legacy = cert with
        {
            Coverage = cert.Coverage with { DecisionsTotal = 0, DecisionsProved = 0 },
            Properties = cert.Properties.Where(p => p.Kind != "decision").ToList(),
            Engines = cert.Engines.Select(e => e with { DecisionsChecked = 0 }).ToList()
        };
        var signed = ProofCertifier.Seal(bundle.Spec, src, legacy, key);
        var ex = Assert.Throws<OrgBundleIntegrityException>(() => signed.VerifyIntegrity(ProofPolicy.StrictFormal, trust));
        Assert.Contains("universal decision evidence", ex.Message);
        Assert.Contains("rebuild", ex.Message);
        signed.VerifyIntegrity(ProofPolicy.StrictFormal, trust.WithReverification());
    }

    [Fact]
    public void StrictBindingRequiresBothUniqueObligationsEvenForUnusedTables()
    {
        var src = Spec.Replace("first {", "unique {").Replace("else ", "amount <= 100 ");
        var spec = AorgParser.Parse(src);
        var cert = ProofCertifier.Certify(spec).Certificate!;
        var bundle = OrgBundle.Build(spec, src);
        Assert.Empty(bundle.CertificateBindingErrors(cert));
        var omitted = cert with { Properties = cert.Properties.Where(p => p.Name != "Route.UniversalMutualExclusion").ToList() };
        Assert.Contains(bundle.CertificateBindingErrors(omitted), b => b.Contains("universal decision evidence"));
        var duplicate = cert with { Properties = [.. cert.Properties, cert.Properties.First(p => p.Kind == "decision")] };
        Assert.NotEmpty(bundle.CertificateBindingErrors(duplicate));
    }

    [Fact]
    public void StrictBlockers_RequireExhaustiveEnginesAndZeroSkippedDecisions()
    {
        var cert = ProofCertifier.Certify(AorgParser.Parse(Spec)).Certificate!;
        Assert.Empty(cert.StrictFormalBlockers());

        Assert.NotEmpty((cert with { Exhaustive = false }).StrictFormalBlockers());
        Assert.NotEmpty((cert with { Coverage = cert.Coverage with { DecisionsSkipped = 1 } }).StrictFormalBlockers());
        Assert.NotEmpty((cert with { Coverage = cert.Coverage with { Truncated = true } }).StrictFormalBlockers());
        Assert.NotEmpty((cert with { Coverage = cert.Coverage with { VacuousProperties = ["PayProof.NonNeg"] } }).StrictFormalBlockers());
        Assert.NotEmpty((cert with { Engines = [.. cert.Engines, new ProofEngineRun("z3", true, true, true, false, 0, 0, 1, 1, "1 skipped")] }).StrictFormalBlockers());
        Assert.NotEmpty((cert with { Engines = [.. cert.Engines, new ProofEngineRun("z3", true, false, false, false, 0, 0, 0, 0, "z3 not installed")] }).StrictFormalBlockers());
    }

    [Fact]
    public void Apalache_IsRecordedAsNonExhaustive_AndNeverMintsStrictFormalAlone()
    {
        var spec = AorgParser.Parse(Spec);
        var cert = ProofCertifier.Certify(spec).Certificate!;
        var apalacheOnly = new ProofEngineRun("apalache", true, true, true, false, 0, 0, 0, 0,
            "bounded symbolic model checking (apalache-mc check default --length); not exhaustive");

        // Even if the top-level Exhaustive flag were set to true, a certificate backed only by bounded Apalache cannot mint strict_formal.
        var apalacheCert = cert with { Engine = "apalache", Exhaustive = true, Engines = [apalacheOnly] };
        var blockers = apalacheCert.StrictFormalBlockers();
        Assert.Contains(blockers, b => b.Contains("exhaustive", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(ProofTiers.DevBfs, ProofCertificate.ClassifyTier(blockers));

        // Direct RunApalache results always report Exhaustive = false.
        var run = SymbolicBackends.RunApalache(spec, spec.Verifications[0]);
        Assert.False(run.Exhaustive);
        if (run.EmittedPath is not null)
        {
            var dir = Path.GetDirectoryName(run.EmittedPath);
            if (dir is not null) try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Certificate_CarriesBfsCoverage_VacuityBlocksStrict_AndAbstractionDetails()
    {
        var src = Spec.Replace(
            "invariant NonNeg: forall a in PayActor: a.total >= 0",
            "invariant NonNeg: forall a in PayActor: a.total >= 0\n    invariant NegIsFlagged: forall a in PayActor: (a.total < 0) implies (a.total < -5)");
        var cert = ProofCertifier.Certify(AorgParser.Parse(src)).Certificate!;

        Assert.Equal(ProofTiers.DevBfs, cert.Tier);
        Assert.Equal(["PayProof.NegIsFlagged"], cert.Coverage.VacuousProperties);
        Assert.Contains(cert.Properties, p => p is { Name: "NegIsFlagged", Result: ProofPropertyResults.Vacuous });
        Assert.Equal(1, cert.Coverage.PropertiesProved);
        Assert.Contains(cert.StrictFormalBlockers(), b => b.Contains("vacuous properties: PayProof.NegIsFlagged", StringComparison.Ordinal));

        var bounds = Assert.Single(cert.Bounds);
        Assert.True(bounds.AutoDomains);
        Assert.NotNull(bounds.DerivedDomains);
        Assert.Contains(bounds.Reductions!, r => r.StartsWith("partial-order", StringComparison.Ordinal));

        var boundsOnly = ProofCertifier.Certify(AorgParser.Parse(Spec.Replace("max_agent_steps: 0", "max_agent_steps: 0 auto_domains: false"))).Certificate!;
        Assert.False(Assert.Single(boundsOnly.Bounds).AutoDomains);
        Assert.NotEqual(cert.AbstractionSha256, boundsOnly.AbstractionSha256);
    }

    [Fact]
    public void UnboundedResults_CountTowardStrictOnlyInsideTheFuzzValidatedFragment()
    {
        var cert = ProofCertifier.Certify(AorgParser.Parse(Spec)).Certificate!;
        var vacuous = cert with
        {
            Coverage = cert.Coverage with { VacuousProperties = ["PayProof.NonNeg"], PropertiesProved = 0 },
            Properties = [.. cert.Properties.Select(p => p.Name == "NonNeg" ? p with { Result = ProofPropertyResults.Vacuous } : p)]
        };
        Assert.NotEmpty(vacuous.StrictFormalBlockers());

        ProofPropertyResult Unbounded(string result, bool? fuzz) =>
            new("PayProof", "NonNeg", "inductive_invariant", result, "induction", ProofScopes.Unbounded, fuzz);

        // An unbounded proof outside the fuzz-validated fragment is recorded but does not rescue a vacuous bounded result.
        Assert.NotEmpty((vacuous with { Properties = [.. vacuous.Properties, Unbounded(ProofPropertyResults.Proved, false)] }).StrictFormalBlockers());
        Assert.Empty((vacuous with { Properties = [.. vacuous.Properties, Unbounded(ProofPropertyResults.Proved, true)] }).StrictFormalBlockers());

        // Skipped unbounded obligations are informational; a violated one always blocks.
        Assert.Empty((cert with { Properties = [.. cert.Properties, Unbounded(ProofPropertyResults.Skipped, null)] }).StrictFormalBlockers());
        Assert.NotEmpty((cert with { Properties = [.. cert.Properties, Unbounded(ProofPropertyResults.Violated, null)] }).StrictFormalBlockers());
        // Unbounded results never stand in for the bounded result of a checked property.
        Assert.NotEmpty((cert with { Properties = [.. cert.Properties.Where(p => p.Name != "NonNeg"), Unbounded(ProofPropertyResults.Proved, true)] }).StrictFormalBlockers());
    }

    private const string InductiveSpec = """
        org Capped version "1.0.0"
          msg Set(id: Id, v: Int)
          actor Box[id: Id] {
            state { n: Int = 0 }
            on s: Set from Client {
              require s.v >= 0 && s.v <= 100
              n = s.v
            }
          }
          verify Caps {
            bounds { Id: {"B1"} v: {0, 100} max_mailboxes: 2 }
            input Client: Set -> Box
            invariant InRange: forall b in Box: b.n >= 0 && b.n <= 100
          }
        """;

    private static readonly string InductiveSpecOutsideFragment =
        InductiveSpec.Replace("state { n: Int = 0 }", "state { n: Int = 0 seen: Set<Int> = {} }");

    private const string WildcardReason = "state field Box.seen has type Set<Int>";

    [Theory]
    [InlineData("  msg Set(id: Id, v: Int)", "  msg Set(id: Id, v: Int, tags: List<Str>)")]
    [InlineData("state { n: Int = 0 }", "state { n: Int = 0  seen: Set<Int> = {} }")]
    [InlineData("  msg Set(id: Id, v: Int)", "  msg Set(id: Id, v: Int, roles: Set<Role>)")]
    [InlineData("on s: Set from Client {\n      require s.v >= 0 && s.v <= 100\n      n = s.v\n    }", "on s: Set from Client {\n      require s.v >= 0 && s.v <= 100\n      n = s.v\n    }\n    on s2: Set from Client {\n      n = 0\n    }")]
    public void FuzzFragment_IsAnAllowListOfWhatTheFuzzerGenerates(string find, string replace)
    {
        Assert.Empty(InductionFuzzFragment.OutsideReasons(AorgParser.Parse(InductiveSpec)));
        var src = InductiveSpec.Replace("\r\n", "\n").Replace("  msg Set(id: Id, v: Int)", "  msg Set(id: Id, v: Int)\n  role Boss sla 1h timeout expire\n" +
            "  decision Digest(k: Id) -> Str first { else => effect_hash(\"op\", k) }");
        Assert.Contains(find, src);
        Assert.NotEmpty(InductionFuzzFragment.OutsideReasons(AorgParser.Parse(src.Replace(find, replace))));

        // effect_hash in handlers, state defaults, decisions, and extern ensures is now inside the fuzz-validated fragment.
        Assert.Empty(InductionFuzzFragment.OutsideReasons(AorgParser.Parse(src.Replace("n = s.v", "if s.v > 0 { require non_empty(effect_hash(\"Box.update\", id, s.v)) } n = s.v"))));
        Assert.Empty(InductionFuzzFragment.OutsideReasons(AorgParser.Parse(src.Replace("state { n: Int = 0 }", "state { n: Int = 0 digest: Str = effect_hash(\"initial\") }"))));
        Assert.Empty(InductionFuzzFragment.OutsideReasons(AorgParser.Parse(src.Replace("n = s.v", "let d = Digest(id) n = s.v"))));
        var withExternHash = AorgParser.Parse(src
            .Replace("  decision Digest(", "  extern HashCheck(k: Id, v: Int) -> Hash ensures result == effect_hash(\"Box.update\", k, v)\n  decision Digest(")
            .Replace("n = s.v", "let eh = extern HashCheck(id, s.v)\n      n = s.v"));
        Assert.DoesNotContain(StaticAnalyzer.Analyze(withExternHash), d => d.Severity == "ERROR");
        Assert.Empty(InductionFuzzFragment.OutsideReasons(withExternHash));
    }

    [Fact]
    public void FuzzFragment_IsDecidedPerObligationCone()
    {
        // Enums and Hash state are generated by the fuzzer, so they are inside the fragment.
        var enums = AorgParser.Parse(InductiveSpec.Replace("  msg Set(", "  enum Kind { A, B }\n  msg Set(")
            .Replace("state { n: Int = 0 }", "state { n: Int = 0 kind: Kind = A digest: Hash = \"\" }"));
        Assert.Empty(InductionFuzzFragment.OutsideReasons(enums));

        // Constructs outside an obligation's cone do not exclude it: an unrelated actor, and an unused decision.
        var spec = AorgParser.Parse(InductiveSpec.Replace("  verify Caps {",
            "  decision Odd(k: Id) -> Set<Role> collect { true => {} }\n" +
            "  actor Other { state { seen: Set<Int> = {} } on s: Set from Client { require true } }\n  verify Caps {"));
        Assert.Empty(InductionFragment.OutsideReasons(spec, ["Box"]));
        Assert.Contains("state field Other.seen has type Set<Int>", InductionFragment.OutsideReasons(spec, ["Other"]));

        // A producer that feeds the obligation's actor is in its cone.
        var fed = AorgParser.Parse(InductiveSpec.Replace("on s: Set from Client", "on s: Set from Feeder").Replace("  verify Caps {",
            "  actor Feeder { state { seen: Set<Int> = {} } on s: Set from Client { emit Set(\"k\", 1) -> Box } }\n  verify Caps {"));
        Assert.Equal(["Box", "Feeder"], InductionFragment.Cone(fed, ["Box"]).Order(StringComparer.Ordinal));
        Assert.NotEmpty(InductionFragment.OutsideReasons(fed, ["Box"]));
    }

    [SmtSolverFact]
    public void HashInOrdinaryHandlerIsFuzzValidatedAndCanRescueVacuousInvariant()
    {
        var spec = AorgParser.Parse(InductiveSpec
            .Replace("n: Int = 0", "n: Int = 0 digest: Str = \"\"")
            .Replace("n = s.v", "digest = effect_hash(\"Box.update\", id, s.v) n = s.v")
            .Replace("b.n >= 0 && b.n <= 100", "b.n > 100 implies b.n > 0"));
        var result = ProofCertifier.Certify(spec, "induction");
        Assert.True(result.Passed, string.Join("\n", result.Failures));
        var cert = result.Certificate!;
        Assert.Contains("Caps.InRange", cert.Coverage.VacuousProperties);
        Assert.Contains(cert.Properties, p => p is { IsUnbounded: true, Result: "proved", FuzzValidated: true, IsValidatedUnboundedProof: true });
        Assert.Equal(ProofTiers.StrictFormal, cert.Tier);
    }

    [SmtSolverFact]
    public void EffectHashInExternEnsures_IsFuzzValidatedAndCertified()
    {
        var spec = AorgParser.Parse("""
            org ExternHashBox version "1.0.0"
              msg Set(id: Id, v: Int)
              extern Digest(k: Id, v: Int) -> Hash ensures result == effect_hash("Box.update", k, v)
              actor Box[id: Id] {
                state { n: Int = 0 digest: Hash = "" }
                on s: Set from Client {
                  require s.v >= 0 && s.v <= 100
                  let eh = extern Digest(id, s.v)
                  digest = eh
                  if digest == effect_hash("Box.update", id, s.v) {
                    n = s.v
                  } else {
                    n = -1
                  }
                }
              }
              verify Caps {
                bounds { Id: {"k1"} v: {0, 100} max_mailboxes: 2 }
                input Client: Set -> Box
                invariant InRange: forall b in Box: b.n >= 0 && b.n <= 100
              }
            """);
        Assert.Empty(ProofReferenceBinder.Analyze(spec));
        Assert.Empty(InductionFuzzFragment.OutsideReasons(spec));

        var result = ProofCertifier.Certify(spec, "induction");
        Assert.True(result.Passed, string.Join("\n", result.Failures));
        var cert = result.Certificate!;
        Assert.Contains(cert.Properties, p => p is { IsUnbounded: true, Result: "proved", FuzzValidated: true, IsValidatedUnboundedProof: true });
        Assert.Equal(ProofTiers.StrictFormal, cert.Tier);

        // ProofReferenceBinder must still reject invalid effect_hash calls in extern ensures and in invariants.
        var badExtern = AorgParser.Parse("""
            org BadExternHash version "1.0.0"
              msg Set(id: Id, v: Int)
              extern Digest(k: Id) -> Hash ensures result == effect_hash("Box.update", missing)
              actor Box[id: Id] {
                state { n: Int = 0 }
                on s: Set from Client { n = s.v }
              }
            """);
        Assert.Contains(ProofReferenceBinder.Analyze(badExtern), e => e.Diagnostic.Code == "AORG030" && e.Diagnostic.Message.Contains("missing"));

        var badInv = AorgParser.Parse(InductiveSpec.Replace("b.n >= 0 && b.n <= 100", "effect_hash(\"Box.update\", b.n) != \"\""));
        Assert.Contains(ProofReferenceBinder.Analyze(badInv), e => e.Diagnostic.Code == "AORG030" && e.Diagnostic.Message.Contains("effect_hash"));
    }

    [SmtSolverFact]
    public void SupportDesk_StateInvariantAndNonApprovalEffectsAreFuzzValidated()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var desk = AorgParser.ParseFile(Path.Combine(root, "examples", "SimpleSupportDesk", "desk.aorg"));
        Assert.Empty(InductionFuzzFragment.OutsideReasons(desk));

        // On full desk.aorg, HighRefundRequiresManager, RefundMatchesRecord and OneRefundPerTicket are all
        // fuzz-validated, while RefundRequiresApproval stays UNSUPPORTED (approved_by requires bounded history).
        var fullReport = InductiveInvariantProver.Prove(desk);
        Assert.Empty(fullReport.OutsideFragmentReasons);
        var stateOb = Assert.Single(fullReport.Obligations, o => o.Kind == "invariant" && o.Subject.EndsWith(".HighRefundRequiresManager"));
        Assert.True(stateOb.Holds && stateOb.FuzzValidated == true);
        var matchOb = Assert.Single(fullReport.Obligations, o => o.Kind == "effect" && o.Subject == "SupportGuarantees.RefundMatchesRecord");
        Assert.True(matchOb.Holds && matchOb.FuzzValidated == true);
        var onceOb = Assert.Single(fullReport.Obligations, o => o.Kind == "effect" && o.Subject == "SupportGuarantees.OneRefundPerTicket");
        Assert.True(onceOb.Holds && onceOb.FuzzValidated == true);
        var approvalOb = Assert.Single(fullReport.Obligations, o => o.Kind == "effect" && o.Subject == "SupportGuarantees.RefundRequiresApproval");
        Assert.Equal(InductionStatus.Unsupported, approvalOb.Status);
        Assert.Null(approvalOb.FuzzValidated);
        Assert.False(InductionFuzzFragment.Covers(desk, approvalOb));

        // Without the bounded-only approved_by effect, induction certification succeeds with every proof fuzz-validated.
        var nonApproval = desk.Verifications.Single().EffectList.Where(e => !AorgSyntax.ContainsApproval(e.Predicate)).ToList();
        var spec = desk with { Verifications = [desk.Verifications.Single() with { Effects = nonApproval }] };
        Assert.Empty(InductionFuzzFragment.OutsideReasons(spec));
        var result = ProofCertifier.Certify(spec, "induction");
        Assert.True(result.Passed, string.Join("\n", result.Failures));
        var certificate = result.Certificate!;
        Assert.Equal(ProofTiers.StrictFormal, certificate.Tier);
        var run = Assert.Single(certificate.Engines, e => e.Name == "induction");
        Assert.True(run.FuzzValidatedFragment, run.Detail);
        Assert.Contains(certificate.Properties, p => p is
        {
            Verify: "SupportGuarantees", Name: "HighRefundRequiresManager", Engine: "induction",
            Result: ProofPropertyResults.Proved, FuzzValidated: true, IsValidatedUnboundedProof: true
        });
        Assert.Contains(certificate.Properties, p => p is
        {
            Verify: "SupportGuarantees", Name: "RefundMatchesRecord", Kind: "effect", Engine: "induction",
            Scope: ProofScopes.Unbounded, Result: ProofPropertyResults.Proved, FuzzValidated: true, IsValidatedUnboundedProof: true
        });
        Assert.Contains(certificate.Properties, p => p is
        {
            Verify: "SupportGuarantees", Name: "OneRefundPerTicket", Kind: "effect", Engine: "induction",
            Scope: ProofScopes.Unbounded, Result: ProofPropertyResults.Proved, FuzzValidated: true, IsValidatedUnboundedProof: true
        });

        var claims = InductionFuzzer.Claims(spec, InductiveInvariantProver.Prove(spec));
        Assert.Contains(claims, c => c.Kind == "invariant");
        Assert.Contains(claims, c => c.Kind == "effect_invariant" && c.Subject == "SupportGuarantees.RefundMatchesRecord");
        Assert.Contains(claims, c => c.Kind == "effect_once" && c.Subject == "SupportGuarantees.OneRefundPerTicket");
        var executor = new FuzzExecutor(spec, claims);
        bool exercised = false;
        for (int seed = 1; seed <= 100; seed++)
        {
            Assert.Null(executor.Run(seed, 14, (env, c) =>
            {
                if (c.NewState.Fields["refund_usd"] is int and > 100)
                {
                    Assert.Equal("Manager", env.Sender);
                    Assert.True(Assert.IsType<bool>(c.NewState.Fields["paid"]));
                    Assert.Contains("Manager", Assert.IsType<HashSet<string>>(c.NewState.Fields["approvals"]));
                    Assert.Contains(c.Outbox, e => e is AppendMemoryOutbox { MemoryName: "AuditLog" });
                    exercised = true;
                }
            }));
        }
        Assert.True(exercised);
    }

    [SmtSolverFact]
    public void InductionBackend_RecordsUnboundedResults_WithFuzzFragmentFlag()
    {
        var cert = ProofCertifier.Certify(AorgParser.Parse(InductiveSpec), "induction").Certificate!;
        var run = Assert.Single(cert.Engines, e => e.Name == "induction");
        Assert.True(run is { Required: true, Completed: true, Passed: true, Exhaustive: false, FuzzValidatedFragment: true }, run.Detail);
        Assert.Contains(cert.Properties, p => p is { Verify: "Caps", Name: "InRange", Engine: "induction", Scope: ProofScopes.Unbounded, FuzzValidated: true, Result: ProofPropertyResults.Proved });
        Assert.Equal(ProofTiers.StrictFormal, cert.Tier);

        // Multi-actor specs are inside the fuzz-validated fragment.
        var twoActors = InductiveSpec.Replace("  verify Caps {", "  actor Other { state { k: Int = 0 } on s: Set from Client { k = 1 } }\n  verify Caps {");
        Assert.Empty(InductionFuzzFragment.OutsideReasons(AorgParser.Parse(twoActors)));

        // An unfuzzed state type puts the obligation outside the fragment the differential fuzzer covers.
        var outside = ProofCertifier.Certify(AorgParser.Parse(InductiveSpecOutsideFragment), "induction").Certificate!;
        Assert.Contains(outside.Properties, p => p is { Name: "InRange", Engine: "induction", FuzzValidated: false });
        Assert.False(outside.Engines.Single(e => e.Name == "induction").FuzzValidatedFragment);
    }

    [Fact]
    public void StrictFormal_ReverifyOnLoad_AcceptsProvableUnsignedBundle()
    {
        var spec = AorgParser.Parse(Spec);
        var unsigned = OrgBundle.Build(spec, Spec, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        Assert.Throws<OrgBundleIntegrityException>(() => unsigned.VerifyIntegrity(ProofPolicy.StrictFormal, ProofTrustOptions.None));
        unsigned.VerifyIntegrity(ProofPolicy.StrictFormal, ProofTrustOptions.None.WithReverification());

        var noProof = OrgBundle.Build(AorgParser.Parse(NoVerifySpec), NoVerifySpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        Assert.Throws<OrgBundleIntegrityException>(() => noProof.VerifyIntegrity(ProofPolicy.StrictFormal, ProofTrustOptions.None.WithReverification()));
    }

    private static string PreCertificateBundleJson()
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "fixtures", "bundles", "pre-certificate-desk.orgir.json"));

    // What `aorg build` wrote before proof certificates: an unsigned dev_bfs summary.
    private static string UnsignedDevBundleJson(string src, string? rawSource = null)
        => OrgBundle.Build(AorgParser.Parse(src), rawSource ?? src, new ProofAttestation("dev_bfs", true, 1, 1, [], "test")).ToManifestJson();

    [Fact]
    public void StrictFormal_ReverifyOnLoad_AcceptsBundlesBuiltBeforeThisVersion()
    {
        var reverify = ProofTrustOptions.None.WithReverification();
        var preCert = PreCertificateBundleJson();
        // The fixture was written by the old serializer (`"costUsd": 0` for a double), so its `ir` bytes no longer match
        // what the current serializer writes for the same spec.
        Assert.Contains("\"costUsd\": 0\n", preCert.Replace("\r\n", "\n"));
        var dev = OrgBundle.FromManifestJson(preCert, ProofPolicy.DevBfs);
        Assert.NotEqual(OrgBundle.ComputeIrSha256(dev.Spec), dev.GetProofDigests().IrSha256);

        var loaded = OrgBundle.FromManifestJson(preCert, ProofPolicy.StrictFormal, reverify);
        var ex = Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(preCert, ProofPolicy.StrictFormal, ProofTrustOptions.None));
        Assert.Contains("enable on-load re-verification", ex.Message);

        Assert.True(OrgBundle.Build(loaded.Spec, loaded.RawSource).CanHotSwapFrom(loaded, ProofPolicy.StrictFormal, reverify, out var r), r);
    }

    [Fact]
    public void StrictFormal_ReverifyOnLoad_StillRejectsTamperingAndUnprovenOrForeignCertificates()
    {
        var reverify = ProofTrustOptions.None.WithReverification();
        var unsignedJson = UnsignedDevBundleJson(Spec);

        // IR edited without recomputing hashes (the `require` guard dropped): integrity fails before re-verification runs.
        var stale = JsonNode.Parse(unsignedJson)!.AsObject();
        stale["ir"]!["actors"]![0]!["handlers"]![0]!["body"]!.AsArray().RemoveAt(0);
        var ex = Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(stale.ToJsonString(), ProofPolicy.StrictFormal, reverify));
        Assert.Contains("sha256 mismatch for 'CertDesk'", ex.Message);

        // Verify block stripped from the IR with hashes recomputed, while rawSource still shows it: the executed IR is
        // what gets re-verified, and it has no proof.
        var noVerifySrc = Spec[..Spec.IndexOf("  verify PayProof", StringComparison.Ordinal)];
        var stripped = UnsignedDevBundleJson(noVerifySrc, rawSource: Spec);
        ex = Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(stripped, ProofPolicy.StrictFormal, reverify));
        Assert.Contains("re-verification: tier is 'dev_bfs'", ex.Message);
        Assert.DoesNotContain("enable on-load re-verification", ex.Message);

        // A re-verifier's certificate must prove the spec that executes, not some other spec.
        var other = ProofCertifier.Certify(AorgParser.Parse(Spec.Replace("amount > 100", "amount > 900"))).Certificate!;
        ex = Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(unsignedJson, ProofPolicy.StrictFormal,
            ProofTrustOptions.None with { Reverifier = _ => other }));
        Assert.Contains("law_sha256 mismatch", ex.Message);
        Assert.Contains("ir_sha256 mismatch", ex.Message);
    }

    [Fact]
    public void DevBfs_RejectsCertificateIssuedForDifferentLaw()
    {
        var spec = AorgParser.Parse(Spec);
        var cert = ProofCertifier.Certify(spec).Certificate!;
        var src2 = Spec.Replace("amount > 100", "amount > 900");
        var stale = OrgBundle.Build(AorgParser.Parse(src2), src2, ProofAttestation.FromCertificate(cert));
        Assert.Throws<OrgBundleIntegrityException>(() => stale.VerifyIntegrity(ProofPolicy.DevBfs));
    }

    private const string FloatSpec = """
        org Floaty version "1.0.0"
          msg Add(id: Id, v: Int)
          actor Acc[id: Id] {
            state { total: Float = 0.0  n: Int = 0 }
            on a: Add from Client {
              total = total + 2.0
              n = n + 1
            }
          }
        """;

    [Fact]
    public void WholeNumberFloatLiterals_SurviveTheManifestAsDoubles_AndTheirTypeIsHashBound()
    {
        var spec = AorgParser.Parse(FloatSpec);
        var json = OrgBundle.Build(spec, FloatSpec).ToManifestJson();
        Assert.Contains("\"value\": 0.0", json);
        Assert.Contains("\"value\": 2.0", json);

        var loaded = OrgBundle.FromManifestJson(json, ProofPolicy.UnsafeUnverified).Spec;
        var acc = loaded.Actors.Single();
        object? Default(string field) => ExprEvaluator.Evaluate(acc.StateFields.Single(f => f.Name == field).DefaultValue, new Dictionary<string, object?>());
        Assert.IsType<double>(Default("total"));
        Assert.IsType<int>(Default("n"));
        var assign = Assert.IsType<AssignStmt>(acc.Handlers[0].Body[0]);
        Assert.IsType<double>(Assert.IsType<LiteralExpr>(Assert.IsType<BinaryExpr>(assign.Value).Right).Value);
        Assert.Equal(OrgBundle.ComputeHashes(spec), OrgBundle.ComputeHashes(loaded));
        Assert.Equal(OrgBundle.ComputeIrSha256(spec), OrgBundle.ComputeIrSha256(loaded));

        // An Int literal where the source had a Float is a different law and a different IR.
        var asInt = AorgParser.Parse(FloatSpec.Replace("total: Float = 0.0", "total: Float = 0"));
        Assert.NotEqual(OrgBundle.ComputeHashes(spec).LawSha256, OrgBundle.ComputeHashes(asInt).LawSha256);
        Assert.NotEqual(OrgBundle.ComputeIrSha256(spec), OrgBundle.ComputeIrSha256(asInt));
    }

    [Fact]
    public void BundleHashes_RejectLegacyCrlfOnLoadAndAsHotSwapCandidate()
    {
        static string Hash(string text) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        const string src = """
            org Tiny version "1.0.0"
              msg Ping(id: Id)
            """;
        var lf = OrgBundle.Build(AorgParser.Parse(src), src);
        Assert.Equal(Hash("ORG:Tiny\nMSG:Ping(id:Id)\n"), lf.ContractSha256);
        var legacyManifest = JsonNode.Parse(lf.ToManifestJson())!;
        legacyManifest["bundleVersion"] = "1.0";
        legacyManifest["lawSha256"] = Hash("VERSION:1.0.0\n");
        var legacyLf = OrgBundle.FromManifestJson(legacyManifest.ToJsonString(), ProofPolicy.UnsafeUnverified);
        Assert.NotEqual(legacyLf.LawSha256, lf.LawSha256);
        Assert.True(lf.CanHotSwapFrom(legacyLf, ProofPolicy.UnsafeUnverified, out var reason), reason);
        legacyManifest["lawSha256"] = Hash("VERSION:1.0.0\r\n");
        Assert.Contains("law_sha256 mismatch", Assert.Throws<OrgBundleIntegrityException>(() =>
            OrgBundle.FromManifestJson(legacyManifest.ToJsonString(), ProofPolicy.UnsafeUnverified)).Message);

        var legacy = lf with
        {
            ContractSha256 = Hash("ORG:Tiny\r\nMSG:Ping(id:Id)\r\n"),
            LawSha256 = Hash("VERSION:1.0.0\r\n")
        };
        var error = Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(
            legacy.ToManifestJson(), ProofPolicy.StrictFormal, ProofTrustOptions.None.WithReverification()));
        Assert.Contains("contract_sha256 mismatch", error.Message);
        Assert.False(legacy.CanHotSwapFrom(lf, ProofPolicy.UnsafeUnverified, out var rejection));
        Assert.Contains("contract_sha256 mismatch", rejection);
        var wrongLaw = lf with { LawSha256 = legacy.LawSha256 };
        Assert.Contains("law_sha256 mismatch", Assert.Throws<OrgBundleIntegrityException>(() =>
            wrongLaw.VerifyIntegrity(ProofPolicy.UnsafeUnverified)).Message);
        Assert.True(lf.CanHotSwapFrom(legacy, ProofPolicy.UnsafeUnverified, out reason), reason);
    }

    [Fact]
    public void BundleHashes_DoNotDependOnTheSourceCheckoutsLineEndings()
    {
        const string src = "org Multi version \"1.0.0\"\n  msg Ping(id: Id)\n  role Boss sla 1h timeout expire\n" +
            "  agent A {\n    model \"m\" turns 2\n    receives Ping\n" +
            "    escalates Boss\n    \"\"\"\n      line one\n      line two\n    \"\"\"\n  }\n";
        var lf = AorgParser.Parse(src);
        var crlf = AorgParser.Parse(src.Replace("\n", "\r\n"));
        Assert.Equal(OrgBundle.ComputeHashes(lf), OrgBundle.ComputeHashes(crlf));
        Assert.Equal(OrgBundle.ComputeIrSha256(lf), OrgBundle.ComputeIrSha256(crlf));
        Assert.DoesNotContain("\r", crlf.Agents.Single().Directive);
    }

    [Fact]
    public void CanonicalJson_MatchesCrossRuntimeGoldenVector()
    {
        // Same vector is asserted by src/python/autoorg-core/tests/test_proof_certificates.py.
        const string doc = """{"b":[1,1.0,0.1,-2.5e-7,1E2,1e20,12345678901234567890],"a":"\u00e9\n\"x\u0001","c":{"z":null,"y":true}}""";
        using var parsed = JsonDocument.Parse(doc);
        Assert.Equal("""{"a":"é\n\"x\u0001","b":[1,1e0,1e-1,-25e-8,1e2,1e20,12345678901234567890],"c":{"y":true,"z":null}}""", CanonicalJson.Serialize(parsed.RootElement));
        Assert.Equal("4ed51cfa9b943d592900bd8a57c6d1fc51869c6ea3fe44fded3887a1b9fe968d", CanonicalJson.Sha256(parsed.RootElement));

        using var dup = JsonDocument.Parse("""{"a":1,"a":2}""");
        Assert.Throws<FormatException>(() => CanonicalJson.Sha256(dup.RootElement));
    }

    [Fact]
    public async Task Cli_DistinguishesFiniteProofVacuityViolationAndTruncation()
    {
        var dir = Directory.CreateTempSubdirectory("aorg-scope-");
        try
        {
            var path = Path.Combine(dir.FullName, "check.aorg");
            var src = Spec.Replace("a.total >= 0", "(a.total < 0) implies (a.total < -5)");
            await File.WriteAllTextAsync(path, src);
            var (rc, output, error) = await RunCliAsync(["verify", path, "--fail-on-vacuity"]);
            Assert.Equal(1, rc);
            Assert.Contains("PayProof.NonNeg (invariant, bfs, exhaustive finite): VACUOUS", output);
            Assert.Contains("MaxStates=200000", output);
            Assert.Contains("MaxMailboxes=3", output);
            Assert.Contains("world inputs: Client:Pay->PayActor", output);
            Assert.DoesNotContain("VIOLATION:", error);

            await File.WriteAllTextAsync(path, Spec.Replace("a.total >= 0", "a.total < 100"));
            var violation = await RunCliAsync(["verify", path]);
            Assert.Equal(1, violation.Code);
            Assert.Contains("PayProof.NonNeg (invariant, bfs, bounded): VIOLATED", violation.Stdout);
            Assert.Contains("VIOLATION:", violation.Stderr);

            await File.WriteAllTextAsync(path, Spec.Replace("max_mailboxes: 3", "max_states: 1"));
            foreach (var cmd in new[] { "verify", "build" })
            {
                var result = await RunCliAsync([cmd, path]);
                Assert.Equal(1, result.Code);
                Assert.Contains("PayProof.NonNeg (invariant, bfs, bounded): INCONCLUSIVE", result.Stdout + result.Stderr);
                Assert.Contains("raise MaxStates", result.Stdout + result.Stderr);
                Assert.DoesNotContain("VIOLATION:", result.Stderr);
                Assert.DoesNotContain("vacuous_invariants=0", result.Stdout);
            }

            await File.WriteAllTextAsync(path, Spec.Replace("a.total >= 0", """
                a.total >= 0
                    temporal NonNegative: eventually forall a in PayActor: a.total >= 0
                    temporal Impossible: eventually forall a in PayActor: a.total < 0
                    temporal Later: eventually forall a in PayActor: a.total > 0
                """));
            var liveness = await RunCliAsync(["verify", path]);
            Assert.Equal(1, liveness.Code);
            Assert.Contains("NonNegative (temporal, bfs, exhaustive finite): VACUOUS", liveness.Stdout);
            Assert.Contains("Impossible (temporal, bfs, exhaustive finite): VIOLATED", liveness.Stdout);
            Assert.Contains("Later (temporal, bfs, bounded): INCONCLUSIVE", liveness.Stdout);
            Assert.Contains("weak fairness", liveness.Stdout);
        }
        finally { dir.Delete(recursive: true); }
    }

    [SmtSolverFact]
    public async Task Cli_InductionViolationBeyondFiniteDomainFailsBuild()
    {
        var dir = Directory.CreateTempSubdirectory("aorg-violation-");
        try
        {
            var path = Path.Combine(dir.FullName, "check.aorg");
            await File.WriteAllTextAsync(path, InductiveSpec
                .Replace("max_mailboxes: 2", "max_mailboxes: 2 auto_domains: false")
                .Replace("b.n >= 0 && b.n <= 100", "b.n != 50"));
            var result = await RunCliAsync(["build", path, "--backend", "induction"]);
            Assert.Equal(1, result.Code);
            Assert.Contains("Finite BFS checks passed", result.Stdout);
            Assert.Contains("Box.InRange: VIOLATED", result.Stdout);
            Assert.Contains("Caps.InRange", result.Stdout);
            Assert.DoesNotContain("SKIPPED", result.Stdout);
            Assert.False(File.Exists(Path.ChangeExtension(path, ".orgir.json")));
        }
        finally { dir.Delete(recursive: true); }
    }

    [SmtSolverFact]
    public Task Cli_StrictBuildReportsFuzzValidatedInduction() =>
        AssertInductionReportsAsync(InductiveSpec, "PROVED (fuzz-validated fragment)", fuzzValidated: true, outsideReason: null);

    [SmtSolverFact]
    public Task Cli_StrictBuildReportsProvedInductionOutsideTheFragment() =>
        AssertInductionReportsAsync(InductiveSpecOutsideFragment,
            "PROVED (outside the fuzz-validated fragment; does not count toward strict_formal)",
            fuzzValidated: false, outsideReason: WildcardReason);

    [SmtSolverFact]
    public Task Cli_StrictBuildReportsUnsupportedInductionAsSkipped() =>
        AssertInductionReportsAsync(InductiveSpec.Replace("n: Int = 0", "n: Int64 = 0"),
            "UNSUPPORTED", fuzzValidated: null, outsideReason: "state field Box.n has type Int64");

    private static async Task AssertInductionReportsAsync(string source, string verdict, bool? fuzzValidated, string? outsideReason)
    {
        var dir = Directory.CreateTempSubdirectory("aorg-induction-");
        try
        {
            var path = Path.Combine(dir.FullName, "caps.aorg");
            var bundle = Path.Combine(dir.FullName, "caps.orgir.json");
            var prefix = Path.Combine(dir.FullName, "ci");
            await File.WriteAllTextAsync(path, source);

            var unsupported = fuzzValidated is null;
            var provedCount = unsupported ? 0 : 1;
            var validatedCount = fuzzValidated == true ? 1 : 0;
            var prove = await RunCliAsync(["prove", path]);
            Assert.Equal(unsupported ? 1 : 0, prove.Code);
            Assert.Contains($"[INDUCT] Box.InRange: {verdict}", prove.Stdout);
            Assert.Contains("Declarations: Caps.InRange", prove.Stdout);
            Assert.Contains($"{provedCount}/1 obligation(s) proven unboundedly; {validatedCount} fuzz-validated;",
                unsupported ? prove.Stderr : prove.Stdout);

            var json = await RunCliAsync(["prove", path, "--json"]);
            Assert.Equal(prove.Code, json.Code);
            using var doc = JsonDocument.Parse(json.Stdout);
            var obligation = Assert.Single(doc.RootElement.GetProperty("Obligations").EnumerateArray());
            Assert.Equal("Caps.InRange", Assert.Single(obligation.GetProperty("Covers").EnumerateArray()).GetString());
            Assert.Equal(unsupported ? "Unsupported" : "Proved", obligation.GetProperty("Status").GetString());
            Assert.Equal(fuzzValidated, obligation.GetProperty("FuzzValidated").Deserialize<bool?>());
            var reasons = doc.RootElement.GetProperty("OutsideFragmentReasons").EnumerateArray();
            if (outsideReason is null)
                Assert.Empty(reasons);
            else
            {
                Assert.Equal(outsideReason, Assert.Single(reasons).GetString());
                Assert.Contains($"Outside the fuzz-validated fragment: {outsideReason}", prove.Stdout);
            }

            Assert.Equal(0, (await RunCliAsync(["keygen", "-o", prefix])).Code);
            var build = await RunCliAsync(["build", path, "--strict", "--backend", "induction", "--sign-key", prefix + ".key.pem", "-o", bundle]);
            Assert.True(build.Code == 0, build.Stderr);
            var verify = await RunCliAsync(["verify-bundle", bundle, "--trusted-key", prefix + ".pub.pem", "--reverify"]);
            Assert.True(verify.Code == 0, verify.Stderr);
            Assert.Contains("Accepted evidence: trusted DSSE signature", verify.Stdout);
            var outcome = unsupported ? "SKIPPED (UNSUPPORTED)" : verdict;
            foreach (var report in new[] { build.Stdout, verify.Stdout })
            {
                Assert.Contains("strict_formal: exhaustive finite verification", report);
                Assert.Contains("Caps.InRange (invariant, bfs, exhaustive finite): PROVED", report);
                Assert.Contains("completed engines=bfs+induction", report);
                Assert.Contains("induction: completed", report);
                Assert.Contains($"{provedCount} obligation(s) proved ({validatedCount} in the fuzz-validated fragment)", report);
                Assert.Contains($"Caps.InRange (inductive_invariant, induction, unbounded): {outcome}", report);
                if (outsideReason is not null)
                    Assert.Contains($"outside the fuzz-validated fragment: {outsideReason}", report);
                Assert.Contains($"Fuzz-validated unbounded results: {validatedCount}.", report);
                Assert.Equal(validatedCount == 0, report.Contains("FINITE ONLY", StringComparison.Ordinal));
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Cli_ReportsTheAcceptedPayloadNotTheSuppliedCopyOrFirstSignature()
    {
        var dir = Directory.CreateTempSubdirectory("aorg-accepted-");
        try
        {
            var (key, trust) = NewKey();
            using var signingKey = key;
            using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var path = Path.Combine(dir.FullName, "bundle.json");
            var pub = Path.Combine(dir.FullName, "trusted.pem");
            var manifest = JsonNode.Parse(SignedBundle(key).ToManifestJson())!;
            var attestation = manifest["attestation"]!;
            attestation["certificate"]!["engine"] = "untrusted-copy";
            attestation["certificate"]!["properties"]![0]!["name"] = "NotActuallyProved";
            attestation["envelope"]!["signatures"]!.AsArray().Insert(0, new JsonObject { ["keyid"] = "other", ["sig"] = "" });
            await File.WriteAllTextAsync(path, manifest.ToJsonString());
            await File.WriteAllTextAsync(pub, key.ExportSubjectPublicKeyInfoPem());
            var signed = await RunCliAsync(["verify-bundle", path, "--trusted-key", pub, "--reverify"]);
            Assert.True(signed.Code == 0, signed.Stderr);
            Assert.Contains($"trusted DSSE signature (keyid={trust.TrustedKeys.Single().KeyId})", signed.Stdout);
            Assert.DoesNotContain("local BFS", signed.Stdout);

            await File.WriteAllTextAsync(pub, other.ExportSubjectPublicKeyInfoPem());
            var fallback = await RunCliAsync(["verify-bundle", path, "--trusted-key", pub, "--reverify"]);
            Assert.True(fallback.Code == 0, fallback.Stderr);
            Assert.Contains("Not accepted: signature:", fallback.Stdout);
            Assert.Contains("Accepted evidence: local BFS re-verification", fallback.Stdout);
            foreach (var output in new[] { signed.Stdout, fallback.Stdout })
            {
                Assert.Contains("Supplied (informational): tier=strict_formal engine=untrusted-copy", output);
                Assert.Contains("completed engines=bfs ", output);
                Assert.Contains("PayProof.NonNeg", output);
                Assert.DoesNotContain("NotActuallyProved", output);
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task AorgCli_Keygen_SignedBuild_VerifyBundle_And_StrictFlag()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-proofcert-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var specFile = Path.Combine(tmp, "org.aorg");
            var bundleFile = Path.Combine(tmp, "org.orgir.json");
            var prefix = Path.Combine(tmp, "keys", "ci");
            await File.WriteAllTextAsync(specFile, Spec);

            var (rcKey, _, errKey) = await RunCliAsync(["keygen", "-o", prefix]);
            Assert.True(rcKey == 0, errKey);
            var (rcBuild, outBuild, errBuild) = await RunCliAsync(["build", specFile, "-o", bundleFile, "--sign-key", prefix + ".key.pem", "--strict"]);
            Assert.True(rcBuild == 0, errBuild);
            Assert.Contains("strict_formal", outBuild);
            Assert.Contains("DSSE", outBuild);

            var manifest = JsonNode.Parse(await File.ReadAllTextAsync(bundleFile))!;
            Assert.Equal(ProofSigning.PayloadType, manifest["attestation"]!["envelope"]!["payloadType"]!.GetValue<string>());
            Assert.Equal("PayProof", manifest["attestation"]!["certificate"]!["bounds"]![0]!["verify"]!.GetValue<string>());

            var (rcOk, outOk, errOk) = await RunCliAsync(["verify-bundle", bundleFile, "--trusted-key", prefix + ".pub.pem"]);
            Assert.True(rcOk == 0, errOk);
            Assert.Contains("ACCEPTED", outOk);

            var noVerifyFile = Path.Combine(tmp, "noverify.aorg");
            await File.WriteAllTextAsync(noVerifyFile, NoVerifySpec);
            var (rcStrict, _, errStrict) = await RunCliAsync(["build", noVerifyFile, "-o", Path.Combine(tmp, "nv.orgir.json"), "--strict"]);
            Assert.Equal(1, rcStrict);
            Assert.Contains("vacuous", errStrict);

            var (rcUnsigned, _, _) = await RunCliAsync(["build", specFile, "-o", Path.Combine(tmp, "unsigned.orgir.json")]);
            Assert.Equal(0, rcUnsigned);
            var (rcRej, _, errRej) = await RunCliAsync(["verify-bundle", Path.Combine(tmp, "unsigned.orgir.json"), "--trusted-key", prefix + ".pub.pem"]);
            Assert.Equal(1, rcRej);
            Assert.Contains("REJECTED", errRej);
            var (rcRev, _, errRev) = await RunCliAsync(["verify-bundle", Path.Combine(tmp, "unsigned.orgir.json"), "--reverify"]);
            Assert.True(rcRev == 0, errRev);

            var preCertFile = Path.Combine(tmp, "pre-certificate.orgir.json");
            await File.WriteAllTextAsync(preCertFile, PreCertificateBundleJson());
            var (rcPre, outPre, errPre) = await RunCliAsync(["verify-bundle", preCertFile, "--policy", "strict", "--reverify"]);
            Assert.True(rcPre == 0, errPre);
            Assert.Contains("ACCEPTED", outPre);
            Assert.Contains("Accepted evidence: local BFS re-verification", outPre);
            Assert.Contains("SupportGuarantees.HighRefundRequiresManager", outPre);

            var (rcMinOk, outMinOk, errMinOk) = await RunCliAsync(["verify-bundle", bundleFile, "--trusted-key", prefix + ".pub.pem", "--min-verifier-version", "0.0.1"]);
            Assert.True(rcMinOk == 0, errMinOk);
            Assert.Contains("ACCEPTED", outMinOk);

            var (rcMinFail, _, errMinFail) = await RunCliAsync(["verify-bundle", bundleFile, "--trusted-key", prefix + ".pub.pem", "--min-verifier-version", "99.0.0"]);
            Assert.Equal(1, rcMinFail);
            Assert.Contains("older than minimum required", errMinFail);

            // Explicit --trusted-key must not fail when AORG_PROOF_TRUSTED_KEYS points to a missing path.
            var prevEnvKeys = Environment.GetEnvironmentVariable(ProofTrustOptions.TrustedKeysEnvVar);
            try
            {
                Environment.SetEnvironmentVariable(ProofTrustOptions.TrustedKeysEnvVar, Path.Combine(tmp, "does-not-exist.pem"));
                var (rcOverride, outOverride, errOverride) = await RunCliAsync(["verify-bundle", bundleFile, "--trusted-key", prefix + ".pub.pem"]);
                Assert.True(rcOverride == 0, errOverride);
                Assert.Contains("ACCEPTED", outOverride);
            }
            finally
            {
                Environment.SetEnvironmentVariable(ProofTrustOptions.TrustedKeysEnvVar, prevEnvKeys);
            }
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("roles")]
    [InlineData("actors")]
    public async Task VerifyBundle_Reports_Malformed_Ir_As_Rejected(string section)
    {
        var manifest = JsonNode.Parse(UnsignedDevBundleJson(Spec))!;
        var ir = manifest["ir"]!;
        if (section == "actors") ir[section]![0] = null;
        else ir[section] = null;

        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, manifest.ToJsonString());
            var result = await RunCliAsync(["verify-bundle", path, "--policy", "unsafe"]);
            Assert.Equal(1, result.Code);
            Assert.Contains($"REJECTED Invalid OrgBundle manifest: Expected IR '{section}' to be an array without null entries.", result.Stderr);
            Assert.Empty(result.Stdout);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void StrictFormal_RejectsLegacyCrlfDirectiveIrSha256()
    {
        const string src = "org CrlfDir version \"1.0.0\"\n"
            + "  msg Pay(id: Id, amount: Int)\n"
            + "  msg Note(id: Id, text: Str)\n"
            + "  role Boss sla 1h timeout expire\n"
            + "  agent Helper {\n"
            + "    model \"m\" turns 2\n"
            + "    receives Note\n"
            + "    emits Note -> External\n"
            + "    escalates Boss\n"
            + "    \"\"\"\n      line one\n      line two\n    \"\"\"\n"
            + "  }\n"
            + "  actor PayActor[id: Id] {\n"
            + "    state { total: Int = 0 }\n"
            + "    on p: Pay from Client {\n"
            + "      require p.amount >= 0\n"
            + "      total = total + p.amount\n"
            + "    }\n"
            + "  }\n"
            + "  verify PayProof {\n"
            + "    bounds { Id: {\"P1\"} amount: {10} max_mailboxes: 2 max_agent_steps: 0 }\n"
            + "    input Client: Pay -> PayActor\n"
            + "    invariant NonNeg: forall a in PayActor: a.total >= 0\n"
            + "  }\n";
        var spec = AorgParser.Parse(src);
        var certRes = ProofCertifier.Certify(spec);
        Assert.True(certRes.Passed, string.Join("; ", certRes.Failures));
        var cert = certRes.Certificate!;
        var agent = spec.Agents.Single();
        var legacyIr = OrgBundle.ComputeIrSha256(spec with
        {
            Agents = [agent with { Directive = agent.Directive.Replace("\n", "\r\n") }]
        });
        Assert.NotEqual(cert.IrSha256, legacyIr);

        var (key, trust) = NewKey();
        using (key)
        {
            var legacyCert = cert with { IrSha256 = legacyIr };
            var manifest = ProofCertifier.Seal(spec, src, legacyCert, key).ToManifestJson();
            var error = Assert.Throws<OrgBundleIntegrityException>(() =>
                OrgBundle.FromManifestJson(manifest, ProofPolicy.StrictFormal, trust));
            Assert.Contains("ir_sha256 mismatch", error.Message);
            var windows = src.Replace("\n", "\r\n");
            var canonical = ProofCertifier.Seal(AorgParser.Parse(windows), windows, cert, key).ToManifestJson();
            OrgBundle.FromManifestJson(canonical, ProofPolicy.StrictFormal, trust);
        }
    }

    [Fact]
    public void StrictFormal_MinVerifierVersion_EnforcesSemVerOrdering_AndServerOptionsParseIt()
    {
        Assert.True(ProofVerifierVersion.TryParse("0.1.0-preview.5+abc123", out var vPre5));
        Assert.True(ProofVerifierVersion.TryParse("0.1.0-preview.10", out var vPre10));
        Assert.True(ProofVerifierVersion.TryParse("0.1.0", out var vRel));
        Assert.True(ProofVerifierVersion.TryParse("v0.2.0", out var vNext));
        Assert.True(ProofVerifierVersion.TryParse("0.1.0-preview.9999999999", out var vBig9));
        Assert.True(ProofVerifierVersion.TryParse("0.1.0-preview.10000000000", out var vBig10));
        Assert.True(vPre5.CompareTo(vPre10) < 0);
        Assert.True(vPre10.CompareTo(vRel) < 0);
        Assert.True(vRel.CompareTo(vNext) < 0);
        Assert.True(vBig9.CompareTo(vBig10) < 0);
        foreach (var bad in new[] { "not-a-version", "0.1.0-preview.5/old", "01.0.0", "0.1.0-01", "0.1.0+", "0.1.0+a..b", "0.1.0-" })
            Assert.False(ProofVerifierVersion.TryParse(bad, out _), $"Expected '{bad}' to be rejected.");

        var spec = AorgParser.Parse(Spec);
        var baseCert = ProofCertifier.Certify(spec).Certificate!;
        var cert = baseCert with { Verifier = baseCert.Verifier with { Version = "0.1.0-preview.5+deadbeef" } };
        var (key, baseTrust) = NewKey();
        using (key)
        {
            var manifest = ProofCertifier.Seal(spec, Spec, cert, key).ToManifestJson();

            // Equal or older minimum passes; newer minimum rejects.
            OrgBundle.FromManifestJson(manifest, ProofPolicy.StrictFormal, baseTrust with { MinVerifierVersion = "0.1.0-preview.5" });
            OrgBundle.FromManifestJson(manifest, ProofPolicy.StrictFormal, baseTrust with { MinVerifierVersion = "0.1.0-preview.4" });
            var ex = Assert.Throws<OrgBundleIntegrityException>(() =>
                OrgBundle.FromManifestJson(manifest, ProofPolicy.StrictFormal, baseTrust with { MinVerifierVersion = "0.1.0-preview.6" }));
            Assert.Contains("older than minimum required", ex.Message);

            var exRel = Assert.Throws<OrgBundleIntegrityException>(() =>
                OrgBundle.FromManifestJson(manifest, ProofPolicy.StrictFormal, baseTrust with { MinVerifierVersion = "0.1.0" }));
            Assert.Contains("older than minimum required", exRel.Message);
        }

        var opts = AutoOrg.Server.AutoOrgServerOptions.ParseArgs(["--min-verifier-version", "0.2.0", "--no-proof-reverify"]);
        Assert.Equal("0.2.0", opts.ProofMinVerifierVersion);
        Assert.Equal("0.2.0", opts.BuildProofTrust().MinVerifierVersion);
    }

    [Fact]
    public async Task DomainApproximations_RecordedInCertificate_OmittedWhenAbsent_AndSurfacedInBuildAndVerifyBundle()
    {
        // 1. Spec with arithmetic accumulation populates DomainApproximations, survives DSSE sealing/verification,
        //    does not block strict_formal, and is surfaced by both `aorg build` and `aorg verify-bundle`.
        const string cardSrc = """
            org PrepaidCard version "1.0.0"
              msg TopUp(card_id: Id, amount: Int)
              msg Withdraw(card_id: Id, amount: Int)
              actor Card[card_id: Id] {
                state { balance = 0 }
                on t: TopUp from Customer {
                  require t.amount >= 50 && t.amount <= 1000
                  balance = balance + t.amount + 10
                }
                on w: Withdraw from Customer {
                  require w.amount >= 20 && w.amount <= balance
                  balance = balance - w.amount - 2
                }
              }
              verify CardSafety {
                bounds { Id: {"C1"} }
                input Customer: TopUp -> Card
                input Customer: Withdraw -> Card
                for Card {
                  invariant NeverOverdrawn: balance >= 0
                }
              }
            """;

        var cardSpec = AorgParser.Parse(cardSrc);
        var cardCertRes = ProofCertifier.Certify(cardSpec);
        Assert.True(cardCertRes.Passed, string.Join("; ", cardCertRes.Failures));
        var cardCert = cardCertRes.Certificate!;
        Assert.Equal(ProofTiers.StrictFormal, cardCert.Tier);
        Assert.Empty(cardCert.StrictFormalBlockers());
        var cardBounds = Assert.Single(cardCert.Bounds);
        Assert.NotNull(cardBounds.DomainApproximations);
        Assert.Contains(cardBounds.DomainApproximations!, note => note.Contains("msg:TopUp.amount", StringComparison.Ordinal) && note.Contains("flows through arithmetic", StringComparison.Ordinal));
        Assert.DoesNotContain(cardBounds.DomainApproximations!, note => note.StartsWith("Bound: ", StringComparison.Ordinal));
        Assert.DoesNotContain(cardBounds.DomainApproximations!, note => note.StartsWith("AutoDomains disabled:", StringComparison.Ordinal));

        var (key, trust) = NewKey();
        using (key)
        {
            var sealedCard = ProofCertifier.Seal(cardSpec, cardSrc, cardCert, key);
            var manifestJson = sealedCard.ToManifestJson();
            var loaded = OrgBundle.FromManifestJson(manifestJson, ProofPolicy.StrictFormal, trust, out var accepted);
            Assert.NotNull(loaded);
            var signedCert = Assert.IsType<AcceptedProof.Signed>(accepted).Certificate;
            Assert.Equal(cardBounds.DomainApproximations, Assert.Single(signedCert.Bounds).DomainApproximations);

            var manifestNode = JsonNode.Parse(manifestJson)!;
            var approxNode = manifestNode["attestation"]!["certificate"]!["bounds"]![0]!["domainApproximations"]!.AsArray();
            Assert.NotEmpty(approxNode);
        }

        var tmp = Directory.CreateTempSubdirectory("aorg-domain-approx-");
        try
        {
            var specPath = Path.Combine(tmp.FullName, "card.aorg");
            var bundlePath = Path.Combine(tmp.FullName, "card.orgir.json");
            var keyPrefix = Path.Combine(tmp.FullName, "ci");
            await File.WriteAllTextAsync(specPath, cardSrc);

            var (rcKey, _, errKey) = await RunCliAsync(["keygen", "-o", keyPrefix]);
            Assert.True(rcKey == 0, errKey);

            var (rcBuild, outBuild, errBuild) = await RunCliAsync(["build", specPath, "-o", bundlePath, "--sign-key", keyPrefix + ".key.pem", "--strict"]);
            Assert.True(rcBuild == 0, errBuild);
            Assert.Contains("Domain approximation:", outBuild);
            Assert.Contains("msg:TopUp.amount", outBuild);
            Assert.Contains("--refine-domains", outBuild);
            Assert.Contains("aorg prove", outBuild);

            var builtManifest = JsonNode.Parse(await File.ReadAllTextAsync(bundlePath))!;
            Assert.NotEmpty(builtManifest["attestation"]!["certificate"]!["bounds"]![0]!["domainApproximations"]!.AsArray());

            var (rcVerify, outVerify, errVerify) = await RunCliAsync(["verify-bundle", bundlePath, "--trusted-key", keyPrefix + ".pub.pem"]);
            Assert.True(rcVerify == 0, errVerify);
            Assert.Contains("ACCEPTED", outVerify);
            Assert.Contains("Domain approximation:", outVerify);
            Assert.Contains("msg:TopUp.amount", outVerify);
            Assert.Contains("aorg prove", outVerify);
        }
        finally
        {
            tmp.Delete(recursive: true);
        }

        // 2. Spec without domain approximations omits `domainApproximations` (null / absent from JSON),
        //    even when `auto_domains: false` produces an "AutoDomains disabled:" warning.
        var simpleSrc = ProgressSpec.Replace("temporal Finishes: eventually forall j in Job: !j.started || j.done",
            "invariant Safe: forall j in Job: !j.done");
        var simpleSpec = AorgParser.Parse(simpleSrc);
        var simpleCert = ProofCertifier.Certify(simpleSpec).Certificate!;
        Assert.Null(Assert.Single(simpleCert.Bounds).DomainApproximations);
        var simpleJson = ProofCertifier.Seal(simpleSpec, simpleSrc, simpleCert).ToManifestJson();
        Assert.DoesNotContain("domainApproximations", simpleJson, StringComparison.Ordinal);

        var manualSpec = AorgParser.Parse(simpleSrc.Replace("Id: {\"J1\"}", "Id: {\"J1\"} auto_domains: false"));
        var manualCert = ProofCertifier.Certify(manualSpec).Certificate!;
        Assert.Null(Assert.Single(manualCert.Bounds).DomainApproximations);

        // 3. An older certificate JSON without `domainApproximations` still passes StrictFormal.
        var (legacyKey, legacyTrust) = NewKey();
        using (legacyKey)
        {
            var legacyCert = cardCert with { Bounds = [cardBounds with { DomainApproximations = null }] };
            var legacyBundle = ProofCertifier.Seal(cardSpec, cardSrc, legacyCert, legacyKey);
            var legacyJson = legacyBundle.ToManifestJson();
            Assert.DoesNotContain("domainApproximations", legacyJson, StringComparison.Ordinal);
            OrgBundle.FromManifestJson(legacyJson, ProofPolicy.StrictFormal, legacyTrust, out var acceptedLegacy);
            Assert.Null(Assert.Single(Assert.IsType<AcceptedProof.Signed>(acceptedLegacy).Certificate.Bounds).DomainApproximations);
        }
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunCliAsync(string[] args)
    {
        var swOut = new StringWriter();
        var swErr = new StringWriter();
        int code = await AorgCliRunner.RunAsync([.. args, "--no-color"], swOut, swErr);
        return (code, swOut.ToString(), swErr.ToString());
    }
}
