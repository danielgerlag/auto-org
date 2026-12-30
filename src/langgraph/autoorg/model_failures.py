"""Which model failures are worth retrying, and how the rest escalate (.NET `OrgFabricEngine`)."""
from __future__ import annotations

from collections.abc import Callable, Iterator
from typing import Any

import openai

from .bedrock_drivers import BedrockConverseError, _error_from_exception

_TRANSIENT_STATUS = {408, 429, 500, 502, 503, 504}
# Matched by name so a provider's optional SDK need not be installed.
_TRANSIENT_TYPES = {
    "httpx.TransportError", "httpx2.TransportError",
    "botocore.exceptions.ConnectionError", "botocore.exceptions.HTTPClientError",
    "psycopg.OperationalError",
}


def is_transient_model_failure(exc: BaseException) -> bool:
    """Throttling, unavailability and lost connections. The same rule as .NET `IsTransientModelFailure`."""
    for error in _causes(exc):
        bedrock = error if isinstance(error, BedrockConverseError) else _error_from_exception(error)
        if bedrock is not None:
            return bedrock.is_transient
        if _http_status(error) in _TRANSIENT_STATUS:
            return True
        if isinstance(error, openai.APIConnectionError):
            return True
        if isinstance(error, OSError) and not isinstance(error, PermissionError):
            return True
        if any(f"{t.__module__}.{t.__name__}" in _TRANSIENT_TYPES for t in type(error).__mro__):
            return True
    return False


def summarize_error(exc: BaseException) -> str:
    message = " ".join(str(exc).split())
    return f"{type(exc).__name__}: {message}" if message else type(exc).__name__


def record_error_escalation(
    record_flight: Callable[..., None], corr_id: str, agent_ir: dict[str, Any], exc: BaseException,
) -> str | None:
    """Records the escalation of a failed agent. Returns its reason, or None when the agent escalates to no role."""
    role = agent_ir.get("escalatesToRole")
    if not role:
        return None
    reason = f"ModelError:{type(exc).__name__}"
    record_flight(corr_id, f"Harness:{agent_ir['name']}", "AGENT_ERROR_ESCALATE",
                  f"Deterministic harness escalation ({reason}) -> {role}")
    return reason


def _causes(exc: BaseException) -> Iterator[Any]:
    seen: set[int] = set()
    current: BaseException | None = exc
    while current is not None and id(current) not in seen:
        seen.add(id(current))
        yield current
        current = current.__cause__


def _http_status(error: Any) -> int | None:
    # OpenAI and Vertex errors, then `httpx.HTTPStatusError`, then Google GenAI errors reached through LangChain.
    for status in (getattr(error, "status_code", None), getattr(getattr(error, "response", None), "status_code", None),
                   getattr(error, "code", None)):
        if isinstance(status, int) and status:
            return status
    return None
