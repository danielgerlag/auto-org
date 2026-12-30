"""Typed `[sandboxes]` bindings from the tables that tests write inline."""
from typing import Any

from autoorg_core.bindings import SandboxBindingEntry, SandboxProfileEntry, parse_bindings


def sandbox_binding(table: dict[str, Any]) -> SandboxBindingEntry:
    binding = parse_bindings({"sandboxes": table}).sandboxes
    assert binding is not None
    return binding


def sandbox_profile(table: dict[str, Any], name: str = "profile") -> SandboxProfileEntry:
    return sandbox_binding({"profiles": {name: table}}).profiles[name]
