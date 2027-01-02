"""
v1 Python/LangGraph Test Suite:
  1. Replays golden conformance vectors exported by the .NET `aorg conformance` CLI bit-for-bit!
  2. Validates `aorg.dev.toml` tunable bounds enforcement.
  3. Runs the LangGraph engine with memory quarantine and an interrupt() human gate.
  4. Runs Z3 SMT universal decision-table completeness proofs on the .NET-compiled OrgBundle.
"""
from dataclasses import replace
import json
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock
import pytest

from autoorg import (
    AutoOrgLangGraphEngine,
    ModelDrivers,
    OrgEnvelope,
    PythonOrgStepKernel,
    RoleTaskNotFoundError,
    load_bindings,
    validate_tunables,
    verify_decision_table_z3,
)
from autoorg.bindings import OrgBindingsValidationError
from autoorg_core.bundle import ProofPolicy, compute_law_sha256
from autoorg_core.bindings import ModelTierEntry, OrgBindingsConfig, parse_bindings
from model_fakes import judge_bindings


FIXTURES = Path(__file__).parent / "fixtures"
BUNDLE_PATH = FIXTURES / "desk.orgir.json"
CONFORMANCE_PATH = FIXTURES / "desk.conformance.json"
BINDINGS_PATH = Path(__file__).parents[3] / "examples" / "SimpleSupportDesk" / "bindings" / "aorg.dev.toml"


def load_bundle():
    assert BUNDLE_PATH.exists(), f"Run `aorg build` to generate {BUNDLE_PATH}"
    return json.loads(BUNDLE_PATH.read_text())


def test_shared_dotnet_golden_conformance_vectors_match_bit_for_bit():
    bundle = load_bundle()
    suite = json.loads(CONFORMANCE_PATH.read_text())
    assert suite["contractSha256"] == bundle["contractSha256"]
    assert suite["lawSha256"] == bundle["lawSha256"]

    kernel = PythonOrgStepKernel(bundle)
    assert len(suite["vectors"]) >= 2

    for vec in suite["vectors"]:
        actor_name = vec["actorName"]
        initial = kernel.create_initial_state(actor_name)
        env_d = vec["envelope"]
        env = OrgEnvelope(
            envelope_id=env_d["envelopeId"],
            correlation_id=env_d["correlationId"],
            sender=env_d["sender"],
            target=env_d["target"],
            msg_type=env_d["msgType"],
            payload=env_d["payload"],
        )

        sess = kernel.begin_turn(actor_name, vec["entityKey"], initial, env)
        step = sess.advance()
        while step["outcome"] == "need_effect":
            eff = step["effect"]
            val = vec["mockJudgeResult"] if eff["kind"] == "judge" else sess.sample_pending_result("Passed")
            step = sess.resume(step["continuation_id"], val)

        assert step["outcome"] == vec["expectedOutcome"], f"Mismatch on {vec['name']}"
        if step["outcome"] == "committed":
            for fk, fv in vec["expectedFields"].items():
                actual = step["state"].fields[fk]
                if isinstance(actual, set):
                    assert sorted(actual) == sorted(fv)
                else:
                    assert actual == fv, f"{vec['name']}.{fk}: {actual} != {fv}"
            actual_idem = [o["idempotency_key"] for o in step["outbox"] if o["kind"] == "irreversible_tool"]
            assert actual_idem == vec["expectedIrreversibleIdempotencyKeys"]


def test_toml_bindings_and_tunable_bounds_enforcement():
    bundle = load_bundle()
    bindings = load_bindings(BINDINGS_PATH)
    validated = validate_tunables(bindings, bundle)
    assert validated["ScreenRoute#0"] == 0.65

    bad = OrgBindingsConfig(tunables={"ScreenRoute#0": 0.99})
    with pytest.raises(OrgBindingsValidationError):
        validate_tunables(bad, bundle)


def _desk_engine(monkeypatch, draft, payouts):
    bundle = json.loads((BINDINGS_PATH.parents[1] / "langgraph/desk.orgir.json").read_text())
    client = Mock()
    calls = [
        SimpleNamespace(id="lesson", function=SimpleNamespace(
            name="propose_memory_FaqLessons", arguments=json.dumps({"lesson": "Staged lesson"}))),
        SimpleNamespace(id="draft", function=SimpleNamespace(
            name="emit_DraftResolution_to_RefundGateActor", arguments=json.dumps(draft))),
    ]
    client.chat.completions.create.side_effect = [
        SimpleNamespace(choices=[SimpleNamespace(message=SimpleNamespace(content="", tool_calls=tools))], usage=None)
        for tools in (calls, [])
    ]
    monkeypatch.setattr("autoorg.foundry_drivers.resolve_foundry_connection", lambda _: ("https://offline.invalid", None))
    monkeypatch.setattr("autoorg.foundry_drivers.create_foundry_openai_client", lambda *_: client)
    engine = AutoOrgLangGraphEngine(bundle, BINDINGS_PATH, tools={
        "PaymentApi": lambda op, ctx, args: payouts.append(args) or "OK",
    })
    engine.judge_driver = Mock()
    engine.judge_driver.evaluate.return_value = ({"status": "Ok", "prompt_injection": 0.01}, "safe", 0)
    return engine


def test_langgraph_interrupt_and_quarantined_memory_end_to_end(monkeypatch):
    payouts = []
    ticket = "T-LG-250"
    draft = {"ticket_id": ticket, "reply": "Escalating $250", "refund_usd": 250}
    with _desk_engine(monkeypatch, draft, payouts) as engine:
        paused = engine.submit_external(ticket, "Customer", "RefundGateActor", "CustomerTicket",
                                        {"ticket_id": ticket, "body": "3-day outage, refund $250"})
        request, = engine.pending_role_task_requests(ticket)
        assert paused["__interrupt__"][0].value == request
        parked, = [e for e in engine.flight_log if e["eventKind"] == "ROLE_TASK_PARKED"]
        assert parked["detail"] == f"actor=RefundGateActor[{ticket}] task=ApproveRefund hash={request['bound_hash']}"
        assert not engine.get_external_outputs(ticket)
        state = engine.actor_store.load_one("RefundGateActor", ticket).state
        assert state.effect_ledger == {f"gate:Manager:ApproveRefund:{request['bound_hash']}"}
        assert len(engine.memory.peek_staged("FaqLessons")) == 1
        assert engine.memory.read_canonical("SupportAgent", [{"groupName": "SupportContext"}], "FaqLessons") == []
        decision = {"response": {"approved": True}, "principal": "manager@example.com"}
        with pytest.raises(RoleTaskNotFoundError):
            engine.resume_role_task("other", decision)
        assert not payouts
        engine.resume_role_task(ticket, decision)
        assert engine.actor_store.load_one("RefundGateActor", ticket).state.effect_ledger == {"once:PaymentApi.issue_refund"}
        assert payouts == [{"ticket_id": ticket, "amount_usd": 250}]
        assert engine.get_external_outputs(ticket)[0]["msg_type"] == "TicketResolved"


@pytest.mark.parametrize("new_input,request_approval", [(False, False), (True, False), (True, True)])
@pytest.mark.usefixtures("retries_without_waiting")
def test_engine_commits_before_adapter_and_recovers_pending_effects(tmp_path, new_input, request_approval):
    bundle = json.loads((BINDINGS_PATH.parents[1] / "langgraph/desk.orgir.json").read_text())
    proof_policy = ProofPolicy.DEV_BFS
    if request_approval:
        handler = next(h for h in bundle["ir"]["actors"][0]["handlers"] if h["msgType"] == "DraftResolution")
        auto_pay = handler["body"][-1]["elseBranch"][0]["thenBranch"]
        auto_pay.insert(-1, {
            "$type": "assign_role_task", "taskName": "ApproveRefund",
            "contextArgs": [{"$type": "ident", "name": "ticket_id"}, {"$type": "lit", "value": 40}],
            "rolesExpr": {"$type": "lit", "value": "Manager"},
            "payloadHashExpr": {"$type": "lit", "value": "follow-up"},
        })
        bundle["lawSha256"] = compute_law_sha256(bundle["ir"])
        del bundle["attestation"]
        proof_policy = ProofPolicy.UNSAFE_UNVERIFIED
    attempts = []

    def deliver(_op, ctx, _args):
        attempts.append(ctx["idempotency_key"])
        if len(attempts) == 1:
            raise IOError("simulated adapter outage")

    bindings = tmp_path / "bindings.toml"
    bindings.write_text("")
    with AutoOrgLangGraphEngine(bundle, bindings, tools={"PaymentApi": deliver}, proof_policy=proof_policy) as engine:
        draft = {"ticket_id": "A", "reply": "ok", "refund_usd": 40}
        with pytest.raises(IOError, match="adapter outage"):
            engine.submit_external("A", "SupportAgent", "RefundGateActor", "DraftResolution", draft, "draft")
        committed = engine.actor_store.load_one("RefundGateActor", "A")
        assert committed.state.fields["paid"]
        ledger = {"once:PaymentApi.issue_refund"}
        if request_approval:
            ledger.add("gate:Manager:ApproveRefund:follow-up")
        assert committed.state.effect_ledger == ledger
        batch, = committed.pending_batches
        assert batch["effects"][0]["idempotency_key"] == attempts[0]
        assert not engine.get_external_outputs()
        if new_input:
            engine.submit_external("A", "SupportAgent", "RefundGateActor", "DraftResolution", draft, "new-draft")
            engine.submit_external("B", "SupportAgent", "RefundGateActor", "DraftResolution",
                                   dict(draft, ticket_id="B", refund_usd=0))
            assert engine.get_external_outputs("B")[0]["payload"]["refund_usd"] == 0
        engine.recover_pending_outboxes()
        if request_approval:
            request, = engine.pending_role_task_requests("A")
            assert request["batch_id"] == batch["batch_id"]
            assert request["bound_hash"] == "follow-up"
            assert not engine.get_external_outputs("A")
            engine.resume_role_task("A", {"response": {"approved": False}})
            assert not engine.pending_role_task_requests("A")
        recovered = engine.actor_store.load_one("RefundGateActor", "A")
        assert not recovered.pending_batches
        assert recovered.state.effect_ledger == ledger
        output, = engine.get_external_outputs("A")
        assert (output["msg_type"], output["payload"]["refund_usd"]) == ("TicketResolved", 40)
        assert attempts == [attempts[0], attempts[0]]


def test_z3_formal_proofs_on_v1_bundle():
    bundle = load_bundle()
    enums = {e["name"]: e["values"] for e in bundle["ir"]["enums"]}
    for dec in bundle["ir"]["decisions"]:
        for r in verify_decision_table_z3(dec, enums):
            assert r.proved


def test_concrete_memory_backends_isolation_hash_chain_and_thread_store(tmp_path):
    from autoorg.memory_backends import (
        ContentAddressedArtifactBackend,
        HashChainedJsonlLogBackend,
        JsonFileKvMemoryBackend,
        ScopedMemoryBroker,
    )
    from autoorg_core.thread_store import JsonDirThreadStore

    # 1. JSON KV persists across fresh backend instances
    kv_path = tmp_path / "facts.json"
    kv1 = JsonFileKvMemoryBackend("UserFacts", kv_path)
    kv1.write_or_append("name", "Maya", "test")
    kv2 = JsonFileKvMemoryBackend("UserFacts", kv_path)
    assert any("Maya" in e for e in kv2.read_all())

    # 2. Tamper-evident SHA-256 hash-chained JSONL detects tampering
    log_path = tmp_path / "audit.jsonl"
    log = HashChainedJsonlLogBackend("AuditLog", log_path)
    log.write_or_append(None, "entry-1", "test")
    log.write_or_append(None, "entry-2", "test")
    assert log.verify_hash_chain() is True
    log_path.write_text(log_path.read_text().replace("entry-1", "tampered-1"))
    assert log.verify_hash_chain() is False

    # 3. Content-addressed SHA-256 artifact directory
    art = ContentAddressedArtifactBackend("Runbooks", tmp_path / "artifacts")
    art.write_or_append("runbook", "rotate keys immediately", "test")
    assert any("rotate keys immediately" in e for e in art.read_all())

    # 4. ScopedMemoryBroker enforces private isolation + propose quarantine
    comp_bundle = json.loads(
        (Path(__file__).parents[3] / "examples" / "MemoryCompartments" / "langgraph" / "memory-demo.orgir.json").read_text()
    )
    broker = ScopedMemoryBroker(comp_bundle)
    broker.write_private("SecurityAgent", "SecurityAgent", "threat_scratch", "ioc-1", "secret-sig")
    with pytest.raises(PermissionError):
        broker.read_private("TriageAgent", "SecurityAgent", "threat_scratch")
    broker.propose("TriageAgent", [{"groupName": "OpsShared", "readOnlyOverride": False}], "IncidentKnowledge", "staged tip")
    assert len(broker.peek_staged("IncidentKnowledge")) == 1

    # 5. JsonDirThreadStore persists conversation threads across restarts
    tdir = tmp_path / "threads"
    ts1 = JsonDirThreadStore(tdir)
    ts1.save("ChatAgent", "S1", [{"role": "user", "content": "codename blue-otter-42"}])
    ts2 = JsonDirThreadStore(tdir)
    assert ts2.load("ChatAgent", "S1") == [{"role": "user", "content": "codename blue-otter-42"}]
    assert ts2.list_keys("ChatAgent") == ["S1"]


@pytest.mark.parametrize("rel_bundle", [
    "examples/SimpleSupportDesk/langgraph/desk.orgir.json",
    "examples/SelfTuningFraudDesk/langgraph/fraud-desk.orgir.json",
    "examples/RememberingChatBot/langgraph/chatbot.orgir.json",
    "examples/MemoryCompartments/langgraph/memory-demo.orgir.json",
    "examples/MiniSoftwareFactory/langgraph/factory.orgir.json",
    "examples/SocialGraph/langgraph/social.orgir.json",
    "examples/GitHubSoftwareFactory/langgraph/github-factory.orgir.json",
    "examples/SalesOrg/langgraph/sales-org.orgir.json",
    "examples/TutorialVideoStudio/langgraph/video-studio.orgir.json",
])
def test_all_example_langgraph_bundles_load_in_python_kernel(rel_bundle):
    bpath = Path(__file__).parents[3] / rel_bundle
    assert bpath.exists(), f"Missing bundle: {bpath}"
    bundle = json.loads(bpath.read_text())
    kernel = PythonOrgStepKernel(bundle)
    assert len(kernel.actors) >= 1
    assert bundle["contractSha256"]
    assert bundle["lawSha256"]


def test_review_regressions_pending_effect_nan_tunables_idem_escape_and_thread_keys(tmp_path):
    from autoorg_core.thread_store import JsonDirThreadStore

    # 1. NaN / Inf tunables are rejected at load
    bundle = load_bundle()
    with pytest.raises(OrgBindingsValidationError):
        parse_bindings({"tunables": {"ScreenRoute#0": float("nan")}})
    with pytest.raises(OrgBindingsValidationError):
        parse_bindings({"tunables": {"ScreenRoute#0": float("inf")}})

    # 2. advance() raises if pending pre-commit effect has not been resumed
    kernel = PythonOrgStepKernel(bundle)
    st0 = kernel.create_initial_state("RefundGateActor")
    env = OrgEnvelope("e1", "T1", "Customer", "RefundGateActor", "CustomerTicket", {"ticket_id": "T1", "body": "hi"})
    sess = kernel.begin_turn("RefundGateActor", "T1", st0, env)
    step = sess.advance()
    assert step["outcome"] == "need_effect"
    with pytest.raises(RuntimeError):
        sess.advance()

    # 3. IdempotencyKey escapes ':' so ("a:b", "c") != ("a", "b:c")
    e1 = OrgEnvelope("c", "a:b", "SupportAgent", "RefundGateActor", "DraftResolution", {"ticket_id": "a:b", "reply": "ok", "refund_usd": 40})
    e2 = OrgEnvelope("b:c", "a", "SupportAgent", "RefundGateActor", "DraftResolution", {"ticket_id": "a", "reply": "ok", "refund_usd": 40})
    r1 = kernel.begin_turn("RefundGateActor", "a:b", st0, e1).advance()
    r2 = kernel.begin_turn("RefundGateActor", "a", st0, e2).advance()
    k1 = next(o["idempotency_key"] for o in r1["outbox"] if o["kind"] == "irreversible_tool")
    k2 = next(o["idempotency_key"] for o in r2["outbox"] if o["kind"] == "irreversible_tool")
    assert k1 != k2

    # 4. JsonDirThreadStore does not collide keys with different punctuation
    ts = JsonDirThreadStore(tmp_path / "threads")
    ts.save("ChatAgent", "alice@example.com", [{"role": "user", "content": "one"}])
    ts.save("ChatAgent", "alice_example_com", [{"role": "user", "content": "two"}])
    assert ts.load("ChatAgent", "alice@example.com")[0]["content"] == "one"
    assert ts.load("ChatAgent", "alice_example_com")[0]["content"] == "two"
    assert ts.list_keys("ChatAgent") == ["alice@example.com", "alice_example_com"]


def test_declarative_cli_and_mcp_tool_drivers(tmp_path: Path):
    import sys
    from autoorg.tool_drivers import McpToolDriver, build_declarative_tools

    mcp_script = (
        "import json, sys\n"
        "for ln in sys.stdin:\n"
        "    m = json.loads(ln)\n"
        "    if m.get('method') == 'initialize':\n"
        "        print(json.dumps({'jsonrpc': '2.0', 'id': m['id'], 'result': {'protocolVersion': '2024-11-05', 'capabilities': {}}}), flush=True)\n"
        "    elif m.get('method') == 'tools/call':\n"
        "        p = m['params']\n"
        "        print(json.dumps({'jsonrpc': '2.0', 'id': m['id'], 'result': {'content': [{'type': 'text', 'text': 'PYMCP:' + p['name'] + ':' + str(p['arguments'].get('msg'))}]}}), flush=True)\n"
    )
    bindings = {
        "tools": {
            "demo.Cli": {
                "backend": "cli",
                "command": sys.executable,
                "args": ["-c", "import sys; print('PYCLI:' + '|'.join(sys.argv[1:]))"],
                "subcommand": {"greet": "hi {name} {correlation_id}"},
            },
            "demo.Mcp": {
                "backend": "mcp",
                "transport": "stdio",
                "command": sys.executable,
                "args": ["-u", "-c", mcp_script],
                "map": {"ping": "remote_ping"},
            },
        }
    }
    tools = build_declarative_tools(parse_bindings(bindings), base_dir=tmp_path)
    ctx = {"correlation_id": "c-7", "caller_principal": "AgentA"}
    assert tools["demo.Cli"]("greet", ctx, {"name": "Sam"}) == "PYCLI:hi|Sam|c-7"
    # Substituted values are not re-expanded and negative numbers stay allowed
    assert tools["demo.Cli"]("greet", ctx, {"name": "{correlation_id}"}) == "PYCLI:hi|{correlation_id}|c-7"
    assert tools["demo.Cli"]("greet", ctx, {"name": "-300"}) == "PYCLI:hi|-300|c-7"
    with pytest.raises(ValueError, match="parsed as an option"):
        tools["demo.Cli"]("greet", ctx, {"name": "--output=/etc/x"})

    mcp = tools["demo.Mcp"]
    assert isinstance(mcp, McpToolDriver)
    try:
        assert mcp("ping", ctx, {"msg": "ok"}) == "PYMCP:remote_ping:ok"
    finally:
        mcp.close()


def test_deepagents_driver_enforces_capability_jail_and_budgets():
    from langchain_core.language_models.chat_models import BaseChatModel
    from langchain_core.messages import AIMessage
    from langchain_core.outputs import ChatGeneration, ChatResult
    from autoorg.deepagents_driver import run_deep_agent

    seen_tool_names: list[list[str]] = []
    emitted: list[dict] = []

    class _BoundFakeModel(BaseChatModel):
        mode: str = "happy"
        bound_names: list[str] = []
        counter: list[int] = []

        @property
        def _llm_type(self) -> str:
            return "fake-deep"

        def bind_tools(self, tools, **kwargs):
            names = [t.get("name") if isinstance(t, dict) else getattr(t, "name", "") for t in tools]
            seen_tool_names.append(names)
            return self.model_copy(update={"bound_names": names})

        def _generate(self, messages, stop=None, run_manager=None, **kwargs):
            self.counter.append(1)
            n = len(self.counter)
            if self.mode == "spin":
                msg = AIMessage(
                    content="",
                    tool_calls=[{"id": f"tc-{n}", "name": "emit_Done_to_External", "args": {"id": "1"}}],
                    usage_metadata={"input_tokens": 50, "output_tokens": 20, "total_tokens": 70},
                )
            elif self.mode == "expensive":
                msg = AIMessage(
                    content="done",
                    usage_metadata={"input_tokens": 500, "output_tokens": 200, "total_tokens": 700},
                )
            elif n == 1:
                msg = AIMessage(
                    content="",
                    tool_calls=[{"id": "tc-1", "name": "emit_Done_to_External", "args": {"id": "OK-1"}}],
                    usage_metadata={"input_tokens": 20, "output_tokens": 10, "total_tokens": 30},
                )
            else:
                msg = AIMessage(
                    content="Finished cleanly.",
                    usage_metadata={"input_tokens": 20, "output_tokens": 10, "total_tokens": 30},
                )
            return ChatResult(generations=[ChatGeneration(message=msg)])

    schemas = [{
        "name": "emit_Done_to_External",
        "description": "Emit Done",
        "parameters": {"type": "object", "properties": {"id": {"type": "string"}}, "required": ["id"]},
    }]
    handlers = {"emit_Done_to_External": lambda a: (emitted.append(a), "Emitted")[1]}

    usage: list[tuple[int, int]] = []
    # 1. Happy path: ambient read_file/write_file/ls/task are stripped; only .aorg tool (+ write_todos) exposed!
    esc, reason, turns, last_txt = run_deep_agent(
        agent_name="Worker",
        tier=ModelTierEntry("fake", provider="deepagents"),
        drivers=ModelDrivers([]),
        instructions="Do work.",
        prior_history=[],
        user_prompt="Go",
        tool_schemas=schemas,
        tool_handlers=handlers,
        max_turns=4,
        max_tokens=10_000,
        model_override=_BoundFakeModel(mode="happy", counter=[]),
        on_usage=lambda *tokens: usage.append(tokens),
    )
    assert not esc and reason == ""
    assert usage == [(20, 10), (20, 10)]
    assert turns == 2
    assert emitted == [{"id": "OK-1"}]
    assert "Finished cleanly." in last_txt
    assert seen_tool_names, "Expected bind_tools to be invoked"
    for batch in seen_tool_names:
        assert "emit_Done_to_External" in batch
        assert "read_file" not in batch
        assert "write_file" not in batch
        assert "task" not in batch

    # 2. Hard max_turns=2 stops runaway tool loop deterministically
    esc2, reason2, turns2, _ = run_deep_agent(
        agent_name="Spinner",
        tier=ModelTierEntry("fake", provider="deepagents"),
        drivers=ModelDrivers([]),
        instructions="Spin",
        prior_history=[],
        user_prompt="Go",
        tool_schemas=schemas,
        tool_handlers=handlers,
        max_turns=2,
        max_tokens=10_000,
        model_override=_BoundFakeModel(mode="spin", counter=[]),
    )
    assert esc2 and "max_turns=2" in reason2
    assert turns2 == 2

    # 3. Hard max_tokens=500 stops expensive turn (700 tokens)
    esc3, reason3, _, _ = run_deep_agent(
        agent_name="Expensive",
        tier=ModelTierEntry("fake", provider="deepagents"),
        drivers=ModelDrivers([]),
        instructions="Expensive",
        prior_history=[],
        user_prompt="Go",
        tool_schemas=schemas,
        tool_handlers=handlers,
        max_turns=5,
        max_tokens=500,
        model_override=_BoundFakeModel(mode="expensive", counter=[]),
    )
    assert esc3 and "token budget=500" in reason3

    # 4. Prior assistant history is NEVER duplicated on a turn with empty assistant text,
    #    optional tool params work when omitted, and response_metadata token_usage fallback enforces max_tokens!
    class _MetaAndEmptyTextModel(BaseChatModel):
        mode: str = "empty_after_tool"
        counter: list[int] = []

        @property
        def _llm_type(self) -> str:
            return "fake-meta"

        def bind_tools(self, tools, **kwargs):
            return self.model_copy()

        def _generate(self, messages, stop=None, run_manager=None, **kwargs):
            self.counter.append(1)
            if self.mode == "resp_meta_budget":
                msg = AIMessage(content="ok", response_metadata={"token_usage": {"prompt_tokens": 400, "completion_tokens": 250}})
            elif len(self.counter) == 1:
                # Omit optional `note` param!
                msg = AIMessage(content="", tool_calls=[{"id": "t1", "name": "emit_Done_to_External", "args": {"id": "OPT-1"}}])
            else:
                msg = AIMessage(content="")
            return ChatResult(generations=[ChatGeneration(message=msg)])

    opt_schemas = [{
        "name": "emit_Done_to_External",
        "description": "Emit Done",
        "parameters": {
            "type": "object",
            "properties": {"id": {"type": "string"}, "note": {"type": "string"}},
            "required": ["id"],
        },
    }]
    opt_emitted: list[dict] = []
    esc4, _, _, last4 = run_deep_agent(
        agent_name="ThreadWorker",
        tier=ModelTierEntry("fake", provider="deepagents"),
        drivers=ModelDrivers([]),
        instructions="Work",
        prior_history=[{"role": "user", "content": "old q"}, {"role": "assistant", "content": "OLD_REPLY_DO_NOT_DUP"}],
        user_prompt="new q",
        tool_schemas=opt_schemas,
        tool_handlers={"emit_Done_to_External": lambda a: (opt_emitted.append(a), "ok")[1]},
        max_turns=4,
        max_tokens=10_000,
        model_override=_MetaAndEmptyTextModel(mode="empty_after_tool", counter=[]),
    )
    assert not esc4
    assert opt_emitted == [{"id": "OPT-1", "note": None}]
    assert last4 == ""

    esc5, reason5, _, _ = run_deep_agent(
        agent_name="MetaBudget",
        tier=ModelTierEntry("fake", provider="deepagents"),
        drivers=ModelDrivers([]),
        instructions="Work",
        prior_history=[],
        user_prompt="go",
        tool_schemas=opt_schemas,
        tool_handlers={"emit_Done_to_External": lambda a: "ok"},
        max_turns=4,
        max_tokens=500,
        model_override=_MetaAndEmptyTextModel(mode="resp_meta_budget", counter=[]),
    )
    assert esc5 and "token budget=500" in reason5


def test_engine_boots_without_foundry_endpoint_for_non_foundry_deepagents(tmp_path: Path):

    bpath = tmp_path / "aorg.anthropic.toml"
    bpath.write_text(
        '[models.tiers."support-llm"]\n'
        'provider = "deepagents"\n'
        'backend_provider = "anthropic"\n'
        'deployment = "claude-sonnet-4-6"\n',
        encoding="utf-8",
    )
    eng = AutoOrgLangGraphEngine(load_bundle(), bpath)
    assert not eng.model_drivers["foundry"].ready


def test_declarative_thread_compaction_sliding_window_summarize_and_per_agent_override():
    from autoorg.compaction import compact_messages

    bindings = parse_bindings({
        "threads": {
            "backend": "in_memory",
            "compaction": {
                "strategy": "summarize",
                "trigger_tokens": 40,
                "trigger_ratio": 0.75,
                "keep_last_turns": 1,
                "summarizer_tier": "fast-llm",
            },
        },
        "agents": {
            "ComplianceAgent": {"compaction": {"strategy": "none"}},
        },
    })
    p_default = bindings.resolve_compaction("ChatAgent")
    p_comp = bindings.resolve_compaction("ComplianceAgent")
    assert p_default is not None and p_default.strategy == "summarize" and p_default.keep_last_turns == 1
    assert p_comp is not None and p_comp.strategy == "none"

    long_msgs = [
        {"role": "user", "content": "A" * 160},
        {"role": "assistant", "content": "B" * 160},
        {"role": "user", "content": "C" * 160},
        {"role": "assistant", "content": "D" * 160},
        {"role": "user", "content": "LATEST_Q"},
        {"role": "assistant", "content": "LATEST_A"},
    ]

    # 1. "none" never touches messages
    out_none, detail_none = compact_messages("ComplianceAgent", long_msgs, p_comp)
    assert detail_none is None and len(out_none) == 6

    # 2. "sliding_window" trims older turns while keeping the last turn verbatim
    out_win, detail_win = compact_messages("ChatAgent", long_msgs, replace(p_default, strategy="sliding_window"))
    assert detail_win and "sliding_window" in detail_win
    assert len(out_win) == 3
    assert out_win[1]["content"] == "LATEST_Q"
    assert out_win[2]["content"] == "LATEST_A"

    # 3. "summarize" calls summarizer ONCE and caches repeated prefix
    sum_calls: list[int] = []
    out_s1, detail_s1 = compact_messages(
        "ChatAgent", long_msgs, p_default, summarize_fn=lambda tr, cnt: (sum_calls.append(cnt), "DISTILLED_ABCD")[1]
    )
    out_s2, _ = compact_messages(
        "ChatAgent", long_msgs, p_default, summarize_fn=lambda tr, cnt: (sum_calls.append(cnt), "SHOULD_USE_CACHE")[1]
    )
    assert detail_s1 and "summarize" in detail_s1
    assert len(sum_calls) == 1
    assert "DISTILLED_ABCD" in out_s1[0]["content"]
    assert "DISTILLED_ABCD" in out_s2[0]["content"]

    # 4. Custom compactor escape hatch
    out_c, detail_c = compact_messages(
        "ChatAgent", long_msgs, p_default, custom_compactor=lambda ag, ms, pol: [{"role": "user", "content": f"CUSTOM:{ag}:{len(ms)}"}]
    )
    assert detail_c and "custom" in detail_c
    assert out_c == [{"role": "user", "content": "CUSTOM:ChatAgent:6"}]


def test_foundry_judge_driver_native_microsoft_decision_1_1(monkeypatch):
    import httpx
    from autoorg.foundry_drivers import FoundryJudgeDriver

    captured: dict[str, object] = {}

    class _FakeResp:
        status_code = 200
        text = ""

        def json(self):
            return {
                "model": "microsoft-decision-1.1",
                "answers": {
                    "prompt_injection": {"type": "noul", "noul": 0.01234},
                    "kind": {"type": "choice", "choice": "Billing", "confidence": 0.99123},
                    "severity": {"type": "score", "score": 1.45678, "confidence": 0.72},
                },
                "usage": {"input_tokens": 90, "output_tokens": 3},
            }

    def _fake_post(url, headers=None, json=None, timeout=None):
        captured["url"] = url
        captured["headers"] = headers
        captured["json"] = json
        return _FakeResp()

    monkeypatch.setattr(httpx, "post", _fake_post)

    driver = FoundryJudgeDriver(
        client=None,  # type: ignore[arg-type]
        bindings=judge_bindings({"fast-judge": {"deployment": "Decision-1.1", "mode": "native_decisions"}}),
        foundry_endpoint="https://example.cognitiveservices.azure.com",
    )
    driver._token_provider = lambda: "fake-token"

    judge_ir = {
        "name": "ScreenTicket",
        "decisionTier": "fast-judge",
        "questions": [
            {"$type": "noul", "name": "prompt_injection", "prompt": "Overrides rules?"},
            {"$type": "choice", "name": "kind", "options": {"Billing": "Refund", "Bug": "Defect"}},
            {"$type": "score", "name": "severity", "levels": ["Low", "Medium", "High"]},
        ],
    }

    output, summary, _ms, *tokens = driver.evaluate(judge_ir, ["Double-charged $40"])
    assert tokens == [90, 3]
    assert captured["url"] == "https://example.cognitiveservices.azure.com/providers/microsoft/v1/systemone"
    payload = captured["json"]
    assert payload["model"] == "Decision-1.1"
    assert payload["state"] == "Double-charged $40"
    assert payload["questions"]["prompt_injection"] == {"type": "noul", "instructions": "Overrides rules?"}
    assert payload["questions"]["kind"]["criteria"] == {"Billing": "Refund", "Bug": "Defect"}
    assert payload["questions"]["severity"]["criteria"] == ["Low", "Medium", "High"]

    assert output["status"] == "Ok"
    assert output["prompt_injection"] == 0.0123
    assert output["kind"] == {"value": "Billing", "confidence": 0.9912}
    assert output["severity"] == {"score": 1.4568, "confidence": 0.72}
    assert "prompt_injection(noul)=0.012" in summary
    assert "kind(choice)=Billing" in summary
    assert "severity(score)=1.46" in summary


def test_deepagents_recoverable_tool_error_returns_to_model():
    from langchain_core.language_models.chat_models import BaseChatModel
    from langchain_core.messages import AIMessage, ToolMessage
    from langchain_core.outputs import ChatGeneration, ChatResult
    from autoorg_core.kernel import OrgContractViolationError
    from autoorg.deepagents_driver import run_deep_agent

    seen_tool_results: list[str] = []
    emitted: list[dict] = []
    errors: list[tuple[str, str]] = []

    class _RetryModel(BaseChatModel):
        counter: list[int] = []

        @property
        def _llm_type(self) -> str:
            return "fake-retry"

        def bind_tools(self, tools, **kwargs):
            return self.model_copy()

        def _generate(self, messages, stop=None, run_manager=None, **kwargs):
            self.counter.append(1)
            n = len(self.counter)
            seen_tool_results.extend(str(m.content) for m in messages if isinstance(m, ToolMessage))
            if n == 1:
                msg = AIMessage(content="", tool_calls=[{"id": "t1", "name": "decide_RequiredSignoffs", "args": {"risk": "Medium"}}])
            elif n == 2:
                msg = AIMessage(content="", tool_calls=[{"id": "t2", "name": "emit_Done_to_External", "args": {"id": "OK-1"}}])
            else:
                msg = AIMessage(content="Done.")
            return ChatResult(generations=[ChatGeneration(message=msg)])

    def decide(args):
        raise OrgContractViolationError("Decision 'RequiredSignoffs' unique policy violated: matched 0 rows.")

    schemas = [
        {"name": "decide_RequiredSignoffs", "description": "Decide", "parameters": {"type": "object", "properties": {"risk": {"type": "string"}}, "required": ["risk"]}},
        {"name": "emit_Done_to_External", "description": "Emit Done", "parameters": {"type": "object", "properties": {"id": {"type": "string"}}, "required": ["id"]}},
    ]
    esc, reason, turns, _ = run_deep_agent(
        agent_name="Coder",
        tier=ModelTierEntry("fake", provider="deepagents"),
        drivers=ModelDrivers([]),
        instructions="Work.",
        prior_history=[],
        user_prompt="Go",
        tool_schemas=schemas,
        tool_handlers={"decide_RequiredSignoffs": decide, "emit_Done_to_External": lambda a: (emitted.append(a), "Emitted")[1]},
        max_turns=5,
        max_tokens=10_000,
        model_override=_RetryModel(counter=[]),
        on_tool_error=lambda name, exc: errors.append((name, str(exc))),
    )
    assert not esc and reason == ""
    assert turns == 3
    assert emitted == [{"id": "OK-1"}]
    assert any("ERROR: tool call 'decide_RequiredSignoffs' failed" in r and "matched 0 rows" in r for r in seen_tool_results)
    assert errors == [("decide_RequiredSignoffs", "Decision 'RequiredSignoffs' unique policy violated: matched 0 rows.")]


@pytest.mark.parametrize("emitted_ticket,expect_error", [("T-OTHER", True), (None, False)])
def test_engine_pins_agent_emit_correlation_keys(monkeypatch, emitted_ticket, expect_error):
    draft = {"reply": "r", "refund_usd": 5}
    if emitted_ticket is not None:
        draft["ticket_id"] = emitted_ticket
    payouts = []
    with _desk_engine(monkeypatch, draft, payouts) as engine:
        engine.submit_external("T-PIN", "Customer", "RefundGateActor", "CustomerTicket",
                               {"ticket_id": "T-PIN", "body": "refund $5"})
        if expect_error:
            rejected, = [e for e in engine.flight_log if e["eventKind"] == "AGENT_EMIT_REJECTED"]
            assert "pinned to the inbound correlation key 'T-PIN'" in rejected["detail"]
            assert engine.get_actor_state("RefundGateActor", emitted_ticket) is None
            assert not payouts
        else:
            assert payouts == [{"ticket_id": "T-PIN", "amount_usd": 5}]