---
title: Memory & Concrete Bindings
description: Private agent memory, shared memory_group compartments, propose quarantine, and concrete storage bindings.
---

# Memory Scopes & Concrete Bindings

Real organizations do not dump every agent into one flat vector database. `auto-org` models memory along three orthogonal dimensions: **Modality**, **Visibility Scope**, and **Concrete Binding**.

---

## 1. Storage Modalities & Concrete Backends

| `.aorg` Kind | Semantics | Built-In Concrete Backend (`aorg.<env>.toml`) | Production Cloud Mapping |
| :--- | :--- | :--- | :--- |
| **`kv`** | Mutable key-value state | `json_kv` (atomic JSON file per store/agent) | Cosmos DB / Redis / Postgres |
| **`artifact`** | Immutable versioned documents | `artifact_dir` (content-addressed `<sha256>.txt` + `index.json`) | Azure Blob Storage (immutable) / S3 |
| **`semantic`** | Vector similarity search + `propose` quarantine | `foundry_embeddings` (live `text-embedding-3-small` vectors + cosine search) | Foundry IQ / Azure AI Search / `pgvector` |
| **`log`** | Append-only tamper-evident trail | `jsonl_hash_log` (SHA-256 hash-chained `.jsonl` with `VerifyHashChain()`) | Cosmos DB Change Feed / Immutable Ledger |

---

## 2. Three Visibility Scopes

1. **`private_memory { ... }` (Agent-Isolated)**:
   - Declared inside an `agent` block and bound via `[memories."AgentName.store_name"]`.
   - Automatically exposed to that agent as `private_write_<store>` and injected into its context—**isolated by `ScopedMemoryBroker` so any cross-agent read/write raises `OrgSecurityViolationException` (`.NET`) / `OrgSecurityViolationError` (`Python`)**.
2. **Overlapping `memory_group`s (Compartments)**:
   - Group shared `memory` stores with per-store capabilities (`read`, `write`, `append`, `propose`, `curate`), optionally attenuated per agent (`OpsShared(read)`).
   - `propose` writes into a **staging quarantine**—invisible to `read`/`query` consumers until explicitly curated, preventing hallucinated lessons from poisoning shared memory.
3. **Confidentiality Taint Walls (`classification: Restricted`)**:
   - `policy { deny classification(Restricted) ~> external }` statically blocks any agent that reads `Restricted` memory from emitting directly to `External`.

---

## 3. Declarative Concrete Binding (`bindings/aorg.dev.toml`)

Keep `.aorg` 100% storage-agnostic and bind concrete backends per environment in TOML:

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
- **Foundry (MAF)**: `CompactingChatClient` wraps both Chat Completions and Responses clients with SHA-256 prefix summary caching and tool-pair boundary safety (optional `engine.ThreadCompactor = ...` escape hatch).
- **GitHub Copilot SDK (MAF)**: Maps directly to `SessionConfig.InfiniteSessions` (`Enabled`, `BackgroundCompactionThreshold`, `BufferExhaustionThreshold`).
- **LangGraph (Python)**: Compacts `thread_by(...)` history before/after turns (optional `compactor=...` escape hatch) and, for `provider = "deepagents"` with `strategy = "summarize"`, attaches Deep Agents' native `SummarizationMiddleware`.

## 4. Try the Full Runnable Example

```bash
# MAF (.NET 10) — runs TriageAgent + SecurityAgent live on Foundry with real embeddings, artifacts, private JSON KVs & hash-chained audit log
dotnet run --project examples/MemoryCompartments/maf

# Or watch memory reads, writes, and quarantined proposals live in `aorg viz` (http://127.0.0.1:5182)
dotnet run --project src/core/AutoOrg.Cli -- viz examples/MemoryCompartments/memory-demo.aorg \
  --bindings examples/MemoryCompartments/bindings/aorg.dev.toml --mock-tools --port 5182

# LangGraph (Python 3.12)
src/langgraph/.venv/bin/python examples/MemoryCompartments/langgraph/app.py
```
