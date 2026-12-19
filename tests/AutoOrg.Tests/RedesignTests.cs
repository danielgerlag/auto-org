using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Verify;
using AutoOrg.Verify.Redesign;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Shared proposal over a scratch copy of examples/RefundDeskRedesign (spec rewritten with CRLF line endings).</summary>
public sealed class RedesignExampleFixture : IDisposable
{
    public string Dir { get; }
    public string Spec => Path.Combine(Dir, "refund-desk.aorg");
    public RedesignResult Result { get; }
    public RedesignProposal Proposal => Result.Proposal!;
    public (string Private, string Public) Finance { get; } = Keys();
    public (string Private, string Public) Other { get; } = Keys();

    public RedesignExampleFixture()
    {
        Dir = RedesignTests.CopyExample();
        Result = RedesignEngine.Propose(RedesignTests.Request(Dir));
    }

    private static (string, string) Keys()
    {
        var (priv, pub, _) = ProofSigning.GenerateKeyPair();
        return (priv, pub);
    }

    public void Dispose()
    {
        try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
    }
}

public sealed class RedesignTests(RedesignExampleFixture fx) : IClassFixture<RedesignExampleFixture>
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow;

    [Fact]
    public void Example_proposes_only_the_verified_routing_change()
    {
        var p = fx.Proposal;
        var change = Assert.Single(p.Changes);
        Assert.Equal(("chargeback-route", "\"Auto\"", "\"Specialist\""), (change.Slot, change.From, change.To));
        Assert.True(p.Candidate.Score > p.Baseline.Score);
        Assert.Equal(p.Baseline.Verification!.Proved, p.Candidate.Verification!.Proved);

        var before = File.ReadAllText(fx.Spec).Replace("\r\n", "\n").Split('\n');
        var after = p.CandidateSource.Replace("\r\n", "\n").Split('\n');
        Assert.Equal(before.Length, after.Length);
        var changed = Assert.Single(Enumerable.Range(0, before.Length), i => before[i] != after[i]);
        Assert.Equal("reason == Chargeback => \"Specialist\"", after[changed].Trim());
        Assert.Equal(p.ProtectedSha256, RedesignEngine.ProtectedSha256(AorgParser.Parse(p.CandidateSource, fx.Dir)));

        static RedesignCandidateResult Only(RedesignProposal p, params string[] slots) =>
            p.Search.Single(c => c.Changes.Select(x => x.Slot).SequenceEqual(slots));
        var law = Only(p, "large-refund-route", "chargeback-route");
        Assert.Equal(RedesignCandidateStatus.ContractViolation, law.Status);
        Assert.Contains("AutoRefundsStaySmall", law.Detail);
        Assert.Equal(RedesignCandidateStatus.Inconclusive, Only(p, "chargeback-route", "large-refund-reviewer").Status);
        Assert.Equal(RedesignCandidateStatus.NoImprovement, Only(p, "specialist-escalation").Status);
        Assert.Equal(RedesignCandidateStatus.Inconclusive, Only(p, "specialist-delegate").Status);
        Assert.Contains("no recorded response", Only(p, "specialist-delegate").Detail);
    }

    [Fact]
    public void Approved_proposal_promotes_exactly_the_reviewed_source_without_touching_the_baseline()
    {
        var baselineBytes = File.ReadAllBytes(fx.Spec);
        var outPath = Path.Combine(fx.Dir, "promoted", "refund-desk.aorg");
        var receipt = RedesignApproval.Promote(Promotion(Approve(fx.Proposal), outPath: outPath));

        Assert.Equal(fx.Proposal.CandidateSha256, RedesignEngine.Sha256Hex(File.ReadAllBytes(outPath)));
        Assert.Equal("dana@finance", receipt.Approver);
        Assert.Equal(baselineBytes, File.ReadAllBytes(fx.Spec));
        Assert.True(ProofCertifier.Certify(AorgParser.ParseFile(outPath)).Passed);
    }

    [Fact]
    public void Approval_refuses_self_approval_and_the_wrong_role()
    {
        using var key = ProofSigning.LoadPrivateKeyPem(fx.Finance.Private);
        Assert.Contains("Self-approval", Assert.Throws<RedesignException>(() =>
            RedesignApproval.Approve(fx.Proposal, RedesignEngine.DefaultProposer, "FinanceController", key, TimeSpan.FromHours(1))).Message);
        Assert.Throws<RedesignException>(() =>
            RedesignApproval.Approve(fx.Proposal, "dana@finance", "SupportManager", key, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Promotion_fails_closed_on_untrusted_stale_expired_or_mismatched_approvals()
    {
        var approval = Approve(fx.Proposal);
        string Fails(RedesignPromotionRequest r) => Assert.Throws<RedesignException>(() => RedesignApproval.Promote(r)).Message;

        Assert.Contains("requires a signed approval", Fails(Promotion(null)));
        Assert.Contains("signature rejected", Fails(Promotion(approval, trust: ("FinanceController", fx.Other.Public))));
        Assert.Contains("No approver keys are trusted for role FinanceController", Fails(Promotion(approval, trust: ("SupportManager", fx.Finance.Public))));
        Assert.Contains("expired", Fails(Promotion(approval, now: T0.AddHours(2))));
        Assert.Contains("expired", Fails(Promotion(approval, now: T0.AddHours(1))));
        Assert.Contains("future", Fails(Promotion(Approve(fx.Proposal, at: T0.AddHours(1)), now: T0)));

        // An approval only covers the exact proposal digest it signed.
        var edited = fx.Proposal with { Changes = [] };
        Assert.Contains("different proposal", Fails(Promotion(approval, proposal: edited)));
        var swapped = fx.Proposal with { CandidateSource = fx.Proposal.CandidateSource + "\n" };
        Assert.Contains("tampered", Fails(Promotion(approval, proposal: swapped)));

        // A proposer key cannot smuggle in a self-approval either.
        using (var key = ProofSigning.LoadPrivateKeyPem(fx.Finance.Private))
        {
            var self = fx.Proposal with { ProposedBy = "dana@finance" };
            Assert.Contains("Self-approval", Assert.Throws<RedesignException>(() =>
                RedesignApproval.Approve(self, "DANA@finance", "FinanceController", key, TimeSpan.FromHours(1))).Message);
        }

        var stale = CopyExample();
        try
        {
            File.AppendAllText(Path.Combine(stale, "refund-desk.aorg"), "\n// edited after review\n");
            Assert.Contains("Stale proposal", Fails(Promotion(approval) with { SpecPath = Path.Combine(stale, "refund-desk.aorg") }));
        }
        finally { Directory.Delete(stale, recursive: true); }
    }

    [Fact]
    public async Task Incomplete_export_options_do_not_fall_back_to_overwriting_the_spec()
    {
        var before = await File.ReadAllBytesAsync(fx.Spec);
        foreach (var option in new[] { "--out", "-o", "--output" })
        {
            var error = new StringWriter();
            var code = await AorgCliRunner.RunAsync(["redesign", "promote", fx.Spec, "--proposal", "plan.json",
                "--approval", "approval.json", "--trust", "FinanceController=role.pem", option], new StringWriter(), error);
            Assert.Equal(1, code);
            Assert.Contains(option == "-o" ? "--out" : option, error.ToString());
        }
        Assert.Equal(before, await File.ReadAllBytesAsync(fx.Spec));
    }

    [Fact]
    public void Reviewer_edit_keeps_the_payment_binding_and_changes_the_matching_response_handler()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "examples", "learning-curve", "02-human-gate.aorg"))
            .Replace("role FinanceLead", "role Delegate sla 1h timeout expire\nrole FinanceLead");
        var space = RedesignSpace.Parse(Space("""
            { "id": "review", "kind": "reviewer", "actor": "ExpenseGateActor", "handler": "ExpenseClaim",
              "task": "ApproveExpense", "alternatives": ["Delegate"] }
            """));
        var slot = Assert.Single(RedesignSites.Resolve(AorgParser.Parse(source), source, space));
        var updated = RedesignSites.ApplyText(source, [(slot, "Delegate")]);
        Assert.Contains("-> Delegate", updated);
        Assert.Contains("for PayoutApi.transfer(claim_id, pending_usd)", updated);
        Assert.Contains("on sig: ApproveExpense from Delegate", updated);
        Assert.Single(slot.Change("Delegate").ResponseHandlerLines);
    }

    [Fact]
    public void Promotion_rejects_history_changed_after_approval()
    {
        var dir = CopyExample();
        try
        {
            var proposal = fx.Proposal;
            File.AppendAllText(Path.Combine(dir, "history", "flight.jsonl"),
                """{"envelopeId":"R-104/again","correlationId":"R-104","sender":"Storefront","target":"IntakeActor","msgType":"RefundRequested","payload":{"order_id":"R-104","amount_usd":640,"reason":"Chargeback"},"effectResults":[]}""" + "\n");
            var request = Promotion(Approve(proposal)) with { SpecPath = Path.Combine(dir, "refund-desk.aorg") };
            Assert.Contains("does not match a fresh run", Assert.Throws<RedesignException>(() => RedesignApproval.Promote(request)).Message);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Verification_rejects_an_improving_candidate_that_breaks_protected_law()
    {
        var dir = Scratch();
        try
        {
            File.WriteAllText(Path.Combine(dir, "pay.aorg"), PayDesk);
            File.WriteAllText(Path.Combine(dir, "space.json"), Space("""{ "id": "damaged-route", "kind": "route", "decision": "Route", "row": 1, "alternatives": ["Auto"] }"""));
            File.WriteAllText(Path.Combine(dir, "trace.jsonl"), string.Join("\n",
                """{"envelopeId":"P-1","correlationId":"P-1","sender":"Gateway","target":"Intake","msgType":"Pay","payload":{"id":"P-1","amount":40,"damaged":true}}""",
                """{"envelopeId":"J-1","correlationId":"P-1","sender":"Intake","target":"ManualQueue","msgType":"Job","payload":{"id":"P-1","amount":40}}""",
                """{"envelopeId":"P-2","correlationId":"P-2","sender":"Gateway","target":"Intake","msgType":"Pay","payload":{"id":"P-2","amount":60,"damaged":false}}""",
                """{"envelopeId":"J-2","correlationId":"P-2","sender":"Intake","target":"AutoPay","msgType":"Job","payload":{"id":"P-2","amount":60}}"""));
            File.WriteAllText(Path.Combine(dir, "labels.jsonl"), string.Join("\n",
                """{"correlationId":"P-1","expectedVerdict":"Paid"}""",
                """{"correlationId":"P-2","expectedVerdict":"Paid"}"""));

            var result = RedesignEngine.Propose(new RedesignRequest(Path.Combine(dir, "pay.aorg"), Path.Combine(dir, "space.json"),
                Path.Combine(dir, "trace.jsonl"), Path.Combine(dir, "labels.jsonl")));

            Assert.Null(result.Proposal);
            var only = Assert.Single(result.Search);
            Assert.Equal(1.0, only.Score);
            Assert.Equal(RedesignCandidateStatus.Verification, only.Status);
            Assert.Contains("AutoPaySmall", only.Detail);

            File.WriteAllText(Path.Combine(dir, "labels.jsonl"), """{"correlationId":"P-9","expectedVerdict":"Paid"}""");
            Assert.Contains("Missing history", Assert.Throws<RedesignException>(() => RedesignEngine.Propose(new RedesignRequest(
                Path.Combine(dir, "pay.aorg"), Path.Combine(dir, "space.json"), Path.Combine(dir, "trace.jsonl"), Path.Combine(dir, "labels.jsonl")))).Message);
            Assert.Contains("independent", Assert.Throws<RedesignException>(() => RedesignEngine.Propose(new RedesignRequest(
                Path.Combine(dir, "pay.aorg"), Path.Combine(dir, "space.json"), Path.Combine(dir, "trace.jsonl"), Path.Combine(dir, "trace.jsonl")))).Message);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData("""{ "id": "x", "kind": "route", "decision": "Route", "row": 1, "alternatives": ["Refund everything"] }""", "is not a result")]
    [InlineData("""{ "id": "x", "kind": "invariant", "actor": "Intake", "handler": "Pay", "alternatives": ["true"] }""", "unknown kind")]
    [InlineData("""{ "id": "x", "kind": "delegate", "actor": "Intake", "handler": "Pay", "message": "Job", "alternatives": ["Intake"] }""", "set `occurrence`")]
    [InlineData("""{ "id": "x", "kind": "delegate", "actor": "Intake", "handler": "Pay", "message": "Job", "occurrence": 1, "alternatives": ["Intake"] }""", "has no handler for Job")]
    public void Space_cannot_open_anything_beyond_existing_structure(string slot, string error)
    {
        var dir = Scratch();
        try
        {
            File.WriteAllText(Path.Combine(dir, "pay.aorg"), PayDesk);
            File.WriteAllText(Path.Combine(dir, "space.json"), Space(slot));
            File.WriteAllText(Path.Combine(dir, "trace.jsonl"),
                """{"envelopeId":"P-1","correlationId":"P-1","sender":"Gateway","target":"Intake","msgType":"Pay","payload":{"id":"P-1","amount":40,"damaged":true}}""");
            File.WriteAllText(Path.Combine(dir, "labels.jsonl"), """{"correlationId":"P-1","expectedVerdict":"Paid"}""");
            var ex = Assert.Throws<RedesignException>(() => RedesignEngine.Propose(new RedesignRequest(Path.Combine(dir, "pay.aorg"),
                Path.Combine(dir, "space.json"), Path.Combine(dir, "trace.jsonl"), Path.Combine(dir, "labels.jsonl"))));
            Assert.Contains(error, ex.Message);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private DsseEnvelope Approve(RedesignProposal proposal, DateTimeOffset? at = null)
    {
        using var key = ProofSigning.LoadPrivateKeyPem(fx.Finance.Private);
        return RedesignApproval.Approve(proposal, "dana@finance", "FinanceController", key, TimeSpan.FromHours(1), at ?? T0);
    }

    private RedesignPromotionRequest Promotion(DsseEnvelope? approval, RedesignProposal? proposal = null, string? outPath = null,
        (string Role, string Pem)? trust = null, DateTimeOffset? now = null)
    {
        var (role, pem) = trust ?? ("FinanceController", fx.Finance.Public);
        return new RedesignPromotionRequest(fx.Spec, proposal ?? fx.Proposal, approval,
            new Dictionary<string, IReadOnlyList<ProofVerificationKey>> { [role] = [ProofVerificationKey.FromPem(pem)] },
            outPath ?? Path.Combine(fx.Dir, "out.aorg"), Now: now ?? T0.AddMinutes(1));
    }

    internal static RedesignRequest Request(string dir) => new(
        Path.Combine(dir, "refund-desk.aorg"),
        Path.Combine(dir, "redesign-space.json"),
        Path.Combine(dir, "history", "flight.jsonl"),
        Path.Combine(dir, "eval", "outcome-labels.jsonl"));

    internal static string CopyExample()
    {
        var src = Path.Combine(RepoRoot(), "examples", "RefundDeskRedesign");
        var dst = Scratch();
        foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dst, Path.GetRelativePath(src, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        var spec = Path.Combine(dst, "refund-desk.aorg");
        File.WriteAllText(spec, File.ReadAllText(spec).Replace("\r\n", "\n").Replace("\n", "\r\n"));
        return dst;
    }

    private static string Scratch()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aorg-redesign-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate AutoOrg.slnx");
    }

    private static string Space(string slot) =>
        $$"""{ "schema": "autoorg.redesign.space/v1", "approvalRole": "Treasurer", "slots": [ {{slot}} ] }""";

    private const string PayDesk = """
        org PayDesk version "1.0.0"

        msg Pay(id: Id, amount: Int, damaged: Bool)
        msg Job(id: Id, amount: Int)
        msg Done(id: Id, status: Str)

        irreversible tool Bank {
          pay(id: Id, amount: Int) -> Str
        }

        decision Route(amount: Int, damaged: Bool) -> Str first {
          damaged       => "Manual"
          amount <= 100 => "Auto"
          else          => "Manual"
        }

        role Treasurer sla 4h timeout expire

        actor Intake[id: Id] {
          state { seen = false }
          on p: Pay from Gateway {
            require !seen
            seen = true
            let r = Route(p.amount, p.damaged)
            if r == "Auto" {
              emit Job(id, p.amount) -> AutoPay
            } else {
              emit Job(id, p.amount) -> ManualQueue
            }
          }
        }

        actor AutoPay[id: Id] {
          state {
            paid = false
            paid_amount = 0
          }
          on j: Job from Intake {
            require !paid
            paid = true
            paid_amount = j.amount
            call Bank.pay(id, j.amount)
            emit Done(id, "Paid") -> External
          }
        }

        actor ManualQueue[id: Id] {
          state { queued = false }
          on j: Job from Intake {
            require !queued
            queued = true
            emit Done(id, "Queued") -> External
          }
        }

        verify PayLaw {
          bounds {
            Id: {"P1"}
            amount: {50, 500}
            max_mailboxes: 3
            max_agent_steps: 1
          }
          input Gateway: Pay -> Intake
          invariant AutoPaySmall:
            forall a in AutoPay:
              a.paid implies a.paid_amount <= 100
        }
        """;
}
