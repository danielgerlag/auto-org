"""
Full Plane 1 Python/LangGraph Engine (`AutoOrgLangGraphEngine`).
Consumes the exact same .NET-built `*.orgir.json` OrgBundle and `bindings/aorg.<env>.toml`
as Microsoft Agent Framework (.NET), orchestrating:
  - Pure Sans-I/O `PythonOrgStepKernel` (two-phase Outbox + idempotency keys + dedup + `stash_until`)
  - Native LangGraph `StateGraph` per agent + outer LangGraph `interrupt()` human approval gates
  - Concrete `ScopedMemoryBroker` (`json_kv`, `artifact_dir`, `foundry_embeddings`, `jsonl_hash_log`, `private_memory`)
  - Persistent `agent Name[field]` conversation threads
"""
from __future__ import annotations

from contextlib import nullcontext
from collections import OrderedDict
from copy import deepcopy
from dataclasses import dataclass, field
import json
import logging
import os
from pathlib import Path
import sys
import socket
import threading
import time
import uuid
from typing import Any, Callable, TypedDict
from langchain_core.runnables import RunnableConfig
from langgraph.graph import END, START, StateGraph
from langgraph.types import Command, interrupt

from autoorg_core.actor_store import (
    ActorStateStore, UnknownEmitTargetError, create_actor_state_store, materialize_batch,
)
from autoorg_core.bindings import load_bindings, validate_bindings_config, validate_tunables
from autoorg_core.budget import BudgetSnapshot, CorrelationBudgetTracker, ToolBudgetExceededError
from autoorg_core.bundle import OrgBundleIntegrityError, ProofPolicy, can_hot_swap, verify_bundle_integrity
from autoorg_core.cluster import ForwardedToolBudgetExceededError
from autoorg_core.file_store import FileStore, create_file_store
from autoorg_core.sandbox_manager import AgentSandboxManager
from autoorg_core.ingress_admission import IngressAdmissionController
from autoorg_core.internal_delivery import DeliveryDeferredError, InternalDeliveryController
from autoorg_core.ingress_inbox import IngressHandoff, InboxOutcome
from autoorg_core.kernel import (
    ActorInstanceState, OrgContractViolationError, OrgEnvelope, PythonOrgStepKernel, STATELESS_KEY, actor_instance_key,
)
from autoorg_core.value_types import (
    coerce_payload, coerce_state_fields, coerce_tool_args,
)
from autoorg_core.memory_backends import ScopedMemoryBroker
from autoorg_core.schedulers import (
    ActorTimerScheduler,
    DueReminderTick,
    ReminderScheduler,
    ReminderStore,
    ScheduledTimerFire,
    create_reminder_store,
    dispatch_reminder_tick,
)
from autoorg_core.migration import find_migration, migrate_actor_state
from autoorg_core.telemetry import JsonlReplayRecorder, OrgTelemetry, delivery_metrics
from autoorg_core.thread_store import InMemoryThreadStore, JsonDirThreadStore, ThreadStore
from autoorg_core.tool_drivers import build_declarative_tools
from .checkpointer import create_checkpointer
from .bedrock_drivers import (
    BedrockConverseClient,
    BedrockJudgeDriver,
    RoutingJudgeDriver,
    bindings_need_converse_client,
    bindings_use_bedrock,
    create_bedrock_runtime_client,
    require_bedrock_region,
    resolve_bedrock_settings,
    validate_bedrock_bindings,
)
from .agent_runner import LangGraphAgentRunner
from .foundry_drivers import (
    FoundryJudgeDriver,
    create_foundry_openai_client,
    resolve_foundry_connection,
)
from .openrouter_drivers import (
    OpenRouterJudgeDriver,
    bindings_need_openrouter_client,
    bindings_use_openrouter,
    create_openrouter_openai_client,
    require_openrouter_api_key,
    resolve_openrouter_settings,
    validate_openrouter_bindings,
)
from .vertex_drivers import (
    VertexGenerateClient,
    VertexJudgeDriver,
    bindings_need_vertex_client,
    bindings_use_vertex,
    create_vertex_client,
    require_vertex_project,
    resolve_vertex_settings,
    validate_vertex_bindings,
)


_CORRELATION_METADATA_KEY = "autoorg_correlation_id"
_TOOL_BUDGET_ERRORS = (ToolBudgetExceededError, ForwardedToolBudgetExceededError)
_log = logging.getLogger(__name__)


class RoleTaskNotFoundError(LookupError):
    """No parked `interrupt()` role task matches the requested correlation/response."""


def _has_embedding_memory(bindings: dict[str, Any] | None) -> bool:
    """True when a memory store embeds text with a model deployment."""
    memories = (bindings or {}).get("memories") or {}
    return any(
        isinstance(m, dict) and str(m.get("backend") or "").strip().lower() == "foundry_embeddings" and m.get("deployment")
        for m in memories.values()
    )


class _OuterOrgState(TypedDict):
    correlation_id: str
    queue: list[dict[str, Any]]
    pending_role_tasks: list[dict[str, Any]]
    receiver_commit_only: bool


_TURN_OUTCOMES = {
    "committed": InboxOutcome.COMMITTED,
    "stashed": InboxOutcome.STASHED,
    "guard_blocked": InboxOutcome.GUARD_BLOCKED,
    "duplicate": InboxOutcome.DUPLICATE_IGNORED,
}


@dataclass
class _HandoffContext:
    """One `submit_external_with_handoff` root (or a `deliver_pending`) running on an outer-graph thread. `inbox_root_id`
    is the durable inbox entry whose cascade this is (its External outputs are attributed to it); `skipped` records a
    batch another deliverer holds, so the cascade cannot be claimed finished."""
    root_envelope_id: str
    await_cascade: bool
    outcome: str | None = None
    executed_pod: str | None = None
    cascade_on_owner: bool = False
    pending: list[tuple[str, str, dict[str, Any]]] = field(default_factory=list)
    inbox_root_id: str | None = None
    skipped: bool = False

    def report(self, outcome: str | None) -> None:
        if outcome and self.outcome is None:
            self.outcome = outcome


class AutoOrgLangGraphEngine:
    def __init__(
        self,
        bundle: dict[str, Any],
        bindings_path: str | Path,
        tools: dict[str, Callable[[str, dict[str, Any], dict[str, Any]], Any]] | None = None,
        role_task_handler: Callable[[dict[str, Any]], dict[str, Any]] | None = None,
        externs: dict[str, Callable[[dict[str, Any]], Any]] | None = None,
        on_external_output: Callable[[dict[str, Any]], None] | None = None,
        checkpointer: Any = None,
        compactor: Callable[[str, list[dict[str, Any]], dict[str, Any]], list[dict[str, Any]]] | None = None,
        actor_store: ActorStateStore | None = None,
        on_signal: Callable[[str, str, dict[str, Any]], None] | None = None,
        reminder_store: ReminderStore | None = None,
        clock: Callable[[], float] | None = None,
        proof_policy: ProofPolicy | str = ProofPolicy.DEV_BFS,
        pin_agent_correlation_keys: bool = True,
        proof_trusted_keys: list[Any] | None = None,
        proof_min_verifier_version: str | None = None,
        file_store: FileStore | None = None,
    ):
        verify_bundle_integrity(bundle, proof_policy, proof_trusted_keys, min_verifier_version=proof_min_verifier_version)
        self._proof_policy = proof_policy
        self._proof_trusted_keys = proof_trusted_keys
        self._proof_min_verifier_version = proof_min_verifier_version
        self.bundle = bundle
        self.ir = bundle["ir"]
        bpath = Path(bindings_path).resolve()
        self.bindings = load_bindings(bpath)
        self.tunable_overrides = validate_bindings_config(self.bindings, bundle)
        base_dir = bpath.parent
        self.base_dir = base_dir

        endpoint, foundry_api_key = resolve_foundry_connection(self.bindings)
        self.openai_client = create_foundry_openai_client(endpoint, foundry_api_key) if endpoint else None
        self.bedrock_settings = resolve_bedrock_settings(self.bindings)
        self.bedrock_client: BedrockConverseClient | None = None
        if bindings_use_bedrock(self.bindings):
            validate_bedrock_bindings(self.bindings)
            require_bedrock_region(self.bedrock_settings)
        if bindings_need_converse_client(self.bindings):
            self.bedrock_client = BedrockConverseClient(
                create_bedrock_runtime_client(self.bedrock_settings),
                region=self.bedrock_settings.region,
            )

        from .github_copilot_drivers import (
            create_github_copilot_openai_client,
            resolve_github_copilot_settings,
            validate_github_copilot_bindings,
        )
        self.github_copilot_settings = resolve_github_copilot_settings(self.bindings)
        self.github_copilot_client = (
            create_github_copilot_openai_client(self.github_copilot_settings)
            if validate_github_copilot_bindings(self.bindings) else None
        )

        self.openrouter_settings = resolve_openrouter_settings(self.bindings)
        self.openrouter_client: Any = None
        if bindings_use_openrouter(self.bindings):
            validate_openrouter_bindings(self.bindings)
            require_openrouter_api_key(self.openrouter_settings)
        if bindings_need_openrouter_client(self.bindings):
            self.openrouter_client = create_openrouter_openai_client(self.openrouter_settings)

        self.vertex_settings = resolve_vertex_settings(self.bindings)
        self.vertex_client: VertexGenerateClient | None = None
        if bindings_use_vertex(self.bindings):
            validate_vertex_bindings(self.bindings)
            require_vertex_project(self.vertex_settings)
        # Memory embeddings fall back to Vertex AI when no Foundry endpoint or OpenRouter client is
        # configured, including when Vertex AI is only used as a Deep Agents backend.
        needs_vertex_client = bindings_need_vertex_client(self.bindings)
        has_foundry_endpoint = bool((self.bindings.get("foundry") or {}).get("endpoint"))
        if (
            not needs_vertex_client
            and bindings_use_vertex(self.bindings)
            and not has_foundry_endpoint
            and self.openrouter_client is None
            and _has_embedding_memory(self.bindings)
        ):
            needs_vertex_client = True
        if needs_vertex_client:
            self.vertex_client = VertexGenerateClient(
                create_vertex_client(self.vertex_settings),
                project=self.vertex_settings.project,
                location=self.vertex_settings.location,
            )

        has_explicit_foundry = bool((self.bindings.get("foundry") or {}).get("endpoint"))

        def embed_factory(deployment: str):
            def _embed(text: str) -> list[float] | None:
                if has_explicit_foundry and self.openai_client is not None:
                    embed_client = self.openai_client
                elif self.openrouter_client is not None:
                    embed_client = self.openrouter_client
                elif self.vertex_client is not None:
                    return self.vertex_client.embed(model=deployment, text=text)
                else:
                    embed_client = self.openai_client
                if embed_client is None:
                    raise ValueError("An embedding deployment is configured but no Foundry, OpenRouter, or Vertex AI client is available")
                r = embed_client.embeddings.create(model=deployment, input=text)
                return list(r.data[0].embedding)
            return _embed

        self.memory = ScopedMemoryBroker(
            bundle,
            memory_bindings=self.bindings.get("memories", {}),
            base_dir=base_dir,
            embed_factory=embed_factory,
        )

        th_cfg = self.bindings.get("threads") or {}
        th_backend = str(th_cfg.get("backend", "in_memory")).strip().lower()
        th_ttl = float(th_cfg["ttl_hours"]) if th_cfg.get("ttl_hours") is not None else None
        if th_backend == "json_dir":
            rel = th_cfg.get("path", "data/threads")
            tdir = Path(rel) if Path(rel).is_absolute() else (base_dir / rel).resolve()
            self.threads: Any = JsonDirThreadStore(tdir, ttl_hours=th_ttl)
        elif th_backend in ("in_memory", "memory"):
            self.threads = InMemoryThreadStore(ttl_hours=th_ttl)
        else:
            from autoorg_core.backends import resolve_thread_store
            resolved_th = resolve_thread_store(th_backend, th_cfg, base_dir, th_ttl)
            if resolved_th is not None:
                self.threads = resolved_th
            else:
                raise ValueError(
                    f"Unsupported [threads] backend '{th_backend}'. Expected 'in_memory', 'json_dir', 'postgres', 'azure_table', 'cosmos', or a registered plugin."
                )

        tel_cfg = self.bindings.get("telemetry") or {}
        self.telemetry = OrgTelemetry(
            otlp_endpoint=tel_cfg.get("otlp_endpoint"),
            service_name=tel_cfg.get("service_name") or self.ir.get("name", "auto-org"),
        )
        replay_rel = tel_cfg.get("replay_log")
        if replay_rel:
            rpath = Path(replay_rel) if Path(replay_rel).is_absolute() else (base_dir / replay_rel).resolve()
            self.replay_recorder: JsonlReplayRecorder | None = JsonlReplayRecorder(rpath)
        else:
            self.replay_recorder = None

        self._clock = clock or time.time
        self._owns_reminder_store = reminder_store is None
        self.reminders: ReminderStore = reminder_store if reminder_store is not None else create_reminder_store(
            self.bindings.get("actors"), base_dir, clock=self._clock
        )
        self.timers = ActorTimerScheduler(self._dispatch_timer_fire, clock=self._clock)
        self.reminder_dispatcher: ReminderScheduler | None = None
        self._reminder_sched_lock = threading.Lock()

        shadow_cfg = self.bindings.get("shadow") or {}
        if shadow_cfg.get("bundle") or shadow_cfg.get("tunables_file"):
            from autoorg_core.shadow import ShadowEvaluationRunner
            self.shadow_runner: Any = ShadowEvaluationRunner(
                bundle, shadow_cfg, base_dir, self.telemetry,
                proof_policy=self._proof_policy, proof_trusted_keys=self._proof_trusted_keys,
                proof_min_verifier_version=self._proof_min_verifier_version,
            )
        else:
            self.shadow_runner = None

        self.kernel = PythonOrgStepKernel(bundle, self.tunable_overrides or None)
        self.budgets = CorrelationBudgetTracker(
            self.ir.get("budgetDecls") or [],
            self.bindings,
            ir_tools=self.ir.get("tools") or [],
        )
        self.tools = build_declarative_tools(self.bindings, base_dir=base_dir)
        if tools:
            self.tools.update(tools)
        self.externs = externs or {}
        self.on_external_output = on_external_output
        self.on_signal = on_signal
        self.role_task_handler = role_task_handler
        self.flight_log: list[dict[str, Any]] = []
        self.external_outputs: list[dict[str, Any]] = []
        self.escalations: list[str] = []
        self.actor_states: dict[str, dict[str, ActorInstanceState]] = {a["name"]: {} for a in self.ir["actors"]}
        self._draining_bundles: dict[str, tuple[dict[str, Any], PythonOrgStepKernel]] = {}
        self._upgrade_lock = threading.RLock()
        self._delivery_waiters = 0
        self._delivery_waiters_lock = threading.Lock()
        self._cached_outbox_stats: tuple[int, float] = (0, 0.0)
        self._outbox_stats_refreshed_at: float = 0.0
        self._outbox_stats_lock = threading.Lock()
        self._agent_envelope_lru: OrderedDict[str, None] = OrderedDict()
        self._agent_lru_lock = threading.Lock()
        self._agent_lru_capacity = 4096
        self._verified_max_mailboxes = self._extract_verified_max_mailboxes(bundle)
        delivery_metrics().register_outbox_source(self)
        self.cluster_actor_forwarder: Callable[[str, str, dict[str, Any]], bool] | None = None
        self.ingress_admission = IngressAdmissionController.from_bindings(str(self.ir.get("name") or ""), self.bindings)
        self.internal_delivery = InternalDeliveryController.from_bindings(str(self.ir.get("name") or ""), self.bindings)
        self.on_actor_turn_executed: Callable[[str, str, str, str, str], None] | None = None
        self.actor_store: ActorStateStore = actor_store if actor_store is not None else create_actor_state_store(
            self.bindings.get("actors"), base_dir
        )
        for entry in self.actor_store.load_all():
            if entry.actor_name in self.actor_states:
                coerce_state_fields(self.kernel.actors[entry.actor_name], entry.state.fields)
                self.actor_states[entry.actor_name][entry.key] = entry.state
            for batch in entry.pending_batches:
                cursor = int(batch.get("delivered_through") or 0)
                for effect in batch["effects"][:cursor]:
                    if effect["kind"] == "invoke_tool":
                        self.budgets.restore_tool_charge(batch["correlation_id"], effect["tool_name"], effect["idempotency_key"])
        # Outer-graph threads that parked on an approval gate, per correlation (also discoverable via checkpoint metadata).
        self._gate_threads: dict[str, list[str]] = {}
        self._gate_threads_guard = threading.Lock()
        # Delivery leases on pending outbox batches (mirrors .NET OrgFabricEngine.OutboxLeaseDuration/Owner):
        # the holder renews at a third of the lease while flushing or parked on an approval gate.
        self.outbox_lease_sec = 30.0
        self.outbox_max_attempts = 8
        self.outbox_lease_owner = f"{socket.gethostname()}:{os.getpid()}:{uuid.uuid4().hex}"
        self._held_batch_leases: dict[str, dict[str, Any]] = {}
        self._held_leases_guard = threading.Lock()
        self._lease_stop = threading.Event()
        self._lease_renewer: threading.Thread | None = None
        # Durable-inbox handoffs by outer-graph thread id (`submit_external_with_handoff`, awaited `deliver_pending`).
        self._handoffs: dict[str, _HandoffContext] = {}
        self._handoffs_guard = threading.Lock()
        self._owner_cascade = threading.BoundedSemaphore(int((self.bindings.get("ingress") or {}).get("cascade_concurrency", 64)))

        model_tiers = self.bindings.get("models", {}).get("tiers", {})
        decision_tiers = self.bindings.get("judges", {}).get("decision_tiers", {})
        foundry_judge = (
            FoundryJudgeDriver(self.openai_client, decision_tiers, foundry_endpoint=endpoint, api_key=foundry_api_key)
            if self.openai_client is not None else None
        )
        bedrock_judge = BedrockJudgeDriver(self.bedrock_client, decision_tiers) if self.bedrock_client is not None else None
        openrouter_judge = OpenRouterJudgeDriver(self.openrouter_client, decision_tiers) if self.openrouter_client is not None else None
        vertex_judge = VertexJudgeDriver(self.vertex_client, decision_tiers) if self.vertex_client is not None else None
        self.judge_driver = RoutingJudgeDriver(
            decision_tiers, foundry_judge, bedrock_judge, openrouter_judge, providers={"vertex": vertex_judge}
        )
        self.files: FileStore = file_store or create_file_store(self.bindings.get("files"), base_dir)
        self.file_scope: str = str(self.bundle.get("orgName") or self.ir.get("name") or "default")

        def _on_sandbox_audit(ev: Any) -> None:
            kind_map = {
                "exec": "SANDBOX_EXEC",
                "egress_deny": "SANDBOX_EGRESS_DENIED",
                "egress_allow": "SANDBOX_EGRESS_ALLOWED",
                "identity_mint": "SANDBOX_IDENTITY_MINTED",
                "identity_revoke": "SANDBOX_IDENTITY_REVOKED",
                "snapshot": "SANDBOX_SNAPSHOTTED",
                "hydrate": "SANDBOX_HYDRATED",
            }
            self._record_flight(ev.thread_key, f"Sandbox:{ev.agent_name}", kind_map.get(ev.kind, "SANDBOX_LIFECYCLE"), ev.summary)
            if self.on_signal is not None:
                try:
                    self.on_signal("sandbox_event", ev.to_dict())
                except Exception:
                    pass

        _agents_by_name = {a["name"]: a for a in (self.ir.get("agents") or []) if isinstance(a, dict) and a.get("name")}

        def _resolve_turn_lock_agent(agent_name: str) -> str:
            ag = _agents_by_name.get(agent_name)
            if ag is not None and not str(ag.get("threadByField") or "").strip():
                return f"__agent_processed__:{agent_name}"
            return agent_name

        self.sandboxes: AgentSandboxManager | None = AgentSandboxManager.try_create(
            self.bindings,
            base_dir=base_dir,
            threads=self.threads,
            file_store=self.files,
            org_scope=self.file_scope,
            on_audit_event=_on_sandbox_audit,
            resolve_turn_lock_agent=_resolve_turn_lock_agent,
        )
        if self.sandboxes is not None:
            for _tool_fn in self.tools.values():
                attach = getattr(_tool_fn, "attach_sandbox_manager", None)
                if callable(attach):
                    attach(self.sandboxes, self.bindings)
        self.agent_runner = LangGraphAgentRunner(
            bundle=bundle,
            client=self.openai_client,
            model_tiers=model_tiers,
            memory=self.memory,
            threads=self.threads,
            tools_registry=self.tools,
            tunable_overrides=self.tunable_overrides or None,
            record_flight=self._record_flight,
            skill_overrides=self.bindings.get("skills") or {},
            base_dir=base_dir,
            foundry_endpoint=endpoint,
            foundry_api_key=foundry_api_key,
            bindings=self.bindings,
            custom_compactor=compactor,
            budgets=self.budgets,
            on_tool_budget_exceeded=self._report_tool_budget_exceeded,
            bedrock=self.bedrock_client,
            bedrock_settings=self.bedrock_settings,
            openrouter=self.openrouter_client,
            openrouter_settings=self.openrouter_settings,
            vertex=self.vertex_client,
            vertex_settings=self.vertex_settings,
            github_copilot=self.github_copilot_client,
            github_copilot_settings=self.github_copilot_settings,
            pin_agent_correlation_keys=pin_agent_correlation_keys,
            file_store=self.files,
            file_scope=self.file_scope,
            sandboxes=self.sandboxes,
        )

        if checkpointer is not None:
            self._checkpointer = checkpointer
            self._close_checkpointer: Callable[[], None] = lambda: None
        else:
            self._checkpointer, self._close_checkpointer = create_checkpointer(self.bindings.get("checkpointer"), base_dir)
        self._outer_graph = self._build_outer_langgraph()
        if any(
            h.get("handlerKind") == "reminder"
            for a in self.ir.get("actors", [])
            for h in a.get("handlers", [])
        ):
            self.start_reminder_scheduler()

    def start_reminder_scheduler(self) -> None:
        with self._reminder_sched_lock:
            if self.reminder_dispatcher is None:
                self.reminder_dispatcher = ReminderScheduler(
                    self.reminders, self._dispatch_reminder_tick, clock=self._clock
                )

    def close(self) -> None:
        self.internal_delivery.close()
        self._lease_stop.set()
        if self._lease_renewer is not None:
            self._lease_renewer.join(timeout=2.0)
        with self._held_leases_guard:
            held = list(self._held_batch_leases.values())
            self._held_batch_leases.clear()
        for lease in held:
            self._release_lease(lease)
        self.timers.close()
        with self._reminder_sched_lock:
            disp = self.reminder_dispatcher
            self.reminder_dispatcher = None
        if disp is not None:
            disp.close()
        if self._owns_reminder_store:
            try:
                self.reminders.close()
            except Exception:
                pass
        for _tool_fn in self.tools.values():
            close_fn = getattr(_tool_fn, "close", None)
            if callable(close_fn):
                try:
                    close_fn()
                except Exception:
                    pass
        if self.sandboxes is not None:
            try:
                self.sandboxes.close()
            except Exception:
                pass
        self.telemetry.flush_and_close()
        self._close_checkpointer()
        if self.github_copilot_client is not None:
            self.github_copilot_client.close()

    def __enter__(self) -> AutoOrgLangGraphEngine:
        return self

    def __exit__(self, *args: Any) -> None:
        self.close()

    @classmethod
    def from_files(
        cls,
        bundle_path: str | Path,
        bindings_path: str | Path,
        tools: dict[str, Callable[[str, dict[str, Any], dict[str, Any]], Any]] | None = None,
        role_task_handler: Callable[[dict[str, Any]], dict[str, Any]] | None = None,
        externs: dict[str, Callable[[dict[str, Any]], Any]] | None = None,
        on_external_output: Callable[[dict[str, Any]], None] | None = None,
        checkpointer: Any = None,
        compactor: Callable[[str, list[dict[str, Any]], dict[str, Any]], list[dict[str, Any]]] | None = None,
        actor_store: ActorStateStore | None = None,
        proof_policy: ProofPolicy | str = ProofPolicy.DEV_BFS,
        proof_trusted_keys: list[Any] | None = None,
        proof_min_verifier_version: str | None = None,
    ) -> AutoOrgLangGraphEngine:
        bundle = json.loads(Path(bundle_path).read_text(encoding="utf-8"))
        return cls(
            bundle,
            bindings_path,
            tools=tools,
            role_task_handler=role_task_handler,
            externs=externs,
            on_external_output=on_external_output,
            checkpointer=checkpointer,
            compactor=compactor,
            actor_store=actor_store,
            proof_policy=proof_policy,
            proof_trusted_keys=proof_trusted_keys,
            proof_min_verifier_version=proof_min_verifier_version,
        )

    def hot_swap_bundle(
        self,
        next_bundle: dict[str, Any],
        proof_policy: ProofPolicy | str | None = None,
    ) -> None:
        self.upgrade_bundle(next_bundle, policy="migrate_in_place", proof_policy=proof_policy)

    def upgrade_bundle(
        self,
        next_bundle: dict[str, Any],
        policy: str = "migrate_in_place",
        proof_policy: ProofPolicy | str | None = None,
    ) -> int:
        """
        Zero-downtime law_sha256 upgrade matching `.NET` `OrgFabricEngine.UpgradeBundleAsync`:
        supports `policy="migrate_in_place"` (declarative `migrate` actor state transformation + persistence)
        and `policy="drain_in_flight"` (pins existing active instances onto the prior kernel while routing new keys to `next_bundle`).
        """
        with self._upgrade_lock:
            effective_policy = proof_policy if proof_policy is not None else self._proof_policy
            ok, reason = can_hot_swap(
                self.bundle, next_bundle, effective_policy, self._proof_trusted_keys,
                min_verifier_version=self._proof_min_verifier_version,
            )
            if not ok:
                raise OrgBundleIntegrityError(f"Hot-swap refused: {reason}")
            next_tunables = validate_tunables(self.bindings, next_bundle)
            next_kernel = PythonOrgStepKernel(next_bundle, next_tunables or None)
            prev_bundle = self.bundle
            prev_version = str(self.ir.get("version", ""))
            prev_kernel = self.kernel

            affected = 0
            if policy == "drain_in_flight":
                for aname, by_key in self.actor_states.items():
                    for akey in list(by_key.keys()):
                        ck = f"{aname}::{akey}"
                        # Preserve any earlier v1 pin across repeated drain_in_flight upgrades
                        if ck not in self._draining_bundles:
                            self._draining_bundles[ck] = (prev_bundle, prev_kernel)
                            affected += 1
            elif policy == "migrate_in_place":
                target_version = str(next_bundle["ir"]["version"])
                next_actors = {a["name"]: a for a in (next_bundle.get("ir") or {}).get("actors") or []}
                if getattr(self.actor_store, "is_distributed", False):
                    for entry in self.actor_store.load_all():
                        if entry.actor_name in self.actor_states:
                            self.actor_states[entry.actor_name].setdefault(entry.key, entry.state)
                for aname, by_key in self.actor_states.items():
                    next_decl = next_actors.get(aname)
                    if next_decl is None:
                        continue
                    for akey in list(by_key.keys()):
                        ck = f"{aname}::{akey}"
                        src_version = (
                            str((self._draining_bundles[ck][0].get("ir") or {}).get("version", prev_version))
                            if ck in self._draining_bundles
                            else prev_version
                        )
                        mig = find_migration(next_bundle, src_version)
                        with self._lock_for_actor(aname, akey).acquire_unbounded(is_retry=True), self.actor_store.acquire_distributed_lock(aname, akey):
                            fresh = self.actor_store.load_one(aname, akey)
                            if fresh is not None:
                                stored = fresh.state.actor_version
                                if stored == target_version:
                                    coerce_state_fields(next_decl, fresh.state.fields)
                                    by_key[akey] = fresh.state
                                    continue
                                if stored is not None and stored != src_version:
                                    raise RuntimeError(f"Cannot migrate {aname} from {src_version}: persisted version is {stored}")
                                source = self._draining_bundles[ck][1] if ck in self._draining_bundles else prev_kernel
                                if aname in source.actors:
                                    coerce_state_fields(source.actors[aname], fresh.state.fields)
                            migrated = migrate_actor_state(next_decl, fresh.state if fresh else by_key[akey], mig)
                            if getattr(self.actor_store, "is_distributed", False):
                                migrated.actor_version = target_version
                            self.actor_store.save_state(aname, akey, migrated)
                            by_key[akey] = migrated
                            affected += 1
                self._draining_bundles.clear()
            else:
                raise ValueError(f"Unknown upgrade policy '{policy}'. Expected 'migrate_in_place' or 'drain_in_flight'.")

            self.bundle = next_bundle
            self.ir = next_bundle["ir"]
            self._verified_max_mailboxes = self._extract_verified_max_mailboxes(next_bundle)
            self.tunable_overrides = next_tunables
            self.kernel = next_kernel
            self.budgets.update_rules(
                (next_bundle.get("ir") or {}).get("budgetDecls"),
                self.bindings,
                ir_tools=(next_bundle.get("ir") or {}).get("tools"),
            )
            for a in self.ir["actors"]:
                self.actor_states.setdefault(a["name"], {})
            self.agent_runner.bundle = next_bundle
            self.agent_runner.ir = next_bundle["ir"]
            self.agent_runner.tunable_overrides = next_tunables or None
            self._outer_graph = self._build_outer_langgraph()
            self._record_flight(
                "system",
                "OrgFabric",
                "HOT_SWAP_LAW",
                f"policy={policy} affected={affected} contract={next_bundle['contractSha256'][:12]} law={next_bundle['lawSha256'][:12]}",
            )
            return affected

    @property
    def org_name(self) -> str:
        return str(self.ir.get("name") or "")

    @property
    def delivery_waiters(self) -> int:
        with self._delivery_waiters_lock:
            return self._delivery_waiters

    def _inc_delivery_waiters(self, delta: int, target_kind: str) -> None:
        with self._delivery_waiters_lock:
            self._delivery_waiters = max(0, self._delivery_waiters + delta)
        delivery_metrics().add_waiters(delta, self.org_name, target_kind)

    def _record_agent_envelope_seen(self, agent_name: str, envelope_id: str) -> bool:
        """Returns True if first time seen on this pod, False if rerun."""
        if not envelope_id:
            return True
        key = f"{agent_name}\0{envelope_id}"
        with self._agent_lru_lock:
            if key in self._agent_envelope_lru:
                self._agent_envelope_lru.move_to_end(key)
                return False
            self._agent_envelope_lru[key] = None
            if len(self._agent_envelope_lru) > self._agent_lru_capacity:
                self._agent_envelope_lru.popitem(last=False)
            return True

    def cached_outbox_stats(self) -> tuple[int, float]:
        if not getattr(self.actor_store, "is_distributed", False):
            return self.actor_store.get_pending_outbox_stats()
        now = time.monotonic()
        if (now - self._outbox_stats_refreshed_at) >= 1.0:
            with self._outbox_stats_lock:
                if (time.monotonic() - self._outbox_stats_refreshed_at) >= 1.0:
                    try:
                        self._cached_outbox_stats = self.actor_store.get_pending_outbox_stats()
                    except Exception:
                        _log.debug("Failed to refresh distributed outbox stats", exc_info=True)
                    finally:
                        self._outbox_stats_refreshed_at = time.monotonic()
        return self._cached_outbox_stats

    def refresh_outbox_stats(self) -> tuple[int, float]:
        with self._outbox_stats_lock:
            self._cached_outbox_stats = self.actor_store.get_pending_outbox_stats()
            self._outbox_stats_refreshed_at = time.monotonic()
            return self._cached_outbox_stats

    def delivery_health(self) -> dict[str, Any]:
        pending, oldest = self.cached_outbox_stats()
        return {
            "pendingBatches": pending,
            "oldestPendingAgeSec": round(oldest, 3),
            "waiters": self.delivery_waiters,
        }

    @staticmethod
    def _extract_verified_max_mailboxes(bundle: dict[str, Any]) -> int | None:
        default_mb = 4
        min_bound: int | None = None
        cert = (bundle.get("attestation") or {}).get("certificate") or {}
        cert_bounds = cert.get("bounds") or []
        if cert_bounds:
            for b in cert_bounds:
                raw = (b.get("bounds") or {}).get("MaxMailboxes")
                val = default_mb
                if isinstance(raw, list) and raw:
                    try:
                        parsed = int(raw[0])
                        if parsed > 0:
                            val = parsed
                    except (TypeError, ValueError):
                        pass
                min_bound = val if min_bound is None else min(min_bound, val)
            return min_bound
        verifies = (bundle.get("ir") or {}).get("verifications") or []
        if verifies:
            for v in verifies:
                raw = (v.get("bounds") or {}).get("MaxMailboxes")
                val = default_mb
                if isinstance(raw, list) and raw:
                    try:
                        parsed = int(raw[0])
                        if parsed > 0:
                            val = parsed
                    except (TypeError, ValueError):
                        pass
                min_bound = val if min_bound is None else min(min_bound, val)
            return min_bound
        return None

    def recover_pending_outboxes(self) -> int:
        """Replay materialized batches at least once, without holding source turn locks."""
        return self._recover_entries(self.actor_store.load_all(), reason="startup")

    def _record_batch_failure(
        self, actor_name: str, key: str, batch_id: str, corr_id: str, error: str, permanent: bool = False,
    ) -> dict[str, Any] | None:
        updated = self.actor_store.record_batch_failure(
            actor_name, key, batch_id, error, self.outbox_max_attempts, permanent=permanent, owner=self.outbox_lease_owner,
        )
        if updated is not None and updated.get("dead"):
            self._record_flight(corr_id, f"{actor_name}[{key}]", "OUTBOX_BATCH_DEAD",
                                f"batch={batch_id} attempts={updated.get('attempts', 0)} error={updated.get('last_error', '')}")
            delivery_metrics().batch_dead_lettered({
                "org.name": self.ir.get("name", ""),
                "org.actor": actor_name,
                "org.permanent": bool(permanent),
            })
        elif updated is not None:
            self._record_flight(corr_id, f"{actor_name}[{key}]", "OUTBOX_BATCH_RETRY_FAILED",
                                f"batch={batch_id} attempts={updated.get('attempts', 0)}/{self.outbox_max_attempts} error={updated.get('last_error', '')}")
        return updated

    def list_dead_outbox_batches(self) -> list[dict[str, Any]]:
        dead: list[dict[str, Any]] = []
        for entry in self.actor_store.load_all():
            for batch in entry.pending_batches:
                if batch.get("dead"):
                    dead.append({
                        "actorName": entry.actor_name,
                        "key": entry.key,
                        "batchId": batch["batch_id"],
                        "inputEnvelopeId": batch["input_envelope_id"],
                        "correlationId": batch["correlation_id"],
                        "createdAtUtc": batch["created_at_utc"],
                        "attempts": batch.get("attempts", 0),
                        "lastError": batch.get("last_error"),
                        "effectCount": len(batch["effects"]),
                        "replayCount": len(batch["replay_envelopes"]),
                    })
        return dead

    def requeue_dead_outbox_batch(self, batch_id: str) -> tuple[bool, bool, str | None, str | None]:
        for entry in self.actor_store.load_all():
            match = next((b for b in entry.pending_batches if b["batch_id"] == batch_id), None)
            if match is None:
                continue
            changed = self.actor_store.requeue_dead_batch(entry.actor_name, entry.key, batch_id)
            if changed:
                self._record_flight(match["correlation_id"], f"{entry.actor_name}[{entry.key}]",
                                    "OUTBOX_BATCH_REQUEUED", f"batch={batch_id}")
            return changed, True, entry.actor_name, entry.key
        return False, False, None, None

    def discard_dead_outbox_batch(self, batch_id: str) -> tuple[bool, bool, str | None, str | None]:
        for entry in self.actor_store.load_all():
            match = next((b for b in entry.pending_batches if b["batch_id"] == batch_id), None)
            if match is None:
                continue
            changed = self.actor_store.discard_dead_batch(entry.actor_name, entry.key, batch_id)
            if changed:
                self._record_flight(match["correlation_id"], f"{entry.actor_name}[{entry.key}]",
                                    "OUTBOX_BATCH_DISCARDED", f"batch={batch_id}")
            return changed, True, entry.actor_name, entry.key
        return False, False, None, None

    def _recover_entries(self, entries: list[Any], reason: str = "reaper", catch_per_batch: bool = False) -> int:
        recovered = 0
        for entry in entries:
            for batch in entry.pending_batches:
                if batch.get("dead"):
                    continue
                try:
                    if not self._recover_batch(entry.actor_name, entry.key, batch):
                        continue
                    current = self.actor_store.load_one(entry.actor_name, entry.key)
                    if current is not None and not any(b["batch_id"] == batch["batch_id"] for b in current.pending_batches):
                        delivery_metrics().add_outbox_recovered(self.org_name, reason)
                        recovered += len(batch["effects"]) + len(batch["replay_envelopes"])
                except Exception as exc:
                    if not catch_per_batch and not isinstance(exc, _TOOL_BUDGET_ERRORS):
                        raise
        return recovered

    def _recover_batch(self, actor_name: str, key: str, batch: dict[str, Any]) -> bool:
        """Use the same lease and failure boundary for new deliveries and parked approvals."""
        corr_id, batch_id = batch["correlation_id"], batch["batch_id"]
        parked = self._parked_gate_for_batch(corr_id, batch_id)
        thread_id = parked[0] if parked else self._select_thread(corr_id, f"batch:{batch_id}")
        if not self._try_lease_batch(actor_name, key, batch, thread_id):
            return False
        try:
            graph_input: Any
            if parked is not None:
                self._track_gate(corr_id, thread_id, True)
                if self.role_task_handler is None:
                    return True
                graph_input = Command(resume=self.role_task_handler(parked[1].interrupts[0].value))
            else:
                queue: list[dict[str, Any]] = []
                approvals: list[dict[str, Any]] = []
                self._flush_batch(actor_name, key, batch, queue, approvals)
                graph_input = {
                    "correlation_id": corr_id,
                    "queue": queue,
                    "pending_role_tasks": approvals,
                    "receiver_commit_only": False,
                }
            self._invoke_outer(corr_id, thread_id, graph_input, release_on_error=False)
        except BaseException as exc:
            try:
                if isinstance(exc, Exception) and not getattr(exc, "_aorg_batch_failure_recorded", False):
                    self._record_batch_failure(
                        actor_name, key, batch_id, corr_id, str(exc),
                        permanent=isinstance(exc, (UnknownEmitTargetError, *_TOOL_BUDGET_ERRORS)),
                    )
            finally:
                self._release_thread_leases(thread_id)
            raise
        return True

    def _report_tool_budget_exceeded(self, exc: ToolBudgetExceededError) -> None:
        snap = exc.snapshot
        self._record_flight(snap.correlation_id, f"Budget:{snap.breached_budget_name}", "BUDGET_EXCEEDED", str(exc))
        if snap.on_exceeded_action == "escalate" and snap.escalate_role:
            self.escalations.append(f"{snap.escalate_role}:{snap.correlation_id}:BudgetExceeded")

    def _invoke_budgeted_tool(self, name: str, op: str, ctx: dict[str, Any], args: dict[str, Any]) -> Any:
        tool = self.tools[name]
        try:
            with self.budgets.reserve_tool_call(ctx["correlation_id"], name, ctx["idempotency_key"]):
                return tool(op, ctx, args)
        except ToolBudgetExceededError as exc:
            self._report_tool_budget_exceeded(exc)
            raise

    def _checkpoint_budget_prefix(
        self, source: dict[str, Any], failed_index: int, pending_role_tasks: list[dict[str, Any]],
    ) -> None:
        """Retain confirmed progress without skipping an unanswered approval on requeue."""
        initial = int(source.get("delivered_through") or 0)
        if failed_index <= initial:
            return
        actor, key, batch_id = source["actor"], source["key"], source["batch_id"]
        pending_ids = {
            task["task_id"] for task in pending_role_tasks
            if (task["actor"], task["key"], task.get("batch_id")) == (actor, key, batch_id)
        }
        if pending_ids:
            current = self.actor_store.load_one(actor, key)
            batch = next((b for b in current.pending_batches if b["batch_id"] == batch_id), None) if current else None
            if batch is None:
                return
            for index, effect in enumerate(batch["effects"][:failed_index]):
                if effect["effect_id"] in pending_ids:
                    failed_index = index
                    break
        if failed_index > initial:
            self.actor_store.try_checkpoint_batch(actor, key, batch_id, self.outbox_lease_owner, failed_index)

    def _flush_batch(
        self,
        target: str,
        ekey: str,
        batch: dict[str, Any],
        queue: list[dict[str, Any]],
        pending_role_tasks: list[dict[str, Any]],
        start_index: int | None = None,
        is_retry: bool = False,
        parent_depth: int = 1,
    ) -> None:
        corr_id = batch["correlation_id"]
        actor = self.kernel.actors[target]
        key_field = actor["keyBy"]["name"] if actor.get("keyBy") else None
        is_stateless = bool(actor.get("isStateless"))
        initial_cursor = int(batch.get("delivered_through", 0) or 0)
        cursor = initial_cursor if start_index is None else max(start_index, initial_cursor)
        source = None if is_stateless else {
            "actor": target, "key": ekey, "batch_id": batch["batch_id"],
            "correlation_id": corr_id, "delivered_through": initial_cursor,
        }
        effects = batch["effects"]
        replays = batch["replay_envelopes"]
        hop_count = int(batch.get("hop_count", 0) or 0)
        emitted_items: list[dict[str, Any]] = []
        insert_at = 0 if start_index is not None else len(queue)
        _effect_kind_map = {
            "invoke_tool": "irreversible_tool",
            "emit": "emit_message",
        }

        for idx in range(cursor, len(effects)):
            ob = effects[idx]
            eff_t0 = time.monotonic()
            eff_kind = _effect_kind_map.get(ob["kind"], ob["kind"])
            try:
                if ob["kind"] == "invoke_tool":
                    with self.telemetry.start_span("org.outbox", {
                        "org.name": self.ir.get("name"),
                        "org.correlation_id": corr_id,
                        "org.actor": target,
                        "org.outbox.kind": "irreversible_tool",
                        "org.tool": f"{ob['tool_name']}.{ob['op_name']}",
                        "org.idempotency_key": ob["idempotency_key"],
                    }):
                        actor_decl = self.kernel.actors.get(target) or {}
                        ctx = {
                            "correlation_id": corr_id,
                            "caller_principal": target,
                            "idempotency_key": ob["idempotency_key"],
                            "caller_key": ekey if actor_decl.get("keyBy") else None,
                        }
                        args = coerce_tool_args(self.kernel.tools, ob["tool_name"], ob["op_name"], deepcopy(ob["args"]))
                        res = self._invoke_budgeted_tool(ob["tool_name"], ob["op_name"], ctx, args)
                        self._record_flight(corr_id, f"Tool:{ob['tool_name']}.{ob['op_name']}", "OUTBOX_IRREVERSIBLE_CALL", f"idem={ob['idempotency_key']} => {res}")
                elif ob["kind"] == "append_memory":
                    self.memory.append_direct(target, batch["memory_groups"], ob["memory_name"], ob["entry"])
                    self._record_flight(corr_id, f"Memory:{ob['memory_name']}", "MEMORY_APPEND", ob["entry"])
                elif ob["kind"] == "curate_memory":
                    promoted = self.memory.curate_direct(target, batch["memory_groups"], ob["memory_name"], ob["entry"])
                    self._record_flight(corr_id, f"Memory:{ob['memory_name']}", "MEMORY_CURATED", f"promoted={promoted} entry={ob['entry']}")
                elif ob["kind"] == "emit":
                    next_hop = hop_count + 1
                    if self.internal_delivery.is_hop_limit_exceeded(next_hop):
                        self._record_flight(
                            corr_id, f"{target}[{ekey}]", "DELIVERY_MAX_HOPS_EXCEEDED",
                            f"dropped emit {ob['envelope']['msg_type']} -> {ob['envelope']['target']} at hop {next_hop} "
                            f"(max_hops={self.internal_delivery.binding.max_hops})",
                        )
                        continue
                    emitted = deepcopy(ob["envelope"])
                    emitted["receiver_commit_only"] = True
                    emitted["__effect_index"] = idx
                    emitted["__hop_count"] = next_hop
                    emitted["__depth"] = parent_depth + 1
                    emitted["__emit_effect"] = True
                    if is_retry:
                        emitted["__is_retry"] = True
                    if source is not None:
                        emitted["__batch"] = dict(source)
                    emitted_items.append(emitted)
                    # Preserve strict effect order within the batch: pause before later effects until this emit commits.
                    if idx + 1 < len(effects) or replays:
                        cont: dict[str, Any] = {
                            "__continue_batch": True, "actor": target, "key": ekey,
                            "batch": batch, "start_index": idx + 1, "__is_retry": is_retry,
                            "__depth": parent_depth,
                        }
                        if source is not None:
                            cont["__batch"] = dict(source)
                        emitted_items.append(cont)
                    elif source is not None and start_index is None:
                        emitted_items.append({"__ack_batch": True, **source})
                    queue[insert_at:insert_at] = emitted_items
                    if source is not None and start_index is None and not any(it.get("__ack_batch") for it in emitted_items):
                        queue.insert(insert_at + len(emitted_items), {"__ack_batch": True, **source})
                    return
                elif ob["kind"] == "escalate":
                    self.escalations.append(f"{ob['role_name']}:{ekey}:{ob['reason']}")
                    self._record_flight(corr_id, f"Escalate:{ob['role_name']}", "ESCALATED", ob["reason"])
                elif ob["kind"] == "schedule_timer":
                    self._schedule_timer(target, ekey, key_field, corr_id, ob["timer_name"], ob["after_duration"], ob.get("every_duration"))
                    self._record_flight(corr_id, f"{target}[{ekey}]", "TIMER_SCHEDULED", ob["timer_name"])
                elif ob["kind"] == "cancel_timer":
                    self._cancel_timer(target, ekey, ob["timer_name"])
                    self._record_flight(corr_id, f"{target}[{ekey}]", "TIMER_CANCELLED", ob["timer_name"])
                elif ob["kind"] == "schedule_reminder":
                    self._schedule_reminder(target, ekey, key_field, corr_id, ob["reminder_name"], ob["after_duration"], ob.get("every_duration"))
                    self._record_flight(corr_id, f"{target}[{ekey}]", "REMINDER_SCHEDULED", ob["reminder_name"])
                elif ob["kind"] == "cancel_reminder":
                    self._cancel_reminder(target, ekey, ob["reminder_name"])
                    self._record_flight(corr_id, f"{target}[{ekey}]", "REMINDER_CANCELLED", ob["reminder_name"])
                elif ob["kind"] == "assign_role_task":
                    from autoorg_core.role_tasks import build_role_task_schema
                    tname = ob["task_name"]
                    tdecl = self.kernel.role_tasks.get(tname)
                    schema = build_role_task_schema(self.ir, tdecl) if tdecl is not None else None
                    self._record_flight(corr_id, f"RoleTask:{ob['role_name']}", "ROLE_TASK_REQUESTED", f"actor={target}[{ekey}] task={tname} hash={ob['bound_hash']}")
                    pending_role_tasks.append({
                        "task_id": ob["effect_id"],
                        "batch_id": batch["batch_id"],
                        "correlation_id": corr_id,
                        "actor": target,
                        "key": ekey,
                        "role": ob["role_name"],
                        "task": tname,
                        "bound_hash": ob["bound_hash"],
                        "context_args": deepcopy(ob.get("context_args") or {}),
                        "schema": schema,
                        "actor_state": deepcopy(batch["approval_fields"]),
                        "law_sha256": batch["law_sha256"],
                        "created_at_utc": batch["created_at_utc"],
                        "response_envelope": deepcopy(ob["response_envelope"]),
                    })
                else:
                    raise ValueError(f"Unknown actor effect {ob['kind']!r}")
            except _TOOL_BUDGET_ERRORS as exc:
                if source is not None:
                    # Permanently park the denied effect and suffix, including on deferred/reaper delivery.
                    self._checkpoint_budget_prefix(source, idx, pending_role_tasks)
                    self._record_batch_failure(target, ekey, batch["batch_id"], corr_id, str(exc), permanent=True)
                    setattr(exc, "_aorg_batch_failure_recorded", True)
                raise
            finally:
                if ob["kind"] != "emit":
                    delivery_metrics().record_effect_latency(time.monotonic() - eff_t0, self.org_name, eff_kind)

        replay_start = max(0, cursor - len(effects))
        for r_idx in range(replay_start, len(replays)):
            item = {
                **deepcopy(replays[r_idx]),
                "receiver_commit_only": True,
                "__depth": parent_depth + 1,
                "__effect_index": len(effects) + r_idx,
                "__hop_count": hop_count,
            }
            if is_retry:
                item["__is_retry"] = True
            if source is not None:
                item["__batch"] = dict(source)
            emitted_items.append(item)
        if source is not None and start_index is None:
            # This marker follows receiver commits, but precedes their descendant outboxes.
            emitted_items.append({"__ack_batch": True, **source})
        queue[insert_at:insert_at] = emitted_items

    def _dispatch_timer_fire(self, fire: ScheduledTimerFire) -> None:
        from autoorg_core.kernel import TIMER_SENDER, timer_msg_type
        actor = self.kernel.actors.get(fire.actor_name)
        key_field = actor["keyBy"]["name"] if (actor and actor.get("keyBy")) else None
        payload = {key_field: fire.key} if key_field else {}
        env_id = f"tmr_{fire.actor_name}_{fire.key}_{fire.timer_name}_{fire.schedule_id}_{fire.tick_seq}"
        self.submit_external(fire.correlation_id, TIMER_SENDER, fire.actor_name, timer_msg_type(fire.timer_name), payload, env_id)

    def _dispatch_reminder_tick(self, tick: DueReminderTick) -> None:
        from autoorg_core.kernel import REMINDER_SENDER, reminder_msg_type
        actor = self.kernel.actors.get(tick.actor_name)
        key_field = actor["keyBy"]["name"] if (actor and actor.get("keyBy")) else None
        payload = {key_field: tick.key} if key_field else {}
        sched_tag = f"{tick.schedule_id}_" if tick.schedule_id else ""
        env_id = f"rem_{tick.actor_name}_{tick.key}_{tick.reminder_name}_{sched_tag}{tick.tick_seq}"
        self.submit_external(tick.correlation_id, REMINDER_SENDER, tick.actor_name, reminder_msg_type(tick.reminder_name), payload, env_id)

    def _schedule_timer(
        self, actor_name: str, ekey: str, key_field: str | None, corr_id: str,
        timer_name: str, after_dur: str, every_dur: str | None,
    ) -> None:
        from autoorg_core.kernel import parse_duration_seconds
        delay = parse_duration_seconds(after_dur)
        period = parse_duration_seconds(every_dur) if every_dur else None
        self.timers.schedule(actor_name, ekey, timer_name, corr_id, delay, period)

    def _cancel_timer(self, actor_name: str, ekey: str, timer_name: str) -> None:
        self.timers.cancel(actor_name, ekey, timer_name)

    def _schedule_reminder(
        self, actor_name: str, ekey: str, key_field: str | None, corr_id: str,
        reminder_name: str, after_dur: str, every_dur: str | None,
    ) -> None:
        from autoorg_core.kernel import parse_duration_seconds
        delay = parse_duration_seconds(after_dur)
        period = parse_duration_seconds(every_dur) if every_dur else None
        self.reminders.schedule(actor_name, ekey, reminder_name, corr_id, delay, period)
        self.start_reminder_scheduler()
        if self.reminder_dispatcher is not None:
            self.reminder_dispatcher.signal_wakeup()

    def _cancel_reminder(self, actor_name: str, ekey: str, reminder_name: str) -> None:
        self.reminders.cancel(actor_name, ekey, reminder_name)

    def poll_due_reminders(self) -> int:
        due = self.reminders.claim_due()
        for tick in due:
            dispatch_reminder_tick(self.reminders, self._dispatch_reminder_tick, tick)
        return len(due)

    @staticmethod
    def _batch_local_id(actor_name: str, key: str, batch_id: str) -> str:
        return f"{actor_name}\n{key}\n{batch_id}"

    @staticmethod
    def _earlier_tool_batch(pending: list[dict[str, Any]], candidate: dict[str, Any]) -> dict[str, Any] | None:
        """The persisted list is append-only at commit. A filtered reaper snapshot can omit the real head."""
        def has_tool(batch: dict[str, Any]) -> bool:
            return any(effect["kind"] == "invoke_tool" for effect in batch["effects"])

        if has_tool(candidate):
            for earlier in pending:
                if earlier["batch_id"] == candidate["batch_id"]:
                    break
                # A dead batch retains its position until an operator discards it or requeues it.
                if has_tool(earlier):
                    return earlier
        return None

    def _try_lease_batch(
        self, actor_name: str, key: str, batch: dict[str, Any], thread_id: str,
        *, defer_if_blocked: bool = False, inbox_root_id: str | None = None,
    ) -> bool:
        """Takes exclusive delivery of a persisted batch: skips it when this engine is already flushing it
        or another deliverer holds a live lease, and re-reads the store after claiming so a batch
        acknowledged since it was loaded is never flushed again."""
        actor = self.kernel.actors.get(actor_name)
        if actor is not None and actor.get("isStateless"):
            return True
        batch_id = batch["batch_id"]
        local_id = self._batch_local_id(actor_name, key, batch_id)
        lease = {"actor": actor_name, "key": key, "batch_id": batch_id,
                 "correlation_id": batch["correlation_id"], "thread_id": thread_id,
                 "acquired_at": time.monotonic()}
        with self._held_leases_guard:
            if local_id in self._held_batch_leases:
                return False
            self._held_batch_leases[local_id] = lease
        claimed = False
        earlier = None
        try:
            claimed = self.actor_store.try_claim_batch(actor_name, key, batch_id, self.outbox_lease_owner, self.outbox_lease_sec)
            if claimed:
                current = self.actor_store.load_one(actor_name, key)
                fresh = next((b for b in current.pending_batches if b["batch_id"] == batch_id and not b.get("dead")), None) if current is not None else None
                if fresh is not None:
                    earlier = self._earlier_tool_batch(current.pending_batches, fresh)
                if fresh is not None and earlier is None:
                    if "delivered_through" in fresh:
                        batch["delivered_through"] = fresh["delivered_through"]
                    if "hop_count" in fresh:
                        batch["hop_count"] = fresh["hop_count"]
                    self._ensure_lease_renewer()
                    return True
                self.actor_store.release_batch_claim(actor_name, key, batch_id, self.outbox_lease_owner)
        except BaseException:
            if claimed:
                self._release_lease(lease)
            with self._held_leases_guard:
                self._held_batch_leases.pop(local_id, None)
            raise
        with self._held_leases_guard:
            self._held_batch_leases.pop(local_id, None)
        if earlier is not None and defer_if_blocked and not earlier.get("dead"):
            # Release both claims before scheduling. Never wait under the turn lock or hold up callbacks.
            corr = batch["correlation_id"]
            self.internal_delivery.record_deferred()
            self.internal_delivery.schedule_deferred_retry(
                local_id, lambda: self._deliver_deferred_batch(actor_name, key, batch_id, corr, inbox_root_id)
            )
        return False

    def _release_lease(self, lease: dict[str, Any]) -> None:
        if "acquired_at" in lease:
            delivery_metrics().record_lease_hold(time.monotonic() - lease["acquired_at"], self.org_name)
        try:
            self.actor_store.release_batch_claim(lease["actor"], lease["key"], lease["batch_id"], self.outbox_lease_owner)
        except Exception:
            _log.exception("Releasing outbox lease on %s[%s] batch %s failed; it expires on its own",
                           lease["actor"], lease["key"], lease["batch_id"])

    def _release_thread_leases(self, thread_id: str) -> None:
        with self._held_leases_guard:
            mine = [lid for lid, lease in self._held_batch_leases.items() if lease["thread_id"] == thread_id]
            leases = [self._held_batch_leases.pop(lid) for lid in mine]
        for lease in leases:
            self._release_lease(lease)

    def _acknowledge_batch(self, actor_name: str, key: str, batch_id: str) -> bool:
        removed = self.actor_store.acknowledge(actor_name, key, batch_id, owner=self.outbox_lease_owner)
        with self._held_leases_guard:
            lease = self._held_batch_leases.pop(self._batch_local_id(actor_name, key, batch_id), None)
        if lease is not None and "acquired_at" in lease:
            delivery_metrics().record_lease_hold(time.monotonic() - lease["acquired_at"], self.org_name)
        if removed:
            self.internal_delivery.mark_acknowledged(self._batch_local_id(actor_name, key, batch_id))
        return removed

    def _release_batch_lease(self, actor_name: str, key: str, batch_id: str) -> None:
        with self._held_leases_guard:
            lease = self._held_batch_leases.pop(self._batch_local_id(actor_name, key, batch_id), None)
        if lease is not None:
            self._release_lease(lease)

    def _deliver_deferred_batch(
        self, actor_name: str, key: str, batch_id: str, corr_id: str, inbox_root_id: str | None = None
    ) -> None:
        entry = self.actor_store.load_one(actor_name, key)
        if entry is None:
            return
        batch = next((b for b in entry.pending_batches if b["batch_id"] == batch_id), None)
        if batch is None:
            return
        # Always use a unique thread_id so concurrent retries for the same correlation never share lease cleanup.
        thread_id = f"{corr_id}#retry:{batch_id}:{uuid.uuid4().hex[:8]}"
        # Re-enter the ordinary dispatch node, including its ownership and failure accounting.
        graph_input = {
            "correlation_id": corr_id,
            "queue": [{"__deliver_batch": True, "__is_retry": True, "actor": actor_name, "key": key, "batch": batch}],
            "pending_role_tasks": [],
            "receiver_commit_only": False,
        }
        if inbox_root_id is not None:
            self._invoke_with_handoff(corr_id, thread_id, graph_input, _HandoffContext("", await_cascade=False, inbox_root_id=inbox_root_id))
        else:
            self._invoke_outer(corr_id, thread_id, graph_input)

    def _drop_lost_lease(self, lease: dict[str, Any]) -> None:
        with self._held_leases_guard:
            local_id = self._batch_local_id(lease["actor"], lease["key"], lease["batch_id"])
            if self._held_batch_leases.get(local_id) is lease:
                del self._held_batch_leases[local_id]
        if "acquired_at" in lease:
            delivery_metrics().record_lease_hold(time.monotonic() - lease["acquired_at"], self.org_name)
        delivery_metrics().add_outbox_recovered(self.org_name, "lease_lost")
        self._record_flight(lease["correlation_id"], f"{lease['actor']}[{lease['key']}]", "OUTBOX_LEASE_LOST",
                            f"batch {lease['batch_id']} lease was taken by another deliverer")

    def _owns_batch_delivery(
        self, actor_name: str, key: str, batch_id: str, correlation_id: str, thread_id: str, verify: bool = False,
    ) -> bool:
        """Whether `thread_id` may keep delivering the batch. A lease lost to another deliverer (or never held
        here, e.g. a gate resumed after a restart) must be re-established first; `verify` re-checks a held
        lease against the store before irreversible steps (resuming an approval, acknowledging)."""
        actor = self.kernel.actors.get(actor_name)
        if actor is not None and actor.get("isStateless"):
            return True
        with self._held_leases_guard:
            lease = self._held_batch_leases.get(self._batch_local_id(actor_name, key, batch_id))
        if lease is None:
            return self._try_lease_batch(actor_name, key, {"batch_id": batch_id, "correlation_id": correlation_id}, thread_id)
        if lease["thread_id"] != thread_id:
            return False
        if not verify:
            return True
        if self.actor_store.try_claim_batch(actor_name, key, batch_id, self.outbox_lease_owner, self.outbox_lease_sec):
            current = self.actor_store.load_one(actor_name, key)
            if current is not None and any(b["batch_id"] == batch_id and not b.get("dead") for b in current.pending_batches):
                return True
            # Another deliverer finished the batch while this one's lease had lapsed.
            self._release_lease(lease)
        self._drop_lost_lease(lease)
        return False

    def _ensure_lease_renewer(self) -> None:
        with self._held_leases_guard:
            if self._lease_renewer is not None and self._lease_renewer.is_alive():
                return
            self._lease_renewer = threading.Thread(target=self._renew_leases, name="aorg-outbox-lease", daemon=True)
            self._lease_renewer.start()

    def _renew_leases(self) -> None:
        while not self._lease_stop.wait(max(0.1, self.outbox_lease_sec / 3)):
            with self._held_leases_guard:
                held = list(self._held_batch_leases.values())
            for lease in held:
                try:
                    kept = self.actor_store.try_claim_batch(
                        lease["actor"], lease["key"], lease["batch_id"], self.outbox_lease_owner, self.outbox_lease_sec)
                except Exception:
                    _log.exception("Renewing outbox lease on %s[%s] failed", lease["actor"], lease["key"])
                    continue
                if not kept:
                    self._drop_lost_lease(lease)

    @staticmethod
    def _thread_config(thread_id: str, correlation_id: str) -> dict[str, Any]:
        return {"configurable": {"thread_id": thread_id}, "metadata": {_CORRELATION_METADATA_KEY: correlation_id}}

    def _parked_snapshot(self, thread_id: str) -> Any | None:
        """The thread's state snapshot when it is suspended on an approval `interrupt()`, else None."""
        snap = self._outer_graph.get_state({"configurable": {"thread_id": thread_id}})
        return snap if snap.interrupts else None

    def _gate_thread_candidates(self, correlation_id: str) -> list[str]:
        with self._gate_threads_guard:
            ids = [correlation_id, *self._gate_threads.get(correlation_id, [])]
        if self._checkpointer is not None:
            try:
                for ckpt in self._checkpointer.list(None, filter={_CORRELATION_METADATA_KEY: correlation_id}):
                    ids.append(ckpt.config["configurable"]["thread_id"])
            except (NotImplementedError, TypeError, ValueError):
                pass
        return list(dict.fromkeys(ids))

    def _parked_gates(self, correlation_id: str) -> list[tuple[str, Any]]:
        out = []
        for tid in self._gate_thread_candidates(correlation_id):
            snap = self._parked_snapshot(tid)
            if snap is not None:
                out.append((tid, snap))
        return out

    def _parked_gate_for_batch(self, correlation_id: str, batch_id: str) -> tuple[str, Any] | None:
        """The parked (thread_id, snapshot) still holding this batch's acknowledgement, if any."""
        for thread_id, snap in self._parked_gates(correlation_id):
            if any(item.get("__ack_batch") and item.get("batch_id") == batch_id for item in (snap.values.get("queue") or [])):
                return thread_id, snap
        return None

    def _select_thread(self, correlation_id: str, discriminator: str) -> str:
        """Fresh input must never start on a thread parked at `interrupt()`: that would discard the
        gate's queue and pending approvals. Parked correlations get a side thread instead."""
        if self._parked_snapshot(correlation_id) is None:
            return correlation_id
        side = f"{correlation_id}#{discriminator}"
        if self._parked_snapshot(side) is None:
            return side
        return f"{side}#{uuid.uuid4().hex[:8]}"

    def _track_gate(self, correlation_id: str, thread_id: str, parked: bool) -> None:
        with self._gate_threads_guard:
            threads = self._gate_threads.setdefault(correlation_id, [])
            if parked and thread_id != correlation_id and thread_id not in threads:
                threads.append(thread_id)
            elif not parked and thread_id in threads:
                threads.remove(thread_id)
            if not threads:
                self._gate_threads.pop(correlation_id, None)

    def _invoke_outer(
        self, correlation_id: str, thread_id: str, graph_input: Any, *, release_on_error: bool = True,
    ) -> dict[str, Any]:
        cfg = self._thread_config(thread_id, correlation_id)
        try:
            result = self._outer_graph.invoke(graph_input, config=cfg)
            # If paused on a native LangGraph interrupt() and an role_task_handler is provided, resolve & resume!
            while "__interrupt__" in result and self.role_task_handler is not None:
                intr = result["__interrupt__"][0]
                decision = self.role_task_handler(intr.value if hasattr(intr, "value") else intr)
                result = self._outer_graph.invoke(Command(resume=decision), config=cfg)
        except BaseException:
            # Recovery must record the attempt under its live claim before releasing it.
            if release_on_error:
                self._release_thread_leases(thread_id)
            raise
        parked = "__interrupt__" in result
        self._track_gate(correlation_id, thread_id, parked)
        if not parked:
            # Batches flushed on this thread but never acknowledged go back to the reaper immediately.
            self._release_thread_leases(thread_id)
        return result

    def _emit_signal(self, sig_type: str, corr_id: str, data: dict[str, Any]) -> None:
        if self.on_signal is not None:
            try:
                self.on_signal(sig_type, corr_id, data)
            except Exception:
                pass

    def _register_envelope_files(self, corr_id: str, msg_type: str, payload: dict[str, Any]) -> None:
        fn = getattr(self.agent_runner, "register_envelope_files", None)
        if callable(fn):
            fn(corr_id, msg_type, payload)

    def _register_returned_files(self, corr_id: str, return_type: str, value: Any) -> None:
        fn = getattr(self.agent_runner, "register_returned_files", None)
        if callable(fn):
            fn(corr_id, return_type, value)

    def _record_flight(self, corr_id: str, principal: str, kind: str, detail: str) -> None:
        ev = {
            "eventId": uuid.uuid4().hex,
            "correlation_id": corr_id,
            "correlationId": corr_id,
            "principal": principal,
            "event_kind": kind,
            "eventKind": kind,
            "detail": detail,
        }
        self.flight_log.append(ev)
        self._emit_signal("flight", corr_id, ev)

    def get_external_outputs(self, correlation_id: str | None = None) -> list[dict[str, Any]]:
        if correlation_id is None:
            return list(self.external_outputs)
        return [e for e in self.external_outputs if e["correlation_id"] == correlation_id]

    def get_actor_state(self, actor_name: str, key: str) -> dict[str, Any] | None:
        st = self.actor_states.get(actor_name, {}).get(key)
        return deepcopy(st.fields) if st is not None else None

    def _lock_for_actor(self, actor_name: str, key: str):
        return self.internal_delivery.get_key_lock(f"{actor_name}:{key}")

    def _build_outer_langgraph(self):
        def dispatch_node(state: dict[str, Any], config: RunnableConfig) -> dict[str, Any]:
            active_batch: list[tuple[dict[str, Any], str] | None] = [None]
            pending_role_tasks = list(state.get("pending_role_tasks") or [])
            try:
                return _dispatch_node_inner(state, config, active_batch, pending_role_tasks)
            except Exception as exc:
                if active_batch[0] is not None and not getattr(exc, "_aorg_batch_failure_recorded", False):
                    src, c_id = active_batch[0]
                    if isinstance(exc, _TOOL_BUDGET_ERRORS):
                        self._checkpoint_budget_prefix(src, int(src.get("__effect_index") or 0), pending_role_tasks)
                    self._record_batch_failure(
                        src["actor"], src["key"], src["batch_id"], c_id,
                        str(exc), permanent=isinstance(exc, (UnknownEmitTargetError, *_TOOL_BUDGET_ERRORS)),
                    )
                    setattr(exc, "_aorg_batch_failure_recorded", True)
                raise

        def _dispatch_node_inner(
            state: dict[str, Any], config: RunnableConfig, active_batch: list[tuple[dict[str, Any], str] | None],
            pending_role_tasks: list[dict[str, Any]],
        ) -> dict[str, Any]:
            thread_id = config["configurable"]["thread_id"]
            corr_id = state["correlation_id"]
            queue = list(state["queue"])
            with self._handoffs_guard:
                hctx = self._handoffs.get(thread_id)
            cascade_max_depth = 0
            cascade_exceeded = False
            hop_span_cm: Any = None
            hop_emit_t0: float | None = None

            def _defer_source_batch(src: dict[str, Any], effect_idx: int, reason: str) -> None:
                a_name, a_key, b_id = src["actor"], src["key"], src["batch_id"]
                b_corr = src.get("correlation_id", corr_id)
                prev_cursor = int(src.get("delivered_through", 0) or 0)
                # Drop remaining work items and ack for this batch from the local queue.
                def _belongs(item: dict[str, Any]) -> bool:
                    owner = item if item.get("__ack_batch") else item.get("__batch") or {}
                    return (owner.get("actor"), owner.get("key"), owner.get("batch_id")) == (a_name, a_key, b_id)
                queue[:] = [it for it in queue if not _belongs(it)]
                fenced = True
                if effect_idx > prev_cursor:
                    fenced = self.actor_store.try_checkpoint_batch(a_name, a_key, b_id, self.outbox_lease_owner, effect_idx)
                self._release_batch_lease(a_name, a_key, b_id)
                if hctx is not None:
                    hctx.skipped = True
                if not fenced:
                    return
                self.internal_delivery.record_deferred()
                self._record_flight(b_corr, f"{a_name}[{a_key}]", "OUTBOX_DEFERRED",
                                    f"batch={b_id} delivered_through={effect_idx} reason={reason}")
                batch_key = self._batch_local_id(a_name, a_key, b_id)
                captured_root = hctx.inbox_root_id if hctx is not None else None
                self.internal_delivery.schedule_deferred_retry(
                    batch_key, lambda: self._deliver_deferred_batch(a_name, a_key, b_id, b_corr, inbox_root_id=captured_root)
                )

            def _close_hop(exc_info: tuple[Any, Any, Any] = (None, None, None)) -> None:
                nonlocal hop_span_cm, hop_emit_t0
                if hop_emit_t0 is not None:
                    delivery_metrics().record_effect_latency(time.monotonic() - hop_emit_t0, self.org_name, "emit_message")
                    hop_emit_t0 = None
                if hop_span_cm is not None:
                    hop_span_cm.__exit__(*exc_info)
                    hop_span_cm = None

            try:
                while queue:
                    active_batch[0] = None
                    _close_hop()
                    if pending_role_tasks and queue[0].get("__ack_batch"):
                        break
                    raw = queue.pop(0)
                    if raw.get("__ack_batch"):
                        owned = self._owns_batch_delivery(
                            raw["actor"], raw["key"], raw["batch_id"], corr_id, thread_id, verify=True,
                        )
                        if not owned or not self._acknowledge_batch(raw["actor"], raw["key"], raw["batch_id"]):
                            if hctx is not None:
                                hctx.skipped = True
                            self._record_flight(corr_id, f"{raw['actor']}[{raw['key']}]", "OUTBOX_DELIVERY_ABANDONED",
                                                f"batch {raw['batch_id']} is delivered by another deliverer")
                        continue
                    source = raw.get("__batch")
                    if source is not None and not self._owns_batch_delivery(
                            source["actor"], source["key"], source["batch_id"], corr_id, thread_id):
                        if hctx is not None:
                            hctx.skipped = True
                        continue
                    if raw.get("__continue_batch"):
                        active_batch[0] = ({"actor": raw["actor"], "key": raw["key"], "batch_id": raw["batch"]["batch_id"]},
                                           raw["batch"]["correlation_id"])
                        self._flush_batch(
                            raw["actor"], raw["key"], raw["batch"], queue, pending_role_tasks,
                            start_index=int(raw["start_index"]), is_retry=bool(raw.get("__is_retry")),
                            parent_depth=int(raw.get("__depth") or 1),
                        )
                        active_batch[0] = None
                        if pending_role_tasks:
                            break
                        continue
                    if raw.get("__deliver_batch"):
                        def _run_fresh_batch() -> bool:
                            if not self._try_lease_batch(
                                raw["actor"], raw["key"], raw["batch"], thread_id,
                                defer_if_blocked=True, inbox_root_id=hctx.inbox_root_id if hctx else None,
                            ):
                                if hctx is not None:
                                    hctx.skipped = True
                                return False
                            active_batch[0] = ({"actor": raw["actor"], "key": raw["key"], "batch_id": raw["batch"]["batch_id"]},
                                               raw["batch"]["correlation_id"])
                            self._flush_batch(
                                raw["actor"], raw["key"], raw["batch"], queue, pending_role_tasks,
                                is_retry=bool(raw.get("__is_retry")),
                                parent_depth=int(raw.get("__depth") or 1),
                            )
                            active_batch[0] = None
                            return bool(pending_role_tasks)
                        if bool(raw.get("__is_retry")):
                            should_break = _run_fresh_batch()
                        else:
                            should_break = self.internal_delivery.run_in_internal_pool(_run_fresh_batch)
                        if should_break:
                            break
                        continue
                    corr_id = raw.get("correlation_id", state["correlation_id"])
                    target = raw["target"]
                    is_root = hctx is not None and source is None and raw.get("envelope_id") == hctx.root_envelope_id
                    if source is not None:
                        active_batch[0] = ({**source, "__effect_index": raw.get("__effect_index")}, corr_id)
                    hop_depth = int(raw.get("__depth") or 1)
                    if hop_depth > cascade_max_depth:
                        cascade_max_depth = hop_depth
                    active_max_mb = self._verified_max_mailboxes
                    if target in self.kernel.actors and self._draining_bundles:
                        with self._upgrade_lock:
                            actor_def = self.kernel.actors[target]
                            pinned_entry = self._draining_bundles.get(f"{target}::{actor_instance_key(actor_def, raw['payload'])}")
                            if pinned_entry is not None:
                                active_max_mb = self._extract_verified_max_mailboxes(pinned_entry[0])
                    if (active_max_mb is not None
                            and hop_depth > active_max_mb
                            and not cascade_exceeded):
                        cascade_exceeded = True
                        self._record_flight(corr_id, target, "CASCADE_BOUND_EXCEEDED",
                                            f"depth={hop_depth} exceeds verified MaxMailboxes={active_max_mb}")
                    target_kind = ("actor" if target in self.kernel.actors
                                   else "agent" if target in self.kernel.agents
                                   else "external" if target == "External"
                                   else "unknown")
                    hop_emit_t0 = time.monotonic() if raw.get("__emit_effect") else None
                    hop_span_cm = self.telemetry.start_span("org.delivery", {
                        "org.name": self.org_name,
                        "org.correlation_id": corr_id,
                        "org.envelope_id": raw.get("envelope_id"),
                        "org.sender": raw.get("sender"),
                        "org.target": target,
                        "org.target.kind": target_kind,
                        "org.msg_type": raw.get("msg_type"),
                        "org.cascade.depth": hop_depth,
                    })
                    hop_span_cm.__enter__()

                    if target == "External":
                        coerced_payload = coerce_payload(self.kernel.messages, raw["msg_type"], raw["payload"])
                        out_ev = {
                            "correlation_id": corr_id,
                            "sender": raw["sender"],
                            "msg_type": raw["msg_type"],
                            "payload": coerced_payload,
                            "envelope_id": raw["envelope_id"],
                            "root_envelope_id": raw.get("root_envelope_id") or (hctx.inbox_root_id if hctx is not None else None),
                        }
                        self.external_outputs.append(out_ev)
                        self._record_flight(corr_id, raw["sender"], "EXTERNAL_OUT", f"{raw['msg_type']}({coerced_payload})")
                        if self.on_external_output is not None:
                            self.on_external_output(out_ev)
                        continue

                    if target in self.kernel.agents:
                        ag = self.kernel.agents[target]
                        is_internal_hop = source is not None and not raw.get("__ingress_root") and not raw.get("__from_agent")
                        is_retry_hop = bool(raw.get("__is_retry"))
                        try:
                            agent_permit = self.internal_delivery.acquire_target_permit_or_defer(target, is_internal_hop, is_retry_hop)
                        except DeliveryDeferredError as ex:
                            assert source is not None
                            _defer_source_batch(source, int(raw.get("__effect_index", 0)), ex.reason)
                            continue
                        if not self._record_agent_envelope_seen(ag["name"], str(raw.get("envelope_id") or "")):
                            delivery_metrics().add_agent_rerun(self.org_name, ag["name"])
                        thread_waiter = (self.agent_runner.enter_ingress_thread_wait(self.ingress_admission, ag, raw, corr_id)
                                         if raw.get("__ingress_root") else None)
                        coerced_agent_payload = coerce_payload(self.kernel.messages, raw["msg_type"], raw["payload"])
                        self._register_envelope_files(corr_id, raw["msg_type"], coerced_agent_payload)
                        try:
                            allowed, bsnap = self.budgets.try_authorize_step(corr_id)
                            if not allowed:
                                self._record_flight(corr_id, f"Budget:{bsnap.breached_budget_name}", "BUDGET_EXCEEDED", bsnap.breach_reason or "budget exceeded")
                                if bsnap.on_exceeded_action == "escalate" and bsnap.escalate_role:
                                    self.escalations.append(f"{bsnap.escalate_role}:{corr_id}:BudgetExceeded")
                                if is_root:
                                    hctx.report(InboxOutcome.BUDGET_EXCEEDED)
                                continue
                            with self.telemetry.start_span("org.agent", {
                                "org.name": self.ir.get("name"),
                                "org.law_sha256": self.bundle.get("lawSha256"),
                                "org.correlation_id": corr_id,
                                "org.agent": ag["name"],
                                "org.msg_type": raw["msg_type"],
                                "org.budget.usd": bsnap.total_usd,
                                "org.budget.tokens": bsnap.total_tokens,
                            }):
                                emitted, escalated = self.agent_runner.run_agent(
                                    corr_id, raw["sender"], ag, raw["msg_type"], coerced_agent_payload, inbound_envelope_id=raw["envelope_id"],
                                    ingress_thread_waiter=thread_waiter,
                                    on_waiter_delta=self._inc_delivery_waiters,
                                )
                        finally:
                            if thread_waiter is not None:
                                thread_waiter.release()
                            if agent_permit is not None:
                                agent_permit.release()
                        if escalated and not emitted:
                            self.escalations.append(f"{ag['escalatesToRole']}:{corr_id}:AgentEscalated")
                        agent_root_id = raw.get("root_envelope_id") or (hctx.inbox_root_id if hctx is not None else None)
                        agent_next_hop = int(raw.get("__hop_count", 0) or 0) + 1
                        allowed_emits: list[dict[str, Any]] = []
                        for em in emitted:
                            if self.internal_delivery.is_hop_limit_exceeded(agent_next_hop):
                                self._record_flight(
                                    corr_id, f"Agent:{ag['name']}", "DELIVERY_MAX_HOPS_EXCEEDED",
                                    f"dropped agent emit {em.get('msg_type')} -> {em.get('target')} at hop {agent_next_hop} "
                                    f"(max_hops={self.internal_delivery.binding.max_hops})",
                                )
                                continue
                            enriched = {**em, "__hop_count": agent_next_hop, "__depth": hop_depth + 1}
                            if agent_root_id is not None:
                                enriched["root_envelope_id"] = enriched.get("root_envelope_id") or agent_root_id
                            allowed_emits.append(enriched)
                        if source is None:
                            queue.extend(allowed_emits)
                        else:
                            # These emits exist only in this in-memory queue, so they go immediately ahead of later batch effects.
                            queue[0:0] = [{**em, "receiver_commit_only": True, "__batch": dict(source), "__from_agent": True} for em in allowed_emits]
                        continue

                    if target in self.kernel.actors:
                        with self._upgrade_lock:
                            actor_default = self.kernel.actors[target]
                            ekey = actor_instance_key(actor_default, raw["payload"])
                            snap_key = f"{target}::{ekey}"
                            pinned = self._draining_bundles.get(snap_key)
                            active_bundle = pinned[0] if pinned is not None else self.bundle
                            active_kernel = pinned[1] if pinned is not None else self.kernel
                            active_actor = active_kernel.actors[target]
                            key_field = active_actor["keyBy"]["name"] if active_actor.get("keyBy") else None

                        is_stateless = bool(active_actor.get("isStateless"))
                        if is_stateless:
                            ekey = STATELESS_KEY
                        # In multi-node cluster mode, forward stateful actor turn to its deterministic owner pod (stateless runs locally!)
                        if not is_stateless and self.cluster_actor_forwarder is not None:
                            # An awaited inbox cascade makes every forwarded hop answer only after the owner's whole cascade;
                            # otherwise an inbox root forwarded at receiver-commit is drained and completed by the owner.
                            await_cascade = hctx is not None and hctx.await_cascade
                            fwd_root_id = raw.get("root_envelope_id") or (hctx.inbox_root_id if hctx is not None else None)
                            forwarded = self.cluster_actor_forwarder(
                                target,
                                ekey,
                                {
                                    "envelope_id": raw["envelope_id"],
                                    "correlation_id": corr_id,
                                    "sender": raw["sender"],
                                    "target": target,
                                    "msg_type": raw["msg_type"],
                                    "payload": raw["payload"],
                                    "root_envelope_id": fwd_root_id,
                                    "receiver_commit_only": False if await_cascade else raw.get("receiver_commit_only", state.get("receiver_commit_only", False)),
                                    "ingress_root": bool(raw.get("__ingress_root")),
                                    "await_cascade": await_cascade,
                                    "inbox_root": is_root and not await_cascade,
                                    "inbox_root_envelope_id": fwd_root_id,
                                    "hop_count": int(raw.get("__hop_count", 0) or 0),
                                },
                            )
                            if forwarded:
                                if is_root:
                                    hctx.report(InboxOutcome.COMMITTED)
                                    hctx.cascade_on_owner = not await_cascade
                                continue

                        committed_batch = None
                        is_internal_hop = source is not None and not raw.get("__ingress_root") and not raw.get("__from_agent")
                        is_retry_hop = bool(raw.get("__is_retry"))
                        target_permit = None
                        local_lock = None if is_stateless else self._lock_for_actor(target, ekey)
                        local_permit = None
                        dist_lock_ctx = None
                        locks_held = False

                        def _acquire_locks(initial: bool = False) -> None:
                            nonlocal local_permit, dist_lock_ctx, locks_held
                            if is_stateless or locks_held:
                                return
                            assert local_lock is not None
                            wait_t0 = time.monotonic()
                            self._inc_delivery_waiters(1, "actor")
                            try:
                                if initial:
                                    local_permit = self.internal_delivery.acquire_key_lock(
                                        f"{target}:{ekey}", is_internal_hop, is_retry_hop
                                    )
                                else:
                                    local_permit = local_lock.acquire_unbounded(is_retry=True)
                                try:
                                    dist_lock_ctx = self.actor_store.acquire_distributed_lock(target, ekey)
                                    dist_lock_ctx.__enter__()
                                    locks_held = True
                                except BaseException:
                                    local_permit.release()
                                    local_permit = None
                                    raise
                            finally:
                                delivery_metrics().record_receiver_wait(time.monotonic() - wait_t0, self.org_name, "actor")
                                self._inc_delivery_waiters(-1, "actor")

                        def _release_locks() -> None:
                            nonlocal local_permit, dist_lock_ctx, locks_held
                            if is_stateless or not locks_held:
                                return
                            locks_held = False
                            try:
                                if dist_lock_ctx is not None:
                                    dist_lock_ctx.__exit__(None, None, None)
                                    dist_lock_ctx = None
                            finally:
                                if local_permit is not None:
                                    local_permit.release()
                                    local_permit = None

                        try:
                            target_permit = self.internal_delivery.acquire_target_permit_or_defer(
                                target, is_internal_hop, is_retry_hop
                            )
                        except DeliveryDeferredError as ex:
                            assert source is not None
                            _defer_source_batch(source, int(raw.get("__effect_index", 0)), ex.reason)
                            continue

                        key_waiter = (self.ingress_admission.enter_key_wait(f"{target}:{ekey}", local_lock.is_busy)
                                      if raw.get("__ingress_root") and local_lock is not None else None)
                        try:
                            try:
                                _acquire_locks(initial=True)
                            finally:
                                if key_waiter is not None:
                                    key_waiter.release()
                        except DeliveryDeferredError as ex:
                            if target_permit is not None:
                                target_permit.release()
                            assert source is not None
                            _defer_source_batch(source, int(raw.get("__effect_index", 0)), ex.reason)
                            continue
                        except BaseException:
                            _release_locks()
                            if target_permit is not None:
                                target_permit.release()
                            raise
                        try:
                            with self.telemetry.start_span("org.turn", {
                                "org.name": (active_bundle.get("ir") or {}).get("name"),
                                "org.law_sha256": active_bundle.get("lawSha256"),
                                "org.actor": target,
                                "org.key": ekey,
                                "org.correlation_id": corr_id,
                                "org.envelope_id": raw["envelope_id"],
                                "org.msg_type": raw["msg_type"],
                                "org.sender": raw["sender"],
                            }) as turn_span:
                                def load_turn_state() -> ActorInstanceState:
                                    fresh = self.actor_store.load_one(target, ekey)
                                    state = fresh.state if fresh is not None else active_kernel.create_initial_state(target)
                                    if getattr(self.actor_store, "is_distributed", False):
                                        version = str(active_bundle["ir"]["version"])
                                        if state.actor_version is not None and state.actor_version != version:
                                            raise RuntimeError(f"Cannot run {target} at version {version}: persisted version is {state.actor_version}")
                                        state.actor_version = version
                                    if fresh is not None:
                                        coerce_state_fields(active_actor, state.fields)
                                    return state

                                st = active_kernel.create_initial_state(target) if is_stateless else load_turn_state()
                                pre_turn_snapshot = st.clone() if self.shadow_runner is not None else None

                                # Payloads arrive from JSON (ingress, persisted batches, checkpoints); restore declared field types.
                                coerced_payload = coerce_payload(active_kernel.messages, raw["msg_type"], raw["payload"])
                                self._register_envelope_files(corr_id, raw["msg_type"], coerced_payload)
                                env = OrgEnvelope(
                                    envelope_id=raw["envelope_id"],
                                    correlation_id=corr_id,
                                    sender=raw["sender"],
                                    target=target,
                                    msg_type=raw["msg_type"],
                                    payload=coerced_payload,
                                    root_envelope_id=raw.get("root_envelope_id") or (hctx.inbox_root_id if hctx is not None else None),
                                )
                                sess = active_kernel.begin_turn(target, ekey, st, env)
                                step = sess.advance()
                                effect_results: list[Any] = []
                                while step["outcome"] == "need_effect":
                                    eff = step["effect"]
                                    yield_reentrant = sess.is_reentrant and not is_stateless
                                    if yield_reentrant:
                                        _release_locks()
                                    try:
                                        if eff["kind"] == "judge":
                                            jdecl = active_kernel.judges[eff["judgeName"]]
                                            with self.telemetry.start_span("org.judge", {
                                                "org.name": (active_bundle.get("ir") or {}).get("name"),
                                                "org.correlation_id": corr_id,
                                                "org.actor": target,
                                                "org.judge": jdecl["name"],
                                            }) as jspan:
                                                jval, jsumm, jms = self.judge_driver.evaluate(jdecl, eff["evidence"])
                                                jspan.set_attribute("org.latency_ms", jms)
                                                jspan.set_attribute("org.summary", jsumm)
                                            from autoorg_core.bindings import resolve_decision_tier
                                            dec_tiers = (self.bindings.get("judges") or {}).get("decision_tiers") or {}
                                            j_tier = resolve_decision_tier(dec_tiers, jdecl["decisionTier"]) or {}
                                            j_usd = (
                                                (128 / 1_000_000.0) * float(j_tier.get("input_usd_per_1m") or 0.0)
                                                + (32 / 1_000_000.0) * float(j_tier.get("output_usd_per_1m") or 0.0)
                                            )
                                            self.budgets.record_model_usage(corr_id, jdecl["decisionTier"], 128, 32, explicit_usd=j_usd)
                                            self._record_flight(corr_id, f"Judge:{jdecl['name']}", "JUDGE_EVAL", f"{jsumm} [{jms}ms]")
                                            val = jval
                                        elif eff["kind"] == "tool":
                                            ctx = {
                                                "correlation_id": corr_id,
                                                "caller_principal": target,
                                                "idempotency_key": None,
                                                "caller_key": ekey if active_actor.get("keyBy") else None,
                                            }
                                            val = self._invoke_budgeted_tool(eff["tool"], eff["op"], ctx, eff["args"])
                                            tdecl = active_kernel.tools.get(eff["tool"]) or {}
                                            op_decl = next((o for o in (tdecl.get("opDecls") or []) if o["name"] == eff["op"]), None)
                                            if op_decl is not None:
                                                self._register_returned_files(corr_id, str(op_decl.get("returnType") or ""), val)
                                            self._record_flight(corr_id, f"Tool:{eff['tool']}.{eff['op']}", "ACTOR_TOOL_CALL", f"caller={target} => {val}")
                                        elif eff["kind"] == "extern":
                                            val = self.externs[eff["externName"]](eff["args"])
                                            edecl = active_kernel.externs.get(eff["externName"]) or {}
                                            self._register_returned_files(corr_id, str(edecl.get("returnType") or ""), val)
                                            self._record_flight(corr_id, f"Extern:{eff['externName']}", "ACTOR_EXTERN_CALL", f"caller={target} => {val}")
                                        else:
                                            raise ValueError(f"Unsupported pre-commit effect {eff}")
                                    finally:
                                        if yield_reentrant:
                                            _acquire_locks()
                                            sess.rebase_state(load_turn_state())
                                    effect_results.append(val)
                                    step = sess.resume(step["continuation_id"], val)

                                turn_span.set_attribute("org.outcome", step["outcome"])
                                if self.replay_recorder is not None:
                                    self.replay_recorder.record_actor_turn(
                                        raw["envelope_id"], corr_id, raw["sender"], target, raw["msg_type"], raw["payload"], effect_results
                                    )
                                if self.shadow_runner is not None and pre_turn_snapshot is not None:
                                    srec = self.shadow_runner.evaluate_turn(
                                        str(active_bundle.get("lawSha256", "")),
                                        target,
                                        ekey,
                                        pre_turn_snapshot,
                                        env,
                                        effect_results,
                                        step,
                                    )
                                    if srec is not None and srec["Diverged"]:
                                        self._record_flight(corr_id, f"Shadow:{target}[{ekey}]", "SHADOW_DIVERGED", f"primary={srec['PrimaryOutcome']} shadow={srec['ShadowOutcome']}")

                                if step["outcome"] == "committed":
                                    committed_batch = materialize_batch(
                                        active_bundle["orgName"], target, ekey, env, step["state"],
                                        list(step["outbox"]), list(step.get("unstashed", [])),
                                        active_bundle["lawSha256"], list(active_actor["memoryGroups"]), key_field,
                                        hop_count=int(raw.get("__hop_count", 0) or 0),
                                    )
                                    if not is_stateless:
                                        self.actor_store.commit(target, ekey, step["state"], committed_batch)
                                        self.actor_states[target][ekey] = step["state"]
                                    self._record_flight(corr_id, f"{target}[{ekey}]", "ACTOR_TURN", f"on {raw['msg_type']} from {raw['sender']}")
                                elif step["outcome"] == "stashed":
                                    self.actor_store.save_state(target, ekey, step["state"])
                                    self.actor_states[target][ekey] = step["state"]
                                elif step["outcome"] == "guard_blocked":
                                    self._record_flight(corr_id, f"{target}[{ekey}]", "ACTOR_GUARD_BLOCK", f"on {raw['msg_type']}")
                                elif step["outcome"] == "duplicate":
                                    self._record_flight(corr_id, f"{target}[{ekey}]", "DUPLICATE_IGNORED", f"env={raw['envelope_id']}")
                                elif step["outcome"] == "contract_violation":
                                    detail = f"{step.get('code')}: {step.get('detail') or step.get('invariant') or step.get('extern')}"
                                    self._record_flight(corr_id, f"{target}[{ekey}]", "CONTRACT_VIOLATION", detail)
                                    raise OrgContractViolationError(f"Org contract violation on {target}[{ekey}]: {detail}")
                        finally:
                            _release_locks()
                            if target_permit is not None:
                                target_permit.release()

                        if is_root:
                            hctx.report(InboxOutcome.STATELESS_COMPLETED if is_stateless and step["outcome"] == "committed"
                                        else _TURN_OUTCOMES.get(step["outcome"]))

                        if self.on_actor_turn_executed is not None:
                            self.on_actor_turn_executed(corr_id, target, ekey, raw["msg_type"], step["outcome"])
                        if step["outcome"] == "committed":
                            self._emit_signal("actor_state", corr_id, {
                                "actorName": target, "key": ekey,
                                "state": {k: sorted(v) if isinstance(v, set) else deepcopy(v) for k, v in step["state"].fields.items()},
                            })
                            self._emit_signal("packet", corr_id, {"from": raw["sender"], "to": target, "label": raw["msg_type"], "category": "message"})
                        if committed_batch is not None:
                            if is_stateless:
                                immediate: list[dict[str, Any]] = []
                                self._flush_batch(target, ekey, committed_batch, immediate, pending_role_tasks, parent_depth=hop_depth)
                                # Stateless hops have no durable batch to hand off before the source acknowledgement.
                                queue[0:0] = immediate
                            else:
                                queue.append({"__deliver_batch": True, "actor": target, "key": ekey, "batch": committed_batch, "__depth": hop_depth})
                        if state.get("receiver_commit_only") and not is_stateless:
                            if is_root and committed_batch is not None:
                                # The durable receiver point: the committed batch is handed to the caller instead of the reaper.
                                hctx.pending.append((target, ekey, committed_batch))
                            queue.clear()
                            break
                        continue
                    self._record_flight(corr_id, raw["sender"], "EMIT_TARGET_REMOVED",
                                        f"{raw['msg_type']} -> {target} (target not found)")
                    delivery_metrics().dropped_unknown_target({
                        "org.name": self.ir.get("name", ""),
                        "org.sender": raw["sender"],
                        "org.target": target,
                        "org.msg_type": raw["msg_type"],
                    })
                    raise UnknownEmitTargetError(target, raw["sender"], raw["msg_type"], corr_id)
            finally:
                _close_hop(sys.exc_info())
                if cascade_max_depth > 0:
                    delivery_metrics().record_cascade_depth(cascade_max_depth, self.org_name)

            return {"queue": queue, "pending_role_tasks": pending_role_tasks}

        def role_task_node(state: dict[str, Any], config: RunnableConfig) -> dict[str, Any]:
            from autoorg_core.kernel import ROLE_TASK_TIMEOUT_SENDER, role_task_timeout_msg_type
            from autoorg_core.role_tasks import (
                materialize_response_payload,
                materialize_timeout_payload,
                validate_role_task_response,
            )
            pending = list(state.get("pending_role_tasks") or [])
            req = pending.pop(0)
            submission = interrupt(req)
            batch_id = req.get("batch_id")
            if batch_id is not None and not self._owns_batch_delivery(
                    req["actor"], req["key"], batch_id, req["correlation_id"], config["configurable"]["thread_id"], verify=True):
                self._record_flight(req["correlation_id"], f"RoleTask:{req['role']}", "ROLE_TASK_ABANDONED",
                                    f"batch {batch_id} is delivered by another deliverer")
                def foreign(item: dict[str, Any]) -> bool:
                    src = item if item.get("__ack_batch") else item.get("__batch") or {}
                    return (src.get("actor"), src.get("key"), src.get("batch_id")) == (req["actor"], req["key"], batch_id)
                return {"queue": [i for i in state["queue"] if not foreign(i)],
                        "pending_role_tasks": [a for a in pending if (a["actor"], a["key"], a.get("batch_id")) != (req["actor"], req["key"], batch_id)]}
            timed_out = bool(submission.get("timed_out"))
            principal = str(submission.get("principal") or "operator")
            with self.telemetry.start_span("org.role_task", {
                "org.name": self.ir.get("name"),
                "org.correlation_id": req["correlation_id"],
                "org.actor": req["actor"],
                "org.role": req["role"],
                "org.task": req["task"],
                "org.bound_hash": req["bound_hash"],
                "org.timed_out": timed_out,
                "org.principal": principal,
            }):
                pass
            queue = list(state["queue"])
            actor_decl = self.kernel.actors.get(req["actor"])
            if timed_out:
                self._record_flight(req["correlation_id"], f"Role:{req['role']}", "ROLE_TASK_EXPIRED",
                                    f"task={req['task']} reason={submission.get('reason', 'expired')}")
                to_type = role_task_timeout_msg_type(req["task"])
                if actor_decl and any(h.get("handlerKind") == "role_task_timeout" and h.get("msgType") == to_type for h in actor_decl.get("handlers") or []):
                    tp = materialize_timeout_payload(actor_decl, req["key"], req["role"], req["task"], req["bound_hash"])
                    queue.insert(0, {
                        "envelope_id": f"rtto_{req['task_id']}",
                        "correlation_id": req["correlation_id"],
                        "sender": ROLE_TASK_TIMEOUT_SENDER,
                        "target": req["actor"],
                        "msg_type": to_type,
                        "payload": tp,
                    })
            else:
                raw_resp = submission.get("response") if isinstance(submission.get("response"), dict) else {}
                tdecl = self.kernel.role_tasks.get(req["task"])
                validated = dict(raw_resp)
                if tdecl is not None:
                    vok, coerced, verr = validate_role_task_response(self.ir, tdecl, raw_resp)
                    if not vok:
                        raise ValueError(f"Invalid response for task '{req['task']}': {verr}")
                    validated = coerced
                self._record_flight(req["correlation_id"], f"Role:{req['role']}", "ROLE_TASK_RESPONDED",
                                    f"task={req['task']} by={principal}")
                payload = materialize_response_payload(actor_decl, req["key"], req["role"], principal, req["bound_hash"], validated)
                env_out = deepcopy(req["response_envelope"])
                env_out["sender"] = req["role"]
                env_out["msg_type"] = req["task"]
                env_out["payload"] = payload
                queue.insert(0, env_out)
            return {"queue": queue, "pending_role_tasks": pending}

        def route(state: dict[str, Any]) -> str:
            if state.get("pending_role_tasks"):
                return "role_task"
            if state.get("queue"):
                return "dispatch"
            return "done"

        gb = StateGraph(_OuterOrgState)
        gb.add_node("dispatch", dispatch_node)
        gb.add_node("role_task", role_task_node)
        gb.add_conditional_edges(START, route, {"role_task": "role_task", "dispatch": "dispatch", "done": END})
        gb.add_conditional_edges("dispatch", route, {"role_task": "role_task", "dispatch": "dispatch", "done": END})
        gb.add_edge("role_task", "dispatch")
        return gb.compile(checkpointer=self._checkpointer)

    def pending_role_task_requests(self, correlation_id: str) -> list[dict[str, Any]]:
        """Role task requests currently parked on `interrupt()` gates for `correlation_id`."""
        return [i.value for _, snap in self._parked_gates(correlation_id) for i in snap.interrupts]

    def resume_role_task(
        self,
        correlation_id: str,
        response: dict[str, Any],
        match: dict[str, Any] | None = None,
    ) -> dict[str, Any]:
        """Resume a parked native LangGraph `interrupt()` role task for `correlation_id`."""
        for thread_id, snap in self._parked_gates(correlation_id):
            req = snap.interrupts[0].value
            if match and any(req.get(k) != v for k, v in match.items()):
                continue
            return self._invoke_outer(correlation_id, thread_id, Command(resume=response))
        raise RoleTaskNotFoundError(f"No pending role task for correlation '{correlation_id}'.")

    def submit_external(
        self,
        correlation_id: str,
        external_sender: str,
        target: str,
        msg_type: str,
        payload: dict[str, Any],
        envelope_id: str | None = None,
        receiver_commit_only: bool = False,
        ingress_root: bool = False,
        hop_count: int = 0,
    ) -> dict[str, Any]:
        """`ingress_root` marks the root of a public ingress request so `[ingress] max_waiters_per_key` applies to it."""
        self._record_flight(correlation_id, f"World:{external_sender}", "EXTERNAL_IN", f"{msg_type} -> {target}")
        env_id = envelope_id or f"ext_{correlation_id}_{uuid.uuid4().hex[:8]}"
        if receiver_commit_only:
            thread_id = f"{correlation_id}:{env_id}:{uuid.uuid4().hex[:6]}"
        else:
            thread_id = self._select_thread(correlation_id, f"env:{env_id}")
        root = {
            "envelope_id": env_id,
            "sender": external_sender,
            "target": target,
            "msg_type": msg_type,
            "payload": payload,
            "root_envelope_id": env_id,
        }
        if ingress_root:
            root["__ingress_root"] = True
        if hop_count > 0:
            root["__hop_count"] = hop_count
        return self._invoke_outer(correlation_id, thread_id, {
            "correlation_id": correlation_id,
            "queue": [root],
            "pending_role_tasks": [],
            "receiver_commit_only": receiver_commit_only,
        })

    def _invoke_with_handoff(self, correlation_id: str, thread_id: str, graph_input: Any, ctx: _HandoffContext) -> dict[str, Any]:
        with self._handoffs_guard:
            self._handoffs[thread_id] = ctx
        try:
            return self._invoke_outer(correlation_id, thread_id, graph_input)
        finally:
            with self._handoffs_guard:
                self._handoffs.pop(thread_id, None)

    def submit_external_with_handoff(self, envelope: OrgEnvelope, await_forwarded_cascade: bool = False,
                                     inbox_root_id: str | None = None, hop_count: int = 0) -> IngressHandoff:
        """Runs `envelope` up to its durable receiver point and returns there (.NET `SubmitExternalWithHandoffAsync`): a
        stateful actor's commit (or a terminal duplicate/guard/stash outcome) with its outbox batch in `pending`; for
        agents and stateless actors, the end of the local drain. Deliver `pending` with `deliver_pending`; the batches
        are already durable, so the stale-batch reaper also finishes them after a crash. Raises `OrgAclDeniedError`,
        `OrgContractViolationError` or `PermissionError` for non-retryable route, contract, `ensures`, and budget failures.

        A root forwarded to a cluster owner returns once the owner committed (`cascade_on_owner`; the owner drains its
        cascade); `await_forwarded_cascade` instead makes every forwarded hop answer after the owner's whole cascade.
        External outputs are attributed to `inbox_root_id` (a forwarded hop's inbox entry), by default this envelope.
        `incomplete` is set when part of the cascade is known to be left to another deliverer: a skipped batch, or a
        redelivered root whose first delivery still has batches pending."""
        env = envelope
        actor = self.kernel.actors.get(env.target)
        commit_only = actor is not None and not actor.get("isStateless")
        default = (InboxOutcome.COMMITTED if commit_only
                   else InboxOutcome.STATELESS_COMPLETED if actor is not None else InboxOutcome.AGENT_COMPLETED)
        self._record_flight(env.correlation_id, f"World:{env.sender}", "EXTERNAL_IN", f"{env.msg_type} -> {env.target}")
        ctx = _HandoffContext(env.envelope_id, await_forwarded_cascade, inbox_root_id=inbox_root_id or env.root_envelope_id or env.envelope_id)
        thread_id = f"{env.correlation_id}:{env.envelope_id}:{uuid.uuid4().hex[:6]}"
        root = {"envelope_id": env.envelope_id, "sender": env.sender, "target": env.target, "msg_type": env.msg_type,
                "payload": dict(env.payload), "root_envelope_id": ctx.inbox_root_id}
        if hop_count > 0:
            root["__hop_count"] = hop_count
        result = self._invoke_with_handoff(env.correlation_id, thread_id, {
            "correlation_id": env.correlation_id,
            "queue": [root],
            "pending_role_tasks": [],
            "receiver_commit_only": commit_only,
        }, ctx)
        outcome = ctx.outcome or default
        # A redelivered root is ignored here, but the delivery that committed it may still own undelivered batches.
        incomplete = ctx.skipped or (outcome == InboxOutcome.DUPLICATE_IGNORED and not ctx.cascade_on_owner
                                     and self._has_pending_batches(env))
        return IngressHandoff(outcome, list(ctx.pending), ctx.executed_pod or "", ctx.cascade_on_owner,
                              [result] if "__interrupt__" in result else [], ctx.inbox_root_id, incomplete)

    def _has_pending_batches(self, env: OrgEnvelope) -> bool:
        actor = self.kernel.actors.get(env.target)
        if actor is None or actor.get("isStateless"):
            return False
        stored = self.actor_store.load_one(env.target, actor_instance_key(actor, env.payload))
        return stored is not None and bool(stored.pending_batches)

    def deliver_pending(self, handoff: IngressHandoff, await_forwarded_cascade: bool = False) -> list[dict[str, Any]]:
        """Delivers the batches a handoff left pending, in order, under the usual batch leases (a batch another
        deliverer holds is skipped and sets `handoff.incomplete`, so the cascade cannot be claimed finished).
        `await_forwarded_cascade` makes hops forwarded to other pods drain there first. Returns the outer-graph results;
        one parked on an approval `interrupt()` carries `__interrupt__`."""
        results = []
        for actor_name, key, batch in handoff.pending:
            corr = batch["correlation_id"]
            thread_id = f"{corr}#batch:{batch['batch_id']}:{uuid.uuid4().hex[:6]}"
            graph_input = {
                "correlation_id": corr,
                "queue": [{"__deliver_batch": True, "actor": actor_name, "key": key, "batch": batch}],
                "pending_role_tasks": [],
                "receiver_commit_only": False,
            }
            ctx = _HandoffContext("", await_forwarded_cascade, inbox_root_id=handoff.root_envelope_id)
            results.append(self.internal_delivery.run_in_internal_pool(
                lambda: self._invoke_with_handoff(corr, thread_id, graph_input, ctx)
            ))
            if ctx.skipped:
                handoff.incomplete = True
        return results

    def report_forwarded_outcome(self, envelope_id: str, outcome: str | None, executed_pod: str | None) -> None:
        """Lets a cluster forwarder report the owner's outcome (`X-AutoOrg-Outcome`) and executing pod for a handoff root."""
        with self._handoffs_guard:
            contexts = [c for c in self._handoffs.values() if c.root_envelope_id and c.root_envelope_id == envelope_id]
        for ctx in contexts:
            ctx.report(outcome)
            if executed_pod and ctx.executed_pod is None:
                ctx.executed_pod = executed_pod

    def record_ingress_event(self, correlation_id: str, kind: str, detail: str) -> None:
        """Records an `INGRESS_*` flight event for the durable inbox."""
        self._record_flight(correlation_id, "Ingress", kind, detail)

    def deliver_forwarded(self, envelope: dict[str, Any], inbox: Any = None) -> str | None:
        """Owner side of a cluster forward (the .NET `/internal/deliver` contract) for the `route_or_forward` body fields.
        `await_cascade` answers after this hop's whole cascade; `receiver_commit_only` runs the owner turn to completion
        independent of the forwarder's HTTP timeout (so retries dedup via `processed_envelope_ids`), answers at the commit,
        and delivers the committed batch right away, completing a forwarded `inbox_root` in the shared `inbox` once its
        cascade drained. Returns the outcome to send as `X-AutoOrg-Outcome` (None for an ordinary delivery)."""
        root_id = envelope.get("root_envelope_id") or envelope.get("inbox_root_envelope_id") or None
        env = OrgEnvelope(envelope["envelope_id"], envelope["correlation_id"], envelope["sender"], envelope["target"],
                          envelope["msg_type"], dict(envelope.get("payload") or {}), root_id)
        ingress_root = bool(envelope.get("ingress_root"))
        hop_count = max(0, int(envelope.get("hop_count") or envelope.get("hopCount") or 0))
        if envelope.get("await_cascade") and not ingress_root:
            handoff = self.submit_external_with_handoff(
                env, await_forwarded_cascade=True, inbox_root_id=root_id, hop_count=hop_count,
            )
            self.deliver_pending(handoff, await_forwarded_cascade=True)
            return handoff.outcome
        if envelope.get("receiver_commit_only") and not ingress_root:
            handoff = self.submit_external_with_handoff(
                env, inbox_root_id=root_id, hop_count=hop_count,
            )
            inbox_root = bool(envelope.get("inbox_root"))
            # A duplicate's cascade belongs to the delivery that committed it.
            complete = inbox_root and inbox is not None and handoff.outcome != InboxOutcome.DUPLICATE_IGNORED
            if handoff.pending or complete:
                def cascade() -> None:
                    try:
                        with self._owner_cascade:
                            self.deliver_pending(handoff, await_forwarded_cascade=inbox_root)
                        if complete and not handoff.incomplete:
                            inbox.complete_forwarded_root(env.envelope_id)
                    except Exception:
                        _log.warning("Deferred owner cascade for envelope %s to the stale-batch reaper", env.envelope_id, exc_info=True)
                threading.Thread(target=cascade, name="aorg-owner-cascade", daemon=True).start()
            return handoff.outcome
        self.submit_external(env.correlation_id, env.sender, env.target, env.msg_type, env.payload, env.envelope_id,
                             receiver_commit_only=bool(envelope.get("receiver_commit_only")), ingress_root=ingress_root,
                             hop_count=hop_count)
        return None

    def create_ingress_inbox(self, store: Any = None, pod_id: str | None = None, ingress: dict[str, Any] | None = None,
                             recover_outboxes: bool = False) -> Any:
        """A durable ingress inbox for this engine from `[ingress]` (or `ingress`); without `store` it follows `[actors]`.
        `recover_outboxes` is for hosts that run no stale-batch reaper of their own (see `IngressInbox`)."""
        from autoorg_core.inbox_stores import create_inbox_store
        from autoorg_core.ingress_inbox import IngressInbox
        owns = store is None
        if owns:
            store = create_inbox_store(self.bindings.get("actors"), self.base_dir, clock=self._clock)
        return IngressInbox(self, store, ingress if ingress is not None else self.bindings.get("ingress"), pod_id=pod_id,
                            clock=self._clock, owns_store=owns, recover_outboxes=recover_outboxes)

    def recover_stale_distributed_outboxes(self, min_age_seconds: float = 3.0) -> int:
        """Recover batches by their original age, including non-actor destinations and approvals."""
        return self._recover_entries(self.actor_store.load_stale_pending_outboxes(min_age_seconds), reason="reaper", catch_per_batch=True)
