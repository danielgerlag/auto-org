"""Standalone tests proving `autoorg-core` works cleanly with zero LangGraph/OpenAI/Azure dependencies."""
from __future__ import annotations

import json
from pathlib import Path
import sys

import autoorg_core
from autoorg_core import (
    InMemoryThreadStore,
    OrgEnvelope,
    ProofPolicy,
    PythonOrgStepKernel,
    build_topology,
    verify_bundle_integrity,
)

REPO_ROOT = Path(__file__).resolve().parents[4]
FRAUD_BUNDLE = REPO_ROOT / "examples/SelfTuningFraudDesk/langgraph/fraud-desk.orgir.json"


def test_autoorg_core_has_zero_framework_imports() -> None:
    assert "langgraph" not in sys.modules
    assert "openai" not in sys.modules
    assert "azure" not in sys.modules


def test_autoorg_core_verifies_bundle_runs_kernel_and_builds_topology() -> None:
    bundle = json.loads(FRAUD_BUNDLE.read_text(encoding="utf-8"))
    verify_bundle_integrity(bundle, ProofPolicy.DEV_BFS)

    kernel = PythonOrgStepKernel(bundle, {"FraudRoute#0": 0.50})
    st0 = kernel.create_initial_state("FraudGateActor")
    env = OrgEnvelope("e1", "TX-1", "PaymentGateway", "FraudGateActor", "TransactionSubmitted", {"tx_id": "TX-1", "amount_usd": 200, "risk_score": 0.60})
    step = kernel.begin_turn("FraudGateActor", "TX-1", st0, env).advance()
    assert step["outcome"] == "committed"
    assert step["decisions_evaluated"] == [{"decision": "FraudRoute", "result": "HumanReview"}]
    assert any(o["kind"] == "request_approval" and o["role"] == "RiskLead" for o in step["outbox"])

    topo = build_topology(bundle)
    assert topo["orgName"] == "SelfTuningFraudDesk"
    assert any(e["label"] == "curate" for e in topo["edges"])

    ts = InMemoryThreadStore()
    ts.save("Agent", "k1", [{"role": "user", "content": "hello"}])
    assert ts.load("Agent", "k1") == [{"role": "user", "content": "hello"}]
    ts.delete("Agent", "k1")
    assert ts.load("Agent", "k1") is None
    assert hasattr(autoorg_core, "ShadowEvaluationRunner")
