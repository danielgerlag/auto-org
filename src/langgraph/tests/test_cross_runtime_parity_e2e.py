"""Run the same actor conformance fixture through both live runtime adapters."""
import json
from pathlib import Path
import subprocess
import sys

import pytest

CLI = Path(__file__).resolve().parents[3] / "src" / "core" / "AutoOrg.Cli"


def test_compiled_match_and_shared_action_pay_only_after_the_required_approval(tmp_path):
    from autoorg import AutoOrgLangGraphEngine
    from autoorg_core.bundle import OrgBundleIntegrityError, verify_bundle_integrity

    source = CLI.parents[2] / "examples" / "learning-curve" / "02-human-gate.aorg"
    output = tmp_path / "gate.orgir.json"
    subprocess.run(
        ["dotnet", "run", "--no-build", "--project", str(CLI), "--", "build", str(source), "-o", str(output)],
        check=True, timeout=90,
    )
    bundle = json.loads(output.read_bytes())
    assert bundle["bundleVersion"] == "1.1"
    verify_bundle_integrity(bundle)
    role = bundle["ir"]["roles"][0]
    original_sla = role["slaDuration"]
    role["slaDuration"] = "1m"
    with pytest.raises(OrgBundleIntegrityError, match="law_sha256 mismatch"):
        verify_bundle_integrity(bundle)
    role["slaDuration"] = original_sla

    bindings = tmp_path / "aorg.toml"
    bindings.write_text('[actors]\nbackend = "in_memory"\n')
    payments = []
    with AutoOrgLangGraphEngine(
        bundle, bindings,
        tools={"PayoutApi": lambda op, ctx, args: payments.append((op, args["claim_id"], args["amount_usd"])) or "OK"},
    ) as engine:
        for key, amount, approved in (("auto", 50, None), ("declined", 51, False), ("accepted", 80, True)):
            engine.submit_external(key, "Employee", "ExpenseGateActor", "ExpenseClaim",
                                   {"claim_id": key, "amount_usd": amount}, f"claim-{key}")
            if approved is not None:
                assert payments == [("transfer", "auto", 50)]
                assert len(engine.pending_role_task_requests(key)) == 1
                engine.submit_external(f"repeat-{key}", "Employee", "ExpenseGateActor", "ExpenseClaim",
                                       {"claim_id": key, "amount_usd": 300}, f"another-{key}")
                assert not engine.pending_role_task_requests(f"repeat-{key}")
                engine.resume_role_task(key, {"response": {"approved": approved}, "principal": "reviewer"})
                assert engine.actor_states["ExpenseGateActor"][key].fields["pending_usd"] == 0
        assert payments == [("transfer", "auto", 50), ("transfer", "accepted", 80)]


def test_actor_features_certify_across_runtimes():
    def certify(*target):
        result = subprocess.run(
            ["dotnet", "run", "--no-build", "--project", str(CLI), "--",
             "certify", *target, "--suite", "actor-features", "--json"],
            capture_output=True, text=True, timeout=90,
        )
        assert result.returncode == 0, result.stdout + result.stderr
        report = json.loads(result.stdout)
        assert report["passed"]
        return {c["id"]: c["detail"] for c in report["suites"][0]["checks"]}

    dotnet = certify("--builtin", "dotnet")
    python = certify("--adapter", f'"{sys.executable}" -m autoorg.tck_adapter')
    for check in ("11.3", "11.4", "11.5", "11.7", "11.8", "11.9", "11.10", "11.11", "11.12", "11.13"):
        assert python[check] == dotnet[check]


@pytest.mark.parametrize("task", [
    'approval Check(id: Id) { prompt "Proceed?" }',
    'task Check(id: Id) { prompt "Proceed?" response { approved: Bool } authorizes when approved }',
])
def test_assured_precedence_accepts_task_payloads_in_both_runtimes(tmp_path, task):
    from autoorg_core import verify_bundle_integrity

    source = tmp_path / "task-gate.aorg"
    source.write_text("""
        org TaskGate version "1.0.0"
        msg Ask(id: Id)
        msg Done(id: Id, role: Str, principal: Str, hash: Hash, approved: Bool)
        TASK
        role Reviewer sla 24h timeout expire
        actor Desk[id: Id] {
          state { opened = false closed = false }
          on a: Ask from Client {
            require !opened
            opened = true
            assign Check(id) -> Reviewer on_hash id
          }
          on r: Check from Reviewer {
            require opened && !closed && r.approved
            closed = true
            emit Done(id, r.role, r.principal, r.hash, r.approved) -> External
          }
        }
        verify Flow {
          bounds { Id: {"D1"} }
          input Client: Ask -> Desk
          temporal TaskAfterRequest: Check must_be_preceded_by Ask matching id
          temporal DoneAfterTask: Done must_be_preceded_by Check matching id, role, principal, hash, approved
        }
        assurance Production { require no_vacuity }
        """.replace("TASK", task), encoding="utf-8")
    bundle = tmp_path / "task-gate.orgir.json"
    key = tmp_path / "proof"

    def aorg(*args):
        response = subprocess.run(
            ["dotnet", "run", "--no-build", "--project", str(CLI), "--", *map(str, args)],
            capture_output=True, text=True, timeout=90,
        )
        assert response.returncode == 0, response.stdout + response.stderr

    aorg("keygen", "-o", key)
    aorg("build", source, "-o", bundle, "--strict", "--sign-key", key.with_suffix(".key.pem"))
    public_key = key.with_suffix(".pub.pem")
    aorg("verify-bundle", bundle, "--trusted-key", public_key)
    verify_bundle_integrity(json.loads(bundle.read_bytes()), "strict_formal",
                            trusted_keys=[public_key.read_text(encoding="utf-8")])


@pytest.mark.parametrize("name", ["len", "count", "size"])
def test_string_length_uses_utf16_but_lists_count_elements(name):
    from autoorg_core.kernel import eval_expr

    def measure(value):
        return eval_expr({"$type": "call", "funcName": name, "args": [{"$type": "lit", "value": value}]}, {})

    assert measure("a\U0001F600") == 3
    assert measure(["a", "\U0001F600"]) == 2