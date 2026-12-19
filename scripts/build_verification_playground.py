#!/usr/bin/env python3
"""Generate the docs verification playground from real `aorg verify` and `aorg replay` runs.

The playground on the docs homepage runs in the browser with no install, so it replays
traces recorded here. Every verdict, counterexample and runtime log comes from the CLI;
`--check` fails when the committed trace no longer matches what the CLI produces.
"""
from __future__ import annotations

import argparse
import difflib
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile


ROOT = Path(__file__).resolve().parents[1]
DEFAULT_FIXTURE = ROOT / "examples/RefundPlayground/playground.json"
PROBE = "PlaygroundProbe"


def read_text(path: Path) -> str:
    return path.read_text(encoding="utf-8").replace("\r\n", "\n")


def block_end(source: str, open_brace: int) -> int:
    depth = 0
    for index in range(open_brace, len(source)):
        if source[index] == "{":
            depth += 1
        elif source[index] == "}":
            depth -= 1
            if depth == 0:
                return index + 1
    raise ValueError("unbalanced braces")


def probe_spec(source: str, verify: str, actor: str, probe: str) -> str:
    """Replace the verify block with a reachability probe: the probe is violated iff `probe` can hold."""
    start = re.search(rf"^verify {re.escape(verify)} \{{", source, re.M)
    if not start:
        raise ValueError(f"spec has no `verify {verify}` block")
    end = block_end(source, start.end() - 1)
    block = source[start.start():end].replace(f"verify {verify} {{", f"verify {PROBE} {{", 1)
    target = re.search(rf"^\s*for {re.escape(actor)} \{{", block, re.M)
    if not target:
        raise ValueError(f"verify {verify} has no `for {actor}` block")
    body_end = block_end(block, target.end() - 1)
    indent = target.group(0)[: len(target.group(0)) - len(target.group(0).lstrip())].lstrip("\n")
    block = (block[:target.start()] + f"\n{indent}for {actor} {{\n{indent}  invariant Probe: !({probe})\n{indent}}}"
             + block[body_end:])
    return source[:start.start()] + block + source[end:]


class Cli:
    def __init__(self, command: list[str], work: Path):
        self.command = command
        self.work = work

    def run(self, *args: str) -> tuple[int, str]:
        process = subprocess.run(
            self.command + list(args), cwd=self.work, capture_output=True, text=True,
            encoding="utf-8", errors="replace", timeout=600,
        )
        if process.returncode not in (0, 1):
            raise RuntimeError(f"aorg {' '.join(args)} exited {process.returncode}:\n{process.stdout}{process.stderr}")
        return process.returncode, self.normalize(process.stdout)

    def normalize(self, text: str) -> str:
        text = text.replace("\r\n", "\n")
        for prefix in {str(self.work), str(self.work.resolve())}:
            text = re.sub(re.escape(prefix) + r"[\\/]+(?:[\w.-]+[\\/]+)*", "", text)
        text = re.sub(r" \(\d+ms\)", "", text)
        text = re.sub(r", \d+ms\)", ")", text)
        text = re.sub(r"envelope=\w+", "envelope=…", text)
        return "\n".join(line.rstrip() for line in text.strip().split("\n"))


def location_line(item: dict | None) -> int | None:
    return ((item or {}).get("location") or {}).get("line")


def summarize_trace(trace: dict) -> dict:
    report = trace["report"]
    steps = []
    for step in report.get("counterexampleTrace") or []:
        steps.append({
            "principal": step["principal"],
            "action": step["action"],
            "line": location_line(step),
            "guards": [{
                "kind": guard["kind"], "expression": guard["expression"], "passed": guard["passed"],
                "bindings": guard.get("bindings") or {}, "line": location_line(guard),
            } for guard in step.get("guards") or []],
            "changes": [{
                "path": change["path"], "before": change.get("before"), "after": change.get("after"),
                "kind": change["kind"],
            } for change in step.get("changes") or [] if change["path"] != "mailbox"
                and not change["path"].startswith(("agentSteps", "costUsd", "tokens"))],
        })
    return {
        "passed": report["passed"],
        "states": report["exploredStates"],
        "transitions": report["transitionsExplored"],
        "violatedProperty": report.get("violatedProperty"),
        "steps": steps,
    }


def domains(output: str) -> dict[str, list[str]]:
    found = {}
    for match in re.finditer(r"\[DOMAIN\] msg:(\w+\.\w+) = \{(.*)\}", output):
        found[match[1]] = [value.strip() for value in match[2].split(",")]
    return found


def verify(cli: Cli, folder: Path, name: str, source: str, emit_test: bool = False) -> dict:
    folder.mkdir(parents=True, exist_ok=True)
    spec = folder / name
    spec.write_text(source, encoding="utf-8", newline="\n")
    trace_file = folder / "trace.json"
    trace_file.unlink(missing_ok=True)
    args = ["verify", name, "--show-domains", "--trace-json", "trace.json"]
    if emit_test:
        args += ["--emit-test", "emit"]
        (folder / "emit").mkdir(exist_ok=True)
    code, output = Cli(cli.command, folder).run(*args)
    result = {"exitCode": code, "output": output, "domains": domains(output)}
    if trace_file.exists():
        result.update(summarize_trace(json.loads(trace_file.read_text(encoding="utf-8"))))
    else:
        result.update({"passed": code == 0, "violatedProperty": None, "steps": []})
    model = re.search(r"\[MODEL\]\s+\S+: (?:PASS|FAIL) \(states=(\d+), transitions=(\d+)", output)
    if model:
        result.update({"states": int(model[1]), "transitions": int(model[2])})
    replays = sorted((folder / "emit").glob("*.replay.json")) if emit_test else []
    if replays:
        replay_code, replay_output = Cli(cli.command, folder).run("replay", str(replays[0].relative_to(folder)))
        verdict = re.match(r"(REPRODUCED|NOT REPRODUCED|INCONCLUSIVE)", replay_output)
        result["runtimeReplay"] = {
            "verdict": verdict[1] if verdict else "UNKNOWN",
            "exitCode": replay_code,
            "output": replay_output,
        }
    if emit_test and result.get("violatedProperty") and result.get("runtimeReplay", {}).get("verdict") != "REPRODUCED":
        raise ValueError(f"{name}: expected runtime reproduction of {result['violatedProperty']}, got {result.get('runtimeReplay')}")
    return result


def changed_lines(original: str, edited: str) -> list[int]:
    lines = []
    matcher = difflib.SequenceMatcher(a=original.split("\n"), b=edited.split("\n"))
    for tag, _, _, j1, j2 in matcher.get_opcodes():
        if tag != "equal":
            lines.extend(range(j1 + 1, max(j2, j1 + 1) + 1))
    return sorted(set(lines))


def generate(fixture_path: Path, cli_command: list[str]) -> dict:
    fixture = json.loads(read_text(fixture_path))
    original = read_text(fixture_path.parent / fixture["spec"])
    variants = [{"id": "original", "label": "Original rule", "description": "", "source": original}]
    for edit in fixture["edits"]:
        if original.count(edit["find"]) != 1:
            raise ValueError(f"edit {edit['id']!r}: text to replace must occur exactly once in {fixture['spec']}")
        variants.append({key: edit[key] for key in ("id", "label", "description")}
                        | {"source": original.replace(edit["find"], edit["replace"], 1)})
    with tempfile.TemporaryDirectory(prefix="aorg-playground-") as temp:
        work = Path(temp)
        cli = Cli(cli_command, work)
        for variant in variants:
            source = variant["source"]
            print(f"[playground] verifying {variant['id']}", file=sys.stderr, flush=True)
            variant["changedLines"] = changed_lines(original, source)
            variant["verify"] = verify(cli, work / variant["id"] / "verify", fixture["spec"], source, emit_test=True)
            expected = None if variant["id"] == "original" else fixture["guarantee"]
            if variant["verify"]["passed"] != (expected is None) or variant["verify"].get("violatedProperty") != expected:
                raise ValueError(f"{variant['id']}: expected {'PASS' if expected is None else f'a {expected} violation'}"
                                 f", got:\n{variant['verify']['output']}")
            variant["requests"] = {}
            for request in fixture["requests"]:
                reached = None
                for outcome in fixture["outcomes"]:
                    probe = outcome["probe"].format(**request)
                    folder = work / variant["id"] / f"{request['id']}-{outcome['id']}"
                    result = verify(cli, folder, fixture["spec"],
                                    probe_spec(source, fixture["verify"], fixture["actor"], probe), emit_test=True)
                    if result.get("violatedProperty") == "Probe":
                        reached = {"outcome": outcome["id"], "probe": probe, "steps": result["steps"],
                                   "runtimeReplay": result.get("runtimeReplay")}
                        break
                if reached is None:
                    raise ValueError(f"{variant['id']}/{request['id']}: no outcome in the fixture is reachable")
                variant["requests"][request["id"]] = reached
    fixture_dir = fixture_path.parent.relative_to(ROOT).as_posix()
    lines = original.split("\n")
    start = next(index for index, line in enumerate(lines)
                 if re.match(rf"\s*invariant {re.escape(fixture['guarantee'])}\s*:", line))
    end = start + 1
    while end < len(lines) and lines[end].strip() and not re.match(r"\s*(invariant\b|})", lines[end]):
        end += 1
    guarantee = {"name": fixture["guarantee"], "line": start + 1,
                 "text": "\n".join(line.strip() if i == 0 else "  " + line.strip()
                                   for i, line in enumerate(lines[start:end]))}
    return {
        "generatedBy": "python scripts/build_verification_playground.py",
        "fixture": f"{fixture_dir}/{fixture_path.name}",
        "specPath": f"{fixture_dir}/{fixture['spec']}",
        "scenario": {key: value for key, value in fixture.items() if key != "edits"},
        "guarantee": guarantee,
        "variants": variants,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--fixture", type=Path, default=DEFAULT_FIXTURE)
    parser.add_argument("--out", type=Path, help="defaults to playground.trace.json next to the fixture")
    parser.add_argument("--check", action="store_true", help="fail if the committed trace is out of date")
    parser.add_argument("--configuration", default="Release")
    parser.add_argument("--aorg", help="aorg command, e.g. `aorg`; defaults to `dotnet run --no-build`")
    args = parser.parse_args()
    fixture = args.fixture.resolve()
    out = (args.out or fixture.with_name("playground.trace.json")).resolve()
    command = args.aorg.split() if args.aorg else [
        "dotnet", "run", "--no-build", "--configuration", args.configuration,
        "--project", str(ROOT / "src/core/AutoOrg.Cli"), "--",
    ]
    text = json.dumps(generate(fixture, command), indent=2, ensure_ascii=False) + "\n"
    if args.check:
        current = read_text(out) if out.exists() else ""
        if current != text:
            diff = difflib.unified_diff(current.splitlines(), text.splitlines(), str(out), "regenerated", lineterm="")
            print("\n".join(list(diff)[:200]))
            print(f"{out.relative_to(ROOT)} is out of date; run `python scripts/build_verification_playground.py`.")
            return 1
        print(f"{out.relative_to(ROOT)} matches the CLI.")
        return 0
    out.write_text(text, encoding="utf-8", newline="\n")
    print(f"Wrote {out.relative_to(ROOT)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
