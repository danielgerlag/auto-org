using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class RuntimeCertificationHarness
{
    private const string RecoveryLaw = """
        org Recovery version "1.0"
          msg Start(id: Id)
          irreversible tool Bank { pay(n: Int) -> Str }
          actor Desk[id: Id] {
            state { count: Int = 0 }
            on s: Start from Client {
              count = count + 1
              call Bank.pay(1)
              call Bank.pay(2)
              call Bank.pay(3)
            }
          }
        """;

    private static async Task RecoveryChecksAsync(IRuntimeTckAdapter adapter, int suite,
        List<CertificationCheckResult> checks, CancellationToken ct)
    {
        var bundle = OrgBundle.Build(AorgParser.Parse(RecoveryLaw), RecoveryLaw,
            new ProofAttestation("dev_bfs", true, 1, 1, [], "TCK"));
        async Task Check(string id, string name, string mode, object expected)
        {
            var response = await adapter.InvokeAsync("run_recovery", new JsonObject
                { ["bundle"] = ParseBundleObj(bundle), ["mode"] = mode }, ct);
            var wanted = JsonSerializer.SerializeToNode(expected);
            var ok = response.Ok && JsonNode.DeepEquals(wanted, response.Result);
            checks.Add(new(id, name, ok, ok ? "" : $"Expected {wanted}, received {response.Describe()}"));
        }
        if (suite == 4)
        {
            await Check("4.3", "An unsent call cannot be confirmed", "unsent",
                new { eligible = false, change = "nofailedcall", pending = 1 });
            await Check("4.4", "Late progress and earlier replay preserve failure age", "late",
                new { first = 100, cutoff = 82900, cursor = 1, key = "k2", attempts = 3 });
            await Check("4.5", "Stale leases and stale operator versions cannot mutate work", "fence",
                new { checkpoint = false, acknowledged = false, competing = "delivering",
                    confirm = "changed", discard = "changed", unchanged = true });
            return;
        }
        await Check("13.17", "Confirm an ambiguous second call after an unsent first failure", "confirm",
            new { eligible = true, change = "done", keys = new[] { "k3" }, pending = 0, audit = new[] { "OUTBOX_CALL_CONFIRMED" } });
        await Check("13.18", "Authorized retry retains the original execution key", "retry",
            new { eligible = true, change = "done", keys = new[] { "k2", "k3" }, pending = 0, audit = new[] { "OUTBOX_BATCH_REQUEUED" } });
        await Check("13.19", "Discard removes the entire remaining suffix", "discard",
            new { eligible = true, change = "done", keys = Array.Empty<string>(), pending = 0, audit = new[] { "OUTBOX_BATCH_DISCARDED" } });
    }
}
