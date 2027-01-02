"""JSON schemas for typed declarations, and the arguments a model passes for them (.NET `ToolArguments`)."""
from __future__ import annotations

import json
import math
from collections.abc import Mapping
from typing import Any

from autoorg_core.file_store import (
    contains_file_type, is_file_list_type, is_file_type, is_optional_type, unwrap_optional_type,
)
from autoorg_core.kernel import OrgContractViolationError, net_str
from autoorg_core.memory_backends import MemoryAccessDeniedError
from autoorg_core.value_types import collection_element_type, decode_collection_text, decode_scalar_text


class ToolCallError(Exception):
    """A tool call that can't be executed as the model wrote it."""


# Failures the model sees as a tool result and can correct. Anything else ends the turn. An upgrade during the turn may have
# revoked the memory a tool uses, and the turn goes on without it.
RECOVERABLE_TOOL_ERRORS = (
    ToolCallError, ValueError, TypeError, KeyError, OverflowError, OrgContractViolationError, MemoryAccessDeniedError)


def object_schema(properties: dict[str, Any], required: list[str] | None = None) -> dict[str, Any]:
    schema: dict[str, Any] = {"type": "object", "properties": properties}
    if required is not None:
        schema["required"] = required
    schema["additionalProperties"] = False
    return schema


def declared_schema(declarations: list[dict[str, Any]]) -> dict[str, Any]:
    """The arguments object for message fields or tool parameters."""
    return object_schema(
        {d["name"]: _field_schema(d["typeName"], d["name"]) for d in declarations},
        [d["name"] for d in declarations if not is_optional_type(d["typeName"])],
    )


def json_type(aorg_type: str) -> str:
    return {"Int": "integer", "Bool": "boolean", "Float": "number"}.get(unwrap_optional_type(aorg_type), "string")


def _field_schema(aorg_type: str, name: str) -> dict[str, Any]:
    if is_file_type(aorg_type):
        return {
            "type": "string",
            "description": f"{name} (File — pass the file's 'id' from the inbound message, a tool result, or create_file)",
        }
    if is_file_list_type(aorg_type):
        return {
            "type": "array",
            "items": {"type": "string"},
            "description": f"{name} (List<File> — array of file 'id' values)",
        }
    unwrapped = unwrap_optional_type(aorg_type)
    if len(unwrapped) > 6 and unwrapped.startswith("List<") and unwrapped.endswith(">"):
        return {
            "type": "array",
            "items": {"type": json_type(unwrapped[5:-1])},
            "description": f"{name} ({aorg_type})",
        }
    return {"type": json_type(unwrapped), "description": f"{name} ({aorg_type})"}


def parse_arguments(raw: Any) -> dict[str, Any]:
    if isinstance(raw, dict):
        return raw
    try:
        parsed = json.loads(raw or "{}")
    except (json.JSONDecodeError, TypeError) as exc:
        raise ToolCallError(f"arguments are not valid JSON: {exc}") from exc
    if not isinstance(parsed, dict):
        raise ToolCallError("arguments must be a JSON object")
    return parsed


def coerce_arguments(args: dict[str, Any], declarations: list[dict[str, Any]]) -> dict[str, Any]:
    """Converts arguments to their declared types and drops undeclared ones. Raises `ToolCallError` for a missing one."""
    missing = [d["name"] for d in declarations if args.get(d["name"]) is None and not is_optional_type(d["typeName"])]
    if missing:
        raise ToolCallError(f"missing required argument(s): {', '.join(missing)}")
    return {d["name"]: _coerce(args.get(d["name"]), d["typeName"]) for d in declarations}


def _coerce(value: Any, aorg_type: str) -> Any:
    if value is None or contains_file_type(aorg_type):
        return value
    unwrapped = unwrap_optional_type(aorg_type)
    if unwrapped == "Int":
        return int(value)
    if unwrapped == "Bool":
        return value if isinstance(value, bool) else str(value).lower() == "true"
    if unwrapped == "Float":
        number = float(value)
        if not math.isfinite(number):
            raise ValueError(f"Non-finite Float value {value!r} is not allowed.")
        return number
    if unwrapped.startswith("List<") and isinstance(value, list):
        return value
    return str(value)


_EMIT_JSON_TYPES = {"Int": "integer", "Int64": "integer", "Bool": "boolean",
                    "Float": "number", "Double": "number", "Decimal": "number"}


def emitted_schema(fields: list[dict[str, Any]], enums: Mapping[str, list[str]]) -> dict[str, Any]:
    """The arguments object of an emit tool. Unlike tool parameters, it describes every type the runtime validates."""
    def schema(name: str, aorg_type: str) -> dict[str, Any]:
        if contains_file_type(aorg_type):
            return _field_schema(aorg_type, name)
        return {**_emitted_item_schema(aorg_type, enums), "description": f"{name} ({aorg_type})"}

    return object_schema(
        {f["name"]: schema(f["name"], f["typeName"]) for f in fields},
        [f["name"] for f in fields if not is_optional_type(f["typeName"])],
    )


def _emitted_item_schema(aorg_type: str, enums: Mapping[str, list[str]]) -> dict[str, Any]:
    t = unwrap_optional_type(aorg_type)
    element = collection_element_type(t)
    if element:
        return {"type": "array", "items": _emitted_item_schema(element, enums)}
    if enums.get(t):
        return {"type": "string", "enum": list(enums[t])}
    return {"type": _EMIT_JSON_TYPES.get(t, "string")}


def coerce_emitted(args: dict[str, Any], fields: list[dict[str, Any]], enums: Mapping[str, list[str]]) -> dict[str, Any]:
    """Reads the arguments of an emit tool and drops undeclared ones. Numbers and booleans spelled as text are
    accepted, and so are numbers and booleans given for text. Any other value stays as given for
    `validate_emitted_payload` to judge."""
    return {f["name"]: _emitted(args.get(f["name"]), f["typeName"], enums) for f in fields}


def _emitted(value: Any, aorg_type: str, enums: Mapping[str, list[str]]) -> Any:
    if value is None or contains_file_type(aorg_type):
        return value
    t = unwrap_optional_type(aorg_type)
    element = collection_element_type(t)
    if element:
        value = decode_collection_text(t, value)
        if not isinstance(value, (list, tuple)):
            return value
        return [_emitted(item, element, enums) for item in value]
    if t in _EMIT_JSON_TYPES:
        if isinstance(value, str):
            decoded = decode_scalar_text(t, value)
            return value if decoded is None else decoded
        return value
    if t in ("Str", "Id", "Hash"):
        if isinstance(value, int) and not -(2**63) <= value < 2**63:
            try:
                value = float(value)
            except OverflowError:
                return value
        return net_str(value) if isinstance(value, (int, float)) else value
    return value if t in enums else str(value)
