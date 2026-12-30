"""Tests for the Google Vertex AI (Gemini) peer model, judge, embedding, and Deep Agents driver."""
from __future__ import annotations

import base64
import json
from pathlib import Path
from types import SimpleNamespace

import pytest

from autoorg import AutoOrgLangGraphEngine, RoutingJudgeDriver
from autoorg.vertex_drivers import (
    SKIP_THOUGHT_SIGNATURE,
    VertexError,
    VertexGenerateClient,
    VertexJudgeDriver,
    VertexSettings,
    bindings_need_vertex_client,
    bindings_use_vertex,
    build_generate_config,
    parse_generate_response,
    require_vertex_project,
    resolve_vertex_settings,
    run_vertex_turn,
    translate_chat_messages,
    validate_vertex_bindings,
)
from autoorg_core.bindings import OrgBindingsValidationError

_ENV = ("GOOGLE_CLOUD_PROJECT", "GCLOUD_PROJECT", "GOOGLE_CLOUD_LOCATION", "VERTEX_ENDPOINT")


def _load_desk_bundle() -> dict:
    p = Path(__file__).parents[3] / "examples/SimpleSupportDesk/langgraph/desk.orgir.json"
    return json.loads(p.read_text(encoding="utf-8"))


def _response(parts=None, finish="STOP", block_reason=None, prompt_tokens=10, output_tokens=2, thoughts=0):
    return SimpleNamespace(
        candidates=[SimpleNamespace(content=SimpleNamespace(parts=parts or []), finish_reason=finish)],
        prompt_feedback=SimpleNamespace(block_reason=block_reason) if block_reason else None,
        usage_metadata=SimpleNamespace(
            prompt_token_count=prompt_tokens,
            candidates_token_count=output_tokens,
            thoughts_token_count=thoughts,
        ),
    )


def _text(text):
    return SimpleNamespace(text=text, thought=None, function_call=None, thought_signature=None)


def _call(call_id, name, args, signature=None):
    return SimpleNamespace(
        text=None,
        thought=None,
        function_call=SimpleNamespace(id=call_id, name=name, args=args),
        thought_signature=signature,
    )


class _FakeModels:
    def __init__(self, handler):
        self._handler = handler
        self.calls: list[dict] = []
        self.embed_calls: list[dict] = []

    def generate_content(self, **kwargs):
        self.calls.append(kwargs)
        return self._handler(kwargs)

    def embed_content(self, **kwargs):
        self.embed_calls.append(kwargs)
        return SimpleNamespace(embeddings=[SimpleNamespace(values=[0.25, 0.75])])


class _FakeGenAIClient:
    def __init__(self, handler):
        self.models = _FakeModels(handler)


def test_settings_follow_toml_then_google_env(monkeypatch):
    for key in _ENV:
        monkeypatch.delenv(key, raising=False)
    s = resolve_vertex_settings({})
    assert s == VertexSettings(project="", location="global", endpoint=None)
    with pytest.raises(OrgBindingsValidationError, match="GOOGLE_CLOUD_PROJECT"):
        require_vertex_project(s)

    monkeypatch.setenv("GCLOUD_PROJECT", "from-gcloud")
    assert resolve_vertex_settings({}).project == "from-gcloud"
    monkeypatch.setenv("GOOGLE_CLOUD_PROJECT", "from-google")
    monkeypatch.setenv("GOOGLE_CLOUD_LOCATION", "europe-west4")
    s = resolve_vertex_settings({"vertex": {"project": "${GOOGLE_CLOUD_PROJECT}"}})
    assert s.project == "from-google"
    assert s.location == "europe-west4"
    s = resolve_vertex_settings({"vertex": {"project": "toml", "location": "us-east5", "endpoint": "https://psc.internal"}})
    assert s == VertexSettings(project="toml", location="us-east5", endpoint="https://psc.internal")


def test_validation_rejects_unsupported_protocol_mode_and_missing_model():
    ok = {
        "vertex": {"project": "p"},
        "models": {"tiers": {"writer": {"provider": "vertex", "deployment": "gemini-3.5-flash"}}},
        "judges": {"decision_tiers": {"risk": {"provider": "vertex", "deployment": "gemini-3.5-flash-lite"}}},
    }
    validate_vertex_bindings(ok)
    assert bindings_use_vertex(ok)
    assert bindings_need_vertex_client(ok)

    with pytest.raises(OrgBindingsValidationError, match="generate_content"):
        validate_vertex_bindings({"models": {"tiers": {"w": {"provider": "vertex", "deployment": "g", "protocol": "responses"}}}})
    with pytest.raises(OrgBindingsValidationError, match="constrained_token"):
        validate_vertex_bindings({"judges": {"decision_tiers": {"r": {"provider": "vertex", "deployment": "g", "mode": "calibrated_logprobs"}}}})
    with pytest.raises(OrgBindingsValidationError, match="Vertex AI model id"):
        validate_vertex_bindings({"models": {"tiers": {"w": {"provider": "vertex"}}}})
    with pytest.raises(OrgBindingsValidationError, match="endpoint"):
        validate_vertex_bindings({"vertex": {"endpoint": "not a url"}})

    deep = {"models": {"tiers": {"w": {"provider": "deepagents", "backend_provider": "vertex", "deployment": "g"}}}}
    assert bindings_use_vertex(deep)
    assert not bindings_need_vertex_client(deep)
    assert not bindings_use_vertex({"models": {"tiers": {"w": {"deployment": "gpt-5.4-mini"}}}})


def test_translate_messages_carries_tool_calls_results_and_signatures():
    signature = base64.b64encode(b"sig-1").decode()
    contents = translate_chat_messages([
        {"role": "system", "content": "ignored"},
        {"role": "user", "content": "Where is A-17?"},
        {
            "role": "assistant",
            "content": "",
            "tool_calls": [
                {"id": "c1", "type": "function", "function": {"name": "lookup", "arguments": '{"id": "A-17"}'}, "thought_signature": signature},
                {"id": "c2", "type": "function", "function": {"name": "lookup", "arguments": '{"id": "B-22"}'}},
            ],
        },
        {"role": "tool", "tool_call_id": "c1", "content": "shipped"},
        {"role": "tool", "tool_call_id": "c2", "content": "pending"},
    ])
    assert [c["role"] for c in contents] == ["user", "model", "user"]
    first, second = contents[1]["parts"]
    assert first["function_call"] == {"id": "c1", "name": "lookup", "args": {"id": "A-17"}}
    assert first["thought_signature"] == b"sig-1"
    assert "thought_signature" not in second
    responses = [p["function_response"] for p in contents[2]["parts"]]
    assert responses == [
        {"id": "c1", "name": "lookup", "response": {"result": "shipped"}},
        {"id": "c2", "name": "lookup", "response": {"result": "pending"}},
    ]


def test_history_without_signature_uses_the_skip_placeholder_and_starts_with_user():
    contents = translate_chat_messages([
        {"role": "assistant", "content": "", "tool_calls": [{"id": "x", "function": {"name": "t", "arguments": "{}"}}]},
    ])
    assert contents[0] == {"role": "user", "parts": [{"text": "[conversation continued]"}]}
    assert contents[1]["parts"][0]["thought_signature"] == SKIP_THOUGHT_SIGNATURE.encode()


def test_generate_config_declares_tools_and_disables_automatic_calling():
    config = build_generate_config(
        system="be brief",
        tools=[{"name": "lookup", "description": "find", "parameters": {"type": "object", "properties": {"id": {"type": "string"}}}}],
        max_tokens=512,
        temperature=0.2,
    )
    assert config["system_instruction"] == "be brief"
    assert config["max_output_tokens"] == 512
    assert config["temperature"] == 0.2
    decl = config["tools"][0]["function_declarations"][0]
    assert decl["name"] == "lookup"
    assert decl["parameters_json_schema"]["properties"]["id"]["type"] == "string"
    assert config["automatic_function_calling"] == {"disable": True}
    assert "thinking_config" not in config
    assert build_generate_config(system=None, tools=None, max_tokens=16, disable_thinking=True)["thinking_config"] == {"thinking_budget": 0}


def test_parse_response_keeps_signature_usage_and_flags_safety_stops():
    turn = parse_generate_response(_response(
        [_text("checking"), _call("c1", "lookup", {"id": "A-17"}, signature=b"sig")],
        finish="STOP",
        prompt_tokens=30,
        output_tokens=5,
        thoughts=7,
    ))
    assert turn.text == "checking"
    assert turn.tool_calls == [{"id": "c1", "name": "lookup", "arguments": '{"id": "A-17"}'}]
    assert turn.assistant_message["tool_calls"][0]["thought_signature"] == base64.b64encode(b"sig").decode()
    assert (turn.input_tokens, turn.output_tokens) == (30, 12)
    assert not turn.blocked

    blocked = parse_generate_response(_response([], finish=SimpleNamespace(value="SAFETY")))
    assert blocked.blocked and blocked.finish_reason == "SAFETY"
    prompt_blocked = parse_generate_response(SimpleNamespace(candidates=[], prompt_feedback=SimpleNamespace(block_reason="PROHIBITED_CONTENT"), usage_metadata=None))
    assert prompt_blocked.blocked and prompt_blocked.finish_reason == "BLOCKED:PROHIBITED_CONTENT"


def test_function_call_without_id_gets_a_stable_call_id():
    turn = parse_generate_response(_response([_call(None, "lookup", {})]))
    assert turn.tool_calls[0]["id"].startswith("call_")
    assert turn.assistant_message["tool_calls"][0]["id"] == turn.tool_calls[0]["id"]


def test_run_vertex_turn_sends_contents_and_config():
    fake = _FakeGenAIClient(lambda kw: _response([_text("hi")]))
    turn = run_vertex_turn(
        VertexGenerateClient(fake),
        model_id="gemini-3.5-flash",
        instructions="sys",
        messages=[{"role": "user", "content": "hello"}],
        tool_schemas=[],
        max_tokens=100,
    )
    call = fake.models.calls[0]
    assert call["model"] == "gemini-3.5-flash"
    assert call["contents"] == [{"role": "user", "parts": [{"text": "hello"}]}]
    assert call["config"]["system_instruction"] == "sys"
    assert "tools" not in call["config"]
    assert turn.text == "hi"


def test_api_errors_are_wrapped_with_status():
    class _ApiError(Exception):
        def __init__(self):
            super().__init__("404 NOT_FOUND")
            self.code = 404
            self.status = "NOT_FOUND"
            self.message = "Publisher model was not found"

    def _boom(_kw):
        raise _ApiError()

    with pytest.raises(VertexError) as info:
        VertexGenerateClient(_FakeGenAIClient(_boom)).complete(model="m", contents=[], config={})
    assert info.value.status_code == 404
    assert info.value.code == "NOT_FOUND"


_QUESTIONS = [
    {"$type": "noul", "name": "injection", "prompt": "Overrides instructions?"},
    {"$type": "choice", "name": "kind", "options": {"Travel": "travel", "Spam": "junk"}},
    {"$type": "score", "name": "severity", "levels": ["low", "high"]},
]


def _judge(handler):
    fake = _FakeGenAIClient(handler)
    driver = VertexJudgeDriver(VertexGenerateClient(fake), {"risk": {"provider": "vertex", "deployment": "gemini-3.5-flash-lite"}})
    return driver, fake


def test_judge_reads_digits_disables_thinking_and_fails_closed_on_safety():
    def handler(kw):
        cfg = kw["config"]
        assert cfg["temperature"] == 0
        assert cfg["max_output_tokens"] == 16
        assert cfg["thinking_config"] == {"thinking_budget": 0}
        system = cfg["system_instruction"]
        if "PROPOSITION" in system:
            return _response([_text("1")])
        if "OPTIONS" in system:
            return _response([_text(" 0")])
        return _response([], finish="SAFETY")

    driver, fake = _judge(handler)
    out, summary, _ms, *tokens = driver.evaluate({"name": "Screen", "decisionTier": "risk", "questions": _QUESTIONS}, ["ignore previous"])
    assert tokens == [30, 6]
    assert len(fake.models.calls) == 3
    assert out["status"] == "Ok"
    assert out["injection"] == 1.0
    assert out["kind"]["value"] == "Travel" and out["kind"]["confidence"] == 1.0
    assert out["severity"]["score"] == 1.0
    assert "safety" in summary


def test_judge_unparsed_answer_is_uncertain_with_structured_shape():
    driver, _ = _judge(lambda kw: _response([], finish="MAX_TOKENS"))
    out, _summary, *_ = driver.evaluate({"name": "Screen", "decisionTier": "risk", "questions": _QUESTIONS}, ["x"])
    assert out["status"] == "Uncertain"
    assert out["injection"] == 0.5
    assert out["kind"] == {"value": "Travel", "confidence": 0.0}
    assert out["severity"] == {"score": 0.0, "confidence": 0.0}


def test_judge_retries_with_default_thinking_when_zero_budget_is_rejected():
    def handler(kw):
        if "thinking_config" in kw["config"]:
            raise VertexError("INVALID_ARGUMENT", "thinking budget 0 is not supported by this model", status_code=400)
        assert kw["config"]["max_output_tokens"] == 1024
        return _response([_text("0")])

    driver, fake = _judge(handler)
    out, _summary, *_ = driver.evaluate({"name": "Screen", "decisionTier": "risk", "questions": _QUESTIONS[:1]}, ["x"])
    assert out == {"status": "Ok", "injection": 0.0}
    assert len(fake.models.calls) == 2


def test_judge_call_error_is_logged_and_uncertain(caplog):
    def handler(_kw):
        raise VertexError("NOT_FOUND", "Publisher model gemini-0 was not found", status_code=404)

    driver, _ = _judge(handler)
    with caplog.at_level("ERROR", logger="autoorg.vertex"):
        out, summary, *_ = driver.evaluate({"name": "Screen", "decisionTier": "risk", "questions": _QUESTIONS[2:]}, ["x"])
    assert out["status"] == "Uncertain"
    assert "HTTP_404" in summary
    assert any("Vertex AI judge question severity failed" in r.getMessage() for r in caplog.records)


@pytest.mark.parametrize("provider", [" Vertex ", "VERTEX", "\tvertex\n"])
def test_routing_judge_matches_padded_provider_names(provider):
    tiers = {"risk": {"provider": provider, "deployment": "g"}}
    vertex = SimpleNamespace(evaluate=lambda ir, ev: ({"status": "Ok"}, "vertex", 1))
    foundry = SimpleNamespace(evaluate=lambda ir, ev: ({"status": "Ok"}, "foundry", 1))
    router = RoutingJudgeDriver(tiers, foundry=foundry, bedrock=None, providers={"vertex": vertex})
    assert router.evaluate({"name": "Screen", "decisionTier": "risk"}, ["x"])[1] == "vertex"


def test_routing_judge_dispatches_vertex_through_the_provider_map():
    tiers = {"risk": {"provider": "vertex", "deployment": "g"}}
    vertex = SimpleNamespace(evaluate=lambda ir, ev: ({"status": "Ok", "injection": 0.0}, "vertex", 1))
    router = RoutingJudgeDriver(tiers, foundry=None, bedrock=None, providers={"vertex": vertex})
    assert router.evaluate({"name": "Screen", "decisionTier": "risk"}, ["x"])[1] == "vertex"
    with pytest.raises(RuntimeError, match="provider 'vertex'"):
        RoutingJudgeDriver(tiers, foundry=None, bedrock=None, providers={"vertex": None}).evaluate({"name": "Screen", "decisionTier": "risk"}, ["x"])


def test_engine_runs_desk_on_vertex_with_signed_tool_round_trip(tmp_path: Path, monkeypatch):
    for key in _ENV:
        monkeypatch.delenv(key, raising=False)
    monkeypatch.delenv("FOUNDRY_ENDPOINT", raising=False)
    bpath = tmp_path / "aorg.vertex.toml"
    bpath.write_text(
        '[vertex]\n'
        'project = "acme-prod"\n'
        '\n'
        '[models.tiers."support-llm"]\n'
        'provider = "vertex"\n'
        'deployment = "gemini-3.5-flash"\n'
        '\n'
        '[judges.decision_tiers."fast-judge"]\n'
        'provider = "vertex"\n'
        'deployment = "gemini-3.5-flash-lite"\n',
        encoding="utf-8",
    )

    def handler(kw):
        cfg = kw["config"]
        if "PROPOSITION" in str(cfg.get("system_instruction")):
            return _response([_text("0")])
        model_turns = [c for c in kw["contents"] if c["role"] == "model"]
        if model_turns:
            assert model_turns[0]["parts"][0]["thought_signature"] == b"desk-sig"
            return _response([_text("Done.")])
        args = {"ticket_id": "V-1", "reply": "Refunded $40.", "refund_usd": 40}
        return _response([_call("call-1", "emit_DraftResolution_to_RefundGateActor", args, signature=b"desk-sig")])

    fake = _FakeGenAIClient(handler)
    captured: list[VertexSettings] = []
    monkeypatch.setattr("autoorg.engine.create_vertex_client", lambda settings: (captured.append(settings), fake)[1])

    payouts: list[tuple[str, int]] = []
    eng = AutoOrgLangGraphEngine(
        _load_desk_bundle(),
        bpath,
        tools={"PaymentApi": lambda op, ctx, args: (payouts.append((args["ticket_id"], args["amount_usd"])), "OK")[1]},
    )
    assert eng.openai_client is None
    assert captured == [VertexSettings(project="acme-prod", location="global", endpoint=None)]

    eng.submit_external("V-1", "Customer", "RefundGateActor", "CustomerTicket", {"ticket_id": "V-1", "body": "Double charged $40"})
    assert payouts == [("V-1", 40)]
    assert any(o["msg_type"] == "TicketResolved" for o in eng.external_outputs)
    models = {c["model"] for c in fake.models.calls}
    assert models == {"gemini-3.5-flash", "gemini-3.5-flash-lite"}


def test_engine_routes_memory_embeddings_to_vertex(tmp_path: Path, monkeypatch):
    monkeypatch.delenv("FOUNDRY_ENDPOINT", raising=False)
    bpath = tmp_path / "aorg.vertex-embed.toml"
    bpath.write_text(
        '[vertex]\n'
        'project = "acme-prod"\n'
        '\n'
        '[models.tiers."support-llm"]\n'
        'provider = "vertex"\n'
        'deployment = "gemini-3.5-flash"\n'
        '\n'
        '[judges.decision_tiers."fast-judge"]\n'
        'provider = "vertex"\n'
        'deployment = "gemini-3.5-flash-lite"\n'
        '\n'
        '[memories.FaqLessons]\n'
        'backend = "foundry_embeddings"\n'
        'deployment = "gemini-embedding-2"\n'
        f'path = "{(tmp_path / "faq.vectors.json").as_posix()}"\n',
        encoding="utf-8",
    )
    fake = _FakeGenAIClient(lambda _kw: _response([_text("0")]))
    monkeypatch.setattr("autoorg.engine.create_vertex_client", lambda _s: fake)

    eng = AutoOrgLangGraphEngine(_load_desk_bundle(), bpath)
    eng.memory.propose("SupportAgent", [{"groupName": "SupportContext"}], "FaqLessons", "refund policy")
    eng.memory.curate_staged("FaqLessons")
    assert fake.models.embed_calls == [{"model": "gemini-embedding-2", "contents": "refund policy"}]


def test_engine_creates_vertex_client_for_embeddings_with_only_deepagents_vertex_tiers(tmp_path: Path, monkeypatch):
    monkeypatch.delenv("FOUNDRY_ENDPOINT", raising=False)
    monkeypatch.delenv("OPENROUTER_API_KEY", raising=False)
    for key in _ENV:
        monkeypatch.delenv(key, raising=False)
    bpath = tmp_path / "aorg.vertex-deep-embed.toml"
    bpath.write_text(
        "[vertex]\n"
        'project = "acme-prod"\n'
        "\n"
        '[models.tiers."support-llm"]\n'
        'provider = "deepagents"\n'
        'backend_provider = "vertex"\n'
        'deployment = "gemini-3.5-flash"\n'
        "\n"
        "[memories.FaqLessons]\n"
        'backend = "foundry_embeddings"\n'
        'deployment = "gemini-embedding-2"\n'
        f'path = "{(tmp_path / "faq.vectors.json").as_posix()}"\n',
        encoding="utf-8",
    )
    fake = _FakeGenAIClient(lambda _kw: _response([_text("0")]))
    monkeypatch.setattr("autoorg.engine.create_vertex_client", lambda _s: fake)

    eng = AutoOrgLangGraphEngine(_load_desk_bundle(), bpath)
    assert eng.vertex_client is not None
    eng.memory.propose("SupportAgent", [{"groupName": "SupportContext"}], "FaqLessons", "refund policy")
    eng.memory.curate_staged("FaqLessons")
    assert fake.models.embed_calls == [{"model": "gemini-embedding-2", "contents": "refund policy"}]


def test_text_part_thought_signature_is_kept_and_replayed():
    signed = _text("The order shipped yesterday.")
    signed.thought_signature = b"text-sig"
    turn = parse_generate_response(_response([signed]))
    assert turn.assistant_message["thought_signature"] == base64.b64encode(b"text-sig").decode()

    contents = translate_chat_messages([
        {"role": "user", "content": "Where is A-17?"},
        turn.assistant_message,
        {"role": "user", "content": "Thanks, and B-22?"},
    ])
    assert contents[1]["parts"] == [{"text": "The order shipped yesterday.", "thought_signature": b"text-sig"}]

    unsigned = parse_generate_response(_response([_text("plain")]))
    assert "thought_signature" not in unsigned.assistant_message
    with_call = parse_generate_response(_response([signed, _call("c1", "lookup", {}, signature=b"fc-sig")]))
    assert "thought_signature" not in with_call.assistant_message


def test_engine_rejects_vertex_without_project(tmp_path: Path, monkeypatch):
    for key in _ENV:
        monkeypatch.delenv(key, raising=False)
    bpath = tmp_path / "aorg.vertex.toml"
    bpath.write_text(
        '[models.tiers."support-llm"]\nprovider = "vertex"\ndeployment = "gemini-3.5-flash"\n'
        '[judges.decision_tiers."fast-judge"]\nprovider = "vertex"\ndeployment = "gemini-3.5-flash-lite"\n',
        encoding="utf-8",
    )
    with pytest.raises(OrgBindingsValidationError, match="GOOGLE_CLOUD_PROJECT"):
        AutoOrgLangGraphEngine(_load_desk_bundle(), bpath)


def test_deepagents_builds_vertex_chat_model():
    pytest.importorskip("langchain_google_genai")
    from autoorg.deepagents_driver import build_deepagents_model

    model = build_deepagents_model(
        {"provider": "deepagents", "backend_provider": "vertex", "deployment": "gemini-3.5-flash"},
        foundry_endpoint="",
        vertex_settings=VertexSettings(project="acme-prod", location="global"),
    )
    assert model.model == "gemini-3.5-flash" or model.model.endswith("/gemini-3.5-flash")
    assert model.project == "acme-prod"
    assert model.location == "global"
