"""Tools for an agent's private memory and for the shared stores its memory groups grant."""
from __future__ import annotations

from collections.abc import Callable
from dataclasses import dataclass
from functools import partial
from typing import Any

from autoorg_core.memory_backends import ScopedMemoryBroker, UnknownMemoryStoreError
from autoorg_core.memory_graph_backend import GraphLineageCapability, GraphMutationCapability, GraphTraversalCapability

from .activation import AgentActivation
from .tool import AgentTool, AgentToolContext
from .tool_arguments import object_schema

_STRING = {"type": "string"}
_KEY_VALUE = object_schema({"key": _STRING, "value": _STRING}, ["key", "value"])


class PrivateMemoryTools:
    """`private_write_<Memory>` tools, scoped to the calling agent."""

    def __init__(self, memory: ScopedMemoryBroker, record_flight: Callable[..., None]):
        self._memory = memory
        self._record_flight = record_flight

    def build(self, turn: AgentToolContext) -> list[AgentTool]:
        return [
            AgentTool(
                name=f"private_write_{declared['name']}",
                description=f"Write to isolated private_memory '{declared['name']}' (invisible to all other agents).",
                parameters=_KEY_VALUE,
                handler=partial(self._write, turn.activation, declared["name"]),
            )
            for declared in turn.activation.agent.get("privateMemories") or []
        ]

    def _write(self, activation: AgentActivation, memory_name: str, args: dict[str, Any]) -> str:
        agent_name, corr_id = activation.agent_name, activation.correlation_id
        key, value = str(args.get("key", corr_id)), str(args.get("value", ""))
        self._memory.write_private(agent_name, agent_name, memory_name, key, value)
        self._record_flight(corr_id, f"PrivateMem:{agent_name}.{memory_name}", "PRIVATE_MEMORY_WRITE", f"{key}={value}")
        return f"Saved private_memory {memory_name}[{key}]"


@dataclass(frozen=True)
class _SharedStore:
    """One shared store, as one of the agent's memory groups grants it."""
    activation: AgentActivation
    groups: list[dict[str, Any]]
    name: str
    kind: str | None
    backend: Any


class SharedMemoryTools:
    """Query, graph, write and propose tools, limited to the agent's grant and to what the store supports."""

    def __init__(self, memory: ScopedMemoryBroker, record_flight: Callable[..., None]):
        self._memory = memory
        self._record_flight = record_flight

    def build(self, turn: AgentToolContext) -> list[AgentTool]:
        binding = turn.activation.binding
        tools: list[AgentTool] = []
        for group in turn.activation.agent.get("memoryGroups", []):
            attenuated = group.get("attenuatedPerms")
            for name, modes in binding.memory_groups[group["groupName"]]["grants"].items():
                try:
                    backend = self._memory.get_shared_backend(name)
                except UnknownMemoryStoreError:
                    continue  # removed by an upgrade since this message was routed
                store = _SharedStore(turn.activation, [group], name, binding.memories.get(name, {}).get("kind"), backend)
                tools += self._store_tools(store, {m for m in modes if attenuated is None or m in attenuated})
        return tools

    def _store_tools(self, store: _SharedStore, granted: set[str]) -> list[AgentTool]:
        tools = []
        if "read" in granted and store.kind in ("Semantic", "Graph"):
            tools.append(self._query_tool(store))
        # Graph tools need both the grant and a backend that implements the capability.
        if "read" in granted and isinstance(store.backend, GraphTraversalCapability):
            tools.append(self._neighbors_tool(store))
        if "write" in granted and isinstance(store.backend, GraphMutationCapability):
            tools += self._edge_tools(store)
        if "write" in granted and isinstance(store.backend, GraphLineageCapability):
            tools.append(self._supersede_tool(store))
        if "read" in granted and isinstance(store.backend, GraphLineageCapability):
            tools.append(self._review_tool(store))
        if "write" in granted:
            tools.append(self._write_tool(store))
        if "propose" in granted:
            tools.append(self._propose_tool(store))
        return tools

    def _record(self, store: _SharedStore, kind: str, detail: str) -> None:
        self._record_flight(store.activation.correlation_id, f"Memory:{store.name}", kind, detail)

    def _query_tool(self, store: _SharedStore) -> AgentTool:
        filtered = isinstance(store.backend, GraphTraversalCapability)
        return AgentTool(
            name=f"query_memory_{store.name}",
            description=(
                f"Search knowledge graph shared memory '{store.name}'."
                if store.kind == "Graph"
                else f"Semantic vector search over shared memory '{store.name}'."
            ),
            parameters=(object_schema({"query": _STRING, "kind": _STRING, "tag": _STRING}) if filtered
                        else object_schema({"query": _STRING}, ["query"])),
            handler=partial(self._query, store, filtered),
        )

    def _query(self, store: _SharedStore, filtered: bool, args: dict[str, Any]) -> str:
        query = str(args.get("query", "") or "")
        agent_name = store.activation.agent_name
        if filtered:
            hits = self._memory.query_graph_filtered(
                agent_name, store.groups, store.name, query=query or None, kind=args.get("kind"), tag=args.get("tag"), top_k=5)
        else:
            hits = self._memory.query_canonical(agent_name, store.groups, store.name, query, top_k=3)
        self._record(store, "MEMORY_SEARCH", f"q='{query}' -> {len(hits)} hits")
        return "\n".join(hits) if hits else "(no matches)"

    def _neighbors_tool(self, store: _SharedStore) -> AgentTool:
        return AgentTool(
            name=f"graph_neighbors_{store.name}",
            description=f"Traverse connected neighbor nodes in graph memory '{store.name}'.",
            parameters=object_schema(
                {"node_id": _STRING, "direction": _STRING, "edge_label": _STRING, "depth": {"type": "integer"}}, ["node_id"]),
            handler=partial(self._neighbors, store),
        )

    def _neighbors(self, store: _SharedStore, args: dict[str, Any]) -> str:
        node_id = str(args.get("node_id", ""))
        neighbors = self._memory.get_graph_neighbors(
            store.activation.agent_name, store.groups, store.name, node_id,
            direction=str(args.get("direction") or "both"),
            edge_label=args.get("edge_label"),
            depth=int(args.get("depth") or 1),
        )
        self._record(store, "MEMORY_GRAPH_NEIGHBORS", f"node={node_id} -> {len(neighbors)}")
        return "\n".join(f"- [{n.label} | id={n.id}] {n.body}" for n in neighbors) if neighbors else "No connected neighbors found."

    def _edge_tools(self, store: _SharedStore) -> list[AgentTool]:
        edge = object_schema({"from_node_id": _STRING, "edge_label": _STRING, "to_node_id": _STRING},
                             ["from_node_id", "edge_label", "to_node_id"])
        return [
            AgentTool(
                name=f"graph_link_{store.name}",
                description=f"Add a directed labeled edge between two nodes in graph memory '{store.name}'.",
                parameters=edge,
                handler=partial(self._link, store),
            ),
            AgentTool(
                name=f"graph_unlink_{store.name}",
                description=f"Remove a directed labeled edge between two nodes in graph memory '{store.name}'.",
                parameters=edge,
                handler=partial(self._unlink, store),
            ),
        ]

    def _link(self, store: _SharedStore, args: dict[str, Any]) -> str:
        source, label, target = str(args["from_node_id"]), str(args["edge_label"]), str(args["to_node_id"])
        commit = self._memory.link_graph_nodes(store.activation.agent_name, store.groups, store.name, source, label, target)
        self._record(store, "MEMORY_GRAPH_LINK", f"{source}-[{label}]->{target}")
        return f"Linked {source} -[{label}]-> {target} (commit={commit})."

    def _unlink(self, store: _SharedStore, args: dict[str, Any]) -> str:
        source, label, target = str(args["from_node_id"]), str(args["edge_label"]), str(args["to_node_id"])
        commit = self._memory.unlink_graph_nodes(store.activation.agent_name, store.groups, store.name, source, label, target)
        self._record(store, "MEMORY_GRAPH_UNLINK", f"{source}-[{label}]->{target}")
        return f"Unlinked {source} -[{label}]-> {target} (commit={commit})."

    def _supersede_tool(self, store: _SharedStore) -> AgentTool:
        return AgentTool(
            name=f"graph_supersede_{store.name}",
            description=f"Supersede an outdated claim in graph memory '{store.name}' preserving lineage.",
            parameters=object_schema(
                {"old_node_id": _STRING, "label": _STRING, "body": _STRING, "source_uri": _STRING},
                ["old_node_id", "label", "body"]),
            handler=partial(self._supersede, store),
        )

    def _supersede(self, store: _SharedStore, args: dict[str, Any]) -> str:
        node_id, commit = self._memory.supersede_graph_node(
            store.activation.agent_name, store.groups, store.name,
            str(args["old_node_id"]), str(args["label"]), str(args["body"]),
            source_uri=args.get("source_uri"),
        )
        self._record(store, "MEMORY_GRAPH_SUPERSEDE", f"{args['old_node_id']}->{node_id}")
        return f"Superseded {args['old_node_id']} with {node_id} (commit={commit})."

    def _review_tool(self, store: _SharedStore) -> AgentTool:
        return AgentTool(
            name=f"graph_review_{store.name}",
            description=f"List expired, disputed, overdue, or superseded nodes in graph memory '{store.name}'.",
            parameters=object_schema({}),
            handler=partial(self._review, store),
        )

    def _review(self, store: _SharedStore, _args: dict[str, Any]) -> str:
        items = self._memory.list_graph_review_items(store.activation.agent_name, store.groups, store.name)
        self._record(store, "MEMORY_GRAPH_REVIEW", f"{len(items)} item(s)")
        return "\n- ".join(items) if items else "No review items."

    def _write_tool(self, store: _SharedStore) -> AgentTool:
        return AgentTool(
            name=f"write_memory_{store.name}",
            description=f"Write/upsert into shared memory '{store.name}'.",
            parameters=_KEY_VALUE,
            handler=partial(self._write, store),
        )

    def _write(self, store: _SharedStore, args: dict[str, Any]) -> str:
        agent_name, corr_id = store.activation.agent_name, store.activation.correlation_id
        key, value = str(args.get("key", corr_id)), str(args.get("value", ""))
        self._memory.write_canonical(agent_name, store.groups, store.name, key, value)
        self._record_flight(corr_id, f"Agent:{agent_name}", "MEMORY_WRITE", f"{store.name}[{key}]={value}")
        return f"Wrote {store.name}[{key}]"

    def _propose_tool(self, store: _SharedStore) -> AgentTool:
        return AgentTool(
            name=f"propose_memory_{store.name}",
            description=f"Propose lesson to '{store.name}' staging quarantine.",
            parameters=object_schema({"lesson": _STRING}, ["lesson"]),
            handler=partial(self._propose, store),
        )

    def _propose(self, store: _SharedStore, args: dict[str, Any]) -> str:
        agent_name, lesson = store.activation.agent_name, str(args.get("lesson", ""))
        self._memory.propose(agent_name, store.groups, store.name, lesson)
        self._record_flight(store.activation.correlation_id, f"Agent:{agent_name}", "MEMORY_PROPOSE", f"{store.name}: {lesson}")
        return "Staged in quarantine for curation."
