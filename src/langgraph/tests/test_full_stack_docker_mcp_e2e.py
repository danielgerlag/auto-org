"""
Full-stack Dockerized E2E test for `autoorg-langgraph` exercising EVERY dependency together
using the TLC-verified `infra/e2e/full-stack.orgir.json` OrgBundle:
  - Dockerized stdio MCP (`CatalogMcp` via `docker exec -i autoorg-e2e-mcp-stdio`)
  - Dockerized Streamable HTTP MCP (`SettlementMcp` at `http://127.0.0.1:18120/mcp`)
  - Azurite Azure Table (`OrderNotes`) + Azure Blob (`OrderContracts` + `propose` curation)
  - Postgres + `pgvector` (`ComplianceKB`), SHA-256 hash-chained `postgres_log` (`SettlementAudit`),
    durable `postgres` actors, `postgres` threads with `ttl_hours`, and `PostgresSaver` checkpointer
    resuming a paused `Manager` `interrupt()` across a full engine restart
  - Live Jaeger OTLP W3C span verification
  - Cross-runtime offline replay of Python's exported `flight.jsonl` through the `.NET` `aorg replay` CLI!
"""
from __future__ import annotations

import json
import os
from pathlib import Path
import subprocess
import time
import urllib.request
import uuid
import pytest

from autoorg import AutoOrgLangGraphEngine

AZURITE_CONN = (
    "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;"
    "AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;"
    "BlobEndpoint=http://127.0.0.1:11000/devstoreaccount1;"
    "QueueEndpoint=http://127.0.0.1:11001/devstoreaccount1;"
    "TableEndpoint=http://127.0.0.1:11002/devstoreaccount1;"
)
POSTGRES_CONN = "postgresql://autoorg:autoorg@127.0.0.1:15432/autoorg"
JAEGER_OTLP = "http://127.0.0.1:14318"
JAEGER_API = "http://127.0.0.1:16686"
MCP_HTTP_BASE = "http://127.0.0.1:18120"

REPO_ROOT = Path(__file__).resolve().parents[3]


@pytest.mark.skipif(
    os.environ.get("AUTOORG_RUN_EMULATORS") != "1",
    reason="Set AUTOORG_RUN_EMULATORS=1 with infra/docker-compose.emulators.yml running",
)
def test_full_stack_docker_mcp_stdio_http_cloud_stores_otel_and_cross_runtime_replay(tmp_path: Path) -> None:
    bundle_path = REPO_ROOT / "infra" / "e2e" / "full-stack.orgir.json"
    assert bundle_path.exists(), f"Missing {bundle_path}"

    run_id = uuid.uuid4().hex[:8]
    svc_name = f"autoorg-fullstack-py-{run_id}"
    replay_path = tmp_path / "py-fullstack.jsonl"
    toml_path = tmp_path / "aorg.fullstack.toml"
    toml_path.write_text(
        f"""
[actors]
backend = "postgres"
connection_string = "{POSTGRES_CONN}"

[checkpointer]
backend = "postgres"
connection_string = "{POSTGRES_CONN}"

[threads]
backend = "postgres"
connection_string = "{POSTGRES_CONN}"
ttl_hours = 1.0

[memories.OrderNotes]
backend = "azure_table"
connection_string = "{AZURITE_CONN}"
table = "PyFsNotes{run_id}"

[memories.OrderContracts]
backend = "azure_blob"
connection_string = "{AZURITE_CONN}"
container = "pyfscontracts-{run_id}"

[memories.ComplianceKB]
backend = "postgres_pgvector"
connection_string = "{POSTGRES_CONN}"
dimensions = 64

[memories.SettlementAudit]
backend = "postgres_log"
connection_string = "{POSTGRES_CONN}"

[tools.CatalogMcp]
backend = "mcp"
transport = "stdio"
command = "docker"
args = ["exec", "-i", "autoorg-e2e-mcp-stdio", "python3", "/app/stdio_mcp_server.py"]

[tools.SettlementMcp]
backend = "mcp"
transport = "http"
url = "{MCP_HTTP_BASE}/mcp"

[telemetry]
otlp_endpoint = "{JAEGER_OTLP}"
service_name = "{svc_name}"
replay_log = "py-fullstack.jsonl"
""",
        encoding="utf-8",
    )

    blocked_id = f"BLK-PY-{run_id}"
    small_id = f"SM-PY-{run_id}"
    ent_id = f"ENT-PY-{run_id}"

    with AutoOrgLangGraphEngine.from_files(bundle_path, toml_path) as eng1:
        # Azurite Table KV (collision-free keys) + Blob Artifact + Postgres pgvector
        eng1.memory.seed_kv("OrderNotes", f"note/{run_id}", "py-table-ok")
        eng1.memory.seed_kv("OrderNotes", f"note_{run_id}", "py-distinct-key")
        assert len(eng1.memory.get_shared_backend("OrderNotes").read_all()) == 2

        eng1.memory.seed_canonical("OrderContracts", f"Python MSA {run_id}")
        eng1.memory.get_shared_backend("OrderContracts").propose("staged-py-clause", "legal-agent")
        assert eng1.memory.get_shared_backend("OrderContracts").curate_staged() == 1
        assert len(eng1.memory.get_shared_backend("OrderContracts").read_all()) == 2

        eng1.memory.seed_canonical("ComplianceKB", "annual SOC2 rotation checklist", "restricted sku export rules")
        hits = eng1.memory.get_shared_backend("ComplianceKB").query("restricted export", top_k=1)
        assert hits and "export" in hits[0]

        # 1. Blocked SKU via Dockerized stdio MCP -> Rejected
        eng1.submit_external(blocked_id, "Client", "OrderActor", "PlaceOrder", {"order_id": blocked_id, "sku": "RESTRICTED-SKU", "amount_usd": 50})

        # 2. Small standard order ($50) -> Dockerized stdio MCP + Dockerized HTTP MCP AutoSettle!
        eng1.submit_external(small_id, "Client", "OrderActor", "PlaceOrder", {"order_id": small_id, "sku": "PRO-SEAT", "amount_usd": 50})

        # 3. Enterprise order ($250) -> Dockerized stdio MCP -> pauses on Manager interrupt() in PostgresSaver!
        paused = eng1.submit_external(ent_id, "Client", "OrderActor", "PlaceOrder", {"order_id": ent_id, "sku": "ENT-CLUSTER", "amount_usd": 250})
        assert "__interrupt__" in paused

        by_corr = {o["correlation_id"]: o["payload"]["status"] for o in eng1.external_outputs}
        assert by_corr[blocked_id] == "Rejected"
        assert by_corr[small_id] == "AutoSettled"
        assert ent_id not in by_corr

    # Fresh engine resumes the PostgresSaver interrupt across process restart -> settles on Dockerized HTTP MCP!
    with AutoOrgLangGraphEngine.from_files(bundle_path, toml_path) as eng2:
        eng2.resume_approval(ent_id, {"approved": True, "principal": "mgr@acme.test", "reason": "Resumed after restart"})
        assert any(o["correlation_id"] == ent_id and o["payload"]["status"] == "ApprovedAndSettled" for o in eng2.external_outputs)
        assert eng2.memory.get_shared_backend("SettlementAudit").verify_hash_chain() is True

    # Verify Dockerized HTTP MCP server recorded small_id & ent_id, NEVER blocked_id!
    with urllib.request.urlopen(f"{MCP_HTTP_BASE}/state", timeout=5) as resp:
        mcp_state = json.loads(resp.read().decode("utf-8"))
    settled_ids = {s["order_id"] for s in mcp_state["settlements"]}
    assert blocked_id not in settled_ids
    assert small_id in settled_ids
    assert ent_id in settled_ids

    # Verify live Jaeger received W3C spans from Python!
    spans: set[str] = set()
    for _ in range(25):
        with urllib.request.urlopen(f"{JAEGER_API}/api/traces?service={svc_name}&limit=20", timeout=3) as resp:
            data = json.loads(resp.read().decode("utf-8"))
        for tr in data.get("data", []):
            for sp in tr.get("spans", []):
                spans.add(sp["operationName"])
        if {"org.turn", "org.human_gate", "org.outbox"}.issubset(spans):
            break
        time.sleep(0.25)
    assert {"org.turn", "org.human_gate", "org.outbox"}.issubset(spans), f"Missing spans: {spans}"

    # Cross-runtime deterministic replay: replay Python's JSONL trace via `.NET aorg replay` CLI!
    cli_dll = REPO_ROOT / "src" / "core" / "AutoOrg.Cli" / "bin" / "Debug" / "net10.0" / "aorg.dll"
    assert cli_dll.exists(), "Build AutoOrg.Cli first"
    proc = subprocess.run(
        ["dotnet", str(cli_dll), "replay", str(bundle_path), str(replay_path)],
        capture_output=True, text=True, check=False,
    )
    assert proc.returncode == 0, f"aorg replay failed: {proc.stdout}\n{proc.stderr}"
    assert "0 invariant violations" in proc.stdout
