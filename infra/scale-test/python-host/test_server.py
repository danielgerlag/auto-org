from __future__ import annotations

import importlib.util
import json
from pathlib import Path
import threading
from unittest.mock import MagicMock
import urllib.error
import urllib.request

import autoorg
import psycopg
import pytest


@pytest.fixture
def scale_host(tmp_path: Path, monkeypatch: pytest.MonkeyPatch):
    bundle = tmp_path / "bundle.json"
    bundle.write_text("{}", encoding="utf-8")
    monkeypatch.setenv("BUNDLE_PATH", str(bundle))
    monkeypatch.setenv("POSTGRES_CONN", "postgresql://unused")
    monkeypatch.setenv("CLUSTER_PORT", "8080")
    engine = MagicMock()
    monkeypatch.setattr(psycopg, "connect", MagicMock())
    monkeypatch.setattr(autoorg, "AutoOrgLangGraphEngine", MagicMock(return_value=engine))
    monkeypatch.setattr(autoorg, "OrgClusterRouter", MagicMock())
    spec = importlib.util.spec_from_file_location("scale_host_contract", Path(__file__).with_name("server.py"))
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    server = module.ThreadingHTTPServer(("127.0.0.1", 0), module.Handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield f"http://127.0.0.1:{server.server_port}/internal/deliver", engine
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=5)


@pytest.mark.parametrize("commit_only", [True, False, None])
def test_internal_delivery_preserves_receiver_commit_boundary(scale_host, commit_only):
    url, engine = scale_host
    body = {
        "correlationId": "corr", "sender": "Caller", "target": "Receiver",
        "msgType": "Ready", "envelopeId": "input", "payload": {"key": "value"},
    }
    if commit_only is not None:
        body["receiverCommitOnly"] = commit_only
    request = urllib.request.Request(
        url, data=json.dumps(body).encode("utf-8"), headers={"Content-Type": "application/json"},
    )
    with urllib.request.urlopen(request, timeout=5) as response:
        assert response.status == 200
    engine.submit_external.assert_called_once_with(
        "corr", "Caller", "Receiver", "Ready", {"key": "value"},
        envelope_id="input", receiver_commit_only=commit_only is True, ingress_root=False,
    )


def test_internal_delivery_preserves_ingress_root(scale_host):
    url, engine = scale_host
    body = {
        "correlationId": "corr", "sender": "Caller", "target": "Receiver",
        "msgType": "Ready", "envelopeId": "input", "payload": {}, "ingressRoot": True,
    }
    request = urllib.request.Request(
        url, data=json.dumps(body).encode("utf-8"), headers={"Content-Type": "application/json"},
    )
    with urllib.request.urlopen(request, timeout=5) as response:
        assert response.status == 200
    engine.submit_external.assert_called_once_with(
        "corr", "Caller", "Receiver", "Ready", {},
        envelope_id="input", receiver_commit_only=False, ingress_root=True,
    )


@pytest.mark.parametrize("body", [b'{"receiverCommitOnly":"false"}', b'{"ingressRoot":"true"}'])
def test_internal_delivery_rejects_nonboolean_commit_boundary(scale_host, body):
    url, engine = scale_host
    request = urllib.request.Request(
        url, data=body,
        headers={"Content-Type": "application/json"},
    )
    with pytest.raises(urllib.error.HTTPError) as error:
        urllib.request.urlopen(request, timeout=5)
    assert error.value.code == 400
    engine.submit_external.assert_not_called()
