# Running an Org with `aorg-server`

## Host your refund desk

If you built `refund.aorg` in [Language Basics](/language-tutorial), [install `aorg-server`](/installing#aorg-server). Check that `aorg-server --version` matches `aorg --version`. Older servers may not recognize the file syntax.

Run this from the folder containing your verified file:

```sh
aorg-server --spec refund.aorg --mock-tools --ui --port 8080
```

Open [Mission Control](http://127.0.0.1:8080/mission/) and repeat the two refund requests from [Language Basics](/language-tutorial#_6-run-the-desk-in-mission-control). The server parks the second request until you approve it. In **Flights**, look for `ROLE_TASK_PARKED`, then `World:FinanceLead` before `Tool:PaymentsApi.refund` for `T-2`.

Stop the server with `Ctrl+C` before reusing port 8080.

The rest of this tutorial uses a different example from the [Verification Walkthrough](/verification-walkthrough) to show how to send payouts through Mission Control or `curl`.

## 1. Start `aorg-server`

Start the server in appliance mode with `--mock-tools` (stubs `BankApi.pay` locally) and `--ui` (serves Mission Control at `/mission` and OpenAPI docs at `/docs`). Approvals default to `deferred`, so approval-gated requests park cleanly into the inbox without blocking HTTP connections:

```sh
aorg-server \
  --spec examples/VerificationWalkthrough/05-approval-gate-pass.aorg \
  --mock-tools \
  --ui \
  --port 8080
```

If you have not installed `aorg-server` globally, replace `aorg-server` with `dotnet run --project src/maf/AutoOrg.Server --`.

## 2. Track A: Mission Control UI

Open `http://127.0.0.1:8080/mission` in your browser:

1. **Send an auto-approved payout:** On the **Live Map**, click **Dispatch message**, choose `Customer -> Intake / PayoutRequested`, enter `order_id: "ORD-100"` and `amount_usd: 200`, and submit. Watch the route pulse through `Intake` and `PayoutGate`.
2. **Trigger a human approval gate:** Dispatch a second `PayoutRequested` with `order_id: "ORD-200"` and `amount_usd: 2000`. Because `2000 > 1000`, `PayoutGate` parks at `FinanceLead` and a `1 pending ->` badge appears on the `FinanceLead` role node.

![Mission Control Live Map showing PayoutGate, observed routes, and a pending FinanceLead approval](/screenshots/server-tutorial-map.png)

3. **Approve in Inbox:** Click the pending badge (or open **Inbox**), review the parked state snapshot (`pending_usd: 2000`), and click **Approve**. `PayoutGate[ORD-200]` resumes, runs `BankApi.pay` through the outbox, and settles.

![Mission Control Inbox showing the parked FinanceLead approval for ORD-200](/screenshots/server-tutorial-inbox.png)

4. **Inspect persisted state:** Open **State** and filter to `PayoutGate` to confirm both `ORD-100` (`paid_usd: 200`) and `ORD-200` (`paid_usd: 2000`) are settled.

![Mission Control State view showing both settled PayoutGate instances](/screenshots/server-tutorial-state.png)

5. **Replay the flight:** Open **Flights** (or click **Flights** on `ORD-200`) to inspect the correlation timeline, span, and execution vs. queue-wait breakdown, or click **Play on map** to replay it visually.

![Mission Control Flight Recorder showing the ORD-200 timeline and timing breakdown](/screenshots/server-tutorial-flights.png)

## 3. Track B: HTTP and `curl`

You can drive the exact same workflow directly over HTTP.

### Auto-approved payout (`ORD-100`)

Amounts up to `$1,000` match the `AutoPay` row of `PayoutTier`, commit `PayoutGate` state, call `BankApi.pay` through the durable outbox, and emit `PayoutSettled`:

```sh
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/Intake/PayoutRequested \
  -H "Content-Type: application/json" \
  -d '{
    "correlationId": "ORD-100",
    "sender": "Customer",
    "payload": { "order_id": "ORD-100", "amount_usd": 200 }
  }'
```

```json
{
  "ok": true,
  "correlationId": "ORD-100",
  "envelopeId": "env_4e01c0118c44",
  "ingressPod": "10.0.0.162",
  "externalOutputs": [
    {
      "sender": "PayoutGate",
      "msgType": "PayoutSettled",
      "payload": { "order_id": "ORD-100", "amount_usd": 200 }
    }
  ],
  "receiptId": "rcpt_5c3f5235692cb75623b2449bf891212e",
  "status": "completed",
  "outcome": "committed"
}
```

Inspect the persisted state for `PayoutGate[ORD-100]`:

```sh
curl -sS http://127.0.0.1:8080/v1/state/PayoutGate/ORD-100
```

```json
{
  "actor": "PayoutGate",
  "key": "ORD-100",
  "fields": { "paid": true, "pending_usd": 0, "paid_usd": 200 }
}
```

### Human approval gate (`ORD-200`)

Amounts over `$1,000` route to `NeedsFinance` and park at the `FinanceLead` approval gate:

```sh
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/Intake/PayoutRequested \
  -H "Content-Type: application/json" \
  -d '{
    "correlationId": "ORD-200",
    "sender": "Customer",
    "payload": { "order_id": "ORD-200", "amount_usd": 2000 }
  }'
```

Because `PayoutGate` parked waiting for `FinanceLead`, `externalOutputs` is empty. List pending role tasks to get the `taskId`:

```sh
curl -sS http://127.0.0.1:8080/v1/role-tasks/pending
```

```json
{
  "mode": "deferred",
  "interactive": false,
  "pending": [
    {
      "taskId": "rt_c451df4aa983af91f74fa511d17bed45",
      "correlationId": "ORD-200",
      "actorName": "PayoutGate",
      "actorKey": "ORD-200",
      "roleName": "FinanceLead",
      "taskName": "ApprovePayout",
      "boundHash": "ORD-200",
      "actorStateSnapshot": { "paid": false, "pending_usd": 2000, "paid_usd": 0 }
    }
  ]
}
```

Respond to the task using its `taskId`:

```sh
curl -sS -X POST http://127.0.0.1:8080/v1/role-tasks/rt_c451df4aa983af91f74fa511d17bed45/respond \
  -H "Content-Type: application/json" \
  -d '{ "response": { "approved": true }, "reason": "Verified invoice" }'
```

```json
{ "resolved": true, "applied": true, "ingressPod": "10.0.0.162" }
```

::: tip Authenticating roles in production
Unauthenticated `/respond` calls are allowed only when every listener is bound to localhost (`127.0.0.1`). In production, configure OIDC/JWT (`oidc_authority` / `jwt_hmac_secret` + `role_principal.<Role>`), signed HMAC callbacks (`role_task_hmac_secret`), or `admin_api_key`. See the [Endpoint security matrix](/server/clustering-and-security#endpoint-security-matrix) for exact rules.
:::

Check `PayoutGate[ORD-200]` again to confirm the payout settled:

```sh
curl -sS http://127.0.0.1:8080/v1/state/PayoutGate/ORD-200
```

```json
{
  "actor": "PayoutGate",
  "key": "ORD-200",
  "fields": { "paid": true, "pending_usd": 2000, "paid_usd": 2000 }
}
```

Query the flight log for that correlation:

```sh
curl -sS "http://127.0.0.1:8080/v1/flights?correlationId=ORD-200"
```

## 4. OpenAPI Docs and Client SDK Generation

Every public-facing ingress route and `msg` schema declared in the `.aorg` spec is published automatically as an OpenAPI 3.1 specification at `http://127.0.0.1:8080/openapi.json` (with interactive docs at `http://127.0.0.1:8080/docs`). You can point standard OpenAPI tools such as `openapi-generator`, `kiota`, or `openapi-typescript` at `/openapi.json` to generate strongly typed client SDKs for your organization.

## Next Steps

- [No-Code Server Reference (`aorg-server`)](/server) for multi-org control-plane mode (`--mode api`), clustering, authentication, and persistence bindings.
- [.NET SDK (MAF)](/maf-guide) to embed the runtime in a custom .NET application with native C# tools.
- [Python SDK (LangGraph)](/langgraph-guide) to embed the runtime in a Python application.
