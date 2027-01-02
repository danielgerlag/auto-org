"""Faults should be visible in live model evidence before the CLI scores it."""
from contextlib import nullcontext

from autoorg.delivery.actor_instances import ActorInstances
from autoorg.engine import AutoOrgLangGraphEngine
from autoorg.tck_model import run_model
from autoorg_core.tck_adapter import handle_tck_request
from test_phase3_enterprise import REPO_ROOT, _build_bundle


def test_model_capability_is_opt_in():
    def hello(**kwargs):
        return handle_tck_request("hello", {}, runtime_name="test", **kwargs)["capabilities"]

    assert "run_model" not in hello()
    assert "run_model" in hello(model_runner=run_model)


def test_model_reports_an_upgrade_that_skips_waiting(tmp_path, monkeypatch):
    fixtures = REPO_ROOT / "tests/fixtures/migration"
    before, after = [_build_bundle(fixtures / f"{name}.aorg", tmp_path / f"{name}.json")
                     for name in ("before", "after")]
    monkeypatch.setattr(ActorInstances, "pause_turns", lambda self: nullcontext())
    result = run_model({"model": "reentrant-upgrade", "protocol": "3.0",
                        "actions": ["init", "suspend", "migrate", "resume", "replay"],
                        "bundle": before, "nextBundle": after})
    assert result["events"][2] == "early"


def test_model_reports_two_commits_with_one_processed_id(tmp_path, monkeypatch):
    fixtures = REPO_ROOT / "tests/fixtures/migration"
    before, after = [_build_bundle(fixtures / f"{name}.aorg", tmp_path / f"{name}.json")
                     for name in ("before", "after")]
    observer = AutoOrgLangGraphEngine.on_actor_committed

    def double_work(engine, callback):
        def notify(envelope, *args):
            callback(envelope, *args)
            if envelope.envelope_id == "Work":
                callback(envelope, *args)
        observer.fset(engine, notify)

    monkeypatch.setattr(AutoOrgLangGraphEngine, "on_actor_committed", observer.setter(double_work))
    result = run_model({"model": "reentrant-upgrade", "protocol": "3.0",
                        "actions": ["init", "suspend", "resume", "migrate", "replay"],
                        "bundle": before, "nextBundle": after})
    assert result["events"][-2:] == ["commits=2", "total=12:1"]
