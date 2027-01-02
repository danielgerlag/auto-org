"""Typed `emit_<Msg>_to_<Target>` tools for the routes an agent declares."""
from __future__ import annotations

from collections.abc import Callable
from functools import partial
from typing import Any
import uuid

from autoorg_core.actor_store import identity_digest
from autoorg_core.file_store import contains_file_type
from autoorg_core.value_types import OrgValueTypeError, coerce_payload, validate_emitted_payload

from ..correlation_files import CorrelationFiles
from .activation import AgentActivation
from .tool import AgentTool, AgentToolContext
from .tool_arguments import coerce_emitted, emitted_schema


class EmitTools:
    def __init__(self, files: CorrelationFiles, record_flight: Callable[..., None], pin_correlation_keys: bool):
        self._files = files
        self._record_flight = record_flight
        self._pins_correlation_keys = pin_correlation_keys

    def build(self, turn: AgentToolContext) -> list[AgentTool]:
        return [
            AgentTool(
                name=f"emit_{route['msgType']}_to_{target}",
                description=f"Emit typed message '{route['msgType']}' to '{target}'.",
                parameters=emitted_schema(turn.activation.binding.messages[route["msgType"]]["fields"],
                                          turn.activation.binding.enums),
                handler=partial(self._emit, turn, route["msgType"], target),
            )
            for route in turn.activation.agent["emits"]
            for target in route["targets"]
        ]

    def _emit(self, turn: AgentToolContext, msg_type: str, target: str, args: dict[str, Any]) -> str:
        activation = turn.activation
        messages = activation.binding.messages
        fields = messages[msg_type]["fields"]
        args = dict(args)
        for field in fields:
            if contains_file_type(field["typeName"]):
                resolved, error = self._files.resolve_argument(
                    activation.correlation_id, field["name"], field["typeName"], args.get(field["name"]))
                if error is not None:
                    return self._reject(activation, msg_type, target, error)
                args[field["name"]] = resolved
        if self._pins_correlation_keys:
            rejection = self.pin_correlation_keys(fields, activation.payload, args)
            if rejection is not None:
                return self._reject(activation, msg_type, target, rejection)
        enums = activation.binding.enums
        try:
            coerced = coerce_emitted(args, fields, enums)
            validate_emitted_payload(messages[msg_type], coerced, enums)
            coerced = coerce_payload(messages, msg_type, coerced)
        except OrgValueTypeError as exc:
            return self._reject(activation, msg_type, target, f"Rejected: {exc}")
        message = {
            "envelope_id": self._next_envelope_id(turn),
            "sender": activation.agent_name,
            "target": target,
            "msg_type": msg_type,
            "payload": coerced,
        }
        turn.use.emitted.append(message)
        self._record_flight(activation.correlation_id, f"Agent:{activation.agent_name}", "AGENT_EMIT", f"{msg_type} -> {target}")
        if activation.on_emit is not None:
            activation.on_emit(message)
        return f"Queued {msg_type} -> {target}"

    def _reject(self, activation: AgentActivation, msg_type: str, target: str, reason: str) -> str:
        self._record_flight(activation.correlation_id, f"Agent:{activation.agent_name}", "AGENT_EMIT_REJECTED",
                            f"{msg_type} -> {target}: {reason}")
        return reason

    def _next_envelope_id(self, turn: AgentToolContext) -> str:
        activation = turn.activation
        if activation.envelope_id is None:
            return f"lg_ag_{activation.agent_name}_{uuid.uuid4().hex}"
        return self.envelope_id(activation.agent_name, activation.envelope_id, turn.use.next_emit_ordinal())

    @staticmethod
    def envelope_id(agent_name: str, inbound_envelope_id: str, ordinal: int) -> str:
        """Matches .NET `EmitTools.EnvelopeId`, so both runtimes dedup a redelivered activation."""
        return "agt_" + identity_digest("autoorg.agent_emit.v1", agent_name, inbound_envelope_id, str(ordinal))[:32]

    @staticmethod
    def pin_correlation_keys(
        fields: list[dict[str, Any]], inbound_payload: dict[str, Any] | None, args: dict[str, Any],
    ) -> str | None:
        """Pins each outbound `Id` field to the same-named, non-empty inbound field (matches .NET
        `EmitTools.PinCorrelationKeys`). Fills omitted values in `args` in place and returns a
        rejection message when the model chose a different key."""
        if not inbound_payload:
            return None
        for field in fields:
            name = field["name"]
            if field["typeName"] != "Id" or name not in inbound_payload:
                continue
            pinned = _as_key(inbound_payload[name])
            if pinned is None:
                continue
            given = _as_key(args.get(name))
            if given is None:
                args[name] = pinned
            elif given != pinned:
                return (f"Rejected: field '{name}' is pinned to the inbound correlation key '{pinned}' "
                        f"(got '{given}'). Re-emit with {name}='{pinned}'.")
        return None


def _as_key(value: Any) -> str | None:
    return None if value is None else str(value) or None
