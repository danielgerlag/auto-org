"""
Declarative thread compaction (`[threads.compaction]` and `[agents.<Name>.compaction]`)
for `autoorg-langgraph` (both standard LangGraph loops and Deep Agents).
Mirrors MAF's `CompactingChatClient` / `IThreadCompactor` with prefix summary caching and safe turn boundaries.
"""
from __future__ import annotations

import hashlib
import json
from typing import Any, Callable

from .bindings import OrgBindingsValidationError

VALID_STRATEGIES = {"none", "sliding_window", "summarize"}

# Cache summaries by (agent_name, sha256(head_transcript)) so intra-turn tool loops never re-summarize the same prefix.
_SUMMARY_CACHE: dict[tuple[str, str], str] = {}


def _parse_compaction_entry(raw: dict[str, Any], section: str) -> dict[str, Any]:
    strategy = str(raw.get("strategy", "none")).strip().lower()
    if strategy not in VALID_STRATEGIES:
        raise OrgBindingsValidationError(
            f"Invalid compaction strategy '{strategy}' in [{section}]. Expected one of {sorted(VALID_STRATEGIES)}."
        )
    trigger_tokens = int(raw.get("trigger_tokens", 60_000))
    if trigger_tokens <= 0:
        raise OrgBindingsValidationError(f"[{section}].trigger_tokens must be > 0 (got {trigger_tokens}).")
    trigger_ratio = float(raw.get("trigger_ratio", 0.80))
    if trigger_ratio <= 0.0 or trigger_ratio > 1.0:
        raise OrgBindingsValidationError(f"[{section}].trigger_ratio must be in (0.0, 1.0] (got {trigger_ratio}).")
    keep_last_turns = int(raw.get("keep_last_turns", 6))
    if keep_last_turns < 1:
        raise OrgBindingsValidationError(f"[{section}].keep_last_turns must be >= 1 (got {keep_last_turns}).")
    return {
        "strategy": strategy,
        "trigger_tokens": trigger_tokens,
        "trigger_ratio": trigger_ratio,
        "keep_last_turns": keep_last_turns,
        "summarizer_tier": raw.get("summarizer_tier"),
    }


def resolve_compaction(bindings: dict[str, Any], agent_name: str) -> dict[str, Any] | None:
    """Resolves per-agent `[agents.<Name>.compaction]` override, falling back to `[threads.compaction]`."""
    agents_cfg = bindings.get("agents") or {}
    if isinstance(agents_cfg, dict):
        ag_entry = agents_cfg.get(agent_name)
        if isinstance(ag_entry, dict) and isinstance(ag_entry.get("compaction"), dict):
            return _parse_compaction_entry(ag_entry["compaction"], f"agents.{agent_name}.compaction")

    threads_cfg = bindings.get("threads") or {}
    if isinstance(threads_cfg, dict) and isinstance(threads_cfg.get("compaction"), dict):
        return _parse_compaction_entry(threads_cfg["compaction"], "threads.compaction")

    return None


def _summarize_content_blocks(content: Any) -> str:
    if isinstance(content, str):
        return content
    if isinstance(content, list):
        parts: list[str] = []
        for item in content:
            if not isinstance(item, dict):
                parts.append(str(item))
                continue
            itype = item.get("type")
            if itype in ("text", "input_text") and item.get("text"):
                parts.append(str(item["text"]))
            elif itype == "file_bytes":
                parts.append(f"[file: {item.get('filename') or 'attachment'} ({item.get('media_type') or 'application/octet-stream'})]")
            elif itype in ("image_url", "input_image"):
                parts.append("[image attachment]")
            elif itype in ("file", "input_file"):
                fname = item.get("filename") or (item.get("file") or {}).get("filename") or "file"
                parts.append(f"[file: {fname}]")
            else:
                parts.append(json.dumps(item, default=str))
        return "\n".join(parts)
    if content is not None:
        return json.dumps(content, default=str)
    return ""


def estimate_messages_tokens(messages: list[dict[str, Any]]) -> int:
    chars = 0
    for m in messages:
        content = m.get("content")
        if isinstance(content, str):
            chars += len(content) + 16
        elif isinstance(content, list):
            # Avoid inflating estimates with raw bytes or base64 data URIs; charge a fixed multimodal overhead per binary block.
            chars += len(_summarize_content_blocks(content)) + 16
            binary_blocks = sum(1 for b in content if isinstance(b, dict) and b.get("type") in ("file_bytes", "image_url", "input_image", "file", "input_file"))
            chars += binary_blocks * 1024
        elif content is not None:
            chars += len(json.dumps(content, default=str)) + 16
        else:
            chars += len(json.dumps(m, default=str))
        if m.get("tool_calls"):
            chars += len(json.dumps(m["tool_calls"], default=str))
    return chars // 4


def _find_safe_cut_index(messages: list[dict[str, Any]], keep_last_turns: int) -> int:
    user_turns = 0
    cut = 0
    for i in range(len(messages) - 1, -1, -1):
        if messages[i].get("role") == "user":
            user_turns += 1
            if user_turns >= keep_last_turns:
                cut = i
                break
    # Never start tail on a tool result or function_call_output (keep its owning assistant call!)
    while cut > 0 and (messages[cut].get("role") == "tool" or messages[cut].get("type") == "function_call_output"):
        cut -= 1
    return cut


def _format_transcript(messages: list[dict[str, Any]]) -> str:
    lines: list[str] = []
    for m in messages:
        role = m.get("role") or m.get("type") or "msg"
        content = _summarize_content_blocks(m.get("content") if m.get("content") is not None else m.get("output"))
        if content:
            lines.append(f"[{role}] {content}")
        if m.get("tool_calls"):
            for tc in m["tool_calls"]:
                fn = tc.get("function", {})
                lines.append(f"  -> tool_call {fn.get('name', '?')}")
        elif m.get("type") == "function_call":
            lines.append(f"  -> tool_call {m.get('name', '?')}")
    return "\n".join(lines)


def compact_messages(
    agent_name: str,
    messages: list[dict[str, Any]],
    policy: dict[str, Any] | None,
    *,
    summarize_fn: Callable[[str, int], str] | None = None,
    custom_compactor: Callable[[str, list[dict[str, Any]], dict[str, Any]], list[dict[str, Any]]] | None = None,
) -> tuple[list[dict[str, Any]], str | None]:
    """
    Applies declarative thread compaction (`none` | `sliding_window` | `summarize`) to conversation messages.
    Returns `(messages_out, detail_str_if_compacted)`.
    """
    if not policy or policy.get("strategy", "none") == "none":
        return messages, None

    est_before = estimate_messages_tokens(messages)
    if est_before < int(policy["trigger_tokens"]):
        return messages, None

    if custom_compactor is not None:
        out = list(custom_compactor(agent_name, list(messages), policy))
        return out, f"custom ({len(messages)} -> {len(out)} msgs, ~{est_before} tok)"

    cut = _find_safe_cut_index(messages, int(policy["keep_last_turns"]))
    if cut <= 0:
        return messages, None

    head = messages[:cut]
    tail = messages[cut:]
    strategy = policy["strategy"]

    if strategy == "summarize" and summarize_fn is not None:
        transcript = _format_transcript(head)
        hkey = (agent_name, hashlib.sha256(transcript.encode("utf-8")).hexdigest())
        summary = _SUMMARY_CACHE.get(hkey)
        if summary is None:
            summary = (summarize_fn(transcript, len(head)) or "").strip() or "(empty summary)"
            _SUMMARY_CACHE[hkey] = summary
        marker = {"role": "user", "content": f"[Compacted Conversation Summary — {len(head)} earlier messages]\n{summary}"}
    else:
        marker = {"role": "user", "content": f"[Sliding-Window Compaction: {len(head)} earlier messages trimmed to stay within context budget.]"}

    compacted = [marker] + tail
    est_after = estimate_messages_tokens(compacted)
    return compacted, f"{strategy} ({len(messages)} -> {len(compacted)} msgs, ~{est_before} -> ~{est_after} tok)"
