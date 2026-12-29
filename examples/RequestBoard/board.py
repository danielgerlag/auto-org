#!/usr/bin/env python3
"""A request board: a web page where people ask for things, and an MCP server that tells about each new request.

It stands in for whatever app your organization would really work with. It knows nothing about aorg. Python 3 only.
"""

import json
import os
import secrets
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT = int(os.environ.get("PORT", "4100"))
RUN = secrets.token_hex(4)  # requests are kept in memory, so a place in this run's list means nothing to the next run
requests = []  # {"request_id", "what", "cost", "made_at", "status"}

ANSWER_TOOL = {
    "name": "answer_request",
    "description": "Marks a request on the board as approved or declined.",
    "inputSchema": {
        "type": "object",
        "properties": {"request_id": {"type": "string"}, "approved": {"type": "boolean"}},
        "required": ["request_id", "approved"],
    },
}
NEW_REQUEST_EVENT = {
    "name": "request.made",
    "description": "Somebody asked for something on the board.",
    "delivery": ["poll"],
    "inputSchema": {"type": "object", "properties": {}},
    "payloadSchema": {
        "type": "object",
        "properties": {"request_id": {"type": "string"}, "what": {"type": "string"}, "cost": {"type": "integer"}},
        "required": ["request_id", "what", "cost"],
    },
}


class RpcError(Exception):
    def __init__(self, code, message):
        super().__init__(message)
        self.code = code


def add_request(what, cost):
    if not isinstance(what, str) or not what.strip() or type(cost) is not int or cost < 1:
        raise ValueError("Say what you need, and what it costs in whole dollars.")
    request = {"request_id": f"R-{secrets.token_hex(3)}", "what": what.strip()[:200], "cost": cost,
               "made_at": datetime.now(timezone.utc).isoformat(), "status": "waiting"}
    requests.append(request)
    return request


def answer_request(request_id, approved):
    for request in requests:
        if request["request_id"] == request_id:
            request["status"] = "approved" if approved else "declined"
            return f"{request_id} is {request['status']}."
    raise ValueError(f"There is no request {request_id}.")


def poll(params):
    """New requests since the caller's place, which is `<run>.<how many it has seen>`. No place means from now on."""
    if params.get("name") != NEW_REQUEST_EVENT["name"]:
        raise RpcError(-32023, "There is no such event.")
    known, place = len(requests), params.get("cursor")
    run, _, seen = (place or f"{RUN}.{known}").partition(".")
    missed = run != RUN  # the board was restarted since, and what was on it before is gone
    start = 0 if missed else int(seen)
    end = min(known, start + params.get("maxEvents", 50))
    return {
        "events": [{
            "eventId": r["request_id"], "name": NEW_REQUEST_EVENT["name"], "timestamp": r["made_at"],
            "data": {key: r[key] for key in ("request_id", "what", "cost")},
        } for r in requests[start:end]],
        "cursor": f"{RUN}.{end}", "truncated": missed, "hasMore": end < known, "nextPollMs": 1000,
    }


def call_tool(params):
    try:
        if params.get("name") != ANSWER_TOOL["name"]:
            raise ValueError("There is no such tool.")
        text, failed = answer_request(params["arguments"]["request_id"], params["arguments"]["approved"]), False
    except (KeyError, ValueError) as error:
        text, failed = str(error), True
    return {"content": [{"type": "text", "text": text}], "isError": failed}


METHODS = {
    "server/discover": lambda params: {
        "supportedVersions": ["2026-07-28"], "serverInfo": {"name": "request-board", "version": "1.0.0"},
        "capabilities": {"tools": {}, "extensions": {"io.modelcontextprotocol/events": {}}},
    },
    "tools/list": lambda params: {"tools": [ANSWER_TOOL]},
    "tools/call": call_tool,
    "events/list": lambda params: {"events": [NEW_REQUEST_EVENT]},
    "events/poll": poll,
}

PAGE = """<!doctype html>
<html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width"><title>Request board</title>
<style>
  body { font: 16px/1.5 system-ui, sans-serif; max-width: 42rem; margin: 3rem auto; padding: 0 1rem; color: #1b1f24; background: #f6f7f9 }
  form { display: flex; gap: .5rem; margin: 1.5rem 0 } input, button { font: inherit; padding: .5rem .75rem; border: 1px solid #c4cad2; border-radius: 6px }
  #what { flex: 1 } #cost { width: 6rem } button { background: #1f5fd0; border-color: #1f5fd0; color: #fff; cursor: pointer }
  li { display: flex; gap: 1rem; padding: .75rem 1rem; margin: .5rem 0; background: #fff; border: 1px solid #dde1e7; border-radius: 6px } ul { padding: 0 } li span:first-child { flex: 1 }
  .waiting { color: #8a5a00 } .approved { color: #17703a } .declined { color: #b3261e }
</style>
<h1>Request board</h1>
<p>Ask for something you need for work.</p>
<form><input id="what" aria-label="What you need" placeholder="What you need" required maxlength="200">
<input id="cost" aria-label="Cost in dollars" type="number" min="1" placeholder="Cost, $" required><button>Ask</button></form>
<ul></ul>
<script>
  const list = document.querySelector('ul'), form = document.querySelector('form');
  async function show() {
    const requests = await (await fetch('/requests')).json();
    list.replaceChildren(...requests.reverse().map(request => {
      const row = document.createElement('li');
      for (const [text, kind] of [[request.what, ''], ['$' + request.cost, ''], [request.status, request.status]])
        row.append(Object.assign(document.createElement('span'), { textContent: text, className: kind }));
      return row;
    }));
  }
  form.onsubmit = async event => {
    event.preventDefault();
    await fetch('/requests', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ what: what.value, cost: Number(cost.value) }) });
    form.reset();
    show();
  };
  show();
  setInterval(() => show().catch(() => {}), 1000);
</script></html>"""


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def send(self, status, body, kind="application/json"):
        data = (body if isinstance(body, str) else json.dumps(body)).encode()
        self.send_response(status)
        self.send_header("Content-Type", f"{kind}; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def read(self):
        if self.headers.get("Transfer-Encoding", "").lower() != "chunked":
            return self.rfile.read(int(self.headers.get("Content-Length", 0)))
        data = b""
        while size := int(self.rfile.readline(), 16):
            data += self.rfile.read(size)
            self.rfile.readline()
        self.rfile.readline()
        return data

    def do_GET(self):
        if self.path == "/":
            self.send(200, PAGE, "text/html")
        elif self.path == "/requests":
            self.send(200, requests)
        else:
            self.send(405 if self.path == "/mcp" else 404, {"error": "There is nothing here."})

    def do_POST(self):
        body = self.read()
        # A page on another site can't send JSON here without asking first, and this never agrees.
        if not self.headers.get("Content-Type", "").startswith("application/json"):
            return self.send(415, {"error": "Send JSON."})
        message = json.loads(body)
        if self.path == "/requests":
            try:
                return self.send(200, add_request(message.get("what"), message.get("cost")))
            except ValueError as error:
                return self.send(400, {"error": str(error)})
        if self.path != "/mcp":
            return self.send(404, {"error": "There is nothing here."})
        if "id" not in message:
            return self.send(202, "")
        reply = {"jsonrpc": "2.0", "id": message["id"]}
        try:
            method = METHODS.get(message.get("method"))
            if method is None:
                raise RpcError(-32601, "Method not found")
            reply["result"] = {"resultType": "complete", **method(message.get("params", {}))}
        except RpcError as error:
            reply["error"] = {"code": error.code, "message": str(error)}
        self.send(200, reply)


if __name__ == "__main__":
    print(f"Request board: http://127.0.0.1:{PORT}  (MCP: http://127.0.0.1:{PORT}/mcp)", flush=True)
    try:
        ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()
    except KeyboardInterrupt:
        pass
