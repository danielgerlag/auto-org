namespace AutoOrg.Verify;

public static class ActorPolicySources
{
    public const string BudgetModel = """
        org Budget version "1.0.0"
        msg Charge(id: Id)
        role Lead sla 1h timeout expire
        budget Cap { max_usd_per_correlation: 1.0 on_exceeded: escalate(Lead) }
        irreversible tool Ledger { charge(id: Id) -> Str }
        actor Desk[id: Id] {
          state { started = false }
          on c: Charge from Client { started = true call Ledger.charge(c.id) }
        }
        """;

    public const string RoleModel = """
        org Roles version "1.0.0"
        msg Start(id: Id, n: Int)
        role Finance sla 8h timeout expire
        role Legal sla 8h timeout expire
        role Audit sla 8h timeout expire
        approval Check(id: Id) { prompt "Proceed?" }
        decision Score(n: Int) -> Float utility {
          maximize + 1.0 * linear(n, 0..2000000)
        }
        actor Desk[id: Id] {
          state { score: Float = 0.0 ready = false }
          on m: Start from Client {
            let s = Score(m.n)
            score = s
            ready = s >= 0.000003
            assign Check(id) -> {Finance, Legal, Audit} on_hash id
          }
        }
        """;
}
