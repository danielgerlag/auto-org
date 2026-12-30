"""The one path from an agent turn to a model."""
from __future__ import annotations

from collections.abc import Callable
from functools import partial
from typing import Any, TypeVar

from ..model_drivers import ModelDriver
from ..model_failures import call_with_retry
from .activation import AgentActivation

_T = TypeVar("_T")


class ModelCaller:
    """Sends a turn's model calls and summaries through the shared retry, and records each retry."""

    def __init__(self, activation: AgentActivation, record_flight: Callable[..., None]):
        self._activation = activation
        self._record_flight = record_flight

    def call(self, driver: ModelDriver, deployment: str, request: Callable[[], _T]) -> _T:
        return call_with_retry(request, driver.retry, partial(self._record_retry, driver, deployment))

    def _record_retry(self, driver: Any, deployment: str, cause: str, delay: float, attempt: int) -> None:
        self._record_flight(
            self._activation.correlation_id,
            f"Agent:{self._activation.agent_name}({deployment})",
            "MODEL_RATE_LIMIT_RETRY",
            f"{cause} — retrying in {delay:.1f}s (attempt {attempt}/{driver.retry.max_retries})",
        )
