"""The typed bindings model: one parse, with errors that name the key."""
from contextlib import contextmanager
from dataclasses import FrozenInstanceError
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import threading
from urllib.error import HTTPError

import pytest

from autoorg_core import register_memory_backend
from autoorg_core.bindings import OrgBindingsValidationError, SectionReader, ToolBindingEntry, load_bindings, parse_bindings, validate_tunables
from autoorg_core.memory_backends import InMemoryStoreBackend, ScopedMemoryBroker
from autoorg_core.sandbox import create_sandbox_provider, register_sandbox_provider
from autoorg_core.tool_drivers import McpToolDriver


def _load(tmp_path, text):
    path = tmp_path / "bindings.toml"
    path.write_text(text, encoding="utf-8")
    return load_bindings(path)


@pytest.mark.parametrize("table,message", [
    ({"models": {"tiers": {"fast": {"deployment": 5}}}}, r"\[models\.tiers\.fast\]\.deployment must be a string \(got a number\)"),
    ({"judges": {"decision_tiers": {"j": {"output_usd_per_1m": -1}}}}, r"\[judges\.decision_tiers\.j\]\.output_usd_per_1m .*>= 0"),
    ({"tools": {"Api": {"timeout_sec": "soon"}}}, r"\[tools\.Api\]\.timeout_sec must be an integer >= 0 \(got 'soon'\)"),
    ({"tools": {"Api": {"timeout_sec": True}}}, r"\[tools\.Api\]\.timeout_sec must be an integer"),
    ({"tools": {"Api": {"timeout_sec": 2**31}}}, r"\[tools\.Api\]\.timeout_sec must be an integer in \[0, 2147483647\]"),
    ({"tools": {"Api": {"args": "one two"}}}, r"\[tools\.Api\]\.args must be an array of strings"),
    ({"tools": {"Api": {"env": {"A": ["x"]}}}}, r"\[tools\.Api\]\.env\.A must be a string"),
    ({"copilot": {"use_logged_in_user": "maybe"}}, r"\[copilot\]\.use_logged_in_user must be true or false"),
    ({"server": {"cluster_forward_timeout_sec": 0}}, r"\[server\]\.cluster_forward_timeout_sec must be a finite number > 0"),
    ({"threads": {"backend": " "}}, r"\[threads\]\.backend cannot be empty"),
    ({"threads": {"compaction": {"trigger_ratio": 1.5}}}, r"\[threads\.compaction\]\.trigger_ratio .*in \(0\.0, 1\.0\]"),
    ({"sandboxes": {"profiles": {"dev": {"egress": "open"}}}}, r"\[sandboxes\.profiles\.dev\]\.egress must be one of"),
    ({"sandboxes": {"profiles": {"dev": {"seed_files": [{"dest": "/x"}]}}}}, r"\[\[sandboxes\.profiles\.dev\.seed_files\]\] requires"),
    ({"mcp_server": {"tools": {"ask": {"target": "Desk"}}}}, r"\[mcp_server\.tools\.ask\]\.message is required"),
    ({"tools": ["Api"]}, r"\[tools\] must be a table"),
])
def test_an_invalid_value_fails_at_load_and_names_its_section_and_key(table, message):
    with pytest.raises(OrgBindingsValidationError, match=message):
        parse_bindings(table)


def test_text_is_normalized_and_quoted_numbers_are_converted_once(tmp_path, monkeypatch):
    monkeypatch.setenv("AORG_TEST_TIMEOUT", "45")
    monkeypatch.setenv("AORG_TEST_MODEL", "gpt-x")
    bindings = _load(tmp_path, """
[models.tiers.worker]
provider = " DeepAgents "
backend_provider = "BEDROCK"
deployment = "${AORG_TEST_MODEL}"
input_usd_per_1m = "1.5"
[tools.Api]
backend = "MCP"
url = " https://tools.example "
timeout_sec = "${AORG_TEST_TIMEOUT}"
env.DEBUG = true
[Foundry]
endpoint = "https://foundry.example"
api_key = "${AORG_TEST_UNSET}"
""")
    tier, tool = bindings.require_model_tier("worker"), bindings.tools["Api"]
    assert (tier.provider, tier.model_provider, tier.deployment, tier.input_usd_per_1m) == ("deepagents", "bedrock", "gpt-x", 1.5)
    assert (tool.backend, tool.effective_transport, tool.url, tool.timeout_seconds) == ("mcp", "http", "https://tools.example", 45)
    assert tool.env == {"DEBUG": "true"}
    assert bindings.provider_value("foundry", "endpoint") == "https://foundry.example"
    assert bindings.provider_value("foundry", "api_key") is None


def test_entries_cannot_be_changed_even_through_the_table_they_came_from():
    table = {"models": {"tiers": {"fast": {"deployment": "m", "custom": {"list": [1]}}}}, "tools": {"Api": {"env": {"A": "1"}}}}
    bindings = parse_bindings(table)
    table["models"]["tiers"]["fast"]["custom"]["list"].append(2)
    assert bindings.model_tiers["fast"].extra == {"custom": {"list": (1,)}}
    with pytest.raises(FrozenInstanceError):
        bindings.model_tiers["fast"].deployment = "other"
    with pytest.raises(TypeError):
        bindings.model_tiers["slow"] = bindings.model_tiers["fast"]
    with pytest.raises(TypeError):
        bindings.tools["Api"].env["A"] = "2"


def test_secrets_stay_out_of_repr_and_error_messages():
    secret = "s3cr3t-value"
    bindings = parse_bindings({
        "foundry": {"api_key": secret},
        "actors": {"backend": "custom", "connection_string": secret},
        "checkpointer": {"backend": "postgres", "connection_string": secret},
        "copilot": {"github_token": secret},
        "server": {"admin_api_key": secret, "egress_webhook_url": f"https://hooks.example/{secret}"},
        "tools": {"Api": {"url": f"https://x?key={secret}", "args": ["--token", secret], "env": {"K": secret}, "header": {"K": secret}}},
        "externs": {"price": {"url": f"https://x?key={secret}", "header": {"K": secret}}},
        "mcp_server": {"token": secret},
        "sandboxes": {"api_key": secret, "profiles": {"dev": {
            "env": {"K": secret}, "credentials": [{"name": "gh", "hosts": ["a.example"], "secret_value": secret}]}}},
    })
    assert secret not in repr(bindings)
    assert bindings.server.admin_api_key == bindings.actors.extra["connection_string"] == secret
    for table in ({"server": {"admin_api_key": [secret]}}, {"tools": {"Api": {"header": secret}}}):
        with pytest.raises(OrgBindingsValidationError) as error:
            parse_bindings(table)
        assert secret not in str(error.value)


def test_unquoted_dotted_names_bind_the_same_entry_as_quoted_ones(tmp_path):
    bindings = _load(tmp_path, """
[memories.Agent.notes]
backend = "json_kv"
[memories."Agent.quoted"]
backend = "json_kv"
[models.tiers.gpt-5.4]
deployment = "m"
""")
    assert set(bindings.memories) == {"Agent.notes", "Agent.quoted"}
    assert bindings.require_model_tier("gpt-5.4").deployment == "m"


def test_a_name_and_the_dotted_name_below_it_are_separate_entries(tmp_path):
    bindings = _load(tmp_path, """
[models.tiers.gpt-5]
deployment = "five"
[models.tiers.gpt-5.4]
deployment = "five-four"
[memories.Agent]
backend = "json_kv"
[memories.Agent.notes]
backend = "jsonl_hash_log"
[memories.Agent.notes.old]
backend = "artifact_dir"
""")
    assert {name: tier.deployment for name, tier in bindings.model_tiers.items()} == {"gpt-5": "five", "gpt-5.4": "five-four"}
    assert {name: memory.backend for name, memory in bindings.memories.items()} == {
        "Agent": "json_kv", "Agent.notes": "jsonl_hash_log", "Agent.notes.old": "artifact_dir"}


def test_a_tunable_can_come_from_an_environment_variable(tmp_path, monkeypatch):
    text = '[tunables]\n"Route#0" = "${AORG_TEST_THRESHOLD}"\n'
    monkeypatch.setenv("AORG_TEST_THRESHOLD", "0.65")
    assert _load(tmp_path, text).tunables == {"Route#0": 0.65}
    monkeypatch.setenv("AORG_TEST_THRESHOLD", "nan")
    with pytest.raises(OrgBindingsValidationError, match=r"\[tunables\]\.Route#0 must be a finite number"):
        _load(tmp_path, text)


def test_a_tier_falls_back_to_the_defaults_and_otherwise_names_the_missing_binding():
    bindings = parse_bindings({"models": {"tiers": {"default": {"deployment": "d"}, "fast": {"deployment": "f"}}}})
    assert [bindings.require_model_tier(name).deployment for name in ("fast", "other")] == ["f", "d"]
    with pytest.raises(KeyError, match="Missing DecisionTier binding for 'risk'"):
        bindings.require_decision_tier("risk")


def test_the_environment_overrides_the_inbox_and_an_invalid_override_is_rejected(monkeypatch):
    ingress = parse_bindings({"ingress": {"inbox": "off"}}).ingress
    assert ingress.effective_inbox == "off"
    monkeypatch.setenv("AORG_INGRESS_INBOX", " ON ")
    assert ingress.effective_inbox == "on"
    monkeypatch.setenv("AORG_INGRESS_INBOX", "sometimes")
    with pytest.raises(OrgBindingsValidationError, match="AORG_INGRESS_INBOX"):
        _ = ingress.effective_inbox


def test_plugins_read_their_own_keys_from_extra(tmp_path):
    seen = {}

    def memory(name, kind, binding, base_dir, embed):
        seen["memory"] = binding.extra
        return InMemoryStoreBackend(name, kind)

    def sandbox(*, binding, **_):
        options = SectionReader("sandboxes", binding.extra)
        seen["sandbox"] = (options.required("region"), options.integer("pool_size", 1), binding.profiles["dev"].extra)
        return object()

    register_memory_backend("bindings_test_memory", memory)
    register_sandbox_provider("bindings_test_sandbox", sandbox)
    bindings = parse_bindings({
        "memories": {"Notes": {"backend": "bindings_test_memory", "path": "x", "shards": 3}},
        "sandboxes": {"backend": "bindings_test_sandbox", "region": "eu", "pool_size": "4", "profiles": {"dev": {"gpu": "a100"}}},
    })
    ir = {"memories": [{"name": "Notes", "kind": "kv", "classification": "Internal"}], "memoryGroups": [], "agents": []}
    ScopedMemoryBroker({"ir": ir}, bindings.memories, base_dir=tmp_path).get_shared_backend("Notes")
    create_sandbox_provider(bindings.sandboxes, base_dir=tmp_path, lease_store=None)
    assert seen == {"memory": {"shards": 3}, "sandbox": ("eu", 4, {"gpu": "a100"})}


@pytest.mark.parametrize("backend,kind,path", [
    ("json_kv", "kv", "data/Notes.json"), ("jsonl_hash_log", "log", "data/Notes.jsonl"), ("artifact_dir", "artifact", "data/Notes"),
])
def test_file_memory_without_a_path_uses_the_dotnet_default(tmp_path, backend, kind, path):
    bindings = parse_bindings({"memories": {"Notes": {"backend": backend}}})
    ir = {"memories": [{"name": "Notes", "kind": kind, "classification": "Internal"}], "memoryGroups": [], "agents": []}
    store = ScopedMemoryBroker({"ir": ir}, bindings.memories, base_dir=tmp_path).get_shared_backend("Notes")
    store.write_or_append("k", "v", "tester")
    assert (tmp_path / path).exists()


@contextmanager
def _mcp_server(redirect_to=None):
    """Yields the URL and the received requests. Answers every call, or redirects it."""
    seen = []

    class Handler(BaseHTTPRequestHandler):
        def do_POST(self):
            request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            seen.append(self.headers["X-Team"])
            result = {"content": [{"type": "text", "text": "ok"}]} if request["method"] == "tools/call" else {}
            body = b"" if redirect_to else json.dumps({"jsonrpc": "2.0", "id": request.get("id"), "result": result}).encode()
            self.send_response(302 if redirect_to else 200)
            if redirect_to:
                self.send_header("Location", redirect_to)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            seen.append(self.headers["X-Team"])
            self.send_error(405)

        def log_message(self, *_):
            pass

    with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            yield f"http://127.0.0.1:{server.server_port}", seen
        finally:
            server.shutdown()


def test_http_mcp_tools_send_the_configured_headers():
    with _mcp_server() as (url, seen):
        tool = McpToolDriver("Api", ToolBindingEntry("mcp", url=url, headers={"X-Team": "ops"}))
        assert tool("find", {}, {}) == "ok"
        assert set(seen) == {"ops"}


def test_http_mcp_tools_do_not_take_their_headers_to_another_server():
    with _mcp_server() as (other, leaked), _mcp_server(redirect_to=other) as (url, seen):
        tool = McpToolDriver("Api", ToolBindingEntry("mcp", url=url, headers={"X-Team": "ops"}))
        with pytest.raises(HTTPError, match="302"):
            tool("find", {}, {})
        assert seen and not leaked

def test_utility_decision_tunables_can_be_overridden():
    def tunable(low, high):
        return {"$type": "tunable", "defaultVal": low, "minVal": low, "maxVal": high}

    bundle = {"ir": {"decisions": [{"name": "Rank", "rows": [], "utility": {
        "hardConstraints": [{"$type": "binary", "op": ">=", "left": {"$type": "ident", "name": "x"}, "right": tunable(0.1, 0.9)}],
        "terms": [{"valueExpr": tunable(0.5, 2.0)}]}}]}}
    overrides = {"Rank#0": 0.2, "Rank#1": 2.0}
    assert validate_tunables(parse_bindings({"tunables": overrides}), bundle) == overrides
    with pytest.raises(OrgBindingsValidationError, match="outside proven"):
        validate_tunables(parse_bindings({"tunables": {"Rank#1": 2.5}}), bundle)
