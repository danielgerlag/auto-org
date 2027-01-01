from dataclasses import replace
import json
from pathlib import Path
import tomllib

import pytest

from autoorg_core.bindings import OrgBindingsValidationError, parse_bindings
from autoorg_core.messaging import BrokerMessage, discover_provider, map_input, map_output


FIXTURES = Path(__file__).resolve().parents[4] / "tests/fixtures/messaging"
V = json.loads((FIXTURES / "vectors.json").read_text())
TOML = (FIXTURES / "bindings.toml").read_text()
CONFIG = parse_bindings(tomllib.loads(TOML))
INPUT = CONFIG.messaging.inputs["read"]
OUTPUT = CONFIG.messaging.outputs["write"]
MESSAGE = BrokerMessage("stable-1", json.dumps(V["body"]).encode(), V["headers"], {"id": "ignored"})


def test_provider_discovery_requires_one_matching_factory(monkeypatch):
    class Factory:
        provider = "test"

    class Entry:
        def load(self):
            return Factory

    entries = []

    def discover(*, group, name):
        assert group == "autoorg.messaging" and name == "test"
        return entries

    monkeypatch.setattr("autoorg_core.messaging.entry_points", discover)
    with pytest.raises(ValueError):
        discover_provider("test")
    entries.append(Entry())
    assert isinstance(discover_provider("test"), Factory)
    entries.append(Entry())
    with pytest.raises(ValueError):
        discover_provider("test")


def test_messaging_round_trip():
    CONFIG.messaging.validate(V["ir"])
    assert not CONFIG.providers
    assert CONFIG.messaging.connections["bus"].options == {"prefetch": "4"}
    assert INPUT.options == {"queue": "in"}
    envelope = map_input(V["ir"], INPUT, MESSAGE)
    assert envelope.payload == V["payload"]
    assert envelope.envelope_id == "stable-1"
    assert envelope.correlation_id == "request-1"
    assert map_output(OUTPUT, envelope) is None
    external = replace(envelope, target="External", sender="Meter", envelope_id="out-1")
    sent = map_output(OUTPUT, external)
    assert sent.id == "out-1" and sent.key == "stable-1"
    assert sent.headers == V["outputHeaders"] and not sent.metadata
    assert json.loads(sent.body) == V["output"]
    assert map_output(OUTPUT, replace(external, payload={**external.payload, "live": True})) is None
    assert map_input(V["ir"], INPUT, replace(MESSAGE, headers={})) is None


def test_identity_and_declared_types():
    item = replace(INPUT, map=None, correlation_id=None)
    wire = replace(MESSAGE, body=json.dumps(V["payload"]).encode())
    mapped = map_input(V["ir"], item, wire)
    assert mapped.correlation_id == wire.id
    sent = map_output(replace(OUTPUT, body=None, headers=None), replace(mapped, target="External"))
    assert json.loads(sent.body) == V["payload"] and not sent.headers
    for patch in ({"count": True}, {"id": 1}, {"live": "false"}, {"extra": 1}, {"rate": None}):
        with pytest.raises(ValueError):
            map_input(V["ir"], item, replace(wire, body=json.dumps({**V["payload"], **patch}).encode()))


@pytest.mark.parametrize("body", V["invalidBodies"])
def test_bad_input(body):
    with pytest.raises(ValueError):
        map_input(V["ir"], INPUT, replace(MESSAGE, body=body.encode()))


@pytest.mark.parametrize("before,after", V["invalidEdits"])
def test_bad_config(before, after):
    with pytest.raises(OrgBindingsValidationError):
        parse_bindings(tomllib.loads(TOML.replace(before, after))).messaging.validate(V["ir"])


def test_numeric_and_role_boundaries():
    v = json.loads((FIXTURES / "boundaries.json").read_text())
    direct = parse_bindings(tomllib.loads(v["toml"])).messaging.inputs["receive"]
    mapped = parse_bindings(tomllib.loads(v["toml"] + v["numbers"] + v["map"])).messaging.inputs["receive"]
    assert mapped.options == v["options"]
    for invalid in v["invalidNumbers"]:
        with pytest.raises(tomllib.TOMLDecodeError):
            tomllib.loads(v["toml"] + f"prefetch={invalid}")

    def read(route, body):
        return map_input(v["ir"], route, replace(MESSAGE, body=body.encode())).payload

    for case in v["valid"]:
        assert read(mapped, case["body"]) == {
            "n": int(case["n"]), "value": case["value"], "text": case["text"],
            "owner": "Reviewer", "team": {"Reviewer"},
        }
    for n in v["invalidIntegers"]:
        with pytest.raises(ValueError):
            read(mapped, json.dumps({"n": int(n), "team": ["Reviewer"]}))
        with pytest.raises(ValueError):
            read(direct, json.dumps({"n": int(n), "value": 1, "text": "x", "owner": "Reviewer", "team": []}))
    for roles in v["invalidRoles"]:
        with pytest.raises(ValueError):
            read(direct, json.dumps({"n": 0, "value": 1, "text": "x", **roles}))
    with pytest.raises(ValueError):
        read(direct, json.dumps({"n": 0, "value": 10**400, "text": "x", "owner": "Reviewer", "team": []}))
    with pytest.raises(ValueError):
        read(mapped, json.dumps({"n": 0, "value": 10**400, "team": []}))
