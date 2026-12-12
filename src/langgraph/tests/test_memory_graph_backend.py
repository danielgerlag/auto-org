"""Tests for `MemoryGraphMemoryBackend` (`danielgerlag/memory-graph` Git-backed Markdown graph)."""
from __future__ import annotations

import json
from pathlib import Path
import subprocess
import sys

import pytest

from autoorg import (
    AutoOrgLangGraphEngine,
    GitMemoryGraphBackend,
    OrgSecurityViolationError,
    ProofPolicy,
    ScopedMemoryBroker,
    load_bindings,
)

REPO_ROOT = Path(__file__).resolve().parents[3]


def _find_real_memory_graph() -> tuple[str | None, str | None]:
    home = Path.home()
    scripts = [
        home / "dev" / "memory-graph" / "memory-graph" / "scripts" / "memory_graph.py",
        home / ".copilot" / "skills" / "memory-graph" / "scripts" / "memory_graph.py",
        home / ".copilot" / "installed-plugins" / "memory-graph-skill" / "memory-graph" / "skills" / "memory-graph" / "scripts" / "memory_graph.py",
    ]
    script = next((p for p in scripts if p.is_file()), None)
    if script is None:
        return (None, None)
    skill_dir = script.parent.parent
    parent_dir = skill_dir.parent
    pys = [
        skill_dir / ".venv" / "bin" / "python",
        parent_dir / ".venv" / "bin" / "python",
    ]
    py = next((p for p in pys if p.is_file()), None)
    return (str(py), str(script)) if py else (None, None)


def _build_bundle(aorg_path: Path, out_path: Path) -> dict:
    subprocess.run(
        ["dotnet", "run", "--no-build", "--project", str(REPO_ROOT / "src/core/AutoOrg.Cli"), "--", "build", str(aorg_path), "-o", str(out_path)],
        capture_output=True,
        text=True,
        check=True,
    )
    return json.loads(out_path.read_text(encoding="utf-8"))


_GRAPH_SPEC = """
org PyGraphOrg version "1.0.0" {
  msg CurateFact(fact: Str)

  memory OrgKnowledge : graph { classification: Internal }

  memory_group OpsReadPropose {
    OrgKnowledge: read | propose
  }

  memory_group OpsCurator {
    OrgKnowledge: read | write | curate
  }

  role Steward {
    sla: 2h on_timeout -> default_reject
  }

  actor CuratorActor {
    memory_groups: [OpsCurator]
    state { curated_count: Int = 0 }
    on c: CurateFact from Steward {
      curate OrgKnowledge(c.fact)
      curated_count = curated_count + 1
    }
  }

  verify V {
    bounds { fact: {"f1"} MaxMailboxes: {2} MaxAgentSteps: {1} }
    world_emit Steward : CurateFact -> CuratorActor
    invariant Ok: always forall c in CuratorActor: c.curated_count >= 0
  }
}
"""


def test_python_memory_graph_portable_stub_crud_quarantine_and_acls(tmp_path: Path):
    stub = tmp_path / "stub_mg.py"
    stub.write_text(
        """
import json, sys, uuid
from pathlib import Path

args = sys.argv[1:]
ri = args.index("--root")
root = Path(args[ri + 1])
rest = args[ri + 2:]
cmd = rest[0]
db = root / "stub.json"

def load():
    return json.loads(db.read_text()) if db.exists() else {"nodes": {}}
def save(d):
    root.mkdir(parents=True, exist_ok=True)
    (root / ".git").mkdir(exist_ok=True)
    db.write_text(json.dumps(d))

if cmd == "init":
    save(load())
    print(json.dumps({"state": "initialized", "commit": "0" * 40}))
elif cmd == "create":
    req = json.loads(sys.stdin.read())
    d = load()
    nid = str(uuid.uuid4())
    rev = uuid.uuid4().hex
    d["nodes"][nid] = {
        "id": nid, "label": req["label"], "kind": req.get("kind", "claim"),
        "scope": req.get("scope", ""), "body": req.get("body", ""),
        "tags": req.get("tags", []), "edges": [], "revision": rev,
    }
    save(d)
    print(json.dumps({"state": "accepted", "commit": rev, "receipt": {"node_ids": [nid]}}))
elif cmd == "find":
    d = load()
    q, kind, scope = "", None, None
    i = 1
    while i < len(rest):
        if rest[i] == "--kind": kind = rest[i+1]; i += 2
        elif rest[i] == "--scope": scope = rest[i+1]; i += 2
        else: q = rest[i].lower(); i += 1
    res = [
        {"id": n["id"], "label": n["label"], "kind": n["kind"], "scope": n["scope"], "revision": n["revision"]}
        for n in d["nodes"].values()
        if (not scope or n["scope"] == scope)
        and (not kind or n["kind"] == kind)
        and (not q or q in (n["label"] + " " + n["body"]).lower())
    ]
    print(json.dumps({"results": res}))
elif cmd == "show":
    n = load()["nodes"][rest[1]]
    print(json.dumps({"body": n["body"], "revision": n["revision"], "node": n}))
elif cmd == "link":
    req = json.loads(sys.stdin.read())
    d = load()
    n = d["nodes"][req["id"]]
    assert n["revision"] == req["expected_revision"]
    n["edges"].append(req["edge"])
    n["revision"] = uuid.uuid4().hex
    save(d)
    print(json.dumps({"state": "accepted", "commit": n["revision"]}))
elif cmd == "neighbors":
    n = load()["nodes"][rest[1]]
    print(json.dumps({"results": [{"id": e["to"]} for e in n["edges"]]}))
""",
        encoding="utf-8",
    )

    spec_path = tmp_path / "org.aorg"
    spec_path.write_text(_GRAPH_SPEC, encoding="utf-8")
    bundle = _build_bundle(spec_path, tmp_path / "org.orgir.json")

    store_dir = tmp_path / "graph-store"
    bindings_path = tmp_path / "aorg.dev.toml"
    bindings_path.write_text(
        f"""
[memories.OrgKnowledge]
backend = "git_memory_graph"
path = "{store_dir.as_posix()}"
python = "{Path(sys.executable).as_posix()}"
script = "{stub.as_posix()}"
scope = "ops"
node_kind = "claim"
""",
        encoding="utf-8",
    )

    cfg = load_bindings(bindings_path)
    broker = ScopedMemoryBroker(bundle, cfg.get("memories"), base_dir=tmp_path)
    mg = broker.get_shared_backend("OrgKnowledge")
    assert isinstance(mg, GitMemoryGraphBackend)
    assert mg.read_all() == []

    id1, _ = mg.create_node("Policy A", "Always verify invoices before payout", "seed")
    id2, _ = mg.create_node("Finance Team", "Owns invoice policy", "seed")
    mg.link_nodes(id1, "owned_by", id2)
    assert [n.id for n in mg.get_neighbors(id1, direction="out", edge_label="owned_by")] == [id2]

    hits = broker.query_canonical("AgentA", [{"groupName": "OpsReadPropose", "attenuatedPerms": None}], "OrgKnowledge", "invoices")
    assert any("verify invoices" in h and f"owned_by->{id2}" in h for h in hits)

    with pytest.raises(OrgSecurityViolationError):
        broker.write_canonical("AgentA", [{"groupName": "OpsReadPropose", "attenuatedPerms": None}], "OrgKnowledge", "k", "forbidden")

    broker.propose("AgentA", [{"groupName": "OpsReadPropose", "attenuatedPerms": None}], "OrgKnowledge", "Candidate fact 1")
    broker.propose("AgentA", [{"groupName": "OpsReadPropose", "attenuatedPerms": None}], "OrgKnowledge", "Candidate fact 2")
    assert not (store_dir / "staged.json").exists()
    assert len(ScopedMemoryBroker(bundle, cfg.get("memories"), base_dir=tmp_path).peek_staged("OrgKnowledge")) == 2

    promoted = broker.curate_staged_at_index("OrgKnowledge", 0, promote=True)
    assert promoted == 1
    assert len(broker.peek_staged("OrgKnowledge")) == 1
    assert any("Candidate fact 1" in e for e in mg.read_all())


def test_python_memory_graph_live_real_git_store_and_actor_curate(tmp_path: Path):
    py_exe, script = _find_real_memory_graph()
    if not py_exe or not script:
        pytest.skip("danielgerlag/memory-graph not installed locally")

    spec_path = tmp_path / "org.aorg"
    spec_path.write_text(_GRAPH_SPEC, encoding="utf-8")
    bundle = _build_bundle(spec_path, tmp_path / "org.orgir.json")

    store_dir = tmp_path / "live-graph-repo"
    bindings_path = tmp_path / "aorg.dev.toml"
    bindings_path.write_text(
        f"""
[memories.OrgKnowledge]
backend = "git_memory_graph"
path = "{store_dir.as_posix()}"
python = "{Path(py_exe).as_posix()}"
script = "{Path(script).as_posix()}"
scope = "ops"
node_kind = "claim"
""",
        encoding="utf-8",
    )

    with AutoOrgLangGraphEngine(bundle, bindings_path, proof_policy=ProofPolicy.DEV_BFS) as eng:
        mg = eng.memory.get_shared_backend("OrgKnowledge")
        assert isinstance(mg, GitMemoryGraphBackend)

        id1, c1 = mg.create_node("Deployment Gate", "All releases require TCK 37/37 pass", "seed")
        id2, _ = mg.create_node("Release Pipeline", "GitHub Actions release.yml", "seed")
        assert len(c1) == 40
        link_c = mg.link_nodes(id1, "enforced_by", id2)
        assert len(link_c) == 40
        assert any(n.id == id2 for n in mg.get_neighbors(id1, direction="out", edge_label="enforced_by"))

        # Unlink + supersede + review on live Git store
        unlink_c = mg.unlink_nodes(id1, "enforced_by", id2)
        assert len(unlink_c) == 40
        assert mg.get_neighbors(id1, direction="out", edge_label="enforced_by") == []

        id1_v2, sup_c = mg.supersede_node(id1, "Deployment Gate v2", "All releases require TCK 37/37 + Z3", "steward", "https://example.internal/gate")
        assert len(sup_c) == 40 and id1_v2 != id1
        assert any("superseded" in item and id1 in item for item in mg.list_review_items())

        # Propose -> actor `curate` promotes into real Git commit
        eng.memory.propose("AgentA", [{"groupName": "OpsReadPropose", "attenuatedPerms": None}], "OrgKnowledge", "Never ship unverified tunables")
        assert not any("unverified tunables" in e for e in mg.read_all())

        eng.submit_external("C-1", "Steward", "CuratorActor", "CurateFact", {"fact": "Never ship unverified tunables"}, envelope_id="e-cur-1")
        assert eng.memory.peek_staged("OrgKnowledge") == []
        assert any("unverified tunables" in e for e in mg.query("tunables"))

    # Confirm real memory-graph `diagnose` passes cleanly with zero untracked pollution
    diag = subprocess.run([py_exe, script, "--root", str(store_dir), "diagnose"], capture_output=True, text=True, check=True)
    diag_data = json.loads(diag.stdout)
    assert diag_data["valid"] is True
    assert diag_data["errors"] == []


def test_python_opt_in_graph_capabilities_matrix(tmp_path: Path):
    from autoorg import register_memory_backend
    from autoorg_core.memory_backends import InMemoryStoreBackend

    class TraversalOnlyBackend(InMemoryStoreBackend):
        def query_filtered(self, query_text=None, kind=None, tag=None, top_k=5):
            return ["filtered-hit"]

        def get_neighbors(self, node_id, direction="both", edge_label=None, depth=1):
            return []

    spec_src = """
org PyOptInGraphOrg version "1.0.0" {
  msg Ask(q: Str)
  msg Done(a: Str)
  memory Knowledge : graph { classification: Internal }
  memory_group ReaderGrp { Knowledge: read | propose }
  memory_group WriterGrp { Knowledge: read | write }
  role Admin { sla: 1h on_timeout -> default_reject }
  agent ReaderAgent {
    harness { model: tier("fast"), max_turns: 2 }
    memory_groups: [ReaderGrp]
    receives: [Ask]
    emits: [Done -> External]
    escalates_to: Admin
    directive: "read"
  }
  agent WriterAgent {
    harness { model: tier("fast"), max_turns: 2 }
    memory_groups: [WriterGrp]
    receives: [Ask]
    emits: [Done -> External]
    escalates_to: Admin
    directive: "write"
  }
}
"""
    spec_path = tmp_path / "optin.aorg"
    spec_path.write_text(spec_src, encoding="utf-8")
    bundle = _build_bundle(spec_path, tmp_path / "optin.orgir.json")

    # 1. Default in_memory backend -> 0 graph_* tools
    b_inmem = tmp_path / "inmem.toml"
    b_inmem.write_text('[models.tiers.fast]\ndeployment = "gpt-5.4-mini"\n', encoding="utf-8")
    with AutoOrgLangGraphEngine(bundle, b_inmem, proof_policy=ProofPolicy.DEV_BFS) as eng:
        wtools = eng.agent_runner.get_shared_memory_tool_names("WriterAgent")
        assert "query_memory_Knowledge" in wtools
        assert "write_memory_Knowledge" in wtools
        assert "graph_neighbors_Knowledge" not in wtools
        assert "graph_link_Knowledge" not in wtools
        assert "graph_supersede_Knowledge" not in wtools
        with pytest.raises(NotImplementedError):
            eng.memory.link_graph_nodes("WriterAgent", [{"groupName": "WriterGrp", "attenuatedPerms": None}], "Knowledge", "a", "rel", "b")

    # 2. Partial traversal-only backend -> graph_neighbors_ only
    register_memory_backend("test_py_traversal_only", lambda name, kind, cfg, root, ef: TraversalOnlyBackend(name, kind))
    b_partial = tmp_path / "partial.toml"
    b_partial.write_text('[models.tiers.fast]\ndeployment = "gpt-5.4-mini"\n[memories.Knowledge]\nbackend = "test_py_traversal_only"\n', encoding="utf-8")
    with AutoOrgLangGraphEngine(bundle, b_partial, proof_policy=ProofPolicy.DEV_BFS) as eng:
        wtools = eng.agent_runner.get_shared_memory_tool_names("WriterAgent")
        assert "graph_neighbors_Knowledge" in wtools
        assert "graph_link_Knowledge" not in wtools
        assert "graph_supersede_Knowledge" not in wtools
        assert "graph_review_Knowledge" not in wtools

    # 3. Full GitMemoryGraphBackend -> ReaderAgent read-only graph tools, WriterAgent all graph tools
    dummy_script = tmp_path / "mg.py"
    dummy_script.write_text("", encoding="utf-8")
    b_full = tmp_path / "full.toml"
    b_full.write_text(
        f'[models.tiers.fast]\ndeployment = "gpt-5.4-mini"\n[memories.Knowledge]\nbackend = "git_memory_graph"\npath = "{(tmp_path / "g").as_posix()}"\npython = "python3"\nscript = "{dummy_script.as_posix()}"\n',
        encoding="utf-8",
    )
    with AutoOrgLangGraphEngine(bundle, b_full, proof_policy=ProofPolicy.DEV_BFS) as eng:
        rtools = eng.agent_runner.get_shared_memory_tool_names("ReaderAgent")
        assert "graph_neighbors_Knowledge" in rtools
        assert "graph_review_Knowledge" in rtools
        assert "propose_memory_Knowledge" in rtools
        assert "graph_link_Knowledge" not in rtools
        assert "graph_supersede_Knowledge" not in rtools

        wtools = eng.agent_runner.get_shared_memory_tool_names("WriterAgent")
        assert "graph_neighbors_Knowledge" in wtools
        assert "graph_link_Knowledge" in wtools
        assert "graph_unlink_Knowledge" in wtools
        assert "graph_supersede_Knowledge" in wtools
        assert "graph_review_Knowledge" in wtools

