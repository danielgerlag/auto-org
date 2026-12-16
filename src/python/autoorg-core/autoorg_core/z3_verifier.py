"""
Z3 SMT checks for decision tables, consuming structured `OrgBundle` JSON directly:
universal completeness and overlap freedom of `table(first|unique)` decisions across
CONTINUOUS `tunable(default, min..max)` intervals (`z3.Real`). Real inputs overapproximate
finite binary64 values, so a counterexample need not itself be representable.

Unbounded proofs of actor invariants and assume/guarantee contracts are generic and live in
the .NET verifier (`aorg prove`, `AutoOrg.Verify.Induction`), which encodes every handler body
into SMT-LIB2 — nothing here is specific to any example spec.
"""
from __future__ import annotations

import math
from dataclasses import dataclass
from fractions import Fraction
from typing import Any

from .kernel import _INT32_MAX, _INT32_MIN, _is_i32, _skip_tunables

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


# The kernel compares abs(roundToBinary64(a - b)) < 1e-9. The exact difference at the
# midpoint rounds to the predecessor (its significand is even), so the bound is inclusive.
_EQUALITY_LIMIT = (Fraction(1e-9) + Fraction(math.nextafter(1e-9, 0.0))) / 2


def _binary64(value: int | float) -> Fraction:
    """Represent the runtime double exactly, not its shortest decimal spelling."""
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        try:
            return Fraction(float(value))
        except (ValueError, OverflowError):
            pass
    raise ValueError(f"Unsupported SMT numeric value: {value!r}")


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
        if _is_i32(v):
            return z3.IntVal(v)
        if isinstance(v, (int, float)):
            return z3.RealVal(_binary64(v))
        return z3.StringVal(str(v))
    if k == "tunable":
        lo, hi = _binary64(expr["minVal"]), _binary64(expr["maxVal"])
        if lo > hi or ("defaultVal" in expr and not lo <= _binary64(expr["defaultVal"]) <= hi):
            raise ValueError("Unsupported SMT tunable: invalid bounds or default")
        t = z3.Real(f"{tunable_prefix}#{tunable_counter[0]}")
        tunable_counter[0] += 1
        tunable_constraints.append(z3.And(t >= z3.RealVal(lo), t <= z3.RealVal(hi)))
        return t
    if k == "ident":
        return vars_map[expr["name"]]
    if k == "member":
        # The decision alone cannot establish probability bounds for an arbitrary numeric member.
        if expr["target"].get("$type") != "ident":
            raise ValueError("Unsupported SMT expr: nested member access")
        base = expr["target"]["name"]
        mem = expr["member"]
        key = f"{base}.{mem}"
        if key not in vars_map:
            vars_map[key] = z3.Real(key)
        return vars_map[key]
    if k == "unary":
        if expr["op"] == "!":
            return z3.Not(_compile_expr_to_z3(expr["operand"], vars_map, tunable_constraints, tunable_prefix, tunable_counter))
        raise ValueError(expr["op"])
    if k == "binary":
        op = expr["op"]
        l = _compile_expr_to_z3(expr["left"], vars_map, tunable_constraints, tunable_prefix, tunable_counter)
        r = _compile_expr_to_z3(expr["right"], vars_map, tunable_constraints, tunable_prefix, tunable_counter)
        if op == "&&":
            return z3.And(l, r)
        if op == "||":
            return z3.Or(l, r)
        if op == "implies":
            return z3.Implies(l, r)
        if op in ("==", "!="):
            if z3.is_arith(l) and z3.is_arith(r) and (z3.is_real(l) or z3.is_real(r)):
                equal = z3.Abs(l - r) <= z3.RealVal(_EQUALITY_LIMIT)
            elif l.sort() == r.sort():
                # Int32 values convert exactly and distinct integers differ by at least one.
                equal = l == r
            else:
                raise ValueError("Unsupported SMT equality between different types")
            return equal if op == "==" else z3.Not(equal)
        if not (z3.is_arith(l) and z3.is_arith(r)):
            raise ValueError(f"Unsupported SMT operands for {op}")
        if op == "<":
            return l < r
        if op == "<=":
            return l <= r
        if op == ">":
            return l > r
        if op == ">=":
            return l >= r
        if op in ("+", "-"):
            if not (z3.is_int(l) and z3.is_int(r)):
                raise ValueError(f"Unsupported SMT floating-point arithmetic: {op}")
            value = l + r if op == "+" else l - r
            overflow = z3.Solver()
            overflow.add(*tunable_constraints, z3.Or(value < _INT32_MIN, value > _INT32_MAX))
            if overflow.check() != z3.unsat:
                raise ValueError(f"Unsupported SMT arithmetic: possible Int32 overflow in {op}")
            return value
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
            iv = z3.Int(p["name"])
            vars_map[p["name"]] = iv
            domain_constraints.append(z3.And(iv >= _INT32_MIN, iv <= _INT32_MAX))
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
        _skip_tunables(row.get("result", {}), counter)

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

