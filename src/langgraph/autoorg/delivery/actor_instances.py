"""The actor instances this process knows, and the bundle version each one runs under."""
from __future__ import annotations

from collections import Counter
from collections.abc import Iterator
from contextlib import contextmanager
from dataclasses import dataclass
import threading
from typing import Any

from autoorg_core.actor_store import ActorStateStore
from autoorg_core.kernel import ActorInstanceState, PythonOrgStepKernel
from autoorg_core.value_types import coerce_state_fields

from ..agents.activation import AgentBinding

_DEFAULT_MAX_MAILBOXES = 4


@dataclass(frozen=True)
class BundleVersion:
    """A loaded bundle with its kernel and agents. A turn keeps the one it started with across a hot swap."""
    bundle: dict[str, Any]
    tunables: dict[str, float]
    kernel: PythonOrgStepKernel
    agents: dict[str, AgentBinding]
    verified_max_mailboxes: int | None

    @classmethod
    def load(cls, bundle: dict[str, Any], tunables: dict[str, float]) -> BundleVersion:
        return cls(bundle, tunables, PythonOrgStepKernel(bundle, tunables or None), AgentBinding.bind_all(bundle, tunables),
                   _find_verified_max_mailboxes(bundle))

    @property
    def ir(self) -> dict[str, Any]:
        return self.bundle["ir"]

    @property
    def org_name(self) -> str:
        return str(self.ir.get("name") or "")

    @property
    def version(self) -> str:
        return str(self.ir.get("version", ""))

    @property
    def actors(self) -> dict[str, dict[str, Any]]:
        return self.kernel.actors


class ActorInstances:
    """Holds each instance's committed state and serializes upgrades with stateful turns."""

    def __init__(self, store: ActorStateStore, initial: BundleVersion):
        self._store = store
        self._current = initial
        self._pinned: dict[tuple[str, str], BundleVersion] = {}
        self.states: dict[str, dict[str, ActorInstanceState]] = {name: {} for name in initial.actors}
        self._admission = threading.Condition()
        self._turns: Counter[int] = Counter()
        self._waiting_upgrades = 0

    @property
    def current(self) -> BundleVersion:
        return self._current

    def version_of(self, actor_name: str, key: str) -> BundleVersion:
        """The version an instance runs under: the one a draining upgrade left it on, or the current one."""
        with self._admission:
            return self._pinned.get((actor_name, key), self._current)

    @contextmanager
    def turn_version(self, actor_name: str, key: str) -> Iterator[BundleVersion]:
        """Keep a stateful turn registered even while it yields its key lock for a pre-commit call."""
        owner = threading.get_ident()
        with self._admission:
            self._admission.wait_for(lambda: not self._waiting_upgrades or owner in self._turns)
            version = self.version_of(actor_name, key)
            stateful = not version.actors[actor_name].get("isStateless")
            if stateful:
                self._turns[owner] += 1
        try:
            yield version
        finally:
            if stateful:
                with self._admission:
                    self._turns[owner] -= 1
                    if not self._turns[owner]:
                        del self._turns[owner]
                    if not self._turns:
                        self._admission.notify_all()

    @contextmanager
    def pause_turns(self) -> Iterator[None]:
        """Drain active turns before migration. Waiting releases the condition so turns can finish."""
        with self._admission:
            if threading.get_ident() in self._turns:
                raise RuntimeError("Cannot upgrade the bundle from inside a stateful actor turn")
            self._waiting_upgrades += 1
            try:
                self._admission.wait_for(lambda: not self._turns)
                yield
            finally:
                self._waiting_upgrades -= 1
                self._admission.notify_all()

    def pin(self, actor_name: str, key: str, version: BundleVersion) -> bool:
        """Keeps an instance on `version`. An earlier pin wins, so repeated upgrades never move it."""
        return self._pinned.setdefault((actor_name, key), version) is version

    def clear_pins(self) -> None:
        self._pinned.clear()

    def activate(self, version: BundleVersion) -> None:
        """Makes `version` current. Call it only inside `pause_turns`."""
        for name in version.actors:
            self.states.setdefault(name, {})
        self._current = version

    def load_committed(self, version: BundleVersion, actor_name: str, key: str) -> ActorInstanceState:
        """Reads the state a turn starts from or rebases onto. Call it under the instance's locks."""
        stored = self._store.load_one(actor_name, key)
        state = stored.state if stored is not None else version.kernel.create_initial_state(actor_name)
        if getattr(self._store, "is_distributed", False):
            if state.actor_version is not None and state.actor_version != version.version:
                raise RuntimeError(f"Cannot run {actor_name} at version {version.version}: persisted version is {state.actor_version}")
            state.actor_version = version.version
        if stored is not None:
            coerce_state_fields(version.actors[actor_name], state.fields)
        return state

    def publish(self, actor_name: str, key: str, state: ActorInstanceState) -> None:
        """Makes a committed state visible to readers."""
        self.states[actor_name][key] = state


def _find_verified_max_mailboxes(bundle: dict[str, Any]) -> int | None:
    """The smallest `max_mailboxes` any claim was verified under, or None when nothing was verified."""
    certificate = (bundle.get("attestation") or {}).get("certificate") or {}
    claims = certificate.get("bounds") or bundle["ir"].get("verifications") or []
    return min((_max_mailboxes(claim) for claim in claims), default=None)


def _max_mailboxes(claim: dict[str, Any]) -> int:
    declared = (claim.get("bounds") or {}).get("MaxMailboxes")
    try:
        bound = int(declared[0]) if isinstance(declared, list) and declared else 0
    except (TypeError, ValueError):
        bound = 0
    return bound if bound > 0 else _DEFAULT_MAX_MAILBOXES
