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

VALID_STRATEGIES = {"none", "sliding_window", "summarize", "prune_tools"}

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
    max_tool_result_chars: int | None = None
    if raw.get("max_tool_result_chars") is not None:
        max_tool_result_chars = int(raw["max_tool_result_chars"])
        if max_tool_result_chars <= 0:
            raise OrgBindingsValidationError(
                f"[{section}].max_tool_result_chars must be > 0 (got {max_tool_result_chars})."
            )
    return {
        "strategy": strategy,
        "trigger_tokens": trigger_tokens,
        "trigger_ratio": trigger_ratio,
        "keep_last_turns": keep_last_turns,
        "summarizer_tier": raw.get("summarizer_tier"),
        "max_tool_result_chars": max_tool_result_chars,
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


def _find_intra_turn_tool_cut_index(messages: list[dict[str, Any]], keep_last_steps: int) -> int:
    """Fallback for single-turn tool loops: cuts at an assistant/function_call batch boundary after index 0."""
    if len(messages) < 4:
        return 0
    step_starts: list[int] = []
    for i in range(1, len(messages)):
        m = messages[i]
        if m.get("role") == "assistant" and m.get("tool_calls"):
            step_starts.append(i)
        elif m.get("type") == "function_call" and messages[i - 1].get("type") != "function_call":
            step_starts.append(i)
    keep = max(1, keep_last_steps)
    if len(step_starts) <= keep:
        return 0
    cut = step_starts[len(step_starts) - keep]
    return cut if cut > 1 else 0


def _prune_older_tool_results(messages: list[dict[str, Any]], keep_last_steps: int) -> tuple[list[dict[str, Any]], int]:
    cut = _find_intra_turn_tool_cut_index(messages, keep_last_steps)
    if cut <= 0:
        cut = _find_safe_cut_index(messages, keep_last_steps)
    if cut <= 0:
        return messages, 0

    pruned_count = 0
    out: list[dict[str, Any]] = []
    for i, m in enumerate(messages):
        if i < cut and m.get("role") == "tool":
            content = m.get("content")
            if isinstance(content, str) and len(content) > 120:
                out.append({**m, "content": f"[Pruned earlier tool result ({len(content)} chars)]"})
                pruned_count += 1
                continue
        elif i < cut and m.get("type") == "function_call_output":
            output = m.get("output")
            if isinstance(output, str) and len(output) > 120:
                out.append({**m, "output": f"[Pruned earlier tool result ({len(output)} chars)]"})
                pruned_count += 1
                continue
        out.append(m)
    return out, pruned_count


def truncate_tool_result(text: str, max_chars: int) -> str:
    if max_chars <= 0 or len(text) <= max_chars:
        return text
    head_len = max(1, int(max_chars * 0.75))
    tail_len = max(0, max_chars - head_len)
    omitted = len(text) - head_len - tail_len
    if tail_len == 0:
        return f"{text[:head_len]}\n... [truncated {omitted} chars]"
    return f"{text[:head_len]}\n... [truncated {omitted} chars] ...\n{text[-tail_len:]}"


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

    strategy = policy["strategy"]
    keep_last = int(policy["keep_last_turns"])

    if strategy == "prune_tools":
        pruned, pruned_count = _prune_older_tool_results(messages, keep_last)
        if pruned_count <= 0:
            return messages, None
        est_after = estimate_messages_tokens(pruned)
        return pruned, f"prune_tools ({pruned_count} tool result(s) pruned, ~{est_before} -> ~{est_after} tok)"

    cut = _find_safe_cut_index(messages, keep_last)
    intra_turn = False
    if cut <= 0:
        cut = _find_intra_turn_tool_cut_index(messages, keep_last)
        intra_turn = cut > 1
    if cut <= 0:
        return messages, None

    prefix_preserved = messages[:1] if intra_turn else []
    head = messages[1:cut] if intra_turn else messages[:cut]
    tail = messages[cut:]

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

    compacted = prefix_preserved + [marker] + tail
    est_after = estimate_messages_tokens(compacted)
    return compacted, f"{strategy} ({len(messages)} -> {len(compacted)} msgs, ~{est_before} -> ~{est_after} tok)"
