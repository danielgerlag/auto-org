"""Fixtures that several test files use."""
import pytest

from autoorg_core.outbox_retry import OutboxRetryPolicy


@pytest.fixture
def retries_without_waiting(monkeypatch):
    """A failed delivery is due again at once, for tests about what a repeated attempt does rather than when it comes."""
    monkeypatch.setattr(
        OutboxRetryPolicy, "from_binding", classmethod(lambda cls, binding: cls(0.0, 0.0, max_attempts=binding.failure_max_attempts)))
