"""Phase 2 parity tests: Quarantine Curation, Bounded Learn Loop, and Shadow Mode in `autoorg-langgraph`."""
from __future__ import annotations

import json
from pathlib import Path
import subprocess
import threading

from autoorg import AutoOrgLangGraphEngine, optimize_tunables


SPEC_WITH_LEARN_AND_CURATE = """
org PyPlasticityOrg version "1.2.0"
  msg ReviewReq(req_id: Id, score: Float)
  msg CurateReq(req_id: Id, note: Str)
  msg VerdictOut(req_id: Id, verdict: Str)

  irreversible tool ActionApi {
    commit_auto(req_id: Id) -> Str
  }

  memory Playbook: kv Internal
  group OpsGroup { Playbook: read | propose | curate }

  decision RiskGate(score: Float) -> Str first {
    score >= tunable(0.80, 0.40..0.90) => "Escalate"
    else                               => "Auto"
  }

  role OpsLead sla 2h timeout expire

  actor GateActor[req_id: Id] {
    memory OpsGroup
    state { done: Bool = false }

    on r: ReviewReq from Client {
      require !done
      let v = RiskGate(r.score)
      done = true
      if v == "Auto" {
        call ActionApi.commit_auto(req_id)
      }
      emit VerdictOut(req_id, v) -> External
    }

    on c: CurateReq from OpsLead {
      curate Playbook(c.note)
    }
  }

  extern score_of(req_id: Id) -> Float

  stateless actor Scorer {
    on c: CurateReq from Client {
      let score = extern score_of(c.req_id)
      emit VerdictOut(c.req_id, RiskGate(score)) -> External
    }
  }

  learn TuneRiskGate {
    targets: [RiskGate#0]
    evaluator: frozen("eval/golden.jsonl")
    metric: accuracy
    step_size: 0.05
    require_approval: OpsLead
  }

  verify SafetyProof {
    bounds { Id: {"R1"} score: {0.2, 0.95} max_mailboxes: 2 max_agent_steps: 1 }
    input Client: ReviewReq -> GateActor
    invariant AlwaysFinishes: forall g in GateActor: (g.done || !g.done)
  }
"""

REPO_ROOT = Path(__file__).resolve().parents[3]


def _build_bundle(tmp_path: Path) -> tuple[Path, dict]:
    spec_path = tmp_path / "plasticity.aorg"
    bundle_path = tmp_path / "plasticity.orgir.json"
    spec_path.write_text(SPEC_WITH_LEARN_AND_CURATE, encoding="utf-8")
    proc = subprocess.run(
        ["dotnet", "run", "--no-build", "--project", str(REPO_ROOT / "src/core/AutoOrg.Cli/AutoOrg.Cli.csproj"), "--",
         "build", str(spec_path), "-o", str(bundle_path)],
        capture_output=True, text=True, check=True,
    )
    assert proc.returncode == 0
    return bundle_path, json.loads(bundle_path.read_text(encoding="utf-8"))


def test_python_in_spec_curate_and_per_entry_curation(tmp_path: Path) -> None:
    _, bundle = _build_bundle(tmp_path)
    bindings = tmp_path / "aorg.toml"
    bindings.write_text(f"""
[memories.Playbook]
backend = "json_kv"
path = "{(tmp_path / 'playbook.json').as_posix()}"
""", encoding="utf-8")

    with AutoOrgLangGraphEngine(bundle, bindings, tools={"ActionApi": lambda op, ctx, args: "ok"}) as eng:
        eng.memory.get_shared_backend("Playbook").propose("rule-alpha", "Worker")
        eng.memory.get_shared_backend("Playbook").propose("rule-beta", "Worker")
        eng.memory.get_shared_backend("Playbook").propose("rule-gamma", "Worker")
        assert len(eng.memory.peek_staged("Playbook")) == 3

        # 1. In-spec `curate Playbook(c.note)` promotes matching entry
        eng.submit_external("c1", "OpsLead", "GateActor", "CurateReq", {"req_id": "c1", "note": "rule-beta"})
        assert any("rule-beta" in e for e in eng.memory.peek_canonical("Playbook"))
        assert len(eng.memory.peek_staged("Playbook")) == 2

        # 2. Per-entry discard index 0 (rule-alpha) and promote remaining index 0 (rule-gamma)
        eng.memory.curate_staged_at_index("Playbook", 0, promote=False)
        eng.memory.curate_staged_at_index("Playbook", 0, promote=True)
        assert len(eng.memory.peek_staged("Playbook")) == 0
        canonical = eng.memory.peek_canonical("Playbook")
        assert any("rule-gamma" in e for e in canonical)
        assert not any("rule-alpha" in e for e in canonical)


def test_python_bounded_learn_loop_within_proven_intervals(tmp_path: Path) -> None:
    _, bundle = _build_bundle(tmp_path)
    trace_path = tmp_path / "flight.jsonl"
    labels_path = tmp_path / "labels.jsonl"

    traces = [
        {"envelopeId": "e1", "correlationId": "r1", "sender": "Client", "target": "GateActor", "msgType": "ReviewReq", "payload": {"req_id": "r1", "score": 0.30}},
        {"envelopeId": "e2", "correlationId": "r2", "sender": "Client", "target": "GateActor", "msgType": "ReviewReq", "payload": {"req_id": "r2", "score": 0.55}},
        {"envelopeId": "e3", "correlationId": "r3", "sender": "Client", "target": "GateActor", "msgType": "ReviewReq", "payload": {"req_id": "r3", "score": 0.65}},
        {"envelopeId": "e4", "correlationId": "r4", "sender": "Client", "target": "GateActor", "msgType": "ReviewReq", "payload": {"req_id": "r4", "score": 0.85}},
    ]
    labels = [
        {"correlationId": "r1", "expectedVerdict": "Auto"},
        {"correlationId": "r2", "expectedVerdict": "Escalate"},
        {"correlationId": "r3", "expectedVerdict": "Escalate"},
        {"correlationId": "r4", "expectedVerdict": "Escalate"},
    ]
    trace_path.write_text("\n".join(json.dumps(t) for t in traces) + "\n", encoding="utf-8")
    labels_path.write_text("\n".join(json.dumps(l) for l in labels) + "\n", encoding="utf-8")

    result = optimize_tunables(bundle, trace_path, labels_path, baseline_overrides={"RiskGate#0": 0.80}, step_size=0.05)
    assert result.zero_contract_violations is True
    assert result.baseline_score == 0.5
    assert result.candidate_score == 1.0
    assert 0.40 <= result.candidate_tunables["RiskGate#0"] <= 0.55
    assert len(result.diffs) == 2


def test_learn_runs_a_retried_stateless_turn_again(tmp_path: Path) -> None:
    _, bundle = _build_bundle(tmp_path)
    trace_path, labels_path = tmp_path / "flight.jsonl", tmp_path / "golden.jsonl"
    trace_path.write_text("".join(json.dumps({
        "envelopeId": "e1", "correlationId": "r1", "sender": "Client", "target": "Scorer", "msgType": "CurateReq",
        "payload": {"req_id": "r1", "note": ""}, "effectResults": [score]}) + "\n" for score in (0.2, 0.95)), encoding="utf-8")
    labels_path.write_text(json.dumps({"correlationId": "r1", "expectedVerdict": "Escalate"}) + "\n", encoding="utf-8")

    assert optimize_tunables(bundle, trace_path, labels_path).baseline_score == 1.0


def test_python_shadow_mode_zero_side_effects_and_cross_runtime_report(tmp_path: Path) -> None:
    _, bundle = _build_bundle(tmp_path)
    cand_toml = tmp_path / "candidate.toml"
    diff_log = tmp_path / "shadow-diff.jsonl"
    bindings = tmp_path / "aorg.toml"

    cand_toml.write_text('[tunables]\n"RiskGate#0" = 0.50\n', encoding="utf-8")
    bindings.write_text(f"""
[tunables]
"RiskGate#0" = 0.80

[shadow]
tunables_file = "{cand_toml.as_posix()}"
divergence_log = "{diff_log.as_posix()}"
sample_rate = 1.0
""", encoding="utf-8")

    tool_calls: list[dict] = []

    def action_api(op: str, ctx: dict, args: dict) -> str:
        tool_calls.append({"op": op, "args": args})
        return "committed"

    with AutoOrgLangGraphEngine(bundle, bindings, tools={"ActionApi": action_api}) as eng:
        eng.submit_external("s1", "Client", "GateActor", "ReviewReq", {"req_id": "s1", "score": 0.65})
        eng.submit_external("s2", "Client", "GateActor", "ReviewReq", {"req_id": "s2", "score": 0.30})

        assert len(tool_calls) == 2  # Primary only, zero shadow side effects
        assert eng.shadow_runner is not None
        assert len(eng.shadow_runner.records) == 2
        assert eng.shadow_runner.records[0]["Diverged"] is True
        assert eng.shadow_runner.records[1]["Diverged"] is False

    # Cross-runtime verification: feed Python shadow-diff.jsonl into `.NET aorg shadow-report`
    proc = subprocess.run(
        ["dotnet", "run", "--no-build", "--project", str(REPO_ROOT / "src/core/AutoOrg.Cli/AutoOrg.Cli.csproj"), "--",
         "shadow-report", str(diff_log)],
        capture_output=True, text=True, check=True,
    )
    assert "Sampled turns : 2" in proc.stdout
    assert "Diverged turns: 1 (50.0%)" in proc.stdout
    assert "[DIVERGED] corr=s1" in proc.stdout


def test_viz_ui_html_stays_synced_with_dotnet_ui_html() -> None:
    dotnet_ui = (REPO_ROOT / "src/core/AutoOrg.Visualizer/ui.html").read_bytes()
    python_ui = (REPO_ROOT / "src/python/autoorg-core/autoorg_core/viz_ui.html").read_bytes()
    assert dotnet_ui == python_ui


def test_python_review_regressions_topology_curate_edge_and_shadow_sample_rate_validation(tmp_path: Path) -> None:
    import pytest
    from autoorg import build_topology
    from autoorg.bindings import OrgBindingsValidationError, parse_bindings

    _, bundle = _build_bundle(tmp_path)

    # 1. Python build_topology includes `curate` edge matching .NET OrgTopologyBuilder
    topo = build_topology(bundle)
    assert any(e["source"] == "GateActor" and e["target"] == "Playbook" and e["label"] == "curate" for e in topo["edges"])

    # 2. Invalid [shadow].sample_rate (NaN or > 1.0) raises OrgBindingsValidationError
    with pytest.raises(OrgBindingsValidationError):
        parse_bindings({"shadow": {"sample_rate": float("nan")}})
    with pytest.raises(OrgBindingsValidationError):
        parse_bindings({"shadow": {"sample_rate": 1.5}})


def test_the_shadow_sees_what_interleaved_turns_changed(tmp_path: Path) -> None:
    source, same, bindings = tmp_path / "rebase.aorg", tmp_path / "same.orgir.json", tmp_path / "rebase.toml"
    source.write_text("""
org ShadowRebase version "1.0.0"
msg Ask(id: Id)
msg Open(id: Id)
msg Yes(id: Id)
msg No(id: Id)
readonly tool Lookup { peek(id: Id) -> Str }
reentrant actor Gate[id: Id] {
  state { open: Bool = false }
  on a: Ask from Client {
    let hit = call Lookup.peek(a.id)
    if open { emit Yes(a.id) -> External } else { emit No(a.id) -> External }
  }
  on o: Open from Client { open = true }
}
""", encoding="utf-8")
    subprocess.run(["dotnet", "run", "--no-build", "--project", str(REPO_ROOT / "src/core/AutoOrg.Cli"), "--",
                    "build", str(source), "-o", str(same)], check=True, timeout=90)
    bindings.write_text(f'[shadow]\nbundle = "{same.as_posix()}"\n', encoding="utf-8")
    entered, release = threading.Event(), threading.Event()

    def lookup(*_):
        entered.set()
        assert release.wait(10)
        return "hit"

    def tell(kind):
        engine.submit_external("K", "Client", "Gate", kind, {"id": "K"}, kind)

    with AutoOrgLangGraphEngine(json.loads(same.read_bytes()), bindings, proof_policy="unsafe_unverified",
                                tools={"Lookup": lookup}) as engine:
        asking = threading.Thread(target=tell, args=("Ask",))
        asking.start()
        assert entered.wait(10)
        tell("Open")
        release.set()
        asking.join(10)
        assert [output["msg_type"] for output in engine.external_outputs] == ["Yes"]
        assert [record["Diverged"] for record in engine.shadow_runner.records] == [False, False]
