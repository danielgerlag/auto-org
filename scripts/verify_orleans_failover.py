"""Kill the only owner after its peer joins. Observe durable callbacks without waking grains."""
import argparse
from contextlib import ExitStack
from datetime import datetime
import json
import os
from pathlib import Path
import socket
import subprocess
import time
import uuid

ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "tests" / "OrleansFailover"


def verify(directory):
    if not os.environ.get("AUTOORG_ORLEANS_REDIS"):
        raise RuntimeError("Set AUTOORG_ORLEANS_REDIS to a disposable Redis instance")
    directory.mkdir(parents=True, exist_ok=False)
    scope = "failover-" + uuid.uuid4().hex
    dll = PROJECT / "bin/Debug/net10.0/OrleansFailover.dll"
    with ExitStack() as stack:
        processes = []

        def start(name):
            with ExitStack() as sockets:
                ports = []
                for _ in range(2):
                    s = sockets.enter_context(socket.socket())
                    s.bind(("127.0.0.1", 0))
                    ports.append(str(s.getsockname()[1]))
            log = stack.enter_context((directory / (name + ".log")).open("w"))
            process = subprocess.Popen(["dotnet", str(dll), name, scope, *ports], cwd=directory,
                                       stdin=subprocess.PIPE, stdout=log, stderr=subprocess.STDOUT)
            processes.append(process)

            def stop():
                if process.poll() is None:
                    process.kill()
                process.wait(timeout=10)
                process.stdin.close()
            stack.callback(stop)
            return process

        def wait(predicate, seconds, stage):
            deadline = time.monotonic() + seconds
            while time.monotonic() < deadline:
                for process in processes:
                    if process.poll() is not None:
                        raise RuntimeError(f"Silo {process.pid} exited during {stage}. See {directory}")
                if predicate():
                    return
                time.sleep(.2)
            raise TimeoutError(f"{stage} timed out after {seconds}s. See {directory}")

        def events(silo):
            path = directory / (silo + ".jsonl")
            if not path.exists():
                return []
            return [json.loads(line) for line in path.read_text().splitlines(True) if line.endswith("\n")]

        owner = start("owner")
        wait(lambda: (directory / "pending.json").exists(), 90, "owner commit")
        peer = start("peer")
        wait(lambda: (directory / "joined").exists(), 45, "two active silos")
        owner.kill()
        owner.wait(10)
        processes.remove(owner)
        before = json.loads((directory / "pending.json").read_text())
        due = datetime.fromisoformat(before["PendingOutbox"][0]["NextAttemptAtUtc"])
        if [e["kind"] for e in events("owner")] != ["pay"]:
            raise AssertionError("Owner passed the interruption point before termination")
        # Allow membership convergence and up to three 60-second reminder periods.
        wait(lambda: {"pay", "notify", "approval", "Tick"} <= {e["kind"] for e in events("peer")},
             210, "autonomous recovery")
        peer.stdin.write(b"inspect\n")
        peer.stdin.flush()
        if peer.wait(timeout=60):
            raise RuntimeError(f"Survivor state check failed. See {directory}")
        recovered = events("peer")
        if any(e["pid"] != peer.pid for e in recovered) or events("owner")[0]["pid"] != owner.pid:
            raise AssertionError("Expected a change of execution process")
        payment, notification = [e for e in recovered if e["kind"] in ("pay", "notify")]
        if (payment["kind"] != "pay" or not payment["key"] or payment["key"] != events("owner")[0]["key"]
                or notification["key"] != before["PendingOutbox"][1]["IdempotencyKey"]
                or datetime.fromisoformat(payment["at"]) < due):
            raise AssertionError("Tool order, identity or retry deadline changed")
        if not events("owner")[0]["applied"] or payment["applied"] or not notification["applied"]:
            raise AssertionError("Expected two payment attempts, one applied payment and one notification")
        print("PASS tool retry and ordered suffix")
        for kind in ("approval", "Tick"):
            if sum(e["kind"] == kind for e in recovered) != 1:
                raise AssertionError(f"Expected one {kind} delivery")
            print(f"PASS {kind} after owner loss")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--report-dir", type=Path, required=True)
    args = parser.parse_args()
    subprocess.run(["dotnet", "build", str(PROJECT)], check=True)
    verify(args.report_dir.resolve())
