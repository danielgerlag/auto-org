"""
Domain-agnostic Python Plane 1 Sans-I/O OrgStepKernel.
Consumes the exact structured JSON `OrgBundle` emitted by .NET `AutoOrg.Core` (zero .aorg parser in Python!).
"""
from __future__ import annotations

import copy
import json
import math
import re
from decimal import Decimal
from dataclasses import dataclass, field, replace
from typing import Any

from .bundle import check_supported_verifications
from .effects import EffectContracts, EffectEnvironment, effect_hash


TIMER_SENDER = "__timer__"
REMINDER_SENDER = "__reminder__"
SINGLETON_KEY = "__singleton__"
STATELESS_KEY = "__stateless__"


def actor_instance_key(actor: dict[str, Any], payload: dict[str, Any]) -> str:
    """Canonical instance key for an envelope addressed to `actor` (.NET `OrgStepKernel.ResolveEntityKey`).
    Unkeyed actors, and keyed actors whose key field is missing or null, use `SINGLETON_KEY`."""
    key_by = actor.get("keyBy")
    if not key_by:
        return SINGLETON_KEY
    value = payload.get(key_by["name"])
    if value is None:
        return SINGLETON_KEY
    from .ingress_inbox import canonical_key
    key = canonical_key(value)
    return SINGLETON_KEY if key is None else key


def timer_msg_type(name: str) -> str:
    return f"__timer__:{name}"


def reminder_msg_type(name: str) -> str:
    return f"__reminder__:{name}"


ROLE_TASK_TIMEOUT_SENDER = "__role_task_timeout__"


def role_task_timeout_msg_type(task_name: str) -> str:
    return f"__role_task_timeout__:{task_name}"


def parse_duration_seconds(raw: str) -> float:
    s = raw.strip().lower()
    if s.endswith("ms"):
        return max(0.001, float(s[:-2]) / 1000.0)
    unit = s[-1]
    val = float(s[:-1])
    mult = {"s": 1.0, "m": 60.0, "h": 3600.0, "d": 86400.0}.get(unit)
    if mult is None or val <= 0:
        raise ValueError(f"Invalid duration literal '{raw}'")
    return val * mult


class OrgAclDeniedError(Exception):
    pass


class OrgContractViolationError(RuntimeError):
    pass


@dataclass
class OrgEnvelope:
    envelope_id: str
    correlation_id: str
    sender: str
    target: str
    msg_type: str
    payload: dict[str, Any]
    root_envelope_id: str | None = None


@dataclass
class ActorInstanceState:
    fields: dict[str, Any]
    processed_envelope_ids: set[str] = field(default_factory=set)
    stashed_envelopes: list[OrgEnvelope] = field(default_factory=list)
    effect_ledger: set[str] = field(default_factory=set)
    actor_version: str | None = None

    def clone(self) -> ActorInstanceState:
        return ActorInstanceState(
            fields=copy.deepcopy(self.fields),
            processed_envelope_ids=set(self.processed_envelope_ids),
            stashed_envelopes=copy.deepcopy(self.stashed_envelopes),
            effect_ledger=set(self.effect_ledger),
            actor_version=self.actor_version,
        )


_INT32_MIN = -(2**31)
_INT32_MAX = 2**31 - 1
_INT64_MIN = -(2**63)
_INT64_MAX = 2**63 - 1
_NET_HASHSET_TYPE_NAME = "System.Collections.Generic.HashSet`1[System.String]"


def _is_i32(v: Any) -> bool:
    """True when `v` is a value the .NET runtime holds as `int` (System.Int32)."""
    return isinstance(v, int) and not isinstance(v, bool) and _INT32_MIN <= v <= _INT32_MAX


def _checked_i32(v: int) -> int:
    if v < _INT32_MIN or v > _INT32_MAX:
        raise OverflowError("Arithmetic operation resulted in an overflow.")
    return v


def _net_double_str(d: float) -> str:
    """Mirrors .NET `double.ToString()` (shortest round-trip, invariant culture)."""
    if math.isnan(d):
        return "NaN"
    if math.isinf(d):
        return "-\u221e" if d < 0 else "\u221e"
    if d == 0:
        return "-0" if math.copysign(1.0, d) < 0 else "0"
    sign = "-" if d < 0 else ""
    tup = Decimal(repr(abs(d))).as_tuple()
    digits = "".join(str(x) for x in tup.digits)
    exponent = int(tup.exponent)
    stripped = digits.rstrip("0")
    exponent += len(digits) - len(stripped)
    digits = stripped.lstrip("0") or "0"
    scale = len(digits) + exponent
    if scale > 17 or scale < -3:
        sci = scale - 1
        mantissa = digits[0] + ("." + digits[1:] if len(digits) > 1 else "")
        return f"{sign}{mantissa}E{'-' if sci < 0 else '+'}{abs(sci):02d}"
    if scale <= 0:
        return f"{sign}0.{'0' * -scale}{digits}"
    if scale >= len(digits):
        return f"{sign}{digits}{'0' * (scale - len(digits))}"
    return f"{sign}{digits[:scale]}.{digits[scale:]}"


def net_str(v: Any) -> str:
    """Renders a value the way .NET `object?.ToString() ?? ""` renders the equivalent CLR value."""
    if v is None:
        return ""
    if isinstance(v, bool):
        return "True" if v else "False"
    if isinstance(v, int):
        return str(v) if _INT64_MIN <= v <= _INT64_MAX else _net_double_str(float(v))
    if isinstance(v, float):
        return _net_double_str(v)
    if isinstance(v, str):
        return v
    from .value_types import MixedSet, ObjectSet
    if isinstance(v, (ObjectSet, MixedSet)):
        return "System.Collections.Generic.HashSet`1[System.Object]"
    if isinstance(v, (set, frozenset)):
        return _NET_HASHSET_TYPE_NAME
    if isinstance(v, (dict, list, tuple)):
        # .NET keeps nested JSON payload values as their raw JSON text.
        from .value_types import to_json_value
        return json.dumps(to_json_value(v), separators=(",", ":"), ensure_ascii=False)
    return str(v)


def _snapshot(v: Any) -> Any:
    """Values escaping into locals, effects, or the outbox must not alias a live set in actor state,
    or a later `field += x` would mutate them (mirrors .NET `SnapshotValue`)."""
    return copy.copy(v) if isinstance(v, set) else v


def _is_str_collection(v: Any) -> bool:
    return isinstance(v, (set, frozenset, list, tuple))


def _to_bool(v: Any) -> bool:
    if isinstance(v, bool):
        return v
    if isinstance(v, str):
        return v.strip().lower() == "true"
    return v is not None


def _to_num(v: Any) -> float:
    """Mirrors .NET `ExprEvaluator.ToDouble`: null, bool, NaN, and +/-Infinity are invalid operands."""
    if isinstance(v, bool) or v is None:
        raise ValueError(f"Invalid numeric operand: '{'null' if v is None else net_str(v)}'.")
    if isinstance(v, int):
        return float(v)
    if isinstance(v, float):
        if math.isfinite(v):
            return v
        raise ValueError(f"Invalid numeric operand: '{net_str(v)}'.")
    if isinstance(v, str) and _NET_FLOAT_RE.fullmatch(v):
        parsed = float(v)
        if math.isfinite(parsed):
            return parsed
    raise ValueError(f"Invalid numeric operand: '{net_str(v)}'.")


# NumberStyles.Float: optional surrounding whitespace, leading sign, decimal point, exponent (no thousands, no '_').
_NET_FLOAT_RE = re.compile(r"\s*[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?\s*")


def _is_numeric(v: Any) -> bool:
    return isinstance(v, (int, float)) and not isinstance(v, bool)


def _values_equal(a: Any, b: Any) -> bool:
    from .value_types import MixedSet, member_text
    if a is None and b is None:
        return True
    if a is None or b is None:
        return False
    if _is_numeric(a) and _is_numeric(b):
        return abs(_to_num(a) - _to_num(b)) < 1e-9
    if isinstance(a, (set, frozenset, MixedSet)) and isinstance(b, (set, frozenset, MixedSet)):
        return {None if x is None else member_text(x) for x in a} == {None if x is None else member_text(x) for x in b}
    if isinstance(a, dict) and isinstance(b, dict):
        if len(a) != len(b):
            return False
        return all(k in b and _values_equal(v, b[k]) for k, v in a.items())
    if isinstance(a, (list, tuple)) and isinstance(b, (list, tuple)):
        if len(a) != len(b):
            return False
        return all(_values_equal(x, y) for x, y in zip(a, b))
    return net_str(a) == net_str(b)


def _escape_idem(s: str) -> str:
    return str(s).replace("%", "%25").replace(":", "%3A")


def _skip_tunables(expr: dict[str, Any], tunable_counter: list[int] | None) -> None:
    if tunable_counter is None or not isinstance(expr, dict):
        return
    kind = expr.get("$type")
    if kind == "tunable":
        tunable_counter[0] += 1
    elif kind == "unary":
        _skip_tunables(expr["operand"], tunable_counter)
    elif kind == "binary":
        _skip_tunables(expr["left"], tunable_counter)
        _skip_tunables(expr["right"], tunable_counter)
    elif kind == "call":
        for a in expr.get("args", []):
            _skip_tunables(a, tunable_counter)
    elif kind == "member":
        _skip_tunables(expr["target"], tunable_counter)
    elif kind == "set":
        for el in expr.get("elements", []):
            _skip_tunables(el, tunable_counter)


def eval_expr(
    expr: dict[str, Any],
    env: dict[str, Any],
    tunable_overrides: dict[str, float] | None = None,
    tunable_prefix: str | None = None,
    tunable_counter: list[int] | None = None,
) -> Any:
    kind = expr["$type"]
    if kind == "lit":
        return expr.get("value")
    if kind == "tunable":
        if tunable_overrides is not None and tunable_counter is not None:
            key = f"{tunable_prefix}#{tunable_counter[0]}"
            tunable_counter[0] += 1
            if key in tunable_overrides:
                return tunable_overrides[key]
        return expr["defaultVal"]
    if kind == "ident":
        name = expr["name"]
        return env.get(name, name)
    if kind == "member":
        target = eval_expr(expr["target"], env, tunable_overrides, tunable_prefix, tunable_counter)
        if isinstance(target, dict):
            return target.get(expr["member"])
        return None
    if kind == "set":
        from .value_types import literal_set
        return literal_set(eval_expr(el, env, tunable_overrides, tunable_prefix, tunable_counter)
                           for el in expr["elements"])
    if kind == "unary":
        if expr["op"] == "!":
            return not _to_bool(eval_expr(expr["operand"], env, tunable_overrides, tunable_prefix, tunable_counter))
        if expr["op"] == "-":
            ov = eval_expr(expr["operand"], env, tunable_overrides, tunable_prefix, tunable_counter)
            if _is_i32(ov):
                # C# unchecked int negation wraps int.MinValue onto itself.
                return ov if ov == _INT32_MIN else -ov
            return -_to_num(ov)
        raise ValueError(f"Unsupported unary op {expr['op']}")
    if kind == "binary":
        op = expr["op"]
        if op == "&&":
            lv = _to_bool(eval_expr(expr["left"], env, tunable_overrides, tunable_prefix, tunable_counter))
            if not lv:
                _skip_tunables(expr["right"], tunable_counter)
                return False
            return _to_bool(eval_expr(expr["right"], env, tunable_overrides, tunable_prefix, tunable_counter))
        if op == "||":
            lv = _to_bool(eval_expr(expr["left"], env, tunable_overrides, tunable_prefix, tunable_counter))
            if lv:
                _skip_tunables(expr["right"], tunable_counter)
                return True
            return _to_bool(eval_expr(expr["right"], env, tunable_overrides, tunable_prefix, tunable_counter))
        if op == "implies":
            lv = _to_bool(eval_expr(expr["left"], env, tunable_overrides, tunable_prefix, tunable_counter))
            if not lv:
                _skip_tunables(expr["right"], tunable_counter)
                return True
            return _to_bool(eval_expr(expr["right"], env, tunable_overrides, tunable_prefix, tunable_counter))
        l = eval_expr(expr["left"], env, tunable_overrides, tunable_prefix, tunable_counter)
        r = eval_expr(expr["right"], env, tunable_overrides, tunable_prefix, tunable_counter)
        if op == "==":
            return _values_equal(l, r)
        if op == "!=":
            return not _values_equal(l, r)
        if op == "<":
            return _to_num(l) < _to_num(r)
        if op == "<=":
            return _to_num(l) <= _to_num(r)
        if op == ">":
            return _to_num(l) > _to_num(r)
        if op == ">=":
            return _to_num(l) >= _to_num(r)
        if op == "+":
            return _checked_i32(l + r) if _is_i32(l) and _is_i32(r) else _to_num(l) + _to_num(r)
        if op == "-":
            return _checked_i32(l - r) if _is_i32(l) and _is_i32(r) else _to_num(l) - _to_num(r)
        if op == "in":
            from .value_types import member_text
            return _is_str_collection(r) and member_text(l) in {member_text(x) for x in r}
        if op == "subset_of":
            if not (_is_str_collection(l) and _is_str_collection(r)):
                return False
            from .value_types import member_text
            sup = {member_text(x) for x in r}
            return all(member_text(x) in sup for x in l)
        raise ValueError(f"Unknown binary op {op}")
    if kind == "call":
        args = [eval_expr(a, env, tunable_overrides, tunable_prefix, tunable_counter) for a in expr["args"]]
        fn = expr["funcName"]
        if fn == "approved_by":
            if not isinstance(env, EffectEnvironment):
                raise ValueError("approved_by is valid only in effect predicates")
            return isinstance(args[0], str) and (
                args[0] in env.approved_role
                if isinstance(env.approved_role, (set, frozenset))
                else args[0] == env.approved_role
            )
        if fn == "effect_hash":
            if not args:
                raise ValueError("effect_hash requires an operation")
            return effect_hash(*args)
        if fn == "is_empty" and len(args) == 1:
            return len(args[0]) == 0 if _is_str_collection(args[0]) else args[0] is None or args[0] == ""
        if fn in ("non_empty", "not_empty") and len(args) == 1:
            return len(args[0]) > 0 if _is_str_collection(args[0]) else not (args[0] is None or args[0] == "")
        if fn in ("size", "len", "count") and len(args) == 1:
            if isinstance(args[0], str):
                # .NET string.Length counts UTF-16 code units, not Unicode code points.
                return len(args[0].encode("utf-16-le", "surrogatepass")) // 2
            return len(args[0]) if _is_str_collection(args[0]) else 0
        if fn == "min" and len(args) == 2:
            return min(args[0], args[1]) if _is_i32(args[0]) and _is_i32(args[1]) else min(_to_num(args[0]), _to_num(args[1]))
        if fn == "max" and len(args) == 2:
            return max(args[0], args[1]) if _is_i32(args[0]) and _is_i32(args[1]) else max(_to_num(args[0]), _to_num(args[1]))
        if fn == "abs" and len(args) == 1:
            return _checked_i32(abs(args[0])) if _is_i32(args[0]) else abs(_to_num(args[0]))
        if fn == "hash":
            return ":".join(net_str(a) for a in args)
        raise ValueError(f"Unknown function or invalid arity: '{fn}' ({len(args)} arguments).")
    raise ValueError(f"Unknown expr type {kind}")


def eval_decision(
    dec: dict[str, Any],
    args_env: dict[str, Any],
    all_decisions: dict[str, dict[str, Any]],
    tunable_overrides: dict[str, float] | None = None,
) -> Any:
    hp = dec["hitPolicy"]
    counter = [0]

    if hp == "utility" and dec.get("utility"):
        util = dec["utility"]
        for req in util["hardConstraints"]:
            if not _to_bool(eval_expr(req, args_env, tunable_overrides, dec["name"], counter)):
                return -1.0
        score = 0.0
        for term in util["terms"]:
            raw = _to_num(eval_expr(term["valueExpr"], args_env, tunable_overrides, dec["name"], counter))
            span = term["maxVal"] - term["minVal"]
            norm = 0.0 if span <= 0 else max(0.0, min(1.0, (raw - term["minVal"]) / span))
            score += term["weight"] * norm
        # Match Math.Round(score, 6): scale in binary64 before rounding ties to even.
        # Python's round(score, 6) can pick the other side of a scaled midpoint.
        return round(score * 1_000_000, 0) / 1_000_000 if abs(score) < 1e16 else score

    if hp == "protocol" and dec.get("protocol"):
        proto = dec["protocol"]
        target = proto.get("approversDecisionName")
        if target is not None:
            inner = all_decisions.get(target)
            if (not inner or inner["hitPolicy"] != "collect" or inner["returnType"] != dec["returnType"]
                    or inner["params"] != dec["params"] or any(p["name"] not in args_env for p in inner["params"])):
                raise ValueError(f"Protocol '{dec['name']}' cannot bind approver decision '{target}'.")
            return eval_decision(inner, args_env, all_decisions, tunable_overrides)
        return set(proto.get("staticApprovers", []))

    if hp == "collect":
        from .value_types import literal_set
        out: list[Any] = []
        for row in dec["rows"]:
            if _to_bool(eval_expr(row["condition"], args_env, tunable_overrides, dec["name"], counter)):
                v = eval_expr(row["result"], args_env, tunable_overrides, dec["name"], counter)
                if _is_str_collection(v):
                    out.extend(v)
                elif v is not None:
                    out.append(v)
            else:
                _skip_tunables(row["result"], counter)
        return literal_set(out)

    matches = []
    for row in dec["rows"]:
        if _to_bool(eval_expr(row["condition"], args_env, tunable_overrides, dec["name"], counter)):
            res = eval_expr(row["result"], args_env, tunable_overrides, dec["name"], counter)
            if hp == "first":
                return res
            matches.append(res)
        else:
            _skip_tunables(row["result"], counter)
    if hp == "unique":
        if len(matches) != 1:
            raise OrgContractViolationError(f"Decision '{dec['name']}' unique policy violated: matched {len(matches)} rows.")
        return matches[0]
    return matches[0] if matches else None


def reads_builtin_escalated(invariant: dict[str, Any], actor: dict[str, Any]) -> bool:
    """Mirror of .NET OrgStepKernel.ReadsBuiltInEscalated: whether an actor invariant reads the checker's built-in
    `<var>.escalated` view (not stored state). Such invariants are verified but not enforced by the live guard."""
    if any(sf.get("name") == "escalated" for sf in actor.get("stateFields") or []):
        return False
    var = invariant["quantifierVar"]

    def walk(node: Any) -> bool:
        if isinstance(node, dict):
            if node.get("$type") == "member" and node.get("member") == "escalated":
                target = node.get("target") or {}
                if target.get("$type") == "ident" and target.get("name") == var:
                    return True
            return any(walk(x) for x in node.values())
        if isinstance(node, list):
            return any(walk(x) for x in node)
        return False

    return walk(invariant["predicate"])


class PythonOrgStepKernel:
    """Exact Python sibling of .NET AutoOrg.Core.OrgStepKernel consuming OrgBundle['ir'] JSON."""

    def __init__(self, bundle: dict[str, Any], tunable_overrides: dict[str, float] | None = None):
        self.bundle = bundle
        self.ir = bundle["ir"]
        check_supported_verifications(self.ir)
        self.tunable_overrides = tunable_overrides
        self.actors = {a["name"]: a for a in self.ir["actors"]}
        self.state_decls = {a["name"]: {d["name"]: d for d in a.get("stateFields") or []} for a in self.actors.values()}
        self.agents = {a["name"]: a for a in self.ir["agents"]}
        self.decisions = {d["name"]: d for d in self.ir["decisions"]}
        self.judges = {j["name"]: j for j in self.ir["judges"]}
        self.tools = {t["name"]: t for t in self.ir["tools"]}
        self.messages = {m["name"]: m for m in self.ir["messages"]}
        self.role_tasks = {rt["name"]: rt for rt in (self.ir.get("roleTasks") or [])}
        self.externs = {f["name"]: f for f in (self.ir.get("externFns") or [])}
        self.enums = {e["name"]: list(e.get("values") or []) for e in self.ir.get("enums") or []}
        self.effects = EffectContracts(self.ir)

    def create_initial_state(self, actor_name: str) -> ActorInstanceState:
        from .value_types import coerce_state_fields
        actor = self.actors[actor_name]
        try:
            fields = {sf["name"]: eval_expr(sf["defaultValue"], {}) for sf in actor["stateFields"]}
        except (ValueError, TypeError, OverflowError) as exc:
            raise OrgContractViolationError(f"EVAL_ERROR: invalid default on {actor_name}: {exc}") from exc
        coerce_state_fields(actor, fields)
        return ActorInstanceState(fields=fields)

    def check_local_invariants(self, actor_name: str, state: ActorInstanceState) -> str | None:
        actor = self.actors.get(actor_name)
        for v in self.ir.get("verifications", []):
            for inv in v.get("invariants", []):
                if inv["targetCollection"] != actor_name:
                    continue
                if actor is not None and reads_builtin_escalated(inv, actor):
                    continue
                try:
                    holds = _to_bool(eval_expr(inv["predicate"], {inv["quantifierVar"]: state.fields}, self.tunable_overrides))
                except (ValueError, TypeError, OverflowError, OrgContractViolationError):
                    # An invariant that cannot be evaluated on the candidate state (e.g. a non-finite operand) does not hold.
                    holds = False
                if not holds:
                    return inv["name"]
        return None

    def begin_turn(self, actor_name: str, entity_key: str, committed: ActorInstanceState, env: OrgEnvelope) -> TurnSession:
        actor = self.actors[actor_name]
        handler = next(
            (h for h in actor["handlers"] if h["msgType"] == env.msg_type and (env.sender in h["allowedSources"] or "*" in h["allowedSources"])),
            None,
        )
        if handler is None:
            raise OrgAclDeniedError(f"Routing ACL deny: '{env.sender}' cannot send '{env.msg_type}' to '{actor_name}'")
        key = actor.get("keyBy")
        if key and key["name"] in env.payload and (
            handler.get("handlerKind") == "role_task_timeout" or env.msg_type in self.role_tasks
        ):
            from .role_tasks import decode_actor_key
            raw_key = env.payload[key["name"]]
            typed_key = decode_actor_key(key, raw_key)
            if type(typed_key) is not type(raw_key):
                env = replace(env, payload={**env.payload, key["name"]: typed_key})
        return TurnSession(self, actor, entity_key, handler, committed, env)


class TurnSession:
    def __init__(self, kernel: PythonOrgStepKernel, actor: dict[str, Any], entity_key: str, handler: dict[str, Any], committed: ActorInstanceState, env: OrgEnvelope):
        self.kernel = kernel
        self.actor = actor
        self.entity_key = STATELESS_KEY if actor.get("isStateless") else entity_key
        self.handler = handler
        self.env = env
        self.committed = committed
        self.is_duplicate = env.envelope_id in committed.processed_envelope_ids
        self.is_reentrant = bool(actor.get("isReentrant") or handler.get("isReentrant"))
        self.draft = committed
        self._pre_suspend_field_writes: dict[str, Any] = {}
        self._pre_suspend_set_adds: dict[str, set[Any]] = {}
        self.locals: dict[str, Any] = {}
        self.outbox: list[dict[str, Any]] = []
        self.decisions_evaluated: list[dict[str, Any]] = []
        self.frames: list[tuple[list[dict[str, Any]], int]] = [] if self.is_duplicate else [(handler["body"], 0)]
        self.cont_seq = 0
        self.pending_cont_id: int | None = None
        self.pending_var: str | None = None
        self.pending_extern: tuple[dict[str, Any], dict[str, Any]] | None = None
        self.pending_tool: tuple[str, dict[str, Any]] | None = None
        self.outbox_seq = 0
        self.terminal: dict[str, Any] | None = None
        if not self.is_duplicate:
            self._restore_state(committed)

    def _restore_state(self, state: ActorInstanceState) -> None:
        from .value_types import coerce_state_fields
        fields = dict(state.fields)
        try:
            coerce_state_fields(self.actor, fields)
        except OrgContractViolationError as exc:
            self.terminal = self._eval_error(exc)
            return
        self.committed = replace(state, fields=fields)
        self.draft = self.committed.clone()

    def rebase_state(self, fresh_committed: ActorInstanceState) -> None:
        """Re-anchors a suspended reentrant turn onto the latest committed state without
        clobbering interleaved turns' field writes, processed_envelope_ids, or stashed_envelopes."""
        self.committed = fresh_committed
        if self.env.envelope_id in fresh_committed.processed_envelope_ids:
            self.is_duplicate = True
            self.draft = fresh_committed
            self.frames.clear()
            return
        self._restore_state(fresh_committed)
        if self.terminal is not None:
            return
        for fname, value in self._pre_suspend_field_writes.items():
            if fname in self.draft.fields:
                self.draft.fields[fname] = copy.deepcopy(value)
        for fname, added in self._pre_suspend_set_adds.items():
            if fname in self.draft.fields:
                existing = self.draft.fields[fname]
                if not isinstance(existing, set):
                    self.terminal = self._eval_error(ValueError(f"Cannot add a member to {fname}."))
                    return
                existing.update(added)

    def _eval_error(self, exc: Exception) -> dict[str, Any]:
        return {
            "outcome": "contract_violation",
            "code": "EVAL_ERROR",
            "detail": f"Expression evaluation failed on {self.actor['name']}[{self.entity_key}] (envelope={self.env.envelope_id}): {exc}",
        }

    def _bind_named_args(self, param_decls: list[dict[str, Any]], arg_exprs: list[dict[str, Any]], ev: dict[str, Any]) -> dict[str, Any]:
        return {
            (param_decls[i]["name"] if i < len(param_decls) else f"arg{i}"): _snapshot(eval_expr(arg_exprs[i], ev, self.kernel.tunable_overrides))
            for i in range(len(arg_exprs))
        }

    def _eval_env(self) -> dict[str, Any]:
        e = dict(self.draft.fields)
        e[self.handler["paramName"]] = self.env.payload
        if self.actor.get("keyBy"):
            e[self.actor["keyBy"]["name"]] = self.entity_key
        e.update(self.locals)
        return e

    def advance(self) -> dict[str, Any]:
        if self.terminal is not None:
            return self.terminal
        if self.is_duplicate:
            self.terminal = {"outcome": "duplicate", "envelope_id": self.env.envelope_id}
            return self.terminal
        if self.pending_cont_id is not None:
            raise RuntimeError("Cannot call advance() before resume() satisfies the pending pre-commit effect.")

        try:
            while self.frames:
                stmts, idx = self.frames.pop()
                if idx >= len(stmts):
                    continue
                if idx + 1 < len(stmts):
                    self.frames.append((stmts, idx + 1))

                stmt = stmts[idx]
                kind = stmt["$type"]
                ev = self._eval_env()

                if kind == "require":
                    if not _to_bool(eval_expr(stmt["condition"], ev, self.kernel.tunable_overrides)):
                        self.terminal = {"outcome": "guard_blocked"}
                        return self.terminal
                elif kind == "stash_until":
                    if not _to_bool(eval_expr(stmt["condition"], ev, self.kernel.tunable_overrides)):
                        stashed = self.committed.clone()
                        stashed.stashed_envelopes.append(self.env)
                        self.terminal = {"outcome": "stashed", "state": stashed}
                        return self.terminal
                elif kind == "assign":
                    from .value_types import coerce_state_value
                    val = eval_expr(stmt["value"], ev, self.kernel.tunable_overrides)
                    tgt = stmt["targetField"]
                    if tgt in self.draft.fields:
                        decl = self.kernel.state_decls[self.actor["name"]].get(tgt)
                        if stmt.get("setAdd"):
                            if not isinstance(self.draft.fields[tgt], set):
                                raise ValueError(f"Cannot add a member to {tgt}.")
                            item = coerce_state_value(val, decl, add=True) if decl else net_str(val)
                            self.draft.fields[tgt].add(item)
                            self._pre_suspend_set_adds.setdefault(tgt, set()).add(item)
                        else:
                            if decl is not None:
                                val = coerce_state_value(val, decl)
                            self.draft.fields[tgt] = copy.deepcopy(val)
                            self._pre_suspend_field_writes[tgt] = copy.deepcopy(val)
                            self._pre_suspend_set_adds.pop(tgt, None)
                    else:
                        self.locals[tgt] = _snapshot(val)
                elif kind == "let_judge":
                    evidence = [_snapshot(eval_expr(a, ev, self.kernel.tunable_overrides)) for a in stmt["args"]]
                    self.cont_seq += 1
                    self.pending_cont_id = self.cont_seq
                    self.pending_var = stmt["varName"]
                    return {"outcome": "need_effect", "continuation_id": self.cont_seq, "effect": {"kind": "judge", "judgeName": stmt["judgeName"], "evidence": evidence}}
                elif kind == "let_decide":
                    dec = self.kernel.decisions[stmt["decisionName"]]
                    d_env = {dec["params"][i]["name"]: _snapshot(eval_expr(stmt["args"][i], ev, self.kernel.tunable_overrides)) for i in range(min(len(dec["params"]), len(stmt["args"])))}
                    d_res = eval_decision(dec, d_env, self.kernel.decisions, self.kernel.tunable_overrides)
                    self.locals[stmt["varName"]] = _snapshot(d_res)
                    if d_res is None:
                        summary = "null"
                    elif isinstance(d_res, (set, frozenset, list, tuple)):
                        from .value_types import member_text
                        summary = "{" + ",".join(sorted(member_text(x) for x in d_res)) + "}"
                    else:
                        summary = net_str(d_res)
                    self.decisions_evaluated.append({"decision": stmt["decisionName"], "result": summary})
                elif kind == "let_extern":
                    ext = self.kernel.externs[stmt["externName"]]
                    named = self._bind_named_args(ext["params"], stmt["args"], ev)
                    self.cont_seq += 1
                    self.pending_cont_id = self.cont_seq
                    self.pending_var = stmt["varName"]
                    self.pending_extern = (ext, named)
                    return {"outcome": "need_effect", "continuation_id": self.cont_seq, "effect": {"kind": "extern", "externName": ext["name"], "args": named}}
                elif kind == "let_call":
                    tool = self.kernel.tools[stmt["toolName"]]
                    op = next((o for o in tool["opDecls"] if o["name"] == stmt["opName"]), None)
                    if op is None:
                        raise ValueError(f"Tool '{tool['name']}' has no op '{stmt['opName']}'.")
                    named = self._bind_named_args(op["params"], stmt["args"], ev)
                    if tool["effect"] == "ExternalIrreversible":
                        if stmt.get("varName") is not None:
                            self.terminal = {
                                "outcome": "contract_violation",
                                "code": "AORG012",
                                "detail": f"ExternalIrreversible call '{stmt['toolName']}.{stmt['opName']}' cannot bind pre-commit return variable '{stmt['varName']}'.",
                            }
                            return self.terminal
                        self.outbox_seq += 1
                        idem = f"{_escape_idem(self.kernel.ir['name'])}:{_escape_idem(self.actor['name'])}:{_escape_idem(self.entity_key)}:{_escape_idem(self.env.envelope_id)}:{self.outbox_seq}"
                        self.outbox.append({"kind": "irreversible_tool", "idempotency_key": idem, "tool": tool["name"], "op": op["name"], "args": named})
                    else:
                        self.cont_seq += 1
                        self.pending_cont_id = self.cont_seq
                        self.pending_var = stmt.get("varName")
                        self.pending_tool = (tool["name"], op)
                        return {"outcome": "need_effect", "continuation_id": self.cont_seq, "effect": {"kind": "tool", "tool": tool["name"], "op": op["name"], "args": named}}
                elif kind == "append_memory":
                    entry = net_str(eval_expr(stmt["entryExpr"], ev, self.kernel.tunable_overrides))
                    self.outbox.append({"kind": "append_memory", "memory": stmt["memoryName"], "entry": entry})
                elif kind == "curate_memory":
                    entry = net_str(eval_expr(stmt["entryExpr"], ev, self.kernel.tunable_overrides))
                    self.outbox.append({"kind": "curate_memory", "memory": stmt["memoryName"], "entry": entry})
                elif kind == "emit":
                    mdecl = self.kernel.messages[stmt["msgType"]]
                    payload = {mdecl["fields"][i]["name"]: eval_expr(stmt["args"][i], ev, self.kernel.tunable_overrides) for i in range(min(len(mdecl["fields"]), len(stmt["args"])))}
                    for tgt in stmt["targets"]:
                        self.outbox.append({"kind": "emit", "target": tgt, "msg_type": stmt["msgType"], "payload": copy.deepcopy(payload)})
                elif kind == "assign_role_task":
                    from .value_types import coerce_state_value
                    task_name = stmt["taskName"]
                    rt_decl = self.kernel.role_tasks[task_name]
                    params = rt_decl.get("params") or []
                    args = stmt.get("args") or []
                    ctx_args = {
                        params[i]["name"]: coerce_state_value(eval_expr(args[i], ev, self.kernel.tunable_overrides), params[i])
                        for i in range(min(len(params), len(args)))
                    }
                    roles = eval_expr(stmt["rolesExpr"], ev, self.kernel.tunable_overrides)
                    hash_expr = stmt.get("payloadHashExpr")
                    bhash = "" if hash_expr is None else net_str(eval_expr(hash_expr, ev, self.kernel.tunable_overrides))
                    if _is_str_collection(roles):
                        role_names = [net_str(r) for r in roles]
                        if isinstance(roles, (set, frozenset)):
                            # Match StringComparer.Ordinal for stable effect ordinals.
                            role_names.sort(key=lambda role: role.encode("utf-16-be", "surrogatepass"))
                    else:
                        role_names = [] if roles is None else [net_str(roles)]
                    for r in role_names:
                        self.outbox.append({
                            "kind": "assign_role_task",
                            "role": r,
                            "task": task_name,
                            "context_args": copy.deepcopy(ctx_args),
                            "bound_hash": bhash,
                        })
                elif kind == "escalate":
                    self.outbox.append({"kind": "escalate", "role": stmt["roleName"], "reason": stmt["reason"]})
                elif kind == "schedule_timer":
                    self.outbox.append({
                        "kind": "schedule_timer",
                        "timer_name": stmt["timerName"],
                        "after_duration": stmt["afterDuration"],
                        "every_duration": stmt.get("everyDuration"),
                    })
                elif kind == "cancel_timer":
                    self.outbox.append({"kind": "cancel_timer", "timer_name": stmt["timerName"]})
                elif kind == "schedule_reminder":
                    self.outbox.append({
                        "kind": "schedule_reminder",
                        "reminder_name": stmt["reminderName"],
                        "after_duration": stmt["afterDuration"],
                        "every_duration": stmt.get("everyDuration"),
                    })
                elif kind == "cancel_reminder":
                    self.outbox.append({"kind": "cancel_reminder", "reminder_name": stmt["reminderName"]})
                elif kind == "if":
                    branch = stmt["thenBranch"] if _to_bool(eval_expr(stmt["condition"], ev, self.kernel.tunable_overrides)) else stmt["elseBranch"]
                    if branch:
                        self.frames.append((branch, 0))
        except (ValueError, TypeError, OverflowError, OrgContractViolationError) as exc:
            # Python analogues of the InvalidOperationException/OverflowException set .NET converts to EVAL_ERROR.
            self.terminal = self._eval_error(exc)
            return self.terminal

        violated = self.kernel.check_local_invariants(self.actor["name"], self.draft)
        if violated is not None:
            self.terminal = {"outcome": "contract_violation", "code": "INVARIANT_VIOLATION", "invariant": violated}
            return self.terminal

        violation = self.kernel.effects.check_turn(self)
        if violation is not None:
            self.terminal = {"outcome": "contract_violation", "code": "EFFECT_VIOLATION", "detail": violation}
            return self.terminal

        self.draft.processed_envelope_ids.add(self.env.envelope_id)
        to_replay = list(self.draft.stashed_envelopes)
        self.draft.stashed_envelopes.clear()
        self.terminal = {
            "outcome": "committed",
            "state": self.draft,
            "outbox": self.outbox,
            "unstashed": to_replay,
            "decisions_evaluated": self.decisions_evaluated,
        }
        return self.terminal

    def sample_pending_result(self, fallback: Any) -> Any:
        """A stand-in result of the pending call's declared type."""
        from .value_types import sample_result
        decl = self.pending_extern[0] if self.pending_extern is not None else (
            self.pending_tool[1] if self.pending_tool is not None else {})
        return sample_result(str(decl.get("returnType") or ""), self.kernel.enums, fallback)

    def resume(self, continuation_id: int, value: Any) -> dict[str, Any]:
        if self.pending_cont_id != continuation_id:
            raise ValueError(f"Continuation mismatch: expected {self.pending_cont_id}, got {continuation_id}")
        self.pending_cont_id = None
        if self.terminal is not None:
            return self.terminal
        if self.pending_extern is not None:
            ext, args = self.pending_extern
            self.pending_extern = None
            from .value_types import OrgValueTypeError, validate_return_value
            try:
                value = validate_return_value(f"extern fn '{ext['name']}'", str(ext.get("returnType") or ""), value,
                                              self.kernel.enums)
            except OrgValueTypeError as exc:
                self.pending_var = None
                self.terminal = {"outcome": "contract_violation", "code": "RETURN_TYPE_VIOLATION", "detail": str(exc)}
                return self.terminal
            if ext.get("ensures") is not None:
                check_env = dict(args)
                check_env["result"] = value
                if not _to_bool(eval_expr(ext["ensures"], check_env, self.kernel.tunable_overrides)):
                    self.pending_var = None
                    self.terminal = {"outcome": "contract_violation", "code": "ENSURES_VIOLATION", "extern": ext["name"]}
                    return self.terminal
        elif self.pending_tool is not None:
            tool_name, op = self.pending_tool
            self.pending_tool = None
            from .value_types import OrgValueTypeError, coerce_return_value, validate_return_value
            subject, return_type = f"tool '{tool_name}.{op['name']}'", str(op.get("returnType") or "")
            try:
                # A discarded result is never read, so it keeps only the checks it always had.
                value = (coerce_return_value(subject, return_type, value) if self.pending_var is None
                         else validate_return_value(subject, return_type, value, self.kernel.enums))
            except OrgValueTypeError as exc:
                self.pending_var = None
                self.terminal = {"outcome": "contract_violation", "code": "RETURN_TYPE_VIOLATION", "detail": str(exc)}
                return self.terminal
        if self.pending_var is not None:
            self.locals[self.pending_var] = value
            self.pending_var = None
        return self.advance()
