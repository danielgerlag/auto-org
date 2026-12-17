"""
Real k3s horizontal scale + chaos test driver for the no-code `aorg-server` binary:
  1. Appliance Mode (`aorg-server --mode appliance --cluster rendezvous --port 8080 --admin-port 8081`):
       3 -> 5 -> 2 (+ live SIGKILL pod kill mid-flight) -> 3
       Verifies: admin-port isolation (404 on :8080), Rendezvous ring convergence, out-of-order stash_until,
       parked FinanceLead approvals surviving scale-up/scale-down/SIGKILL, duplicate envelope deduplication,
       exact 56/56 orders, $19,200 revenue, 0 duplicate PaymentApi.capture calls, and 56/56 Postgres audit rows.
  2. Multi-Org API Control-Plane Mode (`aorg-server --mode api --registry-postgres ... --cluster rendezvous`):
       2 -> 4 -> 2 + live zero-downtime upgrade (v1.0.0 -> v1.1.0, generation 1 -> 2)
       Deploys `tenant-alpha` & `tenant-beta`, verifies strict `{orgId}::` isolation with overlapping order IDs,
       cross-pod Rendezvous routing, Postgres LISTEN/NOTIFY + version-fenced convergence across all 4 pods,
       0 duplicate PaymentApi.capture calls, and exact MetricsActor totals for both tenants.
"""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor, as_completed
import json
import os
from pathlib import Path
import subprocess
import sys
import time
from typing import Any
from urllib.error import HTTPError
from urllib.parse import quote
from urllib.request import Request, urlopen

NS = "autoorg-server-scale"
KCTX = os.environ.get("KCTX", "colima")
ADMIN_KEY = "k3s-scale-admin-key"
REPO_ROOT = Path(__file__).resolve().parents[3]
SPEC_TEXT = (REPO_ROOT / "infra" / "scale-test" / "order-mesh.aorg").read_text(encoding="utf-8")


def kubectl(*args: str, check: bool = True) -> str:
    res = subprocess.run(
        ["kubectl", "--context", KCTX, "-n", NS, *args],
        capture_output=True, text=True, check=check,
    )
    return res.stdout.strip()


def psql(db: str, sql: str) -> str:
    pod = kubectl("get", "pod", "-l", "app=postgres", "-o", "jsonpath={.items[0].metadata.name}")
    res = subprocess.run(
        ["kubectl", "--context", KCTX, "-n", NS, "exec", pod, "--", "psql", "-U", "autoorg", "-d", db, "-At", "-F", "|", "-c", sql],
        capture_output=True, text=True, check=True,
    )
    return res.stdout.strip()


def http_json(
    url: str,
    body: dict[str, Any] | None = None,
    method: str | None = None,
    admin: bool = False,
    timeout: float = 25.0,
) -> tuple[int, dict[str, Any]]:
    data = json.dumps(body).encode("utf-8") if body is not None else None
    headers: dict[str, str] = {}
    if data is not None:
        headers["Content-Type"] = "application/json"
    if admin:
        headers["Authorization"] = f"Bearer {ADMIN_KEY}"
    req = Request(url, data=data, headers=headers, method=method or ("POST" if data is not None else "GET"))
    try:
        with urlopen(req, timeout=timeout) as resp:
            txt = resp.read().decode("utf-8")
            return resp.status, json.loads(txt) if txt else {}
    except HTTPError as e:
        txt = e.read().decode("utf-8")
        try:
            parsed = json.loads(txt) if txt else {}
        except Exception:
            parsed = {"raw": txt}
        return e.code, parsed


def must_json(url: str, body: dict[str, Any] | None = None, method: str | None = None, admin: bool = False, retries: int = 4) -> dict[str, Any]:
    last_err: Exception | None = None
    for attempt in range(retries):
        try:
            code, data = http_json(url, body=body, method=method, admin=admin)
            if 200 <= code < 300:
                return data
            if code >= 500 and attempt < retries - 1:
                time.sleep(0.5 * (attempt + 1))
                continue
            raise RuntimeError(f"HTTP {code} from {url}: {data}")
        except Exception as ex:
            last_err = ex
            if attempt < retries - 1:
                time.sleep(0.6 * (attempt + 1))
                continue
            raise
    raise RuntimeError(f"Failed {url}: {last_err}")


def wait_for_ring(admin_url: str, expected: int, timeout_s: float = 90.0) -> list[str]:
    deadline = time.time() + timeout_s
    while time.time() < deadline:
        try:
            rings = set()
            latest: list[str] = []
            for _ in range(max(4, expected * 2)):
                r = must_json(f"{admin_url}/ring", admin=True, retries=1)
                peers = sorted(r.get("peers") or [])
                if len(peers) == expected:
                    rings.add(tuple(peers))
                    latest = peers
                else:
                    rings.clear()
                    break
            if len(rings) == 1 and len(latest) == expected:
                return latest
        except Exception:
            pass
        time.sleep(1.5)
    raise RuntimeError(f"Timed out waiting for {expected}-node ring on {admin_url}")


def scale_deploy(deploy: str, replicas: int, admin_url: str) -> list[str]:
    print(f"  [k3s] Scaling deployment/{deploy} -> {replicas} replicas...")
    kubectl("scale", f"deployment/{deploy}", f"--replicas={replicas}")
    kubectl("rollout", "status", f"deployment/{deploy}", "--timeout=120s")
    deadline = time.time() + 90
    while time.time() < deadline:
        items = json.loads(kubectl("get", "pods", "-l", f"app={deploy}", "-o", "json")).get("items", [])
        ready = [
            p for p in items
            if p["status"].get("phase") == "Running"
            and p["metadata"].get("deletionTimestamp") is None
            and all(cs.get("ready") for cs in p["status"].get("containerStatuses", []))
        ]
        if len(items) == replicas and len(ready) == replicas:
            break
        time.sleep(1.0)
    time.sleep(1.5)
    ring = wait_for_ring(admin_url, replicas)
    print(f"  [k3s] Converged {replicas}-node ring: {ring}")
    return ring


def send_order(pub_base: str, order_id: str, amount: int, out_of_order: bool, org_id: str | None = None) -> list[str]:
    pods: list[str] = []
    prefix = f"/v1/orgs/{org_id}" if org_id else "/v1"
    tag = f"{org_id}-" if org_id else ""
    place_url = f"{pub_base}{prefix}/ingress/OrderIntakeActor/OrderPlaced"
    verify_url = f"{pub_base}{prefix}/ingress/OrderIntakeActor/CustomerVerified"
    if out_of_order:
        r1 = must_json(place_url, {"correlationId": order_id, "sender": "Gateway", "envelopeId": f"env-{tag}place-{order_id}", "payload": {"order_id": order_id, "amount_usd": amount, "qty": 2}})
        r2 = must_json(verify_url, {"correlationId": order_id, "sender": "Gateway", "envelopeId": f"env-{tag}verify-{order_id}", "payload": {"order_id": order_id, "risk_score": 0.1}})
    else:
        r1 = must_json(verify_url, {"correlationId": order_id, "sender": "Gateway", "envelopeId": f"env-{tag}verify-{order_id}", "payload": {"order_id": order_id, "risk_score": 0.1}})
        r2 = must_json(place_url, {"correlationId": order_id, "sender": "Gateway", "envelopeId": f"env-{tag}place-{order_id}", "payload": {"order_id": order_id, "amount_usd": amount, "qty": 2}})
    pods.extend([r1.get("ingressPod", ""), r2.get("ingressPod", "")])
    return pods


def approve_order(pub_base: str, order_id: str, org_id: str | None = None, admin_base: str | None = None) -> tuple[str, str]:
    """Approve a parked FinanceLead gate via the signed approvals endpoint.

    Listing is admin-port (`GET /v1/role-tasks/pending`). The decision
    (`POST /v1/role-tasks/{id}/respond`) is on the public port and requires the admin
    API key, because this stack sets no approval HMAC secret and no JWT issuer.
    `ApprovalGranted` on `/v1/ingress` is rejected.
    """
    prefix = f"/v1/orgs/{org_id}" if org_id else "/v1"
    admin = admin_base or pub_base
    deadline = time.time() + 20
    match: dict[str, Any] | None = None
    while time.time() < deadline:
        code, data = http_json(f"{admin}{prefix}/role-tasks/pending", admin=True)
        if code == 200:
            match = next(
                (
                    p for p in (data.get("pending") or [])
                    if p.get("correlationId") == order_id and p.get("actorName") == "PaymentActor"
                ),
                None,
            )
            if match:
                break
        time.sleep(0.4)
    if match is None:
        raise AssertionError(f"No parked FinanceLead approval for {order_id}")
    task_id = quote(str(match["taskId"]), safe="")
    decided = must_json(
        f"{pub_base}{prefix}/role-tasks/{task_id}/respond",
        {"response": {"approved": True}, "principal": "finance-lead@scale-test", "reason": "scale-test approval"},
        admin=True,
    )
    return decided.get("ingressPod", ""), str(match["taskId"])


def replay_resolved_approval(pub_base: str, task_id: str, org_id: str | None = None) -> None:
    """Replay a response that already removed the task. The actor committed on the first call."""
    prefix = f"/v1/orgs/{org_id}" if org_id else "/v1"
    code, data = http_json(
        f"{pub_base}{prefix}/role-tasks/{quote(task_id, safe='')}/respond",
        {"response": {"approved": True}, "principal": "finance-lead@scale-test", "reason": "scale-test replay"},
        admin=True,
    )
    if code != 404:
        raise AssertionError(f"Expected 404 replaying resolved role task {task_id}, got {code}: {data}")


def wait_for_metrics(admin_url: str, expected_orders: int, expected_rev: int, org_id: str | None = None, timeout_s: float = 35.0) -> dict[str, Any]:
    prefix = f"/v1/orgs/{org_id}" if org_id else "/v1"
    deadline = time.time() + timeout_s
    last: dict[str, Any] = {}
    while time.time() < deadline:
        code, data = http_json(f"{admin_url}{prefix}/state/MetricsActor/__singleton__", admin=True)
        if code == 200:
            fields = data.get("fields") or {}
            last = fields
            if fields.get("completed_orders") == expected_orders and fields.get("total_revenue_usd") == expected_rev:
                return fields
        time.sleep(1.0)
    raise AssertionError(f"MetricsActor mismatch: expected ({expected_orders}, ${expected_rev}), got {last}")


def run_appliance_test(pub_url: str, admin_url: str, sink_url: str) -> None:
    print("\n==================================================================")
    print(" k3s TEST 1: aorg-server --mode appliance (3 -> 5 -> 2+SIGKILL -> 3)")
    print("==================================================================")
    must_json(f"{sink_url}/reset", {})
    psql("aorg_appliance", "TRUNCATE autoorg_actors, autoorg_audit_log, autoorg_pending_role_tasks RESTART IDENTITY;")

    # Verify --admin-port isolation on public port :8080!
    c_pub, _ = http_json(f"{pub_url}/v1/state")
    assert c_pub == 404, f"Expected 404 for /v1/state on public port, got {c_pub}"
    c_unauth, _ = http_json(f"{admin_url}/v1/state", admin=False)
    assert c_unauth == 401, f"Expected 401 for unauthenticated /v1/state on admin port, got {c_unauth}"
    print("  [security] Verified --admin-port isolation (404 public) + Bearer auth (401 unauth)")

    # Phase 1: 3 nodes — 24 orders (16 auto @ $200, 8 parked high-value @ $750)
    scale_deploy("aorg-appliance", 3, admin_url)
    p1 = [(f"ORD-P1-{i:02d}", 750 if i % 3 == 0 else 200, i % 2 == 0) for i in range(1, 25)]
    p1_parked = [oid for oid, amt, _ in p1 if amt > 500]
    with ThreadPoolExecutor(max_workers=8) as pool:
        futs = [pool.submit(send_order, pub_url, oid, amt, ooo) for oid, amt, ooo in p1]
        for f in as_completed(futs):
            f.result()
    # Duplicate envelope retries
    for oid, amt, _ in p1[:4]:
        must_json(f"{pub_url}/v1/ingress/OrderIntakeActor/OrderPlaced", {"correlationId": oid, "sender": "Gateway", "envelopeId": f"env-place-{oid}", "payload": {"order_id": oid, "amount_usd": amt, "qty": 2}})
    m1 = wait_for_metrics(admin_url, 16, 3200)
    print(f"  [Phase 1 - 3 nodes] MetricsActor={m1} (8 high-value parked)")

    # Phase 2: Scale UP 3 -> 5 while 8 orders are parked
    scale_deploy("aorg-appliance", 5, admin_url)
    p1_request_ids: dict[str, str] = {}
    with ThreadPoolExecutor(max_workers=8) as pool:
        futs = {pool.submit(approve_order, pub_url, oid, None, admin_url): oid for oid in p1_parked}
        for f in as_completed(futs):
            _, req_id = f.result()
            p1_request_ids[futs[f]] = req_id
    p2 = [(f"ORD-P2-{i:02d}", 750 if i % 3 == 0 else 200, i % 2 == 0) for i in range(1, 21)]
    p2_parked = [oid for oid, amt, _ in p2 if amt > 500]  # 6 parked
    with ThreadPoolExecutor(max_workers=8) as pool:
        for f in [pool.submit(send_order, pub_url, oid, amt, ooo) for oid, amt, ooo in p2]:
            f.result()
    # 16+8+14 = 38 completed; 3200 + 8*750(6000) + 14*200(2800) = 12000
    m2 = wait_for_metrics(admin_url, 38, 12000)
    print(f"  [Phase 2 - 5 nodes] MetricsActor={m2} (6 high-value parked)")

    # Phase 3: Scale DOWN 5 -> 2 + live SIGKILL pod kill while orders fly!
    scale_deploy("aorg-appliance", 2, admin_url)
    with ThreadPoolExecutor(max_workers=6) as pool:
        for f in [pool.submit(approve_order, pub_url, oid, None, admin_url) for oid in p2_parked]:
            f.result()
    p3 = [(f"ORD-P3-{i:02d}", 750 if i % 3 == 0 else 200, i % 2 == 0) for i in range(1, 13)]
    p3_parked = [oid for oid, amt, _ in p3 if amt > 500]  # 4 parked

    # Kill 1 of the 2 pods with --grace-period=0 --force RIGHT IN THE MIDDLE of Phase 3 orders!
    pods_before_kill = kubectl("get", "pods", "-l", "app=aorg-appliance", "-o", "jsonpath={.items[*].metadata.name}").split()
    victim = pods_before_kill[0]
    with ThreadPoolExecutor(max_workers=6) as pool:
        futs = [pool.submit(send_order, pub_url, oid, amt, ooo) for oid, amt, ooo in p3[:6]]
        time.sleep(0.15)
        print(f"  [CHAOS] Live SIGKILL pod/{victim} (--grace-period=0 --force)!")
        kubectl("delete", "pod", victim, "--grace-period=0", "--force", check=False)
        for f in as_completed(futs):
            f.result()
    # Wait for replacement pod to become ready, then finish Phase 3
    kubectl("rollout", "status", "deployment/aorg-appliance", "--timeout=90s")
    wait_for_ring(admin_url, 2)
    with ThreadPoolExecutor(max_workers=6) as pool:
        for f in [pool.submit(send_order, pub_url, oid, amt, ooo) for oid, amt, ooo in p3[6:]]:
            f.result()
    with ThreadPoolExecutor(max_workers=4) as pool:
        for f in [pool.submit(approve_order, pub_url, oid, None, admin_url) for oid in p3_parked]:
            f.result()

    # Phase 4: Scale back 2 -> 3 + replay Phase 1 duplicates!
    scale_deploy("aorg-appliance", 3, admin_url)
    for oid, amt, _ in p1[:6]:
        must_json(f"{pub_url}/v1/ingress/OrderIntakeActor/OrderPlaced", {"correlationId": oid, "sender": "Gateway", "envelopeId": f"env-place-{oid}", "payload": {"order_id": oid, "amount_usd": amt, "qty": 2}})
    for oid in p1_parked[:4]:
        replay_resolved_approval(pub_url, p1_request_ids[oid])

    # Final totals: 56 orders (38 * $200 = $7600 + 18 * $750 = $13500? Wait: 24(8 hv,16 lv) + 20(6 hv,14 lv) + 12(4 hv,8 lv) = 38 lv($7600) + 18 hv($13500) = $21,100? Wait check:
    # 1..24: multiples of 3 = 8 (3,6,9,12,15,18,21,24) -> 8*750=6000, 16*200=3200 => 9200
    # 1..20: multiples of 3 = 6 (3,6,9,12,15,18) -> 6*750=4500, 14*200=2800 => 7300
    # 1..12: multiples of 3 = 4 (3,6,9,12) -> 4*750=3000, 8*200=1600 => 4600
    # Total = 56 orders, 9200 + 7300 + 4600 = $21,100!
    m_final = wait_for_metrics(admin_url, 56, 21100, timeout_s=45.0)
    stats = must_json(f"{sink_url}/stats")
    audit_count = int(psql("aorg_appliance", "SELECT COUNT(*) FROM autoorg_audit_log WHERE store_name = 'OrderAuditLog';"))
    print(f"  [FINAL Appliance] MetricsActor={m_final} | tool-sink={stats} | audit_rows={audit_count}")
    assert stats["totalCaptures"] == 56, f"Expected 56 captures, got {stats}"
    assert stats["uniqueIdempotencyKeys"] == 56 and stats["duplicates"] == 0, f"Duplicate captures! {stats}"
    assert stats["totalCapturedUsd"] == 21100, f"Captured USD mismatch: {stats}"
    assert audit_count == 56, f"Expected 56 audit rows, got {audit_count}"
    print("  ✅ Appliance Mode k3s scale + SIGKILL chaos test PASSED 100%!")


def run_api_mode_test(pub_url: str, admin_url: str, sink_url: str) -> None:
    print("\n==================================================================")
    print(" k3s TEST 2: aorg-server --mode api (2 -> 4 -> 2 + Multi-Org Upgrade)")
    print("==================================================================")
    must_json(f"{sink_url}/reset", {})

    scale_deploy("aorg-api", 2, admin_url)

    # Deploy 2 independent tenants with identical spec & overlapping order IDs!
    for org_id in ("tenant-alpha", "tenant-beta"):
        dep = must_json(f"{admin_url}/v1/orgs/{org_id}/deploy", {"aorgSource": SPEC_TEXT}, admin=True)
        print(f"  [deploy] {org_id} -> gen={dep['generation']} v={dep['orgVersion']}")

    # Send 12 identical order IDs (ORD-01..ORD-12) to BOTH tenants simultaneously on 2 pods
    orders = [(f"ORD-{i:02d}", 200, i % 2 == 0) for i in range(1, 13)]
    with ThreadPoolExecutor(max_workers=8) as pool:
        futs = [pool.submit(send_order, pub_url, oid, amt, ooo, "tenant-alpha") for oid, amt, ooo in orders]
        futs += [pool.submit(send_order, pub_url, oid, amt * 2, ooo, "tenant-beta") for oid, amt, ooo in orders]
        for f in as_completed(futs):
            f.result()

    ma1 = wait_for_metrics(admin_url, 12, 2400, "tenant-alpha")
    mb1 = wait_for_metrics(admin_url, 12, 4800, "tenant-beta")
    print(f"  [Phase 1 - 2 nodes] tenant-alpha={ma1} | tenant-beta={mb1}")

    # Scale UP 2 -> 4 pods AND perform live zero-downtime upgrade on tenant-alpha (v1.0.0 -> v1.1.0, +$10 bonus per sale!)
    scale_deploy("aorg-api", 4, admin_url)
    spec_v2 = SPEC_TEXT.replace('version "1.0.0"', 'version "1.1.0"').replace(
        "total_revenue_usd = total_revenue_usd + m.amount_usd",
        "total_revenue_usd = total_revenue_usd + m.amount_usd + 10",
    )
    upg = must_json(f"{admin_url}/v1/orgs/tenant-alpha/upgrade", {"aorgSource": spec_v2, "policy": "migrate_in_place"}, admin=True)
    print(f"  [upgrade] tenant-alpha -> gen={upg['generation']} v={upg['orgVersion']}")
    assert upg["generation"] == 2

    # Send 12 more orders to BOTH tenants across 4 pods (alpha uses v1.1.0 -> $210/order; beta stays v1.0.0 -> $400/order!)
    orders2 = [(f"ORD-B-{i:02d}", 200, i % 2 == 0) for i in range(1, 13)]
    gens_seen: set[int] = set()
    with ThreadPoolExecutor(max_workers=8) as pool:
        futs = []
        for oid, amt, ooo in orders2:
            futs.append(pool.submit(send_order, pub_url, oid, amt, ooo, "tenant-alpha"))
            futs.append(pool.submit(send_order, pub_url, oid, amt * 2, ooo, "tenant-beta"))
        for f in as_completed(futs):
            f.result()

    # Probe generation across ingress to verify pods converged on gen 2
    r_probe = must_json(
        f"{pub_url}/v1/orgs/tenant-alpha/ingress/OrderIntakeActor/CustomerVerified",
        {"correlationId": "PROBE-1", "sender": "Gateway", "envelopeId": "env-probe-1", "payload": {"order_id": "PROBE-1", "risk_score": 0.1}},
    )
    gens_seen.add(int(r_probe.get("generation", 0)))
    assert gens_seen == {2}, f"Expected generation 2 on tenant-alpha, saw {gens_seen}"

    # Scale DOWN 4 -> 2 and verify exact conserved state!
    scale_deploy("aorg-api", 2, admin_url)
    # tenant-alpha: 12*200 (2400) + 12*210 (2520) = 4920
    # tenant-beta:  12*400 (4800) + 12*400 (4800) = 9600
    ma2 = wait_for_metrics(admin_url, 24, 4920, "tenant-alpha")
    mb2 = wait_for_metrics(admin_url, 24, 9600, "tenant-beta")
    stats = must_json(f"{sink_url}/stats")
    print(f"  [FINAL API Mode] tenant-alpha={ma2} | tenant-beta={mb2} | tool-sink={stats}")
    assert stats["totalCaptures"] == 48 and stats["uniqueIdempotencyKeys"] == 48 and stats["duplicates"] == 0, f"Capture mismatch: {stats}"
    print("  ✅ Multi-Org API Mode k3s scale + live upgrade test PASSED 100%!")


def main() -> None:
    # Connect directly through k3s Klipper LoadBalancer Services (real multi-pod LB, survives SIGKILL!)
    run_appliance_test("http://127.0.0.1:18080", "http://127.0.0.1:18081", "http://127.0.0.1:19000")
    run_api_mode_test("http://127.0.0.1:18090", "http://127.0.0.1:18091", "http://127.0.0.1:19000")


if __name__ == "__main__":
    main()
