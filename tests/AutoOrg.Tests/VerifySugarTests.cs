using AutoOrg.Core;

namespace AutoOrg.Tests;

public sealed class VerifySugarTests
{
    [Fact]
    public void ScopedClaimsResolveForwardDeclaredFieldsWithoutCapturingSymbols()
    {
        var spec = AorgParser.Parse("""
            org Desk
            verify V {
              for Gate {
                invariant Safe: paid && abs(amount) > 100 implies Manager in approvals
                invariant NoCapture: self in {self} && !escalated
                whenever Drains: remaining > 0 eventually remaining == 0 decreases remaining under fair_delivery Tick
                whenever Soon: !paid eventually paid within 2 steps
              }
            }
            role Manager
            role self
            msg Tick(id: Id)
            actor Gate[id: Id] {
              state { paid = false amount = 0 approvals: Set<Role> = {} remaining = 0 }
              on Tick from Gate { remaining = remaining - 1 }
            }
            """);

        Assert.Empty(ProofReferenceBinder.Analyze(spec));
        var verify = Assert.Single(spec.Verifications);
        var safe = verify.Invariants[0];
        Assert.Equal("Gate", safe.TargetCollection);
        var v = safe.QuantifierVar;
        Assert.Equal($"({v}.paid && abs({v}.amount) > 100) implies (Manager in {v}.approvals)", AorgSyntax.Print(safe.Predicate));
        Assert.NotEqual("self", verify.Invariants[1].QuantifierVar);
        var drains = verify.Responses![0];
        Assert.Equal($"{drains.QuantifierVar}.remaining > 0", AorgSyntax.Print(drains.Trigger));
        Assert.Equal($"{drains.QuantifierVar}.remaining == 0", AorgSyntax.Print(drains.Response));
        Assert.Equal(new ResponseRanking("remaining", "Tick"), drains.Ranking);
        Assert.Equal(2, verify.Responses[1].WithinSteps);
    }

    [Fact]
    public void EffectsUseAllParametersOfTheNamedOperationInDeclarationOrder()
    {
        var spec = AorgParser.Parse("""
            org Desk
            verify V {
              effect Payment.issue_refund from Gate {
                invariant RequiresApproval: amount > 100 implies !(!approved_by(Manager))
                invariant MatchesRecord: state.paid && amount == state.amount
                at_most_once OneRefundPerTicket by ticket_id
              }
            }
            irreversible tool Payment {
              cancel(ticket_id: Id)
              issue_refund(ticket_id: Id, amount: Int, memo: Str)
            }
            role Manager
            approval Refund {}
            actor Gate[ticket_id: Id] { state { paid = false amount = 0 } }
            """);

        Assert.Empty(ProofReferenceBinder.Analyze(spec));
        var effects = Assert.Single(spec.Verifications).EffectList;
        Assert.All(effects, e => Assert.Equal(["ticket_id", "amount", "memo"], e.Arguments));
        var implication = Assert.IsType<BinaryExpr>(effects[0].Predicate);
        var outer = Assert.IsType<UnaryExpr>(implication.Right);
        var inner = Assert.IsType<UnaryExpr>(outer.Operand);
        var approval = Assert.IsType<CallExpr>(inner.Operand);
        Assert.Equal(["Manager", "ticket_id", "amount", "memo"], approval.Args.Cast<IdentExpr>().Select(id => id.Name));
        Assert.Equal("state.paid && amount == state.amount", AorgSyntax.Print(effects[1].Predicate!));
        Assert.Equal("ticket_id", effects[2].KeyArgument);
        Assert.Null(effects[2].Predicate);
    }

    [Fact]
    public void InputFairnessAndScalarOptionsKeepTheExistingVerificationSemantics()
    {
        var spec = AorgParser.Parse("""
            org Desk
            verify V {
              input Customer: Order -> Gate fair
              input BackOffice: Order -> Gate optional
              bounds {
                Id: {"A"} Order.amount: {-10, 20}
                max_mailboxes: 4 auto_domains: false agent_step_cost_usd: 0.25 fair_delivery_per_key: true
              }
              invariant Budget: agent_steps <= 4
              temporal Done: eventually forall g in Gate: g.paid
            }
            msg Order(id: Id, amount: Int)
            actor Gate[id: Id] { state { paid = false } }
            """);

        Assert.Empty(ProofReferenceBinder.Analyze(spec));
        var verify = Assert.Single(spec.Verifications);
        Assert.False(verify.ExternalEmits[0].Optional);
        Assert.True(verify.ExternalEmits[1].Optional);
        Assert.Equal(new object[] { -10, 20 }, verify.Bounds["Order.amount"]);
        Assert.Equal(4, Assert.Single(verify.Bounds["MaxMailboxes"]));
        Assert.Equal(false, Assert.Single(verify.Bounds["AutoDomains"]));
        Assert.Equal(0.25, Assert.Single(verify.Bounds["AgentStepCostUsd"]));
        Assert.True(verify.FairDeliveryPerKey);
    }

    [Fact]
    public void InvalidProofReferencesPointToTheOriginalTokens()
    {
        const string source = """
            org Desk
            verify V {
              for Gaet { invariant Missing: false }
              for Gate { invariant Typo: paid || paidd }
              effect Pay.send from Gate {
                invariant Consent: true || approved_by(Manger)
              }
            }
            actor Gate[id: Id] { state { paid = false } }
            irreversible tool Pay { send(id: Id) }
            approval Refund {}
            """;
        var errors = ProofReferenceBinder.Analyze(AorgParser.Parse(source));
        var lines = source.Split('\n');
        Assert.Equal(["Gaet", "paidd", "approved_by(Manger)"], errors.Select(e =>
        {
            Assert.Equal("AORG030", e.Diagnostic.Code);
            var location = Assert.IsType<SourceSpan>(e.Diagnostic.Location);
            return lines[location.Line - 1][(location.Column - 1)..(location.EndColumn - 1)];
        }));
    }

    [Theory]
    [InlineData("world_emit Client: Order -> Gate")]
    [InlineData("bounds { MaxMailboxes: {4} }")]
    [InlineData("bounds { max_mailboxes: {4} }")]
    [InlineData("bounds { amount: 10 }")]
    [InlineData("invariant Safe: always (true)")]
    [InlineData("effect Safe: always on Pay.send(id) from Gate: true")]
    [InlineData("effect Pay.send from Gate { invariant Safe: approved_by(Manager, id) }")]
    public void RejectsLegacyOrAmbiguousForms(string clause) =>
        Assert.Throws<FormatException>(() => AorgParser.Parse($"org Desk verify V {{ {clause} }}"));
}
