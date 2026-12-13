from autoorg_core.bindings import resolve_model_provider, validate_bindings_config


def test_bedrock_tiers_default_converse_and_constrained_token():
    validated = validate_bindings_config({
        "bedrock": {"region": "us-east-1"},
        "models": {"tiers": {"writer": {"provider": "bedrock", "deployment": "us.amazon.nova-lite-v1:0"}}},
        "judges": {"decision_tiers": {"risk": {"provider": "bedrock", "deployment": "amazon.nova-micro-v1:0"}}},
    })
    assert validated == {}


def test_resolve_model_provider_defaults_to_foundry_and_honors_explicit_provider():
    assert resolve_model_provider({"deployment": "gpt-5.4-mini"}) == "foundry"
    assert resolve_model_provider({"provider": "bedrock", "deployment": "amazon.nova-lite-v1:0"}) == "bedrock"
    assert resolve_model_provider({"provider": "deepagents"}) == "foundry"
    assert resolve_model_provider({"provider": "deepagents", "backend_provider": "bedrock", "deployment": "nova"}) == "bedrock"


def test_core_loader_does_not_interpret_bedrock_protocol():
    validated = validate_bindings_config({
        "models": {"tiers": {"writer": {
            "provider": "bedrock",
            "deployment": "amazon.nova-lite-v1:0",
            "protocol": "responses",
        }}}
    })
    assert validated == {}
