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

    private static OrgBundle BuildWorkspaceBundle(string spec)
        => OrgBundle.Build(AorgParser.Parse(spec), spec, new ProofAttestation("dev_bfs", true, 1, 1, [], "TCK"));

    /// <summary>The organization with one more tool, and exactly this agent allowed to call exactly this tool.</summary>
    private static OrgBundle WorkspaceBundleWithTool(string agent, string tool)
        => BuildWorkspaceBundle(TckWorkspaceSpec
            .Replace("readonly tool Shell { run(id: Id) -> Str }", "readonly tool Shell { run(id: Id) -> Str }\nreadonly tool Other { run(id: Id) -> Str }", StringComparison.Ordinal)
            .Replace($"agent {agent} {{", $"agent {agent} {{\n  tools {tool}", StringComparison.Ordinal));

    private static async Task<string> WriteWorkspaceBindingsAsync(
        string dir, string name, string baseUrl, string builder, string scout, CancellationToken ct, string tool = "repo", string scope = "entity", string other = "repo")
    {
        var bindings = Path.Combine(dir, $"{name}.toml");
        await File.WriteAllTextAsync(bindings, $"""
            [openrouter]
            api_key = "tck"
            base_url = "{baseUrl}"

            [models.tiers.worker]
            provider = "openrouter"
            deployment = "{TckModelServer.Answer}"

            [sandboxes]
            backend = "local_dir"
            root_dir = "{Path.Combine(dir, name).Replace("\\", "/")}"
            trust_local_exec = true

            [sandboxes.profiles.tck]
            egress = "allow_all"

            [agents.Builder]
            sandbox_profile = "tck"
            sandbox_workspace = "{builder}"

            [agents.Scout]
            sandbox_profile = "tck"
            sandbox_workspace = "{scout}"

            [tools.Shell]
            backend = "cli"
            command = "git"
            sandbox_profile = "tck"
            sandbox_workspace = "{tool}"
            sandbox_scope = "{scope}"
            subcommand.run = "--version"

            [tools.Other]
            backend = "cli"
            command = "git"
            sandbox_profile = "tck"
            sandbox_workspace = "{other}"
            subcommand.run = "--version"
            """, ct).ConfigureAwait(false);
        return bindings;
    }

    private static JsonObject WorkspaceLockTest(string bindings, string target, string msgType, string key) => new()
    {
        ["bundle"] = ParseBundleObj(BuildWorkspaceBundle(TckWorkspaceSpec)),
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
    };

    /// <summary>
    /// 14.8 While another replica holds a named workspace, neither an agent's turn nor an actor's tool may use it. The
    /// names and order of the locks matter too: replicas of both runtimes can share one database.
    /// </summary>
    private static async Task<CertificationCheckResult> CheckWorkspaceLockAsync(IRuntimeTckAdapter adapter, string dir, CancellationToken ct)
    {
        await using var model = new TckModelServer();
        var bindings = await WriteWorkspaceBindingsAsync(dir, "workspace-lock", model.BaseUrl, "repo", "repo", ct).ConfigureAwait(false);
        var results = new List<string>();
        var passed = true;
        foreach (var (target, msgType, key, locks) in new[]
        {
            ("Builder", "Build", "A", "Builder/A, repo/A"),
            ("Scout", "Build", "WS", "__agent_processed__:Scout/ws-Scout, repo/WS"),
            ("Gate", "Check", "A", "repo/A"),
        })
        {
            var r = await adapter.InvokeAsync("workspace_lock_test", WorkspaceLockTest(bindings, target, msgType, key), ct).ConfigureAwait(false);
            // A runtime may lock the conversation again after the turn, to mark its message processed.
            var taken = r.Result?["locks"] is JsonArray names ? string.Join(", ", names.Take(locks.Split(',').Length).Select(n => n?.ToString())) : "";
            passed &= r.Ok && r.Result?["finishedWhileHeld"]?.GetValue<bool>() == false && taken == locks;
            results.Add(r.Ok ? $"{target}: finishedWhileHeld={r.Result?["finishedWhileHeld"]} locks=[{taken}]" : $"{target}: {r.ErrorCode} {r.ErrorMessage}");
        }
        return new("14.8", "Agent turns and actor tools wait for a named sandbox_workspace that another replica holds", passed, string.Join("; ", results));
    }

    /// <summary>14.9 A store without locks of its own still keeps the users in one process apart.</summary>
    private static async Task<CertificationCheckResult> CheckWorkspaceInOneProcessAsync(IRuntimeTckAdapter adapter, string dir, CancellationToken ct)
    {
        await using var model = new TckModelServer();
        var bindings = await WriteWorkspaceBindingsAsync(dir, "workspace-process", model.BaseUrl, "repo", "repo", ct).ConfigureAwait(false);
        var results = new List<string>();
        var passed = true;
        foreach (var (target, msgType) in new[] { ("Builder", "Build"), ("Gate", "Check") })
        {
            var test = WorkspaceLockTest(bindings, target, msgType, "A");
            test["store"] = "in_memory";
            var r = await adapter.InvokeAsync("workspace_lock_test", test, ct).ConfigureAwait(false);
            passed &= r.Ok && r.Result?["finishedWhileHeld"]?.GetValue<bool>() == false;
            results.Add(r.Ok ? $"{target}: finishedWhileHeld={r.Result?["finishedWhileHeld"]}" : $"{target}: {r.ErrorCode} {r.ErrorMessage}");
        }
        return new("14.9", "One process keeps a named sandbox_workspace to one user at a time without a shared database", passed, string.Join("; ", results));
    }

    /// <summary>14.10 Both runtimes accept and refuse the same bindings.</summary>
    private static async Task<CertificationCheckResult> CheckWorkspaceBindingsAsync(IRuntimeTckAdapter adapter, string dir, CancellationToken ct)
    {
        const string BaseUrl = "http://127.0.0.1:9";
        var bundle = WorkspaceBundleWithTool("Builder[id]", "Shell");
        var results = new List<string>();
        var passed = true;
        foreach (var (name, builder, scout, tool, scope, refusal) in new[]
        {
            ("one workspace", "repo", "repo", "repo", "entity", null),
            ("shared scope", "repo", "repo", "repo", "shared", null),
            ("the agent's own name", "repo", "repo", "Builder", "entity", null),
            ("circle", "Scout", "Builder", "repo", "entity", "Builder -> Scout -> Builder"),
            ("circle through a tool", "repo", "Builder", "Scout", "entity", "Builder -> Scout -> Builder"),
            ("crossed keys", "repo", "repo", "repo", "correlation", "repo -> repo"),
            ("crossed envelope id", "repo", "Scout", "repo", "entity", "Scout -> Scout"),
            ("colon", "a:b", "repo", "repo", "entity", "\"a:b\" is not allowed"),
            ("reserved", "__a", "repo", "repo", "entity", "\"__a\" is not allowed"),
        })
        {
            var r = await adapter.InvokeAsync("workspace_binding_test", new JsonObject
            {
                ["bundle"] = ParseBundleObj(bundle),
                ["bindingsPath"] = await WriteWorkspaceBindingsAsync(dir, "workspace-bindings", BaseUrl, builder, scout, ct, tool, scope).ConfigureAwait(false)
            }, ct).ConfigureAwait(false);
            var (refusedAt, message) = (r.Result?["refusedAt"]?.GetValue<string>(), r.Result?["message"]?.GetValue<string>() ?? "");
            var matched = r.Ok && r.Result?.ContainsKey("refusedAt") == true && (refusal is null
                ? refusedAt is null && r.Result["lawSha256"]?.GetValue<string>() == bundle.LawSha256
                : refusedAt == "start" && message.Contains(refusal, StringComparison.Ordinal));
            passed &= matched;
            if (!matched) results.Add($"{name}: expected {refusal ?? "accepted"}, got {r.Describe()}");
        }
        return new("14.10", "Refuses sandbox_workspace bindings whose locks could form a circle, and names that could equal another lock", passed, string.Join("; ", results));
    }

    /// <summary>
    /// 14.11 Builder's turns lock left, then right. After the upgrade, Scout's lock right, then left. Each bundle starts alone, but
    /// turns of both can run at the same time.
    /// </summary>
    private static async Task<CertificationCheckResult> CheckWorkspaceUpgradeAsync(IRuntimeTckAdapter adapter, string dir, CancellationToken ct)
    {
        var (running, next) = (WorkspaceBundleWithTool("Builder[id]", "Shell"), WorkspaceBundleWithTool("Scout", "Other"));
        var bindings = await WriteWorkspaceBindingsAsync(
            dir, "workspace-upgrade", "http://127.0.0.1:9", "left", "right", ct, tool: "right", other: "left").ConfigureAwait(false);
        Task<TckResponse> TestAsync(OrgBundle bundle, OrgBundle upgrade) => adapter.InvokeAsync("workspace_binding_test", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundle),
            ["bindingsPath"] = bindings,
            ["nextBundle"] = ParseBundleObj(upgrade)
        }, ct);

        var refused = await TestAsync(running, next).ConfigureAwait(false);
        var alone = await TestAsync(next, next).ConfigureAwait(false);
        var passed = refused.Ok && refused.Result?["refusedAt"]?.GetValue<string>() == "upgrade"
            && refused.Result["message"]?.GetValue<string>().Contains("left -> right -> left", StringComparison.Ordinal) == true
            && refused.Result["lawSha256"]?.GetValue<string>() == running.LawSha256
            && alone.Ok && alone.Result?.ContainsKey("refusedAt") == true && alone.Result["refusedAt"] is null
            && alone.Result["lawSha256"]?.GetValue<string>() == next.LawSha256;
        return new("14.11", "Refuses an upgrade whose agents could deadlock with the running ones, and keeps the running bundle", passed,
            $"upgrade: {refused.Result?.ToJsonString() ?? refused.ErrorMessage}; next alone: {alone.Result?.ToJsonString() ?? alone.ErrorMessage}");
    }
}
