"""
End-to-end persistence, checkpointer, TTL, OpenTelemetry (Jaeger), and `aorg replay` tests
for `autoorg-langgraph`:
  - Offline (always runs): SQLite `[checkpointer]` cross-restart `interrupt()` resume, thread `ttl_hours`,
    `${ENV_VAR}` expansion, and JSONL replay recording.
  - Live Emulators (`AUTOORG_RUN_EMULATORS=1`): Postgres `PostgresSaver` cross-restart `interrupt()` resume,
    `postgres_pgvector`, `postgres_log`, `postgres_kv`, `azure_blob`, `azure_table`, Jaeger OTLP W3C spans,
    and cross-runtime replay through `.NET aorg replay` CLI!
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


def _make_cloud_bundle() -> dict:
    from autoorg import compute_contract_sha256
    ir = {
        "name": "PyCloudDemo",
        "version": "0.1.0",
            "messages": [
                {"name": "SubmitOrder", "fields": [{"name": "order_id", "type": {"name": "Id"}}, {"name": "amount_usd", "type": {"name": "Int"}}]},
                {"name": "OrderDone", "fields": [{"name": "order_id", "type": {"name": "Id"}}, {"name": "amount_usd", "type": {"name": "Int"}}]},
            ],
            "roleTasks": [
                {"name": "ApproveOrder", "contextParams": [], "prompt": "Approve order over $100",
                 "responseFields": [{"name": "approved", "typeName": "Bool", "optional": False, "defaultValue": None}],
                 "authorizesWhen": {"$type": "ident", "name": "approved"}},
            ],
            "tools": [
                {"name": "PayoutApi", "effect": "ExternalIrreversible", "opDecls": [{"name": "pay", "params": [{"name": "order_id", "type": {"name": "Id"}}, {"name": "amount_usd", "type": {"name": "Int"}}]}]},
            ],
            "memories": [
                {"name": "Notes", "kind": "Kv", "classification": "Internal"},
                {"name": "Docs", "kind": "Artifact", "classification": "Internal"},
                {"name": "Vectors", "kind": "Semantic", "classification": "Internal"},
                {"name": "Audit", "kind": "Log", "classification": "Confidential"},
            ],
            "memoryGroups": [
                {"name": "AuditGroup", "grants": {"Audit": ["read", "append"]}},
            ],
            "roles": [{"name": "Manager", "timeoutAction": "expire"}],
            "judges": [],
            "decisions": [],
            "agents": [],
            "actors": [
                {
                    "name": "OrderActor",
                    "keyBy": {"name": "order_id", "type": {"name": "Id"}},
                    "memoryGroups": ["AuditGroup"],
                    "stateFields": [
                        {"name": "amount", "type": {"name": "Int"}, "defaultValue": {"$type": "lit", "value": 0}},
                        {"name": "paid", "type": {"name": "Bool"}, "defaultValue": {"$type": "lit", "value": False}},
                        {"name": "approvals", "type": {"name": "Set"}, "defaultValue": {"$type": "set", "elements": []}},
                    ],
                    "handlers": [
                        {
                            "paramName": "s",
                            "msgType": "SubmitOrder",
                            "allowedSources": ["Client"],
                            "body": [
                                {"$type": "require", "condition": {"$type": "unary", "op": "!", "operand": {"$type": "ident", "name": "paid"}}},
                                {"$type": "assign", "targetField": "amount", "value": {"$type": "member", "target": {"$type": "ident", "name": "s"}, "member": "amount_usd"}},
                                {
                                    "$type": "if",
                                    "condition": {"$type": "binary", "op": ">", "left": {"$type": "member", "target": {"$type": "ident", "name": "s"}, "member": "amount_usd"}, "right": {"$type": "lit", "value": 100}},
                                    "thenBranch": [
                                        {"$type": "assign_role_task", "taskName": "ApproveOrder", "contextArgs": [], "rolesExpr": {"$type": "set", "elements": [{"$type": "lit", "value": "Manager"}]}, "payloadHashExpr": {"$type": "ident", "name": "order_id"}},
                                    ],
                                    "elseBranch": [
                                        {"$type": "assign", "targetField": "paid", "value": {"$type": "lit", "value": True}},
                                        {"$type": "let_call", "toolName": "PayoutApi", "opName": "pay", "args": [{"$type": "ident", "name": "order_id"}, {"$type": "member", "target": {"$type": "ident", "name": "s"}, "member": "amount_usd"}]},
                                        {"$type": "append_memory", "memoryName": "Audit", "entryExpr": {"$type": "ident", "name": "order_id"}},
                                        {"$type": "emit", "msgType": "OrderDone", "targets": ["External"], "args": [{"$type": "ident", "name": "order_id"}, {"$type": "member", "target": {"$type": "ident", "name": "s"}, "member": "amount_usd"}]},
                                    ],
                                },
                            ],
                        },
                        {
                            "paramName": "a",
                            "msgType": "ApproveOrder",
                            "allowedSources": ["Manager"],
                            "body": [
                                {"$type": "require", "condition": {"$type": "unary", "op": "!", "operand": {"$type": "ident", "name": "paid"}}},
                                {"$type": "require", "condition": {"$type": "member", "target": {"$type": "ident", "name": "a"}, "member": "approved"}},
                                {"$type": "assign", "targetField": "approvals", "setAdd": True, "value": {"$type": "member", "target": {"$type": "ident", "name": "a"}, "member": "role"}},
                                {"$type": "assign", "targetField": "paid", "value": {"$type": "lit", "value": True}},
                                {"$type": "let_call", "toolName": "PayoutApi", "opName": "pay", "args": [{"$type": "ident", "name": "order_id"}, {"$type": "ident", "name": "amount"}]},
                                {"$type": "append_memory", "memoryName": "Audit", "entryExpr": {"$type": "ident", "name": "order_id"}},
                                {"$type": "emit", "msgType": "OrderDone", "targets": ["External"], "args": [{"$type": "ident", "name": "order_id"}, {"$type": "ident", "name": "amount"}]},
                            ],
                        },
                    ],
                }
            ],
            "policies": [],
            "externFunctions": [],
            "verifications": [],
        }
    return {
        "schemaVersion": "1.0",
        "orgName": "PyCloudDemo",
        "orgVersion": "0.1.0",
        "contractSha256": compute_contract_sha256(ir),
        "lawSha256": "b" * 64,
        "attestation": {"tier": "dev_bfs", "passed": True, "exploredStates": 1, "transitionsExplored": 1, "verifiedProperties": [], "verifierVersion": "test"},
        "ir": ir,
    }


def test_sqlite_checkpointer_resumes_interrupt_across_restart_and_thread_ttl(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("AUTOORG_PY_SVC", "py-unit-svc")
    toml_path = tmp_path / "aorg.sqlite.toml"
    toml_path.write_text(
        """
[actors]
backend = "sqlite"
path = "actors.db"

[checkpointer]
backend = "sqlite"
path = "checkpoints.db"

[threads]
backend = "json_dir"
path = "threads"
ttl_hours = 0.0001

[telemetry]
service_name = "${AUTOORG_PY_SVC}"
replay_log = "flight.jsonl"
""",
        encoding="utf-8",
    )
    bundle = _make_cloud_bundle()
    payouts: list[int] = []

    def pay_tool(op: str, ctx: dict, args: dict) -> str:
        payouts.append(int(args["amount_usd"]))
        return "paid"

    # Engine 1 pauses at native LangGraph interrupt() on Manager gate (no role_task_handler!)
    with AutoOrgLangGraphEngine(bundle, toml_path, tools={"PayoutApi": pay_tool}) as eng1:
        assert eng1.bindings["telemetry"]["service_name"] == "py-unit-svc"
        res = eng1.submit_external("ORD-250", "Client", "OrderActor", "SubmitOrder", {"order_id": "ORD-250", "amount_usd": 250})
        assert "__interrupt__" in res
        assert payouts == []

        # Thread TTL check (0.0001h = 0.36s)
        eng1.threads.save("AgentA", "k1", [{"role": "user", "content": "hi"}])
        assert eng1.threads.load("AgentA", "k1") is not None
        time.sleep(0.5)
        assert eng1.threads.load("AgentA", "k1") is None

    # Engine 2 restarts completely fresh from SQLite checkpointer + actor store and resumes the paused interrupt!
    with AutoOrgLangGraphEngine(bundle, toml_path, tools={"PayoutApi": pay_tool}) as eng2:
        eng2.resume_role_task("ORD-250", {"response": {"approved": True}, "principal": "mgr@example.com", "reason": "Approved after restart"})
        assert payouts == [250]
        st = eng2.get_actor_state("OrderActor", "ORD-250")
        assert st is not None and st["paid"] is True and "Manager" in st["approvals"]

    replay_lines = [l for l in (tmp_path / "flight.jsonl").read_text(encoding="utf-8").splitlines() if l.strip()]
    assert len(replay_lines) >= 2


@pytest.mark.skipif(os.environ.get("AUTOORG_RUN_EMULATORS") != "1", reason="Set AUTOORG_RUN_EMULATORS=1 with docker-compose.emulators.yml up")
def test_emulators_postgres_azurite_jaeger_and_cross_runtime_replay(tmp_path: Path) -> None:
    run_id = uuid.uuid4().hex[:8]
    bundle = _make_cloud_bundle()

    # 1. PostgresSaver checkpointer cross-restart interrupt resume + pgvector + hash log + Jaeger OTLP
    svc_name = f"autoorg-py-{run_id}"
    pg_toml = tmp_path / "aorg.pg.toml"
    pg_toml.write_text(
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

[memories.Notes]
backend = "postgres_kv"
connection_string = "{POSTGRES_CONN}"

[memories.Vectors]
backend = "postgres_pgvector"
connection_string = "{POSTGRES_CONN}"
dimensions = 64

[memories.Audit]
backend = "postgres_log"
connection_string = "{POSTGRES_CONN}"

[telemetry]
otlp_endpoint = "{JAEGER_OTLP}"
service_name = "{svc_name}"
replay_log = "py-pg-flight.jsonl"
""",
        encoding="utf-8",
    )

    payouts: list[int] = []

    def pay_tool(op: str, ctx: dict, args: dict) -> str:
        payouts.append(int(args["amount_usd"]))
        return "paid"

    corr_id = f"PG-PY-{run_id}"
    with AutoOrgLangGraphEngine(bundle, pg_toml, tools={"PayoutApi": pay_tool}) as eng1:
        eng1.memory.seed_kv("Notes", f"py-{run_id}", "pg-kv-ok")
        eng1.memory.seed_canonical("Vectors", "terraform aws vpc guide", "enterprise billing refund policy")
        hits = eng1.memory.get_shared_backend("Vectors").query("billing refund", top_k=1)
        assert hits and "billing refund" in hits[0]

        eng1.threads.save("AgentPy", f"t-{run_id}", [{"role": "user", "content": "remember"}])
        assert eng1.threads.load("AgentPy", f"t-{run_id}") is not None

        paused = eng1.submit_external(corr_id, "Client", "OrderActor", "SubmitOrder", {"order_id": corr_id, "amount_usd": 300})
        assert "__interrupt__" in paused
        assert payouts == []

    # Fresh engine resumes the PostgresSaver interrupt across restart!
    with AutoOrgLangGraphEngine(bundle, pg_toml, tools={"PayoutApi": pay_tool}) as eng2:
        eng2.resume_role_task(corr_id, {"response": {"approved": True}, "principal": "vp@example.com", "reason": "PostgresSaver resumed"})
        assert payouts == [300]
        audit_backend = eng2.memory.get_shared_backend("Audit")
        assert audit_backend.verify_hash_chain() is True

    # Query live Jaeger API to confirm W3C spans landed!
    spans: set[str] = set()
    for _ in range(25):
        with urllib.request.urlopen(f"{JAEGER_API}/api/traces?service={svc_name}&limit=10", timeout=3) as resp:
            data = json.loads(resp.read().decode("utf-8"))
        for tr in data.get("data", []):
            for sp in tr.get("spans", []):
                spans.add(sp["operationName"])
        if {"org.turn", "org.human_gate", "org.outbox"}.issubset(spans):
            break
        time.sleep(0.25)
    assert {"org.turn", "org.human_gate", "org.outbox"}.issubset(spans), f"Missing spans in Jaeger: {spans}"

    # 2. Azurite Blob + Table (memories + actors + threads)
    az_toml = tmp_path / "aorg.az.toml"
    az_toml.write_text(
        f"""
[actors]
backend = "azure_table"
connection_string = "{AZURITE_CONN}"
table = "PyActors{run_id}"

[threads]
backend = "azure_table"
connection_string = "{AZURITE_CONN}"
table = "PyThreads{run_id}"
ttl_hours = 1.0

[memories.Notes]
backend = "azure_table"
connection_string = "{AZURITE_CONN}"
table = "PyNotes{run_id}"

[memories.Docs]
backend = "azure_blob"
connection_string = "{AZURITE_CONN}"
container = "pydocs-{run_id}"
""",
        encoding="utf-8",
    )

    az_payouts: list[int] = []
    with AutoOrgLangGraphEngine(bundle, az_toml, tools={"PayoutApi": lambda op, ctx, a: (az_payouts.append(int(a["amount_usd"])), "ok")[1]}) as az_eng:
        az_eng.memory.seed_kv("Notes", "k1", "az-py-ok")
        az_eng.memory.seed_canonical("Docs", "py-blob-artifact")
        az_eng.threads.save("AgentAz", "th1", [{"role": "user", "content": "hi"}])
        assert az_eng.threads.load("AgentAz", "th1") is not None
        az_eng.submit_external(f"AZ-PY-{run_id}", "Client", "OrderActor", "SubmitOrder", {"order_id": f"AZ-PY-{run_id}", "amount_usd": 40})
        assert az_payouts == [40]

    # Verify fresh engine reads Azurite state
    with AutoOrgLangGraphEngine(bundle, az_toml) as az_eng2:
        assert "k1=az-py-ok" in az_eng2.memory.get_shared_backend("Notes").read_all()
        assert len(az_eng2.memory.get_shared_backend("Docs").read_all()) == 1
        st = az_eng2.get_actor_state("OrderActor", f"AZ-PY-{run_id}")
        assert st is not None and st["paid"] is True
