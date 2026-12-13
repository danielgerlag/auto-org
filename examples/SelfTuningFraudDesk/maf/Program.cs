using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using SelfTuningFraudDesk.Contracts;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

FoundryModelDriver.Register();

var exampleDir = File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "fraud-desk.aorg"))
    ? Directory.GetCurrentDirectory()
    : File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "..", "fraud-desk.aorg"))
        ? Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), ".."))
        : Path.Combine(Directory.GetCurrentDirectory(), "examples", "SelfTuningFraudDesk");

var bindingsArg = args.Length >= 2 && args[0] == "--bindings"
    ? Path.GetFullPath(args[1])
    : Path.Combine(exampleDir, "bindings", "aorg.dev.toml");

// 1. Parse, formally verify, and seal the OrgBundle
var specPath = Path.Combine(exampleDir, "fraud-desk.aorg");
var aorgSource = await File.ReadAllTextAsync(specPath);
var spec = AorgParser.Parse(aorgSource);
var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
if (!proof.Passed) throw new InvalidOperationException($"Verification failed: {proof.ViolatedProperty}");

var bundle = OrgBundle.Build(spec, aorgSource, new ProofAttestation(
    Tier: "dev_bfs", Passed: true, proof.ExploredStates, proof.TransitionsExplored,
    [spec.Verifications[0].Invariants[0].Name], "AutoOrg.Verify/1.2.0"));

Console.WriteLine($"Verified `{spec.Name}` ({proof.ExploredStates} states) | law={bundle.LawSha256[..12]}");

// 2. Boot OrgFabricEngine using the selected bindings (dev or shadow)
var config = OrgRuntimeConfig.FromBindingsFile(bindingsArg, spec);
var ledger = new CardLedgerTool();
var engine = new OrgFabricEngine(
    bundle,
    ProofPolicy.DevBfs,
    config,
    toolAdapters: [TypedContractBridge.AdaptTool<ICardLedgerApiTool>(ledger)],
    approvalHandler: new AutoApproveHumanHandler("risk-lead@example.com"));

// Seed canonical playbook and stage two analyst proposals into quarantine
engine.Memory.SeedCanonical(SelfTuningFraudDeskNames.Memories.FraudPlaybook,
    "velocity_rule: flag cards with >3 declined attempts in 10 minutes");
if (engine.Memory.PeekStaged(SelfTuningFraudDeskNames.Memories.FraudPlaybook).Count == 0)
{
    engine.Memory.Propose("FraudAnalyst", [new MemoryGroupBinding("DeskOps", null)],
        SelfTuningFraudDeskNames.Memories.FraudPlaybook,
        "velocity_rule: flag cards with >3 declined attempts in 5 minutes");
    engine.Memory.Propose("FraudAnalyst", [new MemoryGroupBinding("DeskOps", null)],
        SelfTuningFraudDeskNames.Memories.FraudPlaybook,
        "geo_rule: require RiskLead when billing country differs from IP country");
}

// 3. Submit 6 sample transactions (recorded to data/flight.jsonl or evaluated in [shadow] mode)
TransactionSubmitted[] batch =
[
    new("TX-101", 80,   0.18),
    new("TX-102", 420,  0.42),
    new("TX-103", 310,  0.58), // Missed at baseline 0.85; caught after tuning to 0.55
    new("TX-104", 950,  0.72), // Missed at baseline 0.85; caught after tuning to 0.55
    new("TX-105", 600,  0.89),
    new("TX-106", 7200, 0.20), // Always reviewed (> $5,000 fixed invariant)
];

foreach (var tx in batch)
{
    await engine.SubmitExternalAsync(tx.TxId, "PaymentGateway",
        SelfTuningFraudDeskNames.Actors.FraudGateActor, nameof(TransactionSubmitted), tx.ToPayload());
    var decision = engine.FlightLog.LastOrDefault(f => f.CorrelationId == tx.TxId && f.EventKind == "DECISION_EVAL")?.Detail ?? "";
    var shadow = engine.ShadowRunner?.Records.LastOrDefault(r => r.CorrelationId == tx.TxId);
    var shadowNote = shadow is null ? "" : $" | shadow={(shadow.Diverged ? "DIVERGED" : "match")} ({string.Join(",", shadow.ShadowDecisions)})";
    Console.WriteLine($"  {tx.TxId} (${tx.AmountUsd,4}, risk={tx.RiskScore:0.00}) -> {decision}{shadowNote}");
}

Console.WriteLine($"\nCharges settled (primary only): {ledger.Charges.Count} | Quarantine staged: {engine.Memory.PeekStaged(SelfTuningFraudDeskNames.Memories.FraudPlaybook).Count}");

file sealed class CardLedgerTool : ICardLedgerApiTool
{
    public List<string> Charges { get; } = [];
    public Task<string> SettleChargeAsync(OrgCallContext ctx, string tx_id, int amount_usd, CancellationToken ct = default)
    {
        var rec = $"{tx_id}:${amount_usd} (idem={ctx.IdempotencyKey})";
        Charges.Add(rec);
        return Task.FromResult(rec);
    }
}
