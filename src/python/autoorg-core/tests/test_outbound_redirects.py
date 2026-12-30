"""Clients that send configured credentials must not follow a redirect to another server."""
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import threading

import pytest

from autoorg_core.bindings import ToolBindingEntry
from autoorg_core.cluster import ClusterPeer, OrgClusterRouter
from autoorg_core.ingress import SignedRoleTaskVerifier, WebhookEgressDispatcher, WebhookRoleTaskBroker
from autoorg_core.sandbox import ThreadBackedSandboxLeaseStore, create_sandbox_provider
from autoorg_core.thread_store import InMemoryThreadStore
from autoorg_core.tool_drivers import McpToolDriver
from sandbox_tables import sandbox_binding, sandbox_profile

SECRET = "configured-secret"
LOCATION_SECRET = "location-secret"


@contextmanager
def _server(redirect_to=None):
    """Yields the URL and the headers of each request. Answers `{}`, or redirects."""
    seen = []

    class Handler(BaseHTTPRequestHandler):
        def _answer(self):
            self.rfile.read(int(self.headers.get("Content-Length") or 0))
            seen.append(dict(self.headers))
            body = f'<a href="{redirect_to}">Moved</a>'.encode() if redirect_to else b"{}"
            self.send_response(302 if redirect_to else 200)
            if redirect_to:
                self.send_header("Location", redirect_to)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        do_GET = do_POST = do_PUT = do_DELETE = _answer

        def log_message(self, *_):
            pass

    with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            yield f"http://127.0.0.1:{server.server_port}", seen
        finally:
            server.shutdown()


def _mcp(url):
    McpToolDriver("PayoutApi", ToolBindingEntry("mcp", url=url, headers={"X-Api-Key": SECRET}))("pay", {}, {})


def _egress(url):
    WebhookEgressDispatcher(url, hmac_secret=SECRET, max_retries=1)({"msg_type": "Paid", "payload": {}})


def _role_task(url):
    broker = WebhookRoleTaskBroker(SignedRoleTaskVerifier("Org", SECRET), url, timeout_sec=1)
    broker({"correlation_id": "c", "actor": "A", "role": "Manager", "task": "Approve", "bound_hash": "h"})


def _cluster(url):
    router = OrgClusterRouter("self", "http://127.0.0.1:1", static_peers=[ClusterPeer("peer", url)], cluster_secret=SECRET)
    router.route_or_forward("A", "k", {
        "envelope_id": "e", "correlation_id": "c", "sender": "Client", "target": "A", "msg_type": "Pay", "payload": {}}, "self")


def _sandbox(backend, **options):
    def call(url):
        provider = create_sandbox_provider(
            sandbox_binding({"backend": backend, **{key: url if value is ... else value for key, value in options.items()}}),
            base_dir=None, lease_store=ThreadBackedSandboxLeaseStore(InMemoryThreadStore()))
        sandbox = provider.acquire("agent", "thread", "p", sandbox_profile({"image": "base", "egress": "allow_all"}))[0]
        sandbox.exec("echo ok")
    return call

@pytest.mark.parametrize("call,header", [
    pytest.param(_mcp, "X-Api-Key", id="mcp"),
    pytest.param(_egress, "X-AutoOrg-Signature", id="egress"),
    pytest.param(_role_task, None, id="role-task"),
    pytest.param(_cluster, "X-AutoOrg-Cluster-Secret", id="cluster"),
    pytest.param(_sandbox("aca_sandbox", endpoint=..., api_key=SECRET), "x-ms-apikey", id="aca"),
    pytest.param(_sandbox("e2b", api_url=..., api_key=SECRET), "X-API-Key", id="e2b"),
    pytest.param(_sandbox("daytona", api_url=..., api_key=SECRET), "Authorization", id="daytona"),
    pytest.param(_sandbox("k8s_agent_sandbox", api_endpoint=..., api_token=SECRET), "Authorization", id="k8s-router"),
])
def test_credential_clients_do_not_follow_redirects(call, header):
    with _server() as (other, leaked), _server(f"{other}/next?sig={LOCATION_SECRET}") as (url, seen):
        try:
            call(url)
            error = None
        except Exception as exc:
            error = exc
        assert not leaked
        assert header is None or header.lower() in {name.lower() for name in seen[0]}
        assert "302" in str(error)
        assert SECRET not in str(error) and LOCATION_SECRET not in str(error)
