"""
Deterministic Rendezvous (Highest Random Weight) consistent-hash actor cluster router
for `autoorg-core` / `autoorg-langgraph`.

Uses the exact same SHA-256 scoring function as `.NET` `AutoOrg.Runtime.Foundry.OrgClusterRouter`,
discovering live peer pods via Kubernetes Headless Service DNS (or static peer lists) and
forwarding actor envelopes over HTTP to each `(actor_name, entity_key)`'s authoritative owner pod.
"""
from __future__ import annotations

from dataclasses import dataclass
import hashlib
import json
import math
import socket
import threading
import time
from typing import Any, Callable
from urllib.error import HTTPError, URLError
from urllib.request import Request

from .ingress_admission import KEY_SATURATED, MAX_RETRY_AFTER_SEC, MIN_RETRY_AFTER_SEC, IngressBackpressureError
from .outbox_retry import PeerRejectedError
from .outbound_http import open_no_redirect
from .telemetry import delivery_metrics


class ForwardedToolBudgetExceededError(PermissionError):
    """A peer refused a tool call. The budget ledger and its snapshot belong to the owner."""


@dataclass(frozen=True)
class ClusterPeer:
    peer_id: str
    base_url: str


def rendezvous_score(resource_key: str, peer_id: str) -> int:
    digest = hashlib.sha256(f"{resource_key}@{peer_id}".encode("utf-8")).digest()
    return int.from_bytes(digest[:8], "big")


def pick_owner(actor_name: str, entity_key: str, peers: list[ClusterPeer]) -> ClusterPeer:
    if not peers:
        raise RuntimeError("Cannot route actor with an empty peer ring.")
    rkey = f"{actor_name}::{entity_key}"
    best = peers[0]
    best_score = rendezvous_score(rkey, best.peer_id)
    for p in peers[1:]:
        s = rendezvous_score(rkey, p.peer_id)
        if s > best_score or (s == best_score and p.peer_id < best.peer_id):
            best = p
            best_score = s
    return best


DEFAULT_FORWARD_TIMEOUT_SEC = 15.0


def _backpressure_from(exc: HTTPError, owner: ClusterPeer) -> IngressBackpressureError:
    """The owner shed the forwarded ingress root; surface it as the owner's `429` rather than a generic peer error."""
    try:
        retry_after = int(math.ceil(float(exc.headers.get("Retry-After") or MIN_RETRY_AFTER_SEC)))
    except (TypeError, ValueError):
        retry_after = MIN_RETRY_AFTER_SEC
    retry_after = min(MAX_RETRY_AFTER_SEC, max(MIN_RETRY_AFTER_SEC, retry_after))
    code, message = KEY_SATURATED, f"Owner pod '{owner.peer_id}' is saturated."
    try:
        body = json.loads(exc.read().decode("utf-8", "replace"))
        if isinstance(body, dict):
            code = str(body.get("code") or code)
            message = str(body.get("error") or message)
    except (ValueError, OSError):
        pass
    return IngressBackpressureError(code, retry_after, message)


class OrgClusterRouter:
    def __init__(
        self,
        self_peer_id: str,
        self_base_url: str,
        headless_dns_host: str | None = None,
        peer_port: int = 8080,
        static_peers: list[ClusterPeer] | None = None,
        dns_cache_ttl_sec: float = 0.5,
        cluster_secret: str | None = None,
        forward_timeout_sec: float | None = None,
    ) -> None:
        self.self_peer_id = self_peer_id
        self.self_base_url = self_base_url.rstrip("/")
        self._headless_host = headless_dns_host.strip() if headless_dns_host and headless_dns_host.strip() else None
        self._peer_port = int(peer_port)
        self._static_peers = list(static_peers) if static_peers is not None else None
        self._ttl = float(dns_cache_ttl_sec)
        self._cluster_secret = cluster_secret if cluster_secret and cluster_secret.strip() else None
        self._forward_timeout = float(forward_timeout_sec) if forward_timeout_sec is not None else DEFAULT_FORWARD_TIMEOUT_SEC
        self._lock = threading.Lock()
        self._cached_at = 0.0
        self._cached_peers: list[ClusterPeer] = []

    def get_live_peers(self, force_refresh: bool = False) -> list[ClusterPeer]:
        if self._static_peers is not None:
            return list(self._static_peers)
        now = time.monotonic()
        if not force_refresh:
            with self._lock:
                if self._cached_peers and (now - self._cached_at) < self._ttl:
                    return list(self._cached_peers)

        discovered: dict[str, ClusterPeer] = {}
        if self._headless_host:
            try:
                infos = socket.getaddrinfo(self._headless_host, self._peer_port, socket.AF_INET, socket.SOCK_STREAM)
                for info in infos:
                    ip = str(info[4][0])
                    discovered[ip] = ClusterPeer(peer_id=ip, base_url=f"http://{ip}:{self._peer_port}")
            except OSError:
                pass

        if self.self_peer_id not in discovered:
            discovered[self.self_peer_id] = ClusterPeer(peer_id=self.self_peer_id, base_url=self.self_base_url)

        ring = [discovered[k] for k in sorted(discovered.keys())]
        with self._lock:
            self._cached_peers = ring
            self._cached_at = time.monotonic()
        return list(ring)

    def resolve_owner(self, actor_name: str, entity_key: str, force_refresh: bool = False) -> tuple[ClusterPeer, bool, list[ClusterPeer]]:
        ring = self.get_live_peers(force_refresh=force_refresh)
        owner = pick_owner(actor_name, entity_key, ring)
        return owner, (owner.peer_id == self.self_peer_id), ring

    def route_or_forward(
        self,
        actor_name: str,
        entity_key: str,
        envelope: dict[str, Any],
        ingress_pod: str,
        on_outcome: Callable[[str | None], None] | None = None,
    ) -> tuple[bool, str]:
        """Forwards to the owner's `/internal/deliver`. `await_cascade` asks the owner to answer only after the hop's
        whole cascade; `inbox_root` lets it complete the shared inbox entry, and `inbox_root_envelope_id` attributes the
        hop's External outputs to the inbox entry whose cascade it belongs to. `on_outcome` receives `X-AutoOrg-Outcome`."""
        last_err: Exception | None = None
        for attempt in range(4):
            owner, is_local, _ = self.resolve_owner(actor_name, entity_key, force_refresh=(attempt > 0))
            if is_local:
                return (False, self.self_peer_id)

            root_env_id = envelope.get("root_envelope_id") or envelope.get("inbox_root_envelope_id")
            body = json.dumps({
                "envelopeId": envelope["envelope_id"],
                "correlationId": envelope["correlation_id"],
                "sender": envelope["sender"],
                "target": envelope["target"],
                "msgType": envelope["msg_type"],
                "payload": envelope["payload"],
                "rootEnvelopeId": root_env_id,
                "receiverCommitOnly": bool(envelope.get("receiver_commit_only", False)),
                "ingressRoot": bool(envelope.get("ingress_root", False)),
                "awaitCascade": bool(envelope.get("await_cascade", False)),
                "inboxRoot": bool(envelope.get("inbox_root", False)),
                "inboxRootEnvelopeId": root_env_id,
                "ingressPod": ingress_pod,
                "routedBy": self.self_peer_id,
            }).encode("utf-8")
            headers = {"Content-Type": "application/json"}
            if self._cluster_secret is not None:
                headers["X-AutoOrg-Cluster-Secret"] = self._cluster_secret
            req = Request(
                f"{owner.base_url}/internal/deliver",
                data=body,
                headers=headers,
                method="POST",
            )
            t0 = time.monotonic()
            try:
                with open_no_redirect(req, timeout=self._forward_timeout) as resp:
                    delivery_metrics().record_forward_latency(time.monotonic() - t0, "ok")
                    exec_pod = resp.headers.get("X-AutoOrg-Executed-Pod") or owner.peer_id
                    if on_outcome is not None:
                        on_outcome(resp.headers.get("X-AutoOrg-Outcome"))
                    return (True, exec_pod)
            except HTTPError as exc:
                delivery_metrics().record_forward_latency(time.monotonic() - t0, "error")
                if exc.code == 429:
                    raise _backpressure_from(exc, owner) from exc
                if 400 <= exc.code < 500:
                    error = f"Peer '{owner.peer_id}' rejected envelope ({exc.code}): {exc.read().decode('utf-8', 'replace')}"
                    if exc.code == 422 and exc.headers.get("X-AutoOrg-Outcome") == "budget_exceeded":
                        raise ForwardedToolBudgetExceededError(error) from exc
                    raise PeerRejectedError(error) from exc
                last_err = exc
            except (URLError, OSError, TimeoutError) as exc:
                is_timeout = isinstance(exc, (TimeoutError, socket.timeout)) or (
                    isinstance(exc, URLError) and isinstance(exc.reason, (TimeoutError, socket.timeout))
                )
                delivery_metrics().record_forward_latency(time.monotonic() - t0, "timeout" if is_timeout else "error")
                if is_timeout:
                    delivery_metrics().add_forward_timeout()
                last_err = exc
            time.sleep(0.15 * (attempt + 1))

        message = f"Failed to forward envelope for {actor_name}::{entity_key} after retries: {last_err}"
        if isinstance(last_err, HTTPError) and last_err.code == 500:
            # A peer answers 503 when its failure can pass and 500 for every other one. As PeerRejectedError, the sender's
            # outbox limits its attempts, as it would for the same failure in this process.
            raise PeerRejectedError(message) from last_err
        raise RuntimeError(message) from last_err
