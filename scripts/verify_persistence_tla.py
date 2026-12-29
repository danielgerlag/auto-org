#!/usr/bin/env python3
"""Model-check persistence protocols and require counterexamples for broken variants."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile


ROOT = Path(__file__).resolve().parents[1]
SPECS = ROOT / "specs" / "tla"
MODELS = {
    "PersistenceBatches": {
        "overwrite": "NoBatchLost",
        "resurrect": "NoBatchResurrected",
        "clear_all": "NoBatchLost",
        "drop_dead": "NoBatchLost",
        "ack_snapshot": "AckPreservesLatestState",
        "rebind_context": "OriginalContextPreserved",
        "row_age": "OldWorkRemainsDiscoverable",
    },
    "ReceiverCommitHandoff": {
        "same_emit_id": "AckRequiresDurableReceiver",
        "ack_before_commit": "AckRequiresDurableReceiver",
        "wait_descendants": "UpstreamCompletesWithoutDescendantDrain",
        "hold_turn_lock": "UpstreamCompletesWithoutDescendantDrain",
    },
    "DurableStashReplay": {
        "volatile_replay": "NoReplayLost",
        "new_replay_id": "NoReplayAppliedTwice",
        "ack_on_enqueue": "AckOnlyAfterReplayCommit",
        "new_correlation": "OriginalCorrelationPreserved",
    },
    "OrderedToolDelivery": {"recovery_overtakes": "ToolOrderAcrossBatches"},
    "OutboxLeaseDelivery": {
        "no_claim": "SingleDeliverer",
        "no_recheck": "NoRedeliveryAfterAck",
    },
    "CurationCrashRetry": {
        "delete_first": "NoProposalLost",
        "fresh_identity": "NoDuplicatePromotion",
        "shared_namespace": "StoreIsolation",
    },
    "ReentrantRebase": {
        "no_rebase": "NoLostAdd",
        "drop_adds": "NoLostAdd",
        "clear_writes": "PreYieldWriteSurvives",
        "skip_dup_check": "NoDoubleApply",
        "release_on_yield": "OutboxOnlyOnCommit",
    },
    "IngressInbox": {
        "ack_before_persist": "AckImpliesPersisted",
        "no_admission_dedup": "AdmissionIdempotent",
        "delete_on_claim": "NoAcceptedLost",
        "release_before_commit": "AckRequiresDurableReceiver",
        "claim_non_head": "LaneFifo",
        "no_fencing": "FencedTransitions",
        "fresh_id_on_retry": "NoDoubleApply",
        "reset_seq_on_recreate": "SeqUnique",
        "delete_nonempty_lane": "OpenEntriesHaveLane",
    },
    "MultiOrgControlPlane": {
        "no_status_fence": "NoTurnExecutedWhilePausedOrDeleted",
        "no_gen_fence": "NoStaleBundleCommitAfterFence",
        "no_purge_on_delete": "DeletedScopePurged",
        "drop_while_paused": "NoAcceptedLost",
        "stale_snapshot_purge": "NoAcceptedLost",
        "org_scope": "NoStaleIncarnationDispatch",
    },
    "InternalDeliveryFlowControl": {
        "defer_without_cursor": "MemoryAppendOnce",
        "blocking_bounded_lane": "Deadlock",
        "coupled_slots": "Deadlock",
        "rejecting_internal_admit": "NoLostEmit",
        "unfenced_cursor_write": "MemoryAppendOnce",
        "index_emits_at_commit": "EffectOrderWithinBatch",
    },
}
DEADLOCK_CHECKED_MODELS = {"InternalDeliveryFlowControl"}
EXISTING = (
    "TwoPhaseOutbox", "StashAndRoleTaskGate", "ClusterOutboxProtocol",
    "LiveBundleUpgrade", "RoleTaskSlaRace", "DistributedBudget",
    "ThreadAndQuarantine", "ServerEndpointSecurity", "RoleTaskBrokerProtocol",
)


def find_java() -> str:
    if home := os.environ.get("JAVA_HOME"):
        candidate = Path(home) / "bin" / ("java.exe" if os.name == "nt" else "java")
        if not candidate.is_file():
            raise RuntimeError(f"JAVA_HOME has no Java executable: {candidate}")
        return str(candidate)
    if mise := shutil.which("mise"):
        result = subprocess.run([mise, "which", "java"], cwd=ROOT, text=True,
                                capture_output=True, timeout=15)
        if result.returncode == 0 and Path(result.stdout.strip()).is_file():
            return result.stdout.strip()
    if java := shutil.which("java"):
        return java
    raise RuntimeError("Java is required. Set JAVA_HOME or install the repository's mise Java tool.")


def require_result(output: str, returncode: int, expected: str | None, temporal: bool) -> int:
    counts = re.search(r"(\d+) states generated,\s*(\d+) distinct states found", output)
    if counts is None or int(counts[2]) < 2:
        raise RuntimeError("TLC did not report an explored state space.")
    if expected is None:
        if returncode != 0 or "Model checking completed. No error has been found." not in output:
            raise RuntimeError("TLC did not complete successfully.")
    else:
        # TLC releases after 2.19 name the violated temporal property instead of
        # printing the generic message; broken variants check a single property.
        if expected == "Deadlock":
            violations = ("Error: Deadlock reached.",)
        elif temporal:
            violations = ("Temporal properties were violated", f"Temporal property {expected} was violated")
        else:
            violations = (f"Invariant {expected} is violated",)
        trace = "counter-example" in output.lower() or "behavior up to this point" in output.lower()
        if returncode == 0 or not any(v in output for v in violations) or not trace:
            raise RuntimeError(f"TLC did not produce the required counterexample for {expected}.")
    return int(counts[2])


def check(java: str, jar: Path, model: str, config: str, label: str, report_dir: Path,
          timeout: int, expected: str | None = None, temporal: bool = False) -> dict[str, object]:
    source = (SPECS / f"{model}.tla").read_text(encoding="utf-8")
    log_path = report_dir / f"{label}.log"
    (report_dir / f"{label}.cfg").write_text(config, encoding="utf-8")
    with tempfile.TemporaryDirectory(prefix="autoorg-persistence-tlc-") as directory:
        work = Path(directory)
        (work / f"{model}.tla").write_text(source, encoding="utf-8")
        (work / f"{model}.cfg").write_text(config, encoding="utf-8")
        command = [
            java, "-Xmx1g", "-XX:+UseParallelGC", "-cp", str(jar),
            "tlc2.TLC", "-workers", "2", "-seed", "1",
            *([] if model in DEADLOCK_CHECKED_MODELS else ["-deadlock"]),
            "-cleanup", "-config", f"{model}.cfg", f"{model}.tla",
        ]
        try:
            result = subprocess.run(command, cwd=work, text=True, capture_output=True,
                                    timeout=timeout)
        except subprocess.TimeoutExpired as error:
            output = "".join(
                part.decode(errors="replace") if isinstance(part, bytes) else part
                for part in (error.stdout, error.stderr) if part
            )
            log_path.write_text(output, encoding="utf-8")
            raise RuntimeError(f"{label}: TLC exceeded {timeout}s; see {log_path}") from error
    output = result.stdout + result.stderr
    log_path.write_text(output, encoding="utf-8")
    try:
        states = require_result(output, result.returncode, expected, temporal)
    except RuntimeError as error:
        raise RuntimeError(f"{label}: {error} See {log_path}") from error
    print(f"{label}: {'counterexample confirmed' if expected else 'passed'} ({states:,} states)", flush=True)
    return {
        "case": label, "model": model, "states": states,
        "result": "expected_counterexample" if expected else "passed",
        "violated_property": expected, "model_sha256": hashlib.sha256(source.encode()).hexdigest(),
        "config_sha256": hashlib.sha256(config.encode()).hexdigest(),
    }


def verify(java: str, jar: Path, models: list[str], include_existing: bool,
           report_dir: Path, timeout: int) -> None:
    report_dir.mkdir(parents=True, exist_ok=True)
    results: list[dict[str, object]] = []
    complete = False
    try:
        for model in [*(EXISTING if include_existing else ()), *models]:
            config = (SPECS / f"{model}.cfg").read_text(encoding="utf-8")
            results.append(check(java, jar, model, config, model, report_dir, timeout))
            if model == "ReceiverCommitHandoff":
                healthy = config.replace("SinkHealthy = FALSE", "SinkHealthy = TRUE")
                results.append(check(java, jar, model, healthy, f"{model}-healthy", report_dir, timeout))
            if model == "CurationCrashRetry":
                atomic = config.replace("Atomic = FALSE", "Atomic = TRUE")
                results.append(check(java, jar, model, atomic, f"{model}-atomic", report_dir, timeout))
            for fault, property_name in MODELS.get(model, {}).items():
                temporal = f"PROPERTY {property_name}" in config.splitlines()
                lines = [
                    line for line in config.splitlines()
                    if not line.startswith(("INVARIANT ", "PROPERTY "))
                ]
                lines.append("INVARIANT TypeOK")
                if property_name != "Deadlock":
                    lines.append(f"{'PROPERTY' if temporal else 'INVARIANT'} {property_name}")
                broken = "\n".join(lines).replace('Fault = "none"', f'Fault = "{fault}"') + "\n"
                results.append(check(java, jar, model, broken, f"{model}-{fault}",
                                     report_dir, timeout, property_name, temporal))
        complete = True
    finally:
        (report_dir / "summary.json").write_text(
            json.dumps({"complete": complete, "cases": results}, indent=2) + "\n", encoding="utf-8"
        )


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model", action="append", choices=tuple(MODELS))
    parser.add_argument("--include-existing", action="store_true")
    parser.add_argument("--report-dir", type=Path)
    parser.add_argument("--timeout", type=int, default=180, help="Seconds allowed per TLC process")
    options = parser.parse_args()
    try:
        java = find_java()
        subprocess.run([java, "-version"], check=True, capture_output=True, timeout=15)
        jar = Path(os.environ.get("TLA2TOOLS_JAR", str(Path.home() / ".aorg/tools/tla2tools.jar"))).resolve()
        if not jar.is_file():
            raise RuntimeError(f"TLC is required at {jar}; set TLA2TOOLS_JAR to an installed tla2tools.jar.")
        if options.timeout <= 0:
            raise RuntimeError("--timeout must be positive.")
        if options.report_dir:
            verify(java, jar, options.model or list(MODELS), options.include_existing,
                   options.report_dir.resolve(), options.timeout)
        else:
            with tempfile.TemporaryDirectory(prefix="autoorg-tlc-reports-") as directory:
                verify(java, jar, options.model or list(MODELS), options.include_existing,
                       Path(directory), options.timeout)
    except (OSError, RuntimeError, subprocess.SubprocessError) as error:
        print(f"Persistence TLA+ verification failed: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
