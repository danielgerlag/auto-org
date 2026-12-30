"""Agent turns over a fake client."""
from pathlib import Path

from autoorg import AgentActivation, AgentTurnRunner, ModelDrivers, ScopedMemoryBroker
from autoorg.agents.activation import AgentBinding
from autoorg.agents.prompt_builder import PromptBuilder
from autoorg.agents.toolbox import AgentToolbox
from autoorg.budget_gate import BudgetGate
from autoorg.correlation_files import CorrelationFiles
from autoorg.foundry_drivers import FoundryModelDriver
from autoorg.receiver_wait_meter import ReceiverWaitMeter
from autoorg_core.file_store import InMemoryFileStore
from autoorg_core.telemetry import OrgTelemetry
from autoorg_core.thread_store import InMemoryThreadStore
from autoorg_core.bindings import OrgBindingsConfig, parse_bindings


def judge_bindings(decision_tiers) -> OrgBindingsConfig:
    return parse_bindings({"judges": {"decision_tiers": decision_tiers}})


def foundry_drivers(client) -> ModelDrivers:
    driver = FoundryModelDriver(OrgBindingsConfig())
    driver.client = driver.turn_client = client
    return ModelDrivers([driver])


class AgentTurns:
    """An `AgentTurnRunner` without an engine around it."""

    def __init__(self, bundle, drivers, *, tiers=None, bindings=None, store=None, tools=None, compactor=None, pin=True,
                 sandboxes=None):
        self.bundle = bundle
        self.bindings = parse_bindings({**(bindings or {}), "models": {"tiers": tiers or {"tier": {"deployment": "fake"}}}})
        self.flights, self.escalations = [], []
        self.budget = BudgetGate(bundle["ir"], self.bindings, self._record_flight, self.escalations.append)
        memory = ScopedMemoryBroker(bundle)
        files = CorrelationFiles(InMemoryFileStore(), "test", require_known_files=pin)
        self.runner = AgentTurnRunner(
            org_name="test", bindings=self.bindings, drivers=drivers, thread_store=store or InMemoryThreadStore(),
            sandboxes=sandboxes,
            toolbox=AgentToolbox(tools or {}, memory, files, self.budget, self._record_flight, pin_correlation_keys=pin),
            prompts=PromptBuilder(memory, files, base_dir=Path(".")), budget=self.budget, waits=ReceiverWaitMeter("test"),
            telemetry=OrgTelemetry(), record_flight=self._record_flight, record_escalation=self.escalations.append,
            thread_compactor=compactor,
        )

    def _record_flight(self, corr_id, principal, kind, detail, **_):
        self.flights.append((corr_id, principal, kind, detail))

    def run(self, agent, payload, *, corr="corr", msg="Start", envelope_id=None, **options):
        return self.runner.run(activation(self.bundle, agent, payload, corr=corr, msg=msg, envelope_id=envelope_id), **options)


def activation(bundle, agent, payload, *, corr="corr", msg="Start", envelope_id=None) -> AgentActivation:
    return AgentActivation(AgentBinding.bind(agent, bundle), corr, envelope_id, "Caller", msg, payload)
