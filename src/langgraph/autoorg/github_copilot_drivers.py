"""Direct Copilot model transport; orchestration stays in the selected runtime."""
from __future__ import annotations

from dataclasses import dataclass
import os
from typing import Any
from urllib.parse import urlparse

from openai import OpenAI

from autoorg_core.bindings import OrgBindingsValidationError, resolve_model_provider


def _clean(value: Any) -> str:
    text = str(value or "").strip()
    return "" if "${" in text else text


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


def resolve_github_copilot_settings(bindings: dict[str, Any]) -> GitHubCopilotSettings:
    section = bindings.get("github_copilot") or {}
    return GitHubCopilotSettings(
        api_key=_clean(section.get("api_key")) or _clean(os.environ.get("GITHUB_COPILOT_TOKEN")),
        endpoint=(_clean(section.get("endpoint")) or "https://api.githubcopilot.com").rstrip("/"),
        integration_id=_clean(section.get("integration_id")) or "copilot-developer-cli",
    )


def validate_github_copilot_bindings(bindings: dict[str, Any]) -> bool:
    used = False
    tiers = (bindings.get("models") or {}).get("tiers") or {}
    for name, cfg in tiers.items():
        if resolve_model_provider(cfg) != "github_copilot":
            continue
        used = True
        if not _clean(cfg.get("deployment")):
            raise OrgBindingsValidationError(f"GitHub Copilot model tier '{name}' requires a deployment.")
        if str(cfg.get("protocol") or "chat_completions").strip().lower() not in ("chat_completions", "responses"):
            raise OrgBindingsValidationError(f"GitHub Copilot model tier '{name}' requires protocol 'chat_completions' or 'responses'.")
        direct = str(cfg.get("provider") or "").strip().lower() == "github_copilot"
        if (direct and cfg.get("allow_builtin_tools") is not None) or cfg.get("system_message_mode") is not None:
            raise OrgBindingsValidationError(f"GitHub Copilot model tier '{name}' cannot use Copilot SDK harness options.")
    for name, cfg in ((bindings.get("judges") or {}).get("decision_tiers") or {}).items():
        if str(cfg.get("provider") or "").strip().lower() == "github_copilot":
            raise OrgBindingsValidationError(f"GitHub Copilot decision tier '{name}' is not supported; use a separate judge provider.")
    if used:
        settings = resolve_github_copilot_settings(bindings)
        require_github_copilot_settings(settings)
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


def build_chat_github_copilot(tier_cfg: dict[str, Any], settings: GitHubCopilotSettings) -> Any:
    require_github_copilot_settings(settings)
    from langchain_openai import ChatOpenAI

    kwargs: dict[str, Any] = {
        "model": tier_cfg["deployment"],
        "api_key": settings.api_key,
        "base_url": settings.endpoint,
        "default_headers": settings.default_headers(),
        "use_responses_api": str(tier_cfg.get("protocol") or "chat_completions").strip().lower() == "responses",
    }
    if tier_cfg.get("reasoning_effort"):
        kwargs["reasoning_effort"] = tier_cfg["reasoning_effort"]
    if kwargs["use_responses_api"]:
        kwargs.update(store=False, include=["reasoning.encrypted_content"])
    return ChatOpenAI(**kwargs)
