"""
SocialGraph — Live Interactive LangGraph (Python 3.12) Web App.
Serves the shared interactive SVG Social Graph UI (`../web/index.html`) + live SSE `/api/stream`,
`/api/talk`, `/api/state`, `/api/reset`, `/healthz`. Pass `--demo` for a 1-round CLI run.
"""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import queue
import random
import shutil
import sys
import threading

from autoorg import AutoOrgLangGraphEngine, HashChainedJsonlLogBackend
from contracts import SocialGraphNames, UserPrompt

HERE = Path(__file__).parent
DATA_DIR = HERE.parent / "data"
WEB_UI = HERE.parent / "web" / "index.html"

AGENTS = ["Alice", "Bob", "Cara", "Dan"]
NEIGHBORS = {
    "Alice": ["Bob", "Cara", "Dan"],
    "Bob": ["Alice", "Cara", "Dan"],
    "Cara": ["Alice", "Bob", "Dan"],
    "Dan": ["Alice", "Bob", "Cara"],
}


def pick_next_friend(args: dict) -> str:
    speaker = str(args.get("speaker", ""))
    preferred = str(args.get("preferred", ""))
    if speaker == "User":
        return preferred if preferred in AGENTS else random.choice(AGENTS)
    pool = NEIGHBORS.get(speaker, [a for a in AGENTS if a != speaker])
    if preferred in pool and random.random() < 0.5:
        return preferred
    return random.choice(pool)


def create_engine(on_out=None) -> AutoOrgLangGraphEngine:
    return AutoOrgLangGraphEngine.from_files(
        bundle_path=HERE / "social.orgir.json",
        bindings_path=HERE.parent / "bindings" / "aorg.dev.toml",
        externs={"pick_next_friend": pick_next_friend},
        on_external_output=on_out,
    )


def run_demo() -> None:
    if DATA_DIR.exists():
        shutil.rmtree(DATA_DIR)

    def on_out(ev: dict) -> None:
        p = ev["payload"]
        print(f"  [hop {p['hop']}] {p['speaker']} -> {p['listener']}: {p['text']}", flush=True)

    print("=== SocialGraph Demo (LangGraph Python 3.12) ===")
    eng = create_engine(on_out=on_out)
    msg: UserPrompt = {
        "event_id": "E-DEMO-1",
        "target_agent": "Alice",
        "text": "Hey Alice, I heard you invented a solar-powered espresso drone!",
    }
    eng.submit_external("E-DEMO-1", "User", SocialGraphNames.Actors.SocialRouterActor, "UserPrompt", dict(msg))


def run_web_app() -> None:
    port = int(os.environ.get("PORT", "8082"))
    subscribers: set[queue.Queue] = set()
    sub_lock = threading.Lock()
    talk_lock = threading.Lock()

    def broadcast(ev: dict) -> None:
        p = ev["payload"]
        raw = json.dumps({
            "event_id": ev["correlation_id"],
            "speaker": p.get("speaker"),
            "listener": p.get("listener"),
            "text": p.get("text"),
            "hop": p.get("hop", 0),
        })
        with sub_lock:
            for q in list(subscribers):
                q.put(raw)

    state = {"engine": create_engine(on_out=broadcast), "seq": 0}

    class Handler(BaseHTTPRequestHandler):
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
            if self.path == "/healthz":
                return self._json(200, {"status": "ok", "runtime": "LangGraph (Python 3.12)"})
            if self.path == "/":
                html = WEB_UI.read_bytes()
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Content-Length", str(len(html)))
                self.end_headers()
                self.wfile.write(html)
                return
            if self.path == "/api/stream":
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
            if self.path == "/api/state":
                eng = state["engine"]
                log = eng.memory.get_shared_backend(SocialGraphNames.Memories.ChatterLog)
                assert isinstance(log, HashChainedJsonlLogBackend)
                return self._json(200, {
                    "runtime": "LangGraph (Python 3.12)",
                    "town_square": eng.memory.peek_canonical(SocialGraphNames.Memories.TownSquare),
                    "diaries": {a: eng.memory.read_private(a, a, "diary") for a in AGENTS},
                    "audit_count": len(log.read_all()),
                    "audit_valid": log.verify_hash_chain(),
                })
            self._json(404, {"error": "not found"})

        def do_POST(self) -> None:
            try:
                length = int(self.headers.get("Content-Length", "0"))
                body = json.loads(self.rfile.read(length) or b"{}")
            except (ValueError, json.JSONDecodeError) as exc:
                return self._json(400, {"error": f"Invalid JSON payload: {exc}"})
            try:
                if self.path == "/api/talk":
                    with talk_lock:
                        state["seq"] += 1
                        eid = f"E-{state['seq']}"
                        target = (body.get("target_agent") or "Random").strip()
                        msg: UserPrompt = {"event_id": eid, "target_agent": target, "text": body.get("text", "")}
                        state["engine"].submit_external(eid, "User", SocialGraphNames.Actors.SocialRouterActor, "UserPrompt", dict(msg))
                        turns = [e["payload"] for e in state["engine"].get_external_outputs(eid)]
                    return self._json(200, {"event_id": eid, "runtime": "LangGraph (Python 3.12)", "turns": turns})
                if self.path == "/api/reset":
                    with talk_lock:
                        if DATA_DIR.exists():
                            shutil.rmtree(DATA_DIR)
                        state["engine"] = create_engine(on_out=broadcast)
                    return self._json(200, {"reset": True})
                self._json(404, {"error": "not found"})
            except Exception as exc:
                self._json(500, {"error": str(exc)})

    server = ThreadingHTTPServer(("0.0.0.0", port), Handler)
    print(f"SocialGraph Web App (LangGraph Python 3.12) running at http://localhost:{port} (Ctrl+C to stop)", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    if "--demo" in sys.argv:
        run_demo()
    else:
        run_web_app()
