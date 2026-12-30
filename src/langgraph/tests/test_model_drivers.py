"""The model driver contract: shared retry, provider registry, embedding order and `[bedrock]` retry settings."""
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import subprocess
import sys
from threading import Thread
from types import SimpleNamespace

import httpx
from openai import OpenAI
import pytest

from autoorg import (
    AutoOrgLangGraphEngine, ModelDriver, ModelDrivers, ModelTurn, ModelTurnRequest, RetryPolicy,
    model_drivers, register_model_driver,
)
from autoorg.bedrock_drivers import BedrockModelDriver, _error_from_exception, resolve_bedrock_settings
from autoorg.foundry_drivers import FoundryModelDriver
from autoorg.model_failures import call_with_retry
from autoorg.openrouter_drivers import OpenRouterModelDriver
from autoorg.vertex_drivers import VertexError, VertexModelDriver
from autoorg_core.bindings import OrgBindingsValidationError
from model_fakes import AgentTurns
from autoorg_core.bindings import ModelTierEntry, OrgBindingsConfig, parse_bindings

_ENV = (
    "FOUNDRY_ENDPOINT", "FOUNDRY_API_KEY", "OPENROUTER_API_KEY", "VERTEX_API_KEY", "GOOGLE_CLOUD_PROJECT", "GCLOUD_PROJECT",
    "AWS_BEARER_TOKEN_BEDROCK", "AWS_PROFILE", "AWS_REGION", "AWS_DEFAULT_REGION", "BEDROCK_REGION", "BEDROCK_ENDPOINT_URL",
    "AWS_RETRY_MODE", "AWS_MAX_ATTEMPTS",
)
_DESK = json.loads((Path(__file__).parents[3] / "examples/SimpleSupportDesk/langgraph/desk.orgir.json").read_text(encoding="utf-8"))
_AGENT = {"name": "Agent", "modelTier": "tier", "maxTurns": 2, "directive": "test", "emits": [], "tools": [],
          "escalatesToRole": "Reviewer"}
_CHAT = {"id": "c", "object": "chat.completion", "created": 1, "model": "m",
         "choices": [{"index": 0, "finish_reason": "stop", "message": {"role": "assistant", "content": "done"}}]}
_CONVERSE = {"output": {"message": {"role": "assistant", "content": [{"text": "done"}]}}, "stopReason": "end_turn",
             "usage": {"inputTokens": 3, "outputTokens": 2, "totalTokens": 5}, "metrics": {"latencyMs": 1}}


@pytest.fixture(autouse=True)
def clean_env(monkeypatch):
    for key in _ENV:
        monkeypatch.delenv(key, raising=False)


@pytest.fixture
def waits(monkeypatch):
    """The seconds that the shared retry waited. SDKs keep the real clock."""
    slept = []
    monkeypatch.setattr("autoorg.model_failures.time", SimpleNamespace(sleep=slept.append))
    monkeypatch.setattr("autoorg.model_failures.random", SimpleNamespace(uniform=lambda low, high: low))
    return slept


@contextmanager
def serve(*replies):
    """Answers with each `(status, headers, body)` in turn, then repeats the last. Yields the URL and the request paths."""
    paths, script = [], list(replies)

    class Endpoint(BaseHTTPRequestHandler):
        def do_POST(self):
            self.rfile.read(int(self.headers["Content-Length"]))
            paths.append(self.path)
            status, headers, body = script.pop(0) if len(script) > 1 else script[0]
            payload = json.dumps(body).encode()
            self.send_response(status)
            for name, value in {"Content-Type": "application/json", "Content-Length": str(len(payload)), **headers}.items():
                self.send_header(name, value)
            self.end_headers()
            self.wfile.write(payload)

        def log_message(self, *_):
            pass

    with ThreadingHTTPServer(("127.0.0.1", 0), Endpoint) as server:
        Thread(target=server.serve_forever, daemon=True).start()
        try:
            yield f"http://127.0.0.1:{server.server_port}", paths
        finally:
            server.shutdown()


def run(driver, provider):
    """One agent activation. Returns its escalation and its retry events."""
    bundle = {"ir": {"agents": [_AGENT], "messages": [], "decisions": [], "memories": [], "memoryGroups": [], "tools": []}}
    turns = AgentTurns(bundle, ModelDrivers([driver]), tiers={"tier": {"provider": provider, "deployment": "m"}})
    escalated = turns.run(_AGENT, {}).escalation
    driver.close()
    return escalated, [(who, detail) for _, who, kind, detail in turns.flights if kind == "MODEL_RATE_LIMIT_RETRY"]


def foundry(url):
    return FoundryModelDriver(parse_bindings({"foundry": {"endpoint": url, "api_key": "k"}}))


@pytest.mark.parametrize("status", [429, 503])
def test_openai_rate_limits_are_retried_once_per_shared_attempt(waits, status):
    with serve((status, {"retry-after": "7"}, {"error": {"message": "slow down"}})) as (url, paths):
        escalated, retries = run(foundry(url), "foundry")
    assert len(paths) == 4, "the SDK must not multiply the shared retry"
    assert waits == [7.0, 7.0, 7.0]
    assert retries[0] == ("Agent:Agent(m)", f"HTTP {status} — retrying in 7.0s (attempt 1/3)")
    assert len(retries) == 3 and escalated.startswith("ModelError:")


def test_openai_sdk_still_retries_other_server_errors(waits):
    with serve((500, {"retry-after-ms": "1"}, {}), (200, {}, _CHAT)) as (url, paths):
        assert run(foundry(url), "foundry") == (None, [])
    assert len(paths) == 2 and waits == []


def test_openai_judge_and_embedding_calls_keep_the_sdk_retry(waits):
    embedding = {"object": "list", "model": "m", "data": [{"index": 0, "object": "embedding", "embedding": [0.5]}]}
    with serve((429, {"retry-after-ms": "1"}, {}), (200, {}, embedding)) as (url, paths):
        driver = foundry(url)
        assert driver.embedder("m")("text") == [0.5]
        driver.close()
    assert len(paths) == 2 and waits == []


def test_agent_turns_keep_the_http_client_of_a_custom_openai_client(waits):
    seen = []

    def handle(request):
        seen.append(request.url.host)
        return httpx.Response(429, json={})

    http_client = httpx.Client(transport=httpx.MockTransport(handle))
    driver = FoundryModelDriver(OrgBindingsConfig())
    driver.client = OpenAI(api_key="k", base_url="https://private.invalid", http_client=http_client)
    _, retries = run(driver, "foundry")
    assert seen == ["private.invalid"] * 4 and len(retries) == 3
    assert http_client.event_hooks["response"] == []


def bedrock_driver(url, **settings):
    tiers = {"tier": {"provider": "bedrock", "deployment": "m"}}
    return BedrockModelDriver(parse_bindings({"bedrock": {"region": "us-east-1", "endpoint_url": url, **settings}, "models": {"tiers": tiers}}))


@pytest.fixture
def aws(monkeypatch):
    pytest.importorskip("boto3")
    monkeypatch.setenv("AWS_ACCESS_KEY_ID", "test")
    monkeypatch.setenv("AWS_SECRET_ACCESS_KEY", "test")


@pytest.mark.parametrize("mode", ["adaptive", "standard"])
def test_bedrock_max_retries_drives_the_shared_retry_alone(aws, waits, mode):
    throttled = (429, {"x-amzn-ErrorType": "ThrottlingException", "Retry-After": "3"}, {"message": "slow down"})
    with serve(throttled) as (url, paths):
        escalated, retries = run(bedrock_driver(url, retry_mode=mode, max_retries=1), "bedrock")
    assert len(paths) == 2 and waits == [3.0]
    assert [detail for _, detail in retries] == ["HTTP 429 — retrying in 3.0s (attempt 1/1)"]
    assert escalated == "ModelError:BedrockConverseError"


def test_bedrock_retries_server_errors_that_boto3_no_longer_does(aws, waits):
    failed = (500, {"x-amzn-ErrorType": "InternalServerException"}, {"message": "oops"})
    with serve(failed, (200, {}, _CONVERSE)) as (url, paths):
        escalated, retries = run(bedrock_driver(url), "bedrock")
    assert escalated is None and len(paths) == 2
    assert [detail for _, detail in retries] == ["HTTP 500 — retrying in 2.0s (attempt 1/5)"]


def test_bedrock_judges_use_the_boto3_retry(aws):
    driver = bedrock_driver("https://bedrock.invalid", retry_mode="standard", max_retries=2)
    assert driver.client._runtime.meta.config.retries == {"mode": "standard", "total_max_attempts": 3}
    assert driver.turn_client._runtime.meta.config.retries == {"mode": "standard", "total_max_attempts": 1}
    driver.close()


def test_vertex_rate_limits_are_retried(waits):
    failures = [VertexError("RESOURCE_EXHAUSTED", "quota", status_code=429), VertexError("UNAVAILABLE", "down", status_code=503)]
    failures[0].__cause__ = SimpleErr(headers={"retry-after": "4"})
    response = {"candidates": [{"content": {"parts": [{"text": "done"}]}, "finish_reason": "STOP"}]}

    def generate_content(**_):
        if failures:
            raise failures.pop(0)
        return response

    driver = VertexModelDriver(OrgBindingsConfig())
    from autoorg.vertex_drivers import VertexGenerateClient
    driver.client = VertexGenerateClient(SimpleNamespace(models=SimpleNamespace(generate_content=generate_content)))
    escalated, retries = run(driver, "vertex")
    assert escalated is None and waits == [4.0, 4.0]
    assert [detail[:8] for _, detail in retries] == ["HTTP 429", "HTTP 503"]


class SimpleErr(Exception):
    def __init__(self, headers):
        self.response = SimpleNamespace(headers=headers)


def aws_error(code, status):
    raw = Exception(code)
    raw.response = {"Error": {"Code": code, "Message": "m"}, "ResponseMetadata": {"HTTPStatusCode": status}}
    return _error_from_exception(raw)


@pytest.mark.parametrize("make,all_transient,retried", [
    (lambda: aws_error("ModelNotReadyException", 0), False, True),
    (lambda: aws_error("ValidationException", 400), True, False),
    (lambda: aws_error("ModelTimeoutException", 408), True, False),
    (lambda: ConnectionResetError(), True, True),
    (lambda: ConnectionResetError(), False, False),
    (lambda: VertexError("INTERNAL", "m", status_code=500), False, False),
    (lambda: ValueError("bad"), True, False),
])
def test_what_the_shared_retry_covers(waits, make, all_transient, retried):
    def fail():
        raise make()

    with pytest.raises(Exception):
        call_with_retry(fail, RetryPolicy(max_retries=2, all_transient=all_transient), lambda *_: None)
    assert waits == ([2.0, 4.0] if retried else [])


def test_bedrock_retry_settings_match_dotnet(monkeypatch):
    def resolved(**section):
        settings = resolve_bedrock_settings(parse_bindings({"bedrock": section}))
        return settings.retry_mode, settings.max_retries

    assert resolved() == ("adaptive", 5)
    assert resolved(retry_mode=" Standard ", max_retries=0) == ("standard", 0)
    monkeypatch.setenv("AWS_RETRY_MODE", "standard")
    monkeypatch.setenv("AWS_MAX_ATTEMPTS", "4")
    assert resolved() == resolved(retry_mode="${UNSET}", max_retries="${UNSET}") == ("standard", 3)
    assert resolved(retry_mode="adaptive", max_retries="7") == ("adaptive", 7)
    monkeypatch.setenv("AWS_RETRY_MODE", "legacy")
    monkeypatch.setenv("AWS_MAX_ATTEMPTS", "0")
    assert resolved() == ("adaptive", 5)


@pytest.mark.parametrize("section,match", [
    ({"retry_mode": "legacy"}, "retry_mode 'legacy' is invalid"),
    ({"max_retries": -1}, "max_retries '-1' must be a non-negative integer"),
    ({"max_retries": 1.5}, "max_retries '1.5'"),
    ({"max_retries": True}, "max_retries 'true'"),
    ({"api_key": "k", "endpoint_url": "http://bedrock.internal"}, "only sent over https"),
])
def test_invalid_bedrock_settings_are_rejected(section, match):
    tiers = {"tier": {"provider": "bedrock", "deployment": "m"}}
    with pytest.raises(OrgBindingsValidationError, match=match):
        BedrockModelDriver(OrgBindingsConfig()).validate(parse_bindings({"bedrock": {"region": "us-east-1", **section}, "models": {"tiers": tiers}}))


@pytest.mark.parametrize("explicit,openrouter,vertex,ambient,expected", [
    (True, True, True, False, "foundry"),
    (False, True, True, True, "openrouter"),
    (False, False, True, True, "vertex"),
    (False, False, False, True, "foundry"),
])
def test_embeddings_use_foundry_then_openrouter_then_vertex(monkeypatch, explicit, openrouter, vertex, ambient, expected):
    table = {"models": {"tiers": {}}}
    if explicit:
        table["foundry"] = {"endpoint": "https://foundry.invalid", "api_key": "k"}
    if ambient:
        monkeypatch.setenv("FOUNDRY_ENDPOINT", "https://ambient.invalid")
        monkeypatch.setenv("FOUNDRY_API_KEY", "k")
    if openrouter:
        table["openrouter"] = {"api_key": "k"}
    if vertex:
        table["models"]["tiers"]["v"] = {"provider": "vertex", "deployment": "m"}
    bindings = parse_bindings(table)
    drivers = [FoundryModelDriver(bindings), OpenRouterModelDriver(bindings), VertexModelDriver(bindings)]
    for driver in drivers:
        driver.embedder = lambda deployment, name=driver.name: lambda text: (name, deployment, text)
    if vertex:
        drivers[2].client = object()
    assert ModelDrivers(drivers).embed_factory("d")("t") == (expected, "d", "t")


def test_embedding_without_a_provider_fails_when_text_is_embedded():
    embed = ModelDrivers([BedrockModelDriver(OrgBindingsConfig())]).embed_factory("d")
    with pytest.raises(ValueError, match="no model provider that can embed text"):
        embed("t")


class EchoDriver(ModelDriver):
    name = "Echo"
    supports_judges = True

    def __init__(self, bindings):
        self.requests = []

    def run_turn(self, request: ModelTurnRequest) -> ModelTurn:
        self.requests.append(request)
        if request.messages[-1]["role"] == "tool":
            return ModelTurn(text="done", messages=[{"role": "assistant", "content": "done"}])
        call = {"id": "1", "name": "emit_DraftResolution_to_RefundGateActor",
                "arguments": {"ticket_id": "T", "reply": "ok", "refund_usd": 40}}
        return ModelTurn(messages=[{"role": "assistant", "content": ""}], tool_calls=[call], input_tokens=5, output_tokens=1)

    def evaluate_judge(self, judge_ir, evidence):
        return {"status": "Ok", "prompt_injection": 0.0}, "safe", 1


class JudgeOnlyDriver(ModelDriver):
    name = "judge_only"
    supports_judges = True

    def __init__(self, bindings):
        pass


def desk_bindings(tmp_path, agent="echo", judge="echo"):
    path = tmp_path / "bindings.toml"
    path.write_text(f'[models.tiers.support-llm]\nprovider = "{agent}"\ndeployment = "m"\n'
                    f'[judges.decision_tiers.fast-judge]\nprovider = "{judge}"\ndeployment = "m"\n', encoding="utf-8")
    return path


def test_a_registered_provider_serves_agents_and_judges(tmp_path, monkeypatch):
    monkeypatch.setattr(model_drivers, "_FACTORIES", dict(model_drivers._FACTORIES))
    register_model_driver("Echo", EchoDriver)
    paid = []
    with AutoOrgLangGraphEngine(_DESK, desk_bindings(tmp_path),
                                tools={"PaymentApi": lambda op, ctx, args: paid.append(args["amount_usd"]) or "OK"}) as engine:
        engine.submit_external("T", "Customer", "RefundGateActor", "CustomerTicket", {"ticket_id": "T", "body": "help"})
        assert paid == [40]
        assert engine.budgets.get_snapshot("T").total_tokens == 6
        assert engine.model_drivers["echo"].requests[0].tier.deployment == "m"


@pytest.mark.parametrize("agent,judge,match", [
    ("copilot_sdk", "echo", "provider 'copilot_sdk' .model tier 'support-llm', agent 'SupportAgent'"),
    ("echo", "copilot_sdk", "provider 'copilot_sdk' .decision tier 'fast-judge'"),
    ("echo", "deepagents", "'deepagents' does not evaluate judges"),
    ("judge_only", "echo", "'judge_only' does not run agent turns .model tier 'support-llm'"),
])
def test_a_tier_that_no_driver_serves_fails_at_startup(tmp_path, monkeypatch, agent, judge, match):
    monkeypatch.setattr(model_drivers, "_FACTORIES", {**model_drivers._FACTORIES, "echo": EchoDriver, "judge_only": JudgeOnlyDriver})
    with pytest.raises(OrgBindingsValidationError, match=match):
        AutoOrgLangGraphEngine(_DESK, desk_bindings(tmp_path, agent, judge))


@pytest.mark.parametrize("section", ["threads", "agents.SupportAgent"])
@pytest.mark.parametrize("agent,summarizer,rejected", [
    ("echo", "copilot_sdk", True), ("echo", "judge_only", True), ("echo", "echo", False), ("deepagents", "anthropic", False),
])
def test_a_summarizer_tier_that_no_driver_serves_fails_at_startup(tmp_path, monkeypatch, section, agent, summarizer, rejected):
    monkeypatch.setattr(model_drivers, "_FACTORIES",
                        {**model_drivers._FACTORIES, "echo": EchoDriver, "judge_only": JudgeOnlyDriver})
    path = desk_bindings(tmp_path, agent)
    path.write_text(path.read_text(encoding="utf-8") + f'[models.tiers.short]\nprovider = "{summarizer}"\ndeployment = "m"\n'
                    f'[{section}.compaction]\nstrategy = "summarize"\nsummarizer_tier = "short"\n', encoding="utf-8")
    if rejected:
        with pytest.raises(OrgBindingsValidationError, match="summarizer tier 'short', agent 'SupportAgent'"):
            AutoOrgLangGraphEngine(_DESK, path)
    else:
        AutoOrgLangGraphEngine(_DESK, path).close()


def test_responses_turn_sends_files_and_tool_results_in_its_own_format():
    sent = {}

    def create(**kwargs):
        sent.update(kwargs)
        return SimpleNamespace(output=[], usage=None)

    driver = FoundryModelDriver(OrgBindingsConfig())
    driver.turn_client = SimpleNamespace(responses=SimpleNamespace(create=create))
    driver.run_turn(ModelTurnRequest(
        tier=ModelTierEntry("m", protocol="responses"), instructions="i", tools=[], max_output_tokens=10,
        messages=[
            {"role": "user", "content": [
                {"type": "text", "text": "see"},
                {"type": "file_bytes", "media_type": "image/png", "filename": "a.png", "bytes": b"img"},
                {"type": "file_bytes", "media_type": "application/pdf", "filename": "b.pdf", "bytes": b"pdf"},
            ]},
            {"role": "tool", "tool_call_id": "c1", "content": "ok"},
        ]))
    assert sent["input"] == [
        {"role": "user", "content": [
            {"type": "input_text", "text": "see"},
            {"type": "input_image", "image_url": "data:image/png;base64,aW1n"},
            {"type": "input_file", "filename": "b.pdf", "file_data": "data:application/pdf;base64,cGRm"},
        ]},
        {"type": "function_call_output", "call_id": "c1", "output": "ok"},
    ]
    assert "tools" not in sent


def test_the_engine_starts_without_the_optional_provider_packages(tmp_path):
    path = tmp_path / "bindings.toml"
    path.write_text('[models.tiers.support-llm]\ndeployment = "m"\n', encoding="utf-8")
    script = f"""
import json, sys
for name in ("boto3", "botocore", "google.genai", "deepagents", "langchain_openai", "langchain_aws"):
    sys.modules[name] = None
from autoorg import AutoOrgLangGraphEngine
AutoOrgLangGraphEngine(json.load(sys.stdin), {str(path)!r}).close()
"""
    subprocess.run([sys.executable, "-c", script], input=json.dumps(_DESK), text=True, check=True, timeout=120)
