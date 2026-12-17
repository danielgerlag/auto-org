"""Scale and human-gate check for the ECS reference stack (appliance mode).

Places ScaleOrderMesh orders through the ALB, scales the service 2 -> 3 -> 2,
stops one task, replays duplicate envelopes, and checks MetricsActor plus the
OrderAuditLog row count.

Orders above $500 park for FinanceLead. The script checks the auto-captured
totals first (16 / $3200, then 24 / $4800), lists the 12 parked gates on
GET /v1/role-tasks/pending, checks that an unauthenticated decide is refused,
decides each gate with the admin key, and expects 36 / $13800.

Usage:
  ALB_URL=http://... ADMIN_KEY=... python3 verify_ecs.py

Optional: CLUSTER (default aorg-ecs), SERVICE (default aorg-server),
AWS_PROFILE, AWS_REGION. Region and profile fall through to the AWS CLI when unset.
"""
from concurrent.futures import ThreadPoolExecutor, as_completed
import json
import os
import subprocess
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen

URL = os.environ["ALB_URL"].rstrip("/")
ADMIN_KEY = os.environ["ADMIN_KEY"]
CLUSTER = os.environ.get("CLUSTER", "aorg-ecs")
SERVICE = os.environ.get("SERVICE", "aorg-server")


def aws(*args):
    cmd = ["aws"]
    if os.environ.get("AWS_PROFILE"):
        cmd += ["--profile", os.environ["AWS_PROFILE"]]
    if os.environ.get("AWS_REGION"):
        cmd += ["--region", os.environ["AWS_REGION"]]
    cmd += list(args)
    return cmd


def http_json(url, body=None, admin=False, timeout=30.0):
    data = json.dumps(body).encode() if body is not None else None
    headers = {"Content-Type": "application/json"} if data else {}
    if admin:
        headers["Authorization"] = f"Bearer {ADMIN_KEY}"
    req = Request(url, data=data, headers=headers, method="POST" if data else "GET")
    try:
        with urlopen(req, timeout=timeout) as response:
            text = response.read().decode()
            return response.status, (json.loads(text) if text else {})
    except HTTPError as error:
        text = error.read().decode()
        try:
            return error.code, json.loads(text) if text else {}
        except Exception:
            return error.code, {"raw": text}


def must(url, body=None, admin=False, retries=6):
    last = None
    for attempt in range(retries):
        try:
            code, payload = http_json(url, body, admin)
        except Exception as ex:
            last = ex
            time.sleep(1.0 * (attempt + 1))
            continue
        if 200 <= code < 300:
            return payload
        last = RuntimeError(f"HTTP {code} {url}: {payload}")
        if code < 500 and code != 409:
            raise last
        time.sleep(1.0 * (attempt + 1))
    raise last


def scale(n):
    started = time.time()
    subprocess.run(
        aws("ecs", "update-service", "--cluster", CLUSTER, "--service", SERVICE, "--desired-count", str(n)),
        check=True,
        capture_output=True,
    )
    subprocess.run(
        aws("ecs", "wait", "services-stable", "--cluster", CLUSTER, "--services", SERVICE),
        check=True,
    )
    pods = set()
    for _ in range(n * 6):
        pods.add(must(f"{URL}/healthz").get("podName"))
    print(f"  [ecs] desired={n} stable in {time.time() - started:.0f}s; ALB /healthz hit {len(pods)} pods: {sorted(pods)}")


def send(order_id, amount, out_of_order):
    place = (
        f"{URL}/v1/ingress/OrderIntakeActor/OrderPlaced",
        {
            "correlationId": order_id,
            "sender": "Gateway",
            "envelopeId": f"env-place-{order_id}",
            "payload": {"order_id": order_id, "amount_usd": amount, "qty": 2},
        },
    )
    verify = (
        f"{URL}/v1/ingress/OrderIntakeActor/CustomerVerified",
        {
            "correlationId": order_id,
            "sender": "Gateway",
            "envelopeId": f"env-verify-{order_id}",
            "payload": {"order_id": order_id, "risk_score": 0.1},
        },
    )
    sequence = [place, verify] if out_of_order else [verify, place]
    return [must(url, body).get("ingressPod", "") for url, body in sequence]


def metrics(orders, revenue, timeout=90):
    deadline = time.time() + timeout
    last = {}
    while time.time() < deadline:
        code, payload = http_json(f"{URL}/v1/state/MetricsActor/__singleton__", admin=True)
        if code == 200:
            last = payload.get("fields") or {}
            if last.get("completed_orders") == orders and last.get("total_revenue_usd") == revenue:
                return last
        time.sleep(1.5)
    raise AssertionError(f"metrics expected ({orders},{revenue}) got {last}")


def batch(items):
    pods = set()
    with ThreadPoolExecutor(max_workers=8) as pool:
        futures = [pool.submit(send, *item) for item in items]
        for future in as_completed(futures):
            pods.update(pod for pod in future.result() if pod)
    return pods


if __name__ == "__main__":
    code, _ = http_json(f"{URL}/v1/state")
    print(f"  [security] unauthenticated /v1/state -> {code}")
    if code != 401:
        raise AssertionError(f"expected 401 for unauthenticated /v1/state, got {code}")

    scale(2)
    phase1 = [(f"ORD-P1-{i:02d}", 750 if i % 3 == 0 else 200, i % 2 == 0) for i in range(1, 25)]
    pods = batch(phase1)
    print("  [phase1 @2] ingress pods:", sorted(pods), "metrics:", metrics(16, 3200))

    scale(3)
    phase2 = [(f"ORD-P2-{i:02d}", 750 if i % 3 == 0 else 200, i % 2 == 0) for i in range(1, 13)]
    pods |= batch(phase2)
    print("  [phase2 @3] ingress pods:", sorted(pods), "metrics:", metrics(24, 4800))

    tasks = json.loads(subprocess.check_output(
        aws(
            "ecs", "list-tasks",
            "--cluster", CLUSTER,
            "--service-name", SERVICE,
            "--query", "taskArns",
            "--output", "json",
        )
    ))
    subprocess.run(
        aws("ecs", "stop-task", "--cluster", CLUSTER, "--task", tasks[0], "--reason", "verify_ecs.py stop-task"),
        check=True,
        capture_output=True,
    )
    print("  [stop-task] stopped", tasks[0].split("/")[-1])

    for order_id, amount, _ in phase1[:6]:
        must(
            f"{URL}/v1/ingress/OrderIntakeActor/OrderPlaced",
            {
                "correlationId": order_id,
                "sender": "Gateway",
                "envelopeId": f"env-place-{order_id}",
                "payload": {"order_id": order_id, "amount_usd": amount, "qty": 2},
            },
        )
    scale(2)
    final = metrics(24, 4800, timeout=120)
    pending_code, pending = http_json(f"{URL}/v1/role-tasks/pending", admin=True)
    parked = pending.get("pending") or []
    print(f"  [approvals] /v1/role-tasks/pending -> {pending_code}, {len(parked)} parked")
    if len(parked) != 12:
        raise AssertionError(f"expected 12 parked FinanceLead gates, got {len(parked)}")
    code, _ = http_json(f"{URL}/v1/role-tasks/{parked[0]['taskId']}/respond", {"response": {"approved": True}})
    print(f"  [approvals] respond without credentials -> {code}")
    if code != 401:
        raise AssertionError(f"expected 401 for an unauthenticated respond, got {code}")
    for gate in parked:
        must(f"{URL}/v1/role-tasks/{gate['taskId']}/respond",
             {"response": {"approved": True}, "principal": "finance-lead@example.com"}, admin=True)
    final = metrics(36, 13800, timeout=120)
    memory = must(f"{URL}/v1/memories/OrderAuditLog", admin=True)
    rows = len(memory.get("canonical") or [])
    print(f"  [FINAL] metrics={final} audit_rows={rows}")
    if rows != 36:
        raise AssertionError(rows)
    print("  PASSED: 36 orders exact across 2->3->stop-task->2, 12 FinanceLead gates decided, 0 duplicate audit rows")
