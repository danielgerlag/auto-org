import importlib.util
import json
from pathlib import Path
import sys


ROOT = Path(__file__).resolve().parents[3]
EXAMPLE = ROOT / "examples" / "TutorialVideoStudio"
RECORDER = EXAMPLE / "recorder"
if str(RECORDER) not in sys.path:
    sys.path.insert(0, str(RECORDER))

import studio_media  # noqa: E402


def test_script_agent_uses_hash_returned_by_single_tool_write(monkeypatch, tmp_path):
    tools_path = EXAMPLE / "langgraph" / "tools.py"
    spec = importlib.util.spec_from_file_location("tutorial_video_studio_tools", tools_path)
    assert spec and spec.loader
    tools = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(tools)
    registry = tools.build_video_studio_tools(tmp_path, {})

    raw = registry["StudioWorkspace"](
        "write_script",
        {"correlation_id": "project-1"},
        {"json_content": '[{"scene_id":"scene_1"}]'},
    )
    result = json.loads(raw)

    assert result["saved_chars"] > 0
    assert result["script_hash"] == studio_media.compute_script_hash(
        tmp_path / "output" / "work" / "project-1"
    )


def test_script_write_rejects_non_array_json(tmp_path):
    tools_path = EXAMPLE / "langgraph" / "tools.py"
    spec = importlib.util.spec_from_file_location("tutorial_video_studio_tools_invalid", tools_path)
    assert spec and spec.loader
    tools = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(tools)
    registry = tools.build_video_studio_tools(tmp_path, {})

    try:
        registry["StudioWorkspace"](
            "write_script",
            {"correlation_id": "project-1"},
            {"json_content": '{"scene_id":"scene_1"}'},
        )
    except ValueError as exc:
        assert "must be an array" in str(exc)
    else:
        raise AssertionError("non-array script JSON was accepted")


def test_script_agent_protocol_prevents_bedrock_tool_batches():
    bundle = json.loads((EXAMPLE / "langgraph" / "video-studio.orgir.json").read_text(encoding="utf-8"))
    agent = next(item for item in bundle["ir"]["agents"] if item["name"] == "ScriptAgent")
    workspace = next(tool for tool in agent["tools"] if tool["toolName"] == "StudioWorkspace")

    assert "compute_assets_hash" not in workspace["allowedOps"]
    assert "at most one tool in each assistant turn" in agent["directive"]
    assert "exact persisted script_hash" in agent["directive"]
    assert "On ScriptReply, call StudioWorkspace_read_research first" in agent["directive"]
