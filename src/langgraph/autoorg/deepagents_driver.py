"""
Declarative LangChain Deep Agents harness driver (`provider = "deepagents"` in `[models.tiers.*]`).
Mirrors MAF's `CopilotSdkAgentHost`: zero `.aorg` changes required, strict `.aorg` capability jailing,
isolated in-memory `StateBackend`, pinned `.aorg` `SKILL.md` injection, and hard `max_turns`/`max_tokens` ceilings.
"""
from __future__ import annotations

import threading
from pathlib import Path
from typing import Any, Callable, Optional

from .foundry_drivers import create_foundry_token_provider, resolve_foundry_connection


class DeepAgentBudgetExceeded(Exception):
    """Raised by `_AutoOrgDeepAgentGuard` when an agent exceeds `.aorg` `max_turns` or `max_tokens`."""


_TOKEN_PROVIDER_LOCK = threading.Lock()
_CACHED_TOKEN_PROVIDER: Callable[[], str] | None = None


def _get_foundry_token_provider() -> Callable[[], str]:
    global _CACHED_TOKEN_PROVIDER
    if _CACHED_TOKEN_PROVIDER is None:
        with _TOKEN_PROVIDER_LOCK:
            if _CACHED_TOKEN_PROVIDER is None:
                _CACHED_TOKEN_PROVIDER = create_foundry_token_provider()
    return _CACHED_TOKEN_PROVIDER


def _import_deepagents() -> tuple[Any, ...]:
    try:
        from deepagents import FilesystemPermission, create_deep_agent
        from deepagents.backends import StateBackend
        from langchain.agents.middleware import AgentMiddleware
        from langchain_core.messages import ToolMessage
        from langchain_core.tools import StructuredTool
        from langgraph.errors import GraphRecursionError
        from pydantic import Field, create_model
    except ImportError as exc:
        raise ImportError(
            "Model tier uses provider='deepagents', which requires optional dependencies. "
            "Install with: pip install -e 'src/langgraph[deepagents]'"
        ) from exc
    return (
        create_deep_agent,
        FilesystemPermission,
        StateBackend,
        AgentMiddleware,
        ToolMessage,
        StructuredTool,
        GraphRecursionError,
        Field,
        create_model,
    )


def build_deepagents_model(
    tier_cfg: dict[str, Any],
    foundry_endpoint: str,
    bedrock_settings: Any = None,
    openrouter_settings: Any = None,
    vertex_settings: Any = None,
    github_copilot_settings: Any = None,
    *,
    foundry_api_key: str | None = None,
) -> Any:
    """
    Creates the underlying LangChain `BaseChatModel` (or model string) for `create_deep_agent`.
    Defaults to reusing the org's `[foundry]` credentials via `ChatOpenAI` (supporting
    both `chat_completions` and `responses` protocols).
    Supports `bedrock`, `openrouter`, and `vertex` natively, plus LangChain model strings via `backend_provider`.
    """
    from autoorg_core.bindings import resolve_model_provider

    deployment = str(tier_cfg.get("deployment") or "")
    backend_provider = resolve_model_provider(tier_cfg)

    if backend_provider == "bedrock":
        from .bedrock_drivers import BedrockSettings, build_chat_bedrock, resolve_bedrock_settings

        settings = bedrock_settings if isinstance(bedrock_settings, BedrockSettings) else resolve_bedrock_settings({})
        return build_chat_bedrock(tier_cfg, settings)

    if backend_provider == "openrouter":
        from .openrouter_drivers import OpenRouterSettings, build_chat_openrouter, resolve_openrouter_settings

        settings = openrouter_settings if isinstance(openrouter_settings, OpenRouterSettings) else resolve_openrouter_settings({})
        return build_chat_openrouter(tier_cfg, settings)

    if backend_provider == "vertex":
        from .vertex_drivers import VertexSettings, build_chat_vertex, resolve_vertex_settings

        settings = vertex_settings if isinstance(vertex_settings, VertexSettings) else resolve_vertex_settings({})
        return build_chat_vertex(tier_cfg, settings)

    if backend_provider == "github_copilot":
        from .github_copilot_drivers import build_chat_github_copilot, resolve_github_copilot_settings

        settings = github_copilot_settings or resolve_github_copilot_settings({})
        return build_chat_github_copilot(tier_cfg, settings)

    if backend_provider != "foundry":
        return f"{backend_provider}:{deployment}" if ":" not in deployment else deployment

    from langchain_openai import ChatOpenAI

    endpoint, api_key = resolve_foundry_connection(
        {"foundry": {"endpoint": foundry_endpoint, "api_key": foundry_api_key}}
    )
    if not endpoint:
        raise ValueError("Deep Agents tier uses backend_provider='foundry' but [foundry].endpoint is empty.")

    protocol = str(tier_cfg.get("protocol") or "chat_completions").lower()
    kwargs: dict[str, Any] = {
        "model": deployment,
        "base_url": f"{endpoint.rstrip('/')}/openai/v1",
        "api_key": api_key or _get_foundry_token_provider(),
        "use_responses_api": protocol == "responses",
    }
    if tier_cfg.get("reasoning_effort"):
        kwargs["reasoning_effort"] = str(tier_cfg["reasoning_effort"])
    return ChatOpenAI(**kwargs)


def _json_type_to_py(jtype: str) -> type:
    return {"integer": int, "boolean": bool, "number": float}.get(jtype, str)


def _extract_tokens_from_response(resp: Any) -> tuple[int, int]:
    """`(input, output)` tokens. The two always add up to the reported total."""
    total = output = 0
    msgs = getattr(resp, "result", None)
    if not isinstance(msgs, list):
        msgs = [resp]
    for m in msgs:
        um = getattr(m, "usage_metadata", None)
        if isinstance(um, dict) and um:
            out = int(um.get("output_tokens") or 0)
            total += int(um.get("total_tokens") or (int(um.get("input_tokens") or 0) + out))
            output += out
            continue
        rm = getattr(m, "response_metadata", None)
        if isinstance(rm, dict):
            tu = rm.get("token_usage") or rm.get("usage")
            if isinstance(tu, dict):
                out = int(tu.get("completion_tokens") or tu.get("output_tokens") or 0)
                total += int(tu.get("total_tokens") or (int(tu.get("prompt_tokens") or tu.get("input_tokens") or 0) + out))
                output += out
    return max(0, total - output), output


try:
    from deepagents.backends.protocol import (
        EditResult as _DaEditResult,
        ExecuteResponse as _DaExecuteResponse,
        FileDownloadResponse as _DaFileDownloadResponse,
        FileUploadResponse as _DaFileUploadResponse,
        GlobResult as _DaGlobResult,
        GrepResult as _DaGrepResult,
        LsResult as _DaLsResult,
        ReadResult as _DaReadResult,
        SandboxBackendProtocol as _DaSandboxBackendBase,
        WriteResult as _DaWriteResult,
    )
except ImportError:
    from dataclasses import dataclass as _dataclass

    class _DaSandboxBackendBase:  # type: ignore[no-redef]
        pass

    @_dataclass
    class _DaExecuteResponse:  # type: ignore[no-redef]
        output: str
        exit_code: int | None = None
        truncated: bool = False

    @_dataclass
    class _DaWriteResult:  # type: ignore[no-redef]
        error: str | None = None
        path: str | None = None

    @_dataclass
    class _DaEditResult:  # type: ignore[no-redef]
        error: str | None = None
        path: str | None = None
        occurrences: int | None = None

    @_dataclass
    class _DaLsResult:  # type: ignore[no-redef]
        error: str | None = None
        entries: list[dict[str, Any]] | None = None

    @_dataclass
    class _DaReadResult:  # type: ignore[no-redef]
        error: str | None = None
        file_data: dict[str, Any] | None = None
        total_lines: int | None = None
        start_line: int | None = None
        end_line: int | None = None
        next_offset: int | None = None
        no_lines_requested: bool = False

    @_dataclass
    class _DaGrepResult:  # type: ignore[no-redef]
        error: str | None = None
        matches: list[dict[str, Any]] | None = None
        truncated: bool = False

    @_dataclass
    class _DaGlobResult:  # type: ignore[no-redef]
        error: str | None = None
        matches: list[dict[str, Any]] | None = None
        truncated: bool = False

    @_dataclass
    class _DaFileUploadResponse:  # type: ignore[no-redef]
        path: str
        error: str | None = None

    @_dataclass
    class _DaFileDownloadResponse:  # type: ignore[no-redef]
        path: str
        content: bytes | None = None
        error: str | None = None


def _normalize_deepagents_rel_path(path: str | None) -> str:
    raw = (path or ".").strip().replace("\\", "/")
    if raw in ("", "/", "."):
        return "."
    while raw.startswith("/"):
        raw = raw[1:]
    return raw or "."


def _to_virtual_path(rel: str, is_dir: bool = False) -> str:
    clean = rel.strip().replace("\\", "/").lstrip("/")
    v = "/" + clean if clean and clean != "." else "/"
    if is_dir and not v.endswith("/"):
        v += "/"
    return v


def _classify_file_error(exc: Exception) -> str:
    if isinstance(exc, FileNotFoundError):
        return "file_not_found"
    if isinstance(exc, IsADirectoryError):
        return "is_directory"
    if isinstance(exc, PermissionError):
        return "permission_denied"
    if isinstance(exc, ValueError):
        return "invalid_path"
    return str(exc)


class AutoOrgSandboxBackend(_DaSandboxBackendBase):
    """Adapter exposing any AutoOrg `AgentSandbox` as a LangChain DeepAgents `SandboxBackendProtocol`."""

    def __init__(self, sandbox: Any) -> None:
        self._sandbox = sandbox
        self._id = str(getattr(sandbox, "sandbox_id", "aorg-sandbox"))

    @property
    def id(self) -> str:
        return self._id

    def ls(self, path: str = "/") -> _DaLsResult:
        rel = _normalize_deepagents_rel_path(path)
        try:
            entries = self._sandbox.list_files(rel)
            return _DaLsResult(
                entries=[
                    {
                        "path": _to_virtual_path(e.path, e.is_directory),
                        "is_dir": e.is_directory,
                        "size": e.size_bytes,
                        "modified_at": e.modified_utc,
                    }
                    for e in entries
                ]
            )
        except Exception as exc:
            return _DaLsResult(error=str(exc), entries=None)

    def ls_info(self, path: str = ".") -> list[dict[str, Any]]:
        res = self.ls(path)
        return list(res.entries or [])

    def read(self, file_path: str, offset: int = 0, limit: int = 2000) -> _DaReadResult:
        rel = _normalize_deepagents_rel_path(file_path)
        try:
            text = self._sandbox.read_file_text(rel)
        except Exception as exc:
            return _DaReadResult(error=str(exc))
        if limit <= 0:
            return _DaReadResult(
                file_data={"content": "", "encoding": "utf-8"},
                no_lines_requested=True,
            )
        lines = text.splitlines()
        total = len(lines)
        start = max(0, int(offset))
        end = min(total, start + int(limit))
        sliced = lines[start:end]
        next_off = end if end < total else None
        return _DaReadResult(
            file_data={"content": "\n".join(sliced), "encoding": "utf-8"},
            total_lines=total,
            start_line=start + 1 if sliced else 0,
            end_line=end if sliced else 0,
            next_offset=next_off,
        )

    def write(self, file_path: str, content: str) -> _DaWriteResult:
        rel = _normalize_deepagents_rel_path(file_path)
        try:
            self._sandbox.write_file_text(rel, content)
            return _DaWriteResult(path=_to_virtual_path(rel), error=None)
        except Exception as exc:
            return _DaWriteResult(path=_to_virtual_path(rel), error=str(exc))

    def edit(self, file_path: str, old_string: str, new_string: str, replace_all: bool = False) -> _DaEditResult:
        rel = _normalize_deepagents_rel_path(file_path)
        vpath = _to_virtual_path(rel)
        try:
            if replace_all:
                text = self._sandbox.read_file_text(rel)
                count = text.count(old_string)
                if count == 0:
                    return _DaEditResult(path=vpath, occurrences=0, error="old_string not found")
                self._sandbox.write_file_text(rel, text.replace(old_string, new_string))
                return _DaEditResult(path=vpath, occurrences=count, error=None)
            ok = self._sandbox.edit_file(rel, old_string, new_string)
            return _DaEditResult(
                path=vpath,
                occurrences=1 if ok else 0,
                error=None if ok else "old_string not found",
            )
        except Exception as exc:
            return _DaEditResult(path=vpath, occurrences=0, error=str(exc))

    def grep(
        self,
        pattern: str,
        path: str | None = None,
        glob: str | None = None,
        *,
        max_count: int | None = None,
        ignore_case: bool = False,
    ) -> _DaGrepResult:
        import re

        flags = re.IGNORECASE if ignore_case else 0
        try:
            rx = re.compile(pattern, flags)
        except re.error as exc:
            return _DaGrepResult(error=f"Invalid regex pattern: {exc}")

        matches: list[dict[str, Any]] = []
        truncated = False
        root = _normalize_deepagents_rel_path(path)

        def _walk(rel: str) -> None:
            nonlocal truncated
            for e in self._sandbox.list_files(rel):
                if truncated:
                    return
                if e.is_directory:
                    _walk(e.path)
                    continue
                if glob and not Path(e.path).match(glob):
                    continue
                try:
                    content = self._sandbox.read_file_text(e.path, max_bytes=512 * 1024)
                except Exception:
                    continue
                for idx, line in enumerate(content.splitlines(), 1):
                    if rx.search(line):
                        matches.append({"path": _to_virtual_path(e.path), "line": idx, "text": line})
                        if max_count is not None and len(matches) >= max_count:
                            truncated = True
                            return

        try:
            _walk(root)
        except Exception as exc:
            return _DaGrepResult(error=str(exc))
        return _DaGrepResult(matches=matches, truncated=truncated)

    def grep_raw(self, pattern: str, path: str | None = None, glob: str | None = None) -> list[dict[str, Any]]:
        res = self.grep(pattern, path=path, glob=glob)
        return list(res.matches or [])

    def glob(self, pattern: str, path: str | None = None) -> _DaGlobResult:
        out: list[dict[str, Any]] = []
        root = _normalize_deepagents_rel_path(path)

        def _walk(rel: str) -> None:
            for e in self._sandbox.list_files(rel):
                if e.is_directory:
                    _walk(e.path)
                elif Path(e.path).match(pattern):
                    out.append(
                        {
                            "path": _to_virtual_path(e.path),
                            "is_dir": False,
                            "size": e.size_bytes,
                            "modified_at": e.modified_utc,
                        }
                    )

        try:
            _walk(root)
        except Exception as exc:
            return _DaGlobResult(error=str(exc))
        return _DaGlobResult(matches=out)

    def glob_info(self, pattern: str, path: str = ".") -> list[dict[str, Any]]:
        res = self.glob(pattern, path=path)
        return list(res.matches or [])

    def execute(self, command: str, *, timeout: int | None = None) -> _DaExecuteResponse:
        res = self._sandbox.exec(command, timeout_sec=timeout or 60)
        combined = res.stdout + (("\n" + res.stderr) if res.stderr else "")
        return _DaExecuteResponse(output=combined, exit_code=res.exit_code, truncated=False)

    def upload_files(self, files: list[tuple[str, bytes]]) -> list[_DaFileUploadResponse]:
        out: list[_DaFileUploadResponse] = []
        for path, data in files:
            rel = _normalize_deepagents_rel_path(path)
            try:
                self._sandbox.write_file_bytes(rel, data)
                out.append(_DaFileUploadResponse(path=path, error=None))
            except Exception as exc:
                out.append(_DaFileUploadResponse(path=path, error=_classify_file_error(exc)))
        return out

    def download_files(self, paths: list[str]) -> list[_DaFileDownloadResponse]:
        out: list[_DaFileDownloadResponse] = []
        for path in paths:
            rel = _normalize_deepagents_rel_path(path)
            try:
                out.append(_DaFileDownloadResponse(path=path, content=self._sandbox.read_file_bytes(rel), error=None))
            except Exception as exc:
                out.append(_DaFileDownloadResponse(path=path, content=None, error=_classify_file_error(exc)))
        return out


def build_capability_jailed_deep_agent(
    *,
    agent_name: str,
    model: Any,
    instructions: str,
    tool_schemas: list[dict[str, Any]],
    tool_handlers: dict[str, Callable[[dict[str, Any]], str]],
    max_turns: int,
    max_tokens: int,
    allow_builtin_tools: list[str] | None = None,
    compaction_policy: dict[str, Any] | None = None,
    summarizer_model: Any = None,
    on_tool_error: Callable[[str, Exception], None] | None = None,
    on_usage: Callable[[int, int], None] | None = None,
    on_tool_call: Callable[[str], None] | None = None,
    sandbox: Any = None,
) -> tuple[Any, dict[str, Any]]:
    """
    Constructs a compiled LangGraph Deep Agent strictly jailed to `.aorg` capabilities:
      - Only `.aorg`-bound `StructuredTool`s (+ explicit `allow_builtin_tools`, default `["write_todos"]`)
        are exposed to the model and permitted by `wrap_tool_call`.
      - Ambient filesystem tools are denied via `FilesystemPermission(..., mode="deny")` unless explicitly opted in.
      - Uses an ephemeral in-memory `StateBackend` (zero host disk/shell access).
      - Hard-enforces `max_turns` and `max_tokens` inside `wrap_model_call`.
    """
    from .agent_runner import _RECOVERABLE_TOOL_ERRORS

    (
        create_deep_agent,
        FilesystemPermission,
        StateBackend,
        AgentMiddleware,
        ToolMessage,
        StructuredTool,
        _GraphRecursionError,
        Field,
        create_model,
    ) = _import_deepagents()

    # 1. Wrap each .aorg tool schema/handler as a strongly-typed LangChain StructuredTool
    lc_tools = []
    allowed_names: set[str] = set()
    for schema in tool_schemas:
        tname = schema["name"]
        allowed_names.add(tname)
        params_spec = schema.get("parameters", {})
        props = params_spec.get("properties", {})
        required_set = set(params_spec.get("required") or [])
        has_required_key = "required" in params_spec
        fields: dict[str, Any] = {}
        for pname, pspec in props.items():
            py_t = _json_type_to_py(str(pspec.get("type", "string")))
            desc = str(pspec.get("description", pname))
            is_required = (pname in required_set) if has_required_key else True
            if is_required:
                fields[pname] = (py_t, Field(description=desc))
            else:
                fields[pname] = (Optional[py_t], Field(default=None, description=desc))
        safe_model_name = "".join(c if c.isalnum() else "_" for c in tname) + "_Args"
        args_model = create_model(safe_model_name, **fields)
        handler = tool_handlers[tname]

        def _make_fn(_h=handler, _name=tname):
            def _call(**kwargs: Any) -> str:
                try:
                    out = str(_h(kwargs))
                    max_chars = (compaction_policy or {}).get("max_tool_result_chars")
                    if isinstance(max_chars, int) and max_chars > 0:
                        from autoorg_core.compaction import truncate_tool_result
                        out = truncate_tool_result(out, max_chars)
                    return out
                except _RECOVERABLE_TOOL_ERRORS as exc:
                    # Same contract as the standard tool loop: the model sees the error and can retry.
                    if on_tool_error is not None:
                        on_tool_error(_name, exc)
                    return f"ERROR: tool call '{_name}' failed: {exc}"
            return _call

        lc_tools.append(
            StructuredTool.from_function(
                func=_make_fn(),
                name=tname,
                description=schema.get("description", tname),
                args_schema=args_model,
            )
        )

    builtin_allow = set(allow_builtin_tools) if allow_builtin_tools is not None else {"write_todos"}
    if sandbox is not None:
        builtin_allow.update({"ls", "read_file", "write_file", "edit_file", "glob", "grep", "execute"})
    allowed_names.update(builtin_allow)

    counters: dict[str, Any] = {"turns_used": 0, "tokens_used": 0, "allowed_tools": sorted(allowed_names)}

    class _AutoOrgDeepAgentGuard(AgentMiddleware):
        def wrap_model_call(self, request: Any, handler: Callable[[Any], Any]) -> Any:
            if counters["turns_used"] >= max_turns:
                raise DeepAgentBudgetExceeded(f"exceeded hard max_turns={max_turns}")
            if counters["tokens_used"] >= max_tokens:
                raise DeepAgentBudgetExceeded(
                    f"exceeded hard token budget={max_tokens} (used={counters['tokens_used']})"
                )

            # Filter tools presented to the model to strictly `.aorg`-allowed capabilities!
            filtered = []
            for t in request.tools:
                name = t.get("name") if isinstance(t, dict) else getattr(t, "name", None)
                if name in allowed_names:
                    filtered.append(t)

            counters["turns_used"] += 1
            next_turn = counters["turns_used"]
            is_final_turn = max_turns >= 2 and next_turn == max_turns
            is_wrap_up = (not is_final_turn) and (
                (max_turns >= 3 and next_turn == max_turns - 1)
                or (max_tokens > 0 and counters["tokens_used"] >= int(max_tokens * 0.80))
            )

            def _with_system_notice(msgs: list[Any], notice: str) -> list[Any]:
                from langchain_core.messages import SystemMessage
                out = list(msgs)
                if out and isinstance(out[0], SystemMessage) and isinstance(out[0].content, str):
                    out[0] = SystemMessage(content=f"{out[0].content}\n\n{notice}" if out[0].content else notice)
                else:
                    out.insert(0, SystemMessage(content=notice))
                return out

            overrides: dict[str, Any] = {"tools": filtered}
            if is_final_turn:
                terminal = [
                    t for t in filtered
                    if str(t.get("name") if isinstance(t, dict) else getattr(t, "name", "")).startswith(("emit_", "escalate_"))
                ]
                if terminal:
                    overrides["tools"] = terminal
                if hasattr(request, "messages") and isinstance(request.messages, list):
                    overrides["messages"] = _with_system_notice(
                        request.messages,
                        "[AutoOrg Harness] Final turn reached. Stop calling exploratory tools and emit your required output message now.",
                    )
            elif is_wrap_up and hasattr(request, "messages") and isinstance(request.messages, list):
                overrides["messages"] = _with_system_notice(
                    request.messages,
                    f"[AutoOrg Harness] Budget notice: {max_turns - next_turn} turn(s) remaining "
                    f"({counters['tokens_used']}/{max_tokens} tokens used). Wrap up exploration and emit your output message soon.",
                )

            resp = handler(request.override(**overrides))
            used = _extract_tokens_from_response(resp)
            counters["tokens_used"] += sum(used)
            if on_usage is not None:
                on_usage(*used)
            if counters["tokens_used"] > max_tokens:
                raise DeepAgentBudgetExceeded(
                    f"exceeded hard token budget={max_tokens} (used={counters['tokens_used']})"
                )
            return resp

        def wrap_tool_call(self, request: Any, handler: Callable[[Any], Any]) -> Any:
            tc = request.tool_call
            tname = tc.get("name") if isinstance(tc, dict) else getattr(tc, "name", "")
            if tname not in allowed_names:
                tc_id = tc.get("id", "") if isinstance(tc, dict) else getattr(tc, "id", "")
                return ToolMessage(
                    content=f"Denied by AutoOrg capability jail: tool '{tname}' is not permitted for agent '{agent_name}'.",
                    tool_call_id=tc_id,
                    name=tname,
                )
            if on_tool_call is not None:
                on_tool_call(tname)
            return handler(request)

    fs_tools = {"ls", "read_file", "write_file", "edit_file", "glob", "grep"}
    permissions = None if (sandbox is not None or (builtin_allow & fs_tools)) else [
        FilesystemPermission(operations=["read", "write"], paths=["/**"], mode="deny")
    ]
    backend = AutoOrgSandboxBackend(sandbox) if sandbox is not None else StateBackend()
    middlewares: list[Any] = [_AutoOrgDeepAgentGuard()]
    if compaction_policy and compaction_policy.get("strategy") == "summarize":
        from deepagents.middleware.summarization import SummarizationMiddleware

        middlewares.insert(
            0,
            SummarizationMiddleware(
                model=summarizer_model if summarizer_model is not None else model,
                backend=backend,
                trigger=("tokens", int(compaction_policy["trigger_tokens"])),
                keep=("messages", max(2, int(compaction_policy["keep_last_turns"]) * 2)),
            ),
        )

    graph = create_deep_agent(
        model=model,
        tools=lc_tools,
        system_prompt=instructions,
        middleware=middlewares,
        backend=backend,
        permissions=permissions,
        name=agent_name,
    )
    return graph, counters


def _to_deepagents_user_content(content: str | list[dict[str, Any]]) -> str | list[dict[str, Any]]:
    """Normalizes agent_runner multimodal blocks into LangChain-compatible message content."""
    if isinstance(content, str):
        return content
    import base64

    blocks: list[dict[str, Any]] = []
    for item in content:
        if not isinstance(item, dict):
            continue
        itype = item.get("type")
        if itype in ("text", "input_text") and item.get("text"):
            blocks.append({"type": "text", "text": str(item["text"])})
        elif itype == "file_bytes" and isinstance(item.get("bytes"), (bytes, bytearray)):
            mt = str(item.get("media_type") or "application/octet-stream")
            b64 = base64.b64encode(bytes(item["bytes"])).decode("ascii")
            data_uri = f"data:{mt};base64,{b64}"
            if mt.startswith("image/"):
                blocks.append({"type": "image_url", "image_url": {"url": data_uri}})
            else:
                blocks.append({"type": "file", "file": {"filename": str(item.get("filename") or "file"), "file_data": data_uri}})
        elif itype == "input_image" and item.get("image_url"):
            blocks.append({"type": "image_url", "image_url": {"url": str(item["image_url"])}})
        elif itype == "input_file" and item.get("file_data"):
            blocks.append({"type": "file", "file": {"filename": str(item.get("filename") or "file"), "file_data": str(item["file_data"])}})
        else:
            blocks.append(item)
    return blocks or ""


def run_deep_agent(
    *,
    agent_name: str,
    tier_cfg: dict[str, Any],
    foundry_endpoint: str,
    bedrock_settings: Any = None,
    openrouter_settings: Any = None,
    vertex_settings: Any = None,
    github_copilot_settings: Any = None,
    foundry_api_key: str | None = None,
    instructions: str,
    prior_history: list[dict[str, Any]],
    user_prompt: str | list[dict[str, Any]],
    tool_schemas: list[dict[str, Any]],
    tool_handlers: dict[str, Callable[[dict[str, Any]], str]],
    max_turns: int,
    max_tokens: int,
    model_override: Any = None,
    compaction_policy: dict[str, Any] | None = None,
    summarizer_tier_cfg: dict[str, Any] | None = None,
    on_tool_error: Callable[[str, Exception], None] | None = None,
    on_usage: Callable[[int, int], None] | None = None,
    on_tool_call: Callable[[str], None] | None = None,
    sandbox: Any = None,
) -> tuple[bool, str, int, str]:
    """
    Runs a capability-jailed LangGraph Deep Agent for one `.aorg` activation.
    Returns `(escalated, escalation_reason, turns_used, last_assistant_text)`.
    """
    model = (
        model_override
        if model_override is not None
        else build_deepagents_model(
            tier_cfg, foundry_endpoint, bedrock_settings, openrouter_settings, vertex_settings,
            github_copilot_settings, foundry_api_key=foundry_api_key,
        )
    )
    sum_model = (
        build_deepagents_model(
            summarizer_tier_cfg, foundry_endpoint, bedrock_settings, openrouter_settings, vertex_settings,
            github_copilot_settings, foundry_api_key=foundry_api_key,
        )
        if (summarizer_tier_cfg is not None and model_override is None)
        else None
    )
    allow_builtin = tier_cfg.get("allow_builtin_tools")
    graph, counters = build_capability_jailed_deep_agent(
        agent_name=agent_name,
        model=model,
        instructions=instructions,
        tool_schemas=tool_schemas,
        tool_handlers=tool_handlers,
        max_turns=max_turns,
        max_tokens=max_tokens,
        allow_builtin_tools=list(allow_builtin) if allow_builtin is not None else None,
        compaction_policy=compaction_policy,
        summarizer_model=sum_model,
        on_tool_error=on_tool_error,
        on_usage=on_usage,
        on_tool_call=on_tool_call,
        sandbox=sandbox,
    )

    msgs = [
        {"role": m["role"], "content": str(m.get("content", ""))}
        for m in prior_history
        if m.get("role") in ("user", "assistant")
    ]
    msgs.append({"role": "user", "content": _to_deepagents_user_content(user_prompt)})
    input_len = len(msgs)

    _, _, _, _, _, _, GraphRecursionError, _, _ = _import_deepagents()

    try:
        out = graph.invoke(
            {"messages": msgs},
            config={"recursion_limit": max(12, max_turns * 4 + 4)},
        )
    except DeepAgentBudgetExceeded as exc:
        return True, str(exc), counters["turns_used"], ""
    except GraphRecursionError:
        return True, f"exceeded recursion/turn limit (max_turns={max_turns})", counters["turns_used"], ""

    last_text = ""
    out_msgs = out.get("messages", []) if isinstance(out, dict) else []
    # Inspect ONLY current-turn messages so old assistant replies from prior_history are never duplicated!
    for m in reversed(out_msgs[input_len:]):
        mtype = getattr(m, "type", None) or (m.get("role") if isinstance(m, dict) else None)
        if mtype in ("ai", "assistant"):
            content = getattr(m, "content", None) if not isinstance(m, dict) else m.get("content")
            if isinstance(content, str) and content.strip():
                last_text = content
                break
            if isinstance(content, list):
                parts = [
                    p.get("text", "")
                    for p in content
                    if isinstance(p, dict) and p.get("type") == "text" and p.get("text")
                ]
                if parts:
                    last_text = "\n".join(parts)
                    break

    return False, "", counters["turns_used"], last_text
