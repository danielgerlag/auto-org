"""Which model failures are worth retrying, and how the rest escalate (.NET `OrgFabricEngine`)."""
from __future__ import annotations

from collections.abc import Callable, Iterator
import random
import time
from typing import Any, TypeVar

import openai

from .bedrock_drivers import BedrockConverseError, _error_from_exception
from .model_drivers import RetryPolicy

_T = TypeVar("_T")
_RATE_LIMIT_STATUS = {429, 503}
_MAX_RETRY_DELAY_SEC = 60.0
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
        bedrock = _bedrock_error(error)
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


def is_transient_bedrock_error(exc: BaseException) -> bool:
    return any(bedrock is not None and bedrock.is_transient for bedrock in map(_bedrock_error, _causes(exc)))


def call_with_retry(call: Callable[[], _T], policy: RetryPolicy, on_retry: Callable[[str, float, int], None]) -> _T:
    """Repeats a model call that failed for a reason `policy` covers, waiting `Retry-After` or 2, 4, 8... seconds.

    `on_retry` gets the cause, the delay in seconds and the number of the retry."""
    attempt = 0
    while True:
        try:
            return call()
        except Exception as exc:
            attempt += 1
            cause = _retry_cause(exc, policy)
            if cause is None or attempt > policy.max_retries:
                raise
            delay = max(0.5, _retry_after_sec(exc) or 2.0 ** min(attempt, 6))
            if policy.wait is None:
                delay += random.uniform(0.0, 0.5)
            delay = min(_MAX_RETRY_DELAY_SEC, delay)
            on_retry(cause, delay, attempt)
        (policy.wait or time.sleep)(delay)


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


def _retry_cause(exc: BaseException, policy: RetryPolicy) -> str | None:
    for error in _causes(exc):
        bedrock = _bedrock_error(error)
        status = _http_status(bedrock or error)
        if bedrock is not None and bedrock.is_transient:
            return f"HTTP {status}" if status else bedrock.code
        if status in _RATE_LIMIT_STATUS or (policy.all_transient and status in _TRANSIENT_STATUS and status >= 500):
            return f"HTTP {status}"
    return type(exc).__name__ if policy.all_transient and is_transient_model_failure(exc) else None


def _retry_after_sec(exc: BaseException) -> float | None:
    for error in _causes(exc):
        response = getattr(error, "response", None)
        if isinstance(response, dict):
            headers = (response.get("ResponseMetadata") or {}).get("HTTPHeaders")
        else:
            headers = getattr(response, "headers", None)
        for name, scale in (("retry-after-ms", 0.001), ("retry-after", 1.0)):
            try:
                seconds = float((headers or {}).get(name) or 0) * scale
            except (TypeError, ValueError):
                continue
            if seconds > 0:
                return seconds
    return None


def _bedrock_error(error: BaseException) -> BedrockConverseError | None:
    return error if isinstance(error, BedrockConverseError) else _error_from_exception(error)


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
