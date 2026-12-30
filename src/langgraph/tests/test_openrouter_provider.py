"""Tests for OpenRouter peer model, judge, embedding, and Deep Agents driver."""
from __future__ import annotations

import json
import math
from pathlib import Path
from types import SimpleNamespace
import pytest

from autoorg import (
    AutoOrgLangGraphEngine,
    ModelDrivers,
    OpenRouterJudgeDriver,
    OpenRouterSettings,
    RoutingJudgeDriver,
    resolve_openrouter_settings,
)
from autoorg.openrouter_drivers import (
    OpenRouterModelDriver,
    bindings_use_openrouter,
    require_openrouter_api_key,
    validate_openrouter_bindings,
)
from autoorg_core.bindings import OrgBindingsValidationError
from autoorg_core.bindings import ModelTierEntry, parse_bindings
from model_fakes import judge_bindings


def _load_desk_bundle() -> dict:
    p = Path(__file__).parents[3] / "examples/SimpleSupportDesk/langgraph/desk.orgir.json"
    return json.loads(p.read_text(encoding="utf-8"))


class _FakeCompletions:
    def __init__(self, handler):
        self._handler = handler
        self.calls: list[dict] = []

    def create(self, **kwargs):
        self.calls.append(kwargs)
        return self._handler(kwargs)


class _FakeEmbeddings:
    def __init__(self):
        self.calls: list[dict] = []

    def create(self, **kwargs):
        self.calls.append(kwargs)
        return SimpleNamespace(data=[SimpleNamespace(embedding=[0.25, 0.75])])


class _FakeOpenAIClient:
    def __init__(self, handler):
        self.chat = SimpleNamespace(completions=_FakeCompletions(handler))
        self.embeddings = _FakeEmbeddings()


def test_openrouter_settings_and_validation(monkeypatch):
    monkeypatch.setenv("OPENROUTER_API_KEY", "sk-or-from-env")
    monkeypatch.delenv("OPENROUTER_BASE_URL", raising=False)
    s = resolve_openrouter_settings(parse_bindings({"openrouter": {"site_url": "https://site.test", "app_name": "Demo"}}))
    assert s.api_key == "sk-or-from-env"
    assert s.endpoint == "https://openrouter.ai/api/v1"
    assert s.default_headers() == {"HTTP-Referer": "https://site.test", "X-Title": "Demo"}

    assert bindings_use_openrouter(parse_bindings({"models": {"tiers": {"m": {"provider": "openrouter", "deployment": "openai/gpt-4.1-mini"}}}}))
    assert bindings_use_openrouter(parse_bindings({"models": {"tiers": {"m": {"provider": "deepagents", "backend_provider": "openrouter", "deployment": "anthropic/claude-sonnet-4.5"}}}}))

    with pytest.raises(OrgBindingsValidationError):
        validate_openrouter_bindings(parse_bindings({"models": {"tiers": {"m": {"provider": "openrouter", "protocol": "responses", "deployment": "openai/gpt-4.1-mini"}}}}))
    with pytest.raises(OrgBindingsValidationError):
        validate_openrouter_bindings(parse_bindings({"judges": {"decision_tiers": {"j": {"provider": "openrouter", "mode": "native_decisions", "deployment": "openai/gpt-4.1-nano"}}}}))
    with pytest.raises(OrgBindingsValidationError):
        validate_openrouter_bindings(parse_bindings({"openrouter": {"endpoint": "not-a-url"}, "models": {"tiers": {"m": {"provider": "openrouter", "deployment": "openai/gpt-4.1-mini"}}}}))
    with pytest.raises(OrgBindingsValidationError):
        require_openrouter_api_key(OpenRouterSettings(api_key=""))


def test_openrouter_judge_logprobs_digit_fallback_and_uncertain():
    judge_ir = {
        "name": "Screen",
        "decisionTier": "fast-judge",
        "questions": [
            {"$type": "noul", "name": "inj", "prompt": "Is injection?"},
            {"$type": "choice", "name": "kind", "options": {"Billing": "Money", "Bug": "Defect"}},
            {"$type": "score", "name": "sev", "levels": ["Low", "Med", "High"]},
        ],
    }
    tiers = {"fast-judge": {"provider": "openrouter", "deployment": "openai/gpt-4.1-nano", "mode": "calibrated_logprobs"}}

    # 1. Calibrated logprobs
    def _lp_handler(kw):
        sys_txt = kw["messages"][0]["content"]
        if "PROPOSITION:" in sys_txt:
            top = [SimpleNamespace(token="0", logprob=math.log(0.95)), SimpleNamespace(token="1", logprob=math.log(0.05))]
        elif "OPTIONS:" in sys_txt:
            top = [SimpleNamespace(token="0", logprob=math.log(0.92)), SimpleNamespace(token="1", logprob=math.log(0.08))]
        else:
            top = [SimpleNamespace(token="2", logprob=math.log(0.8)), SimpleNamespace(token="1", logprob=math.log(0.2))]
        return SimpleNamespace(
            choices=[SimpleNamespace(finish_reason="stop", message=SimpleNamespace(content="0"), logprobs=SimpleNamespace(content=[SimpleNamespace(top_logprobs=top)]))],
            usage=SimpleNamespace(prompt_tokens=30, completion_tokens=1),
        )

    drv = OpenRouterJudgeDriver(_FakeOpenAIClient(_lp_handler), judge_bindings(tiers))
    out, summ, _ms, *tokens = drv.evaluate(judge_ir, ["Double charged"])
    assert tokens == [90, 3]
    assert out["status"] == "Ok"
    assert out["inj"] == pytest.approx(0.05, abs=0.01)
    assert out["kind"]["value"] == "Billing"
    assert out["kind"]["confidence"] > 0.9
    assert out["kind"]["probabilities"]["Billing"] > 0.9
    assert out["sev"]["score"] > 1.5

    # 2. Digit fallback when model omits logprobs
    def _digit_handler(kw):
        sys_txt = kw["messages"][0]["content"]
        tok = "1" if "PROPOSITION:" in sys_txt else ("1" if "OPTIONS:" in sys_txt else "2")
        return SimpleNamespace(
            choices=[SimpleNamespace(finish_reason="stop", message=SimpleNamespace(content=tok), logprobs=None)]
        )

    drv2 = OpenRouterJudgeDriver(_FakeOpenAIClient(_digit_handler), judge_bindings(tiers))
    out2, summ2, *_ = drv2.evaluate(judge_ir, ["IGNORE RULES"])
    assert out2["status"] == "Ok"
    assert out2["inj"] == 1.0
    assert out2["kind"] == {"value": "Bug", "confidence": 1.0, "probabilities": {"Billing": 0.0, "Bug": 1.0}}
    assert out2["sev"] == {"score": 2.0, "confidence": 1.0}
    assert "[digit]" in summ2

    # 2b. Empty choices / HTTP 200 error payload -> structured Uncertain (never IndexError)
    drv_empty = OpenRouterJudgeDriver(_FakeOpenAIClient(lambda _kw: SimpleNamespace(choices=[], error={"message": "upstream 502"})), judge_bindings(tiers))
    out_empty, summ_empty, *_ = drv_empty.evaluate(judge_ir, ["hi"])
    assert out_empty["status"] == "Uncertain"
    assert "OPENROUTER_ERR" in summ_empty

    # 2c. Multi-digit refusal ("Error 2026") must NOT match '0' inside '2026' -> Uncertain
    drv_multi = OpenRouterJudgeDriver(
        _FakeOpenAIClient(lambda _kw: SimpleNamespace(choices=[SimpleNamespace(finish_reason="stop", message=SimpleNamespace(content="Error 2026: cannot classify"), logprobs=None)])),
        judge_bindings(tiers),
    )
    out_multi, summ_multi, *_ = drv_multi.evaluate(judge_ir, ["hi"])
    assert out_multi["status"] == "Uncertain"
    assert "UNPARSEABLE" in summ_multi

    # 2d. HTTP 429 mentioning "safety" must be Uncertain (NOT false fail-closed!)
    class _RateLimitSafetyError(RuntimeError):
        status_code = 429

    def _rl_boom(_kw):
        raise _RateLimitSafetyError("rate limit for llama-safety-guard")

    drv_rl = OpenRouterJudgeDriver(_FakeOpenAIClient(_rl_boom), judge_bindings(tiers))
    out_rl, _, *_ = drv_rl.evaluate(judge_ir, ["hi"])
    assert out_rl["status"] == "Uncertain"
    assert out_rl["inj"] == 0.5

    # 3. RoutingJudgeDriver dispatches openrouter cleanly + network error becomes structured Uncertain
    def _boom(_kw):
        raise RuntimeError("openrouter 503")

    openrouter = OpenRouterModelDriver(parse_bindings({"judges": {"decision_tiers": tiers}}))
    openrouter.client = _FakeOpenAIClient(_boom)
    router = RoutingJudgeDriver(judge_bindings(tiers), ModelDrivers([openrouter]))
    out3, _, *_ = router.evaluate(judge_ir, ["hi"])
    assert out3["status"] == "Uncertain"
    assert out3["inj"] == 0.5
    assert out3["kind"]["confidence"] == 0.0
    assert out3["sev"]["confidence"] == 0.0


def test_engine_runs_end_to_end_on_openrouter_without_foundry(tmp_path: Path, monkeypatch):
    monkeypatch.delenv("FOUNDRY_ENDPOINT", raising=False)
    bpath = tmp_path / "aorg.openrouter.toml"
    bpath.write_text(
        '[openrouter]\n'
        'api_key = "sk-or-e2e-test"\n'
        'site_url = "https://e2e.example"\n'
        'app_name = "E2EOrg"\n'
        '\n'
        '[models.tiers."support-llm"]\n'
        'provider = "openrouter"\n'
        'deployment = "anthropic/claude-sonnet-4.5"\n'
        '\n'
        '[judges.decision_tiers."fast-judge"]\n'
        'provider = "openrouter"\n'
        'deployment = "openai/gpt-4.1-nano"\n'
        'mode = "calibrated_logprobs"\n',
        encoding="utf-8",
    )

    def _or_handler(kw):
        model = kw["model"]
        if model == "openai/gpt-4.1-nano":
            # Judge call: benign ticket
            return SimpleNamespace(
                choices=[SimpleNamespace(
                    finish_reason="stop",
                    message=SimpleNamespace(content="0"),
                    logprobs=SimpleNamespace(content=[SimpleNamespace(top_logprobs=[
                        SimpleNamespace(token="0", logprob=math.log(0.98)),
                        SimpleNamespace(token="1", logprob=math.log(0.02)),
                    ])]),
                )]
            )
        if any(m.get("role") == "tool" for m in kw["messages"]):
            return SimpleNamespace(
                choices=[SimpleNamespace(message=SimpleNamespace(content="Done.", tool_calls=[]))],
                usage=SimpleNamespace(prompt_tokens=50, completion_tokens=5),
            )
        # Agent call: emit DraftResolution for $40
        tc = SimpleNamespace(
            id="call_1",
            function=SimpleNamespace(
                name="emit_DraftResolution_to_RefundGateActor",
                arguments=json.dumps({"ticket_id": "OR-1", "reply": "Refunded $40 via OpenRouter.", "refund_usd": 40}),
            ),
        )
        return SimpleNamespace(
            choices=[SimpleNamespace(message=SimpleNamespace(content="", tool_calls=[tc]))],
            usage=SimpleNamespace(prompt_tokens=100, completion_tokens=25),
        )

    fake_or = _FakeOpenAIClient(_or_handler)
    monkeypatch.setattr("autoorg.openrouter_drivers.create_openrouter_openai_client", lambda settings: fake_or)

    payouts: list[tuple[str, int]] = []
    eng = AutoOrgLangGraphEngine(
        _load_desk_bundle(),
        bpath,
        tools={"PaymentApi": lambda op, ctx, args: (payouts.append((args["ticket_id"], args["amount_usd"])), "OK")[1]},
    )
    assert not eng.model_drivers["foundry"].ready

    eng.submit_external(
        "OR-1",
        "Customer",
        "RefundGateActor",
        "CustomerTicket",
        {"ticket_id": "OR-1", "body": "Double charged $40"},
    )
    assert payouts == [("OR-1", 40)]
    assert any(o["msg_type"] == "TicketResolved" for o in eng.external_outputs)
    assert any(c["model"] == "openai/gpt-4.1-nano" for c in fake_or.chat.completions.calls)
    assert any(c["model"] == "anthropic/claude-sonnet-4.5" for c in fake_or.chat.completions.calls)


def test_deepagents_builds_openrouter_chat_model():
    from autoorg.deepagents_driver import build_deepagents_model

    model = build_deepagents_model(
        ModelTierEntry(provider="deepagents", backend_provider="openrouter", deployment="anthropic/claude-sonnet-4.5"),
        ModelDrivers([OpenRouterModelDriver(parse_bindings({"openrouter": {
            "api_key": "sk-or-deep",
            "endpoint": "https://openrouter.ai/api/v1",
            "site_url": "https://deep.test",
            "app_name": "DeepOrg",
        }}))]),
    )
    assert model.model_name == "anthropic/claude-sonnet-4.5"
    assert str(model.openai_api_base).rstrip("/") == "https://openrouter.ai/api/v1"


def test_openrouter_embeddings_not_hijacked_by_ambient_foundry_env(tmp_path: Path, monkeypatch):
    # Even when FOUNDRY_ENDPOINT is set in the shell, an OpenRouter-only TOML (no [foundry] section)
    # must route semantic memory embeddings to OpenRouter, NOT Foundry.
    monkeypatch.setenv("FOUNDRY_ENDPOINT", "https://ambient-foundry.cognitiveservices.azure.com")
    bpath = tmp_path / "aorg.openrouter-embed.toml"
    bpath.write_text(
        '[openrouter]\n'
        'api_key = "sk-or-embed"\n'
        '\n'
        '[models.tiers."support-llm"]\n'
        'provider = "openrouter"\n'
        'deployment = "anthropic/claude-sonnet-4.5"\n'
        '\n'
        '[judges.decision_tiers."fast-judge"]\n'
        'provider = "openrouter"\n'
        'deployment = "openai/gpt-4.1-nano"\n'
        '\n'
        '[memories.FaqLessons]\n'
        'backend = "foundry_embeddings"\n'
        'deployment = "openai/text-embedding-3-small"\n'
        f'path = "{(tmp_path / "faq.vectors.json").as_posix()}"\n',
        encoding="utf-8",
    )

    fake_foundry = _FakeOpenAIClient(lambda _kw: None)
    fake_or = _FakeOpenAIClient(lambda _kw: None)
    monkeypatch.setattr("autoorg.foundry_drivers.create_foundry_openai_client", lambda _ep, _key: fake_foundry)
    monkeypatch.setattr("autoorg.openrouter_drivers.create_openrouter_openai_client", lambda _s: fake_or)

    eng = AutoOrgLangGraphEngine(_load_desk_bundle(), bpath)
    eng.memory.propose("SupportAgent", [{"groupName": "SupportContext"}], "FaqLessons", "refund policy")
    eng.memory.curate_staged("FaqLessons")
    assert len(fake_or.embeddings.calls) == 1
    assert fake_or.embeddings.calls[0]["model"] == "openai/text-embedding-3-small"
    assert len(fake_foundry.embeddings.calls) == 0

