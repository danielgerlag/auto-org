"""
Generic declarative tool adapters (`mcp` and `cli`) for `[tools.<Name>]` bindings in `aorg.<env>.toml`.
Mirrors AutoOrg.Runtime.Foundry's `McpToolAdapter` and `CliToolAdapter` with strict capability jailing and zero shell invocation.
"""
from __future__ import annotations

import json
import os
from pathlib import Path
import re
import shlex
import subprocess
import threading
import time
from typing import Any, Callable
from urllib.request import Request, urlopen

from .bindings import effective_tool_sandbox_scope, resolve_tool_sandbox_profile, tool_uses_sandbox
from .sandbox import get_caller_sandbox


def _acquire_tool_sandbox(
    tool_name: str,
    cfg: dict[str, Any],
    ctx: dict[str, Any],
    sandboxes: Any,
    bindings: dict[str, Any] | None,
) -> tuple[Any, str, str, bool]:
    scope = effective_tool_sandbox_scope(cfg) or "shared"
    if scope == "caller":
        active = get_caller_sandbox()
        if active is None:
            raise RuntimeError(
                f"Tool '{tool_name}' is configured with sandbox_scope='caller' and requires an active calling agent sandbox "
                f"(caller='{ctx.get('caller_principal', '')}')."
            )
        return active.sandbox, active.owner_name, active.lease_key, False

    if sandboxes is None:
        raise RuntimeError(
            f"Tool '{tool_name}' requires sandbox execution, but no AgentSandboxManager is configured on this runtime."
        )

    resolved = resolve_tool_sandbox_profile(bindings, cfg) if bindings is not None else None
    if resolved is None:
        pname = str(cfg.get("sandbox_profile") or "").strip()
        profiles = (getattr(sandboxes, "cfg", None) or {}).get("profiles") or {}
        if pname and isinstance(profiles.get(pname), dict):
            resolved = (pname, profiles[pname])
    if resolved is None:
        raise RuntimeError(
            f"Tool '{tool_name}' could not resolve sandbox_profile '{cfg.get('sandbox_profile') or '(inherited)'}' under [sandboxes.profiles.*]."
        )

    profile_name, profile_cfg = resolved
    ws = str(cfg.get("sandbox_workspace") or "").strip()
    owner = ws if ws else f"__tool__:{tool_name}"
    if scope == "shared":
        key = "default"
    elif scope == "correlation":
        key = str(ctx.get("correlation_id") or "").strip() or "default"
    elif scope == "entity":
        key = str(ctx.get("caller_key") or "").strip() or str(ctx.get("correlation_id") or "").strip() or "default"
    else:
        raise RuntimeError(f"Unsupported sandbox_scope '{scope}' on tool '{tool_name}'.")

    sandboxes.begin_turn(owner, key)
    try:
        sbx, _lease, _created, _hydrated = sandboxes.acquire(owner, key, profile_name, profile_cfg)
        return sbx, owner, key, True
    except Exception:
        sandboxes.end_turn(owner, key)
        raise


def _expand_tokens(s: str, base_dir: Path | None) -> str:
    if base_dir is None:
        return s
    return s.replace("${BINDINGS_DIR}", str(base_dir))


_PLACEHOLDER_RE = re.compile(r"\{([A-Za-z_][A-Za-z0-9_]*)\}")
_NUMERIC_RE = re.compile(r"-?\d+(\.\d+)?")


def _substitute_template_token(template: str, values: dict[str, str]) -> str:
    """Fills `{name}` placeholders in one pass, so substituted values are never re-scanned for
    placeholders. Rejects a substitution that turns a non-option template token into an
    option-looking argument (e.g. `{path}` -> `--output=/etc/x`); negative numbers stay allowed."""
    out = _PLACEHOLDER_RE.sub(lambda m: values.get(m.group(1), m.group(0)), template)
    if out.startswith("-") and not template.startswith("-") and not _NUMERIC_RE.fullmatch(out):
        raise ValueError(f"CLI argument {out!r} from template {template!r} would be parsed as an option.")
    return out


def _resolve_cwd(cwd: str | None, base_dir: Path | None) -> str:
    if not cwd:
        return str(base_dir) if base_dir is not None else os.getcwd()
    p = Path(_expand_tokens(cwd, base_dir))
    if not p.is_absolute() and base_dir is not None:
        p = (base_dir / p).resolve()
    p.mkdir(parents=True, exist_ok=True)
    return str(p)


class _SandboxMcpSession:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.proc: Any = None
        self.initialized = False
        self.next_id = 0

    def reset(self) -> None:
        self.initialized = False
        p = self.proc
        self.proc = None
        if p is not None:
            try:
                p.close()
            except Exception:
                pass


class McpToolDriver:
    """Persistent JSON-RPC 2.0 MCP client supporting `stdio` (host or sandboxed) and Streamable `http` transports."""

    def __init__(
        self,
        tool_name: str,
        cfg: dict[str, Any],
        base_dir: Path | None = None,
        *,
        sandboxes: Any = None,
        bindings: dict[str, Any] | None = None,
    ):
        self.tool_name = tool_name
        self.cfg = cfg
        self.base_dir = base_dir
        self._sandboxes = sandboxes
        self._bindings = bindings
        self._lock = threading.Lock()
        self._sandbox_sessions_lock = threading.Lock()
        self._sandbox_sessions: dict[tuple[str, str, str], _SandboxMcpSession] = {}
        self._proc: subprocess.Popen[str] | None = None
        self._next_id = 0
        self._initialized = False
        self._http_session_id: str | None = None
        self._op_map: dict[str, str] = dict(cfg.get("map") or {})

    def attach_sandbox_manager(self, sandboxes: Any, bindings: dict[str, Any] | None) -> None:
        self._sandboxes = sandboxes
        self._bindings = bindings

    def __call__(self, op_name: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        remote_name = self._op_map.get(op_name, op_name)
        transport = str(self.cfg.get("transport") or ("http" if self.cfg.get("url") else "stdio")).lower()
        clean_args = {k: v for k, v in args.items() if v is not None}
        if tool_uses_sandbox(self.cfg):
            if transport != "stdio":
                raise RuntimeError(
                    f"MCP tool '{self.tool_name}' only supports sandbox execution with transport='stdio' (got '{transport}')."
                )
            return self._invoke_sandboxed_stdio(remote_name, ctx, clean_args)
        with self._lock:
            if transport == "http":
                return self._invoke_http(remote_name, clean_args)
            return self._invoke_stdio(remote_name, clean_args)

    def _invoke_sandboxed_stdio(self, remote_name: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        sbx, owner, key, entered_turn = _acquire_tool_sandbox(
            self.tool_name, self.cfg, ctx, self._sandboxes, self._bindings
        )
        try:
            start_fn = getattr(sbx, "start_process", None)
            if not callable(start_fn):
                raise RuntimeError(
                    f"MCP stdio tool '{self.tool_name}' cannot execute inside sandbox backend '{getattr(sbx, 'backend', 'unknown')}' "
                    "because it does not support persistent bidirectional stdio streams. "
                    "Use transport='http' or a streaming sandbox backend (docker, k8s_agent_sandbox, local_dir)."
                )
            session_key = (owner, key, sbx.sandbox_id)
            to_dispose: list[_SandboxMcpSession] = []
            with self._sandbox_sessions_lock:
                stale_keys = [
                    k for k, s in self._sandbox_sessions.items()
                    if k != session_key and (
                        (k[0] == owner and k[1] == key)
                        or (s.proc is not None and s.proc.has_exited and not s.lock.locked())
                    )
                ]
                for sk in stale_keys:
                    removed = self._sandbox_sessions.pop(sk, None)
                    if removed is not None:
                        to_dispose.append(removed)
                session = self._sandbox_sessions.get(session_key)
                if session is None:
                    session = _SandboxMcpSession()
                    self._sandbox_sessions[session_key] = session

            for removed in to_dispose:
                with removed.lock:
                    removed.reset()

            timeout = max(5, int(self.cfg.get("timeout_sec") or 120))
            with session.lock:
                self._ensure_sandbox_session(session, sbx, timeout)
                session.next_id += 1
                req_id = session.next_id
                try:
                    resp = self._send_sandbox_req(
                        session,
                        {
                            "jsonrpc": "2.0",
                            "id": req_id,
                            "method": "tools/call",
                            "params": {"name": remote_name, "arguments": args},
                        },
                        req_id,
                        timeout,
                    )
                except Exception:
                    # Transport/timeout/framing failure may leave the stdio pipe desynchronized or wedged; reset cleanly.
                    session.reset()
                    raise
                return self._extract_result(resp, remote_name)
        finally:
            if entered_turn and self._sandboxes is not None:
                self._sandboxes.end_turn(owner, key, touch_lease=True)

    def _ensure_sandbox_session(self, session: _SandboxMcpSession, sbx: Any, timeout: int) -> None:
        if session.initialized and session.proc is not None and not session.proc.has_exited:
            return
        session.reset()
        cmd = self.cfg.get("command")
        if not cmd:
            raise ValueError(f"MCP stdio tool '{self.tool_name}' requires 'command' in bindings.")
        expanded_cmd = _expand_tokens(str(cmd), self.base_dir)
        expanded_args = [_expand_tokens(str(a), self.base_dir) for a in (self.cfg.get("args") or [])]
        extra_env = {str(k): str(v) for k, v in (self.cfg.get("env") or {}).items()} or None
        session.proc = sbx.start_process(
            expanded_cmd,
            args=expanded_args,
            working_directory=self.cfg.get("cwd"),
            extra_env=extra_env,
        )
        try:
            session.next_id += 1
            init_id = session.next_id
            init_resp = self._send_sandbox_req(
                session,
                {
                    "jsonrpc": "2.0",
                    "id": init_id,
                    "method": "initialize",
                    "params": {
                        "protocolVersion": "2024-11-05",
                        "capabilities": {},
                        "clientInfo": {"name": "auto-org-langgraph", "version": "1.0.0"},
                    },
                },
                init_id,
                timeout,
            )
            if "error" in init_resp:
                raise RuntimeError(f"MCP stdio server '{self.tool_name}' initialize error: {init_resp['error']}")
            session.proc.write_line(
                json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized"}),
                timeout_sec=float(timeout),
            )
            session.initialized = True
        except Exception:
            session.reset()
            raise

    def _send_sandbox_req(self, session: _SandboxMcpSession, payload: dict[str, Any], expected_id: int, timeout: int) -> dict[str, Any]:
        assert session.proc is not None
        deadline = time.monotonic() + float(timeout)
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError(f"Sandboxed MCP server for '{self.tool_name}' timed out after {timeout}s.")
        session.proc.write_line(json.dumps(payload), timeout_sec=remaining)
        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError(f"Sandboxed MCP server for '{self.tool_name}' timed out after {timeout}s.")
            line = session.proc.read_line(timeout_sec=remaining)
            if line is None:
                raise RuntimeError(f"Sandboxed MCP server for '{self.tool_name}' closed stdout unexpectedly.")
            s = line.strip()
            if not s.startswith("{"):
                continue
            obj = json.loads(s)
            if obj.get("id") == expected_id:
                return obj

    def _ensure_stdio(self) -> None:
        if self._initialized and self._proc is not None and self._proc.poll() is None:
            return
        self.close()
        cmd = self.cfg.get("command")
        if not cmd:
            raise ValueError(f"MCP stdio tool '{self.tool_name}' requires 'command' in bindings.")
        argv = [_expand_tokens(str(cmd), self.base_dir)] + [
            _expand_tokens(str(a), self.base_dir) for a in (self.cfg.get("args") or [])
        ]
        env = os.environ.copy()
        for k, v in (self.cfg.get("env") or {}).items():
            env[str(k)] = str(v)

        self._proc = subprocess.Popen(
            argv,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            text=True,
            encoding="utf-8",
            cwd=_resolve_cwd(self.cfg.get("cwd"), self.base_dir),
            env=env,
        )
        self._next_id += 1
        init_id = self._next_id
        self._send_stdio_req({
            "jsonrpc": "2.0",
            "id": init_id,
            "method": "initialize",
            "params": {
                "protocolVersion": "2024-11-05",
                "capabilities": {},
                "clientInfo": {"name": "auto-org-langgraph", "version": "1.0.0"},
            },
        }, init_id)
        assert self._proc.stdin is not None
        self._proc.stdin.write(json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized"}) + "\n")
        self._proc.stdin.flush()
        self._initialized = True

    def _send_stdio_req(self, payload: dict[str, Any], expected_id: int) -> dict[str, Any]:
        assert self._proc is not None and self._proc.stdin is not None and self._proc.stdout is not None
        self._proc.stdin.write(json.dumps(payload) + "\n")
        self._proc.stdin.flush()
        while True:
            line = self._proc.stdout.readline()
            if not line:
                raise RuntimeError(f"MCP server for '{self.tool_name}' closed stdout unexpectedly.")
            s = line.strip()
            if not s.startswith("{"):
                continue
            obj = json.loads(s)
            if obj.get("id") == expected_id:
                return obj

    def _invoke_stdio(self, remote_name: str, args: dict[str, Any]) -> str:
        self._ensure_stdio()
        self._next_id += 1
        req_id = self._next_id
        resp = self._send_stdio_req({
            "jsonrpc": "2.0",
            "id": req_id,
            "method": "tools/call",
            "params": {"name": remote_name, "arguments": args},
        }, req_id)
        return self._extract_result(resp, remote_name)

    def _invoke_http(self, remote_name: str, args: dict[str, Any]) -> str:
        url = str(self.cfg.get("url") or "")
        if not url:
            raise ValueError(f"MCP http tool '{self.tool_name}' requires 'url' in bindings.")
        timeout = int(self.cfg.get("timeout_sec") or 120)
        if not self._initialized:
            self._next_id += 1
            self._send_http_rpc(url, {
                "jsonrpc": "2.0",
                "id": self._next_id,
                "method": "initialize",
                "params": {
                    "protocolVersion": "2024-11-05",
                    "capabilities": {},
                    "clientInfo": {"name": "auto-org-langgraph", "version": "1.0.0"},
                },
            }, timeout)
            self._initialized = True
        self._next_id += 1
        resp = self._send_http_rpc(url, {
            "jsonrpc": "2.0",
            "id": self._next_id,
            "method": "tools/call",
            "params": {"name": remote_name, "arguments": args},
        }, timeout)
        return self._extract_result(resp, remote_name)

    def _send_http_rpc(self, url: str, payload: dict[str, Any], timeout: int) -> dict[str, Any]:
        headers = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream"}
        if self._http_session_id:
            headers["Mcp-Session-Id"] = self._http_session_id
        req = Request(url, data=json.dumps(payload).encode("utf-8"), headers=headers, method="POST")
        with urlopen(req, timeout=timeout) as r:
            sid = r.headers.get("Mcp-Session-Id")
            if sid:
                self._http_session_id = sid
            body = r.read().decode("utf-8").strip()
        if not body.startswith("{"):
            data_lines = [ln[5:].strip() for ln in body.splitlines() if ln.strip().startswith("data:")]
            body = data_lines[-1] if data_lines else body
        return json.loads(body)

    def _extract_result(self, resp: dict[str, Any], remote_name: str) -> str:
        if "error" in resp:
            raise RuntimeError(f"MCP tool '{self.tool_name}.{remote_name}' error: {resp['error']}")
        result = resp.get("result")
        if not isinstance(result, dict):
            return json.dumps(result)
        parts: list[str] = []
        content = result.get("content")
        if isinstance(content, list):
            for item in content:
                if isinstance(item, dict) and "text" in item:
                    parts.append(str(item["text"]))
                else:
                    parts.append(json.dumps(item))
        else:
            parts.append(json.dumps(result))
        text = "\n".join(parts)
        if result.get("isError"):
            raise RuntimeError(f"MCP tool '{self.tool_name}.{remote_name}' returned error: {text}")
        return text

    def close(self) -> None:
        self._initialized = False
        if self._proc is not None:
            try:
                self._proc.terminate()
                self._proc.wait(timeout=3)
            except Exception:
                try:
                    self._proc.kill()
                except Exception:
                    pass
            self._proc = None
        with self._sandbox_sessions_lock:
            for session in self._sandbox_sessions.values():
                session.reset()
            self._sandbox_sessions.clear()


class CliToolDriver:
    """Safe-argv CLI tool adapter (`backend = "cli"`). Never uses `shell=True` on host; supports optional sandbox execution."""

    def __init__(
        self,
        tool_name: str,
        cfg: dict[str, Any],
        base_dir: Path | None = None,
        *,
        sandboxes: Any = None,
        bindings: dict[str, Any] | None = None,
    ):
        self.tool_name = tool_name
        self.cfg = cfg
        self.base_dir = base_dir
        self._sandboxes = sandboxes
        self._bindings = bindings
        self._subcommands: dict[str, str] = dict(cfg.get("subcommand") or {})

    def attach_sandbox_manager(self, sandboxes: Any, bindings: dict[str, Any] | None) -> None:
        self._sandboxes = sandboxes
        self._bindings = bindings

    def __call__(self, op_name: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        cmd = self.cfg.get("command")
        if not cmd:
            raise ValueError(f"CLI tool '{self.tool_name}' requires 'command' in bindings.")

        values = {k: "" if v is None else str(v) for k, v in args.items()}
        values["correlation_id"] = str(ctx.get("correlation_id", ""))
        values["caller"] = str(ctx.get("caller_principal", ""))

        def sub(tok: str) -> str:
            return _substitute_template_token(_expand_tokens(tok, self.base_dir), values)

        argv = [_expand_tokens(str(cmd), self.base_dir)] + [sub(str(a)) for a in (self.cfg.get("args") or [])]
        if op_name in self._subcommands:
            argv.extend(sub(t) for t in shlex.split(str(self._subcommands[op_name])))
        else:
            argv.append(op_name)
            for k, v in args.items():
                if v is None:
                    continue
                argv.extend([f"--{k.replace('_', '-')}", str(v)])

        if tool_uses_sandbox(self.cfg):
            sbx, owner, key, entered_turn = _acquire_tool_sandbox(
                self.tool_name, self.cfg, ctx, self._sandboxes, self._bindings
            )
            try:
                is_local_dir = str(getattr(sbx, "backend", "")).lower() == "local_dir"
                quoted_cmd = " ".join(shlex.quote(a) for a in argv)
                extra_env = {str(k): str(v) for k, v in (self.cfg.get("env") or {}).items()} or None
                timeout = max(5, int(self.cfg.get("timeout_sec") or 120))
                if is_local_dir:
                    res = sbx.exec(
                        quoted_cmd,
                        working_directory=self.cfg.get("cwd"),
                        timeout_sec=timeout,
                        extra_env=extra_env,
                        argv=argv,
                    )
                else:
                    res = sbx.exec(
                        quoted_cmd,
                        working_directory=self.cfg.get("cwd"),
                        timeout_sec=timeout,
                        extra_env=extra_env,
                    )
                if getattr(res, "timed_out", False):
                    raise TimeoutError(f"Sandboxed CLI tool '{self.tool_name}.{op_name}' timed out after {timeout}s.")
                if int(getattr(res, "exit_code", 0)) != 0:
                    raise RuntimeError(
                        f"Sandboxed CLI tool '{self.tool_name}.{op_name}' exited {res.exit_code}: {str(getattr(res, 'stderr', '')).strip()}"
                    )
                return str(getattr(res, "stdout", "")).strip()
            finally:
                if entered_turn and self._sandboxes is not None:
                    self._sandboxes.end_turn(owner, key)

        env = os.environ.copy()
        for k, v in (self.cfg.get("env") or {}).items():
            env[str(k)] = str(v)

        proc = subprocess.run(
            argv,
            cwd=_resolve_cwd(self.cfg.get("cwd"), self.base_dir),
            env=env,
            capture_output=True,
            text=True,
            timeout=int(self.cfg.get("timeout_sec") or 120),
            shell=False,
        )
        if proc.returncode != 0:
            raise RuntimeError(f"CLI tool '{self.tool_name}.{op_name}' exited {proc.returncode}: {proc.stderr.strip()}")
        return proc.stdout.strip()


def build_declarative_tools(
    bindings: dict[str, Any],
    base_dir: Path | None = None,
    *,
    sandboxes: Any = None,
) -> dict[str, Callable[[str, dict[str, Any], dict[str, Any]], Any]]:
    tools_cfg = bindings.get("tools") or {}
    out: dict[str, Callable[[str, dict[str, Any], dict[str, Any]], Any]] = {}
    for name, entry in tools_cfg.items():
        if not isinstance(entry, dict):
            continue
        backend = str(entry.get("backend") or "native").lower()
        if backend == "mcp":
            out[name] = McpToolDriver(name, entry, base_dir, sandboxes=sandboxes, bindings=bindings)
        elif backend == "cli":
            out[name] = CliToolDriver(name, entry, base_dir, sandboxes=sandboxes, bindings=bindings)
    return out
