"""JSON schemas for typed declarations, and the arguments a model passes for them (.NET `ToolArguments`)."""
from __future__ import annotations

import json
import math
from typing import Any

from autoorg_core.file_store import (
    contains_file_type, is_file_list_type, is_file_type, is_optional_type, unwrap_optional_type,
)
from autoorg_core.kernel import OrgContractViolationError
from autoorg_core.memory_backends import MemoryAccessDeniedError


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
