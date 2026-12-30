"""Unit and HTTP integration tests for `.aorg` `File` descriptors, `FileStore`, bindings, and `OrgHttpIngressServer`."""
from __future__ import annotations

import json
from pathlib import Path
import urllib.error
import urllib.parse
import urllib.request
import uuid

import pytest

from autoorg_core.bindings import FileStoreBindingEntry, IngressBindingEntry, OrgBindingsValidationError, parse_bindings
from autoorg_core.file_store import (
    FileStoreError,
    InMemoryFileStore,
    LocalFileStore,
    OrgFile,
    compute_sha256_hex,
    create_file_store,
)
from autoorg_core.ingress import OrgHttpIngressServer
from autoorg_core.value_types import OrgValueTypeError, coerce_payload, coerce_return_value


def test_org_file_and_value_types_validation():
    messages = {
        "SubmitDoc": {
            "name": "SubmitDoc",
            "fields": [
                {"name": "id", "typeName": "Id"},
                {"name": "invoice", "typeName": "File"},
                {"name": "extras", "typeName": "List<File>"},
                {"name": "note", "typeName": "Option<File>"},
            ],
        }
    }
    f = OrgFile("file_1", "a" * 64, "application/pdf", 512, "inv.pdf")
    coerced = coerce_payload(messages, "SubmitDoc", {
        "id": "k1",
        "invoice": f,
        "extras": [f.to_dict()],
        "note": None,
    })
    assert coerced["invoice"] == f.to_dict()
    assert coerced["extras"] == [f.to_dict()]
    assert coerced["note"] is None

    # Invalid MIME rejected
    with pytest.raises(OrgValueTypeError):
        coerce_payload(messages, "SubmitDoc", {
            "id": "k1",
            "invoice": {"id": "file_1", "sha256": "abc", "media_type": "invalid", "size_bytes": 10},
            "extras": [],
            "note": None,
        })

    # Invalid return value rejected
    with pytest.raises(OrgValueTypeError):
        coerce_return_value("Tool.op", "File", {"id": "file_1"})

    assert coerce_return_value("Tool.op", "File", f) == f.to_dict()


def test_bindings_files_section_validation():
    parse_bindings({
        "files": {
            "backend": "local",
            "path": "./files",
            "max_bytes": 1024,
            "max_model_bytes": 512,
            "ttl_hours": 2.5,
            "allowed_media_types": ["application/pdf", "text/*"],
        }
    })
    with pytest.raises(OrgBindingsValidationError):
        parse_bindings({"files": {"max_bytes": 0}})
    with pytest.raises(OrgBindingsValidationError):
        parse_bindings({"files": {"allowed_media_types": [""]}})


def test_file_stores_in_memory_and_local(tmp_path: Path):
    stores = [
        InMemoryFileStore(max_bytes=64, max_model_bytes=32, allowed_media_types=["application/pdf", "text/*"]),
        LocalFileStore(tmp_path / "files", max_bytes=64, max_model_bytes=32, allowed_media_types=["application/pdf", "text/*"]),
    ]
    for store in stores:
        data = b"col1,col2\n1,2\n"
        desc = store.put_bytes("OrgA", data, "text/csv", "../../dir/data.csv")
        assert desc.filename == "data.csv"
        assert desc.sha256 == compute_sha256_hex(data)
        assert store.stat("OrgA", desc.id) == desc
        assert store.stat("OrgB", desc.id) is None

        loaded = store.read_bytes("OrgA", desc.id)
        assert loaded is not None and loaded[1] == data

        with pytest.raises(FileStoreError) as exc_big:
            store.put_bytes("OrgA", b"x" * 65, "application/pdf", "big.pdf")
        assert exc_big.value.kind == "too_large"

        with pytest.raises(FileStoreError) as exc_mime:
            store.put_bytes("OrgA", b"123", "image/png", "pic.png")
        assert exc_mime.value.kind == "unsupported_media_type"

        assert store.delete("OrgA", desc.id) is True
        assert store.stat("OrgA", desc.id) is None


class _MiniEngine:
    def __init__(self, files):
        self.files = files
        self.file_scope = "FileHttpOrg"
        self.bundle = {"orgName": "FileHttpOrg", "lawSha256": "deadbeef"}
        self.ir = {
            "name": "FileHttpOrg",
            "actors": [{"name": "EchoActor", "handlers": [{"handlerKind": "message", "msgType": "UploadDocs", "allowedSources": ["External"]}]}],
            "agents": [],
            "roles": [],
            "roleTasks": [],
            "messages": [
                {
                    "name": "UploadDocs",
                    "fields": [
                        {"name": "req_id", "typeName": "Id"},
                        {"name": "primary", "typeName": "File"},
                        {"name": "extras", "typeName": "List<File>"},
                    ],
                }
            ],
        }
        self.received: list[tuple[str, str, str, dict]] = []

    def submit_external(self, corr_id, sender, target, msg_type, payload, envelope_id=None, **_kwargs):
        self.received.append((corr_id, target, msg_type, payload))
        return {}


def test_python_http_ingress_files_and_multipart(tmp_path: Path):
    store = create_file_store(FileStoreBindingEntry("local", str(tmp_path / "f"), max_bytes=4096))
    eng = _MiniEngine(store)
    srv = OrgHttpIngressServer(eng, host="127.0.0.1", port=0, inbox_binding=IngressBindingEntry(inbox="off"))
    srv.start()
    try:
        base = f"http://127.0.0.1:{srv.port}"

        # 1. Raw upload to POST /v1/files + download via GET /v1/files/{id}
        pdf = b"%PDF-1.7 python raw"
        req = urllib.request.Request(
            f"{base}/v1/files",
            data=pdf,
            headers={"Content-Type": "application/pdf", "X-Filename": "py.pdf"},
            method="POST",
        )
        with urllib.request.urlopen(req) as resp:
            assert resp.status == 201
            desc = json.loads(resp.read().decode("utf-8"))
        assert desc["filename"] == "py.pdf"
        assert desc["sha256"] == compute_sha256_hex(pdf)

        with urllib.request.urlopen(f"{base}/v1/files/{desc['id']}") as dl:
            assert dl.status == 200
            assert dl.headers.get("Content-Type") == "application/pdf"
            assert dl.read() == pdf

        # 1b. Unicode filename upload & download uses RFC 5987 filename* without UnicodeEncodeError
        uni_req = urllib.request.Request(
            f"{base}/v1/files?filename={urllib.parse.quote('請求書.pdf')}",
            data=b"%PDF-unicode",
            headers={"Content-Type": "application/pdf"},
            method="POST",
        )
        with urllib.request.urlopen(uni_req) as uresp:
            assert uresp.status == 201
            udesc = json.loads(uresp.read().decode("utf-8"))
        assert udesc["filename"] == "請求書.pdf"
        with urllib.request.urlopen(f"{base}/v1/files/{udesc['id']}") as udl:
            assert udl.status == 200
            assert udl.read() == b"%PDF-unicode"
            assert "filename*=UTF-8''" in (udl.headers.get("Content-Disposition") or "")

        # 2. Multipart convenience ingress on POST /v1/ingress/EchoActor/UploadDocs
        boundary = f"----aorg-{uuid.uuid4().hex}"
        env_json = json.dumps({"correlationId": "c-mp", "payload": {"req_id": "r1"}}).encode("utf-8")
        body = (
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="envelope"\r\n'
            f"Content-Type: application/json\r\n\r\n"
        ).encode("utf-8") + env_json + (
            f"\r\n--{boundary}\r\n"
            f'Content-Disposition: form-data; name="primary"; filename="main.pdf"\r\n'
            f"Content-Type: application/pdf\r\n\r\n"
        ).encode("utf-8") + b"%PDF-main" + (
            f"\r\n--{boundary}\r\n"
            f'Content-Disposition: form-data; name="extras"; filename="a.txt"\r\n'
            f"Content-Type: text/plain\r\n\r\n"
            f"extra-1\r\n"
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="extras"; filename="b.txt"\r\n'
            f"Content-Type: text/plain\r\n\r\n"
            f"extra-2\r\n"
            f"--{boundary}--\r\n"
        ).encode("utf-8")

        mp_req = urllib.request.Request(
            f"{base}/v1/ingress/EchoActor/UploadDocs",
            data=body,
            headers={"Content-Type": f"multipart/form-data; boundary={boundary}"},
            method="POST",
        )
        with urllib.request.urlopen(mp_req) as resp:
            assert resp.status == 202

        assert len(eng.received) == 1
        corr, target, mtype, payload = eng.received[0]
        assert corr == "c-mp" and target == "EchoActor" and mtype == "UploadDocs"
        assert payload["primary"]["filename"] == "main.pdf"
        assert len(payload["extras"]) == 2
        with urllib.request.urlopen(f"{base}/v1/files/{payload['primary']['id']}") as dl2:
            assert dl2.read() == b"%PDF-main"
            assert "attachment" in (dl2.headers.get("Content-Disposition") or "")

        # 3. Spoofed internal sender inside multipart envelope must be rejected (403) before storing files
        spoof_env = json.dumps({"sender": "EchoActor", "payload": {"req_id": "r-spoof"}}).encode("utf-8")
        spoof_body = (
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="envelope"\r\n'
            f"Content-Type: application/json\r\n\r\n"
        ).encode("utf-8") + spoof_env + (
            f"\r\n--{boundary}\r\n"
            f'Content-Disposition: form-data; name="primary"; filename="spoof.pdf"\r\n'
            f"Content-Type: application/pdf\r\n\r\n"
            f"%PDF-spoof\r\n--{boundary}--\r\n"
        ).encode("utf-8")
        spoof_req = urllib.request.Request(
            f"{base}/v1/ingress/EchoActor/UploadDocs",
            data=spoof_body,
            headers={"Content-Type": f"multipart/form-data; boundary={boundary}"},
            method="POST",
        )
        with pytest.raises(urllib.error.HTTPError) as exc_spoof:
            urllib.request.urlopen(spoof_req)
        assert exc_spoof.value.code == 403
        assert len(eng.received) == 1
    finally:
        srv.stop()


def test_role_task_file_validation_and_compaction_safety():
    from autoorg_core.compaction import _format_transcript, estimate_messages_tokens
    from autoorg_core.file_store import sanitize_filename
    from autoorg_core.role_tasks import compute_response_sha256, validate_role_task_response

    assert sanitize_filename('bad";name.pdf') == "badname.pdf"

    ir = {"enums": []}
    task = {
        "name": "SignContract",
        "responseFields": [
            {"name": "approved", "typeName": "Bool", "isOptional": False},
            {"name": "signed_pdf", "typeName": "File", "isOptional": False},
            {"name": "exhibits", "typeName": "List<File>", "isOptional": False},
        ],
    }
    f = OrgFile("file_sig", "b" + "1" * 63, "application/pdf", 2048, "signed.pdf").to_dict()
    ok, coerced, err = validate_role_task_response(ir, task, {"approved": True, "signed_pdf": f, "exhibits": [f]})
    assert ok and not err
    h1 = compute_response_sha256(task, coerced)
    assert len(h1) == 64

    # Changing filename or shifting ':' between id and sha256 changes the length-prefixed digest
    f_renamed = OrgFile("file_sig", "b" + "1" * 63, "application/pdf", 2048, "other.pdf").to_dict()
    _, coerced_r, _ = validate_role_task_response(ir, task, {"approved": True, "signed_pdf": f_renamed, "exhibits": [f_renamed]})
    assert compute_response_sha256(task, coerced_r) != h1

    f_shifted = OrgFile("file_sig:b", "1" * 63, "application/pdf", 2048, "signed.pdf").to_dict()
    _, coerced_s, _ = validate_role_task_response(ir, task, {"approved": True, "signed_pdf": f_shifted, "exhibits": [f_shifted]})
    assert compute_response_sha256(task, coerced_s) != h1

    # Non-loopback host requires admin_token; multipart signing binds attachment bytes & metadata
    from autoorg_core.ingress import SignedRoleTaskVerifier, _is_loopback_host
    assert _is_loopback_host("127.0.0.1") and _is_loopback_host("localhost") and not _is_loopback_host("0.0.0.0")
    s1 = SignedRoleTaskVerifier.compute_multipart_signing_body('{"a":1}', [("doc", "a.pdf", "application/pdf", 4, "aa")])
    s2 = SignedRoleTaskVerifier.compute_multipart_signing_body('{"a":1}', [("doc", "a.pdf", "application/pdf", 4, "bb")])
    assert s1 != s2

    ok_bad, _, _ = validate_role_task_response(ir, task, {"approved": True, "signed_pdf": "nope", "exhibits": []})
    assert not ok_bad

    # Compaction token estimation & transcript formatting must not dump raw bytes from file_bytes blocks
    big_bytes = b"\x00\xff" * 100_000
    msgs = [{
        "role": "user",
        "content": [
            {"type": "text", "text": "Inspect PDF"},
            {"type": "file_bytes", "media_type": "application/pdf", "filename": "huge.pdf", "bytes": big_bytes},
        ],
    }]
    assert estimate_messages_tokens(msgs) < 2000
    transcript = _format_transcript(msgs)
    assert "huge.pdf" in transcript and len(transcript) < 500
