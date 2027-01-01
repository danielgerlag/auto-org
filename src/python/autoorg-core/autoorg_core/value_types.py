"""
Restores runtime values that crossed a JSON boundary to the representation the kernel uses for their
declared `.aorg` type (mirrors .NET `AutoOrg.Core.OrgValueTypes`). JSON cannot tell `2.0` from `2` or a set
from a list, so decoding is driven by the message/state/parameter declaration rather than the token shape.
"""
from __future__ import annotations

import json
import math
from dataclasses import dataclass
from typing import Any, Iterable, Mapping

from .file_store import OrgFile, is_file_list_type, is_file_type, is_optional_type, unwrap_optional_type
from .kernel import OrgContractViolationError, net_str


def _element_type(type_name: str, generic: str) -> str | None:
    if len(type_name) <= len(generic) + 2 or not type_name.startswith(generic + "<") or not type_name.endswith(">"):
        return None
    return type_name[len(generic) + 1:-1].strip()


def _is_sequence(v: Any) -> bool:
    return isinstance(v, (list, tuple, set, frozenset))


@dataclass(frozen=True)
class _RecordMember:
    fields: tuple[tuple[str, Any], ...]


class ObjectSet(set):
    """Retain the CLR set representation even when there are no members."""


class MixedSet(tuple):
    """A literal or collect result containing values Python's native set would conflate."""


def literal_set(values: Iterable[Any]) -> set[Any] | MixedSet:
    # Validate each distinct runtime type before narrowing to the target element type.
    members = {}
    for x in map(set_member, values):
        key = member_text(x) if isinstance(x, (tuple, frozenset, _RecordMember, OrgFile)) else x
        members.setdefault((type(x), key), x)
    native = (set if all(x is None or isinstance(x, str) for x in members.values()) else ObjectSet)(members.values())
    return native if len(native) == len(members) else MixedSet(members.values())


def _json_text(value: Any, *, sort_keys: bool) -> str:
    """Match System.Text.Json's relaxed escaping and invariant number formatting."""
    from .ingress_inbox import _escape
    if isinstance(value, str):
        return _escape(value, relaxed=True)
    if isinstance(value, float):
        if not math.isfinite(value):
            raise ValueError("Expected a finite JSON number.")
        return member_text(value)
    if isinstance(value, list):
        return "[" + ",".join(_json_text(x, sort_keys=sort_keys) for x in value) + "]"
    if isinstance(value, dict):
        keys = sorted(value, key=lambda k: k.encode("utf-16-be", "surrogatepass")) if sort_keys else value
        return "{" + ",".join(_escape(k, relaxed=True) + ":" + _json_text(value[k], sort_keys=sort_keys)
                              for k in keys) + "}"
    return json.dumps(value, ensure_ascii=False, allow_nan=False)


def member_text(value: Any) -> str:
    if isinstance(value, float) and value == 0:
        return "0"
    if isinstance(value, (list, tuple, dict, set, frozenset, _RecordMember, OrgFile)):
        return _json_text(to_json_value(value), sort_keys=True)
    return net_str(value)


def to_json_value(v: Any) -> Any:
    """JSON-safe form of a runtime value: sets become sorted lists (their declared type restores them on decode)."""
    if isinstance(v, OrgFile):
        return v.to_dict()
    if isinstance(v, _RecordMember):
        return to_json_value(dict(v.fields))
    if isinstance(v, (set, frozenset, MixedSet)):
        # Ordinal comparison in .NET orders UTF-16 code units, including surrogate pairs.
        ordered = sorted(v, key=lambda x: (x is not None, member_text(x).encode("utf-16-be", "surrogatepass")))
        return [to_json_value(x) for x in ordered]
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
    if isinstance(v, float) and v == 0:
        return 0.0
    if isinstance(v, int) and not isinstance(v, bool):
        return float(v)
    return v


def set_member(value: Any) -> Any:
    """Nested collections must be immutable while they are members of a Python set."""
    if isinstance(value, float) and value == 0:
        return 0.0
    if isinstance(value, MixedSet):
        return value
    if isinstance(value, (list, tuple)):
        return tuple(set_member(x) for x in value)
    if isinstance(value, (set, frozenset)):
        return frozenset(set_member(x) for x in value)
    if isinstance(value, dict):
        return _RecordMember(tuple((k, set_member(v)) for k, v in value.items()))
    return value


def coerce(value: Any, type_name: str | None, *, state: bool = False) -> Any:
    """Converts `value` to the kernel representation of `type_name`: Int -> int, Float -> float,
    `Set<T>` and `List<T>` -> collections of coerced elements, `File` -> canonical
    descriptor dict, and a structured value in a Str/Id/Hash field -> its compact JSON text."""
    if value is None or not type_name:
        return value
    if isinstance(value, _RecordMember):
        value = to_json_value(value)
    t = unwrap_optional_type(type_name)
    if state and isinstance(value, float) and not math.isfinite(value):
        raise ValueError(f"Expected a finite number for {type_name}.")
    set_type = _element_type(t, "Set")
    element = set_type or _element_type(t, "List")
    if element:
        if not _is_sequence(value):
            if state:
                raise ValueError(f"Expected a collection for {type_name}.")
            return value
        members = (coerce(x, element, state=state) for x in value)
        if not set_type:
            return list(members)
        if unwrap_optional_type(element) in ("Str", "Id", "Hash", "Role"):
            return {net_str(x) if x is not None else None for x in members}
        return ObjectSet(set_member(x) for x in members)
    if t in ("Int", "Int64"):
        number = _coerce_int(value)
        bits = 32 if t == "Int" else 64
        if state and (type(number) is not int or not -(2**(bits - 1)) <= number < 2**(bits - 1)):
            raise ValueError(f"Expected a {bits}-bit integer for {type_name}.")
        return number
    if t in ("Float", "Double", "Decimal"):
        number = _coerce_float(value)
        if state and (type(number) is not float or not math.isfinite(number)):
            raise ValueError(f"Expected a finite number for {type_name}.")
        return number
    if state and t == "Bool" and not isinstance(value, bool):
        raise ValueError(f"Expected a boolean for {type_name}.")
    if t == "File":
        parsed, error = OrgFile.try_from_obj(value)
        if state and error:
            raise ValueError(error)
        return parsed.to_dict() if parsed is not None else value
    if t in ("Str", "Id", "Hash"):
        if state and isinstance(value, (int, float, bool)):
            return net_str(value)
        if isinstance(value, (dict, list, tuple, set, frozenset)):
            return _json_text(to_json_value(value), sort_keys=False)
        if state and not isinstance(value, str):
            raise ValueError(f"Expected a string for {type_name}.")
    return value


def decl_type_name(decl: Mapping[str, Any]) -> str | None:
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
    types = {d["name"]: decl_type_name(d) for d in decls}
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


def validate_ingress_payload(ir: Mapping[str, Any], msg_type: str, payload: Mapping[str, Any]) -> None:
    """Check external fields before routing, key selection or state coercion."""
    if not isinstance(payload, Mapping):
        raise TypeError("payload must be a mapping")
    message = next((m for m in ir.get("messages") or [] if m["name"] == msg_type), None)
    if message is None:
        return

    def valid(type_name: str, value: Any) -> bool:
        if value is None:
            return is_optional_type(type_name)
        t = unwrap_optional_type(type_name)
        element = _element_type(t, "List") or _element_type(t, "Set")
        if element:
            return _is_sequence(value) and all(valid(element, item) for item in value)
        if t in ("Int", "Int64"):
            n = _coerce_int(value)
            limit = 2**31 if t == "Int" else 2**63
            return type(n) is int and -limit <= n < limit
        if t in ("Float", "Double", "Decimal"):
            try:
                return type(value) in (int, float) and math.isfinite(value)
            except OverflowError:
                return False
        if t == "Bool":
            return isinstance(value, bool)
        if t in ("Str", "Hash"):
            return isinstance(value, str)
        if t == "Id":
            return isinstance(value, str) and bool(value.strip())
        enum = next((e for e in ir.get("enums") or [] if e["name"] == t), None)
        return enum is None or (isinstance(value, str) and value in enum["values"])

    for field in message["fields"]:
        name, type_name = field["name"], decl_type_name(field) or ""
        if name in payload and not valid(type_name, payload[name]):
            raise OrgValueTypeError(msg_type, name, type_name, payload[name], detail="Invalid field value.")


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
        type_name = decl_type_name(f) or ""
        v = result.get(f["name"])
        if unwrap_optional_type(type_name) == "Int" and v is not None and (
                isinstance(v, bool) or not isinstance(v, int) or not _INT32_MIN <= v <= _INT32_MAX):
            raise OrgValueTypeError(msg_type, f["name"], type_name, v)
        _validate_file_value(msg_type, f["name"], type_name, v)
    return result


def coerce_return_value(subject: str, return_type: str, value: Any) -> Any:
    """Coerces an extern or pre-commit tool return value to its declared return type and validates that a declared
    `Int` return holds a 32-bit integer (None is allowed only for optional results)."""
    coerced = coerce(value, return_type)
    base_type = unwrap_optional_type(return_type)
    if base_type == "Int" and not (coerced is None and is_optional_type(return_type)) and (
            isinstance(coerced, bool) or not isinstance(coerced, int) or not _INT32_MIN <= coerced <= _INT32_MAX):
        raise OrgValueTypeError(subject, "result", return_type, coerced)
    _validate_file_value(subject, "result", return_type, coerced)
    return coerced


def coerce_state_value(value: Any, decl: Mapping[str, Any], *, add: bool = False) -> Any:
    type_name = decl_type_name(decl)
    # Legacy bundles used a bare Set declaration for sets of evaluator strings.
    if unwrap_optional_type(type_name) == "Set":
        type_name = "Set<Str>"
    try:
        if add:
            element = _element_type(unwrap_optional_type(type_name), "Set")
            if element is None:
                raise ValueError(f"Cannot add a member to {type_name}.")
            return next(iter(coerce([value], type_name, state=True)))
        return coerce(value, type_name, state=True)
    except (TypeError, ValueError, OverflowError) as exc:
        raise OrgContractViolationError(f"EVAL_ERROR: state field {decl['name']} ({type_name}): {exc}") from exc


def coerce_state_fields(actor: Mapping[str, Any], fields: dict[str, Any]) -> None:
    """Restores persisted actor state fields to the types `actor` declares, in place."""
    fields.update({d["name"]: coerce_state_value(fields[d["name"]], d)
                   for d in actor.get("stateFields") or [] if d["name"] in fields})


def coerce_tool_args(tools: Mapping[str, Mapping[str, Any]], tool_name: str, op_name: str, args: Mapping[str, Any]) -> dict[str, Any]:
    """Coerces persisted outbox tool arguments to the op's declared parameter types."""
    op = next((o for o in (tools.get(tool_name) or {}).get("opDecls", []) if o["name"] == op_name), None)
    return coerce_fields(args, op["params"]) if op is not None else dict(args)
