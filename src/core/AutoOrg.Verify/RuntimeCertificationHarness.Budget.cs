using System.Text.Json.Nodes;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class RuntimeCertificationHarness
{
    private static async Task RunBudgetAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, string tmpDir, CancellationToken ct)
    {
        const string source = """
            org TckBudget version "1.0.0"
            msg Charge(id: Id)
            role RiskLead sla 1h timeout expire
            budget TightCap {
              max_usd_per_correlation: 0.15
              on_exceeded: escalate(RiskLead)
            }
            irreversible tool LedgerApi { charge(id: Id) -> Str }
            actor Desk[id: Id] {
              state { started: Bool = false }
              on c: Charge from Client {
                started = true
                call LedgerApi.charge(id)
              }
            }
            """;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "TCK"));
        var bindings = Path.Combine(tmpDir, "budget.toml");
        File.WriteAllText(bindings, "[tools.LedgerApi]\nbackend = \"native\"\ncost_usd_per_call = 0.10\n");

        static JsonObject Charge(string correlation, string id) => new()
        {
            ["correlationId"] = correlation, ["envelopeId"] = $"charge-{id}", ["sender"] = "Client",
            ["target"] = "Desk", ["msgType"] = "Charge", ["payload"] = new JsonObject { ["id"] = id }
        };
        // Different actor keys must share one balance, while a new correlation still has its own.
        var response = await adapter.InvokeAsync("budget_test", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundle), ["bindingsPath"] = bindings,
            ["envelopes"] = new JsonArray(Charge("cap", "A"), Charge("cap", "B"), Charge("control", "C"))
        }, ct).ConfigureAwait(false);
        var run = new EventsRun(response);
        var budgets = response.Result?["budgets"]?.AsArray();
        bool Spent(string correlation, bool breached) => budgets?.Count(s =>
            s?["correlationId"]?.ToString() == correlation && s["totalUsd"]?.GetValue<double>() == 0.10
            && s["reservedUsd"]?.GetValue<double>() == 0 && s["breached"]?.GetValue<bool>() == breached
            && (!breached || (s["breachedBudgetName"]?.ToString() == "TightCap"
                && s["onExceededAction"]?.ToString() == "escalate" && s["escalateRole"]?.ToString() == "RiskLead"))) == 1;
        bool Charged(string correlation, string id) => run.ToolCalls.Any(c => c["correlationId"]?.ToString() == correlation
            && c["tool"]?.ToString() == "LedgerApi" && c["op"]?.ToString() == "charge" && c["args"]?["id"]?.ToString() == id);
        bool passed = run.Valid && budgets?.Count == 2 && Spent("cap", true) && Spent("control", false)
            && run.ToolCalls.Count == 2 && Charged("cap", "A") && Charged("control", "C")
            && run.FailedBatch("charge-B", "cap", dead: true, delivered: 0)
            && run.Escalations is ["RiskLead:cap:BudgetExceeded"]
            && run.Count("BUDGET_EXCEEDED") == 1 && run.Events.Any(e => e["eventKind"]?.ToString() == "BUDGET_EXCEEDED"
                && e["correlationId"]?.ToString() == "cap" && e["principal"]?.ToString() == "Budget:TightCap");
        checks.Add(new("10.1", "The engine refuses an over-budget call before dispatch and escalates only the breached correlation",
            passed, passed ? "cap breached -> RiskLead; A and C charged $0.10 each" : $"Expected only cap breached; {response.Describe()}"));
    }
}
