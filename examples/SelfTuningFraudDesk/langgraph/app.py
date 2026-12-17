"""
SelfTuningFraudDesk (Python LangGraph runner).
Runs the exact same verified `fraud-desk.orgir.json` and `bindings/aorg.dev.toml` / `aorg.shadow.toml`
as the .NET MAF runner, with zero LLM credentials required.
"""
from __future__ import annotations

from pathlib import Path
import sys
from autoorg import AutoOrgLangGraphEngine, optimize_tunables
from contracts import SelfTuningFraudDeskNames, TransactionSubmitted


def main() -> None:
    here = Path(__file__).parent
    example_dir = here.parent
    bindings_path = Path(sys.argv[2]).resolve() if len(sys.argv) >= 3 and sys.argv[1] == "--bindings" else (example_dir / "bindings" / "aorg.dev.toml")
    charges: list[str] = []

    def card_ledger(op: str, ctx: dict, args: dict) -> str:
        assert op == "settle_charge"
        rec = f"{args['tx_id']}:${args['amount_usd']} (idem={ctx.get('idempotency_key')})"
        charges.append(rec)
        return rec

    def risk_lead_role_task(req: dict) -> dict:
        return {"response": {"approved": True}, "principal": "risk-lead@example.com", "reason": f"Approved {req['correlation_id']}"}

    with AutoOrgLangGraphEngine.from_files(
        bundle_path=here / "fraud-desk.orgir.json",
        bindings_path=bindings_path,
        tools={"CardLedgerApi": card_ledger},
        role_task_handler=risk_lead_role_task,
    ) as engine:
        engine.memory.seed_canonical(
            SelfTuningFraudDeskNames.Memories.FraudPlaybook,
            "velocity_rule: flag cards with >3 declined attempts in 10 minutes",
        )
        if not engine.memory.peek_staged(SelfTuningFraudDeskNames.Memories.FraudPlaybook):
            engine.memory.propose(
                "FraudAnalyst",
                [{"groupName": "DeskOps", "attenuatedPerms": None}],
                SelfTuningFraudDeskNames.Memories.FraudPlaybook,
                "velocity_rule: flag cards with >3 declined attempts in 5 minutes",
            )
            engine.memory.propose(
                "FraudAnalyst",
                [{"groupName": "DeskOps", "attenuatedPerms": None}],
                SelfTuningFraudDeskNames.Memories.FraudPlaybook,
                "geo_rule: require RiskLead when billing country differs from IP country",
            )

        batch: list[TransactionSubmitted] = [
            {"tx_id": "TX-101", "amount_usd": 80,   "risk_score": 0.18},
            {"tx_id": "TX-102", "amount_usd": 420,  "risk_score": 0.42},
            {"tx_id": "TX-103", "amount_usd": 310,  "risk_score": 0.58},
            {"tx_id": "TX-104", "amount_usd": 950,  "risk_score": 0.72},
            {"tx_id": "TX-105", "amount_usd": 600,  "risk_score": 0.89},
            {"tx_id": "TX-106", "amount_usd": 7200, "risk_score": 0.20},
        ]

        for tx in batch:
            engine.submit_external(
                tx["tx_id"],
                "PaymentGateway",
                SelfTuningFraudDeskNames.Actors.FraudGateActor,
                "TransactionSubmitted",
                dict(tx),
            )
            shadow_note = ""
            if engine.shadow_runner is not None:
                srec = next((r for r in reversed(engine.shadow_runner.records) if r["CorrelationId"] == tx["tx_id"]), None)
                if srec is not None:
                    shadow_note = f" | shadow={'DIVERGED' if srec['Diverged'] else 'match'} ({','.join(srec['ShadowDecisions'])})"
            print(f"  {tx['tx_id']} (${tx['amount_usd']:>4}, risk={tx['risk_score']:.2f}){shadow_note}")

        print(f"\nCharges settled (primary only): {len(charges)} | Quarantine staged: {len(engine.memory.peek_staged(SelfTuningFraudDeskNames.Memories.FraudPlaybook))}")

        # Optional: run Python counterfactual replay directly when data/flight.jsonl exists
        flight_log = example_dir / "data" / "flight.jsonl"
        labels_path = example_dir / "eval" / "golden-labels.jsonl"
        if flight_log.exists() and labels_path.exists():
            res = optimize_tunables(engine.bundle, flight_log, labels_path, baseline_overrides=engine.tunable_overrides or None, step_size=0.05)
            print(f"Python optimize_tunables: baseline={res.baseline_score:.1%} -> candidate={res.candidate_score:.1%} ({res.candidate_tunables})")


if __name__ == "__main__":
    main()
