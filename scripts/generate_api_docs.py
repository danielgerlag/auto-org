#!/usr/bin/env python3
"""
Generate VitePress Markdown SDK API Reference pages for both .NET and Python SDKs.
Zero external dependencies (Python 3 stdlib only).

Outputs:
  docs/api/index.md
  docs/api/dotnet/<assembly>.md
  docs/api/python/autoorg-core.md
  docs/api/python/autoorg-langgraph.md
"""
from __future__ import annotations

import ast
import re
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
OUT_ROOT = REPO_ROOT / "docs" / "api"

DOTNET_ASSEMBLIES: list[tuple[str, str, str]] = [
    ("AutoOrg.Core", "src/core/AutoOrg.Core", "Parser, AST, static analyzer, OrgStepKernel, OrgBundle, bindings, and migrations."),
    ("AutoOrg.Verify", "src/core/AutoOrg.Verify", "BFS model checker, Z3 SMT decision verifier, TLA+ emitter, induction prover, and ProofCertifier."),
    ("AutoOrg.Runtime", "src/core/AutoOrg.Runtime", "Provider-neutral OrgRuntimeConfig, memory/actor/thread/file stores, sandboxes, ingress, and declarative tools."),
    ("AutoOrg.Runtime.Maf", "src/maf/AutoOrg.Runtime.Maf", "Microsoft Agent Framework host (`OrgFabricEngine`), harness middleware, compaction, and typed contract bridge."),
    ("AutoOrg.Runtime.Foundry", "src/maf/AutoOrg.Runtime.Foundry", "Microsoft Foundry chat/responses/judge driver."),
    ("AutoOrg.Runtime.CopilotSdk", "src/maf/AutoOrg.Runtime.CopilotSdk", "GitHub Copilot SDK harness (`CopilotSdkDriver`, BYOK)."),
    ("AutoOrg.Runtime.Bedrock", "src/maf/AutoOrg.Runtime.Bedrock", "Amazon Bedrock Converse model and constrained-token judge driver."),
    ("AutoOrg.Runtime.Vertex", "src/maf/AutoOrg.Runtime.Vertex", "Google Vertex AI Gemini `generateContent` model, judge, and embedding driver."),
    ("AutoOrg.Runtime.OpenRouter", "src/maf/AutoOrg.Runtime.OpenRouter", "OpenRouter chat, judge, and embedding driver."),
    ("AutoOrg.Runtime.GitHubCopilot", "src/maf/AutoOrg.Runtime.GitHubCopilot", "GitHub Copilot direct chat/responses model driver."),
    ("AutoOrg.Runtime.Orleans", "src/maf/AutoOrg.Runtime.Orleans", "Microsoft Orleans distributed actor grain host (`OrleansOrgHost`)."),
]

PYTHON_PACKAGES: list[tuple[str, str, str, str]] = [
    (
        "autoorg-core",
        "autoorg_core",
        "src/python/autoorg-core/autoorg_core",
        "Framework-agnostic Plane 1 Python core: step kernel, bundle verification, bindings, compaction, stores, sandboxes, ingress, and simulator.",
    ),
    (
        "autoorg-langgraph",
        "autoorg",
        "src/langgraph/autoorg",
        "LangGraph runtime engine (`AutoOrgLangGraphEngine`), Deep Agents harness, and Foundry / Bedrock / Vertex / OpenRouter / GitHub Copilot drivers.",
    ),
]


def _md_escape(text: str) -> str:
    return text.replace("<", "&lt;").replace(">", "&gt;").replace("{", "&#123;").replace("}", "&#125;")


def _clean_xml_doc(lines: list[str]) -> str:
    raw = " ".join(line.lstrip("/").strip() for line in lines)
    m = re.search(r"<summary>(.*?)</summary>", raw, re.DOTALL)
    summary = m.group(1) if m else raw
    summary = re.sub(r"<see\s+cref=\"(?:[A-Z]:)?([^\"]+)\"\s*/>", r"`\1`", summary)
    summary = re.sub(r"<c>(.*?)</c>", r"`\1`", summary)
    summary = re.sub(r"<[^>]+>", " ", summary)
    summary = re.sub(r"\s+", " ", summary).strip()
    return summary


# ---------------------------------------------------------------------------
# .NET C# API extractor (source-based, fast, deterministic)
# ---------------------------------------------------------------------------

_CS_TYPE_RE = re.compile(
    r"^\s*public\s+(?:(?:sealed|abstract|static|partial|readonly|ref)\s+)*"
    r"(class|record\s+struct|record|interface|enum|struct)\s+"
    r"([A-Za-z_][A-Za-z0-9_]*(?:<[^>]+>)?)"
)

_CS_METHOD_RE = re.compile(
    r"^\s*public\s+(?:(?:static|virtual|override|async|abstract|new|sealed)\s+)*"
    r"([A-Za-z0-9_?<>,.\[\]\s\(\)]+?)\s+([A-Za-z_][A-Za-z0-9_]*(?:<[^>]+>)?)\s*\(([^)]*)\)"
)

_CS_PROP_RE = re.compile(
    r"^\s*public\s+(?:(?:static|virtual|override|abstract|new|sealed|required)\s+)*"
    r"([A-Za-z0-9_?<>,.\[\]]+)\s+([A-Za-z_][A-Za-z0-9_]*)\s*(?:\{|=>)"
)


def _extract_cs_file(path: Path) -> list[dict]:
    text = path.read_text(encoding="utf-8", errors="replace")
    lines = text.splitlines()
    ns_match = re.search(r"^\s*namespace\s+([A-Za-z0-9_.]+)", text, re.MULTILINE)
    namespace = ns_match.group(1) if ns_match else ""

    types: list[dict] = []
    doc_buf: list[str] = []
    current_type: dict | None = None
    brace_depth = 0
    type_depth = -1

    for idx, line in enumerate(lines):
        stripped = line.strip()
        if stripped.startswith("///"):
            doc_buf.append(stripped)
            continue

        open_count = line.count("{")
        close_count = line.count("}")

        if current_type is None or brace_depth <= type_depth:
            tm = _CS_TYPE_RE.match(line)
            if tm and not stripped.startswith("//"):
                kind, name = tm.group(1), tm.group(2)
                summary = _clean_xml_doc(doc_buf) if doc_buf else ""
                doc_buf = []
                # Capture primary constructor parameters if present on same/next lines
                sig = stripped.split("{")[0].strip().rstrip(";")
                current_type = {
                    "kind": kind,
                    "name": name,
                    "namespace": namespace,
                    "summary": summary,
                    "signature": sig,
                    "file": path.relative_to(REPO_ROOT).as_posix(),
                    "members": [],
                }
                types.append(current_type)
                type_depth = brace_depth
                brace_depth += open_count - close_count
                if open_count == 0 and stripped.endswith(";"):
                    current_type = None
                    type_depth = -1
                continue
        elif current_type is not None and brace_depth == type_depth + 1:
            if not stripped.startswith("//") and not stripped.startswith("["):
                mm = _CS_METHOD_RE.match(line)
                if mm and mm.group(2) not in ("if", "for", "foreach", "while", "switch", "catch", "using", "lock"):
                    ret = re.sub(r"\s+", " ", mm.group(1)).strip()
                    mname = mm.group(2)
                    params = re.sub(r"\s+", " ", mm.group(3)).strip()
                    if ret not in ("class", "record", "interface", "struct", "enum"):
                        current_type["members"].append(
                            {
                                "kind": "method",
                                "sig": f"{ret} {mname}({params})",
                                "summary": _clean_xml_doc(doc_buf) if doc_buf else "",
                            }
                        )
                        doc_buf = []
                else:
                    pm = _CS_PROP_RE.match(line)
                    if pm and pm.group(1) not in ("return", "throw", "new", "class", "record", "interface", "enum", "struct"):
                        current_type["members"].append(
                            {
                                "kind": "property",
                                "sig": f"{pm.group(1)} {pm.group(2)}",
                                "summary": _clean_xml_doc(doc_buf) if doc_buf else "",
                            }
                        )
                        doc_buf = []

        if stripped and not stripped.startswith("[") and not stripped.startswith("///"):
            doc_buf = []

        brace_depth += open_count - close_count
        if current_type is not None and brace_depth <= type_depth:
            current_type = None
            type_depth = -1

    return types


def generate_dotnet_docs() -> list[tuple[str, str, int]]:
    out_dir = OUT_ROOT / "dotnet"
    out_dir.mkdir(parents=True, exist_ok=True)
    index_rows: list[tuple[str, str, int]] = []

    for asm_name, rel_dir, desc in DOTNET_ASSEMBLIES:
        src_dir = REPO_ROOT / rel_dir
        all_types: list[dict] = []
        for cs in sorted(src_dir.rglob("*.cs")):
            if any(part in ("obj", "bin") for part in cs.parts):
                continue
            all_types.extend(_extract_cs_file(cs))

        # Deduplicate partial classes by (namespace, name)
        merged: dict[tuple[str, str], dict] = {}
        for t in all_types:
            key = (t["namespace"], t["name"])
            if key not in merged:
                merged[key] = t
            else:
                if not merged[key]["summary"] and t["summary"]:
                    merged[key]["summary"] = t["summary"]
                merged[key]["members"].extend(t["members"])

        ordered = sorted(merged.values(), key=lambda x: (x["namespace"], x["name"]))
        slug = asm_name.lower().replace(".", "-")
        lines = [
            "---",
            f"title: {asm_name} (.NET API)",
            f"description: Public .NET API reference for {asm_name}.",
            "---",
            "",
            f"# `{asm_name}`",
            "",
            f"{desc}",
            "",
            f"*Auto-generated from `{rel_dir}/` ({len(ordered)} public types).*",
            "",
        ]

        for t in ordered:
            lines.append(f"## `{t['name']}`")
            lines.append("")
            meta = f"`{t['kind']}` in `{t['namespace']}` · `{t['file']}`" if t["namespace"] else f"`{t['kind']}` · `{t['file']}`"
            lines.append(meta)
            lines.append("")
            if t["summary"]:
                lines.append(_md_escape(t["summary"]))
                lines.append("")
            lines.append("```csharp")
            lines.append(t["signature"])
            lines.append("```")
            lines.append("")
            if t["members"]:
                seen_sigs: set[str] = set()
                lines.append("| Member | Summary |")
                lines.append("| :--- | :--- |")
                for m in t["members"]:
                    if m["sig"] in seen_sigs:
                        continue
                    seen_sigs.add(m["sig"])
                    sig_escaped = m["sig"].replace("|", "\\|")
                    sum_escaped = _md_escape(m["summary"]).replace("|", "\\|")
                    lines.append(f"| `{sig_escaped}` | {sum_escaped} |")
                lines.append("")

        (out_dir / f"{slug}.md").write_text("\n".join(lines).rstrip() + "\n", encoding="utf-8")
        index_rows.append((asm_name, f"/api/dotnet/{slug}", len(ordered)))

    return index_rows


# ---------------------------------------------------------------------------
# Python API extractor (stdlib `ast`, zero runtime imports)
# ---------------------------------------------------------------------------

def _fmt_args(args: ast.arguments) -> str:
    parts: list[str] = []
    pos_args = args.posonlyargs + args.args
    num_defaults = len(args.defaults)
    default_offset = len(pos_args) - num_defaults
    for i, a in enumerate(pos_args):
        s = a.arg
        if a.annotation is not None:
            s += f": {ast.unparse(a.annotation)}"
        if i >= default_offset:
            s += f" = {ast.unparse(args.defaults[i - default_offset])}"
        parts.append(s)
    if args.vararg:
        s = f"*{args.vararg.arg}"
        if args.vararg.annotation:
            s += f": {ast.unparse(args.vararg.annotation)}"
        parts.append(s)
    elif args.kwonlyargs:
        parts.append("*")
    for a, d in zip(args.kwonlyargs, args.kw_defaults):
        s = a.arg
        if a.annotation is not None:
            s += f": {ast.unparse(a.annotation)}"
        if d is not None:
            s += f" = {ast.unparse(d)}"
        parts.append(s)
    if args.kwarg:
        s = f"**{args.kwarg.arg}"
        if args.kwarg.annotation:
            s += f": {ast.unparse(args.kwarg.annotation)}"
        parts.append(s)
    return ", ".join(parts)


def _first_doc_paragraph(node: ast.AST) -> str:
    doc = ast.get_docstring(node) or ""
    if not doc:
        return ""
    first = doc.strip().split("\n\n")[0]
    return re.sub(r"\s+", " ", first).strip()


def generate_python_docs() -> list[tuple[str, str, int]]:
    out_dir = OUT_ROOT / "python"
    out_dir.mkdir(parents=True, exist_ok=True)
    index_rows: list[tuple[str, str, int]] = []

    for pkg_name, import_name, rel_dir, desc in PYTHON_PACKAGES:
        src_dir = REPO_ROOT / rel_dir
        total_symbols = 0
        lines = [
            "---",
            f"title: {pkg_name} (Python API)",
            f"description: Public Python API reference for {pkg_name} ({import_name}).",
            "---",
            "",
            f"# `{pkg_name}` (`{import_name}`)",
            "",
            desc,
            "",
            f"*Auto-generated from `{rel_dir}/`.*",
            "",
        ]

        for py_file in sorted(src_dir.glob("*.py")):
            if py_file.name.startswith("_"):
                continue
            tree = ast.parse(py_file.read_text(encoding="utf-8", errors="replace"), filename=str(py_file))
            mod_name = f"{import_name}.{py_file.stem}"
            classes = [n for n in tree.body if isinstance(n, ast.ClassDef) and not n.name.startswith("_")]
            funcs = [
                n for n in tree.body
                if isinstance(n, (ast.FunctionDef, ast.AsyncFunctionDef)) and not n.name.startswith("_")
            ]
            if not classes and not funcs:
                continue

            lines.append(f"## `{mod_name}`")
            lines.append("")
            mod_doc = _first_doc_paragraph(tree)
            if mod_doc:
                lines.append(_md_escape(mod_doc))
                lines.append("")

            for cls in classes:
                total_symbols += 1
                bases = ", ".join(ast.unparse(b) for b in cls.bases)
                sig = f"class {cls.name}({bases})" if bases else f"class {cls.name}"
                lines.append(f"### `{cls.name}`")
                lines.append("")
                cls_doc = _first_doc_paragraph(cls)
                if cls_doc:
                    lines.append(_md_escape(cls_doc))
                    lines.append("")
                lines.append("```python")
                lines.append(sig)
                lines.append("```")
                lines.append("")
                methods = [
                    m for m in cls.body
                    if isinstance(m, (ast.FunctionDef, ast.AsyncFunctionDef))
                    and (m.name == "__init__" or not m.name.startswith("_"))
                ]
                if methods:
                    lines.append("| Method | Summary |")
                    lines.append("| :--- | :--- |")
                    for m in methods:
                        prefix = "async " if isinstance(m, ast.AsyncFunctionDef) else ""
                        ret = f" -> {ast.unparse(m.returns)}" if m.returns else ""
                        msig = f"{prefix}{m.name}({_fmt_args(m.args)}){ret}".replace("|", "\\|")
                        mdoc = _md_escape(_first_doc_paragraph(m)).replace("|", "\\|")
                        lines.append(f"| `{msig}` | {mdoc} |")
                    lines.append("")

            if funcs:
                lines.append("### Functions")
                lines.append("")
                lines.append("| Function | Summary |")
                lines.append("| :--- | :--- |")
                for fn in funcs:
                    total_symbols += 1
                    prefix = "async " if isinstance(fn, ast.AsyncFunctionDef) else ""
                    ret = f" -> {ast.unparse(fn.returns)}" if fn.returns else ""
                    fsig = f"{prefix}{fn.name}({_fmt_args(fn.args)}){ret}".replace("|", "\\|")
                    fdoc = _md_escape(_first_doc_paragraph(fn)).replace("|", "\\|")
                    lines.append(f"| `{fsig}` | {fdoc} |")
                lines.append("")

        (out_dir / f"{pkg_name}.md").write_text("\n".join(lines).rstrip() + "\n", encoding="utf-8")
        index_rows.append((pkg_name, f"/api/python/{pkg_name}", total_symbols))

    return index_rows


def generate_index(dotnet_rows: list[tuple[str, str, int]], python_rows: list[tuple[str, str, int]]) -> None:
    lines = [
        "---",
        "title: SDK API Reference",
        "description: Auto-generated .NET 10 and Python 3.12 API reference for auto-org.",
        "---",
        "",
        "# SDK API Reference",
        "",
        "Complete public API reference auto-generated from the `.NET 10` and `Python 3.12` SDK sources. For task-oriented walkthroughs, see the [.NET SDK (MAF) guide](/maf-guide) and [Python SDK (LangGraph) guide](/langgraph-guide).",
        "",
        "## .NET 10 Packages",
        "",
        "| Assembly | Public types |",
        "| :--- | ---: |",
    ]
    for name, link, count in dotnet_rows:
        lines.append(f"| [`{name}`]({link}) | {count} |")

    lines += [
        "",
        "## Python 3.12 Packages",
        "",
        "| Package | Public classes & functions |",
        "| :--- | ---: |",
    ]
    for name, link, count in python_rows:
        lines.append(f"| [`{name}`]({link}) | {count} |")

    (OUT_ROOT / "index.md").write_text("\n".join(lines).rstrip() + "\n", encoding="utf-8")


def main() -> None:
    OUT_ROOT.mkdir(parents=True, exist_ok=True)
    dotnet_rows = generate_dotnet_docs()
    python_rows = generate_python_docs()
    generate_index(dotnet_rows, python_rows)
    total_dn = sum(c for _, _, c in dotnet_rows)
    total_py = sum(c for _, _, c in python_rows)
    print(f"Generated SDK API docs: {len(dotnet_rows)} .NET assemblies ({total_dn} types), {len(python_rows)} Python packages ({total_py} symbols)")


if __name__ == "__main__":
    main()
