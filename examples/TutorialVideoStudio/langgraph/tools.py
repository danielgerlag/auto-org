"""
Plane 3 Python Media & WebDocs Tool Adapters for `TutorialVideoStudio` (LangGraph target).
Calls the exact same `../recorder/studio_media.py` Playwright/ffmpeg/Foundry-TTS engine as .NET MAF!
"""
from __future__ import annotations

import json
import os
from pathlib import Path
import sys
from typing import Any

RECORDER_DIR = Path(__file__).resolve().parents[1] / "recorder"
if str(RECORDER_DIR) not in sys.path:
    sys.path.insert(0, str(RECORDER_DIR))
import studio_media  # noqa: E402


def build_video_studio_tools(example_dir: Path, voice_overrides: dict[str, tuple[str, str]]) -> dict[str, Any]:
    output_dir = example_dir / "output"
    executed: dict[str, str] = {}

    def work_dir(corr_id: str) -> Path:
        safe = "".join(c if (c.isalnum() or c == "-") else "_" for c in corr_id)
        d = output_dir / "work" / safe
        d.mkdir(parents=True, exist_ok=True)
        return d

    def web_docs_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        if op == "fetch_page":
            return studio_media.fetch_page(str(args["url"]))
        if op == "list_links":
            return studio_media.list_links(str(args["url"]))
        raise ValueError(f"Unknown WebDocs op: {op}")

    def studio_workspace_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        cid = ctx["correlation_id"]
        wdir = work_dir(cid)
        if op == "write_research":
            (wdir / "research.md").write_text(str(args["markdown"]), encoding="utf-8")
            return f"Saved research ({len(str(args['markdown']))} chars)"
        if op == "read_research":
            p = wdir / "research.md"
            return p.read_text(encoding="utf-8") if p.exists() else ""
        if op == "write_script":
            (wdir / "script.json").write_text(str(args["json_content"]), encoding="utf-8")
            return f"Saved script ({len(str(args['json_content']))} chars)"
        if op == "read_script":
            p = wdir / "script.json"
            return p.read_text(encoding="utf-8") if p.exists() else "[]"
        if op == "render_voiceover":
            vo = voice_overrides.get(cid)
            prev_b, prev_v, prev_sv = os.environ.get("TTS_BACKEND"), os.environ.get("FOUNDRY_TTS_VOICE"), os.environ.get("MACOS_SAY_VOICE")
            try:
                if vo:
                    if vo[0]:
                        os.environ["TTS_BACKEND"] = vo[0]
                    if vo[1]:
                        os.environ["FOUNDRY_TTS_VOICE"] = vo[1]
                        os.environ["MACOS_SAY_VOICE"] = vo[1]
                return json.dumps(studio_media.render_voiceover(wdir, str(args["scene_id"]), str(args["narration_text"])))
            finally:
                for k, old in [("TTS_BACKEND", prev_b), ("FOUNDRY_TTS_VOICE", prev_v), ("MACOS_SAY_VOICE", prev_sv)]:
                    if old is None:
                        os.environ.pop(k, None)
                    else:
                        os.environ[k] = old
        if op == "record_animated_diagram":
            return json.dumps(studio_media.record_animated_diagram(
                wdir, str(args["scene_id"]), str(args["html_content"]), float(args["duration_sec"]), str(args["caption"]),
            ))
        if op == "record_screen_demo":
            return json.dumps(studio_media.record_screen_demo(
                wdir, str(args["scene_id"]), str(args["target_url"]), str(args["actions_json"]), float(args["duration_sec"]), str(args["caption"]),
            ))
        if op == "inspect_clips":
            return json.dumps(studio_media.inspect_clips(wdir))
        if op == "compute_assets_hash":
            return studio_media.compute_assets_hash(wdir)
        raise ValueError(f"Unknown StudioWorkspace op: {op}")

    def video_compositor_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        assert op == "assemble_final_mp4"
        idem = ctx.get("idempotency_key") or f"{args['project_id']}:{args['assets_hash']}"
        if idem in executed:
            return executed[idem]
        safe_id = "".join(c if (c.isalnum() or c == "-") else "_" for c in str(args["project_id"]))
        out_mp4 = output_dir / f"{safe_id}.mp4"
        res = json.dumps(studio_media.assemble_final_mp4(work_dir(ctx["correlation_id"]), out_mp4))
        executed[idem] = res
        return res

    return {
        "WebDocs": web_docs_tool,
        "StudioWorkspace": studio_workspace_tool,
        "VideoCompositor": video_compositor_tool,
    }
