"""Run the same verified bundle through both hosts. No provider text goes into evidence."""
from contextlib import contextmanager
from http.client import HTTPSConnection
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import math
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from threading import Thread
from urllib.parse import urlsplit

ROOT = Path(__file__).resolve().parents[1]
TOOL = "emit_ModelReply_to_ResultActor"
MODEL = "gpt-4o-mini"


class ContractError(Exception):
    pass


def require(ok):
    if not ok:
        raise ContractError()


class Gateway:
    def __init__(self, upstream):
        self.upstream = upstream
        self.requests = self.inputs = self.outputs = self.faults = self.calls = 0
        self.error = None

    def respond(self, request):
        if "probe-fault" in json.dumps(request["messages"]):
            self.faults += 1
            return 400, {"error": {"message": "fixture", "type": "invalid_request_error", "code": "invalid_request"}}
        self.requests += 1
        require(self.requests <= 2 and request["model"] == MODEL)
        tools = [tool["function"] for tool in request.get("tools", [])]
        require([t["name"] for t in tools] == [TOOL])
        require(tools[0]["parameters"]["properties"]["reply"]["type"] == "string")
        first = self.requests == 1
        request.update(tool_choice="required" if first else "none", parallel_tool_calls=False)
        request.pop("max_tokens", None)
        request["max_completion_tokens"] = 128
        body = json.dumps(request).encode()
        require(len(body) <= 8192)
        answer = self.upstream(body)
        usage = answer["usage"]
        require(all(type(usage.get(k)) is int and usage[k] >= 0 for k in ("prompt_tokens", "completion_tokens")))
        self.inputs += usage["prompt_tokens"]
        self.outputs += usage["completion_tokens"]
        calls = answer["choices"][0]["message"].get("tool_calls") or []
        require(len(calls) == int(first))
        for call in calls:
            fn = call["function"]
            require(fn["name"] == TOOL)
            args = json.loads(fn["arguments"])
            require(set(args) == {"reply"} and isinstance(args["reply"], str) and args["reply"].strip())
            self.calls += 1
        return 200, answer

    def check(self, data):
        require(self.calls == self.faults == 1 and self.inputs > 0 and self.outputs > 0)
        require((data["input"], data["output"]) == (self.inputs, self.outputs))
        require(data["tokens"] == self.inputs + self.outputs)
        price = (self.inputs * 0.15 + self.outputs * 0.60) / 1e6
        require(price <= 0.005 and all(math.isclose(data[k], price, abs_tol=1e-10) for k in ("cost", "charged")))


@contextmanager
def listen(gateway):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_POST(self):
            try:
                require(self.path == "/openai/v1/chat/completions")
                status, data = gateway.respond(json.loads(self.rfile.read(int(self.headers["Content-Length"]))))
            except Exception as exc:
                gateway.error = exc
                status, data = 400, {"error": {"message": "probe rejected"}}
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(json.dumps(data).encode())

    with HTTPServer(("127.0.0.1", 0), Handler) as server:
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            yield server.server_port
        finally:
            server.shutdown()
            thread.join()


def run_host(host, root, upstream, config):
    gateway = Gateway(upstream)
    cmd = ([sys.executable, str(ROOT / "scripts/langgraph_probe.py")] if host == "langgraph" else
           ["dotnet", "test", "tests/AutoOrg.Tests", "-c", config, "--no-build",
            "--filter", "FullyQualifiedName~IntegrationProbeTests"])
    with listen(gateway) as port:
        env = {k: v for k, v in os.environ.items() if not k.startswith(("AUTOORG_LIVE", "FOUNDRY_"))}
        env.update(AUTOORG_PROBE_DIR=str(root), AUTOORG_PROBE_PORT=str(port))
        result = subprocess.run(cmd, env=env, cwd=ROOT, timeout=75, capture_output=True)
    if gateway.error:
        raise gateway.error
    require(result.returncode == 0 and (root / f"{host}.json").exists())
    (root / f"{host}.stage").write_text("L2")
    gateway.check(json.loads((root / f"{host}.json").read_text()))
    return dict(requests=gateway.requests, input=gateway.inputs, output=gateway.outputs,
                costUsd=(gateway.inputs * 0.15 + gateway.outputs * 0.60) / 1e6,
                tool=TOOL, arguments=["reply"], providerError="AGENT_ERROR",
                budgetDenied=True, workspace="one", isolatedFrom="two", restart=True)


def foundry(host, key):
    def send(body):
        # Fixed API path, HTTPS only, no redirects or HTTP retries.
        client = HTTPSConnection(host, timeout=15)
        try:
            client.request("POST", "/openai/v1/chat/completions", body,
                           {"Content-Type": "application/json", "Authorization": f"Bearer {key}"})
            response = client.getresponse()
            if response.status != 200:
                raise OSError("provider unavailable")
            return json.loads(response.read(65536))
        finally:
            client.close()
    return send


def verify(directory, config, upstream):
    directory.mkdir(parents=True)
    rows = {name: {"status": "skipped"} for name in ("maf", "langgraph")}
    report = {"provider": "foundry", "model": MODEL, "sandbox": "local_dir", "hosts": rows}
    path = directory / "integration.json"
    path.write_text(json.dumps(report))
    cli = ROOT / f"src/core/AutoOrg.Cli/bin/{config}/net10.0/aorg.dll"
    with tempfile.TemporaryDirectory(prefix="aorg-integration-") as tmp:
        root = Path(tmp)
        subprocess.run(["dotnet", str(cli), "build", str(ROOT / "infra/e2e/integration.aorg"),
                        "-o", str(root / "probe.json")], timeout=30, capture_output=True, check=True)
        for host, row in rows.items():
            try:
                row.update(run_host(host, root, upstream, config), status="passed")
            except ContractError:
                marker = root / f"{host}.stage"
                check = marker.read_text() if marker.exists() else "L1"
                row.update(status="failed", category="contract", check=check)
            except Exception:
                row.update(status="failed", category="operational")
            path.write_text(json.dumps(report))
    report["cleanup"] = not root.exists()
    path.write_text(json.dumps(report, indent=2))
    failures = [row["check"] for row in rows.values() if row.get("category") == "contract"]
    if not report["cleanup"]:
        failures.append("L3")
    if failures:
        return "CONTRACT " + min(failures)
    return "PASS MAF LangGraph" if all(row["status"] == "passed" for row in rows.values()) else "OPERATIONAL"


def main(directory):
    from importlib.util import find_spec

    endpoint = urlsplit(os.getenv("AUTOORG_LIVE_ENDPOINT", ""))
    key = os.environ.pop("AUTOORG_LIVE_KEY", "")
    config = os.getenv("AUTOORG_LIVE_CONFIG", "Release")
    if (os.getenv("AUTOORG_LIVE") != "1" or not key.strip() or endpoint.scheme != "https"
            or not endpoint.hostname or endpoint.netloc != endpoint.hostname or endpoint.path not in ("", "/")
            or endpoint.query or endpoint.fragment or config not in ("Release", "Debug")
            or not all(find_spec(m) for m in ("autoorg", "autoorg_core", "openai", "langgraph"))
            or not (ROOT / f"tests/AutoOrg.Tests/bin/{config}/net10.0/AutoOrg.Tests.dll").is_file()
            or not (ROOT / f"src/core/AutoOrg.Cli/bin/{config}/net10.0/aorg.dll").is_file()):
        return 2
    try:
        status = verify(directory, config, foundry(endpoint.hostname, key))
    except Exception:
        status = "OPERATIONAL"
    print(status)
    return 0 if status == "PASS MAF LangGraph" else 1


if __name__ == "__main__":
    sys.exit(main(Path(sys.argv[1])))
