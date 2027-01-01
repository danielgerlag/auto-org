"""Broker-neutral contracts. Only explicitly requested provider entry points are loaded."""
from __future__ import annotations

from collections.abc import Callable, Mapping
from dataclasses import dataclass, field
from enum import Enum
from importlib.metadata import entry_points
import json
import math
import re
from threading import Event
from types import MappingProxyType
from typing import Any, Protocol, TYPE_CHECKING

if TYPE_CHECKING:
    from .kernel import OrgEnvelope


@dataclass(frozen=True)
class MessagingConnection:
    name: str
    provider: str
    options: Mapping[str, str] = field(repr=False)


@dataclass(frozen=True)
class MessageValue:
    path: str | None
    literal: Any = None
    convert: str | None = None
    default: Any = None


@dataclass(frozen=True)
class MessageFilter:
    path: str
    expected: Any


@dataclass(frozen=True)
class MessagingInput:
    name: str
    connection: str
    message: str
    target: str
    sender: str
    options: Mapping[str, str] = field(repr=False)
    map: Mapping[str, MessageValue] | None = None
    correlation_id: MessageValue | None = None
    filter: MessageFilter | None = None


@dataclass(frozen=True)
class MessagingOutput:
    name: str
    connection: str
    message: str
    options: Mapping[str, str] = field(repr=False)
    body: Mapping[str, MessageValue] | None = None
    headers: Mapping[str, MessageValue] | None = None
    key: MessageValue | None = None
    filter: MessageFilter | None = None


@dataclass(frozen=True)
class BrokerMessage:
    """A logical ID survives retries; it is not a settlement handle."""
    id: str
    body: bytes
    headers: Mapping[str, str]
    metadata: Mapping[str, str]
    key: str | None = None


class AdmissionDisposition(Enum):
    RETRY = "retry"
    ACCEPT = "accept"
    REJECT = "reject"


class MessagingProvider(Protocol):
    def run(self, input: MessagingInput, admit: Callable[[BrokerMessage], AdmissionDisposition], stop: Event) -> None:
        """Block until stopped. Ack only ACCEPT. Retry exceptions; never commit past an unsettled delivery."""
        ...

    def send(self, output: MessagingOutput, message: BrokerMessage) -> None:
        """Return only after broker confirmation; raise on failure or uncertainty."""
        ...

    def close(self) -> None: ...


class MessagingProviderFactory(Protocol):
    @property
    def provider(self) -> str: ...

    def create(self, connection: MessagingConnection) -> MessagingProvider: ...


def discover_provider(provider: str) -> MessagingProviderFactory:
    entries = list(entry_points(group="autoorg.messaging", name=provider))
    if len(entries) != 1:
        raise ValueError(f"Expected one autoorg.messaging provider for '{provider}', found {len(entries)}.")
    factory: MessagingProviderFactory = entries[0].load()()
    if factory.provider != provider:
        raise ValueError(f"Messaging factory does not match entry point '{provider}'.")
    return factory


@dataclass(frozen=True)
class MessagingBindings:
    connections: Mapping[str, MessagingConnection] = field(default_factory=lambda: MappingProxyType({}))
    inputs: Mapping[str, MessagingInput] = field(default_factory=lambda: MappingProxyType({}))
    outputs: Mapping[str, MessagingOutput] = field(default_factory=lambda: MappingProxyType({}))

    def validate(self, ir: dict[str, Any]) -> None:
        from .bindings import OrgBindingsValidationError
        for item in self.inputs.values():
            _validate_input(ir, item)
        for output in self.outputs.values():
            fields = {f["name"] for f in _declaration(ir, output.message)["fields"]}
            for rule in (output.key, output.filter, *(output.body or {}).values(), *(output.headers or {}).values()):
                if rule and rule.path and rule.path.startswith("payload.") and rule.path.split(".")[1] not in fields:
                    raise OrgBindingsValidationError(f"Unknown field in [outputs.{output.name}]: {rule.path}.")


def _declaration(ir: dict[str, Any], message: str) -> dict[str, Any]:
    from .bindings import OrgBindingsValidationError
    for msg in ir.get("messages") or []:
        if msg["name"] == message:
            return msg
    raise OrgBindingsValidationError(f"Unknown messaging message '{message}'.")


def _validate_input(ir: dict[str, Any], item: MessagingInput) -> dict[str, Any]:
    from .bindings import OrgBindingsValidationError
    from .file_store import is_optional_type
    from .ingress import validate_external_ingress, validate_external_ingress_target
    from .ingress_inbox import validate_external_route
    from .value_types import decl_type_name
    msg = _declaration(ir, item.message)
    error = (validate_external_ingress(ir, item.sender, item.message)
             or validate_external_ingress_target(ir, item.target)
             or validate_external_route(ir, item.target, item.sender, item.message))
    if error:
        raise OrgBindingsValidationError(f"[inputs.{item.name}] {error}")
    if item.map is not None:
        fields = {f["name"]: decl_type_name(f) for f in msg["fields"]}
        missing = {k for k, t in fields.items() if not is_optional_type(t)} - item.map.keys()
        unknown = item.map.keys() - fields.keys()
        if missing or unknown:
            raise OrgBindingsValidationError(f"[inputs.{item.name}.map] missing {sorted(missing)}, unknown {sorted(unknown)}.")
    return msg


def _scalar(value: Any) -> bool:
    return isinstance(value, (str, bool)) or isinstance(value, int) and -2**63 <= value < 2**63 or (
        isinstance(value, float) and math.isfinite(value))


def _finite_number(value: Any) -> bool:
    try:
        return type(value) in (float, int) and math.isfinite(value)
    except OverflowError:
        return False


def _text(value: Any) -> str:
    from .ingress_inbox import canonical_key
    if not isinstance(value, (str, bool)) and not _finite_number(value):
        raise ValueError("A messaging string requires a finite JSON scalar.")
    return canonical_key(value) or ""


_PATH = re.compile(r"[\w-]+(?:\.[\w-]+)*")
_ENVELOPE = {"envelope.id", "envelope.correlation_id", "envelope.sender", "envelope.target",
             "envelope.message", "envelope.root_envelope_id"}


def parse_messaging(table: Mapping[str, Any]) -> MessagingBindings:
    from .bindings import OrgBindingsValidationError
    connections: dict[str, MessagingConnection] = {}
    inputs: dict[str, MessagingInput] = {}
    outputs: dict[str, MessagingOutput] = {}

    def bad(key: str) -> OrgBindingsValidationError:
        return OrgBindingsValidationError(f"Invalid or missing [{group}.{name}].{key}.")

    def required(key: str) -> str:
        value = props.pop(key, None)
        if not isinstance(value, str) or not value.strip():
            raise bad(key)
        return value

    def options() -> Mapping[str, str]:
        for k, v in props.items():
            if (not _PATH.fullmatch(k) or k in {"map", "body", "headers", "filter", "correlation_id", "key", "target", "sender"}
                    or not _scalar(v)):
                raise bad(k)
        return MappingProxyType({k: _text(v) for k, v in props.items()})

    def path(key: str, raw: Any) -> str:
        if isinstance(raw, str) and _PATH.fullmatch(raw):
            root = raw.split(".")[0]
            if group == "inputs":
                if root == "body" or root in ("headers", "metadata") and "." in raw:
                    return raw
            elif root == "payload" or raw in _ENVELOPE:
                return raw
        raise bad(key)

    def rule(key: str, raw: Any) -> MessageValue:
        if isinstance(raw, str):
            return MessageValue(path(key, raw))
        if not isinstance(raw, Mapping):
            raise bad(key)
        if raw.keys() == {"literal"} and _scalar(raw["literal"]):
            return MessageValue(None, raw["literal"])
        if (raw.keys() - {"path", "default", "convert"}
                or "convert" in raw and raw["convert"] not in ("int", "float", "bool", "string")
                or "default" in raw and not _scalar(raw["default"])):
            raise bad(key)
        return MessageValue(path(key, raw.get("path")), convert=raw.get("convert"), default=raw.get("default"))

    def fields(key: str) -> Mapping[str, MessageValue] | None:
        if key not in props:
            return None
        raw = props.pop(key)
        if not isinstance(raw, Mapping):
            raise bad(key)
        for dest in raw:
            if not _PATH.fullmatch(dest) or key == "map" and "." in dest:
                raise bad(f"{key}.{dest}")
            if key == "body" and any(dest[:i] in raw for i, c in enumerate(dest) if c == "."):
                raise bad(f"{key}.{dest}")
        return MappingProxyType({k: rule(f"{key}.{k}", v) for k, v in raw.items()})

    for group in ("messaging", "inputs", "outputs"):
        entries = table.get(group, {})
        if not isinstance(entries, Mapping) or group in table and not entries:
            raise OrgBindingsValidationError(f"Expected [{group}.<name>].")
        for name, raw in entries.items():
            if not re.fullmatch(r"[\w-]+", name) or not isinstance(raw, Mapping):
                raise OrgBindingsValidationError(f"Invalid [{group}.{name}].")
            props = dict(raw)
            if group == "messaging":
                connections[name] = MessagingConnection(name, required("provider"), options())
                continue
            conn, msg = required("connection"), required("message")
            if conn not in connections:
                raise bad("connection")
            condition = None
            if "filter" in props:
                test = props.pop("filter")
                if not isinstance(test, Mapping) or test.keys() != {"path", "equals"} or not _scalar(test["equals"]):
                    raise bad("filter")
                condition = MessageFilter(path("filter", test["path"]), test["equals"])
            if group == "inputs":
                target = required("target")
                sender = required("sender") if "sender" in props else "External"
                correlation = rule("correlation_id", props.pop("correlation_id")) if "correlation_id" in props else None
                mapping = fields("map")
                inputs[name] = MessagingInput(name, conn, msg, target, sender, options(), mapping, correlation, condition)
            else:
                key = rule("key", props.pop("key")) if "key" in props else None
                body, headers = fields("body"), fields("headers")
                outputs[name] = MessagingOutput(name, conn, msg, options(), body, headers, key, condition)
    return MessagingBindings(MappingProxyType(connections), MappingProxyType(inputs), MappingProxyType(outputs))


def _lookup(source: dict[str, Any], path: str) -> Any:
    root, _, rest = path.partition(".")
    if root in ("headers", "metadata"):
        return source[root].get(rest)
    value: Any = source
    for part in path.split("."):
        if isinstance(value, Mapping):
            value = value.get(part)
        elif isinstance(value, list) and part.isascii() and part.isdigit() and int(part) < len(value):
            value = value[int(part)]
        else:
            return None
    return value


def _matches(source: dict[str, Any], condition: MessageFilter | None) -> bool:
    if condition is None:
        return True
    value = _lookup(source, condition.path)
    return type(value) is type(condition.expected) and value == condition.expected


def _read(source: dict[str, Any], rule: MessageValue) -> Any:
    value = rule.literal if rule.path is None else _lookup(source, rule.path)
    if value is None:
        value = rule.default
    if value is None:
        raise ValueError(f"Missing mapping source '{rule.path}'.")
    if not rule.convert:
        return value
    text = _text(value)
    if rule.convert == "string":
        return text
    if rule.convert == "int" and re.fullmatch(r"[+-]?[0-9]+", text) and -2**31 <= int(text) < 2**31:
        return int(text)
    if rule.convert == "float" and re.fullmatch(r"[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:[eE][+-]?[0-9]+)?", text):
        if math.isfinite(float(text)):
            return float(text)
    if rule.convert == "bool" and text in ("true", "false"):
        return text == "true"
    raise ValueError(f"Cannot convert '{rule.path}' to {rule.convert}.")


def _valid(ir: dict[str, Any], declared: str, value: Any) -> bool:
    from .file_store import OrgFile, unwrap_optional_type
    t = unwrap_optional_type(declared)
    if value is None:
        return t != declared
    if t.startswith(("List<", "Set<")) and t.endswith(">"):
        return isinstance(value, list) and all(_valid(ir, t[t.index("<") + 1:-1], v) for v in value)
    if t in ("Int", "Int64"):
        limit = 2**31 if t == "Int" else 2**63
        return (type(value) is int or isinstance(value, float) and value.is_integer()) and -limit <= value < limit
    if t == "Bool":
        return isinstance(value, bool)
    if t in ("Float", "Double", "Decimal"):
        return _finite_number(value)
    if t in ("Str", "Id", "Hash"):
        return isinstance(value, str)
    if t == "Role":
        return isinstance(value, str) and any(r["name"] == value for r in ir.get("roles") or [])
    if t == "File":
        return OrgFile.try_from_obj(value)[0] is not None
    return isinstance(value, str) and any(e["name"] == t and value in e["values"] for e in ir.get("enums") or [])


def _object(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    obj = dict(pairs)
    if len(obj) != len(pairs):
        raise ValueError("Duplicate JSON property.")
    return obj


def _number(raw: str) -> float:
    value = float(raw)
    if not math.isfinite(value):
        raise ValueError("Non-finite JSON number.")
    return value


def map_input(ir: dict[str, Any], input: MessagingInput, message: BrokerMessage) -> OrgEnvelope | None:
    from .kernel import OrgEnvelope
    from .value_types import coerce_payload, decl_type_name
    msg = _validate_input(ir, input)
    if not message.id.strip():
        raise ValueError("Missing stable broker message ID.")
    body = json.loads(message.body.decode("utf-8"), object_pairs_hook=_object, parse_constant=_number, parse_float=_number)
    metadata = {**message.metadata, "id": message.id}
    if message.key is not None:
        metadata["key"] = message.key
    source = {"body": body, "headers": message.headers, "metadata": metadata}
    if not _matches(source, input.filter):
        return None
    fields = body if input.map is None else {k: _read(source, v) for k, v in input.map.items()}
    if not isinstance(fields, dict) or fields.keys() - {f["name"] for f in msg["fields"]}:
        raise ValueError("Expected an object with declared message fields.")
    for f in msg["fields"]:
        if not _valid(ir, decl_type_name(f) or "", fields.get(f["name"])):
            raise ValueError(f"Invalid or missing {input.message}.{f['name']}.")
    correlation = message.id if input.correlation_id is None else _text(_read(source, input.correlation_id))
    if not correlation.strip():
        raise ValueError("Empty correlation ID.")
    return OrgEnvelope(message.id, correlation, input.sender, input.target, input.message,
                       coerce_payload({input.message: msg}, input.message, fields))


def map_output(output: MessagingOutput, envelope: OrgEnvelope) -> BrokerMessage | None:
    from .value_types import to_json_value
    if output.message != envelope.msg_type or envelope.target != "External":
        return None
    if not envelope.envelope_id.strip():
        raise ValueError("Missing envelope ID.")
    source = {"payload": to_json_value(envelope.payload), "envelope": {
        "id": envelope.envelope_id, "correlation_id": envelope.correlation_id, "sender": envelope.sender,
        "target": envelope.target, "message": envelope.msg_type, "root_envelope_id": envelope.root_envelope_id}}
    if not _matches(source, output.filter):
        return None
    body: dict[str, Any] = source["payload"] if output.body is None else {}
    for dest, rule in (output.body or {}).items():
        current = body
        *parents, name = dest.split(".")
        for part in parents:
            current = current.setdefault(part, {})
        current[name] = _read(source, rule)
    headers = {k: _text(_read(source, v)) for k, v in (output.headers or {}).items()}
    key = None if output.key is None else _text(_read(source, output.key))
    return BrokerMessage(envelope.envelope_id, json.dumps(body, separators=(",", ":"), ensure_ascii=False,
                         allow_nan=False).encode("utf-8"), headers, {}, key)
