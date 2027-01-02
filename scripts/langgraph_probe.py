"""Private child of verify_integration. Only a loopback endpoint reaches this process."""
import json
import os
from pathlib import Path

from autoorg import AutoOrgLangGraphEngine
from autoorg_core.bindings import parse_bindings
from autoorg_core.sandbox import SandboxError
from autoorg_core.sandbox_manager import AgentSandboxManager
from autoorg_core.thread_store import JsonDirThreadStore


def workspace(root):
    binding = parse_bindings({"sandboxes": {
        "backend": "local_dir", "root_dir": str(root / "python"), "trust_local_exec": True,
        "profiles": {"dev": {"workdir": "/workspace"}},
    }}).sandboxes
    for restart in (False, True):
        manager = AgentSandboxManager(binding, base_dir=root, threads=JsonDirThreadStore(root / "py-threads"))
        try:
            def acquire(key):
                return manager.acquire("ReplyAgent", key, "dev", binding.profiles["dev"])[:2]

            first, lease = acquire("one")
            if not restart:
                identity = lease.sandbox_id
                first.write_file_text("marker", "one")
                continue
            assert lease.sandbox_id == identity and first.read_file_text("marker") == "one"
            second, other = acquire("two")
            assert other.sandbox_id != identity
            try:
                second.read_file_text("marker")
            except SandboxError:
                pass
            else:
                raise AssertionError("workspace shared")
        finally:
            manager.close()


def probe(root, port):
    bindings = root / "aorg.toml"
    bindings.write_text(f"""[foundry]
endpoint = "http://127.0.0.1:{port}"
api_key = "loopback"
[models.tiers.reply]
deployment = "gpt-4o-mini"
protocol = "chat_completions"
input_usd_per_1m = 0.15
output_usd_per_1m = 0.60
""")
    with AutoOrgLangGraphEngine.from_files(root / "probe.json", bindings) as engine:
        engine.submit_external("ok", "Client", "ReplyAgent", "Ask", {"prompt": "Send a short greeting"})
        result, = engine.get_external_outputs("ok")
        assert result["msg_type"] == "Completed" and result["payload"]["reply"].strip()
        run, = [e for e in engine.flight_log if e["eventKind"] == "AGENT_RUN"]
        spent = engine.budgets.get_snapshot("ok")
        engine.submit_external("fault", "Client", "ReplyAgent", "Ask", {"prompt": "probe-fault"})
        assert any(e["correlationId"] == "fault" and e["eventKind"] == "AGENT_ERROR" for e in engine.flight_log)
        assert not engine.get_external_outputs("fault")
        (root / "langgraph.stage").write_text("L2")
        engine.budgets.record_model_usage("ok", "reply", 4097, 0)
        assert not engine.budget_gate.authorize("ok")[0]
    (root / "langgraph.stage").write_text("L3")
    workspace(root)
    (root / "langgraph.json").write_text(json.dumps(dict(
        input=run["inputTokens"], output=run["outputTokens"], cost=run["costUsd"],
        tokens=spent.total_tokens, charged=spent.total_usd)))


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Assertions required")
    probe(Path(os.environ["AUTOORG_PROBE_DIR"]), int(os.environ["AUTOORG_PROBE_PORT"]))
