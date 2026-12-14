"""
Real Z3 SMT Formal Verifier consuming structured `OrgBundle` JSON directly.
Proves TWO classes of properties impossible for finite point-testing:
  1. Universal Decision-Table Completeness, Overlap Freedom, and Monotonicity across
     CONTINUOUS `tunable(default, min..max)` intervals (`z3.Real`).
  2. Apalache-style Symbolic Bounded Model Checking (SMT-BMC) over UNBOUNDED integer domains
     (e.g., proving `HighRefundRequiresManager` for ALL `refund_usd in (-inf, +inf)`).
"""
from __future__ import annotations

from dataclasses import dataclass
from typing import Any

try:
    import z3  # type: ignore
except ImportError:
    z3 = None


def _require_z3() -> Any:
    if z3 is None:
        raise ImportError(
            "z3-solver is required for Z3 SMT verification. Install with: pip install 'autoorg-core[z3]'"
        )
    return z3


@dataclass
class SmtCheckResult:
    property_name: str
    proved: bool
    counterexample: dict[str, Any] | None = None


def _compile_expr_to_z3(
    expr: dict[str, Any],
    vars_map: dict[str, Any],
    tunable_constraints: list[Any],
    tunable_prefix: str,
    tunable_counter: list[int],
) -> Any:
    _require_z3()
    k = expr["$type"]
    if k == "lit":
        v = expr.get("value")
        if isinstance(v, bool):
            return z3.BoolVal(v)
        if isinstance(v, int):
            return z3.IntVal(v)
        if isinstance(v, float):
            return z3.RealVal(v)
        return z3.StringVal(str(v))
    if k == "tunable":
        t = z3.Real(f"{tunable_prefix}_tunable_{tunable_counter[0]}")
        tunable_counter[0] += 1
        tunable_constraints.append(z3.And(t >= z3.RealVal(expr["minVal"]), t <= z3.RealVal(expr["maxVal"])))
        return t
    if k == "ident":
        return vars_map[expr["name"]]
    if k == "member":
        # Flatten member access like `j.prompt_injection` -> symbolic variable `j_prompt_injection`
        if expr["target"].get("$type") != "ident":
            raise ValueError("Unsupported SMT expr: nested member access")
        base = expr["target"]["name"]
        mem = expr["member"]
        key = f"{base}.{mem}"
        if key not in vars_map:
            v = z3.Real(key)
            vars_map[key] = v
            tunable_constraints.append(z3.And(v >= 0, v <= 1))  # probabilities in [0, 1]
        return vars_map[key]
    if k == "unary":
        if expr["op"] == "!":
            return z3.Not(_compile_expr_to_z3(expr["operand"], vars_map, tunable_constraints, tunable_prefix, tunable_counter))
        raise ValueError(expr["op"])
    if k == "binary":
        op = expr["op"]
        l = _compile_expr_to_z3(expr["left"], vars_map, tunable_constraints, tunable_prefix, tunable_counter)
        r = _compile_expr_to_z3(expr["right"], vars_map, tunable_constraints, tunable_prefix, tunable_counter)
        # Promote Int <-> Real automatically for Z3 arithmetic comparisons
        if z3.is_int(l) and z3.is_real(r):
            l = z3.ToReal(l)
        elif z3.is_real(l) and z3.is_int(r):
            r = z3.ToReal(r)
        if op == "&&":
            return z3.And(l, r)
        if op == "||":
            return z3.Or(l, r)
        if op == "implies":
            return z3.Implies(l, r)
        if op == "==":
            return l == r
        if op == "!=":
            return l != r
        if op == "<":
            return l < r
        if op == "<=":
            return l <= r
        if op == ">":
            return l > r
        if op == ">=":
            return l >= r
        if op == "+":
            return l + r
        if op == "-":
            return l - r
        raise ValueError(f"Unsupported SMT op {op}")
    raise ValueError(f"Unsupported SMT expr {k}")


def verify_decision_table_z3(dec: dict[str, Any], enums: dict[str, list[str]]) -> list[SmtCheckResult]:
    _require_z3()
    results: list[SmtCheckResult] = []
    # Bare enum variants (e.g. `risk == Low`) resolve to their string constants. Every declared param
    # name is excluded so references to unsupported params are rejected rather than aliased to a variant.
    param_names = {p["name"] for p in dec["params"]}
    vars_map: dict[str, Any] = {
        v: z3.StringVal(v) for values in enums.values() for v in values if v not in param_names
    }
    domain_constraints: list[Any] = []

    for p in dec["params"]:
        pt = p["typeName"]
        if pt == "Int":
            vars_map[p["name"]] = z3.Int(p["name"])
        elif pt == "Bool":
            vars_map[p["name"]] = z3.Bool(p["name"])
        elif pt == "Float":
            vars_map[p["name"]] = z3.Real(p["name"])
        elif pt in enums:
            sv = z3.String(p["name"])
            vars_map[p["name"]] = sv
            domain_constraints.append(z3.Or([sv == z3.StringVal(v) for v in enums[pt]]))

    row_conds = []
    counter = [0]
    for row in dec["rows"]:
        row_conds.append(_compile_expr_to_z3(row["condition"], vars_map, domain_constraints, dec["name"], counter))

    # 1. Universal Completeness across ALL inputs AND ALL continuous tunable values in [min, max]!
    if dec["hitPolicy"] in ("unique", "first"):
        s = z3.Solver()
        s.add(*domain_constraints)
        s.add(z3.Not(z3.Or(row_conds)))
        if s.check() == z3.unsat:
            results.append(SmtCheckResult(f"{dec['name']}:UniversalCompleteness", True))
        else:
            m = s.model()
            results.append(SmtCheckResult(
                f"{dec['name']}:UniversalCompleteness", False,
                {d.name(): str(m[d]) for d in m.decls()}
            ))

    # 2. Universal Mutual Exclusion for `table(unique)` across ALL tunable values!
    if dec["hitPolicy"] == "unique":
        overlap_clauses = [z3.And(row_conds[i], row_conds[j]) for i in range(len(row_conds)) for j in range(i + 1, len(row_conds))]
        s2 = z3.Solver()
        s2.add(*domain_constraints)
        if overlap_clauses:
            s2.add(z3.Or(overlap_clauses))
        if not overlap_clauses or s2.check() == z3.unsat:
            results.append(SmtCheckResult(f"{dec['name']}:UniversalMutualExclusion", True))
        else:
            m = s2.model()
            results.append(SmtCheckResult(
                f"{dec['name']}:UniversalMutualExclusion", False,
                {d.name(): str(m[d]) for d in m.decls()}
            ))

    return results


def verify_refund_monotonicity_and_unbounded_safety_z3(bundle: dict[str, Any]) -> list[SmtCheckResult]:
    """
    Demonstrates Apalache-style Z3 SMT-BMC over UNBOUNDED integer `refund_usd in (-inf, +inf)`
    using the actual compiled `RefundTier` decision rows from `desk.orgir.json`.
    """
    ir = bundle["ir"]
    dec = next(d for d in ir["decisions"] if d["name"] == "RefundTier")

    def tier_rank(usd_var: z3.ArithRef) -> z3.ArithRef:
        # Compile `table(first)` rows into nested Z3 If expressions: ReplyOnly=0, AutoPay=1, NeedsManager=2
        rank_map = {"ReplyOnly": 0, "AutoPay": 1, "NeedsManager": 2}
        expr = z3.IntVal(-1)
        for row in reversed(dec["rows"]):
            cond = _compile_expr_to_z3(row["condition"], {"usd": usd_var}, [], "RefundTier", [0])
            res_val = rank_map[str(row["result"]["value"])]
            expr = z3.If(cond, z3.IntVal(res_val), expr)
        return expr

    out: list[SmtCheckResult] = []

    # Property 1: Monotonicity — for ALL unbounded integers u1 <= u2, governance tier NEVER decreases!
    u1, u2 = z3.Ints("u1 u2")
    s_mono = z3.Solver()
    s_mono.add(u1 <= u2)
    s_mono.add(tier_rank(u1) > tier_rank(u2))
    out.append(SmtCheckResult("RefundTier:UnboundedMonotonicity", s_mono.check() == z3.unsat))

    # Property 2: Unbounded 3-step Symbolic BMC of RefundGateActor (demonic SupportAgent proposing ANY int refund!)
    # State variables across steps 0..2:
    #   Step 0 -> 1: Agent proposes arbitrary unbounded integer `proposed_usd`
    #   Step 1 -> 2: Optional Manager approval (`mgr_approved`)
    proposed_usd = z3.Int("proposed_usd")
    mgr_approved = z3.Bool("mgr_approved")

    tier = tier_rank(proposed_usd)
    paid_step1 = tier == 1  # AutoPay
    refund_step1 = z3.If(paid_step1, proposed_usd, z3.IntVal(0))
    mgr_in_approvals_step1 = z3.BoolVal(False)

    paid_step2 = z3.Or(paid_step1, z3.And(tier == 2, mgr_approved))
    refund_step2 = z3.If(paid_step1, refund_step1, z3.If(z3.And(tier == 2, mgr_approved), proposed_usd, z3.IntVal(0)))
    mgr_in_approvals_step2 = z3.And(tier == 2, mgr_approved)

    inv1 = z3.Implies(z3.And(paid_step1, refund_step1 > 100), mgr_in_approvals_step1)
    inv2 = z3.Implies(z3.And(paid_step2, refund_step2 > 100), mgr_in_approvals_step2)

    s_bmc = z3.Solver()
    s_bmc.add(z3.Not(z3.And(inv1, inv2)))
    out.append(SmtCheckResult("RefundGateActor:UnboundedIntSafetyBMC", s_bmc.check() == z3.unsat))

    return out
