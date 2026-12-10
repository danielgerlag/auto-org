"""
MemoryCompartments — LangGraph (Python) Version.
Executes the EXACT same verified `memory-demo.orgir.json` and `bindings/aorg.dev.toml` as the .NET MAF version!
"""
from pathlib import Path
import shutil
from autoorg import AutoOrgLangGraphEngine, HashChainedJsonlLogBackend, OrgSecurityViolationError
from contracts import AlertEvent, MemoryCompartmentsNames


def main() -> None:
    here = Path(__file__).parent
    data_dir = here.parent / "data"
    if data_dir.exists():
        shutil.rmtree(data_dir)

    engine = AutoOrgLangGraphEngine.from_files(
        bundle_path=here / "memory-demo.orgir.json",
        bindings_path=here.parent / "bindings" / "aorg.dev.toml",
    )

    engine.memory.seed_kv(MemoryCompartmentsNames.Memories.ServiceCatalog, "auth-gateway", "Tier-0 edge JWT/HMAC token issuer (owner: Identity Team)")
    engine.memory.seed_canonical(
        MemoryCompartmentsNames.Memories.RunbookArtifacts,
        "Runbook RB-042: For auth-gateway token replay spikes, rotate signing keys immediately and enable strict nonce caching.",
    )
    engine.memory.seed_canonical(
        MemoryCompartmentsNames.Memories.IncidentKnowledge,
        "Past Outage INC-2025-88: Redis connection pool exhaustion caused 502 spikes on billing-api; fixed by raising pool limit.",
        "Past Outage INC-2026-14: Clock skew between edge nodes rejected valid JWTs; fixed via NTP sync.",
    )
    engine.memory.seed_canonical(
        MemoryCompartmentsNames.Memories.ThreatIntelVault,
        "RESTRICTED IOC-774: Active credential-stuffing botnet targeting /v1/token endpoints using spoofed X-Forwarded-For headers.",
    )

    print("--- Dispatching AlertEvent INC-901 (LangGraph + Foundry Embeddings) ---")
    alert: AlertEvent = {
        "alert_id": "INC-901",
        "service": "auth-gateway",
        "summary": "Spike in 401 credential failures on /v1/token with spoofed X-Forwarded-For headers — possible exploit.",
    }
    engine.submit_external("INC-901", "Monitoring", MemoryCompartmentsNames.Actors.IncidentGateActor, "AlertEvent", dict(alert))

    for ev in engine.flight_log:
        print(f"  • {ev['event_kind']:<24} | {ev['principal']:<36} | {ev['detail']}")

    print("\n--- Verifying Concrete Memory Artifacts & Isolation ---")
    print("  1. TriageAgent PRIVATE notes  :", engine.memory.read_private("TriageAgent", "TriageAgent", "triage_notes"))
    print("  2. SecurityAgent PRIVATE notes:", engine.memory.read_private("SecurityAgent", "SecurityAgent", "threat_scratch"))
    try:
        engine.memory.read_private("TriageAgent", "SecurityAgent", "threat_scratch")
        raise AssertionError("Cross-agent private read should have failed!")
    except OrgSecurityViolationError as ex:
        print(f"  3. Cross-agent private read   : BLOCKED -> {ex}")

    staged = engine.memory.peek_staged(MemoryCompartmentsNames.Memories.IncidentKnowledge)
    print(f"  4. IncidentKnowledge staging  : {len(staged)} quarantined proposal(s)")
    log = engine.memory.get_shared_backend(MemoryCompartmentsNames.Memories.IncidentAuditLog)
    assert isinstance(log, HashChainedJsonlLogBackend)
    print(f"  5. AuditLog SHA-256 hash chain: Valid={log.verify_hash_chain()} | Entries={len(log.read_all())}")


if __name__ == "__main__":
    main()
