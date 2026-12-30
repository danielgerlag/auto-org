---
title: Memory & Concrete Bindings
description: Private agent memory, shared group compartments, propose quarantine, and concrete storage bindings.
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
| `graph` | Labeled directed knowledge graph + `propose` quarantine | `git_memory_graph` ([`danielgerlag/memory-graph`](https://github.com/danielgerlag/memory-graph) Git-backed Markdown graph) | Git-backed Markdown repo / Graph DB |
| `log` | Append-only tamper-evident trail | `jsonl_hash_log` (SHA-256 hash-chained `.jsonl` with `VerifyHashChain()`) | Cosmos DB Change Feed / Immutable Ledger |

### Opt-in graph backend capabilities

Not every `graph` backend supports every advanced operation. Backends opt into graph capabilities independently via interface / `Protocol` implementation, and the agent runtime exposes each graph tool **only** when both the concrete backend opts in and the agent's `group` ACL permits it:

| Capability (`.NET` / `Python`) | Required ACL | Agent tools exposed |
| :--- | :---: | :--- |
| `IGraphTraversalCapability` / `GraphTraversalCapability` | `read` | `query_memory_<Store>(query?, kind?, tag?)`, `graph_neighbors_<Store>(node_id, direction?, edge_label?, depth?)` |
| `IGraphMutationCapability` / `GraphMutationCapability` | `write` | `graph_link_<Store>(from_node_id, edge_label, to_node_id)`, `graph_unlink_<Store>(...)` |
| `IGraphLineageCapability` / `GraphLineageCapability` | `read` / `write` | `graph_review_<Store>()` (`read`), `graph_supersede_<Store>(old_node_id, label, body, source_uri?)` (`write`) |

`git_memory_graph` opts into all three. `InMemoryStoreBackend` opts into none, so agents bound to an in-memory `graph` store never see unsupported graph tools.

### Consistent retrieval and failure behavior

KV stores replace an existing explicit key rather than appending another value for that key. Queries always honor `topK` / `top_k`, including blank queries and small stores; a nonpositive limit returns no results. KV exact-key lookup takes priority where supported, while other lexical queries rank before truncation. Semantic and graph backends retain their own retrieval algorithms.

The dedicated `jsonl_hash_log` and `postgres_log` backends return the latest N records in chronological order, independent of query text. They reject proposals: `propose` permission must never bypass canonical append permission.

With no embedding provider configured, local semantic retrieval and deterministic offline pgvector embeddings remain available. Once a provider is configured, its errors or invalid vectors fail the operation; the backend does not silently mix fallback vectors into that provider's vector space.

Cloud initialization/deletion suppresses only expected already-exists/not-found conditions. Authentication, connectivity, throttling, and unrelated service errors remain visible.

---

## 2. Three visibility scopes

1. **`private_memory { ... }` (agent-isolated).**
   Declared inside an `agent` block and bound via `[memories."AgentName.store_name"]`. The runtime exposes it to that agent as `private_write_<store>` and injects it into the agent's context. `ScopedMemoryBroker` isolates every store so cross-agent reads or writes raise `OrgSecurityViolationException` (.NET) or `OrgSecurityViolationError` (Python).
2. **Overlapping `group` compartments.**
   Groups shared `memory` stores with per-store capabilities (`read`, `write`, `append`, `propose`, `curate`), optionally narrowed per agent (`OpsShared(read)`). Only agents and actors that the active bundle declares as members get access. Host code that acts for anyone else, such as a person who proposes a lesson, uses the store's backend directly (`GetSharedBackend` / `get_shared_backend`). Calls with `propose` write to a staging quarantine that stays invisible to `read` and `query` consumers until explicitly curated, stopping hallucinated lessons from poisoning shared memory.

   A hot swap or upgrade applies the new bundle's grants at once, also to work that is already running. See [Memory access across a hot swap](/runtime-target-spec#memory-access-across-a-hot-swap).
3. **Confidentiality taint walls (`classification: Restricted`).**
   `policy { deny classification(Restricted) ~> external }` statically blocks any agent that reads `Restricted` memory from emitting directly to `External`.

### Curation and storage isolation

Curation never deletes the staging queue before processing it. Failed filtering, embedding, or persistence leaves failed/unprocessed proposals retryable. A false filter result remains an intentional rejection, not an error.

Azure Table staging is enumerated in row-key order, not guaranteed submission order: proposals created within the same millisecond are ordered by their random suffix.

Where canonical content and staging share an atomic document or transaction, promotion and removal commit together. Otherwise promotion writes canonical content first under a stable proposal-derived identity and removes only that proposal afterwards. A crash or failed deletion may leave the proposal visible in staging temporarily; retrying it must not create another canonical promotion. Backend capabilities distinguish atomic curation from retry-idempotent promotion rather than calling every multi-write operation atomic.

In both runtimes, `json_kv`, `artifact_dir/index.json`, and `foundry_embeddings` use a single JSON document with `Canonical` and `Staged` fields. Proposals contain `ProposedBy` and `Entry`; semantic proposals also retain their `Id` while embedding runs. Local promotion and removal use one atomic replacement, including rollback of in-memory changes on a failed replacement. Artifact payloads are written before publishing their index entry.

Azure Blob bindings include the logical store identity in **every** canonical and staging prefix. Different stores may share a configured container without reading, overwriting, curating, or clearing each other's data. The layout is `stores/<store-name SHA-256>/entries/` and `stores/<store-name SHA-256>/staged/`; there is no fallback to container-global `entries/` or `staged/`.

Blob KV entries use the same JSON `{key, content, author}` wire payload in .NET and Python; reads render `key=content`. Promotion uses `curated_<SHA-256 of the full staged blob name>` as the logical key, so either runtime can retry a canonical-write/staging-delete gap without creating another entry. These shared formats support sequential cross-runtime reopening, not concurrent writer coordination. No legacy formats or migrations are supported.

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

[memories.OrgKnowledgeGraph]
backend = "git_memory_graph"
path = "../data/knowledge-graph"
remote = "https://github.com/org/team-memory.git"  # optional: auto-clones/attaches remote GitHub repo
# store = "team"                                   # alternative: use .memory-graph.json named store
mode = "propose"                                   # read | propose | write (when attached to remote)
token = "${GITHUB_TOKEN}"                          # optional: injected via ephemeral XDG git credential helper (never written to disk/URL)
sync_on_start = "true"                             # runs `fetch` on startup
auto_publish = "true"                              # pushes proposal branch `refs/heads/memory-graph/<op_id>` after writes
scope = "ops"                                      # optional; defaults to store name
node_kind = "claim"                                # optional; defaults to "claim"
# python = "${MEMORY_GRAPH_PYTHON}"                # optional; auto-discovered from installed memory-graph skill .venv
# script = "${MEMORY_GRAPH_SCRIPT}"                # optional; auto-discovered from installed memory-graph skill

[memories."TriageAgent.triage_notes"]
backend = "json_kv"
path = "../data/private/TriageAgent-notes.json"

# Optional: persist conversation threads for agents such as `agent Chat[session_id]`
[threads]
backend = "json_dir"
path = "../data/threads"

# Optional: declarative conversation compaction (applies to threads only; immutable `log` memories are never compacted)
[threads.compaction]
strategy = "summarize"         # "none" (default) | "sliding_window" | "summarize" | "prune_tools"
trigger_tokens = 60000         # approximate token threshold for .NET (MAF) & Python (LangGraph)
trigger_ratio = 0.80           # background compaction ratio for Copilot SDK InfiniteSessions
keep_last_turns = 6            # recent user/assistant turns (or intra-turn tool steps) preserved verbatim
summarizer_tier = "fast-llm"   # optional cheaper model tier for generating summaries
# max_tool_result_chars = 16000 # optional head+tail cap on individual tool outputs

# Optional per-agent override (e.g., disable lossy summarization for compliance agents)
[agents.ComplianceAgent.compaction]
strategy = "none"
```

Every runtime maps `[threads.compaction]` (and per-agent `[agents.<Name>.compaction]`) to its native mechanism:
- **`.NET` (MAF).** `CompactingChatClient` wraps any model provider's `IChatClient` (Foundry, Bedrock, Vertex, OpenRouter, GitHub Copilot) with SHA-256 prefix summary caching, intra-turn tool-loop compaction, and tool-pair boundary safety (with an optional `engine.ThreadCompactor = ...` escape hatch).
- **GitHub Copilot SDK (`.NET`).** Maps directly to `SessionConfig.InfiniteSessions` (`Enabled`, `BackgroundCompactionThreshold`, `BufferExhaustionThreshold`).
- **LangGraph (Python).** Compacts conversation history across turns and inside tool loops (with an optional `compactor=...` escape hatch). For `provider = "deepagents"` with `strategy = "summarize"`, it attaches Deep Agents' native `SummarizationMiddleware`.

## 4. Try the runnable example

```bash
# MAF (.NET 10): runs TriageAgent and SecurityAgent live on Foundry with real embeddings, artifacts, private JSON KVs, and a hash-chained audit log
dotnet run --project examples/MemoryCompartments/maf

# Or watch memory reads, writes, and quarantined proposals live in `aorg viz` (http://127.0.0.1:5182)
aorg viz examples/MemoryCompartments/memory-demo.aorg \
  --bindings examples/MemoryCompartments/bindings/aorg.dev.toml --mock-tools --port 5182

# LangGraph (Python 3.12, after `pip install --pre autoorg-langgraph` or activating `src/langgraph/.venv`)
python examples/MemoryCompartments/langgraph/app.py
```
