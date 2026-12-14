from autoorg_core.bindings import resolve_model_provider, validate_bindings_config


def test_vertex_tiers_pass_the_neutral_loader():
    validated = validate_bindings_config({
        "vertex": {"project": "acme-prod", "location": "global"},
        "models": {"tiers": {"writer": {"provider": "vertex", "deployment": "gemini-3.5-flash"}}},
        "judges": {"decision_tiers": {"risk": {"provider": "vertex", "deployment": "gemini-3.5-flash-lite"}}},
    })
    assert validated == {}


def test_resolve_model_provider_honors_vertex_and_deepagents_backend():
    assert resolve_model_provider({"provider": "vertex", "deployment": "gemini-3.5-flash"}) == "vertex"
    assert resolve_model_provider({"provider": "deepagents", "backend_provider": "vertex", "deployment": "gemini-3.5-flash"}) == "vertex"


def test_core_loader_does_not_interpret_vertex_protocol():
    validated = validate_bindings_config({
        "models": {"tiers": {"writer": {
            "provider": "vertex",
            "deployment": "gemini-3.5-flash",
            "protocol": "responses",
        }}}
    })
    assert validated == {}
