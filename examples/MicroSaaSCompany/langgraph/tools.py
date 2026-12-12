"""
Plane 3 Python Tool Adapters for MicroSaaSCompany (LangGraph target).
Mirrors maf/CompanyTools.cs: simulated workspace, CI runner, treasury, deploy, refund, and ad APIs.
"""
from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any


@dataclass
class CompanyState:
    treasury_balance_usd: int = 2000
    deployments: list[dict[str, Any]] = field(default_factory=list)
    refunds: list[dict[str, Any]] = field(default_factory=list)
    campaigns: list[dict[str, Any]] = field(default_factory=list)
    idempotency_cache: dict[str, str] = field(default_factory=dict)


def build_company_tools(state: CompanyState) -> dict[str, Any]:
    def code_workspace_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        assert op == "read_roadmap"
        return "Q4 Roadmap: CSV dark-mode export, webhook retry inspector, SOC2 audit log download."

    def ci_runner_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> bool:
        assert op == "run_tests"
        return "fail" not in str(args["build_hash"]).lower()

    def treasury_lookup_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> int:
        assert op == "get_available_budget_usd"
        return int(state.treasury_balance_usd)

    def deploy_api_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        assert op == "deploy_release"
        key = ctx.get("idempotency_key") or f"{args['ticket_id']}:deploy:{args['build_hash']}"
        if key not in state.idempotency_cache:
            state.deployments.append({**args, "idempotency_key": key})
            state.idempotency_cache[key] = f"Deployed '{args['feature_name']}' ({args['build_hash']}) to production"
        return state.idempotency_cache[key]

    def payment_api_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        assert op == "issue_refund"
        key = ctx.get("idempotency_key") or f"{args['ticket_id']}:refund:{args['amount_usd']}"
        if key not in state.idempotency_cache:
            amount = int(args["amount_usd"])
            state.treasury_balance_usd -= amount
            state.refunds.append({**args, "idempotency_key": key})
            state.idempotency_cache[key] = f"Issued ${amount} refund for {args['ticket_id']}: {args['reason']}"
        return state.idempotency_cache[key]

    def ad_platform_api_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        assert op == "launch_campaign"
        key = ctx.get("idempotency_key") or f"{args['ticket_id']}:campaign:{args['channel']}"
        if key not in state.idempotency_cache:
            spend = int(args["ad_spend_usd"])
            state.treasury_balance_usd -= spend
            state.campaigns.append({**args, "idempotency_key": key})
            state.idempotency_cache[key] = f"Launched {args['channel']} campaign (${spend}): {args['headline']}"
        return state.idempotency_cache[key]

    return {
        "CodeWorkspace": code_workspace_tool,
        "CiRunner": ci_runner_tool,
        "TreasuryLookup": treasury_lookup_tool,
        "DeployApi": deploy_api_tool,
        "PaymentApi": payment_api_tool,
        "AdPlatformApi": ad_platform_api_tool,
    }
