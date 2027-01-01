"""Malformed and unavailable stdio peers for the certification CLI tests."""
import json
from pathlib import Path
import sys
import time

fault, version, *args = sys.argv[1:]
turns = 0
for line in sys.stdin:
    request = json.loads(line)
    op = request["op"]
    response = {"id": request["id"], "ok": True}
    if op == "hello":
        if fault == "crash":
            print("last diagnostic", file=sys.stderr, flush=True)
        if fault == "permanent" and Path(args[0]).exists():
            sys.exit("restart failed")
        response["result"] = {
            "runtime": "test-peer", "protocolVersion": version,
            "capabilities": ["ingress_inbox", "internal_delivery", "sandboxes", "runtime_events", "run_scenario"],
        }
    elif op == "run_scenario" and fault != "refuse":
        if fault == "crash":
            sys.exit(1)
        if fault == "timeout":
            time.sleep(60)
        response["result"] = {"steps": [{} for _ in request["params"]["steps"]]}
    elif fault != "refuse" and op == "verify_bundle":
        bundle = request["params"]["bundle"]
        response["result"] = {name: bundle[name] for name in ("contractSha256", "lawSha256")}
    elif fault != "refuse" and op == "step_turn" and turns == 0:
        turns += 1
        response["result"] = {"outcome": "acl_denied"}
    elif op == "step_turn" and fault != "refuse":
        if fault != "crash":
            print("last diagnostic", file=sys.stderr, flush=True)
        if fault == "permanent":
            Path(args[0]).touch()
        if fault == "timeout":
            time.sleep(60)
        if fault == "invalid":
            print("not JSON", flush=True)
        elif fault == "missing-ok":
            print(json.dumps({"id": request["id"], "error": {"code": "ACL_DENIED", "message": "oops"}}), flush=True)
        elif fault == "bad-field":
            print(json.dumps({"id": request["id"], "ok": True, "result": {"outcome": 123}}), flush=True)
        sys.exit(1)
    else:
        response.update(ok=False, error={"code": "UNSUPPORTED_OP", "message": op})
    print(json.dumps(response), flush=True)
