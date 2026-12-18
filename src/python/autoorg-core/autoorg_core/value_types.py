"""
Restores runtime values that crossed a JSON boundary to the representation the kernel uses for their
declared `.aorg` type (mirrors .NET `AutoOrg.Core.OrgValueTypes`). JSON cannot tell `2.0` from `2` or a set
from a list, so decoding is driven by the message/state/parameter declaration rather than the token shape.
"""
from __future__ import annotations

import json
import math
from typing import Any, Iterable, Mapping

from .file_store import OrgFile, is_file_list_type, is_file_type, unwrap_optional_type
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
    `Set<T>` -> set of evaluator member strings, `List<T>` -> list of coerced elements, `File` -> canonical
    descriptor dict, and a structured value in a Str/Id/Hash field -> its compact JSON text."""
    if value is None or not type_name:
        return value
    t = unwrap_optional_type(type_name)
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
    if t == "File":
        parsed, _ = OrgFile.try_from_obj(value)
        return parsed.to_dict() if parsed is not None else value
    if t in ("Str", "Id", "Hash") and isinstance(value, (dict, list, tuple, set, frozenset)):
        return json.dumps(to_json_value(value), separators=(",", ":"), ensure_ascii=False)
    return value


def _decl_type_name(decl: Mapping[str, Any]) -> str | None:
    if decl.get("typeName"):
        return decl["typeName"]
    raw_type = decl.get("type")
    if isinstance(raw_type, str):
        return raw_type
    if isinstance(raw_type, Mapping):
        return raw_type.get("name")
    return None


def coerce_fields(values: Mapping[str, Any], decls: Iterable[Mapping[str, Any]]) -> dict[str, Any]:
    """Coerces declared fields (`{"name", "typeName"}` IR decls) to their types; undeclared fields pass through."""
    types = {d["name"]: _decl_type_name(d) for d in decls}
    return {k: coerce(v, types.get(k)) for k, v in values.items()}


class OrgValueTypeError(ValueError):
    """A message field value that cannot be represented in its declared `.aorg` type (mirrors .NET OrgValueTypeException)."""

    def __init__(self, msg_type: str, field: str, type_name: str, value: Any, detail: str | None = None) -> None:
        msg = (
            f"{msg_type}.{field} is declared {type_name}: {detail}"
            if detail
            else f"{msg_type}.{field} is declared {type_name} but holds {value!r} ({type(value).__name__}); an {type_name} must be a 32-bit integer."
        )
        super().__init__(msg)
        self.msg_type = msg_type
        self.field = field


_INT32_MIN, _INT32_MAX = -(2**31), 2**31 - 1


def _validate_file_value(subject: str, field: str, type_name: str, value: Any) -> None:
    if value is None:
        return
    if is_file_type(type_name):
        _, err = OrgFile.try_from_obj(value)
        if err is not None:
            raise OrgValueTypeError(subject, field, type_name, value, detail=err)
    elif is_file_list_type(type_name):
        if not isinstance(value, (list, tuple)):
            raise OrgValueTypeError(subject, field, type_name, value, detail=f"Expected a list of File descriptors (got {type(value).__name__}).")
        for idx, item in enumerate(value):
            _, err = OrgFile.try_from_obj(item)
            if err is not None:
                raise OrgValueTypeError(subject, f"{field}[{idx}]", "File", item, detail=err)


def coerce_payload(messages: Mapping[str, Mapping[str, Any]], msg_type: str, payload: Mapping[str, Any]) -> dict[str, Any]:
    """Coerces a payload to its declared message type; undeclared message types (timers, reminders) pass through.

    This is the boundary where values enter the org: a declared `Int` field must then hold a 32-bit int, the only
    `Int` the kernel's checked arithmetic and every verifier model (a wider integer would silently compute in doubles),
    so any other value raises `OrgValueTypeError`."""
    decl = messages.get(msg_type)
    if decl is None:
        return dict(payload)
    result = coerce_fields(payload, decl["fields"])
    for f in decl["fields"]:
        type_name = _decl_type_name(f) or ""
        v = result.get(f["name"])
        if unwrap_optional_type(type_name) == "Int" and v is not None and (
                isinstance(v, bool) or not isinstance(v, int) or not _INT32_MIN <= v <= _INT32_MAX):
            raise OrgValueTypeError(msg_type, f["name"], type_name, v)
        _validate_file_value(msg_type, f["name"], type_name, v)
    return result


def coerce_payload_lenient(messages: Mapping[str, Mapping[str, Any]], msg_type: str, payload: Mapping[str, Any]) -> dict[str, Any]:
    """Coerces a persisted payload to its declared field types without rejecting out-of-range `Int` values.
    Used only when replaying legacy stashed envelopes persisted before the int32 boundary check."""
    decl = messages.get(msg_type)
    if decl is None:
        return dict(payload)
    return coerce_fields(payload, decl["fields"])


def coerce_return_value(subject: str, return_type: str, value: Any) -> Any:
    """Coerces an extern or pre-commit tool return value to its declared return type and validates that a declared
    `Int` return holds a 32-bit integer (None is allowed for nullable or absent results)."""
    coerced = coerce(value, return_type)
    base_type = unwrap_optional_type(return_type)
    if base_type == "Int" and coerced is not None and (
            isinstance(coerced, bool) or not isinstance(coerced, int) or not _INT32_MIN <= coerced <= _INT32_MAX):
        raise OrgValueTypeError(subject, "result", return_type, coerced)
    _validate_file_value(subject, "result", return_type, coerced)
    return coerced


def coerce_state_fields(actor: Mapping[str, Any], fields: dict[str, Any]) -> None:
    """Restores persisted actor state fields to the types `actor` declares, in place."""
    fields.update(coerce_fields(fields, actor.get("stateFields") or []))


def coerce_tool_args(tools: Mapping[str, Mapping[str, Any]], tool_name: str, op_name: str, args: Mapping[str, Any]) -> dict[str, Any]:
    """Coerces persisted outbox tool arguments to the op's declared parameter types."""
    op = next((o for o in (tools.get(tool_name) or {}).get("opDecls", []) if o["name"] == op_name), None)
    return coerce_fields(args, op["params"]) if op is not None else dict(args)
