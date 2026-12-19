using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Proof-carrying evidence (checked_formal), soundness advisories, transparency logs and runtime binding.</summary>
public sealed class ProofTrustChainTests
{
    private const string Desk = """
        org CertDesk version "1.0.0" {
          msg Pay(id: Id, amount: Int)
          actor PayActor keyed_by(id: Id) {
            state { total: Int = 0  tags: Set<Str> = {} }
            on p: Pay from Client {
              require p.amount >= 0
              total = total + p.amount
              tags += "paid"
            }
          }
          verify PayProof {
            bounds { Id: {"P1"} amount: {10, 200} MaxMailboxes: {3} MaxAgentSteps: {0} }
            world_emit Client : Pay -> PayActor
            invariant NonNeg: always forall a in PayActor: a.total >= 0
          }
        }
        """;

    // `FiredOnlyWhenArmed` is true but not inductive as stated; the prover needs the lemma `fired implies locked`.
    private const string Machine = """
        org Phases version "1.0.0" {
          msg Go(id: Id)
          msg Fire(id: Id)
          msg Disarm(id: Id)
          actor Machine keyed_by(id: Id) {
            state { armed: Bool = false fired: Bool = false locked: Bool = false }
            on g: Go from Ext { require !armed  armed = true }
            on g: Fire from Ext { require armed && !fired  fired = true  locked = true }
            on g: Disarm from Ext { require !locked  armed = false }
          }
          verify V {
            bounds { Id: {"M1"} MaxWorldInputsPerKey: {3} }
            world_emit Ext : Go -> Machine
            world_emit Ext : Fire -> Machine
            world_emit Ext : Disarm -> Machine
            invariant FiredOnlyWhenArmed: always forall m in Machine: m.fired implies m.armed
          }
        }
        """;

    private const string Latch = """
        org Latch version "1.0.0" {
          msg Close(id: Id, locked: Bool)
          actor Gate keyed_by(id: Id) {
            state { closed: Bool = true }
            on m: Close from Client { require m.locked closed = m.locked }
          }
          verify V {
            bounds { Id: {"G1"} }
            world_emit Client : Close -> Gate
            invariant Safe: always forall g in Gate: g.closed
          }
        }
        """;

    private static (ECDsa Key, ProofVerificationKey Public) NewKey()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key, ProofVerificationKey.FromPem(key.ExportSubjectPublicKeyInfoPem()));
    }

    private static (OrgSpec Spec, ProofCertificate Cert) Certify(string src, string backend = "bfs")
    {
        var spec = AorgParser.Parse(src);
        var result = ProofCertifier.Certify(spec, backend);
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        return (spec, result.Certificate!);
    }

    private static AcceptedProof Admit(OrgBundle bundle, ProofTrustOptions trust)
    {
        var accepted = OrgBundle.FromManifestJson(bundle.ToManifestJson(), ProofPolicy.StrictFormal, trust, out var proof);
        Assert.NotNull(accepted);
        return proof!;
    }

    private static string Reject(OrgBundle bundle, ProofTrustOptions trust)
        => Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(bundle.ToManifestJson(), ProofPolicy.StrictFormal, trust)).Message;

    // ------------------------------------------------------------------ E: proof-carrying evidence

    [SmtSolverFact]
    public void Evidence_IsCheckedFromTheIr_AndYieldsCheckedFormalWithoutWeakeningStrictFormal()
    {
        var (spec, cert) = Certify(Desk, "induction");
        Assert.Equal(ProofTiers.StrictFormal, cert.Tier);
        var evidence = Assert.Single(cert.Evidence!.Obligations);
        Assert.Equal((ProofEvidenceKinds.InductiveStep, "PayActor"), (evidence.Kind, evidence.Subject));
        Assert.Equal(["PayProof.NonNeg"], evidence.Covers);
        Assert.Equal(["sat", "unsat"], evidence.Queries.Select(q => q.Expected));
        Assert.Equal(cert.StrictFormalBlockers(), (cert with { Evidence = null }).StrictFormalBlockers());

        var (key, pub) = NewKey();
        var bundle = ProofCertifier.Seal(spec, Desk, cert, key);
        var trust = new ProofTrustOptions { TrustedKeys = [pub], RequireCheckedEvidence = true }.WithEvidenceChecking();
        var accepted = Admit(bundle, trust);
        Assert.Equal(ProofTiers.CheckedFormal, accepted.Tier);
        Assert.Equal(["PayProof.NonNeg"], accepted.Admission.Evidence!.CheckedClaims);
        Assert.StartsWith("solver", Assert.Single(accepted.Admission.Evidence.Obligations).Mode);

        // Without a checker, or without unbounded proofs, checked_formal fails closed. Plain strict admission is unchanged.
        Assert.Contains("no proof evidence checker", Reject(bundle, trust with { EvidenceChecker = null }));
        Assert.Equal(ProofTiers.StrictFormal, Admit(bundle, new ProofTrustOptions { TrustedKeys = [pub] }).Tier);
        var (bfsSpec, bfsCert) = Certify(Desk);
        Assert.Null(bfsCert.Evidence);
        Assert.Contains("at least one fuzz-validated unbounded proof", Reject(ProofCertifier.Seal(bfsSpec, Desk, bfsCert, key), trust));
    }

    [SmtSolverFact]
    public void Evidence_CarriesLemmas_AndATrustedSignerCannotForgeIt()
    {
        var (spec, cert) = Certify(Machine, "induction");
        var proof = Assert.Single(cert.Properties, p => p.Kind == "inductive_invariant");
        Assert.Equal("ProvedWithLemmas", proof.InductionStatus);
        var evidence = Assert.Single(cert.Evidence!.Obligations);
        Assert.Contains(evidence.Invariants, r => r.Lemma == "forall m in Machine: m.fired implies m.locked");

        var (key, pub) = NewKey();
        var trust = new ProofTrustOptions { TrustedKeys = [pub], RequireCheckedEvidence = true }.WithEvidenceChecking();
        Assert.Equal(ProofTiers.CheckedFormal, Admit(ProofCertifier.Seal(spec, Machine, cert, key), trust).Tier);

        // The trusted key signs each forgery; checking must still reject it.
        var declaredOnly = evidence.Invariants.Where(r => r.Lemma is null).ToList();
        List<ProofInvariantRef> useless = [.. declaredOnly, new ProofInvariantRef { Lemma = "forall m in Machine: m.armed || !m.armed" }];
        var solver = SmtSolverFactAttribute.Info;
        (ProofObligationEvidence Forged, string Why)[] forgeries =
        [
            (evidence with { Invariants = declaredOnly }, "query digests differ"),
            // Digests a forger can recompute: the solver, not the signer, then decides the step.
            (evidence with { Invariants = declaredOnly, Queries = InductionEvidence.ExpectedQueries(spec, "Machine", declaredOnly, solver) }, "expected unsat"),
            (evidence with { Invariants = useless, Queries = InductionEvidence.ExpectedQueries(spec, "Machine", useless, solver) }, "expected unsat"),
            (evidence with { Queries = [evidence.Queries[0], evidence.Queries[1] with { Sha256 = new string('0', 64) }] }, "query digests differ"),
            (evidence with { Covers = ["V.Missing"] }, "not a member"),
            (evidence with { Invariants = [new ProofInvariantRef { Lemma = "forall m in Machine: !m.fired" }] }, "not a member"),
            (evidence with { Invariants = [.. evidence.Invariants, new ProofInvariantRef { Lemma = "forall m in Machine: m.armed" }] }, "does not hold in the initial state"),
            (evidence with { Kind = "translation_validation" }, "unsupported evidence kind"),
        ];
        foreach (var (forged, why) in forgeries)
        {
            var bad = cert with { Evidence = cert.Evidence with { Obligations = [forged] } };
            var message = Reject(ProofCertifier.Seal(spec, Machine, bad, key), trust);
            Assert.Contains("checked_formal requires checked evidence for: V.FiredOnlyWhenArmed", message);
            Assert.Contains(why, message);
        }
    }

    [SmtSolverFact]
    public void Evidence_CoversMatchEveryIrInvariantWithTheReportedKey_SoDottedNamesCannotAlias()
    {
        // `A` + `B.c` and `A.B` + `c` both report as `A.B.c`; only the first is inductive on its own.
        var spec = AorgParser.Parse(Machine);
        var block = spec.Verifications[0];
        var safe = block.Invariants[0];
        var inductive = safe with { Name = "B.c", Predicate = AorgParser.ParseExpression("m.fired implies m.locked") };
        spec = spec with { Verifications = [block with { Name = "A", Invariants = [inductive] }, block with { Name = "A.B", Invariants = [safe with { Name = "c" }] }] };
        List<ProofInvariantRef> set = [new() { Verify = "A", Name = "B.c" }];
        var obligation = new ProofObligationEvidence(ProofEvidenceKinds.InductiveStep, "Machine", ["A.B.c"], set,
            InductionEvidence.ExpectedQueries(spec, "Machine", set, SmtSolverFactAttribute.Info));
        var cert = Certify(Machine).Cert with { Evidence = new ProofEvidence(ProofEvidence.FormatV1, InductionEvidence.Encoder, [obligation]) };
        var check = Assert.Single(InductionEvidence.Check(spec, cert, SmtSolverFactAttribute.Info));
        Assert.False(check.Checked);
        Assert.Contains("not a member", check.Detail);
    }

    [AletheFact]
    public void AletheEvidence_IsCheckedByCarcara_WithoutTrustingTheSolverForTheStep()
    {
        // cvc5 emits flat Alethe proofs only for some encodings (no constant arrays, no subproofs); otherwise the
        // evidence stays solver-replayable. This spec is one cvc5 handles.
        var spec = AorgParser.Parse(Latch);
        var result = ProofCertifier.Certify(spec, "induction", aletheEvidence: true);
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var cert = result.Certificate!;
        var evidence = Assert.Single(cert.Evidence!.Obligations);
        var proof = evidence.Queries.Single(q => q.Expected == "unsat").Proof!;
        Assert.Equal("alethe", proof.Format);

        var (key, pub) = NewKey();
        var trust = new ProofTrustOptions { TrustedKeys = [pub], RequireCheckedEvidence = true }.WithEvidenceChecking();
        var accepted = Admit(ProofCertifier.Seal(spec, Latch, cert, key), trust);
        Assert.Equal("alethe (carcara)", Assert.Single(accepted.Admission.Evidence!.Obligations).Mode);

        // A truncated proof with a matching digest is rejected by Carcara, not by the signer.
        var text = proof.Text[..(proof.Text.LastIndexOf("(step", StringComparison.Ordinal))];
        var forged = proof with { Text = text, Sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))) };
        var bad = cert with { Evidence = cert.Evidence with { Obligations = [evidence with
            { Queries = [evidence.Queries[0], evidence.Queries[1] with { Proof = forged }] }] } };
        Assert.Contains("checked_formal requires checked evidence", Reject(ProofCertifier.Seal(spec, Latch, bad, key), trust));
    }

    // ------------------------------------------------------------------ F1: advisories

    private static ProofAdvisoryList Advisories(params ProofAdvisory[] items) => new(ProofAdvisoryList.SchemaV1, items);

    [Fact]
    public void Advisories_RejectAffectedVerifierBuilds_ForSignedAndReverifiedCertificates()
    {
        var (spec, cert) = Certify(Desk);
        var (key, pub) = NewKey();
        var bundle = ProofCertifier.Seal(spec, Desk, cert, key);
        var version = cert.Verifier.Version;
        var hit = new ProofAdvisory("AORG-TEST-1", "unsound reduction") { Versions = [new ProofVersionRange { Introduced = "0.0.0" }] };
        var trust = new ProofTrustOptions { TrustedKeys = [pub], Advisories = Advisories(hit) };

        var message = Reject(bundle, trust);
        Assert.Contains("signed certificate: verifier aorg-verify/" + version + " is affected by soundness advisory AORG-TEST-1", message);
        Assert.Contains("re-verification: verifier", Reject(bundle, trust.WithReverification()));

        // Features narrow an advisory to certificates that use them; ranges and hashes select builds.
        Assert.Equal(1, Admit(bundle, trust with { Advisories = Advisories(hit with { Features = ["engine:induction"] }) }).Admission.AdvisoriesChecked);
        Assert.NotNull(Admit(bundle, trust with { Advisories = Advisories(hit with { Versions = [new ProofVersionRange { Fixed = "0.0.1" }] }) }));
        if (cert.Verifier.AssemblySha256 is { } sha)
            Assert.Contains("AORG-TEST-2", Reject(bundle, trust with { Advisories = Advisories(new ProofAdvisory("AORG-TEST-2", "bad build") { AssemblySha256 = [sha] }) }));
        Assert.Contains("AORG-TEST-1", Reject(ProofCertifier.Seal(spec, Desk, cert with { Verifier = cert.Verifier with { Version = "nightly" } }, key),
            trust with { Advisories = Advisories(hit with { Versions = [new ProofVersionRange { Fixed = "0.0.1" }] }) }));
    }

    [Fact]
    public void Advisories_LoadOnlyFromASignedEnvelopeOrAPinnedFile()
    {
        var dir = Directory.CreateTempSubdirectory("aorg-advisories-");
        try
        {
            var list = Advisories(new ProofAdvisory("AORG-TEST-3", "x") { Versions = [new ProofVersionRange { LastAffected = "0.1.0" }] });
            var (key, pub) = NewKey();
            var (_, other) = NewKey();
            var signed = Path.Combine(dir.FullName, "signed.json");
            File.WriteAllText(signed, JsonSerializer.Serialize(list.Sign(key), ProofSigning.JsonOptions));
            Assert.Equal("AORG-TEST-3", Assert.Single(ProofAdvisoryList.Load(signed, [pub]).Advisories).Id);
            Assert.Throws<InvalidDataException>(() => ProofAdvisoryList.Load(signed, [other]));

            var plain = Path.Combine(dir.FullName, "plain.json");
            File.WriteAllText(plain, JsonSerializer.Serialize(list, ProofSigning.JsonOptions));
            var pin = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(plain)));
            Assert.Single(ProofAdvisoryList.Load(plain, null, pin).Advisories);
            Assert.Throws<InvalidDataException>(() => ProofAdvisoryList.Load(plain, null, new string('a', 64)));
            Assert.Throws<InvalidDataException>(() => ProofAdvisoryList.Load(plain, [pub]));

            File.WriteAllText(plain, """{"schema":"https://auto-org.dev/proof-advisories/v1","advisories":[{"id":"A","summary":"no selector"}]}""");
            Assert.Throws<InvalidDataException>(() => ProofAdvisoryList.Load(plain));
        }
        finally { dir.Delete(recursive: true); }
    }

    // ------------------------------------------------------------------ F2: transparency

    [Fact]
    public void MerkleInclusionProofs_VerifyForEveryLeafOfEveryTreeSize_AndRejectTampering()
    {
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", Convert.ToHexStringLower(ProofTransparency.RootHash([])));
        for (int size = 1; size <= 17; size++)
        {
            var leaves = Enumerable.Range(0, size).Select(i => ProofTransparency.LeafHash([(byte)i])).ToList();
            var root = ProofTransparency.RootHash(leaves);
            for (int i = 0; i < size; i++)
            {
                var path = ProofTransparency.InclusionPath(leaves, i);
                Assert.True(ProofTransparency.VerifyInclusion(i, size, leaves[i], path, root), $"{i}/{size}");
                Assert.False(ProofTransparency.VerifyInclusion(size, size, leaves[i], path, root));
                if (size > 1) Assert.False(ProofTransparency.VerifyInclusion(i, size, leaves[(i + 1) % size], path, root));
                if (path.Count > 0)
                    Assert.False(ProofTransparency.VerifyInclusion(i, size, leaves[i], [.. path.Skip(1)], root));
            }
        }
    }

    [Fact]
    public void Transparency_IsVerifiedOfflineAgainstATrustedLogKey()
    {
        var dir = Directory.CreateTempSubdirectory("aorg-tlog-");
        try
        {
            var (spec, cert) = Certify(Desk);
            var (key, pub) = NewKey();
            var log = LocalTransparencyLog.Init(dir.FullName, "aorg-test-log");
            var logKey = ProofVerificationKey.FromPem(log.PublicKeyPem);
            var sealedBundle = ProofCertifier.Seal(spec, Desk, cert, key);
            // Other certificates in the log change the tree; each entry proves inclusion against its own checkpoint.
            for (int i = 0; i < 3; i++) log.Append(ProofCertifier.Seal(spec, Desk, cert with { IssuedAt = $"t{i}" }, key).Attestation!.Envelope!);
            var entry = log.Append(sealedBundle.Attestation!.Envelope!);
            var logged = sealedBundle with { Attestation = sealedBundle.Attestation with { Transparency = entry } };
            var trust = new ProofTrustOptions { TrustedKeys = [pub], TransparencyLogKeys = [logKey], RequireTransparency = true };

            var accepted = Admit(logged, trust);
            Assert.Equal((3L, 4L, "aorg-test-log"), (accepted.Admission.Transparency!.LogIndex, accepted.Admission.Transparency.TreeSize, accepted.Admission.Transparency.Origin));
            Assert.Contains("transparency log: no transparency-log entry", Reject(sealedBundle, trust));
            Assert.Contains("not a trusted transparency log", Reject(logged, trust with { TransparencyLogKeys = [pub] }));

            var malformed = entry with { Body = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"kind":1}""")) };
            Assert.Contains("not a dsse entry", Reject(logged with { Attestation = logged.Attestation with { Transparency = malformed } }, trust));

            // An entry for another certificate, a forged path, or an unsigned checkpoint is rejected.
            var other = log.Append(ProofCertifier.Seal(spec, Desk, cert with { IssuedAt = "other" }, key).Attestation!.Envelope!);
            Assert.Contains("does not record this certificate", Reject(logged with { Attestation = logged.Attestation with { Transparency = other } }, trust));
            var forgedPath = entry with { InclusionProof = entry.InclusionProof with { Hashes = [.. entry.InclusionProof.Hashes.Reverse()] } };
            Assert.Contains("does not reach", Reject(logged with { Attestation = logged.Attestation with { Transparency = forgedPath } }, trust));
            var checkpoint = entry.InclusionProof.Checkpoint;
            var resigned = entry with { InclusionProof = entry.InclusionProof with { Checkpoint = checkpoint[..checkpoint.IndexOf("\n\n", StringComparison.Ordinal)] + "\n\n\u2014 x AAAAAAAA\n" } };
            Assert.Contains("checkpoint is not signed", Reject(logged with { Attestation = logged.Attestation with { Transparency = resigned } }, trust));

            // Optional by default: an unlogged signature is accepted unless the log is required.
            Assert.Null(Admit(sealedBundle, trust with { RequireTransparency = false }).Admission.Transparency);
        }
        finally { dir.Delete(recursive: true); }
    }

    // ------------------------------------------------------------------ F3: runtime binding

    [Fact]
    public void RuntimeConformance_ReplaysGoldenVectorsOnTheExecutingKernel()
    {
        var (spec, cert) = Certify(Desk);
        var runtime = cert.Runtime!;
        var vector = Assert.Single(runtime.Vectors);
        Assert.Equal("committed", vector.GetProperty("expectedOutcome").GetString());
        Assert.Equal(40, vector.GetProperty("expectedFields").GetProperty("total").GetInt32());
        Assert.Equal("[\"paid\"]", vector.GetProperty("expectedFields").GetProperty("tags").GetRawText());

        var (key, pub) = NewKey();
        var trust = new ProofTrustOptions { TrustedKeys = [pub], RequireRuntimeConformance = true };
        Assert.Equal(1, Admit(ProofCertifier.Seal(spec, Desk, cert, key), trust).Admission.RuntimeVectorsMatched);

        // A kernel that computes a different state (simulated by a verifier whose vectors disagree) is rejected.
        var node = JsonNode.Parse(vector.GetRawText())!;
        node["expectedFields"]!["total"] = 41;
        var diverged = JsonDocument.Parse(node.ToJsonString()).RootElement.Clone();
        var drifted = runtime with { Vectors = [diverged], VectorsSha256 = KernelConformance.Digest([diverged]) };
        Assert.Contains("kernel diverges on vector 'PayActor_on_Pay'", Reject(ProofCertifier.Seal(spec, Desk, cert with { Runtime = drifted }, key), trust));
        Assert.Contains("do not match their digest", Reject(ProofCertifier.Seal(spec, Desk, cert with { Runtime = runtime with { Vectors = [diverged] } }, key), trust));
        Assert.Contains("no runtime conformance binding", Reject(ProofCertifier.Seal(spec, Desk, cert with { Runtime = null }, key), trust));
        var empty = runtime with { Vectors = [], VectorsSha256 = KernelConformance.Digest([]) };
        Assert.Contains("no conformance vector for handler(s) PayActor.Pay", Reject(ProofCertifier.Seal(spec, Desk, cert with { Runtime = empty }, key), trust));

        // Integer inputs stay Int32 on replay, so checked overflow reaches the kernel exactly as in execution.
        var nearMax = AorgParser.Parse(Desk.Replace("total: Int = 0", "total: Int = 2147483640"));
        Assert.NotEqual("committed", Assert.Single(KernelConformance.Run(nearMax, runtime.Vectors)).GetProperty("expectedOutcome").GetString());
        // Reverification derives the vectors from the executing kernel itself.
        Assert.NotNull(Admit(ProofCertifier.Seal(spec, Desk, cert with { Runtime = null }), (trust with { TrustedKeys = [] }).WithReverification()));
    }

    [Fact]
    public void SharedPythonFixture_ClearsTheTrustChainInDotNet_AndServerFlagsTightenTrust()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx"))) dir = dir.Parent;
        var fixtures = Path.Combine(dir!.FullName, "src/python/autoorg-core/tests/fixtures");
        var trust = new ProofTrustOptions
        {
            TrustedKeys = [ProofVerificationKey.FromFile(Path.Combine(fixtures, "trust-desk.pub.pem"))],
            TransparencyLogKeys = [ProofVerificationKey.FromFile(Path.Combine(fixtures, "trust-desk.tlog.pub.pem"))],
            RequireTransparency = true,
            RequireRuntimeConformance = true
        };
        OrgBundle.FromManifestJson(File.ReadAllText(Path.Combine(fixtures, "trust-desk.signed.orgir.json")), ProofPolicy.StrictFormal, trust, out var accepted);
        Assert.Equal(1, accepted!.Admission.RuntimeVectorsMatched);
        Assert.Equal(0, accepted.Admission.Transparency!.LogIndex);

        var opts = AutoOrg.Server.AutoOrgServerOptions.ParseArgs(["--tlog-key", Path.Combine(fixtures, "trust-desk.tlog.pub.pem"),
            "--require-tlog", "--require-runtime-conformance", "--require-checked-evidence", "--no-proof-reverify"]);
        var built = opts.BuildProofTrust();
        Assert.True(built is { RequireTransparency: true, RequireRuntimeConformance: true, RequireCheckedEvidence: true, EvidenceChecker: not null });
        Assert.Single(built.TransparencyLogKeys);
    }

    // ------------------------------------------------------------------ CLI

    [Fact]
    public async Task Cli_BuildsLogsAndAdmitsWithAdvisoriesTransparencyAndRuntimeBinding()
    {
        var dir = Directory.CreateTempSubdirectory("aorg-trustchain-");
        try
        {
            var spec = Path.Combine(dir.FullName, "desk.aorg");
            var bundle = Path.Combine(dir.FullName, "desk.orgir.json");
            var keys = Path.Combine(dir.FullName, "ci");
            var log = Path.Combine(dir.FullName, "tlog");
            await File.WriteAllTextAsync(spec, Desk);
            Assert.Equal(0, (await RunCliAsync(["keygen", "-o", keys])).Code);
            var init = await RunCliAsync(["tlog", "init", log]);
            Assert.True(init.Code == 0, init.Stderr);
            var build = await RunCliAsync(["build", spec, "-o", bundle, "--sign-key", keys + ".key.pem", "--tlog", log]);
            Assert.True(build.Code == 0, build.Stderr);
            Assert.Contains("transparency   : log index 0", build.Stdout);

            string[] admit = ["verify-bundle", bundle, "--trusted-key", keys + ".pub.pem", "--tlog-key", Path.Combine(log, "log.pub.pem"),
                "--require-tlog", "--require-runtime-conformance"];
            var ok = await RunCliAsync(admit);
            Assert.True(ok.Code == 0, ok.Stderr);
            Assert.Contains("transparency log: entry 0 of 1", ok.Stdout);
            Assert.Contains("runtime conformance: 1/1 golden vector(s) reproduced", ok.Stdout);

            var advisories = Path.Combine(dir.FullName, "advisories.json");
            await File.WriteAllTextAsync(advisories, JsonSerializer.Serialize(
                Advisories(new ProofAdvisory("AORG-CLI-1", "test") { Versions = [new ProofVersionRange { Introduced = "0.0.0" }] }), ProofSigning.JsonOptions));
            var revoked = await RunCliAsync([.. admit, "--advisories", advisories]);
            Assert.Equal(1, revoked.Code);
            Assert.Contains("AORG-CLI-1", revoked.Stderr);

            var unlogged = Path.Combine(dir.FullName, "unlogged.orgir.json");
            Assert.Equal(0, (await RunCliAsync(["build", spec, "-o", unlogged, "--sign-key", keys + ".key.pem"])).Code);
            Assert.Equal(1, (await RunCliAsync(["verify-bundle", unlogged, .. admit.Skip(2)])).Code);
            Assert.Equal(0, (await RunCliAsync(["tlog", "append", unlogged, "--log", log])).Code);
            var appended = await RunCliAsync(["verify-bundle", unlogged, .. admit.Skip(2)]);
            Assert.True(appended.Code == 0, appended.Stderr);
            Assert.Contains("entry 1 of 2", appended.Stdout);
        }
        finally { dir.Delete(recursive: true); }
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunCliAsync(string[] args)
    {
        var swOut = new StringWriter();
        var swErr = new StringWriter();
        int code = await AorgCliRunner.RunAsync([.. args, "--no-color"], swOut, swErr);
        return (code, swOut.ToString(), swErr.ToString());
    }
}
