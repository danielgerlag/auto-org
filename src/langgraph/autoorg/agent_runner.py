"""Provider-neutral LangGraph agent loop.

Foundry, Bedrock, OpenRouter, and Vertex AI are peers. This module routes a tier to the matching driver and owns
thread compaction. It does not live in either driver.
"""
from __future__ import annotations

import base64
from collections import OrderedDict
from contextlib import nullcontext
import copy
import json
import logging
import math
from pathlib import Path
import threading
import time
from typing import Any, Callable, TypedDict
import uuid

from langgraph.errors import GraphBubbleUp
from langgraph.graph import END, START, StateGraph
from openai import OpenAI

from autoorg_core.actor_store import identity_digest
from autoorg_core.bindings import resolve_agent_sandbox_profile, resolve_agent_sandbox_workspace, resolve_model_provider
from autoorg_core.budget import ToolBudgetExceededError, model_cost_usd
from autoorg_core.compaction import compact_messages, resolve_compaction
from autoorg_core.sandbox import ActiveCallerSandbox, SandboxError, push_caller_sandbox
from autoorg_core.file_store import (
    FileStore,
    FileStoreError,
    InMemoryFileStore,
    OrgFile,
    contains_file_type,
    extract_files,
    has_file_fields,
    is_file_list_type,
    is_file_type,
    is_image_media_type,
    is_optional_type,
    is_text_media_type,
    unwrap_optional_type,
)
from autoorg_core.ingress_inbox import agent_thread_key
from autoorg_core.kernel import OrgAclDeniedError, OrgContractViolationError, eval_decision
from autoorg_core.memory_backends import ScopedMemoryBroker
from autoorg_core.thread_store import ThreadStore
from autoorg_core.value_types import OrgValueTypeError, coerce_payload, coerce_return_value
from ._provider_utils import TokenUsage, usage_split
from .bedrock_drivers import BedrockConverseClient, BedrockConverseError, BedrockSettings, run_converse_turn
from .model_failures import is_transient_model_failure, record_error_escalation, summarize_error
from .vertex_drivers import VertexError, VertexGenerateClient, run_vertex_turn

class _AgentTurnState(TypedDict):
    messages: list[dict[str, Any]]
    turns_used: int
    tokens_used: int
    emitted: list[dict[str, Any]]
    pending_tool_calls: list[dict[str, Any]]
    escalated: bool
    escalation_reason: str


def _map_json_type(aorg_type: str) -> str:
    return {"Int": "integer", "Bool": "boolean", "Float": "number"}.get(unwrap_optional_type(aorg_type), "string")


def _field_json_schema(aorg_type: str, name: str) -> dict[str, Any]:
    if is_file_type(aorg_type):
        return {
            "type": "string",
            "description": f"{name} (File — pass the file's 'id' from the inbound message, a tool result, or create_file)",
        }
    if is_file_list_type(aorg_type):
        return {
            "type": "array",
            "items": {"type": "string"},
            "description": f"{name} (List<File> — array of file 'id' values)",
        }
    unwrapped = unwrap_optional_type(aorg_type)
    if len(unwrapped) > 6 and unwrapped.startswith("List<") and unwrapped.endswith(">"):
        return {
            "type": "array",
            "items": {"type": _map_json_type(unwrapped[5:-1])},
            "description": f"{name} ({aorg_type})",
        }
    return {"type": _map_json_type(unwrapped), "description": f"{name} ({aorg_type})"}


def _coerce_value(val: Any, aorg_type: str) -> Any:
    if val is None:
        return None
    if contains_file_type(aorg_type):
        return val
    unwrapped = unwrap_optional_type(aorg_type)
    if unwrapped == "Int":
        return int(val)
    if unwrapped == "Bool":
        return val if isinstance(val, bool) else str(val).lower() == "true"
    if unwrapped == "Float":
        f = float(val)
        if not math.isfinite(f):
            raise ValueError(f"Non-finite Float value {val!r} is not allowed.")
        return f
    if unwrapped.startswith("List<") and isinstance(val, list):
        return val
    return str(val)


def agent_emit_envelope_id(agent_name: str, inbound_envelope_id: str, ordinal: int) -> str:
    """Matches .NET `OrgFabricEngine.AgentEmitEnvelopeId`, so both runtimes dedup a redelivered activation."""
    return "agt_" + identity_digest("autoorg.agent_emit.v1", agent_name, inbound_envelope_id, str(ordinal))[:32]


class _ToolCallError(Exception):
    """A model-produced tool call that cannot be executed; reported back to the model."""


# Model-input failures surfaced to the model as tool errors instead of aborting the agent run.
_RECOVERABLE_TOOL_ERRORS = (_ToolCallError, ValueError, TypeError, KeyError, OverflowError, OrgContractViolationError)

# Refusals by the org's own rules, never failures of the model.
_POLICY_ERRORS = (PermissionError, OrgAclDeniedError, OrgContractViolationError)

_log = logging.getLogger(__name__)


def _coerce_args(args: dict[str, Any], decls: list[dict[str, Any]]) -> dict[str, Any]:
    missing = [d["name"] for d in decls if args.get(d["name"]) is None and not is_optional_type(d["typeName"])]
    if missing:
        raise _ToolCallError(f"missing required argument(s): {', '.join(missing)}")
    return {d["name"]: _coerce_value(args.get(d["name"]), d["typeName"]) for d in decls}


def _as_key(val: Any) -> str | None:
    if val is None:
        return None
    return str(val) or None


def pin_agent_correlation_keys(
    fields: list[dict[str, Any]], inbound_payload: dict[str, Any] | None, args: dict[str, Any]
) -> str | None:
    """Pins each outbound `Id` field to the same-named, non-empty inbound field (matches .NET
    `OrgFabricEngine.PinAgentCorrelationKeys`). Fills omitted values in `args` in place and returns a
    rejection message when the model chose a different key."""
    if not inbound_payload:
        return None
    for f in fields:
        if f["typeName"] != "Id" or f["name"] not in inbound_payload:
            continue
        pinned = _as_key(inbound_payload[f["name"]])
        if pinned is None:
            continue
        given = _as_key(args.get(f["name"]))
        if given is None:
            args[f["name"]] = pinned
        elif given != pinned:
            return (f"Rejected: field '{f['name']}' is pinned to the inbound correlation key '{pinned}' "
                    f"(got '{given}'). Re-emit with {f['name']}='{pinned}'.")
    return None


def _parse_tool_arguments(raw: Any) -> dict[str, Any]:
    if isinstance(raw, dict):
        return raw
    try:
        parsed = json.loads(raw or "{}")
    except (json.JSONDecodeError, TypeError) as exc:
        raise _ToolCallError(f"arguments are not valid JSON: {exc}") from exc
    if not isinstance(parsed, dict):
        raise _ToolCallError("arguments must be a JSON object")
    return parsed


class LangGraphAgentRunner:
    """
    Provider-neutral LangGraph agent loop (`agent` <-> `tools` -> `escalate`).

    Foundry chat/responses calls use the OpenAI client. Bedrock turns call `bedrock_drivers`.
    Compaction asks `resolve_model_provider` so a summarizer tier does not inherit the agent provider.
    """

    def __init__(
        self,
        bundle: dict[str, Any],
        client: OpenAI,
        model_tiers: dict[str, dict[str, Any]],
        memory: ScopedMemoryBroker,
        threads: ThreadStore,
        tools_registry: dict[str, Callable[[str, dict[str, Any], dict[str, Any]], Any]],
        tunable_overrides: dict[str, float] | None,
        record_flight: Callable[..., None],
        skill_overrides: dict[str, Any] | None = None,
        base_dir: Path | None = None,
        foundry_endpoint: str = "",
        bindings: dict[str, Any] | None = None,
        custom_compactor: Callable[[str, list[dict[str, Any]], dict[str, Any]], list[dict[str, Any]]] | None = None,
        budgets: Any = None,
        bedrock: BedrockConverseClient | None = None,
        bedrock_settings: BedrockSettings | None = None,
        openrouter: OpenAI | None = None,
        openrouter_settings: Any = None,
        vertex: VertexGenerateClient | None = None,
        vertex_settings: Any = None,
        github_copilot: OpenAI | None = None,
        github_copilot_settings: Any = None,
        pin_agent_correlation_keys: bool = True,
        foundry_api_key: str | None = None,
        file_store: FileStore | None = None,
        file_scope: str | None = None,
        sandboxes: Any = None,
        on_tool_budget_exceeded: Callable[[ToolBudgetExceededError], None] | None = None,
    ):
        self._bundle = bundle
        self._ir = bundle["ir"]
        self._client = client
        self._model_tiers = model_tiers
        self._memory = memory
        self._threads = threads
        self._tools_registry = tools_registry
        self._tunable_overrides = tunable_overrides
        self._record_flight = record_flight
        self._skill_overrides = skill_overrides or {}
        self._base_dir = base_dir
        self._foundry_endpoint = foundry_endpoint
        self._foundry_api_key = foundry_api_key
        self._bedrock = bedrock
        self._bedrock_settings = bedrock_settings
        self._openrouter = openrouter
        self._openrouter_settings = openrouter_settings
        self._vertex = vertex
        self._vertex_settings = vertex_settings
        self._github_copilot = github_copilot
        self._github_copilot_settings = github_copilot_settings
        self._pin_agent_correlation_keys = pin_agent_correlation_keys
        self._file_store: FileStore = file_store or InMemoryFileStore()
        self._file_scope: str = file_scope or str(self._ir.get("name") or "default")
        self._sandboxes = sandboxes
        self._corr_files_lock = threading.Lock()
        self._max_tracked_file_correlations = 4096
        self._correlation_files: OrderedDict[str, dict[str, OrgFile]] = OrderedDict()
        self._bindings = bindings or {}
        self._custom_compactor = custom_compactor
        self._budgets = budgets
        self._on_tool_budget_exceeded = on_tool_budget_exceeded
        self._messages = {m["name"]: m for m in self._ir["messages"]}
        self._decisions = {d["name"]: d for d in self._ir["decisions"]}
        self._tools_ir = {t["name"]: t for t in self._ir["tools"]}
        self._skills_ir = {s["name"]: s for s in (self._ir.get("skills") or [])}
        self._mem_by_name = {m["name"]: m for m in self._ir["memories"]}
        self._groups_by_name = {g["name"]: g for g in self._ir["memoryGroups"]}
        self._thread_locks: dict[str, threading.Lock] = {}
        self._thread_locks_guard = threading.Lock()
        self._denied_agent_tools = {
            r["toolName"]
            for p in self._ir.get("policies", [])
            for r in p.get("rules", [])
            if r.get("$type") == "deny_agent_tool"
        }

    def build_shared_memory_tools(
        self,
        corr_id: str,
        agent_ir: dict[str, Any],
    ) -> tuple[list[dict[str, Any]], dict[str, Callable[[dict[str, Any]], str]]]:
        from autoorg_core.memory_graph_backend import (
            GraphLineageCapability,
            GraphMutationCapability,
            GraphTraversalCapability,
        )

        agent_name = agent_ir["name"]
        tool_schemas: list[dict[str, Any]] = []
        tool_handlers: dict[str, Callable[[dict[str, Any]], str]] = {}

        for mgb in agent_ir.get("memoryGroups", []):
            grp = self._groups_by_name[mgb["groupName"]]
            att = mgb.get("attenuatedPerms")
            for store_name, modes in grp["grants"].items():
                can_read = "read" in modes and (att is None or "read" in att)
                can_write = "write" in modes and (att is None or "write" in att)
                can_propose = "propose" in modes and (att is None or "propose" in att)

                mem_kind = self._mem_by_name.get(store_name, {}).get("kind")
                shared_backend = self._memory.get_shared_backend(store_name)
                has_traversal = isinstance(shared_backend, GraphTraversalCapability)
                has_mutation = isinstance(shared_backend, GraphMutationCapability)
                has_lineage = isinstance(shared_backend, GraphLineageCapability)

                if can_read and mem_kind in ("Semantic", "Graph"):
                    tname = f"query_memory_{store_name}"
                    q_params = (
                        {
                            "type": "object",
                            "properties": {
                                "query": {"type": "string"},
                                "kind": {"type": "string"},
                                "tag": {"type": "string"},
                            },
                            "additionalProperties": False,
                        }
                        if has_traversal
                        else {"type": "object", "properties": {"query": {"type": "string"}}, "required": ["query"], "additionalProperties": False}
                    )
                    tool_schemas.append({
                        "name": tname,
                        "description": (
                            f"Search knowledge graph shared memory '{store_name}'."
                            if mem_kind == "Graph"
                            else f"Semantic vector search over shared memory '{store_name}'."
                        ),
                        "parameters": q_params,
                    })

                    def make_q(_sn=store_name, _mgb=mgb, _ht=has_traversal):
                        def _handle(args: dict[str, Any]) -> str:
                            q = str(args.get("query", "") or "")
                            if _ht:
                                hits = self._memory.query_graph_filtered(
                                    agent_name, [_mgb], _sn,
                                    query=q or None,
                                    kind=args.get("kind"),
                                    tag=args.get("tag"),
                                    top_k=5,
                                )
                            else:
                                hits = self._memory.query_canonical(agent_name, [_mgb], _sn, q, top_k=3)
                            self._record_flight(corr_id, f"Memory:{_sn}", "MEMORY_SEARCH", f"q='{q}' -> {len(hits)} hits")
                            return "\n".join(hits) if hits else "(no matches)"
                        return _handle

                    tool_handlers[tname] = make_q()

                if can_read and has_traversal:
                    tname = f"graph_neighbors_{store_name}"
                    tool_schemas.append({
                        "name": tname,
                        "description": f"Traverse connected neighbor nodes in graph memory '{store_name}'.",
                        "parameters": {
                            "type": "object",
                            "properties": {
                                "node_id": {"type": "string"},
                                "direction": {"type": "string"},
                                "edge_label": {"type": "string"},
                                "depth": {"type": "integer"},
                            },
                            "required": ["node_id"],
                            "additionalProperties": False,
                        },
                    })

                    def make_nb(_sn=store_name, _mgb=mgb):
                        def _handle(args: dict[str, Any]) -> str:
                            nid = str(args.get("node_id", ""))
                            nbs = self._memory.get_graph_neighbors(
                                agent_name, [_mgb], _sn, nid,
                                direction=str(args.get("direction") or "both"),
                                edge_label=args.get("edge_label"),
                                depth=int(args.get("depth") or 1),
                            )
                            self._record_flight(corr_id, f"Memory:{_sn}", "MEMORY_GRAPH_NEIGHBORS", f"node={nid} -> {len(nbs)}")
                            return "\n".join(f"- [{n.label} | id={n.id}] {n.body}" for n in nbs) if nbs else "No connected neighbors found."
                        return _handle

                    tool_handlers[tname] = make_nb()

                if can_write and has_mutation:
                    edge_params = {
                        "type": "object",
                        "properties": {
                            "from_node_id": {"type": "string"},
                            "edge_label": {"type": "string"},
                            "to_node_id": {"type": "string"},
                        },
                        "required": ["from_node_id", "edge_label", "to_node_id"],
                        "additionalProperties": False,
                    }
                    ln_name = f"graph_link_{store_name}"
                    tool_schemas.append({
                        "name": ln_name,
                        "description": f"Add a directed labeled edge between two nodes in graph memory '{store_name}'.",
                        "parameters": edge_params,
                    })

                    def make_link(_sn=store_name, _mgb=mgb):
                        def _handle(args: dict[str, Any]) -> str:
                            f, l, t = str(args["from_node_id"]), str(args["edge_label"]), str(args["to_node_id"])
                            c = self._memory.link_graph_nodes(agent_name, [_mgb], _sn, f, l, t)
                            self._record_flight(corr_id, f"Memory:{_sn}", "MEMORY_GRAPH_LINK", f"{f}-[{l}]->{t}")
                            return f"Linked {f} -[{l}]-> {t} (commit={c})."
                        return _handle

                    tool_handlers[ln_name] = make_link()

                    un_name = f"graph_unlink_{store_name}"
                    tool_schemas.append({
                        "name": un_name,
                        "description": f"Remove a directed labeled edge between two nodes in graph memory '{store_name}'.",
                        "parameters": edge_params,
                    })

                    def make_unlink(_sn=store_name, _mgb=mgb):
                        def _handle(args: dict[str, Any]) -> str:
                            f, l, t = str(args["from_node_id"]), str(args["edge_label"]), str(args["to_node_id"])
                            c = self._memory.unlink_graph_nodes(agent_name, [_mgb], _sn, f, l, t)
                            self._record_flight(corr_id, f"Memory:{_sn}", "MEMORY_GRAPH_UNLINK", f"{f}-[{l}]->{t}")
                            return f"Unlinked {f} -[{l}]-> {t} (commit={c})."
                        return _handle

                    tool_handlers[un_name] = make_unlink()

                if can_write and has_lineage:
                    sup_name = f"graph_supersede_{store_name}"
                    tool_schemas.append({
                        "name": sup_name,
                        "description": f"Supersede an outdated claim in graph memory '{store_name}' preserving lineage.",
                        "parameters": {
                            "type": "object",
                            "properties": {
                                "old_node_id": {"type": "string"},
                                "label": {"type": "string"},
                                "body": {"type": "string"},
                                "source_uri": {"type": "string"},
                            },
                            "required": ["old_node_id", "label", "body"],
                            "additionalProperties": False,
                        },
                    })

                    def make_sup(_sn=store_name, _mgb=mgb):
                        def _handle(args: dict[str, Any]) -> str:
                            nid, c = self._memory.supersede_graph_node(
                                agent_name, [_mgb], _sn,
                                str(args["old_node_id"]), str(args["label"]), str(args["body"]),
                                source_uri=args.get("source_uri"),
                            )
                            self._record_flight(corr_id, f"Memory:{_sn}", "MEMORY_GRAPH_SUPERSEDE", f"{args['old_node_id']}->{nid}")
                            return f"Superseded {args['old_node_id']} with {nid} (commit={c})."
                        return _handle

                    tool_handlers[sup_name] = make_sup()

                if can_read and has_lineage:
                    rev_name = f"graph_review_{store_name}"
                    tool_schemas.append({
                        "name": rev_name,
                        "description": f"List expired, disputed, overdue, or superseded nodes in graph memory '{store_name}'.",
                        "parameters": {"type": "object", "properties": {}, "additionalProperties": False},
                    })

                    def make_rev(_sn=store_name, _mgb=mgb):
                        def _handle(args: dict[str, Any]) -> str:
                            items = self._memory.list_graph_review_items(agent_name, [_mgb], _sn)
                            self._record_flight(corr_id, f"Memory:{_sn}", "MEMORY_GRAPH_REVIEW", f"{len(items)} item(s)")
                            return "\n- ".join(items) if items else "No review items."
                        return _handle

                    tool_handlers[rev_name] = make_rev()

                if can_write:
                    tname = f"write_memory_{store_name}"
                    tool_schemas.append({
                        "name": tname,
                        "description": f"Write/upsert into shared memory '{store_name}'.",
                        "parameters": {
                            "type": "object",
                            "properties": {"key": {"type": "string"}, "value": {"type": "string"}},
                            "required": ["key", "value"],
                            "additionalProperties": False,
                        },
                    })

                    def make_w(_sn=store_name, _mgb=mgb):
                        def _handle(args: dict[str, Any]) -> str:
                            k, v = str(args.get("key", corr_id)), str(args.get("value", ""))
                            self._memory.write_canonical(agent_name, [_mgb], _sn, k, v)
                            self._record_flight(corr_id, f"Agent:{agent_name}", "MEMORY_WRITE", f"{_sn}[{k}]={v}")
                            return f"Wrote {_sn}[{k}]"
                        return _handle

                    tool_handlers[tname] = make_w()

                if can_propose:
                    tname = f"propose_memory_{store_name}"
                    tool_schemas.append({
                        "name": tname,
                        "description": f"Propose lesson to '{store_name}' staging quarantine.",
                        "parameters": {"type": "object", "properties": {"lesson": {"type": "string"}}, "required": ["lesson"], "additionalProperties": False},
                    })

                    def make_p(_sn=store_name, _mgb=mgb):
                        def _handle(args: dict[str, Any]) -> str:
                            txt = str(args.get("lesson", ""))
                            self._memory.propose(agent_name, [_mgb], _sn, txt)
                            self._record_flight(corr_id, f"Agent:{agent_name}", "MEMORY_PROPOSE", f"{_sn}: {txt}")
                            return "Staged in quarantine for curation."
                        return _handle

                    tool_handlers[tname] = make_p()

        return tool_schemas, tool_handlers

    def get_shared_memory_tool_names(self, agent_name: str) -> list[str]:
        agent_ir = next(a for a in self._ir.get("agents", []) if a["name"] == agent_name)
        schemas, _ = self.build_shared_memory_tools("inspect", agent_ir)
        return [s["name"] for s in schemas]

    def _thread_key(self, agent_ir: dict[str, Any], payload: dict[str, Any], corr_id: str) -> str | None:
        return agent_thread_key(agent_ir.get("threadByField"), payload, corr_id, str)

    def _thread_lock(self, lk_key: str) -> threading.Lock:
        with self._thread_locks_guard:
            return self._thread_locks.setdefault(lk_key, threading.Lock())

    def register_correlation_files(self, corr_id: str, files: list[OrgFile]) -> None:
        if not files:
            return
        with self._corr_files_lock:
            bucket = self._correlation_files.get(corr_id)
            if bucket is None:
                while len(self._correlation_files) >= self._max_tracked_file_correlations:
                    self._correlation_files.popitem(last=False)
                bucket = {}
                self._correlation_files[corr_id] = bucket
            else:
                self._correlation_files.move_to_end(corr_id)
            for f in files:
                bucket[f.id] = f

    def register_envelope_files(self, corr_id: str, msg_type: str, payload: dict[str, Any]) -> None:
        mdecl = self._messages.get(msg_type)
        if mdecl is None or not has_file_fields(mdecl):
            return
        extracted = extract_files(payload, mdecl.get("fields") or [])
        if extracted:
            self.register_correlation_files(corr_id, [f for _, f in extracted])

    def register_returned_files(self, corr_id: str, return_type: str, value: Any) -> None:
        if value is None:
            return
        if is_file_type(return_type):
            parsed, _ = OrgFile.try_from_obj(value)
            if parsed is not None:
                self.register_correlation_files(corr_id, [parsed])
        elif is_file_list_type(return_type) and isinstance(value, (list, tuple)):
            found: list[OrgFile] = []
            for item in value:
                parsed, _ = OrgFile.try_from_obj(item)
                if parsed is not None:
                    found.append(parsed)
            if found:
                self.register_correlation_files(corr_id, found)

    def _resolve_correlation_file_arg(
        self, corr_id: str, field_name: str, type_name: str, raw_val: Any
    ) -> tuple[Any, str | None]:
        if raw_val is None:
            if is_optional_type(type_name):
                return None, None
            return None, f"Rejected: field '{field_name}' ({type_name}) is required."

        with self._corr_files_lock:
            allowed = dict(self._correlation_files.get(corr_id) or {})

        def _resolve_one(item: Any) -> tuple[dict[str, Any] | None, str | None]:
            if isinstance(item, str):
                fid = item.strip()
                known = allowed.get(fid)
                if known is not None:
                    return known.to_dict(), None
                return None, (
                    f"Rejected: file '{fid}' is not available in correlation '{corr_id}'. "
                    "Pass a file id from the inbound message, a tool result, or create_file."
                )
            parsed, err = OrgFile.try_from_obj(item)
            if parsed is not None:
                if self._pin_agent_correlation_keys:
                    known = allowed.get(parsed.id)
                    if known is None:
                        return None, (
                            f"Rejected: file '{parsed.id}' is not available in correlation '{corr_id}'. "
                            "Pass a file id from the inbound message, a tool result, or create_file."
                        )
                    return known.to_dict(), None
                return parsed.to_dict(), None
            return None, f"Rejected: field '{field_name}' must be a valid File id or File descriptor ({err})."

        if is_file_type(type_name):
            return _resolve_one(raw_val)
        if is_file_list_type(type_name):
            if isinstance(raw_val, str):
                d, err = _resolve_one(raw_val)
                return ([d], None) if err is None else (None, err)
            if not isinstance(raw_val, (list, tuple)):
                return None, f"Rejected: field '{field_name}' ({type_name}) must be an array of file ids."
            out: list[dict[str, Any]] = []
            for item in raw_val:
                d, err = _resolve_one(item)
                if err is not None:
                    return None, err
                assert d is not None
                out.append(d)
            return out, None
        return raw_val, None

    def _build_user_content(
        self,
        corr_id: str,
        msg_type: str,
        user_prompt: str,
        payload: dict[str, Any],
        protocol: str,
    ) -> str | list[dict[str, Any]]:
        mdecl = self._messages.get(msg_type)
        if mdecl is None or not has_file_fields(mdecl):
            return user_prompt
        files = extract_files(payload, mdecl.get("fields") or [])
        if not files:
            return user_prompt

        self.register_correlation_files(corr_id, [f for _, f in files])
        text_sections: list[str] = [user_prompt]
        binary_blocks: list[dict[str, Any]] = []

        for field_name, f in files:
            label = f.filename or f.id
            if f.size_bytes > self._file_store.max_model_bytes:
                text_sections.append(
                    f"[File '{label}' (field={field_name}, id={f.id}, media_type={f.media_type}, size_bytes={f.size_bytes}) "
                    f"exceeds max_model_bytes ({self._file_store.max_model_bytes}); bytes were not inlined.]"
                )
                continue
            try:
                loaded = self._file_store.read_bytes(self._file_scope, f.id, max_bytes=self._file_store.max_model_bytes)
            except FileStoreError as exc:
                text_sections.append(f"[File '{label}' (field={field_name}, id={f.id}) could not be attached: {exc}]")
                continue
            if loaded is None:
                text_sections.append(
                    f"[File '{label}' (field={field_name}, id={f.id}, media_type={f.media_type}) was not found in the file store.]"
                )
                continue
            _, data = loaded
            if is_text_media_type(f.media_type):
                text = data.decode("utf-8", errors="replace")
                text_sections.append(
                    f"--- Attached File '{label}' (field={field_name}, id={f.id}, media_type={f.media_type}) ---\n"
                    f"{text}\n--- End File '{label}' ---"
                )
            elif protocol in ("converse", "generate_content"):
                binary_blocks.append({
                    "type": "file_bytes",
                    "media_type": f.media_type,
                    "filename": label,
                    "bytes": data,
                })
            else:
                b64 = base64.b64encode(data).decode("ascii")
                data_uri = f"data:{f.media_type};base64,{b64}"
                if protocol == "responses":
                    if is_image_media_type(f.media_type):
                        binary_blocks.append({"type": "input_image", "image_url": data_uri})
                    else:
                        binary_blocks.append({"type": "input_file", "filename": label, "file_data": data_uri})
                else:
                    if is_image_media_type(f.media_type):
                        binary_blocks.append({"type": "image_url", "image_url": {"url": data_uri}})
                    else:
                        binary_blocks.append({"type": "file", "file": {"filename": label, "file_data": data_uri}})

        combined_text = "\n\n".join(text_sections)
        if not binary_blocks:
            return combined_text
        text_type = "input_text" if protocol == "responses" else "text"
        return [{"type": text_type, "text": combined_text}] + binary_blocks

    def enter_ingress_thread_wait(self, admission: Any, agent_ir: dict[str, Any], envelope: dict[str, Any], corr_id: str) -> Any:
        """Reserve a public ingress root's place in a threaded agent's thread-lock queue before any budget or model
        work, so a saturated thread is shed with `429` without side effects. Released once the thread lock is held."""
        thread_key = self._thread_key(agent_ir, envelope["payload"], corr_id)
        if thread_key is None:
            return None
        lk_key = f"{agent_ir['name']}::{thread_key}"
        return admission.enter_key_wait(lk_key, self._thread_lock(lk_key).locked())

    def run_agent(
        self,
        corr_id: str,
        sender: str,
        agent_ir: dict[str, Any],
        msg_type: str,
        payload: dict[str, Any],
        inbound_envelope_id: str | None = None,
        ingress_thread_waiter: Any = None,
        on_waiter_delta: Callable[[int, str], None] | None = None,
        retry_transient: bool = False,
        on_model_error: Callable[[Exception], None] | None = None,
    ) -> tuple[list[dict[str, Any]], str | None]:
        """Returns the emitted messages and, when the agent escalated, the reason.

        `inbound_envelope_id` makes emitted envelope ids deterministic, so a redelivered inbound
        message re-emits the same ids and receivers dedup them across restarts and replicas.
        `retry_transient` says a durable batch will redeliver the message: a transient model failure
        that had no side effects is then raised instead of escalated."""
        started = time.monotonic()
        agent_name = agent_ir["name"]
        from autoorg_core.bindings import require_model_tier
        tier_cfg = require_model_tier(self._model_tiers, agent_ir["modelTier"])
        deployment = tier_cfg["deployment"]
        provider_kind = str(tier_cfg.get("provider") or "foundry").strip().lower()
        default_protocol = {"bedrock": "converse", "vertex": "generate_content"}.get(provider_kind, "chat_completions")
        protocol = str(tier_cfg.get("protocol") or default_protocol).strip().lower()
        if provider_kind == "bedrock" and protocol != "converse":
            raise ValueError(
                f"Agent '{agent_ir['name']}' uses provider 'bedrock', which only supports protocol 'converse' (got '{protocol}')."
            )
        if provider_kind == "bedrock" and self._bedrock is None:
            raise RuntimeError(
                f"Agent '{agent_ir['name']}' uses provider 'bedrock' but no Bedrock client is configured. "
                "Set [bedrock].region or AWS_REGION."
            )
        if provider_kind == "openrouter" and protocol != "chat_completions":
            raise ValueError(
                f"Agent '{agent_ir['name']}' uses provider 'openrouter', which only supports protocol 'chat_completions' (got '{protocol}')."
            )
        if provider_kind == "openrouter" and self._openrouter is None:
            raise RuntimeError(
                f"Agent '{agent_ir['name']}' uses provider 'openrouter' but no API key is configured. "
                "Set [openrouter].api_key or OPENROUTER_API_KEY."
            )
        if provider_kind == "vertex" and protocol != "generate_content":
            raise ValueError(
                f"Agent '{agent_ir['name']}' uses provider 'vertex', which only supports protocol 'generate_content' (got '{protocol}')."
            )
        if provider_kind == "vertex" and self._vertex is None:
            raise RuntimeError(
                f"Agent '{agent_ir['name']}' uses provider 'vertex' but no Vertex AI client is configured. "
                "Set [vertex].project or GOOGLE_CLOUD_PROJECT."
            )
        active_openai_client = self._openrouter if provider_kind == "openrouter" else self._client
        if provider_kind == "github_copilot":
            if self._github_copilot is None:
                raise RuntimeError("GitHub Copilot model provider has no configured client.")
            if protocol not in ("chat_completions", "responses"):
                raise ValueError(f"Unsupported GitHub Copilot protocol '{protocol}'.")
            active_openai_client = self._github_copilot
        max_turns = int(agent_ir["maxTurns"])
        max_tokens = int(agent_ir.get("maxTokens") or 250_000)

        # 1. Build capability-jailed tool specs & dispatch table
        tool_schemas: list[dict[str, Any]] = []
        tool_handlers: dict[str, Callable[[dict[str, Any]], str]] = {}
        emitted_out: list[dict[str, Any]] = []
        usage = TokenUsage()
        tool_calls: list[str] = []
        emit_ordinal = [0]
        emit_ordinal_lock = threading.Lock()

        def next_emit_envelope_id() -> str:
            if inbound_envelope_id is None:
                return f"lg_ag_{agent_name}_{uuid.uuid4().hex}"
            with emit_ordinal_lock:
                emit_ordinal[0] += 1
                ordinal = emit_ordinal[0]
            return agent_emit_envelope_id(agent_name, inbound_envelope_id, ordinal)

        # 1A. Typed `emit_<Msg>_to_<Target>` tools
        for route in agent_ir["emits"]:
            mdecl = self._messages[route["msgType"]]
            for tgt in route["targets"]:
                tname = f"emit_{route['msgType']}_to_{tgt}"
                props = {f["name"]: _field_json_schema(f["typeName"], f["name"]) for f in mdecl["fields"]}
                req = [f["name"] for f in mdecl["fields"] if not is_optional_type(f["typeName"])]
                tool_schemas.append({
                    "name": tname,
                    "description": f"Emit typed message '{route['msgType']}' to '{tgt}'.",
                    "parameters": {"type": "object", "properties": props, "required": req, "additionalProperties": False},
                })

                def make_emit_handler(_route=route, _tgt=tgt, _mdecl=mdecl):
                    def _handle(args: dict[str, Any]) -> str:
                        args = dict(args)
                        for f in _mdecl["fields"]:
                            if contains_file_type(f["typeName"]):
                                resolved, ferr = self._resolve_correlation_file_arg(corr_id, f["name"], f["typeName"], args.get(f["name"]))
                                if ferr is not None:
                                    self._record_flight(corr_id, f"Agent:{agent_name}", "AGENT_EMIT_REJECTED",
                                                        f"{_route['msgType']} -> {_tgt}: {ferr}")
                                    return ferr
                                args[f["name"]] = resolved
                        if self._pin_agent_correlation_keys:
                            rejection = pin_agent_correlation_keys(_mdecl["fields"], payload, args)
                            if rejection is not None:
                                self._record_flight(corr_id, f"Agent:{agent_name}", "AGENT_EMIT_REJECTED",
                                                    f"{_route['msgType']} -> {_tgt}: {rejection}")
                                return rejection
                        coerced = _coerce_args(args, _mdecl["fields"])
                        try:
                            coerced = coerce_payload(self._messages, _route["msgType"], coerced)
                        except OrgValueTypeError as exc:
                            msg = f"Rejected: {exc}"
                            self._record_flight(corr_id, f"Agent:{agent_name}", "AGENT_EMIT_REJECTED",
                                                f"{_route['msgType']} -> {_tgt}: {msg}")
                            return msg
                        emitted_out.append({
                            "envelope_id": next_emit_envelope_id(),
                            "sender": agent_name,
                            "target": _tgt,
                            "msg_type": _route["msgType"],
                            "payload": coerced,
                        })
                        self._record_flight(corr_id, f"Agent:{agent_name}", "AGENT_EMIT", f"{_route['msgType']} -> {_tgt}")
                        return f"Queued {_route['msgType']} -> {_tgt}"
                    return _handle

                tool_handlers[tname] = make_emit_handler()

        # 1B. Pure `decide_<Decision>` tools
        for dname in agent_ir.get("decisions", []):
            dec = self._decisions[dname]
            tname = f"decide_{dname}"
            props = {p["name"]: {"type": _map_json_type(p["typeName"])} for p in dec["params"]}
            tool_schemas.append({
                "name": tname,
                "description": f"Evaluate pure decision table '{dname}'.",
                "parameters": {"type": "object", "properties": props, "required": [p["name"] for p in dec["params"]], "additionalProperties": False},
            })

            def make_dec_handler(_dec=dec):
                def _handle(args: dict[str, Any]) -> str:
                    d_env = _coerce_args(args, _dec["params"])
                    res = eval_decision(_dec, d_env, self._decisions, self._tunable_overrides)
                    txt = str(sorted(res)) if isinstance(res, set) else str(res)
                    self._record_flight(corr_id, f"Agent:{agent_name}", "AGENT_DECIDE_SIM", f"{_dec['name']} => {txt}")
                    return txt
                return _handle

            tool_handlers[tname] = make_dec_handler()

        # 1C. Private memory write tools
        for pm in (agent_ir.get("privateMemories") or []):
            pm_name = pm["name"]
            tname = f"private_write_{pm_name}"
            tool_schemas.append({
                "name": tname,
                "description": f"Write to isolated private_memory '{pm_name}' (invisible to all other agents).",
                "parameters": {
                    "type": "object",
                    "properties": {"key": {"type": "string"}, "value": {"type": "string"}},
                    "required": ["key", "value"],
                    "additionalProperties": False,
                },
            })

            def make_priv_handler(_pm=pm_name):
                def _handle(args: dict[str, Any]) -> str:
                    k, v = str(args.get("key", corr_id)), str(args.get("value", ""))
                    self._memory.write_private(agent_name, agent_name, _pm, k, v)
                    self._record_flight(corr_id, f"PrivateMem:{agent_name}.{_pm}", "PRIVATE_MEMORY_WRITE", f"{k}={v}")
                    return f"Saved private_memory {_pm}[{k}]"
                return _handle

            tool_handlers[tname] = make_priv_handler()

        # 1D. Shared memory tools (query / write / propose + opt-in graph capabilities)
        sm_schemas, sm_handlers = self.build_shared_memory_tools(corr_id, agent_ir)
        tool_schemas.extend(sm_schemas)
        tool_handlers.update(sm_handlers)

        # 1E. Typed external tools
        for tb in agent_ir.get("tools", []):
            tn = tb["toolName"]
            if tn in self._denied_agent_tools:
                raise PermissionError(f"Policy firewall denies agent '{agent_name}' binding tool '{tn}'")
            tdecl = self._tools_ir[tn]
            allowed_ops = set(tb["allowedOps"]) if tb.get("allowedOps") else {o["name"] for o in tdecl["opDecls"]}
            for op in tdecl["opDecls"]:
                if op["name"] not in allowed_ops:
                    continue
                fn_name = f"{tn.replace('.', '_')}_{op['name']}"
                props = {p["name"]: _field_json_schema(p["typeName"], p["name"]) for p in op["params"]}
                req_params = [p["name"] for p in op["params"] if not is_optional_type(p["typeName"])]
                tool_schemas.append({
                    "name": fn_name,
                    "description": f"Invoke '{tn}.{op['name']}' -> {op['returnType']}.",
                    "parameters": {"type": "object", "properties": props, "required": req_params, "additionalProperties": False},
                })

                def make_ext_tool(_tn=tn, _op=op):
                    def _handle(args: dict[str, Any]) -> str:
                        resolved_args = dict(args)
                        for p in _op["params"]:
                            if contains_file_type(p["typeName"]):
                                resolved, ferr = self._resolve_correlation_file_arg(corr_id, p["name"], p["typeName"], resolved_args.get(p["name"]))
                                if ferr is not None:
                                    return ferr
                                resolved_args[p["name"]] = resolved
                        coerced = _coerce_args(resolved_args, _op["params"])
                        ctx = {
                            "correlation_id": corr_id,
                            "caller_principal": agent_name,
                            "idempotency_key": None,
                            "caller_key": thread_key,
                        }
                        tool = self._tools_registry[_tn]
                        budget = self._budgets.reserve_tool_call(corr_id, _tn) if self._budgets is not None else nullcontext()
                        call_started = time.monotonic()
                        try:
                            with push_caller_sandbox(active_caller_sandbox), budget as cost:
                                res = tool(_op["name"], ctx, coerced)
                        except ToolBudgetExceededError as exc:
                            if self._on_tool_budget_exceeded is not None:
                                self._on_tool_budget_exceeded(exc)
                            else:
                                self._record_flight(corr_id, f"Budget:{exc.snapshot.breached_budget_name}", "BUDGET_EXCEEDED", str(exc))
                            return f"BUDGET_EXCEEDED: {exc}"
                        latency_ms = int((time.monotonic() - call_started) * 1000)
                        if contains_file_type(_op["returnType"]):
                            res = coerce_return_value(f"{_tn}.{_op['name']}", _op["returnType"], res)
                            self.register_returned_files(corr_id, _op["returnType"], res)
                        self._record_flight(corr_id, f"Tool:{_tn}.{_op['name']}", "AGENT_TOOL_CALL", f"caller={agent_name}",
                                            latency_ms=latency_ms, cost_usd=cost or None)
                        if contains_file_type(_op["returnType"]) and res is not None:
                            return json.dumps(res)
                        return str(res)
                    return _handle

                tool_handlers[fn_name] = make_ext_tool()

        # 1F. Built-in `create_file` tool for agents whose outbound `emits` declare a `File` or `List<File>` field.
        emits_file = any(
            route["msgType"] in self._messages and has_file_fields(self._messages[route["msgType"]])
            for route in agent_ir["emits"]
        )
        if emits_file:
            tool_schemas.append({
                "name": "create_file",
                "description": "Create a UTF-8 text file in the organization's file store and return its File descriptor (use its 'id' in emit_* calls).",
                "parameters": {
                    "type": "object",
                    "properties": {
                        "filename": {"type": "string", "description": "Filename including extension (e.g. 'report.md', 'summary.json', 'data.csv')"},
                        "media_type": {"type": "string", "description": "UTF-8 text MIME type (e.g. 'text/markdown', 'text/plain', 'text/csv', 'application/json')"},
                        "content": {"type": "string", "description": "UTF-8 text content of the file"},
                    },
                    "required": ["filename", "media_type", "content"],
                    "additionalProperties": False,
                },
            })

            def _handle_create_file(args: dict[str, Any]) -> str:
                if self._budgets is not None:
                    allowed, bsnap = self._budgets.try_authorize_step(corr_id)
                    if not allowed:
                        self._record_flight(corr_id, f"Budget:{bsnap.breached_budget_name}", "BUDGET_EXCEEDED", bsnap.breach_reason or "budget exceeded")
                        return f"BUDGET_EXCEEDED: {bsnap.breach_reason}"
                filename = str(args.get("filename") or "output.txt")
                media_type = str(args.get("media_type") or "text/plain")
                content = str(args.get("content") or "")
                if not is_text_media_type(media_type):
                    return f"Rejected: create_file only supports text media types (got '{media_type}'). Use a declared tool for binary files."
                try:
                    stored = self._file_store.put_bytes(self._file_scope, content.encode("utf-8"), media_type, filename)
                except FileStoreError as exc:
                    return f"Rejected: {exc}"
                self.register_correlation_files(corr_id, [stored])
                self._record_flight(
                    corr_id,
                    f"Agent:{agent_name}",
                    "AGENT_FILE_CREATED",
                    f"id={stored.id} filename={stored.filename} media_type={stored.media_type} size_bytes={stored.size_bytes}",
                )
                return json.dumps(stored.to_dict())

            tool_handlers["create_file"] = _handle_create_file

        # 2. Ground instructions with private & readable shared memories
        priv_lines = []
        for pm in (agent_ir.get("privateMemories") or []):
            items = self._memory.read_private(agent_name, agent_name, pm["name"])
            if items:
                priv_lines.append(f"[PrivateMemory:{pm['name']}]\n- " + "\n- ".join(items))

        shared_lines = []
        for mgb in agent_ir.get("memoryGroups", []):
            grp = self._groups_by_name[mgb["groupName"]]
            for store_name in grp["grants"]:
                try:
                    items = self._memory.read_canonical(agent_name, [mgb], store_name)
                    if items:
                        shared_lines.append(f"[Memory:{store_name}]\n- " + "\n- ".join(items))
                except PermissionError:
                    pass

        skill_sections = []
        for sk_name in (agent_ir.get("skills") or []):
            sk_body: str | None = None
            ov = self._skill_overrides.get(sk_name)
            if isinstance(ov, dict) and ov.get("source"):
                sp = Path(str(ov["source"]))
                if not sp.is_absolute() and self._base_dir is not None:
                    sp = (self._base_dir / sp).resolve()
                if sp.exists():
                    sk_body = sp.read_text(encoding="utf-8")
            if sk_body is None:
                sk_decl = self._skills_ir.get(sk_name)
                if sk_decl and sk_decl.get("resolvedContent"):
                    sk_body = str(sk_decl["resolvedContent"])
            if sk_body and sk_body.strip():
                skill_sections.append(f"### SKILL: {sk_name}\n{sk_body.strip()}")

        instructions = (
            f"{agent_ir['directive']}\n\n"
            + ("ATTACHED AGENT SKILLS (follow these procedures carefully):\n" + "\n\n".join(skill_sections) + "\n\n" if skill_sections else "")
            + "HARNESS RULES:\n"
            f"- You are organizational agent '{agent_name}'. Correlation ID: '{corr_id}'.\n"
            f"- Hard turn ceiling: {max_turns}.\n"
            "- When ready, you MUST call one of your `emit_*` tools to pass a typed message forward.\n"
            + ("\nYOUR PRIVATE MEMORY:\n" + "\n\n".join(priv_lines) if priv_lines else "")
            + ("\nSHARED ORGANIZATIONAL MEMORY:\n" + "\n\n".join(shared_lines) if shared_lines else "")
        )

        # 3. Load or create persistent thread history if `agent Name[field]` is declared
        thread_key = self._thread_key(agent_ir, payload, corr_id)
        prior_history: list[dict[str, Any]] = []
        thread_note = "fresh"
        if thread_key is not None:
            thread_note = f"thread:{thread_key}"

        # Helper to acquire portable sandbox & register `sandbox_*` tools strictly AFTER acquiring thread lock and dedup check.
        bound_sandbox: Any = None
        bound_sandbox_owner: str | None = None
        active_caller_sandbox: ActiveCallerSandbox | None = None
        sandbox_attached = False

        def _attach_sandbox_under_lock() -> Any:
            nonlocal bound_sandbox, bound_sandbox_owner, active_caller_sandbox, sandbox_attached, instructions
            if sandbox_attached or self._sandboxes is None:
                return bound_sandbox
            resolved_sbx = resolve_agent_sandbox_profile(self._bindings, agent_name)
            if resolved_sbx is None:
                return None
            sbx_profile_name, sbx_profile_cfg = resolved_sbx
            sbx_workspace = resolve_agent_sandbox_workspace(self._bindings, agent_name)
            sbx_owner = sbx_workspace or agent_name
            if thread_key is not None:
                sbx_key = thread_key
            elif sbx_workspace:
                sbx_key = corr_id
            else:
                sbx_key = inbound_envelope_id or f"{corr_id}:{uuid.uuid4().hex[:12]}"
            self._sandboxes.begin_turn(sbx_owner, sbx_key)
            bound_sandbox, _lease, _created, _hydrated = self._sandboxes.acquire(
                sbx_owner, sbx_key, sbx_profile_name, sbx_profile_cfg
            )
            bound_sandbox_owner = sbx_owner
            active_caller_sandbox = ActiveCallerSandbox(
                sandbox=bound_sandbox,
                owner_name=sbx_owner,
                lease_key=sbx_key,
                profile_name=sbx_profile_name,
                profile_cfg=sbx_profile_cfg,
            )
            sandbox_attached = True
            instructions += (
                f"\n\nPORTABLE SANDBOX WORKSPACE:\n"
                f"- Profile: {sbx_profile_name} (backend={bound_sandbox.backend}, id={bound_sandbox.sandbox_id}, workdir={bound_sandbox.workdir})\n"
                f"- Use your `sandbox_*` tools to read, write, edit, list files, and run commands inside your persistent workspace."
            )

            def _register_sandbox_tools(_sbx=bound_sandbox) -> None:
                tool_schemas.extend([
                    {
                        "name": "sandbox_exec",
                        "description": "Run a shell command inside the agent's portable isolated sandbox workspace.",
                        "parameters": {
                            "type": "object",
                            "properties": {
                                "command": {"type": "string"},
                                "working_directory": {"type": "string"},
                                "timeout_sec": {"type": "integer"},
                            },
                            "required": ["command"],
                            "additionalProperties": False,
                        },
                    },
                    {
                        "name": "sandbox_list_files",
                        "description": "List files and directories inside the agent's portable sandbox workspace.",
                        "parameters": {
                            "type": "object",
                            "properties": {"path": {"type": "string"}},
                            "additionalProperties": False,
                        },
                    },
                    {
                        "name": "sandbox_read_file",
                        "description": "Read a UTF-8 text file from the agent's portable sandbox workspace.",
                        "parameters": {
                            "type": "object",
                            "properties": {"path": {"type": "string"}},
                            "required": ["path"],
                            "additionalProperties": False,
                        },
                    },
                    {
                        "name": "sandbox_write_file",
                        "description": "Write or overwrite a UTF-8 text file inside the agent's portable sandbox workspace.",
                        "parameters": {
                            "type": "object",
                            "properties": {"path": {"type": "string"}, "content": {"type": "string"}},
                            "required": ["path", "content"],
                            "additionalProperties": False,
                        },
                    },
                    {
                        "name": "sandbox_edit_file",
                        "description": "Replace an exact substring inside a file in the agent's portable sandbox workspace.",
                        "parameters": {
                            "type": "object",
                            "properties": {"path": {"type": "string"}, "old_text": {"type": "string"}, "new_text": {"type": "string"}},
                            "required": ["path", "old_text", "new_text"],
                            "additionalProperties": False,
                        },
                    },
                    {
                        "name": "sandbox_delete_file",
                        "description": "Delete a file or directory inside the agent's portable sandbox workspace.",
                        "parameters": {
                            "type": "object",
                            "properties": {"path": {"type": "string"}},
                            "required": ["path"],
                            "additionalProperties": False,
                        },
                    },
                ])

                def _exec(a: dict[str, Any]) -> str:
                    try:
                        r = _sbx.exec(
                            str(a.get("command") or ""),
                            working_directory=a.get("working_directory"),
                            timeout_sec=max(1, min(int(a.get("timeout_sec") or 60), 300)),
                        )
                        return json.dumps({
                            "exit_code": r.exit_code,
                            "stdout": r.stdout,
                            "stderr": r.stderr,
                            "duration_ms": r.duration_ms,
                            "timed_out": r.timed_out,
                        })
                    except SandboxError as exc:
                        return f"ERROR ({exc.code}): {exc}"

                def _ls(a: dict[str, Any]) -> str:
                    try:
                        entries = _sbx.list_files(str(a.get("path") or "."))
                        return json.dumps([
                            {"path": e.path, "is_directory": e.is_directory, "size_bytes": e.size_bytes, "read_only": e.readonly}
                            for e in entries
                        ])
                    except SandboxError as exc:
                        return f"ERROR ({exc.code}): {exc}"

                def _rf(a: dict[str, Any]) -> str:
                    try:
                        return _sbx.read_file_text(str(a["path"]))
                    except SandboxError as exc:
                        return f"ERROR ({exc.code}): {exc}"

                def _wf(a: dict[str, Any]) -> str:
                    try:
                        content = str(a.get("content") or "")
                        _sbx.write_file_text(str(a["path"]), content)
                        return f"Wrote {a['path']} ({len(content)} chars)."
                    except SandboxError as exc:
                        return f"ERROR ({exc.code}): {exc}"

                def _ef(a: dict[str, Any]) -> str:
                    try:
                        ok = _sbx.edit_file(str(a["path"]), str(a["old_text"]), str(a["new_text"]))
                        return f"Edited {a['path']}." if ok else f"No match found for old_text in {a['path']}."
                    except SandboxError as exc:
                        return f"ERROR ({exc.code}): {exc}"

                def _df(a: dict[str, Any]) -> str:
                    try:
                        return f"Deleted {a['path']}." if _sbx.delete_file(str(a["path"])) else f"Not found: {a['path']}."
                    except SandboxError as exc:
                        return f"ERROR ({exc.code}): {exc}"

                tool_handlers["sandbox_exec"] = _exec
                tool_handlers["sandbox_list_files"] = _ls
                tool_handlers["sandbox_read_file"] = _rf
                tool_handlers["sandbox_write_file"] = _wf
                tool_handlers["sandbox_edit_file"] = _ef
                tool_handlers["sandbox_delete_file"] = _df

            _register_sandbox_tools()
            return bound_sandbox

        user_prompt = f"Inbound Message `{msg_type}` from `{sender}`:\n{json.dumps(payload, indent=2)}"
        user_content = self._build_user_content(corr_id, msg_type, user_prompt, payload, protocol)
        initial_msgs = list(prior_history) + [{"role": "user", "content": user_content}]

        # 4. Materialize a REAL LangGraph StateGraph for this agent's reasoning/tool loop!
        def _record_tokens(in_t: int, out_t: int) -> None:
            usage.add(in_t, out_t)
            if self._budgets is not None and (in_t > 0 or out_t > 0):
                self._budgets.record_model_usage(corr_id, agent_ir["modelTier"], in_t, out_t)

        def _record_llm_usage(resp: Any) -> int:
            split = usage_split(resp)
            _record_tokens(*split)
            return sum(split)

        def _is_terminal_tool(name: str) -> bool:
            return name.startswith("emit_") or name.startswith("escalate_")

        def _call_with_rate_limit_retry(fn: Callable[[], Any], max_retries: int = 3) -> Any:
            import random
            attempt = 0
            while True:
                try:
                    return fn()
                except Exception as exc:
                    status = getattr(exc, "status_code", None)
                    if status is None and getattr(exc, "response", None) is not None:
                        status = getattr(exc.response, "status_code", None)
                    if status not in (429, 503) or attempt >= max_retries:
                        raise
                    attempt += 1
                    delay = float(2 ** attempt)
                    resp_obj = getattr(exc, "response", None)
                    headers = getattr(resp_obj, "headers", None) if resp_obj is not None else None
                    if headers is not None:
                        ms_hdr = headers.get("retry-after-ms") or headers.get("Retry-After-Ms")
                        sec_hdr = headers.get("retry-after") or headers.get("Retry-After")
                        try:
                            if ms_hdr is not None and float(ms_hdr) > 0:
                                delay = float(ms_hdr) / 1000.0
                            elif sec_hdr is not None and float(sec_hdr) > 0:
                                delay = float(sec_hdr)
                        except (TypeError, ValueError):
                            pass
                    delay = min(60.0, max(0.5, delay) + random.uniform(0.0, 0.5))
                    self._record_flight(
                        corr_id,
                        f"Agent:{agent_name}({deployment})",
                        "MODEL_RATE_LIMIT_RETRY",
                        f"HTTP {status} — retrying in {delay:.1f}s (attempt {attempt}/{max_retries})",
                    )
                    time.sleep(delay)

        def agent_node(st: _AgentTurnState) -> dict[str, Any]:
            if st["turns_used"] >= max_turns:
                return {"escalated": True, "escalation_reason": f"exceeded hard max_turns={max_turns}", "pending_tool_calls": []}
            if st["tokens_used"] >= max_tokens:
                return {"escalated": True, "escalation_reason": f"exceeded hard token budget={max_tokens} (used={st['tokens_used']})", "pending_tool_calls": []}

            base_msgs = _apply_compaction(list(st["messages"])) if st["turns_used"] > 0 else list(st["messages"])
            next_turn = st["turns_used"] + 1
            is_final_turn = max_turns >= 2 and next_turn == max_turns
            is_wrap_up = (not is_final_turn) and (
                (max_turns >= 3 and next_turn == max_turns - 1)
                or (max_tokens > 0 and st["tokens_used"] >= int(max_tokens * 0.80))
            )

            outbound_msgs = list(base_msgs)
            effective_instructions = instructions
            effective_schemas = tool_schemas
            if is_final_turn:
                effective_instructions = (
                    f"{instructions}\n\n"
                    "[AutoOrg Harness] Final turn reached. Stop calling exploratory tools and emit your required output message now."
                )
                terminal = [t for t in tool_schemas if _is_terminal_tool(t["name"])]
                if terminal:
                    effective_schemas = terminal
            elif is_wrap_up:
                effective_instructions = (
                    f"{instructions}\n\n"
                    f"[AutoOrg Harness] Budget notice: {max_turns - next_turn} turn(s) remaining "
                    f"({st['tokens_used']}/{max_tokens} tokens used). Wrap up exploration and emit your output message soon."
                )

            if protocol == "generate_content":
                assert self._vertex is not None
                try:
                    vturn = run_vertex_turn(
                        self._vertex,
                        model_id=deployment,
                        instructions=effective_instructions,
                        messages=outbound_msgs,
                        tool_schemas=effective_schemas,
                        max_tokens=min(8192, max(1, max_tokens - st["tokens_used"])),
                    )
                except VertexError as exc:
                    if not exc.content_filtered:
                        raise
                    return {
                        "escalated": True,
                        "escalation_reason": f"vertex content filter: {exc.code}",
                        "pending_tool_calls": [],
                        "turns_used": st["turns_used"] + 1,
                    }
                new_tokens = st["tokens_used"] + _record_llm_usage(vturn.usage_response)
                if vturn.blocked or new_tokens > max_tokens:
                    reason = (
                        f"vertex {vturn.finish_reason.lower()}"
                        if vturn.blocked
                        else f"exceeded hard token budget={max_tokens} (used={new_tokens})"
                    )
                    return {
                        "tokens_used": new_tokens,
                        "turns_used": st["turns_used"] + 1,
                        "escalated": True,
                        "escalation_reason": reason,
                        "pending_tool_calls": [],
                    }
                return {
                    "messages": st["messages"] + [vturn.assistant_message],
                    "turns_used": st["turns_used"] + 1,
                    "tokens_used": new_tokens,
                    "pending_tool_calls": vturn.tool_calls,
                }

            if protocol == "converse":
                assert self._bedrock is not None
                try:
                    turn = run_converse_turn(
                        self._bedrock,
                        model_id=deployment,
                        instructions=effective_instructions,
                        messages=outbound_msgs,
                        tool_schemas=effective_schemas,
                        max_tokens=min(4096, max(1, max_tokens - st["tokens_used"])),
                    )
                except BedrockConverseError as exc:
                    if not exc.content_filtered:
                        raise
                    return {
                        "escalated": True,
                        "escalation_reason": f"bedrock content filter: {exc.code}",
                        "pending_tool_calls": [],
                        "turns_used": st["turns_used"] + 1,
                    }
                new_tokens = st["tokens_used"] + _record_llm_usage(turn.usage_response)
                if turn.blocked or new_tokens > max_tokens:
                    reason = (
                        f"bedrock {turn.stop_reason}"
                        if turn.blocked
                        else f"exceeded hard token budget={max_tokens} (used={new_tokens})"
                    )
                    return {
                        "tokens_used": new_tokens,
                        "turns_used": st["turns_used"] + 1,
                        "escalated": True,
                        "escalation_reason": reason,
                        "pending_tool_calls": [],
                    }
                return {
                    "messages": st["messages"] + [turn.assistant_message],
                    "turns_used": st["turns_used"] + 1,
                    "tokens_used": new_tokens,
                    "pending_tool_calls": turn.tool_calls,
                }

            if protocol == "responses":
                resp_tools = [{"type": "function", "name": t["name"], "description": t["description"], "parameters": t["parameters"]} for t in effective_schemas]
                response_options: dict[str, Any] = {}
                if provider_kind == "github_copilot":
                    response_options.update(store=False, include=["reasoning.encrypted_content"])
                    if tier_cfg.get("reasoning_effort"):
                        response_options["reasoning"] = {"effort": tier_cfg["reasoning_effort"]}
                resp = _call_with_rate_limit_retry(
                    lambda: active_openai_client.responses.create(
                        model=deployment,
                        instructions=effective_instructions,
                        input=outbound_msgs,
                        tools=resp_tools if resp_tools else None,
                        **response_options,
                    )
                )
                new_tokens = st["tokens_used"] + _record_llm_usage(resp)
                if new_tokens > max_tokens:
                    return {"tokens_used": new_tokens, "turns_used": st["turns_used"] + 1, "escalated": True, "escalation_reason": f"exceeded hard token budget={max_tokens} (used={new_tokens})", "pending_tool_calls": []}
                calls = []
                new_msgs = list(st["messages"])
                text_parts = []
                for item in resp.output:
                    itype = getattr(item, "type", None)
                    if itype == "function_call":
                        calls.append({"id": item.call_id, "name": item.name, "arguments": item.arguments})
                        new_msgs.append({"type": "function_call", "call_id": item.call_id, "name": item.name, "arguments": item.arguments})
                    elif itype == "reasoning" and provider_kind == "github_copilot":
                        new_msgs.append(item.model_dump(exclude_none=True))
                    elif itype == "message":
                        for c in getattr(item, "content", []):
                            if getattr(c, "text", None):
                                text_parts.append(c.text)
                if text_parts:
                    new_msgs.append({"role": "assistant", "content": "\n".join(text_parts)})
                return {"messages": new_msgs, "turns_used": st["turns_used"] + 1, "tokens_used": new_tokens, "pending_tool_calls": calls}

            # Standard Chat Completions protocol (`gpt-5.4-mini`, `DeepSeek-V4-Flash`, OpenRouter models)
            chat_tools = [{"type": "function", "function": t} for t in effective_schemas]
            req_msgs = [{"role": "system", "content": effective_instructions}] + outbound_msgs
            kwargs: dict[str, Any] = {"model": deployment, "messages": req_msgs}
            if chat_tools:
                kwargs["tools"] = chat_tools
            if provider_kind == "github_copilot" and tier_cfg.get("reasoning_effort"):
                kwargs["reasoning_effort"] = tier_cfg["reasoning_effort"]
            resp = _call_with_rate_limit_retry(lambda: active_openai_client.chat.completions.create(**kwargs))
            new_tokens = st["tokens_used"] + _record_llm_usage(resp)
            if new_tokens > max_tokens:
                return {"tokens_used": new_tokens, "turns_used": st["turns_used"] + 1, "escalated": True, "escalation_reason": f"exceeded hard token budget={max_tokens} (used={new_tokens})", "pending_tool_calls": []}
            msg = resp.choices[0].message
            calls = []
            assistant_rec: dict[str, Any] = {"role": "assistant", "content": msg.content or ""}
            if msg.tool_calls:
                assistant_rec["tool_calls"] = [
                    {"id": tc.id, "type": "function", "function": {"name": tc.function.name, "arguments": tc.function.arguments}}
                    for tc in msg.tool_calls
                ]
                for tc in msg.tool_calls:
                    calls.append({"id": tc.id, "name": tc.function.name, "arguments": tc.function.arguments})
            return {"messages": st["messages"] + [assistant_rec], "turns_used": st["turns_used"] + 1, "tokens_used": new_tokens, "pending_tool_calls": calls}

        def tools_node(st: _AgentTurnState) -> dict[str, Any]:
            from autoorg_core.compaction import truncate_tool_result

            new_msgs = list(st["messages"])
            max_tool_chars = (compaction_policy or {}).get("max_tool_result_chars")
            for call in st["pending_tool_calls"]:
                try:
                    handler = tool_handlers.get(call["name"])
                    if handler is None:
                        raise _ToolCallError(f"unknown tool '{call['name']}'")
                    arguments = _parse_tool_arguments(call.get("arguments"))
                    tool_calls.append(call["name"])
                    out_str = handler(arguments)
                    if isinstance(max_tool_chars, int) and max_tool_chars > 0 and isinstance(out_str, str):
                        out_str = truncate_tool_result(out_str, max_tool_chars)
                except _RECOVERABLE_TOOL_ERRORS as exc:
                    _log.warning("Agent %s tool call %s failed: %s", agent_name, call.get("name"), exc)
                    self._record_flight(corr_id, f"Agent:{agent_name}", "AGENT_TOOL_ERROR", f"{call.get('name')}: {exc}")
                    out_str = f"ERROR: tool call '{call.get('name')}' failed: {exc}"
                if protocol == "responses":
                    new_msgs.append({"type": "function_call_output", "call_id": call["id"], "output": out_str})
                else:
                    new_msgs.append({"role": "tool", "tool_call_id": call["id"], "content": out_str})
            return {"messages": new_msgs, "pending_tool_calls": []}

        def escalate_node(st: _AgentTurnState) -> dict[str, Any]:
            reason = st.get("escalation_reason") or f"Escalated to {agent_ir['escalatesToRole']}"
            self._record_flight(corr_id, f"Harness:{agent_name}", "MAX_TURNS_ESCALATE", f"{reason} -> {agent_ir['escalatesToRole']}")
            return {"escalated": True}

        def route_next(st: _AgentTurnState) -> str:
            if st["escalated"]:
                return "escalate"
            if st["pending_tool_calls"]:
                return "tools"
            if not emitted_out and agent_ir["emits"]:
                return "escalate"
            return "done"

        def route_after_tools(st: _AgentTurnState) -> str:
            if st["turns_used"] >= max_turns:
                return "done" if (emitted_out or not agent_ir["emits"]) else "escalate"
            return "agent"

        gb = StateGraph(_AgentTurnState)
        gb.add_node("agent", agent_node)
        gb.add_node("tools", tools_node)
        gb.add_node("escalate", escalate_node)
        gb.add_edge(START, "agent")
        gb.add_conditional_edges("agent", route_next, {"tools": "tools", "escalate": "escalate", "done": END})
        gb.add_conditional_edges("tools", route_after_tools, {"agent": "agent", "escalate": "escalate", "done": END})
        gb.add_edge("escalate", END)
        compiled_agent_graph = gb.compile()

        compaction_policy = resolve_compaction(self._bindings, agent_name)

        def _make_summarizer() -> Callable[[str, int], str] | None:
            from autoorg_core.bindings import resolve_model_provider, resolve_model_tier
            sum_tier_name = (compaction_policy or {}).get("summarizer_tier")
            sum_cfg = resolve_model_tier(self._model_tiers, sum_tier_name) if sum_tier_name else tier_cfg
            effective = sum_cfg if sum_cfg is not None else tier_cfg
            sum_dep = effective.get("deployment", deployment)
            sum_provider = resolve_model_provider(effective)
            if sum_provider == "bedrock":
                if self._bedrock is None:
                    return None

                def _summarize_bedrock(transcript: str, msg_count: int) -> str:
                    turn = run_converse_turn(
                        self._bedrock,
                        model_id=str(sum_dep),
                        instructions=(
                            "You are a precise conversation compactor. Summarize earlier messages concisely, "
                            "preserving goals, decisions, verified hashes/IDs, tool outcomes, and open tasks."
                        ),
                        messages=[{"role": "user", "content": f"Summarize these {msg_count} earlier messages:\n\n{transcript}"}],
                        tool_schemas=[],
                        max_tokens=1024,
                        temperature=0,
                    )
                    return turn.text

                return _summarize_bedrock
            if sum_provider == "vertex":
                if self._vertex is None:
                    return None

                def _summarize_vertex(transcript: str, msg_count: int) -> str:
                    turn = run_vertex_turn(
                        self._vertex,
                        model_id=str(sum_dep),
                        instructions=(
                            "You are a precise conversation compactor. Summarize earlier messages concisely, "
                            "preserving goals, decisions, verified hashes/IDs, tool outcomes, and open tasks."
                        ),
                        messages=[{"role": "user", "content": f"Summarize these {msg_count} earlier messages:\n\n{transcript}"}],
                        tool_schemas=[],
                        max_tokens=2048,
                        temperature=0,
                    )
                    return turn.text

                return _summarize_vertex
            sum_client = self._openrouter if sum_provider == "openrouter" else self._client
            if sum_provider == "github_copilot":
                sum_client = self._github_copilot
            if sum_client is None:
                return None

            def _summarize(transcript: str, msg_count: int) -> str:
                if sum_provider == "github_copilot" and str(effective.get("protocol") or "").strip().lower() == "responses":
                    r = sum_client.responses.create(
                        model=sum_dep,
                        instructions="Summarize earlier messages, preserving goals, decisions, tool outcomes, and open tasks.",
                        input=f"Summarize these {msg_count} earlier messages:\n\n{transcript}",
                        store=False,
                        include=["reasoning.encrypted_content"],
                    )
                    return r.output_text
                r = sum_client.chat.completions.create(
                    model=sum_dep,
                    messages=[
                        {
                            "role": "system",
                            "content": "You are a precise conversation compactor. Summarize earlier messages concisely, preserving goals, decisions, verified hashes/IDs, tool outcomes, and open tasks.",
                        },
                        {"role": "user", "content": f"Summarize these {msg_count} earlier messages:\n\n{transcript}"},
                    ],
                )
                return r.choices[0].message.content or ""

            return _summarize

        def _apply_compaction(msgs_in: list[dict[str, Any]]) -> list[dict[str, Any]]:
            if not compaction_policy or compaction_policy.get("strategy") == "none":
                return msgs_in
            compacted, detail = compact_messages(
                agent_name,
                msgs_in,
                compaction_policy,
                summarize_fn=_make_summarizer() if compaction_policy.get("strategy") == "summarize" else None,
                custom_compactor=self._custom_compactor,
            )
            if detail:
                self._record_flight(corr_id, f"Compactor:{agent_name}", "THREAD_COMPACTED", detail)
            return compacted

        def _load_processed_records(p_ns: str, p_key: str) -> dict[str, list[dict[str, Any]]]:
            raw_ids = self._threads.load(p_ns, p_key)
            if not isinstance(raw_ids, list):
                return {}
            out: dict[str, list[dict[str, Any]]] = {}
            for item in raw_ids:
                if isinstance(item, dict) and isinstance(item.get("envelope_id"), str):
                    em = item.get("emitted")
                    out[item["envelope_id"]] = list(em) if isinstance(em, list) else []
                elif isinstance(item, str):
                    out[item] = []
            return out

        def _invoke_and_persist() -> dict[str, Any]:
            processed_ns = f"__agent_processed__:{agent_name}"
            processed_key = thread_key if thread_key is not None else inbound_envelope_id
            prior_processed: dict[str, list[dict[str, Any]]] | None = None
            if inbound_envelope_id is not None and processed_key is not None:
                prior_processed = _load_processed_records(processed_ns, processed_key)
                if inbound_envelope_id in prior_processed:
                    emitted_out.extend(copy.deepcopy(prior_processed[inbound_envelope_id]))
                    self._record_flight(corr_id, f"Agent:{agent_name}", "AGENT_DUPLICATE_IGNORED",
                                        f"env={inbound_envelope_id} thread={thread_key or 'stateless'} replayed={len(emitted_out)}")
                    return {"escalated": False, "duplicate": True}
            try:
                _attach_sandbox_under_lock()
                loaded_prior = self._threads.load(agent_name, thread_key) if thread_key is not None else None

                def mark_processed() -> list[dict[str, Any]] | None:
                    # Required filestore checkpoint MUST succeed before marking the turn processed.
                    if (
                        bound_sandbox is not None
                        and self._sandboxes is not None
                        and str(self._sandboxes.cfg.get("workspace_archive", "none")).strip().lower() == "filestore"
                    ):
                        bound_sandbox.snapshot()
                    if prior_processed is None or inbound_envelope_id is None:
                        return None
                    prior_processed[inbound_envelope_id] = copy.deepcopy(emitted_out)
                    return [{"envelope_id": eid, "emitted": ems} for eid, ems in sorted(prior_processed.items())]

                def persist(history: list[dict[str, Any]]) -> None:
                    processed = mark_processed()
                    if thread_key is None:
                        if processed is not None and processed_key is not None:
                            self._threads.save(processed_ns, processed_key, processed)
                        return
                    if processed is None:
                        self._threads.save(agent_name, thread_key, history)
                    else:
                        self._threads.save_with_processed(agent_name, thread_key, history, processed)

                def next_history(last_asst: str) -> list[dict[str, Any]]:
                    emitted_summary = "; ".join(f"{e['msg_type']}({json.dumps(e['payload'])})" for e in emitted_out)
                    return _apply_compaction([
                        *(loaded_prior or []),
                        {"role": "user", "content": user_prompt},
                        {"role": "assistant", "content": last_asst or emitted_summary},
                    ])

                def run_model() -> tuple[dict[str, Any], str]:
                    nonlocal loaded_prior
                    if loaded_prior is not None:
                        loaded_prior = _apply_compaction(list(loaded_prior))
                    if provider_kind == "deepagents":
                        return run_deep_model()
                    if loaded_prior is not None:
                        run_msgs = _apply_compaction(list(loaded_prior) + [{"role": "user", "content": user_content}])
                    else:
                        run_msgs = _apply_compaction(list(initial_msgs))
                    init_len = len(run_msgs)
                    final = compiled_agent_graph.invoke({
                        "messages": run_msgs,
                        "turns_used": 0,
                        "tokens_used": 0,
                        "emitted": [],
                        "pending_tool_calls": [],
                        "escalated": False,
                        "escalation_reason": "",
                    })
                    new_msgs = final["messages"][init_len:] if thread_key is not None else []
                    return final, next((m["content"] for m in reversed(new_msgs) if m.get("role") == "assistant" and m.get("content")), "")

                def run_deep_model() -> tuple[dict[str, Any], str]:
                    from .deepagents_driver import run_deep_agent

                    def _on_deep_tool_error(name: str, exc: Exception) -> None:
                        _log.warning("Agent %s tool call %s failed: %s", agent_name, name, exc)
                        self._record_flight(corr_id, f"Agent:{agent_name}", "AGENT_TOOL_ERROR", f"{name}: {exc}")

                    from autoorg_core.bindings import resolve_model_tier
                    sum_tier_name = (compaction_policy or {}).get("summarizer_tier")
                    sum_tier_cfg = resolve_model_tier(self._model_tiers, sum_tier_name) if sum_tier_name else None
                    esc, esc_reason, _turns, last_asst = run_deep_agent(
                        agent_name=agent_name,
                        tier_cfg=tier_cfg,
                        foundry_endpoint=self._foundry_endpoint,
                        foundry_api_key=self._foundry_api_key,
                        bedrock_settings=self._bedrock_settings,
                        openrouter_settings=self._openrouter_settings,
                        vertex_settings=self._vertex_settings,
                        github_copilot_settings=self._github_copilot_settings,
                        instructions=instructions,
                        prior_history=list(loaded_prior or []),
                        user_prompt=user_content,
                        tool_schemas=tool_schemas,
                        tool_handlers=tool_handlers,
                        on_tool_error=_on_deep_tool_error,
                        on_usage=_record_tokens,
                        on_tool_call=tool_calls.append,
                        max_turns=max_turns,
                        max_tokens=max_tokens,
                        compaction_policy=compaction_policy,
                        summarizer_tier_cfg=sum_tier_cfg,
                        sandbox=bound_sandbox,
                    )
                    if not esc and not emitted_out and agent_ir["emits"]:
                        esc = True
                        esc_reason = "AgentDidNotEmit"
                    if esc:
                        self._record_flight(
                            corr_id,
                            f"Harness:{agent_name}",
                            "MAX_TURNS_ESCALATE",
                            f"{esc_reason or 'DeepAgent escalated'} -> {agent_ir['escalatesToRole']}",
                        )
                    return {"escalated": esc, "escalation_reason": esc_reason}, last_asst

                try:
                    final, last_text = run_model()
                    # Compaction may call a summarizer model, so it can fail like the run itself.
                    history = next_history(last_text) if thread_key is not None else []
                except (*_POLICY_ERRORS, GraphBubbleUp):
                    raise
                except Exception as exc:
                    # The partial conversation is never saved. Messages already emitted are, so a redelivery replays
                    # them instead of repeating the turn. Without any, the same message can be submitted again.
                    if emitted_out and (processed := mark_processed()) is not None:
                        self._threads.save(processed_ns, processed_key, processed)
                    return {"escalated": False, "model_error": exc}
                persist(history)
                return final
            finally:
                if bound_sandbox is not None and self._sandboxes is not None:
                    self._sandboxes.end_turn(bound_sandbox_owner or agent_name, bound_sandbox.thread_key, touch_lease=True)

        if thread_key is not None:
            from autoorg_core.telemetry import delivery_metrics
            lk_key = f"{agent_name}::{thread_key}"
            tlk = self._thread_lock(lk_key)
            org_name = str(self._ir.get("name") or "")
            wait_t0 = time.monotonic()
            if on_waiter_delta is not None:
                on_waiter_delta(1, "agent")
            else:
                delivery_metrics().add_waiters(1, org_name, "agent")
            wait_recorded = False
            try:
                with tlk:
                    if ingress_thread_waiter is not None:
                        ingress_thread_waiter.release()
                    with self._threads.acquire_distributed_lock(agent_name, thread_key):
                        delivery_metrics().record_receiver_wait(time.monotonic() - wait_t0, org_name, "agent")
                        if on_waiter_delta is not None:
                            on_waiter_delta(-1, "agent")
                        else:
                            delivery_metrics().add_waiters(-1, org_name, "agent")
                        wait_recorded = True
                        final_st = _invoke_and_persist()
            finally:
                if not wait_recorded:
                    delivery_metrics().record_receiver_wait(time.monotonic() - wait_t0, org_name, "agent")
                    if on_waiter_delta is not None:
                        on_waiter_delta(-1, "agent")
                    else:
                        delivery_metrics().add_waiters(-1, org_name, "agent")
        elif inbound_envelope_id is not None:
            proc_ns = f"__agent_processed__:{agent_name}"
            tlk = self._thread_lock(f"{proc_ns}::{inbound_envelope_id}")
            with tlk:
                with self._threads.acquire_distributed_lock(proc_ns, inbound_envelope_id):
                    final_st = _invoke_and_persist()
        else:
            final_st = _invoke_and_persist()

        if final_st.get("duplicate"):
            return emitted_out, None

        model_error = final_st.get("model_error")
        outcome = f"thread={thread_note}, toolCalls={len(tool_calls)}, emitted={bool(emitted_out)}"
        if model_error is not None:
            outcome += f", error={summarize_error(model_error)}"
        elif final_st.get("escalation_reason"):
            outcome += f", cap={final_st['escalation_reason']}"
        self._record_flight(
            corr_id,
            f"Agent:{agent_name}({deployment})",
            "AGENT_RUN" if model_error is None else "AGENT_ERROR",
            f"on {msg_type} [{outcome}]",
            latency_ms=int((time.monotonic() - started) * 1000),
            input_tokens=usage.input_tokens,
            output_tokens=usage.output_tokens,
            cost_usd=model_cost_usd(tier_cfg, usage.input_tokens, usage.output_tokens),
        )
        if model_error is None:
            return emitted_out, "AgentEscalated" if final_st["escalated"] else None

        _log.error("Agent %s (%s) failed on %s [corr=%s]: %s", agent_name, deployment, msg_type, corr_id, summarize_error(model_error))
        if retry_transient and not emitted_out and not tool_calls and is_transient_model_failure(model_error):
            raise model_error
        if on_model_error is not None:
            on_model_error(model_error)
        if emitted_out:
            return emitted_out, None
        return [], record_error_escalation(self._record_flight, corr_id, agent_ir, model_error)
