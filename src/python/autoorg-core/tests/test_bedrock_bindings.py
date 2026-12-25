import tomllib
from pathlib import Path

from autoorg_core.bindings import resolve_model_provider, validate_bindings_config


REPO_ROOT = Path(__file__).resolve().parents[4]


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


def test_tool_using_example_tiers_use_tool_capable_bedrock_model():
    bindings = [
        ("SecurityScanner", "deepseek-scanner"),
        ("GitHubSoftwareFactory", "reviewer-llm"),
    ]

    for example, tier in bindings:
        path = REPO_ROOT / "examples" / example / "bindings" / "aorg.bedrock.toml"
        with path.open("rb") as stream:
            config = tomllib.load(stream)

        model = config["models"]["tiers"][tier]
        assert model["provider"] == "bedrock"
        assert model["protocol"] == "converse"
        assert model["deployment"] == "us.amazon.nova-pro-v1:0"
