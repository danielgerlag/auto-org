from autoorg_core.bindings import OrgBindingsValidationError, validate_bindings_config
import pytest


def test_bedrock_tiers_default_converse_and_constrained_token():
    validated = validate_bindings_config({
        "bedrock": {"region": "us-east-1"},
        "models": {"tiers": {"writer": {"provider": "bedrock", "deployment": "us.amazon.nova-lite-v1:0"}}},
        "judges": {"decision_tiers": {"risk": {"provider": "bedrock", "deployment": "amazon.nova-micro-v1:0"}}},
    })
    assert validated == {}


def test_bedrock_rejects_foundry_protocols_and_modes():
    with pytest.raises(OrgBindingsValidationError, match="converse"):
        validate_bindings_config({
            "models": {"tiers": {"writer": {
                "provider": "bedrock",
                "deployment": "amazon.nova-lite-v1:0",
                "protocol": "responses",
            }}}
        })
    with pytest.raises(OrgBindingsValidationError, match="constrained_token"):
        validate_bindings_config({
            "judges": {"decision_tiers": {"risk": {
                "provider": "bedrock",
                "deployment": "amazon.nova-lite-v1:0",
                "mode": "native_decisions",
            }}}
        })
    with pytest.raises(OrgBindingsValidationError, match="model id"):
        validate_bindings_config({
            "models": {"tiers": {"writer": {"provider": "bedrock", "deployment": ""}}}
        })
