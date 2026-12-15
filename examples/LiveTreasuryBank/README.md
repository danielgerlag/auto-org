# LiveTreasuryBank — Vanilla `aorg-server` + Live Web App MCP Server

An end-to-end financial example with **zero custom org host code**: the org runs vanilla in `aorg-server`, while a zero-dependency Python 3 stdlib web app (`app/server.py` + `app/index.html`) exposes a live browser UI and a Streamable HTTP `/mcp` endpoint.

Both the generative **agent** (`TreasuryAnalystAgent`) and the deterministic **actor** (`TreasuryGateActor`) call the **same** MCP tools (`BankRead` and `BankBoard`) to inspect accounts and update the live web UI, while irreversible settlement (`BankSettlement.execute_transfer`) is firewalled to the actor's post-commit outbox (`Idempotency-Key`) behind a `FinanceController` approval gate for transfers `> $10,000` or `risk_score >= 70`.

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
2. Click **Preset: $15,000 Approval Gate** → Submit → watch it park at `AWAITING_APPROVAL`, then click **Approve** right in the web UI (or in `aorg-server`'s `/ui` Approval Inbox) to settle.
3. Click **+ Deposit $10,000 to Operating** to transact directly as a human user alongside the org.
