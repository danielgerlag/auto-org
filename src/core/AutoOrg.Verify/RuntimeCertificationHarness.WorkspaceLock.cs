using System.Text.Json.Nodes;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class RuntimeCertificationHarness
{
    private const string TckWorkspaceSpec = """
        org TckWorkspaceOrg version "1.0.0"
        msg Build(id: Id)
        msg Check(id: Id)
        msg Answer(id: Id, text: Str)
        readonly tool Shell { run(id: Id) -> Str }
        role Lead sla 1h timeout expire
        agent Builder[id] {
          model "worker" turns 2
          receives Build
          emits Answer -> External
          escalates Lead
          "Build."
        }
        agent Scout {
          model "worker" turns 2
          receives Build
          emits Answer -> External
          escalates Lead
          "Scout."
        }
        actor Gate[id: Id] {
          state { checks: Int = 0 }
          on c: Check from Client {
            let seen = call Shell.run(c.id)
            checks = checks + 1
          }
        }
        """;

    /// <summary>
    /// 14.8 While another replica holds a named workspace, neither an agent's turn nor an actor's tool may use it. The
    /// names and order of the locks matter too: replicas of both runtimes can share one database.
    /// </summary>
    private static async Task<CertificationCheckResult> CheckWorkspaceLockAsync(IRuntimeTckAdapter adapter, string dir, CancellationToken ct)
    {
        var bundle = ParseBundleObj(OrgBundle.Build(
            AorgParser.Parse(TckWorkspaceSpec), TckWorkspaceSpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "TCK")));
        await using var model = new TckModelServer();
        var bindings = Path.Combine(dir, "workspace-lock.toml");
        await File.WriteAllTextAsync(bindings, $"""
            [openrouter]
            api_key = "tck"
            base_url = "{model.BaseUrl}"

            [models.tiers.worker]
            provider = "openrouter"
            deployment = "{TckModelServer.Answer}"

            [sandboxes]
            backend = "local_dir"
            root_dir = "{Path.Combine(dir, "workspace-lock").Replace("\\", "/")}"
            trust_local_exec = true

            [sandboxes.profiles.tck]
            egress = "allow_all"

            [agents.Builder]
            sandbox_profile = "tck"
            sandbox_workspace = "repo"

            [agents.Scout]
            sandbox_profile = "tck"
            sandbox_workspace = "repo"

            [tools.Shell]
            backend = "cli"
            command = "git"
            sandbox_workspace = "repo"
            subcommand.run = "--version"
            """, ct).ConfigureAwait(false);

        var results = new List<string>();
        var passed = true;
        foreach (var (target, msgType, key, locks) in new[]
        {
            ("Builder", "Build", "A", "Builder/A, repo/A"),
            ("Scout", "Build", "WS", "__agent_processed__:Scout/ws-Scout, repo/WS"),
            ("Gate", "Check", "A", "repo/A"),
        })
        {
            var r = await adapter.InvokeAsync("workspace_lock_test", new JsonObject
            {
                ["bundle"] = bundle.DeepClone(),
                ["bindingsPath"] = bindings,
                ["lock"] = new JsonObject { ["owner"] = "repo", ["key"] = key },
                ["envelope"] = new JsonObject
                {
                    ["envelopeId"] = $"ws-{target}",
                    ["correlationId"] = "WS",
                    ["sender"] = "Client",
                    ["target"] = target,
                    ["msgType"] = msgType,
                    ["payload"] = new JsonObject { ["id"] = "A" }
                }
            }, ct).ConfigureAwait(false);
            // A runtime may lock the conversation again after the turn, to mark its message processed.
            var taken = r.Result?["locks"] is JsonArray names ? string.Join(", ", names.Take(locks.Split(',').Length).Select(n => n?.ToString())) : "";
            passed &= r.Ok && r.Result?["finishedWhileHeld"]?.GetValue<bool>() == false && taken == locks;
            results.Add(r.Ok ? $"{target}: finishedWhileHeld={r.Result?["finishedWhileHeld"]} locks=[{taken}]" : $"{target}: {r.ErrorCode} {r.ErrorMessage}");
        }
        return new("14.8", "Agent turns and actor tools wait for a named sandbox_workspace that another replica holds", passed, string.Join("; ", results));
    }
}
