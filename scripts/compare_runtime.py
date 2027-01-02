"""Run generated actor workflows and paired outbox recovery histories from the repository root."""
import argparse
from collections import Counter
from datetime import datetime, timedelta, timezone
import json
import os
from pathlib import Path
import random
import shlex
import shutil
import subprocess
import sys
import time
import hashlib

from autoorg.engine import _failed_call
from autoorg_core.actor_store import _deserialize_entry, serialize_actor_entry
from autoorg_core.outbox_retry import BatchFailure, OutboxRetryPolicy, advance, apply_failure, failed_effect

PROBE = Path("tests/RecoveryComparison")
FAMILIES = ("before-send", "lost-response", "retry", "lost-checkpoint", "advance")


def history(seed, index):
    rng = random.Random((seed << 32) | index)
    family = FAMILIES[index % len(FAMILIES)]
    start = datetime(2026, 1, 1, tzinfo=timezone.utc) + timedelta(seconds=rng.randrange(86400))
    effects = [dict(kind="invoke_tool", tool_name="Bank", op_name="pay", args={"n": n},
                    effect_id=f"effect-{n}", idempotency_key=f"{seed}-{index}-{n}") for n in range(3)]
    batch = dict(batch_id="batch", input_envelope_id="input", correlation_id="C", created_at_utc=start.isoformat(),
                 law_sha256="a" * 64, memory_groups=[], approval_fields={}, effects=effects, replay_envelopes=[])
    entry = dict(schema_version=1, actor_name="Desk", key="A", pending_batches=[batch],
                 state=dict(fields={}, set_fields=[], processed_ids=["input"], stashed_envelopes=[]))
    # Each tuple is (failed effect, before dispatch). A missing checkpoint means the durable
    # cursor still points at the earlier call. Case 4 pins the unsent-to-ambiguous handoff (#454).
    attempts = {
        "before-send": [(0, True)],
        "lost-response": [(0, False)],
        "retry": [(0, True), (0, False), (0, True)],
        "lost-checkpoint": [(1, bool(rng.randrange(2))), (0, bool(rng.randrange(2)))],
        "advance": [(0, True), (1, False)],
    }[family]
    steps = []
    for n, (effect, unsent) in enumerate(attempts):
        steps.append(dict(effect=effect, unsent=unsent, dead=n == len(attempts) - 1,
                          at=(start + timedelta(seconds=n * 60 + rng.randrange(30))).isoformat()))
    if family == "advance":
        steps[-1]["checkpoint"] = 1
    return dict(entry=entry, steps=steps)


def python_rows(case):
    entry = _deserialize_entry(case["entry"])
    policy = OutboxRetryPolicy()
    rows = []
    for step in case["steps"]:
        batch, = entry.pending_batches
        if "checkpoint" in step:
            advance(batch, step["checkpoint"])
        at = datetime.fromisoformat(step["at"])
        apply_failure(batch, BatchFailure("failure", at, None if step["dead"] else at + timedelta(seconds=1),
                                          effect=step["effect"], not_sent=step["unsent"]))
        entry = _deserialize_entry(serialize_actor_entry(entry))
        batch, = entry.pending_batches
        call = _failed_call(batch)
        current = failed_effect(batch)
        rows.append(dict(cursor=batch.get("delivered_through", 0), attempts=batch["attempts"], failed=current,
                         neverSent=batch.get("never_sent", False), confirm=call and call["idempotency_key"],
                         first=batch["first_failed_at_utc"], cutoff=policy.window_end(batch, at).isoformat(),
                         next=batch.get("next_attempt_at_utc"),
                         remaining=[e["effect_id"] for e in batch["effects"][current + 1:]],
                         keys=[e["idempotency_key"] for e in batch["effects"]]))
    return rows


def difference(left, right):
    for i, (a, b) in enumerate(zip(left, right, strict=True)):
        if a.keys() != b.keys():
            raise ValueError("Incomplete recovery evidence")
        for field, x in a.items():
            y = b[field]
            if field in ("first", "next", "cutoff"):
                x, y = [datetime.fromisoformat(v) if v else None for v in (x, y)]
            if type(x) is not type(y) or x != y:
                return dict(step=i, field=field, dotnet=a[field], python=b[field])


def probe(cases):
    result = subprocess.run(["dotnet", PROBE / "bin/Debug/net10.0/RecoveryComparison.dll"],
                            input="".join(json.dumps(case) + "\n" for case in cases),
                            text=True, stdout=subprocess.PIPE, check=True, timeout=90)
    return [json.loads(line) for line in result.stdout.splitlines()]


def recovery(seed, indexes, directory, report):
    cases = [history(seed, i) for i in indexes]
    if not cases:
        raise ValueError("No recovery cases")
    coverage = Counter()
    report["recovery"] = coverage
    for index, case, rows in zip(indexes, cases, probe(cases), strict=True):
        diff = difference(rows, python_rows(case))
        if diff:
            report.update(status="mismatch", difference=diff, case=index,
                          replay=f"python scripts/compare_runtime.py --seed {seed} --case {index}")
            (directory / "input.json").write_text(json.dumps(case, indent=2))
            # Only retain histories reproducing the same differing field and values.
            case["steps"] = case["steps"][:diff["step"] + 1]
            while len(case["steps"]) > 1:
                shorter = dict(case, steps=case["steps"][1:])
                candidate = difference(probe([shorter])[0], python_rows(shorter))
                if not candidate or dict(candidate, step=diff["step"]) != diff:
                    break
                case = shorter
            (directory / "reduced.json").write_text(json.dumps(case, indent=2))
            repeated = difference(probe([case])[0], python_rows(case))
            report["reproduced"] = bool(repeated and dict(repeated, step=diff["step"]) == diff)
            report["family"] = FAMILIES[index % len(FAMILIES)]
            report["fingerprint"] = fingerprint(case)
            if not report["reproduced"]:
                report["status"] = "intermittent"
            return False
        coverage[FAMILIES[index % len(FAMILIES)]] += 1
    return True


def fingerprint(case):
    return hashlib.sha256(json.dumps(case, sort_keys=True, separators=(",", ":")).encode()).hexdigest()


def regressions(folder):
    seen = set()
    for path in sorted(folder.glob("*.json")):
        case = json.loads(path.read_text())
        digest = fingerprint(case)
        if digest in seen:
            continue
        seen.add(digest)
        if not case.get("steps") or difference(probe([case])[0], python_rows(case)):
            raise ValueError(f"Recovery regression {path.name}")


def workflows(seed, count, directory, report, timeout_ms=30000):
    command = ["dotnet", "run", "--no-build", "--project", "src/core/AutoOrg.Cli", "--", "certify",
               "--compare", "--builtin", "dotnet", "--adapter", "python -m autoorg.tck_adapter", "--seed", str(seed)]
    report["workflow_command"] = shlex.join(command + ["--count", str(count)])
    log = directory / "comparison.json"
    with log.open("w") as output:
        result = subprocess.run(command + ["--count", str(count), "--json", "--timeout-ms", str(timeout_ms), "--report-dir", str(directory / "evidence")], stdout=output, timeout=900)
    data = json.loads(log.read_text())
    if data.get("schema") != "aorg.compare.v1" or data["seed"] != seed:
        raise ValueError("Unexpected comparison report")
    report["workflows"] = data["coverage"]
    report["generator"] = data.get("generator")
    report["elapsedMs"] = data.get("elapsedMs")
    if data["status"] != "agreement":
        report.update(case=data["case"], replay=shlex.join(command[:6] + data["replayArgs"]),
                      detail=data.get("difference") or data.get("error"))
        if data["status"] == "mismatch":
            shutil.copytree(data["originalPath"], directory / "mismatch")
            report["reproduced"] = data.get("reproduced")
            report["family"] = data.get("family")
            report["status"] = "intermittent" if report["reproduced"] is False else "mismatch"
    return (result.returncode == 0 and data["status"] == "agreement" and count > 0
            and data["completed"] == count and sum(data["coverage"].values()) == count)

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--timeout-ms", type=int, default=30000)
    parser.add_argument("--seed", required=True, type=int)
    parser.add_argument("--report-dir", type=Path, default=Path("comparison-results"))
    group = parser.add_mutually_exclusive_group()
    group.add_argument("--count", type=int, default=128)
    group.add_argument("--case", type=int, help="Replay a recovery case alone")
    args = parser.parse_args()
    if not 1 <= args.timeout_ms <= 60000 or not 0 <= args.seed < 2**31 or not 1 <= args.count <= 512 or (args.case is not None and args.case < 0):
        parser.error("Expected a nonnegative seed and case, and 1–512 workflows")
    directory = args.report_dir / str(args.seed)
    directory.mkdir(parents=True, exist_ok=True)
    indexes = [args.case] if args.case is not None else range(args.count)
    started = time.monotonic()
    report = dict(generator="aorg.workflows.v2", status="incomplete", revision=subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip(),
                  seed=args.seed, count=len(indexes),
                  replay=f"python scripts/compare_runtime.py --seed {args.seed} " +
                         (f"--case {args.case}" if args.case is not None else f"--count {args.count}"))

    def save():
        report["totalElapsedMs"] = int(1000 * (time.monotonic() - started))
        tmp = directory / "report.tmp"
        tmp.write_text(json.dumps(report, indent=2))
        tmp.replace(directory / "report.json")
        print(json.dumps(report), flush=True)
    save()
    try:
        subprocess.run(["dotnet", "build", PROBE], check=True, timeout=180)
        regressions(Path("tests/recovery-corpus"))
        if not recovery(args.seed, indexes, directory, report):
            return 1
        if args.case is None and not workflows(args.seed, args.count, directory, report, args.timeout_ms):
            return 1 if report["status"] == "mismatch" else 2
        report["status"] = "agreement"
        return 0
    except (OSError, ValueError, subprocess.SubprocessError) as exc:
        report["error"] = str(exc)
        return 2
    finally:
        save()
        if summary := os.getenv("GITHUB_STEP_SUMMARY"):
            with open(summary, "a") as out:
                print(f"### Seed {args.seed} — {report['status']}\n", file=out)
                print(f"Revision `{report['revision']}` · {len(indexes)} cases per requested suite\n", file=out)
                print("| Suite | Family | Passed |\n|---|---|---:|", file=out)
                for suite in ("workflows", "recovery"):
                    for family, total in report.get(suite, {}).items():
                        print(f"| {suite} | {family} | {total} |", file=out)
                print(f"\nReplay with `{report['replay']}`\n", file=out)


if __name__ == "__main__":
    sys.exit(main())
