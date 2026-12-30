import pytest

from autoorg_core.bindings import OrgBindingsValidationError, parse_bindings


def test_listening_to_another_app_is_refused_instead_of_ignored():
    with pytest.raises(OrgBindingsValidationError, match=r"\[events\.new_item\] works only in organizations created from an AI app"):
        parse_bindings({"events": {"new_item": {"url": "https://service.example/mcp"}}})
