"""Run bounded, deterministic .NET/LangGraph comparisons on Linux."""
import argparse
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import time


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--seeds", required=True)
    parser.add_argument("--cases", type=int, default=160)
    parser.add_argument("--seconds", type=int, default=1200)
    parser.add_argument("--adapter-ms", type=int, default=30000)
    parser.add_argument("--report-dir", type=Path, required=True)
    args = parser.parse_args()
    seeds = list(dict.fromkeys(int(n) for n in args.seeds.split(",")))
    if not (1 <= len(seeds) <= 8 and all(0 <= n < 2**31 for n in seeds)
            and 1 <= args.cases <= 512 and 1 <= args.seconds <= 1500 and 1 <= args.adapter_ms <= 60000):
        parser.error("Use 1-8 nonnegative int32 seeds, 1-512 cases, 1-1500 seconds and 1-60000 adapter ms")
    root = args.report_dir
    root.mkdir(parents=True, exist_ok=False)
    start = time.monotonic()
    report = dict(seeds=seeds, cases=args.cases, seconds=args.seconds, adapterMs=args.adapter_ms,
                  revision=subprocess.check_output(["git","rev-parse","HEAD"], text=True).strip(),
                  runs=[], status="incomplete")

    def save():
        report["elapsedMs"] = int(1000 * (time.monotonic() - start))
        (root / "campaign.json").write_text(json.dumps(report, indent=2))

    def cancel(*_):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, cancel)
    save()
    for seed in seeds:
        remaining = args.seconds - (time.monotonic() - start)
        if remaining <= 0:
            return 2
        cmd = [sys.executable, "scripts/compare_runtime.py", "--seed", str(seed), "--count", str(args.cases),
               "--timeout-ms", str(args.adapter_ms), "--report-dir", str(root)]
        process = subprocess.Popen(cmd, start_new_session=True)
        try:
            rc = process.wait(timeout=remaining)
        except (subprocess.TimeoutExpired, KeyboardInterrupt):
            os.killpg(process.pid, signal.SIGKILL)
            process.wait()
            return 2
        finally:
            path = root / str(seed) / "report.json"
            if path.exists():
                report["runs"].append(json.loads(path.read_text()))
            save()
        if rc or not path.exists():
            return rc or 2
        run = report["runs"][-1]
        if (run.get("status") != "agreement" or run.get("seed") != seed
                or any(sum(run.get(k, {}).values()) != args.cases for k in ("recovery", "workflows"))):
            return 2
    report["status"] = "agreement"
    save()
    return 0


if __name__ == "__main__":
    sys.exit(main())
