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


def build_video_studio_tools(
    example_dir: Path,
    voice_overrides: dict[str, tuple[str, str]],
    on_activity: Any = None,
) -> dict[str, Any]:
    output_dir = example_dir / "output"
    executed: dict[str, str] = {}

    def emit(cid: str, message: str, artifact: str | None = None) -> None:
        if on_activity is not None:
            on_activity(cid, message, artifact)

    def work_dir(corr_id: str) -> Path:
        safe = "".join(c if (c.isalnum() or c == "-") else "_" for c in corr_id)
        d = output_dir / "work" / safe
        d.mkdir(parents=True, exist_ok=True)
        return d

    def web_docs_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        cid = ctx["correlation_id"]
        if op == "fetch_page":
            emit(cid, f"Fetching documentation page: {args['url']}")
            return studio_media.fetch_page(str(args["url"]))
        if op == "list_links":
            emit(cid, f"Discovering adjacent links on {args['url']}")
            return studio_media.list_links(str(args["url"]))
        raise ValueError(f"Unknown WebDocs op: {op}")

    def studio_workspace_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        cid = ctx["correlation_id"]
        wdir = work_dir(cid)
        if op == "write_research":
            txt = str(args["markdown"])
            (wdir / "research.md").write_text(txt, encoding="utf-8")
            emit(cid, f"Saved research brief ({len(txt)} chars)", "research")
            return f"Saved research ({len(txt)} chars)"
        if op == "read_research":
            p = wdir / "research.md"
            return p.read_text(encoding="utf-8") if p.exists() else ""
        if op == "write_script":
            txt = str(args["json_content"])
            script = json.loads(txt)
            if not isinstance(script, list):
                raise ValueError("script JSON must be an array")
            (wdir / "script.json").write_text(txt, encoding="utf-8")
            script_hash = studio_media.compute_script_hash(wdir)
            emit(cid, f"Saved script draft ({len(txt)} chars)", "script")
            return json.dumps({"saved_chars": len(txt), "script_hash": script_hash})
        if op == "read_script":
            p = wdir / "script.json"
            return p.read_text(encoding="utf-8") if p.exists() else "[]"
        if op == "render_voiceover":
            sid = str(args["scene_id"])
            emit(cid, f"Synthesizing voiceover for {sid}…")
            vo = voice_overrides.get(cid)
            prev_b, prev_v, prev_sv = os.environ.get("TTS_BACKEND"), os.environ.get("FOUNDRY_TTS_VOICE"), os.environ.get("MACOS_SAY_VOICE")
            try:
                if vo:
                    backend = vo[0].strip().lower().replace("-", "_")
                    if backend:
                        os.environ["TTS_BACKEND"] = vo[0]
                    if vo[1]:
                        if backend in ("", "auto", "foundry"):
                            os.environ["FOUNDRY_TTS_VOICE"] = vo[1]
                        elif backend in ("macos_say", "say"):
                            os.environ["MACOS_SAY_VOICE"] = vo[1]
                res = json.dumps(studio_media.render_voiceover(wdir, sid, str(args["narration_text"])))
                emit(cid, f"Voiceover ready for {sid} — preparing visuals…")
                return res
            finally:
                for k, old in [("TTS_BACKEND", prev_b), ("FOUNDRY_TTS_VOICE", prev_v), ("MACOS_SAY_VOICE", prev_sv)]:
                    if old is None:
                        os.environ.pop(k, None)
                    else:
                        os.environ[k] = old
        if op == "record_animated_diagram":
            sid = str(args["scene_id"])
            dur = float(args["duration_sec"])
            emit(cid, f"Recording animated diagram for {sid} ({dur:.1f}s) in Chrome…")
            res = json.dumps(studio_media.record_animated_diagram(
                wdir, sid, str(args["html_content"]), dur, str(args["caption"]),
            ))
            emit(cid, f"Rendered clip {sid}", "clip")
            return res
        if op == "record_screen_demo":
            sid = str(args["scene_id"])
            dur = float(args["duration_sec"])
            turl = str(args["target_url"])
            emit(cid, f"Recording screen demo for {sid} ({turl}, {dur:.1f}s)…")
            res = json.dumps(studio_media.record_screen_demo(
                wdir, sid, turl, str(args["actions_json"]), dur, str(args["caption"]),
            ))
            emit(cid, f"Rendered screen demo clip {sid}", "clip")
            return res
        if op == "mux_video_clip":
            sid = str(args["scene_id"])
            dur = float(args["duration_sec"])
            vp = Path(str(args["video_path"]))
            if not vp.is_absolute():
                vp = (wdir / vp) if (wdir / vp).exists() else (wdir.parent / vp)
            emit(cid, f"Muxing recorded Playwright video with voiceover for {sid}…")
            audio_p = wdir / "audio" / f"{sid}.m4a"
            out_mp4 = wdir / "clips" / f"{sid}.mp4"
            out_mp4.parent.mkdir(parents=True, exist_ok=True)
            res = studio_media._mux_video_and_audio(vp.resolve(), audio_p if audio_p.exists() else None, out_mp4, dur)
            res["scene_id"] = sid
            res["kind"] = "screen_demo"
            emit(cid, f"Rendered browser clip {sid}", "clip")
            return json.dumps(res)
        if op == "inspect_clips":
            emit(cid, "Running ffprobe QA inspection across rendered clips…")
            return json.dumps(studio_media.inspect_clips(wdir))
        if op == "compute_assets_hash":
            return studio_media.compute_assets_hash(wdir)
        raise ValueError(f"Unknown StudioWorkspace op: {op}")

    def video_compositor_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        assert op == "assemble_final_mp4"
        idem = ctx.get("idempotency_key") or f"{args['project_id']}:{args['assets_hash']}"
        if idem in executed:
            return executed[idem]
        emit(ctx["correlation_id"], "Stitching final 720p H.264 + AAC MP4 with ffmpeg…")
        safe_id = "".join(c if (c.isalnum() or c == "-") else "_" for c in str(args["project_id"]))
        out_mp4 = output_dir / f"{safe_id}.mp4"
        res = json.dumps(studio_media.assemble_final_mp4(work_dir(ctx["correlation_id"]), out_mp4))
        executed[idem] = res
        emit(ctx["correlation_id"], "Final MP4 assembled!", "video")
        return res

    return {
        "WebDocs": web_docs_tool,
        "StudioWorkspace": studio_workspace_tool,
        "VideoCompositor": video_compositor_tool,
    }
