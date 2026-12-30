"""The `sandbox_*` tools for the sandbox bound to a turn (.NET `SandboxAiTools`)."""
from __future__ import annotations

from collections.abc import Callable
from functools import partial
import json
from typing import Any

from autoorg_core.sandbox import SandboxError

from .tool import AgentTool
from .tool_arguments import object_schema

_STRING = {"type": "string"}


def build_sandbox_tools(sandbox: Any) -> list[AgentTool]:
    return [
        AgentTool(name, description, parameters, partial(_run, operation, sandbox))
        for name, description, parameters, operation in _TOOLS
    ]


def _run(operation: Callable[[Any, dict[str, Any]], str], sandbox: Any, args: dict[str, Any]) -> str:
    try:
        return operation(sandbox, args)
    except SandboxError as exc:
        return f"ERROR ({exc.code}): {exc}"


def _exec(sandbox: Any, args: dict[str, Any]) -> str:
    result = sandbox.exec(
        str(args.get("command") or ""),
        working_directory=args.get("working_directory"),
        timeout_sec=max(1, min(int(args.get("timeout_sec") or 60), 300)),
    )
    return json.dumps({
        "exit_code": result.exit_code,
        "stdout": result.stdout,
        "stderr": result.stderr,
        "duration_ms": result.duration_ms,
        "timed_out": result.timed_out,
    })


def _list_files(sandbox: Any, args: dict[str, Any]) -> str:
    return json.dumps([
        {"path": e.path, "is_directory": e.is_directory, "size_bytes": e.size_bytes, "read_only": e.readonly}
        for e in sandbox.list_files(str(args.get("path") or "."))
    ])


def _read_file(sandbox: Any, args: dict[str, Any]) -> str:
    return sandbox.read_file_text(str(args["path"]))


def _write_file(sandbox: Any, args: dict[str, Any]) -> str:
    content = str(args.get("content") or "")
    sandbox.write_file_text(str(args["path"]), content)
    return f"Wrote {args['path']} ({len(content)} chars)."


def _edit_file(sandbox: Any, args: dict[str, Any]) -> str:
    edited = sandbox.edit_file(str(args["path"]), str(args["old_text"]), str(args["new_text"]))
    return f"Edited {args['path']}." if edited else f"No match found for old_text in {args['path']}."


def _delete_file(sandbox: Any, args: dict[str, Any]) -> str:
    return f"Deleted {args['path']}." if sandbox.delete_file(str(args["path"])) else f"Not found: {args['path']}."


_TOOLS: list[tuple[str, str, dict[str, Any], Callable[[Any, dict[str, Any]], str]]] = [
    (
        "sandbox_exec",
        "Run a shell command inside the agent's portable isolated sandbox workspace.",
        object_schema({"command": _STRING, "working_directory": _STRING, "timeout_sec": {"type": "integer"}}, ["command"]),
        _exec,
    ),
    (
        "sandbox_list_files",
        "List files and directories inside the agent's portable sandbox workspace.",
        object_schema({"path": _STRING}),
        _list_files,
    ),
    (
        "sandbox_read_file",
        "Read a UTF-8 text file from the agent's portable sandbox workspace.",
        object_schema({"path": _STRING}, ["path"]),
        _read_file,
    ),
    (
        "sandbox_write_file",
        "Write or overwrite a UTF-8 text file inside the agent's portable sandbox workspace.",
        object_schema({"path": _STRING, "content": _STRING}, ["path", "content"]),
        _write_file,
    ),
    (
        "sandbox_edit_file",
        "Replace an exact substring inside a file in the agent's portable sandbox workspace.",
        object_schema({"path": _STRING, "old_text": _STRING, "new_text": _STRING}, ["path", "old_text", "new_text"]),
        _edit_file,
    ),
    (
        "sandbox_delete_file",
        "Delete a file or directory inside the agent's portable sandbox workspace.",
        object_schema({"path": _STRING}, ["path"]),
        _delete_file,
    ),
]
