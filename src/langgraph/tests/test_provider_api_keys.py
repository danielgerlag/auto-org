"""API key authentication for the Bedrock and Vertex AI providers: precedence, transport, and redaction."""
import asyncio
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import threading

import pytest

from autoorg.bedrock_drivers import (
    BedrockSettings,
    bedrock_model_settings,
    create_bedrock_runtime_client,
    resolve_bedrock_settings,
)
from autoorg.vertex_drivers import (
    VertexSettings,
    build_chat_vertex,
    create_vertex_client,
    require_vertex_project,
    resolve_vertex_settings,
)
from autoorg_core.bindings import OrgBindingsValidationError
from autoorg_core.bindings import ModelTierEntry, parse_bindings

_AWS_ENV = (
    "AWS_BEARER_TOKEN_BEDROCK",
    "AWS_PROFILE",
    "AWS_ACCESS_KEY_ID",
    "AWS_SECRET_ACCESS_KEY",
    "AWS_SESSION_TOKEN",
    "AWS_REGION",
    "AWS_DEFAULT_REGION",
    "BEDROCK_REGION",
    "BEDROCK_ENDPOINT_URL",
)
_GOOGLE_ENV = (
    "VERTEX_API_KEY",
    "GOOGLE_API_KEY",
    "GEMINI_API_KEY",
    "GOOGLE_CLOUD_PROJECT",
    "GCLOUD_PROJECT",
    "GOOGLE_CLOUD_LOCATION",
    "VERTEX_ENDPOINT",
)


@pytest.fixture
def clean_env(monkeypatch):
    for key in _AWS_ENV + _GOOGLE_ENV:
        monkeypatch.delenv(key, raising=False)
    return monkeypatch


class _Sent(Exception):
    pass


def test_bedrock_api_key_prefers_toml_then_env_then_sigv4(clean_env):
    signed = resolve_bedrock_settings(parse_bindings({"bedrock": {"region": "us-west-2", "profile": "dev"}}))
    assert signed.api_key is None
    assert signed.auth_method == "sigv4"
    assert resolve_bedrock_settings(parse_bindings({"bedrock": {"api_key": "${MISSING}"}})).api_key is None

    clean_env.setenv("AWS_BEARER_TOKEN_BEDROCK", "env-key")
    from_env = resolve_bedrock_settings(parse_bindings({"bedrock": {"region": "us-west-2", "profile": "dev"}}))
    assert from_env.api_key == "env-key"
    assert from_env.auth_method == "api_key"
    assert resolve_bedrock_settings(parse_bindings({"bedrock": {"api_key": " toml-key "}})).api_key == "toml-key"


def test_bedrock_api_key_is_redacted():
    settings = BedrockSettings(region="us-west-2", profile="dev", api_key="super-secret-bedrock-key")
    for text in (repr(settings), str(settings), f"{settings}"):
        assert "super-secret-bedrock-key" not in text
        assert "api_key='***'" in text


def _authorization_sent_by(client) -> str | None:
    seen: dict[str, str | None] = {}

    def capture(request, **_):
        value = request.headers.get("Authorization")
        seen["authorization"] = value.decode() if isinstance(value, bytes) else value
        raise _Sent()

    client.meta.events.register("before-send.bedrock-runtime.Converse", capture)
    with pytest.raises(_Sent):
        client.converse(modelId="amazon.nova-lite-v1:0", messages=[{"role": "user", "content": [{"text": "hi"}]}])
    return seen["authorization"]


def _bearer_settings() -> BedrockSettings:
    return BedrockSettings(
        region="us-west-2",
        profile="no-such-profile",
        endpoint_url="https://bedrock-runtime.test.invalid",
        api_key="test-bedrock-key",
    )


def test_bedrock_api_key_is_sent_as_bearer_token_without_aws_credentials(clean_env):
    pytest.importorskip("boto3", reason="Bedrock transport test requires the bedrock extra")
    assert _authorization_sent_by(create_bedrock_runtime_client(_bearer_settings())) == "Bearer test-bedrock-key"


@pytest.mark.parametrize(
    "partial_env",
    [
        {"AWS_ACCESS_KEY_ID": "AKIAEXAMPLEONLY"},
        {"AWS_SECRET_ACCESS_KEY": "secret-without-an-access-key"},
        {"AWS_SESSION_TOKEN": "token-only"},
    ],
)
def test_bedrock_api_key_ignores_partial_aws_credentials_in_the_environment(clean_env, partial_env):
    pytest.importorskip("boto3", reason="Bedrock transport test requires the bedrock extra")
    for name, value in partial_env.items():
        clean_env.setenv(name, value)
    assert _authorization_sent_by(create_bedrock_runtime_client(_bearer_settings())) == "Bearer test-bedrock-key"


def test_bedrock_deep_agents_model_uses_api_key_instead_of_profile(clean_env):
    pytest.importorskip("boto3", reason="Bedrock transport test requires the bedrock extra")
    clean_env.setenv("AWS_ACCESS_KEY_ID", "AKIAEXAMPLEONLY")
    kwargs = bedrock_model_settings(ModelTierEntry(deployment="amazon.nova-pro-v1:0"), _bearer_settings())
    assert "credentials_profile_name" not in kwargs
    assert "api_key" not in kwargs
    assert _authorization_sent_by(kwargs["client"]) == "Bearer test-bedrock-key"


def test_vertex_api_key_prefers_toml_then_env_then_adc(clean_env):
    adc = resolve_vertex_settings(parse_bindings({"vertex": {"project": "acme"}}))
    assert adc.api_key is None
    assert adc.auth_method == "adc"
    assert resolve_vertex_settings(parse_bindings({"vertex": {"api_key": "${MISSING}"}})).api_key is None

    clean_env.setenv("GOOGLE_API_KEY", "not-read")
    assert resolve_vertex_settings(parse_bindings({"vertex": {"project": "acme"}})).api_key is None

    clean_env.setenv("VERTEX_API_KEY", "env-key")
    from_env = resolve_vertex_settings(parse_bindings({"vertex": {"project": "acme"}}))
    assert from_env.api_key == "env-key"
    assert from_env.auth_method == "api_key"
    assert resolve_vertex_settings(parse_bindings({"vertex": {"api_key": "toml-key"}})).api_key == "toml-key"


def test_vertex_needs_a_project_or_an_api_key():
    assert require_vertex_project(VertexSettings(project="", api_key="k")) == ""
    with pytest.raises(OrgBindingsValidationError, match="VERTEX_API_KEY"):
        require_vertex_project(VertexSettings(project=""))


def test_vertex_api_key_is_redacted():
    settings = VertexSettings(project="acme", api_key="super-secret-vertex-key")
    for text in (repr(settings), str(settings)):
        assert "super-secret-vertex-key" not in text
        assert "api_key='***'" in text


def test_vertex_api_key_uses_express_mode_even_with_project_env(clean_env):
    clean_env.setenv("GOOGLE_CLOUD_PROJECT", "ignored-project")
    clean_env.setenv("GOOGLE_API_KEY", "other-key")
    client = create_vertex_client(VertexSettings(project="ignored-project", location="us-central1", api_key="test-vertex-key"))
    api = client._api_client
    assert api.vertexai
    assert api.api_key == "test-vertex-key"
    assert api.project is None
    assert api._http_options.headers["x-goog-api-key"] == "test-vertex-key"
    assert api._http_options.base_url == "https://aiplatform.googleapis.com/"


def test_vertex_deep_agents_model_uses_the_express_mode_client(clean_env):
    clean_env.setenv("GOOGLE_CLOUD_PROJECT", "ignored-project")
    clean_env.setenv("GOOGLE_API_KEY", "other-key")
    chat = build_chat_vertex(ModelTierEntry(deployment="gemini-2.5-flash"), VertexSettings(project="", api_key="test-vertex-key"))
    assert chat.client._api_client.api_key == "test-vertex-key"
    assert chat.client._api_client.project is None


@pytest.mark.parametrize("is_async", [False, True])
def test_vertex_api_key_is_not_sent_to_a_redirect_target(clean_env, is_async):
    seen = {"/first": [], "/other": []}

    class Handler(BaseHTTPRequestHandler):
        def do_POST(self):
            self.rfile.read(int(self.headers.get("Content-Length") or 0))
            path = "/other" if self.path == "/other" else "/first"
            seen[path].append(self.headers["x-goog-api-key"])
            self.send_response(200 if path == "/other" else 307)
            self.send_header("Location", "/other")
            self.send_header("Content-Length", "0")
            self.end_headers()

        def log_message(self, *_):
            pass

    with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            client = create_vertex_client(VertexSettings(
                project="", api_key="test-vertex-key", endpoint=f"http://127.0.0.1:{server.server_port}"))
            with pytest.raises(Exception, match="307"):
                if is_async:
                    asyncio.run(client.aio.models.generate_content(model="gemini", contents="hi"))
                else:
                    client.models.generate_content(model="gemini", contents="hi")
        finally:
            server.shutdown()
    assert seen == {"/first": ["test-vertex-key"], "/other": []}
