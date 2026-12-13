using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

FoundryModelDriver.Register();

// Locate repo-relative spec & bindings (100% offline, zero LLM credentials required)
var exampleDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
var specPath = Path.Combine(exampleDir, "refund-calculator.aorg");
var bindingsPath = Path.Combine(exampleDir, "bindings", "aorg.dev.toml");

var specSource = await File.ReadAllTextAsync(specPath);
var spec = AorgParser.ParseFile(specPath);
var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
if (!proof.Passed)
    throw new InvalidOperationException($"Verification failed: {proof.ViolatedProperty}");

var bundle = OrgBundle.Build(spec, specSource, new ProofAttestation(
    "dev_bfs", true, proof.ExploredStates, proof.TransitionsExplored, ["BoundedRefund"], "demo"));
var config = OrgRuntimeConfig.FromBindingsFile(bindingsPath, spec);

var paymentTool = new RecordingPaymentApi();
var externDispatcher = new AsyncPricingExternDispatcher();

await using var engine = new OrgFabricEngine(
    bundle,
    ProofPolicy.DevBfs,
    config,
    toolAdapters: [paymentTool],
    approvalHandler: new AutoApproveHumanHandler(),
    externDispatcher: externDispatcher);

Console.WriteLine("=== Scenario 1: Async extern lookup returns valid prorated refund ($120 of $200) ===");
await engine.SubmitExternalAsync("ORD-100", "Customer", "RefundDesk", "RefundRequest",
    new Dictionary<string, object?> { ["order_id"] = "ORD-100", ["captured_usd"] = 200, ["days_used"] = 8 });

var st1 = engine.GetActorState("RefundDesk", "ORD-100")!;
Console.WriteLine($"  State settled={st1["settled"]}, refund_usd={st1["refund_usd"]}");
Console.WriteLine($"  PaymentApi calls={paymentTool.RefundCalls.Count} -> {string.Join(", ", paymentTool.RefundCalls)}");

Console.WriteLine("\n=== Scenario 2: Buggy extern violates `ensures result <= captured_usd` (returns $250 for $200) ===");
externDispatcher.InjectOverrefundBug = true;
try
{
    await engine.SubmitExternalAsync("ORD-200", "Customer", "RefundDesk", "RefundRequest",
        new Dictionary<string, object?> { ["order_id"] = "ORD-200", ["captured_usd"] = 200, ["days_used"] = 2 });
    throw new Exception("Expected ENSURES_VIOLATION!");
}
catch (OrgSecurityViolationException ex)
{
    Console.WriteLine($"  Blocked by OrgStepKernel: {ex.Message}");
}

var st2 = engine.GetActorState("RefundDesk", "ORD-200");
Console.WriteLine($"  ORD-200 rolled back (settled={st2?["settled"]}, refund_usd={st2?["refund_usd"]})");
Console.WriteLine($"  PaymentApi total calls still={paymentTool.RefundCalls.Count} (zero buggy payouts!)");

sealed class AsyncPricingExternDispatcher : IOrgExternDispatcher
{
    public bool InjectOverrefundBug { get; set; }

    public async Task<object?> InvokeAsync(
        string externName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct = default)
    {
        if (externName != "calc_prorated_refund")
            throw new KeyNotFoundException($"Unknown extern fn '{externName}'");

        int captured = Convert.ToInt32(args["captured_usd"]);
        int daysUsed = Convert.ToInt32(args["days_used"]);

        // Read-only async I/O (e.g. fetching billing policy / FX rate) is awaited pre-commit
        await Task.Delay(25, ct);
        int dailyRateUsd = 10;

        if (InjectOverrefundBug)
            return captured + 50; // Violates `ensures result <= captured_usd`!

        return Math.Max(0, captured - daysUsed * dailyRateUsd);
    }
}

sealed class RecordingPaymentApi : IOrgToolAdapter
{
    public string ToolName => "PaymentApi";
    public List<string> RefundCalls { get; } = [];

    public Task<object?> InvokeAsync(
        string opName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct = default)
    {
        RefundCalls.Add($"{opName}(order={args["order_id"]}, amount=${args["amount_usd"]}, idem={ctx.IdempotencyKey})");
        return Task.FromResult<object?>("REFUND_OK");
    }
}
