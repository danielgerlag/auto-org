using AutoOrg.Core;
using AutoOrg.Verify.Induction;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Inferred actor-to-actor sender contracts and end-to-end classification of induction counterexamples.</summary>
public sealed class SenderContractTests
{
    private static string Root => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private static InductionReport Prove(string source, int depth = 3) =>
        InductiveInvariantProver.Prove(AorgParser.Parse(source), new() { Solver = SmtSolverFactAttribute.Info, BmcDepth = depth });

    private const string Gate = """
        org Gate {
          msg Request(id: Id, amount: Int)
          msg Reviewed(id: Id, amount: Int)
          actor Intake keyed_by(id: Id) {
            state { seen: Bool = false }
            on r: Request from Customer {
              require !seen && r.amount > 0 && r.amount <= 2500
              seen = true
              emit Reviewed(id, r.amount) -> Payer
            }
          }
          actor Payer keyed_by(id: Id) {
            state { paid: Int = 0 }
            on m: Reviewed from Intake { paid = m.amount }
          }
          verify V { invariant Capped: always forall p in Payer: p.paid >= 0 && p.paid <= 2500 }
        }
        """;

    [SmtSolverFact]
    public void ReceiverAssumesTheSendersInferredContract()
    {
        var report = Prove(Gate);
        var proof = Assert.Single(report.Obligations);
        Assert.True(proof.Status == InductionStatus.Proved, proof.Detail);
        Assert.Contains("Intake→Reviewed", proof.Detail);
        Assert.True(proof.FuzzValidated);
        var contract = Assert.Single(report.InferredContracts);
        Assert.Equal(("Intake", "Reviewed", 1, 1), (contract.Sender, contract.MsgType, contract.Stratum, contract.Sites));
        Assert.Equal("m.amount > 0 && m.amount <= 2500", contract.Predicate);
        Assert.Equal(["Payer"], contract.Receivers);
    }

    [SmtSolverFact]
    public void UnprovableContractIsDropped_AndTheBugIsReproducedThroughTheProducer()
    {
        var report = Prove(Gate.Replace("require !seen && r.amount > 0 && r.amount <= 2500", "require !seen"));
        Assert.DoesNotContain(report.InferredContracts, c => c.Atoms.Any(a => a.Contains("2500", StringComparison.Ordinal)));
        var result = Assert.Single(report.Obligations);
        Assert.Equal(InductionStatus.Violated, result.Status);
        Assert.Contains("end-to-end", result.Detail);
        Assert.Equal(["Intake on r: Request from Customer", "Payer on m: Reviewed from Intake"], result.Trace!.Select(s => s.Handler));
    }

    [SmtSolverFact]
    public void ContractsAreNotAssumedWhenAnUnconstrainedSenderMayDeliver()
    {
        var report = Prove(Gate.Replace("on m: Reviewed from Intake", "on m: Reviewed from Intake | Partner"));
        Assert.Empty(report.InferredContracts);
        var result = Assert.Single(report.Obligations);
        // The external partner can send the violating payload itself, so no producer turn is needed.
        Assert.Equal(InductionStatus.Violated, result.Status);
        Assert.Single(result.Trace!);
    }

    [SmtSolverFact]
    public void StateDependentContractsUseTheSendersProvenInvariants()
    {
        var report = Prove("""
            org Ledger {
              msg Deposit(id: Id, amount: Int)
              msg Balance(id: Id, total: Int)
              actor Account keyed_by(id: Id) {
                state { total: Int = 0 }
                on d: Deposit from Customer {
                  require d.amount > 0 && total + d.amount <= 1000
                  total = total + d.amount
                }
                on timer Report { emit Balance(id, total) -> Auditor }
              }
              actor Auditor keyed_by(id: Id) {
                state { last: Int = 0 }
                on b: Balance from Account { last = b.total }
              }
              verify V {
                invariant Bounded: always forall a in Account: a.total >= 0 && a.total <= 1000
                invariant Seen: always forall x in Auditor: x.last <= 1000
              }
            }
            """);
        Assert.All(report.Obligations, o => Assert.True(o.Holds, $"{o.Subject}: {o.Status} {o.Detail}"));
        var contract = Assert.Single(report.InferredContracts);
        Assert.Equal(2, contract.Stratum);
        Assert.Contains("m.total <= 1000", contract.Predicate);
    }

    [SmtSolverFact]
    public void TraceWhoseInputNoProducerEmitsIsOnlyLocallyReachable()
    {
        // Intake forwards unchecked amounts only from its third request on, beyond a one-step producer search.
        var report = Prove(Gate
            .Replace("state { seen: Bool = false }", "state { seen: Bool = false n: Int = 0 }")
            .Replace("require !seen && r.amount > 0 && r.amount <= 2500\n      seen = true\n      emit Reviewed(id, r.amount) -> Payer",
                "n = n + 1\n      if n >= 3 { emit Reviewed(id, r.amount) -> Payer } else { require r.amount > 0 && r.amount <= 2500\n emit Reviewed(id, r.amount) -> Payer }"),
            depth: 1);
        var result = Assert.Single(report.Obligations);
        Assert.Equal(InductionStatus.LocallyReachable, result.Status);
        Assert.Contains("No trace from world inputs makes Intake emit Reviewed", result.Detail);
        Assert.Contains("guard its `emit Reviewed`", result.Detail);
        Assert.Single(result.Trace!);
    }

    [SmtSolverFact]
    public void ApprovalGateWalkthroughProvesWithInferredContracts()
    {
        var spec = AorgParser.ParseFile(Path.Combine(Root, "examples", "VerificationWalkthrough", "05-approval-gate-pass.aorg"));
        var report = InductiveInvariantProver.Prove(spec, new() { Solver = SmtSolverFactAttribute.Info });
        Assert.True(report.Passed, string.Join("\n", report.Obligations.Select(o => $"{o.Subject}: {o.Status} {o.Detail}")));
        Assert.All(report.Obligations, o => Assert.True(o.FuzzValidated));
        Assert.Contains(report.InferredContracts, c => c is { Sender: "Intake", MsgType: "PayoutReviewed" });
    }

    [SmtSolverFact]
    public void SenderContractsWalkthrough_ProvesTheGuardedFlowAndLocalizesTheOther()
    {
        var path = Path.Combine(Root, "examples", "VerificationWalkthrough", "07-sender-contracts.aorg");
        var spec = AorgParser.ParseFile(path);
        Assert.True(AutoOrg.Verify.OrgModelChecker.Verify(spec, spec.Verifications.Single()).Passed);
        var report = InductiveInvariantProver.Prove(spec, new() { Solver = SmtSolverFactAttribute.Info });
        var checkedRefunds = Assert.Single(report.Obligations, o => o.Subject == "CheckedRefunds.CheckedWithinLimit");
        Assert.True(checkedRefunds is { Status: InductionStatus.Proved, FuzzValidated: true }, checkedRefunds.Detail);
        var credit = Assert.Single(report.Obligations, o => o.Subject == "CreditRefunds.CreditWithinLimit");
        Assert.Equal(InductionStatus.LocallyReachable, credit.Status);
        Assert.Contains("`amount_usd <= 500`", credit.Detail);

        // Declaring the sender's own limit lets the prover infer the bound from it.
        var fixedSource = File.ReadAllText(path).Replace("    invariant CheckedWithinLimit",
            "    invariant CreditStaysWithinLimit: always forall d in CreditDesk: d.credit_usd >= 0 && d.credit_usd <= 500\n    invariant CheckedWithinLimit");
        var fixedReport = Prove(fixedSource);
        Assert.True(fixedReport.Passed, string.Join("\n", fixedReport.Obligations.Select(o => $"{o.Subject}: {o.Status} {o.Detail}")));
        Assert.Contains(fixedReport.InferredContracts, c => c is { Sender: "CreditDesk", Stratum: 2 });
    }
}
