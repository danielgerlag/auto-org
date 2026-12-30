import threading
from types import SimpleNamespace
from typing import Any, NamedTuple


class TokenUsage:
    """Adds up provider-reported tokens from calls that may run in parallel."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self.input_tokens = 0
        self.output_tokens = 0

    def add(self, input_tokens: int, output_tokens: int) -> None:
        with self._lock:
            self.input_tokens += input_tokens
            self.output_tokens += output_tokens

    def add_response(self, response: Any) -> tuple[int, int]:
        split = usage_split(response)
        self.add(*split)
        return split


class JudgeResult(NamedTuple):
    value: dict[str, Any]
    summary: str
    latency_ms: int
    input_tokens: int = 0
    output_tokens: int = 0


def usage_split(response: Any) -> tuple[int, int]:
    """`(input, output)` tokens from an OpenAI-style `usage`. An unsplit total counts as input."""
    usage = getattr(response, "usage", None)
    if usage is None:
        return 0, 0
    inp = int(getattr(usage, "input_tokens", 0) or getattr(usage, "prompt_tokens", 0) or 0)
    out = int(getattr(usage, "output_tokens", 0) or getattr(usage, "completion_tokens", 0) or 0)
    if inp == 0 and out == 0:
        return int(getattr(usage, "total_tokens", 0) or 0), 0
    return inp, out


def usage_response(input_tokens: int, output_tokens: int) -> SimpleNamespace:
    return SimpleNamespace(usage=SimpleNamespace(
        input_tokens=input_tokens, output_tokens=output_tokens,
        prompt_tokens=input_tokens, completion_tokens=output_tokens,
    ))


def clean_setting(value: Any) -> str:
    text = str(value or "").strip()
    if not text or "${" in text:
        return ""
    return text


def tier_maps(bindings: dict[str, Any]) -> tuple[dict[str, Any], dict[str, Any]]:
    tiers = (bindings.get("models") or {}).get("tiers") or {}
    judges = (bindings.get("judges") or {}).get("decision_tiers") or {}
    return (tiers if isinstance(tiers, dict) else {}), (judges if isinstance(judges, dict) else {})
