from autoorg_core.bindings import ModelTierEntry, parse_bindings


def test_vertex_tiers_pass_the_neutral_loader():
    parse_bindings({
        "vertex": {"project": "acme-prod", "location": "global"},
        "models": {"tiers": {"writer": {"provider": "vertex", "deployment": "gemini-3.5-flash"}}},
        "judges": {"decision_tiers": {"risk": {"provider": "vertex", "deployment": "gemini-3.5-flash-lite"}}},
    })


def test_model_provider_honors_vertex_and_deepagents_backend():
    assert ModelTierEntry(provider="vertex", deployment="gemini-3.5-flash").model_provider == "vertex"
    assert ModelTierEntry(provider="deepagents", backend_provider="vertex", deployment="gemini-3.5-flash").model_provider == "vertex"


def test_core_loader_does_not_interpret_vertex_protocol():
    parse_bindings({
        "models": {"tiers": {"writer": {
            "provider": "vertex",
            "deployment": "gemini-3.5-flash",
            "protocol": "responses",
        }}}
    })
