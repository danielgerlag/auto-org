"""Agent emits and command output reach actors as values of their declared types (.NET `TypedBoundaryTests`)."""
import json
from pathlib import Path
import subprocess
import sys

import pytest

from autoorg import AutoOrgLangGraphEngine, ModelDrivers
from autoorg.agents.emit_tools import EmitTools
from autoorg.agents.tool import AgentToolContext, AgentToolUse
from autoorg.correlation_files import CorrelationFiles
from autoorg.model_drivers import AgentHarnessResult, ModelDriver
from autoorg_core.file_store import InMemoryFileStore
from autoorg_core.kernel import OrgContractViolationError
from autoorg_core.value_types import to_json_value
from model_fakes import AgentTurns, activation

ROOT = Path(__file__).resolve().parents[3]
CASES = json.loads((ROOT / "tests/fixtures/values/typed-boundaries.json").read_text("utf-8"))

SOURCE = """
org Gate version "1.0"
msg Check(id: Id)
readonly tool Risk { blocked(id: Id) -> Bool }
actor A[id: Id] {
  state { done = false  paid = false  blocked = false }
  on m: Check from C {
    done = true
    let b = call Risk.blocked(id)
    if b == false { paid = true }
    if b { blocked = true }
  }
}
"""


def _bundle(*messages):
    agent = {"name": "W", "modelTier": "tier", "maxTurns": 100, "directive": "work", "tools": [], "escalatesToRole": "Boss",
             "emits": [{"msgType": m["name"], "targets": ["External"]} for m in messages]}
    return agent, {"ir": {
        "enums": [{"name": n, "values": v} for n, v in CASES["enums"].items()], "agents": [agent], "messages": list(messages),
        "decisions": [], "memories": [], "memoryGroups": [], "tools": []}}


@pytest.mark.parametrize("case", CASES["emits"], ids=json.dumps)
def test_emits_are_checked_against_the_declared_fields(case):
    agent, bundle = _bundle({"name": "M", "fields": [{"name": "v", "typeName": case["type"]}]})
    turn = AgentToolContext(activation(bundle, agent, {}), AgentToolUse())
    files = CorrelationFiles(InMemoryFileStore(), "test", require_known_files=True)
    [tool] = EmitTools(files, lambda *_: None, True).build(turn)
    reply = tool.handler({"v": case["value"]} if "value" in case else {})
    if "reject" in case:
        assert reply == f"Rejected: M.v is declared {case['type']}: {case['reject']}"
        assert turn.use.emitted == []
    else:
        assert reply == "Queued M -> External"
        assert json.dumps(to_json_value(turn.use.emitted[0]["payload"]["v"])) == json.dumps(case["expect"])


def test_emits_describe_their_types_and_log_rejections():
    fields = {"id": "Id", "approved": "Bool", "tier": "Tier", "tags": "Set<Tier>", "note": "Str?"}
    agent, bundle = _bundle({"name": "Done", "fields": [{"name": n, "typeName": t} for n, t in fields.items()]})
    seen = []

    class Harness(ModelDriver):
        name = "fake"

        def run_agent(self, request):
            emit = request.tool_handlers["emit_Done_to_External"]
            seen.append(next(t for t in request.tools if t["name"] == "emit_Done_to_External")["parameters"])
            seen.append(emit({"tier": "Gold", "tags": ["Gold"]}))
            seen.append(emit({"approved": True, "tier": "Gold", "tags": ["Gold"]}))
            return AgentHarnessResult("done")

    turns = AgentTurns(bundle, ModelDrivers([Harness()]), tiers={"tier": {"provider": "fake", "deployment": "m"}})
    result = turns.run(agent, {"id": "k"})
    schema, rejected, queued = seen
    assert schema["properties"]["tier"]["enum"] == ["Basic", "Gold"]
    assert schema["properties"]["tags"]["type"] == "array"
    assert schema["properties"]["tags"]["items"]["enum"] == ["Basic", "Gold"]
    assert schema["required"] == ["id", "approved", "tier", "tags"]
    assert rejected == "Rejected: Done.approved is declared Bool: Missing required field."
    assert queued == "Queued Done -> External"
    assert [f[2] for f in turns.flights].count("AGENT_EMIT_REJECTED") == 1
    assert result.emitted[0]["payload"]["tier"] == "Gold"


@pytest.fixture(scope="module")
def gate(tmp_path_factory):
    folder = tmp_path_factory.mktemp("gate")
    source, output = folder / "gate.aorg", folder / "gate.orgir.json"
    source.write_text(SOURCE, encoding="utf-8")
    subprocess.run(["dotnet", "run", "--no-build", "--project", str(ROOT / "src/core/AutoOrg.Cli"),
                    "--", "build", str(source), "-o", str(output)], check=True, timeout=90)
    return json.loads(output.read_bytes())


def _engine(gate, tmp_path, output):
    script = tmp_path / "echo.py"
    script.write_text(f"print({output!r})", encoding="utf-8")
    config = tmp_path / "bindings.toml"
    config.write_text(f"""
[tools.Risk]
backend = "cli"
command = '{Path(sys.executable).as_posix()}'
subcommand.blocked = '"{script.as_posix()}"'
""", encoding="utf-8")
    return AutoOrgLangGraphEngine(gate, config, proof_policy="unsafe_unverified")


def test_command_output_is_read_as_the_declared_type(gate, tmp_path):
    with _engine(gate, tmp_path, "false") as engine:
        engine.submit_external("c", "C", "A", "Check", {"id": "k"})
        assert engine.get_actor_state("A", "k")["paid"] is True
    with _engine(gate, tmp_path, "maybe") as engine:
        with pytest.raises(OrgContractViolationError, match="RETURN_TYPE_VIOLATION"):
            engine.submit_external("c", "C", "A", "Check", {"id": "k"})
