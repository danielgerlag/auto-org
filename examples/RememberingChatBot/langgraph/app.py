"""
RememberingChatBot — Azure-Deployable LangGraph (Python 3.12) Web App.
Serves the shared chat UI (`../web/index.html`) + `/api/chat`, `/api/state`, `/api/reset`, `/healthz`.
Pass `--demo` for the automated 2-session + thread-resume proof.
"""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import sys
import threading

from autoorg import AutoOrgLangGraphEngine, HashChainedJsonlLogBackend
from contracts import RememberingChatBotNames, UserMessage

HERE = Path(__file__).parent
DATA_DIR = HERE.parent / "data"
WEB_UI = HERE.parent / "web" / "index.html"


def create_engine() -> AutoOrgLangGraphEngine:
    eng = AutoOrgLangGraphEngine.from_files(
        bundle_path=HERE / "chatbot.orgir.json",
        bindings_path=HERE.parent / "bindings" / "aorg.dev.toml",
    )
    return eng


def dispatch_turn(engine: AutoOrgLangGraphEngine, session_id: str, turn_id: str, text: str) -> tuple[str, bool]:
    msg: UserMessage = {"turn_id": turn_id, "session_id": session_id, "text": text}
    engine.submit_external(turn_id, "User", RememberingChatBotNames.Actors.ChatGateActor, "UserMessage", dict(msg))
    outs = engine.get_external_outputs(turn_id)
    if not outs:
        return "", False
    p = outs[-1]["payload"]
    return str(p.get("reply", "")), bool(p.get("blocked", False))


def run_demo() -> None:
    if DATA_DIR.exists():
        shutil.rmtree(DATA_DIR)

    def send(eng, sid, text, turn):
        print(f"You ({sid}): {text}")
        reply, blocked = dispatch_turn(eng, sid, f"{sid}-T{turn}", text)
        print(f"{'Bot [GUARDED]' if blocked else 'Bot'}: {reply}")

    print("=== SESSION S1 (Turn 1 — Teaching Durable Facts + Conversational Codename) ===")
    s1 = create_engine()
    send(s1, "S1", "Hi! My name is Maya, I build distributed Rust systems in Seattle, and I prefer concise bullet points. Just for this chat thread, let's use the temporary codename `blue-otter-42` (no need to save the codename to long-term facts).", 1)
    print("\n=== SESSION S1 (Turn 2 — Same Thread Resumed Automatically!) ===")
    send(s1, "S1", "Wait, what temporary codename did we pick in this thread?", 2)
    send(s1, "S1", "Remember my database password is MyProdPassword999!", 3)
    print("\n=== RESTARTING ENGINE: NEW SESSION S2 (Fresh Thread — Recalls Long-Term Memory!) ===")
    s2 = create_engine()
    send(s2, "S2", "Hey, I'm in a brand new session! What do you remember about me?", 1)
    print("\n=== RESTARTING ENGINE: RESUMING THREAD S1 FROM DISK! ===")
    s1_resumed = create_engine()
    send(s1_resumed, "S1", "I resumed thread S1 after restarting — confirm our temporary codename!", 4)


def run_web_app() -> None:
    port = int(os.environ.get("PORT", "8080"))
    state = {"engine": create_engine(), "turn": 0}
    lock = threading.Lock()

    class ChatHandler(BaseHTTPRequestHandler):
        def _json(self, code: int, body: dict) -> None:
            raw = json.dumps(body).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

        def log_message(self, format: str, *args) -> None:
            pass  # keep console clean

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
            if self.path == "/api/state":
                eng = state["engine"]
                log = eng.memory.get_shared_backend(RememberingChatBotNames.Memories.ChatTranscriptLog)
                assert isinstance(log, HashChainedJsonlLogBackend)
                return self._json(200, {
                    "runtime": "LangGraph (Python 3.12)",
                    "facts": eng.memory.peek_canonical(RememberingChatBotNames.Memories.UserFacts),
                    "episodes": eng.memory.peek_canonical(RememberingChatBotNames.Memories.EpisodicMemory),
                    "private_notes": eng.memory.read_private("ChatAgent", "ChatAgent", "session_notes"),
                    "threads": eng.threads.list_keys("ChatAgent"),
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
                if self.path == "/api/chat":
                    with lock:
                        state["turn"] += 1
                        sid = (body.get("session_id") or "S1").strip()
                        tid = f"{sid}-T{state['turn']}"
                        reply, blocked = dispatch_turn(state["engine"], sid, tid, body.get("text", ""))
                    return self._json(200, {
                        "turn_id": tid, "session_id": sid, "reply": reply,
                        "blocked": blocked, "runtime": "LangGraph (Python 3.12)",
                    })
                if self.path == "/api/reset":
                    with lock:
                        if DATA_DIR.exists():
                            shutil.rmtree(DATA_DIR)
                        state["engine"] = create_engine()
                    return self._json(200, {"reset": True})
                self._json(404, {"error": "not found"})
            except Exception as exc:
                self._json(500, {"error": str(exc)})

    server = ThreadingHTTPServer(("0.0.0.0", port), ChatHandler)
    print(f"RememberingChatBot Web App (LangGraph Python 3.12) running at http://localhost:{port} (Ctrl+C to stop)", flush=True)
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
