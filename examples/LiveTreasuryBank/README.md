# LiveTreasuryBank — Vanilla `aorg-server` + Live Web App MCP Server

An end-to-end financial example with **zero custom org host code**: the org runs vanilla in `aorg-server`, while a zero-dependency Python 3 stdlib web app (`app/server.py` + `app/index.html`) exposes a live browser UI and a Streamable HTTP `/mcp` endpoint.

## What `treasury.aorg` is doing

```
Browser UI (:3000) ──POST /v1/ingress/TreasuryGateActor/TransferRequested──▶ aorg-server (:8080)
       ▲                                                                            │
       │ SSE (/events)                                   ┌──────────────────────────┴──────────────────────────┐
       │                                                 ▼                                                     ▼
app/server.py (/mcp) ◀── BankRead / BankBoard ── TreasuryGateActor (keyed by transfer_id) ──▶ TreasuryAnalystAgent (LLM)
                     ◀── BankSettlement (outbox, Idempotency-Key) ──┘          ▲
                     ◀── GET/POST /v1/role-tasks/* (FinanceController) ─────────┘
```

### 1. One `/mcp` server, three capability-jailed tool surfaces
All three `tool` blocks in `treasury.aorg` bind to `http://127.0.0.1:3000/mcp` in `bindings/aorg.dev.toml`, but `.aorg` splits them by **effect class**:

| Tool | Effect class | Who can call it | What it does in the web app |
| :--- | :--- | :--- | :--- |
| `BankRead` | `readonly` | **Agent & Actor** | `get_account`, `list_transfers` — inspects live balances and history |
| `BankBoard` | `sandboxed` | **Agent & Actor** | `post_note` (agent), `show_transfer` and `set_status` (actor) — updates the live UI board |
| `BankSettlement` | `irreversible` | **Actor only** (`policy SettlementFirewall` denies all agents) | `execute_transfer` — debits/credits accounts in the post-commit durable outbox with a deterministic `Idempotency-Key` |

### 2. Step-by-step lifecycle of a transfer
1. **Intake (`TreasuryGateActor` on `TransferRequested`):** Keyed by `transfer_id` (one isolated state machine per transfer). The actor reads the source account via `BankRead.get_account`, marks the transfer `UNDER_REVIEW` on the live board via `BankBoard.set_status`, and emits `TransferReviewRequest` to `TreasuryAnalystAgent`.
2. **AI risk review (`TreasuryAnalystAgent`):** Calls `BankRead.get_account` and `BankRead.list_transfers`, evaluates the balance and memo, posts its finding (with `[risk_score=...]`) directly to the web UI via `BankBoard.post_note`, and emits `RiskAssessment` back to `TreasuryGateActor`. It cannot call `BankSettlement`.
3. **Deterministic policy (`TransferPolicy`):** An SMT-verified `first` decision evaluates `(amount_usd, risk_score)`:
   - `amount_usd <= 0` → **`Reject`** (`REJECTED`)
   - `risk_score >= 70` **or** `amount_usd > 10000` → **`NeedsController`** (`AWAITING_APPROVAL` + `assign ApproveTransfer(transfer_id, amount) -> FinanceController on_hash transfer_id`)
   - Otherwise → **`AutoSettle`** (`SETTLING` + post-commit `BankSettlement.execute_transfer`)
4. **Role sign-off (`FinanceController`):** With `role_task_mode = "deferred"` in `bindings/aorg.dev.toml`, parked tasks appear at `GET /v1/role-tasks/pending`. The web app polls `/api/role-tasks` (on every SSE update and every 2s) and renders Approve/Reject buttons that call `POST /v1/role-tasks/{taskId}/respond`. On approval, `TreasuryGateActor` verifies `g.hash == pending_hash && g.approved` and flushes `BankSettlement.execute_transfer` via the outbox.

### 3. Formal verification (`verify TreasurySafety`)
Before `aorg-server` starts (and on every `--watch` hot-reload), the model checker explores all reachable interleavings—treating `TreasuryAnalystAgent` as adversarial—and proves:
- **`LargeOrRiskyRequiresController`:** No transfer with `amount > 10000` or `risk_score >= 70` can ever settle without `FinanceController` approval.
- **`NeverBothSettledAndRejected`:** A transfer can never end up both settled and rejected.

## Run It (2 Terminals)

**Terminal 1 — Start the standalone web app + `/mcp` server (`http://127.0.0.1:3000`):**

```bash
python3 examples/LiveTreasuryBank/app/server.py
```

**Terminal 2 — Start vanilla `aorg-server` (`http://127.0.0.1:8080`):**

```bash
aorg-server \
  --spec examples/LiveTreasuryBank/treasury.aorg \
  --bindings examples/LiveTreasuryBank/bindings/aorg.dev.toml \
  --port 8080 --ui --watch
```

Open `http://127.0.0.1:3000` to transact and watch the live activity feed (and optionally `http://127.0.0.1:8080/ui` for the `aorg-server` topology visualizer):

1. Click **Preset: $2,500 Auto-Settle** → Submit → watch `TreasuryGateActor` mark `UNDER_REVIEW`, `TreasuryAnalystAgent` read accounts and post a review note, and `TreasuryGateActor` auto-settle via `BankSettlement.execute_transfer`.
2. Click **Preset: $15,000 Approval Gate** (or submit a smaller transfer with `"urgent"` in the memo) → watch it park at `AWAITING_APPROVAL`, then click **Approve** right in the web UI (or in `aorg-server`'s `/ui` Approval Inbox) to settle.
3. Click **+ Deposit $10,000 to Operating** to transact directly as a human user alongside the org.

## Drive It from an AI App (Preview)

Claude Desktop and other MCP apps can run the same organization with [`bindings/ai-app.toml`](bindings/ai-app.toml). You ask for transfers in the chat and approve them with your passkey. See [Drive it from your AI app](https://auto-org.io/live-treasury-bank#drive-it-from-your-ai-app-preview).

`tests/desktop/treasury-bank.test.mjs` tests both ways to run it.
