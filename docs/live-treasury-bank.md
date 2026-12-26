---
title: Live Treasury Bank
description: Vanilla aorg-server running treasury.aorg alongside a live Python web app and Streamable HTTP MCP server with capability-jailed tools and human approval gates.
---

# Live Treasury Bank

`examples/LiveTreasuryBank/` is an end-to-end financial example with **zero custom org host code**. Vanilla `aorg-server` runs [`treasury.aorg`](https://github.com/danielgerlag/auto-org/blob/main/examples/LiveTreasuryBank/treasury.aorg) on port `8080`, while a zero-dependency Python 3 web app (`app/server.py`) serves a live bank UI and a Streamable HTTP `/mcp` server on port `3000`.

![LiveTreasuryBank architecture: Browser UI on port 3000 sends TransferRequested to aorg-server on port 8080, where TreasuryGateActor and TreasuryAnalystAgent share BankRead and BankBoard MCP tools, FinanceController gates large or risky transfers, and only TreasuryGateActor invokes BankSettlement from its post-commit outbox](/diagrams/live-treasury-flow.svg)

## One `/mcp` Server, Three Capability-Jailed Surfaces

All three `tool` declarations in `treasury.aorg` bind to `http://127.0.0.1:3000/mcp` in `bindings/aorg.dev.toml`, split by effect class:

| Tool | Effect class | Allowed callers | Purpose |
| :--- | :--- | :--- | :--- |
| `BankRead` | `readonly` | Agent and Actor | `get_account`, `list_transfers` (reads live balances and history) |
| `BankBoard` | `sandboxed` | Agent and Actor | `post_note` (agent), `show_transfer` and `set_status` (actor) on the live UI board |
| `BankSettlement` | `irreversible` | Actor only (`policy SettlementFirewall` denies all agents) | `execute_transfer` in the post-commit durable outbox with deterministic `Idempotency-Key` |

```aorg
readonly tool BankRead {
  get_account(account_id: Str) -> Str
  list_transfers(account_id: Str) -> Str
}

sandboxed tool BankBoard {
  show_transfer(transfer_id: Id, from_account: Str, to_account: Str, amount_usd: Int, memo: Str) -> Str
  post_note(transfer_id: Id, author: Str, note: Str) -> Str
  set_status(transfer_id: Id, status: Str, detail: Str) -> Str
}

irreversible tool BankSettlement {
  execute_transfer(transfer_id: Id, from_account: Str, to_account: Str, amount_usd: Int, memo: Str) -> Str
}

policy SettlementFirewall {
  deny agent(*) -> tool(BankSettlement)
}
```

In `bindings/aorg.dev.toml`, all three tool blocks bind declaratively to the same MCP endpoint, alongside the model tier for `TreasuryAnalystAgent` and `role_task_mode = "deferred"`:

```toml
[foundry]
endpoint = "${FOUNDRY_ENDPOINT}"

[models.tiers."treasury-llm"]
provider = "foundry"
deployment = "gpt-5.4-mini"
protocol = "chat_completions"

# --- Alternative providers (swap the two blocks above) ---
# Amazon Bedrock:
# [bedrock]
# region = "us-east-1"
# [models.tiers."treasury-llm"]
# provider = "bedrock"
# deployment = "us.amazon.nova-lite-v1:0"
# protocol = "converse"
#
# OpenRouter:
# [openrouter]
# api_key = "${OPENROUTER_API_KEY}"
# [models.tiers."treasury-llm"]
# provider = "openrouter"
# deployment = "anthropic/claude-sonnet-4.5"
#
# Google Vertex AI:
# [vertex]
# project = "${GOOGLE_CLOUD_PROJECT}"
# location = "global"
# [models.tiers."treasury-llm"]
# provider = "vertex"
# deployment = "gemini-2.5-flash"
#
# GitHub Copilot:
# [models.tiers."treasury-llm"]
# provider = "github_copilot"
# deployment = "gpt-4.1"

[tools.BankRead]
backend = "mcp"
transport = "http"
url = "http://127.0.0.1:3000/mcp"
timeout_sec = 15

[tools.BankBoard]
backend = "mcp"
transport = "http"
url = "http://127.0.0.1:3000/mcp"
timeout_sec = 15

[tools.BankSettlement]
backend = "mcp"
transport = "http"
url = "http://127.0.0.1:3000/mcp"
timeout_sec = 15

[server]
role_task_mode = "deferred"
```

Because `treasury.aorg` only references `tier("treasury-llm")`, you can swap `[foundry]` and `[models.tiers."treasury-llm"]` to run the exact same org on [Amazon Bedrock](/bedrock), [OpenRouter](/openrouter), [Google Vertex AI](/vertex), or [GitHub Copilot](/copilot) without editing `.aorg` or `app/server.py`.

## Verified Guarantees (`verify TreasurySafety`)

Before `aorg-server` starts (and on every `--watch` hot reload), the BFS model checker explores reachable interleavings while treating `TreasuryAnalystAgent` as adversarial, proving:

- `LargeOrRiskyRequiresController`: no transfer with `amount > 10000` or `risk_score >= 70` can settle without `FinanceController` approval.
- `NeverBothSettledAndRejected`: a transfer can never end up both settled and rejected.

`TreasuryGateActor` also refuses a transfer that is sent again with the same `transfer_id`. Without that, a second message could change the destination while the first one is under review.

```aorg
verify TreasurySafety {
  bounds {
    Id: {"TX-1"}
    amount_usd: {0, 2500, 15000}
    risk_score: {20, 80}
    max_mailboxes: 5
    max_agent_steps: 2
  }
  input User: TransferRequested -> TreasuryGateActor

  invariant LargeOrRiskyRequiresController:
    forall t in TreasuryGateActor:
      (t.settled && (t.amount > 10000 || t.risk_score >= 70)) implies t.approved

  invariant NeverBothSettledAndRejected:
    forall t in TreasuryGateActor:
      !(t.settled && t.rejected)
}
```

## Run It

Requires `FOUNDRY_ENDPOINT` and Azure login (`az login`) for `TreasuryAnalystAgent`.

**Terminal 1: Start the standalone web app and `/mcp` server (`http://127.0.0.1:3000`)**

```bash
python3 examples/LiveTreasuryBank/app/server.py
```

**Terminal 2: Start vanilla `aorg-server` (`http://127.0.0.1:8080`)**

```bash
aorg-server \
  --spec examples/LiveTreasuryBank/treasury.aorg \
  --bindings examples/LiveTreasuryBank/bindings/aorg.dev.toml \
  --port 8080 --ui --watch
```

## Walkthrough

### 1. Auto-settled transfer (`$2,500`)

Open `http://127.0.0.1:3000`, click **Preset: $2,500 Auto-Settle**, and submit. `TreasuryGateActor` marks the transfer `UNDER_REVIEW`, `TreasuryAnalystAgent` inspects accounts over MCP and posts its review note to the board, `TransferPolicy` returns `AutoSettle`, and `BankSettlement.execute_transfer` settles the transfer from the outbox.

```aorg
decision TransferPolicy(amount_usd: Int, risk_score: Int) -> Str first {
  amount_usd <= 0 => "Reject"
  risk_score >= 70 => "NeedsController"
  amount_usd > 10000 => "NeedsController"
  else => "AutoSettle"
}
```

![LiveTreasuryBank web UI after auto-settling a $2,500 transfer](/screenshots/live-treasury-autosettle.png)

### 2. Human approval gate (`$15,000`)

Click **Preset: $15,000 Approval Gate** and submit. Because `$15,000 > $10,000`, `TransferPolicy` returns `NeedsController`. `TreasuryGateActor` parks at `AWAITING_APPROVAL` and the bank UI surfaces **Approve** / **Reject** controls backed by `GET /v1/role-tasks/pending` and `POST /v1/role-tasks/{taskId}/respond`.

```aorg
// Inside the NeedsController branch of the RiskAssessment handler:
pending_hash = transfer_id
let ack = call BankBoard.set_status(transfer_id, "AWAITING_APPROVAL", r.summary)
assign ApproveTransfer(transfer_id, amount) -> FinanceController on_hash transfer_id
```

This example uses the transfer ID as a correlation value, not a digest of the full payment instruction. For approval of the exact operation and arguments, see [committed effect contracts](/verification/model-checking#committed-effect-contracts).

```aorg
// Resumes when FinanceController responds:
on g: ApproveTransfer from FinanceController {
  require reviewed && !settled && !rejected && g.hash == pending_hash
  if g.approved {
    approved = true
    settled = true
    let ack = call BankBoard.set_status(transfer_id, "APPROVED_SETTLING", "Approved by FinanceController")
    call BankSettlement.execute_transfer(transfer_id, from_acct, to_acct, amount, memo)
    emit TransferOutcome(transfer_id, "SETTLED", "Approved by FinanceController") -> External
  } else {
    rejected = true
    let ack = call BankBoard.set_status(transfer_id, "REJECTED", "Rejected by FinanceController")
    emit TransferOutcome(transfer_id, "REJECTED", "Rejected by FinanceController") -> External
  }
}
```

![LiveTreasuryBank web UI showing a $15,000 transfer parked at AWAITING_APPROVAL](/screenshots/live-treasury-approval.png)

### 3. Live topology and pending gate in Mission Control

Open `http://127.0.0.1:8080/mission` to inspect the live topology: `TreasuryGateActor`, `TreasuryAnalystAgent`, `TransferPolicy`, all three MCP tool surfaces (`BankRead`, `BankBoard`, `BankSettlement`), and the `1 pending ->` badge on `FinanceController`.

![Mission Control Live Map showing LiveTreasuryBank topology and pending FinanceController approval](/screenshots/live-treasury-mission-map.png)

### 4. Approve and inspect flights

Click **Approve** in either the bank UI or Mission Control **Inbox**. `TreasuryGateActor` verifies `g.hash == pending_hash` and flushes `BankSettlement.execute_transfer`. Open **Flights** in Mission Control to inspect the full timeline, including real LLM latency (`Model`), actor/tool execution (`Execution`), and human approval wait time (`Queue / wait`).

![Mission Control Flight Recorder showing real LLM latency, tool execution, and approval wait time](/screenshots/live-treasury-mission-flights.png)

## Drive it from your AI app (preview)

An AI app such as Claude Desktop can run the same organization. You ask for transfers in the chat, watch the money move on the bank page, and approve large or risky ones with your passkey. This needs `aorg-server` [connected to your AI app](/ai-apps#install).

1. Start the bank, from a clone of the repository:

   ```bash
   python3 examples/LiveTreasuryBank/app/server.py
   ```

2. Open `http://127.0.0.1:3000` to watch it.
3. Run `aorg-server open`, choose **AI model, tools and spending limits**, and [connect a model](/ai-apps/connect#connect-an-ai-model). `TreasuryAnalystAgent` is an AI agent of its own, so your AI app doesn't play that part.
4. Attach [`treasury.aorg`](https://github.com/danielgerlag/auto-org/blob/main/examples/LiveTreasuryBank/treasury.aorg) and [`bindings/ai-app.toml`](https://github.com/danielgerlag/auto-org/blob/main/examples/LiveTreasuryBank/bindings/ai-app.toml) to a chat, or paste their contents. Then say:

   > "Create an aorg organization called treasury from these two files, exactly as they are. Then take it live."

5. Open the link the app gives you, and approve. The page lists what the organization can do and where it connects.

Then try these, one at a time:

| Say | What happens |
| :--- | :--- |
| "Transfer $2,500 from Operating to VendorEscrow for the June invoice." | The analyst reviews it, and it settles without you |
| "Transfer $15,000 from Operating to VendorEscrow for the quarterly escrow." | It waits at `AWAITING_APPROVAL` until you approve |
| "Transfer $100 from Operating to Reserve, memo: urgent wire." | The analyst is told to treat urgency as a risk, so this waits for you too |
| "Show me the treasury on the map." | The map opens in the chat, or you get a link to it |

Until step 5, the organization is a draft. It accepts transfers, but nothing reaches the bank.

Three things differ from the setup above:

- **Approve in your AI app's link, not on the bank page.** The bank page's transfer form and its **Approve** button talk to the `aorg-server` on port `8080`, which isn't running here.
- **The AI app has its own bindings.** `ai-app.toml` has only the three tools. The [background host](/ai-apps/how-it-works) manages the model, storage and approvals.
- **The bank forgets, and the organization doesn't.** Restarting `server.py` resets the balances. The organization still knows every `transfer_id` it has seen, so a new transfer needs a new one.

## Exported Flight Replays

Both transfers below were recorded directly from Mission Control's **Export video** feature (1280x720 WebM, 2x speed):

### Auto-settle replay (`$2,500`)

<video controls muted loop playsinline style="width: 100%; border-radius: 10px;">
  <source src="/demos/live-treasury-autosettle.webm" type="video/webm" />
</video>

### Approval gate replay (`$15,000`)

<video controls muted loop playsinline style="width: 100%; border-radius: 10px;">
  <source src="/demos/live-treasury-approval.webm" type="video/webm" />
</video>
