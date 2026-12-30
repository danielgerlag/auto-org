"""Direct Copilot model transport; orchestration stays in the selected runtime."""
from __future__ import annotations

from dataclasses import dataclass
from functools import cached_property
import os
from typing import Any
from urllib.parse import urlparse

from openai import OpenAI

from autoorg_core.bindings import ModelTierEntry, OrgBindingsConfig, OrgBindingsValidationError
from ._provider_utils import clean_setting
from .model_drivers import register_model_driver
from .openai_driver import OpenAIModelDriver


@dataclass(frozen=True)
class GitHubCopilotSettings:
    api_key: str
    endpoint: str = "https://api.githubcopilot.com"
    integration_id: str = "copilot-developer-cli"

    def default_headers(self) -> dict[str, str]:
        return {
            "Copilot-Integration-Id": self.integration_id,
            "X-Initiator": "agent",
            "User-Agent": "auto-org",
            "X-GitHub-Api-Version": "2025-04-01",
        }


def resolve_github_copilot_settings(bindings: OrgBindingsConfig) -> GitHubCopilotSettings:
    return GitHubCopilotSettings(
        api_key=(bindings.provider_value("github_copilot", "api_key")
                 or clean_setting(os.environ.get("GITHUB_COPILOT_TOKEN"))),
        endpoint=(bindings.provider_value("github_copilot", "endpoint") or "https://api.githubcopilot.com").rstrip("/"),
        integration_id=bindings.provider_value("github_copilot", "integration_id") or "copilot-developer-cli",
    )


def bindings_use_github_copilot(bindings: OrgBindingsConfig) -> bool:
    return any(tier.model_provider == "github_copilot" for tier in bindings.model_tiers.values())


def validate_github_copilot_bindings(bindings: OrgBindingsConfig) -> bool:
    for name, tier in bindings.model_tiers.items():
        if tier.model_provider != "github_copilot":
            continue
        if not tier.deployment:
            raise OrgBindingsValidationError(f"GitHub Copilot model tier '{name}' requires a deployment.")
        if tier.protocol not in ("", "chat_completions", "responses"):
            raise OrgBindingsValidationError(f"GitHub Copilot model tier '{name}' requires protocol 'chat_completions' or 'responses'.")
        direct = tier.provider == "github_copilot"
        if (direct and tier.allow_builtin_tools is not None) or tier.system_message_mode is not None:
            raise OrgBindingsValidationError(f"GitHub Copilot model tier '{name}' cannot use Copilot SDK harness options.")
    for name, tier in bindings.decision_tiers.items():
        if tier.provider == "github_copilot":
            raise OrgBindingsValidationError(f"GitHub Copilot decision tier '{name}' is not supported; use a separate judge provider.")
    used = bindings_use_github_copilot(bindings)
    if used:
        require_github_copilot_settings(resolve_github_copilot_settings(bindings))
    return used


def require_github_copilot_settings(settings: GitHubCopilotSettings) -> None:
    if not settings.api_key:
        raise OrgBindingsValidationError("Set [github_copilot].api_key or GITHUB_COPILOT_TOKEN to a Copilot-authorized bearer token.")
    endpoint = urlparse(settings.endpoint)
    if endpoint.scheme not in ("https", "http") or not endpoint.netloc:
        raise OrgBindingsValidationError("Invalid [github_copilot].endpoint; expected an absolute HTTP(S) URL.")
    if not settings.integration_id or any(c.isspace() or ord(c) < 32 or ord(c) == 127 for c in settings.integration_id):
        raise OrgBindingsValidationError("Invalid [github_copilot].integration_id.")


def create_github_copilot_openai_client(settings: GitHubCopilotSettings) -> OpenAI:
    require_github_copilot_settings(settings)
    return OpenAI(api_key=settings.api_key, base_url=settings.endpoint, default_headers=settings.default_headers())


def build_chat_github_copilot(tier: ModelTierEntry, settings: GitHubCopilotSettings) -> Any:
    require_github_copilot_settings(settings)
    from langchain_openai import ChatOpenAI

    kwargs: dict[str, Any] = {
        "model": tier.deployment,
        "api_key": settings.api_key,
        "base_url": settings.endpoint,
        "default_headers": settings.default_headers(),
        "use_responses_api": tier.protocol == "responses",
    }
    if tier.reasoning_effort:
        kwargs["reasoning_effort"] = tier.reasoning_effort
    if kwargs["use_responses_api"]:
        kwargs.update(store=False, include=["reasoning.encrypted_content"])
    return ChatOpenAI(**kwargs)


class GitHubCopilotModelDriver(OpenAIModelDriver):
    """Agent turns only. A decision tier on this provider fails validation."""

    name = "github_copilot"
    missing_client = "Provider 'github_copilot' has no client. Set [github_copilot].api_key or GITHUB_COPILOT_TOKEN."
    replays_reasoning = True

    def __init__(self, bindings: OrgBindingsConfig):
        self._bindings = bindings
        self.settings = resolve_github_copilot_settings(bindings)

    @cached_property
    def client(self) -> OpenAI | None:
        return create_github_copilot_openai_client(self.settings) if bindings_use_github_copilot(self._bindings) else None

    def validate(self, bindings: OrgBindingsConfig) -> None:
        validate_github_copilot_bindings(bindings)
        _ = self.turn_client

    def chat_options(self, tier: ModelTierEntry) -> dict[str, Any]:
        return {"reasoning_effort": tier.reasoning_effort} if tier.reasoning_effort else {}

    def responses_options(self, tier: ModelTierEntry) -> dict[str, Any]:
        options: dict[str, Any] = {"store": False, "include": ["reasoning.encrypted_content"]}
        if tier.reasoning_effort:
            options["reasoning"] = {"effort": tier.reasoning_effort}
        return options

    def langchain_model(self, tier: ModelTierEntry) -> Any:
        return build_chat_github_copilot(tier, self.settings)


register_model_driver(GitHubCopilotModelDriver.name, GitHubCopilotModelDriver)
