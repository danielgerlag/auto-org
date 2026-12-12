"""
Offline Python/LangGraph example demonstrating `extern fn ... ensures` contract checks
and automatic copy-on-write rollback on postcondition violation.
"""
from __future__ import annotations

import json
from pathlib import Path
import time

from autoorg import AutoOrgLangGraphEngine, ProofPolicy

EXAMPLE_DIR = Path(__file__).resolve().parent.parent
BUNDLE_PATH = EXAMPLE_DIR / "refund-calculator.orgir.json"
BINDINGS_PATH = EXAMPLE_DIR / "bindings" / "aorg.dev.toml"


def main() -> None:
    if not BUNDLE_PATH.exists():
        raise FileNotFoundError(
            f"Missing {BUNDLE_PATH}. Build it first with: "
            f"aorg build {EXAMPLE_DIR / 'refund-calculator.aorg'} -o {BUNDLE_PATH}"
        )

    bundle = json.loads(BUNDLE_PATH.read_text(encoding="utf-8"))
    payment_calls: list[str] = []
    bug_mode = {"overrefund": False}

    def calc_prorated_refund(args: dict) -> int:
        captured = int(args["captured_usd"])
        days_used = int(args["days_used"])
        # Python externs are synchronous callables; read-only lookups are safe pre-commit
        time.sleep(0.025)
        if bug_mode["overrefund"]:
            return captured + 50  # Violates `ensures result <= captured_usd`!
        return max(0, captured - days_used * 10)

    def payment_api(op: str, ctx: dict, args: dict) -> str:
        payment_calls.append(f"{op}(order={args['order_id']}, amount=${args['amount_usd']}, idem={ctx['idempotency_key']})")
        return "REFUND_OK"

    with AutoOrgLangGraphEngine(
        bundle,
        BINDINGS_PATH,
        tools={"PaymentApi": payment_api},
        externs={"calc_prorated_refund": calc_prorated_refund},
        proof_policy=ProofPolicy.DEV_BFS,
    ) as engine:
        print("=== Scenario 1: Sync extern lookup returns valid prorated refund ($120 of $200) ===")
        engine.submit_external(
            "ORD-100", "Customer", "RefundDesk", "RefundRequest",
            {"order_id": "ORD-100", "captured_usd": 200, "days_used": 8},
        )
        st1 = engine.actor_states["RefundDesk"]["ORD-100"].fields
        print(f"  State settled={st1['settled']}, refund_usd={st1['refund_usd']}")
        print(f"  PaymentApi calls={len(payment_calls)} -> {payment_calls}")

        print("\n=== Scenario 2: Buggy extern violates `ensures result <= captured_usd` (returns $250 for $200) ===")
        bug_mode["overrefund"] = True
        try:
            engine.submit_external(
                "ORD-200", "Customer", "RefundDesk", "RefundRequest",
                {"order_id": "ORD-200", "captured_usd": 200, "days_used": 2},
            )
            raise AssertionError("Expected ENSURES_VIOLATION!")
        except RuntimeError as exc:
            print(f"  Blocked by PythonOrgStepKernel: {exc}")

        st2 = engine.actor_states["RefundDesk"].get("ORD-200")
        print(f"  ORD-200 rolled back (state={st2.fields if st2 else 'uncommitted'})")
        print(f"  PaymentApi total calls still={len(payment_calls)} (zero buggy payouts!)")


if __name__ == "__main__":
    main()
