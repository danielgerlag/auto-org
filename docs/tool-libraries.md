---
title: Tool Libraries & MCP Import
description: Use pre-generated .aorg tool libraries for popular MCP servers and CLIs, import any live MCP server with aorg mcp import, or author and share your own reusable libraries.
---

# Tool libraries and MCP import

Reusable `.aorg` libraries (`lib`) package external tool signatures, effect classifications (`readonly`, `sandboxed`, `irreversible`), default `policy` firewalls, and optional `skill` declarations so any organization can `import` them with one line and verify safety offline before provisioning credentials.

---

## 1. Pre-generated starter libraries (`libs/`)

This repository ships starter libraries under [`libs/`](https://github.com/danielgerlag/auto-org/tree/main/libs). Each library splits read-only operations from irreversible mutations and includes a starter `bindings.example.toml`:

| Library | Source | Starter bindings | Upstream backend | Default policy firewall |
| :--- | :--- | :--- | :--- | :--- |
| **Playwright** | [`libs/playwright/playwright.aorg`](https://github.com/danielgerlag/auto-org/blob/main/libs/playwright/playwright.aorg) | [`libs/playwright/bindings.example.toml`](https://github.com/danielgerlag/auto-org/blob/main/libs/playwright/bindings.example.toml) | Official Microsoft `@playwright/cli` (`backend = "cli"`) + pinned `SKILL.md` | None (`sandboxed`) |
| **Stripe** | [`libs/stripe/stripe.aorg`](https://github.com/danielgerlag/auto-org/blob/main/libs/stripe/stripe.aorg) | [`libs/stripe/bindings.example.toml`](https://github.com/danielgerlag/auto-org/blob/main/libs/stripe/bindings.example.toml) | Official `stripe` CLI (`backend = "cli"`) & hosted MCP (`https://mcp.stripe.com`) | `StripeControls` denies `StripeIrreversible`, `StripeMcpIrreversible` |
| **Google Ads** | [`libs/google-ads/google-ads.aorg`](https://github.com/danielgerlag/auto-org/blob/main/libs/google-ads/google-ads.aorg) | [`libs/google-ads/bindings.example.toml`](https://github.com/danielgerlag/auto-org/blob/main/libs/google-ads/bindings.example.toml) | Official `googleads/google-ads-mcp` (`backend = "mcp"`) + HTTP gateway template for spend mutations | `GoogleAdsControls` denies `GoogleAdsIrreversible` |
| **HubSpot** | [`libs/hubspot/hubspot.aorg`](https://github.com/danielgerlag/auto-org/blob/main/libs/hubspot/hubspot.aorg) | [`libs/hubspot/bindings.example.toml`](https://github.com/danielgerlag/auto-org/blob/main/libs/hubspot/bindings.example.toml) | Official `@hubspot/mcp-server` (`backend = "mcp"`) | `HubSpotControls` denies `HubSpotIrreversible` |
| **GitHub** | [`libs/github/github.aorg`](https://github.com/danielgerlag/auto-org/blob/main/libs/github/github.aorg) | [`libs/github/bindings.example.toml`](https://github.com/danielgerlag/auto-org/blob/main/libs/github/bindings.example.toml) | Official `github/github-mcp-server` (`https://api.githubcopilot.com/mcp/` or Docker stdio) | `GitHubControls` denies `GitHubIrreversible` |

> **Automatic policy qualification:** When you import a library with an alias (`import "../../libs/stripe/stripe.aorg" as stripe`), `auto-org` qualifies any `policy` rules inside that library (`StripeIrreversible` becomes `stripe.StripeIrreversible`). Any agent that binds `stripe.StripeIrreversible` fails static analysis with `AORG001`.

---

## 2. Using a library in a verified org

### Step 1: Import and gate irreversible calls

Give agents read-only (or non-destructive `sandboxed`) tools and route every `irreversible` tool call through a deterministic `actor` with human approval:

```aorg
import "../../libs/stripe/stripe.aorg" as stripe

org StripeRefundDesk version "1.0.0"

msg RefundReq(payment_intent: Str, amount_cents: Int)
msg RefundProposal(payment_intent: Str, amount_cents: Int, reason: Str)

role FinanceLead sla 4h timeout expire

approval ApproveRefund(payment_intent: Str, amount_cents: Int) {
  prompt "Approve this Stripe refund?"
}

agent SupportAgent {
  model "default" turns 4
  tools stripe.StripeRead(retrieve_payment_intent, list_customers)
  receives RefundReq
  emits RefundProposal -> RefundGate
  "Inspect the payment intent and propose a refund if eligible."
}

actor RefundGate[payment_intent: Str] {
  state {
    pending_cents = 0
    reason = ""
    closed = false
  }

  on p: RefundProposal from SupportAgent {
    require !closed && pending_cents == 0 && p.amount_cents > 0
    pending_cents = p.amount_cents
    reason = p.reason
    assign ApproveRefund(payment_intent, p.amount_cents) -> FinanceLead
      for stripe.StripeIrreversible.create_refund(payment_intent, p.amount_cents, p.reason)
  }

  on r: ApproveRefund from FinanceLead {
    require !closed && pending_cents > 0
    closed = true
    if r.approved {
      call stripe.StripeIrreversible.create_refund(payment_intent, pending_cents, reason)
    }
  }
}

verify RefundSafety {
  bounds {
    payment_intent: {"pi_1"}
    amount_cents: {500, 15000}
    max_agent_steps: 2
    max_agent_emits_per_activation: 1
    max_world_inputs_per_key: 1
  }

  input Customer: RefundReq -> SupportAgent

  effect stripe.StripeIrreversible.create_refund from RefundGate {
    invariant FinanceApproved: approved_by(FinanceLead)
    at_most_once SingleRefund by payment_intent
  }
}
```

Verify offline with zero API keys:

```bash
aorg verify refund-desk.aorg --fail-on-vacuity
```

### Step 2: Copy the matching bindings into `bindings/aorg.<env>.toml`

Tool section names match the imported alias (`[tools."<alias>.<ToolName>"]`). Copy the relevant sections from the library's `bindings.example.toml` and pass secrets via environment variables:

```toml
[tools."stripe.StripeRead"]
backend = "cli"
command = "stripe"
args = ["--api-key=${STRIPE_API_KEY}"]
timeout_sec = 30
subcommand.retrieve_payment_intent = "payment_intents retrieve {payment_intent_id}"
subcommand.list_customers = "customers list --limit={limit}"

[tools."stripe.StripeIrreversible"]
backend = "cli"
command = "stripe"
args = ["--api-key=${STRIPE_API_KEY}", "--idempotency={idempotency_key}"]
timeout_sec = 30
subcommand.create_refund = "refunds create --payment-intent={payment_intent} --amount={amount_cents} --reason={reason}"
```

To import a library from another GitHub repository instead of a local relative path, use a pinned `github:` URI and run `aorg fetch` so `aorg.lock` records the commit SHA and SHA-256 digest for offline verification:

```bash
aorg fetch refund-desk.aorg
```

---

## 3. Generating your own library from any MCP server (`aorg mcp import`)

[`aorg mcp import`](/cli#commands) connects to any stdio or Streamable HTTP MCP server, paginates `tools/list`, maps JSON Schema input types to `.aorg` types (`Str`, `Int`, `Float`, `Bool`, `List<T>`, `Option<T>`), and writes both an importable `.aorg` `lib` and matching `[tools.*]` TOML bindings (including `map.<aorg_op> = "<remote-op>"` whenever remote tool names contain hyphens or reserved words).

### Streamable HTTP MCP server

```bash
aorg mcp import \
  --url https://api.githubcopilot.com/mcp/ \
  --header "Authorization: Bearer $GITHUB_TOKEN" \
  --header "X-MCP-Toolsets: repos,issues,pull_requests" \
  --name GitHub \
  -o libs/github/github.aorg \
  --emit-bindings libs/github/bindings.example.toml
```

### Local stdio MCP server

```bash
aorg mcp import \
  --cmd npx --arg -y --arg @hubspot/mcp-server \
  --env "PRIVATE_APP_ACCESS_TOKEN=$HUBSPOT_ACCESS_TOKEN" \
  --name HubSpot \
  -o libs/hubspot/hubspot.aorg \
  --emit-bindings libs/hubspot/bindings.example.toml
```

### Existing `mcp.json` or `aorg.<env>.toml` bindings

```bash
# Import directly from a VS Code / Claude Desktop mcp.json
aorg mcp import --mcp-json .vscode/mcp.json --server linear \
  -o libs/linear/linear.aorg \
  --emit-bindings libs/linear/bindings.example.toml

# Or introspect a [tools.<Name>] entry already declared in your bindings file
aorg mcp import --bindings bindings/aorg.dev.toml --tool Expenses -o libs/expenses/expenses.aorg
```

### Useful flags

| Flag | Purpose |
| :--- | :--- |
| `--include <pat,...>` / `--exclude <pat,...>` | Filter imported MCP tools by exact name or `*` glob (repeatable) to keep the capability surface narrow. |
| `--default-effect <class>` | Effect class for MCP tools that omit `annotations` (`pure`, `readonly`, `sandboxed`, or `irreversible`; default `sandboxed`). Use `--default-effect irreversible` for financial, CRM, or ERP servers so unannotated tools fail closed. |
| `--effect <class>` / `--single` | Force all imported ops into a single `tool` block instead of splitting by MCP annotations. |
| `--snippet` | Emit bare `tool` declarations without a `lib` header (for pasting directly into an `org` file). |
| `--lib-name <Name>` / `--version <semver>` | Customize the generated `lib <Name> version "<semver>"` header. |

### Post-import security review checklist

When `aorg mcp import` sees MCP `annotations`, it splits tools into:
- `readOnlyHint: true` → `readonly tool <Name>Read`
- `destructiveHint: true` → `irreversible tool <Name>Irreversible`
- everything else → `sandboxed tool <Name>Mutate` (or `--default-effect`)

Always review the generated `.aorg` file before committing it:

1. **Audit effect classes.** Many upstream MCP servers leave `destructiveHint` unset on operations that move money, send emails, post to Slack, or mutate production records. Move any operation with real-world side effects into the `irreversible` tool block (or pass `--default-effect irreversible` during import).
2. **Add a default `policy` firewall.** Append `policy <Name>Controls { deny agent(*) -> tool(<Name>Irreversible) }` so every importing org blocks direct agent access automatically.
3. **Replace hardcoded secrets in `bindings.example.toml`.** Replace any literal tokens captured from `--header` or `--env` with `${ENV_VAR}` placeholders before committing.
4. **Format and check.** Run `aorg fmt libs/<name>/<name>.aorg` (and `aorg fmt --check` in CI).

---

## 4. Authoring your own CLI or HTTP library

For CLIs (such as `playwright`, `stripe`, `sf`, `gh`, `aws`, `az`, or `kubectl`) or internal REST APIs that don't expose an MCP server, write a `.aorg` `lib` directly and pair it with declarative `backend = "cli"` or `backend = "http"` bindings.

### CLI library pattern (`backend = "cli"`)

`CliToolAdapter` invokes the binary directly via `ArgumentList` (never a shell) and substitutes `{param}`, `{correlation_id}`, and `{idempotency_key}` inside allowlisted `subcommand.<op>` templates. Because omitted `Option<T>` values would leave empty placeholders in flag templates, prefer **required scalar parameters** on CLI operations:

```aorg
lib SalesforceCli version "1.0.0"

readonly tool SalesforceRead {
  query_soql(soql: Str, target_org: Str) -> Str
  get_record(sobject: Str, record_id: Str, target_org: Str) -> Str
}

irreversible tool SalesforceIrreversible {
  update_record(sobject: Str, record_id: Str, values: Str, target_org: Str) -> Str
  delete_record(sobject: Str, record_id: Str, target_org: Str) -> Str
}

policy SalesforceControls {
  deny agent(*) -> tool(SalesforceIrreversible)
}
```

Companion `bindings.example.toml`:

```toml
[tools."sf.SalesforceRead"]
backend = "cli"
command = "sf"
timeout_sec = 30
subcommand.query_soql = "data query --query={soql} --target-org={target_org} --json"
subcommand.get_record = "data get record --sobject={sobject} --record-id={record_id} --target-org={target_org} --json"

[tools."sf.SalesforceIrreversible"]
backend = "cli"
command = "sf"
timeout_sec = 30
subcommand.update_record = "data update record --sobject={sobject} --record-id={record_id} --values={values} --target-org={target_org} --json"
subcommand.delete_record = "data delete record --sobject={sobject} --record-id={record_id} --target-org={target_org} --json"
```

### HTTP library pattern (`backend = "http"`)

For REST gateways (for example, campaign budget mutations not exposed by an upstream MCP server, or internal ERP/payment microservices), bind `backend = "http"`. The runtime sends `POST` JSON with `Idempotency-Key` and `X-AutoOrg-Correlation-Id` headers and maps operations via `map.<op>`:

```toml
[tools."gads.GoogleAdsIrreversible"]
backend = "http"
url = "${GOOGLE_ADS_GATEWAY_URL}"
header.Authorization = "Bearer ${GOOGLE_ADS_GATEWAY_TOKEN}"
timeout_sec = 30
map.update_campaign_budget = "/campaigns/budget"
map.set_campaign_status = "/campaigns/status"
```

Use the gateway's final address: [redirects are errors](/server/bindings#redirects-are-errors) for HTTP and MCP tools.

### Running stdio MCP & CLI tools in chiseled `aorg-server` containers

The production chiseled `aorg-server` container intentionally omits `/bin/sh`, `node`/`npx`, `python3`/`uvx`, and third-party CLIs. When deploying a library that uses `transport = "stdio"` or `backend = "cli"`:

- Prefer **`transport = "http"`** (Streamable HTTP MCP) or **`backend = "http"`** whenever the vendor offers a hosted endpoint or sidecar container; or
- Attach **`sandbox_profile = "..."`** on `[tools."<alias>.<ToolName>"]` so `aorg-server` executes the stdio MCP server or CLI inside a configured Docker or Kubernetes sandbox container (see [Portable Agent Sandboxes](/sandboxes)).

### Optional: bundling a `skill`

If a CLI or tool benefits from usage instructions for agents (like [Playwright](https://github.com/danielgerlag/auto-org/blob/main/libs/playwright/playwright.aorg)), declare a `skill` block inside the same `lib` and pin it with `aorg fetch`:

```aorg
lib BrowserKit version "1.0.0"

sandboxed tool BrowserCli {
  open(url: Str) -> Str
  snapshot() -> Str
}

skill BrowserGuide {
  description: "Snapshot before interacting with page elements."
  source: "github:org/agent-skills/triage/SKILL.md@main"
}
```

Any change to the pinned skill content changes `law_sha256` (auditable provenance) while leaving `contract_sha256` unchanged so existing bindings stay compatible.
