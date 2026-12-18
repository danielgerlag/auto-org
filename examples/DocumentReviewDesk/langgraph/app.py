"""
DocumentReviewDesk — Python LangGraph + Microsoft Foundry example.
Runs the exact same verified `desk.orgir.json` and `bindings/aorg.dev.toml` as the .NET MAF example.
"""
from __future__ import annotations

from pathlib import Path

from autoorg import AutoOrgLangGraphEngine


def main() -> None:
    here = Path(__file__).parent
    sample_dir = here.parent / "sample-files"
    engine = AutoOrgLangGraphEngine.from_files(
        bundle_path=here / "desk.orgir.json",
        bindings_path=here.parent / "bindings" / "aorg.dev.toml",
    )

    doc_file = engine.files.put_bytes(engine.file_scope, (sample_dir / "invoice-042.pdf").read_bytes(), "application/pdf", "invoice-042.pdf")
    csv_file = engine.files.put_bytes(engine.file_scope, (sample_dir / "line-items.csv").read_bytes(), "text/csv", "line-items.csv")
    png_file = engine.files.put_bytes(engine.file_scope, (sample_dir / "receipt-stamp.png").read_bytes(), "image/png", "receipt-stamp.png")
    print(f"Uploaded invoice={doc_file.id} ({doc_file.size_bytes} B), csv={csv_file.id}, png={png_file.id}")

    engine.submit_external(
        "CASE-042-PY",
        "External",
        "IntakeActor",
        "ReviewRequest",
        {
            "case_id": "CASE-042-PY",
            "document": doc_file.to_dict(),
            "attachments": [csv_file.to_dict(), png_file.to_dict()],
        },
    )

    print("\nFlight log:")
    for ev in [f for f in engine.flight_log if f["correlation_id"] == "CASE-042-PY"]:
        print(f"  • {ev['event_kind']:<24} | {ev['principal']:<26} | {ev['detail']}")

    outs = [o for o in engine.external_outputs if o["correlation_id"] == "CASE-042-PY"]
    if not outs:
        raise RuntimeError("Expected ReviewCompleted output to External.")
    payload = outs[-1]["payload"]
    print(f"\nSummary: {payload['summary']}")
    report = payload["report"]
    loaded = engine.files.read_bytes(engine.file_scope, report["id"])
    assert loaded is not None
    print(f"\n--- Generated Report: {report['filename']} ({report['id']}, sha256={report['sha256'][:12]}...) ---")
    print(loaded[1].decode("utf-8"))


if __name__ == "__main__":
    main()
