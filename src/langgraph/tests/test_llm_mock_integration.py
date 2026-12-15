import os
from pathlib import Path

import pytest

from autoorg import AutoOrgLangGraphEngine


@pytest.mark.skipif(
    os.environ.get("AUTOORG_RUN_EMULATORS") != "1",
    reason="Set AUTOORG_RUN_EMULATORS=1 with the llm-mock-gateway emulator running",
)
def test_foundry_agent_emits_through_llm_mock(tmp_path):
    bundle = Path(__file__).resolve().parents[3] / "infra" / "e2e" / "llm-mock.orgir.json"
    bindings = tmp_path / "aorg.toml"
    bindings.write_text(
        '[foundry]\nendpoint = "http://127.0.0.1:18130"\napi_key = "sk-mock-key-01"\n'
        '[models.tiers.reply]\ndeployment = "gpt-4o"\nprotocol = "chat_completions"\n',
        encoding="utf-8",
    )
    with AutoOrgLangGraphEngine.from_files(bundle, bindings) as engine:
        engine.submit_external("mock-turn", "Client", "ReplyAgent", "Ask", {"prompt": "hello"})
        (completed,) = engine.get_external_outputs("mock-turn")
        assert completed["msg_type"] == "Completed"
        assert completed["payload"] == {"reply": "mock"}
