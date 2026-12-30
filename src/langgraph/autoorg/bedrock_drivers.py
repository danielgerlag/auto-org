"""
Amazon Bedrock Converse provider for autoorg-langgraph.

Model and judge calls use the Converse API (uniform tool use across Claude, Nova, and Llama).
Authentication precedence: `[bedrock].api_key`, then `AWS_BEARER_TOKEN_BEDROCK` (an Amazon Bedrock API key sent
as a bearer token), then SigV4 with `[bedrock].profile` or the standard boto3 chain: environment variables, shared
profile, ECS task role, or EC2 instance profile. When an API key is found, the profile and the chain are not used.
"""
from __future__ import annotations

from dataclasses import dataclass, field, replace
from functools import cached_property
import json
import logging
import os
import re
import time
from typing import Any, Iterator

from . import _constrained_token as judge
from autoorg_core.bindings import OrgBindingsValidationError, resolve_model_provider
from ._provider_utils import JudgeResult, TokenUsage, clean_setting, provider_name, tier_maps
from .model_drivers import ModelDriver, ModelTurn, ModelTurnRequest, RetryPolicy, register_model_driver


DEFAULT_MAX_TOKENS = 4096
_BLOCKED_STOPS = {"guardrail_intervened", "content_filtered"}
_TRANSIENT_CODES = {
    "throttlingexception", "throttling", "toomanyrequestsexception", "serviceunavailableexception",
    "serviceunavailable", "requestlimitexceeded", "modelnotreadyexception", "slowdown",
}


_LOG = logging.getLogger("autoorg.bedrock")


class BedrockConverseError(RuntimeError):
    def __init__(self, code: str, message: str, *, content_filtered: bool = False, status_code: int = 0):
        super().__init__(f"{code}: {message}" if code else message)
        self.code = code
        self.content_filtered = content_filtered
        self.status_code = status_code

    @property
    def is_transient(self) -> bool:
        return not self.content_filtered and (self.status_code in (429, 503) or self.code.lower() in _TRANSIENT_CODES)


BEDROCK_API_KEY_ENV = "AWS_BEARER_TOKEN_BEDROCK"
BEARER_AUTH_SCHEME = "httpBearerAuth"
RETRY_MODES = ("adaptive", "standard")
_WHOLE_NUMBER = re.compile(r"\+?[0-9]{1,9}")


@dataclass(frozen=True)
class BedrockSettings:
    region: str
    profile: str | None = None
    endpoint_url: str | None = None
    api_key: str | None = field(default=None, repr=False)
    retry_mode: str = "adaptive"
    max_retries: int = 5

    @property
    def auth_method(self) -> str:
        """`api_key` when a Bedrock API key is set, else `sigv4`."""
        return "api_key" if self.api_key else "sigv4"

    def __repr__(self) -> str:
        return (
            f"BedrockSettings(region={self.region!r}, profile={self.profile!r}, endpoint_url={self.endpoint_url!r}, "
            f"auth_method={self.auth_method!r}, api_key={'***' if self.api_key else None!r}, "
            f"retry_mode={self.retry_mode!r}, max_retries={self.max_retries!r})"
        )

    __str__ = __repr__


class _StaticBedrockToken:
    """botocore token provider that returns one Bedrock API key."""

    METHOD = "auto-org-bedrock-api-key"

    def __init__(self, token: str):
        self._token = token

    def __repr__(self) -> str:
        return "_StaticBedrockToken(***)"

    def load_token(self, **_: Any) -> Any:
        from botocore.tokens import FrozenAuthToken

        return FrozenAuthToken(self._token)


@dataclass(frozen=True)
class ConverseTurn:
    text: str
    tool_calls: list[dict[str, str]]
    input_tokens: int
    output_tokens: int
    stop_reason: str
    assistant_message: dict[str, Any]
    blocked: bool = False


def resolve_bedrock_settings(bindings: dict[str, Any] | None) -> BedrockSettings:
    raw = (bindings or {}).get("bedrock") or {}
    if not isinstance(raw, dict):
        raw = {}
    region = (
        clean_setting(raw.get("region"))
        or clean_setting(os.environ.get("AWS_REGION"))
        or clean_setting(os.environ.get("AWS_DEFAULT_REGION"))
        or clean_setting(os.environ.get("BEDROCK_REGION"))
    )
    profile = clean_setting(raw.get("profile")) or None
    endpoint = clean_setting(raw.get("endpoint_url")) or clean_setting(os.environ.get("BEDROCK_ENDPOINT_URL")) or None
    api_key = clean_setting(raw.get("api_key")) or clean_setting(os.environ.get(BEDROCK_API_KEY_ENV)) or None
    retry_mode = clean_setting(raw.get("retry_mode")) or clean_setting(os.environ.get("AWS_RETRY_MODE"))
    max_retries = _whole_number(raw.get("max_retries"))
    if max_retries is None:
        # AWS_MAX_ATTEMPTS counts the first call too.
        max_retries = (_whole_number(os.environ.get("AWS_MAX_ATTEMPTS")) or BedrockSettings.max_retries + 1) - 1
    return BedrockSettings(
        region=region, profile=profile, endpoint_url=endpoint, api_key=api_key, max_retries=max_retries,
        retry_mode=retry_mode.lower() if retry_mode.lower() in RETRY_MODES else BedrockSettings.retry_mode,
    )


def _whole_number(value: Any) -> int | None:
    text = str(value).strip()
    return int(text) if _WHOLE_NUMBER.fullmatch(text) else None


def bindings_use_bedrock(bindings: dict[str, Any] | None) -> bool:
    if not bindings:
        return False
    tiers, judges = tier_maps(bindings)
    return (any(isinstance(cfg, dict) and resolve_model_provider(cfg) == "bedrock" for cfg in tiers.values())
            or any(isinstance(cfg, dict) and provider_name(cfg) == "bedrock" for cfg in judges.values()))


def bindings_need_converse_client(bindings: dict[str, Any] | None) -> bool:
    """True when the LangGraph loop or a judge calls Converse directly (not via Deep Agents)."""
    if not bindings:
        return False
    tiers, judges = tier_maps(bindings)
    return any(isinstance(cfg, dict) and provider_name(cfg) == "bedrock" for cfg in (*tiers.values(), *judges.values()))


def validate_bedrock_bindings(bindings: dict[str, Any]) -> None:
    """Provider rules live with the Bedrock driver, not the neutral bindings loader."""
    tiers = (bindings.get("models") or {}).get("tiers") or {}
    judges = (bindings.get("judges") or {}).get("decision_tiers") or {}
    if isinstance(tiers, dict):
        for name, cfg in tiers.items():
            if not isinstance(cfg, dict) or provider_name(cfg) != "bedrock":
                continue
            if not str(cfg.get("deployment") or "").strip():
                raise OrgBindingsValidationError(
                    f"[models.tiers.{name}] uses provider 'bedrock' and requires deployment set to a Bedrock model id or inference profile id."
                )
            protocol = str(cfg.get("protocol") or "converse").strip().lower()
            if protocol != "converse":
                raise OrgBindingsValidationError(
                    f"[models.tiers.{name}] uses provider 'bedrock', which only supports protocol 'converse' (got '{protocol}')."
                )
    if isinstance(judges, dict):
        for name, cfg in judges.items():
            if not isinstance(cfg, dict) or provider_name(cfg) != "bedrock":
                continue
            if not str(cfg.get("deployment") or "").strip():
                raise OrgBindingsValidationError(
                    f"[judges.decision_tiers.{name}] uses provider 'bedrock' and requires deployment set to a Bedrock model id or inference profile id."
                )
            mode = str(cfg.get("mode") or "constrained_token").strip().lower()
            if mode != "constrained_token":
                raise OrgBindingsValidationError(
                    f"[judges.decision_tiers.{name}] uses provider 'bedrock', which only supports mode 'constrained_token' (got '{mode}'). "
                    "Foundry modes 'calibrated_logprobs' and 'native_decisions' are not available on Bedrock."
                )
    settings = resolve_bedrock_settings(bindings)
    if settings.api_key and (settings.endpoint_url or "").lower().startswith("http://"):
        raise OrgBindingsValidationError(
            f"[bedrock].endpoint_url '{settings.endpoint_url}' uses http://, but a Bedrock API key is only sent over https://."
        )
    section = bindings.get("bedrock") or {}
    retry_mode = clean_setting(section.get("retry_mode"))
    if retry_mode and retry_mode.lower() not in RETRY_MODES:
        raise OrgBindingsValidationError(f"[bedrock].retry_mode '{retry_mode}' is invalid. Expected 'adaptive' or 'standard'.")
    max_retries = section.get("max_retries")
    if max_retries is not None and _whole_number(max_retries) is None and clean_setting(str(max_retries)):
        raise OrgBindingsValidationError(f"[bedrock].max_retries '{max_retries}' must be a non-negative integer.")


def require_bedrock_region(settings: BedrockSettings) -> str:
    if not settings.region:
        raise ValueError(
            "Bedrock provider is configured but no region was found. "
            "Set [bedrock].region or one of AWS_REGION, AWS_DEFAULT_REGION, BEDROCK_REGION."
        )
    return settings.region


def create_bedrock_runtime_client(settings: BedrockSettings) -> Any:
    return _create_bedrock_client(settings, "bedrock-runtime")


def _create_bedrock_client(settings: BedrockSettings, service_name: str) -> Any:
    require_bedrock_region(settings)
    try:
        import boto3
    except ImportError as exc:
        raise ImportError(
            "Amazon Bedrock requires boto3. Install with: pip install 'autoorg-langgraph[bedrock]'"
        ) from exc
    kwargs: dict[str, Any] = {
        "service_name": service_name, "region_name": settings.region, "config": _client_config(settings),
    }
    if settings.endpoint_url and service_name == "bedrock-runtime":
        kwargs["endpoint_url"] = settings.endpoint_url
    if settings.api_key:
        # The API key replaces the credential chain: the profile is not read and partial or
        # invalid AWS credentials in the environment cannot break client creation.
        import botocore.session
        from botocore.credentials import CredentialResolver

        core = botocore.session.get_session()
        core.register_component("credential_provider", CredentialResolver(providers=[]))
        core.register_component("token_provider", _StaticBedrockToken(settings.api_key))
        return boto3.Session(botocore_session=core).client(**kwargs)
    session = boto3.Session(profile_name=settings.profile) if settings.profile else boto3.Session()
    return session.client(**kwargs)


def _client_config(settings: BedrockSettings) -> Any:
    from botocore.config import Config

    retries = {"mode": settings.retry_mode, "total_max_attempts": settings.max_retries + 1}
    return Config(retries=retries, auth_scheme_preference=BEARER_AUTH_SCHEME if settings.api_key else None)


def bedrock_model_settings(tier_cfg: dict[str, Any], settings: BedrockSettings) -> dict[str, Any]:
    """Keyword arguments for LangChain ``ChatBedrockConverse``."""
    deployment = str(tier_cfg.get("deployment") or "").strip()
    if not deployment:
        raise ValueError("Deep Agents backend_provider 'bedrock' requires deployment set to a model id or inference profile id.")
    region = require_bedrock_region(settings)
    kwargs: dict[str, Any] = {"model": deployment, "region_name": region, "config": _client_config(settings)}
    if settings.api_key:
        # Both clients come from the driver so credential resolution is bypassed in bearer mode.
        kwargs["client"] = _create_bedrock_client(settings, "bedrock-runtime")
        kwargs["bedrock_client"] = _create_bedrock_client(settings, "bedrock")
    elif settings.profile:
        kwargs["credentials_profile_name"] = settings.profile
    if settings.endpoint_url:
        kwargs["endpoint_url"] = settings.endpoint_url
    return kwargs


def _error_from_exception(exc: Exception) -> BedrockConverseError | None:
    response = getattr(exc, "response", None)
    if not isinstance(response, dict):
        return None
    err = response.get("Error") or {}
    if not isinstance(err, dict) or not err.get("Code"):
        return None
    code = str(err.get("Code") or "")
    message = str(err.get("Message") or exc)
    filtered = (
        "guardrail" in code.lower()
        or "guardrail" in message.lower()
        or "content filter" in message.lower()
        or code.lower() in _BLOCKED_STOPS
    )
    metadata = response.get("ResponseMetadata") or {}
    return BedrockConverseError(code, message, content_filtered=filtered, status_code=int(metadata.get("HTTPStatusCode") or 0))


def _parse_args(raw: Any) -> dict[str, Any]:
    if isinstance(raw, dict):
        return raw
    if raw is None or raw == "":
        return {}
    parsed = json.loads(raw)
    if not isinstance(parsed, dict):
        raise BedrockConverseError("MalformedToolUse", "Bedrock tool arguments must be a JSON object.")
    return parsed


def _sanitize_bedrock_doc_name(name: str | None) -> str:
    if not name or not name.strip():
        return "document"
    stem = name.rsplit("/", 1)[-1].rsplit("\\", 1)[-1]
    if "." in stem:
        stem = stem.rsplit(".", 1)[0]
    out: list[str] = []
    prev_sep = False
    for ch in stem:
        if ch.isalnum() or ch in "-()[]":
            out.append(ch)
            prev_sep = False
        elif (ch.isspace() or ch in "_.") and not prev_sep and out:
            out.append("-")
            prev_sep = True
    clean = "".join(out).strip("-")
    return (clean[:100] if clean else "document")


def _translate_user_block(block: dict[str, Any]) -> dict[str, Any] | None:
    btype = block.get("type")
    if btype == "file_bytes":
        media = str(block.get("media_type") or "").split(";", 1)[0].strip().lower()
        raw = block.get("bytes")
        if not isinstance(raw, (bytes, bytearray)):
            return None
        data = bytes(raw)
        img_fmt = {"image/png": "png", "image/jpeg": "jpeg", "image/jpg": "jpeg", "image/gif": "gif", "image/webp": "webp"}.get(media)
        if img_fmt:
            return {"image": {"format": img_fmt, "source": {"bytes": data}}}
        doc_fmt = {
            "application/pdf": "pdf",
            "text/csv": "csv",
            "text/plain": "txt",
            "text/markdown": "md",
            "text/html": "html",
            "application/msword": "doc",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document": "docx",
            "application/vnd.ms-excel": "xls",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet": "xlsx",
        }.get(media)
        name = _sanitize_bedrock_doc_name(block.get("filename"))
        if doc_fmt:
            return {"document": {"format": doc_fmt, "name": name, "source": {"bytes": data}}}
        return {"text": f"[Attached binary file '{name}' ({media}, {len(data)} bytes) — unsupported by Bedrock Converse inline blocks]"}
    if btype in ("text", "input_text") and block.get("text"):
        return {"text": str(block["text"])}
    return block


def translate_chat_messages(messages: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """Convert chat-completions messages (including tool calls and tool results) to Converse messages."""
    out: list[dict[str, Any]] = []

    def _add(role: str, content: list[dict[str, Any]]) -> None:
        if not content:
            return
        if out and out[-1]["role"] == role:
            out[-1]["content"].extend(content)
        else:
            out.append({"role": role, "content": content})

    for message in messages:
        role = str(message.get("role") or message.get("type") or "")
        if role == "system":
            continue
        if role == "tool" or message.get("type") == "function_call_output":
            call_id = str(message.get("tool_call_id") or message.get("call_id") or "")
            _add("user", [{
                "toolResult": {
                    "toolUseId": call_id,
                    "content": [{"text": str(message.get("content") or message.get("output") or "")}],
                    "status": "success",
                }
            }])
            continue
        if role == "assistant":
            blocks: list[dict[str, Any]] = []
            text = message.get("content")
            if isinstance(text, str) and text:
                blocks.append({"text": text})
            for call in message.get("tool_calls") or []:
                fn = call.get("function") or {}
                blocks.append({
                    "toolUse": {
                        "toolUseId": str(call.get("id") or ""),
                        "name": str(fn.get("name") or call.get("name") or ""),
                        "input": _parse_args(fn.get("arguments") if fn else call.get("arguments")),
                    }
                })
            _add("assistant", blocks)
            continue
        text = message.get("content")
        if isinstance(text, list):
            blocks = [tb for b in text if isinstance(b, dict) and (tb := _translate_user_block(b)) is not None]
        elif text:
            blocks = [{"text": str(text)}]
        else:
            blocks = []
        _add("user", blocks)

    if out and out[0]["role"] == "assistant":
        out.insert(0, {"role": "user", "content": [{"text": "[conversation continued]"}]})
    return out


def build_converse_request(
    *,
    model_id: str,
    system: str | None,
    messages: list[dict[str, Any]],
    tools: list[dict[str, Any]] | None,
    max_tokens: int,
    temperature: float | None = None,
    stop_sequences: list[str] | None = None,
    tool_choice: str | None = None,
) -> dict[str, Any]:
    request: dict[str, Any] = {
        "modelId": model_id,
        "messages": messages,
        "inferenceConfig": {"maxTokens": max_tokens},
    }
    if temperature is not None:
        request["inferenceConfig"]["temperature"] = temperature
    if stop_sequences:
        request["inferenceConfig"]["stopSequences"] = list(stop_sequences)
    if system:
        request["system"] = [{"text": system}]
    if tools:
        request["toolConfig"] = {
            "tools": [
                {
                    "toolSpec": {
                        "name": tool["name"],
                        "description": tool.get("description") or "",
                        "inputSchema": {"json": tool.get("parameters") or {"type": "object", "properties": {}}},
                    }
                }
                for tool in tools
            ]
        }
        if tool_choice == "any":
            request["toolConfig"]["toolChoice"] = {"any": {}}
        elif tool_choice:
            request["toolConfig"]["toolChoice"] = {"tool": {"name": tool_choice}}
    return request


def parse_converse_response(response: dict[str, Any]) -> ConverseTurn:
    message = ((response.get("output") or {}).get("message") or {})
    text_parts: list[str] = []
    tool_calls: list[dict[str, str]] = []
    for block in message.get("content") or []:
        if not isinstance(block, dict):
            continue
        if block.get("text"):
            text_parts.append(str(block["text"]))
        tool = block.get("toolUse")
        if isinstance(tool, dict):
            raw_input = tool.get("input") if isinstance(tool.get("input"), dict) else {}
            tool_calls.append({
                "id": str(tool.get("toolUseId") or ""),
                "name": str(tool.get("name") or ""),
                "arguments": json.dumps(raw_input),
            })
    usage = response.get("usage") or {}
    stop = str(response.get("stopReason") or "end_turn")
    text = "\n".join(text_parts)
    assistant: dict[str, Any] = {"role": "assistant", "content": text}
    if tool_calls:
        assistant["tool_calls"] = [
            {"id": call["id"], "type": "function", "function": {"name": call["name"], "arguments": call["arguments"]}}
            for call in tool_calls
        ]
    return ConverseTurn(
        text=text,
        tool_calls=tool_calls,
        input_tokens=int(usage.get("inputTokens") or 0),
        output_tokens=int(usage.get("outputTokens") or 0),
        stop_reason=stop,
        assistant_message=assistant,
        blocked=stop in _BLOCKED_STOPS,
    )


def parse_stream_event(event: dict[str, Any]) -> list[dict[str, Any]]:
    if "contentBlockDelta" in event:
        delta = (event["contentBlockDelta"] or {}).get("delta") or {}
        if delta.get("text"):
            return [{"type": "text", "text": str(delta["text"])}]
        tool = delta.get("toolUse") or {}
        if tool.get("input"):
            return [{"type": "tool_delta", "input": str(tool["input"]), "index": event["contentBlockDelta"].get("contentBlockIndex")}]
    if "contentBlockStart" in event:
        start = (event["contentBlockStart"] or {}).get("start") or {}
        tool = start.get("toolUse") or {}
        if tool:
            return [{
                "type": "tool_start",
                "id": str(tool.get("toolUseId") or ""),
                "name": str(tool.get("name") or ""),
                "index": event["contentBlockStart"].get("contentBlockIndex"),
            }]
    if "messageStop" in event:
        return [{"type": "message_stop", "stop_reason": str((event["messageStop"] or {}).get("stopReason") or "end_turn")}]
    if "metadata" in event:
        usage = (event["metadata"] or {}).get("usage") or {}
        return [{
            "type": "usage",
            "input_tokens": int(usage.get("inputTokens") or 0),
            "output_tokens": int(usage.get("outputTokens") or 0),
        }]
    return []


def aggregate_stream(events: Iterator[dict[str, Any]] | list[dict[str, Any]]) -> ConverseTurn:
    text_parts: list[str] = []
    tools: dict[Any, dict[str, str]] = {}
    stop = "end_turn"
    input_tokens = 0
    output_tokens = 0
    for raw in events:
        for ev in parse_stream_event(raw) if "type" not in raw else [raw]:
            kind = ev.get("type")
            if kind == "text":
                text_parts.append(str(ev.get("text") or ""))
            elif kind == "tool_start":
                tools[ev.get("index")] = {"id": str(ev.get("id") or ""), "name": str(ev.get("name") or ""), "arguments": ""}
            elif kind == "tool_delta":
                slot = tools.setdefault(ev.get("index"), {"id": "", "name": "", "arguments": ""})
                slot["arguments"] += str(ev.get("input") or "")
            elif kind == "message_stop":
                stop = str(ev.get("stop_reason") or stop)
            elif kind == "usage":
                input_tokens = int(ev.get("input_tokens") or 0)
                output_tokens = int(ev.get("output_tokens") or 0)
    tool_calls = []
    for slot in tools.values():
        raw_args = slot["arguments"] or "{}"
        try:
            parsed = json.loads(raw_args)
        except json.JSONDecodeError as exc:
            raise BedrockConverseError(
                "MalformedToolUse",
                f"Truncated or malformed Bedrock tool arguments for '{slot.get('name') or slot.get('id')}'.",
            ) from exc
        if not isinstance(parsed, dict):
            raise BedrockConverseError(
                "MalformedToolUse",
                f"Bedrock tool arguments for '{slot.get('name') or slot.get('id')}' must be a JSON object.",
            )
        tool_calls.append({"id": slot["id"], "name": slot["name"], "arguments": json.dumps(parsed)})
    text = "".join(text_parts)
    assistant: dict[str, Any] = {"role": "assistant", "content": text}
    if tool_calls:
        assistant["tool_calls"] = [
            {"id": call["id"], "type": "function", "function": {"name": call["name"], "arguments": call["arguments"]}}
            for call in tool_calls
        ]
    return ConverseTurn(
        text=text,
        tool_calls=tool_calls,
        input_tokens=input_tokens,
        output_tokens=output_tokens,
        stop_reason=stop,
        assistant_message=assistant,
        blocked=stop in _BLOCKED_STOPS,
    )


class BedrockConverseClient:
    """Thin Converse wrapper. ``runtime`` is a boto3 bedrock-runtime client or a test double with ``converse``."""

    def __init__(self, runtime: Any, *, region: str = ""):
        self._runtime = runtime
        self.region = region

    def close(self) -> None:
        close = getattr(self._runtime, "close", None)
        if close is not None:
            close()

    def complete(self, request: dict[str, Any]) -> ConverseTurn:
        try:
            response = self._runtime.converse(**request)
        except BedrockConverseError:
            raise
        except Exception as exc:
            wrapped = _error_from_exception(exc)
            if wrapped is not None:
                raise wrapped from exc
            raise
        return parse_converse_response(response)

    def complete_stream(self, request: dict[str, Any]) -> ConverseTurn:
        try:
            response = self._runtime.converse_stream(**request)
        except BedrockConverseError:
            raise
        except Exception as exc:
            wrapped = _error_from_exception(exc)
            if wrapped is not None:
                raise wrapped from exc
            raise
        stream = response.get("stream") if isinstance(response, dict) else response
        return aggregate_stream(stream)


def run_converse_turn(
    client: BedrockConverseClient,
    *,
    model_id: str,
    instructions: str,
    messages: list[dict[str, Any]],
    tool_schemas: list[dict[str, Any]],
    max_tokens: int = DEFAULT_MAX_TOKENS,
    temperature: float | None = None,
) -> ConverseTurn:
    request = build_converse_request(
        model_id=model_id,
        system=instructions or None,
        messages=translate_chat_messages(messages),
        tools=tool_schemas or None,
        max_tokens=max_tokens,
        temperature=temperature,
    )
    return client.complete(request)


class BedrockJudgeDriver:
    """Single-digit Converse readout. Confidence is 1.0 because Converse has no uniform logprobs."""

    def __init__(self, client: BedrockConverseClient, decision_tiers: dict[str, dict[str, Any]]):
        self._client = client
        self._tiers = decision_tiers

    def evaluate(self, judge_ir: dict[str, Any], evidence_values: list[Any]) -> JudgeResult:
        from autoorg_core.bindings import require_decision_tier
        t0 = time.monotonic()
        tier_cfg = require_decision_tier(self._tiers, judge_ir["decisionTier"])
        if provider_name(tier_cfg) != "bedrock":
            raise ValueError(f"Decision tier '{judge_ir['decisionTier']}' is not a Bedrock tier.")
        mode = str(tier_cfg.get("mode") or "constrained_token").lower()
        if mode != "constrained_token":
            raise ValueError(
                f"Decision tier '{judge_ir['decisionTier']}' uses provider 'bedrock', which only supports "
                f"mode 'constrained_token' (got '{mode}')."
            )
        deployment = str(tier_cfg.get("deployment") or "")
        evidence_text = "\n---\n".join("" if v is None else str(v) for v in evidence_values)

        usage = TokenUsage()

        def eval_one(question: dict[str, Any]) -> tuple[str, Any, str, bool]:
            prompt, labels = judge.prompt_for("Bedrock", question)
            request = build_converse_request(
                model_id=deployment,
                system=prompt,
                messages=[{"role": "user", "content": [{"text": f"<EVIDENCE>\n{evidence_text}\n</EVIDENCE>"}]}],
                tools=None,
                max_tokens=16,
                temperature=0,
            )
            try:
                turn = self._client.complete(request)
            except Exception as exc:  # noqa: BLE001 - any call failure (credentials, network, throttling) is Uncertain, matching .NET.
                _LOG.error(
                    "Bedrock judge question %s failed: %s",
                    question["name"],
                    exc,
                    exc_info=exc.__cause__ or exc,
                )
                if isinstance(exc, BedrockConverseError) and exc.content_filtered:
                    name, value, summary = judge.fail_closed(question, "guardrail")
                    return name, value, summary, False
                code = exc.code if isinstance(exc, BedrockConverseError) else type(exc).__name__
                detail = str(exc.__cause__ or exc).replace("\n", " ").strip()
                if len(detail) > 240:
                    detail = detail[:240]
                name, value, summary = judge.uncertain(question, f"{question['name']}=ERR({code}): {detail}")
                return name, value, summary, True
            usage.add(turn.input_tokens, turn.output_tokens)
            if turn.blocked:
                name, value, summary = judge.fail_closed(question, turn.stop_reason)
                return name, value, summary, False
            return judge.parse_answer(question, turn.text, labels)

        return judge.evaluate_questions(judge_ir["questions"], eval_one, t0, usage)


def build_chat_bedrock(tier_cfg: dict[str, Any], settings: BedrockSettings) -> Any:
    try:
        from langchain_aws import ChatBedrockConverse
    except ImportError as exc:
        raise ImportError(
            "Deep Agents backend_provider 'bedrock' requires langchain-aws. "
            "Install with: pip install 'autoorg-langgraph[bedrock,deepagents]'"
        ) from exc
    return ChatBedrockConverse(**bedrock_model_settings(tier_cfg, settings))


class BedrockModelDriver(ModelDriver):
    name = "bedrock"
    supports_judges = True

    def __init__(self, bindings: dict[str, Any]):
        self._bindings = bindings
        self.settings = resolve_bedrock_settings(bindings)
        self.retry = RetryPolicy(max_retries=self.settings.max_retries, all_transient=True)

    def _open(self, settings: BedrockSettings) -> BedrockConverseClient | None:
        if not bindings_need_converse_client(self._bindings):
            return None
        return BedrockConverseClient(create_bedrock_runtime_client(settings), region=settings.region)

    @cached_property
    def client(self) -> BedrockConverseClient | None:
        """For judges. boto3 retries these calls."""
        return self._open(self.settings)

    @cached_property
    def turn_client(self) -> BedrockConverseClient | None:
        """For calls that the runtime retries, so boto3 does not. `retry_mode` still paces the requests."""
        return self._open(replace(self.settings, max_retries=0))

    @property
    def ready(self) -> bool:
        return self.turn_client is not None

    def validate(self, bindings: dict[str, Any]) -> None:
        if bindings_use_bedrock(bindings):
            validate_bedrock_bindings(bindings)
            require_bedrock_region(self.settings)
        _ = self.client, self.turn_client

    def run_turn(self, request: ModelTurnRequest) -> ModelTurn:
        if self.turn_client is None:
            raise RuntimeError("Provider 'bedrock' has no client. Set [bedrock].region or AWS_REGION.")
        try:
            turn = run_converse_turn(
                self.turn_client,
                model_id=str(request.tier["deployment"]),
                instructions=request.instructions,
                messages=request.messages,
                tool_schemas=request.tools,
                max_tokens=min(DEFAULT_MAX_TOKENS, request.max_output_tokens),
                temperature=request.temperature,
            )
        except BedrockConverseError as exc:
            if not exc.content_filtered:
                raise
            return ModelTurn(refusal=f"bedrock content filter: {exc.code}")
        return ModelTurn([turn.assistant_message], turn.tool_calls, turn.text, turn.input_tokens, turn.output_tokens,
                         f"bedrock {turn.stop_reason}" if turn.blocked else None)

    def evaluate_judge(self, judge_ir: dict[str, Any], evidence: list[Any]) -> JudgeResult:
        if self.client is None:
            raise RuntimeError("Provider 'bedrock' has no client. Set [bedrock].region or AWS_REGION.")
        return BedrockJudgeDriver(self.client, tier_maps(self._bindings)[1]).evaluate(judge_ir, evidence)

    def langchain_model(self, tier: dict[str, Any]) -> Any:
        return build_chat_bedrock(tier, self.settings)

    def close(self) -> None:
        for name in ("turn_client", "client"):
            if (client := self.__dict__.get(name)) is not None:
                client.close()


register_model_driver(BedrockModelDriver.name, BedrockModelDriver)
