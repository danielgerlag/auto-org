import pytest

from autoorg_core.bindings import OrgBindingsValidationError, validate_bindings_config
from autoorg_core.compaction import compact_messages, resolve_compaction, truncate_tool_result


def test_prune_tools_bindings_validate_at_global_and_agent_scope():
    bindings = {
        "threads": {
            "compaction": {
                "strategy": "prune_tools",
                "trigger_tokens": 20000,
                "keep_last_turns": 3,
                "max_tool_result_chars": 6000,
            }
        },
        "agents": {
            "Scanner": {
                "compaction": {
                    "strategy": "prune_tools",
                    "keep_last_turns": 2,
                    "max_tool_result_chars": 1200,
                }
            }
        },
    }

    validate_bindings_config(bindings)
    assert resolve_compaction(bindings, "Other")["strategy"] == "prune_tools"
    assert resolve_compaction(bindings, "Scanner")["keep_last_turns"] == 2
    assert resolve_compaction(bindings, "Scanner")["max_tool_result_chars"] == 1200


@pytest.mark.parametrize(
    ("field", "value", "message"),
    [
        ("keep_last_turns", 0, "keep_last_turns must be >= 1"),
        ("max_tool_result_chars", 0, "max_tool_result_chars must be > 0"),
    ],
)
def test_prune_tools_bindings_reject_invalid_retention_limits(field, value, message):
    bindings = {"threads": {"compaction": {"strategy": "prune_tools", field: value}}}

    with pytest.raises(OrgBindingsValidationError, match=message):
        validate_bindings_config(bindings)


def test_prune_tools_keeps_recent_intra_turn_steps_and_prunes_older_results():
    messages = [
        {"role": "user", "content": "Audit this repository"},
        {
            "role": "assistant",
            "tool_calls": [
                {"id": "call-1", "type": "function", "function": {"name": "read_file", "arguments": "{}"}}
            ],
        },
        {"role": "tool", "tool_call_id": "call-1", "content": "old-1-" + "x" * 200},
        {
            "role": "assistant",
            "tool_calls": [
                {"id": "call-2", "type": "function", "function": {"name": "read_file", "arguments": "{}"}}
            ],
        },
        {"role": "tool", "tool_call_id": "call-2", "content": "old-2-" + "y" * 200},
        {
            "role": "assistant",
            "tool_calls": [
                {"id": "call-3", "type": "function", "function": {"name": "read_file", "arguments": "{}"}}
            ],
        },
        {"role": "tool", "tool_call_id": "call-3", "content": "recent-" + "z" * 200},
    ]
    policy = {
        "strategy": "prune_tools",
        "trigger_tokens": 1,
        "keep_last_turns": 1,
        "summarizer_tier": None,
        "max_tool_result_chars": None,
    }

    compacted, detail = compact_messages("Scanner", messages, policy)

    assert detail is not None and "2 tool result(s) pruned" in detail
    assert compacted[2]["content"].startswith("[Pruned earlier tool result")
    assert compacted[4]["content"].startswith("[Pruned earlier tool result")
    assert compacted[6]["content"].startswith("recent-")
    assert messages[2]["content"].startswith("old-1-")


def test_prune_tools_supports_responses_function_call_outputs():
    messages = [
        {"role": "user", "content": "Scan"},
        {"type": "function_call", "call_id": "call-1", "name": "read_file", "arguments": "{}"},
        {"type": "function_call_output", "call_id": "call-1", "output": "old-" + "x" * 200},
        {"type": "function_call", "call_id": "call-2", "name": "read_file", "arguments": "{}"},
        {"type": "function_call_output", "call_id": "call-2", "output": "recent-" + "y" * 200},
    ]
    policy = {
        "strategy": "prune_tools",
        "trigger_tokens": 1,
        "keep_last_turns": 1,
        "summarizer_tier": None,
        "max_tool_result_chars": None,
    }

    compacted, detail = compact_messages("Scanner", messages, policy)

    assert detail is not None and "1 tool result(s) pruned" in detail
    assert compacted[2]["output"].startswith("[Pruned earlier tool result")
    assert compacted[4]["output"].startswith("recent-")


def test_max_tool_result_chars_preserves_head_tail_and_omission_count():
    result = "HEAD-" + ("x" * 190) + "-TAIL"

    truncated = truncate_tool_result(result, 40)

    assert truncated.startswith("HEAD-")
    assert truncated.endswith("-TAIL")
    assert "[truncated 160 chars]" in truncated
