# Git Knowledge Desk (`git_memory_graph` + GitHub Remote)

Dual-runtime (`.NET 10` MAF + `Python 3.12` LangGraph) example backed by a real GitHub repository via [`danielgerlag/memory-graph`](https://github.com/danielgerlag/memory-graph).

## What it demonstrates

- Declarative GitHub remote configuration in `bindings/aorg.dev.toml` (`remote`, `mode = "propose"`, `token = "${GITHUB_TOKEN}"`, `sync_on_start = "true"`, `auto_publish = "true"`).
- Ephemeral `XDG_CONFIG_HOME` credential injection: your token is passed only in child-process memory and never written to disk or embedded in Git URLs.
- Opt-in graph capabilities gated by `.aorg` `memory_group` ACLs: `ResearcherAgent` (`read | propose`) gets `query_memory_OrgKnowledge`, `graph_neighbors_OrgKnowledge`, `graph_review_OrgKnowledge`, and `propose_memory_OrgKnowledge`—never write/link/supersede tools.
- Actor `curate OrgKnowledge(...)` promotes a quarantined proposal and auto-publishes a `refs/heads/memory-graph/<operation_id>` proposal branch to GitHub.

## Configure and run

```bash
# Point at any private or public GitHub repo (empty or already initialized with memory-graph)
export MEMORY_GRAPH_REMOTE="https://github.com/<owner>/<repo>.git"
export GITHUB_TOKEN="$(gh auth token)"

# 1. Verify and build the portable OrgBundle
aorg verify examples/GitKnowledgeDesk/knowledge-desk.aorg
aorg build examples/GitKnowledgeDesk/knowledge-desk.aorg -o examples/GitKnowledgeDesk/knowledge-desk.orgir.json

# 2. Run .NET 10 (clones/initializes remote, fetches main, curates & publishes a GitHub proposal branch)
dotnet run --project examples/GitKnowledgeDesk/maf

# 3. Run Python 3.12 against the exact same GitHub repo and bundle
python examples/GitKnowledgeDesk/langgraph/app.py

# 4. Or run vanilla in `aorg-server` (no host code, no --mock-tools)
aorg-server \
  --spec examples/GitKnowledgeDesk/knowledge-desk.aorg \
  --bindings examples/GitKnowledgeDesk/bindings/aorg.dev.toml \
  --port 8080 --ui --watch
```

With `aorg-server` running, submit a `ResearchQuestion` via HTTP ingress:

```bash
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/ResearcherAgent/ResearchQuestion \
  -H "Content-Type: application/json" \
  -H "X-Sender: User" \
  -d '{"correlationId":"REQ-1","payload":{"req_id":"REQ-1","question":"What are our outbox rules for irreversible tools?"}}'
```
