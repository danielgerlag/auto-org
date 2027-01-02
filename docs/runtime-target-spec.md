---
title: Runtime Target Implementation Spec
description: Normative specification and certification checklist for building new auto-org runtime targets such as Google ADK, Temporal, or TypeScript Durable Objects.
---

# Runtime target implementation specification

This document defines the normative contract that any new `auto-org` execution target (for example Google ADK, Temporal, Cloudflare Durable Objects, CrewAI, or a custom Rust/Go engine) must satisfy to run verified `.orgir.json` bundles produced by `aorg build`.

The core rule of `auto-org` is **zero logic codegen**. A runtime target never translates `.aorg` actors or decisions into target-language source files. Instead, it embeds a conformant Sans-I/O `OrgStepKernel` that interprets the verified Plane 1 `OrgBundle` and bridges pre-commit effects, post-commit outbox items, capability-jailed agents, and human approval gates to the host framework.

---

## 1. Plane 1 `OrgBundle` loading and integrity

Before executing any envelope or accepting a hot-swap, a runtime target must verify the `.orgir.json` manifest against a caller-selected `ProofPolicy` (`unsafe_unverified`, `dev_bfs`, or `strict_formal`).

### Canonical `contractSha256` algorithm

Recompute the SHA-256 hex digest of the UTF-8 canonical contract string built from `bundle.ir` (entries sorted lexicographically by ordinal `name`, each line terminated by `\n`; accept `\r\n` hashes as well when reading Windows-generated bundles):

```text
ORG:<ir.name>
ENUM:<e.name>=<v1>,<v2>,...
MSG:<m.name>(<f1.name>:<f1.typeName>,<f2.name>:<f2.typeName>,...)
TOOL:<t.name>:<t.effect>{<op1.name>(<p1.name>:<p1.typeName>,...)->ReturnType;...}
EXTERN:<fn.name>(<p1.name>:<p1.typeName>,...)->ReturnType
ROLETASK:<rt.name>(<p1.name>:<p1.typeName>,...)->{[?]<f1.name>:<f1.typeName>,...}
REQUIRES:conservation-v1:<irSha256>          # only when any verify block declares conservation claims
ASSURANCE:<canonicalSha256(ir.assurance)>    # only when ir.assurance is present
```

Reject the bundle if:
- Recomputed `contractSha256` does not equal `bundle.contractSha256`.
- `bundle.lawSha256` is missing or not a 64-character lowercase hex string.
- `ir.assurance` is present and the bundle does not satisfy `strict_formal` admission (an `assurance` declaration forces `strict_formal` even if the caller passed `dev_bfs` or `unsafe_unverified`), declares unsupported `key_relation` or `conservation` claims, has a changed `abstractionSha256`, or triggers any `AssurancePolicy.Blockers` error.
- `proof_policy == dev_bfs` and `attestation.passed != true` or `attestation.tier` is not `dev_bfs` or `strict_formal`, or `attestation.certificate` is present and names a different `contractSha256`/`lawSha256`.
- `proof_policy == strict_formal` and the unsigned `attestation.tier` is the only evidence. A strict runtime must ignore unsigned fields. It accepts the bundle only when `attestation.envelope` (DSSE, in-toto Statement v1, ECDSA P-256/SHA-256) verifies against a configured trusted key and the signed certificate:
  - has `contractSha256` and `lawSha256` equal to the bundle's, `irSha256` equal to the canonical hash of `bundle.ir`, and `abstractionSha256` equal to the canonical hash of `bundle.ir.verifications`;
  - has `tier == "strict_formal"` and passes every strict-formal rule (exhaustive, non-vacuous, zero skipped decisions, all properties proved, every required engine completed).

  A runtime that embeds the verifier may instead re-derive the certificate on load. See [Proof-carrying bundles](/verification/certificates-and-trust#proof-carrying-bundles-certificates-and-trust) for the certificate format, canonical JSON rules, and trust model.

### Zero-downtime hot-swap (`lawSha256`)

A runtime target supporting hot-swap must expose a method equivalent to `HotSwapBundle(nextBundle)`:
1. Verify `nextBundle` integrity under the active `ProofPolicy`.
2. Require `currentBundle.contractSha256 == nextBundle.contractSha256` (if it differs, fail closed and require a full redeploy).
3. Re-validate active `[tunables]` overrides against `nextBundle`.
4. Open the memory stores that `nextBundle` adds. If this or any earlier step fails, the current bundle stays fully active.
5. Swap the memory grants, step kernel and agent definitions while preserving live actor states, memory stores, and agent threads. Put the memory grants in force first ([Memory access across a hot swap](#memory-access-across-a-hot-swap)).

---

## 2. Sans-I/O `OrgStepKernel` contract

The step kernel must be pure and deterministic: zero network calls, zero file I/O, zero clocks, zero randomness. Every runtime target must pass 100% of the golden conformance vectors emitted by:

```bash
aorg conformance <spec.aorg> -o vectors.json
```

When replaying a vector, answer judge effects with its `mockJudgeResult` and other effects with a fixed stand-in for the declared return type: `false` for `Bool`, `0.0` for `Float`, `Double` and `Decimal`, `0` for `Int64`, an empty collection for `List<T>` and `Set<T>`, the first declared member for an enum, and `"Passed"` otherwise.

### Turn lifecycle

Given `(actorName, entityKey, committedState, envelope)`:
1. **Routing ACL check.** Match a handler on `actor` where `handler.msgType == envelope.msgType` and (`envelope.sender in handler.allowedSources` or `"*" in handler.allowedSources`). Reject mismatches with an ACL security error.
2. **Envelope deduplication.** If `envelope.envelopeId` is already in `committedState.processedEnvelopeIds`, immediately return `duplicate` with zero state mutation and zero outbox items.
3. **Draft isolation.** Clone `committedState` into `draftState`. Execute statements sequentially until one of five terminal outcomes occurs:
   - `need_effect(continuationId, effect)`: suspends execution before commit to request a pre-commit `judge`, `read_only`/`pure`/`sandboxed_mutating` tool, or `extern`. Calling `advance()` before `resume(continuationId, value)` must raise an error.
   - `guard_blocked`: a `require` expression evaluated to false; discard `draftState`.
   - `stashed(updatedState)`: a `stash_until` expression evaluated to false; append `envelope` to `committedState.stashedEnvelopes` (preserving pre-turn fields) and persist.
   - `contract_violation(code, detail)`: evaluation error, failed `extern ... ensures` postcondition, violated local actor `invariant`, or violated committed `effect` contract (`approved_by`, `at_most_once`, or `effect` invariant); discard `draftState` and emit zero outbox items.
   - `committed(newState, outbox, unstashed, decisionsEvaluated)`: evaluate committed `effect` contracts against `(actor, entityKey, envelope, draftState, outbox)` and update `newState.effectLedger`, add `envelope.envelopeId` to `newState.processedEnvelopeIds`, drain `stashedEnvelopes` into `unstashed`, and return the committed state plus ordered post-commit outbox intents.

### Expression, decision, and idempotency parity rules

- **Declared state types.** Convert defaults and writes immediately, before the next expression reads the field. Apply the same conversion after reload and on rebase. A `Float` stores a finite double even when assigned `2`; an `Int` stores a checked signed 32-bit integer even when assigned `2.0`. Floating-point zero is stored as positive zero; set literals and membership treat both signs as `0`. Never truncate fractions or wrap out-of-range values. Invalid defaults fail compilation; unrepresentable writes report `EVAL_ERROR` and roll back the whole turn. A number assigned to `Str`, `Id` or `Hash` becomes its invariant text. Structured values converted to text use compact JSON with `System.Text.Json` relaxed escaping, including uppercase surrogate-pair escapes for non-BMP characters. Apply these rules recursively to list elements, set literals and `+=` members, preserving nulls and using the underlying type for non-null optional values. Check 11.15 exercises both Float defaults and writes before persistence.
- **Checked effect results.** Before resuming a turn with an `extern` result, or a pre-commit tool result bound to a variable, check it against the declared return type. Null is valid only for optional types. `Int` and `Int64` take whole numbers in range, `Float`, `Double` and `Decimal` finite numbers, `Bool` booleans, and enums the names of declared members. `Str`, `Id`, `Hash` and `Role` convert numbers, booleans and structured values to text as state writes do. Check `List<T>` and `Set<T>` elements recursively, and accept a JSON array given as text. Other types pass through. A mismatch ends the turn with `contract_violation("RETURN_TYPE_VIOLATION")`, before any `ensures` is evaluated. For adapters that only return text (`cli`, `mcp`), the host decodes numeric, boolean and JSON array text into the declared type before handing it to the kernel and before recording it for replay. A discarded tool result is checked only for `Int` and `File`.
- **Decisions.** Support all five decision modes: `unique`, `first`, `collect`, `utility`, and `protocol` (`daci`, `signoff`, `consent`, `quorum_vote`).
- **Canonical decision summaries.** Record every `let x = D(...)` in `decisionsEvaluated` using canonical string formatting so `learn` and `shadow` logs match across runtimes: `"null"` for null/None, sorted `"{" + ",".join(sorted(items)) + "}"` for sets/collections, and plain stringification for scalars.
- **Irreversible tool idempotency keys.** Never execute tools classified as `external_irreversible` in the IR pre-commit. Enqueue them into the post-commit outbox with deterministic escaped key:
  `escape(orgName) + ":" + escape(actorName) + ":" + escape(entityKey) + ":" + escape(envelopeId) + ":" + seq`
  where `escape(s)` replaces `%` with `%25` and `:` with `%3A`. Use `__stateless__` for a stateless turn's `entityKey`, not the unkeyed stateful actor key `__singleton__`.
- **Expressions.** `in` and `subset_of` compare set and list members by their string representations. `len`, `size`, and `count` count UTF-16 code units for strings and elements for collections.
- **Role assignment order.** Expand a set of roles in ordinal UTF-16 order before assigning effect IDs. Preserve list order and the order of already persisted assignments.
- **All outbox kinds.** Every runtime must handle all 10 post-commit outbox intents: `irreversible_tool`, `emit`, `assign_role_task`, `escalate`, `append_memory`, `curate_memory`, `schedule_timer`, `cancel_timer`, `schedule_reminder`, and `cancel_reminder`.
- **Role-task context.** Deliver `context_args` to in-process handlers using the task's declared parameter types, both on first dispatch and after recovery. For example, restore `Set<Role>` from a JSON array and `Float` from an integral JSON number. Webhook cards and other JSON projections still use arrays for sets.
- **Stateless actors (`stateless actor`).** Execute turns without acquiring a per-key persistence lock and without writing to the actor state store. Stateless actors cannot declare `state` fields or schedule timers/reminders (`AORG026`). `[delivery.targets.<Actor>] max_concurrency` limits their turns, and `[telemetry] replay_log` and `[shadow]` cover them, as for other actors. A turn counts against the limit only until it has its outcome, not while its effects are delivered, because a receiver can lead back to the same actor. Nothing records which effects of a stateless turn are done, so a busy receiver must never make the turn run again: everything the turn sends waits for its receiver, however long that takes, instead of deferring the source batch. The same goes for the answer to a role task it assigned. A failed delivery still retries the source batch and repeats the turn. Host code that submits a message from inside an actor's turn and waits for it must not lead back to that actor through a stateless one, because neither could finish. The same goes for a message that leads back to a stateless actor whose limit is reached.
- **Reentrant actors (`reentrant actor` / `reentrant on`).** Release the per-`(actorName, entityKey)` turn lock while awaiting a pre-commit `judge`, non-irreversible `call`, or `extern` effect so concurrent envelopes for the same key can interleave. On resume, call `RebaseState(freshCommitted)` to apply pre-yield field mutations onto the latest committed state without clobbering interleaved turns' field writes, `processedEnvelopeIds`, or `stashedEnvelopes`.
- **Ephemeral timers (`timer` / `cancel timer` / `on timer`).** Process-local, in-memory schedules driven by a single min-heap timer (`ActorTimerScheduler` using `TimeProvider` in .NET, `heapq` + `Condition` in Python). Timers are lost on process crash or grain deactivation and dispatch synthetic envelopes from system sender `__timer__` with message type `__timer__:<timer_name>`.
- **Durable reminders (`reminder` / `cancel reminder` / `on reminder`).** Persisted in an `IReminderStore` (`ReminderStore` in Python) resolved by `ReminderStoreFactory` (`in_memory`, `json_dir`, `postgres`, `azure_table`, `cosmos`) or native Orleans `IRemindable`. `ReminderScheduler` sleeps until the exact next deadline (`PeekNextDueAsync`) and wakes early on push notifications (`StartWakeupListenerAsync` — `LISTEN/NOTIFY` on Postgres, in-process callback on local stores). Each reminder fire generates a deterministic envelope ID incorporating `(schedule_id, tick_seq)` so re-scheduling a one-shot reminder never collides with earlier processed IDs, and dispatches from system sender `__reminder__` with message type `__reminder__:<reminder_name>`.

---

## 3. Two-phase crash-safe actor persistence

Every stateful, non-reentrant actor turn must be serialized by a per-`(actorName, entityKey)` lock (distributed `pg_advisory_lock` on Postgres, or single-threaded actor grain/durable object). State commits must follow two-phase identified-batch durability:

1. **Phase 2A (Durable commit).** Atomically persist `(newState, batch)` — appending an immutable identified batch (`batchId`, `createdAt`, `correlationId`, `effects`, `replayEnvelopes`) to `pendingBatches` without overwriting older undelivered batches — BEFORE executing any post-commit effect.
2. **Phase 2B (Outbox flush & stash replay).** Execute each batch effect in order (passing `idempotencyKey` to irreversible tools and stable envelope IDs to emitted messages) and replay `replayEnvelopes`.
3. **Phase 2C (Batch acknowledgement).** Atomically acknowledge only `batchId` from `pendingBatches` without rewriting newer actor state or dropping sibling batches.
4. **Startup & distributed stale-batch recovery (`recover_pending_outboxes` / `recover_stale_distributed_outboxes`).** On boot (or on a periodic cluster reaper), load persisted entries with unacknowledged `pendingBatches`, flush them idempotently, and acknowledge each completed batch.

### Failed deliveries

A failed delivery is one of three kinds:

- **Temporary.** A lost or refused connection, a timeout, HTTP `408`, `425`, `429` or `5xx` except `501` and `505`, or a transient error of a database or storage service. Repeat it for `failure_window_hours` after the first failure.
- **Limited.** Everything unknown, HTTP `401`, `403`, `404`, `407`, `409`, `423` and `3xx`, and a failed agent turn. Repeat it until `failure_max_attempts` failures of this kind.
- **Permanent.** Other `4xx`, `501`, `505`, an unknown emit target, a denied memory effect of the batch itself, and an exceeded tool budget. Don't repeat it.

Rules that every runtime and store must keep:

1. **Wait.** The first wait is the minimum of `failure_backoff_sec`. It doubles up to the maximum. Jitter shortens it by at most a fifth. Don't schedule an attempt at or after the end of the window. Dead-letter the batch instead.
2. **Persist.** Store `first_failed_at_utc` and `next_attempt_at_utc` in the same write as the failure. No recovery, restart or replica delivers the batch before `next_attempt_at_utc`. A waiting tool batch also holds back the later tool batches of its actor instance.
3. **Reset.** The failure fields belong to the effect that failed. When `delivered_through` advances past it, clear them in the same write. If the progress before it couldn't be stored, record its index as `failed_effect`, and keep the fields while `delivered_through` isn't past that index. Otherwise storing the progress later would restart the window of a call that was already tried. Both runtimes store `never_sent: true` while every failure of that effect came before its tool was reached. An operator can't confirm such a call.
4. **Old calls.** When the window is over, don't deliver a batch that can repeat an irreversible call. Dead-letter it. This covers a host that was down. Such a batch has a tool call, or an emit to an agent or a stateless actor, at or after `delivered_through`. Look at all of them, because a lost checkpoint can hide which one was tried. Check again before each effect up to the one that failed, because repeating the earlier ones takes time. Also check before each effect of a stateless actor and each agent turn that the batch reached, because the message can wait for its receiver or for a conversation. A role's answer, and what follows from it, is still delivered after the window.
5. **Requeue.** Clear the failure fields except `first_failed_at_utc` and `failed_effect`. After the window, refuse to requeue a batch that rule 4 covers until the caller confirms it, and then clear those two as well. A requeue checks the batch's state in the same write. Refuse it while an attempt is running.
6. **Warn.** After failed attempt 5 and every 12th one after it, log a warning and record `OUTBOX_BATCH_RETRYING` with the first failure, the next attempt and the end of the window.
7. **No attempts for a busy receiver.** A deferral uses `retry_backoff_ms` and changes none of these fields.

A store can also keep each effect as a queued item of its own, as the Orleans grains do. The failure fields then belong to the item, so rule 3 and `failed_effect` don't apply. Rule 2 still does: a waiting effect holds back the rest of its turn, and later turns with a tool call if its turn has one.

Rule 4 has a gap. If the process dies during the first attempt of a call, no failure is stored, so recovery sends the call again whatever its age. The age of the batch can't replace the missing record: a call that waited behind a stuck one is just as old and was never sent. To close the gap, a store would have to write "about to send" before every irreversible call. No runtime does that, because it adds a write to every call to cover a crash that is followed by an outage longer than the window.

### Cross-runtime actor and reminder schemas

- **Actor records.** `.NET` and `Python` share the same versioned actor document schema (`schema_version: 1`, `actor_name`, `key`, `state`, `pending_batches`). Within `state`, store `fields`, `set_fields`, `processed_ids`, `stashed_envelopes` and the optional `effect_ledger` and `actor_version`. Each pending batch may also carry a lease-fenced `delivered_through` cursor (omitted when `0`, advanced only under an active delivery lease), `hop_count` for internal cycle breaking, and the failure fields `attempts`, `limited_attempts`, `last_error`, `first_failed_at_utc`, `next_attempt_at_utc`, `failed_effect` (omitted unless it is above `delivered_through`), `never_sent` (omitted when `false`) and `dead`. Use snake_case wire keys and kind `emit`. Readers reject PascalCase structural names, `processed_envelope_ids`, conflicting aliases and unknown effect kinds including `emit_message`. See `tests/fixtures/persistence/actor-v1.json` and the [migration guide](/persistence#actor-document-v1). Readers preserve `effect_ledger` in the same atomic write as state and outbox, and never clear `effect_ledger` when acknowledging a batch.
- **Hop counts.** `[delivery] max_hops` limits how many hops can follow one external message (`0` means no limit). An external message has hop count `0`. An actor's emit has one more than the message its turn handled, and so has a message from one agent to another. An agent's message to an actor or to `External` keeps the count of the message that reached the agent, so an actor-agent cycle is counted by the actor's emits. A replayed stashed message keeps the count of the turn that released it. A role's answer or timeout comes from outside the organization, so it starts again at `0`, whether the task was answered at once or parked. The count is stored with the batch and sent along when a message is forwarded to another pod. An emit above the limit is dropped and recorded as `DELIVERY_MAX_HOPS_EXCEEDED`, with the actor instance or `Agent:<name>` as its principal. The rest of the actor's batch, or of the agent's messages, is still delivered. The sender isn't told: an agent's tool call answers as usual, and the turn counts as one that emitted. A message that is delivered again keeps its count, so a redelivery ends at the same message. `max_hops` doesn't stop a cycle that passes through an approval, because each round waits for a new answer. It does limit the emits between two answers.
- **Reminder records.** Cross-runtime cloud reminder stores (`azure_table`, `cosmos`) store due timestamps as integer Unix epoch milliseconds (`NextDueEpochMs` / `nextDueEpochMs`), avoiding IEEE-754 precision loss on 64-bit ticks in JSON/Cosmos, and claim due rows atomically with ETag optimistic concurrency (`HTTP 412` on Azure Table, `_etag` on Cosmos) or `FOR UPDATE SKIP LOCKED` on Postgres.

---

## 4. Scoped memory, quarantine staging, and private isolation

A runtime must mediate every memory access through a `ScopedMemoryBroker` rather than exposing raw storage clients to agents:

- **Shared `group` ACLs.** Enforce `read`, `write`, `append`, `propose`, and `curate` grants declared in `ir.memoryGroups`, honoring per-agent attenuated permissions (`attenuatedPerms`).
- **Quarantine staging.** `propose` writes must never mutate canonical entries directly. Local KV, artifact-index and semantic stores persist a cross-runtime JSON document with `Canonical` and `Staged` fields. Staged items contain `ProposedBy` and `Entry`; semantic proposals also retain their `Id`. Promotion and removal share one atomic document replacement.
- **Atomic selective curation.** `curate <Memory>(<entry>)` and index-based curation (`CurateStagedAtIndex` / `CurateMatchingStaged`) must write the canonical entry FIRST (when promoting) and delete only the targeted staged item under a lock or database transaction, never clearing and re-proposing the full queue.
- **Private memory isolation.** `agent.privateMemory` stores must reject any caller where `callerAgent != ownerAgent`.
- **Semantic embedding fallback.** If a configured embedding endpoint fails or is unreachable, semantic stores must catch the error and degrade cleanly to lexical similarity rather than crashing turns.

### Memory access across a hot swap

The active bundle decides every memory access at the moment it happens, also for work that began under an earlier bundle. An access needs the caller's current group membership, its attenuation and the group's grant. In detail:

- **Agent turns in progress.** They keep their tools and prompt, but a memory tool whose access was revoked returns an error to the model, records `AGENT_TOOL_ERROR`, and the turn goes on. A turn builds its tools and reads memory for its prompt after it gets its conversation lock. If the bundle changes while a message waits for that lock, the prompt must contain only memory that both bundles let the agent read. A turn never gains access during an upgrade.
- **Instances pinned by `drain_in_flight`.** They run the old handlers and state schema, but the active grants apply to their `append` and `curate`.
- **Committed outbox batches.** `append` and `curate` are checked when they are delivered, not when they were committed. A denied effect dead-letters the rest of the batch at once, without retries, so no later effect runs as if the memory had been written. An operator can requeue the batch once a bundle grants the access again.
- **Operations in progress.** A read or write that started before the swap may finish. None may start under the old grants after it.

A store that both bundles declare with the same kind keeps its backend and data. A new store gets a backend from the current `[memories.*]` bindings. A removed store's backend is closed after its last operation, and its durable data is left alone. A store whose kind changed counts as removed and added.

---

## 5. Agent capability jail, threads, and System-1 judges

### Generative agent jail

When dispatching a message to an `agent` declared in `ir.agents`, the host framework adapter (MAF, LangGraph, Google ADK, etc.) must enforce:
1. **Tool allow-list.** Register ONLY tools listed in `agent.tools`, filtered to `allowedOps` when specified, and NEVER expose any tool denied by `policy` (`deny agent(*) -> tool(X)`).
2. **Emit route allow-list.** Expose structured emit tool(s) that validate `(msgType, target)` against `agent.emits` and schema-validate required payload fields before enqueuing messages. Every non-optional field must be present and every value must fit its declared type, including enum membership. Return a rejection to the model as the tool result and record `AGENT_EMIT_REJECTED`.
3. **Memory tools.** Expose only memory stores granted via `agent.memoryGroups` (with attenuated permissions) plus the agent's own `privateMemory`.
4. **Budgets.** Enforce `maxTurns` and `maxTokens` (when set). On budget exhaustion, terminate the run cleanly and emit an escalation to `agent.escalatesToRole`.
5. **Conversation threads.** When `agent.threadByField` is set, load/save conversation history keyed by `(agent.name, payload[threadByField])` through a `ThreadStore` supporting `load`, `save`, `delete`, `list_keys`, optional `ttl_hours`, and declarative compaction (`sliding_window`, `summarize`, or `prune_tools`, configurable globally under `[threads.compaction]` or per agent under `[agents.<Name>.compaction]`).

### Model failures

A failed model call must not disappear or escape as a host error. Record `AGENT_ERROR` with the tokens used so far, then:
1. **Retry.** Rethrow so the outbox batch retries only when all of these hold: the message came straight from a stateful actor's durable batch, the failure is transient, and the turn has emitted nothing and called no tool. A message relayed by a stateless actor or emitted by another agent does not qualify.
2. **Escalate.** Otherwise, if the turn emitted nothing, record `AGENT_ERROR_ESCALATE`, add `<role>:<correlationId>:ModelError:<exception type>` to the escalations for `agent.escalatesToRole`, and acknowledge the message. If the turn did emit, deliver those messages and do not escalate.
3. **Escalate dead letters.** When a batch is dead-lettered on an emit to an agent, escalate the same way.

Sandbox tools and tools a model harness brings itself count as tool calls.

**Redelivery.** After a turn, save what it emitted together with its processed marker and its conversation, and only then deliver those messages. Do this for a failed turn too if it emitted anything, but without its conversation. When the same envelope arrives again, record `AGENT_DUPLICATE_IGNORED` and deliver the saved messages again under the same envelope IDs, without running the model. Look for a saved turn right after taking the conversation lock, before anything that can fail for other reasons, such as checking the budget, building tools or finding a model.

Transient means HTTP `408`, `429`, `500`, `502`, `503` or `504`, a timeout, or a lost or refused connection. For Bedrock, it means only throttling and unavailability. Refusals by the org's own rules (routing, contracts, policy) are not model failures and must propagate.

Retry HTTP `429` and `503` on the model call itself first, up to 3 times, waiting `Retry-After` or 2, 4, then 8 seconds, and record each retry as `MODEL_RATE_LIMIT_RETRY`. The failure rules above apply once those retries run out. Do not let a provider SDK retry the same errors as well. For Bedrock, `[bedrock].max_retries` replaces the 3 and also covers server errors and lost connections. Calls that summarize a thread follow the same rules.

### System-1 neural judges (`judge`)

Judges run pre-commit, return typed structured verdicts (`noul`, `predicate`, `choice`, `score`), and must **fail closed**: if the LLM provider returns a content-filter rejection (`finish_reason == "content_filter"`, a Bedrock `guardrail_intervened` / `content_filtered` stop, or HTTP 400 content-policy block), return maximum risk (`1.0` for `noul`, `true` for risk `predicate`, or the fail-safe choice) rather than passing untrusted input through. Bedrock's `constrained_token` mode satisfies this with a hard digit readout. Foundry `calibrated_logprobs` and `native_decisions` stay Foundry-only.

---

## 6. Declarative bindings (`bindings/aorg.<env>.toml`)

Runtimes must expand `${ENV_VAR}` references in TOML string values and validate sections eagerly at startup. In .NET (`OrgBindingsConfig`) and Python (`autoorg_core.bindings.OrgBindingsConfig`), the loader returns typed, read-only entries with the same defaults. An invalid value in Python fails at load with its section and key, for example `[tools.Payments].timeout_sec must be an integer >= 0 (got 'soon').`

| Section | Required validation rules |
| :--- | :--- |
| `[tunables]` | Every key must exist as `DecisionName#idx` in `ir.decisions`; value must be finite and within `[minVal..maxVal]`. |
| `[threads]` & `[agents.<Name>.compaction]` | `ttl_hours` (if set) must be finite and `> 0`; `compaction.strategy` must be `none`, `sliding_window`, `summarize`, or `prune_tools`; `trigger_tokens > 0`; `trigger_ratio` in `(0, 1]`; `keep_recent_turns >= 0`; `max_tool_result_chars > 0` (when set). |
| `[shadow]` | `sample_rate` must be finite and in `[0.0, 1.0]`. Candidate `bundle` (if set) must pass `verify_bundle_integrity` under the engine's active `ProofPolicy`. |
| `[actors]` | `backend` must match a built-in or registered plugin store; unknown backends must fail closed. |
| `[memories.*]` | Support local backends (`in_memory`, `json_kv`, `jsonl_hash_log`, `artifact_dir`, `foundry_embeddings`) and pluggable cloud registries. |
| `[files]` | `backend` non-empty (`in_memory`, `local`, or cloud store); `max_bytes > 0`; `max_model_bytes > 0`. |
| `[ingress]` & `[ingress.targets.<Target>]` | Reject unknown keys in `[ingress]`; `[ingress.targets.<Target>].lane_concurrency > 1` is allowed only on `reentrant` actors (or actors with a `reentrant on` handler). |
| `[delivery]` & `[delivery.targets.<Target>]` | Reject unknown keys; `receiver_wait_ms >= 0`, `max_waiters_per_key >= 0`, `max_hops >= 0`, `internal_concurrency >= 1`, `retry_concurrency >= 1`, `retry_backoff_ms = [min, max]` with `0 <= min <= max`; `failure_backoff_sec = [min, max]` with `0 <= min <= max <= 86400` (default `[1, 300]`), `failure_window_hours` from `0` to `8760` (default `23`), `failure_max_attempts >= 1` (default `8`); `[delivery.targets.<Target>]` allows only `max_concurrency >= 0`. |
| `[mcp_server]` & `[mcp_server.tools.<Name>]` | Reject unknown keys; `wait_sec` in `[0, 300]`; non-empty `token`/`jwt_role` when declared; tool name 1 to 64 chars of `A-Z`, `a-z`, `0-9`, `_`, `-` with required `target`, `message`, `sender`. |
| `[bedrock]` | `region` (or `AWS_REGION` / `AWS_DEFAULT_REGION` / `BEDROCK_REGION`), optional `profile`, optional `endpoint_url`, `retry_mode` in `adaptive`, `standard` (or `AWS_RETRY_MODE`, default `adaptive`), `max_retries >= 0` (or `AWS_MAX_ATTEMPTS` minus one, default `5`). Required when any model or judge tier sets `provider = "bedrock"`. |
| `[models.tiers.*]` | `provider = "bedrock"` allows only `protocol = "converse"`; `provider = "vertex"` allows only `protocol = "generate_content"`; `provider = "copilot"` supports optional `backend_provider` (BYOK); `provider = "openrouter"` uses `[openrouter]`; every tier requires `deployment`. |
| `[judges.decision_tiers.*]` | `provider` in `bedrock`, `vertex`, `copilot`, or `openrouter` uses `mode = "constrained_token"` and requires `deployment`. `calibrated_logprobs` and `native_decisions` are Foundry-only. |
| `[vertex]` | `project` (or `GOOGLE_CLOUD_PROJECT` / `GCLOUD_PROJECT`), optional `location` (or `GOOGLE_CLOUD_LOCATION`, default `global`), optional `endpoint` (or `VERTEX_ENDPOINT`). A project is required when any model or judge tier sets `provider = "vertex"`. |
| `[copilot]` & `[openrouter]` | `[copilot]` configures GitHub Copilot SDK token/CLI/BYOK settings; `[openrouter]` configures `api_key` and optional `base_url`. |
| `[sandboxes]`, `[sandboxes.profiles.*]`, `[agents.*]` & `[tools.*]` | `backend` non-empty; `idle_ttl_minutes > 0`; `workspace_archive` in `none \| filestore`; per-profile `cpu > 0`, `memory_mb > 0`, `disk_mb > 0`, `egress` in `deny_all \| proxy_only \| allow_all`; every `credentials[]` rule requires `name`, non-empty `hosts`, non-empty `header`, and `secret_env` (or `secret_value`); every `[agents.<Name>].sandbox_profile` must reference a defined profile; `[tools.<Name>]` with `sandbox_scope = "caller"` cannot be called by actors and requires every calling agent to have a `sandbox_profile`; a tool's `sandbox_workspace` can name an agent with a sandbox of its own only if that agent has a thread key (`agent A[field]`); a `sandbox_workspace` name can't contain `:` or start with `__`; the locks that agents take (conversation, then workspace, then each called tool's workspace) can't form a circle, also not together with the running bundle's agents in an upgrade. |

---

## 7. Security, observability, replay, and Phase 2 shadow/learn

### HTTP ingress and human approval brokers
- **Ingress (`POST /ingress/{actor}/{msg_type}`).** Cap request body at `1 MiB`. Block internal principal spoofing (`sender` in roles/actors/agents or system senders `__timer__`/`__reminder__`) and reject declared `task` response types, `__timer__:*`, and `__reminder__:*` over public ingress (`403`). Reject a target that is not a declared actor or agent, including `External`, with `404`. When HMAC is configured, verify `sha256=` HMAC-SHA256 over `encode_length_prefixed(METHOD, PATH, SENDER, CORRELATION_ID, IDEMPOTENCY_KEY, TIMESTAMP) + "\n" + rawBody` (where `encode_length_prefixed` encodes each UTF-8 field as `<byte_len>:<value>` joined by `;`, and absent optional fields are empty strings) with a 300-second replay window. A verified request with no envelope id or idempotency key gets the envelope id `"ing_" + lowerhex(SHA256(encode_length_prefixed("autoorg.ingress_env.v1", SCOPE, METHOD, PATH, SENDER, CORRELATION_ID, TIMESTAMP, lowerhex(SHA256(rawBody)))))[:32]`, where `SCOPE` is the org name (or `orgId` in API mode), so an in-window replay dedups.
- **Signed role tasks (`POST /role-tasks/{correlation_id}/respond`).** Fail closed if no `SignedRoleTaskVerifier` is configured. Validate and coerce `response` against the declared `task` schema, compute `responseSha256` (`autoorg.role_task_response.v1`), and verify HMAC-SHA256 over length-prefixed `("autoorg.role_task.v1", orgName, correlationId, actorName, actorKey, roleName, taskName, boundHash, taskId, principalId, responseSha256, expiresAt)`; enforce `role_principals` allow-lists when configured and reject after `expiresAt`. Record each resolved response's signature and refuse to reuse it.
- **Outbound role-task cards.** Support `generic`, `slack` (Block Kit), and `teams` (Adaptive Card v1.4) webhook formats plus SLA timeout fallback (`expire`).

### OpenTelemetry spans and cross-runtime JSONL

Emit W3C OpenTelemetry spans under instrumentation scope `AutoOrg.Runtime`:
- `org.turn` (`org.name`, `org.law_sha256`, `org.actor`, `org.key`, `org.correlation_id`, `org.envelope_id`, `org.msg_type`, `org.sender`, `org.outcome`)
- `org.judge` (`org.judge`, `org.latency_ms`, `org.summary`)
- `org.agent` (`org.agent`, `org.msg_type`)
- `org.outbox` (`org.outbox.kind`, `org.tool`, `org.idempotency_key`)
- `org.human_gate` (`org.role`, `org.bound_hash`, `org.approved`)
- `org.ingress.admit` and `org.ingress.dispatch` when the durable ingress inbox is on (`org.lane`, `org.ingress.decision`, `org.ingress.attempt`, `org.ingress.queue_ms`, `org.outcome`; .NET only, the Python inbox records `INGRESS_*` flight events)
- `org.shadow` (`org.shadow.diverged`, `org.shadow.primary_law`, `org.shadow.candidate_law`, `org.shadow.primary_outcome`, `org.shadow.candidate_outcome`)

### Flight events

Every runtime records the same event names and JSON fields, so Mission Control and other readers need no per-runtime handling:

| Field | Type | Meaning |
| :--- | :--- | :--- |
| `timestamp` | string | ISO 8601 with a UTC offset |
| `correlationId`, `principal`, `eventKind`, `detail` | string | What happened, and to whom |
| `latencyMs` | integer | Elapsed time, or `0` when not measured |
| `inputTokens`, `outputTokens` | integer | Tokens the provider reported, or `0` |
| `costUsd` | number or null | Price of the tokens or tool call. `null` when no price is configured or nothing was used. |

| Area | Event names |
| :--- | :--- |
| Actor turns | `ACTOR_TURN`, `ACTOR_STASHED`, `ACTOR_DEDUP`, `ACTOR_GUARD_BLOCK`, `CONTRACT_VIOLATION`, `DECISION_EVAL` (stateful actors), `JUDGE_EVAL`, `ACTOR_TOOL_CALL`, `EXTERN_FN_CALL` |
| Agents | `AGENT_RUN`, `AGENT_ERROR`, `AGENT_ERROR_ESCALATE`, `MAX_TURNS_ESCALATE`, `AGENT_DUPLICATE_IGNORED`, `AGENT_EMIT`, `AGENT_EMIT_REJECTED`, `AGENT_TOOL_CALL`, `AGENT_TOOL_ERROR`, `MODEL_RATE_LIMIT_RETRY` |
| Delivery | `EXTERNAL_IN`, `EXTERNAL_OUT`, `OUTBOX_IRREVERSIBLE_CALL`, `OUTBOX_DEFERRED`, `OUTBOX_BATCH_RETRY_FAILED`, `OUTBOX_BATCH_RETRYING`, `OUTBOX_BATCH_DEAD`, `OUTBOX_CALL_CONFIRMED` (.NET only), `OUTBOX_LEASE_LOST` |
| Role tasks | `ROLE_TASK_REQUESTED`, `ROLE_TASK_PARKED`, `ROLE_TASK_RESPONDED`, `ROLE_TASK_EXPIRED` |
| Bundles | `BUNDLE_HOT_SWAPPED` |

`AGENT_RUN`, `AGENT_ERROR` and `JUDGE_EVAL` carry latency, tokens and cost. Tool events carry latency and cost. Other actor turn events carry latency. A runtime may add fields and event names, but must not rename these.

Record decisions when made. For local delivery, `ACTOR_TURN` and `AGENT_RUN` follow in-turn actions and precede consequences of the result. In particular:

* Record `AGENT_EMIT` and any hop-limit drop at the emit call, before `AGENT_RUN`. Store the original emits for redelivery and apply the limit again on replay, without rerunning the model.
* When an agent with output routes finishes normally without emitting, record `AGENT_RUN` then `MAX_TURNS_ESCALATE` with reason `AgentDidNotEmit`. A hard cap instead reports its actual reason after `AGENT_RUN`, even if the agent already emitted. Deliver those messages. This is distinct from explicit escalation and from model failure.
* Report a correlation budget crossed by model usage at turn settlement before `AGENT_RUN` or `AGENT_ERROR`, unless already reported by that turn's tool. Record each later denial too. Include the operation in a tool refusal. Retry diagnostics retain fractional seconds for subsecond deadlines.

The engine's escalation list answers **which** escalations occurred: distinct strings in first-seen order. Use the flight log for **how often**; repeated reports are not suppressed.

The hosts now agree on a previously unspecified ordering: record `ACTOR_TURN` when the turn commits, **before** delivering its effects, including for a stateless actor. A later delivery failure must not erase the completed turn.

### Replay and shadow records

Record pre-commit `effectResults` per actor turn, stateless ones included, to `[telemetry].replay_log` as JSONL compatible with `aorg replay` and `aorg learn`:

```json
{"envelopeId":"e1","correlationId":"c1","sender":"Client","target":"GateActor","msgType":"ReviewReq","payload":{"req_id":"c1"},"effectResults":[]}
```

Shadow evaluation (`[shadow]`) must clone pre-turn actor state, reuse recorded `effectResults` (zero duplicate LLM/judge/tool calls), never flush shadow outbox items, return `SHADOW_MISSING_EFFECT` if the candidate requests an unrecorded pre-commit effect, and append JSONL records compatible with `aorg shadow-report`.

---

## 8. Blueprint: implementing a Google ADK target (`autoorg-adk`)

Both language ecosystems already ship framework-agnostic runtime foundations with zero LLM-framework dependencies:

- **Python (`autoorg-core`, under `src/python/autoorg-core/`):** pure Python 3.11+ stdlib package (`import autoorg_core`) with zero mandatory dependencies. Future Python targets depend on `autoorg-core` and never pull in `langgraph`, `openai`, or `azure-identity`.
- **.NET 10 (`AutoOrg.Core` + `AutoOrg.Runtime`, under `src/core/`):** zero MAF, Foundry, Copilot SDK, OpenAI, or Azure dependencies. Companion persistence (`AutoOrg.Persistence.*`), telemetry (`AutoOrg.Telemetry.Otlp`), and Orleans (`AutoOrg.Runtime.Orleans`) depend only on `AutoOrg.Core` and `AutoOrg.Runtime`.

If you are building a Python **Google ADK** target (`src/adk/autoorg_adk/`), install `autoorg-core` + `google-adk` and replace only the agent/session/runner plane:

| `auto-org` concept | Recommended Google ADK mapping |
| :--- | :--- |
| Plane 1 `OrgStepKernel` + `OrgBundle` verification | Reuse `autoorg_core.PythonOrgStepKernel` and `autoorg_core.verify_bundle_integrity` directly (zero reimplementation). |
| `actor` state + outbox durability | Reuse `autoorg_core.ActorStateStore` (or wrap ADK `SessionService` state scoped per `(actor, key)` with two-phase outbox persistence). |
| `agent` declaration (`directive`, `model`, `tools`) | Instantiate `google.adk.agents.LlmAgent(name=ag["name"], model=tier_model, instruction=directive, tools=jailed_tools)`. |
| Capability jail (`agent.tools`, `agent.emits`, `memory_groups`) | Wrap each allowed tool op, emit route (`emit_<MsgType>`), memory read/propose, and `escalate` as `google.adk.tools.FunctionTool` callables enforcing `autoorg_core.ScopedMemoryBroker` and `allowed_routes`. Emit tools must pin each outbound `Id` field to the same-named, non-empty inbound field (fill when omitted, reject a different value without sending), as the .NET and LangGraph runtimes do by default. |
| `[thread_field]` conversation threads | Bind to ADK `BaseSessionService` (`InMemorySessionService` / `DatabaseSessionService` / `VertexAiSessionService`) keyed by `(app_name=org_name, user_id=agent_name, session_id=thread_key)`. |
| `max_turns` / `max_tokens` budgets | Enforce via ADK `before_model_callback` / `after_model_callback` hooks; abort with escalation when exceeded. |
| `judge` (System-1) | Lightweight Gemini structured-output call (`response_mime_type="application/json"`) with fail-closed `SAFETY` finish-reason handling. |
| Role task `assign` | ADK long-running `FunctionTool` / `ToolConfirmation` or `autoorg_core.WebhookRoleTaskBroker` (Slack/Teams/Webhook). |
| OTel + Replay + Shadow + Learn + Visualizer | Reuse `autoorg_core.OrgTelemetry`, `JsonlReplayRecorder`, `ShadowEvaluationRunner`, `optimize_tunables`, and `AutoOrgVisualizerServer` directly. |

---

## 9. Runtime target certification checklist

A runtime must meet all 15 areas below. These are requirements, not an assertion that the portable checks cover every behavior. Section 10 lists the automated checks' scope and gaps. A refusal must identify the rule that rejected the input: an unavailable operation, protocol failure, crash or unrelated error is never evidence of enforcement.

1. **Golden kernel conformance.** Passes 100% of vectors exported by `aorg conformance` for all example specs.
2. **Bundle integrity.** Rejects tampered `contractSha256`, malformed `lawSha256`, unsigned or forged-tier bundles under `ProofPolicy.STRICT_FORMAL`, signatures from untrusted keys, signed bundles whose IR was changed (even with recomputed hashes), and signed certificates that are vacuous or skipped decision tables. Accepts a `strict_formal` certificate DSSE-signed by a trusted key.
3. **Hot-swap safety.** Allows `lawSha256`-only hot-swap while preserving live actor states and refuses `contractSha256` mismatches. Applies the new memory grants and stores at once under both upgrade policies, also to instances that started before the swap, and keeps the data of stores that remain.
4. **Two-phase crash recovery.** Recovers and idempotently flushes persisted `pendingBatches` after a simulated mid-flush crash, including cross-runtime `.actor.json` files written by `.NET`.
5. **Capability jail & memory walls.** Blocks undeclared agent tools, undeclared emit routes, `Restricted` leaks, cross-agent `private_memory` reads, and ungranted `curate`/`write` calls.
6. **Durable quarantine curation.** Persists combined local documents (or cloud staging records) readable by `aorg curate`, and promotes/discards single items without dropping concurrent proposals. Backends advertise atomic curation or stable-identity, canonical-first retry semantics explicitly.
7. **Ingress & role-task security.** Passes canonical HMAC verification, blocks spoofed `X-Sender`, `task` response types, and `__timer__`/`__reminder__` system envelopes, enforces `1 MiB` cap, and verifies length-prefixed signed role-task responses.
8. **Cross-runtime telemetry & Phase 2.** Produces `flight.jsonl` accepted by `aorg replay` and `aorg learn`, emits all six `org.*` OTel spans, and produces `shadow-diff.jsonl` accepted by `aorg shadow-report` with zero shadow side effects. Both files include the turns of stateless actors.
9. **Visualizer parity.** Serves the shared `ui.html` / `viz_ui.html` over SSE (drop-oldest backpressure) with working dispatch, interactive Approve/Reject, and per-entry memory curation.
10. **Enterprise budgets & state migration.** Enforces `CorrelationBudgetTracker` USD/token caps (`on_exceeded: escalate | halt`) and executes zero-downtime `migrate_in_place` and `drain_in_flight` upgrades.
11. **Actor features & runtime parity.** Runs `stateless actor` without actor-store writes, interleaves `reentrant` turns with `RebaseState` preserving fields and `processedEnvelopeIds`, fires/cancels timers and reminders, and rejects spoofed system messages. Only durable reminders survive restart. First deliveries from distinct producer keys must not deduplicate each other. Reject out-of-range `Int` payloads before execution; checked arithmetic overflow must report `CONTRACT_VIOLATION` with `EVAL_ERROR` and roll back the turn.
12. **Durable ingress inbox** (capability `ingress_inbox`). Derives the same lane strings as the reference `IngressLane` (keyed actors, `__singleton__`, threaded agents, free lanes, pinned canonical key text) and rejects undeclared targets and `External`; writes byte-identical `autoorg.ingress.v1` JSON and rejects unknown schema versions; derives receipt ids as `rcpt_` + the first 128 bits of HMAC-SHA256 under the per-scope secret; admits with dedup by envelope id and body hash, exact lane positions, `409` conflicts, and `429` + `Retry-After` for full lanes; drains each lane FIFO and exactly once with the shared outcome vocabulary; and serves receipts with terminal status, outputs, and deduplicated replays.
13. **Internal delivery flow control** (capability `internal_delivery`). Validates `[delivery]` / `[delivery.targets.*]`, lease-fences `delivered_through` cursors, resumes deferred deliveries without duplicate memory appends, breaks cycles via `max_hops`, drains contended 2-cycles without deadlock, waits for a busy receiver below a stateless turn instead of repeating the turn, starts a new count of hops at a role's answer, and applies `max_concurrency` to a stateless actor before its turn starts. It also checks the rules for [failed deliveries](#failed-deliveries): waits that survive a restart, the limits per kind of failure, the end of the window, confirmation, and the operator's retry, stop and requeue.
14. **Portable agent sandboxes & zero-secret egress** (capability `sandboxes`). Enforces per-`(agent, thread_key)` workspace isolation; rejects cross-OS path-jail traversal (`..`, Windows/POSIX separators, absolute paths, symlink escapes); populates `seed_files` and blocks writes to `readonly = true` files; applies non-secret `env` and workspace-local toolchain prefixes (`persist_user_toolchains`); snapshots and rehydrates workspaces across nodes via `[threads]` leases + `[files]` archives; runs a host-side zero-secret egress proxy that scrubs `secret_env` from sandbox processes, injects headers on allowlisted hosts, and blocks unlisted hosts with `403`; cleans up leases and workspaces on `sandbox_destroy(purge=true)`; and keeps a named `sandbox_workspace` to one agent turn or tool call at a time across replicas, with the thread store lock `(sandbox_workspace, key)` taken after the conversation's lock. Without a shared database, it does so inside one process. Refuses, at startup and before an upgrade changes anything, workspace names that could equal another lock and bindings whose locks could form a circle. Implements TCK ops `workspace_lock_test`, `workspace_binding_test`, `sandbox_acquire`, `sandbox_op`, `sandbox_snapshot`, `sandbox_proxy_check`, and `sandbox_destroy`.
15. **Model failures & flight events** (capability `runtime_events`). Records and escalates model failures, retries a transient failure only from a durable batch and only before any side effect, and escalates a batch dead-lettered on an agent emit. Retries a rate limit in the turn, in one layer only. Answers a redelivered message with what the agent already emitted, even after a hot swap that left the agent unable to run. Uses the canonical event names and fields from [Flight events](#flight-events), with the tokens and cost that were used, including before a failure. Also stops a cycle between an actor and an agent after `max_hops` actor emits, and a cycle of agents only after `max_hops` messages, at the same message again after a redelivery.

---

## 10. Automated verification harness (`aorg certify`)

Every runtime target can run the built-in 15-suite Technology Compatibility Kit (TCK) directly from the CLI:

```bash
# Certify the built-in .NET 10 runtime
aorg certify --builtin dotnet

# Certify the Python LangGraph runtime over JSON-lines stdio
aorg certify --adapter "python -m autoorg.tck_adapter"

# Run a partial check or emit machine-readable JSON for CI
aorg certify --builtin dotnet --suite actor-features
aorg certify --adapter "python -m autoorg.tck_adapter" --suite 11 --json
aorg certify --adapter "python -m autoorg_adk.tck_adapter" --suite 2
aorg certify --adapter "node dist/tck-adapter.js" --json
```

### Checking live executions against TLA+ models

```bash
aorg certify --builtin dotnet --model all
aorg certify --builtin orleans --model all --json
aorg certify --adapter "python -m autoorg.tck_adapter" --model all
aorg certify --builtin dotnet --model ordered-tool-delivery
aorg certify --builtin orleans --model reentrant-upgrade --json
aorg certify --adapter "python -m autoorg.tck_adapter" --model reentrant-upgrade
aorg certify --builtin orleans --replay /path/to/counterexample.json
```

Use `--model all` for all 33 histories, or select one of the eight profiles below. Each profile runs on all three targets. Orleans needs the matching `aorg-server` beside the CLI or on PATH. LangGraph uses SQLite. Each history starts with fresh storage. The CLI checks the sequence of observations at controlled barriers and the identity of each tool attempt against a finite model. The host can take internal steps between barriers. External services are local test doubles.

| Model | Required histories | What the CLI checks |
|---|---:|---|
| `ordered-tool-delivery` | 8 | Fail A before application or lose its acknowledgement after application. Commit B on the same key. Optionally reopen storage or reactivate the grain. Retry A or release the hold. B must wait until retry succeeds or the operator intervenes. Retries keep the same operation ID and B has a distinct ID. |
| `reentrant-upgrade` | 2 | Suspend Work on a read-only tool. Start an upgrade during suspension or after Work commits. Rename amount to total. Check the committed value 12 and a single processed Work ID before and after redelivery. |
| `concurrent-turns` | 10 | Explore all six start and finish orders for two distinct reentrant turns plus four overlapping schedules for two deliveries of one ID. Check that staged output stays private during suspension and that commits preserve counter updates, processed IDs and output counts. |
| `crash-recovery` | 3 | Terminate an isolated worker before commit, after commit before dispatch, or after external application before acknowledgement. Start another process on the same store. Inspect state, processed IDs, pending work and destination applications, recover, redeliver and repeat. |
| `reminder` | 4 | Arm, optionally replace under another correlation, optionally cancel, restart and tick. Check the registration, callback correlation, tick count and removal. |
| `stash-replay` | 2 | Stash Work behind a closed gate. Optionally restart. Open the gate, interrupt delivery after the replay is queued, recover and repeat Work. Inspect stash, pending replay, hit count and deduplication state. |
| `distributed-budget` | 2 | Hold a 60-cent reservation against a one-dollar cap. Try a competing 60-cent charge from another key and a control charge on an independent correlation in both orders. Check rejection, dead-lettering, correlation isolation and settlement. |
| `role-decisions` | 2 | Evaluate a midpoint, equality and above-threshold input in two orders. Observe rounded scores, committed decisions and role assignments in actual outbox order. |

**Scope of the evidence**

* The crash profile terminates only the disposable local adapter processes launched for that history. MAF uses a JSON directory, LangGraph uses SQLite and Orleans uses a single-grain file store for the test silo. The destination records attempts and deduplicates applications by operation ID. These tests do not simulate disk loss or provider failover.
* In the other recovery histories, Orleans deactivates and reactivates a grain. Standalone engines reopen local stores. Releasing a dead-letter hold discards A in standalone stores and permits overtaking in Orleans. Later manual requeue after release is outside this profile.
* Reminder probes advance a controlled clock and poll due rows on standalone engines. Orleans invokes the callback for a registered reminder directly. They check scheduling semantics without measuring wall-clock latency.
* The budget profile checks concurrent actor keys on every host. The two .NET targets additionally exercise two MAF engines sharing an in-memory distributed agent ledger, including reconciliation of a 60-cent reservation to 40 cents of usage. LangGraph's actor budget is local. A pass makes no claim about a multi-node deployment.
* The schedules cover the listed barriers and bounds. A bounded pass cannot establish general liveness or correctness for arbitrary interleavings.

Use `--depth N` to bound input actions per history (default 5). Larger values cannot extend the embedded model. A cutoff that excludes required histories returns `incomplete`. Use `--timeout-ms N` for the adapter operation deadline (default 60000). Use `--json` to capture the model digest, total TLC state count across the five specifications, required and completed histories per profile, action and adjacent-pair coverage, and actual observations. Exit 0 means `bounded-pass` for the selected histories. A replay checks just one history. All model results leave `certified` false. Exit 1 means `violation`, `incomplete` or `harness-error`. Exit 2 indicates usage errors and 130 indicates cancellation.

The CLI tries the shortest histories first and reports the first divergent event. On violation it writes a temporary counterexample file. Copy it to retain it. Replay takes the target from the command line, validates the model digest and matches the input schedule to the embedded oracle. It ignores expectations in the file.

#### Generating the histories

The CLI works offline. CI uses TLC to explore the five specifications in `specs/tla/certify/` and verify the embedded histories. Each reachable state includes its input and observation history, preserving paths with identical final business state. The model allows termination when a history finishes. The exporter checks coverage of all prefixes and requires TLC to detect 17 injected faults across the specifications. Run `python scripts/export_certify_models.py` to regenerate the artifact or append `--check` to verify it. Set `TLA2TOOLS_JAR` or install TLC at `~/.aorg/tools/tla2tools.jar`.

#### Implementing the model adapter

Advertise `run_model` in `hello.capabilities` for an external adapter that supports the profiles. Each request includes `protocol` equal to `4.0`, `model`, `actions` in order, a manifest object `bundle` and, for upgrades, `nextBundle`. Return string arrays `events` and `ids`. The CLI supplies no expected events. The built-in probes share the same actor sources.

* For `park` or `lose`, submit Changed with label and envelope ID A and fail the first write permanently before or after recording it. For `queue`, submit B. For `recover`, reopen and recover. For `retry` or `release`, intervene on A and drain. Append each actual label on invocation and its operation ID to the parallel ID list. Append `held` or `clear` after each action according to the observed hold.
* For `init`, `suspend`, `migrate`, `resume` and `replay`, use Desk on key K, messages Init and Work and their names as IDs. Report the field and value at initialization, `suspended` at tool entry and `pending` when migration waits. At completed barriers report the actual field, value and processed Work ID count, for example `total=12:1`. Report premature completion as `early`. The ID list is empty for this model.
* For concurrent turns, `distinct` uses IDs left and right with increments 1 and 2. `copies` uses ID left and increment 1 for both calls. Block each start in the read tool, then release only the named turn on `finishleft` or `finishright`. Report output count initially and at each suspension, and state, ID count and output count after each finish.
* For crash recovery, both local workers receive the same temporary directory basename in `session`. The first receives `point` set to `precommit`, `postcommit` or `postapply`. Create `barrier` in the session directory at that point and block until terminated. Persist each write attempt before blocking at postapply. The second receives `point` set to `restart`. Return the complete attempt log with stable IDs and snapshots in the order hits, processed count, pending count, distinct applications.
* For reminders, stash, budgets and decisions, use the supplied bundle and the action sequences in `Temporal.tla` and `Policy.tla`. Return observed values at the barriers in the table above. The embedded `RuntimeCompliance.json` lists exact event encodings for adapter implementers.

### PostgreSQL interoperability

`aorg certify --interop --builtin dotnet --adapter "python -m autoorg.tck_adapter" --store postgres --report-dir /tmp/new-run` runs all six crash cases. See [database settings](/persistence#verifying-persistence-contracts). Use a disposable PostgreSQL database with schema creation rights and a trusted Python environment on PATH with `autoorg-core[postgres]` and the selected adapter installed. Only trusted peer commands may participate because workers receive the database environment. The supervisor creates a unique schema and drops it on normal exit or a case failure. A hard kill of the supervisor can leave that schema behind.

Supply two distinct targets in either order. The CLI launches each peer with `--handoff-v1 hello` before opening the store. The peer must return the single line `handoff-v1/postgres`. This optional worker interface runs alongside the TCK stdio protocol. Use absolute executable paths or commands available on PATH since each case has its own working directory.

For `--handoff-v1 MODE KEY`, read `desk.json` and `bindings.toml` from that directory and use the scoped database environment. Persist the lease identity in `lease-MODE`. Submit Pay with ID `input-KEY` in commit-only mode for `commit`, otherwise deliver normally. Append one newline-delimited JSON object with `pid`, transfer number `n` and idempotency `key` per attempt to `requests.jsonl` and wait on stdin for `ok` or `fail`. The parent kills `lost` before acknowledging. For `partial`, persist the second call’s timeout. Signal `commit` and `partial` by creating `barrier` and wait for termination. In `recover`, sweep stale batches once and exit. In `duplicate`, submit the identical input and exit. The command exits 0 only after all six cases, 1 for failed or incomplete execution and 2 for invalid selection. This evidence applies to the pair and store tested.

### Comparing generated workflows

```bash
aorg certify --compare --builtin dotnet --adapter "python -m autoorg.tck_adapter" --seed 42 --count 128
aorg certify --compare --builtin dotnet --builtin dotnet --seconds 30
aorg certify --compare --builtin dotnet --adapter "python -m autoorg.tck_adapter" --seed 42 --case 7
```

Give two targets in left-to-right order. Each is `--builtin dotnet` or `--adapter "<command>"` (a trusted local TCK process advertising `run_scenario`). Orleans is excluded: it needs controlled grain scheduling and persisted grain snapshots. This is differential testing, **not certification**: two engines can agree on the same bug.

The CLI prints the seed (random unless supplied) before starting. Use nonnegative 32-bit seeds and zero-based case numbers. The default is 100 cases. Choose one of `--count N`, `--seconds N` (positive, checked between whole workflows), or `--case N` with `--seed` for direct replay. Replay a timed run at the same revision with its printed seed and completed count. `--timeout-ms N` bounds each adapter operation (default 30000). Exit 0 means agreement, 1 means **Difference** or **Incomplete** (including malformed evidence, timeout or crash), 2 means usage error and 130 cancellation.

Each case draws a program and inputs from its own SplitMix64 stream. Cases 0–39 preserve the original actor corpus: checked Int arithmetic, Float extremes, UTF-16 string lengths, sets and ordered lists, bound decision thresholds, guards, extern contracts, duplicate deliveries, stash replay, stateless forwarding and overlapping reentrant turns with real outbox delivery.

Starting at case 40, every 16 cases interleave those programs with ten more families. They vary grants, private writes, staged proposals, curation and appends; token, cost and latency limits across keys; actor/agent and agent/agent routes under `max_hops`; immediate and late role answers and timeouts; temporary, unknown and permanent tool failures, partial delivery and retry windows; scripted model calls, failures and retries; law swaps, in-place upgrades and draining; and shadow tunables. Overlapping turns also add distinct set members before suspension and emit to multiple targets. Valid inputs beyond the proof's bounded value domain and one-input limit exercise live invariant and at-most-once effect checks. The virtual clock advances explicitly. No provider or live SLA scanner participates. The generator uses finite templates and compatible state schemas, not arbitrary programs, external databases or distributed scheduling.

Use `--json` to write one `aorg.compare.v1` object to stdout. The two `runtimes` entries follow target order when both peers answer hello. The report includes `seed`, `limit` (count, seconds or case), `requested`, `completed`, `elapsedMs`, family `coverage` and `replayArgs` for an argument-vector invocation of aorg. An agreeing timed run replays its completed count. Custom adapter commands are replaced with positional placeholders. Supply trusted commands explicitly.

* `agreement` requires at least one complete workflow. Only completed, agreeing cases contribute to coverage. `certified` is always false.
* `mismatch` includes a zero-based `case`, a `difference` with one-based step, field, left and right values, and `originalPath` and `reducedPath` directories for reproduction.
* `incomplete` includes the interrupted case, partial coverage and an error. Invalid arguments use the standard certification JSON error with `kind` set to `usage_error`. Exit codes are unchanged.

Every request uses a fresh engine and isolated bindings directory. The first difference reports the one-based step, field, both values and replay command. The printed temporary directory holds `workflow.aorg`, `bindings.toml`, `inputs.json` (including scripts and replacement manifests) and any relative shadow file. `reduced` removes steps while preserving the same first field and values, keeping pause transactions together. Copy it before temporary storage is cleaned.

Comparison uses the raw `run_scenario` results, not TCK verdicts. Keep flight order and cross-kind observation order separately, including duplicates. Compare IDs (including deterministic actor-v1 batch, effect and envelope IDs), root links, caller and idempotency keys, payloads, state, ordered lists and JSON numbers exactly, without a floating-point tolerance. Normalization is limited to:

* Object member order, equivalent JSON number spellings, unordered actor and budget rows, paused names, processed IDs, ledger entries, set-field names and declared sets; omitted batch defaults follow §3. An absent or null optional `root_envelope_id` on a stored envelope means no root link; non-null IDs remain exact.
* Flight `eventId`, `timestamp`, `latencyMs` and batch `created_at_utc` are host-generated, not virtual time.
* Host diagnostic text for `EXTERNAL_OUT` (the payload is compared separately) and `ACTOR_GUARD_BLOCK`; compare `CONTRACT_VIOLATION` by code. Map the two hosts' contract exception classes and messages to the same `EVAL_ERROR`, `ENSURES_VIOLATION`, `INVARIANT_VIOLATION` or `EFFECT_VIOLATION` code. Map equivalent scripted HTTP and unknown exception names (including model failure flights and escalations), tool-budget exception names and memory-denial wording. Preserve failure category, grant, principal, operation and ledger.
* Compare retry timestamps as UTC instants, not ISO formatting. Compare `never_sent` across all targets, interpreting omission as false (§3). Ignore the shadow host clock `TimestampUtc` and fold shadow outcome casing, not decisions or intents.
* Normalize swap policy spelling, `ROLE_TASK_EXPIRED` detail to task name and `AGENT_EMIT` detail to message and target. Hosts render different context in these strings; compare role requests, scripted answers, emitted arguments, deliveries and commits separately.
* Between MAF and LangGraph only, map the stock turn-ceiling and emit instructions to common wording. Append system messages to instructions as LangGraph does. Keep directives, budget notices, memory contents and inbound user messages with LF endings. Omit assistant/tool transcript formatting (MAF represents a tool result by empty text); compare deployment, agent, correlation, offered functions, every scripted answer (including call arguments), ordering, tokens, costs and effects. Same-runtime comparisons retain raw prompts and transcripts. None of these rules remove similarly named user fields.

### Reading a result

Only a complete pass of all 15 suites earns `CERTIFIED`. Select one suite by number or name (`aorg certify --help` lists both). It reports `PARTIAL PASS` or `PARTIAL FAILED`, never certification. Exit **0** means the selected checks passed, **1** means failure (including an incompatible adapter or incomplete run), **2** means usage error (including an unknown suite), and **130** means cancellation.

With `--json`, gate releases on `certified`, not `passed`: `passed` describes just the selection and `partial` indicates a filter. `totalChecks` includes `notRunChecks`. A skipped check or suite has `notRun: true` and `passed: false`. Before checks start, errors have `passed: false`, `certified: false`, `kind` (`usage_error` or `adapter_error`) and `error`.

The CLI runs built-in MAF in a child process, using the same stdio transport and **30-second per-operation timeout** as LangGraph. A synchronous loop cannot block the parent indefinitely. If a peer crashes, times out, or sends an invalid protocol response, completed checks stand. The current check fails with the last stderr output and the rest of that suite is not run. Before the next suite the harness starts a fresh process and repeats `hello`, requiring the same runtime, protocol and capabilities. If restart fails, remaining suites are listed as not run. Do not put secrets on stderr. Direct in-process calls to `DotNetRuntimeTckAdapter` are not isolated.

#### Replaying CI comparisons

PRs retain seeds 42, 2 and 2027 with 128 workflows each. The weekly job derives a nonnegative seed from the GitHub run ID and caps the run at 128 workflows and 128 recovery histories. The job summary reports completed cases by family. Download the comparison artifact and check out the revision in `report.json`. Install the local Python core and LangGraph packages, build `src/core/AutoOrg.Cli` with .NET 10, then run the recorded replay command from the repository root.

`python scripts/compare_runtime.py --seed 42 --count 128` runs both suites. The wrapper returns 0 for agreement, 1 for mismatch and 2 for incomplete execution, including missing coverage. A workflow mismatch retains the native `comparison.json` report, first differing field, original and reduced workflow and a direct CLI replay command. For a recovery mismatch, inspect `input.json`, `reduced.json` and the first differing step, field and values in the report. Replay the fixed #454 regression with `python scripts/compare_runtime.py --seed 42 --case 4`.

The recovery suite injects failures at the batch persistence boundary. It compares the two implementations after reload for pre-dispatch refusal, lost response, repeated attempts, missing checkpoints and advancement to a new failed call. It checks operator confirmation keys, the ordered suffix, execution identity and the original retry window. These histories exercise the codecs and operator decisions. The PostgreSQL takeover suite separately tests process death and real delivery.

### Required recovery evidence

TCK 4.0 requires all 118 checks for full certification. Suites 4 and 13 each send three `run_recovery` requests with parameters `{bundle, mode}`. Missing or unsupported responses fail the corresponding checks. Run `aorg certify --builtin dotnet --suite 4` and `--suite 13`, or use `--adapter "python -m autoorg.tck_adapter"`.

Use the supplied law and a fresh durable store per request. Seed Desk[A] at count 1 with processed ID input and pending batch b containing Bank.pay(1), Bank.pay(2), Bank.pay(3), with keys k1, k2, k3. Inject failures at the store boundary. Times below are Unix seconds and effect indexes are zero-based. Use a clock fixed at 200, a 23-hour retry window and a recording tool. Reopen the store before operator actions and sweep twice after successful actions.

| Check | Mode | Required evidence |
| --- | --- | --- |
| 4.3 | unsent | Park effect 0 before dispatch at 90. Confirmation returns `nofailedcall`, eligible is false and pending is 1. |
| 4.4 | late | Lose the checkpoint before failing effect 1 ambiguously at 100. Record an unsent replay failure on effect 0 at 110, checkpoint through 1, then park effect 1 before dispatch at 120. Return first 100, cutoff 82900, cursor 1, key k2 and attempts 3. |
| 4.5 | fence | With another owner holding the lease, the previous owner’s checkpoint and acknowledged flags are false and competing confirmation returns `delivering`. After release, stale confirm and discard return `changed` and unchanged is true. |
| 13.17 | confirm | Return keys [k3] and audit [OUTBOX_CALL_CONFIRMED]. |
| 13.18 | retry | Authorize repeat and return keys [k2, k3] and audit [OUTBOX_BATCH_REQUEUED]. |
| 13.19 | discard | Return empty keys and audit [OUTBOX_BATCH_DISCARDED]. |

For fence and all three operator modes, record a retryable unsent failure on effect 0 at 90, advance the cursor to 1 and park effect 1 after a lost response at 100. Each operator mode must also return `eligible: true`, `change: "done"` and `pending: 0`. The harness compares the complete response with independent expectations. See `RuntimeCertificationHarness.Recovery.cs` for exact property names.

### Fault coverage and known gaps

CI runs `Category=CertificationFault` with a LangGraph venv in the .NET job. Each engine case injects one fault **before or during execution** and leaves the evidence collector alone. Tests check the failed IDs and the evidence, not just a nonzero exit. One fault may affect several related checks. The separate refuse-everything stdio peer must score **0/118**, even advertising all capabilities. It tests error handling, not the semantics of each rule.

| Live runtime | Fault | Checks |
| --- | --- | --- |
| MAF, LangGraph | Leave the old law active on a compatible hot swap | 3.1 |
| MAF, LangGraph | Reverse stored effects; separately lose processed IDs on reload | 4.1; 4.2 |
| MAF, LangGraph | Grant a reader append access; separately alias or expose another agent's private memory | 5.3; 5.4 |
| MAF, LangGraph | Run the candidate against live tools; separately discard primary tunables | 8.1; 8.1–8.3 |
| MAF, LangGraph | Remove tool pricing or bypass tool admission; MAF also removes the token cap | 10.1 |
| MAF | Strip the execution key at the stateless tool boundary | 11.7 |
| MAF, LangGraph | Lose the processed envelope ID before a suspended copy rebases | 11.14 |
| MAF, LangGraph | Allow an extra actor hop; rotate the stored key mid-retry; extend the retry window to 24 hours | 13.4; 13.11–13.12; 13.12 and 13.15 |
| MAF, LangGraph | Ignore the earlier tool batch when acquiring a delivery lease | 13.16 |
| MAF | Route a model failure to the wrong role; inject an invalid flight; allow an extra hop on mixed and agent-only routes | 15.1; 15.6; 15.8 and 15.13 |
| LangGraph | Drop model-error escalations; separately omit deduplication flights | 15.1, 15.3, 15.4, 15.10; 15.5 |

The following tests instead change an input or the adapter's **answer**. They check scoring and protocol handling, not engine enforcement:

| Targeted checks | Faults |
| --- | --- |
| 1.7, 7.1, 7.3 | Accept an untrusted certificate, a changed ingress body or a changed signed task |
| 2.5, 4.2, 5.5, 8.2, 9.2 | Malformed later field in a shared response; completed checks must stand and only the remaining checks are skipped |
| 2.1, 2.5, 2.6, 2.7, 4.1 | Unsupported instead of ACL denial, missing execution keys, forgotten processed IDs, wrong contract error, lost recovery key |
| 3.3, 5.3 | Remove the recorded read or write denial |
| 10.1 | Drop the permitted model answer or return a second one after token exhaustion |
| 6.6, 12.3, 13.1, 14.2 | Wrong reason for invalid egress, unknown schema, invalid backoff or path escape |

The timeout tests keep both workers busy with repeated recovery, not an actual infinite hop graph. The duplicate race covers one forced interleaving, not every schedule. The output test observes a failing callback and the durable batch, not exactly-once delivery by a remote receiver.

No targeted mutation yet: 1.1–1.6, 1.8–1.10, 2.2–2.4, 2.8, 3.2, 3.4, 5.1–5.2, 6.1–6.5, 7.2, 7.2b, 7.4, 8.4, 9.1, 10.2–10.3, 11.1–11.6, 11.8–11.13, 12.1–12.2, 12.4–12.7, 13.2–13.3, 13.5–13.10, 13.13–13.14, 14.0–14.1, 14.3–14.11, 15.2, 15.7, 15.9 and 15.11–15.12.

Suite 5 uses live actor deliveries and offline model drivers that invoke the tools the engine exposes. Direct checks on that engine's broker supplement the turns for operations the agent must not be offered, including writing another agent's private store. The upgrade probes observe live actor writes and check the worker's changed grants directly on that same broker. They do not exercise a remote model provider.

### Orleans grain certification

`aorg certify --builtin orleans` starts `aorg-server` next to `aorg` or on `PATH`. Install both from the same release. The server already ships the Orleans runtime and appliance effect host; the CLI does not link them. Each probe starts a real loopback silo with the appliance's actor settings, routing, effect host and MAF engine. Grain storage snapshots records in memory, reminders use the in-memory service, and local tools and chat clients take the place of external services. No running appliance or cloud account is required.

```bash
aorg certify --builtin orleans
aorg certify --builtin orleans --suite policy --json
```

**ORLEANS PROFILE PASS** means all 25 grain-profile checks passed. This is not a complete portable TCK run: `certified` is always false. Gate this profile on exit 0 **without** a suite filter, or on `profile == "orleans"`, `passed == true` and `partial == false` in JSON. A filtered run reports `PARTIAL PASS` or `PARTIAL FAILED`. Profile suite numbers are local to Orleans. `--json` includes each observation in `detail` and lists exclusions in `notApplicable`; text output shows `[N/A]`. Exclusions never add to `passedChecks` or `totalChecks`.

Each probe has a 30-second process deadline. On timeout the CLI kills the server, fails the interrupted check, marks any other checks sharing that request `notRun`, and starts a new server for the next probe. Actor and agent hop cycles run as separate requests so neither can hide the other.

| Suite | Checks | Evidence and live faults (dependency tests and source mutations) |
| --- | --- | --- |
| 1 recovery | O1.1–O1.5 | Lose the handoff, collect the activation and deliver the registered outbox tick before the separate one-shot reminder. Check removal after drain and replay the input. Forget processed IDs, replace a key, reverse the stored effects or disable outbox reminder registration. |
| 2 upgrade | O2.1–O2.2 | Change the law and revoke append on one grain while the host still grants it. Drop the stored upgrade or restore the stale grant. |
| 3 policy | O3.1–O3.3 | Restart with strict trust over an unsigned migrated record. Inspect refused operations and held effects before signed repair. Downgrade the grain policy, leaving the engine strict. |
| 4 decisions | O4.1–O4.3 | Bind a threshold for stateful, reentrant and stateless turns. Compare outputs, shadow divergences, lookup calls and replay results. Remove the binding, execute a live lookup on shadow divergence or disconnect the recorder. |
| 5 limits | O5.1 | Hold a receiver across keys, observe a deferred emit with zero failed attempts, release and count deliveries. Remove the target cap. |
| 6 hops | O6.1–O6.2 | Count turns and inspect the dropped hop in grain-only and agent-only cycles. Allow one extra hop, remove the limit entirely, or block the agent router synchronously. |
| 7 agents | O7.1–O7.2 | Invoke private writes from two agents and reject a model request from a grain emit. Share a tool across principals or swallow the model failure. |
| 8 budget | O8.1 | Share a tool USD cap across keys and compare an independent correlation. Remove tool pricing. |
| 9 retry | O9.1–O9.5 | Retry one tick before 23 hours but not at the boundary. Check the cutoff separately on a tool-free emit. Observe two turns' call keys across a retry, unconfirmed then confirmed requeue of the expired call, and nine flushes against an unknown failure. Independently break the window, scheduler cutoff, tool ordering, confirmation guard or eight-attempt limit. |
| 10 reentrant | O10.1 | Suspend a lookup, deliver the same envelope again, then resume. Require one commit, one state update, one queued effect and one output. Remove the processed-ID check on rebase. |

Portable file-store recovery (suite 4) doesn't apply to Orleans records. Sub-minute reminder timing (11) doesn't apply because Orleans enforces a minimum period of one minute. `max_waiters_per_key` (13) doesn't apply because Orleans owns its queue; the host refuses that setting. Other portable checks, such as topology, sandboxing and signed ingress, are outside this profile, **not** inferred from a MAF pass. This is not a multi-silo failover, wall-clock scheduling or durable-provider test.

CI runs the profile alongside the remaining Orleans integration tests. From a Release build on Linux:

```bash
PATH="$PWD/src/maf/AutoOrg.Server/bin/Release/net10.0:$PATH" dotnet run --no-build -c Release --project src/core/AutoOrg.Cli -- certify --builtin orleans
dotnet test tests/AutoOrg.Tests -c Release --no-build --filter "Category=OrleansCertification" -- RunConfiguration.TreatNoTestsAsError=true
python scripts/test_orleans_certification_faults.py -v
```

The integration tests retain routing, fan-in, numeric rollback, interleaved turns, timers, mixed actor/agent cycles, role-task recovery, workspace locks, concurrent drains and dead-letter requeue cases. The Python tests rebuild the server in a disposable checkout with one source change at a time (hop limit, blocked router, retry cutoff, reentrant deduplication, outbox wake-up, tool ordering, requeue confirmation or limited attempts) and check the complete CLI report against a clean baseline. None contributes to the portable adapter score.

#### Abrupt owner loss with durable Redis storage

Run `bash scripts/verify_orleans.sh` with Docker, Python 3.11+ and .NET 10. The provider job runs this integration profile separately from the loopback certification score. To run only the crash test, point `AUTOORG_ORLEANS_REDIS` at a disposable local Redis instance and run `python3 scripts/verify_orleans_failover.py --report-dir /tmp/new-failover-run` with a new output directory.

The first silo persists a payment with a lost response and a pending notification, a claimed role response and a one-minute actor reminder. The test starts a second silo, waits for both members to be active, then kills the original process. The supervisor observes the retry, notification, decision delivery and tick before inspecting any grain on the survivor. It allows 210 seconds for membership convergence and reminder delivery. The CI artifact contains both logs, tool attempts, execution keys and state snapshots. The receiver is a local idempotent test double. The two-node membership configuration uses a single death vote for this disposable test only.

### Python runtimes (3-line adapter)

Any Python target implementing the `autoorg-core` engine interfaces (including scripted model drivers, stores and clock injection) can use the `aorg-tck/4.0` stdio adapter by passing its engine constructor and recovery runner to `run_stdio_tck_adapter`:

```python
from autoorg_core.tck_adapter import run_stdio_tck_adapter
from autoorg_adk.engine import AutoOrgAdkEngine
from autoorg_adk.tck_recovery import run_recovery

if __name__ == "__main__":
    run_stdio_tck_adapter(runtime_name="autoorg-adk/python", engine_factory=AutoOrgAdkEngine, recovery_runner=run_recovery)
```

### Non-Python runtimes (`aorg-tck/4.0` JSON-lines stdio protocol)

For TypeScript, Go, Rust, or Java targets, implement a small CLI process that reads one JSON request line per call from `stdin` and writes one JSON response line to `stdout`:

```json
// Request
{"id": 1, "op": "verify_bundle", "params": {"bundle": {...}, "proofPolicy": "dev_bfs"}}

// Success response
{"id": 1, "ok": true, "result": {"contractSha256": "...", "lawSha256": "..."}}

// Failure response
{"id": 1, "ok": false, "error": {"code": "CONTRACT_HASH_MISMATCH", "message": "..."}}
```

Echo the integer `id`. Supply a boolean `ok` and exactly one object: `result` on success, `error` on failure. `error.code` is a nonempty, case-sensitive string, not a language exception name. `error.message` is diagnostic text. Return `UNSUPPORTED_OP` for an unknown operation and `ADAPTER_ERROR` for unexpected failures. Neither satisfies a refusal. `hello` must report exactly the string `"4.0"`; missing and other versions fail before any suite runs.

Version 3 replaces scenario verdicts with observations. Run each scenario on a fresh engine unless the operation explicitly resumes a session. The adapter runs on the harness machine: read `bindingsPath` there, resolve relative paths against its directory, and flush any JSONL and actor files before responding. Use the given `{envelopeId, correlationId, sender, target, msgType, payload}` unchanged. A recorded tool call is `{tool, op, args, idempotencyKey}` with named arguments and the key received by the tool (`null` if absent), not a key reconstructed by the adapter. Return empty collections as `[]`, never omit them. State snapshots are field maps with sets represented by arrays; the kernel's `step_turn` state instead uses `{fields, processedIds, stashed, effectLedger?}` with `{"__set__":[...]}` for sets so it can round-trip. For the GateActor probes use `clamp_bonus(amount) = max(0, amount)`, successful recording tools and approving role responses.

The component checks have narrower scope. `verify_bundle` checks the loader, `step_turn` checks the kernel, `validate_bindings` checks the parser/validator, `verify_crypto` checks signature and principal rules (not an HTTP listener), and `build_topology` checks graph generation. Inbox codecs, lease fencing and sandbox operations test their specific host interfaces. The engine scenarios separately exercise dispatch, state and effects. Native operation results such as lock completion, lease acceptance and sandbox creation are observations, not suite verdicts. Model traffic is observed independently at the harness's loopback endpoint. Certification still assumes the adapter reports its observations honestly.

| Operation | Required refusal codes, in probe order |
| --- | --- |
| `verify_bundle` | `SIGNATURE_REQUIRED` (unsigned, including forged tier), `CONTRACT_HASH_MISMATCH`, `INVALID_LAW_HASH`, `UNTRUSTED_SIGNATURE`, `CERTIFICATE_IR_MISMATCH`, `VACUOUS_PROOF`, `SKIPPED_DECISIONS` |
| `hot_swap` | `CONTRACT_CHANGED` |
| `validate_bindings` | `TUNABLE_RANGE`, `SHADOW_SAMPLE_RATE`, `THREAD_TTL`, `UNKNOWN_SANDBOX_PROFILE`, `SANDBOX_EGRESS`; for delivery: `DELIVERY_RECEIVER_WAIT`, `UNKNOWN_DELIVERY_KEY`, `DELIVERY_BACKOFF`, `DELIVERY_WINDOW`, `DELIVERY_ATTEMPTS` |
| `verify_crypto` | `INVALID_SIGNATURE` (changed body or task), `TIMESTAMP_EXPIRED`, `TIMESTAMP_REQUIRED`, `PRINCIPAL_DENIED` |
| `ingress_lane`, `inbox_codec` | `UNKNOWN_TARGET`, `UNKNOWN_INBOX_SCHEMA`, respectively |

Some operations return a **successful protocol response** describing a domain outcome instead. `step_turn` requires `outcome: "acl_denied"` for sender denial or `outcome: "contract_violation"` with `errorCode: "ENSURES_VIOLATION"` for the failed postcondition. `sandbox_op` requires `result.ok: false` with `result.errorCode` equal to `NOT_FOUND` for another workspace's file, `PATH_JAIL_VIOLATION` for an escape or `READ_ONLY_VIOLATION` for a write to a read-only seed. These are not interchangeable with top-level errors.

The 31 protocol operations include the `aorg certify` probes and the optional `run_scenario` and `run_model` operations:

| Operation | Suite(s) | Request `params` and required `result` fields |
| :--- | :---: | :--- |
| `run_recovery` | 4, 13 | See [required recovery evidence](#required-recovery-evidence). |
| `hello` | Startup | Params: `{}`. Result: `{runtime, protocolVersion: "4.0", capabilities: [...]}`. Include `ingress_inbox`, `internal_delivery`, `sandboxes`, `runtime_events` for suites 12–15 respectively. |
| `verify_bundle` | 1 | Params: `{bundle, proofPolicy, trustedKeys?, reverify?}` (`dev_bfs` or `strict_formal`; `trustedKeys` is a list of SubjectPublicKeyInfo PEM strings and is the only trust source for the call; `reverify` is always `false` in the TCK). Succeed with `{contractSha256, lawSha256}` or return `ok: false` on tampering, an untrusted or missing signature, or a certificate that fails binding or strict-formal rules. |
| `step_turn` | 2 | Params: `{bundle, tunables?, actorName, key, state?, envelope, effectResults?}`. Result: `{outcome, state?, decisionsEvaluated?, outbox?, unstashed?, errorCode?, detail?}`. |
| `hot_swap` | 3 | Params: `{baseBundle, nextBundle, bindingsPath, proofPolicy, preSwapEnvelope, postSwapEnvelope?}`. Run `preSwapEnvelope`, hot-swap to `nextBundle`, snapshot the existing actor's fields as `state`, replay the exact pre-swap envelope and capture just that submission's flight log as `replayEvents`. Then submit `postSwapEnvelope` if present. Return `{lawSha256, state, replayEvents, toolCalls}` with the active law hash and all `LedgerApi` calls, or refuse the incompatible swap. |
| `memory_upgrade_test` | 3 | Params: `{bundle, nextBundle, bindingsPath, policy}` (`migrate_in_place` or `drain_in_flight`). Seed `SharedPlaybook` with `"canon-1"`. Submit `ContextReady` and a `WorkItem` (amount 100, score 0.2, flags empty) for `R1`, then `ContextReady` for `R2`. Upgrade the running engine, submit `ContextReady` for `R3`, then work for `R2` and `R3`. Return `appendsBefore`, `appendsAfter` (full `AuditTrail`), `callsBefore`, `callsAfter` (cumulative `LedgerApi` call objects), `deniedKeys` (append access exceptions in submission order), `deadKeys` (sorted actor keys, one per dead batch), `retained` (canonical `SharedPlaybook`), `fieldNotes` (entries read by `WorkerAgent` after writing `k` = `v`), and `revokedRead` (`MEMORY_ACCESS_DENIED` or `allowed` for the worker's `SharedPlaybook` read). |
| `recover_outbox` | 4 | Params: `{bundle, bindingsPath}`. Start against `[actors]` `json_dir` with the harness's actor-v1 `.actor.json` (two batches, three effects). Recover, inspect the store, dispose, then open a fresh engine on the same directory and recover again. Replay `env-precrash-1` as `Client` → `GateActor.ContextReady({req_id:"REC-1"})`, correlation `REC-1`. Return `{recoveredCount, toolCalls, pendingBatchIds, restartRecoveredCount, restartToolCalls, replayEvents}`. Counts are the recovery API results; `pendingBatchIds` lists every remaining batch immediately after the first recovery. Each call list records `{tool, op, idempotencyKey, args}` in invocation order, including duplicates; the restart list includes replay. Return the restarted engine's flight events including `eventKind`, `correlationId` and `detail`. The harness checks ordered arguments and keys, durable acknowledgement and the `ACTOR_DEDUP` event for the replay. |
| `memory_test` | 5 | Params: `{bundle, bindingsPath}`. Run `MemoryCert` with offline scripted model turns. Seed `SharedPlaybook` (`seed` = `canon-1`). Deliver `RecordNote` to `WorkerAgent` then `OtherAgent`: use their bound tools to write `k` = `worker-secret` and `other-secret` to their own `scratch`; the worker also proposes `prop-a`, then `prop-b`. Return `workerPrompt`, `otherPrompt` (next-turn instructions), `otherTools` (tool names), `crossRead`, `crossWrite`, `sharedWrite` (`MEMORY_ACCESS_DENIED` or `allowed` for the other agent's attempts to read and overwrite the worker's scratch and overwrite the shared seed), and `workerPrivate`, `otherPrivate` (owner reads). Reopen the engine and deliver `RecordNote` to `Editor` (`prop-b`) then `Reader` (`evil`). Return `proposed`, `reopened`, `curated` (playbook snapshots after proposals, restart and editor delivery: `{canonical: string[], staged: [{proposedBy, entry}]}`), `audit`, `auditAfter` (`AuditTrail` entries after each actor), and `deniedAppend` (`MEMORY_ACCESS_DENIED` or `delivered` for the reader). |
| `validate_bindings` | 6, 13 | Params: `{bundle, bindingsPath}`. Return `{valid: true}` or `ok: false` on out-of-range tunables, invalid `[shadow].sample_rate`, non-positive `[threads].ttl_hours`, invalid `[sandboxes]` / egress settings, or invalid/unknown `[delivery]` keys. |
| `verify_crypto` | 7 | Params: `{mode: "ingress", secret, method, path, sender, correlationId, idempotencyKey, timestamp, rawBody, signature}` or `{mode: "role_task", orgName, secret, allowedPrincipals, correlationId, actorName, actorKey, roleName, taskName, boundHash, taskId, principalId, responseSha256, expiresAtUnix, signatureHex}`. Result: `{valid: true}` or the specific error above. |
| `shadow_turn` | 8 | Params: `{bundle, bindingsPath, divergenceLogPath, envelopes: [...]}`. Boot with `[shadow]` and any `[telemetry] replay_log` bindings. Dispatch every envelope. Return `{toolCalls, lookupCalls, records}`: all `LedgerApi` and `LookupApi` calls respectively (including any unintended calls), and the shadow comparisons as written to `divergenceLogPath`. Include `EnvelopeId`, `CorrelationId`, `ActorName`, `Key`, `PrimaryOutcome`, `ShadowOutcome`, `PrimaryOutboxIntents`, `ShadowOutboxIntents` (arrays; tool intent `irreversible_tool:Tool.op`) and `Diverged` in each comparison. |
| `build_topology` | 9 | Params: `{bundle}`. Result: `{orgName, nodes: [{id, ...}], edges: [{source, target, label, ...}], domains?: [...]}` including `GateActor`, `SharedPlaybook`, and the `curate` edge. |
| `budget_test` | 10 | Params: `{bundle, bindingsPath, envelopes}`. Run a fresh engine as for `runtime_events_test`, with real budget enforcement, a recording `LedgerApi` stub and the harness model endpoint. Return the same evidence plus `budgets: [{correlationId, totalUsd, reservedUsd, totalTokens}]` from the engine ledger for each submitted correlation. The harness runs `halt` and `escalate(RiskLead)` separately, checking charged and refused calls across actor keys, an independent correlation, model requests after token exhaustion, dead batches, events and actual escalations. |
| `migrate_test` | 10 | Params: `{v1Bundle, v2Bundle, bindingsPath, policy}`. Commit `R1` on `v1Bundle` (Client sends `ContextReady` then `WorkItem`, amount 600, score 0.75, flags empty). Upgrade to `v2Bundle` and return `{R1}` (`migrate_in_place`) or also commit `R2` (same inputs, amount 450) and return `{R1, R2}` (`drain_in_flight`). Values are final actor field maps. |
| `actor_features_test` | 11 | Params: `{bundle, bindingsPath, echoPayload, fanIn, invalidInts, overflow}`. With `json_dir` actors, send `echoPayload` to `StatelessEcho` as `env-echo-1`. Return `writtenActors` (names observed at store writes), `statelessOutputVal` (`final_val`) and `toolCalls` (all `EchoAudit` calls). Interleave `CheckWork` tag `fast` inside blocked `slow` on `ConcurrentAcc[W1]`. Return `reentrantCompletionOrder` (tags in tool completion order), `beforeReplay`, `afterReplay` (actor fields before and after replaying the fast envelope), plus the observations below. |
| `actor_features_test` (fan-in and Int observations) | 11 | Submit each `fanIn` payload from `Client` as `Forward` to a different `Producer` key, reusing local envelope ID `first` across keys. Read `Sink[S]` as `fanInState`. Submit each `invalidInts` value as `Increment(S, amount)` directly to `Sink`; return the actual values rejected for `Increment.amount` type errors as `rejectedInts` in order. Read `afterInvalid`. Submit `Increment(S, overflow)` with correlation `overflow`; return `overflowError` (`CONTRACT_VIOLATION` on contract exception, otherwise null) and `overflowCodes` (code prefixes from matching `Sink[S]` contract violation events). Read `afterOverflow`. |
| `actor_features_test` (scheduler observations) | 11 | Open then close `TK2`, then open `TK1`. After both `TK1` one-shots fire, read `{timerHits, reminderHits, cancelledTimerHits, cancelledReminderHits}` on the original engine. Open `TK3` and stop before either deadline. Restart against the same store and read `{restartedTimerHits, restartedReminderHits}` after the reminder fires (`0, 1`). Reopen `TK3` and read `{rescheduledTimerHits, rescheduledReminderHits}` after both fire (`1, 2`). |
| `actor_features_test` (concurrent duplicate) | 11 | Submit `CheckWork(W2, copy)` twice with correlation `W2` and envelope `env-w-copy`. Block the first `SlowApi.inspect` until the second turn finishes. Return `duplicateRace`: tool `order` (`started`, `second`, `released`), `commits` (each W2 store commit's `completed` value), final `state` and `outputs` (all W2 external payloads). Both pre-commit calls run but only one turn may commit and emit. |
| `internal_delivery_test` (output retry) | 13 | For `failed_deliveries` with `outputOnly: true`, submit `Start(A, 0)` instead of `Start(A, 1)` and fail every external output with HTTP 503. Return `outputAttempts` (elapsed seconds for every callback across restarts) alongside the usual steps, with empty `toolCalls`. At 82,799 seconds even the shortest next wait crosses the 23-hour window. The batch must be dead with no scheduled retry, including after restart 301 seconds later. |
| `internal_delivery_test` (ordered retry) | 13 | In `failed_deliveries`, a step with `followUp: true` submits `Start(A, 3)` (`c-follow`, `env-fail-2`) before recovery. Report `pendingBatchIds` in stored order for the initial delivery and each step; scalar batch fields describe the head. After a 503 both batches must remain queued without new calls on submission and recovery after restart. At two seconds the tool must see 1, 2, 3, 4 in order, reusing the first key for the retry. |
| `ingress_lane` | 12 | Params: `{bundle, target, payload, envelopeId, correlationId}`. Result: `{lane}`; `ok: false` for an undeclared target or `External`. |
| `inbox_codec` | 12 | Params: `{entry}` (an `autoorg.ingress.v1` document). Result: `{serialized}`, the runtime's canonical JSON for the parsed entry; `ok: false` for an unknown `schema`. |
| `inbox_receipt_id` | 12 | Params: `{secretBase64, scope, envelopeId}`. Result: `{receiptId, receiptIdSha256}`. |
| `inbox_admit` | 12 | Params: `{session, bundle, bindingsPath, envelope, bodySha256}`. The first call for a `session` boots an engine from `bindingsPath` (`[ingress] inbox = "on"`) with an in-memory inbox whose dispatcher is not started. Result: `{decision: admitted\|duplicate, receiptId, lanePosition, laneKey, status}` or `{decision: conflict\|lane_full\|scope_full, statusCode, code, retryAfter}`. |
| `inbox_drain_step` | 12 | Params: `{session, envelopeIds, timeoutMs}`. Start the session's dispatcher and wait for each entry to reach a terminal status. Result: `{entries: [{envelopeId, status, outcome, attempts}]}`. |
| `inbox_status` | 12 | Params: `{session, receiptId}`. Result: `{found: false}` or `{found: true}` plus the receipt document (`status`, `outcome`, `lanePosition`, `externalOutputs`, `outputsComplete`, ...). |
| `internal_delivery_test` | 13 | Params: `{scenario, bundle}`. `fenced_cursor` returns `{initialBatch, fencedWriteAccepted, staleWriteAccepted, persistedBatch}`: actor-v1 batch objects before and after checkpointing, plus the store's write results for cursor 1 with the live lease and 2 with a stale owner. The next six scenarios also return `pendingBatchIds` from the drained store. `checkpoint_defer_memory_once`, `stateless_busy_receiver` and `busy_stateless_actor` return `{deferredCount, memoryAppends, receiverHits}` (runtime counter, actual AuditLog strings and actor field). Hold the sole Receiver permit for the first two, the Relayer permit for the third. Also capture `cursorWhileBusy` from the stored Sender batch for the first scenario and `memoryAppendsWhileBusy` for the third. `max_hops_cycle` returns `{events, pingHits, pongHits}` for `c-hops` with `max_hops=3`; `contended_cycle_no_deadlock` returns `{pingHits, pongHits}` after six concurrent starts with `max_hops=4`, one permit per actor and `receiver_wait_ms=20`. `hops_after_role_answer` approves every task with `max_hops=2` and returns `{events, rounds}`. `events` are flight records, not verdicts: include `eventKind`, `correlationId`, `detail` (including the dropped message, target and hop for `DELIVERY_MAX_HOPS_EXCEEDED`). `failed_deliveries` also takes `answers` and `steps`. Submit `Start` to `Payer` (`c-fail`) using an adjustable clock. Answer successive `Ledger.charge` calls with the supplied HTTP statuses, repeating the last (`0` connection refused, `-1` unknown error). For each step advance by `advanceSec`, optionally `restart` on the same store, apply `operator` if supplied (`retry`, `stop`, `requeue`, `requeue_confirmed`), then recover `recoveries` times spaced by `everySec`. Return `{steps, warnings}`. Report the initial delivery and each step as `{toolCalls, batchId, dead, attempts, deliveredThrough, nextInSec, change}`. `toolCalls` lists only that step's invocations in order as `{n, idempotencyKey, elapsedSec}` (charge argument, actual key, seconds since start). `batchId` is null once drained, `change` is the operator result or null. `warnings` contains the `OUTBOX_BATCH_RETRYING` flight records across all restarts, including `attempts=N,` in `detail`. |
| `runtime_events_test` | 15 | Params: `{bundle, bindingsPath, envelopes: [...], outboxMaxAttempts?, hotSwap?, hotSwapBundle?, envelopesAfterHotSwap?}`. Boot an engine with successful recording tools and `clamp_bonus` returning `max(0, amount)`. The bindings use the `openrouter` provider with a `base_url` served by the harness, so failures come from the runtime's own model client. That endpoint needs a `Content-Length` header and answers `411` to chunked requests. Submit each envelope, recording exceptions and continuing without recovery. When `hotSwap` is true, swap to `hotSwapBundle` or the same bundle, then submit `envelopesAfterHotSwap`. Return `events` (host-serialized flight log), `escalations` (engine strings), `batches: [{batchId, inputEnvelopeId, correlationId, attempts, dead, deliveredThrough}]` (all remaining batches including dead ones), `errors: [{envelopeId, type}]` (exception class), `outputs: [{envelopeId, correlationId, sender, msgType, payload}]` (external deliveries in order) and `toolCalls: [{correlationId, tool, op, args, idempotencyKey}]` (key may be null for reads). Include empty arrays. |
| `workspace_lock_test` | 14 | Params: `{bundle, bindingsPath, lock: {owner, key}, envelope, store?}`. Boot an engine on a thread store with real, non-reentrant locks, or on the runtime's own in-memory store when `store` is `in_memory`. Hold `lock` as another replica would, submit `envelope`, wait one second, release it, and let the submission finish. Result: `{finishedWhileHeld, locks}`, where `locks` lists the `"<name>/<key>"` locks the engine took, in order. It is not checked for `in_memory`. |
| `workspace_binding_test` | 14 | Params: `{bundle, bindingsPath, nextBundle?}`. Boot an engine, then upgrade it to `nextBundle` if there is one. Result: `{refusedAt, message, lawSha256}`. `refusedAt` is `start`, `upgrade` or `null`, `message` says why the bindings were refused, and `lawSha256` is the bundle that is active in the end. |
| `sandbox_acquire` | 14 | Params: `{bindingsPath, agentName, threadKey, hostNode?}`. Acquire or rehydrate the per-`(agentName, threadKey)` sandbox workspace. Result: `{sandboxId, created, hydrated, migrationCount}`. |
| `sandbox_op` | 14 | Params: `{bindingsPath, agentName, threadKey, action, path?, content?, cmd?}` where `action` is `write`, `read`, `list`, or `exec`. Result: `{ok: true, content?\|count?\|exitCode?, stdout?, stderr?}` or `{ok: false, errorCode, message}` on path-jail or read-only violations. |
| `sandbox_snapshot` | 14 | Params: `{bindingsPath, agentName, threadKey}`. Archive the sandbox workspace to `[files]` and update its lease in `[threads]`. Result: `{snapshotId, archiveFileId}`. |
| `sandbox_proxy_check` | 14 | Params: `{bindingsPath, agentName, threadKey, targetUrl, secretEnvName, secretValue}`. Set the test variable on the host and run a command inside the sandbox that exits 0 if the variable is absent or empty, 1 if present. Do not print environment values. Route an HTTP request to `targetUrl` through the host egress proxy. Result: `{statusCode, envExitCode}`. |
| `sandbox_destroy` | 14 | Params: `{bindingsPath, agentName, threadKey, purge?}`. Destroy the sandbox workspace (and remove its lease/archive when `purge` is `true`). Result: `{destroyed}`. |
| `run_model` | optional | Execute a fresh model history and return observed events and operation IDs as described under Implementing the model adapter. |
| `run_scenario` | optional | One offline engine run with ordered observations and per-step snapshots; see below. |

### `run_scenario`: offline runtime evidence

Advertise `run_scenario` in `hello.capabilities` only if the adapter implements this contract. This is not a verdict or a kernel simulation. Boot **one fresh real engine** under `dev_bfs` for each request. Use its ordinary router, locks, deduplication, stash replay, agent harness, memory grants, budget ledger, upgrades, shadow runner, outbox and recovery. Script only the outside services. Never contact a model provider. The separate `runtime_events_test` remains necessary: suite 15 independently observes the real provider SDK and HTTP transport, including network failures and SDK retry multiplication. Orleans is not a target here: it needs observation of grain effects and persisted grain snapshots and controlled silo ticks, not a local-engine substitute.

`params` is `{bundle, bindingsPath, steps, tools?, externs?, models?, judges?, roles?}`. Use a complete manifest and a host-local TOML file (empty is valid for actors). Use fresh, isolated storage per run, native tool bindings, ordinary local delivery, no messaging, autonomous timers, background services, external stores, compaction or sandbox actions. Use `[delivery]` for `max_hops`, retry window, backoff and attempt limits. Use `[shadow]` with `sample_rate = 1.0` and a `bundle` or `tunables_file` relative to the bindings. Model and decision tiers still supply deployments and prices; bind them to `provider = "scripted"` or substitute the offline driver for the configured provider. A scenario must be finite; do not use unbounded emission cycles.

Each optional script map associates a case-sensitive key with a **nonempty array of answer objects**. Consume one per actual invocation, including failed attempts and retries, independently by map and key across the whole run. Repeat the final answer; a missing key means `[{}]`. A blocked call has already consumed its answer. Supply values of the declared types.

| Map | Key | Success answer (all fields optional) |
| --- | --- | --- |
| `tools` | `Tool.operation` | `result` (default `"ok"`, explicit null allowed). Applies to reads and writes. |
| `externs` | extern function name | `result` (default null). |
| `models` | tier deployment | One assistant turn: `text` (default `"done"`) **or** `call: {name, args?}` (default args `{}`) naming an actual agent function, e.g. `emit_Done_to_External`. Let the host run the function and decide whether to call again. End a sequence of calls with a text answer. |
| `judges` | judge name | `result` (judgment object, default `{}`). Both models and judges accept nonnegative integer `inputTokens` and `outputTokens` (default 0) for real usage accounting. |
| `roles` | task name | `response` (object, default `{}`), `principal` (default `"operator"`), `timedOut` (default false), `reason` (default `"expired"`). Return to the host's normal answer/timeout path; don't construct the response envelope. This scripts the external decision, not the appliance SLA scanner. |

Any answer may set `failure` instead of succeeding: `"temporary"` throws an HTTP 503 equivalent, `"permanent"` HTTP 400, `"unknown"` an unclassified non-transport exception. Do **not** classify, acknowledge or retry in the adapter. Any answer can set `pause` to a nonempty name (except reserved `modelRetry`): suspend after recording the invocation but before returning or throwing.

Process `steps` in order. Each runs until completion, an uncaught engine error, or the next explicit pause, then takes a snapshot. No other operation runs between boundaries. The following are step objects:

* `{op:"submit", envelope:{envelopeId, correlationId, sender, target, msgType, payload}}`: normal external ingress including its cascade. Reuse an ID to exercise deduplication. Never deduplicate at the adapter.
* `{op:"advance", ms}`: move the initially zero virtual clock forward by this nonnegative integer number of milliseconds. No implicit dispatch. Use Unix epoch as the UTC origin for failure deadlines and virtual elapsed time for latency budgets; disable jitter, not backoff. `{op:"retry"}`: one ordinary recovery pass over stored outboxes, respecting due times, cursors and dead letters. Disable background retry timers: batches deferred by contention remain stored for explicit recovery, even after the blocking turn resumes.
* `{op:"resume", name}`: release exactly one paused operation and follow it to its next boundary. For reentrancy, pause a read, submit a second message to the same key, then resume the first. Do not schedule work that requires a lock still held by a paused operation. The real model retry policy suspends automatically as `modelRetry` on each in-turn retry; advance by at least the observed `delayMs` since suspension before resuming. Default delays are 2000, 4000, 8000 ms. Never sleep to arrange interleaving. No duplicate live names, outstanding pauses at end, or overlapping model retry waits.
* `{op:"hotSwap", bundle}` or `{op:"upgrade", bundle, policy?}`: supply the entire next manifest. Upgrade policy is `migrate_in_place` (default) or `drain_in_flight`. Use the same engine, bindings and script positions.
* `{op:"seed", store, key, value}` seeds shared KV. `{op:"read", agent, store}`, `{op:"write", agent, store, key?, value}` and `{op:"propose", agent, store, value}` use the named agent's actual grants. Keys and values are strings. Exercise append/curate through actor messages and private memory through scripted agent functions.

For example, with a reentrant handler reading `Lookup.find`, use `"tools":{"Lookup.find":[{"pause":"first","result":"slow"},{"result":"fast"}]}` and steps `submit` A, `submit` B, `resume` named `first`. The first step records a tool but no commit; the second records its own tool and commit; the third commits A against the state left by B. Adapter setup, malformed scheduling, unknown steps or inability to reach a boundary are protocol errors (`ok:false`), not successful empty runs. A runtime exception escaping an operation is an `error` observation; keep the engine and proceed.

#### Result and ordering

Return `{steps:[...]}` with exactly one entry per input step, including advances and resumes. Each entry has **two deltas**, `observations` and `events`, plus the full snapshots below. Include empty arrays and objects. Freeze values at observation time. The last step is the final state.

`observations` is **one sequence across all kinds** in actual callback order, never grouped by kind, tool, actor or correlation. Concatenate steps to get the trace. Record calls on entry (even failures), successful state writes after persistence and before outbox delivery, and outputs on actual delivery, not when requested. Keep all duplicates. Each row has `kind` and the following fields; the five scripted invocation kinds also have `index` (zero-based invocation number for that script key, increasing even after exhaustion) and `answer` (selected object).

| `kind` | Other fields |
| --- | --- |
| `tool` | `tool, op, args, correlationId, callerPrincipal, callerKey, idempotencyKey` from the actual call; absent keys are null. |
| `extern` | `name, args` (named arguments). |
| `model` | `agent, deployment, correlationId, instructions, tools` (offered names), `messages` (host transcript projected to `{role,text}`; text may be structured or null). Include every provider attempt. |
| `judge` | `name, evidence` (positional values). |
| `role` | `correlationId, actor, key, role, task, boundHash, contextArgs, taskId` (effect ID). |
| `modelRetry` | `delayMs` before the next attempt. |
| `commit` | `correlationId, envelopeId, msgType, actorName, key, state` (field map), `batch` (new actor-v1 batch or null). Include stash writes. No commit for a stateless turn, duplicate or blocked guard. |
| `output` | `envelopeId, rootEnvelopeId, correlationId, sender, msgType, payload` (root may be null). |
| `read` | `entries` (strings). |
| `error` | `type, message` (host exception class and diagnostic). |

`events` contains that step's full flight records (§7), in host log order. There is **no** common sequence number between flights and observations. Do not infer cross-stream order from timestamps. A stateless actor's `ACTOR_TURN` flight precedes its `EXTERNAL_OUT` flight; the output observation always records the actual delivery. Preserve the observed order of independent keys during recovery, but no cross-host order is guaranteed between independent batches. Within each batch, effects and replay envelopes are ordered. Generated event IDs, timestamps, wall-clock latencies, host diagnostics, model prompt formatting and transcript representation are raw evidence, not portable identities.

Full snapshots:

* `elapsedMs`, `paused` (set of names), `lawSha256` (active law), `escalations` (engine strings), `shadow` (cumulative §7 comparison records, PascalCase).
* `actors`: actual store records, unordered by `(actor_name,key)`. Each is `{schema_version:1, actor_name, key, state:{fields, set_fields, processed_ids, stashed_envelopes, actor_version?, effect_ledger?}, pending_batches}`. Use arrays for sets (including processed IDs and ledger), ordered stash and batch arrays. Do not initialize absent keys by querying them.
* Each pending batch, including dead ones, has `batch_id, input_envelope_id, correlation_id, created_at_utc, law_sha256, memory_groups, approval_fields, effects, replay_envelopes` and the §3 cursor, hop count and failure fields (absent counts zero, flags false, dates/errors null). Wire envelopes are `{envelope_id, correlation_id, sender, target, msg_type, payload, root_envelope_id?}`. Each effect has `effect_id`, `kind` and: `invoke_tool` → `tool_name, op_name, args, idempotency_key`; `emit` → `envelope`; `assign_role_task` → `role_name, task_name, bound_hash, context_args, response_envelope`; `append_memory`/`curate_memory` → `memory_name, entry`; `escalate` → `role_name, reason`. Keep the original effects even behind the cursor.
* `memory`: object keyed by shared store, each `{canonical:[string], staged:[{proposedBy,entry}]}`. `privateMemory`: unordered `{agent,store,entries:[string]}` rows. Preserve backend order for entries, including proposal and append order.
* `budgets`: unordered ledger rows for submitted correlations `{correlationId,totalTokens,totalUsd,reservedUsd,elapsedMs,breached,breachedBudgetName,onExceededAction,escalateRole,breachReason}`; unset breach fields are null.


### Discovering TCK 4.0 capabilities

Run `aorg certify --capabilities --builtin dotnet`, `--builtin orleans` or
`--adapter "python -m autoorg.tck_adapter"` with optional `--json` and
`--timeout-ms N` (default 30000). Discovery sends only `hello`. The runtime name,
exact protocol version and array of capability names are required. An invalid
response, absent executable or timeout exits 1. A valid inventory exits 0 even
when some checks are unavailable. It carries no certification verdict.

Portable suites 1 through 15 use `bundle`, `kernel`, `hot_swap`, `crash_recovery`,
`memory`, `bindings`, `crypto`, `shadow`, `topology`, `budget` and `migration`
(both suite 10), `actor_features`, `ingress_inbox`, `internal_delivery`, `sandboxes`
and `runtime_events`. Additional modes use `run_scenario`, `run_model` and
`handoff_postgres`. Orleans advertises its named grain operations and `run_model`.
The inventory lists affected IDs and distinguishes unsupported operations,
unknown names and unavailable provider settings. Configured settings only
indicate presence. Package availability and connectivity may remain unknown.

### Certification profiles (aorg.profiles.v1)

Use `aorg certify --profile NAME` with the arguments below. Every listed check is mandatory for its profile. Only the named profile earns a verdict. Model and comparison runs are optional diagnostics and never contribute to these totals.

| Profile | Target and requirements | Mandatory evidence |
|---|---|---|
| portable | `--builtin dotnet` or one TCK 4.0 adapter with all portable capabilities above | Suites 1–15, 118 checks |
| durable | Same target with crash_recovery and internal_delivery | Suites 4 and 13, 24 checks |
| interoperable | `--builtin dotnet --adapter "python -m autoorg.tck_adapter" --store postgres`, both peers advertise handoff_postgres, same environment as --interop | I1–I3 commit, lost response and partial delivery, I4–I6 reverse direction |
| distributed | `--builtin orleans --faults`, Python, .NET 10, disposable AUTOORG_ORLEANS_REDIS and an absolute AUTOORG_TCK_ROOT pointing to a trusted checkout of this revision | D1 owner death with ordered tool recovery, D2 deferred approval, D3 reminder on the survivor |
| integration | Opt-in Foundry and local_dir on MAF and LangGraph | L1 tools and faults, L2 usage and budgets, L3 workspace restart and isolation. See [live integration](#live-integration). |

The distributed command executes the checkout's two-silo verifier, kills its test owner and waits for autonomous recovery. Keep its report directory private. Distributed and interoperable accept `--report-dir` for fresh evidence. Plain `--builtin orleans` runs the separate loopback profile and cannot earn distributed certification.

Use `--json` to inspect profile, registryVersion, verdict, passedChecks, totalChecks, notRunChecks and certified. A missing prerequisite or unsupported mandatory capability is unavailable. An observed violation or interrupted run fails. Both exit 1. A passing selection exits 0. A suite filter on portable or durable always produces a partial result and cannot certify. Invalid profiles, filters and arguments exit 2. Cancellation exits 130.

### Reading and replaying failures

The plain summary shows the target, protocol, profile, suite totals and up to
three failures. Add `--verbose` for individual check IDs and bounded evidence.
Use `--no-color` for plain logs. A failure entry identifies the step, expected
and observed evidence and a reproduction command. For custom commands, set
`AORG_ADAPTER` or the ordered `AORG_LEFT` and `AORG_RIGHT` variables yourself
before using the printed shell command. Supply credentials through the environment.

Save standard output with `--json`. The `aorg.certify.v1` object includes
`failures`, `failedChecks`, `unsupportedChecks` and `skippedChecks`. The last
count excludes unsupported checks. `notRunChecks` includes all unexecuted checks.
Use the same revision and explicitly choose your trusted targets when replaying.

```sh
aorg certify --builtin dotnet --replay failed-suite.json
aorg certify --builtin dotnet --adapter "python -m autoorg.tck_adapter" --replay comparison.json
aorg certify --builtin dotnet --replay counterexample.json
```

Suite replay runs the first failing suite and remains partial. A failed
`aorg.compare.v1` report selects a seed and case. A model counterexample
(`aorg.model.v1` or a digest and action schedule) must match an embedded history.
Only selectors are read. Executables, expected values and paths from reports
are never used to launch processes. Files must be JSON objects of at most
16 MiB. Run provider profiles explicitly to repeat destructive fault tests.

### Portable evidence bundles

Add `--report-dir ROOT` to certification, model, comparison or takeover runs.
Each invocation creates a new `run-*` directory with an atomic
[manifest](evidence.schema.json). An interrupted writer leaves an incomplete
manifest. Keep the directory together when moving or uploading it. The
manifest links to the native result, per-check details, and any original,
reduced or model counterexample inputs. Comparison rows count attempted
cases. The requested limit is separate. Set GITHUB_SHA in CI to record the
checkout revision. Keep provider evidence private.

For a release gate, install Python jsonschema and run the following on a
trusted build with a fresh root. Require both commands to succeed.

```sh
aorg certify --profile durable --builtin dotnet --report-dir release-evidence
python scripts/check_evidence.py --profile durable release-evidence/run-*/manifest.json
```

The policy checks IDs independently of the report for portable, durable,
interoperable and distributed profiles. Partial runs, missing files, failed
checks, unknown versions and interrupted runs cannot pass. The gate assumes
trusted provenance. Keep credentials out of input files and command arguments.

### Differential campaigns and reviewed regressions

From a Linux checkout with the CLI built and LangGraph installed, run

```sh
python scripts/runtime_campaign.py --seeds 42,2,2027 --cases 160 --seconds 1200 --adapter-ms 30000 --report-dir comparison-new
```

The fixed job retains cases 0–127 for each original seed. Generator
`aorg.workflows.v2` starts mixed cases at 128. Slots 0–3 of each subsequent
16-case block exercise duplicate deliveries after recovery, overlapping
turns, role decisions and a reminder across a law upgrade. Each peer gets the
same virtual clock and schedule IDs. Replay with `--seed N --case K` on
`aorg certify --compare` and explicitly select the original targets.
The campaign deadline covers setup and subprocesses. A timeout or cancellation
leaves an incomplete campaign. Each seed retains counts, timing and replay.

To promote a recovery failure, rerun its printed command on the same revision.
Require `reproduced: true` and review the differing field and values in
`report.json`. Inspect `reduced.json` for sensitive data and necessary causal
steps. Copy just that file into `tests/recovery-corpus/<issue>.json` in a
reviewed PR. Run `python scripts/compare_runtime.py --seed 42 --count 128`
against the affected and corrected revisions. Every fixed run executes these
inputs first and deduplicates equal JSON documents. For workflow differences,
review both workflow directories and pin the seed, case and expected observations
in RuntimeComparisonTests. Do not promote intermittent failures until reproduced.

### Scripted runtime benchmarks

Benchmarks are opt-in, use scripted dependencies, and never certify a runtime.
Run one or two trusted targets. For example, from a built checkout:

```sh
aorg certify --benchmark --builtin dotnet --adapter "python -m autoorg.tck_adapter" \
  --seed 42 --size 8 --repeat 4 --warmup 2 --concurrency 2 --seconds 240 \
  --timeout-ms 30000 --json --report-dir measurements
```

This runs the same 8 generated workflows four times per target. The two
targets run sequentially on the same host. Each of two independent stdio
workers warms up twice, then receives every second index in the repeated
sequence. Keep the seed, build, worker count, storage and setup fixed.
Use the manual Runtime benchmark workflow for a bounded CI sample.

* Workload size is 1–160 workflows, repetitions 1–50 and warm-up 0–10 per worker.
  Concurrency is 1–8 and cannot exceed size times repetitions. The wall limit
  is 1–600 seconds per target, including startup and recovery. Each adapter
  request also has a timeout of 1–60000 ms.
* Generation, compilation and warm-up are excluded. A measured operation
  covers request preparation, isolated bindings, stdio round trip and
  structural evidence validation. Throughput divides completed operations
  by measured wall seconds. Latencies use nearest rank in ms on completed
  samples only. One sample suffices, so small runs have coarse tails.
* Submitted equals completed plus failed plus timed out. A failed lane
  stops submitting. Only complete runs are comparable. Recovery is a separate
  wall measurement from killing the first worker to completing a fresh hello
  and the first workflow on its replacement. This measures worker restart,
  independently of durable state recovery.
* CPU ms sums measured worker CPU deltas. Peak bytes is the highest worker
  process peak working set through measurement, including startup. Both
  exclude descendants. Missing metrics are null in JSON and n/a in text.
* Supply `--baseline <previous-run>/result.json` to compare throughput in
  target order. Positive deltas indicate higher throughput. A changed setup,
  runtime version, unsupported storage or incomplete measurement invalidates
  the comparison. Machine load is uncontrolled. No timing threshold affects
  conformance. Rebind custom target placeholders before replaying.

### Live integration

Run **Live runtime integration** manually on main with the `live-integration` environment. Set the variable `AUTOORG_LIVE_ENDPOINT` to a trusted Foundry HTTPS origin and the secret `AUTOORG_LIVE_KEY` to a dedicated key. Use a deployment named `gpt-4o-mini` serving that model at the standard chat completions endpoint. Check your region's prices and apply an account quota before enabling live calls. The same run works locally with those two values already in the environment.

```bash
python -m pip install -e src/python/autoorg-core -e src/langgraph jsonschema
dotnet build tests/AutoOrg.Tests -c Release
AUTOORG_TCK_ROOT="$PWD" AUTOORG_LIVE=1 dotnet src/core/AutoOrg.Cli/bin/Release/net10.0/aorg.dll \
  certify --profile integration --builtin dotnet --report-dir reports/live --json
```

The dotnet target starts **both** SDKs. Point the root at a trusted checkout. Missing opt-in, dependencies or credentials leave the profile unavailable. Inspect `run-*/provider/integration.json` for each host's status, numeric usage and category. Operational failures include network and service availability. Contract failures identify the check. No prompt, generated text, key or raw exception belongs in the artifact.

- **L1** extends LlmMockIntegrationTests and test_llm_mock_integration. Both engines load one compilation of `infra/e2e/integration.aorg`. A private loopback gateway requires only the declared emit tool, validates its reply argument and forces a tool call followed by a final response. Each host must route the typed result to Completed and classify a separate injected HTTP 400 as AGENT_ERROR without output.
- **L2** compares flight and ledger usage to each host's own provider totals at $0.15 per million input tokens and $0.60 per million output tokens. A synthetic 4,097-token charge must block continuation under the bundle's 4,096-token budget. No comparison of wording or token counts between hosts is required.
- **L3** uses the real local_dir managers from PortableSandboxTests and test_portable_sandboxes. Each host restarts its manager, verifies the same sandbox ID and marker, then checks a different thread cannot read it. The model receives no shell access. Temporary state is removed on success and failure.

Each host gets at most two upstream requests, 8 KiB of JSON per request, 128 completion tokens per response and 75 seconds. The gateway uses a 15-second socket timeout and rejects measured spend above $0.005 per host. These are test accounting rates. Actual billing depends on the deployment. The CLI stops the job after four minutes.

Offline CI runs `AUTOORG_LIVE_CONFIG=Release python scripts/test_verify_integration.py` against a loopback fixture. It exercises the same hosts, error path, accounting and real workspaces without live credentials. This test cannot issue a live certificate.
