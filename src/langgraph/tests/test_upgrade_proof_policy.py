"""An engine holds every later bundle to the proof policy and the keys it was created with."""
from __future__ import annotations

import json
from copy import deepcopy
from pathlib import Path

import pytest

from autoorg import AutoOrgLangGraphEngine
from autoorg_core.bundle import OrgBundleIntegrityError, ProofPolicy, compute_law_sha256, verify_bundle_integrity

FIXTURES = Path(__file__).resolve().parents[2] / "python/autoorg-core/tests/fixtures"


@pytest.mark.parametrize("upgrade", ["hot_swap_bundle", "upgrade_bundle"])
def test_a_strict_engine_only_takes_bundles_its_keys_prove(tmp_path, monkeypatch, upgrade):
    # Only the engine's own key can make the bundle acceptable.
    monkeypatch.delenv("AORG_PROOF_TRUSTED_KEYS", raising=False)
    signed = json.loads((FIXTURES / "cert-desk.signed.orgir.json").read_text(encoding="utf-8"))
    unproven = deepcopy(signed)
    unproven["ir"]["version"] = "2.0.0"
    unproven["lawSha256"] = compute_law_sha256(unproven["ir"])
    unproven["attestation"] = {"tier": "dev_bfs", "passed": True}
    verify_bundle_integrity(unproven, ProofPolicy.DEV_BFS)

    bindings = tmp_path / "bindings.toml"
    bindings.write_text("", encoding="utf-8")
    with AutoOrgLangGraphEngine(signed, bindings, proof_policy=ProofPolicy.STRICT_FORMAL,
                                proof_trusted_keys=[(FIXTURES / "cert-desk.pub.pem").read_text(encoding="utf-8")]) as engine:
        engine.submit_external("P1", "Client", "PayActor", "Pay", {"id": "P1", "amount": 10}, envelope_id="e1")
        before = deepcopy(engine.actor_states["PayActor"]["P1"])

        with pytest.raises(OrgBundleIntegrityError, match="strict_formal"):
            getattr(engine, upgrade)(unproven)
        assert engine.bundle is signed
        assert engine.actor_states["PayActor"]["P1"] == before

        again = deepcopy(signed)
        getattr(engine, upgrade)(again)
        assert engine.bundle is again
        assert engine.actor_states["PayActor"]["P1"].fields == {"total": 10}
