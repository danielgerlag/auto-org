"""
Real Kubernetes (k3s) horizontal scale test driver for BOTH `.NET 10` and `Python 3.12` runtimes.
Verifies:
  Phase 1 (3 nodes behind k8s LoadBalancer):
    - Out-of-order cross-pod `stash_until`, 5-actor persisted workflows, duplicate envelope retries,
      parked high-value human approvals, 100% Rendezvous-hash node ownership, LB spread, and singleton MetricsActor.
  Phase 2 (Scale UP 3 -> 5 replicas while high-value orders are parked in-flight):
    - Resumes pre-scale-up parked orders on new 5-node owners, sends 20 new orders, verifies 5/5 pod participation & 100% owner accuracy.
  Phase 3 (Scale DOWN 5 -> 2 replicas while high-value orders are parked in-flight):
    - Resumes 5-node parked orders on 2 surviving pods, sends 12 new orders + Phase 1 duplicate redeliveries,
      verifies 0 duplicate captures, exact MetricsActor conservation across all 56 orders, and intact Postgres audit log.
"""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor, as_completed
import hashlib
import json
import subprocess
import sys
import time
from typing import Any
from urllib.request import Request, urlopen

NS = "autoorg-scale"
KCTX = "colima-aorg-k3s"


def kubectl(*args: str, check: bool = True) -> str:
    res = subprocess.run(
        ["kubectl", "--context", KCTX, "-n", NS, *args],
        capture_output=True,
        text=True,
        check=check,
    )
    return res.stdout.strip()


def psql_query(db: str, sql: str) -> str:
    pod = kubectl("get", "pod", "-l", "app=postgres", "-o", "jsonpath={.items[0].metadata.name}")
    res = subprocess.run(
        ["kubectl", "--context", KCTX, "-n", NS, "exec", pod, "--", "psql", "-U", "autoorg", "-d", db, "-At", "-F", "|", "-c", sql],
        capture_output=True,
        text=True,
        check=True,
    )
    return res.stdout.strip()


def rendezvous_owner(actor_name: str, key: str, peers: list[str]) -> str:
    rkey = f"{actor_name}::{key}"
    best = peers[0]
    best_score = int.from_bytes(hashlib.sha256(f"{rkey}@{best}".encode("utf-8")).digest()[:8], "big")
    for p in peers[1:]:
        s = int.from_bytes(hashlib.sha256(f"{rkey}@{p}".encode("utf-8")).digest()[:8], "big")
        if s > best_score or (s == best_score and p < best):
            best = p
            best_score = s
    return best


def http_json(url: str, body: dict[str, Any] | None = None, timeout: float = 20.0) -> dict[str, Any]:
    data = json.dumps(body).encode("utf-8") if body is not None else None
    req = Request(url, data=data, headers={"Content-Type": "application/json"} if data else {}, method="POST" if data else "GET")
    with urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def wait_for_ring(lb_url: str, expected_count: int, timeout_s: float = 90.0) -> list[str]:
    deadline = time.time() + timeout_s
    while time.time() < deadline:
        try:
            # Poll several times through the LB to make sure every pod sees the converged ring
            seen_rings = set()
            ring: list[str] = []
            for _ in range(max(4, expected_count * 2)):
                r = http_json(f"{lb_url}/ring", timeout=5.0)
                peers = sorted(r.get("peers") or [])
                if len(peers) == expected_count:
                    seen_rings.add(tuple(peers))
                    ring = peers
                else:
                    seen_rings.clear()
                    break
            if len(seen_rings) == 1 and len(ring) == expected_count:
                return ring
        except Exception:
            pass
        time.sleep(1.5)
    raise RuntimeError(f"Timed out waiting for {expected_count}-node ring on {lb_url}")


def scale_deployment(deploy: str, replicas: int, lb_url: str) -> list[str]:
    print(f"  [k8s] Scaling deployment/{deploy} -> {replicas} replicas...")
    kubectl("scale", f"deployment/{deploy}", f"--replicas={replicas}")
    kubectl("rollout", "status", f"deployment/{deploy}", "--timeout=120s")
    # Wait until terminated pods are fully gone so Endpoints & headless DNS reflect exact replica count
    deadline = time.time() + 90
    while time.time() < deadline:
        raw = kubectl("get", "pods", "-l", f"app={deploy}", "-o", "json")
        items = json.loads(raw).get("items", [])
        ready = [
            p for p in items
            if p["status"].get("phase") == "Running"
            and p["metadata"].get("deletionTimestamp") is None
            and all(cs.get("ready") for cs in p["status"].get("containerStatuses", []))
        ]
        if len(items) == replicas and len(ready) == replicas:
            break
        time.sleep(1.0)
    # Give kube-dns + 500ms router cache a brief settle moment
    time.sleep(1.5)
    ring = wait_for_ring(lb_url, replicas)
    print(f"  [k8s] Converged {replicas}-node ring: {ring}")
    return ring


def send_order(lb_url: str, order_id: str, amount: int, out_of_order: bool) -> list[str]:
    ingress_pods: list[str] = []
    if out_of_order:
        # Send OrderPlaced FIRST (must stash_until customer_verified across pods!), then CustomerVerified
        r1 = http_json(f"{lb_url}/ingress/OrderIntakeActor/OrderPlaced", {
            "correlationId": order_id, "sender": "Gateway", "envelopeId": f"env-place-{order_id}",
            "payload": {"order_id": order_id, "amount_usd": amount, "qty": 2},
        })
        ingress_pods.append(r1["ingressPod"])
        r2 = http_json(f"{lb_url}/ingress/OrderIntakeActor/CustomerVerified", {
            "correlationId": order_id, "sender": "Gateway", "envelopeId": f"env-verify-{order_id}",
            "payload": {"order_id": order_id, "risk_score": 0.1},
        })
        ingress_pods.append(r2["ingressPod"])
    else:
        r1 = http_json(f"{lb_url}/ingress/OrderIntakeActor/CustomerVerified", {
            "correlationId": order_id, "sender": "Gateway", "envelopeId": f"env-verify-{order_id}",
            "payload": {"order_id": order_id, "risk_score": 0.1},
        })
        ingress_pods.append(r1["ingressPod"])
        r2 = http_json(f"{lb_url}/ingress/OrderIntakeActor/OrderPlaced", {
            "correlationId": order_id, "sender": "Gateway", "envelopeId": f"env-place-{order_id}",
            "payload": {"order_id": order_id, "amount_usd": amount, "qty": 2},
        })
        ingress_pods.append(r2["ingressPod"])
    return ingress_pods


def approve_order(lb_url: str, order_id: str) -> str:
    r = http_json(f"{lb_url}/ingress/PaymentActor/ApprovalGranted", {
        "correlationId": order_id,
        "sender": "FinanceLead",
        "envelopeId": f"env-approve-{order_id}",
        "payload": {"order_id": order_id, "role": "FinanceLead", "payload_hash": order_id},
    })
    return r["ingressPod"]


def verify_phase_ownership(db: str, runtime: str, after_id: int, expected_ring: list[str], phase_label: str) -> int:
    rows = psql_query(
        db,
        f"SELECT id, actor_name, actor_key, msg_type, outcome, ingress_pod, executed_pod, peer_ring "
        f"FROM scale_executions WHERE runtime='{runtime}' AND id > {after_id} ORDER BY id",
    )
    assert rows, f"[{runtime} {phase_label}] No actor executions recorded!"
    mismatches = []
    exec_pods: set[str] = set()
    ingress_pods: set[str] = set()
    max_id = after_id
    total = 0
    for line in rows.splitlines():
        rid_s, actor, key, msg_type, outcome, ing, exe, ring_csv = line.split("|")
        rid = int(rid_s)
        max_id = max(max_id, rid)
        total += 1
        exec_pods.add(exe)
        ingress_pods.add(ing)
        ring = sorted([p for p in ring_csv.split(",") if p])
        expected = rendezvous_owner(actor, key, ring)
        if exe != expected:
            mismatches.append(f"id={rid} {actor}::{key} expected={expected} actual={exe} ring={ring}")

    print(
        f"  [{runtime} {phase_label}] turns={total} | ingress_pods={len(ingress_pods)}/{len(expected_ring)} "
        f"| active_owner_pods={len(exec_pods)}/{len(expected_ring)} | owner_mismatches={len(mismatches)}"
    )
    assert not mismatches, f"[{runtime} {phase_label}] Node ownership mismatches: {mismatches[:5]}"
    assert len(exec_pods) == len(expected_ring), (
        f"[{runtime} {phase_label}] Expected all {len(expected_ring)} pods to own/execute actors, got {exec_pods}"
    )
    return max_id


def run_runtime_scale_test(runtime: str, deploy: str, db: str, lb_url: str) -> None:
    print(f"\n==================================================================")
    print(f" HORIZONTAL SCALE TEST: {runtime.upper()} ({lb_url})")
    print(f"==================================================================")

    # Reset DB tables cleanly for repeatable runs
    psql_query(db, "TRUNCATE autoorg_actors, autoorg_audit_log, scale_executions, scale_captures RESTART IDENTITY;")

    # --- PHASE 1: 3-node cluster behind LoadBalancer ---
    ring3 = scale_deployment(deploy, 3, lb_url)
    p1_orders = [(f"ORD-P1-{i:02d}", 750 if i % 3 == 0 else 200, i % 2 == 0) for i in range(1, 25)]
    p1_parked = [oid for oid, amt, _ in p1_orders if amt > 500]  # 8 high-value orders parked!

    all_ing_p1: set[str] = set()
    with ThreadPoolExecutor(max_workers=8) as pool:
        futs = [pool.submit(send_order, lb_url, oid, amt, ooo) for oid, amt, ooo in p1_orders]
        for f in as_completed(futs):
            all_ing_p1.update(f.result())

    # Send duplicate envelope_id retries for 4 already-completed orders -> must deduplicate cleanly!
    for oid, amt, _ in p1_orders[:4]:
        http_json(f"{lb_url}/ingress/OrderIntakeActor/OrderPlaced", {
            "correlationId": oid, "sender": "Gateway", "envelopeId": f"env-place-{oid}",
            "payload": {"order_id": oid, "amount_usd": amt, "qty": 2},
        })

    assert len(all_ing_p1) >= 2, f"[{runtime} P1] Load balancer did not spread ingress across pods: {all_ing_p1}"
    last_id = verify_phase_ownership(db, runtime, 0, ring3, "Phase1-3Nodes")

    # Verify MetricsActor singleton after Phase 1: 16 auto-captured orders * $200 = $3200
    m1 = http_json(f"{lb_url}/state/MetricsActor/__singleton__")
    assert m1["fields"]["completed_orders"] == 16, f"P1 expected 16 completed, got {m1}"
    assert m1["fields"]["total_revenue_usd"] == 3200, f"P1 expected $3200, got {m1}"
    print(f"  [{runtime} Phase1-3Nodes] MetricsActor OK: completed=16, revenue=$3200 (8 high-value parked for scale-up)")

    # --- PHASE 2: Scale UP 3 -> 5 replicas while 8 high-value orders are parked ---
    ring5 = scale_deployment(deploy, 5, lb_url)
    p2_orders = [(f"ORD-P2-{i:02d}", 750 if i % 3 == 0 else 200, i % 2 == 1) for i in range(1, 21)]
    p2_parked = [oid for oid, amt, _ in p2_orders if amt > 500]  # 6 high-value orders parked for scale-down!

    with ThreadPoolExecutor(max_workers=10) as pool:
        futs = [pool.submit(approve_order, lb_url, oid) for oid in p1_parked]
        futs += [pool.submit(send_order, lb_url, oid, amt, ooo) for oid, amt, ooo in p2_orders]
        for f in as_completed(futs):
            f.result()

    last_id = verify_phase_ownership(db, runtime, last_id, ring5, "Phase2-ScaleUp-5Nodes")
    # Completed so far: 16 (P1 auto) + 8 (P1 approved) + 14 (P2 auto) = 38; revenue = 16*200 + 8*750 + 14*200 = 12000
    m2 = http_json(f"{lb_url}/state/MetricsActor/__singleton__")
    assert m2["fields"]["completed_orders"] == 38, f"P2 expected 38 completed, got {m2}"
    assert m2["fields"]["total_revenue_usd"] == 12000, f"P2 expected $12000, got {m2}"
    print(f"  [{runtime} Phase2-ScaleUp-5Nodes] MetricsActor OK: completed=38, revenue=$12000 (6 high-value parked for scale-down)")

    # --- PHASE 3: Scale DOWN 5 -> 2 replicas while 6 high-value orders are parked ---
    ring2 = scale_deployment(deploy, 2, lb_url)
    p3_orders = [(f"ORD-P3-{i:02d}", 200, i % 2 == 0) for i in range(1, 13)]  # 12 auto-capture orders

    with ThreadPoolExecutor(max_workers=8) as pool:
        futs = [pool.submit(approve_order, lb_url, oid) for oid in p2_parked]
        futs += [pool.submit(send_order, lb_url, oid, amt, ooo) for oid, amt, ooo in p3_orders]
        # Also re-deliver old Phase 1 & Phase 2 envelope IDs onto the 2 surviving pods to test cross-scale dedup!
        for oid in [p1_orders[0][0], p1_parked[0]]:
            futs.append(pool.submit(http_json, f"{lb_url}/ingress/OrderIntakeActor/OrderPlaced", {
                "correlationId": oid, "sender": "Gateway", "envelopeId": f"env-place-{oid}",
                "payload": {"order_id": oid, "amount_usd": 200, "qty": 2},
            }))
        for f in as_completed(futs):
            f.result()

    verify_phase_ownership(db, runtime, last_id, ring2, "Phase3-ScaleDown-2Nodes")

    # Final global invariants across ALL 56 orders (42 * $200 + 14 * $750 = $8400 + $10500 = $18900)
    m3 = http_json(f"{lb_url}/state/MetricsActor/__singleton__")
    assert m3["fields"]["completed_orders"] == 56, f"Final expected 56 completed, got {m3}"
    assert m3["fields"]["total_revenue_usd"] == 18900, f"Final expected $18900, got {m3}"

    cap_stats = psql_query(db, f"SELECT COUNT(*), COALESCE(MAX(capture_count), 0), COALESCE(SUM(amount_usd), 0) FROM scale_captures WHERE runtime='{runtime}'")
    cap_cnt, max_dup, cap_sum = [int(x) for x in cap_stats.split("|")]
    assert cap_cnt == 56, f"Expected 56 unique PaymentApi captures, got {cap_cnt}"
    assert max_dup == 1, f"Duplicate irreversible capture detected! max_capture_count={max_dup}"
    assert cap_sum == 18900, f"Captured revenue mismatch: {cap_sum}"

    audit_cnt = int(psql_query(db, "SELECT COUNT(*) FROM autoorg_audit_log WHERE store_name='OrderAuditLog'"))
    assert audit_cnt == 56, f"Expected 56 audit log entries, got {audit_cnt}"

    # Verify scale back to 3 replicas cleanly
    scale_deployment(deploy, 3, lb_url)
    print(f"  [PASS] {runtime.upper()}: 56/56 orders completed, $18,900 exact revenue, 0 duplicate captures, 56/56 audit log rows, 100% owner-node accuracy across 3 -> 5 -> 2 -> 3 nodes!")


def main() -> None:
    dotnet_url = sys.argv[1]
    python_url = sys.argv[2]
    run_runtime_scale_test("dotnet", "autoorg-dotnet", "autoorg_dotnet", dotnet_url)
    run_runtime_scale_test("python", "autoorg-python", "autoorg_python", python_url)
    print("\nALL HORIZONTAL SCALE TESTS PASSED FOR BOTH .NET 10 AND PYTHON 3.12 ON K3S!")


if __name__ == "__main__":
    main()
