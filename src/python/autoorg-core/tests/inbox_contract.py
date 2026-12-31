"""Shared durable-inbox store contract (mirrors .NET `InboxStoreContract`). `b` is a second replica's view of the same
store (the same instance for single-process stores)."""
from concurrent.futures import ThreadPoolExecutor
import time

from autoorg_core.ingress_inbox import (
    InboxAdmission, InboxAdmitDecision, InboxEntry, InboxLimits, InboxOutcome, InboxOutput, InboxStatus, InboxTransition,
    hash_receipt, now_ms, sha256_hex,
)
from autoorg_core.kernel import OrgEnvelope

LEASE = 30.0
HOUR = 3600.0


def entry(scope, envelope_id, lane, body="body", target="Keyed", corr=None):
    return InboxEntry(
        scope, OrgEnvelope(envelope_id, corr or f"corr-{envelope_id}", "Client", target, "Ping", {"id": envelope_id}),
        lane, 0, InboxAdmission(now_ms(), "pod-a", sha256_hex(body)), hash_receipt(f"rcpt_{envelope_id}"))


def limits(lane=100, scope=1000):
    return InboxLimits(lane, scope)


def ids(claims):
    return sorted(c.entry.envelope_id for c in claims)


def assert_inbox_contract(a, b, scope):
    admit_dedup_conflict_and_limits(a, scope + "-adm")
    lane_fifo_and_parallel_lanes(a, b, scope + "-fifo")
    single_claimer_under_race(a, b, scope + "-race")
    fenced_after_takeover(a, b, scope + "-fence")
    retry_and_dead_letter(a, scope + "-dead")
    admin_cancel_requeue_delete(a, scope + "-admin")
    receipts_outputs_sweep_purge_and_secrets(a, b, scope + "-misc")
    empty_lanes_are_deleted(a, b, scope + "-gc")
    keyed_lane_reused_after_emptying(a, b, scope + "-reuse")
    admit_while_emptying_recreates_the_lane(a, b, scope + "-race-gc")


def admit_dedup_conflict_and_limits(s, scope):
    first = s.try_admit(entry(scope, "e1", "L"), limits(2, 3))
    assert (first.decision, first.entry.lane_seq, first.lane_position, first.entry.status) == (InboxAdmitDecision.ADMITTED, 1, 0, InboxStatus.QUEUED)
    dup = s.try_admit(entry(scope, "e1", "L"), limits(2, 3))
    assert (dup.decision, dup.entry.lane_seq) == (InboxAdmitDecision.DUPLICATE, 1)
    assert s.try_admit(entry(scope, "e1", "L", body="other"), limits(2, 3)).decision == InboxAdmitDecision.CONFLICT
    assert s.try_admit(entry(scope, "e2", "L"), limits(2, 3)).lane_position == 1
    full = s.try_admit(entry(scope, "e3", "L"), limits(2, 3))
    assert (full.decision, full.lane_depth) == (InboxAdmitDecision.LANE_FULL, 2)
    assert s.get(scope, "e3") is None
    assert s.try_admit(entry(scope, "e4", "M"), limits(2, 3)).decision == InboxAdmitDecision.ADMITTED
    assert s.try_admit(entry(scope, "e5", "N"), limits(2, 3)).decision == InboxAdmitDecision.SCOPE_FULL
    stats = s.stats(scope)
    assert stats.depth == 3 and stats.top_lanes[0] == ("L", 2)
    assert (s.lane_position(scope, "e1"), s.lane_position(scope, "e2")) == (0, 1)


def lane_fifo_and_parallel_lanes(a, b, scope):
    for i in ("a1", "a2", "a3"):
        a.try_admit(entry(scope, i, "A"), limits())
    a.try_admit(entry(scope, "b1", "B"), limits())
    claims = a.claim_lane_heads(scope, "owner-1", 10, LEASE)
    assert ids(claims) == ["a1", "b1"]
    assert all(c.entry.status == InboxStatus.LEASED and c.entry.attempts == 1 for c in claims)
    assert b.claim_lane_heads(scope, "owner-2", 10, LEASE) == []
    assert b.try_claim_lane(scope, "A", "owner-2", LEASE) is None

    a1 = next(c for c in claims if c.lane_key == "A")
    assert a.renew(a1, LEASE)
    assert a.transition(a1, InboxTransition.HandOff(InboxOutcome.COMMITTED, "pod-a"))
    assert not a.transition(a1, InboxTransition.HandOff(InboxOutcome.COMMITTED, "pod-a"))
    assert a.get(scope, "a1").status == InboxStatus.HANDED_OFF

    a2 = b.try_claim_lane(scope, "A", "owner-2", LEASE)
    assert (a2.entry.envelope_id, a2.seq) == ("a2", 2)
    assert b.transition(a2, InboxTransition.Complete(InboxOutcome.COMMITTED, "pod-b", HOUR))
    done = a.get(scope, "a2")
    assert done.status == InboxStatus.COMPLETED and done.expires_at_ms is not None

    assert a.complete(scope, "a1", True, HOUR)
    assert not a.complete(scope, "a1", True, HOUR)
    assert b.get(scope, "a1").status == InboxStatus.COMPLETED

    (a3,) = a.claim_lane_heads(scope, "owner-1", 10, LEASE)
    assert a3.entry.envelope_id == "a3"
    a.release(a3)
    assert a.get(scope, "a3").status == InboxStatus.QUEUED
    retaken = b.try_claim_lane(scope, "A", "owner-2", LEASE)
    assert (retaken.entry.envelope_id, retaken.entry.attempts) == ("a3", 2)
    assert a.claim_lane_heads(scope, "owner-1", 10, LEASE, ["Keyed"]) == []


def single_claimer_under_race(a, b, scope):
    a.try_admit(entry(scope, "r1", "R"), limits())
    with ThreadPoolExecutor(8) as pool:
        won = [c for c in pool.map(lambda i: (a if i % 2 == 0 else b).try_claim_lane(scope, "R", f"owner-{i}", LEASE), range(8)) if c]
    assert len(won) == 1


def fenced_after_takeover(a, b, scope):
    a.try_admit(entry(scope, "f1", "F"), limits())
    stale = a.try_claim_lane(scope, "F", "owner-1", LEASE)
    assert b.try_claim_lane(scope, "F", "owner-2", LEASE) is None
    # Shortened only now, so that a slow store can't let it expire before the refusal.
    assert a.renew(stale, 0.3)
    time.sleep(0.7)
    fresh = b.try_claim_lane(scope, "F", "owner-2", LEASE)
    assert (fresh.epoch, fresh.entry.attempts) == (stale.epoch + 1, 2)
    assert not a.renew(stale, LEASE)
    assert not a.transition(stale, InboxTransition.HandOff(InboxOutcome.COMMITTED, "pod-a"))
    a.release(stale)
    assert a.get(scope, "f1").status == InboxStatus.LEASED
    assert b.transition(fresh, InboxTransition.HandOff(InboxOutcome.DUPLICATE_IGNORED, "pod-b"))
    e = a.get(scope, "f1")
    assert (e.status, e.outcome, e.executed_pod) == (InboxStatus.HANDED_OFF, InboxOutcome.DUPLICATE_IGNORED, "pod-b")


def retry_and_dead_letter(s, scope):
    # A waiting head also holds back the entry behind it. Its retry is far off, so that a slow store can't reach it first.
    for i in ("w1", "w2"):
        s.try_admit(entry(scope, i, "W"), limits())
    waiting = s.try_claim_lane(scope, "W", "o", LEASE)
    assert s.transition(waiting, InboxTransition.Retry(now_ms() + 3_600_000, "later"))
    assert s.try_claim_lane(scope, "W", "o", LEASE) is None

    for i in ("s1", "s2"):
        s.try_admit(entry(scope, i, "S"), limits())
    c1 = s.try_claim_lane(scope, "S", "o", LEASE)
    assert s.transition(c1, InboxTransition.Retry(now_ms() + 400, "transient"))
    retried = s.get(scope, "s1")
    assert (retried.status, retried.last_error) == (InboxStatus.QUEUED, "transient")
    time.sleep(1.2)
    c2 = s.try_claim_lane(scope, "S", "o", LEASE)
    assert (c2.entry.envelope_id, c2.entry.attempts) == ("s1", 2)
    assert s.transition(c2, InboxTransition.Dead("boom", False, HOUR))
    assert s.get(scope, "s1").status == InboxStatus.DEAD
    assert s.try_claim_lane(scope, "S", "o", LEASE).entry.envelope_id == "s2"

    for i in ("p1", "p2"):
        s.try_admit(entry(scope, i, "P"), limits())
    p1 = s.try_claim_lane(scope, "P", "o", LEASE)
    assert s.transition(p1, InboxTransition.Dead("poison", True, HOUR))
    assert s.try_claim_lane(scope, "P", "o", LEASE) is None
    assert s.stats(scope).dead == 2
    assert s.requeue(scope, "p1")
    again = s.try_claim_lane(scope, "P", "o", LEASE)
    assert (again.entry.envelope_id, again.entry.attempts) == ("p1", 1)
    assert s.transition(again, InboxTransition.Dead("poison", True, HOUR))
    assert s.delete(scope, "p1")
    assert s.get(scope, "p1") is None
    assert s.try_claim_lane(scope, "P", "o", LEASE).entry.envelope_id == "p2"


def admin_cancel_requeue_delete(s, scope):
    for i in ("c1", "c2", "c3"):
        s.try_admit(entry(scope, i, "C"), limits())
    assert s.cancel(scope, "c2", HOUR)
    assert not s.cancel(scope, "c2", HOUR)
    assert not s.delete(scope, "c1")
    assert not s.requeue(scope, "c1")
    head = s.try_claim_lane(scope, "C", "o", LEASE)
    assert not s.cancel(scope, "c1", HOUR)
    assert s.transition(head, InboxTransition.Dead("x", False, HOUR))
    assert s.try_claim_lane(scope, "C", "o", LEASE).entry.envelope_id == "c3"
    assert s.requeue(scope, "c1")
    requeued = s.get(scope, "c1")
    assert (requeued.status, requeued.lane_seq) == (InboxStatus.QUEUED, 4)
    assert s.lane_position(scope, "c1") == 1
    page1 = s.list_entries(scope, None, None, 2)
    assert [e.envelope_id for e in page1.entries] == ["c1", "c2"]
    page2 = s.list_entries(scope, None, page1.next_cursor, 2)
    assert [e.envelope_id for e in page2.entries] == ["c3"] and page2.next_cursor is None
    assert [e.envelope_id for e in s.list_entries(scope, InboxStatus.CANCELLED, None, 10).entries] == ["c2"]


def receipts_outputs_sweep_purge_and_secrets(a, b, scope):
    a.try_admit(entry(scope, "m1", "M", corr="corr-m"), limits())
    assert b.find_by_receipt(scope, hash_receipt("rcpt_m1")).envelope_id == "m1"
    assert b.find_by_receipt(scope + "-other", hash_receipt("rcpt_m1")) is None
    assert b.find_by_receipt(scope, hash_receipt("rcpt_nope")) is None

    since = now_ms() - 1000
    output = InboxOutput("out-1", "corr-m", "Slow", "Done", {"id": "m1", "n": 2, "x": 1.0}, now_ms())
    a.append_output(scope, output)
    b.append_output(scope, InboxOutput("out-1", "corr-m", "Slow", "Changed", {}, now_ms()))
    a.append_output(scope, InboxOutput("out-2", "corr-other", "Slow", "Done", {}, now_ms()))
    (only,) = b.list_outputs(scope, "corr-m", since)
    assert only.msg_type == "Done" and only.payload["n"] == 2 and isinstance(only.payload["n"], int)
    assert only.payload["x"] == 1.0 and isinstance(only.payload["x"], float)
    assert b.list_outputs(scope, "corr-m", now_ms() + 60_000) == []
    a.append_output(scope, InboxOutput("out-3", "corr-m", "Slow", "Done", {}, now_ms(), "m1"))
    assert [o.root_envelope_id for o in sorted(b.list_outputs(scope, "corr-m", since), key=lambda o: o.envelope_id)] == [None, "m1"]

    claim = a.try_claim_lane(scope, "M", "o", LEASE)
    assert not a.renew_handoff(scope, "m1", LEASE)
    assert a.transition(claim, InboxTransition.HandOff(InboxOutcome.COMMITTED, "pod-a"))
    time.sleep(0.05)
    # A cascade worker still renewing its lease keeps the entry; once the lease lapses the sweep completes it.
    assert a.renew_handoff(scope, "m1", 300)
    assert b.sweep_handed_off(scope, 0, 0) == 0
    assert b.get(scope, "m1").status == InboxStatus.HANDED_OFF
    assert a.renew_handoff(scope, "m1", 0)
    time.sleep(0.05)
    assert b.sweep_handed_off(scope, 0, 0) == 1
    swept = a.get(scope, "m1")
    assert (swept.status, swept.outputs_complete) == (InboxStatus.COMPLETED, False)
    time.sleep(0.05)
    assert a.purge_expired(0, 1000) >= 1
    assert b.get(scope, "m1") is None
    assert b.find_by_receipt(scope, hash_receipt("rcpt_m1")) is None
    assert b.list_outputs(scope, "corr-m", since) == []

    secret = a.get_scope_secret(scope)
    assert len(secret) == 32 and secret == b.get_scope_secret(scope)
    assert secret != a.get_scope_secret(scope + "-2")


def empty_lanes_are_deleted(a, b, scope):
    names = [f"free-{i}" for i in range(6)]
    for n in names:
        a.try_admit(entry(scope, n, f"LP-free-{n}"), limits())
    assert a.stats(scope).lanes == 6
    claims = b.claim_lane_heads(scope, "o", 10, LEASE)
    assert len(claims) == 6
    for i, claim in enumerate(claims):
        t = (InboxTransition.Complete(InboxOutcome.COMMITTED, "pod", HOUR), InboxTransition.HandOff(InboxOutcome.COMMITTED, "pod"),
             InboxTransition.Fail(InboxOutcome.CONTRACT_VIOLATION, "bad", HOUR))[i % 3]
        assert b.transition(claim, t)
    stats = a.stats(scope)
    assert (stats.lanes, stats.depth, stats.top_lanes) == (0, 0, ())
    assert a.claim_lane_heads(scope, "o", 10, LEASE) == []

    a.try_admit(entry(scope, "poison", "P"), limits())
    p = a.try_claim_lane(scope, "P", "o", LEASE)
    assert a.transition(p, InboxTransition.Dead("x", True, HOUR))
    assert a.stats(scope).lanes == 1
    assert a.delete(scope, "poison")
    assert a.stats(scope).lanes == 0

    a.try_admit(entry(scope, "cx", "X"), limits())
    assert a.cancel(scope, "cx", HOUR)
    assert b.stats(scope).lanes == 0

    assert a.try_admit(entry(scope, "full", "Z"), limits(lane=0)).decision == InboxAdmitDecision.LANE_FULL
    assert a.try_admit(entry(scope, "free-0", "LP-free-free-0"), limits()).decision == InboxAdmitDecision.DUPLICATE
    assert a.stats(scope).lanes == 0


def keyed_lane_reused_after_emptying(a, b, scope):
    a.try_admit(entry(scope, "k1", "K"), limits())
    k1 = b.try_claim_lane(scope, "K", "o", LEASE)
    assert b.transition(k1, InboxTransition.HandOff(InboxOutcome.COMMITTED, "pod"))
    assert a.stats(scope).lanes == 0

    dup = b.try_admit(entry(scope, "k1", "K"), limits())
    assert (dup.decision, dup.entry.lane_seq) == (InboxAdmitDecision.DUPLICATE, 1)
    assert a.try_admit(entry(scope, "k1", "K", body="other"), limits()).decision == InboxAdmitDecision.CONFLICT

    k2 = a.try_admit(entry(scope, "k2", "K"), limits())
    k3 = b.try_admit(entry(scope, "k3", "K"), limits())
    assert (k2.decision, k2.entry.lane_seq, k2.lane_position) == (InboxAdmitDecision.ADMITTED, 2, 0)
    assert (k3.entry.lane_seq, k3.lane_position) == (3, 1)
    assert a.lane_position(scope, "k3") == 1
    assert a.complete(scope, "k1", True, HOUR)

    first = a.try_claim_lane(scope, "K", "o", LEASE)
    assert first.entry.envelope_id == "k2"
    assert b.try_claim_lane(scope, "K", "o2", LEASE) is None
    assert a.transition(first, InboxTransition.Complete(InboxOutcome.COMMITTED, "pod", HOUR))
    second = b.try_claim_lane(scope, "K", "o", LEASE)
    assert second.entry.envelope_id == "k3"
    assert not a.transition(first, InboxTransition.HandOff(InboxOutcome.COMMITTED, "pod"))
    assert b.transition(second, InboxTransition.Complete(InboxOutcome.COMMITTED, "pod", HOUR))
    assert a.stats(scope).lanes == 0

    a.try_admit(entry(scope, "d1", "D"), limits())
    d1 = a.try_claim_lane(scope, "D", "o", LEASE)
    assert a.transition(d1, InboxTransition.Dead("x", False, HOUR))
    assert a.stats(scope).lanes == 0
    assert b.requeue(scope, "d1")
    requeued = a.get(scope, "d1")
    assert (requeued.status, requeued.lane_seq) == (InboxStatus.QUEUED, 2)
    assert a.try_claim_lane(scope, "D", "o", LEASE).entry.envelope_id == "d1"


def admit_while_emptying_recreates_the_lane(a, b, scope):
    last_seq = 0
    with ThreadPoolExecutor(2) as pool:
        for i in range(15):
            a.try_admit(entry(scope, f"h{i}", "R"), limits())
            claim = a.try_claim_lane(scope, "R", "o", LEASE)
            assert claim.entry.envelope_id == f"h{i}" and claim.seq > last_seq
            t = (InboxTransition.HandOff(InboxOutcome.COMMITTED, "pod") if i % 2 == 0
                 else InboxTransition.Complete(InboxOutcome.COMMITTED, "pod", HOUR))
            finish = pool.submit(a.transition, claim, t)
            admit = pool.submit(b.try_admit, entry(scope, f"n{i}", "R"), limits())
            assert finish.result()
            admitted = admit.result()
            assert admitted.decision == InboxAdmitDecision.ADMITTED and admitted.entry.lane_seq > claim.seq
            after = b.try_claim_lane(scope, "R", "o", LEASE)
            assert after.entry.envelope_id == f"n{i}"
            assert b.transition(after, InboxTransition.Complete(InboxOutcome.COMMITTED, "pod", HOUR))
            last_seq = after.seq
    assert a.stats(scope).lanes == 0


def assert_large_payloads(a, b, scope):
    """Payloads at the 1 MiB ingress cap, ASCII and CJK/HTML/emoji text, admit, drain, and round-trip (.NET
    `PersistenceProviderContractTests.AssertLargePayloads`)."""
    from dataclasses import replace as dc_replace
    cap = 1024 * 1024
    unit = "\u6771\u4eac<&>'+\"\\\U0001F600"
    texts = {"ascii": "x" * (cap - 32), "mixed": unit * ((cap - 32) // 19)}
    lim = InboxLimits(10, 10)
    for envelope_id, text in texts.items():
        body_bytes = 11 + len(text.encode("utf-8")) + text.count('"') + text.count("\\")
        assert body_bytes <= cap, f"{envelope_id} body is {body_bytes} bytes"
        e = entry(scope, envelope_id, "L")
        e = dc_replace(e, envelope=dc_replace(e.envelope, payload={"text": text, "n": 1}))
        assert a.try_admit(e, lim).decision == InboxAdmitDecision.ADMITTED
        assert b.try_admit(e, lim).decision == InboxAdmitDecision.DUPLICATE
        assert b.get(scope, envelope_id).envelope.payload["text"] == text
    assert [x.envelope.payload["text"] for x in b.list_entries(scope, None, None, 10).entries] == list(texts.values())
    for envelope_id, text in texts.items():
        (claim,) = b.claim_lane_heads(scope, "drain", 1, 60)
        assert (claim.entry.envelope_id, claim.entry.envelope.payload["text"]) == (envelope_id, text)
        assert b.transition(claim, InboxTransition.Complete(InboxOutcome.COMMITTED, "p", HOUR))
        done = a.get(scope, envelope_id)
        assert (done.status, done.envelope.payload["text"], done.envelope.payload["n"]) == (InboxStatus.COMPLETED, text, 1)
    for envelope_id, text in texts.items():
        # An echo of the body: the output document must hold it too.
        a.append_output(scope, InboxOutput(f"out-{envelope_id}", f"corr-{envelope_id}", "Echo", "Echoed",
                                           {"text": text, "n": 1}, now_ms(), envelope_id))
        (output,) = b.list_outputs(scope, f"corr-{envelope_id}", 0)
        assert (output.payload["text"], output.payload["n"], output.root_envelope_id) == (text, 1, envelope_id)
    assert a.delete(scope, "ascii")
    assert b.get(scope, "ascii") is None
    assert b.delete_scope(scope) == 0
    assert a.get(scope, "mixed") is None
