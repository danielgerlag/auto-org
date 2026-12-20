"""Start the PulseMetrics vendor portal and its real AutoOrg appliance."""
from __future__ import annotations

import argparse
import os
import secrets
import signal
import socket
import subprocess
import sys
import threading
import time
import webbrowser
from contextlib import contextmanager
from pathlib import Path

from world.server import OrgError, Portal, request

HERE = Path(__file__).resolve().parent
HOST = HERE / "live"
DLL = HOST / "bin" / "Debug" / "net10.0" / "PulseMetrics.dll"
PROFILES = {
    # Agent provider/model, agent protocol, judge provider/model/mode, required environment variable(s).
    "rehearsal": ("rehearsal", "Scripted chat", "chat_completions", "rehearsal", "Local screens", "rehearsal", ()),
    "foundry": ("foundry", "gpt-5.4-mini", "chat_completions", "foundry", "Decision-1.1", "native_decisions", ("FOUNDRY_ENDPOINT",)),
    "bedrock": ("bedrock", "us.amazon.nova-pro-v1:0", "converse", "bedrock", "us.amazon.nova-lite-v1:0", "constrained_token",
                ("AWS_REGION", "AWS_DEFAULT_REGION", "BEDROCK_REGION")),
    "vertex": ("vertex", "gemini-3.5-flash", "generate_content", "vertex", "gemini-3.5-flash-lite", "constrained_token",
               ("VERTEX_API_KEY", "GOOGLE_CLOUD_PROJECT", "GCLOUD_PROJECT")),
    "github": ("github_copilot", "gpt-4.1", "chat_completions", "copilot_screen", "gpt-4.1", "binary", ("GITHUB_COPILOT_TOKEN",)),
    "openrouter": ("openrouter", "openai/gpt-4.1-mini", "chat_completions", "openrouter", "openai/gpt-4.1-nano",
                   "constrained_token", ("OPENROUTER_API_KEY",)),
}


def _load_dotenv() -> None:
    """Load missing environment variables from `.env` (example dir, cwd, or repo root)."""
    seen: set[Path] = set()
    for candidate in (HERE / ".env", Path.cwd() / ".env", HERE.parent.parent / ".env"):
        try:
            resolved = candidate.resolve()
        except OSError:
            continue
        if resolved in seen or not resolved.is_file():
            continue
        seen.add(resolved)
        for raw_line in resolved.read_text(encoding="utf-8").splitlines():
            line = raw_line.strip()
            if not line or line.startswith("#"):
                continue
            if line.startswith("export "):
                line = line[7:].strip()
            if "=" not in line:
                continue
            key, val = line.split("=", 1)
            key = key.strip()
            val = val.strip()
            if len(val) >= 2 and val[0] == val[-1] and val[0] in ("'", '"'):
                val = val[1:-1]
            if key and key not in os.environ:
                os.environ[key] = val


def main():
    _load_dotenv()
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--provider", choices=PROFILES, default="rehearsal")
    parser.add_argument("--model", help="Chat-completions model or deployment with tool calling")
    parser.add_argument("--judge-model", help="Screening model or deployment")
    parser.add_argument("--port", type=int, default=4321)
    parser.add_argument("--org-port", type=int, default=4322)
    parser.add_argument("--data-dir", type=Path, help="Use a separate directory for an isolated rehearsal")
    parser.add_argument("--no-build", action="store_true")
    parser.add_argument("--no-open", action="store_true")
    parser.add_argument("--guides", action="store_true", help="Open the guided walkthroughs instead of the dashboard")
    args = parser.parse_args()
    if sys.version_info < (3, 12):
        parser.error("PulseMetrics requires Python 3.12 or newer.")
    required = PROFILES[args.provider][-1]
    if required and not any(os.environ.get(name, "").strip() for name in required):
        needed = " or ".join(required)
        parser.error(f"--provider {args.provider} needs {needed}. Use --provider rehearsal to run offline.")
    if args.provider == "rehearsal" and (args.model or args.judge_model):
        parser.error("Rehearsal uses no remote models. Select a live provider first.")
    if args.org_port == args.port or not all(1 <= port <= 65535 for port in (args.port, args.org_port)):
        parser.error("Choose two different ports from 1 to 65535.")
    for port in (args.port, args.org_port):
        try:
            with socket.socket() as probe:
                if Portal.allow_reuse_address:
                    probe.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
                probe.bind(("127.0.0.1", port))
        except OSError as exc:
            parser.error(f"Cannot listen on 127.0.0.1:{port}: {exc}. Set --port and --org-port.")

    if not args.no_build:
        subprocess.run(["dotnet", "build", str(HOST), "--nologo", "-v:q"], check=True)
    if not DLL.exists():
        parser.error("Build the live host first or omit --no-build.")
    data = (args.data_dir or HERE / ".aorg" / f"{args.provider}-{args.port}").resolve()
    with running(args.provider, data, args.port, args.org_port, args.model, args.judge_model) as (portal, child):
        url = portal.url + ("/#walkthroughs" if args.guides or portal.store.walkthrough() else "")
        print(f"\nPulseMetrics | {portal.profile} / {portal.model}\nPortal: {url}\nMission Control: {portal.org_url}/mission"
              f"\nState: {data}\nCtrl+C stops both services.\n", flush=True)
        if not args.no_open:
            webbrowser.open(url)
        while child.poll() is None:
            time.sleep(.5)
        raise SystemExit(f"AutoOrg exited unexpectedly ({child.returncode}).")


@contextmanager
def running(profile: str, data: Path, port: int, org_port: int, model=None, judge_model=None):
    provider, default_model, protocol, screen, judge, mode, required_vars = PROFILES[profile]
    data.mkdir(parents=True, exist_ok=True)
    model = model or default_model
    key = secrets.token_hex(32)
    env = dict(os.environ, PULSE_PROVIDER=provider, PULSE_MODEL=model, PULSE_PROTOCOL=protocol,
               PULSE_SCREEN_PROVIDER=screen, PULSE_SCREEN_MODEL=judge_model or judge, PULSE_SCREEN_MODE=mode,
               PULSE_FOUNDRY_ENDPOINT=os.getenv("FOUNDRY_ENDPOINT", "") if provider == "foundry" else "",
               PULSE_BRIDGE_KEY=key, PULSE_STATE=str(data))
    for name in ("GITHUB_COPILOT_TOKEN", "OPENROUTER_API_KEY", "FOUNDRY_ENDPOINT"):
        if name not in required_vars:
            env.pop(name, None)
    if provider != "foundry":
        env.pop("FOUNDRY_API_KEY", None)
    with Portal(port, org_port, profile, model, key, data) as portal:
        env["PULSE_URL"] = portal.url
        threading.Thread(target=portal.serve_forever, daemon=True).start()
        command = ["dotnet", str(DLL), "--spec", str(HERE / "company.live.aorg"), "--ui",
                   "--bindings", str(HERE / "bindings" / "aorg.live.toml"), "--port", str(org_port)]
        child = subprocess.Popen(command, env=env, cwd=data)
        try:
            deadline = time.monotonic() + 90
            while child.poll() is None and time.monotonic() < deadline:
                try:
                    health = request(portal.org_url + "/healthz", timeout=1)
                except OrgError:
                    time.sleep(.25)
                    continue
                if health.get("org") != "PulseMetrics":
                    raise SystemExit("The selected org port is serving a different application.")
                break
            else:
                raise SystemExit("AutoOrg failed to start. See server output above.")
            portal.launch()
            yield portal, child
        finally:
            portal.stopping.set()
            if child.poll() is None:
                child.terminate()
                try:
                    child.wait(timeout=6)
                except subprocess.TimeoutExpired:
                    child.kill()
                    child.wait()
            portal.shutdown()
            for thread in portal.workers:
                thread.join(timeout=5)
            portal.store.db.close()


if __name__ == "__main__":
    signal.signal(signal.SIGTERM, signal.default_int_handler)
    try:
        main()
    except KeyboardInterrupt:
        print("\nPulseMetrics stopped.")
