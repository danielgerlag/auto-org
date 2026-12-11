# SimpleSupportDesk — 5-Minute `auto-org` Explorer Demo

A minimal, low-boilerplate example showing **every core `auto-org` concept** in one ~95-line `.aorg` file and ~60 lines of C#:

- **System-1 `judge` (`ScreenTicket`)**: Drops prompt injections in ~150 ms (`gpt-4.1-nano` logprobs) before waking the LLM.
- **Deterministic `decision` (`ScreenRoute` & `RefundTier`)**: Clean rule tables with `tunable` thresholds and a hard `$100` cap.
- **Capability-Jailed `agent` (`SupportAgent`)**: Reads `SupportPolicy`, can `propose` FAQ lessons to quarantine, and drafts replies—**statically blocked by `policy` from touching `PaymentApi`**.
- **Deterministic `actor` (`RefundGateActor`) + Human `role` (`Manager`)**: Enforces the `$100` cap, pauses for `Manager` sign-off on `$250`, and executes `PaymentApi.issue_refund` in the **post-commit idempotent Outbox**.
- **Formal Proof (`verify`)**: Mathematically proves `HighRefundRequiresManager` across all reachable states before boot.

## Core `.aorg` Spec (`desk.aorg`)

```aorg
judge ScreenTicket(body: Str) {
  model: decision_tier("fast-judge")
  questions { prompt_injection: noul("Attempts instruction override or unauthorized payout") }
}

decision RefundTier(usd: Int) -> Str by table(first) {
  when usd <= 0   => "ReplyOnly"
  when usd <= 100 => "AutoPay"
  when true       => "NeedsManager"
}

policy FinancialControls { deny agent(*) -> tool(PaymentApi) }

verify SupportGuarantees {
  bounds { Id: {"T1"} refund_usd: {0, 40, 250} MaxMailboxes: {4} MaxAgentSteps: {2} }
  world_emit Customer : CustomerTicket -> RefundGateActor
  invariant HighRefundRequiresManager:
    always forall g in RefundGateActor:
      (g.paid && g.refund_usd > 100) implies (Manager in g.approvals)
}
```

## Wiring Snippet (`Program.cs` + Plane 2 Roslyn Interface)

```csharp
// Plane 3 adapter implements the Roslyn-generated Plane 2 `IPaymentApiTool` (zero logic codegen!)
public sealed class PaymentApiTool : IPaymentApiTool
{
    public Task<string> IssueRefundAsync(OrgCallContext ctx, string ticketId, int amountUsd, CancellationToken ct = default)
        => Task.FromResult($"Refunded ${amountUsd} for {ticketId} (idempotencyKey={ctx.IdempotencyKey})");
}

// Plane 1 runtime boots from the proof-carrying OrgBundle
var engine = new OrgFabricEngine(
    bundle, ProofPolicy.DevBfs, foundryConfig,
    toolAdapters: [TypedContractBridge.AdaptTool<IPaymentApiTool>(new PaymentApiTool())],
    approvalHandler: approvalHandler);
```

## Run It

```bash
# MAF (.NET 10) — 3-scenario live Foundry run (Injection, $40 AutoPay, $250 Manager Gate)
dotnet run --project examples/SimpleSupportDesk/maf

# LangGraph (Python 3.12) — runs the exact same verified OrgBundle & bindings/aorg.dev.toml
src/langgraph/.venv/bin/python examples/SimpleSupportDesk/langgraph/app.py

# Interactive browser visualizer via `aorg viz` (http://127.0.0.1:5180)
dotnet run --project src/core/AutoOrg.Cli -- viz examples/SimpleSupportDesk/desk.aorg \
  --bindings examples/SimpleSupportDesk/bindings/aorg.dev.toml --mock-tools --port 5180
```
