#!/usr/bin/env python3
"""
Azure AKS Horizontal Scale + Chaos Verifier for ALL 3 auto-org runtimes:
  1. .NET 10 OrgFabricEngine + Rendezvous OrgClusterRouter + Azure Postgres Flexible Server
  2. .NET 10 Microsoft Orleans 10.4.2 Silo Mesh + Azure Table Storage + Azure Postgres
  3. Python 3.12 AutoOrgLangGraphEngine + Rendezvous OrgClusterRouter + Azure Postgres Flexible Server

Exercises across real Azure VMs & Azure Standard Load Balancers:
  - Phase 1 (3 nodes across 3 Azure VMs): 24 orders (16 low + 8 parked high-value), out-of-order stash_until, duplicate retries
  - Phase 2 (Scale-Up 3 -> 5 nodes): approve 8 parked orders on new ring + 20 new orders (14 low + 6 parked)
  - Phase 3 (Scale-Down 5 -> 2 nodes + LIVE CHAOS POD KILL): approve 6 parked orders + 12 new orders while force-killing an active pod mid-flight
  - Phase 4 (Scale Back 2 -> 3 nodes): verify clean convergence + exact global invariants in Azure Postgres
"""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor, as_completed
import hashlib
import json
import os
import ssl
import subprocess
import sys
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen

import psycopg

NAMESPACE = "autoorg-scale"
SA_TOKEN_PATH = "/var/run/secrets/kubernetes.io/serviceaccount/token"
SA_CA_PATH = "/var/run/secrets/kubernetes.io/serviceaccount/ca.crt"
IN_CLUSTER = os.path.exists(SA_TOKEN_PATH)


def k8s_api(method: str, path: str, body: dict | None = None, content_type: str = "application/json") -> dict:
    with open(SA_TOKEN_PATH, encoding="utf-8") as f:
        token = f.read().strip()
    ctx = ssl.create_default_context(cafile=SA_CA_PATH)
    url = f"https://kubernetes.default.svc{path}"
    data = json.dumps(body).encode("utf-8") if body is not None else None
    req = Request(url, data=data, method=method)
    req.add_header("Authorization", f"Bearer {token}")
    if body is not None:
        req.add_header("Content-Type", content_type)
    with urlopen(req, context=ctx, timeout=20.0) as resp:
        return json.loads(resp.read().decode("utf-8"))


def k8s_scale(deployment: str, replicas: int) -> None:
    if IN_CLUSTER:
        k8s_api(
            "PATCH",
            f"/apis/apps/v1/namespaces/{NAMESPACE}/deployments/{deployment}/scale",
            {"spec": {"replicas": replicas}},
            content_type="application/merge-patch+json",
        )
    else:
        kubectl("-n", NAMESPACE, "scale", f"deployment/{deployment}", f"--replicas={replicas}")


def k8s_wait_ready(deployment: str, replicas: int, timeout: float = 240.0) -> None:
    if not IN_CLUSTER:
        kubectl("-n", NAMESPACE, "rollout", "status", f"deployment/{deployment}", f"--timeout={int(timeout)}s")
        return
    deadline = time.time() + timeout
    while time.time() < deadline:
        dep = k8s_api("GET", f"/apis/apps/v1/namespaces/{NAMESPACE}/deployments/{deployment}")
        st = dep.get("status", {})
        if (
            dep.get("spec", {}).get("replicas") == replicas
            and st.get("readyReplicas") == replicas
            and st.get("updatedReplicas") == replicas
            and st.get("replicas") == replicas
        ):
            return
        time.sleep(2.0)
    raise AssertionError(f"Deployment {deployment} did not reach {replicas} ready replicas within {timeout}s")


def k8s_pods(deployment: str) -> list[dict]:
    if IN_CLUSTER:
        res = k8s_api("GET", f"/api/v1/namespaces/{NAMESPACE}/pods?labelSelector=app%3D{deployment}")
        return [
            p for p in res.get("items", [])
            if p.get("metadata", {}).get("deletionTimestamp") is None
            and p.get("status", {}).get("phase") == "Running"
        ]
    out = kubectl("-n", NAMESPACE, "get", "pods", "-l", f"app={deployment}", "-o", "json")
    data = json.loads(out)
    return [
        p for p in data.get("items", [])
        if p.get("metadata", {}).get("deletionTimestamp") is None
        and p.get("status", {}).get("phase") == "Running"
    ]


def k8s_force_kill_pod(pod_name: str) -> None:
    if IN_CLUSTER:
        k8s_api(
            "DELETE",
            f"/api/v1/namespaces/{NAMESPACE}/pods/{pod_name}?gracePeriodSeconds=0",
            {"gracePeriodSeconds": 0, "propagationPolicy": "Background"},
        )
    else:
        kubectl("-n", NAMESPACE, "delete", "pod", pod_name, "--grace-period=0", "--force")


def rendezvous_owner(actor: str, key: str, peers: list[str]) -> str:
    best_peer = peers[0]
    best_score = -1
    for p in peers:
        digest = hashlib.sha256(f"{actor}::{key}@{p}".encode("utf-8")).digest()
        score = int.from_bytes(digest[:8], "big")
        if score > best_score or (score == best_score and p < best_peer):
            best_score = score
            best_peer = p
    return best_peer


def kubectl(*args: str) -> str:
    res = subprocess.run(["kubectl", *args], capture_output=True, text=True, check=True)
    return res.stdout.strip()


def http_json(url: str, body: dict | None = None, timeout: float = 25.0, retries: int = 8) -> dict:
    """HTTP helper with realistic client-side retry on transient LB resets during pod kills/scale transitions."""
    data = json.dumps(body).encode("utf-8") if body is not None else None
    last_err: Exception | None = None
    for attempt in range(retries):
        req = Request(url, data=data, method="POST" if body is not None else "GET")
        if body is not None:
            req.add_header("Content-Type", "application/json")
        try:
            with urlopen(req, timeout=timeout) as resp:
                return json.loads(resp.read().decode("utf-8"))
        except (HTTPError, URLError, TimeoutError, ConnectionResetError, OSError) as exc:
            last_err = exc
            if isinstance(exc, HTTPError) and 400 <= exc.code < 500 and exc.code != 429:
                raise
            time.sleep(min(2.0, 0.35 * (attempt + 1)))
    raise RuntimeError(f"HTTP call failed after {retries} retries to {url}: {last_err}")


def pg_query(pg_host: str, pg_user: str, pg_pass: str, db: str, sql: str) -> list[tuple]:
    conn_str = f"postgresql://{pg_user}:{pg_pass}@{pg_host}:5432/{db}?sslmode=require"
    with psycopg.connect(conn_str) as conn:
        with conn.cursor() as cur:
            cur.execute(sql)
            return cur.fetchall() if cur.description else []


def scale_and_wait_ring(deployment: str, lb_url: str, replicas: int, is_orleans: bool = False) -> list[str]:
    print(f"  [aks] Scaling deployment/{deployment} -> {replicas} replicas...", flush=True)
    k8s_scale(deployment, replicas)
    k8s_wait_ready(deployment, replicas, timeout=240.0)

    # Wait until every running pod reports the exact converged N-node ring
    deadline = time.time() + (90 if is_orleans else 60)
    last_rings: dict[str, list[str]] = {}
    while time.time() < deadline:
        seen: dict[str, list[str]] = {}
        for _ in range(max(12, replicas * 4)):
            try:
                info = http_json(f"{lb_url}/ring", timeout=10.0, retries=3)
                seen[info["self"]] = sorted(info["peers"])
            except Exception:
                pass
        last_rings = seen
        if len(seen) == replicas and all(len(p) == replicas for p in seen.values()):
            ring_set = {tuple(p) for p in seen.values()}
            if len(ring_set) == 1:
                ring = list(next(iter(ring_set)))
                pods = k8s_pods(deployment)
                pods_nodes = " ".join(f"{p['status'].get('podIP')}@{p['spec'].get('nodeName')}" for p in pods)
                print(f"  [aks] Converged {replicas}-node ring: {ring}  (VMs: {pods_nodes})", flush=True)
                return ring
        time.sleep(2.0)
    raise AssertionError(f"Ring failed to converge for {deployment} -> {replicas}. Last seen: {last_rings}")


def send_order(lb_url: str, oid: str, amount: int, out_of_order: bool, send_duplicate: bool) -> set[str]:
    ingress_pods: set[str] = set()
    if out_of_order:
        r1 = http_json(f"{lb_url}/ingress/OrderIntakeActor/OrderPlaced", {
            "correlationId": oid,
            "sender": "Gateway",
            "envelopeId": f"env-place-{oid}",
            "payload": {"order_id": oid, "amount_usd": amount, "qty": 2},
        })
        ingress_pods.add(r1["ingressPod"])
        r2 = http_json(f"{lb_url}/ingress/OrderIntakeActor/CustomerVerified", {
            "correlationId": oid,
            "sender": "Gateway",
            "envelopeId": f"env-ver-{oid}",
            "payload": {"order_id": oid, "risk_score": 0.1},
        })
        ingress_pods.add(r2["ingressPod"])
    else:
        r1 = http_json(f"{lb_url}/ingress/OrderIntakeActor/CustomerVerified", {
            "correlationId": oid,
            "sender": "Gateway",
            "envelopeId": f"env-ver-{oid}",
            "payload": {"order_id": oid, "risk_score": 0.1},
        })
        ingress_pods.add(r1["ingressPod"])
        r2 = http_json(f"{lb_url}/ingress/OrderIntakeActor/OrderPlaced", {
            "correlationId": oid,
            "sender": "Gateway",
            "envelopeId": f"env-place-{oid}",
            "payload": {"order_id": oid, "amount_usd": amount, "qty": 2},
        })
        ingress_pods.add(r2["ingressPod"])

    if send_duplicate:
        rdup = http_json(f"{lb_url}/ingress/OrderIntakeActor/OrderPlaced", {
            "correlationId": oid,
            "sender": "Gateway",
            "envelopeId": f"env-place-{oid}",
            "payload": {"order_id": oid, "amount_usd": amount, "qty": 2},
        })
        ingress_pods.add(rdup["ingressPod"])
    return ingress_pods


def approve_order(lb_url: str, oid: str) -> str:
    r = http_json(f"{lb_url}/ingress/PaymentActor/ApprovalGranted", {
        "correlationId": oid,
        "sender": "FinanceLead",
        "envelopeId": f"env-appr-{oid}",
        "payload": {"order_id": oid, "role": "FinanceLead", "payload_hash": oid},
    })
    return r["ingressPod"]


def verify_phase_routing(
    pg_host: str, pg_user: str, pg_pass: str,
    db: str, runtime: str, phase: str,
    min_id: int, ring: list[str],
    check_rendezvous: bool,
) -> int:
    rows = pg_query(pg_host, pg_user, pg_pass, db, f"""
        SELECT id, actor_name, actor_key, ingress_pod, executed_pod, outcome
        FROM scale_executions
        WHERE id > {min_id}
        ORDER BY id
    """)
    assert rows, f"[{runtime} {phase}] No scale_executions recorded!"
    max_id = max(r[0] for r in rows)
    ing_pods = {r[3] for r in rows}
    exec_pods = {r[4] for r in rows}
    cross_pod = sum(1 for r in rows if r[3] != r[4])

    if check_rendezvous:
        mismatches = []
        for rid, actor, key, ing, ex, out in rows:
            expected = rendezvous_owner(actor, key, ring)
            if ex != expected:
                mismatches.append((rid, actor, key, expected, ex))
        print(
            f"  [{runtime} {phase}] turns={len(rows)} | cross_pod={cross_pod} | "
            f"ingress={len(ing_pods)}/{len(ring)} | owners={len(exec_pods)}/{len(ring)} | owner_mismatches={len(mismatches)}",
            flush=True,
        )
        assert not mismatches, f"[{runtime} {phase}] Rendezvous owner mismatches: {mismatches[:5]}"
    else:
        # For Microsoft Orleans: verify every (actor, key) has single-activation affinity during steady state
        owners_per_grain: dict[tuple[str, str], set[str]] = {}
        for _, actor, key, _, ex, _ in rows:
            owners_per_grain.setdefault((actor, key), set()).add(ex)
        split_brains = {k: v for k, v in owners_per_grain.items() if len(v) > 1}
        print(
            f"  [{runtime} {phase}] turns={len(rows)} | cross_silo={cross_pod} | "
            f"ingress={len(ing_pods)}/{len(ring)} | active_silos={len(exec_pods)}/{len(ring)} | "
            f"grains={len(owners_per_grain)} | split_brains={len(split_brains)}",
            flush=True,
        )
        assert not split_brains, f"[{runtime} {phase}] Orleans split-brain activations detected: {split_brains}"

    # Verify multi-node spread across the ring (with 20+ orders across 5 actors, all nodes should participate)
    assert len(exec_pods) >= min(len(ring), 2), f"[{runtime} {phase}] Expected distributed execution across ring, got {exec_pods}"
    return max_id


def run_runtime_scale_test(
    pg_host: str, pg_user: str, pg_pass: str,
    runtime: str, deployment: str, db: str, lb_url: str,
    is_orleans: bool = False,
) -> dict:
    print(f"\n{'=' * 72}\n AZURE AKS HORIZONTAL SCALE + CHAOS TEST: {runtime.upper()} ({lb_url})\n{'=' * 72}", flush=True)

    # Clean tables so each run starts from a known zero state
    pg_query(pg_host, pg_user, pg_pass, db, "TRUNCATE TABLE scale_executions, scale_captures RESTART IDENTITY;")
    pg_query(pg_host, pg_user, pg_pass, db, "DELETE FROM autoorg_audit_log WHERE store_name = 'OrderAuditLog';")
    if not is_orleans:
        pg_query(pg_host, pg_user, pg_pass, db, "DELETE FROM autoorg_actors;")

    # ==================== PHASE 1: 3 NODES ====================
    ring3 = scale_and_wait_ring(deployment, lb_url, 3, is_orleans=is_orleans)
    p1_low = [(f"{runtime}-p1-low-{i:02d}", 200) for i in range(1, 17)]       # 16 x $200 = $3,200
    p1_high = [(f"{runtime}-p1-hi-{i:02d}", 700) for i in range(1, 9)]        # 8 x $700 = $5,600 (parked!)

    with ThreadPoolExecutor(max_workers=8) as pool:
        futs = [
            pool.submit(send_order, lb_url, oid, amt, out_of_order=(idx % 2 == 0), send_duplicate=(idx % 3 == 0))
            for idx, (oid, amt) in enumerate(p1_low + p1_high)
        ]
        for f in as_completed(futs):
            f.result()

    last_id = verify_phase_routing(pg_host, pg_user, pg_pass, db, runtime, "Phase1-3Nodes", 0, ring3, check_rendezvous=not is_orleans)
    m1 = http_json(f"{lb_url}/state/MetricsActor/__singleton__")
    assert m1["fields"]["completed_orders"] == 16 and m1["fields"]["total_revenue_usd"] == 3200, f"Phase 1 metrics wrong: {m1}"
    print(f"  [{runtime} Phase1-3Nodes] MetricsActor OK: completed=16, revenue=$3200 (8 high-value parked)", flush=True)

    # ==================== PHASE 2: SCALE UP 3 -> 5 NODES ====================
    ring5 = scale_and_wait_ring(deployment, lb_url, 5, is_orleans=is_orleans)
    p2_low = [(f"{runtime}-p2-low-{i:02d}", 250) for i in range(1, 15)]       # 14 x $250 = $3,500 (Wait: 14*250 = 3500; 3200+5600+3500 = 12300)
    p2_high = [(f"{runtime}-p2-hi-{i:02d}", 650) for i in range(1, 7)]        # 6 x $650 = $3,900 (parked!)

    with ThreadPoolExecutor(max_workers=10) as pool:
        futs = [pool.submit(approve_order, lb_url, oid) for oid, _ in p1_high]
        futs += [
            pool.submit(send_order, lb_url, oid, amt, out_of_order=(idx % 2 == 1), send_duplicate=(idx % 4 == 0))
            for idx, (oid, amt) in enumerate(p2_low + p2_high)
        ]
        for f in as_completed(futs):
            f.result()

    last_id = verify_phase_routing(pg_host, pg_user, pg_pass, db, runtime, "Phase2-ScaleUp-5Nodes", last_id, ring5, check_rendezvous=not is_orleans)
    m2 = http_json(f"{lb_url}/state/MetricsActor/__singleton__")
    assert m2["fields"]["completed_orders"] == 38 and m2["fields"]["total_revenue_usd"] == 12300, f"Phase 2 metrics wrong: {m2}"
    print(f"  [{runtime} Phase2-ScaleUp-5Nodes] MetricsActor OK: completed=38, revenue=$12300 (6 high-value parked)", flush=True)

    # ==================== PHASE 3: SCALE DOWN 5 -> 2 NODES + LIVE POD KILL ====================
    ring2 = scale_and_wait_ring(deployment, lb_url, 2, is_orleans=is_orleans)
    p3_low = [(f"{runtime}-p3-low-{i:02d}", 250) for i in range(1, 13)]       # 12 x $250 = $3,000 -> total 56 orders, $19,200

    # Pick one live pod to kill mid-flight during Phase 3 traffic!
    victim_pod = k8s_pods(deployment)[0]["metadata"]["name"]

    def _chaos_kill() -> None:
        time.sleep(0.8)
        print(f"  [chaos] Force-killing live pod {victim_pod} mid-traffic!", flush=True)
        k8s_force_kill_pod(victim_pod)

    with ThreadPoolExecutor(max_workers=8) as pool:
        futs = [pool.submit(approve_order, lb_url, oid) for oid, _ in p2_high]
        futs += [
            pool.submit(send_order, lb_url, oid, amt, out_of_order=(idx % 2 == 0), send_duplicate=True)
            for idx, (oid, amt) in enumerate(p3_low)
        ]
        chaos_fut = pool.submit(_chaos_kill)
        for f in as_completed(futs):
            f.result()
        chaos_fut.result()

    # Wait for Kubernetes to replace the force-killed pod cleanly
    k8s_wait_ready(deployment, 2, timeout=180.0)

    # ==================== PHASE 4: RESTORE 2 -> 3 NODES & VERIFY GLOBAL INVARIANTS ====================
    scale_and_wait_ring(deployment, lb_url, 3, is_orleans=is_orleans)

    expected_orders = 16 + 8 + 14 + 6 + 12  # 56
    expected_rev = 3200 + 5600 + 3500 + 3900 + 3000  # 19200
    # Allow up to 15s for autonomous background stale-outbox recovery after a mid-flight SIGKILL
    m3 = http_json(f"{lb_url}/state/MetricsActor/__singleton__")
    deadline = time.time() + 15.0
    while m3["fields"]["completed_orders"] < expected_orders and time.time() < deadline:
        time.sleep(1.0)
        m3 = http_json(f"{lb_url}/state/MetricsActor/__singleton__")
    assert m3["fields"]["completed_orders"] == expected_orders, f"Expected {expected_orders} completed orders, got {m3}"
    assert m3["fields"]["total_revenue_usd"] == expected_rev, f"Expected ${expected_rev} revenue, got {m3}"

    cap_rows = pg_query(pg_host, pg_user, pg_pass, db, "SELECT count(*), coalesce(max(capture_count), 0), coalesce(sum(amount_usd), 0) FROM scale_captures;")
    cap_count, max_cap, cap_sum = cap_rows[0]
    assert cap_count == expected_orders, f"[{runtime}] Expected {expected_orders} captures, got {cap_count}"
    assert max_cap == 1, f"[{runtime}] DUPLICATE PAYMENT CAPTURE DETECTED! max(capture_count)={max_cap}"
    assert cap_sum == expected_rev, f"[{runtime}] Expected capture sum ${expected_rev}, got ${cap_sum}"

    audit_count = pg_query(pg_host, pg_user, pg_pass, db, "SELECT count(*) FROM autoorg_audit_log WHERE store_name = 'OrderAuditLog';")[0][0]
    assert audit_count == expected_orders, f"[{runtime}] Expected {expected_orders} OrderAuditLog rows, got {audit_count}"

    tot_turns, xpod_turns, distinct_pods = pg_query(pg_host, pg_user, pg_pass, db, """
        SELECT count(*), count(*) FILTER (WHERE ingress_pod <> executed_pod), count(DISTINCT executed_pod)
        FROM scale_executions;
    """)[0]

    print(
        f"  [PASS] {runtime.upper()}: {expected_orders}/{expected_orders} orders, ${expected_rev:,} exact revenue, "
        f"0 duplicate captures, {audit_count}/{expected_orders} audit rows, "
        f"{xpod_turns}/{tot_turns} cross-node hops across {distinct_pods} pods (survived 3->5->2->3 + live pod kill)!",
        flush=True,
    )
    return {
        "runtime": runtime,
        "orders": expected_orders,
        "revenue": expected_rev,
        "turns": tot_turns,
        "cross_pod": xpod_turns,
        "distinct_pods": distinct_pods,
        "audit_rows": audit_count,
    }


def main() -> None:
    cfg: dict[str, str] = {}
    if IN_CLUSTER and os.environ.get("PG_HOST"):
        cfg = {
            "PG_HOST": os.environ["PG_HOST"],
            "PG_USER": os.environ["PG_USER"],
            "PG_PASS": os.environ["PG_PASS"],
            "DOTNET_URL": os.environ.get("DOTNET_URL", "http://autoorg-dotnet-lb"),
            "ORLEANS_URL": os.environ.get("ORLEANS_URL", "http://autoorg-orleans-lb"),
            "PYTHON_URL": os.environ.get("PYTHON_URL", "http://autoorg-python-lb"),
        }
    else:
        env_file = sys.argv[1] if len(sys.argv) > 1 else "infra/scale-test/azure/.azure-env.local"
        with open(env_file, encoding="utf-8") as f:
            for line in f:
                line = line.strip()
                if line and "=" in line and not line.startswith("#"):
                    k, v = line.split("=", 1)
                    cfg[k.strip()] = v.strip()

    results = []
    results.append(run_runtime_scale_test(
        cfg["PG_HOST"], cfg["PG_USER"], cfg["PG_PASS"],
        "dotnet", "autoorg-dotnet", "autoorg_dotnet", cfg["DOTNET_URL"], is_orleans=False,
    ))
    results.append(run_runtime_scale_test(
        cfg["PG_HOST"], cfg["PG_USER"], cfg["PG_PASS"],
        "orleans", "autoorg-orleans", "autoorg_orleans", cfg["ORLEANS_URL"], is_orleans=True,
    ))
    results.append(run_runtime_scale_test(
        cfg["PG_HOST"], cfg["PG_USER"], cfg["PG_PASS"],
        "python", "autoorg-python", "autoorg_python", cfg["PYTHON_URL"], is_orleans=False,
    ))

    print("\n" + "=" * 72)
    print(" ALL 3 AZURE AKS HORIZONTAL SCALE + CHAOS TESTS PASSED!")
    for r in results:
        print(f"   - {r['runtime']:8s}: {r['orders']}/56 orders | ${r['revenue']:,} | {r['cross_pod']}/{r['turns']} cross-node hops | {r['distinct_pods']} pods")
    print("=" * 72)


if __name__ == "__main__":
    main()
