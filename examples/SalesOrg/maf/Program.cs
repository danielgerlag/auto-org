using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using SalesOrg;
using SalesOrg.Contracts;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

FoundryModelDriver.Register();

var dir = File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "sales-org.aorg"))
    ? Directory.GetCurrentDirectory()
    : File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "..", "sales-org.aorg"))
        ? Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), ".."))
        : Path.Combine(Directory.GetCurrentDirectory(), "examples", "SalesOrg");

var dataDir = Path.Combine(dir, "data");
if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);

// 1. Parse, formally verify, and seal Proof-Carrying OrgBundle (Plane 1)
var aorgSource = await File.ReadAllTextAsync(Path.Combine(dir, "sales-org.aorg"));
var spec = AorgParser.Parse(aorgSource);
var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
if (!proof.Passed) throw new Exception($"Proof failed: {proof.ViolatedProperty}");

var bundle = OrgBundle.Build(spec, aorgSource, new ProofAttestation(
    "dev_bfs", true, proof.ExploredStates, proof.TransitionsExplored,
    ["HighDiscountRequiresSalesVP", "NeverOverDiscount", "NeverOversellStock"], "AutoOrg.Verify/1.0"));

Console.WriteLine($"Verified `{spec.Name}` ({proof.ExploredStates} states, {proof.ElapsedMs}ms) | contract={bundle.ContractSha256[..10]}");

// 2. Wire Plane 3 tools (ERP Stock, Email, Inventory, Ledger), `extern fn`, and `SalesVP` approval
var books = new CompanyBooks();
IOrgToolAdapter[] tools =
[
    TypedContractBridge.AdaptTool<IStockLookupTool>(new StockLookupTool(books)),
    TypedContractBridge.AdaptTool<IEmailApiTool>(new EmailApiTool(books)),
    TypedContractBridge.AdaptTool<IInventoryApiTool>(new InventoryApiTool(books)),
    TypedContractBridge.AdaptTool<ILedgerApiTool>(new LedgerApiTool(books))
];

var foundry = OrgRuntimeConfig.FromBindingsFile(Path.Combine(dir, "bindings", "aorg.dev.toml"), spec);
var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, foundry, tools, new SalesVpApprovalHandler(), new SalesExterns());

// Seed shared organizational memory
engine.Memory.SeedKeyValue(SalesOrgNames.Memories.ProductCatalog, "CLOUD-PRO", "Cloud Pro Analytics Seat — $500/unit, instant provisioning, 99.9% SLA.");
engine.Memory.SeedKeyValue(SalesOrgNames.Memories.ProductCatalog, "EDGE-BOX", "Edge Compute Appliance — $1,200/unit, ruggedized inference box (limited stock).");
engine.Memory.SeedKeyValue(SalesOrgNames.Memories.PricingRules, "discounts", "0–15% auto-approved by Sales; 16–30% requires SalesVP approval; >30% strictly forbidden.");
engine.Memory.SeedCanonical(SalesOrgNames.Memories.BrandPlaybook,
    "Lead with concrete operational value and transparent pricing. Never promise guaranteed 100% ROI or unverified benchmarks.");

// 3. Run 3 simulated-customer campaigns through Marketing -> SimulatedCustomer -> Sales -> Finance!
LaunchCampaign[] campaigns =
[
    new("DEAL-1", "CLOUD-PRO", 4, 500, "Elena (Startup CTO)",
        "Eager buyer who loves Cloud Pro and wants to buy 4 units immediately if given a 10% startup discount (accept on turn 1 with accepted=true, requested_discount_pct=10)."),
    new("DEAL-2", "CLOUD-PRO", 10, 500, "Marcus (Enterprise CFO)",
        "Tough enterprise CFO buying 10 units who insists on a 25% volume discount and accepts once 25% is offered (accepted=true, requested_discount_pct=25)."),
    new("DEAL-3", "EDGE-BOX", 5, 1200, "Priya (Hardware Lead)",
        "Ready to buy 5 EDGE-BOX units right away at list price (accept immediately with accepted=true, requested_discount_pct=0).")
];

foreach (var c in campaigns)
{
    Console.WriteLine($"\n=== {c.DealId}: {c.LeadName} ({c.Qty}x {c.Sku} @ ${c.UnitPriceUsd}) ===");
    var before = engine.FlightLog.Count;
    await engine.SubmitExternalAsync(c.DealId, "MarketingDirector", SalesOrgNames.Actors.CampaignActor,
        nameof(LaunchCampaign), c.ToPayload());

    foreach (var ev in engine.FlightLog.Skip(before))
        Console.WriteLine($"  • {ev.EventKind,-24} | {ev.Principal,-34} | {ev.Detail}");
}

// 4. Print final ERP Stock, General Ledger & Tamper-Evident Revenue Audit Log
Console.WriteLine("\n--- Final Company Books (MAF .NET 10) ---");
Console.WriteLine($"  Emails Sent    : {books.SentEmails.Count}");
Console.WriteLine($"  Inventory Stock: CLOUD-PRO={books.StockBySku["CLOUD-PRO"]} (started 25) | EDGE-BOX={books.StockBySku["EDGE-BOX"]} (started 2 — oversell prevented!)");
Console.WriteLine($"  Ledger Entries : {books.LedgerEntries.Count} | Total Booked Revenue = ${books.TotalBookedRevenueUsd}");
foreach (var e in books.LedgerEntries)
    Console.WriteLine($"    • {e.DealId}: {e.Qty}x {e.Sku} = ${e.TotalUsd} ({e.Memo})");
var log = (HashChainedJsonlLogBackend)engine.Memory.GetSharedBackend(SalesOrgNames.Memories.RevenueAuditLog);
Console.WriteLine($"  Revenue Audit  : {log.ReadAll().Count} entries | SHA-256 chain valid={log.VerifyHashChain()}");
