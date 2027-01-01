"""The built-in `create_file` tool, for agents that emit a message with a `File` or `List<File>` field."""
from __future__ import annotations

from collections.abc import Callable
from functools import partial
import json
from typing import Any

from autoorg_core.file_store import FileStoreError, has_file_fields, is_text_media_type

from ..budget_gate import BudgetGate
from ..correlation_files import CorrelationFiles
from .tool import AgentTool, AgentToolContext
from .tool_arguments import object_schema

_PARAMETERS = object_schema(
    {
        "filename": {"type": "string", "description": "Filename including extension (e.g. 'report.md', 'summary.json', 'data.csv')"},
        "media_type": {"type": "string", "description": "UTF-8 text MIME type (e.g. 'text/markdown', 'text/plain', 'text/csv', 'application/json')"},
        "content": {"type": "string", "description": "UTF-8 text content of the file"},
    },
    ["filename", "media_type", "content"],
)


class FileTools:
    def __init__(self, budget: BudgetGate, files: CorrelationFiles, record_flight: Callable[..., None]):
        self._budget = budget
        self._files = files
        self._record_flight = record_flight

    def build(self, turn: AgentToolContext) -> list[AgentTool]:
        messages = turn.activation.binding.messages
        if not any(has_file_fields(messages[route["msgType"]]) for route in turn.activation.agent["emits"]):
            return []
        return [AgentTool(
            name="create_file",
            description="Create a UTF-8 text file in the organization's file store and return its File descriptor (use its 'id' in emit_* calls).",
            parameters=_PARAMETERS,
            handler=partial(self._create, turn),
        )]

    def _create(self, turn: AgentToolContext, args: dict[str, Any]) -> str:
        activation = turn.activation
        corr_id = activation.correlation_id
        allowed, spent = self._budget.authorize(corr_id)
        if not allowed:
            turn.use.budget_breach_recorded = True
            return f"BUDGET_EXCEEDED: {spent.breach_reason}"
        filename = str(args.get("filename") or "output.txt")
        media_type = str(args.get("media_type") or "text/plain")
        content = str(args.get("content") or "")
        if not is_text_media_type(media_type):
            return f"Rejected: create_file only supports text media types (got '{media_type}'). Use a declared tool for binary files."
        try:
            stored = self._files.store.put_bytes(self._files.scope, content.encode("utf-8"), media_type, filename)
        except FileStoreError as exc:
            return f"Rejected: {exc}"
        self._files.register(corr_id, [stored])
        self._record_flight(
            corr_id, f"Agent:{activation.agent_name}", "AGENT_FILE_CREATED",
            f"id={stored.id} filename={stored.filename} media_type={stored.media_type} size_bytes={stored.size_bytes}")
        return json.dumps(stored.to_dict())
