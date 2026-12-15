# MemoryCompartments — Private, Shared & Concrete Memory Bindings

A runnable `.NET 10` example showing how `.aorg` declares **private memory**, **overlapping shared `memory_group` compartments**, and **4 distinct storage modalities (`kv`, `artifact`, `semantic`, `log`)**, and binds them declaratively via `bindings/aorg.dev.toml` to real concrete backends (disk JSON KV, SHA-256 content-addressed artifacts, live Microsoft Foundry `text-embedding-3-small` vectors, and a SHA-256 hash-chained JSONL audit log).

## Memory Topology (`memory-demo.aorg`)

```aorg
memory ServiceCatalog    : kv       { classification: Internal }
memory RunbookArtifacts  : artifact { classification: Internal }
memory IncidentKnowledge : semantic { classification: Internal }
memory ThreatIntelVault  : semantic { classification: Restricted }
memory IncidentAuditLog  : log      { classification: Confidential }

memory_group OpsShared {
  ServiceCatalog: read | write
  RunbookArtifacts: read
  IncidentKnowledge: read | propose    // Staged in quarantine until curated!
}

memory_group SecurityCompartment {
  ThreatIntelVault: read | write       // Exclusive to SecurityAgent
}

agent TriageAgent {
  private_memory { triage_notes: kv }  // Invisible to SecurityAgent!
  memory_groups: [OpsShared]
  ...
}

agent SecurityAgent {
  private_memory { threat_scratch: kv } // Invisible to TriageAgent!
  memory_groups: [OpsShared(read), SecurityCompartment]
  ...
}
```

## Concrete Storage Bindings (`bindings/aorg.dev.toml`)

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
```

## Run It

```bash
# MAF (.NET 10) on Foundry
dotnet run --project examples/MemoryCompartments/maf

# LangGraph (Python 3.12)
python examples/MemoryCompartments/langgraph/app.py

# Interactive topology visualizer via `aorg viz` (http://127.0.0.1:5182)
aorg viz examples/MemoryCompartments/memory-demo.aorg \
  --bindings examples/MemoryCompartments/bindings/aorg.dev.toml --mock-tools --port 5182

# Vanilla `aorg-server` (no host code, no --mock-tools; starts from existing data/ without pre-seeding)
aorg-server \
  --spec examples/MemoryCompartments/memory-demo.aorg \
  --bindings examples/MemoryCompartments/bindings/aorg.dev.toml \
  --port 8080 --ui --watch
```

With `aorg-server` running, submit an `AlertEvent` via HTTP ingress:

```bash
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/IncidentGateActor/AlertEvent \
  -H "Content-Type: application/json" \
  -H "X-Sender: Monitoring" \
  -d '{"correlationId":"INC-901","payload":{"alert_id":"INC-901","service":"auth-gateway","summary":"Spike in 401 credential failures on /v1/token"}}'
```
