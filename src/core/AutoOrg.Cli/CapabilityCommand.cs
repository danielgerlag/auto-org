using System.Text.Json;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

internal static class CapabilityCommand
{
    internal const string Usage = "aorg certify --capabilities (--builtin dotnet|orleans | --adapter <command>) [--timeout-ms N] [--json]";
    private sealed record Entry(string Capability, string[] Operations, string[] Checks, string Status, string Action);
    private static readonly (string Cap, string Ops)[] Portable =
    [
        ("bundle","verify_bundle"), ("kernel","step_turn"), ("hot_swap","hot_swap"),
        ("crash_recovery","recover_outbox run_recovery"), ("memory","memory_test memory_upgrade_test"),
        ("bindings","validate_bindings"), ("crypto","verify_crypto"), ("shadow","shadow_turn"),
        ("topology","build_topology"), ("budget migration","budget_test migrate_test"),
        ("actor_features","actor_features_test"), ("ingress_inbox","inbox_admit inbox_codec inbox_drain_step inbox_receipt_id inbox_status ingress_lane"),
        ("internal_delivery","internal_delivery_test run_recovery"),
        ("sandboxes","sandbox_acquire sandbox_destroy sandbox_op sandbox_proxy_check sandbox_snapshot workspace_binding_test workspace_lock_test"),
        ("runtime_events","runtime_events_test")
    ];

    internal static string[] Required(IEnumerable<int> suites) =>
        suites.SelectMany(n => Portable[n - 1].Cap.Split(' ')).ToArray();

    internal static async Task<int> RunAsync(string? builtin, string? command, string? milliseconds, bool json,
        TextWriter output, CancellationToken ct, Func<TimeSpan, IRuntimeTckAdapter>? server = null)
    {
        if (builtin is not (null or "dotnet" or "orleans") || !int.TryParse(milliseconds ?? "30000", out int ms) || ms <= 0)
            throw new ArgumentException(Usage);
        var orleans = builtin == "orleans";
        string runtime = builtin ?? "external";
        var entries = new List<Entry>();
        var dependencies = new List<Entry>();
        string? error = null;
        var timeout = TimeSpan.FromMilliseconds(ms);
        try
        {
            await using IRuntimeTckAdapter peer = builtin switch
            {
                "orleans" => server?.Invoke(timeout) ?? AorgCliRunner.OrleansAdapter(timeout),
                "dotnet" => CertificationWorker.Start(timeout),
                _ => new StdioRuntimeTckAdapter(command!, timeout: timeout)
            };
            var hello = await RuntimeCertificationHarness.HelloAsync(peer, ct);
            runtime = hello.Runtime;
            var caps = hello.Capabilities;
            if (string.IsNullOrWhiteSpace(runtime) || caps.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException();
            void Map(string name, string ops, string[] ids)
            {
                bool supported = caps.Remove(name);
                entries.Add(new(name, ops.Split(' '), ids, supported ? "supported" : "unsupported",
                    supported ? "" : $"Implement and advertise {name} in hello."));
            }
            if (orleans)
                foreach (var (op, ids) in OrleansCertificationHarness.Operations) Map(op, op, ids);
            else
            {
                for (int i = 0; i < Portable.Length; i++)
                    foreach (var name in Portable[i].Cap.Split(' '))
                        Map(name, name switch { "budget" => "budget_test", "migration" => "migrate_test", _ => Portable[i].Ops },
                            name switch { "budget" => ["10.1"], "migration" => ["10.2", "10.3"], _ => RuntimeCertificationHarness.CheckIds(i + 1) });
                Map("run_scenario", "run_scenario", ["compare"]);
                Map("handoff_postgres", "--handoff-v1", ["interoperable"]);
            }
            Map("run_model", "run_model", ["model"]);
            foreach (var name in caps.Order()) entries.Add(new(name, [], [], "unknown", "No TCK mapping."));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            error = ex switch
            {
                TimeoutException => "hello timed out. Check the adapter or increase --timeout-ms.",
                System.ComponentModel.Win32Exception => orleans ? "Install aorg-server next to aorg or on PATH." : "Install the adapter executable on PATH.",
                InvalidOperationException when ex.Message.StartsWith("Expected TCK protocolVersion") => ex.Message,
                _ when ex.Message.Contains("exited") => "Adapter exited. Check required runtime packages and executable.",
                _ => "Malformed hello. Supply runtime, protocolVersion and a capabilities array."
            };
        }
        void Require(string profile, string variable) => dependencies.Add(new(variable, [], [profile],
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)) ? "unavailable" : "configured",
            $"Set {variable} for a disposable provider. Connectivity is untested."));
        if (orleans) Require("distributed", "AUTOORG_ORLEANS_REDIS");
        else
        {
            Require("interoperable", "AUTOORG_PERSISTENCE_POSTGRES");
            Require("interoperable", "AUTOORG_PERSISTENCE_POSTGRES_DSN");
            dependencies.Add(new("autoorg-core[postgres]", [], ["interoperable"], "unknown", "Install with Python on PATH."));
        }
        string[] profiles = orleans ? ["orleans", "distributed"] : ["portable", "durable", "interoperable", "integration"];
        string[] constraints = orleans
            ? ["Loopback only. Durable faults require two silos.", "Reminders require at least one minute. Watch and webhook assignments are unsupported."]
            : ["Scripted bindings only. Live integrations require explicit provider configuration.", "Takeover requires two distinct handoff peers."];
        var protocol = RuntimeCertificationHarness.ProtocolVersion;
        if (json) output.WriteLine(JsonSerializer.Serialize(new { runtime, protocol, profiles, entries, dependencies, constraints, error },
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        else
        {
            output.WriteLine($"{runtime} | TCK {protocol} | {string.Join(", ", profiles)}");
            if (error != null) output.WriteLine($"Unavailable: {error}");
            foreach (var e in entries.Concat(dependencies))
                output.WriteLine($"{e.Status} {e.Capability} {string.Join(" ", e.Operations)} [{string.Join(",", e.Checks)}] {e.Action}");
            foreach (var line in constraints) output.WriteLine(line);
        }
        return error == null ? 0 : 1;
    }
}
