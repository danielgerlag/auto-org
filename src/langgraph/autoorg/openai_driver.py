"""Chat Completions and Responses turns, shared by the providers that speak the OpenAI API."""
from __future__ import annotations

import base64
import copy
from functools import cached_property
from typing import Any

from openai import OpenAI

from autoorg_core.bindings import ModelTierEntry
from autoorg_core.file_store import is_image_media_type
from ._provider_utils import usage_split
from .model_drivers import Embedder, ModelDriver, ModelTurn, ModelTurnRequest


def _leave_rate_limits_to_runtime(response: Any) -> None:
    # The SDK obeys this response header. It still retries lost connections and other server errors.
    if response.status_code in (429, 503):
        response.headers["x-should-retry"] = "false"


def without_rate_limit_retries(client: Any) -> Any:
    """A copy for calls that `call_with_retry` repeats, so the two retries of 429 and 503 don't multiply."""
    if not isinstance(client, OpenAI):
        return client
    # A shallow copy keeps the connection pool, proxy, TLS settings and hooks of the original.
    http_client = copy.copy(client._client)
    hooks = http_client.event_hooks
    http_client.event_hooks = {**hooks, "response": [*hooks["response"], _leave_rate_limits_to_runtime]}
    return client.with_options(http_client=http_client)


class OpenAIModelDriver(ModelDriver):
    """Subclasses supply `client`, or None when the bindings don't need one, and the provider's own options."""

    missing_client = "No client is configured."
    replays_reasoning = False

    @cached_property
    def client(self) -> Any:
        """For judges and embeddings."""
        return None

    @cached_property
    def turn_client(self) -> Any:
        """For calls that the runtime retries."""
        return without_rate_limit_retries(self.client)

    @property
    def ready(self) -> bool:
        return self.turn_client is not None

    def chat_options(self, tier: ModelTierEntry) -> dict[str, Any]:
        return {}

    def responses_options(self, tier: ModelTierEntry) -> dict[str, Any]:
        return {}

    def run_turn(self, request: ModelTurnRequest) -> ModelTurn:
        """Sends no output limit or temperature: reasoning models reject them on these APIs."""
        if self.turn_client is None:
            raise RuntimeError(self.missing_client)
        if request.tier.protocol == "responses":
            return self._run_responses(request)
        return self._run_chat(request)

    def _run_chat(self, request: ModelTurnRequest) -> ModelTurn:
        options = self.chat_options(request.tier)
        if request.tools:
            options["tools"] = [{"type": "function", "function": tool} for tool in request.tools]
        response = self.turn_client.chat.completions.create(
            model=request.tier.deployment,
            messages=[
                {"role": "system", "content": request.instructions},
                *({**message, "content": chat_content(message.get("content"))} for message in request.messages),
            ],
            **options,
        )
        message = response.choices[0].message
        calls = [{"id": call.id, "name": call.function.name, "arguments": call.function.arguments}
                 for call in message.tool_calls or []]
        record: dict[str, Any] = {"role": "assistant", "content": message.content or ""}
        if calls:
            record["tool_calls"] = [
                {"id": call["id"], "type": "function", "function": {"name": call["name"], "arguments": call["arguments"]}}
                for call in calls
            ]
        input_tokens, output_tokens = usage_split(response)
        return ModelTurn([record], calls, record["content"], input_tokens, output_tokens)

    def _run_responses(self, request: ModelTurnRequest) -> ModelTurn:
        options = self.responses_options(request.tier)
        if request.tools:
            options["tools"] = [{"type": "function", **tool} for tool in request.tools]
        response = self.turn_client.responses.create(
            model=request.tier.deployment,
            instructions=request.instructions,
            input=[_to_responses(message) for message in request.messages],
            **options,
        )
        records: list[dict[str, Any]] = []
        calls: list[dict[str, Any]] = []
        texts: list[str] = []
        for item in response.output:
            kind = getattr(item, "type", None)
            if kind == "function_call":
                calls.append({"id": item.call_id, "name": item.name, "arguments": item.arguments})
                records.append({"type": kind, "call_id": item.call_id, "name": item.name, "arguments": item.arguments})
            elif kind == "reasoning" and self.replays_reasoning:
                records.append(item.model_dump(exclude_none=True))
            elif kind == "message":
                texts += [part.text for part in getattr(item, "content", []) if getattr(part, "text", None)]
        text = "\n".join(texts)
        if text:
            records.append({"role": "assistant", "content": text})
        input_tokens, output_tokens = usage_split(response)
        return ModelTurn(records, calls, text, input_tokens, output_tokens)

    def embedder(self, deployment: str) -> Embedder:
        client = self.client

        def embed(text: str) -> list[float]:
            return list(client.embeddings.create(model=deployment, input=text).data[0].embedding)

        return embed

    def close(self) -> None:
        for name in ("turn_client", "client"):
            close = getattr(self.__dict__.get(name), "close", None)
            if close is not None:
                close()


def _data_uri(block: dict[str, Any]) -> str:
    return f"data:{block['media_type']};base64,{base64.b64encode(block['bytes']).decode('ascii')}"


def chat_content(content: Any) -> Any:
    """Turns `file_bytes` blocks into Chat Completions image and file parts."""
    if not isinstance(content, list):
        return content

    def convert(block: dict[str, Any]) -> dict[str, Any]:
        if block.get("type") != "file_bytes":
            return block
        if is_image_media_type(block["media_type"]):
            return {"type": "image_url", "image_url": {"url": _data_uri(block)}}
        return {"type": "file", "file": {"filename": block["filename"], "file_data": _data_uri(block)}}

    return [convert(block) for block in content]


def _to_responses(message: dict[str, Any]) -> dict[str, Any]:
    if message.get("role") == "tool":
        return {"type": "function_call_output", "call_id": message["tool_call_id"], "output": message["content"]}
    content = message.get("content")
    if not isinstance(content, list):
        return message

    def convert(block: dict[str, Any]) -> dict[str, Any]:
        if block.get("type") == "text":
            return {"type": "input_text", "text": block["text"]}
        if block.get("type") != "file_bytes":
            return block
        if is_image_media_type(block["media_type"]):
            return {"type": "input_image", "image_url": _data_uri(block)}
        return {"type": "input_file", "filename": block["filename"], "file_data": _data_uri(block)}

    return {**message, "content": [convert(block) for block in content]}
