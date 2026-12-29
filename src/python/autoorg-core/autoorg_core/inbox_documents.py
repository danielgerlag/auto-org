"""Durable inbox on a partitioned, ETag-conditional document store (`[actors] backend = "azure_table"` or `"cosmos"`),
mirroring .NET `DocumentInboxStore` so .NET and Python replicas share one layout (`docs/persistence.md`, "Azure Table
and Cosmos DB inbox layout"). The Azure Table and Cosmos adapters live in `backends.azure_storage` and `backends.cosmos`."""
from __future__ import annotations

from dataclasses import replace
import base64
import json
import secrets
import threading
import time
import uuid
from typing import Any, Callable

from .inbox_stores import InboxStore, _ms, _ordinal
from .ingress_inbox import (
    InboxAdmitDecision, InboxAdmitResult, InboxClaim, InboxEntry, InboxLimits, InboxOutcome, InboxOutput, InboxPage,
    InboxStats, InboxStatus, InboxTransition, now_ms, parse_entry, parse_output, serialize_entry, serialize_output,
    serialize_payload, sha256_hex,
)

_MAX_LONG = (1 << 63) - 1
_OPEN = (InboxStatus.QUEUED, InboxStatus.LEASED)
AZURE_TABLE_ENTITY_BYTES = 1024 * 1024


def split_utf16(s: str, max_units: int) -> list[str]:
    """Pieces of at most `max_units` UTF-16 code units, never split inside a surrogate pair (.NET `SplitUtf16`)."""
    units = s.encode("utf-16-le", "surrogatepass")
    total = len(units) // 2
    parts: list[str] = []
    i = 0
    while i < total:
        n = min(max_units, total - i)
        if i + n < total and 0xD800 <= int.from_bytes(units[2 * (i + n - 1):2 * (i + n)], "little") <= 0xDBFF:
            n -= 1
        parts.append(units[2 * i:2 * (i + n)].decode("utf-16-le", "surrogatepass"))
        i += n
    return parts


def utf16_len(s: str) -> int:
    return len(s) + sum(1 for ch in s if ord(ch) > 0xFFFF)


class InboxDocument:
    """A flat document in a partitioned document store; field values are `str`, `int`, or `bool`."""
    __slots__ = ("pk", "id", "fields", "etag")

    def __init__(self, pk: str, id: str, fields: dict[str, Any], etag: Any) -> None:
        self.pk, self.id, self.fields, self.etag = pk, id, fields, etag

    def str(self, field: str) -> str:
        v = self.fields.get(field)
        return v if isinstance(v, str) else ""

    def int(self, field: str) -> int:
        v = self.fields.get(field)
        if hasattr(v, "value"):
            v = v.value
        if isinstance(v, bool) or v is None:
            return 0
        try:
            return int(v)
        except (TypeError, ValueError):
            return 0

    def bool(self, field: str) -> bool:
        return self.fields.get(field) is True


def filter_matches(fields: dict[str, Any], flt: tuple[str, str, Any]) -> bool:
    """Evaluates one `(field, op, value)` filter the way the Table and Cosmos adapters translate it."""
    name, op, value = flt
    actual = fields.get(name)
    if hasattr(actual, "value") and not isinstance(actual, (str, int)):
        actual = actual.value
    if op == "in":
        return isinstance(actual, str) and actual in value
    if isinstance(value, bool) or isinstance(actual, bool):
        return op == "eq" and isinstance(actual, bool) and isinstance(value, bool) and actual == value
    if isinstance(value, str):
        if not isinstance(actual, str):
            return False
        a: Any = _ordinal(actual)
        b: Any = _ordinal(value)
    else:
        if not isinstance(actual, int):
            return False
        a, b = actual, value
    return {"eq": a == b, "lt": a < b, "le": a <= b, "gt": a > b, "ge": a >= b}[op]


class InboxDocumentStore:
    """Partitioned, ETag-conditional document store a `DocumentInboxStore` runs on (.NET `IInboxDocumentStore`).
    Ops are `("create", id, fields)`, `("replace", id, fields, etag)`, `("upsert", id, fields)`, `("delete", id, etag)`;
    filters are `(field, op, value)` with op `eq`, `lt`, `le`, `gt`, `ge`, or `in`. Single-partition query results are
    ordered by id."""

    def read(self, pk: str, doc_id: str) -> InboxDocument | None:
        raise NotImplementedError

    def query(self, pk: str | None = None, pk_prefix: str | None = None, id_from: str | None = None, id_to: str | None = None,
              filters: tuple[tuple[str, str, Any], ...] = (), take: int | None = None) -> list[InboxDocument]:
        raise NotImplementedError

    def try_batch(self, pk: str, ops: list[tuple]) -> bool:
        """Applies every op atomically within `pk`; False when a precondition fails (exists, ETag, or missing)."""
        raise NotImplementedError


class InMemoryInboxDocumentStore(InboxDocumentStore):
    """Process-local document store with the same ETag and batch semantics (tests and tooling). Like an Azure Table
    entity, a document may hold at most `max_document_bytes` bytes, strings counted as UTF-16."""

    def __init__(self, max_document_bytes: int = AZURE_TABLE_ENTITY_BYTES) -> None:
        self._max_document_bytes = max_document_bytes
        self._docs: dict[tuple[str, str], tuple[dict[str, Any], str]] = {}
        self._etag = 0
        self._lock = threading.Lock()

    def read(self, pk: str, doc_id: str) -> InboxDocument | None:
        with self._lock:
            d = self._docs.get((pk, doc_id))
            return InboxDocument(pk, doc_id, dict(d[0]), d[1]) if d is not None else None

    def query(self, pk=None, pk_prefix=None, id_from=None, id_to=None, filters=(), take=None):
        with self._lock:
            out = []
            for k in sorted(self._docs, key=lambda k: (_ordinal(k[0]), _ordinal(k[1]))):
                fields, etag = self._docs[k]
                if ((pk is None or k[0] == pk) and (pk_prefix is None or k[0].startswith(pk_prefix))
                        and (id_from is None or _ordinal(k[1]) >= _ordinal(id_from))
                        and (id_to is None or _ordinal(k[1]) < _ordinal(id_to))
                        and all(filter_matches(fields, f) for f in filters)):
                    out.append(InboxDocument(k[0], k[1], dict(fields), etag))
                    if take is not None and len(out) >= take:
                        break
            return out

    def try_batch(self, pk: str, ops: list[tuple]) -> bool:
        for op in ops:
            if op[0] in ("create", "replace", "upsert"):
                size = sum(2 * len(k) + (2 * utf16_len(v) if isinstance(v, str) else 8) for k, v in op[2].items())
                if size > self._max_document_bytes:
                    raise RuntimeError(f"Document '{op[1]}' is {size} bytes; the store allows {self._max_document_bytes}.")
        with self._lock:
            for op in ops:
                cur = self._docs.get((pk, op[1]))
                if op[0] == "create" and cur is not None:
                    return False
                if op[0] in ("replace", "delete"):
                    etag = op[3] if op[0] == "replace" else op[2]
                    if cur is None or (etag is not None and etag != cur[1]):
                        return False
            for op in ops:
                if op[0] == "delete":
                    self._docs.pop((pk, op[1]), None)
                else:
                    self._etag += 1
                    self._docs[(pk, op[1])] = (dict(op[2]), f'"{self._etag}"')
            return True


def _hash(s: str) -> str:
    return sha256_hex(s)[:32]


class _LaneDoc:
    __slots__ = ("scope", "key", "head", "tail", "epoch", "blocked", "claimed_by", "claimed_until_ms", "ready_at_ms", "head_id", "etag")

    def __init__(self, scope: str, key: str, head: int, tail: int, epoch: int = 0, blocked: bool = False, claimed_by: str = "",
                 claimed_until_ms: int = 0, ready_at_ms: int = 0, head_id: str = "", etag: Any = None) -> None:
        self.scope, self.key, self.head, self.tail, self.epoch, self.blocked = scope, key, head, tail, epoch, blocked
        self.claimed_by, self.claimed_until_ms, self.ready_at_ms, self.head_id, self.etag = (
            claimed_by, claimed_until_ms, ready_at_ms, head_id, etag)

    @classmethod
    def of(cls, d: InboxDocument) -> _LaneDoc:
        return cls(d.str("scope"), d.str("laneKey"), d.int("head"), d.int("tail"), d.int("epoch"), d.bool("blocked"),
                   d.str("claimedBy"), d.int("claimedUntilMs"), d.int("readyAtMs"), d.str("headId"), d.etag)

    def copy(self, **changes: Any) -> _LaneDoc:
        c = _LaneDoc(self.scope, self.key, self.head, self.tail, self.epoch, self.blocked, self.claimed_by,
                     self.claimed_until_ms, self.ready_at_ms, self.head_id, self.etag)
        for k, v in changes.items():
            setattr(c, k, v)
        return c

    def unclaimed(self, **changes: Any) -> _LaneDoc:
        return self.copy(claimed_by="", claimed_until_ms=0, **changes)

    @property
    def depth(self) -> int:
        return self.tail - self.head + 1 if self.head <= self.tail else 0

    def claim_live(self, now: int) -> bool:
        return bool(self.claimed_by) and self.claimed_until_ms > now

    def claimable(self, now: int) -> bool:
        return (not self.blocked and self.head <= self.tail and bool(self.head_id) and 0 < self.ready_at_ms <= now
                and not self.claim_live(now))

    def fields(self) -> dict[str, Any]:
        return {"kind": "lane", "scope": self.scope, "laneKey": self.key, "head": self.head, "tail": self.tail,
                "epoch": self.epoch, "blocked": self.blocked, "claimedBy": self.claimed_by,
                "claimedUntilMs": self.claimed_until_ms, "readyAtMs": self.ready_at_ms, "headId": self.head_id}


class InboxContendedError(RuntimeError):
    """An inbox operation kept losing ETag races to concurrent writers; the caller may retry."""


class DocumentInboxStore(InboxStore):
    """Durable multi-writer inbox on a partitioned document store, shared with .NET replicas. A lane's lane document,
    slots, and entries live in one of `SHARD_COUNT` shard partitions per scope, so admission, claims, and every fenced
    transition are one ETag-conditional batch; the lane documents of a shard are its ready index. Lane depth is exact;
    scope depth is the sum of lane depths, cached for one second plus local admits (soft). Cross-pod wakeup is a
    one-second claim poll."""

    SHARD_COUNT = 16
    INLINE_PAYLOAD_MAX = 32_768
    """Payload JSON longer than this many UTF-16 code units is stored out of the lane batch, in payload chunks."""
    PAYLOAD_CHUNK_CHARS = 131_072
    """UTF-16 code units per payload chunk: 256 KiB in an Azure Table entity, under 1 MB as escaped Cosmos JSON."""
    _MAX_ATTEMPTS = 64
    _STALE_RESERVATION_MS = 5 * 60 * 1000
    _ORPHAN_PAYLOAD_MS = 60 * 60 * 1000
    capabilities = "durable;multi-writer;poll-wakeup;fifo:strict"
    safety_reconcile_sec = 1.0

    def __init__(self, docs: InboxDocumentStore, clock: Callable[[], float] | None = None) -> None:
        self._docs = docs
        self._clock = clock or time.time
        self._listeners: list[Callable[[str], None]] = []
        self._listeners_lock = threading.Lock()
        self._scope_depth: dict[str, tuple[int, float]] = {}
        self._depth_lock = threading.Lock()

    # ---- layout (identical in .NET DocumentInboxStore) ----

    @staticmethod
    def shard_of(lane_key: str) -> int:
        return int(sha256_hex(lane_key)[0], 16)

    @staticmethod
    def scope_prefix(scope: str) -> str:
        return _hash(scope) + "|"

    @staticmethod
    def shard_pk(scope: str, shard: int) -> str:
        return f"{_hash(scope)}|s{shard:02d}"

    @classmethod
    def lane_pk(cls, scope: str, lane_key: str) -> str:
        return cls.shard_pk(scope, cls.shard_of(lane_key))

    @staticmethod
    def envelope_pk(scope: str, envelope_id: str) -> str:
        return f"{_hash(scope)}|e|{_hash(envelope_id)}"

    @staticmethod
    def receipt_pk(scope: str, receipt_sha256: str) -> str:
        return f"{_hash(scope)}|r|{_hash(receipt_sha256)}"

    @staticmethod
    def output_pk(scope: str, correlation_id: str) -> str:
        return f"{_hash(scope)}|o|{_hash(correlation_id)}"

    @staticmethod
    def secret_pk(scope: str) -> str:
        return f"{_hash(scope)}|k"

    @staticmethod
    def lane_id(lane_key: str) -> str:
        return "l:" + _hash(lane_key)

    @staticmethod
    def slot_id(lane_key: str, seq: int) -> str:
        """Slot ids sort by descending sequence number, so a lane's highest sequence is its first slot."""
        return f"q:{_hash(lane_key)}:{_MAX_LONG - seq:019d}"

    @staticmethod
    def entry_id(envelope_id: str) -> str:
        return "e:" + _hash(envelope_id)

    @staticmethod
    def output_id(envelope_id: str) -> str:
        return "o:" + _hash(envelope_id)

    @staticmethod
    def payload_pk(scope: str, envelope_id: str) -> str:
        """Partition of an envelope's out-of-line payload chunks."""
        return f"{_hash(scope)}|p|{_hash(envelope_id)}"

    @staticmethod
    def output_payload_pk(scope: str, envelope_id: str) -> str:
        """Partition of an output's out-of-line payload chunks (same chunk layout as `payload_pk`)."""
        return f"{_hash(scope)}|op|{_hash(envelope_id)}"

    @staticmethod
    def payload_chunk_id(payload_hash: str, index: int) -> str:
        """Content-addressed, so a retried or duplicate admission rewrites the same chunks."""
        return f"p:{payload_hash}:{index:04d}"

    # ---- helpers ----

    def _now(self) -> int:
        return now_ms(self._clock)

    @classmethod
    def _out_of_line(cls, e: InboxEntry) -> tuple[str, list[str]] | None:
        return cls._out_of_line_payload(e.envelope.payload)

    @classmethod
    def _out_of_line_payload(cls, payload: dict[str, Any]) -> tuple[str, list[str]] | None:
        """The payload's hash and chunks when its JSON is too long to stay in its entry or output document; None when inline."""
        text = serialize_payload(payload)
        if utf16_len(text) <= cls.INLINE_PAYLOAD_MAX:
            return None
        return _hash(text), split_utf16(text, cls.PAYLOAD_CHUNK_CHARS)

    @classmethod
    def _entry_fields(cls, e: InboxEntry) -> dict[str, Any]:
        """An out-of-line payload leaves `envelope.payload` empty in `json` and names its chunks in
        `payloadHash`/`payloadChunks`."""
        payload = cls._out_of_line(e)
        stored = e if payload is None else replace(e, envelope=replace(e.envelope, payload={}))
        return {"kind": "entry", "scope": e.scope, "envelopeId": e.envelope_id, "laneKey": e.lane_key, "laneSeq": e.lane_seq,
                "correlationId": e.envelope.correlation_id, "target": e.envelope.target, "status": e.status,
                "receiptSha256": e.receipt_id_sha256, "bodySha256": e.admission.body_sha256,
                "admittedAtMs": e.admission.admitted_at_ms, "handedOffAtMs": e.handed_off_at_ms or 0,
                "expiresAtMs": e.expires_at_ms or 0, "payloadHash": payload[0] if payload else "",
                "payloadChunks": len(payload[1]) if payload else 0, "json": serialize_entry(stored)}

    def _write_chunks(self, pk: str, payload: tuple[str, list[str]], owner: dict[str, Any]) -> None:
        """Writes an out-of-line payload's chunks (idempotent upserts) before the document that names them. `owner`
        identifies that document: an entry by scope and envelope id, an output also by correlation id and `output = True`."""
        payload_hash, chunks = payload
        for i, data in enumerate(chunks):
            self._docs.try_batch(pk, [("upsert", self.payload_chunk_id(payload_hash, i), {
                **owner, "kind": "payload", "payloadHash": payload_hash, "index": i, "createdAtMs": self._now(), "data": data})])

    def _write_payload(self, e: InboxEntry) -> None:
        """Writes an out-of-line payload's chunks before the admission reserves its envelope id."""
        payload = self._out_of_line(e)
        if payload is not None:
            self._write_chunks(self.payload_pk(e.scope, e.envelope_id), payload, {"scope": e.scope, "envelopeId": e.envelope_id})

    def _drop_chunks(self, pk: str, payload_hash: str) -> None:
        if not payload_hash:
            return
        prefix = f"p:{payload_hash}:"
        for d in self._docs.query(pk=pk, id_from=prefix, id_to=prefix[:-1] + ";"):
            self._docs.try_batch(d.pk, [("delete", d.id, d.etag)])

    def _drop_payload(self, scope: str, envelope_id: str, payload_hash: str) -> None:
        self._drop_chunks(self.payload_pk(scope, envelope_id), payload_hash)

    def _read_chunks(self, pk: str, payload_hash: str, count: int, owner: str) -> str:
        """The JSON of an out-of-line payload, checked against its hash and chunk count."""
        prefix = f"p:{payload_hash}:"
        chunks = self._docs.query(pk=pk, id_from=prefix, id_to=prefix[:-1] + ";")
        text = "".join(c.str("data") for c in chunks)
        if len(chunks) != count or _hash(text) != payload_hash:
            raise ValueError(f"Inbox {owner} has {len(chunks)} of {count} payload chunks.")
        return text

    def _payload_referenced(self, chunk: InboxDocument) -> bool:
        """Whether a payload chunk still belongs to its envelope's stored entry or output."""
        scope, envelope_id = chunk.str("scope"), chunk.str("envelopeId")
        if chunk.bool("output"):
            output = self._docs.read(self.output_pk(scope, chunk.str("correlationId")), self.output_id(envelope_id))
            return output is not None and output.str("payloadHash") == chunk.str("payloadHash")
        index = self._docs.read(self.envelope_pk(scope, envelope_id), "env")
        if index is None:
            return False
        entry = self._docs.read(self.lane_pk(scope, index.str("laneKey")), self.entry_id(envelope_id))
        return entry is not None and entry.str("payloadHash") == chunk.str("payloadHash")

    def _load(self, d: InboxDocument) -> InboxEntry:
        """The entry a document holds, with its out-of-line payload read back and checked against its hash."""
        e = parse_entry(d.str("json"))
        count = d.int("payloadChunks")
        if count == 0:
            return e
        text = self._read_chunks(self.payload_pk(e.scope, e.envelope_id), d.str("payloadHash"), count, f"entry '{e.envelope_id}'")
        return replace(e, envelope=replace(e.envelope, payload=json.loads(text)))

    @staticmethod
    def _slot_fields(e: InboxEntry) -> dict[str, Any]:
        return {"kind": "slot", "scope": e.scope, "laneKey": e.lane_key, "seq": e.lane_seq, "envelopeId": e.envelope_id,
                "open": e.status in _OPEN}

    def _index_fields(self, e: InboxEntry, owner: str) -> dict[str, Any]:
        """`owner` names the admission call that wrote the index, the only one that may drop it again."""
        return {"kind": "env", "scope": e.scope, "envelopeId": e.envelope_id, "laneKey": e.lane_key,
                "bodySha256": e.admission.body_sha256, "receiptSha256": e.receipt_id_sha256, "createdAtMs": self._now(),
                "owner": owner}

    @staticmethod
    def _receipt_fields(e: InboxEntry, owner: str) -> dict[str, Any]:
        return {"kind": "rcpt", "scope": e.scope, "envelopeId": e.envelope_id, "laneKey": e.lane_key,
                "receiptSha256": e.receipt_id_sha256, "owner": owner}

    def _parse(self, d: InboxDocument | None, scope: str, envelope_id: str) -> InboxEntry | None:
        if d is None:
            return None
        e = self._load(d)
        return e if e.scope == scope and e.envelope_id == envelope_id else None

    def _read_lane(self, scope: str, lane_key: str) -> _LaneDoc | None:
        d = self._docs.read(self.lane_pk(scope, lane_key), self.lane_id(lane_key))
        if d is None:
            return None
        lane = _LaneDoc.of(d)
        return lane if lane.scope == scope and lane.key == lane_key else None

    def _read_entry(self, scope: str, lane_key: str, envelope_id: str) -> tuple[InboxEntry | None, Any]:
        d = self._docs.read(self.lane_pk(scope, lane_key), self.entry_id(envelope_id))
        return self._parse(d, scope, envelope_id), (d.etag if d is not None else None)

    def _find(self, scope: str, envelope_id: str) -> tuple[InboxEntry | None, Any]:
        index = self._docs.read(self.envelope_pk(scope, envelope_id), "env")
        if index is None or index.str("scope") != scope or index.str("envelopeId") != envelope_id:
            return None, None
        return self._read_entry(scope, index.str("laneKey"), envelope_id)

    def _max_seq(self, scope: str, lane_key: str) -> int:
        """Highest sequence number a retained slot of the lane still uses, so a recreated lane never reuses one."""
        prefix = f"q:{_hash(lane_key)}:"
        first = self._docs.query(pk=self.lane_pk(scope, lane_key), id_from=prefix, id_to=prefix[:-1] + ";", take=1)
        return first[0].int("seq") if first else 0

    def _advanced(self, lane: _LaneDoc, from_seq: int) -> _LaneDoc:
        """The lane after its head at `from_seq` passed: the next open slot becomes the head, or the lane is emptied."""
        if lane.tail > from_seq:
            slots = self._docs.query(pk=self.lane_pk(lane.scope, lane.key), id_from=self.slot_id(lane.key, lane.tail),
                                     id_to=self.slot_id(lane.key, from_seq), filters=(("open", "eq", True),))
            if slots:
                slot = slots[-1]
                return lane.unclaimed(head=slot.int("seq"), head_id=slot.str("envelopeId"), ready_at_ms=self._now(), blocked=False)
        return self._emptied(lane)

    @staticmethod
    def _emptied(lane: _LaneDoc) -> _LaneDoc:
        return lane.unclaimed(head=lane.tail + 1, head_id="", ready_at_ms=0, blocked=False)

    def _lane_op(self, original: _LaneDoc, updated: _LaneDoc) -> tuple:
        """Writes the lane, or deletes it once it is empty, unblocked, and unclaimed."""
        if updated.head > updated.tail and not updated.blocked and not updated.claimed_by:
            return ("delete", self.lane_id(original.key), original.etag)
        return ("replace", self.lane_id(original.key), updated.fields(), original.etag)

    def _per_shard(self, scope: str, id_from: str, id_to: str, filters: tuple = ()) -> list[InboxDocument]:
        out: list[InboxDocument] = []
        for s in range(self.SHARD_COUNT):
            out.extend(d for d in self._docs.query(pk=self.shard_pk(scope, s), id_from=id_from, id_to=id_to, filters=filters)
                       if d.str("scope") == scope)
        return out

    def _all_lanes(self, scope: str, filters: tuple = ()) -> list[_LaneDoc]:
        return [_LaneDoc.of(d) for d in self._per_shard(scope, "l:", "l;", filters)]

    def _entries(self, scope: str, filters: tuple = ()) -> list[InboxDocument]:
        return self._per_shard(scope, "e:", "e;", filters)

    def _scope_depth_of(self, scope: str, exact: bool = False) -> int:
        if not exact:
            with self._depth_lock:
                cached = self._scope_depth.get(scope)
                if cached is not None and self._clock() - cached[1] < 1.0:
                    return cached[0]
        count = sum(lane.depth for lane in self._all_lanes(scope))
        with self._depth_lock:
            self._scope_depth[scope] = (count, self._clock())
        return count

    def _count_local_admit(self, scope: str) -> None:
        with self._depth_lock:
            cached = self._scope_depth.get(scope)
            if cached is not None:
                self._scope_depth[scope] = (cached[0] + 1, cached[1])

    def _drop_owned_indexes(self, entry: InboxEntry, index: InboxDocument, owner: str) -> None:
        """Drops the reservation this admission call made, ETag-conditionally and receipt first, so an index another
        admission of the same envelope id has since taken over (and may commit against) is left alone."""
        rcpt_pk = self.receipt_pk(entry.scope, entry.receipt_id_sha256)
        rcpt = self._docs.read(rcpt_pk, "rcpt")
        if rcpt is not None and rcpt.str("owner") == owner:
            self._docs.try_batch(rcpt_pk, [("delete", "rcpt", rcpt.etag)])
        self._docs.try_batch(self.envelope_pk(entry.scope, entry.envelope_id), [("delete", "env", index.etag)])

    def _indexes(self, scope: str, envelope_id: str, receipt_sha256: str) -> tuple[InboxDocument | None, InboxDocument | None]:
        """The envelope and receipt index documents of an entry, read while the entry still exists (so before anyone can
        take them over)."""
        env = self._docs.read(self.envelope_pk(scope, envelope_id), "env")
        rcpt = self._docs.read(self.receipt_pk(scope, receipt_sha256), "rcpt")
        return (env if env is not None and env.str("scope") == scope and env.str("envelopeId") == envelope_id else None,
                rcpt if rcpt is not None and rcpt.str("scope") == scope and rcpt.str("envelopeId") == envelope_id else None)

    def _drop_indexes(self, indexes: tuple[InboxDocument | None, InboxDocument | None]) -> None:
        """Drops the indexes of a deleted entry only at the versions read before the delete: a same-id admission that took
        the entryless reservation over in between rewrote them, and keeps them."""
        env, rcpt = indexes
        if env is not None:
            self._docs.try_batch(env.pk, [("delete", "env", env.etag)])
        if rcpt is not None:
            self._docs.try_batch(rcpt.pk, [("delete", "rcpt", rcpt.etag)])

    @staticmethod
    def _contended(what: str) -> InboxContendedError:
        return InboxContendedError(f"Inbox {what} kept conflicting with concurrent writers; retry.")

    # ---- contract ----

    def try_admit(self, entry: InboxEntry, limits: InboxLimits) -> InboxAdmitResult:
        if limits.exact_depth:
            raise NotImplementedError(
                "[ingress].exact_depth = true is not supported on partitioned document inbox stores (azure_table, cosmos); "
                "use postgres, sqlite, json_dir, or in_memory for atomic exact scope quotas.")
        scope = entry.scope
        env_pk = self.envelope_pk(scope, entry.envelope_id)
        pk = self.lane_pk(scope, entry.lane_key)
        owner = uuid.uuid4().hex
        payload_written = False
        for _ in range(self._MAX_ATTEMPTS):
            index = self._docs.read(env_pk, "env")
            if index is not None:
                existing, _etag = self._read_entry(scope, index.str("laneKey"), entry.envelope_id)
                if existing is not None:
                    decision = (InboxAdmitDecision.DUPLICATE if existing.admission.body_sha256 == entry.admission.body_sha256
                                else InboxAdmitDecision.CONFLICT)
                    lane = self._read_lane(scope, existing.lane_key)
                    position = existing.lane_seq - lane.head if InboxStatus.is_open(existing.status) and lane is not None else -1
                    return InboxAdmitResult(decision, existing, position, lane.depth if lane is not None else 0,
                                            self._scope_depth_of(scope))
                # A reservation without an entry: an admission in flight, or one that crashed before its lane write.
                if ((index.str("bodySha256") != entry.admission.body_sha256 or index.str("laneKey") != entry.lane_key)
                        and self._now() - index.int("createdAtMs") < self._STALE_RESERVATION_MS):
                    return InboxAdmitResult(InboxAdmitDecision.CONFLICT, None, -1, 0, self._scope_depth_of(scope))

            lane = self._read_lane(scope, entry.lane_key)
            lane_depth = lane.depth if lane is not None else 0
            scope_depth = self._scope_depth_of(scope, exact=limits.exact_depth)
            if lane_depth >= limits.max_lane_depth or scope_depth >= limits.max_depth:
                if index is not None and index.str("owner") == owner:
                    self._drop_owned_indexes(entry, index, owner)
                decision = InboxAdmitDecision.LANE_FULL if lane_depth >= limits.max_lane_depth else InboxAdmitDecision.SCOPE_FULL
                return InboxAdmitResult(decision, None, -1, lane_depth, scope_depth)
            if not payload_written:
                self._write_payload(entry)
                payload_written = True
            # Reserve the envelope id under this call's owner token: create it, or take over a crashed, stale, or
            # concurrent same-body reservation, so a capacity rejection elsewhere never drops an index this admission uses.
            if index is None:
                if not self._docs.try_batch(env_pk, [("create", "env", self._index_fields(entry, owner))]):
                    continue
            elif index.str("owner") != owner and not self._docs.try_batch(
                    env_pk, [("replace", "env", self._index_fields(entry, owner), index.etag)]):
                continue
            self._docs.try_batch(self.receipt_pk(scope, entry.receipt_id_sha256), [("upsert", "rcpt", self._receipt_fields(entry, owner))])

            tail = lane.tail if lane is not None else self._max_seq(scope, entry.lane_key)
            current = lane if lane is not None else _LaneDoc(scope, entry.lane_key, tail + 1, tail)
            seq = tail + 1
            stored = replace(entry, lane_seq=seq, status=InboxStatus.QUEUED, attempts=0)
            if current.head > current.tail:
                updated = current.copy(head=seq, tail=seq, head_id=entry.envelope_id, ready_at_ms=0 if current.blocked else self._now())
            else:
                updated = current.copy(tail=seq)
            lane_op = (("create", self.lane_id(entry.lane_key), updated.fields()) if lane is None
                       else ("replace", self.lane_id(entry.lane_key), updated.fields(), lane.etag))
            if not self._docs.try_batch(pk, [lane_op, ("create", self.entry_id(entry.envelope_id), self._entry_fields(stored)),
                                             ("create", self.slot_id(entry.lane_key, seq), self._slot_fields(stored))]):
                continue
            self._count_local_admit(scope)
            self._notify(scope)
            return InboxAdmitResult(InboxAdmitDecision.ADMITTED, stored, seq - updated.head, updated.depth, scope_depth + 1)
        raise self._contended("admission")

    def _try_claim(self, lane: _LaneDoc | None, owner: str, lease_sec: float, excluded: set[str]) -> InboxClaim | None:
        for _ in range(8):
            if lane is None:
                return None
            now = self._now()
            if not lane.claimable(now):
                return None
            head, etag = self._read_entry(lane.scope, lane.key, lane.head_id)
            if (head is None or not InboxStatus.is_open(head.status) or head.lane_seq != lane.head
                    or (head.next_attempt_at_ms or 0) > now or head.envelope.target in excluded):
                return None
            claimed = lane.copy(epoch=lane.epoch + 1, claimed_by=owner, claimed_until_ms=now + _ms(lease_sec))
            leased = replace(head, status=InboxStatus.LEASED, attempts=head.attempts + 1, next_attempt_at_ms=None)
            if self._docs.try_batch(self.lane_pk(lane.scope, lane.key), [
                    ("replace", self.lane_id(lane.key), claimed.fields(), lane.etag),
                    ("replace", self.entry_id(head.envelope_id), self._entry_fields(leased), etag)]):
                return InboxClaim(lane.scope, lane.key, lane.head, owner, claimed.epoch, leased)
            lane = self._read_lane(lane.scope, lane.key)
        return None

    def claim_lane_heads(self, scope: str, owner: str, max_count: int, lease_sec: float,
                         excluded_targets: list[str] | None = None) -> list[InboxClaim]:
        if max_count <= 0:
            return []
        now = self._now()
        ready = [lane for lane in self._all_lanes(scope, (("readyAtMs", "gt", 0), ("readyAtMs", "le", now),
                                                         ("claimedUntilMs", "le", now)))
                 if lane.claimable(now)]
        ready.sort(key=lambda lane: (lane.ready_at_ms, _ordinal(lane.key)))
        excluded = set(excluded_targets or [])
        claims: list[InboxClaim] = []
        for lane in ready:
            if len(claims) >= max_count:
                break
            claim = self._try_claim(lane, owner, lease_sec, excluded)
            if claim is not None:
                claims.append(claim)
        return claims

    def try_claim_lane(self, scope: str, lane_key: str, owner: str, lease_sec: float) -> InboxClaim | None:
        return self._try_claim(self._read_lane(scope, lane_key), owner, lease_sec, set())

    def _held(self, claim: InboxClaim) -> tuple[_LaneDoc, InboxEntry, Any] | None:
        lane = self._read_lane(claim.scope, claim.lane_key)
        if lane is None or lane.claimed_by != claim.owner or lane.epoch != claim.epoch or lane.head != claim.seq:
            return None
        head, etag = self._read_entry(claim.scope, claim.lane_key, claim.entry.envelope_id)
        if head is None or head.lane_seq != claim.seq or head.status != InboxStatus.LEASED:
            return None
        return lane, head, etag

    def renew(self, claim: InboxClaim, lease_sec: float) -> bool:
        for _ in range(self._MAX_ATTEMPTS):
            held = self._held(claim)
            if held is None:
                return False
            lane = held[0]
            renewed = lane.copy(claimed_until_ms=self._now() + _ms(lease_sec))
            if self._docs.try_batch(self.lane_pk(claim.scope, claim.lane_key),
                                    [("replace", self.lane_id(claim.lane_key), renewed.fields(), lane.etag)]):
                return True
        raise self._contended("lease renewal")

    def transition(self, claim: InboxClaim, transition: Any) -> bool:
        for _ in range(self._MAX_ATTEMPTS):
            held = self._held(claim)
            if held is None:
                return False
            lane, head, etag = held
            now = self._now()
            t = transition
            if isinstance(t, InboxTransition.HandOff):
                updated = replace(head, status=InboxStatus.HANDED_OFF, outcome=t.outcome, executed_pod=t.executed_pod,
                                  handed_off_at_ms=now, last_error=None)
                nxt = self._advanced(lane, claim.seq)
            elif isinstance(t, InboxTransition.Complete):
                updated = replace(head, status=InboxStatus.COMPLETED, outcome=t.outcome, executed_pod=t.executed_pod,
                                  handed_off_at_ms=now, completed_at_ms=now, expires_at_ms=now + _ms(t.retention_sec), last_error=None)
                nxt = self._advanced(lane, claim.seq)
            elif isinstance(t, InboxTransition.Fail):
                updated = replace(head, status=InboxStatus.FAILED, outcome=t.outcome, last_error=t.error, completed_at_ms=now,
                                  outputs_complete=t.outputs_complete,
                                  expires_at_ms=now + _ms(t.retention_sec))
                nxt = self._advanced(lane, claim.seq)
            elif isinstance(t, InboxTransition.Retry):
                updated = replace(head, status=InboxStatus.QUEUED, next_attempt_at_ms=t.next_attempt_at_ms, last_error=t.error)
                nxt = lane.unclaimed(ready_at_ms=max(1, t.next_attempt_at_ms))
            elif isinstance(t, InboxTransition.Dead):
                updated = replace(head, status=InboxStatus.DEAD, outcome=InboxOutcome.INTERNAL_ERROR, last_error=t.error,
                                  completed_at_ms=now, expires_at_ms=now + _ms(t.retention_sec))
                nxt = lane.unclaimed(blocked=True, ready_at_ms=0) if t.block_lane else self._advanced(lane, claim.seq)
            else:
                raise ValueError(f"Unknown inbox transition {transition!r}")
            ops: list[tuple] = [("replace", self.entry_id(head.envelope_id), self._entry_fields(updated), etag), self._lane_op(lane, nxt)]
            if not InboxStatus.is_open(updated.status):
                ops.append(("upsert", self.slot_id(head.lane_key, head.lane_seq), self._slot_fields(updated)))
            if self._docs.try_batch(self.lane_pk(claim.scope, claim.lane_key), ops):
                self._notify(claim.scope)
                return True
        raise self._contended("transition")

    def release(self, claim: InboxClaim) -> None:
        for _ in range(self._MAX_ATTEMPTS):
            held = self._held(claim)
            if held is None:
                return
            lane, head, etag = held
            if self._docs.try_batch(self.lane_pk(claim.scope, claim.lane_key), [
                    ("replace", self.lane_id(claim.lane_key), lane.unclaimed(ready_at_ms=self._now()).fields(), lane.etag),
                    ("replace", self.entry_id(head.envelope_id), self._entry_fields(replace(head, status=InboxStatus.QUEUED)), etag)]):
                self._notify(claim.scope)
                return
        raise self._contended("release")

    def complete(self, scope: str, envelope_id: str, outputs_complete: bool, retention_sec: float) -> bool:
        for _ in range(self._MAX_ATTEMPTS):
            e, etag = self._find(scope, envelope_id)
            if e is None or e.status != InboxStatus.HANDED_OFF:
                return False
            now = self._now()
            done = replace(e, status=InboxStatus.COMPLETED, outputs_complete=outputs_complete, next_attempt_at_ms=None,
                           completed_at_ms=now, expires_at_ms=now + _ms(retention_sec))
            if self._docs.try_batch(self.lane_pk(scope, e.lane_key), [("replace", self.entry_id(envelope_id), self._entry_fields(done), etag)]):
                return True
        raise self._contended("completion")

    def renew_handoff(self, scope: str, envelope_id: str, lease_sec: float) -> bool:
        for _ in range(self._MAX_ATTEMPTS):
            e, etag = self._find(scope, envelope_id)
            if e is None or e.status != InboxStatus.HANDED_OFF:
                return False
            renewed = replace(e, next_attempt_at_ms=self._now() + _ms(lease_sec))
            if self._docs.try_batch(self.lane_pk(scope, e.lane_key), [("replace", self.entry_id(envelope_id), self._entry_fields(renewed), etag)]):
                return True
        raise self._contended("handoff renewal")

    def get(self, scope: str, envelope_id: str) -> InboxEntry | None:
        return self._find(scope, envelope_id)[0]

    def find_by_receipt(self, scope: str, receipt_id_sha256: str) -> InboxEntry | None:
        index = self._docs.read(self.receipt_pk(scope, receipt_id_sha256), "rcpt")
        if index is None or index.str("scope") != scope or index.str("receiptSha256") != receipt_id_sha256:
            return None
        e, _ = self._read_entry(scope, index.str("laneKey"), index.str("envelopeId"))
        return e if e is not None and e.receipt_id_sha256 == receipt_id_sha256 else None

    def lane_position(self, scope: str, envelope_id: str) -> int | None:
        e, _ = self._find(scope, envelope_id)
        if e is None or not InboxStatus.is_open(e.status):
            return None
        lane = self._read_lane(scope, e.lane_key)
        return e.lane_seq - lane.head if lane is not None else None

    def stats(self, scope: str, top_lanes: int = 10) -> InboxStats:
        lanes = self._all_lanes(scope)
        entries = self._entries(scope, (("status", "in", (InboxStatus.QUEUED, InboxStatus.LEASED, InboxStatus.HANDED_OFF,
                                                         InboxStatus.DEAD)),))
        open_ = [d for d in entries if d.str("status") in _OPEN]
        oldest = max(0.0, (self._now() - min(d.int("admittedAtMs") for d in open_)) / 1000.0) if open_ else 0.0
        top = sorted((lane for lane in lanes if lane.depth > 0), key=lambda lane: (-lane.depth, _ordinal(lane.key)))[:top_lanes]
        return InboxStats(len(open_), oldest, sum(1 for d in entries if d.str("status") == InboxStatus.HANDED_OFF),
                          sum(1 for d in entries if d.str("status") == InboxStatus.DEAD),
                          tuple((lane.key, lane.depth) for lane in top), len(lanes))

    def list_entries(self, scope: str, status: str | None, cursor: str | None, limit: int) -> InboxPage:
        docs = self._entries(scope, (("status", "eq", status),) if status is not None else ())
        page = sorted((d for d in docs if cursor is None or _ordinal(d.str("envelopeId")) > _ordinal(cursor)),
                      key=lambda d: _ordinal(d.str("envelopeId")))[:limit + 1]
        entries = [self._load(d) for d in page[:limit]]
        return InboxPage(entries, entries[-1].envelope_id if len(page) > limit else None)

    @staticmethod
    def _reset(e: InboxEntry) -> InboxEntry:
        return replace(e, status=InboxStatus.QUEUED, attempts=0, next_attempt_at_ms=None, outcome=None, completed_at_ms=None,
                       expires_at_ms=None)

    def requeue(self, scope: str, envelope_id: str) -> bool:
        for _ in range(self._MAX_ATTEMPTS):
            e, etag = self._find(scope, envelope_id)
            if e is None or e.status != InboxStatus.DEAD:
                return False
            lane = self._read_lane(scope, e.lane_key)
            tail = lane.tail if lane is not None else self._max_seq(scope, e.lane_key)
            current = lane if lane is not None else _LaneDoc(scope, e.lane_key, tail + 1, tail)
            if current.blocked and current.head == e.lane_seq:
                reset = self._reset(e)
                updated = current.unclaimed(blocked=False, ready_at_ms=self._now(), head_id=e.envelope_id)
                ops: list[tuple] = [("replace", self.entry_id(envelope_id), self._entry_fields(reset), etag),
                                    ("upsert", self.slot_id(e.lane_key, e.lane_seq), self._slot_fields(reset))]
            else:
                seq = current.tail + 1
                requeued = replace(self._reset(e), lane_seq=seq)
                updated = (current.copy(head=seq, tail=seq, head_id=envelope_id, ready_at_ms=0 if current.blocked else self._now())
                           if current.head > current.tail else current.copy(tail=seq))
                ops = [("replace", self.entry_id(envelope_id), self._entry_fields(requeued), etag),
                       ("delete", self.slot_id(e.lane_key, e.lane_seq), None),
                       ("create", self.slot_id(e.lane_key, seq), self._slot_fields(requeued))]
            ops.append(("create", self.lane_id(e.lane_key), updated.fields()) if lane is None
                       else ("replace", self.lane_id(e.lane_key), updated.fields(), lane.etag))
            if self._docs.try_batch(self.lane_pk(scope, e.lane_key), ops):
                self._notify(scope)
                return True
        raise self._contended("requeue")

    def cancel(self, scope: str, envelope_id: str, retention_sec: float) -> bool:
        for _ in range(self._MAX_ATTEMPTS):
            e, etag = self._find(scope, envelope_id)
            if e is None or e.status != InboxStatus.QUEUED:
                return False
            lane = self._read_lane(scope, e.lane_key)
            if lane is None:
                return False
            is_head = lane.head == e.lane_seq
            now = self._now()
            if is_head and lane.claim_live(now):
                return False
            cancelled = replace(e, status=InboxStatus.CANCELLED, completed_at_ms=now, expires_at_ms=now + _ms(retention_sec))
            nxt = self._advanced(lane, e.lane_seq) if is_head else lane
            if self._docs.try_batch(self.lane_pk(scope, e.lane_key), [
                    ("replace", self.entry_id(envelope_id), self._entry_fields(cancelled), etag),
                    ("upsert", self.slot_id(e.lane_key, e.lane_seq), self._slot_fields(cancelled)),
                    self._lane_op(lane, nxt)]):
                self._notify(scope)
                return True
        raise self._contended("cancel")

    def delete(self, scope: str, envelope_id: str) -> bool:
        for _ in range(self._MAX_ATTEMPTS):
            e, etag = self._find(scope, envelope_id)
            if e is None or not InboxStatus.is_terminal(e.status):
                return False
            lane = self._read_lane(scope, e.lane_key)
            indexes = self._indexes(scope, envelope_id, e.receipt_id_sha256)
            ops: list[tuple] = [("delete", self.entry_id(envelope_id), etag), ("delete", self.slot_id(e.lane_key, e.lane_seq), None)]
            if lane is not None and lane.blocked and lane.head == e.lane_seq:
                ops.append(self._lane_op(lane, self._advanced(lane, e.lane_seq)))
            if self._docs.try_batch(self.lane_pk(scope, e.lane_key), ops):
                self._drop_indexes(indexes)
                payload = self._out_of_line(e)
                self._drop_payload(scope, envelope_id, payload[0] if payload else "")
                self._notify(scope)
                return True
        raise self._contended("delete")

    def append_output(self, scope: str, output: InboxOutput) -> None:
        """Like an entry's, an output payload too long for one document goes to chunks first, named by
        `payloadHash`/`payloadChunks`."""
        payload = self._out_of_line_payload(output.payload)
        if payload is not None:
            self._write_chunks(self.output_payload_pk(scope, output.envelope_id), payload, {
                "scope": scope, "envelopeId": output.envelope_id, "correlationId": output.correlation_id, "output": True})
        stored = output if payload is None else replace(output, payload={})
        self._docs.try_batch(self.output_pk(scope, output.correlation_id), [("create", self.output_id(output.envelope_id), {
            "kind": "output", "scope": scope, "envelopeId": output.envelope_id, "correlationId": output.correlation_id,
            "emittedAtMs": output.emitted_at_ms, "payloadHash": payload[0] if payload else "",
            "payloadChunks": len(payload[1]) if payload else 0, "json": serialize_output(stored)})])

    def _load_output(self, d: InboxDocument) -> InboxOutput:
        output = parse_output(d.str("json"))
        count = d.int("payloadChunks")
        if count == 0:
            return output
        text = self._read_chunks(self.output_payload_pk(d.str("scope"), output.envelope_id), d.str("payloadHash"), count,
                                 f"output '{output.envelope_id}'")
        return replace(output, payload=json.loads(text))

    def list_outputs(self, scope: str, correlation_id: str, since_ms: int) -> list[InboxOutput]:
        docs = self._docs.query(pk=self.output_pk(scope, correlation_id), id_from="o:", id_to="o;",
                                filters=(("emittedAtMs", "ge", since_ms),))
        outputs = [self._load_output(d) for d in docs if d.str("scope") == scope and d.str("correlationId") == correlation_id]
        return sorted(outputs, key=lambda o: (o.emitted_at_ms, _ordinal(o.envelope_id)))

    def sweep_handed_off(self, scope: str, older_than_sec: float, retention_sec: float) -> int:
        now = self._now()
        swept = 0
        for d in self._entries(scope, (("status", "eq", InboxStatus.HANDED_OFF), ("handedOffAtMs", "le", now - _ms(older_than_sec)))):
            e = self._load(d)
            if e.status != InboxStatus.HANDED_OFF or (e.next_attempt_at_ms is not None and e.next_attempt_at_ms > now):
                continue
            done = replace(e, status=InboxStatus.COMPLETED, outputs_complete=False, next_attempt_at_ms=None, completed_at_ms=now,
                           expires_at_ms=now + _ms(retention_sec))
            if self._docs.try_batch(d.pk, [("replace", d.id, self._entry_fields(done), d.etag)]):
                swept += 1
        return swept

    def purge_expired(self, output_retention_sec: float, max_count: int) -> int:
        now = self._now()
        removed = 0
        for d in self._docs.query(filters=(("kind", "eq", "entry"), ("expiresAtMs", "gt", 0), ("expiresAtMs", "le", now)), take=max_count):
            if removed >= max_count:
                break
            e = parse_entry(d.str("json"))
            if not InboxStatus.is_terminal(e.status):
                continue
            if e.status == InboxStatus.DEAD:
                lane = self._read_lane(e.scope, e.lane_key)
                if lane is not None and lane.blocked and lane.head == e.lane_seq:
                    continue
            indexes = self._indexes(e.scope, e.envelope_id, e.receipt_id_sha256)
            if not self._docs.try_batch(d.pk, [("delete", d.id, d.etag), ("delete", self.slot_id(e.lane_key, e.lane_seq), None)]):
                continue
            self._drop_indexes(indexes)
            self._drop_payload(e.scope, e.envelope_id, d.str("payloadHash"))
            removed += 1
        if removed < max_count:
            cutoff = now - _ms(output_retention_sec)
            for d in self._docs.query(filters=(("kind", "eq", "output"), ("emittedAtMs", "le", cutoff)), take=max_count - removed):
                if self._docs.try_batch(d.pk, [("delete", d.id, d.etag)]):
                    self._drop_chunks(self.output_payload_pk(d.str("scope"), d.str("envelopeId")), d.str("payloadHash"))
                    removed += 1
        if removed < max_count:
            # Chunks no stored entry references: written by an admission that then lost a conflict or crashed.
            cutoff = now - self._ORPHAN_PAYLOAD_MS
            for d in self._docs.query(filters=(("kind", "eq", "payload"), ("createdAtMs", "le", cutoff)), take=max_count - removed):
                if not self._payload_referenced(d) and self._docs.try_batch(d.pk, [("delete", d.id, d.etag)]):
                    removed += 1
        return removed

    def delete_scope(self, scope: str) -> int:
        """Deleted org: every entry, lane, output, and the scope secret are purged; returns how many open entries ended."""
        open_count = len(self._entries(scope, (("status", "in", _OPEN),)))
        for d in self._docs.query(pk_prefix=self.scope_prefix(scope)):
            if d.str("scope") == scope:
                self._docs.try_batch(d.pk, [("delete", d.id, None)])
        with self._depth_lock:
            self._scope_depth.pop(scope, None)
        self._notify(scope)
        return open_count

    def get_scope_secret(self, scope: str) -> bytes:
        for _ in range(self._MAX_ATTEMPTS):
            d = self._docs.read(self.secret_pk(scope), "secret")
            if d is not None:
                return base64.b64decode(d.str("secret"))
            self._docs.try_batch(self.secret_pk(scope), [("create", "secret", {
                "kind": "secret", "scope": scope, "secret": base64.b64encode(secrets.token_bytes(32)).decode("ascii")})])
        raise self._contended("scope secret")

    def start_wakeup_listener(self, on_ready: Callable[[str], None]) -> Callable[[], None]:
        with self._listeners_lock:
            self._listeners.append(on_ready)

        def unsubscribe() -> None:
            with self._listeners_lock:
                if on_ready in self._listeners:
                    self._listeners.remove(on_ready)

        return unsubscribe

    def _notify(self, scope: str) -> None:
        with self._listeners_lock:
            listeners = list(self._listeners)
        for cb in listeners:
            try:
                cb(scope)
            except Exception:
                pass
