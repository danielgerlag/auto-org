import json
from http.client import HTTPConnection, HTTPException
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


class Gateway(BaseHTTPRequestHandler):
    def forward(self, body=None, headers=None):
        upstream = HTTPConnection("llm-mock", 3000, timeout=10)
        try:
            upstream.request(self.command, self.path, body, headers or {})
            response = upstream.getresponse()
            payload = response.read()
        except (OSError, HTTPException) as error:
            self.send_error(502, f"llm-mock unavailable: {error}")
            return
        finally:
            upstream.close()
        self.send_response(response.status)
        self.send_header("Content-Type", response.getheader("Content-Type"))
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def do_GET(self):
        if self.path != "/health":
            self.send_error(404)
            return
        self.forward()

    def do_POST(self):
        if self.path != "/openai/v1/chat/completions":
            self.send_error(404)
            return
        try:
            length = int(self.headers.get("Content-Length", "0"))
            request = json.loads(self.rfile.read(length)) if length > 0 else None
        except (UnicodeError, ValueError):
            request = None
        if not isinstance(request, dict) or not isinstance(request.get("messages"), list):
            self.send_error(400, "Expected a JSON chat request with messages")
            return
        # llm-mock answers with text in auto mode; let it choose and fill the first tool instead.
        if request.get("tools") and request.get("tool_choice", "auto") == "auto" and not any(
            message["role"] == "tool" for message in request["messages"]
        ):
            request["tool_choice"] = "required"
        headers = {"Content-Type": "application/json"}
        if "Authorization" in self.headers:
            headers["Authorization"] = self.headers["Authorization"]
        self.forward(json.dumps(request).encode(), headers)


if __name__ == "__main__":
    ThreadingHTTPServer(("0.0.0.0", 3000), Gateway).serve_forever()
