using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoOrg.Verify;

/// <summary>The appliance returns observations, not verdicts. This is a grain profile, not the portable TCK.</summary>
public static class OrleansCertificationHarness
{
    private sealed record Check(string Id, string Field, string Rule, object Expected, string? Operation = null);
    private sealed record Probe(string Name, params Check[] Checks);

    private static readonly Probe[] Probes =
    [
        new("recovery",
            new("O1.1", "duplicate", "Reactivation preserves processed IDs", new { outcome = "DuplicateIgnored", hits = "1", calls = 0 }),
            new("O1.2", "keys", "Irreversible calls use the committed execution keys",
                new[] { "Recovery:Desk:K:work:1", "Recovery:Desk:K:work:2" }),
            new("O1.3", "recovery", "A stranded turn drains once in order after deactivation",
                new { before = 2, callsBeforeReactivation = 0, delivered = new[] { "first", "second" }, pending = 0, dead = 0 }),
            new("O1.4", "reminder", "A registered one-shot reminder wakes a deactivated grain and unregisters",
                new { registered = true, ticks = "1", remaining = false }),
            new("O1.5", "outboxWake", "The durable outbox reminder survives deactivation and clears after delivery",
                new { registered = true, calls = 2, remaining = false })),
        new("upgrade",
            new("O2.1", "migration", "Migration keeps state and executes the new law after deactivation",
                new { migrated = true, previous = "1", current = "3", duplicate = "DuplicateIgnored" }),
            new("O2.2", "memory", "The upgraded grain revokes append even while the host still grants it",
                new { entries = new[] { "before" }, dead = new[] { "append_memory", "emit" }, outputs = new[] { "before" } })),
        new("policy",
            new("O3.1", "refused", "Strict policy rejects an unsigned migration and stops a grain with unsigned stored law",
                new { migration = "OrgBundleIntegrityException", turn = "ActorBundleRejectedException",
                    flush = "ActorBundleRejectedException", reminder = "ActorBundleRejectedException" }),
            new("O3.2", "held", "No delivery or retry until a trusted migration releases the original outbox",
                new { held = new[] { "stored:irreversible_tool:0" }, calls = 0, released = new[] { "stored" }, pending = 0 }),
            new("O3.3", "startup", "Strict settings refuse an unsigned bundle and an untrusted signer",
                new { unsigned = "OrgBundleIntegrityException", untrusted = "OrgBundleIntegrityException" })),
        new("decisions",
            new("O4.1", "routes", "Stateful, reentrant and stateless grains use the bound threshold",
                new[] { "Desk:Review", "Queue:Review", "Relay:Review" }),
            new("O4.2", "shadow", "The shadow diverges without another lookup or output",
                new { divergences = new[] { "Desk", "Queue", "Relay" }, calls = new[] { "Desk", "Queue", "Relay" }, outputs = 3 }),
            new("O4.3", "recording", "Replay captures the actual lookup result for each turn",
                new[] { "Desk:Desk:ok", "Queue:Queue:ok", "Relay:Relay:ok" })),
        new("limits",
            new Check("O5.1", "busy", "A saturated target defers without spending attempts, then delivers once",
                new { waiting = new[] { new { attempts = 0, error = (string?)null } }, started = 1, concurrent = 1,
                    calls = new[] { "A", "B", "C" }, hits = "1" })),
        new("hops",
            new("O6.1", "actors", "Grain-to-grain delivery stops at the configured hop",
                new { turns = 3, dropped = new[] { "Left[K] dropped emit Ping -> Right at hop 3 (max_hops=2)" } }, "actor-hops"),
            new("O6.2", "agents", "Agent-only delivery stops at the configured hop",
                new { turns = 3, dropped = new[] { "Agent:Relay dropped emit Pass -> Mirror at hop 3 (max_hops=2)" } }, "agent-hops")),
        new("agents",
            new("O7.1", "privateMemory", "Agents cannot read or overwrite a sibling's private memory",
                new { first = new[] { "k: One" }, second = new[] { "k: Two" }, read = "MemoryAccessDeniedException", write = "MemoryAccessDeniedException" }),
            new("O7.2", "failure", "A permanent model failure escalates once and is acknowledged",
                new { errors = 1, escalated = 1, roles = new[] { "Lead:failure:ModelError" }, pending = 0, dead = 0 })),
        new("budget",
            new Check("O8.1", "budget", "Keys share a correlation budget; a refused call never reaches the tool",
                new { calls = new[] { "A", "C" }, spent = 0.10, breached = true, control = false,
                    escalations = new[] { "Lead:cap:BudgetExceeded" }, dead = new[] { "charge-B" } })),
        new("retry",
            new Check("O9.1", "window", "An irreversible call retries before 23 hours but not at the boundary",
                new { calls = new[] { "early", "early", "late" },
                    keys = new[] { "Retry:Desk:early:early:1", "Retry:Desk:early:early:1", "Retry:Desk:late:late:1" },
                    pending = 0, dead = new[] { "late" } }),
            new("O9.2", "external", "A tool-free emit cannot schedule another retry beyond 23 hours",
                new { attempts = 2, scheduled = new[] { true }, pending = 0, dead = new[] { "emit:2" } }),
            new("O9.3", "order", "A later turn cannot overtake a tool call waiting for retry",
                new { waiting = new[] { "first:1", "second:0" },
                    keys = new[] { "Retry:Desk:ordered:first:1", "Retry:Desk:ordered:first:1", "Retry:Desk:ordered:second:1" },
                    pending = 0, dead = 0 }),
            new("O9.4", "confirmation", "Only confirmed requeue repeats an expired call with its original key",
                new { refused = "NeedsConfirmation", unconfirmedCalls = 0, held = 1, confirmed = "Done",
                    keys = new[] { "Retry:Desk:late:late:1" }, pending = 0, dead = 0 }),
            new("O9.5", "limited", "Unknown failures stop after eight attempts",
                new { calls = 8, pending = 0, dead = new[] { new { attempts = 8, limited = 8 } } })),
        new("reentrant",
            new Check("O10.1", "concurrent", "Concurrent copies of a suspended reentrant turn commit one set of effects",
                new { winner = "Committed", resumed = "DuplicateIgnored", hits = "1", queued = new[] { "same" },
                    outputs = new[] { "Done" }, pending = 0, dead = 0 }))
    ];

    public static async Task<CertificationReport> RunAsync(IRuntimeTckAdapter adapter, CancellationToken ct, string? filter = null)
    {
        var selected = Select(filter);
        var clock = Stopwatch.StartNew();
        var suites = new List<CertificationSuiteResult>();
        bool restart = false;
        foreach (var (probe, index) in selected)
        {
            var checks = new List<CertificationCheckResult>();
            foreach (var operation in probe.Checks.GroupBy(c => c.Operation ?? probe.Name))
            {
                ct.ThrowIfCancellationRequested();
                TckResponse response;
                try
                {
                    if (restart && adapter is StdioRuntimeTckAdapter process) process.Restart();
                    restart = false;
                    response = await adapter.InvokeAsync(operation.Key, new() { ["protocol"] = RuntimeCertificationHarness.ProtocolVersion }, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    var detail = await RuntimeCertificationHarness.FailureAsync(adapter, ex);
                    restart = true;
                    foreach (var check in operation)
                        checks.Add(new(check.Id, check.Rule, false, detail, NotRun: check != operation.First()));
                    continue;
                }
                foreach (var check in operation)
                {
                    var actual = response.Result?[check.Field];
                    var expected = JsonSerializer.SerializeToNode(check.Expected);
                    bool passed = response.Ok && JsonNode.DeepEquals(expected, actual);
                    var observed = response.Ok ? actual?.ToJsonString() ?? $"missing {check.Field}" : response.Describe();
                    var detail = passed ? observed : $"Expected {expected!.ToJsonString()}, got {observed}";
                    checks.Add(new(check.Id, check.Rule, passed, detail));
                }
            }
            suites.Add(new(index, probe.Name, probe.Name, checks.All(c => c.Passed), checks));
        }
        var results = suites.SelectMany(s => s.Checks).ToArray();
        return new("Orleans local silo", RuntimeCertificationHarness.ProtocolVersion, results.All(c => c.Passed),
            results.Count(c => c.Passed), results.Length, clock.ElapsedMilliseconds, suites, Partial: filter is not null)
        {
            Profile = "orleans",
            NotApplicable = NotApplicable
        };
    }

    public static Dictionary<string, string[]> Operations => Probes
        .SelectMany(p => p.Checks.Select(c => (Op: c.Operation ?? p.Name, c.Id)))
        .GroupBy(c => c.Op).ToDictionary(g => g.Key, g => g.Select(c => c.Id).ToArray());

    public static string SuiteNames => string.Join(", ", Probes.Select((p, i) => $"{i + 1} ({p.Name})"));

    public static void ValidateSuite(string? filter) => Select(filter);

    private static (Probe Probe, int Number)[] Select(string? filter)
    {
        var selected = Probes.Select((p, i) => (Probe: p, Number: i + 1))
            .Where(p => filter is null || filter.Equals(p.Probe.Name, StringComparison.OrdinalIgnoreCase) || filter == p.Number.ToString()).ToArray();
        return selected.Length > 0 ? selected : throw new ArgumentException($"Unknown Orleans suite '{filter}'. Valid suites: {SuiteNames}");
    }

    private static IReadOnlyList<string> NotApplicable { get; } =
    [
        "Portable suite 4: File-store batch import doesn't apply: grains persist Orleans records, not portable actor files.",
        "Portable suite 11: Sub-minute reminder timing doesn't apply: Orleans enforces a one-minute minimum; the profile delivers a registered tick.",
        "Portable suite 13: max_waiters_per_key doesn't apply: Orleans owns the grain queue and the host rejects this setting."
    ];
}
