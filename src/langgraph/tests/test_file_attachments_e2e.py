"""End-to-end tests for `.aorg` `File` attachments in Python LangGraph (`AutoOrgLangGraphEngine`, multimodal drivers, pinning, `create_file`)."""
from __future__ import annotations

import json
from pathlib import Path
from types import SimpleNamespace
from typing import Any

from autoorg_core.bundle import ProofPolicy, compute_contract_sha256
from autoorg_core.file_store import InMemoryFileStore, compute_sha256_hex
from autoorg.bedrock_drivers import translate_chat_messages as bedrock_translate
from autoorg.engine import AutoOrgLangGraphEngine
from autoorg.vertex_drivers import translate_chat_messages as vertex_translate


def _build_bundle() -> dict[str, Any]:
    ir = {
        "name": "PyDocDesk",
            "version": "1.0.0",
            "enums": [],
            "messages": [
                {
                    "name": "SubmitClaim",
                    "fields": [
                        {"name": "claim_id", "typeName": "Id"},
                        {"name": "invoice", "typeName": "File"},
                        {"name": "attachments", "typeName": "List<File>"},
                    ],
                },
                {
                    "name": "ClaimReviewed",
                    "fields": [
                        {"name": "claim_id", "typeName": "Id"},
                        {"name": "invoice_sha", "typeName": "Hash"},
                        {"name": "report", "typeName": "File"},
                        {"name": "forwarded", "typeName": "List<File>"},
                    ],
                },
            ],
            "tools": [
                {
                    "name": "StampTool",
                    "effect": "ReadOnly",
                    "ops": ["stamp"],
                    "opDecls": [
                        {
                            "name": "stamp",
                            "params": [{"name": "doc", "typeName": "File"}],
                            "returnType": "File",
                        }
                    ],
                }
            ],
            "externFunctions": [],
            "judges": [],
            "decisions": [],
            "memories": [],
            "memoryGroups": [],
            "roles": [{"name": "ComplianceLead", "slaDuration": "2h", "timeoutAction": "expire"}],
            "roleTasks": [],
            "policies": [],
            "actors": [
                {
                    "name": "IntakeActor",
                    "keyBy": {"name": "claim_id", "typeName": "Id"},
                    "memoryGroups": [],
                    "stateFields": [
                        {"name": "last_sha", "typeName": "Hash", "defaultValue": {"$type": "lit", "value": ""}},
                        {"name": "attachment_count", "typeName": "Int", "defaultValue": {"$type": "lit", "value": 0}},
                    ],
                    "handlers": [
                        {
                            "handlerKind": "message",
                            "msgType": "SubmitClaim",
                            "paramName": "req",
                            "allowedSources": ["External"],
                            "body": [
                                {
                                    "$type": "require",
                                    "condition": {
                                        "$type": "binary",
                                        "op": ">",
                                        "left": {"$type": "member", "target": {"$type": "member", "target": {"$type": "ident", "name": "req"}, "member": "invoice"}, "member": "size_bytes"},
                                        "right": {"$type": "lit", "value": 0},
                                    },
                                },
                                {
                                    "$type": "assign",
                                    "targetField": "last_sha",
                                    "value": {"$type": "member", "target": {"$type": "member", "target": {"$type": "ident", "name": "req"}, "member": "invoice"}, "member": "sha256"},
                                },
                                {
                                    "$type": "assign",
                                    "targetField": "attachment_count",
                                    "value": {"$type": "call", "funcName": "size", "args": [{"$type": "member", "target": {"$type": "ident", "name": "req"}, "member": "attachments"}]},
                                },
                                {
                                    "$type": "emit",
                                    "msgType": "SubmitClaim",
                                    "targets": ["ReviewerAgent"],
                                    "args": [
                                        {"$type": "member", "target": {"$type": "ident", "name": "req"}, "member": "claim_id"},
                                        {"$type": "member", "target": {"$type": "ident", "name": "req"}, "member": "invoice"},
                                        {"$type": "member", "target": {"$type": "ident", "name": "req"}, "member": "attachments"},
                                    ],
                                },
                            ],
                        }
                    ],
                }
            ],
            "agents": [
                {
                    "name": "ReviewerAgent",
                    "modelTier": "fast",
                    "maxTurns": 5,
                    "tools": [{"toolName": "StampTool", "allowedOps": ["stamp"]}],
                    "decisions": [],
                    "memoryGroups": [],
                    "privateMemories": [],
                    "receives": ["SubmitClaim"],
                    "emits": [{"msgType": "ClaimReviewed", "targets": ["External"]}],
                    "escalatesToRole": "ComplianceLead",
                    "directive": "Inspect attached invoice and emit ClaimReviewed.",
                }
            ],
        }
    return {
        "orgName": "PyDocDesk",
        "orgVersion": "1.0.0",
        "contractSha256": compute_contract_sha256(ir),
        "lawSha256": "1" * 64,
        "ir": ir,
    }


def test_multimodal_translation_bedrock_and_vertex():
    pdf = b"%PDF-1.4 sample"
    png = b"\x89PNG\r\n\x1a\n"
    msgs = [
        {
            "role": "user",
            "content": [
                {"type": "text", "text": "Review these"},
                {"type": "file_bytes", "media_type": "image/png", "filename": "pic.png", "bytes": png},
                {"type": "file_bytes", "media_type": "application/pdf", "filename": "my_inv.pdf", "bytes": pdf},
            ],
        }
    ]
    br = bedrock_translate(msgs)
    assert len(br) == 1
    assert br[0]["content"][0] == {"text": "Review these"}
    assert br[0]["content"][1] == {"image": {"format": "png", "source": {"bytes": png}}}
    assert br[0]["content"][2] == {"document": {"format": "pdf", "name": "my-inv", "source": {"bytes": pdf}}}

    vx = vertex_translate(msgs)
    assert len(vx) == 1
    assert vx[0]["parts"][0] == {"text": "Review these"}
    assert vx[0]["parts"][1] == {"inline_data": {"mime_type": "image/png", "data": png}}
    assert vx[0]["parts"][2] == {"inline_data": {"mime_type": "application/pdf", "data": pdf}}


def test_langgraph_engine_multimodal_pinning_tool_and_create_file_e2e(tmp_path: Path):
    bindings_file = tmp_path / "bindings.toml"
    bindings_file.write_text(
        '[foundry]\nendpoint = "http://127.0.0.1:9999/openai/v1"\napi_key = "fake"\n\n'
        '[models.tiers.fast]\nprovider = "foundry"\ndeployment = "fake-gpt"\nprotocol = "chat_completions"\n\n'
        '[files]\nbackend = "in_memory"\nmax_bytes = 1048576\nmax_model_bytes = 1048576\n',
        encoding="utf-8",
    )

    store = InMemoryFileStore()
    pdf_bytes = b"%PDF-1.4 Invoice #99"
    png_bytes = b"\x89PNG\r\n\x1a\nfake"
    csv_bytes = b"sku,qty\nbolt,4\n"

    invoice = store.put_bytes("PyDocDesk", pdf_bytes, "application/pdf", "invoice.pdf")
    receipt_img = store.put_bytes("PyDocDesk", png_bytes, "image/png", "receipt.png")
    lines_csv = store.put_bytes("PyDocDesk", csv_bytes, "text/csv", "lines.csv")
    foreign = store.put_bytes("PyDocDesk", b"other-tenant", "text/plain", "secret.txt")

    captured_requests: list[list[dict[str, Any]]] = []
    observed_tool_outputs: list[str] = []
    state = {"turn": 0, "report_id": None, "stamped_id": None}

    def _make_tc(cid: str, name: str, arguments: dict[str, Any]):
        return SimpleNamespace(
            id=cid,
            function=SimpleNamespace(name=name, arguments=json.dumps(arguments)),
        )

    class _FakeCompletions:
        def create(self, **kwargs):
            msgs = kwargs["messages"]
            captured_requests.append(msgs)
            if state["turn"] == 0:
                state["turn"] = 1
                msg = SimpleNamespace(
                    content="",
                    tool_calls=[
                        _make_tc("tc1", "create_file", {
                            "filename": "report.md",
                            "media_type": "text/markdown",
                            "content": "# PyReport\nAll checks passed.",
                        }),
                        _make_tc("tc2", "StampTool_stamp", {"doc": invoice.id}),
                        _make_tc("tc3", "emit_ClaimReviewed_to_External", {
                            "claim_id": "c99",
                            "invoice_sha": invoice.sha256,
                            "report": foreign.id,
                            "forwarded": [receipt_img.id],
                        }),
                    ],
                )
            elif state["turn"] == 1:
                state["turn"] = 2
                for m in msgs:
                    if m.get("role") == "tool":
                        observed_tool_outputs.append(str(m.get("content") or ""))
                        if m.get("tool_call_id") == "tc1":
                            state["report_id"] = json.loads(m["content"])["id"]
                        if m.get("tool_call_id") == "tc2":
                            state["stamped_id"] = json.loads(m["content"])["id"]
                msg = SimpleNamespace(
                    content="",
                    tool_calls=[
                        _make_tc("tc4", "emit_ClaimReviewed_to_External", {
                            "claim_id": "c99",
                            "invoice_sha": invoice.sha256,
                            "report": state["report_id"],
                            "forwarded": [receipt_img.id, state["stamped_id"]],
                        })
                    ],
                )
            else:
                msg = SimpleNamespace(content="Done.", tool_calls=None)
            return SimpleNamespace(
                choices=[SimpleNamespace(message=msg)],
                usage=SimpleNamespace(prompt_tokens=10, completion_tokens=5, total_tokens=15),
            )

    def _stamp_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]):
        assert op == "stamp"
        doc = args["doc"]
        loaded = store.read_bytes("PyDocDesk", doc["id"])
        assert loaded is not None
        return store.put_bytes("PyDocDesk", b"[STAMPED] " + loaded[1], "application/pdf", f"stamped-{doc['filename']}").to_dict()

    eng = AutoOrgLangGraphEngine(
        bundle=_build_bundle(),
        bindings_path=bindings_file,
        tools={"StampTool": _stamp_tool},
        proof_policy=ProofPolicy.UNSAFE_UNVERIFIED,
        file_store=store,
    )
    eng.openai_client = SimpleNamespace(chat=SimpleNamespace(completions=_FakeCompletions()))
    eng.agent_runner._client = eng.openai_client

    eng.submit_external(
        "corr-py-99",
        "External",
        "IntakeActor",
        "SubmitClaim",
        {
            "claim_id": "c99",
            "invoice": invoice.to_dict(),
            "attachments": [receipt_img.to_dict(), lines_csv.to_dict()],
        },
    )

    # 1. Actor metadata read worked
    st = eng.get_actor_state("IntakeActor", "c99")
    assert st["last_sha"] == invoice.sha256
    assert st["attachment_count"] == 2

    # 2. First OpenAI chat request carried multimodal parts (text with inlined CSV + image_url PNG + file PDF)
    first_user = next(m for m in captured_requests[0] if m.get("role") == "user")
    assert isinstance(first_user["content"], list)
    types = [p["type"] for p in first_user["content"]]
    assert "text" in types and "image_url" in types and "file" in types
    assert "bolt,4" in first_user["content"][0]["text"]

    # 3. Cross-correlation file handle was rejected by pinning
    assert any(foreign.id in o and "not available in correlation" in o for o in observed_tool_outputs)

    # 4. External output contains created report and stamped file with verifiable bytes
    outs = [o for o in eng.external_outputs if o["correlation_id"] == "corr-py-99"]
    assert len(outs) == 1
    pl = outs[0]["payload"]
    assert pl["invoice_sha"] == invoice.sha256
    assert pl["report"]["filename"] == "report.md"
    rep = store.read_bytes("PyDocDesk", pl["report"]["id"])
    assert rep is not None and rep[1] == b"# PyReport\nAll checks passed."
    assert len(pl["forwarded"]) == 2
    assert pl["forwarded"][1]["filename"] == "stamped-invoice.pdf"
    assert pl["forwarded"][1]["sha256"] == compute_sha256_hex(b"[STAMPED] " + pdf_bytes)
