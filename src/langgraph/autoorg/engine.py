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

from copy import deepcopy
from datetime import datetime, timezone
import json
import logging
from pathlib import Path
import threading
import time
import uuid
from collections import deque
from collections.abc import Iterable
from typing import Any, Callable

from autoorg_core.actor_store import ActorStateStore, create_actor_state_store
from autoorg_core.bindings import IngressBindingEntry, load_bindings, resolve_path, validate_against_bundle
from autoorg_core.budget import CorrelationBudgetTracker
from autoorg_core.bundle import OrgBundleIntegrityError, ProofPolicy, can_hot_swap, verify_bundle_integrity
from autoorg_core.file_store import FileStore, create_file_store
from autoorg_core.sandbox_manager import AgentSandboxManager
from autoorg_core.ingress_admission import IngressAdmissionController
from autoorg_core.internal_delivery import InternalDeliveryController
from autoorg_core.ingress_inbox import IngressHandoff, InboxOutcome
from autoorg_core.kernel import (
    ActorInstanceState, OrgEnvelope, PythonOrgStepKernel, REMINDER_SENDER, TIMER_SENDER, actor_instance_key,
    reminder_msg_type, timer_msg_type,
)
from autoorg_core.value_types import coerce_state_fields, validate_ingress_payload
from autoorg_core.memory_backends import MemoryAccessDeniedError, MemoryUpgrade, ScopedMemoryBroker
from autoorg_core.messaging_host import MessagingHost
from autoorg_core.schedulers import (
    ActorTimerScheduler,
    DueReminderTick,
    ReminderScheduler,
    ReminderStore,
    ScheduledTimerFire,
    create_reminder_store,
    dispatch_reminder_tick,
)
from autoorg_core.outbox_retry import (
    BatchChange, BatchFailure, BatchResult, OutboxRetryPolicy, OutboxRetryWindowError, batch_version, failed_effect, format_utc, is_failed,
)
from autoorg_core.migration import find_migration, migrate_actor_state
from autoorg_core.telemetry import JsonlReplayRecorder, OrgTelemetry, delivery_metrics
from autoorg_core.thread_store import InMemoryThreadStore, JsonDirThreadStore
from autoorg_core.tool_drivers import build_declarative_tools
from .outbox_leases import OutboxDeliveryLeases
from .checkpointer import create_checkpointer
from .agents.activation import AgentActivation
from .agents.prompt_builder import PromptBuilder
from .agents.tool import AgentToolContext, AgentToolUse
from .agents.thread_compaction import ThreadCompactor
from .agents.toolbox import AgentToolbox
from .agents.turn_runner import AgentTurnRunner
from .budget_gate import BudgetGate
from .correlation_files import CorrelationFiles
from .delivery.actor_instances import ActorInstances, BundleVersion
from .delivery.actor_turn_log import ActorTurnLog
from .delivery.actor_turn_runner import ActorTurnRunner
from .delivery.batch_delivery import TOOL_BUDGET_ERRORS, BatchDelivery
from .delivery.context import CommittedBatch, DeliveryContext, Handoff
from .delivery.envelope_router import ActorForwarder, EnvelopeRouter
from .delivery.graph import DeliveryGraph, RoleTaskHandler
from .delivery.outbox_dispatcher import OutboxDispatcher
from .delivery.pre_commit_effects import PreCommitEffects
from .model_drivers import ModelDriver, ModelDrivers, RoutingJudgeDriver
from .receiver_wait_meter import ReceiverWaitMeter


_log = logging.getLogger(__name__)


class RoleTaskNotFoundError(LookupError):
    """No parked `interrupt()` role task matches the requested correlation/response."""


_RECOVERY_CONCURRENCY = 8


def _failed_call(batch: dict[str, Any]) -> dict[str, Any] | None:
    index = failed_effect(batch)
    if (batch.get("dead") and batch.get("first_failed_at_utc") and not batch.get("never_sent")
            and index < len(batch["effects"]) and batch["effects"][index]["kind"] == "invoke_tool"):
        return batch["effects"][index]
    return None


def _describe_effect(batch: dict[str, Any]) -> str:
    """What failed, or what the batch delivers next, for people."""
    effects, index = batch["effects"], failed_effect(batch)
    if index >= len(effects):
        return "replay"
    effect = effects[index]
    match effect["kind"]:
        case "invoke_tool":
            return f"{effect['tool_name']}.{effect['op_name']}"
        case "emit":
            return f"emit {effect['envelope']['msg_type']} -> {effect['envelope']['target']}"
        case "assign_role_task":
            return f"assign {effect['task_name']} -> {effect['role_name']}"
        case "append_memory" | "curate_memory" as kind:
            return f"{kind.removesuffix('_memory')} {effect['memory_name']}"
        case kind:
            return kind


class AutoOrgLangGraphEngine:
    def __init__(
        self,
        bundle: dict[str, Any],
        bindings_path: str | Path,
        tools: dict[str, Callable[[str, dict[str, Any], dict[str, Any]], Any]] | None = None,
        role_task_handler: RoleTaskHandler | None = None,
        externs: dict[str, Callable[[dict[str, Any]], Any]] | None = None,
        on_external_output: Callable[[dict[str, Any]], None] | None = None,
        checkpointer: Any = None,
        compactor: ThreadCompactor | None = None,
        actor_store: ActorStateStore | None = None,
        on_signal: Callable[[str, str, dict[str, Any]], None] | None = None,
        reminder_store: ReminderStore | None = None,
        clock: Callable[[], float] | None = None,
        proof_policy: ProofPolicy | str = ProofPolicy.DEV_BFS,
        pin_agent_correlation_keys: bool = True,
        proof_trusted_keys: list[Any] | None = None,
        proof_min_verifier_version: str | None = None,
        file_store: FileStore | None = None,
        model_drivers: Iterable[ModelDriver] | None = None,
    ):
        verify_bundle_integrity(bundle, proof_policy, proof_trusted_keys, min_verifier_version=proof_min_verifier_version)
        self._proof_policy = proof_policy
        self._proof_trusted_keys = proof_trusted_keys
        self._proof_min_verifier_version = proof_min_verifier_version
        ir = bundle["ir"]
        bpath = Path(bindings_path).resolve()
        self.bindings = load_bindings(bpath)
        tunables = validate_against_bundle(self.bindings, bundle)
        base_dir = bpath.parent
        self.base_dir = base_dir

        self.model_drivers = (
            ModelDrivers(model_drivers) if model_drivers is not None else ModelDrivers.from_bindings(self.bindings)
        )
        self.model_drivers.validate(self.bindings, ir)

        self.memory = ScopedMemoryBroker(
            bundle,
            memory_bindings=self.bindings.memories,
            base_dir=base_dir,
            embed_factory=self.model_drivers.embed_factory,
        )

        threads = self.bindings.threads
        if threads.backend == "json_dir":
            self.threads: Any = JsonDirThreadStore(
                resolve_path(threads.path or "data/threads", base_dir), ttl_hours=threads.ttl_hours)
        elif threads.backend == "in_memory":
            self.threads = InMemoryThreadStore(ttl_hours=threads.ttl_hours)
        else:
            from autoorg_core.backends import resolve_thread_store
            resolved_th = resolve_thread_store(threads.backend, threads, base_dir, threads.ttl_hours)
            if resolved_th is not None:
                self.threads = resolved_th
            else:
                raise ValueError(
                    f"Unsupported [threads] backend '{threads.backend}'. Expected 'in_memory', 'json_dir', 'postgres', 'azure_table', 'cosmos', or a registered plugin."
                )

        telemetry = self.bindings.telemetry
        self.telemetry = OrgTelemetry(
            otlp_endpoint=telemetry.otlp_endpoint,
            service_name=telemetry.service_name or ir.get("name", "auto-org"),
        )
        self.replay_recorder: JsonlReplayRecorder | None = None
        if telemetry.replay_log_path:
            self.replay_recorder = JsonlReplayRecorder(resolve_path(telemetry.replay_log_path, base_dir))

        self._clock = clock or time.time
        self._owns_reminder_store = reminder_store is None
        self.reminders: ReminderStore = reminder_store if reminder_store is not None else create_reminder_store(
            self.bindings.actors, base_dir, clock=self._clock
        )
        self.timers = ActorTimerScheduler(self._dispatch_timer_fire, clock=self._clock)
        self.reminder_dispatcher: ReminderScheduler | None = None
        self._reminder_sched_lock = threading.Lock()

        shadow = self.bindings.shadow
        if shadow.bundle_path or shadow.tunables_file:
            from autoorg_core.shadow import ShadowEvaluationRunner
            self.shadow_runner: Any = ShadowEvaluationRunner(
                bundle, shadow, base_dir, self.telemetry,
                proof_policy=self._proof_policy, proof_trusted_keys=self._proof_trusted_keys,
                proof_min_verifier_version=self._proof_min_verifier_version,
            )
        else:
            self.shadow_runner = None

        self.actor_store: ActorStateStore = actor_store if actor_store is not None else create_actor_state_store(
            self.bindings.actors, base_dir
        )
        self._instances = ActorInstances(self.actor_store, BundleVersion.load(bundle, tunables))
        self.budget_gate = BudgetGate(self.ir, self.bindings, self._record_flight, self._record_escalation, clock)
        self.tools = build_declarative_tools(self.bindings, base_dir=base_dir)
        if tools:
            self.tools.update(tools)
        self.externs = externs or {}
        self.on_external_output = on_external_output
        self.on_signal = on_signal
        self.flight_log: list[dict[str, Any]] = []
        self.external_outputs: list[dict[str, Any]] = []
        self._escalations: dict[str, None] = {}
        self._escalation_lock = threading.Lock()
        self._receiver_waits = ReceiverWaitMeter(self.org_name)
        self._cached_outbox_stats: tuple[int, float] = (0, 0.0)
        self._outbox_stats_refreshed_at: float = 0.0
        self._outbox_stats_lock = threading.Lock()
        delivery_metrics().register_outbox_source(self)
        self.ingress_admission = IngressAdmissionController.from_binding(self.org_name, self.bindings.ingress)
        self.internal_delivery = InternalDeliveryController(self.org_name, self.bindings.delivery)
        for entry in self.actor_store.load_all():
            if entry.actor_name in self.actor_states:
                coerce_state_fields(self.kernel.actors[entry.actor_name], entry.state.fields)
                self.actor_states[entry.actor_name][entry.key] = entry.state
            for batch in entry.pending_batches:
                cursor = int(batch.get("delivered_through") or 0)
                for effect in batch["effects"][:cursor]:
                    if effect["kind"] == "invoke_tool":
                        self.budgets.restore_tool_charge(batch["correlation_id"], effect["tool_name"], effect["idempotency_key"])
        # When failed outbox batches are tried again and when they are parked as dead. From `[delivery] failure_*`.
        self.outbox_retry = OutboxRetryPolicy.from_binding(self.bindings.delivery)
        self._leases = OutboxDeliveryLeases(
            self.actor_store, self.internal_delivery, self.org_name,
            is_stateless=lambda name: bool(self.kernel.actors.get(name, {}).get("isStateless")),
            record_flight=self._record_flight, retry=lambda *batch: self._deliveries.retry(*batch), now=self._utc_now,
        )
        self._recovery_slots = threading.BoundedSemaphore(_RECOVERY_CONCURRENCY)
        self._recovery_wait_seconds = 10.0
        self._owner_cascade = threading.BoundedSemaphore(self.bindings.ingress.cascade_concurrency)

        self.files: FileStore = file_store or create_file_store(self.bindings.files, base_dir)
        self.file_scope: str = str(self.bundle.get("orgName") or self.ir.get("name") or "default")
        self._correlation_files = CorrelationFiles(self.files, self.file_scope, require_known_files=pin_agent_correlation_keys)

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

        def _resolve_turn_lock_agent(agent_name: str) -> str:
            # Read the current bundle: after an upgrade, this replica has to name the lock like one that just started.
            binding = self._instances.current.agents.get(agent_name)
            if binding is not None and not str(binding.agent.get("threadByField") or "").strip():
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
        self._agent_toolbox = AgentToolbox(
            self.tools, self.memory, self._correlation_files, self.budget_gate, self._record_flight,
            pin_correlation_keys=pin_agent_correlation_keys,
        )
        agent_turns = AgentTurnRunner(
            org_name=self.org_name,
            bindings=self.bindings,
            drivers=self.model_drivers,
            thread_store=self.threads,
            sandboxes=self.sandboxes,
            toolbox=self._agent_toolbox,
            prompts=PromptBuilder(
                self.memory, self._correlation_files, skill_bindings=self.bindings.skills, base_dir=base_dir),
            budget=self.budget_gate,
            waits=self._receiver_waits,
            telemetry=self.telemetry,
            record_flight=self._record_flight,
            record_escalation=self._record_escalation,
            thread_compactor=compactor,
        )

        self._pre_commit = PreCommitEffects(
            bindings=self.bindings,
            judges=RoutingJudgeDriver(self.bindings, self.model_drivers),
            tools=self.tools,
            externs=self.externs,
            budget=self.budget_gate,
            files=self._correlation_files,
            telemetry=self.telemetry,
            record_flight=self._record_flight,
        )
        self._actor_turns = ActorTurnRunner(
            instances=self._instances,
            store=self.actor_store,
            effects=self._pre_commit,
            flow=self.internal_delivery,
            admission=self.ingress_admission,
            waits=self._receiver_waits,
            files=self._correlation_files,
            telemetry=self.telemetry,
            log=ActorTurnLog(self._record_flight, self._emit_signal),
            recorder=self.replay_recorder,
            shadow=self.shadow_runner,
        )
        dispatcher = OutboxDispatcher(
            instances=self._instances,
            tools=self.tools,
            memory=self.memory,
            budget=self.budget_gate,
            timers=self.timers,
            reminders=self.reminders,
            wake_reminders=self._wake_reminders,
            flow=self.internal_delivery,
            telemetry=self.telemetry,
            record_flight=self._record_flight,
            record_escalation=self._record_escalation,
        )
        self._batches = batches = BatchDelivery(
            instances=self._instances,
            store=self.actor_store,
            leases=self._leases,
            dispatcher=dispatcher,
            flow=self.internal_delivery,
            retry_policy=lambda: self.outbox_retry,
            now=self._utc_now,
            retry=lambda *batch: self._deliveries.retry(*batch),
            record_flight=self._record_flight,
            record_escalation=self._record_escalation,
        )
        self._router = EnvelopeRouter(
            instances=self._instances,
            actor_turns=self._actor_turns,
            agent_turns=agent_turns,
            batches=batches,
            flow=self.internal_delivery,
            admission=self.ingress_admission,
            files=self._correlation_files,
            telemetry=self.telemetry,
            record_flight=self._record_flight,
            deliver_output=self._deliver_output,
        )
        if checkpointer is not None:
            self._close_checkpointer: Callable[[], None] = lambda: None
        else:
            checkpointer, self._close_checkpointer = create_checkpointer(self.bindings.checkpointer, base_dir)
        self._deliveries = DeliveryGraph(
            instances=self._instances,
            store=self.actor_store,
            leases=self._leases,
            dispatcher=dispatcher,
            batches=batches,
            router=self._router,
            record_flight=self._record_flight,
            role_task_handler=role_task_handler,
            checkpointer=checkpointer,
        )
        self._closing = False
        self._closed = False
        self._close_lock = threading.Lock()
        self.messaging = MessagingHost(self) if self.bindings.messaging.connections else None
        if self.messaging is not None:
            try:
                self.messaging.start()
            except BaseException:
                self.close()
                raise
        if any(
            h.get("handlerKind") == "reminder"
            for a in self.ir.get("actors", [])
            for h in a.get("handlers", [])
        ):
            self.start_reminder_scheduler()

    def start_reminder_scheduler(self) -> None:
        with self._reminder_sched_lock:
            if self._closing:
                return
            if self.reminder_dispatcher is None:
                self.reminder_dispatcher = ReminderScheduler(
                    self.reminders, self._dispatch_reminder_tick, clock=self._clock
                )

    def _wake_reminders(self) -> None:
        self.start_reminder_scheduler()
        if self.reminder_dispatcher is not None:
            self.reminder_dispatcher.signal_wakeup()

    def _ensure_open(self) -> None:
        if self._closed:
            raise RuntimeError("The AutoOrgLangGraphEngine is closed.")

    def close(self) -> None:
        with self._close_lock:
            if self._closing:
                return
            self._closing = True
        # Keep turn dependencies available while the scheduler drains in-flight work.
        with self._reminder_sched_lock:
            disp = self.reminder_dispatcher
            self.reminder_dispatcher = None
        if disp is not None:
            disp.close()
        self._closed = True
        if self.messaging is not None:
            try:
                self.messaging.close()
            except Exception:
                _log.error("Closing messaging providers failed.")
        self.internal_delivery.close()
        self._leases.close()
        self.timers.close()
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
        self.model_drivers.close()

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
        role_task_handler: RoleTaskHandler | None = None,
        externs: dict[str, Callable[[dict[str, Any]], Any]] | None = None,
        on_external_output: Callable[[dict[str, Any]], None] | None = None,
        checkpointer: Any = None,
        compactor: ThreadCompactor | None = None,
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

    def hot_swap_bundle(self, next_bundle: dict[str, Any]) -> None:
        self.upgrade_bundle(next_bundle, policy="migrate_in_place")

    def upgrade_bundle(
        self,
        next_bundle: dict[str, Any],
        policy: str = "migrate_in_place",
    ) -> int:
        """
        Zero-downtime law_sha256 upgrade matching `.NET` `OrgFabricEngine.UpgradeBundleAsync`:
        supports `policy="migrate_in_place"` (declarative `migrate` actor state transformation + persistence)
        and `policy="drain_in_flight"` (pins existing active instances onto the prior kernel while routing new keys to `next_bundle`).
        `next_bundle` must meet the proof policy the engine was created with.
        """
        with self._instances.pause_turns():
            ok, reason = can_hot_swap(
                self.bundle, next_bundle, self._proof_policy, self._proof_trusted_keys,
                min_verifier_version=self._proof_min_verifier_version,
            )
            if not ok:
                raise OrgBundleIntegrityError(f"Hot-swap refused: {reason}")
            # Everything that can refuse the bundle comes first, so a failure leaves the current one fully active.
            if policy not in ("migrate_in_place", "drain_in_flight"):
                raise ValueError(f"Unknown upgrade policy '{policy}'. Expected 'migrate_in_place' or 'drain_in_flight'.")
            upgraded = BundleVersion.load(next_bundle, validate_against_bundle(self.bindings, next_bundle, running=self.bundle))
            if self.messaging is not None:
                self.messaging.validate_emitters(upgraded.ir)
            with self.memory.prepare_upgrade(next_bundle) as memory:
                affected = self._upgrade_to(upgraded, policy, memory)

        # A signal handler can synchronously submit a turn. Reopen admission before notifying it.
        self._record_flight(
            "system",
            "OrgFabric",
            "BUNDLE_HOT_SWAPPED",
            f"policy={policy} affected={affected} law_sha256={next_bundle['lawSha256'][:12]} "
            f"(contract_sha256 preserved={next_bundle['contractSha256'][:12]})",
        )
        return affected

    def _upgrade_to(self, upgraded: BundleVersion, policy: str, memory: MemoryUpgrade) -> int:
        previous, next_bundle = self._instances.current, upgraded.bundle
        affected = 0
        if policy == "drain_in_flight":
            affected = sum(self._instances.pin(aname, akey, previous)
                           for aname, by_key in self.actor_states.items() for akey in list(by_key))
        else:
            if getattr(self.actor_store, "is_distributed", False):
                for entry in self.actor_store.load_all():
                    if entry.actor_name in self.actor_states:
                        self.actor_states[entry.actor_name].setdefault(entry.key, entry.state)
            for aname, by_key in self.actor_states.items():
                next_decl = upgraded.actors.get(aname)
                if next_decl is None:
                    continue
                for akey in list(by_key.keys()):
                    source = self._instances.version_of(aname, akey)
                    mig = find_migration(next_bundle, source.version)
                    with self.internal_delivery.get_key_lock(f"{aname}:{akey}").acquire_unbounded(is_retry=True), self.actor_store.acquire_distributed_lock(aname, akey):
                        fresh = self.actor_store.load_one(aname, akey)
                        if fresh is not None:
                            stored = fresh.state.actor_version
                            if stored == upgraded.version:
                                coerce_state_fields(next_decl, fresh.state.fields)
                                by_key[akey] = fresh.state
                                continue
                            if stored is not None and stored != source.version:
                                raise RuntimeError(f"Cannot migrate {aname} from {source.version}: persisted version is {stored}")
                            if aname in source.actors:
                                coerce_state_fields(source.actors[aname], fresh.state.fields)
                        migrated = migrate_actor_state(next_decl, fresh.state if fresh else by_key[akey], mig)
                        if getattr(self.actor_store, "is_distributed", False):
                            migrated.actor_version = upgraded.version
                        self.actor_store.save_state(aname, akey, migrated)
                        by_key[akey] = migrated
                        affected += 1
            self._instances.clear_pins()

        # Memory goes first: a turn that starts under the new bundle must never meet the old grants.
        memory.activate()
        self._instances.activate(upgraded)
        self.budget_gate.update_rules(self.ir)
        return affected

    @property
    def bundle(self) -> dict[str, Any]:
        return self._instances.current.bundle

    @property
    def ir(self) -> dict[str, Any]:
        return self._instances.current.ir

    @property
    def kernel(self) -> PythonOrgStepKernel:
        return self._instances.current.kernel

    @property
    def tunable_overrides(self) -> dict[str, float]:
        return self._instances.current.tunables

    @property
    def org_name(self) -> str:
        return self._instances.current.org_name

    @property
    def actor_states(self) -> dict[str, dict[str, ActorInstanceState]]:
        """Actor name to key to last committed state."""
        return self._instances.states

    @property
    def judge_driver(self) -> Any:
        """Evaluates judges for actor turns. Replace it to stub judges in a test."""
        return self._pre_commit.judges

    @judge_driver.setter
    def judge_driver(self, value: Any) -> None:
        self._pre_commit.judges = value

    @property
    def agent_runner(self) -> Any:
        """Runs agent turns. Replace it to stub agents in a test."""
        return self._router.agent_turns

    @agent_runner.setter
    def agent_runner(self, value: Any) -> None:
        self._router.agent_turns = value

    @property
    def role_task_handler(self) -> RoleTaskHandler | None:
        """Answers role tasks right away. Without one, each task parks its correlation until `resume_role_task`."""
        return self._deliveries.role_task_handler

    @role_task_handler.setter
    def role_task_handler(self, value: RoleTaskHandler | None) -> None:
        self._deliveries.role_task_handler = value

    @property
    def cluster_actor_forwarder(self) -> ActorForwarder | None:
        """Offers a stateful actor's message to its owner pod and returns whether that pod took it."""
        return self._router.forwarder

    @cluster_actor_forwarder.setter
    def cluster_actor_forwarder(self, value: ActorForwarder | None) -> None:
        self._router.forwarder = value

    @property
    def on_actor_turn_executed(self) -> Callable[[str, str, str, str, str], None] | None:
        """Called with (correlation, actor, key, message type, outcome) after each actor turn."""
        return self._actor_turns.on_executed

    @on_actor_turn_executed.setter
    def on_actor_turn_executed(self, value: Callable[[str, str, str, str, str], None] | None) -> None:
        self._actor_turns.on_executed = value

    @property
    def on_actor_committed(self) -> Callable[[OrgEnvelope, str, ActorInstanceState, dict[str, Any] | None], None] | None:
        """Observe a successful local state write and its new batch under the turn lock. Do not mutate or reenter."""
        return self._actor_turns.on_committed

    @on_actor_committed.setter
    def on_actor_committed(self, value: Callable[[OrgEnvelope, str, ActorInstanceState, dict[str, Any] | None], None] | None) -> None:
        self._actor_turns.on_committed = value

    @property
    def outbox_lease_owner(self) -> str:
        return self._leases.owner

    @outbox_lease_owner.setter
    def outbox_lease_owner(self, value: str) -> None:
        self._leases.owner = value

    @property
    def outbox_lease_sec(self) -> float:
        return self._leases.duration

    @outbox_lease_sec.setter
    def outbox_lease_sec(self, value: float) -> None:
        self._leases.duration = value

    @property
    def budgets(self) -> CorrelationBudgetTracker:
        return self.budget_gate.tracker

    @property
    def delivery_waiters(self) -> int:
        return self._receiver_waits.waiting

    def get_agent_capability_tool_names(self, agent_name: str) -> list[str]:
        """The tools an agent is offered, without the `sandbox_*` tools it gets once a turn binds its sandbox."""
        activation = AgentActivation(self._instances.current.agents[agent_name], "inspect", None, "inspect", "inspect", {})
        return [tool.name for tool in self._agent_toolbox.build(AgentToolContext(activation, AgentToolUse()))]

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

    def try_finalize_tool_history(self, correlation_id: str) -> bool:
        """Release this engine's replay keys for a permanently retired correlation.

        Before calling, the host must permanently fence ingress, retries and reuse of
        the ID across replicas and restarts, and join all in-flight work, including
        stateless calls. This store scan cannot prevent concurrent commits. Pending
        batches, including dead letters that could be requeued, block finalization.
        """
        for entry in self.actor_store.load_all():
            if any(batch["correlation_id"] == correlation_id for batch in entry.pending_batches):
                return False
        return self.budgets.try_finalize_tool_history(correlation_id)

    def recover_pending_outboxes(self) -> int:
        """Replay materialized batches at least once, without holding source turn locks."""
        self._ensure_open()
        return self._recover_entries(self.actor_store.load_all(), reason="startup")

    def _utc_now(self) -> datetime:
        return datetime.fromtimestamp(self._clock(), timezone.utc)

    def list_dead_outbox_batches(self) -> list[dict[str, Any]]:
        """Batches that need a person."""
        return self._list_failed(dead=True)

    def list_retrying_outbox_batches(self) -> list[dict[str, Any]]:
        """Batches that failed and will be tried again without anyone's help."""
        return self._list_failed(dead=False)

    def _list_failed(self, dead: bool) -> list[dict[str, Any]]:
        now = self._utc_now()
        return [{
            "actorName": entry.actor_name,
            "key": entry.key,
            "batchId": batch["batch_id"],
            "version": batch_version(batch),
            "inputEnvelopeId": batch["input_envelope_id"],
            "correlationId": batch["correlation_id"],
            "createdAtUtc": batch["created_at_utc"],
            "effect": _describe_effect(batch),
            "canConfirmCall": _failed_call(batch) is not None,
            "attempts": batch.get("attempts", 0),
            "lastError": batch.get("last_error"),
            "firstFailedAtUtc": batch.get("first_failed_at_utc"),
            "nextAttemptAtUtc": batch.get("next_attempt_at_utc"),
            "givesUpAtUtc": None if dead else format_utc(self.outbox_retry.window_end(batch, now)),
            "needsConfirmation": self._needs_confirmation(batch),
            "effectCount": len(batch["effects"]),
            "replayCount": len(batch["replay_envelopes"]),
        } for entry in self.actor_store.load_all() for batch in entry.pending_batches if is_failed(batch, dead)]

    def _needs_confirmation(self, batch: dict[str, Any]) -> bool:
        return self.outbox_retry.is_window_over(batch, self._utc_now()) and self._batches.may_repeat_tool_call(batch)

    def requeue_dead_outbox_batch(self, batch_id: str, confirmed: bool = False, version: str | None = None) -> BatchResult:
        """Delivers a dead batch again, at the next recovery. `confirmed` means that someone checked that repeating its tool call
        is safe. The retry window starts again then. With `version`, only while the batch still has that `batch_version`."""
        return self._requeue(batch_id, dead=True, confirmed=confirmed, version=version)

    def retry_outbox_batch_now(self, batch_id: str, version: str | None = None) -> BatchResult:
        """Tries a retrying batch at the next recovery instead of at its next attempt."""
        return self._requeue(batch_id, dead=False, confirmed=False, version=version)

    def _requeue(self, batch_id: str, dead: bool, confirmed: bool, version: str | None) -> BatchResult:
        def change(actor: str, key: str, batch: dict[str, Any], owner: str) -> BatchChange:
            if not confirmed and self._needs_confirmation(batch):
                return BatchChange.NEEDS_CONFIRMATION
            if not self.actor_store.requeue_batch(actor, key, batch_id, owner, dead=dead, restart_window=confirmed):
                return BatchChange.DELIVERING
            self._record_flight(batch["correlation_id"], f"{actor}[{key}]", "OUTBOX_BATCH_REQUEUED",
                                f"batch={batch_id}{' confirmed=true' if confirmed else ''}")
            return BatchChange.DONE

        return self._change_failed(batch_id, dead, version, change)

    def stop_retrying_outbox_batch(self, batch_id: str, version: str | None = None) -> BatchResult:
        """Stops retrying a batch and parks it as dead, so it can be requeued or discarded."""
        def change(actor: str, key: str, batch: dict[str, Any], owner: str) -> BatchChange:
            stopped = self.actor_store.record_batch_failure(actor, key, batch_id, BatchFailure(
                f"Stopped by an operator. Last error: {batch.get('last_error')}", self._utc_now(), None, not_sent=True), owner=owner)
            if stopped is None:
                return BatchChange.DELIVERING
            self._batches.record_stopped(actor, key, stopped)
            return BatchChange.DONE

        return self._change_failed(batch_id, False, version, change)

    def _change_failed(
        self, batch_id: str, dead: bool, version: str | None, change: Callable[[str, str, dict[str, Any], str], BatchChange],
    ) -> BatchResult:
        """Runs `change` on a failed batch under a lease, so no attempt runs meanwhile and the batch it gets is current."""
        found = self._find_batch(batch_id)
        if found is None:
            return BatchResult(BatchChange.NOT_FOUND)
        actor, key, batch = found
        if not is_failed(batch, dead):
            return BatchResult(BatchChange.WRONG_STATUS, actor, key)

        def under_lease(current: dict[str, Any] | None, owner: str) -> BatchChange:
            if current is None:
                return BatchChange.NOT_FOUND
            if not is_failed(current, dead):
                return BatchChange.WRONG_STATUS
            if version is not None and version != batch_version(current):
                return BatchChange.CHANGED
            return change(actor, key, current, owner)

        return BatchResult(self._leases.change_for_operator(actor, key, batch_id, under_lease), actor, key)

    def _find_batch(self, batch_id: str) -> tuple[str, str, dict[str, Any]] | None:
        return next(((entry.actor_name, entry.key, batch) for entry in self.actor_store.load_all()
                     for batch in entry.pending_batches if batch["batch_id"] == batch_id), None)

    def confirm_dead_outbox_call(
        self, batch_id: str, version: str | None = None, decided_by: str = "operator",
    ) -> BatchResult:
        """The service verified success. Skip this call and resume the remaining work at recovery."""
        def change(actor: str, key: str, batch: dict[str, Any], owner: str) -> BatchChange:
            call = _failed_call(batch)
            if call is None:
                return BatchChange.NO_FAILED_CALL
            if not self.actor_store.requeue_batch(actor, key, batch_id, owner, dead=True, restart_window=False,
                                                  delivered_through=failed_effect(batch) + 1):
                return BatchChange.DELIVERING
            self._record_flight(batch["correlation_id"], f"{actor}[{key}]", "OUTBOX_CALL_CONFIRMED",
                                f"batch={batch_id} by={decided_by} call={_describe_effect(batch)} "
                                f"idem={call['idempotency_key']} effect={call['effect_id']}")
            return BatchChange.DONE

        return self._change_failed(batch_id, True, version, change)

    def discard_dead_outbox_batch(
        self, batch_id: str, version: str | None = None, decided_by: str = "operator",
    ) -> BatchResult:
        """Discard the failed effect and all remaining work under the operator lease."""
        def change(actor: str, key: str, batch: dict[str, Any], owner: str) -> BatchChange:
            if not self.actor_store.acknowledge(actor, key, batch_id, owner=owner):
                return BatchChange.DELIVERING
            index = failed_effect(batch)
            dropped = [e["effect_id"] for e in batch["effects"][index:]]
            dropped.extend(e["envelope_id"] for e in batch["replay_envelopes"][max(0, index - len(batch["effects"])):])
            self._record_flight(batch["correlation_id"], f"{actor}[{key}]", "OUTBOX_BATCH_DISCARDED",
                                f"batch={batch_id} by={decided_by} effect={_describe_effect(batch)} dropped={','.join(dropped)}")
            return BatchChange.DONE

        return self._change_failed(batch_id, True, version, change)

    def _recover_entries(self, entries: list[Any], reason: str = "reaper", catch_per_batch: bool = False) -> int:
        recovered = 0
        for entry in entries:
            for batch in entry.pending_batches:
                if batch.get("dead"):
                    continue
                try:
                    if not self._deliveries.recover(CommittedBatch(entry.actor_name, entry.key, batch)):
                        continue
                    current = self.actor_store.load_one(entry.actor_name, entry.key)
                    if current is not None and not any(b["batch_id"] == batch["batch_id"] for b in current.pending_batches):
                        delivery_metrics().add_outbox_recovered(self.org_name, reason)
                        recovered += len(batch["effects"]) + len(batch["replay_envelopes"])
                except Exception as exc:
                    if not catch_per_batch and not isinstance(
                            exc, (*TOOL_BUDGET_ERRORS, MemoryAccessDeniedError, OutboxRetryWindowError)):
                        raise
        return recovered

    def _dispatch_timer_fire(self, fire: ScheduledTimerFire) -> None:
        actor = self.kernel.actors.get(fire.actor_name)
        key_field = actor["keyBy"]["name"] if (actor and actor.get("keyBy")) else None
        payload = {key_field: fire.key} if key_field else {}
        env_id = f"tmr_{fire.actor_name}_{fire.key}_{fire.timer_name}_{fire.schedule_id}_{fire.tick_seq}"
        self.submit_external(fire.correlation_id, TIMER_SENDER, fire.actor_name, timer_msg_type(fire.timer_name), payload, env_id)

    def _dispatch_reminder_tick(self, tick: DueReminderTick) -> None:
        actor = self.kernel.actors.get(tick.actor_name)
        key_field = actor["keyBy"]["name"] if (actor and actor.get("keyBy")) else None
        payload = {key_field: tick.key} if key_field else {}
        sched_tag = f"{tick.schedule_id}_" if tick.schedule_id else ""
        env_id = f"rem_{tick.actor_name}_{tick.key}_{tick.reminder_name}_{sched_tag}{tick.tick_seq}"
        self.submit_external(tick.correlation_id, REMINDER_SENDER, tick.actor_name, reminder_msg_type(tick.reminder_name), payload, env_id)

    def poll_due_reminders(self) -> int:
        due = self.reminders.claim_due()
        for tick in due:
            dispatch_reminder_tick(self.reminders, self._dispatch_reminder_tick, tick)
        return len(due)

    def _emit_signal(self, sig_type: str, corr_id: str, data: dict[str, Any]) -> None:
        if self.on_signal is not None:
            try:
                self.on_signal(sig_type, corr_id, data)
            except Exception:
                pass

    @property
    def escalations(self) -> list[str]:
        """Distinct escalation strings in first-seen order. The flight log retains every occurrence."""
        with self._escalation_lock:
            return list(self._escalations)

    def _record_escalation(self, escalation: str) -> None:
        with self._escalation_lock:
            self._escalations[escalation] = None

    def _record_flight(
        self, corr_id: str, principal: str, kind: str, detail: str,
        *, latency_ms: int = 0, input_tokens: int = 0, output_tokens: int = 0, cost_usd: float | None = None,
    ) -> None:
        ev = {
            "eventId": uuid.uuid4().hex,
            "timestamp": datetime.now(timezone.utc).isoformat(),
            "correlationId": corr_id,
            "principal": principal,
            "eventKind": kind,
            "detail": detail,
            "latencyMs": latency_ms,
            "inputTokens": input_tokens,
            "outputTokens": output_tokens,
            "costUsd": cost_usd,
        }
        self.flight_log.append(ev)
        self._emit_signal("flight", corr_id, ev)

    def _deliver_output(self, envelope: OrgEnvelope) -> None:
        if self.messaging is not None:
            self.messaging.deliver(envelope, self._record_output)
        else:
            self._record_output(envelope)

    def _record_output(self, envelope: OrgEnvelope) -> None:
        output = {
            "correlation_id": envelope.correlation_id,
            "sender": envelope.sender,
            "msg_type": envelope.msg_type,
            "payload": envelope.payload,
            "envelope_id": envelope.envelope_id,
            "root_envelope_id": envelope.root_envelope_id,
        }
        self.external_outputs.append(output)
        self._record_flight(envelope.correlation_id, envelope.sender, "EXTERNAL_OUT", f"{envelope.msg_type}({envelope.payload})")
        if self.on_external_output is not None:
            self.on_external_output(output)

    def get_external_outputs(self, correlation_id: str | None = None) -> list[dict[str, Any]]:
        if correlation_id is None:
            return list(self.external_outputs)
        return [e for e in self.external_outputs if e["correlation_id"] == correlation_id]

    def get_actor_state(self, actor_name: str, key: str) -> dict[str, Any] | None:
        st = self.actor_states.get(actor_name, {}).get(key)
        return deepcopy(st.fields) if st is not None else None

    def pending_role_task_requests(self, correlation_id: str) -> list[dict[str, Any]]:
        """Role task requests currently parked on `interrupt()` gates for `correlation_id`."""
        self._ensure_open()
        return [i.value for _, snap in self._deliveries.gates.find_all(correlation_id) for i in snap.interrupts]

    def resume_role_task(
        self,
        correlation_id: str,
        response: dict[str, Any],
        match: dict[str, Any] | None = None,
    ) -> dict[str, Any]:
        """Resume a parked native LangGraph `interrupt()` role task for `correlation_id`."""
        self._ensure_open()
        for thread_id, snap in self._deliveries.gates.find_all(correlation_id):
            req = snap.interrupts[0].value
            if match and any(req.get(k) != v for k, v in match.items()):
                continue
            return self._deliveries.resume(correlation_id, thread_id, req, response)
        raise RoleTaskNotFoundError(f"No pending role task for correlation '{correlation_id}'.")

    def _validate_submission(self, correlation_id: str, msg_type: str, payload: dict[str, Any]) -> None:
        self._ensure_open()
        if not isinstance(correlation_id, str) or not correlation_id.strip():
            raise ValueError("correlation_id must be a nonempty string")
        validate_ingress_payload(self.ir, msg_type, payload)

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
        self._validate_submission(correlation_id, msg_type, payload)
        self._record_flight(correlation_id, f"World:{external_sender}", "EXTERNAL_IN", f"{msg_type} -> {target}")
        env_id = envelope_id or f"ext_{correlation_id}_{uuid.uuid4().hex[:8]}"
        if receiver_commit_only:
            thread_id = f"{correlation_id}:{env_id}:{uuid.uuid4().hex[:6]}"
        else:
            thread_id = None
        return self._deliveries.submit(
            OrgEnvelope(env_id, correlation_id, external_sender, target, msg_type, payload, env_id),
            DeliveryContext(hop_count=hop_count, ingress_root=ingress_root, commit_only=receiver_commit_only),
            thread_id, stops_at_commit=receiver_commit_only)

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
        self._validate_submission(envelope.correlation_id, envelope.msg_type, envelope.payload)
        env = envelope
        actor = self.kernel.actors.get(env.target)
        commit_only = actor is not None and not actor.get("isStateless")
        default = (InboxOutcome.COMMITTED if commit_only
                   else InboxOutcome.STATELESS_COMPLETED if actor is not None else InboxOutcome.AGENT_COMPLETED)
        self._record_flight(env.correlation_id, f"World:{env.sender}", "EXTERNAL_IN", f"{env.msg_type} -> {env.target}")
        root_id = inbox_root_id or env.root_envelope_id or env.envelope_id
        delivery = Handoff(env.envelope_id, await_forwarded_cascade)
        result = self._deliveries.submit(
            OrgEnvelope(env.envelope_id, env.correlation_id, env.sender, env.target, env.msg_type, dict(env.payload), root_id),
            DeliveryContext(hop_count=hop_count, inbox_root=root_id, commit_only=commit_only),
            f"{env.correlation_id}:{env.envelope_id}:{uuid.uuid4().hex[:6]}", stops_at_commit=commit_only, handoff=delivery)
        outcome = delivery.outcome or default
        # A redelivered root is ignored here, but the delivery that committed it may still own undelivered batches.
        incomplete = delivery.left_batches or (outcome == InboxOutcome.DUPLICATE_IGNORED and not delivery.cascade_on_owner
                                               and self._has_pending_batches(env))
        return IngressHandoff(outcome, list(delivery.pending), delivery.executed_pod or "", delivery.cascade_on_owner,
                              [result] if "__interrupt__" in result else [], root_id, incomplete)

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
        self._ensure_open()
        results = []
        context = DeliveryContext(inbox_root=handoff.root_envelope_id)
        for pending in handoff.pending:
            committed, delivery = CommittedBatch(*pending), Handoff(await_forwarded_cascade=await_forwarded_cascade)
            batch = committed.batch
            thread_id = f"{batch['correlation_id']}#batch:{batch['batch_id']}:{uuid.uuid4().hex[:6]}"
            results.append(self.internal_delivery.run_in_internal_pool(
                lambda: self._deliveries.deliver(committed, context, thread_id, delivery)))
            if delivery.left_batches:
                handoff.incomplete = True
        return results

    def report_forwarded_outcome(self, envelope_id: str, outcome: str | None, executed_pod: str | None) -> None:
        """Lets a cluster forwarder report the owner's outcome (`X-AutoOrg-Outcome`) and executing pod for a handoff root."""
        self._deliveries.report_forwarded_outcome(envelope_id, outcome, executed_pod)

    def record_ingress_event(self, correlation_id: str, kind: str, detail: str) -> None:
        """Records an `INGRESS_*` flight event for the durable inbox."""
        self._record_flight(correlation_id, "Ingress", kind, detail)

    def deliver_forwarded(self, envelope: dict[str, Any], inbox: Any = None) -> str | None:
        """Owner side of a cluster forward (the .NET `/internal/deliver` contract) for the `route_or_forward` body fields.
        `await_cascade` answers after this hop's whole cascade; `receiver_commit_only` runs the owner turn to completion
        independent of the forwarder's HTTP timeout (so retries dedup via `processed_envelope_ids`), answers at the commit,
        and delivers the committed batch right away, completing a forwarded `inbox_root` in the shared `inbox` once its
        cascade drained. Returns the outcome to send as `X-AutoOrg-Outcome` (None for an ordinary delivery)."""
        self._ensure_open()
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

    def create_ingress_inbox(self, store: Any = None, pod_id: str | None = None, ingress: IngressBindingEntry | None = None,
                             recover_outboxes: bool = False) -> Any:
        """A durable ingress inbox for this engine from `[ingress]` (or `ingress`); without `store` it follows `[actors]`.
        `recover_outboxes` is for hosts that run no stale-batch reaper of their own (see `IngressInbox`)."""
        from autoorg_core.inbox_stores import create_inbox_store
        from autoorg_core.ingress_inbox import IngressInbox
        owns = store is None
        if owns:
            store = create_inbox_store(self.bindings.actors, self.base_dir, clock=self._clock)
        return IngressInbox(self, store, ingress or self.bindings.ingress, pod_id=pod_id,
                            clock=self._clock, owns_store=owns, recover_outboxes=recover_outboxes)

    def recover_stale_distributed_outboxes(self, min_age_seconds: float = 3.0, *, reason: str = "reaper") -> int:
        """Recover batches by their original age, including non-actor destinations and approvals. `reason` labels the metric."""
        self._ensure_open()
        # Several actors at once, those that never failed first: a tool that is down can hold each of its calls until they time out.
        waiting = deque(sorted(self.actor_store.load_stale_pending_outboxes(min_age_seconds),
                               key=lambda entry: any(b.get("first_failed_at_utc") for b in entry.pending_batches)))
        recovered: list[int] = []

        def work() -> None:
            try:
                while True:
                    try:
                        entry = waiting.popleft()
                    except IndexError:
                        return
                    try:
                        recovered.append(self._recover_entries([entry], reason=reason, catch_per_batch=True))
                    except Exception:
                        _log.exception("Recovery of %s[%s] failed", entry.actor_name, entry.key)
            finally:
                self._recovery_slots.release()

        # Not a ThreadPoolExecutor: the interpreter waits for its threads on exit, so a tool that hangs would keep the process alive.
        workers: list[threading.Thread] = []
        count = min(len(waiting), _RECOVERY_CONCURRENCY)
        while len(workers) < count and self._recovery_slots.acquire(blocking=False):
            workers.append(threading.Thread(target=work, name="aorg-outbox-recovery", daemon=True))
            workers[-1].start()
        # A call that hangs keeps its slot, but the next sweep must still find what the other actors have to retry.
        deadline = time.monotonic() + self._recovery_wait_seconds
        for worker in workers:
            worker.join(max(0.0, deadline - time.monotonic()))
        waiting.clear()
        return sum(recovered)
