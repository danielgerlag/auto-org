from types import SimpleNamespace
from typing import Any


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
