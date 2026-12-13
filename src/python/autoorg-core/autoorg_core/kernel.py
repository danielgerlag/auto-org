"""
Domain-agnostic Python Plane 1 Sans-I/O OrgStepKernel.
Consumes the exact structured JSON `OrgBundle` emitted by .NET `AutoOrg.Core` (zero .aorg parser in Python!).
"""
from __future__ import annotations

import copy
from dataclasses import dataclass, field
from typing import Any


TIMER_SENDER = "__timer__"
REMINDER_SENDER = "__reminder__"


def timer_msg_type(name: str) -> str:
    return f"__timer__:{name}"


def reminder_msg_type(name: str) -> str:
    return f"__reminder__:{name}"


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


class OrgContractViolationError(Exception):
    pass


@dataclass
class OrgEnvelope:
    envelope_id: str
    correlation_id: str
    sender: str
    target: str
    msg_type: str
    payload: dict[str, Any]


@dataclass
class ActorInstanceState:
    fields: dict[str, Any]
    processed_envelope_ids: set[str] = field(default_factory=set)
    stashed_envelopes: list[OrgEnvelope] = field(default_factory=list)

    def clone(self) -> ActorInstanceState:
        return ActorInstanceState(
            fields=copy.deepcopy(self.fields),
            processed_envelope_ids=set(self.processed_envelope_ids),
            stashed_envelopes=copy.deepcopy(self.stashed_envelopes),
        )


def _to_bool(v: Any) -> bool:
    if isinstance(v, bool):
        return v
    if isinstance(v, str):
        return v.lower() == "true"
    return v is not None


def _to_num(v: Any) -> float:
    if v is None:
        return 0.0
    if isinstance(v, (int, float)) and not isinstance(v, bool):
        return float(v)
    return float(v)


def _values_equal(a: Any, b: Any) -> bool:
    if a is None and b is None:
        return True
    if a is None or b is None:
        return False
    if isinstance(a, (int, float)) and not isinstance(a, bool) and isinstance(b, (int, float)) and not isinstance(b, bool):
        return abs(float(a) - float(b)) < 1e-9
    if isinstance(a, set) and isinstance(b, set):
        return a == b
    return str(a) == str(b)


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
        return {str(eval_expr(el, env, tunable_overrides, tunable_prefix, tunable_counter)) for el in expr["elements"]}
    if kind == "unary":
        if expr["op"] == "!":
            return not _to_bool(eval_expr(expr["operand"], env, tunable_overrides, tunable_prefix, tunable_counter))
        if expr["op"] == "-":
            ov = eval_expr(expr["operand"], env, tunable_overrides, tunable_prefix, tunable_counter)
            return -ov if isinstance(ov, int) and not isinstance(ov, bool) else -_to_num(ov)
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
            return l + r if isinstance(l, int) and isinstance(r, int) else _to_num(l) + _to_num(r)
        if op == "-":
            return l - r if isinstance(l, int) and isinstance(r, int) else _to_num(l) - _to_num(r)
        if op == "in":
            return str(l) in r if isinstance(r, (set, list)) else False
        if op == "subset_of":
            return set(l).issubset(set(r))
        raise ValueError(f"Unknown binary op {op}")
    if kind == "call":
        args = [eval_expr(a, env, tunable_overrides, tunable_prefix, tunable_counter) for a in expr["args"]]
        fn = expr["funcName"]
        if fn == "is_empty":
            return len(args[0]) == 0 if args and args[0] is not None else True
        if fn in ("non_empty", "not_empty"):
            return len(args[0]) > 0 if args and args[0] is not None else False
        if fn in ("size", "len", "count") and len(args) == 1:
            return len(args[0]) if args[0] is not None else 0
        if fn == "min" and len(args) == 2:
            return min(args[0], args[1]) if isinstance(args[0], int) and isinstance(args[1], int) else min(_to_num(args[0]), _to_num(args[1]))
        if fn == "max" and len(args) == 2:
            return max(args[0], args[1]) if isinstance(args[0], int) and isinstance(args[1], int) else max(_to_num(args[0]), _to_num(args[1]))
        if fn == "abs" and len(args) == 1:
            return abs(args[0]) if isinstance(args[0], int) else abs(_to_num(args[0]))
        return ":".join(str(a) for a in args)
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
        return round(score, 6)

    if hp == "protocol" and dec.get("protocol"):
        proto = dec["protocol"]
        if proto.get("approversDecisionName") in all_decisions:
            return eval_decision(all_decisions[proto["approversDecisionName"]], args_env, all_decisions, tunable_overrides)
        return set(proto.get("staticApprovers", []))

    if hp == "collect":
        out: set[str] = set()
        for row in dec["rows"]:
            if _to_bool(eval_expr(row["condition"], args_env, tunable_overrides, dec["name"], counter)):
                v = eval_expr(row["result"], args_env, tunable_overrides, dec["name"], counter)
                if isinstance(v, (set, list)):
                    out.update(str(x) for x in v)
                elif v is not None:
                    out.add(str(v))
            else:
                _skip_tunables(row["result"], counter)
        return out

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
            raise OrgContractViolationError(f"Unique decision '{dec['name']}' matched {len(matches)} rows")
        return matches[0]
    return matches[0] if matches else None


class PythonOrgStepKernel:
    """Exact Python sibling of .NET AutoOrg.Core.OrgStepKernel consuming OrgBundle['ir'] JSON."""

    def __init__(self, bundle: dict[str, Any], tunable_overrides: dict[str, float] | None = None):
        self.bundle = bundle
        self.ir = bundle["ir"]
        self.tunable_overrides = tunable_overrides
        self.actors = {a["name"]: a for a in self.ir["actors"]}
        self.agents = {a["name"]: a for a in self.ir["agents"]}
        self.decisions = {d["name"]: d for d in self.ir["decisions"]}
        self.judges = {j["name"]: j for j in self.ir["judges"]}
        self.tools = {t["name"]: t for t in self.ir["tools"]}
        self.messages = {m["name"]: m for m in self.ir["messages"]}
        self.externs = {f["name"]: f for f in (self.ir.get("externFns") or [])}

    def create_initial_state(self, actor_name: str) -> ActorInstanceState:
        actor = self.actors[actor_name]
        fields = {sf["name"]: eval_expr(sf["defaultValue"], {}) for sf in actor["stateFields"]}
        return ActorInstanceState(fields=fields)

    def check_local_invariants(self, actor_name: str, state: ActorInstanceState) -> str | None:
        for v in self.ir.get("verifications", []):
            for inv in v.get("invariants", []):
                if inv["targetCollection"] != actor_name:
                    continue
                if not _to_bool(eval_expr(inv["predicate"], {inv["quantifierVar"]: state.fields}, self.tunable_overrides)):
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
        return TurnSession(self, actor, entity_key, handler, committed, env)


class TurnSession:
    def __init__(self, kernel: PythonOrgStepKernel, actor: dict[str, Any], entity_key: str, handler: dict[str, Any], committed: ActorInstanceState, env: OrgEnvelope):
        self.kernel = kernel
        self.actor = actor
        self.entity_key = entity_key
        self.handler = handler
        self.env = env
        self.committed = committed
        self.is_duplicate = env.envelope_id in committed.processed_envelope_ids
        self.is_reentrant = bool(actor.get("isReentrant") or handler.get("isReentrant"))
        self.draft = committed if self.is_duplicate else committed.clone()
        self._written_fields: set[str] = set()
        self.locals: dict[str, Any] = {}
        self.outbox: list[dict[str, Any]] = []
        self.decisions_evaluated: list[dict[str, Any]] = []
        self.frames: list[tuple[list[dict[str, Any]], int]] = [] if self.is_duplicate else [(handler["body"], 0)]
        self.cont_seq = 0
        self.pending_cont_id: int | None = None
        self.pending_var: str | None = None
        self.pending_extern: tuple[dict[str, Any], dict[str, Any]] | None = None
        self.outbox_seq = 0
        self.terminal: dict[str, Any] | None = None

    def rebase_state(self, fresh_committed: ActorInstanceState) -> None:
        """Re-anchors a suspended reentrant turn onto the latest committed state without
        clobbering interleaved turns' field writes, processed_envelope_ids, or stashed_envelopes."""
        prev_draft_fields = self.draft.fields
        self.committed = fresh_committed
        if self.env.envelope_id in fresh_committed.processed_envelope_ids:
            self.is_duplicate = True
            self.draft = fresh_committed
            self.frames.clear()
            return
        rebased = fresh_committed.clone()
        for fname in self._written_fields:
            if fname in prev_draft_fields:
                rebased.fields[fname] = copy.deepcopy(prev_draft_fields[fname])
        self.draft = rebased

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
                    val = eval_expr(stmt["value"], ev, self.kernel.tunable_overrides)
                    tgt = stmt["targetField"]
                    if tgt in self.draft.fields:
                        self._written_fields.add(tgt)
                        if stmt.get("setAdd") and isinstance(self.draft.fields[tgt], set):
                            self.draft.fields[tgt].add(str(val))
                        else:
                            self.draft.fields[tgt] = copy.deepcopy(val)
                    else:
                        self.locals[tgt] = val
                elif kind == "let_judge":
                    evidence = [eval_expr(a, ev, self.kernel.tunable_overrides) for a in stmt["args"]]
                    self.cont_seq += 1
                    self.pending_cont_id = self.cont_seq
                    self.pending_var = stmt["varName"]
                    return {"outcome": "need_effect", "continuation_id": self.cont_seq, "effect": {"kind": "judge", "judgeName": stmt["judgeName"], "evidence": evidence}}
                elif kind == "let_decide":
                    dec = self.kernel.decisions[stmt["decisionName"]]
                    d_env = {dec["params"][i]["name"]: eval_expr(stmt["args"][i], ev, self.kernel.tunable_overrides) for i in range(min(len(dec["params"]), len(stmt["args"])))}
                    d_res = eval_decision(dec, d_env, self.kernel.decisions, self.kernel.tunable_overrides)
                    self.locals[stmt["varName"]] = d_res
                    if d_res is None:
                        summary = "null"
                    elif isinstance(d_res, (set, frozenset, list, tuple)):
                        summary = "{" + ",".join(sorted(str(x) for x in d_res)) + "}"
                    else:
                        summary = str(d_res)
                    self.decisions_evaluated.append({"decision": stmt["decisionName"], "result": summary})
                elif kind == "let_extern":
                    ext = self.kernel.externs[stmt["externName"]]
                    named = {ext["params"][i]["name"]: eval_expr(stmt["args"][i], ev, self.kernel.tunable_overrides) for i in range(min(len(ext["params"]), len(stmt["args"])))}
                    self.cont_seq += 1
                    self.pending_cont_id = self.cont_seq
                    self.pending_var = stmt["varName"]
                    self.pending_extern = (ext, named)
                    return {"outcome": "need_effect", "continuation_id": self.cont_seq, "effect": {"kind": "extern", "externName": ext["name"], "args": named}}
                elif kind == "let_call":
                    tool = self.kernel.tools[stmt["toolName"]]
                    op = next(o for o in tool["opDecls"] if o["name"] == stmt["opName"])
                    named = {op["params"][i]["name"]: eval_expr(stmt["args"][i], ev, self.kernel.tunable_overrides) for i in range(min(len(op["params"]), len(stmt["args"])))}
                    if tool["effect"] == "ExternalIrreversible":
                        self.outbox_seq += 1
                        idem = f"{_escape_idem(self.kernel.ir['name'])}:{_escape_idem(self.actor['name'])}:{_escape_idem(self.entity_key)}:{_escape_idem(self.env.envelope_id)}:{self.outbox_seq}"
                        self.outbox.append({"kind": "irreversible_tool", "idempotency_key": idem, "tool": tool["name"], "op": op["name"], "args": named})
                    else:
                        self.cont_seq += 1
                        self.pending_cont_id = self.cont_seq
                        self.pending_var = stmt.get("varName")
                        return {"outcome": "need_effect", "continuation_id": self.cont_seq, "effect": {"kind": "tool", "tool": tool["name"], "op": op["name"], "args": named}}
                elif kind == "append_memory":
                    entry = str(eval_expr(stmt["entryExpr"], ev, self.kernel.tunable_overrides))
                    self.outbox.append({"kind": "append_memory", "memory": stmt["memoryName"], "entry": entry})
                elif kind == "curate_memory":
                    entry = str(eval_expr(stmt["entryExpr"], ev, self.kernel.tunable_overrides))
                    self.outbox.append({"kind": "curate_memory", "memory": stmt["memoryName"], "entry": entry})
                elif kind == "emit":
                    mdecl = self.kernel.messages[stmt["msgType"]]
                    payload = {mdecl["fields"][i]["name"]: eval_expr(stmt["args"][i], ev, self.kernel.tunable_overrides) for i in range(min(len(mdecl["fields"]), len(stmt["args"])))}
                    for tgt in stmt["targets"]:
                        self.outbox.append({"kind": "emit", "target": tgt, "msg_type": stmt["msgType"], "payload": copy.deepcopy(payload)})
                elif kind == "request_approval":
                    roles = eval_expr(stmt["rolesExpr"], ev, self.kernel.tunable_overrides)
                    bhash = str(eval_expr(stmt["payloadHashExpr"], ev, self.kernel.tunable_overrides))
                    for r in (roles if isinstance(roles, (set, list)) else [roles]):
                        self.outbox.append({"kind": "request_approval", "role": str(r), "bound_hash": bhash})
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
        except (ValueError, TypeError) as exc:
            self.terminal = {"outcome": "contract_violation", "code": "EVAL_ERROR", "detail": str(exc)}
            return self.terminal

        violated = self.kernel.check_local_invariants(self.actor["name"], self.draft)
        if violated is not None:
            self.terminal = {"outcome": "contract_violation", "code": "INVARIANT_VIOLATION", "invariant": violated}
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

    def resume(self, continuation_id: int, value: Any) -> dict[str, Any]:
        if self.pending_cont_id != continuation_id:
            raise ValueError(f"Continuation mismatch: expected {self.pending_cont_id}, got {continuation_id}")
        self.pending_cont_id = None
        if self.pending_extern is not None:
            ext, args = self.pending_extern
            self.pending_extern = None
            if ext.get("ensures") is not None:
                check_env = dict(args)
                check_env["result"] = value
                if not _to_bool(eval_expr(ext["ensures"], check_env, self.kernel.tunable_overrides)):
                    self.terminal = {"outcome": "contract_violation", "code": "ENSURES_VIOLATION", "extern": ext["name"]}
                    return self.terminal
        if self.pending_var is not None:
            self.locals[self.pending_var] = value
            self.pending_var = None
        return self.advance()
