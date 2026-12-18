"""
Declarative LangChain Deep Agents harness driver (`provider = "deepagents"` in `[models.tiers.*]`).
Mirrors MAF's `CopilotSdkAgentHost`: zero `.aorg` changes required, strict `.aorg` capability jailing,
isolated in-memory `StateBackend`, pinned `.aorg` `SKILL.md` injection, and hard `max_turns`/`max_tokens` ceilings.
"""
from __future__ import annotations

import threading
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


def _extract_tokens_from_response(resp: Any) -> int:
    total = 0
    msgs = getattr(resp, "result", None)
    if not isinstance(msgs, list):
        msgs = [resp]
    for m in msgs:
        um = getattr(m, "usage_metadata", None)
        if isinstance(um, dict) and um:
            total += int(um.get("total_tokens") or (int(um.get("input_tokens") or 0) + int(um.get("output_tokens") or 0)))
            continue
        rm = getattr(m, "response_metadata", None)
        if isinstance(rm, dict):
            tu = rm.get("token_usage") or rm.get("usage")
            if isinstance(tu, dict):
                total += int(
                    tu.get("total_tokens")
                    or (int(tu.get("prompt_tokens") or tu.get("input_tokens") or 0)
                        + int(tu.get("completion_tokens") or tu.get("output_tokens") or 0))
                )
    return total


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
                    return str(_h(kwargs))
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
            resp = handler(request.override(tools=filtered))
            counters["tokens_used"] += _extract_tokens_from_response(resp)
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
            return handler(request)

    fs_tools = {"ls", "read_file", "write_file", "edit_file", "glob", "grep"}
    permissions = None if (builtin_allow & fs_tools) else [
        FilesystemPermission(operations=["read", "write"], paths=["/**"], mode="deny")
    ]
    backend = StateBackend()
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
