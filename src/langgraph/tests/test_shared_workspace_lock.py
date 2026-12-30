"""A named `sandbox_workspace` has one user at a time across replicas, for a whole agent turn (.NET `AgentTurnRunner`)."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from copy import deepcopy
import json
from pathlib import Path
import subprocess
import sys
import threading
import time

import pytest

from autoorg import AutoOrgLangGraphEngine
from autoorg.model_drivers import AgentHarnessResult, ModelDriver
from autoorg_core.backends import _THREAD_REGISTRY, register_thread_store
from autoorg_core.bindings import OrgBindingsValidationError
from autoorg_core.bundle import compute_law_sha256
from autoorg_core.thread_store import InMemoryThreadStore

SOURCE = """
org SharedWorkspace version "1.0.0"
msg Build(id: Id)
msg Review(id: Id)
msg Check(id: Id)
readonly tool Shell { run(id: Id) -> Str }
readonly tool Other { run(id: Id) -> Str }
role Owner sla 1h timeout expire
agent Builder[id] {
  model "m" turns 2
  receives Build
  tools Shell
  escalates Owner
  "Build."
}
agent Reviewer[id] {
  model "m" turns 2
  receives Review
  escalates Owner
  "Review."
}
agent Scout {
  model "m" turns 2
  receives Review
  tools Shell
  escalates Owner
  "Scout."
}
actor Gate[id: Id] {
  state { n: Int = 0 }
  on c: Check from Client { let seen = call Shell.run(c.id) n = n + 1 }
}
"""


@pytest.fixture(scope="module")
def bundle(tmp_path_factory):
    root = Path(__file__).resolve().parents[3]
    folder = tmp_path_factory.mktemp("workspace")
    source, output = folder / "workspace.aorg", folder / "workspace.orgir.json"
    source.write_text(SOURCE, encoding="utf-8")
    subprocess.run(["dotnet", "run", "--no-build", "--project", str(root / "src/core/AutoOrg.Cli"),
                    "--", "build", str(source), "-o", str(output)], check=True, timeout=90)
    return json.loads(output.read_bytes())


class SharedThreads(InMemoryThreadStore):
    """One store for all replicas. Its locks are not reentrant, as when each one opens its own database session."""

    def __init__(self):
        super().__init__()
        self.log, self._locks, self._guard = [], {}, threading.Lock()

    @contextmanager
    def acquire_distributed_lock(self, agent_name, thread_key):
        with self._guard:
            lock = self._locks.setdefault((agent_name, thread_key), threading.Lock())
        assert lock.acquire(timeout=5), f"deadlock on {agent_name}/{thread_key}"
        self.log.append(f"+{agent_name}/{thread_key}")
        try:
            yield
        finally:
            self.log.append(f"-{agent_name}/{thread_key}")
            lock.release()


class Harness(ModelDriver):
    """Runs `during` as the agent's model run."""
    name = "fake"

    def __init__(self, during):
        self.during = during

    def run_agent(self, request):
        self.during(request)
        return AgentHarnessResult("done")


@pytest.fixture
def replicas(bundle, tmp_path):
    threads, engines = SharedThreads(), []
    register_thread_store("shared-test", lambda *_: threads)

    def create(during=lambda request: None, *, agents, tool_workspace="repo", scope="entity", threads="shared-test", law=bundle,
               other_workspace="repo"):
        config = tmp_path / f"replica-{len(engines)}.toml"
        config.write_text(f"""
[models.tiers.m]
provider = "fake"
deployment = "m"
[threads]
backend = "{threads}"
path = '{(tmp_path / "threads").as_posix()}'
[sandboxes]
backend = "local_dir"
root_dir = '{(tmp_path / "sandboxes").as_posix()}'
trust_local_exec = true
[sandboxes.profiles.dev]
egress = "allow_all"
{"".join(f'''
[agents.{name}]
sandbox_profile = "dev"
sandbox_workspace = "{workspace}"
''' for name, workspace in agents.items())}
[tools.Shell]
backend = "cli"
command = '{Path(sys.executable).as_posix()}'
sandbox_profile = "dev"
sandbox_workspace = "{tool_workspace}"
sandbox_scope = "{scope}"
subcommand.run = '-c "print(1)"'
[tools.Other]
backend = "cli"
command = "unused"
sandbox_profile = "dev"
sandbox_workspace = "{other_workspace}"
""", encoding="utf-8")
        engine = AutoOrgLangGraphEngine(law, config, proof_policy="unsafe_unverified", model_drivers=[Harness(during)])
        engines.append(engine)
        return engine

    create.threads = threads
    yield create
    for engine in engines:
        engine.close()
    _THREAD_REGISTRY.pop("shared-test")


def _submit(engine, target, msg_type, envelope_id="e1", corr="corr"):
    return engine.submit_external(corr, "Client", target, msg_type, {"id": "k"}, envelope_id)


SHARED = {"Builder": "repo", "Reviewer": "repo"}


@pytest.mark.parametrize("target, msg_type", [("Reviewer", "Review"), ("Gate", "Check")], ids=["agent", "actor tool"])
def test_a_workspace_is_held_for_the_whole_turn_across_replicas(replicas, target, msg_type):
    entered, release = threading.Event(), threading.Event()

    def build(_):
        entered.set()
        assert release.wait(10)

    first, second = replicas(build, agents=SHARED), replicas(agents=SHARED)
    with ThreadPoolExecutor(2) as pool:
        building = pool.submit(_submit, first, "Builder", "Build")
        try:
            assert entered.wait(10)
            other = pool.submit(_submit, second, target, msg_type)
            time.sleep(0.3)
            assert not other.done()
            assert replicas.threads.log.count("+repo/k") == 1
        finally:
            release.set()
        building.result(timeout=10)
        other.result(timeout=10)
    held = [entry for entry in replicas.threads.log if entry.endswith("repo/k")]
    assert held == ["+repo/k", "-repo/k"] * 2


@pytest.mark.parametrize("threads", ["in_memory", "json_dir"])
@pytest.mark.parametrize("target, msg_type", [("Reviewer", "Review"), ("Gate", "Check")], ids=["agent", "actor tool"])
def test_one_replica_needs_no_shared_database_to_take_turns(replicas, threads, target, msg_type):
    entered, release, reviewed = threading.Event(), threading.Event(), []

    def during(request):
        if request.agent_name == "Reviewer":
            reviewed.append(release.is_set())
            return
        entered.set()
        assert release.wait(10)

    engine = replicas(during, agents=SHARED, threads=threads)
    with ThreadPoolExecutor(2) as pool:
        building = pool.submit(_submit, engine, "Builder", "Build")
        try:
            assert entered.wait(10)
            other = pool.submit(_submit, engine, target, msg_type, "e2", "other")
            time.sleep(0.3)
            assert not other.done()
        finally:
            release.set()
        building.result(timeout=10)
        other.result(timeout=10)
    assert reviewed == ([True] if target == "Reviewer" else [])
    assert not engine.threads._process_locks._locks


@pytest.mark.parametrize("agents, tool, cycle", [
    ({"Builder": "Reviewer", "Reviewer": "Builder"}, {}, "Builder -> Reviewer -> Builder"),
    ({"Builder": "repo", "Reviewer": "Builder"}, {"tool_workspace": "Reviewer"}, "Builder -> Reviewer -> Builder"),
    # A thread key can be "default" too, which is the key of every tool with a shared scope.
    ({"Builder": "repo", "Reviewer": "Builder"}, {"tool_workspace": "Reviewer", "scope": "shared"}, "Builder -> Reviewer -> Builder"),
    ({"Builder": "Scout", "Scout": "Builder"}, {}, "Builder -> Scout -> Builder"),
    # Two turns can have each other's thread key as their correlation.
    ({"Builder": "repo"}, {"scope": "correlation"}, "repo -> repo"),
], ids=["conversations", "tool", "shared tool", "agent without a conversation", "crossed keys"])
def test_bindings_whose_locks_form_a_circle_are_rejected(replicas, agents, tool, cycle):
    with pytest.raises(OrgBindingsValidationError, match=cycle):
        replicas(agents=agents, **tool)


@pytest.mark.parametrize("workspace", ["__tool__", "__agent_processed__:Scout", "Builder:part"])
def test_a_workspace_name_that_can_equal_another_lock_is_rejected(replicas, workspace):
    with pytest.raises(OrgBindingsValidationError, match="is not allowed"):
        replicas(agents={"Builder": workspace})


def _with_tools(bundle, **tools):
    """The bundle with exactly these agents allowed to call one tool each."""
    changed = deepcopy(bundle)
    for agent in changed["ir"]["agents"]:
        agent["tools"] = [{"toolName": tools[agent["name"]], "allowedOps": []}] if agent["name"] in tools else []
    changed["lawSha256"] = compute_law_sha256(changed["ir"])
    return changed


def test_an_upgrade_is_refused_when_running_turns_could_lock_the_other_way_round(replicas, bundle):
    # Builder's turns lock left, then right. After the upgrade, Reviewer's lock right, then left. Each bundle is fine alone.
    bindings = {"agents": {"Builder": "left", "Reviewer": "right"}, "tool_workspace": "right", "other_workspace": "left"}
    old, new = _with_tools(bundle, Builder="Shell"), _with_tools(bundle, Reviewer="Other")
    replicas(**bindings, law=new)
    engine = replicas(**bindings, law=old)
    with pytest.raises(OrgBindingsValidationError, match="left -> right -> left"):
        engine.hot_swap_bundle(new)
    assert engine.bundle is old


def test_an_upgrade_names_the_locks_like_a_fresh_replica(replicas, bundle):
    old = deepcopy(bundle)
    next(agent for agent in old["ir"]["agents"] if agent["name"] == "Reviewer")["threadByField"] = None
    old["lawSha256"] = compute_law_sha256(old["ir"])
    # The actor's tool joins a workspace named after an agent that gets a conversation in the new bundle.
    bindings = {"agents": {"Reviewer": "Reviewer"}, "tool_workspace": "Reviewer"}
    upgraded = replicas(**bindings, law=old)
    upgraded.hot_swap_bundle(bundle)
    for engine in (upgraded, replicas(**bindings)):
        replicas.threads.log.clear()
        _submit(engine, "Gate", "Check", envelope_id=str(id(engine)))
        assert replicas.threads.log == ["+Reviewer/k", "-Reviewer/k"]


def test_an_upgrade_whose_locks_form_a_circle_is_refused(replicas, bundle):
    before = _with_tools(bundle)
    engine = replicas(agents={"Builder": "repo", "Reviewer": "Builder"}, tool_workspace="Reviewer", law=before)
    with pytest.raises(OrgBindingsValidationError, match="Builder -> Reviewer -> Builder"):
        engine.hot_swap_bundle(bundle)
    assert engine.bundle is before


def test_a_shared_tool_in_the_agents_own_workspace_is_accepted(replicas):
    outputs = []
    _submit(replicas(_call_shell(outputs), agents=SHARED, scope="shared"), "Builder", "Build")
    assert outputs == ["1"]
    assert replicas.threads.log == ["+Builder/k", "+repo/k", "+repo/default", "-repo/default", "-repo/k", "-Builder/k"]


def test_the_conversation_is_locked_before_the_workspace(replicas):
    _submit(replicas(agents=SHARED), "Builder", "Build")
    assert replicas.threads.log == ["+Builder/k", "+repo/k", "-repo/k", "-Builder/k"]


def test_an_agent_without_a_conversation_locks_its_workspace_by_correlation(replicas):
    _submit(replicas(agents={"Scout": "repo"}), "Scout", "Review")
    assert replicas.threads.log == ["+__agent_processed__:Scout/e1", "+repo/corr", "-repo/corr", "-__agent_processed__:Scout/e1"]


def _call_shell(outputs):
    """Calls the tool from a new thread, as a harness with its own workers does. That thread has none of the turn's context."""
    def during(request):
        worker = threading.Thread(target=lambda: outputs.append(request.tool_handlers["Shell_run"]({"id": "k"})))
        worker.start()
        worker.join(10)
    return during


@pytest.mark.parametrize("agents, tool_workspace, locks", [
    (SHARED, "repo", ["+Builder/k", "+repo/k", "-repo/k", "-Builder/k"]),
    # The tool joins a workspace named after the agent, whose conversation lock the turn already holds.
    ({"Reviewer": "repo"}, "Builder", ["+Builder/k", "-Builder/k"]),
    (SHARED, "Builder", ["+Builder/k", "+repo/k", "-repo/k", "-Builder/k"]),
    (SHARED, "other", ["+Builder/k", "+repo/k", "+other/k", "-other/k", "-repo/k", "-Builder/k"]),
], ids=["same workspace", "the agent's own name", "the agent's own name from its workspace", "another workspace"])
def test_an_agents_tool_does_not_wait_for_a_lock_its_turn_holds(replicas, agents, tool_workspace, locks):
    outputs = []
    _submit(replicas(_call_shell(outputs), agents=agents, tool_workspace=tool_workspace), "Builder", "Build")
    assert outputs == ["1"]
    assert replicas.threads.log == locks


def test_a_workspace_lock_that_equals_the_turns_own_lock_is_taken_once(replicas):
    outputs = []
    engine = replicas(_call_shell(outputs), agents={"Scout": "Scout"}, tool_workspace="Scout", scope="correlation")
    _submit(engine, "Scout", "Review", envelope_id="same", corr="same")
    assert outputs == ["1"]
    assert replicas.threads.log == ["+__agent_processed__:Scout/same", "-__agent_processed__:Scout/same"]


def test_a_failed_turn_gives_the_workspace_back(replicas):
    def fail(_):
        raise ValueError("model down")

    engine = replicas(fail, agents=SHARED)
    _submit(engine, "Builder", "Build")
    assert [e["eventKind"] for e in engine.flight_log].count("AGENT_ERROR") == 1
    assert replicas.threads.log == ["+Builder/k", "+repo/k", "-repo/k", "-Builder/k"]
    assert not engine.sandboxes.is_turn_active("repo", "k")
