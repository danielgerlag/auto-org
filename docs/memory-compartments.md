---
title: Memory Compartments
description: Private agent scratchpads, overlapping memory_group ACLs, Restricted taint walls, and 4 storage modalities bound declaratively in TOML.
---

# Memory compartments

`examples/MemoryCompartments` demonstrates how `.aorg` isolates agent memory across **private scratchpads**, **overlapping `memory_group` compartments**, and **4 storage modalities** (`kv`, `artifact`, `semantic`, and `log`), then binds each store declaratively in TOML with no custom host code required.

> **Prerequisites:** Verification (`aorg verify`) runs offline. Running live agents uses `examples/MemoryCompartments/bindings/aorg.dev.toml` (configured for Foundry by default; you can swap `[models.tiers."ops-llm"]` and semantic embeddings to [OpenRouter](/openrouter) with no Azure account).

---

## Memory topology (`memory-demo.aorg`)

![Memory Compartments topology showing shaded memory boundaries for AuditGroup, per-agent Private Memory, OpsShared, and Restricted SecurityCompartment](/diagrams/memory-compartments-flow.svg)

`memory-demo.aorg` models an incident-response desk with two agents (`TriageAgent` and `SecurityAgent`) and one deterministic actor (`IncidentGateActor`):

- **`TriageAgent`** has its own isolated `triage_notes` store and full access to `OpsShared` (`ServiceCatalog: read | write`, `RunbookArtifacts: read`, `IncidentKnowledge: read | propose`). Proposals to `IncidentKnowledge` land in quarantine instead of overwriting canonical knowledge. It cannot see `ThreatIntelVault` or `SecurityAgent`'s private memory.
- **`SecurityAgent`** gets read-only access to `OpsShared` (`OpsShared(read)`), exclusive access to `Restricted` `ThreatIntelVault`, and its own `threat_scratch`. Because it reads `Restricted` data, `deny classification(Restricted) ~> external` statically prevents it from emitting directly to `External`.
- **`IncidentGateActor`** owns the append-only SHA-256 hash-chained `IncidentAuditLog` and proves that every suspected exploit is checked by `SecurityAgent` before closing.

```aorg
memory ServiceCatalog    : kv       { classification: Internal }
memory RunbookArtifacts  : artifact { classification: Internal }
memory IncidentKnowledge : semantic { classification: Internal }
memory ThreatIntelVault  : semantic { classification: Restricted }
memory IncidentAuditLog  : log      { classification: Confidential }

memory_group OpsShared {
  ServiceCatalog: read | write
  RunbookArtifacts: read
  IncidentKnowledge: read | propose
}

memory_group SecurityCompartment {
  ThreatIntelVault: read | write
}

agent TriageAgent {
  private_memory { triage_notes: kv }
  memory_groups: [OpsShared]
  ...
}

agent SecurityAgent {
  private_memory { threat_scratch: kv }
  memory_groups: [OpsShared(read), SecurityCompartment]
  ...
}

policy MemoryFirewalls {
  deny classification(Restricted) ~> external
}

verify CompartmentProof {
  bounds { Id: {"INC1"} MaxMailboxes: {5} MaxAgentSteps: {3} }
  world_emit Monitoring : AlertEvent -> IncidentGateActor

  invariant SuspectedExploitAlwaysCheckedBySecurity:
    always forall g in IncidentGateActor:
      (g.closed && g.needs_security) implies g.security_checked
}
```

---

## Concrete storage bindings (`bindings/aorg.dev.toml`)

Each logical memory store maps to a concrete backend in TOML. Swap local files for Postgres, Cosmos DB, or Azure Storage without editing `.aorg`:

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

[memories.ThreatIntelVault]
backend = "foundry_embeddings"
deployment = "text-embedding-3-small"
path = "../data/threat-intel-restricted.vectors.json"

[memories.IncidentAuditLog]
backend = "jsonl_hash_log"
path = "../data/incident-audit.jsonl"

[memories."TriageAgent.triage_notes"]
backend = "json_kv"
path = "../data/private/TriageAgent-notes.json"

[memories."SecurityAgent.threat_scratch"]
backend = "json_kv"
path = "../data/private/SecurityAgent-scratch.json"
```

---

## Verify and run

### Verify offline

```bash
aorg verify examples/MemoryCompartments/memory-demo.aorg
```

### Run directly in `aorg-server` (no custom host code)

`MemoryCompartments` declares no custom tools, so it runs vanilla in `aorg-server` without `--mock-tools`:

```bash
aorg-server \
  --spec examples/MemoryCompartments/memory-demo.aorg \
  --bindings examples/MemoryCompartments/bindings/aorg.dev.toml \
  --port 8080 --ui --watch
```

Submit an `AlertEvent` via HTTP ingress:

```bash
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/IncidentGateActor/AlertEvent \
  -H "Content-Type: application/json" \
  -H "X-Sender: Monitoring" \
  -d '{"correlationId":"INC-901","payload":{"alert_id":"INC-901","service":"auth-gateway","summary":"Spike in 401 credential failures on /v1/token"}}'
```

### Run via MAF, LangGraph, or `aorg viz`

```bash
# MAF (.NET 10)
dotnet run --project examples/MemoryCompartments/maf

# LangGraph (Python 3.12)
python examples/MemoryCompartments/langgraph/app.py

# Browser visualizer (http://127.0.0.1:5182)
aorg viz examples/MemoryCompartments/memory-demo.aorg \
  --bindings examples/MemoryCompartments/bindings/aorg.dev.toml --mock-tools --port 5182
```

See [Memory & Bindings](/memory) for the full list of memory backends, quarantine curation (`aorg curate`), and compaction options.
