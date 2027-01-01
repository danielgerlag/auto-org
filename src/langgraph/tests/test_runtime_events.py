"""Model failures and flight events match the .NET MAF runtime (`OrgFabricEngine`)."""
from copy import deepcopy
from datetime import datetime
import json
from pathlib import Path
import subprocess
from types import SimpleNamespace

import httpx
import openai
import pytest

from autoorg import AutoOrgLangGraphEngine, ProofPolicy
from autoorg.delivery.context import BatchRef, CommittedBatch, DeliveryContext, PendingApproval, SourceEffect
from autoorg_core.bundle import compute_law_sha256
from autoorg_core.outbox_retry import OutboxRetryPolicy

SPEC = """
org RuntimeEventsOrg version "1.0.0"
msg Open(id: Id)
msg Ask(id: Id, body: Str, score: Int)
msg Handoff(id: Id, body: Str)
msg Question(id: Id, body: Str)
msg Answer(id: Id, text: Str)
irreversible tool Audit { note(id: Id) -> Str cost_usd: 0.25 }
readonly tool Lookup { find(id: Id) -> Str cost_usd: 0.5 }
extern clamp(amount: Int) -> Int ensures result >= 0
judge Screen(body: Str) {
  model: decision_tier("screen")
  questions { risky: noul("Risky") }
}
decision Tier(score: Int) -> Str first {
  score > 5 => "High"
  else => "Low"
}
role Lead sla 1h timeout expire
actor Desk[id: Id] {
  state { ready: Bool = false asked: Int = 0 }
  on o: Open from Client { ready = true }
  on a: Ask from Client {
    stash_until ready
    require asked == 0
    let screen = judge Screen(a.body)
    let score = extern clamp(a.score)
    let tier = Tier(score)
    let found = call Lookup.find(id)
    asked = asked + 1
    call Audit.note(id)
    emit Question(id, tier) -> Helper
  }
  on h: Handoff from Client { emit Handoff(id, h.body) -> Relay }
}
stateless actor Relay {
  on h: Handoff from Desk { emit Question(h.id, h.body) -> Helper }
}
agent Helper {
  model "worker" turns 4
  tools Lookup
  receives Question
  emits Answer -> External
  escalates Lead
  "Answer the question."
}
"""

BINDINGS = """
[models.tiers.worker]
deployment = "fake"
input_usd_per_1m = 10.0
output_usd_per_1m = 20.0
[judges.decision_tiers.screen]
deployment = "fake-judge"
input_usd_per_1m = 100.0
output_usd_per_1m = 200.0
"""


@pytest.fixture(scope="module")
def bundle(tmp_path_factory):
    root = Path(__file__).resolve().parents[3]
    folder = tmp_path_factory.mktemp("events")
    source, output = folder / "events.aorg", folder / "events.orgir.json"
    source.write_text(SPEC, encoding="utf-8")
    subprocess.run(["dotnet", "run", "--no-build", "--project", str(root / "src/core/AutoOrg.Cli"),
                    "--", "build", str(source), "-o", str(output)], check=True, timeout=90)
    return json.loads(output.read_bytes())


REQUEST = httpx.Request("POST", "https://offline.invalid/v1/chat/completions")


def status_error(code):
    return openai.APIStatusError(f"HTTP {code}", response=httpx.Response(code, request=REQUEST), body=None)


def unreachable():
    return openai.APIConnectionError(request=REQUEST)


def reply(*calls, tokens=(100, 10)):
    tool_calls = [SimpleNamespace(id=f"c{i}", function=SimpleNamespace(name=name, arguments=json.dumps(args)))
                  for i, (name, args) in enumerate(calls)]
    return SimpleNamespace(
        choices=[SimpleNamespace(message=SimpleNamespace(content="done", tool_calls=tool_calls))],
        usage=SimpleNamespace(prompt_tokens=tokens[0], completion_tokens=tokens[1]),
    )


ANSWER = ("emit_Answer_to_External", {"id": "A", "text": "ok"})


class Model:
    """Plays back replies and errors, then repeats the last one."""

    def __init__(self, *script):
        self.script, self.calls = list(script), 0
        self.chat = SimpleNamespace(completions=SimpleNamespace(create=self._create))

    def _create(self, **_):
        self.calls += 1
        step = self.script.pop(0) if len(self.script) > 1 else self.script[0]
        if isinstance(step, Exception):
            raise step
        return step


def engine_for(tmp_path, bundle, *script, bindings=BINDINGS, proof_policy=ProofPolicy.DEV_BFS):
    config = tmp_path / "bindings.toml"
    config.write_text(bindings, encoding="utf-8")
    engine = AutoOrgLangGraphEngine(bundle, config, proof_policy=proof_policy, externs={"clamp": lambda args: args["amount"]},
                                    tools={"Audit": lambda op, ctx, args: "noted", "Lookup": lambda op, ctx, args: "found"})
    engine.judge_driver = SimpleNamespace(evaluate=lambda judge, evidence: ({"status": "Ok", "risky": 0.0}, "safe", 7, 40, 2))
    engine.model_drivers["foundry"].turn_client = Model(*script)
    return engine


def submit(engine, msg, payload=None, *, env=None, target="Desk"):
    engine.submit_external("run", "Client", target, msg, {"id": "A", **(payload or {})}, env or f"e-{msg}")


def ask(engine):
    submit(engine, "Open")
    submit(engine, "Ask", {"body": "help", "score": 9})


def events(engine, kind):
    return [e for e in engine.flight_log if e["eventKind"] == kind]


def pending(engine):
    return engine.actor_store.load_one("Desk", "A").pending_batches


def test_no_emit_escalates_after_agent_run(tmp_path, bundle):
    with engine_for(tmp_path, bundle, reply()) as engine:
        submit(engine, "Question", {"body": "hi"}, target="Helper")
        assert engine.escalations == ["Lead:run:AgentDidNotEmit"]
        assert [e["eventKind"] for e in engine.flight_log][-2:] == ["AGENT_RUN", "MAX_TURNS_ESCALATE"]


def test_hard_cap_keeps_the_actual_reason_after_an_emit(tmp_path, bundle):
    with engine_for(tmp_path, bundle, reply(ANSWER), reply(tokens=(250000, 0))) as engine:
        submit(engine, "Question", {"body": "hi"}, target="Helper")
        reason = "exceeded hard token budget=250000 (used=250110)"
        assert engine.escalations == [f"Lead:run:{reason}"]
        assert [e["eventKind"] for e in engine.flight_log][-3:] == ["AGENT_RUN", "MAX_TURNS_ESCALATE", "EXTERNAL_OUT"]
        assert reason in events(engine, "MAX_TURNS_ESCALATE")[0]["detail"]


def test_permanent_model_failure_escalates_and_acknowledges_the_batch(tmp_path, bundle):
    with engine_for(tmp_path, bundle, status_error(400)) as engine:
        ask(engine)
        error, = events(engine, "AGENT_ERROR")
        assert error["principal"] == "Agent:Helper(fake)"
        assert error["detail"].startswith("on Question [thread=fresh, toolCalls=0, emitted=False, error=APIStatusError: HTTP 400")
        escalated, = events(engine, "AGENT_ERROR_ESCALATE")
        assert escalated["principal"] == "Harness:Helper"
        assert escalated["detail"] == "Deterministic harness escalation (ModelError:APIStatusError) -> Lead"
        assert engine.escalations == ["Lead:run:ModelError:APIStatusError"]
        assert not events(engine, "AGENT_RUN") and not pending(engine)


def test_transient_model_failure_retries_the_batch_then_dead_letters_with_an_escalation(tmp_path, bundle):
    with engine_for(tmp_path, bundle, unreachable(), unreachable(), reply(ANSWER), reply()) as engine:
        engine.outbox_retry = OutboxRetryPolicy(0.0, 0.0, max_attempts=2)
        with pytest.raises(openai.APIConnectionError):
            ask(engine)
        batch, = pending(engine)
        assert (batch["attempts"], bool(batch.get("dead"))) == (1, False)
        assert len(events(engine, "AGENT_ERROR")) == len(events(engine, "OUTBOX_BATCH_RETRY_FAILED")) == 1
        assert not events(engine, "AGENT_ERROR_ESCALATE") and not engine.escalations

        with pytest.raises(openai.APIConnectionError):
            engine.recover_pending_outboxes()
        assert pending(engine)[0]["dead"]
        assert len(events(engine, "OUTBOX_BATCH_DEAD")) == 1
        escalated, = events(engine, "AGENT_ERROR_ESCALATE")
        assert escalated["detail"] == "Deterministic harness escalation (ModelError:APIConnectionError) -> Lead"
        assert engine.escalations == ["Lead:run:ModelError:APIConnectionError"]

        engine.requeue_dead_outbox_batch(batch["batch_id"])
        engine.recover_pending_outboxes()
        assert [o["msg_type"] for o in engine.get_external_outputs("run")] == ["Answer"]
        assert len(events(engine, "OUTBOX_IRREVERSIBLE_CALL")) == 1


def test_a_batch_that_is_too_old_escalates_for_the_agent_that_failed(tmp_path, bundle, monkeypatch):
    """Also when the progress before the agent was lost, so that the stored cursor still points at the tool."""
    def lost(*_):
        raise OSError("store down")

    with engine_for(tmp_path, bundle, unreachable()) as engine:
        engine.outbox_retry = OutboxRetryPolicy(0.0, 0.0)
        monkeypatch.setattr(engine.actor_store, "try_checkpoint_batch", lost)
        with pytest.raises(openai.APIConnectionError):
            ask(engine)
        assert not pending(engine)[0].get("delivered_through")
        engine.outbox_retry = OutboxRetryPolicy(0.0, 0.0, window_seconds=0.0)
        engine.recover_pending_outboxes()
        assert pending(engine)[0]["dead"]
        assert engine.escalations == ["Lead:run:ModelError:OutboxRetryWindowError"]


def test_an_approval_that_fails_for_good_below_an_agent_escalates(tmp_path, bundle):
    """The agent's message is given up with the batch, as when the agent itself fails."""
    with engine_for(tmp_path, bundle, unreachable()) as engine:
        engine.outbox_retry = OutboxRetryPolicy(0.0, 0.0)
        with pytest.raises(openai.APIConnectionError):
            ask(engine)
        batch, = pending(engine)
        source = SourceEffect(BatchRef.of(CommittedBatch("Desk", "A", batch)), 1)
        lease = engine._leases.acquire_durable("Desk", "A", batch, "thread")
        engine._batches.fail_leased(lease, status_error(400), PendingApproval({"task_id": "t"}, DeliveryContext(source=source)))
        assert pending(engine)[0]["dead"]
        assert engine.escalations == ["Lead:run:ModelError:APIStatusError"]


def test_transient_failure_after_a_tool_call_escalates_instead_of_repeating_it(tmp_path, bundle):
    with engine_for(tmp_path, bundle, reply(("Lookup_find", {"id": "A"})), unreachable()) as engine:
        ask(engine)
        error, = events(engine, "AGENT_ERROR")
        assert "toolCalls=1, emitted=False" in error["detail"]
        assert (error["inputTokens"], error["outputTokens"], error["costUsd"]) == (100, 10, 0.0012)
        assert engine.escalations == ["Lead:run:ModelError:APIConnectionError"]
        assert not pending(engine)


def test_failure_after_an_emit_delivers_the_message_without_escalating(tmp_path, bundle):
    with engine_for(tmp_path, bundle, reply(ANSWER), unreachable()) as engine:
        ask(engine)
        assert [o["msg_type"] for o in engine.get_external_outputs("run")] == ["Answer"]
        assert "toolCalls=1, emitted=True" in events(engine, "AGENT_ERROR")[0]["detail"]
        assert not engine.escalations and not pending(engine)


@pytest.mark.usefixtures("retries_without_waiting")
def test_redelivery_after_a_failed_turn_replays_its_messages_instead_of_running_again(tmp_path, bundle):
    with engine_for(tmp_path, bundle, reply(("Lookup_find", {"id": "A"}), ANSWER), unreachable()) as engine:
        delivered, model = [], engine.model_drivers["foundry"].turn_client

        def deliver(output):
            if model.calls and not delivered:
                delivered.append("failed")
                raise RuntimeError("receiver down")
            delivered.append(output["msg_type"])

        engine.on_external_output = deliver
        with pytest.raises(RuntimeError, match="receiver down"):
            ask(engine)
        calls = model.calls
        engine.recover_pending_outboxes()
        assert delivered == ["failed", "Answer"] and not pending(engine)
        assert model.calls == calls
        assert len(events(engine, "AGENT_TOOL_CALL")) == len(events(engine, "AGENT_ERROR")) == 1


def test_failed_compaction_after_an_emit_is_a_model_failure(tmp_path, bundle):
    def compact(agent, messages, policy):
        if messages[-1]["role"] == "assistant":
            raise unreachable()
        return messages

    bindings = BINDINGS + '[threads.compaction]\nstrategy = "sliding_window"\ntrigger_tokens = 1\n'
    with engine_for(tmp_path, deepcopy(bundle), reply(("Lookup_find", {"id": "A"}), ANSWER), reply(), bindings=bindings) as engine:
        engine.kernel.agents["Helper"]["threadByField"] = "id"
        engine.agent_runner._thread_compactor = compact
        ask(engine)
        assert "emitted=True, error=APIConnectionError" in events(engine, "AGENT_ERROR")[0]["detail"]
        assert [o["msg_type"] for o in engine.get_external_outputs("run")] == ["Answer"]
        assert engine.threads.load("Helper", "A") is None and not pending(engine)


def test_an_escalated_message_can_be_submitted_again(tmp_path, bundle):
    with engine_for(tmp_path, bundle, status_error(401), reply(ANSWER), reply()) as engine:
        for _ in range(2):
            submit(engine, "Question", {"body": "hi"}, target="Helper")
        assert len(engine.escalations) == 1
        assert [o["msg_type"] for o in engine.get_external_outputs("run")] == ["Answer"]


def test_deep_agent_built_in_tools_count_as_side_effects(tmp_path, bundle, monkeypatch):
    pytest.importorskip("deepagents")
    from langchain_core.language_models.chat_models import BaseChatModel
    from langchain_core.messages import AIMessage
    from langchain_core.outputs import ChatGeneration, ChatResult

    turns = []

    class DroppedAfterBuiltIn(BaseChatModel):
        @property
        def _llm_type(self):
            return "fake"

        def bind_tools(self, tools, **kwargs):
            return self

        def _generate(self, messages, stop=None, run_manager=None, **kwargs):
            turns.append(1)
            if len(turns) > 1:
                raise unreachable()
            call = {"id": "t", "name": "write_todos", "args": {"todos": []}}
            return ChatResult(generations=[ChatGeneration(message=AIMessage(content="", tool_calls=[call]))])

    monkeypatch.setattr("autoorg.deepagents_driver.build_deepagents_model", lambda *a, **k: DroppedAfterBuiltIn())
    bindings = BINDINGS.replace("[models.tiers.worker]", '[models.tiers.worker]\nprovider = "deepagents"')
    with engine_for(tmp_path, bundle, reply(), bindings=bindings) as engine:
        ask(engine)
        assert "toolCalls=1, emitted=False" in events(engine, "AGENT_ERROR")[0]["detail"]
        assert engine.escalations == ["Lead:run:ModelError:APIConnectionError"] and not pending(engine)


def test_transient_failure_without_a_durable_batch_escalates(tmp_path, bundle):
    with engine_for(tmp_path, bundle, unreachable()) as engine:
        submit(engine, "Question", {"body": "hi"}, target="Helper")
        assert engine.escalations == ["Lead:run:ModelError:APIConnectionError"]

    with engine_for(tmp_path, bundle, unreachable()) as engine:
        submit(engine, "Handoff", {"body": "hi"})
        assert engine.escalations == ["Lead:run:ModelError:APIConnectionError"]
        assert not pending(engine)


def test_policy_denials_are_not_model_failures(tmp_path, bundle):
    with engine_for(tmp_path, bundle, PermissionError("denied")) as engine:
        with pytest.raises(PermissionError, match="denied"):
            submit(engine, "Question", {"body": "hi"}, target="Helper")
        assert not events(engine, "AGENT_ERROR") and not engine.escalations


@pytest.mark.parametrize("transient,make", [
    (True, lambda: status_error(408)), (True, lambda: status_error(429)), (True, lambda: status_error(500)),
    (True, lambda: status_error(502)), (True, lambda: status_error(503)), (True, lambda: status_error(504)),
    (False, lambda: status_error(400)), (False, lambda: status_error(401)), (False, lambda: status_error(501)),
    (True, unreachable), (True, lambda: openai.APITimeoutError(request=REQUEST)),
    (True, lambda: httpx.ReadTimeout("slow")), (True, TimeoutError), (True, ConnectionResetError),
    (False, lambda: PermissionError("denied")), (False, lambda: ValueError("bad")),
    (True, lambda: bedrock_error("ThrottlingException", 429)), (True, lambda: bedrock_error("ModelNotReadyException", 0)),
    (False, lambda: bedrock_error("ModelErrorException", 424)), (False, lambda: bedrock_error("InternalServerException", 500)),
    (True, lambda: vertex_error(503)), (False, lambda: vertex_error(400)),
])
def test_transient_classification(transient, make):
    from autoorg.model_failures import is_transient_model_failure

    error = make()
    assert is_transient_model_failure(error) is transient
    wrapped = RuntimeError("wrapped")
    wrapped.__cause__ = error
    assert is_transient_model_failure(wrapped) is transient


def bedrock_error(code, status):
    from autoorg.bedrock_drivers import _error_from_exception

    raw = Exception("aws")
    raw.response = {"Error": {"Code": code, "Message": "m"}, "ResponseMetadata": {"HTTPStatusCode": status}}
    return _error_from_exception(raw)


def vertex_error(status):
    from autoorg.vertex_drivers import VertexError

    return VertexError("X", "m", status_code=status)


def test_actor_events_use_the_canonical_names(tmp_path, bundle):
    with engine_for(tmp_path, bundle, reply(ANSWER), reply()) as engine:
        submit(engine, "Ask", {"body": "help", "score": 9})
        stashed, = events(engine, "ACTOR_STASHED")
        assert (stashed["principal"], stashed["detail"]) == ("Desk[A]", "stash_until deferred Ask on Desk[A]")

        submit(engine, "Open")
        submit(engine, "Open")
        duplicate, = events(engine, "ACTOR_DEDUP")
        assert duplicate["detail"] == "ignored duplicate envelope e-Open"
        decision, = events(engine, "DECISION_EVAL")
        assert (decision["principal"], decision["detail"]) == ("Decision:Tier", "=> High")
        extern, = events(engine, "EXTERN_FN_CALL")
        assert (extern["principal"], extern["detail"]) == ("Extern:clamp", "=> 9")

        engine.hot_swap_bundle(bundle)
        swapped, = events(engine, "BUNDLE_HOT_SWAPPED")
        assert swapped["principal"] == "OrgFabric" and f"law_sha256={bundle['lawSha256'][:12]}" in swapped["detail"]


def test_upgrade_signal_can_synchronously_submit_a_turn(tmp_path, bundle):
    from threading import Thread

    with engine_for(tmp_path, bundle) as engine:
        def on_signal(kind, correlation, data):
            if kind == "flight" and data["eventKind"] == "BUNDLE_HOT_SWAPPED":
                submit(engine, "Open")

        engine.on_signal = on_signal
        upgrade = Thread(target=engine.hot_swap_bundle, args=(bundle,), daemon=True)
        upgrade.start()
        upgrade.join(timeout=10)
        assert not upgrade.is_alive(), "Upgrade blocked its own signal handler"
        assert engine.get_actor_state("Desk", "A")["ready"] is True


def test_a_hot_swapped_tool_denial_applies_to_new_turns_but_not_to_replays(tmp_path, bundle):
    upgraded = deepcopy(bundle)
    upgraded["ir"]["policies"] = [{"name": "NoLookup", "rules": [{"$type": "deny_agent_tool", "toolName": "Lookup"}]}]
    upgraded["lawSha256"] = compute_law_sha256(upgraded["ir"])
    with engine_for(tmp_path, bundle, reply(ANSWER), reply(), proof_policy=ProofPolicy.UNSAFE_UNVERIFIED) as engine:
        submit(engine, "Question", {"body": "hi"}, target="Helper", env="before")
        engine.hot_swap_bundle(upgraded)
        submit(engine, "Question", {"body": "hi"}, target="Helper", env="before")
        assert len(events(engine, "AGENT_DUPLICATE_IGNORED")) == 1 and len(engine.get_external_outputs("run")) == 2
        with pytest.raises(PermissionError, match="Policy firewall denies agent 'Helper' binding tool 'Lookup'"):
            submit(engine, "Question", {"body": "hi"}, target="Helper", env="after")


def test_redelivered_agent_message_records_no_second_run(tmp_path, bundle):
    with engine_for(tmp_path, bundle, reply(ANSWER), reply()) as engine:
        for _ in range(2):
            submit(engine, "Question", {"body": "hi"}, target="Helper")
        assert len(events(engine, "AGENT_RUN")) == len(events(engine, "AGENT_DUPLICATE_IGNORED")) == 1


def test_events_carry_latency_token_and_cost_fields(tmp_path, bundle):
    with engine_for(tmp_path, bundle, reply(("Lookup_find", {"id": "A"})), reply(ANSWER), reply()) as engine:
        ask(engine)
        for event in engine.flight_log:
            assert datetime.fromisoformat(event["timestamp"]).utcoffset().total_seconds() == 0
            assert all(type(event[k]) is int and event[k] >= 0 for k in ("latencyMs", "inputTokens", "outputTokens"))
            assert event["costUsd"] is None or event["costUsd"] > 0

        def usage(kind):
            event, = events(engine, kind)
            return event["inputTokens"], event["outputTokens"], event["costUsd"]

        assert usage("AGENT_RUN") == (300, 30, 0.0036)
        assert usage("JUDGE_EVAL") == (40, 2, 0.0044)
        assert events(engine, "JUDGE_EVAL")[0]["latencyMs"] == 7
        assert usage("ACTOR_TOOL_CALL") == usage("AGENT_TOOL_CALL") == (0, 0, 0.5)
        assert usage("OUTBOX_IRREVERSIBLE_CALL") == (0, 0, 0.25)
        assert usage("EXTERNAL_OUT") == (0, 0, None)
        spent = engine.budgets.get_snapshot("run")
        assert (spent.total_tokens, spent.total_usd) == (372, 1.258)
