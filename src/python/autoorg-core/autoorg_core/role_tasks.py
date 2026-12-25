"""Pure Plane 1 task schema, validation, canonical response hashing, authorization, and envelope materialization."""
from __future__ import annotations

import hashlib
import math
from typing import Any

from .file_store import OrgFile, is_file_list_type, is_file_type, unwrap_optional_type
from .ingress_inbox import canonical_key, encode_length_prefixed

RESPONSE_HASH_DOMAIN = "autoorg.role_task_response.v1"
RESERVED_RESPONSE_FIELDS = frozenset({"role", "principal", "hash"})


def _enum_map(ir: dict[str, Any]) -> dict[str, list[str]]:
    return {e["name"]: list(e.get("values") or []) for e in (ir.get("enums") or [])}


def role_task_map(ir: dict[str, Any]) -> dict[str, dict[str, Any]]:
    return {rt["name"]: rt for rt in (ir.get("roleTasks") or [])}


def build_role_task_schema(ir: dict[str, Any], task: dict[str, Any]) -> dict[str, Any]:
    from .kernel import eval_expr
    enums = _enum_map(ir)
    fields: list[dict[str, Any]] = []
    for rf in task.get("responseFields") or []:
        def_expr = rf.get("defaultValue")
        def_val = eval_expr(def_expr, {}) if def_expr is not None else None
        ftype = rf.get("typeName") or ""
        entry: dict[str, Any] = {
            "name": rf["name"],
            "type": ftype,
            "optional": bool(rf.get("isOptional")),
            "defaultValue": def_val,
        }
        if ftype in enums:
            entry["options"] = enums[ftype]
        fields.append(entry)
    return {
        "taskName": task["name"],
        "prompt": task.get("prompt") or "",
        "responseFields": fields,
        "hasAuthorizationRule": task.get("authorizesWhen") is not None,
    }


def _coerce_field(rf: dict[str, Any], value: Any, enums: dict[str, list[str]]) -> tuple[bool, Any, str]:
    name = rf["name"]
    ftype = rf.get("typeName") or ""
    if value is None:
        return False, None, f"Response field '{name}' ({ftype}) cannot be null."
    if ftype == "Bool":
        if isinstance(value, bool):
            return True, value, ""
        return False, None, f"Response field '{name}' must be a Bool."
    if ftype == "Int":
        if isinstance(value, bool):
            return False, None, f"Response field '{name}' must be a 32-bit Int."
        if isinstance(value, int) and -(2**31) <= value < 2**31:
            return True, value, ""
        if isinstance(value, float) and math.isfinite(value) and value.is_integer() and -(2**31) <= int(value) < 2**31:
            return True, int(value), ""
        return False, None, f"Response field '{name}' must be a 32-bit Int."
    if ftype == "Float":
        if isinstance(value, bool):
            return False, None, f"Response field '{name}' must be a finite Float."
        if isinstance(value, (int, float)) and math.isfinite(float(value)):
            return True, float(value), ""
        return False, None, f"Response field '{name}' must be a finite Float."
    if ftype == "Str":
        if isinstance(value, str):
            return True, value, ""
        return False, None, f"Response field '{name}' must be a Str."
    if is_file_type(ftype):
        parsed, ferr = OrgFile.try_from_obj(value)
        if parsed is not None:
            return True, parsed.to_dict(), ""
        return False, None, f"Response field '{name}' must be a valid File ({ferr})."
    if is_file_list_type(ftype):
        if not isinstance(value, (list, tuple)):
            return False, None, f"Response field '{name}' must be a List<File>."
        out_list: list[dict[str, Any]] = []
        for item in value:
            parsed, ferr = OrgFile.try_from_obj(item)
            if parsed is None:
                return False, None, f"Response field '{name}' contains an invalid File ({ferr})."
            out_list.append(parsed.to_dict())
        return True, out_list, ""
    if ftype in enums:
        if isinstance(value, str) and value in enums[ftype]:
            return True, value, ""
        return False, None, f"Response field '{name}' must be one of [{', '.join(enums[ftype])}]."
    return False, None, f"Unsupported response field type '{ftype}' on field '{name}'."


def validate_role_task_response(
    ir: dict[str, Any],
    task: dict[str, Any],
    raw_response: dict[str, Any] | None,
) -> tuple[bool, dict[str, Any], str]:
    from .kernel import eval_expr
    enums = _enum_map(ir)
    rfields = task.get("responseFields") or []
    declared = {rf["name"]: rf for rf in rfields}
    if raw_response is not None:
        if not isinstance(raw_response, dict):
            return False, {}, f"Response for task '{task['name']}' must be an object."
        for k in raw_response:
            if k not in declared:
                return False, {}, f"Unknown response field '{k}' for task '{task['name']}'."
    coerced: dict[str, Any] = {}
    for rf in rfields:
        fname = rf["name"]
        supplied = raw_response is not None and fname in raw_response and raw_response[fname] is not None
        if not supplied:
            if not rf.get("isOptional") or rf.get("defaultValue") is None:
                return False, {}, f"Missing required response field '{fname}' ({rf.get('typeName')}) for task '{task['name']}'."
            val = eval_expr(rf["defaultValue"], {})
        else:
            val = raw_response[fname]
        ok, typed_val, err = _coerce_field(rf, val, enums)
        if not ok:
            return False, {}, err
        coerced[fname] = typed_val
    return True, coerced, ""


def _format_canonical_float(d: float) -> str:
    if d == 0.0:
        return "0.0"
    s = repr(float(d)).lower()
    if "." not in s and "e" not in s:
        s += ".0"
    return s


def _encode_file(parsed: OrgFile) -> str:
    return "file:" + encode_length_prefixed(
        parsed.id,
        parsed.sha256,
        parsed.media_type,
        parsed.filename,
        str(int(parsed.size_bytes)),
    )


def _encode_typed_value(ftype: str, val: Any) -> str:
    if is_file_type(ftype):
        parsed, _ = OrgFile.try_from_obj(val)
        if parsed is not None:
            return _encode_file(parsed)
        return "file:null"
    if is_file_list_type(ftype) and isinstance(val, (list, tuple)):
        items: list[str] = []
        for item in val:
            parsed, _ = OrgFile.try_from_obj(item)
            if parsed is not None:
                items.append(_encode_file(parsed))
        return "files:" + encode_length_prefixed(*items)
    if ftype == "Bool":
        return "b:true" if bool(val) else "b:false"
    if ftype == "Int":
        return f"i:{int(val)}"
    if ftype == "Float":
        return f"f:{_format_canonical_float(float(val))}"
    if ftype == "Str":
        return f"s:{val}"
    return f"e:{val}"


def compute_response_sha256(task: dict[str, Any], response: dict[str, Any]) -> str:
    parts: list[str] = [RESPONSE_HASH_DOMAIN]
    for rf in sorted(task.get("responseFields") or [], key=lambda x: x["name"]):
        parts.append(rf["name"])
        parts.append(_encode_typed_value(rf.get("typeName") or "", response.get(rf["name"])))
    canonical = encode_length_prefixed(*parts)
    return hashlib.sha256(canonical.encode("utf-8")).hexdigest()


def evaluates_authorizes_when(task: dict[str, Any], response: dict[str, Any]) -> bool:
    auth_expr = task.get("authorizesWhen")
    if auth_expr is None:
        return False
    from .kernel import eval_expr
    env = {rf["name"]: response.get(rf["name"]) for rf in (task.get("responseFields") or []) if rf["name"] in response}
    try:
        return eval_expr(auth_expr, env) is True
    except (ValueError, TypeError, OverflowError, KeyError):
        return False


def decode_actor_key(key: dict[str, Any], value: Any) -> Any:
    from .value_types import coerce, decl_type_name

    type_name = unwrap_optional_type(decl_type_name(key))
    if not isinstance(value, str):
        if type_name in ("Int", "Int64", "Float", "Double", "Decimal") and type(value) in (int, float):
            typed = coerce(value, type_name)
            if canonical_key(typed) == canonical_key(value):
                return typed
        return value

    typed: Any = None
    if type_name == "Bool" and value in ("true", "false"):
        typed = value == "true"
    elif type_name in ("Int", "Int64"):
        try:
            number = int(value)
        except ValueError:
            return value
        bits = 32 if type_name == "Int" else 64
        if -(1 << (bits - 1)) <= number < (1 << (bits - 1)):
            typed = number
    elif type_name in ("Float", "Double", "Decimal"):
        try:
            typed = float(value)
        except ValueError:
            return value
    return typed if typed is not None and canonical_key(typed) == value else value


def materialize_response_payload(
    actor: dict[str, Any] | None,
    actor_key: str,
    resolved_role: str,
    principal_id: str,
    bound_hash: str,
    coerced_response: dict[str, Any],
) -> dict[str, Any]:
    payload = dict(coerced_response)
    if actor and (key := actor.get("keyBy")):
        if key["name"] in RESERVED_RESPONSE_FIELDS:
            raise ValueError(f"Actor key '{key['name']}' conflicts with role-task response metadata.")
        payload[key["name"]] = decode_actor_key(key, actor_key)
    payload.update({
        "role": resolved_role,
        "principal": principal_id,
        "hash": bound_hash,
    })
    return payload


def materialize_timeout_payload(
    actor: dict[str, Any] | None,
    actor_key: str,
    expired_role: str,
    task_name: str,
    bound_hash: str,
) -> dict[str, Any]:
    payload: dict[str, Any] = {}
    if actor and (key := actor.get("keyBy")):
        if key["name"] in ("role", "task", "hash"):
            raise ValueError(f"Actor key '{key['name']}' conflicts with role-task timeout metadata.")
        payload[key["name"]] = decode_actor_key(key, actor_key)
    payload.update({
        "role": expired_role,
        "task": task_name,
        "hash": bound_hash,
    })
    return payload


def build_default_response(ir: dict[str, Any], task: dict[str, Any], prefer_authorize: bool = True) -> dict[str, Any]:
    from .kernel import eval_expr
    enums = _enum_map(ir)

    def _base(rf: dict[str, Any], pos: bool) -> Any:
        if rf.get("isOptional") and rf.get("defaultValue") is not None:
            v = eval_expr(rf["defaultValue"], {})
            return "" if v is None else v
        ftype = rf.get("typeName") or ""
        if ftype == "Bool":
            return pos
        if ftype == "Int":
            return 1 if pos else 0
        if ftype == "Float":
            return 1.0 if pos else 0.0
        if ftype == "Str":
            return "auto"
        if ftype in enums and enums[ftype]:
            return enums[ftype][0] if pos else enums[ftype][-1]
        return "auto"

    rfields = task.get("responseFields") or []
    baseline = {rf["name"]: _base(rf, prefer_authorize) for rf in rfields}
    if task.get("authorizesWhen") is None or evaluates_authorizes_when(task, baseline) == prefer_authorize:
        return baseline

    for rf in rfields:
        ftype = rf.get("typeName") or ""
        if ftype == "Bool":
            cands: list[Any] = [True, False]
        elif ftype == "Int":
            cands = [1, 0, -1, 100]
        elif ftype == "Float":
            cands = [1.0, 0.0, -1.0]
        elif ftype in enums:
            cands = list(enums[ftype])
        else:
            cands = []
        for cand in cands:
            trial = dict(baseline)
            trial[rf["name"]] = cand
            if evaluates_authorizes_when(task, trial) == prefer_authorize:
                return trial
    return baseline
