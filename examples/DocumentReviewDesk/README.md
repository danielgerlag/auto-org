# DocumentReviewDesk

End-to-end example demonstrating first-class `.aorg` `File` and `List<File>` attachments with **Microsoft Foundry** across `.NET` (MAF), `Python` (LangGraph), and `aorg-server`.

## What it shows

- Deterministic actor metadata checks (`req.document.size_bytes > 0`, `req.document.sha256`, `size(req.attachments)`).
- Claim-check storage in `[files]` (`local` filesystem store) — raw bytes never enter envelopes or actor state.
- Automatic multimodal grounding on Foundry (`application/pdf` invoice, `image/png` receipt, inline `text/csv` line items).
- Agent-created response files via built-in `create_file` (`review-report.md`), correlation file handle pinning, and actor digest verification (`require res.document_sha == doc_sha`) before emitting `ReviewCompleted -> External`.

## Core workflow (`desk.aorg`)

```aorg
msg ReviewRequest(case_id: Id, document: File, attachments: List<File>)
msg ReviewCompleted(case_id: Id, document_sha: Hash, summary: Str, report: File)

actor IntakeActor keyed_by(case_id: Id) {
  state { doc_sha: Hash = "" attachment_count: Int = 0 completed: Bool = false }

  on req: ReviewRequest from External {
    require req.document.size_bytes > 0
    doc_sha = req.document.sha256
    attachment_count = size(req.attachments)
    emit ReviewRequest(req.case_id, req.document, req.attachments) -> DocumentReviewer
  }

  on res: ReviewCompleted from DocumentReviewer {
    require res.document_sha == doc_sha
    completed = true
    emit ReviewCompleted(res.case_id, res.document_sha, res.summary, res.report) -> External
  }
}
```

## Run (.NET MAF)

```bash
dotnet run --project examples/DocumentReviewDesk/maf
```

## Run (Python LangGraph)

```bash
# Export verified bundle once (already committed or regenerate from .NET)
dotnet run --project examples/DocumentReviewDesk/maf -- --export-bundle examples/DocumentReviewDesk/langgraph/desk.orgir.json

python examples/DocumentReviewDesk/langgraph/app.py
```

## Run via `aorg-server` (HTTP `/v1/files` + `multipart/form-data`)

```bash
dotnet run --project src/maf/AutoOrg.Server -- \
  --spec examples/DocumentReviewDesk/desk.aorg \
  --bindings examples/DocumentReviewDesk/bindings/aorg.dev.toml \
  --port 8080

# Single-request multipart ingress (using the checked-in sample files):
curl -X POST http://127.0.0.1:8080/v1/ingress/IntakeActor/ReviewRequest \
  -H 'Prefer: wait=60' \
  -F 'envelope={"correlationId":"CASE-HTTP","payload":{"case_id":"CASE-HTTP"}}' \
  -F 'document=@examples/DocumentReviewDesk/sample-files/invoice-042.pdf;type=application/pdf' \
  -F 'attachments=@examples/DocumentReviewDesk/sample-files/line-items.csv;type=text/csv' \
  -F 'attachments=@examples/DocumentReviewDesk/sample-files/receipt-stamp.png;type=image/png'

# Then download the generated Markdown report using the `report.id` from the response:
curl -fsS http://127.0.0.1:8080/v1/files/<report_id>
```
