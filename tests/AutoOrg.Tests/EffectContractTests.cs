using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public sealed class EffectContractTests
{
    private static string Desk => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "examples", "SimpleSupportDesk", "desk.aorg"));
    private static string Mixed => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "tests", "fixtures", "bundles", "mixed-effects-progress.aorg"));

    [Fact]
    public void MixedEvidenceSeparatesCommittedRecordsFromDistinctKeysAndTuples()
    {
        var source = Mixed;
        var spec = AorgParser.Parse(source);
        var verify = spec.Verifications.Single();
        var report = OrgModelChecker.Verify(spec, verify, failOnVacuity: true);
        Assert.True(report.Passed, report.ViolatedProperty);
        Assert.Equal(2, report.Coverage!.EffectTriggers!["Matches"]);
        Assert.Equal(1, report.Coverage.TriggerCounts["Resolves"]);
        Assert.Equal(2, report.Coverage.TriggerCounts["Order"]);
        Assert.False(report.Coverage.TriggerCounts.ContainsKey("Matches"));
        Assert.False(report.Coverage.EffectTriggers.ContainsKey("Resolves"));
        var cert = Assert.IsType<ProofCertificate>(ProofCertifier.Certify(spec).Certificate);
        Assert.Equal(4, cert.Coverage.PropertiesProved);
        Assert.Equal(4, ProofAttestation.FromCertificate(cert).PropertiesProved.Count);
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var trust = new ProofTrustOptions { TrustedKeys = [ProofVerificationKey.FromPem(key.ExportSubjectPublicKeyInfoPem())] };
        OrgBundle Admit(ProofCertificate evidence) => OrgBundle.FromManifestJson(
            ProofCertifier.Seal(spec, source, evidence, key).ToManifestJson(), ProofPolicy.StrictFormal, trust);
        var accepted = Admit(cert);
        Assert.Equal(verify.EffectList.Count, accepted.Spec.Verifications.Single().EffectList.Count);
        var missingEffects = cert with { Bounds = [cert.Bounds.Single() with { EffectTriggers = null }] };
        var missingProgress = cert with
        {
            Properties = cert.Properties.Select(p => p.Kind == "response" ? p with { TriggerCount = null } : p).ToList()
        };
        Assert.Contains("missing bounded effect proof", Assert.Throws<OrgBundleIntegrityException>(() => Admit(missingEffects)).Message);
        Assert.Contains("missing trigger count", Assert.Throws<OrgBundleIntegrityException>(() => Admit(missingProgress)).Message);
    }

    [Theory]
    [InlineData("call Bank.pay(id, m.amount)", "call Bank.pay(id, 0)", "Matches", "EffectViolation")]
    [InlineData("paid = true", "paid = false", "Resolves", "TemporalDeadline")]
    [InlineData("emit Paid(id, m.amount)", "emit Paid(id, 0)", "Order", "TemporalPrecedence")]
    public void MixedCounterexampleOnlyRefutesTheFailingClaim(string before, string after, string name, string kind)
    {
        var spec = AorgParser.Parse(Mixed.Replace(before, after));
        var verify = spec.Verifications.Single();
        var report = OrgModelChecker.Verify(spec, verify);
        Assert.Equal((name, kind), (report.ViolatedProperty, report.FailureKind));
        Assert.Equal(name, OrgModelChecker.ExplainViolation(spec, verify, report)!.Property);
        Assert.All(ProofCertifier.BoundedResults(verify, report),
            p => Assert.Equal(p.Name == name ? "violated" : "skipped", p.Result));
        Assert.Null(ProofCertifier.Certify(spec).Certificate);
    }

    [Theory]
    [InlineData("temporal Resolves:", "temporal Matches:")]
    [InlineData("temporal Order:", "temporal Once:")]
    public void EffectsAndMonitorsShareANameScope(string before, string after)
    {
        var spec = AorgParser.Parse(Mixed.Replace(before, after));
        Assert.Contains(ProofReferenceBinder.Analyze(spec), e => e.Diagnostic.Code == "AORG031" && e.Diagnostic.Message.Contains("duplicate"));
        Assert.Null(ProofCertifier.Certify(spec).Certificate);
    }

    private const string Source = """
        org Payments {
          msg Start(id: Id, amount: Int)
          tool Pay {
            effect: external_irreversible
            op send(id: Id, amount: Int) -> Str
            op cancel(id: Id) -> Str
          }
          actor Gate keyed_by(id: Id) {
            state { total: Int = 0 }
            on m: Start from Client {
              call Pay.send(id, m.amount)
              total = m.amount
            }
          }
          verify V {
            bounds { Id: {"A"} amount: {40} MaxWorldInputsPerKey: {1} }
            world_emit Client : Start -> Gate
            effect Matches: always on Pay.send(id, amount) from Gate: amount == state.total
            effect Once: at_most_once on Pay.send(id, amount) from Gate by id
          }
        }
        """;

    [Fact]
    public void AssuranceNeedsEveryIrreversibleOperationAndPositiveBoundedTriggers()
    {
        var src = Source.Replace("verify V", "assurance P { require protected irreversible_effects } verify V");
        var uncovered = ProofCertifier.Certify(AorgParser.Parse(src.Replace("total = m.amount",
            "if m.amount < 0 { call Pay.cancel(id) } total = m.amount")));
        Assert.Contains(uncovered.Failures, f => f.Contains("Pay.cancel"));
        var spec = AorgParser.Parse(src.Replace("op cancel(id: Id) -> Str", ""));
        var result = ProofCertifier.Certify(spec);
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var cert = result.Certificate!;
        Assert.All(cert.Properties, p => Assert.False(p.IsUnbounded));
        var block = cert.Bounds.Single();
        var missing = cert with { Bounds = [block with { EffectTriggers = new Dictionary<string, int> { ["Once"] = 1 } }] };
        Assert.Contains(AssurancePolicy.Blockers(spec, missing), b => b.Contains("V.Matches"));
        Assert.NotEmpty(AssurancePolicy.Blockers(spec, cert with { Bounds = [block with { UnprotectedOperations = null }] }));
    }

    [Theory]
    [InlineData(true, "approved_by(Manager, ticket_id, amount_usd)")]
    [InlineData(false, "approved_by(Manager, ticket_id, amount_usd)")]
    [InlineData(false, "true || approved_by(Manager, ticket_id, amount_usd)")]
    [InlineData(false, "!(false || !approved_by(Manager, ticket_id, amount_usd))")]
    public void AssuranceRejectsUnboundedApprovalHistoryEvenAlongsideBfs(bool validated, string guard)
    {
        var source = Desk.Replace("verify SupportGuarantees", "assurance P { require protected irreversible_effects } verify SupportGuarantees")
            .Replace("approved_by(Manager, ticket_id, amount_usd)", $"({guard})");
        var spec = AorgParser.Parse(source);
        var baseline = ProofCertifier.Certify(spec);
        Assert.True(baseline.Passed, string.Join("; ", baseline.Failures));
        var cert = baseline.Certificate!;
        var approval = cert.Properties.Single(p => p.Name == "RefundRequiresApproval");
        var impossible = cert with
        {
            Engines = [.. cert.Engines, new("induction", true, true, true, false, 0, 0, 0, 0, "")],
            Properties = [.. cert.Properties, approval with { Engine = "induction", Scope = ProofScopes.Unbounded,
                FuzzValidated = validated, InductionStatus = "Proved" }]
        };
        Assert.Contains(OrgBundle.Build(spec, source).CertificateBindingErrors(impossible), b => b.Contains("approval history"));
    }

    [Theory]
    [InlineData("effect Matches:", "effect Once:")]
    [InlineData("verify V {", "verify V {} verify V {")]
    [InlineData("from Gate:", "from Typo:")]
    [InlineData("Pay.send(id, amount)", "Pay.sned(id, amount)")]
    [InlineData("Pay.send(id, amount)", "Pay.send(amount, id)")]
    [InlineData("by id", "by amount")]
    [InlineData("by id", "by typo")]
    [InlineData("external_irreversible", "read_only")]
    [InlineData("amount == state.total", "true || amount == state.totla")]
    [InlineData("amount == state.total", "true || approved_by(Nobody, id, amount)")]
    [InlineData("amount == state.total", "amount == bad")]
    [InlineData("verify V {", "actor Other keyed_by(id: Id) { on m: Start from Client { if false { call Pay.send(id, 1) } } } verify V {")]
    public void BadEffectsNeverReachExploration(string before, string after)
    {
        var spec = AorgParser.Parse(Source.Replace(before, after));
        Assert.Contains(StaticAnalyzer.Analyze(spec), d => d.Code == "AORG030" && d.Location is not null);
        Assert.Equal("InvalidProofReference", OrgModelChecker.Verify(spec, spec.Verifications.Last()).FailureKind);
        Assert.Null(ProofCertifier.Certify(spec).Certificate);
    }

    [Fact]
    public void EffectEvidenceIsScopedBoundedAndBoundToTheLaw()
    {
        var spec = AorgParser.Parse(Source);
        var cert = Assert.IsType<ProofCertificate>(ProofCertifier.Certify(spec).Certificate);
        Assert.Equal(ProofTiers.StrictFormal, cert.Tier);
        Assert.Equal(2, cert.Coverage.PropertiesProved);
        Assert.All(cert.Properties, p => { Assert.Equal("effect", p.Kind); Assert.False(p.IsUnbounded); });
        Assert.True(cert.Bounds.Single().EffectTriggers!["Matches"] > 0);
        Assert.Equal(["Pay.cancel"], cert.Bounds.Single().UnprotectedOperations);
        var bundle = ProofCertifier.Seal(spec, Source, cert);
        var loaded = OrgBundle.FromManifestJson(bundle.ToManifestJson(), ProofPolicy.StrictFormal, ProofTrustOptions.None.WithReverification());
        Assert.Equal(2, loaded.Spec.Verifications.Single().EffectList.Count);
        Assert.Contains(bundle.CertificateBindingErrors(cert with { Properties = [] }), e => e.Contains("V.Once"));
        Assert.Contains(bundle.CertificateBindingErrors(cert with { Bounds = [] }), e => e.Contains("V.Once"));
        var changed = AorgParser.Parse(Source.Replace("amount == state.total", "amount <= state.total"));
        Assert.NotEqual(cert.LawSha256, OrgBundle.ComputeHashes(changed).LawSha256);
        Assert.NotEqual(cert.AbstractionSha256, OrgBundle.ComputeAbstractionSha256(changed));
        Assert.NotEqual(cert.IrSha256, OrgBundle.ComputeIrSha256(changed));

        var idle = AorgParser.Parse(Source.Replace("world_emit Client : Start -> Gate", ""));
        var empty = Assert.IsType<ProofCertificate>(ProofCertifier.Certify(idle).Certificate);
        Assert.Equal(ProofTiers.DevBfs, empty.Tier);
        Assert.Contains("V.Once", empty.Coverage.VacuousProperties);
        foreach (var backend in new[] { "tlc", "apalache", "z3" })
            Assert.False(ProofCertifier.Certify(spec, backend).Passed);
        Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlcConfig(spec, spec.Verifications.Single()));
        Assert.Empty(TlaEmitter.EmitPreview(spec));
    }

    [Fact]
    public void DomainImportCannotDiscardEffectContracts()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "payments.aorg"), Source);
            var parent = Path.Combine(dir.FullName, "parent.aorg");
            File.WriteAllText(parent, """org Parent { domain Payments from "./payments.aorg" {} }""");
            Assert.Contains("cannot import effect contracts", Assert.Throws<FormatException>(() => AorgParser.ParseFile(parent)).Message);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void RemovingTheStateUpdateIsKilledByTheEffectAlone()
    {
        var report = MutationTester.Run(AorgParser.Parse(Source), new MutationOptions(
            Operators: new HashSet<string> { SpecMutator.DropAssign }));
        Assert.True(report.BaselinePassed, report.BaselineFailure);
        var kill = Assert.Single(report.Outcomes);
        Assert.Equal("killed", kill.Status);
        Assert.Equal("V.Matches", kill.KilledBy);
        Assert.Contains("EffectViolation", kill.Detail);
    }

    [Fact]
    public void EffectEvaluationErrorsCannotEarnMutationKills()
    {
        var spec = AorgParser.Parse(Source.Replace("total: Int = 0", "total: Int = 2147483647")
            .Replace("amount == state.total", "state.total + 1 > 0")
            .Replace("bounds {", "bounds { AutoDomains: {false}"));
        var report = MutationTester.Run(spec, new MutationOptions(Operators: new HashSet<string> { SpecMutator.DropAssign }));
        Assert.True(report.BaselinePassed, report.BaselineFailure);
        Assert.Equal("inconclusive", Assert.Single(report.Outcomes).Status);
        Assert.Null(report.Score);
    }

    [Fact]
    public void IndexedEffectEvidenceDoesNotProveOtherPropertiesOnEarlyExit()
    {
        var spec = AorgParser.Parse(Source.Replace("Pay.send(id, m.amount)", "Pay.send(\"B\", m.amount)"));
        var verify = spec.Verifications.Single();
        var failed = OrgModelChecker.Verify(spec, verify);
        Assert.Equal(1, failed.ViolatedPropertyIndex);
        Assert.Equal("Once", OrgModelChecker.ExplainViolation(spec, verify, failed)!.Property);
        Assert.Collection(ProofCertifier.BoundedResults(verify, failed),
            p => Assert.Equal(("Matches", "skipped"), (p.Name, p.Result)),
            p => Assert.Equal(("Once", "violated"), (p.Name, p.Result)));
        var truncated = OrgModelChecker.Verify(spec, verify, maxStates: 1);
        Assert.All(ProofCertifier.BoundedResults(verify, truncated), p => Assert.Equal("skipped", p.Result));
    }

    [Theory]
    [InlineData("ticket_id, d.refund_usd)", "ticket_id, 250)", "RefundRequiresApproval")]
    [InlineData("ticket_id, d.refund_usd)", "ticket_id, 41)", "RefundMatchesRecord")]
    [InlineData("ticket_id, d.refund_usd)", "\"different\", d.refund_usd)", "OneRefundPerTicket")]
    [InlineData("ticket_id, d.refund_usd)", "ticket_id, d.refund_usd) call PaymentApi.issue_refund(ticket_id, d.refund_usd)", "OneRefundPerTicket")]
    [InlineData("ticket_id, pending_usd)", "ticket_id, 251)", "RefundRequiresApproval")]
    [InlineData("ticket_id, pending_usd)", "ticket_id, 40)", "RefundMatchesRecord")]
    [InlineData("ticket_id, pending_usd)", "\"different\", pending_usd)", "RefundRequiresApproval")]
    [InlineData("ticket_id, pending_usd)", "ticket_id, pending_usd) call PaymentApi.issue_refund(ticket_id, pending_usd)", "OneRefundPerTicket")]
    public async Task DeskCliRejectsOutboxOnlyMutations(string before, string after, string property)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.aorg");
        try
        {
            await File.WriteAllTextAsync(path, Desk.Replace("call PaymentApi.issue_refund(" + before, "call PaymentApi.issue_refund(" + after));
            var output = new StringWriter();
            Assert.Equal(1, await AorgCliRunner.RunAsync(["verify", path, "--no-color"], output, output));
            Assert.Contains("EffectViolation", output.ToString());
            Assert.Contains(property, output.ToString());
            Assert.Contains("PaymentApi.issue_refund", output.ToString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DuplicateIntentIsNotAnIdempotencyKeyCollision()
    {
        const string call = "call Pay.send(id, m.amount)";
        var spec = AorgParser.Parse(Source.Replace(call, $"{call} {call}"));
        var actor = spec.Actors.Single();
        var state = ActorInstanceState.CreateInitial(actor);
        var env = new OrgEnvelope("one", "c", "Client", "Gate", "Start",
            new Dictionary<string, object?> { ["id"] = "A", ["amount"] = 40 });
        StepOutcome Run(OrgSpec law) => new OrgStepKernel(law).BeginTurn(actor, "A", state, env).Advance();
        var unguarded = Assert.IsType<Committed>(Run(spec with { Verifications = [] }));
        Assert.Equal(2, unguarded.Outbox.OfType<InvokeIrreversibleToolOutbox>().Select(c => c.IdempotencyKey).Distinct().Count());
        Assert.Equal("Once", Assert.IsType<ContractViolation>(Run(spec)).EffectName);
        Assert.Empty(state.EffectLedger);
        Assert.Empty(state.ProcessedEnvelopeIds);
        Assert.Equal(0, state.Fields["total"]);
    }

    [Fact]
    public void ApprovalReferenceMustCoverEveryArgumentEvenInDeadCode()
    {
        foreach (var clause in new[] { "Manager", "Manger, ticket_id, amount_usd", "Manager, amount_usd, ticket_id", "Manager, ticket_id, 40" })
        {
            var spec = AorgParser.Parse(Desk.Replace("approved_by(Manager, ticket_id, amount_usd)", $"true || approved_by({clause})"));
            Assert.Contains(ProofReferenceBinder.Analyze(spec), e => e.Diagnostic.Code == "AORG030" && e.Diagnostic.Message.Contains("approved_by"));
        }
    }

    [ExternalZ3Fact]
    public async Task SignedDeskReportsActualBoundedEvidenceAndRefusesApprovalInduction()
    {
        var dir = Directory.CreateTempSubdirectory("aorg-desk-effects-");
        var output = new StringWriter();
        async Task<int> Run(params string[] args)
        {
            output.GetStringBuilder().Clear();
            return await AorgCliRunner.RunAsync([.. args, "--no-color"], output, output);
        }
        try
        {
            var path = Path.Combine(dir.FullName, "desk.aorg");
            var bundle = Path.Combine(dir.FullName, "desk.orgir.json");
            var prefix = Path.Combine(dir.FullName, "ci");
            await File.WriteAllTextAsync(path, Desk);
            Assert.Equal(1, await Run("build", path, "--strict", "--backend", "induction", "-o", bundle));
            Assert.Contains("SupportGuarantees.RefundRequiresApproval: UNSUPPORTED", output.ToString());
            Assert.DoesNotContain("induction found a violation", output.ToString());
            Assert.False(File.Exists(bundle));
            Assert.Equal(0, await Run("keygen", "-o", prefix));
            Assert.Equal(0, await Run("build", path, "--strict", "--sign-key", prefix + ".key.pem", "-o", bundle));
            Assert.Equal(0, await Run("verify-bundle", bundle, "--trusted-key", prefix + ".pub.pem"));
            Assert.Contains("Accepted evidence: trusted DSSE signature", output.ToString());
            Assert.Contains("RefundRequiresApproval (effect, bfs, exhaustive finite): PROVED", output.ToString());
            Assert.Contains("SupportGuarantees.RefundRequiresApproval: bounded triggers=", output.ToString());
        }
        finally { dir.Delete(recursive: true); }
    }

    [ExternalZ3Fact]
    public void InductionBuildCannotClaimAnUnprovedApprovalContract()
    {
        var spec = AorgParser.Parse(Desk);
        var result = ProofCertifier.Certify(spec, "induction");
        Assert.Null(result.Certificate);
        Assert.Contains(result.Failures, f => f.Contains("RefundRequiresApproval") && f.Contains("approved_by"));
        var v = spec.Verifications.Single();
        var supported = spec with { Verifications = [v with { Effects = v.EffectList.Skip(1).ToList() }] };
        var certificate = Assert.IsType<ProofCertificate>(ProofCertifier.Certify(supported, "induction").Certificate);
        foreach (var rule in supported.Verifications.Single().EffectList)
        {
            var results = certificate.Properties.Where(p => p.Name == rule.Name && p.Kind == "effect").ToList();
            Assert.Contains(results, p => p.Scope == "bounded" && p.Result == "proved");
            Assert.Contains(results, p => p.Scope == "unbounded" && p.Result == "proved" && p.FuzzValidated == false);
        }
    }

    [Fact]
    public void ExactGateSurvivesRestartAndCannotAuthorizeAnotherOperationAmountOrKey()
    {
        var spec = AorgParser.Parse(Desk);
        var kernel = new OrgStepKernel(spec);
        var actor = spec.Actors.Single();
        var initial = ActorInstanceState.CreateInitial(actor);
        StepOutcome Draft(int amount) => kernel.BeginTurn(actor, "A", initial,
            new("draft", "c", "SupportAgent", actor.Name, "DraftResolution",
                new Dictionary<string, object?> { ["ticket_id"] = "A", ["refund_usd"] = amount, ["reply"] = "ok" })).Advance();
        var small = Assert.IsType<Committed>(Draft(40));
        Assert.Equal(40, Assert.Single(small.Outbox.OfType<InvokeIrreversibleToolOutbox>()).NamedArgs["amount_usd"]);
        var pending = Assert.IsType<Committed>(Draft(250));
        var request = Assert.Single(pending.Outbox.OfType<RoleTaskOutbox>());
        var saved = ActorStateCodec.SerializeEntry(new(actor.Name, "A", pending.NewState, []));
        var restored = ActorStateCodec.DeserializeEntry(saved, actor).State;
        StepOutcome Grant(string hash, string key = "A", string role = "Manager") => kernel.BeginTurn(actor, "A", restored,
            new("grant", "c", "Manager", actor.Name, "ApproveRefund", new Dictionary<string, object?>
                { ["ticket_id"] = key, ["role"] = role, ["principal"] = "role:Manager", ["hash"] = hash, ["approved"] = true, ["reason"] = "" })).Advance();
        static string Hash(string op, string id, int amount) => (string)ExprEvaluator.Evaluate(
            new CallExpr("effect_hash", [new LiteralExpr(op), new LiteralExpr(id), new LiteralExpr(amount)]), new Dictionary<string, object?>())!;
        Assert.Equal(Hash("PaymentApi.issue_refund", "A", 250), request.BoundHash);
        foreach (var bad in new[] { Grant(Hash("PaymentApi.other", "A", 250)), Grant(Hash("PaymentApi.issue_refund", "B", 250)),
                     Grant(Hash("PaymentApi.issue_refund", "A", 251)), Grant(request.BoundHash, "B"), Grant(request.BoundHash, role: "Other") })
            Assert.IsType<ContractViolation>(bad);
        Assert.False((bool)restored.Fields["paid"]!);
        Assert.DoesNotContain("grant", restored.ProcessedEnvelopeIds);
        var paid = Assert.IsType<Committed>(Grant(request.BoundHash));
        Assert.Equal(250, Assert.Single(paid.Outbox.OfType<InvokeIrreversibleToolOutbox>()).NamedArgs["amount_usd"]);
        Assert.Equal("07867be3a563d92ab8d1aa89bde97d2d8e76c1bb2dad7e8c00df306aefd7c23a",
            ExprEvaluator.Evaluate(new CallExpr("effect_hash", [new LiteralExpr("Pay.send"), new LiteralExpr("abc:\u03bb"),
                new LiteralExpr(250), new LiteralExpr(true)]), new Dictionary<string, object?>()));
    }

    private sealed class Recorder : IOrgToolAdapter
    {
        public string ToolName => "Pay";
        public List<int> Sent { get; } = [];
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            Sent.Add((int)args["amount"]!);
            return Task.FromResult<object?>("ok");
        }
    }

    [Fact]
    public async Task ReopenedStoreRejectsNewEnvelopeForSameKeyWithoutWritingStateOrBatch()
    {
        var temp = Directory.CreateTempSubdirectory();
        try { await CheckRestart(temp.FullName); }
        finally { temp.Delete(recursive: true); }
    }

    private static async Task CheckRestart(string directory)
    {
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        var bundle = OrgBundle.Build(AorgParser.Parse(Source), Source);
        var recorder = new Recorder();
        OrgFabricEngine Open() => new(bundle, ProofPolicy.UnsafeUnverified, config, [recorder], new AutoRespondRoleTaskHandler(),
            actorStateStore: new JsonDirActorStateStore(directory));
        static Task Send(OrgFabricEngine engine, string key, int amount, string envelope) => engine.SubmitExternalAsync(
            key, "Client", "Gate", "Start", new() { ["id"] = key, ["amount"] = amount }, envelope);
        await using (var engine = Open()) await Send(engine, "A", 40, "first");
        await using (var engine = Open())
        {
            await Send(engine, "A", 40, "first");
            var error = await Assert.ThrowsAsync<OrgSecurityViolationException>(() => Send(engine, "A", 250, "second"));
            Assert.Contains("EFFECT_VIOLATION", error.Message);
            await Send(engine, "B", 20, "third");
        }
        var entry = await new JsonDirActorStateStore(directory).LoadOneAsync("Gate", "A", bundle.Spec.Actors.Single());
        Assert.Equal(40, entry!.State.Fields["total"]);
        Assert.DoesNotContain("second", entry.State.ProcessedEnvelopeIds);
        Assert.Empty(entry.PendingBatches);
        Assert.Equal([40, 20], recorder.Sent);
    }
}
