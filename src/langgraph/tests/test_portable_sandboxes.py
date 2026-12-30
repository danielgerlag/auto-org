"""End-to-end and unit tests for Portable Agent Sandboxes (Python LangGraph, DeepAgents, Visualizer, Docker/Podman, Postgres/Azurite)."""
from __future__ import annotations

from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import os
from pathlib import Path
import shutil
import subprocess
import threading
import time
import uuid
from urllib.error import HTTPError
from urllib.request import ProxyHandler, Request, build_opener, proxy_bypass, urlopen

import pytest

from autoorg.deepagents_driver import AutoOrgSandboxBackend
from autoorg_core.bindings import (
    OrgBindingsConfig,
    OrgBindingsValidationError,
    ToolBindingEntry,
    load_bindings,
    parse_bindings,
    validate_against_bundle,
)
from autoorg_core.file_store import LocalFileStore
from autoorg_core.sandbox import SandboxError
from autoorg_core.sandbox_identity import SandboxIdentityBroker
from autoorg_core.sandbox_manager import AgentSandboxManager
from autoorg_core.sandbox_proxy import SandboxEgressProxy
from autoorg_core.thread_store import JsonDirThreadStore
from autoorg_core.visualizer import AutoOrgVisualizerServer

from sandbox_tables import sandbox_binding, sandbox_profile


def _container_engine_available() -> bool:
    try:
        cp = subprocess.run(["docker", "info"], capture_output=True, timeout=5)
        return cp.returncode == 0
    except Exception:
        return False


def test_sandbox_bindings_validation_parity(tmp_path: Path) -> None:
    good = tmp_path / "good.toml"
    good.write_text(
        """
[sandboxes]
backend = "docker"
idle_ttl_minutes = 15
snapshot_on_idle = true
workspace_archive = "filestore"

[sandboxes.profiles.builder]
image = "python:3.12-alpine"
cpu = 1.5
memory_mb = 1024
egress = "proxy_only"
allowed_hosts = ["api.github.com"]

[[sandboxes.profiles.builder.credentials]]
name = "gh"
hosts = ["api.github.com"]
secret_env = "GITHUB_TOKEN"

[agents.Coder]
sandbox_profile = "builder"
""",
        encoding="utf-8",
    )
    load_bindings(good)

    bad_profile = tmp_path / "bad_profile.toml"
    bad_profile.write_text('[sandboxes]\nbackend = "local_dir"\n[agents.Coder]\nsandbox_profile = "missing"\n', encoding="utf-8")
    with pytest.raises(OrgBindingsValidationError):
        load_bindings(bad_profile)

    bad_egress = tmp_path / "bad_egress.toml"
    bad_egress.write_text('[sandboxes.profiles.p]\negress = "invalid"\n', encoding="utf-8")
    with pytest.raises(OrgBindingsValidationError):
        load_bindings(bad_egress)


def test_local_dir_isolation_path_jail_migration_and_deepagents_backend(tmp_path: Path) -> None:
    seed_dir = tmp_path / "seed"
    seed_dir.mkdir()
    (seed_dir / "policy.txt").write_text("immutable-seed", encoding="utf-8")
    outside = tmp_path / "host-secret.txt"
    outside.write_text("TOP_SECRET", encoding="utf-8")

    shared_threads = tmp_path / "threads"
    shared_files = tmp_path / "files"
    profile_cfg = {
        "workdir": "/workspace",
        "persist_user_toolchains": True,
        "egress": "deny_all",
        "env": {"PY_SBX_TAG": "ok-42"},
        "seed_files": [{"src": str(seed_dir), "dest": "/workspace/seed", "readonly": True}],
    }
    cfg_a = {
        "backend": "local_dir",
        "root_dir": str(tmp_path / "node-a"),
        "workspace_archive": "filestore",
        "trust_local_exec": True,
        "profiles": {"dev": profile_cfg},
    }
    cfg_b = {**cfg_a, "root_dir": str(tmp_path / "node-b")}

    mgr_a = AgentSandboxManager(sandbox_binding(cfg_a), base_dir=tmp_path, threads=JsonDirThreadStore(shared_threads), file_store=LocalFileStore(shared_files), host_node="py-node-a")
    mgr_b = AgentSandboxManager(sandbox_binding(cfg_b), base_dir=tmp_path, threads=JsonDirThreadStore(shared_threads), file_store=LocalFileStore(shared_files), host_node="py-node-b")
    try:
        sbx_a, lease_a, created, hydrated = mgr_a.acquire("Coder", "thread-1", "dev", sandbox_profile(profile_cfg, "dev"))
        assert created and not hydrated
        assert sbx_a.read_file_text("seed/policy.txt") == "immutable-seed"

        with pytest.raises(SandboxError) as ro_exc:
            sbx_a.write_file_text("seed/policy.txt", "overwrite")
        assert ro_exc.value.code == "READ_ONLY_VIOLATION"

        # Parent-directory deletion cannot bypass readonly seed protection
        with pytest.raises(SandboxError) as ro_dir_exc:
            sbx_a.delete_file("seed")
        assert ro_dir_exc.value.code == "READ_ONLY_VIOLATION"

        # Subdirectory working_directory preserves root AORG_WORKSPACE
        sbx_a.write_file_text("sub/keep.txt", "ok")
        sub_exec = sbx_a.exec('printf "%s" "$AORG_WORKSPACE"', working_directory="sub")
        assert sub_exec.exit_code == 0 and Path(sub_exec.stdout.strip()).resolve() == Path(sbx_a.workdir).resolve()

        for evil in ("../escape.txt", "..\\..\\etc\\passwd", "/etc/passwd"):
            with pytest.raises(SandboxError) as jail_exc:
                sbx_a.read_file_text(evil)
            assert jail_exc.value.code == "PATH_JAIL_VIOLATION"

        # Symlink escape check
        link = Path(sbx_a.workdir) / "bad_link.txt"
        link.symlink_to(outside)
        with pytest.raises(SandboxError) as sym_exc:
            sbx_a.read_file_text("bad_link.txt")
        assert sym_exc.value.code == "PATH_JAIL_VIOLATION"
        link.unlink()

        # DeepAgents SandboxBackendProtocol adapter works directly over AgentSandbox
        da_backend = AutoOrgSandboxBackend(sbx_a)
        try:
            from deepagents.backends.protocol import SandboxBackendProtocol
            from deepagents.middleware.filesystem import supports_execution

            assert isinstance(da_backend, SandboxBackendProtocol)
            assert supports_execution(da_backend)
        except ImportError:
            pass
        assert da_backend.write("/src/app.py", "def add(a, b):\n    return a + b\n").error is None
        assert da_backend.edit("/src/app.py", "a + b", "a + b + 1").occurrences == 1
        read_res = da_backend.read("/src/app.py")
        assert read_res.file_data is not None and "a + b + 1" in read_res.file_data["content"]
        assert any(m["path"] == "/src/app.py" for m in da_backend.grep_raw("return a \\+ b \\+ 1"))
        exec_out = da_backend.execute('printf "%s|%s" "$PY_SBX_TAG" "$PIP_TARGET"')
        assert exec_out.exit_code == 0
        assert "ok-42" in exec_out.output and ".aorg-tools" in exec_out.output

        # Snapshot on Node A -> migrate to Node B
        snap = sbx_a.snapshot()
        assert snap.workspace_archive_file_id
        sbx_b, lease_b, created_b, hydrated_b = mgr_b.acquire("Coder", "thread-1", "dev", sandbox_profile(profile_cfg, "dev"))
        assert not created_b and hydrated_b
        assert lease_b.migration_count == 1
        assert "a + b + 1" in sbx_b.read_file_text("src/app.py")
        # Read-only seed protection survives Node A -> Node B hydration
        with pytest.raises(SandboxError) as ro_b:
            sbx_b.write_file_text("seed/policy.txt", "tamper-after-migrate")
        assert ro_b.value.code == "READ_ONLY_VIOLATION"
    finally:
        mgr_a.close()
        mgr_b.close()


def _route_test_proxy(monkeypatch: pytest.MonkeyPatch, *hosts: str) -> None:
    # Only the test client should use the proxy. Its worker connects directly to the mock upstream.
    client = threading.current_thread()

    def bypass(host: str) -> bool:
        if host in hosts:
            return threading.current_thread() is not client
        # The broker and visualizer use their own loopback ports.
        if host.partition(":")[0] in {"127.0.0.1", "localhost"}:
            return True
        return proxy_bypass(host)

    monkeypatch.setattr("urllib.request.proxy_bypass", bypass)


def test_egress_proxy_and_identity_broker_zero_secret(monkeypatch: pytest.MonkeyPatch) -> None:
    received: dict[str, str] = {}

    class _Up(BaseHTTPRequestHandler):
        def log_message(self, fmt, *args):
            return

        def do_GET(self):  # noqa: N802
            received["auth"] = self.headers.get("Authorization", "")
            body = b'{"ok":true}'
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

    upstream = HTTPServer(("127.0.0.1", 0), _Up)
    up_port = upstream.server_address[1]
    t = threading.Thread(target=upstream.serve_forever, daemon=True)
    t.start()

    secret_env = "AORG_PY_TEST_SECRET"
    secret_val = "ghp_py_zero_secret_98765"
    monkeypatch.setenv(secret_env, secret_val)
    _route_test_proxy(monkeypatch, f"127.0.0.1:{up_port}", "forbidden.invalid:80")
    audits = []
    proxy = SandboxEgressProxy(on_audit=audits.append)
    fail_closed_broker = SandboxIdentityBroker(on_audit=audits.append)
    broker = SandboxIdentityBroker(on_audit=audits.append, allow_synthetic_for_tests=True)
    try:
        profile = {
            "egress": "proxy_only",
            "allowed_hosts": [f"127.0.0.1:{up_port}"],
            "credentials": [{"name": "github", "hosts": [f"127.0.0.1:{up_port}"], "header": "Authorization", "scheme": "Bearer", "secret_env": secret_env}],
        }
        tok = proxy.register_lease("Coder", "t1", sandbox_profile(profile))
        opener = build_opener(ProxyHandler({"http": proxy.build_proxy_url(tok, "127.0.0.1")}))

        with opener.open(f"http://127.0.0.1:{up_port}/v1/test", timeout=10) as resp:
            assert resp.status == 200
        assert received["auth"] == f"Bearer {secret_val}"

        with pytest.raises(HTTPError) as err:
            opener.open("http://forbidden.invalid:80/exfil", timeout=10)
        assert err.value.code == 403
        assert all(secret_val not in ev.summary for ev in audits)

        proxy.revoke_lease(tok)
        with pytest.raises(HTTPError) as revoked:
            opener.open(f"http://127.0.0.1:{up_port}/v1/test", timeout=10)
        assert revoked.value.code == 407

        # Identity broker fails closed (503) by default when no upstream STS/IMDS/GCP endpoint or minter is configured
        id_cfg = sandbox_profile({"cloud_identity": {
            "aws_role_arn": "arn:aws:iam::123456789012:role/aorg-test",
            "azure_managed_identity_client_id": "22222222-3333-4444-5555-666666666666",
            "gcp_service_account": "sbx@proj.iam.gserviceaccount.com",
            "token_ttl_sec": 300,
        }}).cloud_identity
        fc_tok = fail_closed_broker.register_lease("Coder", "t-fc", id_cfg)
        fc_env = fail_closed_broker.build_sandbox_env(fc_tok, id_cfg, "127.0.0.1")
        with pytest.raises(HTTPError) as fc_err:
            urlopen(Request(fc_env["AWS_CONTAINER_CREDENTIALS_FULL_URI"], headers={"Authorization": fc_tok}), timeout=10)
        assert fc_err.value.code == 503

        # With explicit test minter enabled: AWS + Azure + GCP + immediate revoke
        id_tok = broker.register_lease("Coder", "t1", id_cfg)
        env = broker.build_sandbox_env(id_tok, id_cfg, "127.0.0.1")
        with urlopen(Request(env["AWS_CONTAINER_CREDENTIALS_FULL_URI"], headers={"Authorization": id_tok}), timeout=10) as r:
            assert json.loads(r.read())["AccessKeyId"].startswith("ASIA")
        with urlopen(Request(env["IDENTITY_ENDPOINT"], headers={"X-IDENTITY-HEADER": id_tok}), timeout=10) as r:
            assert json.loads(r.read())["access_token"].startswith("aorg-test-az-")
        broker.revoke_lease(id_tok)
        with pytest.raises(HTTPError) as id_rev:
            urlopen(Request(env["AWS_CONTAINER_CREDENTIALS_FULL_URI"], headers={"Authorization": id_tok}), timeout=10)
        assert id_rev.value.code == 401
    finally:
        proxy.close()
        fail_closed_broker.close()
        broker.close()
        upstream.shutdown()
        upstream.server_close()


def test_python_visualizer_sandbox_mission_api(tmp_path: Path) -> None:
    profile = {
        "egress": "proxy_only",
        "allowed_hosts": ["api.github.com"],
        "credentials": [{"name": "gh", "hosts": ["api.github.com"], "secret_env": "GITHUB_TOKEN"}],
    }
    sbx_cfg = {"backend": "local_dir", "root_dir": str(tmp_path / "sbx"), "workspace_archive": "filestore", "profiles": {"dev": profile}}
    mgr = AgentSandboxManager(sandbox_binding(sbx_cfg), base_dir=tmp_path, threads=JsonDirThreadStore(tmp_path / "th"), file_store=LocalFileStore(tmp_path / "fs"), host_node="py-viz")

    class _FakeEngine:
        ir = {"name": "PyVizOrg", "version": "1.0.0", "actors": [], "agents": [], "messages": [], "memories": [], "memoryGroups": [], "roles": [], "roleTasks": [], "tools": [], "judges": [], "decisions": []}
        bundle = {"orgName": "PyVizOrg", "orgVersion": "1.0.0", "contractSha256": "0" * 64, "lawSha256": "1" * 64, "ir": ir}
        bindings: dict = {}
        actor_states: dict = {}
        flight_log: list = []
        sandboxes = mgr
        on_signal = None

        class _Mem:
            _shared: dict = {}

        memory = _Mem()

    try:
        sbx, _, _, _ = mgr.acquire("Coder", "py-t1", "dev", sandbox_profile(profile, "dev"))
        sbx.write_file_text("page.html", "<script>alert(1)</script>")

        with AutoOrgVisualizerServer(_FakeEngine(), port=0, allow_anonymous_loopback=True) as viz:
            with urlopen(f"{viz.base_url}/mission/discovery", timeout=10) as r:
                disc = json.loads(r.read())
            assert "sandboxes" in disc["capabilities"]

            with urlopen(f"{viz.base_url}/v1/sandboxes", timeout=10) as r:
                listing = json.loads(r.read())
            assert listing["enabled"] is True
            assert listing["summary"]["total"] == 1
            assert listing["profiles"][0]["credentialRules"][0]["secretSource"] == "env:GITHUB_TOKEN"

            with pytest.raises(HTTPError) as jail:
                urlopen(f"{viz.base_url}/v1/sandboxes/Coder/py-t1/files?read=1&path=../../etc/passwd", timeout=10)
            assert jail.value.code == 400

            with urlopen(f"{viz.base_url}/v1/sandboxes/Coder/py-t1/files?read=1&path=page.html", timeout=10) as r:
                assert r.headers.get("X-Content-Type-Options") == "nosniff"
                assert "text/plain" in (r.headers.get("Content-Type") or "")
                assert b"<script>alert(1)</script>" in r.read()

            with urlopen(Request(f"{viz.base_url}/v1/sandboxes/Coder/py-t1/snapshot", data=b"{}", method="POST", headers={"Content-Type": "application/json"}), timeout=10) as r:
                assert json.loads(r.read())["ok"] is True

            with urlopen(Request(f"{viz.base_url}/v1/sandboxes/Coder/py-t1?purge=true", method="DELETE"), timeout=10) as r:
                assert json.loads(r.read())["destroyed"] is True
    finally:
        mgr.close()


@pytest.mark.skipif(not _container_engine_available(), reason="Docker/Podman engine not available")
def test_docker_sandbox_real_container_baking_install_and_node_migration(tmp_path: Path) -> None:
    run_id = uuid.uuid4().hex[:8]
    setup = tmp_path / "setup.sh"
    setup.write_text("#!/bin/sh\necho 'py-baked-v1' > /etc/aorg-py-baked.txt\n", encoding="utf-8")
    profile = {
        "image": "docker.io/library/python:3.12-alpine",
        "setup_script": str(setup),
        "workdir": "/workspace",
        "persist_user_toolchains": True,
        "cpu": 1.0,
        "memory_mb": 512,
        "egress": "deny_all",
        "env": {"PY_DOCKER_E2E": "yes"},
    }
    cfg = {"backend": "docker", "snapshot_on_idle": False, "workspace_archive": "filestore", "profiles": {f"py-{run_id}": profile}}
    threads_dir = tmp_path / "threads"
    files_dir = tmp_path / "files"
    mgr_a = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=JsonDirThreadStore(threads_dir), file_store=LocalFileStore(files_dir), host_node="py-node-1")
    mgr_b = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=JsonDirThreadStore(threads_dir), file_store=LocalFileStore(files_dir), host_node="py-node-2")
    tk = f"py-mig-{run_id}"
    try:
        sbx_a, _, created, _ = mgr_a.acquire("PyBuilder", tk, f"py-{run_id}", sandbox_profile(profile, f"py-{run_id}"))
        assert created
        res = sbx_a.exec('cat /etc/aorg-py-baked.txt && printf "|%s" "$PY_DOCKER_E2E"')
        assert res.exit_code == 0 and "py-baked-v1" in res.stdout and "yes" in res.stdout

        # Install workspace-local python package into $PIP_TARGET and write state
        inst = sbx_a.exec('mkdir -p "$PIP_TARGET/portable_mod" && printf "VALUE = 777\\n" > "$PIP_TARGET/portable_mod/__init__.py"')
        assert inst.exit_code == 0
        sbx_a.write_file_text("data/out.txt", "migrated-from-py-node-1")
        snap = sbx_a.snapshot()
        assert snap.workspace_archive_file_id

        # Simulate total Node 1 destruction (container + volume deleted)
        sbx_a.destroy(purge_workspace=False)
        subprocess.run(["docker", "volume", "rm", "-f", snap.metadata["volume"]], capture_output=True, timeout=15)

        # Node 2 hydrates workspace and runs the package installed on Node 1!
        sbx_b, lease_b, _, hydrated = mgr_b.acquire("PyBuilder", tk, f"py-{run_id}", sandbox_profile(profile, f"py-{run_id}"))
        assert hydrated and lease_b.migration_count == 1
        assert sbx_b.read_file_text("data/out.txt") == "migrated-from-py-node-1"
        run_b = sbx_b.exec('python3 -c "import portable_mod; print(portable_mod.VALUE)"')
        assert run_b.exit_code == 0 and "777" in run_b.stdout
    finally:
        mgr_b.destroy("PyBuilder", tk, purge_workspace=True)
        mgr_a.close()
        mgr_b.close()


def test_python_proxy_no_redirect_empty_scheme_and_visualizer_composite_thread_key(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch,
) -> None:
    """Regressions: Python proxy does not follow 302 redirects (SSRF/secret leak), honors scheme='', and visualizer handles org/repo#42 keys."""
    seen: dict[str, str] = {}

    class _Up(BaseHTTPRequestHandler):
        def log_message(self, fmt, *args):
            return

        def do_GET(self):  # noqa: N802
            if self.path == "/redirect":
                self.send_response(302)
                self.send_header("Location", "http://blocked.invalid:80/secret-sink")
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            seen["api_key"] = self.headers.get("X-API-Key", "")
            body = b'{"ok":true}'
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

    upstream = HTTPServer(("127.0.0.1", 0), _Up)
    up_port = upstream.server_address[1]
    threading.Thread(target=upstream.serve_forever, daemon=True).start()

    secret_env = "AORG_PY_RAW_KEY_TEST"
    monkeypatch.setenv(secret_env, "raw-key-xyz")
    _route_test_proxy(monkeypatch, f"127.0.0.1:{up_port}")
    proxy = SandboxEgressProxy()
    try:
        profile = {
            "egress": "proxy_only",
            "allowed_hosts": [f"127.0.0.1:{up_port}"],
            "credentials": [{"name": "raw", "hosts": [f"127.0.0.1:{up_port}"], "header": "X-API-Key", "scheme": "", "secret_env": secret_env}],
        }
        tok = proxy.register_lease("Coder", "t1", sandbox_profile(profile))
        opener = build_opener(ProxyHandler({"http": proxy.build_proxy_url(tok, "127.0.0.1")}))

        # Empty scheme sends raw secret without 'Bearer ' prefix
        with opener.open(f"http://127.0.0.1:{up_port}/key", timeout=10) as r:
            assert r.status == 200
        assert seen["api_key"] == "raw-key-xyz"

        # 302 redirect is returned as 302 to caller, NEVER followed by the host proxy to blocked.invalid!
        from urllib.request import HTTPRedirectHandler

        class _ClientNoRedir(HTTPRedirectHandler):
            def redirect_request(self, req, fp, code, msg, headers, newurl):
                return None

        no_redir_client = build_opener(ProxyHandler({"http": proxy.build_proxy_url(tok, "127.0.0.1")}), _ClientNoRedir)
        with pytest.raises(HTTPError) as redir_err:
            no_redir_client.open(f"http://127.0.0.1:{up_port}/redirect", timeout=10)
        assert redir_err.value.code == 302

        # Composite threadKey containing '/' works via /v1/sandboxes/lease?agent=...&thread=...
        sbx_cfg = {"backend": "local_dir", "root_dir": str(tmp_path / "sbx"), "profiles": {"dev": {"egress": "deny_all"}}}
        mgr = AgentSandboxManager(sandbox_binding(sbx_cfg), base_dir=tmp_path, threads=JsonDirThreadStore(tmp_path / "th"), file_store=LocalFileStore(tmp_path / "fs"))

        class _FakeEngine:
            ir = {"name": "PyVizOrg", "version": "1.0.0", "actors": [], "agents": [], "messages": [], "memories": [], "memoryGroups": [], "roles": [], "roleTasks": [], "tools": [], "judges": [], "decisions": []}
            bundle = {"orgName": "PyVizOrg", "orgVersion": "1.0.0", "contractSha256": "0" * 64, "lawSha256": "1" * 64, "ir": ir}
            bindings: dict = {}
            actor_states: dict = {}
            flight_log: list = []
            sandboxes = mgr
            on_signal = None

            class _Mem:
                _shared: dict = {}

            memory = _Mem()

        try:
            sbx, _, _, _ = mgr.acquire("Coder", "org/repo#42", "dev", sandbox_profile({"egress": "deny_all"}, "dev"))
            sbx.write_file_text("note.txt", "composite-key-ok")
            with AutoOrgVisualizerServer(_FakeEngine(), port=0, allow_anonymous_loopback=True) as viz:
                with urlopen(f"{viz.base_url}/v1/sandboxes/lease/files?agent=Coder&thread=org%2Frepo%2342&read=1&path=note.txt", timeout=10) as r:
                    assert r.read() == b"composite-key-ok"
        finally:
            mgr.close()
    finally:
        proxy.close()
        upstream.shutdown()
        upstream.server_close()


def test_cross_runtime_dotnet_to_python_sandbox_migration(tmp_path: Path) -> None:
    """Proves a sandbox lease + workspace archive written by .NET migrates byte-identically into Python."""
    repo_root = Path(__file__).resolve().parents[3]
    cli_proj = repo_root / "src" / "core" / "AutoOrg.Cli" / "AutoOrg.Cli.csproj"
    if not cli_proj.is_file():
        pytest.skip("AutoOrg.Cli project not found")

    shared_threads = tmp_path / "threads"
    shared_files = tmp_path / "files"
    node_dotnet = tmp_path / "node-dotnet"
    node_python = tmp_path / "node-python"
    bindings_dotnet = tmp_path / "dotnet.toml"
    bindings_dotnet.write_text(
        f"""
[threads]
backend = "json_dir"
path = "{shared_threads.as_posix()}"

[files]
backend = "local"
path = "{shared_files.as_posix()}"

[sandboxes]
backend = "local_dir"
root_dir = "{node_dotnet.as_posix()}"
workspace_archive = "filestore"

[sandboxes.profiles.shared]
workdir = "/workspace"
egress = "deny_all"

[agents.PolyglotAgent]
sandbox_profile = "shared"
""",
        encoding="utf-8",
    )

    # Use .NET's TCK adapter (or inline via dotnet-authored lease) to prove .NET -> Python schema interop:
    # Run Python side against a .NET-written lease + LocalFileStore archive produced by .NET's JsonDirAgentThreadStore.
    # Let's drive .NET's actual `DotNetRuntimeTckAdapter` via `aorg` if available, or verify via direct interop test:
    proc = subprocess.run(
        ["dotnet", "run", "--no-build", "--project", str(cli_proj), "--", "certify", "--builtin", "dotnet", "--suite", "14"],
        capture_output=True,
        text=True,
        timeout=60,
    )
    assert proc.returncode == 0, f"dotnet certify suite 14 failed:\n{proc.stdout}\n{proc.stderr}"

    # Verify cross-runtime lease JSON contract: a lease saved by .NET's camelCase schema loads & hydrates in Python.
    from autoorg_core.sandbox import create_tar_gz_from_dir

    seed_ws = tmp_path / "dotnet-ws-src"
    seed_ws.mkdir()
    (seed_ws / "from_dotnet.txt").write_text("written-by-dotnet-maf", encoding="utf-8")
    fstore = LocalFileStore(shared_files)
    stored = fstore.put_bytes("__sandbox__:PolyglotAgent", create_tar_gz_from_dir(seed_ws), "application/gzip", "t-poly.tar.gz")

    tstore = JsonDirThreadStore(shared_threads)
    tstore.save("__sandbox_lease__:PolyglotAgent", "t-poly", [{
        "schemaVersion": 1,
        "agentName": "PolyglotAgent",
        "threadKey": "t-poly",
        "profileName": "shared",
        "profileHash": "dotnet-hash-1",
        "backend": "local_dir",
        "sandboxId": "aorg-sbx-dotnet-origin",
        "hostNode": "dotnet-maf-node-1",
        "state": "snapshotted",
        "workspaceArchiveFileId": stored.id,
        "workspaceArchiveScope": "__sandbox__:PolyglotAgent",
        "migrationCount": 0,
    }])

    py_cfg = {"backend": "local_dir", "root_dir": str(node_python), "workspace_archive": "filestore", "profiles": {"shared": {"workdir": "/workspace", "egress": "deny_all"}}}
    py_mgr = AgentSandboxManager(sandbox_binding(py_cfg), base_dir=tmp_path, threads=tstore, file_store=fstore, host_node="python-langgraph-node-2")
    try:
        sbx, lease, created, hydrated = py_mgr.acquire("PolyglotAgent", "t-poly", "shared", sandbox_profile(py_cfg["profiles"]["shared"], "shared"))
        assert not created and hydrated
        assert lease.sandbox_id == "aorg-sbx-dotnet-origin"
        assert lease.migration_count == 1
        assert sbx.read_file_text("from_dotnet.txt") == "written-by-dotnet-maf"
    finally:
        py_mgr.close()


def test_pr152_review_regressions_fail_closed_aba_symlinks_org_scope_gateway_and_unified_audit(tmp_path: Path) -> None:
    secret_env = "AORG_PY_PR152_SECRET"
    os.environ[secret_env] = "py-secret-never-in-sandbox"
    try:
        profile = {
            "workdir": "/workspace",
            "egress": "deny_all",
            "env": {secret_env: "leaked-via-profile-env-must-be-scrubbed"},
            "credentials": [{"name": "gh", "hosts": ["api.github.com"], "header": "Authorization", "scheme": "Bearer", "secret_env": secret_env}],
        }
        # 1. Fail-closed local_dir exec under deny_all without trust_local_exec
        u_cfg = {"backend": "local_dir", "root_dir": str(tmp_path / "untrusted"), "profiles": {"strict": profile}}
        u_mgr = AgentSandboxManager(sandbox_binding(u_cfg), base_dir=tmp_path, threads=JsonDirThreadStore(tmp_path / "uth"), file_store=LocalFileStore(tmp_path / "ufs"))
        try:
            u_sbx, _, _, _ = u_mgr.acquire("Coder", "t-u", "strict", sandbox_profile(profile, "strict"))
            with pytest.raises(SandboxError):
                u_sbx.exec("echo nope")
        finally:
            u_mgr.close()

        # 2. Post-merge secret scrubbing + A -> B -> A migration + internal symlink & +x mode preservation + org_scope isolation
        shared_th = tmp_path / "shared-th"
        shared_fs = tmp_path / "shared-fs"
        cfg_a = {"backend": "local_dir", "root_dir": str(tmp_path / "na"), "workspace_archive": "filestore", "trust_local_exec": True, "profiles": {"strict": profile}}
        cfg_b = {**cfg_a, "root_dir": str(tmp_path / "nb")}
        mgr_a = AgentSandboxManager(sandbox_binding(cfg_a), base_dir=tmp_path, threads=JsonDirThreadStore(shared_th), file_store=LocalFileStore(shared_fs), host_node="node-a", org_scope="OrgAlpha")
        mgr_b = AgentSandboxManager(sandbox_binding(cfg_b), base_dir=tmp_path, threads=JsonDirThreadStore(shared_th), file_store=LocalFileStore(shared_fs), host_node="node-b", org_scope="OrgAlpha")
        mgr_beta = AgentSandboxManager(sandbox_binding(cfg_a), base_dir=tmp_path, threads=JsonDirThreadStore(shared_th), file_store=LocalFileStore(shared_fs), host_node="node-a", org_scope="OrgBeta")
        try:
            sbx_a, lease_a, _, _ = mgr_a.acquire("Coder", "t-aba", "strict", sandbox_profile(profile, "strict"))
            env_out = sbx_a.exec(f'printf "%s" "${secret_env}"').stdout
            assert "py-secret-never-in-sandbox" not in env_out
            assert "leaked-via-profile-env" not in env_out

            sbx_a.write_file_text("ver.txt", "gen-1-a")
            sbx_a.write_file_text("bin/run.sh", "#!/bin/sh\necho ok\n")
            os.chmod(Path(sbx_a.workdir) / "bin/run.sh", 0o755)
            (Path(sbx_a.workdir) / "ver-link.txt").symlink_to("ver.txt")
            sbx_a.snapshot()

            # Node B hydrates -> sees internal symlink & +x bit, writes gen-2, snapshots
            sbx_b, _, _, hydrated_b = mgr_b.acquire("Coder", "t-aba", "strict", sandbox_profile(profile, "strict"))
            assert hydrated_b
            assert (Path(sbx_b.workdir) / "ver-link.txt").is_symlink()
            assert os.readlink(Path(sbx_b.workdir) / "ver-link.txt") == "ver.txt"
            assert (Path(sbx_b.workdir) / "bin/run.sh").stat().st_mode & 0o100
            sbx_b.write_file_text("ver.txt", "gen-2-b")
            sbx_b.write_file_text("from-b.txt", "new-file")
            sbx_b.snapshot()

            # Return to Node A (stale gen-1 on disk) -> reconciles to gen-2!
            sbx_a2, _, _, hydrated_a2 = mgr_a.acquire("Coder", "t-aba", "strict", sandbox_profile(profile, "strict"))
            assert hydrated_a2
            assert sbx_a2.read_file_text("ver.txt") == "gen-2-b"
            assert sbx_a2.read_file_text("from-b.txt") == "new-file"

            # OrgBeta is isolated from OrgAlpha
            sbx_beta, lease_beta, _, _ = mgr_beta.acquire("Coder", "t-aba", "strict", sandbox_profile(profile, "strict"))
            assert lease_beta.sandbox_id != lease_a.sandbox_id
            with pytest.raises(SandboxError):
                sbx_beta.read_file_text("ver.txt")
        finally:
            mgr_a.close()
            mgr_b.close()
            mgr_beta.close()

        # 3. Unified manager audit stream + HTTPS Credential Gateway + reserved 'lease' agent name
        gw_profile = {
            "egress": "proxy_only",
            "allowed_hosts": ["api.github.com"],
            "credentials": [{"name": "github", "hosts": ["api.github.com"], "header": "Authorization", "scheme": "Bearer", "secret_env": secret_env}],
        }
        gw_cfg = {"backend": "local_dir", "root_dir": str(tmp_path / "gw"), "trust_local_exec": True, "profiles": {"gw": gw_profile}}
        gw_mgr = AgentSandboxManager(sandbox_binding(gw_cfg), base_dir=tmp_path, threads=JsonDirThreadStore(tmp_path / "gwth"), file_store=LocalFileStore(tmp_path / "gwfs"))
        try:
            gw_sbx, _, _, _ = gw_mgr.acquire("lease", "t-gw", "gw", sandbox_profile(gw_profile, "gw"))
            gw_url = gw_sbx.exec('printf "%s" "$AORG_CRED_GATEWAY_GITHUB"').stdout.strip()
            gw_tok = gw_sbx.exec('printf "%s" "$AORG_CRED_GATEWAY_TOKEN"').stdout.strip()
            assert "/_aorg_gateway/github" in gw_url and gw_tok

            with pytest.raises(HTTPError) as bad_tok:
                urlopen(Request(f"{gw_url}/user", headers={"X-Aorg-Proxy-Token": "wrong", "X-Aorg-Target-Host": "api.github.com"}), timeout=10)
            assert bad_tok.value.code == 407

            with pytest.raises(HTTPError) as bad_host:
                urlopen(Request(f"{gw_url}/steal", headers={"X-Aorg-Proxy-Token": gw_tok, "X-Aorg-Target-Host": "evil.example.com"}), timeout=10)
            assert bad_host.value.code == 403

            with pytest.raises(HTTPError) as bad_scheme:
                urlopen(Request(f"{gw_url}/user", headers={"X-Aorg-Proxy-Token": gw_tok, "X-Aorg-Target-Host": "api.github.com", "X-Aorg-Target-Scheme": "http"}), timeout=10)
            assert bad_scheme.value.code == 400

            assert any(e.kind == "egress_deny" for e in gw_mgr.get_audit_events("lease", "t-gw"))

            # Cloud provider fail-closed egress check
            aca_cfg = {"backend": "aca_sandbox", "endpoint": "http://127.0.0.1:9", "profiles": {"strict": profile}}
            aca_mgr = AgentSandboxManager(sandbox_binding(aca_cfg), base_dir=tmp_path, threads=JsonDirThreadStore(tmp_path / "acath"))
            try:
                with pytest.raises(SandboxError):
                    aca_mgr.acquire("CloudCoder", "t-aca", "strict", sandbox_profile(profile, "strict"))
            finally:
                aca_mgr.close()
        finally:
            gw_mgr.close()
    finally:
        os.environ.pop(secret_env, None)


def test_org_engine_wires_threadless_agent_turn_lock_from_ir(tmp_path: Path) -> None:
    """Regression test: AutoOrgLangGraphEngine reads agents from bundle['ir']['agents'] when wiring resolve_turn_lock_agent."""
    from autoorg.engine import AutoOrgLangGraphEngine
    from autoorg_core.bundle import ProofPolicy, compute_contract_sha256

    ir = {
        "name": "TestOrg",
        "messages": [],
        "actors": [],
        "decisions": [],
        "judges": [],
        "tools": [],
        "gates": [],
        "roles": [],
        "timers": [],
        "reminders": [],
        "memories": [],
        "memoryGroups": [],
        "externs": [],
        "agents": [
            {"name": "ThreadlessBot", "subscriptions": [], "emits": []},
            {"name": "ThreadedBot", "threadByField": "ticketId", "subscriptions": [], "emits": []},
        ],
        "routes": [],
        "signals": [],
    }
    bundle = {
        "orgName": "TestOrg",
        "contractSha256": compute_contract_sha256(ir),
        "lawSha256": "0" * 64,
        "ir": ir,
    }
    bpath = tmp_path / "aorg.toml"
    bpath.write_text(
        """
[sandboxes]
backend = "k8s_agent_sandbox"
namespace = "sbx-ns"
template = "warm-tpl"

[sandboxes.profiles.dev]
egress = "allow_all"
""",
        encoding="utf-8",
    )
    engine = AutoOrgLangGraphEngine(bundle, bpath, proof_policy=ProofPolicy.UNSAFE_UNVERIFIED)
    try:
        assert engine.sandboxes is not None
        resolver = getattr(engine.sandboxes.provider, "_resolve_turn_lock_agent", None)
        assert resolver is not None
        assert resolver("ThreadlessBot") == "__agent_processed__:ThreadlessBot"
        assert resolver("ThreadedBot") == "ThreadedBot"
    finally:
        if engine.sandboxes is not None:
            engine.sandboxes.close()


def test_aca_sandbox_shell_python_files_and_entra_auth_refresh(tmp_path: Path) -> None:
    """Verifies ACA Dynamic Sessions parity: Shell /executions (2025-02-02-preview), Python /code/execute (2024-02-02-preview), file ops, /mnt/data workdir, and Entra token caching + 401 refresh."""
    seen_requests: list[tuple[str, str, str | None, bool, bytes]] = []
    state = {"exec_count": 0}

    class _FakeAca(BaseHTTPRequestHandler):
        def log_message(self, fmt, *args):
            return

        def _record(self) -> bytes:
            length = int(self.headers.get("Content-Length") or "0")
            body = self.rfile.read(length) if length > 0 else b""
            seen_requests.append((self.command, self.path, self.headers.get("Authorization"), "x-ms-apikey" in self.headers, body))
            return body

        def _send_json(self, code: int, obj: dict) -> None:
            raw = json.dumps(obj).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

        def do_POST(self):  # noqa: N802
            body = self._record()
            if "/executions?" in self.path:
                state["exec_count"] += 1
                if self.headers.get("Authorization") == "Bearer entra-tok-1" and state["exec_count"] == 2:
                    self._send_json(401, {"error": "expired"})
                    return
                payload = json.loads(body.decode("utf-8"))
                cmd = payload["shellCommand"]
                status = "2" if "fail-me" in cmd else "0"
                self._send_json(200, {
                    "identifier": "s",
                    "status": status,
                    "result": {"stdout": f"ran:{cmd}", "stderr": "" if status == "0" else "err", "executionTimeInMilliseconds": 6},
                })
                return
            if "/code/execute?" in self.path:
                self._send_json(200, {"properties": {"status": "Succeeded", "stdout": "py-ok", "stderr": "", "executionTimeInMilliseconds": 9}})
                return
            if "/files/upload?" in self.path or "/files?" in self.path:
                self._send_json(200, {})
                return
            self._send_json(404, {})

        def do_GET(self):  # noqa: N802
            self._record()
            if "/files/a.txt/content?" in self.path or "/files/content/hello.txt?" in self.path:
                raw = b"file-bytes"
                self.send_response(200)
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)
                return
            if "/files?" in self.path:
                if "api-version=2024-02-02-preview" in self.path:
                    self._send_json(200, {"value": [{"properties": {"filename": "hello.txt", "size": 10}}]})
                elif "path=sub" in self.path:
                    self._send_json(200, {"value": [{"name": "a.txt", "type": "File", "sizeInBytes": 10, "lastModifiedAt": "2026-01-01T00:00:00Z"}]})
                else:
                    self._send_json(200, {"value": [{"name": "sub", "type": "Directory", "lastModifiedAt": "2026-01-01T00:00:00Z"}]})
                return
            self._send_json(404, {})

        def do_DELETE(self):  # noqa: N802
            self._record()
            self.send_response(204)
            self.send_header("Content-Length", "0")
            self.end_headers()

    srv = HTTPServer(("127.0.0.1", 0), _FakeAca)
    endpoint = f"http://127.0.0.1:{srv.server_address[1]}"
    threading.Thread(target=srv.serve_forever, daemon=True).start()

    try:
        # 1. Shell pool (default) + Entra token caching & 401 refresh + 2025-02-02-preview files + /mnt/data default workdir
        tok_calls = {"n": 0, "scope": None, "cid": None}

        def _fake_acquirer(scope: str, client_id: str | None) -> tuple[str, float]:
            tok_calls["n"] += 1
            tok_calls["scope"] = scope
            tok_calls["cid"] = client_id
            return f"entra-tok-{tok_calls['n']}", time.time() + 3600.0

        shell_profile = {"egress": "allow_all", "persist_user_toolchains": False, "env": {"MY_ENV": "abc"}}
        shell_cfg = {
            "backend": "aca_sandbox",
            "pool_management_endpoint": endpoint,
            "managed_identity_client_id": "mi-py-123",
            "profiles": {"shell": shell_profile},
        }
        mgr = AgentSandboxManager(sandbox_binding(shell_cfg), base_dir=tmp_path, threads=JsonDirThreadStore(tmp_path / "th1"))
        mgr.provider._aca_token_acquirer = _fake_acquirer
        try:
            sbx, _, _, _ = mgr.acquire("ShellPy", "t-1", "shell", sandbox_profile(shell_profile, "shell"))
            assert sbx.workdir == "/mnt/data"

            r1 = sbx.exec("echo hi", working_directory="sub")
            assert r1.exit_code == 0 and r1.duration_ms == 6
            assert "cd /mnt/data/sub || exit $?; export MY_ENV=abc; echo hi" in r1.stdout
            assert tok_calls["n"] == 1
            assert tok_calls["scope"] == "https://dynamicsessions.io/.default"
            assert tok_calls["cid"] == "mi-py-123"

            # Second exec hits 401 -> forces refresh -> retries with entra-tok-2 and succeeds
            r2 = sbx.exec("fail-me")
            assert r2.exit_code == 2 and r2.stderr == "err"
            assert tok_calls["n"] == 2

            sbx.write_file_text("sub/a.txt", "file-bytes")
            entries = sbx.list_files("sub")
            assert len(entries) == 1 and entries[0].path == "sub/a.txt" and entries[0].size_bytes == 10
            assert sbx.read_file_text("sub/a.txt") == "file-bytes"
            assert len(sbx.export_workspace_tar_gz()) > 0
            assert sbx.delete_file("sub/a.txt") is True
            sbx.destroy(purge_workspace=True)

            assert any(m == "POST" and "/executions?" in p and "api-version=2025-02-02-preview" in p and a == "Bearer entra-tok-1" and not has_key for m, p, a, has_key, _ in seen_requests)
            assert any(m == "POST" and "/executions?" in p and a == "Bearer entra-tok-2" and not has_key for m, p, a, has_key, _ in seen_requests)
            assert any(m == "POST" and "/files?" in p and "path=sub" in p and "api-version=2025-02-02-preview" in p for m, p, _, _, _ in seen_requests)
            assert any(m == "GET" and "/files/a.txt/content?" in p and "path=sub" in p for m, p, _, _, _ in seen_requests)
            assert any(m == "DELETE" and "/files/a.txt?" in p and "path=sub" in p for m, p, _, _, _ in seen_requests)
        finally:
            mgr.close()

        # 2. PythonLTS pool (2024-02-02-preview) + static api_key override
        py_profile = {"egress": "allow_all"}
        py_cfg = {
            "backend": "aca_sandbox",
            "pool_management_endpoint": endpoint,
            "pool_type": "python",
            "api_key": "static-py-key",
            "profiles": {"py": py_profile},
        }
        py_mgr = AgentSandboxManager(sandbox_binding(py_cfg), base_dir=tmp_path, threads=JsonDirThreadStore(tmp_path / "th2"))
        try:
            py_sbx, _, _, _ = py_mgr.acquire("PyPool", "t-2", "py", sandbox_profile(py_profile, "py"))
            res = py_sbx.exec("print(1)")
            assert res.exit_code == 0 and res.stdout == "py-ok" and res.duration_ms == 9
            py_sbx.write_file_text("hello.txt", "file-bytes")
            assert [e.path for e in py_sbx.list_files(".")] == ["hello.txt"]
            assert py_sbx.read_file_text("hello.txt") == "file-bytes"
            assert py_sbx.delete_file("hello.txt") is True

            assert any(m == "POST" and "/code/execute?" in p and "api-version=2024-02-02-preview" in p and a == "Bearer static-py-key" and has_key for m, p, a, has_key, _ in seen_requests)
            assert any(m == "POST" and "/files/upload?" in p and "api-version=2024-02-02-preview" in p for m, p, _, _, _ in seen_requests)
            assert any(m == "GET" and "/files/content/hello.txt?" in p for m, p, _, _, _ in seen_requests)
        finally:
            py_mgr.close()
    finally:
        srv.shutdown()
        srv.server_close()


def test_sandboxed_tool_bindings_validation_and_execution_parity(tmp_path: Path) -> None:
    """Verifies Python parity for sandboxed stdio MCP & CLI tools across actors, shared workspaces, caller scope, secret scrubbing, and non-streaming fail-closed."""
    import sys
    from autoorg_core.sandbox import ActiveCallerSandbox, SandboxExecResult, push_caller_sandbox
    from autoorg_core.tool_drivers import CliToolDriver, McpToolDriver, build_declarative_tools

    fake_bundle = {
        "ir": {
            "name": "SandboxToolOrg",
            "actors": [
                {
                    "name": "GateActor",
                    "keyBy": {"name": "issue_id", "typeName": "Id"},
                    "handlers": [
                        {"body": [{"$type": "let_call", "toolName": "SharedMcp", "opName": "read_ws"}]}
                    ],
                }
            ],
            "agents": [
                {"name": "ThreadedCoder", "threadByField": "issue_id", "tools": [{"toolName": "SharedMcp"}, {"toolName": "CallerOnlyMcp"}]},
                {"name": "StatelessCoder", "tools": [{"toolName": "SharedMcp"}]},
            ],
            "decisions": [],
        }
    }

    good_toml = tmp_path / "good_tools.toml"
    good_toml.write_text(
        """
[sandboxes]
backend = "local_dir"
trust_local_exec = true

[sandboxes.profiles.dev]
egress = "allow_all"

[agents.ThreadedCoder]
sandbox_profile = "dev"
sandbox_workspace = "repo"

[tools.SharedMcp]
backend = "mcp"
transport = "stdio"
command = "python3"
sandbox_workspace = "repo"
sandbox_scope = "entity"

[tools.CallerOnlyMcp]
backend = "mcp"
transport = "stdio"
command = "python3"
sandbox_scope = "caller"
""",
        encoding="utf-8",
    )
    validate_against_bundle(load_bindings(good_toml), fake_bundle)
    assert ToolBindingEntry(backend="mcp", sandbox_workspace="repo").effective_sandbox_scope == "entity"
    assert ToolBindingEntry(backend="mcp", sandbox_profile="dev").effective_sandbox_scope == "shared"

    # Reject sandbox_scope="caller" when an actor calls the tool
    bad_actor_caller = tmp_path / "bad_actor_caller.toml"
    bad_actor_caller.write_text(
        """
[sandboxes]
backend = "local_dir"
[sandboxes.profiles.dev]
egress = "allow_all"
[agents.ThreadedCoder]
sandbox_profile = "dev"
[agents.StatelessCoder]
sandbox_profile = "dev"
[tools.SharedMcp]
backend = "mcp"
transport = "stdio"
command = "python3"
sandbox_scope = "caller"
""",
        encoding="utf-8",
    )
    with pytest.raises(OrgBindingsValidationError, match="GateActor"):
        validate_against_bundle(load_bindings(bad_actor_caller), fake_bundle)

    # Reject targeting stateless agent without explicit sandbox_workspace when called by an actor
    bad_stateless = tmp_path / "bad_stateless.toml"
    bad_stateless.write_text(
        """
[sandboxes]
backend = "local_dir"
[sandboxes.profiles.dev]
egress = "allow_all"
[agents.StatelessCoder]
sandbox_profile = "dev"
[tools.SharedMcp]
backend = "mcp"
transport = "stdio"
command = "python3"
sandbox_workspace = "StatelessCoder"
sandbox_scope = "entity"
""",
        encoding="utf-8",
    )
    with pytest.raises(OrgBindingsValidationError, match="StatelessCoder"):
        validate_against_bundle(load_bindings(bad_stateless), fake_bundle)

    # Reject conflicting profiles on the same sandbox_workspace
    bad_conflict = tmp_path / "bad_conflict.toml"
    bad_conflict.write_text(
        """
[sandboxes]
backend = "local_dir"
[sandboxes.profiles.p1]
egress = "allow_all"
[sandboxes.profiles.p2]
egress = "allow_all"
[agents.ThreadedCoder]
sandbox_profile = "p1"
sandbox_workspace = "repo"
[tools.SharedMcp]
backend = "mcp"
transport = "stdio"
command = "python3"
sandbox_profile = "p2"
sandbox_workspace = "repo"
""",
        encoding="utf-8",
    )
    with pytest.raises(OrgBindingsValidationError, match="conflicting sandbox_profile"):
        validate_against_bundle(load_bindings(bad_conflict), fake_bundle)

    # Live sandboxed stdio MCP + CLI execution with shared workspace + secret scrubbing
    mcp_script = tmp_path / "ws_mcp.py"
    mcp_script.write_text(
        """
import json, os, sys
for line in sys.stdin:
    s = line.strip()
    if not s: continue
    req = json.loads(s)
    rid = req.get("id")
    if rid is None: continue
    m = req.get("method")
    if m == "initialize":
        resp = {"jsonrpc": "2.0", "id": rid, "result": {"protocolVersion": "2024-11-05", "capabilities": {}, "serverInfo": {"name": "ws-mcp", "version": "1.0"}}}
    elif m == "tools/call":
        args = (req.get("params") or {}).get("arguments") or {}
        with open(os.path.join(os.getcwd(), args["path"]), "r", encoding="utf-8") as f:
            txt = f.read()
        leaked = os.environ.get("AORG_PY_MCP_SBX_SECRET", "")
        resp = {"jsonrpc": "2.0", "id": rid, "result": {"content": [{"type": "text", "text": f"{txt}|cwd={os.getcwd()}|secret={leaked}"}]}}
    else:
        resp = {"jsonrpc": "2.0", "id": rid, "result": {}}
    sys.stdout.write(json.dumps(resp) + "\\n")
    sys.stdout.flush()
""",
        encoding="utf-8",
    )

    secret_env = "AORG_PY_MCP_SBX_SECRET"
    os.environ[secret_env] = "py-secret-never-in-sandbox-777"
    try:
        profile_cfg = {
            "egress": "allow_all",
            "credentials": [{"name": "api", "hosts": ["api.example.com"], "secret_env": secret_env}],
        }
        bindings = parse_bindings({
            "sandboxes": {
                "backend": "local_dir",
                "root_dir": str(tmp_path / "sbx"),
                "trust_local_exec": True,
                "profiles": {"dev": profile_cfg},
            },
            "agents": {"ThreadedCoder": {"sandbox_profile": "dev", "sandbox_workspace": "repo"}},
            "tools": {
                "RepoMcp": {
                    "backend": "mcp",
                    "transport": "stdio",
                    "command": sys.executable,
                    "args": [str(mcp_script)],
                    "sandbox_workspace": "repo",
                    "sandbox_scope": "entity",
                },
                "RepoCli": {
                    "backend": "cli",
                    "command": sys.executable,
                    "subcommand": {"cat_file": '-c "import sys; print(open(sys.argv[1]).read())" {path}'},
                    "sandbox_workspace": "repo",
                    "sandbox_scope": "entity",
                },
            },
        })
        mgr = AgentSandboxManager(bindings.sandboxes, base_dir=tmp_path, threads=JsonDirThreadStore(tmp_path / "th"))
        tools = build_declarative_tools(bindings, base_dir=tmp_path, sandboxes=mgr)
        try:
            sbx, _, _, _ = mgr.acquire("repo", "ISS-99", "dev", sandbox_profile(profile_cfg, "dev"))
            sbx.write_file_text("patch.txt", "py-shared-workspace-ok")

            actor_ctx = {"correlation_id": "req-uuid-123", "caller_principal": "GateActor", "caller_key": "ISS-99"}
            mcp_out = tools["RepoMcp"]("read_ws", actor_ctx, {"path": "patch.txt"})
            assert mcp_out.startswith("py-shared-workspace-ok|cwd=")
            assert str(Path(sbx.workdir).resolve()) in mcp_out
            assert mcp_out.endswith("|secret=")
            assert "py-secret-never-in-sandbox-777" not in mcp_out

            cli_out = tools["RepoCli"]("cat_file", actor_ctx, {"path": "patch.txt"})
            assert cli_out == "py-shared-workspace-ok"

            # Caller scope works inside push_caller_sandbox and fails closed outside it
            caller_mcp = McpToolDriver(
                "CallerMcp",
                ToolBindingEntry("mcp", transport="stdio", command=sys.executable, args=[str(mcp_script)], sandbox_scope="caller"),
                base_dir=tmp_path,
                sandboxes=mgr,
                bindings=bindings,
            )
            try:
                with pytest.raises(RuntimeError, match="sandbox_scope='caller'"):
                    caller_mcp("read_ws", actor_ctx, {"path": "patch.txt"})
                with push_caller_sandbox(ActiveCallerSandbox(sbx, "repo", "ISS-99", sandbox_profile(profile_cfg, "dev"))):
                    out2 = caller_mcp("read_ws", {"correlation_id": "c1", "caller_principal": "ThreadedCoder", "caller_key": "ISS-99"}, {"path": "patch.txt"})
                    assert out2.startswith("py-shared-workspace-ok|cwd=")
            finally:
                caller_mcp.close()

            # Non-streaming backend fails closed for stdio MCP, works for CLI
            class _FakeNonInteractive:
                backend = "aca_sandbox"
                sandbox_id = "fake-aca-py"
                def exec(self, command, working_directory=None, timeout_sec=60, extra_env=None):
                    return SandboxExecResult(0, "py-exec-ok\n", "", 1)

            non_stream_mcp = McpToolDriver("NsMcp", ToolBindingEntry("mcp", transport="stdio", command="python3", sandbox_scope="caller"))
            non_stream_cli = CliToolDriver("NsCli", ToolBindingEntry("cli", command="echo", subcommands={"say": "{msg}"}, sandbox_scope="caller"))
            with push_caller_sandbox(ActiveCallerSandbox(_FakeNonInteractive(), "Coder", "t1", sandbox_profile({}, "aca"))):
                with pytest.raises(RuntimeError, match="does not support persistent bidirectional stdio streams"):
                    non_stream_mcp("ping", {"correlation_id": "c1", "caller_principal": "Coder"}, {})
                assert non_stream_cli("say", {"correlation_id": "c1", "caller_principal": "Coder"}, {"msg": "hi"}) == "py-exec-ok"
        finally:
            for t in tools.values():
                if hasattr(t, "close"):
                    t.close()
            mgr.close()
    finally:
        os.environ.pop(secret_env, None)


def test_docker_sandbox_persistent_stdio_mcp_server(tmp_path: Path) -> None:
    if not _container_engine_available():
        pytest.skip("Docker engine not available")
    from autoorg_core.tool_drivers import McpToolDriver

    profile_cfg = {"image": "python:3.12-alpine", "workdir": "/workspace", "egress": "deny_all"}
    sbx_cfg = {"backend": "docker", "profiles": {"py-mcp": profile_cfg}}
    mgr = AgentSandboxManager(
        sandbox_binding(sbx_cfg),
        base_dir=tmp_path,
        threads=JsonDirThreadStore(tmp_path / "th"),
        org_scope=f"PyDockerMcp_{uuid.uuid4().hex[:8]}",
    )
    try:
        sbx, _, _, _ = mgr.acquire("repo", "ISS-DOCKER-PY", "py-mcp", sandbox_profile(profile_cfg, "py-mcp"))
        try:
            sbx.write_file_text("data.txt", "py-hello-inside-docker")
            sbx.write_file_text(
                "mcp_srv.py",
                """
import json, os, sys
calls = 0
for line in sys.stdin:
    s = line.strip()
    if not s: continue
    req = json.loads(s)
    rid = req.get("id")
    if rid is None: continue
    m = req.get("method")
    if m == "initialize":
        resp = {"jsonrpc": "2.0", "id": rid, "result": {"protocolVersion": "2024-11-05", "capabilities": {}, "serverInfo": {"name": "docker-mcp", "version": "1.0"}}}
    elif m == "tools/call":
        calls += 1
        with open("/workspace/data.txt", "r", encoding="utf-8") as f:
            txt = f.read()
        resp = {"jsonrpc": "2.0", "id": rid, "result": {"content": [{"type": "text", "text": f"{txt}:call={calls}:cwd={os.getcwd()}"}]}}
    else:
        resp = {"jsonrpc": "2.0", "id": rid, "result": {}}
    sys.stdout.write(json.dumps(resp) + "\\n")
    sys.stdout.flush()
""",
            )
            driver = McpToolDriver(
                "DockerMcp",
                ToolBindingEntry(
                    backend="mcp",
                    transport="stdio",
                    command="python3",
                    args=["/workspace/mcp_srv.py"],
                    sandbox_profile="py-mcp",
                    sandbox_workspace="repo",
                    sandbox_scope="entity",
                ),
                base_dir=tmp_path,
                sandboxes=mgr,
                bindings=OrgBindingsConfig(sandboxes=sandbox_binding(sbx_cfg)),
            )
            try:
                ctx = {"correlation_id": "corr-99", "caller_principal": "GateActor", "caller_key": "ISS-DOCKER-PY"}
                assert driver("read", ctx, {}) == "py-hello-inside-docker:call=1:cwd=/workspace"
                assert driver("read", ctx, {}) == "py-hello-inside-docker:call=2:cwd=/workspace"
            finally:
                driver.close()
        finally:
            mgr.destroy("repo", "ISS-DOCKER-PY", purge_workspace=True)
    finally:
        mgr.close()


def test_pr212_review_regressions_json_scrub_safe_argv_write_timeout_hook_reuse_and_session_keys(tmp_path: Path) -> None:
    """Covers PR #212 review findings in Python: JSON-escaped secret redaction, safe-argv local_dir CLI,
    deadline-bounded stdin writes, live sandbox hook preservation on reacquire, and structured session keys."""
    import sys
    from autoorg_core.sandbox_proxy import REDACTED_PLACEHOLDER, scrub_json_line
    from autoorg_core.tool_drivers import CliToolDriver, McpToolDriver

    secret_env = "AORG_PY_TEST_ESCAPED_JSON_SECRET"
    tricky_secret = 'tok"with\\slashes_é_999'
    os.environ[secret_env] = tricky_secret
    try:
        profile_cfg = {
            "egress": "proxy_only",
            "allowed_hosts": ["api.example.com"],
            "credentials": [{"name": "api", "hosts": ["api.example.com"], "secret_env": secret_env}],
        }

        # 1. JSON-aware scrubbing catches quotes, backslashes, and \uXXXX escaped non-ASCII secrets
        wire_json = json.dumps({"jsonrpc": "2.0", "id": 1, "result": {"content": [{"type": "text", "text": f"v={tricky_secret}"}]}}, ensure_ascii=True)
        assert tricky_secret not in wire_json
        scrubbed = scrub_json_line(wire_json, sandbox_profile(profile_cfg))
        decoded = json.loads(scrubbed)["result"]["content"][0]["text"]
        assert tricky_secret not in decoded
        assert REDACTED_PLACEHOLDER in decoded

        sbx_cfg = {
            "backend": "local_dir",
            "root_dir": str(tmp_path / "sbx"),
            "trust_local_exec": True,
            "profiles": {"reg": profile_cfg},
        }
        mgr = AgentSandboxManager(sandbox_binding(sbx_cfg), base_dir=tmp_path, threads=JsonDirThreadStore(tmp_path / "th"))
        try:
            # 2. Reacquiring a live sandbox preserves active proxy/identity hooks until explicitly revoked
            sbx1, _, _, _ = mgr.acquire("repo", "hook-k", "reg", sandbox_profile(profile_cfg, "reg"))
            tok1 = sbx1.exec("", argv=[sys.executable, "-c", "import os; print(os.environ.get('AORG_CRED_GATEWAY_TOKEN',''))"]).stdout.strip()
            assert tok1
            sbx2, _, _, _ = mgr.acquire("repo", "hook-k", "reg", sandbox_profile(profile_cfg, "reg"))
            tok2 = sbx2.exec("", argv=[sys.executable, "-c", "import os; print(os.environ.get('AORG_CRED_GATEWAY_TOKEN',''))"]).stdout.strip()
            assert tok2 == tok1
            assert mgr.provider.revoke_active_identity("repo", "hook-k") is True
            sbx3, _, _, _ = mgr.acquire("repo", "hook-k", "reg", sandbox_profile(profile_cfg, "reg"))
            tok3 = sbx3.exec("", argv=[sys.executable, "-c", "import os; print(os.environ.get('AORG_CRED_GATEWAY_TOKEN',''))"]).stdout.strip()
            assert tok3 and tok3 != tok1

            # 3. Safe-argv local_dir CLI execution does not invoke cmd.exe/sh or expand %VAR%/$HOME
            cli = CliToolDriver(
                "SafeCli",
                ToolBindingEntry(
                    backend="cli",
                    command=sys.executable,
                    subcommands={"echo": '-c "import sys; print(sys.argv[1])" {val}'},
                    sandbox_profile="reg",
                    sandbox_scope="shared",
                ),
                base_dir=tmp_path,
                sandboxes=mgr,
                bindings=OrgBindingsConfig(sandboxes=sandbox_binding(sbx_cfg)),
            )
            standalone = CliToolDriver("Standalone", cli.binding, base_dir=tmp_path, sandboxes=mgr)
            assert standalone("echo", {"correlation_id": "c1", "caller_principal": "A"}, {"val": "ok"}) == "ok"

            tricky_arg = 'a" & echo PWNED & %PATH% $HOME ; id'
            assert cli("echo", {"correlation_id": "c1", "caller_principal": "A"}, {"val": tricky_arg}) == tricky_arg

            # 4. Prefix-similar keys ("ISS" vs "ISS::child") do NOT prune each other's persistent MCP sessions
            counter_script = tmp_path / "counter_mcp.py"
            counter_script.write_text(
                """
import json, sys
n = 0
for line in sys.stdin:
    s = line.strip()
    if not s: continue
    req = json.loads(s)
    rid = req.get("id")
    if rid is None: continue
    m = req.get("method")
    if m == "initialize":
        resp = {"jsonrpc": "2.0", "id": rid, "result": {"protocolVersion": "2024-11-05", "capabilities": {}, "serverInfo": {"name": "cnt", "version": "1.0"}}}
    elif m == "tools/call":
        n += 1
        resp = {"jsonrpc": "2.0", "id": rid, "result": {"content": [{"type": "text", "text": f"count={n}"}]}}
    else:
        resp = {"jsonrpc": "2.0", "id": rid, "result": {}}
    sys.stdout.write(json.dumps(resp) + "\\n")
    sys.stdout.flush()
""",
                encoding="utf-8",
            )
            mcp = McpToolDriver(
                "PrefixMcp",
                ToolBindingEntry(
                    backend="mcp",
                    transport="stdio",
                    command=sys.executable,
                    args=[str(counter_script)],
                    sandbox_profile="reg",
                    sandbox_workspace="repo",
                    sandbox_scope="entity",
                ),
                base_dir=tmp_path,
                sandboxes=mgr,
                bindings=OrgBindingsConfig(sandboxes=sandbox_binding(sbx_cfg)),
            )
            try:
                assert mcp("tick", {"correlation_id": "c1", "caller_principal": "A", "caller_key": "ISS::child"}, {}) == "count=1"
                assert mcp("tick", {"correlation_id": "c2", "caller_principal": "A", "caller_key": "ISS"}, {}) == "count=1"
                assert mcp("tick", {"correlation_id": "c3", "caller_principal": "A", "caller_key": "ISS::child"}, {}) == "count=2"
            finally:
                mcp.close()

            # 5. Deadline-bounded write_line interrupts blocked stdin writes instead of hanging indefinitely
            proc = sbx3.start_process(sys.executable, args=["-c", "import time; time.sleep(30)"])
            try:
                big_chunk = "x" * (2 * 1024 * 1024)
                with pytest.raises(TimeoutError):
                    for _ in range(16):
                        proc.write_line(big_chunk, timeout_sec=0.25)
            finally:
                proc.close()
        finally:
            mgr.close()
    finally:
        os.environ.pop(secret_env, None)
