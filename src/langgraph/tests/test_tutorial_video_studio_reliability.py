import importlib.util
import json
import os
from pathlib import Path
import sys
from urllib.error import HTTPError


ROOT = Path(__file__).resolve().parents[3]
EXAMPLE = ROOT / "examples" / "TutorialVideoStudio"
RECORDER = EXAMPLE / "recorder"
if str(RECORDER) not in sys.path:
    sys.path.insert(0, str(RECORDER))

import studio_media  # noqa: E402


class _Response:
    def __init__(self, url: str, body: str, content_type: str = "text/html"):
        self.url = url
        self.body = body.encode("utf-8")
        self.headers = {"Content-Type": content_type}

    def __enter__(self):
        return self

    def __exit__(self, *_args):
        return None

    def geturl(self) -> str:
        return self.url

    def read(self, _limit: int) -> bytes:
        return self.body


def test_webdocs_resolves_links_from_redirect_target(monkeypatch):
    monkeypatch.setattr(
        studio_media,
        "urlopen",
        lambda *_args, **_kwargs: _Response(
            "https://auto-org.io/docs/start",
            '<a href="overview">Overview</a><a href="https://example.com/out">External</a>',
        ),
    )

    links = json.loads(studio_media.list_links("https://danielgerlag.github.io/auto-org/"))

    assert links == [{"url": "https://auto-org.io/docs/overview", "label": "Overview"}]


def test_webdocs_returns_structured_http_errors(monkeypatch):
    def fail(*_args, **_kwargs):
        raise HTTPError("https://auto-org.io/missing", 404, "Not Found", None, None)

    monkeypatch.setattr(studio_media, "urlopen", fail)

    error = json.loads(studio_media.fetch_page("https://auto-org.io/missing"))

    assert error == {
        "error": "HTTP_ERROR",
        "status": 404,
        "message": "Not Found",
        "url": "https://auto-org.io/missing",
    }


def test_tts_config_drops_unresolved_placeholders(monkeypatch, tmp_path):
    recorder = tmp_path / "recorder"
    bindings = tmp_path / "bindings"
    recorder.mkdir()
    bindings.mkdir()
    (bindings / "aorg.dev.toml").write_text(
        '[tts]\nbackend = "auto"\nendpoint = "${FOUNDRY_TTS_ENDPOINT}"\n',
        encoding="utf-8",
    )
    monkeypatch.delenv("FOUNDRY_TTS_ENDPOINT", raising=False)
    monkeypatch.setattr(studio_media, "__file__", str(recorder / "studio_media.py"))

    config = studio_media._load_tts_config()

    assert config["backend"] == "auto"
    assert config["endpoint"] == ""


def test_render_voiceover_uses_silent_linux_fallback(monkeypatch, tmp_path):
    monkeypatch.setattr(
        studio_media,
        "_load_tts_config",
        lambda: {"backend": "auto", "endpoint": "", "voice": "nova"},
    )
    monkeypatch.setattr(studio_media.shutil, "which", lambda _name: None)
    monkeypatch.setattr(studio_media, "_ffprobe_duration", lambda _path: 2.5)
    commands = []

    def run(cmd, timeout=120):
        commands.append(cmd)
        Path(cmd[-1]).touch()
        return 0, "", ""

    monkeypatch.setattr(studio_media, "_run", run)

    result = studio_media.render_voiceover(tmp_path, "scene_1", "A short narration.")

    assert result["backend"] == "silent"
    assert result["voice"] == "silent"
    assert "anullsrc=channel_layout=stereo:sample_rate=44100" in commands[0]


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


def test_foundry_voice_override_does_not_leak_into_macos_fallback(monkeypatch, tmp_path):
    tools_path = EXAMPLE / "langgraph" / "tools.py"
    spec = importlib.util.spec_from_file_location("tutorial_video_studio_voice_tools", tools_path)
    assert spec and spec.loader
    tools = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(tools)
    registry = tools.build_video_studio_tools(tmp_path, {"project-1": ("foundry", "nova")})
    monkeypatch.delenv("MACOS_SAY_VOICE", raising=False)
    captured = {}

    def render(_work_dir, _scene_id, _text):
        captured["foundry_voice"] = os.environ.get("FOUNDRY_TTS_VOICE")
        captured["macos_voice"] = os.environ.get("MACOS_SAY_VOICE")
        return {"backend": "macos_say", "voice": "Samantha"}

    monkeypatch.setattr(tools.studio_media, "render_voiceover", render)

    registry["StudioWorkspace"](
        "render_voiceover",
        {"correlation_id": "project-1"},
        {"scene_id": "scene_1", "narration_text": "Hello"},
    )

    assert captured == {"foundry_voice": "nova", "macos_voice": None}
