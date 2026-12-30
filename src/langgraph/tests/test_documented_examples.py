from __future__ import annotations

import json
from pathlib import Path
import re
from types import SimpleNamespace
from unittest.mock import Mock, patch

from autoorg import AgentTurnResult, AutoOrgLangGraphEngine
import pytest


ROOT = Path(__file__).resolve().parents[3]


def python_snippet(path: str, containing: str) -> str:
    blocks = re.findall(r"```python\n(.*?)\n```", (ROOT / path).read_text(), re.DOTALL)
    return next(block for block in blocks if containing in block)


def test_testing_guide_approval_example_executes_offline(monkeypatch):
    monkeypatch.chdir(ROOT)
    code = python_snippet("docs/testing.md", "engine.resume_role_task")
    exec(compile(code, "docs/testing.md", "exec"), {})


def test_langgraph_guide_main_example_executes_offline(monkeypatch, tmp_path):
    monkeypatch.syspath_prepend(str(ROOT / "examples/SimpleSupportDesk/langgraph"))
    bundle = json.loads((ROOT / "examples/SimpleSupportDesk/langgraph/desk.orgir.json").read_text())
    bindings = tmp_path / "aorg.toml"
    bindings.write_text("")
    payouts = []

    def fake_from_files(*, bundle_path, bindings_path, tools, role_task_handler):
        engine = AutoOrgLangGraphEngine(
            bundle,
            bindings,
            tools=tools,
            role_task_handler=role_task_handler,
        )
        engine.judge_driver = SimpleNamespace(
            evaluate=lambda *args: ({"status": "Ok", "prompt_injection": 0.01}, "safe", 0),
        )
        engine.agent_runner = SimpleNamespace(
            run=lambda activation, **_: AgentTurnResult([{
                "envelope_id": f"draft-{activation.correlation_id}", "sender": activation.agent_name, "target": "RefundGateActor",
                "msg_type": "DraftResolution",
                "payload": {"ticket_id": activation.correlation_id, "reply": "Approved refund", "refund_usd": 250},
            }]),
        )
        return engine

    code = python_snippet("docs/langgraph-guide.md", "SimpleSupportDeskNames")
    scope = {
        "__file__": str(ROOT / "examples/SimpleSupportDesk/langgraph/app.py"),
        "payment_api_tool": lambda op, ctx, args: payouts.append((op, args)) or "OK",
    }
    with patch.object(AutoOrgLangGraphEngine, "from_files", side_effect=fake_from_files):
        exec(compile(code, "docs/langgraph-guide.md", "exec"), scope)

    assert payouts == [("issue_refund", {"ticket_id": "T-250", "amount_usd": 250})]
    outputs = scope["engine"].get_external_outputs("T-250")
    assert len(outputs) == 1
    assert outputs[0]["msg_type"] == "TicketResolved"


def test_fastapi_guide_owns_checkpointer_and_resumes_real_human_gate(tmp_path):
    TestClient = pytest.importorskip("fastapi.testclient").TestClient
    pytest.importorskip("langgraph.checkpoint.sqlite", reason="Durable FastAPI fixture requires the sqlite extra")
    bundle = json.loads((ROOT / "examples/SimpleSupportDesk/langgraph/desk.orgir.json").read_text())
    bindings = tmp_path / "aorg.toml"
    bindings.write_text('[checkpointer]\nbackend = "sqlite"\npath = "checkpoints.db"\n')
    payouts = []
    engine = AutoOrgLangGraphEngine(
        bundle, bindings,
        tools={"PaymentApi": lambda op, ctx, args: payouts.append(args) or "OK"},
    )
    engine.judge_driver = SimpleNamespace(
        evaluate=lambda *args: ({"status": "Ok", "prompt_injection": 0.01}, "safe", 0),
    )
    engine.agent_runner = SimpleNamespace(
        run=lambda activation, **_: AgentTurnResult([{
            "envelope_id": f"draft-{activation.correlation_id}", "sender": activation.agent_name, "target": "RefundGateActor",
            "msg_type": "DraftResolution",
            "payload": {"ticket_id": activation.correlation_id, "reply": "Escalating", "refund_usd": 250},
        }]),
    )
    close_checkpointer = Mock(wraps=engine._close_checkpointer)
    engine._close_checkpointer = close_checkpointer
    code = python_snippet("docs/langgraph-guide.md", "async def lifespan")
    scope = {"payment_api_tool": engine.tools["PaymentApi"]}
    with patch.object(AutoOrgLangGraphEngine, "from_files", return_value=engine):
        exec(compile(code, "docs/langgraph-guide.md", "exec"), scope)
        with TestClient(scope["app"]) as client:
            for ticket_id, approved in (("T-APPROVE", True), ("T-REJECT", False)):
                response = client.post("/api/tickets", params={"ticket_id": ticket_id, "body": "Refund $250"})
                assert response.status_code == 200
                assert response.json()["status"] == "awaiting_role_task"
                before = len(payouts)
                response = client.post(f"/api/role-tasks/{ticket_id}", params={
                    "approved": approved, "principal": "manager@example.com",
                })
                assert response.status_code == 200
                assert len(payouts) == before + int(approved)
            close_checkpointer.assert_not_called()
    close_checkpointer.assert_called_once()
