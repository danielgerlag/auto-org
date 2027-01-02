"""Ensure live policy observations change when admission or decision behavior changes."""
from autoorg.tck_model import run_model
from autoorg_core.budget import CorrelationBudgetTracker
from test_phase3_enterprise import _build_bundle


def _run(tmp_path, model, actions, source):
    spec = tmp_path / "policy.aorg"
    spec.write_text(source)
    return run_model({"protocol": "3.0", "model": model, "actions": actions,
                      "bundle": _build_bundle(spec, tmp_path / "policy.json")})["events"]


def test_model_exposes_overspending_when_the_charge_is_free(tmp_path, monkeypatch):
    monkeypatch.setattr(CorrelationBudgetTracker, "_tool_price", lambda self, name: 0.0)
    events = _run(tmp_path, "distributed-budget", ["reserve", "compete", "control", "settle"], """
        org Budget version "1.0.0"
        msg Charge(id: Id)
        budget Cap { max_usd_per_correlation: 1.0 on_exceeded: halt }
        irreversible tool Ledger { charge(id: Id) -> Str }
        actor Desk[id: Id] {
          state { started = false }
          on c: Charge from Client { started = true call Ledger.charge(c.id) }
        }
    """)
    assert events == ["call=first", "reserved=0", "call=second", "allowed", "live",
                      "call=third", "independent=0", "spent=0", "reserved=0"]


def test_model_reads_actual_threshold_and_role_order(tmp_path):
    # A different threshold and reverse-alphabetical assignments would be hidden
    # if the adapter computed the answer or sorted the observed outbox.
    events = _run(tmp_path, "role-decisions", ["midpoint"], """
        org Roles version "1.0.0"
        msg Start(id: Id, n: Int)
        role Audit sla 8h timeout expire
        role Legal sla 8h timeout expire
        approval Check(id: Id) { prompt "Proceed?" }
        actor Desk[id: Id] {
          state { score: Float = 0.0 ready = false }
          on m: Start from Client {
            score = 0.000002
            ready = score >= 0.000002
            assign Check(id) -> Legal on_hash id
            assign Check(id) -> Audit on_hash id
          }
        }
    """)
    assert events == ["score=2", "ready", "Legal", "Audit"]
