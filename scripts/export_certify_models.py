"""Model check all bounded histories and export their observable projections."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
NAME = "RuntimeCompliance"
SPEC = ROOT / "specs/tla/certify"
OUTPUT = ROOT / "src/core/AutoOrg.Cli/RuntimeCompliance.json"


def check(work, jar, config, fault, invariant=None):
    (work / f"{NAME}.cfg").write_text(config.replace('"none"', f'"{fault}"'), encoding="utf8")
    # Terminating histories intentionally have no successors.
    result = subprocess.run(
        ["java", "-XX:+UseParallelGC", "-cp", str(jar), "tlc2.TLC", "-workers", "1",
         "-deadlock", "-dump", "states", NAME], cwd=work, stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT, text=True, timeout=90)
    if invariant:
        if result.returncode == 0 or f"Invariant {invariant} is violated" not in result.stdout:
            raise RuntimeError(f"Expected {fault} to violate {invariant}\n{result.stdout}")
        print(f"Detected {fault} via {invariant}")
    elif result.returncode or "No error has been found" not in result.stdout:
        raise RuntimeError(result.stdout)


def export(jar):
    source, config = [(SPEC / f"{NAME}.{ext}").read_text(encoding="utf8") for ext in ("tla", "cfg")]
    with tempfile.TemporaryDirectory() as folder:
        work = Path(folder)
        (work / f"{NAME}.tla").write_text(source, encoding="utf8")
        check(work, jar, config, "none")
        dump = (work / "states.dump").read_text(encoding="utf8")
        for fault, invariant in (("overtake", "Ordered"), ("stale", "Preserved"), ("duplicate", "Once")):
            check(work, jar, config, fault, invariant)

    states = re.split(r"(?m)^State \d+:\s*", dump)[1:]
    histories = []
    reachable = set()
    for state in states:
        steps = re.findall(r'<<\s*"([a-z]+)"\s*,\s*"([^"]+)"\s*>>', state)
        reachable.add(tuple(steps))
        if 'phase = "done"' not in state:
            continue
        actions = [action for action, _ in steps]
        histories.append(dict(model="reentrant-upgrade" if actions[0] == "init" else "ordered-tool-delivery",
                              actions=actions, events=[e for _, output in steps for e in output.split()]))
    # Every TLC state must be a labelled prefix of an exported terminal history.
    terminal = {tuple(h["actions"]) for h in histories}
    prefixes = {steps[:n] for steps in reachable if tuple(a for a, _ in steps) in terminal
                for n in range(len(steps) + 1)}
    if reachable != prefixes or len(reachable) != len(states) or len(states) != 23 or len(terminal) != 10:
        raise RuntimeError("Unexpected TLC dump or incomplete profile coverage")
    return json.dumps(dict(digest=hashlib.sha256((source + config).encode()).hexdigest(),
                           states=len(states), histories=sorted(histories, key=lambda h: h["actions"])),
                      indent=2) + "\n"


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true")
    args = parser.parse_args()
    artifact = export(Path(os.getenv("TLA2TOOLS_JAR", Path.home() / ".aorg/tools/tla2tools.jar")).resolve())
    if args.check:
        if artifact != OUTPUT.read_text(encoding="utf8"):
            raise SystemExit("Stale certification histories. Run python scripts/export_certify_models.py")
    else:
        OUTPUT.write_text(artifact, encoding="utf8")
