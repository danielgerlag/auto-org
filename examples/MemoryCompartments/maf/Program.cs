using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using AutoOrg.Visualizer;
using MemoryCompartments.Contracts;

var dir = File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "memory-demo.aorg"))
    ? Directory.GetCurrentDirectory()
    : File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "..", "memory-demo.aorg"))
        ? Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), ".."))
        : Path.Combine(Directory.GetCurrentDirectory(), "examples", "MemoryCompartments");

var dataDir = Path.Combine(dir, "data");
if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);

// 1. Parse, formally verify, and seal OrgBundle (Plane 1)
var aorgSource = await File.ReadAllTextAsync(Path.Combine(dir, "memory-demo.aorg"));
var spec = AorgParser.Parse(aorgSource);
var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
if (!proof.Passed) throw new Exception($"Verification failed: {proof.ViolatedProperty}");

var bundle = OrgBundle.Build(spec, aorgSource, new ProofAttestation(
    "dev_bfs", true, proof.ExploredStates, proof.TransitionsExplored,
    ["SuspectedExploitAlwaysCheckedBySecurity"], "AutoOrg.Verify/1.0"));

// 2. Load declarative `bindings/aorg.dev.toml` -> wires ALL 7 concrete memory backends automatically!
var foundry = FoundryRuntimeConfig.FromBindingsFile(Path.Combine(dir, "bindings", "aorg.dev.toml"), spec);
var broker = new InteractiveApprovalBroker(interactiveByDefault: true);
var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, foundry, [], broker);

Console.WriteLine($"Verified `{spec.Name}` ({proof.ExploredStates} states, {proof.ElapsedMs}ms)");
Console.WriteLine("Concrete Memory Bindings Loaded:");
foreach (var m in spec.Memories)
    Console.WriteLine($"  • Shared  {m.Name,-18} [{m.Kind,-8} | {m.Classification,-12}] -> {engine.Memory.GetSharedBackend(m.Name).BackendDescription}");
foreach (var ag in spec.Agents)
    foreach (var pm in ag.PrivateMemoryDecls)
        Console.WriteLine($"  • Private {ag.Name}.{pm.Name,-14} [{pm.Kind,-8} | Private     ] -> {engine.Memory.GetPrivateBackend(ag.Name, pm.Name).BackendDescription}");

// 3. Seed concrete stores (writes real SHA-256 artifacts, JSON KV, and Foundry text-embedding-3-small vectors!)
engine.Memory.SeedKeyValue(MemoryCompartmentsNames.Memories.ServiceCatalog, "auth-gateway", "Tier-0 edge JWT/HMAC token issuer (owner: Identity Team)");
engine.Memory.SeedCanonical(MemoryCompartmentsNames.Memories.RunbookArtifacts,
    "Runbook RB-042: For auth-gateway token replay spikes, rotate signing keys immediately and enable strict nonce caching.");
engine.Memory.SeedCanonical(MemoryCompartmentsNames.Memories.IncidentKnowledge,
    "Past Outage INC-2025-88: Redis connection pool exhaustion caused 502 spikes on billing-api; fixed by raising pool limit.",
    "Past Outage INC-2026-14: Clock skew between edge nodes rejected valid JWTs; fixed via NTP sync.");
engine.Memory.SeedCanonical(MemoryCompartmentsNames.Memories.ThreatIntelVault,
    "RESTRICTED IOC-774: Active credential-stuffing botnet targeting /v1/token endpoints using spoofed X-Forwarded-For headers.");

// Optional interactive browser visualizer (`--serve`)
if (args.Any(a => a is "--serve" or "--ui"))
{
    var app = AutoOrgVisualizerHost.BuildApp(new VisualizerOptions(
        spec, aorgSource, TlaEmitter.EmitTlaModule(spec, spec.Verifications[0]), proof, null, engine, foundry, broker,
        [
            new("EXPLOIT", "Auth Token Stuffing Alert", "Hits TriageAgent -> SecurityAgent (Restricted Vault) -> Hash-Chained AuditLog",
                "Monitoring", MemoryCompartmentsNames.Actors.IncidentGateActor, nameof(AlertEvent),
                new Dictionary<string, object?> { ["service"] = "auth-gateway", ["summary"] = "Spike in 401 token failures with spoofed X-Forwarded-For headers" })
        ],
        Port: 5182));
    Console.WriteLine("\nVisualizer running at http://127.0.0.1:5182 (Ctrl+C to stop)");
    await app.RunAsync();
    return;
}

// 4. Run live multi-agent incident across Foundry (`gpt-5.4-mini` + `text-embedding-3-small` vectors)
Console.WriteLine("\n--- Dispatching AlertEvent INC-901 (Auth Token Abuse) ---");
await engine.SubmitExternalAsync("INC-901", "Monitoring", MemoryCompartmentsNames.Actors.IncidentGateActor,
    nameof(AlertEvent), new AlertEvent("INC-901", "auth-gateway",
        "Spike in 401 credential failures on /v1/token with spoofed X-Forwarded-For headers — possible exploit.").ToPayload());

foreach (var ev in engine.FlightLog)
    Console.WriteLine($"  • {ev.EventKind,-24} | {ev.Principal,-34} | {ev.Detail}");

// 5. Inspect Concrete Persisted Artifacts & Isolation Guarantees
Console.WriteLine("\n--- Verifying Concrete Memory Artifacts on Disk ---");
Console.WriteLine($"  1. TriageAgent PRIVATE notes   : [{string.Join(" | ", engine.Memory.ReadPrivate("TriageAgent", "TriageAgent", "triage_notes"))}]");
Console.WriteLine($"  2. SecurityAgent PRIVATE notes : [{string.Join(" | ", engine.Memory.ReadPrivate("SecurityAgent", "SecurityAgent", "threat_scratch"))}]");

try
{
    engine.Memory.ReadPrivate("TriageAgent", "SecurityAgent", "threat_scratch");
}
catch (OrgSecurityViolationException ex)
{
    Console.WriteLine($"  3. Cross-agent private read    : BLOCKED -> {ex.Message}");
}

var staged = engine.Memory.PeekStaged(MemoryCompartmentsNames.Memories.IncidentKnowledge);
Console.WriteLine($"  4. IncidentKnowledge quarantine: {staged.Count} staged proposal(s) (NOT yet in canonical vector search!)");
foreach (var (by, entry) in staged)
    Console.WriteLine($"       • staged by {by}: {entry}");

var auditLog = (HashChainedJsonlLogBackend)engine.Memory.GetSharedBackend(MemoryCompartmentsNames.Memories.IncidentAuditLog);
Console.WriteLine($"  5. AuditLog SHA-256 hash chain : Valid={auditLog.VerifyHashChain()} | Entries={auditLog.ReadAll().Count}");
Console.WriteLine($"  6. Concrete files created under: {dataDir}");
foreach (var file in Directory.GetFiles(dataDir, "*", SearchOption.AllDirectories).OrderBy(f => f))
    Console.WriteLine($"       • {Path.GetRelativePath(dir, file)} ({new FileInfo(file).Length:N0} bytes)");

