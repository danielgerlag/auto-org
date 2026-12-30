"""The organization's file store, and the files each correlation has seen."""
from __future__ import annotations

from collections import OrderedDict
from collections.abc import Iterable, Mapping
import threading
from typing import Any

from autoorg_core.file_store import (
    FileStore, OrgFile, extract_files, has_file_fields, is_file_list_type, is_file_type, is_optional_type,
)

_MAX_TRACKED_CORRELATIONS = 4096


class CorrelationFiles:
    """Agents can only pass on files that an inbound message, a tool result or `create_file` made available in their
    correlation. `require_known_files=False` also accepts a complete file descriptor that the correlation has not seen."""

    def __init__(self, store: FileStore, scope: str, require_known_files: bool = True):
        self.store = store
        self.scope = scope
        self._require_known_files = require_known_files
        self._lock = threading.Lock()
        self._files: OrderedDict[str, dict[str, OrgFile]] = OrderedDict()

    def register(self, correlation_id: str, files: Iterable[OrgFile]) -> None:
        found = {file.id: file for file in files}
        if not found:
            return
        with self._lock:
            if correlation_id not in self._files:
                while len(self._files) >= _MAX_TRACKED_CORRELATIONS:
                    self._files.popitem(last=False)
                self._files[correlation_id] = {}
            self._files.move_to_end(correlation_id)
            self._files[correlation_id].update(found)

    def register_envelope(
        self, correlation_id: str, msg_type: str, payload: dict[str, Any], messages: Mapping[str, dict[str, Any]],
    ) -> None:
        declared = messages.get(msg_type)
        if declared is not None and has_file_fields(declared):
            self.register(correlation_id, [file for _, file in extract_files(payload, declared.get("fields") or [])])

    def register_returned(self, correlation_id: str, return_type: str, value: Any) -> None:
        if value is None:
            return
        if is_file_type(return_type):
            returned = [value]
        elif is_file_list_type(return_type) and isinstance(value, (list, tuple)):
            returned = list(value)
        else:
            return
        parsed = (OrgFile.try_from_obj(item)[0] for item in returned)
        self.register(correlation_id, [file for file in parsed if file is not None])

    def resolve_argument(self, correlation_id: str, field_name: str, type_name: str, raw: Any) -> tuple[Any, str | None]:
        """Resolves a file argument the model supplied. Returns its descriptor, or None and why it was rejected."""
        if raw is None:
            return None, None if is_optional_type(type_name) else f"Rejected: field '{field_name}' ({type_name}) is required."
        with self._lock:
            known = dict(self._files.get(correlation_id) or {})
        if is_file_type(type_name):
            return self._resolve_one(correlation_id, field_name, known, raw)
        if not is_file_list_type(type_name):
            return raw, None
        if not isinstance(raw, (str, list, tuple)):
            return None, f"Rejected: field '{field_name}' ({type_name}) must be an array of file ids."
        resolved = []
        for item in [raw] if isinstance(raw, str) else raw:
            descriptor, error = self._resolve_one(correlation_id, field_name, known, item)
            if error is not None:
                return None, error
            resolved.append(descriptor)
        return resolved, None

    def _resolve_one(
        self, correlation_id: str, field_name: str, known: dict[str, OrgFile], item: Any,
    ) -> tuple[dict[str, Any] | None, str | None]:
        if isinstance(item, str):
            file_id = item.strip()
        else:
            parsed, error = OrgFile.try_from_obj(item)
            if parsed is None:
                return None, f"Rejected: field '{field_name}' must be a valid File id or File descriptor ({error})."
            if not self._require_known_files:
                return parsed.to_dict(), None
            file_id = parsed.id
        if file_id not in known:
            return None, (
                f"Rejected: file '{file_id}' is not available in correlation '{correlation_id}'. "
                "Pass a file id from the inbound message, a tool result, or create_file."
            )
        return known[file_id].to_dict(), None
