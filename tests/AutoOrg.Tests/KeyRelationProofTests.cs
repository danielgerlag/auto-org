using AutoOrg.Core;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>
/// `invariant N: forall a in A, b in B same key: P`: induction over the closed system of one correlation key,
/// with ghost in-flight counts and sums of the envelopes the bound actors send each other.
/// </summary>
public sealed class KeyRelationProofTests
{
    private const string Relation = """
            invariant Consistent: forall i in Intake, g in PayoutGate same key:
              in_flight(Approve) <= 1
              && (in_flight(Approve) == 1 implies i.approved && !g.paid && in_flight(Approve.amount) == i.approved_amount)
              && (g.paid implies i.approved && in_flight(Approve) == 0 && g.paid_amount == i.approved_amount)
              && (!i.approved implies in_flight(Approve) == 0 && !g.paid)
              && (g.paid implies in_flight(Settled) + i.settled == 1)
              && (!g.paid implies in_flight(Settled) + i.settled == 0)
              && (i.approved implies in_flight(Approve) == 1 || g.paid)
        """;

    private const string Payouts = """
        org Payouts version "1.0.0"
          msg Order(order_id: Id, amount: Int, other: Id)
          msg Approve(order_id: Id, amount: Int)
          msg Settled(order_id: Id, amount: Int)

          actor Intake[order_id: Id] {
            state { approved: Bool = false approved_amount: Int = 0 settled: Int = 0 }
            on o: Order from Client {
              require !approved
              require o.amount > 0
              approved = true
              approved_amount = o.amount
              emit Approve(order_id, o.amount) -> PayoutGate
            }
            on s: Settled from PayoutGate {
              settled = settled + 1
            }
          }

          actor PayoutGate[order_id: Id] {
            state { paid: Bool = false paid_amount: Int = 0 }
            on a: Approve from Intake {
              if !paid {
                paid = true
                paid_amount = a.amount
                emit Settled(order_id, a.amount) -> Intake
              }
            }
          }

          verify Flow {
            input Client: Order -> Intake
        RELATION
          }
        """;

    private static string Source(string relation = Relation) => Payouts.Replace("RELATION", relation);

    private static InductionObligation Prove(string source)
    {
        var report = InductiveInvariantProver.Prove(AorgParser.Parse(source), new() { Solver = SmtSolverFactAttribute.Info, ValidationSamples = 4 });
        return Assert.Single(report.Obligations, o => o.Kind == "key_invariant");
    }

    [Fact]
    public void ParsesSameKeyBindersAsASeparateClaim()
    {
        var verify = AorgParser.Parse(Source()).Verifications.Single();
        Assert.Empty(verify.Invariants);
        var relation = Assert.Single(verify.KeyRelationClaims);
        Assert.Equal([new KeyBinder("i", "Intake"), new KeyBinder("g", "PayoutGate")], relation.Binders);
        Assert.Empty(verify.BoundedPart().KeyRelationClaims);

        Assert.Throws<FormatException>(() => AorgParser.Parse(Source("invariant X: forall i in Intake, g in PayoutGate: g.paid implies i.approved")));
        Assert.Throws<FormatException>(() => AorgParser.Parse(Source("invariant X: forall i in Intake, j in Intake same key: i.approved")));
    }

    [SmtSolverFact]
    public void ProvesARelationOverTwoActorsAndTheirInFlightMessages()
    {
        var proof = Prove(Source());
        Assert.Equal(InductionStatus.Proved, proof.Status);
        Assert.Equal(["Flow.Consistent"], proof.Covers);
        Assert.Contains("in_flight(Approve.amount)", proof.Detail);
        Assert.Equal(0, proof.Validation!.Mismatches);
    }

    [Theory]
    [InlineData("paid implies i.approved", "unbound identifier 'paid'")]
    [InlineData("g.paid implies Approoved", "unbound identifier 'Approoved'")]
    [InlineData("g.piad implies i.approved", "unknown field 'g.piad'")]
    [InlineData("in_flight(Unknown) == 0", "unknown message type")]
    [InlineData("in_flight(Approve.order_id) == 0", "expected an Int field")]
    public void BindsSameKeyReferencesBeforeSolving(string predicate, string diagnostic)
    {
        var spec = AorgParser.Parse(Source($"invariant Bound: forall i in Intake, g in PayoutGate same key: {predicate}"));
        var report = InductiveInvariantProver.Prove(spec);
        var failure = Assert.Single(report.Obligations);
        Assert.Equal("Flow.Bound", failure.Subject);
        Assert.Equal("binding", failure.Kind);
        Assert.Contains("AORG030", failure.Detail);
        Assert.Contains(diagnostic, failure.Detail);
    }

    [SmtSolverTheory]
    [InlineData("emit Approve(order_id, o.amount) -> PayoutGate", "emit Approve(order_id, o.amount) -> PayoutGate, PayoutGate", InductionStatus.NotInductive, "committed turn")]
    [InlineData("require !approved", "", InductionStatus.NotInductive, "committed turn")]
    [InlineData("on a: Approve from Intake {", "on a: Approve from Intake { require a.amount < 1000", InductionStatus.NotInductive, "discarding the delivered Approve")]
    [InlineData("emit Approve(order_id, o.amount)", "emit Approve(o.other, o.amount)", InductionStatus.Unsupported, "different order_id")]
    [InlineData("on a: Approve from Intake", "on a: Approve from Intake | Client", InductionStatus.Unsupported, "only be accepted from bound actors")]
    [InlineData("emit Settled(order_id, a.amount) -> Intake", "emit Settled(order_id, a.amount) -> Intake, Auditor", InductionStatus.Proved, "")]
    public void BrokenOrOutOfFragmentProgramsAreNeverProved(string from, string to, InductionStatus expected, string detail)
    {
        var source = Source().Replace(from, to);
        if (to.Contains("Auditor", StringComparison.Ordinal))
            source = source.Replace("  verify Flow", "  actor Auditor[order_id: Id] {\n    state { n: Int = 0 }\n    on s: Settled from PayoutGate { n = 1 }\n  }\n\n  verify Flow");
        var proof = Prove(source);
        Assert.True(expected == proof.Status, $"{proof.Status}: {proof.Detail}");
        Assert.Contains(detail, proof.Detail);
        if (expected == InductionStatus.NotInductive) Assert.NotNull(proof.Cti);
    }

    [SmtSolverFact]
    public void AFreshKeyThatViolatesTheRelationIsAViolation()
    {
        var proof = Prove(Source("invariant Approved: forall i in Intake same key: i.approved"));
        Assert.Equal(InductionStatus.Violated, proof.Status);
        Assert.Contains(proof.InitialState!, b => b.Name == "i.approved" && b.Value == "false");
    }

    [SmtSolverFact]
    public void InFlightOutsideLinearIntComparisonsIsUnsupported()
    {
        var proof = Prove(Source("invariant Odd: forall i in Intake, g in PayoutGate same key: in_flight(Approve) in {1}"));
        Assert.Equal(InductionStatus.Unsupported, proof.Status);
    }

    [SmtSolverFact]
    public void OnlyInductionDischargesRelationsAndTheyAreNeverStrictFormal()
    {
        var source = Source();
        var spec = AorgParser.Parse(source);
        var bfs = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.False(bfs.Passed);
        Assert.Contains(KeyRelationDecl.RequiresInduction, ProofCertifier.Certify(spec).Failures);

        var result = ProofCertifier.Certify(spec, "induction", inductionOptions: new() { Solver = SmtSolverFactAttribute.Info, ValidationSamples = 0 });
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var claim = Assert.Single(result.Certificate!.Properties, p => p.Kind == "key_invariant");
        Assert.Equal(("Flow", "Consistent", ProofPropertyResults.Proved, false), (claim.Verify, claim.Name, claim.Result, claim.FuzzValidated));
        Assert.Contains(result.Certificate.StrictFormalBlockers(), b => b.Contains("same-key relational", StringComparison.Ordinal));
        var row = Assert.Single(AssuranceMatrix.FromCertificate(spec, result.Certificate), r => r.Kind == "key_invariant");
        Assert.Equal(("Flow.Consistent", AssuranceLevels.UnboundedNotCounted), (row.Property, row.Level));

        var bundle = ProofCertifier.Seal(spec, source, result.Certificate);
        var loaded = OrgBundle.FromManifestJson(bundle.ToManifestJson(), ProofPolicy.DevBfs);
        var loadedClaim = Assert.Single(loaded.Spec.Verifications.Single().KeyRelationClaims);
        Assert.Equal(AorgSyntax.Print(spec.Verifications.Single().KeyRelationClaims[0].Predicate),
            AorgSyntax.Print(loadedClaim.Predicate));
        Assert.Equal(bundle.LawSha256, loaded.LawSha256);
        var error = Assert.Throws<OrgBundleIntegrityException>(() => bundle.VerifyIntegrity(ProofPolicy.StrictFormal, ProofTrustOptions.None));
        Assert.Contains("not eligible for strict_formal", error.Message);
    }
}
