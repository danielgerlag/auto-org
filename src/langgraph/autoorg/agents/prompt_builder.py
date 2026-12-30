"""Builds what the model reads: the agent's instructions and the inbound message with its files."""
from __future__ import annotations

from collections.abc import Mapping
import json
from pathlib import Path
from typing import Any

from autoorg_core.bindings import SkillBindingEntry, resolve_path
from autoorg_core.file_store import FileStoreError, OrgFile, extract_files, has_file_fields, is_text_media_type
from autoorg_core.memory_backends import MemoryAccessDeniedError, ScopedMemoryBroker
from autoorg_core.sandbox import ActiveCallerSandbox

from ..correlation_files import CorrelationFiles
from .activation import AgentActivation


class PromptBuilder:
    def __init__(
        self,
        memory: ScopedMemoryBroker,
        files: CorrelationFiles,
        *,
        skill_bindings: Mapping[str, SkillBindingEntry] | None = None,
        base_dir: Path | None = None,
    ):
        self._memory = memory
        self._files = files
        self._skill_bindings = skill_bindings or {}
        self._base_dir = base_dir

    def build_instructions(self, activation: AgentActivation) -> str:
        """The directive, attached skills, harness rules and the memory this agent may read."""
        private_memory = self._read_private_memory(activation)
        shared_memory = self._read_shared_memory(activation)
        skills = self._read_skills(activation)
        return (
            f"{activation.agent['directive']}\n\n"
            + ("ATTACHED AGENT SKILLS (follow these procedures carefully):\n" + "\n\n".join(skills) + "\n\n" if skills else "")
            + "HARNESS RULES:\n"
            f"- You are organizational agent '{activation.agent_name}'. Correlation ID: '{activation.correlation_id}'.\n"
            f"- Hard turn ceiling: {activation.max_turns}.\n"
            "- When ready, you MUST call one of your `emit_*` tools to pass a typed message forward.\n"
            + ("\nYOUR PRIVATE MEMORY:\n" + "\n\n".join(private_memory) if private_memory else "")
            + ("\nSHARED ORGANIZATIONAL MEMORY:\n" + "\n\n".join(shared_memory) if shared_memory else "")
        )

    @staticmethod
    def sandbox_instructions(bound: ActiveCallerSandbox) -> str:
        """Instructions to append once the turn's sandbox is bound."""
        sandbox = bound.sandbox
        return (
            f"\n\nPORTABLE SANDBOX WORKSPACE:\n"
            f"- Profile: {bound.profile.name} (backend={sandbox.backend}, id={sandbox.sandbox_id}, workdir={sandbox.workdir})\n"
            f"- Use your `sandbox_*` tools to read, write, edit, list files, and run commands inside your persistent workspace."
        )

    @staticmethod
    def build_user_prompt(activation: AgentActivation) -> str:
        """The inbound message as text."""
        return f"Inbound Message `{activation.msg_type}` from `{activation.sender}`:\n{json.dumps(activation.payload, indent=2)}"

    def build_user_content(self, activation: AgentActivation, user_prompt: str) -> str | list[dict[str, Any]]:
        """The inbound message with its attached files inlined, up to the file store's model size limit."""
        declared = activation.binding.messages.get(activation.msg_type)
        if declared is None or not has_file_fields(declared):
            return user_prompt
        attached = extract_files(activation.payload, declared.get("fields") or [])
        if not attached:
            return user_prompt

        self._files.register(activation.correlation_id, [file for _, file in attached])
        texts, blocks = [user_prompt], []
        for field_name, file in attached:
            content = self._read_attached(field_name, file)
            if isinstance(content, str):
                texts.append(content)
            else:
                blocks.append(content)
        text = "\n\n".join(texts)
        return [{"type": "text", "text": text}, *blocks] if blocks else text

    def _read_attached(self, field_name: str, file: OrgFile) -> str | dict[str, Any]:
        """The file as text to inline or as a binary content block. A file that can't be read becomes a note."""
        label = file.filename or file.id
        max_bytes = self._files.store.max_model_bytes
        if file.size_bytes > max_bytes:
            return (
                f"[File '{label}' (field={field_name}, id={file.id}, media_type={file.media_type}, size_bytes={file.size_bytes}) "
                f"exceeds max_model_bytes ({max_bytes}); bytes were not inlined.]"
            )
        try:
            loaded = self._files.store.read_bytes(self._files.scope, file.id, max_bytes=max_bytes)
        except FileStoreError as exc:
            return f"[File '{label}' (field={field_name}, id={file.id}) could not be attached: {exc}]"
        if loaded is None:
            return f"[File '{label}' (field={field_name}, id={file.id}, media_type={file.media_type}) was not found in the file store.]"
        _, data = loaded
        if not is_text_media_type(file.media_type):
            return {"type": "file_bytes", "media_type": file.media_type, "filename": label, "bytes": data}
        return (
            f"--- Attached File '{label}' (field={field_name}, id={file.id}, media_type={file.media_type}) ---\n"
            f"{data.decode('utf-8', errors='replace')}\n--- End File '{label}' ---"
        )

    def _read_private_memory(self, activation: AgentActivation) -> list[str]:
        agent_name = activation.agent_name
        sections = []
        for declared in activation.agent.get("privateMemories") or []:
            try:
                items = self._memory.read_private(agent_name, agent_name, declared["name"])
            except MemoryAccessDeniedError:
                continue  # removed by an upgrade since this message was routed
            if items:
                sections.append(f"[PrivateMemory:{declared['name']}]\n- " + "\n- ".join(items))
        return sections

    def _read_shared_memory(self, activation: AgentActivation) -> list[str]:
        sections = []
        for group in activation.agent.get("memoryGroups", []):
            attenuated = group.get("attenuatedPerms")
            for store_name, modes in activation.binding.memory_groups[group["groupName"]]["grants"].items():
                # The broker checks the active grants. An upgrade since this message was routed must not add to its own.
                if "read" not in modes or (attenuated is not None and "read" not in attenuated):
                    continue
                try:
                    items = self._memory.read_canonical(activation.agent_name, [group], store_name)
                except MemoryAccessDeniedError:
                    continue  # revoked since this message was routed
                if items:
                    sections.append(f"[Memory:{store_name}]\n- " + "\n- ".join(items))
        return sections

    def _read_skills(self, activation: AgentActivation) -> list[str]:
        sections = []
        for name in activation.agent.get("skills") or []:
            body = self._read_bound_skill(name)
            if body is None:
                body = str((activation.binding.skills.get(name) or {}).get("resolvedContent") or "")
            if body.strip():
                sections.append(f"### SKILL: {name}\n{body.strip()}")
        return sections

    def _read_bound_skill(self, name: str) -> str | None:
        """The file that `[skills.<name>]` puts in place of the bundled skill, or None when there is none."""
        bound = self._skill_bindings.get(name)
        if bound is None:
            return None
        path = resolve_path(bound.source_path, self._base_dir)
        return path.read_text(encoding="utf-8") if path.exists() else None
