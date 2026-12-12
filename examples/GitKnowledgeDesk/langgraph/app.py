"""
Dual-runtime Python/LangGraph example demonstrating a remote GitHub-backed
`git_memory_graph` store (`danielgerlag/memory-graph`) configured declaratively
via `bindings/aorg.dev.toml` with `${MEMORY_GRAPH_REMOTE}` and `${GITHUB_TOKEN}`.
"""
from __future__ import annotations

from datetime import datetime, timezone
import json
from pathlib import Path

from autoorg import AutoOrgLangGraphEngine, GitMemoryGraphBackend, ProofPolicy

EXAMPLE_DIR = Path(__file__).resolve().parent.parent
BUNDLE_PATH = EXAMPLE_DIR / "knowledge-desk.orgir.json"
BINDINGS_PATH = EXAMPLE_DIR / "bindings" / "aorg.dev.toml"


def main() -> None:
    if not BUNDLE_PATH.exists():
        raise FileNotFoundError(
            f"Missing {BUNDLE_PATH}. Build it with: "
            f"aorg build {EXAMPLE_DIR / 'knowledge-desk.aorg'} -o {BUNDLE_PATH}"
        )

    bundle = json.loads(BUNDLE_PATH.read_text(encoding="utf-8"))
    with AutoOrgLangGraphEngine(bundle, BINDINGS_PATH, proof_policy=ProofPolicy.DEV_BFS) as engine:
        mg = engine.memory.get_shared_backend("OrgKnowledge")
        assert isinstance(mg, GitMemoryGraphBackend)

        print(f"Backend      : {mg.backend_description}")
        print(f"Agent tools  : {', '.join(engine.agent_runner.get_shared_memory_tool_names('ResearcherAgent'))}")

        # 1. Sync accepted `main` from GitHub remote
        synced_commit = mg.sync_from_remote()
        print(f"Synced main  : {synced_commit}")
        existing = mg.read_all()
        print(f"Accepted docs: {len(existing)}")
        for e in existing:
            print(f"  - {e}")

        # 2. ResearcherAgent proposes a lesson -> StewardActor curates & auto-publishes proposal branch to GitHub!
        stamp = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%S")
        fact = f"[Python 3.12 run {stamp}] Shared GitHub memory-graph synced cleanly across runtimes"
        engine.memory.propose(
            "ResearcherAgent",
            [{"groupName": "ReaderPropose", "attenuatedPerms": None}],
            "OrgKnowledge",
            fact,
        )
        print(f"\nStaged in quarantine: {len(engine.memory.peek_staged('OrgKnowledge'))}")

        engine.submit_external(
            "REQ-PY-1",
            "KnowledgeSteward",
            "StewardActor",
            "PublishKnowledge",
            {"req_id": "REQ-PY-1", "fact": fact},
        )
        print(f"Published op : {mg.last_operation_id}")
        print(f"GitHub ref   : {mg.last_published_ref}")
        print(f"Staged left  : {len(engine.memory.peek_staged('OrgKnowledge'))}")


if __name__ == "__main__":
    main()
