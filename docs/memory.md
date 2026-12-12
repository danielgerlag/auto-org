---
title: Memory & Concrete Bindings
description: Private agent memory, shared memory_group compartments, propose quarantine, and concrete storage bindings.
---

# Memory scopes and concrete bindings

Real organizations do not dump every agent into one flat vector database. `auto-org` splits memory along three axes: storage kind, visibility scope, and concrete backend binding. For deterministic actor state, two-phase outbox recovery, and Orleans/LangGraph durability, see [Persistence and crash recovery](/persistence).

---

## 1. Storage kinds and concrete backends

| `.aorg` kind | Semantics | Built-in concrete backend (`aorg.<env>.toml`) | Production cloud mapping |
| :--- | :--- | :--- | :--- |
| `kv` | Mutable key-value state | `json_kv` (atomic JSON file per store/agent) | Cosmos DB / Redis / Postgres |
| `artifact` | Immutable versioned documents | `artifact_dir` (content-addressed `<sha256>.txt` + `index.json`) | Azure Blob Storage (immutable) / S3 |
| `semantic` | Vector similarity search + `propose` quarantine | `foundry_embeddings` (live `text-embedding-3-small` vectors + cosine search) | Foundry IQ / Azure AI Search / `pgvector` |
| `log` | Append-only tamper-evident trail | `jsonl_hash_log` (SHA-256 hash-chained `.jsonl` with `VerifyHashChain()`) | Cosmos DB Change Feed / Immutable Ledger |

---

## 2. Three visibility scopes

1. **`private_memory { ... }` (agent-isolated).**
   Declared inside an `agent` block and bound via `[memories."AgentName.store_name"]`. The runtime exposes it to that agent as `private_write_<store>` and injects it into the agent's context. `ScopedMemoryBroker` isolates every store so cross-agent reads or writes raise `OrgSecurityViolationException` (.NET) or `OrgSecurityViolationError` (Python).
2. **Overlapping `memory_group` compartments.**
   Groups shared `memory` stores with per-store capabilities (`read`, `write`, `append`, `propose`, `curate`), optionally narrowed per agent (`OpsShared(read)`). Calls with `propose` write to a staging quarantine that stays invisible to `read` and `query` consumers until explicitly curated, stopping hallucinated lessons from poisoning shared memory.
3. **Confidentiality taint walls (`classification: Restricted`).**
   `policy { deny classification(Restricted) ~> external }` statically blocks any agent that reads `Restricted` memory from emitting directly to `External`.

---

## 3. Declarative concrete binding (`bindings/aorg.dev.toml`)

Keep `.aorg` storage-agnostic and bind concrete backends per environment in TOML:

```toml
[memories.ServiceCatalog]
backend = "json_kv"
path = "../data/service-catalog.json"

[memories.RunbookArtifacts]
backend = "artifact_dir"
path = "../data/runbooks"

[memories.IncidentKnowledge]
backend = "foundry_embeddings"
deployment = "text-embedding-3-small"
path = "../data/incident-knowledge.vectors.json"

[memories.IncidentAuditLog]
backend = "jsonl_hash_log"
path = "../data/incident-audit.jsonl"

[memories."TriageAgent.triage_notes"]
backend = "json_kv"
path = "../data/private/TriageAgent-notes.json"

# Optional: persist conversation threads for agents declaring `thread_by(<field>)`
[threads]
backend = "json_dir"
path = "../data/threads"

# Optional: declarative conversation compaction (applies to threads only; immutable `log` memories are never compacted)
[threads.compaction]
strategy = "summarize"         # "none" (default) | "sliding_window" | "summarize"
trigger_tokens = 60000         # approximate token threshold for Foundry & LangGraph
trigger_ratio = 0.80           # background compaction ratio for Copilot SDK InfiniteSessions
keep_last_turns = 6            # recent user/assistant turns preserved verbatim
summarizer_tier = "fast-llm"   # optional cheaper model tier for generating summaries

# Optional per-agent override (e.g., disable lossy summarization for compliance agents)
[agents.ComplianceAgent.compaction]
strategy = "none"
```

Every runtime maps `[threads.compaction]` (and per-agent `[agents.<Name>.compaction]`) to its native mechanism:
- **Foundry (MAF).** `CompactingChatClient` wraps both Chat Completions and Responses clients with SHA-256 prefix summary caching and tool-pair boundary safety (with an optional `engine.ThreadCompactor = ...` escape hatch).
- **GitHub Copilot SDK (MAF).** Maps directly to `SessionConfig.InfiniteSessions` (`Enabled`, `BackgroundCompactionThreshold`, `BufferExhaustionThreshold`).
- **LangGraph (Python).** Compacts `thread_by(...)` history before and after turns (with an optional `compactor=...` escape hatch). For `provider = "deepagents"` with `strategy = "summarize"`, it attaches Deep Agents' native `SummarizationMiddleware`.

## 4. Try the runnable example

```bash
# MAF (.NET 10): runs TriageAgent and SecurityAgent live on Foundry with real embeddings, artifacts, private JSON KVs, and a hash-chained audit log
dotnet run --project examples/MemoryCompartments/maf

# Or watch memory reads, writes, and quarantined proposals live in `aorg viz` (http://127.0.0.1:5182)
dotnet run --project src/core/AutoOrg.Cli -- viz examples/MemoryCompartments/memory-demo.aorg \
  --bindings examples/MemoryCompartments/bindings/aorg.dev.toml --mock-tools --port 5182

# LangGraph (Python 3.12)
src/langgraph/.venv/bin/python examples/MemoryCompartments/langgraph/app.py
```
