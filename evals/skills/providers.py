"""Zero-dependency model provider adapters for skill evaluation and hill-climbing."""
from __future__ import annotations

import json
import os
from pathlib import Path
import subprocess
from typing import Callable, Protocol
import urllib.error
import urllib.request


def _get_azure_foundry_token() -> str:
    proc = subprocess.run(
        ["az", "account", "get-access-token", "--resource", "https://cognitiveservices.azure.com", "--query", "accessToken", "-o", "tsv"],
        text=True,
        capture_output=True,
        timeout=20,
    )
    if proc.returncode != 0 or not proc.stdout.strip():
        raise RuntimeError(
            f"Failed to acquire Foundry Entra ID token via `az account get-access-token`: {(proc.stderr or proc.stdout).strip()}"
        )
    return proc.stdout.strip()


def _load_dotenv_if_present() -> None:
    env_path = Path(__file__).resolve().parents[2] / ".env"
    if not env_path.exists():
        return
    for raw in env_path.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        k, v = line.split("=", 1)
        k = k.strip()
        v = v.strip().strip('"').strip("'")
        if k and k not in os.environ:
            os.environ[k] = v


class ModelClient(Protocol):
    def complete(self, system_prompt: str, messages: list[dict[str, str]]) -> str: ...


class MockModelClient:
    """Deterministic offline client for testing evals and hill-climbing without API keys."""

    def __init__(self, responder: Callable[[str, list[dict[str, str]]], str]):
        self._responder = responder

    def complete(self, system_prompt: str, messages: list[dict[str, str]]) -> str:
        return self._responder(system_prompt, messages)


class OpenAICompatibleClient:
    """Works with OpenAI, OpenRouter, and OpenAI-compatible Microsoft Foundry endpoints."""

    def __init__(self, *, model: str, api_key: str, base_url: str, temperature: float = 0.0, timeout: int = 120):
        self.model = model
        self.api_key = api_key
        self.base_url = base_url.rstrip("/")
        self.temperature = temperature
        self.timeout = timeout

    def complete(self, system_prompt: str, messages: list[dict[str, str]]) -> str:
        url = f"{self.base_url}/chat/completions"
        payload = {
            "model": self.model,
            "temperature": self.temperature,
            "messages": [{"role": "system", "content": system_prompt}, *messages],
        }
        req = urllib.request.Request(
            url,
            data=json.dumps(payload).encode("utf-8"),
            headers={
                "Content-Type": "application/json",
                "Authorization": f"Bearer {self.api_key}",
            },
            method="POST",
        )
        with urllib.request.urlopen(req, timeout=self.timeout) as resp:
            data = json.loads(resp.read().decode("utf-8"))
        return data["choices"][0]["message"]["content"]


class AnthropicClient:
    def __init__(self, *, model: str, api_key: str, temperature: float = 0.0, timeout: int = 120):
        self.model = model
        self.api_key = api_key
        self.temperature = temperature
        self.timeout = timeout

    def complete(self, system_prompt: str, messages: list[dict[str, str]]) -> str:
        payload = {
            "model": self.model,
            "max_tokens": 4096,
            "temperature": self.temperature,
            "system": system_prompt,
            "messages": messages,
        }
        req = urllib.request.Request(
            "https://api.anthropic.com/v1/messages",
            data=json.dumps(payload).encode("utf-8"),
            headers={
                "Content-Type": "application/json",
                "x-api-key": self.api_key,
                "anthropic-version": "2023-06-01",
            },
            method="POST",
        )
        with urllib.request.urlopen(req, timeout=self.timeout) as resp:
            data = json.loads(resp.read().decode("utf-8"))
        return "".join(block.get("text", "") for block in data.get("content", []) if block.get("type") == "text")


class GeminiClient:
    def __init__(self, *, model: str, api_key: str, temperature: float = 0.0, timeout: int = 120):
        self.model = model
        self.api_key = api_key
        self.temperature = temperature
        self.timeout = timeout

    def complete(self, system_prompt: str, messages: list[dict[str, str]]) -> str:
        url = f"https://generativelanguage.googleapis.com/v1beta/models/{self.model}:generateContent?key={self.api_key}"
        contents = [
            {
                "role": "model" if m["role"] == "assistant" else "user",
                "parts": [{"text": m["content"]}],
            }
            for m in messages
        ]
        payload = {
            "systemInstruction": {"parts": [{"text": system_prompt}]},
            "contents": contents,
            "generationConfig": {"temperature": self.temperature},
        }
        req = urllib.request.Request(
            url,
            data=json.dumps(payload).encode("utf-8"),
            headers={"Content-Type": "application/json"},
            method="POST",
        )
        with urllib.request.urlopen(req, timeout=self.timeout) as resp:
            data = json.loads(resp.read().decode("utf-8"))
        parts = data["candidates"][0]["content"]["parts"]
        return "".join(p.get("text", "") for p in parts)


def build_client(
    provider: str,
    model: str,
    *,
    base_url: str | None = None,
    temperature: float = 0.0,
    timeout: int = 180,
) -> ModelClient:
    _load_dotenv_if_present()
    p = provider.strip().lower()
    if p == "openai":
        key = os.environ.get("OPENAI_API_KEY", "")
        if not key:
            raise RuntimeError("OPENAI_API_KEY is required for provider=openai")
        return OpenAICompatibleClient(
            model=model,
            api_key=key,
            base_url=base_url or os.environ.get("OPENAI_BASE_URL", "https://api.openai.com/v1"),
            temperature=temperature,
            timeout=timeout,
        )
    if p == "openrouter":
        key = os.environ.get("OPENROUTER_API_KEY", "")
        if not key:
            raise RuntimeError("OPENROUTER_API_KEY is required for provider=openrouter")
        return OpenAICompatibleClient(
            model=model,
            api_key=key,
            base_url=base_url or "https://openrouter.ai/api/v1",
            temperature=temperature,
            timeout=timeout,
        )
    if p == "foundry":
        endpoint = base_url or os.environ.get("FOUNDRY_ENDPOINT", "")
        if not endpoint:
            raise RuntimeError("FOUNDRY_ENDPOINT is required for provider=foundry")
        key = os.environ.get("FOUNDRY_API_KEY", "") or _get_azure_foundry_token()
        if not endpoint.rstrip("/").endswith("/v1"):
            endpoint = endpoint.rstrip("/") + "/openai/v1"
        return OpenAICompatibleClient(model=model, api_key=key, base_url=endpoint, temperature=temperature, timeout=timeout)
    if p == "anthropic":
        key = os.environ.get("ANTHROPIC_API_KEY", "")
        if not key:
            raise RuntimeError("ANTHROPIC_API_KEY is required for provider=anthropic")
        return AnthropicClient(model=model, api_key=key, temperature=temperature, timeout=timeout)
    if p == "gemini":
        key = os.environ.get("GEMINI_API_KEY", "")
        if not key:
            raise RuntimeError("GEMINI_API_KEY is required for provider=gemini")
        return GeminiClient(model=model, api_key=key, temperature=temperature, timeout=timeout)
    raise ValueError(f"Unsupported provider '{provider}'. Choose openai, openrouter, foundry, anthropic, or gemini.")
