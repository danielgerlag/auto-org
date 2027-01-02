"""When a failed outbox delivery is tried again, and when it needs a person. `[delivery] failure_*`, the same as .NET
`OutboxRetryPolicy`."""
from __future__ import annotations

from collections.abc import Iterable, Iterator
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from enum import Enum
import hashlib
import random
import subprocess
from typing import Any, NamedTuple

_FIRST_WARNING = 5
_WARNING_INTERVAL = 12
_MAX_ERROR_LENGTH = 1024

FAILURE_FIELDS = ("attempts", "limited_attempts", "last_error", "first_failed_at_utc", "next_attempt_at_utc",
                  "failed_effect", "never_sent")


class FailureKind(Enum):
    TEMPORARY = "temporary"
    """The cause may pass by itself, so the delivery is repeated for the whole window."""
    LIMITED = "limited"
    """Unknown, or too costly to repeat for long. At most `max_attempts` of these."""
    PERMANENT = "permanent"
    """A retry can't succeed."""


class TemporaryFailure(Exception):
    """Raise this, or an exception that also derives from it, when the same call can succeed later."""


class PeerRejectedError(RuntimeError):
    """Another replica refused a forwarded message. Its status describes that request, not the call that failed there."""


class OutboxRetryWindowError(RuntimeError):
    """A batch wasn't delivered again, because its tool may have forgotten the idempotency key."""

    def __init__(self, first_failed_at_utc: str, last_error: str | None) -> None:
        super().__init__(
            f"Not sent again: it first failed at {first_failed_at_utc}, so the receiver may have forgotten its idempotency key. "
            f"Check whether it took effect before you requeue it. Last error: {last_error}")


class BatchChange(Enum):
    """What an operator's request did to a failed batch."""
    DONE = "done"
    NOT_FOUND = "not_found"
    WRONG_STATUS = "wrong_status"
    """It isn't dead, or isn't retrying, as the operation expects."""
    CHANGED = "changed"
    """It isn't in the `batch_version` that the request was made for."""
    NEEDS_CONFIRMATION = "needs_confirmation"
    """The window is over and delivering it could repeat a tool call, so someone has to check first."""
    NO_FAILED_CALL = "no_failed_call"
    DELIVERING = "delivering"
    """A delivery attempt is running, and may still succeed."""


class BatchResult(NamedTuple):
    change: BatchChange
    actor_name: str | None = None
    key: str | None = None


@dataclass(frozen=True)
class BatchFailure:
    """A failed delivery attempt, as its deliverer judged it. Without `next_attempt_at` the batch is parked as dead."""
    error: str
    failed_at: datetime
    next_attempt_at: datetime | None
    limited: bool = False
    effect: int = 0
    """The index of the effect that failed, counting the replays after the effects."""
    not_sent: bool = False


@dataclass(frozen=True)
class OutboxRetryPolicy:
    backoff_min_seconds: float = 1.0
    backoff_max_seconds: float = 300.0
    window_seconds: float = 23 * 3600.0
    """How long after its first failure a delivery may be repeated. Keep it shorter than the tools remember idempotency
    keys: a call repeated after that can take effect twice."""
    max_attempts: int = 8
    """How many LIMITED failures one delivery may have."""
    jitter: bool = True

    @classmethod
    def from_binding(cls, binding: Any) -> "OutboxRetryPolicy":
        return cls(binding.failure_backoff_min_seconds, binding.failure_backoff_max_seconds,
                   binding.failure_window_hours * 3600.0, binding.failure_max_attempts)

    def next_attempt(self, kind: FailureKind, batch: dict[str, Any], now: datetime) -> datetime | None:
        """When to try `batch` again after it failed at `now`. None when it needs a person."""
        limited = int(batch.get("limited_attempts", 0)) + 1
        if kind is FailureKind.PERMANENT or (kind is FailureKind.LIMITED and limited >= self.max_attempts):
            return None
        doubled = self.backoff_min_seconds * 2.0 ** min(int(batch.get("attempts", 0)), 40)
        # The jitter is small, so that the waits still grow. It spreads the retries of everything that one outage stopped.
        attempt = now + timedelta(seconds=min(self.backoff_max_seconds, doubled) * (random.uniform(0.8, 1.0) if self.jitter else 1))
        return attempt if attempt < self.window_end(batch, now) else None

    def window_end(self, batch: dict[str, Any], now: datetime) -> datetime:
        first = batch.get("first_failed_at_utc")
        return (parse_utc(first) if first else now) + timedelta(seconds=self.window_seconds)

    def is_window_over(self, batch: dict[str, Any], now: datetime) -> bool:
        """Whether a tool may have forgotten the idempotency key of the call that first failed then."""
        return bool(batch.get("first_failed_at_utc")) and now >= self.window_end(batch, now)


def warns_after(attempts: int) -> bool:
    """Once early, about 15 seconds in with the default waits, and then about every hour. It depends only on the count, so
    replicas and restarts don't repeat a warning."""
    return is_late(attempts) and (attempts - _FIRST_WARNING) % _WARNING_INTERVAL == 0


def is_late(attempts: int) -> bool:
    """Whether the first warning has been given, so that people should hear about the delay."""
    return attempts >= _FIRST_WARNING


def parse_utc(text: str) -> datetime:
    return datetime.fromisoformat(text.replace("Z", "+00:00"))


def format_utc(time: datetime) -> str:
    return time.astimezone(timezone.utc).isoformat().replace("+00:00", "Z")


# Batches are the plain dicts that the stores keep.

def contains_tool_call(batch: dict[str, Any]) -> bool:
    return any(effect["kind"] == "invoke_tool" for effect in batch["effects"])


def is_due(batch: dict[str, Any], now: datetime) -> bool:
    following = batch.get("next_attempt_at_utc")
    return not batch.get("dead") and (not following or parse_utc(following) <= now)


def is_failed(batch: dict[str, Any], dead: bool) -> bool:
    """Whether the batch is dead, or for False, whether it failed and is tried again by itself."""
    return bool(batch.get("dead")) == dead and (dead or bool(batch.get("first_failed_at_utc")))


def apply_failure(batch: dict[str, Any], failure: BatchFailure) -> None:
    # Match ActorDeliveryBatch.Failed. Replaying an earlier effect after a lost
    # checkpoint cannot change dispatch knowledge about the later failure.
    current = failed_effect(batch)
    if failure.effect >= current:
        fresh = failure.effect > current or not batch.get("first_failed_at_utc")
        if failure.not_sent and (fresh or batch.get("never_sent")):
            batch["never_sent"] = True
        else:
            batch.pop("never_sent", None)
    batch["attempts"] = int(batch.get("attempts", 0)) + 1
    if failure.limited:
        batch["limited_attempts"] = int(batch.get("limited_attempts", 0)) + 1
    batch["last_error"] = failure.error[:_MAX_ERROR_LENGTH]
    batch.setdefault("first_failed_at_utc", format_utc(failure.failed_at))
    if failure.effect > failed_effect(batch):
        batch["failed_effect"] = failure.effect
    if failure.next_attempt_at is None:
        batch.pop("next_attempt_at_utc", None)
        batch["dead"] = True
    else:
        batch["next_attempt_at_utc"] = format_utc(failure.next_attempt_at)


def clear_failure(batch: dict[str, Any], keep_first: bool = False) -> None:
    for name in FAILURE_FIELDS:
        if not (keep_first and name in ("first_failed_at_utc", "failed_effect", "never_sent")):
            batch.pop(name, None)


def failed_effect(batch: dict[str, Any]) -> int:
    """The index of the effect that failed, or else of the one to deliver next. The failed one is behind `delivered_through`
    when the progress before it couldn't be stored."""
    return max(int(batch.get("delivered_through") or 0), int(batch.get("failed_effect") or 0))


def batch_version(batch: dict[str, Any]) -> str:
    """Changes when the batch isn't what somebody looked at any more: another of its effects is failing now, it was given up, or
    its retry window started again. Another failed attempt doesn't change it while it is still retried. A dead batch's version
    includes its last failure, so one that was sent again and died in another way is different."""
    first = batch.get("first_failed_at_utc")
    since = (parse_utc(first) - datetime.fromtimestamp(0, timezone.utc)) // timedelta(milliseconds=1) if first else ""
    error = hashlib.sha256(str(batch.get("last_error") or "").encode()).hexdigest()[:16]
    status = f"dead.{batch.get('attempts', 0)}.{error}" if batch.get("dead") else "retrying"
    return f"{failed_effect(batch)}.{since}.{status}"


def advance(batch: dict[str, Any], delivered_through: int) -> None:
    """Stores progress. Once every effect that failed got through, the next one starts without any failures. Until then they
    stay: a call that was already tried must not look new."""
    if delivered_through > failed_effect(batch):
        clear_failure(batch)
    batch["delivered_through"] = delivered_through


def recoverable(pending: Iterable[dict[str, Any]], created_before: datetime, now: datetime) -> list[dict[str, Any]]:
    """Which of an actor's batches recovery should try now: old enough, due, and not behind a tool batch that is dead or
    waits for its next attempt. Those couldn't be delivered, so claiming them would only cost store calls."""
    result, tools_blocked = [], False
    for batch in pending:
        is_tool, due = contains_tool_call(batch), is_due(batch, now)
        if due and parse_utc(batch["created_at_utc"]) <= created_before and not (is_tool and tools_blocked):
            result.append(batch)
        tools_blocked = tools_blocked or (is_tool and not due)
    return result


# Sorting failures

# Matched by name so that an optional SDK need not be installed.
_TEMPORARY_TYPES = {
    "http.client.IncompleteRead", "http.client.BadStatusLine", "httpx.TransportError", "httpx2.TransportError", "openai.APIConnectionError",
    "botocore.exceptions.ConnectionError", "botocore.exceptions.HTTPClientError",
    "psycopg.OperationalError", "psycopg.errors.SerializationFailure", "psycopg.errors.DeadlockDetected",
    "azure.core.exceptions.ServiceRequestError", "azure.core.exceptions.ServiceResponseError",
}
_STORAGE_ERROR = "azure.core.exceptions.AzureError"
# 410 and 449 are Cosmos's own: a partition moved, or a write met another one.
_STORAGE_TEMPORARY_STATUS = {408, 410, 429, 449}
_LIMITED_OS_ERRORS = (FileNotFoundError, NotADirectoryError, IsADirectoryError, FileExistsError, PermissionError)


def mark_agent_turn(error: BaseException) -> None:
    """Marks the failure of an agent's turn, which costs model tokens each time it is repeated."""
    error._aorg_agent_turn = True  # type: ignore[attr-defined]


def is_agent_turn(error: BaseException) -> bool:
    return any(getattr(cause, "_aorg_agent_turn", False) for cause in _causes(error))


def kind_of(error: BaseException) -> FailureKind:
    if is_agent_turn(error):
        return FailureKind.LIMITED
    for cause in _causes(error):
        if isinstance(cause, OutboxRetryWindowError):
            return FailureKind.PERMANENT
        if isinstance(cause, TemporaryFailure):
            return FailureKind.TEMPORARY
        if isinstance(cause, PeerRejectedError):
            return FailureKind.LIMITED
        names = {f"{t.__module__}.{t.__qualname__}" for t in type(cause).__mro__}
        # psycopg exports its errors from `psycopg` but defines them in `psycopg.errors`.
        names |= {name.replace("psycopg.errors.", "psycopg.") for name in names}
        if names & _TEMPORARY_TYPES:
            return FailureKind.TEMPORARY
        status = _http_status(cause)
        if _STORAGE_ERROR in names:
            # A 404 or 412 comes from the storage service and doesn't reject the call itself.
            return FailureKind.TEMPORARY if status in _STORAGE_TEMPORARY_STATUS or (status or 0) >= 500 else FailureKind.LIMITED
        if status is not None:
            return kind_of_status(status)
        if isinstance(cause, _LIMITED_OS_ERRORS):
            return FailureKind.LIMITED
        if isinstance(cause, (OSError, TimeoutError, EOFError, subprocess.TimeoutExpired)):
            return FailureKind.TEMPORARY
    return FailureKind.LIMITED


def kind_of_status(status: int) -> FailureKind:
    """A status that a deployment, a credential or a concurrent request can cause (a redirect, 401, 403, 404, 407, 409,
    423) is LIMITED. The other 4xx reject the request as it is written."""
    if status in (408, 425, 429):
        return FailureKind.TEMPORARY
    if status in (401, 403, 404, 407, 409, 423):
        return FailureKind.LIMITED
    if 400 <= status < 500 or status in (501, 505):
        return FailureKind.PERMANENT
    return FailureKind.TEMPORARY if status >= 500 else FailureKind.LIMITED


def _http_status(error: BaseException) -> int | None:
    # `urllib.error.HTTPError` has `code`. `requests` and `httpx` keep the status on `response`.
    for status in (getattr(error, "status_code", None), getattr(getattr(error, "response", None), "status_code", None),
                   getattr(error, "code", None)):
        if isinstance(status, int) and 300 <= status < 600:
            return status
    return None


def _causes(error: BaseException) -> Iterator[BaseException]:
    seen: set[int] = set()
    current: BaseException | None = error
    while current is not None and id(current) not in seen:
        seen.add(id(current))
        yield current
        current = current.__cause__
