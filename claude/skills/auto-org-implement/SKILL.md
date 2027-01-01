---
name: auto-org-implement
description: Wire a verified .aorg organization to declarative bindings (aorg.<env>.toml), no-code aorg-server, or Plane 3 leaf adapters in .NET 10 (MAF/Orleans) and Python 3.12 (LangGraph/DeepAgents) without modifying verified law.
---

# `auto-org` Plane 3 Implementation Skill

## Three-Plane Boundary Rule
- **NEVER hand-code actor state machines, approval counters, or routing ACLs in C# or Python.** Those live in `*.aorg` and execute through Plane 1's verified `OrgStepKernel`.
- **Prefer declarative bindings before writing host code.** Many specs run with zero host code in `aorg-server` using `[tools.*]` (`mcp`, `http`, `cli`) and `[externs.*]` (`http`, `wasm`).
- **When custom host code is needed, implement ONLY Plane 3 leaves** against Plane 2 zero-logic contracts:
  1. **Tool Adapters:** Implement Roslyn-generated `I<Tool>Tool` (.NET) or `aorg contracts --lang python` `<Tool>Tool(Protocol)` (Python).
     - For `irreversible` tools, **always deduplicate using `ctx.IdempotencyKey`** (provided deterministically by Plane 1's post-commit outbox).
  2. **`extern` Leaf Functions:** Implement `I<Org>Externs` / `IOrgExternDispatcher` (.NET) or `<Org>Externs(Protocol)` / `externs={"fn": callable}` (Python). Keep `extern` calls read-only and idempotent (they run pre-commit); Plane 1 rolls back the actor turn if `ensures` is violated.
  3. **Optional `external_impl` Custom Agents:** Wrap custom `agent` implementations (never `actor`s) inside `AgentCapabilityShell` (.NET) or `CapabilityShell` (Python) so org-wide safety proofs stay intact.

## Declarative Bindings (`bindings/aorg.<env>.toml`)

Expand secrets via `${ENV_VAR}` placeholders; never commit literal tokens.

### 1. Model and Judge Providers
Switch providers in TOML with no `.aorg` changes:
- **Microsoft Foundry (`[foundry]`):** `[models.tiers.*]` with `provider = "foundry"`, `protocol = "responses" | "chat_completions"`; `[judges.decision_tiers.*]` with `mode = "native_decisions" | "calibrated_logprobs"`.
- **Amazon Bedrock (`[bedrock]`):** `provider = "bedrock"`, `protocol = "converse"`, judges with `mode = "constrained_token"`.
- **Google Vertex AI (`[vertex]`):** `provider = "vertex"`, `protocol = "generate_content"`, judges with `mode = "constrained_token"`.
- **OpenRouter (`[openrouter]`):** `provider = "openrouter"`, judges with `mode = "constrained_token"`.
- **GitHub Copilot SDK (`[copilot]`):** `provider = "copilot"` (supports optional BYOK `backend_provider`), judges with `mode = "constrained_token"`.

### 2. Declarative Tools & Externs (Zero Host Code)
- **MCP (`backend = "mcp"`):** `transport = "http"` (Streamable HTTP `url` + `header.*`) or `transport = "stdio"` (`command`, `args`, `env.*`), with `map.<aorg_op> = "<remote_tool>"`. Generate starter `.aorg` + TOML bindings with `aorg mcp import`, or import pre-generated libraries from `libs/`.
- **Events in (`[events.<name>]`):** Makes what is new in another app a message to the organization, from any MCP server with something to read. Only for organizations created from an AI app. `url` (or `command`), `tool` with `with.<arg>` (or `resource`), `every = "5m"`, `items` and `id` (paths), `message` and `sender` (a checked `input`), `map.<field> = "<path>"`. For plain text, `map.<field> = "$result"` sends the whole result when it changes. When `connect_tool` says the server tells about events by itself, prefer `event = "<name>"` with `with.<arg>` and `map.<field> = "data.<path>"`, and leave out `tool`, `every`, `items` and `id`. If the organization also writes to that service, add `ignore.<path> = "<value>"` so it doesn't answer itself.
- **HTTP (`backend = "http"`):** Sends `POST` JSON `{ tool, op, correlationId, caller, idempotencyKey, args }`, so the endpoint must be written for it; reach a public API through its MCP server or CLI instead. Adds `Idempotency-Key` and `X-AutoOrg-Correlation-Id` headers and optional `map.<op> = "/path"`.
- **CLI (`backend = "cli"`):** Direct `ArgumentList` execution (no shell) with allowlisted `subcommand.<op>` templates supporting `{param}`, `{correlation_id}`, and `{idempotency_key}`.
- **Externs (`[externs.<name>]`):** Supports `backend = "http"` and sandboxed `backend = "wasm"` (`aorg-server`), both preserving `.aorg` `ensures` rollback.

### 3. Persistence, Threads, Sandboxes & Traffic Controls
- **`[actors]`:** `in_memory`, `json_dir`, `sqlite` (Python), `postgres`, `azure_table`, `cosmos` (or `--cluster orleans` for native Orleans grain persistence). **Durable actor reminders (`reminder`) automatically follow `[actors]`** with no extra service.
- **`[memories.*]`:** `in_memory`, `json_kv`, `jsonl_hash_log`, `artifact_dir`, `foundry_embeddings`, `git_memory_graph`, `postgres_*`, `azure_blob`, `azure_table`, `cosmos_kv`.
- **`[threads]` & Compaction:** `ttl_hours` and `[threads.compaction]` (or per-agent `[agents.<Name>.compaction]`) with `strategy = "none" | "sliding_window" | "summarize" | "prune_tools"`, `trigger_tokens`, `trigger_ratio`, `keep_recent_turns`, and `max_tool_result_chars`.
- **`[files]`:** Storage for `File` / `List<File>` attachments (`in_memory`, `local`, or cloud).
- **`[sandboxes]` & `[sandboxes.profiles.*]`:** `local_dir`, `docker`, `k8s_agent_sandbox`, `aca_sandbox`, `daytona`, `e2b`, with `seed_files`, `egress = "deny_all" | "proxy_only" | "allow_all"`, and zero-secret `[[sandboxes.profiles.<p>.credentials]]` entries (`name`, `hosts`, `header`, `scheme`, `secret_env = "ENV_VAR_NAME"` as the bare env var name without `${...}`). Attach `sandbox_profile` on `[agents.<Name>]` or on stdio/CLI `[tools.*]` when running inside chiseled `aorg-server` containers.
- **`[ingress]` & `[delivery]`:** Durable ingress inbox is on by default (`inbox = "auto"`); `[ingress.targets.<Actor>].lane_concurrency > 1` is allowed only on `reentrant` actors. Use `[delivery]` / `[delivery.targets.<Target>]` for internal flow control and `max_hops` cycle breaking (it counts actor emits and agent-to-agent messages, not an agent's messages to an actor).
- **`[mcp_server]`:** Expose verified `verify` `input` routes as inbound MCP tools (`POST /mcp`). Configure `[mcp_server]` (`token = "${AORG_MCP_TOKEN}"`, `wait_sec`) and per-tool `[mcp_server.tools.<tool_name>]` with required keys `target`, `message`, and `sender` (plus optional `title`, `description`, `destructive`).
- **`[tunables]`, `[telemetry]`, `[shadow]`:** Under `[tunables]`, quote keys containing `#` (e.g. `"RiskGate#0" = 0.70`, never a subtable) and keep values inside proven `[min..max]` bounds; configure `[telemetry].replay_log` for `aorg replay` / `aorg learn`, and `[shadow]` for zero-side-effect canary evaluation (`aorg shadow-report`).

## Standard Workflow
1. Verify and seal:
   - Dev: `aorg verify specs/<org>.aorg --fail-on-vacuity`
   - Prod: `aorg build specs/<org>.aorg -o specs/<org>.orgir.json --sign-key keys/aorg-proof.key.pem --strict`
2. Run locally with Mission Control UI (no host code needed when tools are declarative or stubbed):
   - `aorg-server --spec specs/<org>.aorg --bindings bindings/aorg.dev.toml --ui --watch` (add `--mock-tools` before wiring live tools).
3. If writing custom Plane 3 adapters:
   - Python: `aorg contracts specs/<org>.aorg --lang python -o contracts.py`
   - .NET: add `<AdditionalFiles Include="specs/<org>.aorg" />` to `.csproj`.
4. Before rolling out spec updates, check upgrade compatibility and behavioral regressions:
   - `aorg diff old.aorg new.aorg --impact` (`NO_SEMANTIC_CHANGE`, `HOT_SWAP_SAFE`, `MIGRATION_SAFE`, or `REDEPLOY_REQUIRED`).
