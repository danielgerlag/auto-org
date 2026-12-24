#!/usr/bin/env python3
"""Exercise the documented offline examples without modifying their inputs."""
from __future__ import annotations

import argparse
import ast
from collections import Counter
from dataclasses import asdict, dataclass
import json
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import tomllib


ROOT = Path(__file__).resolve().parents[1]
OFFLINE_APPS = ("ExternContractGate", "SelfTuningFraudDesk")


@dataclass
class Result:
    name: str
    status: str
    command: list[str]
    output: str


def documentation_blocks(root: Path) -> list[dict]:
    """Inventory tracked docs only, including quoted/indented Markdown fences."""
    tracked = subprocess.run(
        ["git", "ls-files", "*.md"], cwd=root, text=True, capture_output=True, check=True,
    )
    blocks = []
    for name in tracked.stdout.splitlines():
        if not (name.startswith("docs/") or name.startswith("skills/") or Path(name).name.lower() == "readme.md"):
            continue
        fence = None
        for line_number, line in enumerate((root / name).read_text(encoding="utf-8").splitlines(), 1):
            match = re.match(r"^\s*(?:>\s*)?(`{3,}|~{3,})(.*)$", line)
            if fence is None:
                if match:
                    fence = (match[1], match[2].strip(), line_number, [])
            elif match and match[1][0] == fence[0][0] and len(match[1]) >= len(fence[0]) and not match[2].strip():
                language = fence[1]
                blocks.append({
                    "source": f"{name}:{fence[2]}",
                    "language": language,
                    "status": "illustrative-output" if language in ("text", "mermaid", "") else "needs-context-verification",
                    "code": "\n".join(fence[3]),
                })
                fence = None
            else:
                fence[3].append(re.sub(r"^\s*>\s?", "", line) if line.lstrip().startswith(">") else line)
        if fence is not None:
            raise ValueError(f"{name}:{fence[2]}: unterminated code fence")
    return blocks


class Verifier:
    def __init__(self, work: Path, python: str, timeout: int, configuration: str = "Debug"):
        self.work = work.resolve()
        self.python = python
        self.timeout = timeout
        self.configuration = configuration
        self.cli = [
            "dotnet", "run", "--no-build", "--configuration", configuration,
            "--project", str(ROOT / "src/core/AutoOrg.Cli"), "--",
        ]
        self.results: list[Result] = []

    def run(self, name: str, command: list[str], *, expected: tuple[str, ...] = (), code: int = 0) -> bool:
        try:
            process = subprocess.Popen(
                command, cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                text=True, encoding="utf-8", errors="replace", start_new_session=True,
            )
        except OSError as error:
            self.results.append(Result(name, "failed", command, str(error)))
            print(f"[FAIL] {name}: {error}", flush=True)
            return False
        try:
            output, _ = process.communicate(timeout=self.timeout)
        except subprocess.TimeoutExpired:
            if os.name == "nt":
                process.kill()
            else:
                os.killpg(process.pid, signal.SIGKILL)
            output, _ = process.communicate()
            output += f"\nTimed out after {self.timeout}s"
            passed = False
        else:
            missing = [text for text in expected if text not in output]
            passed = process.returncode == code and not missing
            if missing:
                output += f"\nMissing expected output: {missing}"
        self.results.append(Result(name, "passed" if passed else "failed", command, output))
        print(f"[{'PASS' if passed else 'FAIL'}] {name}", flush=True)
        if not passed:
            print(output[-8000:], flush=True)
        return passed

    def blocked(self, name: str, reason: str) -> None:
        self.results.append(Result(name, "blocked", [], reason))
        print(f"[BLOCKED] {name}: {reason}", flush=True)

    def verify_specs(self) -> None:
        tracked = subprocess.run(
            ["git", "ls-files", "examples/**/*.aorg"], cwd=ROOT, text=True, capture_output=True, check=True,
        )
        negative_specs = {
            "examples/MiniSoftwareFactory/flawed-factory.aorg": ("HashIntegrityInProd",),
            "examples/MissionControlShowcase/samples/bad-invariant-violation.aorg": ("WalletSafety",),
            "examples/MissionControlShowcase/samples/bad-irreversible-return.aorg": ("AORG012",),
            "examples/MissionControlShowcase/samples/bad-policy-violation.aorg": ("AORG001",),
            "examples/MissionControlShowcase/samples/bad-syntax.aorg": ("Expected",),
            "examples/VerificationWalkthrough/01-static-firewall-fail.aorg": ("AORG001",),
            "examples/VerificationWalkthrough/03-invariant-fail.aorg": ("WalletSafety",),
            "examples/VerificationWalkthrough/06-outbox-return-fail.aorg": ("AORG012",),
        }
        # Pass plain `verify`, but fail once `--refine-domains` (needs an SMT solver) adds boundary values.
        refined_negative_specs = {
            "examples/VerificationWalkthrough/08-domain-blind-spot.aorg": ("[DOMAIN] CardSafety", "NeverOverdrawn"),
        }
        for spec in (ROOT / name for name in tracked.stdout.splitlines()):
            relative = spec.relative_to(ROOT).as_posix()
            # These modules are checked through the two composed Order Flow specs.
            if relative.startswith("examples/EnterpriseOrderFlow/domains/"):
                continue
            if relative in refined_negative_specs:
                self.run(f"refined-counterexample:{relative}", self.cli + ["verify", str(spec), "--refine-domains"],
                         expected=refined_negative_specs[relative], code=1)
            if relative in negative_specs:
                self.run(f"counterexample:{relative}", self.cli + ["verify", str(spec)],
                         expected=negative_specs[relative], code=1)
                continue
            induction_only = (ROOT / "examples/Conservation/transfer.aorg",
                              ROOT / "examples/VerificationWalkthrough/10-cross-actor-invariant.aorg")
            backend = ["--backend", "induction"] if spec in induction_only else []
            if not self.run(f"verify:{relative}", self.cli + ["verify", str(spec), *backend],
                            expected=("[OK]",)):
                continue
            output = self.work / f"{spec.parent.name}-{spec.stem}.orgir.json"
            if not self.run(f"bundle:{relative}", self.cli + ["build", str(spec), "-o", str(output), *backend]):
                continue
            built = json.loads(output.read_bytes())
            shipped = list(spec.parent.rglob(f"{spec.stem}.orgir.json"))
            for bundle in shipped:
                existing = json.loads(bundle.read_bytes())
                fields = ("contractSha256", "lawSha256")
                differences = [field for field in fields if existing[field] != built[field]]
                self.results.append(Result(
                    f"shipped-bundle:{bundle.relative_to(ROOT)}",
                    "failed" if differences else "passed", [],
                    f"Different hashes: {differences}" if differences else "Contract and law hashes match the rebuilt spec.",
                ))
            for language in ("python", "csharp"):
                self.run(f"contracts:{relative}:{language}", self.cli + [
                    "contracts", str(spec), "--lang", language,
                    "-o", str(self.work / f"{spec.parent.name}-{spec.stem}.{language}"),
                ])

    def learning_curve(self) -> None:
        levels = ROOT / "examples/learning-curve"
        for prefix, expected in (
            ("01", ("EXTERNAL_OUT",)),
            ("02", ("ROLE_TASK_RESPONDED", "OUTBOX_IRREVERSIBLE_CALL", "MOCK_OK(PayoutApi.transfer")),
            ("05", ("EXTERN_FN_CALL", "OUTBOX_IRREVERSIBLE_CALL", "MOCK_OK(RefundApi.refund_card")),
        ):
            spec = next(levels.glob(f"{prefix}-*.aorg"))
            self.run(f"offline-run:level-{prefix}", self.cli + [
                "run", str(spec), "--mock-tools", "--auto-approve",
            ], expected=expected)
        for prefix, before, after, expected in (
            ("01", "<= 50", "< 50", ("AORG010", "CheckLimit", "amount_usd=50")),
            ("02", "call PayoutApi.transfer(", "let r = call PayoutApi.transfer(", ("AORG012",)),
            ("05", "    stash_until initialized\n", "    require initialized\n", ("EveryCancellationSettles",)),
        ):
            source = next(levels.glob(f"{prefix}-*.aorg")).read_text(encoding="utf-8")
            if before not in source:
                raise ValueError(f"Level {prefix} no longer contains documented mutation {before!r}")
            mutated = self.work / f"broken-{prefix}.aorg"
            mutated.write_text(source.replace(before, after, 1), encoding="utf-8")
            self.run(f"try-breaking-it:level-{prefix}", self.cli + ["verify", str(mutated)],
                     expected=expected, code=1)

    def build_apps(self) -> None:
        for project in sorted((ROOT / "examples").glob("*/maf/*.csproj")):
            self.run(f"build:{project.parent.parent.name}",
                     ["dotnet", "build", str(project), "--configuration", self.configuration,
                      "--nologo", "--verbosity", "quiet"])

    def app_command(self, name: str, runtime: str) -> list[str]:
        if runtime == "dotnet":
            return ["dotnet", "run", "--no-build", "--configuration", self.configuration,
                    "--project", str(ROOT / "examples" / name / "maf")]
        return [self.python, str(ROOT / "examples" / name / "langgraph/app.py")]

    def offline_apps(self, runtime: str) -> None:
        self.run(f"extern-rollback:{runtime}", self.app_command("ExternContractGate", runtime),
                 expected=("refund_usd=120", "ENSURES_VIOLATION", "PaymentApi total calls still=1"))
        self.self_learning(runtime)

    def self_learning(self, runtime: str) -> None:
        example = self.work / runtime / "SelfTuningFraudDesk"
        shutil.copytree(ROOT / "examples/SelfTuningFraudDesk", example,
                        ignore=shutil.ignore_patterns("bin", "obj", "data", "__pycache__"))
        spec = str(example / "fraud-desk.aorg")
        bindings = str(example / "bindings/aorg.dev.toml")
        base = self.app_command("SelfTuningFraudDesk", runtime)
        app = base + (["--"] if runtime == "dotnet" else [])
        if not self.run(f"fraud-baseline:{runtime}", app + ["--bindings", bindings],
                        expected=("Charges settled (primary only): 6 | Quarantine staged: 2",)):
            return
        self.run(f"replay:{runtime}", self.cli + [
            "replay", str(example / "langgraph/fraud-desk.orgir.json"),
            str(example / "data/flight.jsonl"),
        ], expected=("0 invariant violations",))
        curate = self.cli + ["curate", spec, "--bindings", bindings, "--store", "FraudPlaybook"]
        self.run(f"curate-list:{runtime}", curate + ["--list"], expected=("2 staged",))
        self.run(f"curate-approve:{runtime}", curate + ["--approve", "0"])
        self.run(f"curate-reject:{runtime}", curate + ["--reject", "0"])
        self.run(f"curate-empty:{runtime}", curate + ["--list"], expected=("0 staged",))
        learn = self.cli + [
            "learn", spec, "--trace", str(example / "data/flight.jsonl"),
            "--bindings", bindings,
        ]
        if not self.run(f"learn:{runtime}", learn + [
            "--out", str(example / "data/candidate-tunables.toml"),
        ], expected=("66.7%", "100.0%", "Zero violations: True")):
            return
        self.run(f"shadow:{runtime}", app + [
            "--bindings", str(example / "bindings/aorg.shadow.toml"),
        ], expected=("shadow=DIVERGED", "Charges settled (primary only): 6"))
        self.run(f"shadow-report:{runtime}", self.cli + [
            "shadow-report", str(example / "data/shadow-diff.jsonl"),
        ], expected=("25.0%",))
        self.run(f"learn-approval-required:{runtime}", learn + ["--apply"],
                 expected=("Promotion requires human approval",), code=1)
        self.run(f"learn-approved:{runtime}", learn + ["--apply", "--approved-by", "RiskLead"])
        if '"FraudRoute#0" = 0.45' not in Path(bindings).read_text():
            self.results.append(Result(f"promoted-threshold:{runtime}", "failed", [],
                                       "Expected the approved candidate threshold 0.45 in bindings."))

    def cli_workflows(self) -> None:
        enterprise = ROOT / "examples/EnterpriseOrderFlow"
        self.run("enterprise-simulate", self.cli + [
            "simulate", str(enterprise / "order-flow.aorg"),
            "--bindings", str(enterprise / "bindings/aorg.dev.toml"),
        ], expected=("200",))
        self.run("enterprise-migrate", self.cli + [
            "diff", str(enterprise / "order-flow.aorg"), str(enterprise / "order-flow-v2.aorg"),
        ], expected=("MIGRATION_SAFE",))
        for target in ("maf", "langgraph"):
            scaffold = self.work / target
            if self.run(f"init:{target}", self.cli + ["init", str(scaffold), "--target", target]):
                self.run(f"init-verify:{target}", self.cli + ["verify", str(scaffold / "specs/org.aorg")],
                         expected=("[OK]",))
        self.run("conformance-export", self.cli + [
            "conformance", str(ROOT / "examples/SimpleSupportDesk/desk.aorg"),
            "-o", str(self.work / "desk.conformance.json"),
        ])
        self.run("tck-dotnet", self.cli + ["certify", "--builtin", "dotnet"])

    def kernel_snippet(self, blocks: list[dict]) -> bool:
        snippet = next(block["code"] for block in blocks
                       if block["source"].startswith("docs/testing.md:") and block["language"] == "csharp")
        project = self.work / "kernel-snippet"
        if not self.run("kernel-snippet-setup", [
            "dotnet", "new", "console", "--framework", "net10.0", "-o", str(project), "--no-restore",
        ]):
            return False
        if not self.run("kernel-snippet-references", [
            "dotnet", "add", str(project), "reference", str(ROOT / "tests/AutoOrg.Tests/AutoOrg.Tests.csproj"),
        ]):
            return False
        (project / "Program.cs").write_text("using AutoOrg.Core;\nusing AutoOrg.Runtime;\nusing Xunit;\n" + snippet)
        return self.run("kernel-snippet:docs/testing.md", [
            "dotnet", "run", "--configuration", self.configuration, "--project", str(project),
        ])

    def adapter_snippets(self, blocks: list[dict]) -> None:
        selected = [
            block for block in blocks if block["language"] == "csharp"
            and any(f"class {name}" in block["code"] for name in (
                "StripePaymentApiTool", "BillingExterns", "TeamsOrWebhookRoleTaskHandler", "ProrationExternDispatcher",
            ))
        ]
        project = self.work / "adapter-snippets"
        if not self.run("adapter-snippets-setup", [
            "dotnet", "new", "console", "--framework", "net10.0", "-o", str(project), "--no-restore",
        ]):
            return
        if not self.run("adapter-snippets-references", [
            "dotnet", "add", str(project), "reference",
            str(ROOT / "tests/AutoOrg.Tests/AutoOrg.Tests.csproj"),
            str(ROOT / "examples/SimpleSupportDesk/maf/SimpleSupportDesk.csproj"),
        ]):
            return
        harness = r"""
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using SimpleSupportDesk.Contracts;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

var ctx = new OrgCallContext("T-DOC", "RefundDesk", "doc-idempotency-key");
var argsByName = new Dictionary<string, object?> { ["captured_usd"] = 100, ["elapsed_days"] = 5, ["days_used"] = 5 };
Assert.Equal(75, await new BillingExterns().InvokeAsync("calc_prorated_refund", ctx, argsByName));
Assert.Equal(50, await new ProrationExternDispatcher().InvokeAsync("calc_prorated_refund", ctx, argsByName));
await Assert.ThrowsAsync<KeyNotFoundException>(() => new BillingExterns().InvokeAsync("unknown", ctx, argsByName));
var handler = new PaymentHandler();
using var http = new HttpClient(handler) { BaseAddress = new Uri("https://payment.invalid") };
var tool = TypedContractBridge.AdaptTool<IPaymentApiTool>(new StripePaymentApiTool(http));
await tool.InvokeAsync("issue_refund", ctx, new Dictionary<string, object?> { ["ticket_id"] = "T-DOC", ["amount_usd"] = 80 });
Assert.Equal(1, handler.Calls);
var roleTask = await new TeamsOrWebhookRoleTaskHandler(new RoleTaskInbox()).AssignRoleTaskAsync(
    new RoleTaskRequest("T-DOC", "RefundDesk", "Manager", "ApproveRefund", "hash",
        new Dictionary<string, object?>()));
Assert.Equal(true, roleTask.Response["approved"]);
Assert.Equal("manager@example.com", roleTask.PrincipalId);

sealed class PaymentHandler : HttpMessageHandler
{
    public int Calls { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++;
        Assert.Equal("doc-idempotency-key", Assert.Single(request.Headers.GetValues("Idempotency-Key")));
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        Assert.Equal(8000, body.RootElement.GetProperty("amountCents").GetInt32());
        return new HttpResponseMessage(HttpStatusCode.OK);
    }
}
public interface IRoleTaskInbox
{
    Task<SignedRoleTaskReply> WaitForSignedResponseAsync(string role, string taskName, string correlationId, string boundHash, CancellationToken ct);
}
public record SignedRoleTaskReply(IReadOnlyDictionary<string, object?> Fields, string EntraUserPrincipalName, string Comment);
sealed class RoleTaskInbox : IRoleTaskInbox
{
    public Task<SignedRoleTaskReply> WaitForSignedResponseAsync(string role, string taskName, string correlationId, string boundHash, CancellationToken ct)
    {
        Assert.Equal("Manager", role);
        Assert.Equal("ApproveRefund", taskName);
        Assert.Equal("T-DOC", correlationId);
        Assert.Equal("hash", boundHash);
        return Task.FromResult(new SignedRoleTaskReply(
            new Dictionary<string, object?> { ["approved"] = true },
            "manager@example.com", "Approved"));
    }
}
"""
        classes = "\n".join(re.sub(r"^using [^\n]+\n", "", block["code"], flags=re.MULTILINE) for block in selected)
        (project / "Program.cs").write_text(harness + classes)
        passed = self.run("csharp-documentation-adapters", [
            "dotnet", "run", "--configuration", self.configuration, "--project", str(project),
        ])
        for block in selected:
            block["status"] = "executed" if passed else "failed"
            block["execution_context"] = "Generated support-desk contracts, recording HTTP handler, local signed-inbox fixture."

    def snippets(self, blocks: list[dict]) -> None:
        for index, block in enumerate(blocks):
            language, source, code = block["language"], block["source"], block["code"]
            try:
                if language == "python":
                    ast.parse(code)
                elif language == "toml":
                    tomllib.loads(code)
                elif language == "json" and not ("//" in code or "..." in code):
                    json.loads(code)
                else:
                    continue
            except (SyntaxError, ValueError) as error:
                block["status"] = "failed"
                self.results.append(Result(f"snippet-syntax:{source}", "failed", [], str(error)))
            else:
                block["status"] = "syntax-only"
        tutorial = [b for b in blocks if b["language"] == "aorg" and b["source"].startswith("docs/language-tutorial.md:")]
        if tutorial:
            spec = self.work / "tutorial.aorg"
            spec.write_text("\n\n".join(b["code"] for b in tutorial), encoding="utf-8")
            passed = self.run("tutorial:language", self.cli + ["verify", str(spec)], expected=("[OK]",))
            for block in tutorial:
                block["status"] = "verified" if passed else "failed"
        # The reference demonstrates imports and skills with placeholder GitHub repositories.
        # Resolve the local library as written and use offline files for the placeholder URLs.
        shared = self.work / "shared"
        shared.mkdir(exist_ok=True)
        for block in blocks:
            if block["language"] == "aorg" and block["code"].startswith("// shared/controls.aorg\n"):
                (shared / "controls.aorg").write_text(block["code"], encoding="utf-8")
        (shared / "common.aorg").write_text("lib Common\n", encoding="utf-8")
        skills = self.work / "skills"
        skills.mkdir(exist_ok=True)
        (skills / "code-review.md").write_text("Review the proposed change.\n", encoding="utf-8")
        shared_skills = shared / "skills"
        shared_skills.mkdir(exist_ok=True)
        (shared_skills / "code-review.md").write_text("Review the proposed change.\n", encoding="utf-8")
        declarations: dict[str, list[str]] = {}
        for index, block in enumerate(blocks):
            if block["language"] != "aorg":
                continue
            code, source = block["code"], block["source"]
            if block in tutorial:
                continue
            if "github:org/" in code:
                code = code.replace("github:org/aorg-libs/common.aorg@v1.2.0", "./shared/common.aorg")
                code = code.replace("github:org/agent-skills/triage/SKILL.md@main", "./skills/code-review.md")
                block["execution_context"] = "Placeholder GitHub URLs replaced by local library and skill fixtures."
            # A reference page can build on a decision, message, role, or enum introduced in an earlier fence.
            prior = declarations.setdefault(source.rsplit(":", 1)[0], [])
            if code.lstrip().startswith(("decision ", "enum ")):
                prior.append(code)
            elif re.search(r"^\s*org ", code, re.MULTILINE) and source.startswith("skills/"):
                for line in code.splitlines():
                    if line.lstrip().startswith(("msg ", "role ", "enum ")):
                        prior.append(line)
                m_dec = re.search(r"decision\s+\w+\([^)]*\)[^{]*\{[^}]*\}", code, re.S)
                if m_dec:
                    prior.append(m_dec.group(0))
            elif not re.search(r"^\s*(org|lib) ", code, re.MULTILINE):
                for declaration in prior:
                    tokens = declaration.split()
                    name = tokens[1].split("(")[0] if len(tokens) > 1 else ""
                    if name and re.search(rf"\b{re.escape(name)}\b", code):
                        code = declaration + "\n" + code
            if re.search(r'domain \w+ from "\./domains/', code):
                domains = self.work / "domains"
                if not domains.exists():
                    shutil.copytree(ROOT / "examples/EnterpriseOrderFlow/domains", domains)
            if re.search(r'import "\.\./\.\./libs/', code):
                code = code.replace("../../libs/", str(ROOT / "libs") + "/")
            if re.search(r"^\s*lib ", code, re.MULTILINE):
                library = shared / "controls.aorg"
                library.write_text(code, encoding="utf-8")
                code = 'import "./shared/controls.aorg"\norg DocumentationSnippet'
            if not re.search(r"^\s*(org|lib) ", code, re.MULTILINE):
                stripped = re.sub(r"^\s*//[^\n]*", "", code, flags=re.MULTILINE).lstrip()
                if stripped.startswith(("let ", "if ", "require ", "assign ", "call ", "emit ", "do ", "match ")) \
                        or re.match(r"\w+\s*\+?=", stripped):
                    code = "actor Demo[id: Id] { on req: Request from Client {\n" + code + "\n} }"
                elif stripped.startswith(("on ", "action ", "state ")):
                    code = "actor Demo[id: Id] {\n" + code + "\n}"
                elif stripped.startswith(("invariant ", "for ", "temporal ", "effect ", "input ", "bounds ", "conservation ")):
                    code = "verify Demo {\n" + code + "\n}"
                code = "org DocumentationSnippet\n" + code
            spec = self.work / f"snippet-{index}.aorg"
            spec.write_text(code, encoding="utf-8")
            passed = self.run(f"snippet-parse:{source}", self.cli + [
                "contracts", str(spec), "--lang", "python", "-o", str(self.work / f"snippet-{index}.py"),
            ])
            block["status"] = "parse-only" if passed else "failed"
        if self.run("python-documentation-examples", [
            self.python, "-m", "pytest", str(ROOT / "src/langgraph/tests/test_documented_examples.py"), "-v",
        ], expected=(
            "test_testing_guide_approval_example_executes_offline PASSED",
            "test_langgraph_guide_main_example_executes_offline PASSED",
            "test_fastapi_guide_owns_checkpointer_and_resumes_real_human_gate PASSED",
        )):
            for block in blocks:
                if block["language"] == "python" and (
                    block["source"].startswith("docs/testing.md:")
                    or "SimpleSupportDeskNames" in block["code"]
                    or "async def lifespan" in block["code"]
                ):
                    block["status"] = "executed"
                    block["execution_context"] = "Local storage, fake judge/agent, recording payment tool; no Foundry or PostgreSQL."
        passed = self.kernel_snippet(blocks)
        snippet = next(block for block in blocks
                       if block["source"].startswith("docs/testing.md:") and block["language"] == "csharp")
        snippet["status"] = "executed" if passed else "failed"
        self.adapter_snippets(blocks)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--group", choices=("all", "dotnet", "python", "snippets", "inventory"), default="all")
    local_python = ROOT / ".venv/bin/python"
    parser.add_argument("--python", default=str(local_python) if local_python.exists() else sys.executable)
    parser.add_argument("--report", type=Path, help="Write results and the documentation block inventory as JSON.")
    parser.add_argument("--timeout", type=int, default=180)
    parser.add_argument("--configuration", choices=("Debug", "Release"), default="Debug")
    parser.add_argument("--skip-cli-build", action="store_true",
                        help="Reuse a CLI already built in --configuration; missing outputs fail the checks.")
    args = parser.parse_args()
    blocks = documentation_blocks(ROOT)
    with tempfile.TemporaryDirectory(prefix="autoorg-examples-") as directory:
        verifier = Verifier(Path(directory), args.python, args.timeout, args.configuration)
        if args.group in ("all", "dotnet", "python", "snippets"):
            if not args.skip_cli_build and not verifier.run("build-cli", [
                "dotnet", "build", str(ROOT / "src/core/AutoOrg.Cli"),
                "--configuration", args.configuration, "--nologo", "--verbosity", "quiet",
            ]):
                groups = ()
            else:
                groups = ("dotnet", "python", "snippets") if args.group == "all" else (args.group,)
            if "dotnet" in groups:
                verifier.verify_specs()
                verifier.learning_curve()
                verifier.build_apps()
                verifier.offline_apps("dotnet")
                verifier.cli_workflows()
            if "python" in groups:
                if verifier.run("python-dependencies", [args.python, "-c", "import autoorg, langgraph"]):
                    verifier.offline_apps("python")
                    verifier.run("tck-python", verifier.cli + [
                        "certify", "--adapter", f"{args.python} -m autoorg.tck_adapter",
                    ])
                for app in sorted((ROOT / "examples").glob("*/langgraph/*.py")):
                    verifier.run(f"python-syntax:{app.relative_to(ROOT)}", [
                        args.python, "-c", "import ast, pathlib, sys; ast.parse(pathlib.Path(sys.argv[1]).read_text())",
                        str(app),
                    ])
            if "snippets" in groups:
                verifier.snippets(blocks)
        verifier.blocked("live-integrations",
                         "Foundry/model calls, cloud provisioning, and GitHub writes require separate explicit approval and configuration.")
        counts = dict(Counter(result.status for result in verifier.results))
        report = {"results": [asdict(result) for result in verifier.results],
                  "counts": counts, "documentation_blocks": blocks,
                  "live_apps_not_executed": [app.parent.parent.name for app in sorted((ROOT / "examples").glob("*/langgraph/app.py"))
                                             if app.parent.parent.name not in OFFLINE_APPS],
                  "coverage_note": "Scenario results do not prove every partial snippet. Context-dependent blocks remain explicitly unverified."}
        if args.report:
            args.report.parent.mkdir(parents=True, exist_ok=True)
            args.report.write_text(json.dumps(report, indent=2) + "\n")
        print(f"\nScenarios: {counts}; documentation blocks inventoried: {len(blocks)}")
        return 1 if counts.get("failed") else 0


if __name__ == "__main__":
    raise SystemExit(main())
