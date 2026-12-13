using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

FoundryModelDriver.Register();

var exampleDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
var specPath = Path.Combine(exampleDir, "knowledge-desk.aorg");
var bindingsPath = Path.Combine(exampleDir, "bindings", "aorg.dev.toml");

var specSource = await File.ReadAllTextAsync(specPath);
var spec = AorgParser.ParseFile(specPath);
var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
if (!proof.Passed)
    throw new InvalidOperationException($"Verification failed: {proof.ViolatedProperty}");

var bundle = OrgBundle.Build(spec, specSource, new ProofAttestation(
    "dev_bfs", true, proof.ExploredStates, proof.TransitionsExplored, ["NonNegativePublished"], "demo"));
var config = OrgRuntimeConfig.FromBindingsFile(bindingsPath, spec);

await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, config, [], new AutoApproveHumanHandler());
var mg = (GitMemoryGraphBackend)engine.Memory.GetSharedBackend("OrgKnowledge");

Console.WriteLine($"Backend      : {mg.BackendDescription}");
Console.WriteLine($"Agent tools  : {string.Join(", ", engine.GetAgentCapabilityToolNames("ResearcherAgent"))}");

// 1. Sync accepted `main` from GitHub remote (uses ephemeral XDG credential helper with GITHUB_TOKEN)
var syncedCommit = mg.SyncFromRemote();
Console.WriteLine($"Synced main  : {syncedCommit}");
var existing = mg.ReadAll();
Console.WriteLine($"Accepted docs: {existing.Count}");
foreach (var e in existing) Console.WriteLine($"  - {e}");

// 2. ResearcherAgent proposes a new durable lesson into quarantine -> StewardActor curates & auto-publishes proposal branch to GitHub!
var fact = $"[.NET 10 run {DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}] All external_irreversible tools run in post-commit outbox";
engine.Memory.Propose("ResearcherAgent", [new MemoryGroupBinding("ReaderPropose", null)], "OrgKnowledge", fact);
Console.WriteLine($"\nStaged in quarantine: {engine.Memory.PeekStaged("OrgKnowledge").Count}");

await engine.SubmitExternalAsync("REQ-NET-1", "KnowledgeSteward", "StewardActor", "PublishKnowledge",
    new Dictionary<string, object?> { ["req_id"] = "REQ-NET-1", ["fact"] = fact });

Console.WriteLine($"Published op : {mg.LastOperationId}");
Console.WriteLine($"GitHub ref   : {mg.LastPublishedRef}");
Console.WriteLine($"Staged left  : {engine.Memory.PeekStaged("OrgKnowledge").Count}");
