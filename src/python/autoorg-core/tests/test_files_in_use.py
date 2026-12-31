"""Backups, virus scanners and editors open a running host's files. Windows then refuses to replace or delete them."""
from concurrent.futures import ThreadPoolExecutor
import ctypes
import os
import threading
import time

import pytest

from autoorg_core import atomic_files
from autoorg_core.actor_store import JsonDirActorStateStore, materialize_batch
from autoorg_core.file_store import LocalFileStore
from autoorg_core.kernel import ActorInstanceState, OrgEnvelope
from autoorg_core.memory_backends import JsonFileKvMemoryBackend
from autoorg_core.schedulers import JsonDirReminderStore
from autoorg_core.thread_store import JsonDirThreadStore

pytestmark = pytest.mark.skipif(os.name != "nt", reason="Only Windows refuses to replace an open file")

EVERYTHING, NOTHING = 7, 0


class held:
    """Another program has the file open, and shares it or not."""

    def __init__(self, path, share, release_after=None):
        self._open = ctypes.WinDLL("kernel32", use_last_error=True)
        self._open.CreateFileW.restype = ctypes.c_void_p
        self._open.CloseHandle.argtypes = [ctypes.c_void_p]
        self._args, self._after = (str(path), 0x80000000, share, None, 3, 0, None), release_after

    def __enter__(self):
        self._handle = self._open.CreateFileW(*self._args)
        assert self._handle != ctypes.c_void_p(-1).value
        if self._after is not None:
            self._timer = threading.Timer(self._after, self._open.CloseHandle, (self._handle,))
            self._timer.start()

    def __exit__(self, *_):
        if self._after is None:
            self._open.CloseHandle(self._handle)
        else:
            self._timer.join()


@pytest.mark.parametrize("share", [EVERYTHING, NOTHING])
def test_actor_state_waits_for_a_program_that_has_it_open(tmp_path, share):
    store = JsonDirActorStateStore(tmp_path)
    store.commit("Worker", "k", ActorInstanceState({"n": 1}), None)
    path, = tmp_path.glob("*/*.actor.json")
    with held(path, share, release_after=0.2):
        store.commit("Worker", "k", ActorInstanceState({"n": 2}), None)
    with held(path, share, release_after=0.2):
        assert store.load_one("Worker", "k").state.fields == {"n": 2}
    assert not list(tmp_path.rglob("*.tmp"))


def test_waiting_for_one_actors_file_does_not_hold_up_another(tmp_path):
    store = JsonDirActorStateStore(tmp_path)
    state = ActorInstanceState({"n": 1})
    batch = materialize_batch(
        "Org", "Worker", "k", OrgEnvelope("e", "c", "Client", "Worker", "Go", {}), state,
        [{"kind": "emit", "target": "External", "msg_type": "Done", "payload": {}}], [], "law", [], "id")
    store.commit("Worker", "k", state, batch)
    assert store.try_claim_batch("Worker", "k", batch["batch_id"], "one", 60)
    path, = tmp_path.glob("*/*.actor.json")
    with ThreadPoolExecutor(2) as pool:
        with held(path, EVERYTHING):
            acknowledging = pool.submit(store.acknowledge, "Worker", "k", batch["batch_id"], owner="one")
            time.sleep(0.1)
            started = time.monotonic()
            store.commit("Worker", "other", state, None)
            assert store.try_claim_batch("Worker", "other", "b", "two", 60)
            assert store.load_one("Worker", "other") is not None
            assert time.monotonic() - started < 0.5
            assert not acknowledging.done()
        assert acknowledging.result()
    assert store.load_one("Worker", "k").pending_batches == []


def test_the_other_file_stores_wait_too(tmp_path):
    memory = JsonFileKvMemoryBackend("Store", tmp_path / "memory.json")
    threads = JsonDirThreadStore(tmp_path / "threads")
    reminders = JsonDirReminderStore(tmp_path / "reminders")
    writes = [
        (lambda: memory.write_or_append("k", "v", "me"), "memory.json"),
        (lambda: threads.save("Agent", "k", []), "threads/*/*.json"),
        (lambda: reminders.schedule("Worker", "k", "R", "c", 60.0), "reminders/*.json"),
        (lambda: reminders.cancel("Worker", "k", "R"), "reminders/*.json"),
    ]
    for write, pattern in writes[:3]:
        write()
    for write, pattern in writes:
        path, = tmp_path.glob(pattern)
        with held(path, NOTHING, release_after=0.2):
            write()
    assert memory.query("k", 1) == ["k = v"]
    assert reminders.list_active() == []


def test_a_file_that_stays_in_use_is_named_and_unchanged(tmp_path):
    store = JsonDirActorStateStore(tmp_path)
    store.commit("Worker", "k", ActorInstanceState({"n": 1}), None)
    path, = tmp_path.glob("*/*.actor.json")
    with held(path, EVERYTHING), pytest.raises(OSError, match="is in use by another program") as error:
        store.commit("Worker", "k", ActorInstanceState({"n": 2}), None)
    assert str(path) in str(error.value)
    assert store.load_one("Worker", "k").state.fields == {"n": 1}
    assert not list(tmp_path.rglob("*.tmp"))


def test_a_sharing_violation_needs_no_other_proof(tmp_path, monkeypatch):
    # The file can be deleted but not read, so opening it can't show that it is in use.
    monkeypatch.setattr(atomic_files, "_is_open", lambda _: False)

    def refuse():
        raise PermissionError(13, "in use", str(tmp_path), 32)

    with pytest.raises(atomic_files.FileInUseError):
        atomic_files.while_in_use(refuse, tmp_path)


def test_missing_permission_fails_quickly(tmp_path):
    memory = JsonFileKvMemoryBackend("Store", tmp_path / "memory.json")
    memory.write_or_append("k", "old", "me")
    memory.file_path.chmod(0o444)
    try:
        started = time.monotonic()
        with pytest.raises(PermissionError):
            memory.write_or_append("k", "new", "me")
        assert time.monotonic() - started < 0.7
        assert memory.query("k", 1) == ["k = old"]
    finally:
        memory.file_path.chmod(0o666)


def test_an_attachment_in_use_is_not_reported_as_missing(tmp_path):
    files = LocalFileStore(tmp_path)
    file = files.put_bytes("scope", b"text", "text/plain")
    meta, = tmp_path.rglob("*.json")
    with held(meta, NOTHING), pytest.raises(OSError, match="is in use"):
        files.stat("scope", file.id)
    assert files.stat("scope", file.id) == file
