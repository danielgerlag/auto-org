"""
Restores runtime values that crossed a JSON boundary to the representation the kernel uses for their
declared `.aorg` type (mirrors .NET `AutoOrg.Core.OrgValueTypes`). JSON cannot tell `2.0` from `2` or a set
from a list, so decoding is driven by the message/state/parameter declaration rather than the token shape.
"""
from __future__ import annotations

import json
import math
from typing import Any, Iterable, Mapping

from .kernel import net_str


def _element_type(type_name: str, generic: str) -> str | None:
    if len(type_name) <= len(generic) + 2 or not type_name.startswith(generic + "<") or not type_name.endswith(">"):
        return None
    return type_name[len(generic) + 1:-1].strip()


def _is_sequence(v: Any) -> bool:
    return isinstance(v, (list, tuple, set, frozenset))


def to_json_value(v: Any) -> Any:
    """JSON-safe form of a runtime value: sets become sorted lists (their declared type restores them on decode)."""
    if isinstance(v, (set, frozenset)):
        return sorted(net_str(x) for x in v)
    if isinstance(v, dict):
        return {k: to_json_value(x) for k, x in v.items()}
    if isinstance(v, (list, tuple)):
        return [to_json_value(x) for x in v]
    return v


def _coerce_int(v: Any) -> Any:
    if isinstance(v, float) and math.isfinite(v) and v.is_integer():
        return int(v)
    return v


def _coerce_float(v: Any) -> Any:
    if isinstance(v, int) and not isinstance(v, bool):
        return float(v)
    return v


def coerce(value: Any, type_name: str | None) -> Any:
    """Converts `value` to the kernel representation of `type_name`: Int -> int, Float -> float,
    `Set<T>` -> set of evaluator member strings, `List<T>` -> list of coerced elements, and a structured value
    in a Str/Id/Hash field -> its compact JSON text. Values that cannot represent the type are returned unchanged."""
    if value is None or not type_name:
        return value
    t = type_name.strip()
    if t.endswith("?"):
        t = t[:-1].rstrip()
    element = _element_type(t, "Set")
    if element is not None:
        if not _is_sequence(value):
            return value
        # Set members are compared by their string form (`in`, `+=`, set literals), so render them as the evaluator does.
        return {net_str(c) for c in (coerce(x, element) for x in value) if c is not None}
    element = _element_type(t, "List")
    if element is not None:
        return [coerce(x, element) for x in value] if _is_sequence(value) else value
    if t in ("Int", "Int64"):
        return _coerce_int(value)
    if t in ("Float", "Double", "Decimal"):
        return _coerce_float(value)
    if t in ("Str", "Id", "Hash") and isinstance(value, (dict, list, tuple, set, frozenset)):
        return json.dumps(to_json_value(value), separators=(",", ":"), ensure_ascii=False)
    return value


def coerce_fields(values: Mapping[str, Any], decls: Iterable[Mapping[str, Any]]) -> dict[str, Any]:
    """Coerces declared fields (`{"name", "typeName"}` IR decls) to their types; undeclared fields pass through."""
    types = {d["name"]: d.get("typeName") or (d.get("type") or {}).get("name") for d in decls}
    return {k: coerce(v, types.get(k)) for k, v in values.items()}


def coerce_payload(messages: Mapping[str, Mapping[str, Any]], msg_type: str, payload: Mapping[str, Any]) -> dict[str, Any]:
    """Coerces a payload to its declared message type; undeclared message types (timers, reminders) pass through."""
    decl = messages.get(msg_type)
    return coerce_fields(payload, decl["fields"]) if decl is not None else dict(payload)


def coerce_state_fields(actor: Mapping[str, Any], fields: dict[str, Any]) -> None:
    """Restores persisted actor state fields to the types `actor` declares, in place."""
    fields.update(coerce_fields(fields, actor.get("stateFields") or []))


def coerce_tool_args(tools: Mapping[str, Mapping[str, Any]], tool_name: str, op_name: str, args: Mapping[str, Any]) -> dict[str, Any]:
    """Coerces persisted outbox tool arguments to the op's declared parameter types."""
    op = next((o for o in (tools.get(tool_name) or {}).get("opDecls", []) if o["name"] == op_name), None)
    return coerce_fields(args, op["params"]) if op is not None else dict(args)
