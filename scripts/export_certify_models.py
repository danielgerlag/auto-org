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
# Expected state and history counts keep accidental reductions visible in CI.
# Map each initial action to the public CLI profile it selects.
MODELS = {
    "RuntimeCompliance": (23, 10,
        {"park": "ordered-tool-delivery", "lose": "ordered-tool-delivery", "init": "reentrant-upgrade"},
        {"overtake": "Ordered", "stale": "Preserved", "duplicate": "Once"}),
    "Interleaving": (33, 10,
        {"copies": "concurrent-turns", "distinct": "concurrent-turns"},
        {"premature": "AfterCommit", "duplicate": "ExactlyOnce", "stale": "Rebased"}),
    "Crash": (13, 3,
        {action: "crash-recovery" for action in ("precommit", "postcommit", "postapply")},
        {"torn": "Atomic", "lost": "Delivered", "duplicate": "Once"}),
    "Temporal": (21, 6,
        {"arm": "reminder", "stash": "stash-replay"},
        {"correlation": "Correlated", "cancel": "Cancelled", "lost": "Preserved", "duplicate": "Once"}),
    "Policy": (13, 4,
        {"reserve": "distributed-budget", "midpoint": "role-decisions"},
        {"overspend": "BudgetCap", "scope": "Independent", "rounding": "Threshold", "unordered": "RoleOrder"}),
}
SPEC = ROOT / "specs/tla/certify"
OUTPUT = ROOT / "src/core/AutoOrg.Cli/RuntimeCompliance.json"


def check(work, jar, name, config, fault, invariant=None):
    (work / f"{name}.cfg").write_text(config.replace('"none"', f'"{fault}"'), encoding="utf8")
    # Terminating histories intentionally have no successors.
    result = subprocess.run(
        ["java", "-XX:+UseParallelGC", "-cp", str(jar), "tlc2.TLC", "-workers", "1",
         "-deadlock", "-dump", "states", name], cwd=work, stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT, text=True, timeout=90)
    if invariant:
        if result.returncode == 0 or f"Invariant {invariant} is violated" not in result.stdout:
            raise RuntimeError(f"Expected {fault} to violate {invariant}\n{result.stdout}")
        print(f"Detected {fault} via {invariant}")
    elif result.returncode or "No error has been found" not in result.stdout:
        raise RuntimeError(result.stdout)


def explore(jar, name, expected_states, expected_histories, models, faults):
    source, config = [(SPEC / f"{name}.{ext}").read_text(encoding="utf8") for ext in ("tla", "cfg")]
    with tempfile.TemporaryDirectory() as folder:
        work = Path(folder)
        (work / f"{name}.tla").write_text(source, encoding="utf8")
        check(work, jar, name, config, "none")
        dump = (work / "states.dump").read_text(encoding="utf8")
        for fault, invariant in faults.items():
            check(work, jar, name, config, fault, invariant)

    states = re.split(r"(?m)^State \d+:\s*", dump)[1:]
    histories = []
    reachable = set()
    for state in states:
        trace = re.search(r"(?ms)^/\\ trace = (.*?)(?=^/\\ |\Z)", state)
        if not trace:
            raise RuntimeError(f"Missing trace in {name} dump")
        steps = re.findall(r'<<\s*"([a-z]+)"\s*,\s*"([^"]+)"\s*>>', trace[1])
        reachable.add(tuple(steps))
        if 'phase = "done"' not in state:
            continue
        actions = [action for action, _ in steps]
        histories.append(dict(model=models[actions[0]],
                              actions=actions, events=[e for _, output in steps for e in output.split()]))
    # Every TLC state must be a labelled prefix of an exported terminal history.
    terminal = {tuple(h["actions"]) for h in histories}
    prefixes = {steps[:n] for steps in reachable if tuple(a for a, _ in steps) in terminal
                for n in range(len(steps) + 1)}
    if reachable != prefixes or len(reachable) != len(states) or len(states) != expected_states or len(terminal) != expected_histories:
        raise RuntimeError(f"{name} produced {len(states)} states and {len(terminal)} histories, check TLC coverage")
    return source + config, histories


def export(jar):
    digest = hashlib.sha256()
    histories = []
    for name, settings in MODELS.items():
        source, cases = explore(jar, name, *settings)
        digest.update(source.encode())
        histories.extend(cases)
    # One history per line keeps regenerated diffs readable.
    lines = [json.dumps(h) for h in sorted(histories, key=lambda h: (h["model"], h["actions"]))]
    header = dict(digest=digest.hexdigest(), states=sum(settings[0] for settings in MODELS.values()))
    return json.dumps(header)[:-1] + ', "histories": [\n  ' + ",\n  ".join(lines) + "\n]}\n"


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
