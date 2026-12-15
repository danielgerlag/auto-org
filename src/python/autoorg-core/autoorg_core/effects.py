"""Bind effect assertions once and check irreversible intents at the actor commit boundary."""
from __future__ import annotations

from collections import Counter
import hashlib
from typing import TYPE_CHECKING, Any, Iterable

from .bundle import _field_type_name

if TYPE_CHECKING:
    from .kernel import TurnSession


def decode_effect_ledger(raw: Any) -> set[str]:
    if not isinstance(raw, list) or not all(isinstance(entry, str) for entry in raw):
        raise ValueError("Actor effect_ledger must be an array of strings")
    return set(raw)


def _typed(value: Any) -> str:
    if isinstance(value, str):
        return "s:" + value
    if isinstance(value, bool):
        return "b:true" if value else "b:false"
    if isinstance(value, int) and -(2**31) <= value < 2**31:
        return f"i:{value}"
    raise ValueError("effect_hash requires string, Int or Bool arguments.")


def effect_hash(operation: str, *args: Any) -> str:
    from .ingress_inbox import encode_length_prefixed
    if not isinstance(operation, str):
        raise ValueError("effect_hash requires the operation name followed by its arguments.")
    canonical = encode_length_prefixed("autoorg.effect.v1", operation, *map(_typed, args))
    return hashlib.sha256(canonical.encode("utf-8")).hexdigest()


class EffectEnvironment(dict[str, Any]):
    def __init__(self, args: dict[str, Any], state: dict[str, Any], approved_role: str | None):
        super().__init__(args, state=state)
        self.approved_role = approved_role


def _statements(body: list[dict[str, Any]]) -> Iterable[dict[str, Any]]:
    for stmt in body:
        yield stmt
        if stmt["$type"] == "if":
            yield from _statements(stmt["thenBranch"])
            yield from _statements(stmt["elseBranch"])


def _bind_predicate(predicate: dict[str, Any], arguments: list[str], fields: set[str], roles: set[str],
                    constants: set[str]) -> bool:
    """Return whether this predicate needs approval evidence. Bind even short-circuited branches."""
    pending = [predicate]
    approval = False
    while pending:
        expr = pending.pop()
        kind = expr["$type"]
        if kind == "lit":
            continue
        if kind == "ident":
            name = expr["name"]
            if name == "state" or (name not in arguments and name not in constants):
                raise ValueError(f"unbound identifier '{name}'")
        elif kind == "member":
            target = expr["target"]
            if target["$type"] != "ident" or target["name"] != "state" or expr["member"] not in fields:
                raise ValueError(f"unknown state field '{expr['member']}'")
        elif kind == "call":
            fn, args = expr["funcName"], expr["args"]
            if fn == "approved_by":
                names = [a["name"] if a["$type"] == "ident" else None for a in args]
                if not names or names[0] == "state" or names[0] not in roles or names[0] in arguments or names[1:] != arguments:
                    raise ValueError("approved_by requires a declared role and every argument in declaration order")
                approval = True
            else:
                arity = {"min": 2, "max": 2, "abs": 1, "size": 1, "len": 1, "count": 1,
                         "is_empty": 1, "non_empty": 1, "not_empty": 1}
                if arity.get(fn) != len(args):
                    raise ValueError(f"unsupported proof call '{fn}'")
                pending.extend(args)
        elif kind == "binary":
            pending.extend((expr["left"], expr["right"]))
        elif kind == "unary":
            pending.append(expr["operand"])
        elif kind == "set":
            pending.extend(expr["elements"])
        else:
            raise ValueError(f"unsupported effect expression '{kind}'")
    return approval


class EffectContracts:
    def __init__(self, ir: dict[str, Any]):
        self.rules: dict[tuple[str, str], list[dict[str, Any]]] = {}
        self.parameters: dict[tuple[str, str], dict[str, str]] = {}
        self.approval_actors: set[str] = set()
        self.approval_properties: set[tuple[str, str]] = set()
        try:
            self._bind(ir)
        except (KeyError, TypeError, ValueError, AttributeError) as exc:
            raise ValueError(f"EFFECT_VIOLATION: invalid effect contract: {exc}") from exc

    def _bind(self, ir: dict[str, Any]) -> None:
        blocks = ir.get("verifications") or []
        if not any(v.get("effects") not in (None, []) for v in blocks):
            return
        tools = {t["name"]: t for t in ir["tools"]}
        actors = {a["name"]: a for a in ir["actors"]}
        if len(tools) != len(ir["tools"]) or len(actors) != len(ir["actors"]):
            raise ValueError("ambiguous actor or tool name")
        roles = {r["name"] for r in ir.get("roles", [])}
        constants = roles | {value for enum in ir.get("enums", []) for value in enum["values"]}
        verify_names = Counter(v["name"] for v in blocks)
        for block in blocks:
            assertions = block.get("effects")
            if assertions is None:
                continue
            if not isinstance(assertions, list):
                raise ValueError("effects must be an array")
            names = {a["name"] for kind in ("invariants", "temporals", "responses", "precedences")
                     for a in block.get(kind) or []}
            for rule in assertions:
                if verify_names[block["name"]] != 1 or rule["name"] in names:
                    raise ValueError(f"ambiguous effect '{block['name']}.{rule['name']}'")
                names.add(rule["name"])
                target = (rule["toolName"], rule["opName"])
                tool = tools[target[0]]
                ops = [op for op in tool["opDecls"] if op["name"] == target[1]]
                if len(ops) != 1 or tool["effect"] != "ExternalIrreversible":
                    raise ValueError(f"{target} must be a unique external_irreversible operation")
                params = {p["name"]: _field_type_name(p) for p in ops[0]["params"]}
                if (list(params) != rule["arguments"] or len(params) != len(ops[0]["params"]) or "state" in params
                        or not set(params.values()).issubset({"Id", "Str", "Hash", "Int", "Bool"})):
                    raise ValueError(f"{target} requires unique scalar parameters in declaration order; 'state' is reserved")
                actor = actors[rule["actorName"]]
                key = actor.get("keyBy")
                if actor.get("isStateless") or not key or _field_type_name(key) not in ("Id", "Str"):
                    raise ValueError(f"{actor['name']} must be stateful and keyed by Id or Str")
                predicate, by = rule.get("predicate"), rule.get("keyArgument")
                if (predicate is None) == (by is None):
                    raise ValueError("expected exactly one of predicate or keyArgument")
                if by is not None:
                    if params.get(by) not in ("Id", "Str"):
                        raise ValueError("at_most_once requires an Id or Str argument")
                elif _bind_predicate(predicate, rule["arguments"], {f["name"] for f in actor["stateFields"]}, roles, constants):
                    if params.get(key["name"]) not in ("Id", "Str"):
                        raise ValueError(f"approved_by requires the instance key argument '{key['name']}'")
                    self.approval_actors.add(actor["name"])
                    self.approval_properties.add((block["name"], rule["name"]))
                self.rules.setdefault(target, []).append(rule)
                self.parameters[target] = params

        emits = [e for block in blocks for e in block.get("externalEmits", [])]
        emits.extend(p for world in ir.get("worldDecls") or [] for p in world["profiles"])
        for agent in ir["agents"]:
            emits.extend(agent.get("emits", []))
            for tool in agent.get("tools", []):
                if any(t == tool["toolName"] and (not tool.get("allowedOps") or op in tool["allowedOps"])
                       for t, op in self.rules):
                    raise ValueError(f"agent '{agent['name']}' cannot be a writer of a verified operation")
        for actor in ir["actors"]:
            for handler in actor["handlers"]:
                for stmt in _statements(handler["body"]):
                    if stmt["$type"] == "emit":
                        emits.append(stmt)
                    elif stmt["$type"] == "let_call":
                        rules = self.rules.get((stmt["toolName"], stmt["opName"]), [])
                        if any(r["actorName"] != actor["name"] for r in rules):
                            raise ValueError(f"'{actor['name']}' violates the sole writer requirement")
        if self.approval_actors and any(e["msgType"] == "ApprovalGranted" for e in emits):
            raise ValueError("ApprovalGranted is reserved for the approval broker")

    def check_turn(self, turn: TurnSession) -> str | None:
        if not self.rules:
            return None
        from .kernel import _is_i32, _to_bool, eval_expr, net_str

        actor, key, env = turn.actor["name"], turn.entity_key, turn.env
        ledger = turn.draft.effect_ledger
        grants = actor in self.approval_actors
        digest = env.payload.get("payload_hash")
        gate = f"gate:{env.sender}:{digest}"
        granted = (grants and env.msg_type == "ApprovalGranted" and env.target == actor
                   and env.payload.get("role") == env.sender and isinstance(digest, str)
                   and env.payload.get(turn.actor["keyBy"]["name"]) == key and gate in ledger)
        for call in turn.outbox:
            if call["kind"] != "irreversible_tool":
                continue
            target = (call["tool"], call["op"])
            if target not in self.rules:
                continue
            params, args = self.parameters[target], call["args"]
            operation = ".".join(target)
            rules = self.rules[target]

            def fail(rule: dict[str, Any], reason: str) -> str:
                values = ", ".join(f"{k}={net_str(v)}" for k, v in args.items())
                return f"{rule['name']}: {actor}[{key}] {operation}({values}): {reason}; turn rolled back."

            if args.keys() != params.keys() or not all(
                _is_i32(args[name]) if t == "Int" else isinstance(args[name], bool if t == "Bool" else str)
                for name, t in params.items()
            ):
                return fail(rules[0], "arguments do not match the operation signature")
            once = f"once:{operation}"
            reserve = False
            bindings = None
            for rule in rules:
                if actor != rule["actorName"]:
                    return fail(rule, f"expected writer {rule['actorName']}")
                by = rule.get("keyArgument")
                if by is not None:
                    if args[by] != key:
                        return fail(rule, f"business key '{by}' differs from the actor key")
                    if once in ledger:
                        return fail(rule, f"at_most_once by {by}")
                    reserve = True
                    continue
                try:
                    if bindings is None:
                        approved = (granted and args.get(turn.actor["keyBy"]["name"]) == key
                                    and effect_hash(operation, *(args[name] for name in params)) == digest)
                        bindings = EffectEnvironment(args, turn.draft.fields, env.sender if approved else None)
                    predicate = rule["predicate"]
                    if predicate["$type"] == "binary" and predicate["op"] == "implies":
                        if not _to_bool(eval_expr(predicate["left"], bindings)):
                            continue
                        predicate = predicate["right"]
                    if eval_expr(predicate, bindings) is not True:
                        return fail(rule, "effect predicate did not hold")
                except (ValueError, TypeError, OverflowError, KeyError) as exc:
                    return fail(rule, str(exc))
            if reserve:
                ledger.add(once)
        if granted:
            ledger.remove(gate)
        if grants:
            ledger.update(f"gate:{ob['role']}:{ob['bound_hash']}" for ob in turn.outbox if ob["kind"] == "request_approval")
        return None
