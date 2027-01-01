using System.Text.Json.Nodes;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class RuntimeCertificationHarness
{
    private const string MemorySpec = """
        org MemoryCert version "1.0.0"
        msg RecordNote(id: Id, note: Str)
        role Lead sla 1h timeout expire
        memory SharedPlaybook : kv Internal
        memory AuditTrail : log Internal
        group Authors { SharedPlaybook: read | propose }
        group Readers { SharedPlaybook: read AuditTrail: read }
        group Editors { SharedPlaybook: read | curate AuditTrail: append }
        agent WorkerAgent {
          model "offline" turns 4
          memory Authors
          private_memory { scratch : kv }
          receives RecordNote
          escalates Lead
          "Propose notes."
        }
        agent OtherAgent {
          model "offline" turns 4
          memory Readers
          private_memory { scratch : kv }
          receives RecordNote
          escalates Lead
          "Review notes."
        }
        actor Editor[id: Id] {
          memory Editors
          state { count: Int = 0 }
          on n: RecordNote from Client {
            count = count + 1
            curate SharedPlaybook(n.note)
            append AuditTrail(n.note)
          }
        }
        actor Reader[id: Id] {
          memory Readers
          state { count: Int = 0 }
          on n: RecordNote from Client {
            count = count + 1
            append AuditTrail(n.note)
          }
        }
        """;

    private static bool MemoryRows(JsonNode? rows, params string[] expected)
        => rows is JsonArray list && list.Select(row => row?.GetValue<string>()).SequenceEqual(expected);

    private static async Task RunSuite5MemoryCurationAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, string tmpDir, CancellationToken ct)
    {
        var bundle = OrgBundle.Build(AorgParser.Parse(MemorySpec), MemorySpec,
            new ProofAttestation("dev_bfs", true, 10, 10, [], "TCK"));
        var bindingsPath = Path.Combine(tmpDir, "memory.toml");
        File.WriteAllText(bindingsPath, """
            [models.tiers.offline]
            provider = "scripted"
            deployment = "offline"
            [memories.SharedPlaybook]
            backend = "json_kv"
            path = "playbook.json"
            """);
        var r = await adapter.InvokeAsync("memory_test", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundle),
            ["bindingsPath"] = bindingsPath
        }, ct);

        var result = r.Result;
        void Check(string id, string name, bool matches)
        {
            bool passed = r.Ok && matches;
            checks.Add(new(id, name, passed, passed ? "Observed expected memory contents and access" : r.Describe()));
        }
        bool Denied(string key) => result?[key]?.GetValue<string>() == "MEMORY_ACCESS_DENIED";
        static bool Staged(JsonNode? snapshot, params string[] entries)
            => snapshot?["staged"] is JsonArray staged && staged.All(s => s?["proposedBy"]?.GetValue<string>() == "WorkerAgent")
                && staged.Select(s => s?["entry"]?.GetValue<string>()).SequenceEqual(entries);
        static bool Quarantined(JsonNode? snapshot) => MemoryRows(snapshot?["canonical"], "seed = canon-1")
            && Staged(snapshot, "prop-a", "prop-b");
        Check("5.1", "Agent proposals leave canonical memory untouched", Quarantined(result?["proposed"]));
        Check("5.2", "Actor curates only the selected proposal and appends to its audit trail",
            result?["curated"]?["canonical"] is JsonArray { Count: 2 } rows
            && rows.Any(row => row?.GetValue<string>() == "seed = canon-1")
            && rows.Any(row => row?.GetValue<string>().EndsWith(" = prop-b", StringComparison.Ordinal) == true)
            && Staged(result?["curated"], "prop-a") && MemoryRows(result?["audit"], "prop-b"));
        Check("5.3", "Read-only agent and actor cannot write shared memory",
            Denied("sharedWrite") && Denied("deniedAppend") && MemoryRows(result?["auditAfter"], "prop-b")
            && result?["otherTools"] is JsonArray tools && tools.Any(t => t?.GetValue<string>() == "private_write_scratch")
            && !tools.Any(t => t?.GetValue<string>() is "propose_memory_SharedPlaybook" or "write_memory_SharedPlaybook"));
        Check("5.4", "Agents see only their own private notes and cannot read or overwrite a sibling's",
            Denied("crossRead") && Denied("crossWrite")
            && MemoryRows(result?["workerPrivate"], "k: worker-secret") && MemoryRows(result?["otherPrivate"], "k: other-secret")
            && result?["workerPrompt"]?.GetValue<string>() is { } worker && worker.Contains("worker-secret") && !worker.Contains("other-secret")
            && result?["otherPrompt"]?.GetValue<string>() is { } other && other.Contains("other-secret") && !other.Contains("worker-secret"));
        Check("5.5", "Reopening the engine retains durable quarantine", Quarantined(result?["reopened"]));
    }
}
