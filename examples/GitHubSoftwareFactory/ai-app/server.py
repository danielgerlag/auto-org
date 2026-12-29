"""The factory's git, test and GitHub tools as a small web service, for running the factory from an AI app.

    python3 examples/GitHubSoftwareFactory/ai-app/server.py --repo <owner>/<repo>

It uses the `gh` and `git` you are signed in to, and runs the repository's unit tests on this computer.
"""
from __future__ import annotations

import argparse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import sys
import threading

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "langgraph"))
from tools import RepoClonePool, build_github_factory_tools  # noqa: E402


def serve(clones: RepoClonePool, port: int) -> ThreadingHTTPServer:
    tools, _ = build_github_factory_tools(clones)
    # One issue has one clone, so its calls take turns.
    turns: dict[str, threading.Lock] = {}
    guard = threading.Lock()

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, format: str, *args: object) -> None:
            pass

        def do_POST(self) -> None:
            # These tools run code, so a web page must not reach them: not from its own address, nor from a name it points here.
            if self.headers.get_content_type() != "application/json" or self.headers["Host"] != f"127.0.0.1:{port}":
                return self.reply(403, {"error": f"Send application/json to 127.0.0.1:{port}."})
            call = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            name = f"{call['tool']}.{call['op']}"
            context = {"correlation_id": call["correlationId"], "idempotency_key": call.get("idempotencyKey")}
            with guard:
                turn = turns.setdefault(call["correlationId"], threading.Lock())
            try:
                with turn:
                    result = tools[call["tool"]](call["op"], context, call["args"])
            except Exception as error:
                print(f"{name} failed: {error}", flush=True)
                return self.reply(500, {"error": str(error)})
            print(f"{name}: {str(result).splitlines()[0][:100] if result else ''}", flush=True)
            self.reply(200, {"result": result})

        def reply(self, status: int, body: dict) -> None:
            data = json.dumps(body).encode()
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

    return ThreadingHTTPServer(("127.0.0.1", port), Handler)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--repo", required=True, help="the GitHub repository to work on, as <owner>/<repo>")
    parser.add_argument("--port", type=int, default=3001)
    options = parser.parse_args()
    clones = RepoClonePool(options.repo, "aorg")
    server = serve(clones, options.port)
    print(f"Tools for {options.repo} on http://127.0.0.1:{options.port}", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        clones.cleanup()
