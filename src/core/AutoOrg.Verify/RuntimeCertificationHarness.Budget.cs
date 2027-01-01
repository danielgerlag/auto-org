using System.Text.Json.Nodes;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class RuntimeCertificationHarness
{
    private static async Task RunBudgetAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, string tmpDir, CancellationToken ct)
    {
        const string template = """
            org TckBudget version "1.0.0"
            msg Charge(id: Id)
            msg Question(id: Id, body: Str)
            msg Answer(id: Id, text: Str)
            role RiskLead sla 1h timeout expire
            budget TightCap {
              max_usd_per_correlation: 0.15
              max_tokens_per_correlation: 200
              on_exceeded: ACTION
            }
            irreversible tool LedgerApi { charge(id: Id) -> Str }
            actor Desk[id: Id] {
              state { started: Bool = false }
              on c: Charge from Client {
                started = true
                call LedgerApi.charge(id)
              }
            }
            agent Helper {
              model "worker" turns 4
              receives Question
              emits Answer -> External
              escalates RiskLead
              "Answer the question."
            }
            """;
        await using var model = new TckModelServer();
        var bindings = Path.Combine(tmpDir, "budget.toml");
        File.WriteAllText(bindings, $"""
            [tools.LedgerApi]
            backend = "native"
            cost_usd_per_call = 0.10
            [openrouter]
            api_key = "tck"
            base_url = "{model.BaseUrl}"
            [models.tiers.worker]
            provider = "openrouter"
            deployment = "{TckModelServer.Answer}"
            input_usd_per_1m = 10.0
            output_usd_per_1m = 20.0
            """);

        static JsonObject Charge(string correlation, string id) => new()
        {
            ["correlationId"] = correlation, ["envelopeId"] = $"charge-{id}", ["sender"] = "Client",
            ["target"] = "Desk", ["msgType"] = "Charge", ["payload"] = new JsonObject { ["id"] = id }
        };
        static JsonObject Question(int n) => new()
        {
            ["correlationId"] = "model", ["envelopeId"] = $"question-{n}", ["sender"] = "Client",
            ["target"] = "Helper", ["msgType"] = "Question", ["payload"] = new JsonObject { ["id"] = "A", ["body"] = "help" }
        };

        var failures = new List<string>();
        foreach (var action in new[] { "escalate(RiskLead)", "halt" })
        {
            var source = template.Replace("ACTION", action, StringComparison.Ordinal);
            var bundle = OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "TCK"));
            int before = model.CallsTo(TckModelServer.Answer);
            // A and B share a balance across keys. A fresh correlation can still spend. The first
            // agent turn consumes 220 tokens, so the second must not reach the model server.
            var response = await adapter.InvokeAsync("budget_test", new JsonObject
            {
                ["bundle"] = ParseBundleObj(bundle), ["bindingsPath"] = bindings,
                ["envelopes"] = new JsonArray(Charge("cap", "A"), Charge("cap", "B"), Charge("control", "C"), Question(1), Question(2))
            }, ct).ConfigureAwait(false);
            int calls = model.CallsTo(TckModelServer.Answer) - before;
            var run = new EventsRun(response);
            var budgets = response.Result?["budgets"]?.AsArray();
            bool Spent(string correlation, double usd, int tokens) => budgets?.Count(s =>
                s?["correlationId"]?.ToString() == correlation && s["totalUsd"] is { } cost && Math.Abs(cost.GetValue<double>() - usd) < 1e-9
                && s["reservedUsd"]?.GetValue<double>() == 0 && s["totalTokens"]?.GetValue<int>() == tokens) == 1;
            bool Charged(string correlation, string id) => run.ToolCalls.Any(c => c["correlationId"]?.ToString() == correlation
                && c["tool"]?.ToString() == "LedgerApi" && c["op"]?.ToString() == "charge" && c["args"]?["id"]?.ToString() == id);
            // A host may log both crossing the cap and denying the following turn.
            var breaches = run.Events.Where(e => e["eventKind"]?.ToString() == "BUDGET_EXCEEDED").ToList();
            bool passed = run.Valid && budgets?.Count == 3 && Spent("cap", 0.10, 0) && Spent("control", 0.10, 0) && Spent("model", 0.0024, 220)
                && run.ToolCalls.Count == 2 && Charged("cap", "A") && Charged("control", "C")
                && run.ToolCalls.Select(c => c["idempotencyKey"]?.GetValue<string>()).Where(k => !string.IsNullOrWhiteSpace(k)).Distinct().Count() == 2
                && run.FailedBatch("charge-B", "cap", dead: true, delivered: 0)
                && calls == 2 && run.Count("AGENT_RUN") == 1 && run.Answers("model", 1, "Helper")
                && breaches.All(e => e["principal"]?.ToString() == "Budget:TightCap")
                && breaches.Select(e => e["correlationId"]?.ToString()).ToHashSet().SetEquals(["cap", "model"])
                && (action == "halt" ? run.Escalations.Count == 0 : run.Escalations.Order().SequenceEqual(["RiskLead:cap:BudgetExceeded", "RiskLead:model:BudgetExceeded"]));
            if (!passed)
                failures.Add($"{action}: expected only cap and model breached; model calls={calls}; {run.Summary}; budgets={budgets?.ToJsonString()}; calls={response.Result?["toolCalls"]?.ToJsonString()}");
        }
        checks.Add(new("10.1", "Tool USD and model token caps stop further work and honor halt versus escalation",
            failures.Count == 0, failures.Count == 0 ? "Only A and C charged; one model turn; halt and escalate(RiskLead) honored" : string.Join("; ", failures)));
    }
}
