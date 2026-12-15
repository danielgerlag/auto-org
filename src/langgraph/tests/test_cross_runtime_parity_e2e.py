"""End-to-end tests verifying all closed .NET <-> Python parity gaps."""
from __future__ import annotations

import copy
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import queue
import subprocess
import threading
import time
import pytest

from autoorg import (
    AutoOrgLangGraphEngine,
    AutoOrgVisualizerServer,
    FoundrySemanticMemoryBackend,
    InMemoryThreadStore,
    JsonDirThreadStore,
    OrgBundleIntegrityError,
    ProofPolicy,
    SignedApprovalVerifier,
    WebhookApprovalBroker,
    WebhookEgressDispatcher,
    can_hot_swap,
    format_approval_card,
    verify_bundle_integrity,
)
from autoorg.bindings import OrgBindingsValidationError

REPO_ROOT = Path(__file__).resolve().parents[3]
FRAUD_BUNDLE = REPO_ROOT / "examples/SelfTuningFraudDesk/langgraph/fraud-desk.orgir.json"


def _load_fraud_bundle() -> dict:
    return json.loads(FRAUD_BUNDLE.read_text(encoding="utf-8"))


def test_dotnet_mixed_effect_and_progress_evidence_in_python(tmp_path: Path) -> None:
    from autoorg_core.proof import generate_key_pair, sign_certificate

    cli = ["dotnet", "run", "--no-build", "--project", str(REPO_ROOT / "src/core/AutoOrg.Cli"), "--"]
    spec = REPO_ROOT / "tests/fixtures/bundles/mixed-effects-progress.aorg"
    target = tmp_path / "mixed.orgir.json"
    prefix = tmp_path / "ci"
    subprocess.run([*cli, "keygen", "-o", str(prefix)], check=True, capture_output=True)
    subprocess.run([*cli, "build", str(spec), "--strict", "--sign-key", str(prefix) + ".key.pem", "-o", str(target)],
                   check=True, capture_output=True)
    bundle = json.loads(target.read_text(encoding="utf-8"))
    verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=[(tmp_path / "ci.pub.pem").read_text()])
    evidence = bundle["attestation"]["certificate"]
    assert evidence["bounds"][0]["effectTriggers"] == {"Matches": 2, "Once": 2}
    assert {p["name"]: p["triggerCount"] for p in evidence["properties"] if "triggerCount" in p} == {
        "Resolves": 1, "Order": 2,
    }
    priv, pub = generate_key_pair()
    for family in ("effect", "response", "precedence"):
        missing = copy.deepcopy(evidence)
        if family == "effect":
            del missing["bounds"][0]["effectTriggers"]["Matches"]
        else:
            del next(p for p in missing["properties"] if p["kind"] == family)["triggerCount"]
        bundle["attestation"]["envelope"] = sign_certificate(missing, priv)
        with pytest.raises(OrgBundleIntegrityError, match="missing bounded effect proof|missing trigger count"):
            verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=[pub])


def test_python_bundle_integrity_proof_policy_and_hot_swap(tmp_path: Path) -> None:
    bundle = _load_fraud_bundle()
    # 1. Valid dev_bfs bundle passes DEV_BFS and fails STRICT_FORMAL
    verify_bundle_integrity(bundle, ProofPolicy.DEV_BFS)
    with pytest.raises(OrgBundleIntegrityError, match="strict_formal"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL)

    # 2. Tampering with IR contract (adding a message field) fails contractSha256 check
    tampered = copy.deepcopy(bundle)
    tampered["ir"]["messages"][0]["fields"].append({"name": "evil", "typeName": "Str"})
    with pytest.raises(OrgBundleIntegrityError, match="contract_sha256 mismatch"):
        verify_bundle_integrity(tampered, ProofPolicy.DEV_BFS)

    # 3. Eager bindings validation catches invalid [threads].ttl_hours and [threads.compaction].strategy
    bad_toml = tmp_path / "bad.toml"
    bad_toml.write_text("[threads]\nttl_hours = -2.0\n", encoding="utf-8")
    with pytest.raises(OrgBindingsValidationError, match="ttl_hours"):
        AutoOrgLangGraphEngine(bundle, bad_toml)

    bad_comp = tmp_path / "bad_comp.toml"
    bad_comp.write_text('[threads.compaction]\nstrategy = "unknown_mode"\n', encoding="utf-8")
    with pytest.raises(OrgBindingsValidationError, match="strategy"):
        AutoOrgLangGraphEngine(bundle, bad_comp)

    # 4. Hot-swap: same contractSha256 + updated lawSha256 preserves live actor_states
    good_toml = tmp_path / "good.toml"
    good_toml.write_text('[tunables]\n"FraudRoute#0" = 0.85\n', encoding="utf-8")
    charges: list[str] = []
    with AutoOrgLangGraphEngine(
        bundle,
        good_toml,
        tools={"CardLedgerApi": lambda op, ctx, args: (charges.append(args["tx_id"]), "ok")[1]},
        approval_handler=lambda req: {"approved": True, "principal": "lead", "reason": "ok"},
    ) as eng:
        eng.submit_external("TX-1", "PaymentGateway", "FraudGateActor", "TransactionSubmitted", {"tx_id": "TX-1", "amount_usd": 100, "risk_score": 0.2})
        assert "TX-1" in eng.actor_states["FraudGateActor"]

        # Build a law-only v2 bundle (changed decision ceiling via .aorg) using CLI. `>=` keeps the compared constant, so
        # the derived domains (and the BFS state space) stay those of the shipped spec.
        v2_spec = tmp_path / "v2.aorg"
        v2_bundle_path = tmp_path / "v2.orgir.json"
        orig_src = (REPO_ROOT / "examples/SelfTuningFraudDesk/fraud-desk.aorg").read_text(encoding="utf-8")
        v2_spec.write_text(orig_src.replace("amount_usd > 5000", "amount_usd >= 5000"), encoding="utf-8")
        subprocess.run(
            ["dotnet", "run", "--no-build", "--project", str(REPO_ROOT / "src/core/AutoOrg.Cli/AutoOrg.Cli.csproj"), "--",
             "build", str(v2_spec), "-o", str(v2_bundle_path)],
            check=True, capture_output=True, text=True,
        )
        v2_bundle = json.loads(v2_bundle_path.read_text(encoding="utf-8"))
        ok, status = can_hot_swap(bundle, v2_bundle)
        assert ok and status == "HOT_SWAP_SAFE"

        eng.hot_swap_bundle(v2_bundle)
        # Live actor state preserved across hot-swap!
        assert "TX-1" in eng.actor_states["FraudGateActor"]
        assert eng.bundle["lawSha256"] == v2_bundle["lawSha256"]
        assert any(f["event_kind"] == "HOT_SWAP_LAW" for f in eng.flight_log)

        # Breaking contract change (new message) must be rejected by hot_swap_bundle
        v3_spec = tmp_path / "v3.aorg"
        v3_bundle_path = tmp_path / "v3.orgir.json"
        v3_spec.write_text(orig_src.replace("msg TransactionSettled(", "msg ExtraBreakingMsg(x: Int)\n  msg TransactionSettled("), encoding="utf-8")
        subprocess.run(
            ["dotnet", "run", "--no-build", "--project", str(REPO_ROOT / "src/core/AutoOrg.Cli/AutoOrg.Cli.csproj"), "--",
             "build", str(v3_spec), "-o", str(v3_bundle_path)],
            check=True, capture_output=True, text=True,
        )
        v3_bundle = json.loads(v3_bundle_path.read_text(encoding="utf-8"))
        with pytest.raises(OrgBundleIntegrityError, match="Contract mismatch"):
            eng.hot_swap_bundle(v3_bundle)


def test_engine_upgrades_a_running_legacy_crlf_bundle_to_the_same_spec_rebuilt(tmp_path: Path) -> None:
    from autoorg_core.bundle import compute_contract_sha256

    pre = json.loads((REPO_ROOT / "tests/fixtures/bundles/pre-certificate-desk.orgir.json").read_text(encoding="utf-8"))
    legacy, rebuilt = copy.deepcopy(pre), copy.deepcopy(pre)
    legacy["contractSha256"] = compute_contract_sha256(pre["ir"], newline="\r\n")
    rebuilt["contractSha256"] = compute_contract_sha256(pre["ir"])
    toml_path = tmp_path / "aorg.toml"
    toml_path.write_text("", encoding="utf-8")
    with AutoOrgLangGraphEngine(legacy, toml_path) as eng:
        eng.hot_swap_bundle(rebuilt)
        assert eng.bundle["contractSha256"] == rebuilt["contractSha256"]
        assert any(f["event_kind"] == "HOT_SWAP_LAW" for f in eng.flight_log)


def test_python_json_dir_recovers_canonical_actor_file(tmp_path: Path) -> None:
    from autoorg_core.actor_store import identity_digest
    bundle = _load_fraud_bundle()
    actors_dir = tmp_path / "actors" / identity_digest("FraudGateActor")
    actors_dir.mkdir(parents=True, exist_ok=True)
    dotnet_file = actors_dir / f"{identity_digest('FraudGateActor', 'TX-NET')}.actor.json"
    dotnet_file.write_text(json.dumps({
        "schema_version": 1,
        "actor_name": "FraudGateActor",
        "key": "TX-NET",
        "state": {
            "fields": {"settled": True, "settled_amount": 250, "pending_amount": 0, "approvals": []},
            "set_fields": ["approvals"], "processed_ids": ["env-dotnet-1"], "stashed_envelopes": [],
        },
        "pending_batches": [{
            "batch_id": "batch_external", "input_envelope_id": "env-dotnet-1", "correlation_id": "TX-NET",
            "created_at_utc": "2026-01-02T03:04:05Z", "law_sha256": bundle["lawSha256"],
            "memory_groups": [], "approval_fields": {"settled": True}, "replay_envelopes": [],
            "effects": [{
                "effect_id": "effect_external", "kind": "invoke_tool",
                "idempotency_key": "dotnet-idem-tx-net", "tool_name": "CardLedgerApi",
                "op_name": "settle_charge", "args": {"tx_id": "TX-NET", "amount_usd": 250},
            }],
        }],
    }), encoding="utf-8")

    toml_path = tmp_path / "aorg.toml"
    toml_path.write_text(f'[actors]\nbackend = "json_dir"\npath = "{(tmp_path / "actors").as_posix()}"\n', encoding="utf-8")
    settled: list[tuple[str, int, str]] = []

    with AutoOrgLangGraphEngine(
        bundle,
        toml_path,
        tools={"CardLedgerApi": lambda op, ctx, args: (settled.append((args["tx_id"], args["amount_usd"], ctx["idempotency_key"])), "ok")[1]},
    ) as eng:
        assert "TX-NET" in eng.actor_states["FraudGateActor"]
        recovered = eng.recover_pending_outboxes()
        assert recovered == 1
        assert settled == [("TX-NET", 250, "dotnet-idem-tx-net")]


def test_slack_teams_webhook_approval_broker_and_auto_wired_egress(tmp_path: Path) -> None:
    received_cards: list[dict] = []
    received_egress: list[tuple[str | None, dict]] = []

    class SinkHandler(BaseHTTPRequestHandler):
        def log_message(self, fmt: str, *args) -> None:
            pass

        def do_POST(self) -> None:
            raw = self.rfile.read(int(self.headers.get("Content-Length", "0")))
            body = json.loads(raw.decode("utf-8"))
            if self.path == "/notify":
                received_cards.append(body)
            elif self.path == "/egress":
                received_egress.append((self.headers.get("X-AutoOrg-Signature"), body))
            self.send_response(200)
            self.end_headers()

    srv = ThreadingHTTPServer(("127.0.0.1", 0), SinkHandler)
    port = srv.server_address[1]
    t = threading.Thread(target=srv.serve_forever, daemon=True)
    t.start()

    try:
        # 1. Teams Adaptive Card shape check
        teams_card = format_approval_card({"correlation_id": "TX-9", "actor": "FraudGateActor", "role": "RiskLead", "bound_hash": "TX-9"}, "teams")
        assert teams_card["attachments"][0]["content"]["type"] == "AdaptiveCard"

        # 2. Slack Block Kit broker + signed approval callback + auto-wired HMAC egress
        verifier = SignedApprovalVerifier("SelfTuningFraudDesk", "approval-secret-123", role_principals={"RiskLead": ["lead@example.com"]})
        broker = WebhookApprovalBroker(
            verifier,
            notify_webhook_url=f"http://127.0.0.1:{port}/notify",
            card_format="slack",
            timeout_sec=10.0,
        )
        bundle = _load_fraud_bundle()
        toml_path = tmp_path / "aorg.toml"
        toml_path.write_text('[tunables]\n"FraudRoute#0" = 0.85\n', encoding="utf-8")

        with AutoOrgLangGraphEngine(
            bundle,
            toml_path,
            tools={"CardLedgerApi": lambda op, ctx, args: "settled"},
            approval_handler=broker,
        ) as eng:
            egress = WebhookEgressDispatcher(f"http://127.0.0.1:{port}/egress", hmac_secret="egress-secret-999", engine=eng)

            # Dispatch a $7,000 transaction in a background thread so it parks on RiskLead
            done_evt = threading.Event()

            def _run() -> None:
                eng.submit_external("TX-BIG", "PaymentGateway", "FraudGateActor", "TransactionSubmitted",
                                    {"tx_id": "TX-BIG", "amount_usd": 7000, "risk_score": 0.2})
                done_evt.set()

            worker = threading.Thread(target=_run, daemon=True)
            worker.start()

            deadline = time.time() + 5.0
            while not broker.list_pending() and time.time() < deadline:
                time.sleep(0.02)
            assert len(broker.list_pending()) == 1
            assert len(received_cards) == 1
            assert received_cards[0]["blocks"][0]["type"] == "section"

            # Submit signed approval callback
            sig = verifier.sign("TX-BIG", "FraudGateActor", "RiskLead", "TX-BIG", "lead@example.com", True)
            ok, err = broker.submit_signed_decision({
                "correlationId": "TX-BIG",
                "actorName": "FraudGateActor",
                "roleName": "RiskLead",
                "boundHash": "TX-BIG",
                "approved": True,
                "principalId": "lead@example.com",
                "signatureHex": sig,
            })
            assert ok, err
            assert done_evt.wait(timeout=5.0)
            egress.flush(timeout_sec=5.0)
            assert not egress.errors
            assert len(received_egress) == 1
            assert received_egress[0][0] is not None
            assert received_egress[0][1]["msg_type"] == "TransactionSettled"

        # 3. SLA timeout returns default_reject
        fast_broker = WebhookApprovalBroker(verifier, timeout_sec=0.05)
        res = fast_broker.request_approval({"correlation_id": "TX-TIMEOUT", "actor": "FraudGateActor", "role": "RiskLead", "bound_hash": "TX-TIMEOUT"})
        assert res["approved"] is False
        assert res["principal"] == "sla-timeout"
    finally:
        srv.shutdown()
        srv.server_close()


def test_semantic_embedding_failure_offline_fallback_thread_delete_and_sse_drop_oldest(tmp_path: Path) -> None:
    def broken_embed(_text: str) -> list[float]:
        raise RuntimeError("embedding service 503")

    sem = FoundrySemanticMemoryBackend("KB", tmp_path / "kb.json", embed_fn=broken_embed, deployment="embed-3")
    with pytest.raises(RuntimeError, match="embedding service 503"):
        sem.write_or_append(None, "kubernetes pod crashloop recovery runbook", "ops")
    assert sem.read_all() == []
    sem = FoundrySemanticMemoryBackend("KB", tmp_path / "offline-kb.json")
    sem.write_or_append(None, "kubernetes pod crashloop recovery runbook", "ops")
    sem.write_or_append(None, "quarterly tax ledger reconciliation", "fin")
    hits = sem.query("kubernetes crashloop", top_k=1)
    assert hits == ["kubernetes pod crashloop recovery runbook"]

    # 2. ThreadStore.delete() on both InMemoryThreadStore and JsonDirThreadStore
    mem_ts = InMemoryThreadStore()
    mem_ts.save("AgentA", "k1", [{"role": "user", "content": "hi"}])
    mem_ts.delete("AgentA", "k1")
    assert mem_ts.load("AgentA", "k1") is None

    dir_ts = JsonDirThreadStore(tmp_path / "threads")
    dir_ts.save("AgentA", "k1", [{"role": "user", "content": "hi"}])
    dir_ts.delete("AgentA", "k1")
    assert dir_ts.load("AgentA", "k1") is None

    # 3. AutoOrgVisualizerServer.broadcast drops oldest event when subscriber queue is full
    bundle = _load_fraud_bundle()
    toml_path = tmp_path / "aorg.toml"
    toml_path.write_text('[tunables]\n"FraudRoute#0" = 0.85\n', encoding="utf-8")
    with AutoOrgLangGraphEngine(bundle, toml_path) as eng:
        viz = AutoOrgVisualizerServer(eng, port=0)
        q: queue.Queue[str] = queue.Queue(maxsize=2)
        viz._subscribers["test"] = q
        viz.broadcast("ev", {"n": 1})
        viz.broadcast("ev", {"n": 2})
        viz.broadcast("ev", {"n": 3})
        items = [json.loads(q.get_nowait())["payload"]["n"], json.loads(q.get_nowait())["payload"]["n"]]
        assert items == [2, 3]
        viz._server.server_close()
