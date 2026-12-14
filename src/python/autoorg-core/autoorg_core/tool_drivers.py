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
from typing import Any, Callable
from urllib.request import Request, urlopen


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


class McpToolDriver:
    """Persistent JSON-RPC 2.0 MCP client supporting `stdio` and Streamable `http` transports."""

    def __init__(self, tool_name: str, cfg: dict[str, Any], base_dir: Path | None = None):
        self.tool_name = tool_name
        self.cfg = cfg
        self.base_dir = base_dir
        self._lock = threading.Lock()
        self._proc: subprocess.Popen[str] | None = None
        self._next_id = 0
        self._initialized = False
        self._http_session_id: str | None = None
        self._op_map: dict[str, str] = dict(cfg.get("map") or {})

    def __call__(self, op_name: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        remote_name = self._op_map.get(op_name, op_name)
        transport = str(self.cfg.get("transport") or ("http" if self.cfg.get("url") else "stdio")).lower()
        clean_args = {k: v for k, v in args.items() if v is not None}
        with self._lock:
            if transport == "http":
                return self._invoke_http(remote_name, clean_args)
            return self._invoke_stdio(remote_name, clean_args)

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


class CliToolDriver:
    """Safe-argv CLI tool adapter (`backend = "cli"`). Never uses `shell=True`."""

    def __init__(self, tool_name: str, cfg: dict[str, Any], base_dir: Path | None = None):
        self.tool_name = tool_name
        self.cfg = cfg
        self.base_dir = base_dir
        self._subcommands: dict[str, str] = dict(cfg.get("subcommand") or {})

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
) -> dict[str, Callable[[str, dict[str, Any], dict[str, Any]], Any]]:
    tools_cfg = bindings.get("tools") or {}
    out: dict[str, Callable[[str, dict[str, Any], dict[str, Any]], Any]] = {}
    for name, entry in tools_cfg.items():
        if not isinstance(entry, dict):
            continue
        backend = str(entry.get("backend") or "native").lower()
        if backend == "mcp":
            out[name] = McpToolDriver(name, entry, base_dir)
        elif backend == "cli":
            out[name] = CliToolDriver(name, entry, base_dir)
    return out
