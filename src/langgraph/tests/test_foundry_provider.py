import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from threading import Thread

import pytest

from autoorg import AutoOrgLangGraphEngine, ModelDrivers
from autoorg.foundry_drivers import FoundryModelDriver
from autoorg_core.bindings import ModelTierEntry, parse_bindings
from model_fakes import judge_bindings


@pytest.mark.parametrize("source", ["dotenv", "environment", "entra"])
def test_foundry_auth_over_http(tmp_path, monkeypatch, source):
    key = "foundry-loopback-key"
    monkeypatch.delenv("FOUNDRY_ENDPOINT", raising=False)
    monkeypatch.delenv("FOUNDRY_API_KEY", raising=False)
    monkeypatch.delenv("TEST_FOUNDRY_KEY", raising=False)
    if source == "dotenv":
        (tmp_path / ".env").write_text(f"TEST_FOUNDRY_KEY={key}\n", encoding="utf-8")
        monkeypatch.setenv("FOUNDRY_API_KEY", "lower-priority-key")
    elif source == "environment":
        monkeypatch.setenv("FOUNDRY_API_KEY", key)

    def token_provider():
        assert source == "entra", "Key authentication must not initialize Entra ID"
        return lambda: "test-entra-token"

    monkeypatch.setattr("autoorg.foundry_drivers.create_foundry_token_provider", token_provider)
    authenticated_paths = []

    class FoundryEndpoint(BaseHTTPRequestHandler):
        def do_POST(self):
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            native = self.path == "/providers/microsoft/v1/systemone"
            if source == "entra":
                expected = ("Bearer test-entra-token", None)
            else:
                expected = (None, key) if native else (f"Bearer {key}", None)
            if (self.headers.get("Authorization"), self.headers.get("api-key")) != expected:
                self.send_error(401)
                return
            authenticated_paths.append(self.path)
            if native:
                response = {"answers": {"prompt_injection": {"type": "noul", "noul": 0.02}}}
            elif self.path == "/openai/v1/embeddings":
                response = {"object": "list", "data": [{"index": 0, "object": "embedding", "embedding": [0.25, 0.75]}]}
            elif self.path == "/openai/v1/chat/completions":
                message = {"role": "assistant", "content": "Done."}
                finish_reason = "stop"
                if not any(m["role"] == "tool" for m in body["messages"]):
                    message["tool_calls"] = [{
                        "id": "call_1",
                        "type": "function",
                        "function": {
                            "name": "emit_DraftResolution_to_RefundGateActor",
                            "arguments": json.dumps({"ticket_id": "F-1", "reply": "Refunded $40.", "refund_usd": 40}),
                        },
                    }]
                    finish_reason = "tool_calls"
                response = {
                    "id": "chatcmpl_1", "object": "chat.completion", "created": 1, "model": body["model"],
                    "choices": [{"index": 0, "finish_reason": finish_reason, "message": message}],
                    "usage": {"prompt_tokens": 50, "completion_tokens": 5, "total_tokens": 55},
                }
            else:
                self.send_error(404)
                return
            payload = json.dumps(response).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

    with ThreadingHTTPServer(("127.0.0.1", 0), FoundryEndpoint) as server:
        endpoint = f"http://127.0.0.1:{server.server_port}"
        if source == "environment":
            monkeypatch.setenv("FOUNDRY_ENDPOINT", endpoint)
        elif source == "dotenv":
            monkeypatch.setenv("FOUNDRY_ENDPOINT", "https://other-resource.example")
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            bindings = tmp_path / "aorg.foundry.toml"
            bindings.write_text(
                f'[foundry]\nendpoint = "{endpoint}"\n'
                'api_key = "${TEST_FOUNDRY_KEY}"\n'
                '[models.tiers."support-llm"]\ndeployment = "test-chat"\n'
                '[judges.decision_tiers."fast-judge"]\ndeployment = "test-judge"\nmode = "native_decisions"\n',
                encoding="utf-8",
            )
            bundle = Path(__file__).parents[3] / "examples/SimpleSupportDesk/langgraph/desk.orgir.json"
            payouts = []
            with AutoOrgLangGraphEngine(
                json.loads(bundle.read_text(encoding="utf-8")),
                bindings,
                tools={"PaymentApi": lambda op, ctx, args: (payouts.append(args["amount_usd"]), "OK")[1]},
            ) as engine:
                engine.submit_external("F-1", "Customer", "RefundGateActor", "CustomerTicket",
                                       {"ticket_id": "F-1", "body": "Double charged $40"})
                assert payouts == [40]
                assert any(o["msg_type"] == "TicketResolved" for o in engine.external_outputs)
                embedding = engine.model_drivers.embed_factory("test-embed")("hello")
                assert embedding == [0.25, 0.75]
            assert authenticated_paths == [
                "/providers/microsoft/v1/systemone",
                "/openai/v1/chat/completions",
                "/openai/v1/chat/completions",
                "/openai/v1/embeddings",
            ]
        finally:
            server.shutdown()
            thread.join()


def test_deepagents_foundry_uses_bound_key(monkeypatch):
    import httpx

    from autoorg.deepagents_driver import build_deepagents_model

    langchain_openai = pytest.importorskip("langchain_openai")
    chat_openai = langchain_openai.ChatOpenAI
    monkeypatch.delenv("FOUNDRY_ENDPOINT", raising=False)
    monkeypatch.setenv("FOUNDRY_API_KEY", "lower-priority-key")

    def handle(request):
        assert request.url.path == "/openai/v1/chat/completions"
        assert request.headers["Authorization"] == "Bearer bound-test-key"
        return httpx.Response(200, json={
            "id": "chatcmpl_1", "object": "chat.completion", "created": 1, "model": "test-model",
            "choices": [{"index": 0, "finish_reason": "stop", "message": {"role": "assistant", "content": "OK"}}],
        })

    with httpx.Client(transport=httpx.MockTransport(handle)) as transport:
        monkeypatch.setattr(langchain_openai, "ChatOpenAI", lambda **kw: chat_openai(**kw, http_client=transport))
        model = build_deepagents_model(
            ModelTierEntry(provider="deepagents", deployment="test-model"),
            ModelDrivers([FoundryModelDriver(parse_bindings({"foundry": {"endpoint": "https://foundry.example", "api_key": "bound-test-key"}}))]),
        )
        assert model.invoke("hello").content == "OK"


def test_environment_key_requires_matching_https_endpoint(monkeypatch):
    from autoorg.foundry_drivers import resolve_foundry_connection

    monkeypatch.setenv("FOUNDRY_API_KEY", "test-key")
    monkeypatch.setenv("FOUNDRY_ENDPOINT", "https://resource.example")
    with pytest.raises(ValueError, match="only be used with"):
        resolve_foundry_connection(parse_bindings({"foundry": {"endpoint": "https://other-resource.example"}}))
    monkeypatch.delenv("FOUNDRY_ENDPOINT")
    with pytest.raises(ValueError, match="HTTPS endpoint"):
        resolve_foundry_connection(parse_bindings({"foundry": {"endpoint": "https://resource.example"}}))
    with pytest.raises(ValueError, match="HTTPS endpoint"):
        resolve_foundry_connection(parse_bindings({"foundry": {"endpoint": "http://resource.example", "api_key": "test-key"}}))


def test_native_judge_rejects_overriding_key_endpoint():
    from autoorg.foundry_drivers import FoundryJudgeDriver, create_foundry_openai_client

    endpoint = "https://resource.example"
    with create_foundry_openai_client(endpoint, "test-key") as client:
        judge = FoundryJudgeDriver(
            client, judge_bindings({"judge": {"deployment": "test", "mode": "native_decisions", "endpoint": "https://other.example"}}),
            foundry_endpoint=endpoint, api_key="test-key",
        )
        with pytest.raises(ValueError, match="cannot override"):
            judge.evaluate({"decisionTier": "judge", "questions": []}, [])


def test_foundry_native_decisions_error_returns_score_fallback_shape(monkeypatch):
    import httpx
    from autoorg.foundry_drivers import FoundryJudgeDriver, create_foundry_openai_client

    endpoint = "https://resource.example"
    judge_ir = {
        "decisionTier": "judge",
        "questions": [
            {"$type": "noul", "name": "risk", "prompt": "risk?"},
            {"$type": "choice", "name": "cat", "options": {"A": "a", "B": "b"}},
            {"$type": "score", "name": "sev", "levels": ["Low", "Med", "High"]},
        ],
    }

    def fake_post(*args, **kwargs):
        return httpx.Response(503, text="service unavailable")

    monkeypatch.setattr(httpx, "post", fake_post)
    with create_foundry_openai_client(endpoint, "test-key") as client:
        judge = FoundryJudgeDriver(
            client,
            judge_bindings({"judge": {"deployment": "test", "mode": "native_decisions"}}),
            foundry_endpoint=endpoint,
            api_key="test-key",
        )
        output, summary, *_ = judge.evaluate(judge_ir, ["evidence"])
        assert output["status"] == "Uncertain"
        assert output["risk"] == 0.5
        assert output["cat"] == {"value": "A", "confidence": 0.0}
        assert output["sev"] == {"score": 0.0, "confidence": 0.0}
        assert "NATIVE_ERR(503)" in summary
