using AutoOrg.Core;
using AutoOrg.Verify.Induction;
using System.Text.Json;
using Xunit;

namespace AutoOrg.Tests;

public sealed class EffectInductionTests
{
    private const string Amount = "invariant Amount: amount == state.total";
    private const string Once = "at_most_once Once by id";

    private static OrgSpec Gate(string body, string contracts, string otherHandlers = "") => AorgParser.Parse($$"""
        org Payments version "1.0.0"
          msg Pay(id: Id, amount: Int, other: Id)
          msg Reset(id: Id)
          role Manager sla 4h timeout expire
          task ApprovePay(id: Id) {
            prompt "Approve payment?"
            response { approved: Bool }
            authorizes when approved
          }
          irreversible tool Bank { pay(id: Id, amount: Int) -> Str }
          actor Gate[id: Id] {
            state { total: Int = 0 paid: Bool = false }
            on p: Pay from Customer | Gate { {{body}} }
            {{otherHandlers}}
          }
          verify V { effect Bank.pay from Gate { {{contracts}} } }
        """);

    [ExternalZ3Fact]
    public void EffectOnlyActor_ProvesCommittedArgumentsAndOnceAcrossExclusiveBranches()
    {
        var spec = Gate("""
            require !paid
            if p.amount > 0 { call Bank.pay(id, p.amount) }
            else { call Bank.pay(id, 0) }
            total = p.amount
            paid = true
            require p.amount >= 0
            """, $"{Amount}\n{Once}");
        var report = InductiveInvariantProver.Prove(spec);
        Assert.True(report.Passed, string.Join("\n", report.Obligations.Select(o => o.Detail)));
        Assert.Equal(["V.Amount", "V.Once"], report.Obligations.Select(o => o.Subject));
        Assert.All(report.Obligations, o =>
        {
            Assert.Equal("effect", o.Kind);
            Assert.Equal(o.Subject, Assert.Single(o.Covers!));
            Assert.True(InductionFuzzFragment.Covers(spec, o));
            Assert.True(o.FuzzValidated);
        });
    }

    [ExternalZ3Fact]
    public void ArtifactsCoverEachCallAndTheSuccessfulWitnessButCannotStandInForApprovalHistory()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            const string body = "require !paid if p.amount > 0 { call Bank.pay(id, p.amount) } else { call Bank.pay(id, p.amount) } total = p.amount paid = true";
            var spec = Gate(body, $"{Amount}\n{Once}");
            var dir = Path.Combine(temp.FullName, "direct");
            Assert.True(SmtProofArtifacts.Export(spec, dir, 30_000).Passed);
            Assert.True(SmtProofArtifacts.Check(spec, dir, 30_000).Passed);
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
            var queries = manifest.RootElement.GetProperty("queries").EnumerateArray().ToList();
            Assert.Equal(10, queries.Count);
            var sites = queries.GroupBy(q => (q.GetProperty("subjects")[0].GetString(), q.GetProperty("site").GetString()));
            Assert.Contains(sites, group => group.Key == ("V.Once", "Gate.Bank.pay:witness:paid"));
            Assert.All(sites, group => Assert.Equal(["sat", "unsat"], group.Select(q => q.GetProperty("expected").GetString())));

            var approval = Gate(body, $"{Amount}\n{Once}\ninvariant Consent: approved_by(Manager)");
            var unsupported = Path.Combine(temp.FullName, "approval");
            Assert.False(SmtProofArtifacts.Export(approval, unsupported, 30_000).Passed);
            Assert.False(Directory.Exists(unsupported));
            Assert.False(SmtProofArtifacts.Check(approval, dir, 30_000).Passed);
        }
        finally { temp.Delete(recursive: true); }
    }

    [ExternalZ3Fact]
    public void ArgumentsAreSnapshotsButPredicateReadsFinalState()
    {
        var report = InductiveInvariantProver.Prove(Gate("total = 7 call Bank.pay(id, total) total = 8", Amount));
        var result = Assert.Single(report.Obligations);
        Assert.Equal(InductionStatus.NotInductive, result.Status);
        Assert.Contains(result.Cti!.Effects, v => v.Name == "Bank.pay.amount" && v.Value == "7");
        Assert.Contains(result.Cti.PostState, v => v.Name == "total" && v.Value == "8");
    }

    [ExternalZ3Theory]
    [InlineData("require !paid call Bank.pay(p.other, 10) paid = true", "")]
    [InlineData("require !paid call Bank.pay(id, 10) call Bank.pay(id, 20) paid = true", "")]
    [InlineData("require !paid call Bank.pay(id, 10) paid = true", "on r: Reset from Customer { paid = false }")]
    [InlineData("call Bank.pay(id, 10) paid = true", "")]
    public void OnceRequiresActualKeySingleSitePerPathAndPermanentWitness(string body, string handlers)
    {
        var report = InductiveInvariantProver.Prove(Gate(body, Once, handlers));
        Assert.Equal(InductionStatus.NotInductive, Assert.Single(report.Obligations).Status);
        Assert.False(report.Passed);
    }

    [ExternalZ3Fact]
    public void ApprovalIsNotProvedByAHashComparisonWithoutTheCommittedLedger()
    {
        var spec = Gate("""
            require effect_hash("Bank.pay", id, p.amount) == effect_hash("Bank.pay", id, p.amount)
            call Bank.pay(id, p.amount)
            total = p.amount
            """, Amount + "\ninvariant Consent: amount > 100 implies approved_by(Manager)");
        var report = InductiveInvariantProver.Prove(spec);
        var amount = Assert.Single(report.Obligations, o => o.Subject == "V.Amount");
        Assert.True(amount.Holds);
        Assert.True(amount.FuzzValidated);
        Assert.True(InductionFuzzFragment.Covers(spec, amount));
        var approval = Assert.Single(report.Obligations, o => o.Subject == "V.Consent");
        Assert.Equal(InductionStatus.Unsupported, approval.Status);
        Assert.Null(approval.FuzzValidated);
        Assert.False(InductionFuzzFragment.Covers(spec, approval));
        Assert.Null(InductionFragment.Roots(spec, "effect", "V", "Consent"));
        Assert.Contains("approved_by", approval.Detail);
        Assert.False(report.Passed);
        Assert.Empty(report.OutsideFragmentReasons);
    }

    [ExternalZ3Fact]
    public void EffectOutsideFragment_IsProvedButNotFuzzValidated()
    {
        var spec = AorgParser.Parse("""
            org OutsideEffect version "1.0.0"
              msg Pay(id: Id, amount: Int)
              irreversible tool Bank { pay(id: Id, amount: Int) -> Str }
              actor Gate[id: Id] {
                state { total: Int = 0 seen: Set<Int> = {} }
                on p: Pay from Customer {
                  total = p.amount
                  call Bank.pay(id, p.amount)
                }
              }
              verify V { effect Bank.pay from Gate { invariant Amount: amount == state.total } }
            """);
        var report = InductiveInvariantProver.Prove(spec);
        var obligation = Assert.Single(report.Obligations);
        Assert.True(obligation.Holds);
        Assert.False(obligation.FuzzValidated);
        Assert.False(InductionFuzzFragment.Covers(spec, obligation));
        Assert.Contains(report.OutsideFragmentReasons, r => r.Contains("Gate.seen"));
    }

    [ExternalZ3Theory]
    [InlineData("call Bank.pay(id, true)")]
    [InlineData("call Bank.pay(id)")]
    public void MalformedCallIsNotAProof(string body)
    {
        var report = InductiveInvariantProver.Prove(Gate(body, Amount));
        Assert.Equal(InductionStatus.Unsupported, Assert.Single(report.Obligations).Status);
    }

    [ExternalZ3Fact]
    public void IllTypedProducerCannotHideAnEffectBehindAnUnreachableBranch()
    {
        var spec = Gate("if is_empty(p.amount) { call Bank.pay(id, 1) total = 0 }", Amount,
            """on r: Reset from Customer { emit Pay(id, "", id) -> Gate }""");
        var report = InductiveInvariantProver.Prove(spec);
        Assert.Equal(InductionStatus.Unsupported, Assert.Single(report.Obligations).Status);
    }
}
