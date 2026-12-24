"""
TutorialVideoStudio — Interactive Producer Web App (LangGraph / Python 3.12).
Serves the shared Web UI (`../web/index.html`) + live SSE `/api/stream`, `/api/projects`,
Q&A `/reply`, `/revise`, `/approve`, and `/video` MP4 streaming!
"""
import argparse
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import queue
import sys
import threading

HERE = Path(__file__).parent
EXAMPLE_DIR = HERE.parent
WEB_UI = EXAMPLE_DIR / "web" / "index.html"
RECORDER_DIR = EXAMPLE_DIR / "recorder"
if str(RECORDER_DIR) not in sys.path:
    sys.path.insert(0, str(RECORDER_DIR))

from autoorg import AutoOrgLangGraphEngine
from contracts import (
    ScriptApproved,
    ScriptRevisionRequested,
    StartProject,
    TutorialVideoStudioNames,
    UserAnswer,
)
import studio_media
from tools import build_video_studio_tools


def main() -> None:
    parser = argparse.ArgumentParser(description="Run TutorialVideoStudio.")
    parser.add_argument("--bindings", type=Path, default=EXAMPLE_DIR / "bindings" / "aorg.dev.toml")
    args = parser.parse_args()
    port = int(os.environ.get("PORT", "8084"))
    subscribers: set[queue.Queue] = set()
    sub_lock = threading.Lock()
    stages: dict[str, str] = {}
    pending_prompts: dict[str, dict] = {}
    voice_overrides: dict[str, tuple[str, str]] = {}
    activities: dict[str, str] = {}
    busy_projects: dict[str, bool] = {}

    def broadcast(obj: dict) -> None:
        raw = json.dumps(obj)
        with sub_lock:
            for q in list(subscribers):
                q.put(raw)

    def on_activity(pid: str, message: str, artifact: str | None = None) -> None:
        activities[pid] = message
        busy_projects[pid] = True
        broadcast({"type": "activity", "project_id": pid, "message": message, "artifact": artifact})

    def on_external_out(ev: dict) -> None:
        pid = ev["correlation_id"]
        mt = ev["msg_type"]
        p = ev["payload"]
        if mt == "StageUpdate":
            st = str(p.get("stage", ""))
            detail = str(p.get("detail", ""))
            stages[pid] = st
            if st in ("Rendering", "QA", "Published", "RevisingScript"):
                pending_prompts.pop(pid, None)
            busy_projects[pid] = st not in ("AwaitingScriptApproval", "Published")
            if detail:
                activities[pid] = detail
            broadcast({"type": "stage", "project_id": pid, "stage": st, "detail": detail})
        elif mt == "UserPromptRequired":
            prompt = {
                "prompt_kind": p.get("prompt_kind"),
                "question": p.get("question"),
                "summary": p.get("summary"),
                "payload_hash": p.get("payload_hash"),
            }
            pending_prompts[pid] = prompt
            busy_projects[pid] = False
            activities[pid] = f"Waiting for Producer ({prompt['prompt_kind']})"
            broadcast({"type": "prompt", "project_id": pid, **prompt})
        elif mt == "VideoPublished":
            stages[pid] = "Published"
            pending_prompts.pop(pid, None)
            busy_projects[pid] = False
            activities[pid] = "Video published and ready to play!"
            broadcast({"type": "published", "project_id": pid, "assets_hash": p.get("assets_hash")})

    tools_map = build_video_studio_tools(EXAMPLE_DIR, voice_overrides, on_activity=on_activity)
    engine = AutoOrgLangGraphEngine.from_files(
        bundle_path=HERE / "video-studio.orgir.json",
        bindings_path=args.bindings,
        tools=tools_map,
        on_external_output=on_external_out,
    )
    engine.memory.seed_canonical(
        TutorialVideoStudioNames.Memories.StyleGuide,
        "Visual palette: deep navy #0b101d background, cyan #38bdf8 accents, emerald #34d399 verified badges, purple #a78bfa agent nodes, crisp sans typography.",
        "Voiceover tone: clear, developer-focused, energetic, zero markdown punctuation read aloud.",
    )

    def run_bg(pid: str, fn) -> None:
        busy_projects[pid] = True
        def _target():
            try:
                before = len(engine.flight_log)
                fn()
                for fl in engine.flight_log[before:]:
                    if fl.get("event_kind") in ("MAX_TURNS_ESCALATE", "ESCALATE"):
                        busy_projects[pid] = False
                        activities[pid] = str(fl.get("detail", ""))
                    broadcast({"type": "flight", "project_id": pid, **fl})
            except Exception as exc:
                import traceback
                traceback.print_exc()
                busy_projects[pid] = False
                activities[pid] = str(exc)
                broadcast({"type": "error", "project_id": pid, "error": str(exc)})
        threading.Thread(target=_target, daemon=True).start()

    def safe_id(pid: str) -> str:
        return "".join(c if (c.isalnum() or c == "-") else "_" for c in pid)

    class StudioHandler(BaseHTTPRequestHandler):
        def _json(self, code: int, body: dict) -> None:
            raw = json.dumps(body).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

        def log_message(self, format: str, *args) -> None:
            pass

        def do_GET(self) -> None:
            path = self.path.split("?")[0]
            if path == "/healthz":
                return self._json(200, {"status": "ok", "runtime": "LangGraph (Python 3.12)"})
            if path == "/":
                html = WEB_UI.read_bytes()
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Content-Length", str(len(html)))
                self.end_headers()
                self.wfile.write(html)
                return
            if path == "/api/stream":
                self.send_response(200)
                self.send_header("Content-Type", "text/event-stream")
                self.send_header("Cache-Control", "no-cache")
                self.end_headers()
                q: queue.Queue[str] = queue.Queue()
                with sub_lock:
                    subscribers.add(q)
                try:
                    while True:
                        try:
                            msg = q.get(timeout=15)
                            self.wfile.write(f"data: {msg}\n\n".encode("utf-8"))
                            self.wfile.flush()
                        except queue.Empty:
                            self.wfile.write(b": keepalive\n\n")
                            self.wfile.flush()
                except (BrokenPipeError, ConnectionResetError, OSError):
                    pass
                finally:
                    with sub_lock:
                        subscribers.discard(q)
                return
            if path.startswith("/api/projects/") and path.endswith("/video"):
                pid = path[len("/api/projects/"):-len("/video")]
                mp4 = EXAMPLE_DIR / "output" / f"{safe_id(pid)}.mp4"
                if not mp4.exists():
                    return self._json(404, {"error": "Video not rendered yet"})
                data = mp4.read_bytes()
                self.send_response(200)
                self.send_header("Content-Type", "video/mp4")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)
                return
            if path.startswith("/api/projects/"):
                pid = path[len("/api/projects/"):]
                wdir = EXAMPLE_DIR / "output" / "work" / safe_id(pid)
                res_p = wdir / "research.md"
                scr_p = wdir / "script.json"
                mp4 = EXAMPLE_DIR / "output" / f"{safe_id(pid)}.mp4"
                try:
                    script_obj = json.loads(scr_p.read_text(encoding="utf-8")) if scr_p.exists() else []
                except Exception:
                    script_obj = []
                clips_obj = studio_media.inspect_clips(wdir) if (wdir / "clips").exists() else {}
                cur_stage = stages.get(pid, "Idle")
                return self._json(200, {
                    "project_id": pid,
                    "runtime": "LangGraph (Python 3.12)",
                    "stage": cur_stage,
                    "busy": busy_projects.get(pid, False),
                    "activity": activities.get(pid, ""),
                    "pending_prompt": pending_prompts.get(pid),
                    "research": res_p.read_text(encoding="utf-8") if res_p.exists() else "",
                    "script": script_obj,
                    "clips": clips_obj,
                    "video_ready": cur_stage in ("Published", "Idle") and mp4.exists(),
                })
            self._json(404, {"error": "not found"})

        def do_POST(self) -> None:
            path = self.path.split("?")[0]
            try:
                length = int(self.headers.get("Content-Length", "0"))
                body = json.loads(self.rfile.read(length) or b"{}")
            except (ValueError, json.JSONDecodeError) as exc:
                return self._json(400, {"error": f"Invalid JSON: {exc}"})

            if path == "/api/projects":
                turl = str(body.get("tutorial_url") or "").strip()
                if not turl:
                    return self._json(400, {"error": "tutorial_url is required"})
                pid = str(body.get("project_id") or "").strip() or f"vid-{datetime.now(timezone.utc).strftime('%H%M%S')}"
                min_s = max(15, min(600, int(body.get("min_duration_sec") or 40)))
                max_s = max(min_s + 5, min(900, int(body.get("max_duration_sec") or 75)))
                if body.get("tts_backend") or body.get("tts_voice"):
                    voice_overrides[pid] = (str(body.get("tts_backend") or ""), str(body.get("tts_voice") or ""))
                stages[pid] = "Research"
                msg: StartProject = {
                    "project_id": pid,
                    "tutorial_url": turl,
                    "app_url": str(body.get("app_url") or "").strip(),
                    "min_duration_sec": min_s,
                    "max_duration_sec": max_s,
                    "notes": str(body.get("notes") or "").strip(),
                }
                run_bg(pid, lambda: engine.submit_external(pid, "Creator", TutorialVideoStudioNames.Actors.StudioPipelineActor, "StartProject", dict(msg)))
                return self._json(202, {"project_id": pid, "tutorial_url": turl, "min_duration_sec": min_s, "max_duration_sec": max_s})

            if path.startswith("/api/projects/") and path.endswith("/reply"):
                pid = path[len("/api/projects/"):-len("/reply")]
                pending_prompts.pop(pid, None)
                ans: UserAnswer = {"project_id": pid, "answer": str(body.get("answer") or "")}
                run_bg(pid, lambda: engine.submit_external(pid, "Producer", TutorialVideoStudioNames.Actors.StudioPipelineActor, "UserAnswer", dict(ans)))
                return self._json(202, {"ok": True})

            if path.startswith("/api/projects/") and path.endswith("/revise"):
                pid = path[len("/api/projects/"):-len("/revise")]
                pending_prompts.pop(pid, None)
                rev: ScriptRevisionRequested = {"project_id": pid, "feedback": str(body.get("feedback") or "")}
                run_bg(pid, lambda: engine.submit_external(pid, "Producer", TutorialVideoStudioNames.Actors.StudioPipelineActor, "ScriptRevisionRequested", dict(rev)))
                return self._json(202, {"ok": True})

            if path.startswith("/api/projects/") and path.endswith("/approve"):
                pid = path[len("/api/projects/"):-len("/approve")]
                pending_prompts.pop(pid, None)
                apr: ScriptApproved = {"project_id": pid, "role": "Producer", "payload_hash": str(body.get("script_hash") or "")}
                run_bg(pid, lambda: engine.submit_external(pid, "Producer", TutorialVideoStudioNames.Actors.StudioPipelineActor, "ScriptApproved", dict(apr)))
                return self._json(202, {"ok": True})

            self._json(404, {"error": "not found"})

    server = ThreadingHTTPServer(("0.0.0.0", port), StudioHandler)
    print(f"TutorialVideoStudio Web App (LangGraph Python 3.12) running at http://localhost:{port} (Ctrl+C to stop)", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
