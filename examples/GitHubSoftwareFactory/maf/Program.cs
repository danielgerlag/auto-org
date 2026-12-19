using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Sandbox.Docker;
using AutoOrg.Sandbox.E2B;
using AutoOrg.Sandbox.Kubernetes;
using AutoOrg.Verify;
using GitHubSoftwareFactory;
using GitHubSoftwareFactory.Contracts;

DockerSandboxProviders.Register();
E2BSandboxProviders.Register();
KubernetesSandboxProviders.Register();

var dir = File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "github-factory.aorg"))
    ? Directory.GetCurrentDirectory()
    : File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "..", "github-factory.aorg"))
        ? Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), ".."))
        : Path.Combine(Directory.GetCurrentDirectory(), "examples", "GitHubSoftwareFactory");

string repoSlug = "danielgerlag/auto-org-factory-demo";
string bindingsFile = Path.Combine(dir, "bindings", "aorg.copilot.toml");
var issueNumbers = new List<int>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--repo" && i + 1 < args.Length) repoSlug = args[++i];
    else if (args[i] == "--bindings" && i + 1 < args.Length) bindingsFile = Path.GetFullPath(args[++i]);
    else if (args[i] == "--issue" && i + 1 < args.Length && int.TryParse(args[++i], out var n)) issueNumbers.Add(n);
}

// 1. Parse, formally verify, and seal Proof-Carrying OrgBundle (Plane 1)
var aorgSource = await File.ReadAllTextAsync(Path.Combine(dir, "github-factory.aorg"));
var spec = AorgParser.Parse(aorgSource);
var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
if (!proof.Passed) throw new Exception($"Proof failed: {proof.ViolatedProperty}");

var bundle = OrgBundle.Build(spec, aorgSource, new ProofAttestation(
    "dev_bfs", true, proof.ExploredStates, proof.TransitionsExplored,
    ["NeverOpenPrWithoutVerifiedTestsAndReview"], "AutoOrg.Verify/1.0"));

Console.WriteLine($"Verified `{spec.Name}` ({proof.ExploredStates} states, {proof.ElapsedMs}ms) | repo={repoSlug}");

// 2. Wire Plane 3 MAF Tool Adapters (implementing Roslyn Plane 2 `I*Tool` interfaces!)
using var clonePool = new RepoClonePool(repoSlug, "maf");
var ghApi = new GitHubApiToolAdapter(clonePool);
IOrgToolAdapter[] tools =
[
    TypedContractBridge.AdaptTool<IGitWorkspaceTool>(new GitWorkspaceToolAdapter(clonePool)),
    TypedContractBridge.AdaptTool<ITestRunnerTool>(new TestRunnerToolAdapter(clonePool)),
    TypedContractBridge.AdaptTool<IGitHubApiTool>(ghApi)
];

var config = OrgRuntimeConfig.FromBindingsFile(bindingsFile, spec);
await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, config, tools, new AutoRespondRoleTaskHandler());
if (engine.Sandboxes is not null)
{
    var sbxProfile = config.ResolveSandboxProfile("BugFixerAgent")
        ?? engine.Sandboxes.Binding.ProfileMap.Values.FirstOrDefault();
    if (sbxProfile is not null)
    {
        clonePool.AttachSandboxes(engine.Sandboxes, sbxProfile);
        Console.WriteLine($"Sandbox: {engine.Sandboxes.Binding.Backend} (profile={sbxProfile.Name}, egress={sbxProfile.Egress})");
        if (sbxProfile.Credentials is { Count: > 0 } creds)
        {
            foreach (var c in creds)
            {
                if (!string.IsNullOrEmpty(c.SecretEnv) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(c.SecretEnv)))
                    Console.WriteLine($"  ⚠ Host env `{c.SecretEnv}` is unset — run `export {c.SecretEnv}=\"$(gh auth token)\"` so the egress proxy can inject `{c.Name}` credentials.");
            }
        }
    }
}
Console.WriteLine($"Bindings: {Path.GetFileName(bindingsFile)} (builder-llm={config.ModelTiers["builder-llm"].Provider}/{config.ModelTiers["builder-llm"].Deployment})");

// 3. Fetch real GitHub issues via `gh` CLI (either requested --issue numbers or all open issues)
var issues = FetchGitHubIssues(repoSlug, issueNumbers);
Console.WriteLine($"Processing {issues.Count} GitHub issue(s) on `{repoSlug}`...\n");

foreach (var (num, title, body) in issues)
{
    var issueId = $"GH-{num}";
    Console.WriteLine($"--- Issue #{num}: {title} ---");
    var before = engine.FlightLog.Count;
    var beforeSbx = engine.Sandboxes?.GetAuditEvents(limit: 1000).Count ?? 0;
    await engine.SubmitExternalAsync(
        correlationId: issueId,
        externalSender: "GitHubWebhook",
        target: GitHubSoftwareFactoryNames.Actors.TriageActor,
        msgType: nameof(GitHubIssueEvent),
        payload: new GitHubIssueEvent(issueId, num, title, body).ToPayload());

    foreach (var ev in engine.FlightLog.Skip(before))
        Console.WriteLine($"  • {ev.EventKind,-24} | {ev.Principal,-34} | {ev.Detail}");
    if (engine.Sandboxes is not null)
    {
        var sbxEvents = engine.Sandboxes.GetAuditEvents(limit: 1000).Skip(beforeSbx).ToList();
        if (sbxEvents.Count > 0)
        {
            Console.WriteLine("  Sandbox & Egress Audit:");
            foreach (var se in sbxEvents)
                Console.WriteLine($"    [{se.Kind,-13}] {se.AgentName}/{se.ThreadKey} | {se.Summary}");
        }
    }
    Console.WriteLine();
}

Console.WriteLine($"Opened PRs (MAF): [{string.Join(", ", ghApi.OpenedPullRequests)}]");

static List<(int Number, string Title, string Body)> FetchGitHubIssues(string repo, List<int> specific)
{
    var list = new List<(int, string, string)>();
    if (specific.Count > 0)
    {
        foreach (var n in specific)
        {
            var (rc, json, err) = RepoClonePool.Shell("gh", ["issue", "view", n.ToString(), "--repo", repo, "--json", "number,title,body"], Path.GetTempPath());
            if (rc != 0) throw new InvalidOperationException($"Failed to fetch issue #{n}: {err}");
            using var doc = JsonDocument.Parse(json);
            list.Add((doc.RootElement.GetProperty("number").GetInt32(),
                      doc.RootElement.GetProperty("title").GetString() ?? "",
                      doc.RootElement.GetProperty("body").GetString() ?? ""));
        }
        return list;
    }

    var (lrc, ljson, lerr) = RepoClonePool.Shell("gh", ["issue", "list", "--repo", repo, "--state", "open", "--json", "number,title,body"], Path.GetTempPath());
    if (lrc != 0) throw new InvalidOperationException($"Failed to list issues: {lerr}");
    using var arr = JsonDocument.Parse(ljson);
    foreach (var el in arr.RootElement.EnumerateArray().OrderBy(e => e.GetProperty("number").GetInt32()))
        list.Add((el.GetProperty("number").GetInt32(), el.GetProperty("title").GetString() ?? "", el.GetProperty("body").GetString() ?? ""));
    return list;
}
