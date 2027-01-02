"""
Restores runtime values that crossed a JSON boundary to the representation the kernel uses for their
declared `.aorg` type (mirrors .NET `AutoOrg.Core.OrgValueTypes`). JSON cannot tell `2.0` from `2` or a set
from a list, so decoding is driven by the message/state/parameter declaration rather than the token shape.
"""
from __future__ import annotations

import enum
import json
import math
import numbers
import re
from decimal import Decimal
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


def enum_values(ir: Mapping[str, Any]) -> dict[str, list[str]]:
    """The declared enums of `ir` by name."""
    return {e["name"]: list(e.get("values") or []) for e in ir.get("enums") or []}


def _valid_field(type_name: str, value: Any, enums: Mapping[str, Iterable[str]]) -> bool:
    if value is None:
        return is_optional_type(type_name)
    t = unwrap_optional_type(type_name)
    element = _element_type(t, "List") or _element_type(t, "Set")
    if element:
        return _is_sequence(value) and all(_valid_field(element, item, enums) for item in value)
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
    members = enums.get(t)
    return members is None or (isinstance(value, str) and value in members)


def validate_ingress_payload(ir: Mapping[str, Any], msg_type: str, payload: Mapping[str, Any]) -> None:
    """Check external fields before routing, key selection or state coercion."""
    if not isinstance(payload, Mapping):
        raise TypeError("payload must be a mapping")
    message = next((m for m in ir.get("messages") or [] if m["name"] == msg_type), None)
    if message is None:
        return
    enums = enum_values(ir)
    for field in message["fields"]:
        name, type_name = field["name"], decl_type_name(field) or ""
        if name in payload and not _valid_field(type_name, payload[name], enums):
            raise OrgValueTypeError(msg_type, name, type_name, payload[name], detail="Invalid field value.")


def validate_emitted_payload(message: Mapping[str, Any], payload: Mapping[str, Any],
                             enums: Mapping[str, Iterable[str]]) -> None:
    """Checks a message an agent emits. Every declared field must be present and hold a value of its type, which is
    what the verifiers assume of agent output."""
    for field in message["fields"]:
        name, type_name = field["name"], decl_type_name(field) or ""
        value = payload.get(name)
        if value is None and not is_optional_type(type_name):
            raise OrgValueTypeError(message["name"], name, type_name, None, detail="Missing required field.")
        members = enums.get(unwrap_optional_type(type_name))
        if value is not None and members is not None and not (isinstance(value, str) and value in members):
            raise OrgValueTypeError(message["name"], name, type_name, value,
                                    detail=f"Expected one of {', '.join(members)}.")
        if not _valid_field(type_name, value, enums):
            raise OrgValueTypeError(message["name"], name, type_name, value, detail="Invalid field value.")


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


_TEXT_TYPES = ("Str", "Id", "Hash", "Role")
_INT_TYPES = ("Int", "Int64")
_FLOAT_TYPES = ("Float", "Double", "Decimal")
_INT_TEXT = re.compile(r"[+-]?[0-9]+")
_FLOAT_TEXT = re.compile(r"[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:[eE][+-]?[0-9]+)?")


def collection_element_type(type_name: str | None) -> str | None:
    """The element type of a `List<T>` or `Set<T>` type, else None."""
    t = unwrap_optional_type(type_name)
    return _element_type(t, "List") or _element_type(t, "Set")


def _plain_number(value: Any) -> Any:
    """Other numeric host types (Decimal, numpy scalars) as int or float."""
    if isinstance(value, (bool, int, float)):
        return value
    if isinstance(value, numbers.Integral):
        return int(value)
    if isinstance(value, Decimal) and value.is_finite() and abs(value) < 2**63 and value == value.to_integral_value():
        return int(value)
    if isinstance(value, (numbers.Real, Decimal)):
        try:
            return float(value)
        except (OverflowError, ValueError):
            return math.inf
    return value


def validate_return_value(subject: str, return_type: str, value: Any, enums: Mapping[str, Iterable[str]]) -> Any:
    """Checks a result an actor turn binds to a variable against its whole declared type, because every verifier
    assumes that variable holds a value of that type. Numbers and booleans returned for a text type become their
    invariant text. Types the kernel does not know pass through."""
    try:
        coerced = coerce_return_value(subject, return_type, value)
        if is_file_type(return_type) or is_file_list_type(return_type):
            return coerced
        # Some transports and generated contracts carry collections as JSON text.
        return _check_return(subject, "result", return_type, decode_collection_text(return_type, value), enums)
    except OrgValueTypeError:
        raise
    except (TypeError, ValueError, OverflowError) as exc:
        raise OrgValueTypeError(subject, "result", return_type, value, detail=str(exc) or "Invalid result.") from exc


def _check_return(subject: str, field: str, type_name: str, value: Any, enums: Mapping[str, Iterable[str]]) -> Any:
    t = unwrap_optional_type(type_name)
    element = collection_element_type(t)
    members = enums.get(t)
    if not element and members is None and t not in (*_TEXT_TYPES, *_INT_TYPES, *_FLOAT_TYPES, "Bool"):
        return coerce(value, type_name)

    def invalid(detail: str) -> OrgValueTypeError:
        return OrgValueTypeError(subject, field, type_name, value, detail=detail)

    if value is None:
        if is_optional_type(type_name):
            return None
        raise invalid("A value is required but the result was null.")
    if isinstance(value, enum.Enum):
        value = value.value if isinstance(value.value, str) else value.name
    value = _plain_number(value)
    shown = f"'{value}'" if isinstance(value, (str, int, float)) else f"a {type(value).__name__}"

    if element:
        if not _is_sequence(value):
            raise invalid(f"Expected a collection but got {shown}.")
        return coerce([_check_return(subject, f"{field}[{i}]", element, item, enums) for i, item in enumerate(value)], t)
    if t in _TEXT_TYPES:
        if isinstance(value, str):
            return str.__str__(value)
        if isinstance(value, (int, float)):
            return net_str(_coerce_float(value) if isinstance(value, float) else value)
        if isinstance(value, (dict, list, tuple, set, frozenset)):
            return _json_text(to_json_value(value), sort_keys=False)
        raise invalid(f"Expected text but got {shown}.")
    if members is not None:
        if isinstance(value, str) and value in members:
            return str.__str__(value)
        raise invalid(f"Expected one of {', '.join(members)} but got {shown}.")
    if t == "Bool":
        if isinstance(value, bool):
            return value
        raise invalid(f"Expected a boolean but got {shown}.")
    if t in _INT_TYPES:
        number = _coerce_int(value)
        bits = 32 if t == "Int" else 64
        if isinstance(number, int) and not isinstance(number, bool) and -(2**(bits - 1)) <= number < 2**(bits - 1):
            return int(number)
        raise invalid(f"Expected a {bits}-bit integer but got {shown}.")
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        try:
            number = float(value)
        except OverflowError:
            number = math.inf
        if math.isfinite(number):
            return _coerce_float(number)
    raise invalid(f"Expected a finite number but got {shown}.")


def decode_scalar_text(type_name: str, text: str) -> Any:
    """The number or boolean `text` spells for `type_name`, or None."""
    text = text.strip()
    if type_name == "Bool":
        return {"true": True, "false": False}.get(text.lower()) if text.isascii() else None
    if type_name in _INT_TYPES:
        if _INT_TEXT.fullmatch(text) and len(text) < 400:
            number = int(text)
            return number if -(2**63) <= number < 2**63 else None
        return None
    if type_name in _FLOAT_TYPES and _FLOAT_TEXT.fullmatch(text):
        number = float(text)
        return _coerce_float(number) if math.isfinite(number) else None
    return None


def decode_collection_text(type_name: str | None, value: Any) -> Any:
    """Reads JSON array text for a collection type; any other value is returned unchanged."""
    if not isinstance(value, str) or is_file_list_type(type_name) or not collection_element_type(type_name):
        return value
    text = value.strip()
    if not text.startswith("["):
        return value
    try:
        return json.loads(text)
    except (ValueError, RecursionError):
        return value


def decode_text_result(type_name: str | None, value: Any) -> Any:
    """Reads the text output of a transport that only carries text (a command's stdout, an MCP text block) as a value
    of `type_name`. Text that does not spell such a value is returned unchanged, so validation reports it."""
    if not isinstance(value, str):
        return value
    decoded = decode_scalar_text(unwrap_optional_type(type_name), value)
    return decoded if decoded is not None else decode_collection_text(type_name, value)


def sample_result(type_name: str | None, enums: Mapping[str, Iterable[str]], fallback: Any) -> Any:
    """A stand-in result of `type_name`. Text and `Int` results keep `fallback`, the value stand-ins used before
    other types were checked."""
    t = unwrap_optional_type(type_name)
    if t in ("Int", *_TEXT_TYPES) or is_file_type(t) or is_file_list_type(t):
        return fallback
    if collection_element_type(t):
        return []
    if t == "Int64":
        return 0
    if t in _FLOAT_TYPES:
        return 0.0
    if t == "Bool":
        return False
    members = list(enums.get(t) or [])
    return members[0] if members else fallback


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
