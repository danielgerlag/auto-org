using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;
using SecurityScanner;
using SecurityScanner.Contracts;

var dir = File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "scanner.aorg"))
    ? Directory.GetCurrentDirectory()
    : File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "..", "scanner.aorg"))
        ? Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), ".."))
        : Path.Combine(Directory.GetCurrentDirectory(), "examples", "SecurityScanner");

string? repoSlug = null;
string bindingsFile = Path.Combine(dir, "bindings", "aorg.dev.toml");
bool dryRun = false;

for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--repo" && i + 1 < args.Length) repoSlug = args[++i];
    else if (args[i] == "--bindings" && i + 1 < args.Length) bindingsFile = Path.GetFullPath(args[++i]);
    else if (args[i] == "--dry-run") dryRun = true;
}

if (string.IsNullOrWhiteSpace(repoSlug))
{
    Console.Error.WriteLine("Usage: dotnet run --project examples/SecurityScanner/maf -- --repo <owner/repo> [--dry-run] [--bindings <path>]");
    return 1;
}

try
{
    RepoClonePool.ValidateRepoSlug(repoSlug);
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}

// 1. Parse, formally verify, and seal Proof-Carrying OrgBundle (Plane 1)
var aorgSource = await File.ReadAllTextAsync(Path.Combine(dir, "scanner.aorg"));
var spec = AorgParser.Parse(aorgSource);
var proof = ProofCertifier.Certify(spec);
if (proof.Certificate is not { } certificate)
    throw new Exception(string.Join("; ", proof.Failures));
var bundle = ProofCertifier.Seal(spec, aorgSource, certificate);

Console.WriteLine($"Verified `{spec.Name}` ({certificate.Coverage.ExploredStates} states, {certificate.Coverage.PropertiesProved} properties) | repo={repoSlug} | dryRun={dryRun}");

// 2. Wire Plane 3 MAF Tool Adapters (implementing Roslyn-generated `IRepoWorkspaceTool` & `IGitHubIssuesTool`)
using var clonePool = new RepoClonePool(repoSlug);
var ghIssues = new GitHubIssuesToolAdapter(dryRun);
IOrgToolAdapter[] tools =
[
    TypedContractBridge.AdaptTool<IRepoWorkspaceTool>(new RepoWorkspaceToolAdapter(clonePool)),
    TypedContractBridge.AdaptTool<IGitHubIssuesTool>(ghIssues)
];

var config = OrgRuntimeConfig.FromBindingsFile(bindingsFile, spec);
Console.WriteLine(
    $"Models: kimi-scanner={config.ModelTiers["kimi-scanner"].Deployment}, " +
    $"deepseek-scanner={config.ModelTiers["deepseek-scanner"].Deployment}, " +
    $"collator-llm={config.ModelTiers["collator-llm"].Deployment}");

await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, config, tools, new AutoRespondRoleTaskHandler());

// 3. Kick off the dual-model security scan
var scanId = $"SCAN-{DateTime.UtcNow:yyyyMMddHHmmss}";
Console.WriteLine($"\n--- Starting security scan `{scanId}` on `{repoSlug}` ---");

await engine.SubmitExternalAsync(
    correlationId: scanId,
    externalSender: "ScanTrigger",
    target: SecurityScannerNames.Actors.ScanCoordinator,
    msgType: nameof(ScanRequested),
    payload: new ScanRequested(scanId, repoSlug).ToPayload());

foreach (var ev in engine.FlightLog.Where(f => f.CorrelationId == scanId))
    Console.WriteLine($"  • {ev.EventKind,-24} | {ev.Principal,-30} | {ev.Detail}");

Console.WriteLine($"\nIssues {(dryRun ? "previewed (dry-run)" : "opened")} ({ghIssues.OpenedIssues.Count}):");
foreach (var (severity, title, result) in ghIssues.OpenedIssues)
    Console.WriteLine($"  [{severity}] {title} -> {result}");

return 0;
