"""Check provider isolation in a published server and exercise the empty bundle."""

import json
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import urllib.request

from server_plugin_catalog import catalog


def check_graph(path):
    libraries = json.loads(path.read_text())["libraries"]
    forbidden = {Path(item["Include"]).stem for item in catalog().values()}
    forbidden.update({"Npgsql", "AutoOrg.Persistence.Postgres", "OpenAI", "Azure.AI.OpenAI",
                      "AWSSDK.BedrockRuntime", "GitHub.Copilot.SDK", "Google.Cloud.AIPlatform.V1"})
    leaked = forbidden.intersection(name.split("/")[0] for name in libraries)
    if leaked:
        raise RuntimeError(f"Provider dependencies in {path}: {sorted(leaked)}")


def smoke(directory):
    command = ["dotnet", str(directory.resolve() / "aorg-server.dll")]
    check_graph(directory / "aorg-server.deps.json")
    if subprocess.check_output([*command, "plugin", "list", "--bundled"]).strip():
        raise RuntimeError("Expected a server without embedded plugins")
    with tempfile.TemporaryDirectory() as root:
        spec = Path(root) / "minimal.aorg"
        spec.write_text('''org Minimal version "1.0"
msg Ping(id: Id)
actor Desk[id: Id] {
  state { last = 0 }
  on m: Ping from Client { last = 1 }
}
''')
        server = subprocess.Popen([*command, "--spec", str(spec), "--port", "49194"], cwd=root)
        try:
            for _ in range(120):
                if server.poll() is not None:
                    raise RuntimeError(f"Server exited with {server.returncode}")
                try:
                    with urllib.request.urlopen("http://127.0.0.1:49194/healthz", timeout=2) as response:
                        health = json.load(response)
                        if health["ok"] and health["org"] == "Minimal":
                            return
                except OSError:
                    pass
                time.sleep(0.5)
            raise RuntimeError("Minimal server never became healthy")
        finally:
            server.terminate()
            try:
                server.wait(timeout=10)
            except subprocess.TimeoutExpired:
                server.kill()
                server.wait()


if __name__ == "__main__":
    for arg in sys.argv[1:]:
        path = Path(arg)
        if path.is_dir():
            smoke(path)
        else:
            check_graph(path)
