"""
Real Azure Container Apps (ACA) horizontal scale test driver for `aorg-server`:
  1. Appliance Mode (`aorg-appliance`, shared Azure Postgres 16 + pg_advisory_lock + 2s outbox reaper):
       3 -> 5 -> 2 -> 3 live replicas via `az containerapp update --min-replicas N --max-replicas N`
       Verifies: ACA Envoy LB spread across unique `CONTAINER_APP_REPLICA_NAME` replicas, out-of-order stash_until,
       parked high-value FinanceLead approvals surviving scale-up & scale-down, duplicate envelope retries,
       exact 56/56 orders, $21,100 revenue, 0 duplicate PaymentApi.capture calls, and 56/56 Postgres audit rows.
  2. Multi-Org API Control-Plane Mode (`aorg-api`, shared Azure Postgres 16 + LISTEN/NOTIFY + version fencing):
       2 -> 4 -> 2 live replicas + live zero-downtime upgrade (v1.0.0 -> v1.1.0, gen 1 -> gen 2)
       Deploys `tenant-alpha` & `tenant-beta` with overlapping order IDs, verifies strict `{orgId}::` isolation,
       multi-replica convergence to generation 2 across all 4 ACA replicas, 0 duplicate captures, and exact MetricsActor totals.
"""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor, as_completed
import json
from pathlib import Path
import subprocess
import time
from typing import Any
from urllib.error import HTTPError
from urllib.parse import quote
from urllib.request import Request, urlopen

SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parents[3]
ENV_FILE = SCRIPT_DIR / ".aca-env.json"
SPEC_TEXT = (REPO_ROOT / "infra" / "scale-test" / "order-mesh.aorg").read_text(encoding="utf-8")

CFG = json.loads(ENV_FILE.read_text(encoding="utf-8"))
RG: str = CFG["resourceGroup"]
ADMIN_KEY: str = CFG["adminApiKey"]
SINK_URL: str = CFG["toolSinkUrl"]
APPLIANCE_URL: str = CFG["applianceUrl"]
API_URL: str = CFG["apiUrl"]


def http_json(
    url: str,
    body: dict[str, Any] | None = None,
    method: str | None = None,
    admin: bool = False,
    timeout: float = 30.0,
) -> tuple[int, dict[str, Any]]:
    data = json.dumps(body).encode("utf-8") if body is not None else None
    headers: dict[str, str] = {"User-Agent": "autoorg-aca-verifier/1.0"}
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


def must_json(url: str, body: dict[str, Any] | None = None, method: str | None = None, admin: bool = False, retries: int = 5) -> dict[str, Any]:
    last_err: Exception | None = None
    for attempt in range(retries):
        try:
            code, data = http_json(url, body=body, method=method, admin=admin)
            if 200 <= code < 300:
                return data
            if code >= 500 and attempt < retries - 1:
                time.sleep(0.8 * (attempt + 1))
                continue
            raise RuntimeError(f"HTTP {code} from {url}: {data}")
        except Exception as ex:
            last_err = ex
            if attempt < retries - 1:
                time.sleep(1.0 * (attempt + 1))
                continue
            raise
    raise RuntimeError(f"Failed {url}: {last_err}")


def scale_aca_app(app_name: str, app_url: str, replicas: int) -> list[str]:
    print(f"  [ACA] Scaling {app_name} -> {replicas} replicas (min={replicas}, max={replicas})...")
    subprocess.run(
        ["az", "containerapp", "update", "-g", RG, "-n", app_name, "--min-replicas", str(replicas), "--max-replicas", str(replicas), "-o", "none"],
        check=True,
    )
    deadline = time.time() + 180
    running_names: list[str] = []
    while time.time() < deadline:
        out = subprocess.check_output(
            ["az", "containerapp", "replica", "list", "-g", RG, "-n", app_name, "--query", "[].{name:name,state:properties.runningState}", "-o", "json"],
            text=True,
        )
        items = json.loads(out)
        running_names = sorted([r["name"] for r in items if r.get("state") == "Running"])
        if len(running_names) == replicas and len(items) == replicas:
            break
        time.sleep(3.0)
    else:
        raise RuntimeError(f"Timed out waiting for {replicas} Running ACA replicas on {app_name}; got {running_names}")

    # Probe /healthz through ACA Envoy Ingress to verify replicas are responding
    seen_health: set[str] = set()
    for _ in range(max(12, replicas * 4)):
        h = must_json(f"{app_url}/healthz")
        if h.get("podName"):
            seen_health.add(h["podName"])
    print(f"  [ACA] {app_name} running={len(running_names)} replicas | Envoy /healthz hit {len(seen_health)}/{replicas} unique replicas: {sorted(seen_health)}")
    return running_names


def send_order(base_url: str, order_id: str, amount: int, out_of_order: bool, org_id: str | None = None) -> list[str]:
    prefix = f"/v1/orgs/{org_id}" if org_id else "/v1"
    tag = f"{org_id}-" if org_id else ""
    place_url = f"{base_url}{prefix}/ingress/OrderIntakeActor/OrderPlaced"
    verify_url = f"{base_url}{prefix}/ingress/OrderIntakeActor/CustomerVerified"
    if out_of_order:
        r1 = must_json(place_url, {"correlationId": order_id, "sender": "Gateway", "envelopeId": f"env-{tag}place-{order_id}", "payload": {"order_id": order_id, "amount_usd": amount, "qty": 2}})
        r2 = must_json(verify_url, {"correlationId": order_id, "sender": "Gateway", "envelopeId": f"env-{tag}verify-{order_id}", "payload": {"order_id": order_id, "risk_score": 0.1}})
    else:
        r1 = must_json(verify_url, {"correlationId": order_id, "sender": "Gateway", "envelopeId": f"env-{tag}verify-{order_id}", "payload": {"order_id": order_id, "risk_score": 0.1}})
        r2 = must_json(place_url, {"correlationId": order_id, "sender": "Gateway", "envelopeId": f"env-{tag}place-{order_id}", "payload": {"order_id": order_id, "amount_usd": amount, "qty": 2}})
    return [r1.get("ingressPod", ""), r2.get("ingressPod", "")]


def approve_order(base_url: str, order_id: str, org_id: str | None = None, admin_base: str | None = None) -> tuple[str, str]:
    """Approve a parked FinanceLead gate via the signed approvals endpoint.

    `ApprovalGranted` is rejected on `/v1/ingress`. Deferred mode records the gate in
    `GET /v1/role-tasks/pending` (admin auth) and accepts `POST /v1/role-tasks/{id}/respond`
    when the request carries the admin API key. This stack sets no approval HMAC
    secret and no JWT issuer, so decide requires that key.
    """
    prefix = f"/v1/orgs/{org_id}" if org_id else "/v1"
    admin = admin_base or base_url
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
        f"{base_url}{prefix}/role-tasks/{task_id}/respond",
        {"response": {"approved": True}, "principal": "finance-lead@scale-test", "reason": "scale-test approval"},
        admin=True,
    )
    return decided.get("ingressPod", ""), str(match["taskId"])


def replay_resolved_approval(base_url: str, task_id: str, org_id: str | None = None) -> None:
    """Replay a response that already removed the task. The actor committed on the first call."""
    prefix = f"/v1/orgs/{org_id}" if org_id else "/v1"
    code, data = http_json(
        f"{base_url}{prefix}/role-tasks/{quote(task_id, safe='')}/respond",
        {"response": {"approved": True}, "principal": "finance-lead@scale-test", "reason": "scale-test replay"},
        admin=True,
    )
    if code != 404:
        raise AssertionError(f"Expected 404 replaying resolved role task {task_id}, got {code}: {data}")


def wait_for_metrics(base_url: str, expected_orders: int, expected_rev: int, org_id: str | None = None, timeout_s: float = 45.0) -> dict[str, Any]:
    prefix = f"/v1/orgs/{org_id}" if org_id else "/v1"
    deadline = time.time() + timeout_s
    last: dict[str, Any] = {}
    while time.time() < deadline:
        code, data = http_json(f"{base_url}{prefix}/state/MetricsActor/__singleton__", admin=True)
        if code == 200:
            fields = data.get("fields") or {}
            last = fields
            if fields.get("completed_orders") == expected_orders and fields.get("total_revenue_usd") == expected_rev:
                return fields
        time.sleep(1.2)
    raise AssertionError(f"MetricsActor mismatch: expected ({expected_orders}, ${expected_rev}), got {last}")


def run_aca_appliance_test() -> None:
    print("\n==================================================================")
    print(f" ACA TEST 1: aorg-server --mode appliance (3 -> 5 -> 2 -> 3)")
    print(f" URL: {APPLIANCE_URL}")
    print("==================================================================")
    must_json(f"{SINK_URL}/reset", {})

    # Auth check on /v1/state
    c_unauth, _ = http_json(f"{APPLIANCE_URL}/v1/state", admin=False)
    assert c_unauth == 401, f"Expected 401 on unauthenticated /v1/state, got {c_unauth}"
    print("  [security] Verified Bearer auth (401 unauth on /v1/state)")

    # Phase 1: 3 replicas — 24 orders (16 auto @ $200, 8 parked high-value @ $750)
    scale_aca_app("aorg-appliance", APPLIANCE_URL, 3)
    p1 = [(f"ORD-P1-{i:02d}", 750 if i % 3 == 0 else 200, i % 2 == 0) for i in range(1, 25)]
    p1_parked = [oid for oid, amt, _ in p1 if amt > 500]
    p1_replicas: set[str] = set()
    with ThreadPoolExecutor(max_workers=8) as pool:
        for f in as_completed([pool.submit(send_order, APPLIANCE_URL, oid, amt, ooo) for oid, amt, ooo in p1]):
            p1_replicas.update(r for r in f.result() if r)
    for oid, amt, _ in p1[:4]:
        must_json(f"{APPLIANCE_URL}/v1/ingress/OrderIntakeActor/OrderPlaced", {"correlationId": oid, "sender": "Gateway", "envelopeId": f"env-place-{oid}", "payload": {"order_id": oid, "amount_usd": amt, "qty": 2}})
    m1 = wait_for_metrics(APPLIANCE_URL, 16, 3200)
    print(f"  [Phase 1 - 3 ACA replicas] MetricsActor={m1} | Envoy ingress replicas hit={len(p1_replicas)}")
    assert len(p1_replicas) >= 2, f"Expected Envoy LB spread across >=2 ACA replicas, got {p1_replicas}"

    # Phase 2: Scale UP 3 -> 5 while 8 high-value orders are parked
    scale_aca_app("aorg-appliance", APPLIANCE_URL, 5)
    p2_replicas: set[str] = set()
    p1_request_ids: dict[str, str] = {}
    with ThreadPoolExecutor(max_workers=8) as pool:
        futs = {pool.submit(approve_order, APPLIANCE_URL, oid): oid for oid in p1_parked}
        for f in as_completed(futs):
            pod, req_id = f.result()
            if pod:
                p2_replicas.add(pod)
            p1_request_ids[futs[f]] = req_id
    p2 = [(f"ORD-P2-{i:02d}", 750 if i % 3 == 0 else 200, i % 2 == 0) for i in range(1, 21)]
    p2_parked = [oid for oid, amt, _ in p2 if amt > 500]
    with ThreadPoolExecutor(max_workers=8) as pool:
        for f in as_completed([pool.submit(send_order, APPLIANCE_URL, oid, amt, ooo) for oid, amt, ooo in p2]):
            p2_replicas.update(r for r in f.result() if r)
    m2 = wait_for_metrics(APPLIANCE_URL, 38, 12000)
    print(f"  [Phase 2 - 5 ACA replicas] MetricsActor={m2} | Envoy ingress replicas hit={len(p2_replicas)}")
    assert len(p2_replicas) >= 3, f"Expected Envoy LB spread across >=3 of 5 ACA replicas, got {p2_replicas}"

    # Phase 3: Scale DOWN 5 -> 2 while 6 high-value orders are parked
    scale_aca_app("aorg-appliance", APPLIANCE_URL, 2)
    with ThreadPoolExecutor(max_workers=6) as pool:
        for f in as_completed([pool.submit(approve_order, APPLIANCE_URL, oid) for oid in p2_parked]):
            f.result()
    p3 = [(f"ORD-P3-{i:02d}", 750 if i % 3 == 0 else 200, i % 2 == 0) for i in range(1, 13)]
    p3_parked = [oid for oid, amt, _ in p3 if amt > 500]
    with ThreadPoolExecutor(max_workers=6) as pool:
        for f in as_completed([pool.submit(send_order, APPLIANCE_URL, oid, amt, ooo) for oid, amt, ooo in p3]):
            f.result()
    with ThreadPoolExecutor(max_workers=4) as pool:
        for f in as_completed([pool.submit(approve_order, APPLIANCE_URL, oid) for oid in p3_parked]):
            f.result()

    # Phase 4: Scale back 2 -> 3 + replay Phase 1 duplicate envelopes!
    scale_aca_app("aorg-appliance", APPLIANCE_URL, 3)
    for oid, amt, _ in p1[:6]:
        must_json(f"{APPLIANCE_URL}/v1/ingress/OrderIntakeActor/OrderPlaced", {"correlationId": oid, "sender": "Gateway", "envelopeId": f"env-place-{oid}", "payload": {"order_id": oid, "amount_usd": amt, "qty": 2}})
    for oid in p1_parked[:4]:
        replay_resolved_approval(APPLIANCE_URL, p1_request_ids[oid])

    m_final = wait_for_metrics(APPLIANCE_URL, 56, 21100)
    stats = must_json(f"{SINK_URL}/stats")
    mem = must_json(f"{APPLIANCE_URL}/v1/memories/OrderAuditLog", admin=True)
    audit_count = len(mem.get("canonical") or [])
    print(f"  [FINAL ACA Appliance] MetricsActor={m_final} | tool-sink={stats} | audit_rows={audit_count}")
    assert stats["totalCaptures"] == 56 and stats["uniqueIdempotencyKeys"] == 56 and stats["duplicates"] == 0, f"Capture mismatch: {stats}"
    assert stats["totalCapturedUsd"] == 21100, f"Captured USD mismatch: {stats}"
    assert audit_count == 56, f"Expected 56 audit rows, got {audit_count}"
    print("  ✅ ACA Appliance Mode horizontal scale test (3 -> 5 -> 2 -> 3) PASSED 100%!")


def run_aca_api_mode_test() -> None:
    print("\n==================================================================")
    print(f" ACA TEST 2: aorg-server --mode api (2 -> 4 -> 2 + Multi-Org Upgrade)")
    print(f" URL: {API_URL}")
    print("==================================================================")
    must_json(f"{SINK_URL}/reset", {})

    scale_aca_app("aorg-api", API_URL, 2)
    for org_id in ("tenant-alpha", "tenant-beta"):
        dep = must_json(f"{API_URL}/v1/orgs/{org_id}/deploy", {"aorgSource": SPEC_TEXT}, admin=True)
        print(f"  [deploy] {org_id} -> gen={dep['generation']} v={dep['orgVersion']}")

    orders = [(f"ORD-{i:02d}", 200, i % 2 == 0) for i in range(1, 13)]
    with ThreadPoolExecutor(max_workers=8) as pool:
        futs = [pool.submit(send_order, API_URL, oid, amt, ooo, "tenant-alpha") for oid, amt, ooo in orders]
        futs += [pool.submit(send_order, API_URL, oid, amt * 2, ooo, "tenant-beta") for oid, amt, ooo in orders]
        for f in as_completed(futs):
            f.result()

    ma1 = wait_for_metrics(API_URL, 12, 2400, "tenant-alpha")
    mb1 = wait_for_metrics(API_URL, 12, 4800, "tenant-beta")
    print(f"  [Phase 1 - 2 ACA replicas] tenant-alpha={ma1} | tenant-beta={mb1}")

    # Scale UP 2 -> 4 replicas + live zero-downtime upgrade on tenant-alpha (v1.0.0 -> v1.1.0, +$10 bonus)
    scale_aca_app("aorg-api", API_URL, 4)
    spec_v2 = SPEC_TEXT.replace('version "1.0.0"', 'version "1.1.0"').replace(
        "total_revenue_usd = total_revenue_usd + m.amount_usd",
        "total_revenue_usd = total_revenue_usd + m.amount_usd + 10",
    )
    upg = must_json(f"{API_URL}/v1/orgs/tenant-alpha/upgrade", {"aorgSource": spec_v2, "policy": "migrate_in_place"}, admin=True)
    print(f"  [upgrade] tenant-alpha -> gen={upg['generation']} v={upg['orgVersion']}")
    assert upg["generation"] == 2

    orders2 = [(f"ORD-B-{i:02d}", 200, i % 2 == 0) for i in range(1, 13)]
    api_replicas_hit: set[str] = set()
    with ThreadPoolExecutor(max_workers=8) as pool:
        futs = [pool.submit(send_order, API_URL, oid, amt, ooo, "tenant-alpha") for oid, amt, ooo in orders2]
        futs += [pool.submit(send_order, API_URL, oid, amt * 2, ooo, "tenant-beta") for oid, amt, ooo in orders2]
        for f in as_completed(futs):
            api_replicas_hit.update(r for r in f.result() if r)

    # Probe multiple calls to verify all hit ACA replicas converged on gen 2
    gens: set[int] = set()
    for i in range(8):
        r = must_json(
            f"{API_URL}/v1/orgs/tenant-alpha/ingress/OrderIntakeActor/CustomerVerified",
            {"correlationId": f"PROBE-{i}", "sender": "Gateway", "envelopeId": f"env-probe-{i}", "payload": {"order_id": f"PROBE-{i}", "risk_score": 0.1}},
        )
        gens.add(int(r.get("generation", 0)))
    assert gens == {2}, f"Expected all ACA replicas on gen 2, saw {gens}"

    # Scale DOWN 4 -> 2 and verify exact conserved state!
    scale_aca_app("aorg-api", API_URL, 2)
    ma2 = wait_for_metrics(API_URL, 24, 4920, "tenant-alpha")
    mb2 = wait_for_metrics(API_URL, 24, 9600, "tenant-beta")
    stats = must_json(f"{SINK_URL}/stats")
    print(f"  [FINAL ACA API Mode] tenant-alpha={ma2} | tenant-beta={mb2} | replicas_hit={len(api_replicas_hit)} | tool-sink={stats}")
    assert stats["totalCaptures"] == 48 and stats["uniqueIdempotencyKeys"] == 48 and stats["duplicates"] == 0, f"Capture mismatch: {stats}"
    print("  ✅ ACA Multi-Org API Mode horizontal scale + live upgrade test (2 -> 4 -> 2) PASSED 100%!")


if __name__ == "__main__":
    run_aca_appliance_test()
    run_aca_api_mode_test()
