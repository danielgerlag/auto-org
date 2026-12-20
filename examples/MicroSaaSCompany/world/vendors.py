"""Stateful tool implementations. None can initiate an agent turn or grant an approval."""
from __future__ import annotations

import hashlib
import random
import time

from .market import DASHBOARD_BUILD, FEATURES, POLICIES, Market, integer


# Public-facing service, declared tool, allowed caller. A submitted URL is never a dispatch target.
ROUTES = {
    "read_ticket": ("helpdesk", "Helpdesk", "SupportAgent"),
    "read_issue": ("forge", "Roadmap", "EngineerAgent"),
    "diagnose": ("signal", "Signal", "EngineerAgent"),
    "prepare_patch": ("forge", "CodeWorkspace", "EngineerAgent"),
    "run_tests": ("buildcloud", "CiRunner", "ReleaseGateActor"),
    "deploy_release": ("buildcloud", "DeployApi", "ReleaseGateActor"),
    "is_live": ("buildcloud", "BuildStatus", "ReleaseGateActor"),
    "get_funnel": ("adsphere", "AdInsights", "MarketingAgent"),
    "get_available_budget_usd": ("ledgerly", "TreasuryLookup", "FinanceTreasuryActor"),
    "launch_campaign": ("adsphere", "AdPlatformApi", "FinanceTreasuryActor"),
    "issue_refund": ("payflow", "PaymentApi", "FinanceTreasuryActor"),
    "weekly_report": ("ledgerly", "Books", "OperationsAgent"),
    "ad_balance_usd": ("ledgerly", "Books", "OperationsActor"),
    "record_plan": ("ledgerly", "StrategyApi", "OperationsActor"),
}
WRITES = {"deploy_release", "launch_campaign", "issue_refund", "record_plan"}


def validate(vendor: str, op: str, body: dict, run: int):
    expected = ROUTES.get(op)
    if expected is None or body.get("op") != op:
        raise ValueError("Unknown vendor operation.")
    alternate = {"get_available_budget_usd": "OperationsActor", "is_live": "CampaignGateActor"}
    callers = (expected[2], alternate[op]) if op in alternate else (expected[2],)
    if expected[:2] != (vendor, body.get("tool")) or body.get("caller") not in callers:
        raise ValueError("Tool, vendor or caller does not match this operation.")
    key = body.get("correlationId")
    args = body.get("args")
    if not isinstance(key, str) or not key.startswith(f"R{run}-") or not isinstance(args, dict):
        raise ValueError("Missing arguments or inactive run.")
    if op not in ("weekly_report", "get_available_budget_usd") and args.get("ticket_id") != key:
        raise ValueError("The ticket must match the inbound case.")
    if op in WRITES and not body.get("idempotencyKey"):
        raise ValueError("This operation requires an outbox idempotency key.")


def close(m: Market, case: dict, vendor: str, status: str, detail: str) -> str:
    case.update(status=status, closed=True, resolution=detail)
    m.event(vendor, status, detail, case["id"])
    return detail


def _issue(s: dict, case: dict) -> dict:
    if case["kind"] not in ("Feature", "Bug"):
        raise ValueError("No engineering issue for this case.")
    previous = [b for b in s["builds"] if b["ticket"] == case["id"]]
    target = case["target"]
    if case["kind"] == "Bug":
        change = {"csv": "Stream large reports in bounded batches", "webhooks": "Restore event ordering",
                  "audit": "Rebuild the search index", "api": "Recover ingestion after transient failures"}[target]
    elif previous:
        change = "Escape quotes and delimiters before serializing analytics rows"
    else:
        change = {"csv": "Add CSV download to the analytics dashboard", "webhooks": "Trace webhook delivery attempts",
                  "audit": "Index deployment and account events for audit search"}[target]
    return dict(subject=case["subject"], implementation=change, roadmap=s["backlog"],
                last_test=previous[-1]["feedback"] if previous else "No previous build")


def _patch(m: Market, case: dict, args: dict) -> str:
    revision = integer(args["revision"], 1, 3)
    key = case["id"]
    for build in m.s["builds"]:
        if build["ticket"] == key and build["revision"] == revision:
            return build["hash"]
    if case["kind"] not in ("Feature", "Bug") or case["closed"]:
        raise ValueError("Not an open engineering case.")
    summary = args.get("summary")
    if not isinstance(summary, str) or not summary.strip():
        raise ValueError("Patch summary required.")
    summary = summary.strip()
    digest = hashlib.sha256(f"{key}:{revision}:{case['target']}:{summary}".encode()).hexdigest()[:12]
    build = dict(ticket=key, revision=revision, hash=digest, branch=f"{case['target']}/{key.lower()}",
                 pr=key.split("-")[-1], summary=summary, status="Testing", feedback="CI pending", tests=[],
                 day=m.s["day"], target=case["target"])
    m.s["builds"].append(build)
    case["status"] = "In CI"
    m.event("forge", f"PR #{build['pr']} / revision {revision}", summary, key)
    return digest


def _check(m: Market, case: dict, build: dict) -> bool:
    if build["tests"]:
        return all(t["ok"] for t in build["tests"])
    # The first CSV implementation misses the escaped-delimiter contract.
    csv = case["kind"] == "Feature" and case["target"] == "csv"
    passed = not csv or build["revision"] > 1
    build["tests"] = [{"name": "Schema compatibility", "ok": True},
                      {"name": "Tenant isolation", "ok": True},
                      {"name": "Quoted fields round-trip" if csv else "Regression suite", "ok": passed}]
    build["feedback"] = "All checks passed" if passed else "Quoted fields split across columns. Escape embedded delimiters."
    build["status"] = "Passed" if passed else "Failed"
    case["status"] = "In review" if passed else "Revising"
    m.event("buildcloud", f"CI {build['status'].lower()} / {build['hash']}", build["feedback"], case["id"])
    return passed


def finish_rollout(m: Market, job: dict):
    """Commit production state before notifying AutoOrg, including on a failed canary."""
    s = m.s
    key = job["ticket"]
    case = s["tickets"][key]
    build = next(b for b in s["builds"] if b["hash"] == job["payload"]["build_hash"])
    if build["status"] != "Deploying":
        return
    if build["rollback"]:
        build["status"] = "Rolled back"
        close(m, case, "buildcloud", "Rolled back", "Canary failed. The previous version is still serving traffic.")
        return
    target = case["target"]
    build["status"] = "Live"
    s["version"] += 1
    s["releases"].append(dict(version=s["version"], ticket=key, day=s["day"], hash=build["hash"], title=case["subject"]))
    if case["kind"] == "Bug":
        for incident in s["incidents"]:
            if incident["target"] == target and incident["resolved"] is None:
                incident["resolved"] = s["day"]
        m.event("signal", "Incident resolved", f"Health restored on v1.{s['version']}.", key)
    else:
        s["features"].append(target)
        s["backlog"][target] = 0
        if random.Random(s["seed"] + s["version"]).randrange(100) < s["config"]["risk"]:
            s["faults"].append(target)
    close(m, case, "buildcloud", "Shipped", f"v1.{s['version']} / {case['subject']} is live in PulseMetrics.")


def _refund(m: Market, case: dict, args: dict) -> str:
    s = m.s
    amount = integer(args["amount_usd"], 1, 250)
    invoice = next((i for i in s["invoices"] if i["id"] == case["invoice"]), None)
    if not invoice or invoice["status"] != "Paid" or amount != invoice["amount"] or case["closed"]:
        raise ValueError("Refund does not match an outstanding paid invoice.")
    failure = "Payment network unavailable" if s["outage"] else "Insufficient cash" if amount > s["cash"] else None
    s["refunds"].append(dict(ticket=case["id"], invoice=invoice["id"], amount=amount, day=s["day"],
                             reason=args["reason"], status=failure or "Settled"))
    if failure:
        return close(m, case, "payflow", "Refund declined", failure + ". No money moved.")
    invoice["status"] = "Refunded"
    m.post(-amount, "Refund", invoice["id"], case["id"])
    return close(m, case, "payflow", "Refund settled", f"${amount} returned against {invoice['id']}.")


def _dashboard_live(m: Market, case: dict) -> bool:
    # The analytics dashboard is already serving the imported subscribers at v1.0.
    return (case["kind"] == "Campaign" and m.s["version"] == 0
            and case["build_hash"] == DASHBOARD_BUILD and m.s["ad_test"]["order"]["id"] == case["id"])


def _launch(m: Market, case: dict, args: dict) -> str:
    s = m.s
    key = case["id"]
    shipped = case["kind"] == "Feature" and any(r["ticket"] == key for r in s["releases"])
    if not shipped and not _dashboard_live(m, case):
        raise ValueError("Campaign requires a confirmed release.")
    if any(c["ticket"] == key for c in s["campaigns"]):
        raise ValueError("This release already has a campaign.")
    amount = integer(args["ad_spend_usd"], 1, 2147483647)
    if case["kind"] == "Campaign" and amount != s["ad_test"]["budget"]:
        return close(m, case, "adsphere", "Campaign declined", "The proposed spend did not match the experiment budget.")
    if amount > min(s["cash"], s["budget"] - s["committed"]):
        return close(m, case, "adsphere", "Campaign declined", "Insufficient remaining budget at settlement.")
    ad = dict(id=f"AD-{101 + len(s['campaigns'])}", ticket=key, day=s["day"], headline=args["headline"],
              budget=amount, remaining=amount, impressions=0, clicks=0, conversions=0, revenue=0)
    s["campaigns"].append(ad)
    s["committed"] += amount
    m.post(-amount, "Advertising", ad["id"], key)
    return close(m, case, "adsphere", "Campaign live", f"{ad['id']} / ${amount} prepaid for three days of delivery.")


def _plan(m: Market, key: str, args: dict) -> str:
    s = m.s
    if key != f"R{s['run']}-W{len(s['plans']) + 1}":
        raise ValueError("Stale operating review.")
    budget = min(integer(args["weekly_budget_usd"], 0, 1500), s["cash"], POLICIES[s["policy"]][1])
    priority = args["priority"]
    if priority not in (*FEATURES, "retain"):
        raise ValueError("Unknown roadmap priority.")
    s["budget"] = budget
    s["plans"].append(dict(day=s["day"], ticket=key, budget=budget, priority=priority, rationale=args["rationale"]))
    m.event("ledgerly", f"Weekly cap set to ${budget}", args["rationale"], key)
    if priority in m.report()["backlog"]:
        m.feature(priority)
    return f"Applied operating plan {key}"


def invoke(m: Market, op: str, key: str, args: dict):
    s = m.s
    if op == "weekly_report":
        return m.report()
    if op == "record_plan":
        return _plan(m, key, args)
    case = m.case(key)
    if op == "get_available_budget_usd":
        amount = s["cash"]
        if case and case["kind"] in ("Feature", "Campaign"):
            amount = min(amount, max(0, s["budget"] - s["committed"]))
            if case["kind"] == "Campaign":
                amount = min(amount, s["ad_test"]["budget"])
        m.event("ledgerly", f"${amount:,} available", "Balance checked before authorization.", key)
        return amount
    if not case:
        raise ValueError("Unknown case.")
    if op == "ad_balance_usd":
        if case["kind"] != "Campaign" or not s["ad_test"]["days"]:
            raise ValueError("This order has no measured campaign days.")
        return m.ad_report()["after_spend"]
    if op == "read_ticket":
        case["status"] = "Triaging"
        m.event("helpdesk", "Support read the case", case["subject"], key)
        return {field: case[field] for field in ("subject", "kind", "message", "amount")}
    if op == "read_issue":
        case["status"] = "Engineering"
        return _issue(s, case)
    if op == "diagnose":
        m.event("signal", "Engineering inspected production", case["subject"], key)
        return {"version": s["version"], "incidents": [i for i in s["incidents"] if i["resolved"] is None]}
    if op == "prepare_patch":
        return _patch(m, case, args)
    if op in ("run_tests", "deploy_release", "is_live"):
        build = next((b for b in s["builds"] if b["ticket"] == key and b["hash"] == args["build_hash"]), None)
        if op == "is_live":
            if case["kind"] == "Campaign":
                return _dashboard_live(m, case) and args["build_hash"] == case["build_hash"]
            return build is not None and build["status"] == "Live"
        if not build:
            if op == "run_tests":
                m.event("buildcloud", "CI rejected unknown hash", "Submit a patch from Forge.", key)
                return False
            raise ValueError("Unknown build.")
        if op == "run_tests":
            return _check(m, case, build)
        if build["status"] != "Passed" or case["closed"]:
            raise ValueError("This candidate is not deployable.")
        build.update(status="Deploying", rollback=s["fail_next"])
        s["fail_next"] = False
        case["status"] = "Deploying"
        m.queue("BuildCloud", "ReleaseGateActor", "DeploymentResult",
                dict(ticket_id=key, build_hash=build["hash"], announce=case["kind"] == "Feature"),
                due=time.time() + 3 / s["config"]["velocity"])
        m.event("buildcloud", "Deploying canary", f"TechLead released {build['hash']}. Waiting for health checks.", key)
        return "Deployment accepted"
    if op == "get_funnel":
        if case["kind"] == "Campaign":
            feature, spend = case["subject"], s["ad_test"]["budget"]
        else:
            feature = FEATURES[case["target"]][0]
            spend = 750 if case["target"] == "audit" else POLICIES[s["policy"]][0]
        return dict(feature=feature, recommended_usd=min(spend, max(0, s["budget"] - s["committed"])),
                    acquisition_cost=m.metrics()["cac"], subscribers=m.metrics()["customers"])
    if op == "launch_campaign":
        return _launch(m, case, args)
    if op == "issue_refund":
        return _refund(m, case, args)
    raise ValueError("Operation not implemented.")
