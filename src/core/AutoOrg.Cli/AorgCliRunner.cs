using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Bedrock;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.GitHubCopilot;
using AutoOrg.Runtime.CopilotSdk;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.OpenRouter;
using AutoOrg.Runtime.Vertex;
using AutoOrg.Sandbox.Daytona;
using AutoOrg.Sandbox.Docker;
using AutoOrg.Sandbox.E2B;
using AutoOrg.Sandbox.Kubernetes;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;
using AutoOrg.Visualizer;

namespace AutoOrg.Cli;

public static class AorgCliRunner
{
    private static readonly Dictionary<string, string> CommandUsage = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fmt"] = "aorg fmt <file> [--check]\n  Format an .aorg organization or library in place. --check exits 1 if formatting is needed, without writing.",
        ["verify"] = "aorg verify <spec.aorg> [--emit-tla <dir>] [--emit-test <dir>] [--backend bfs|tlc|apalache|z3|induction] [--fail-on-vacuity] [--show-domains] [--refine-domains] [--trace-json <file>] [--mutate] [--json]\n  Run static/taint analysis, tunable interval proofs, assume-guarantee domain composition, and model checking.\n  --emit-test writes invariant and one-shot eventually counterexamples as <Org>_<Verify>.replay.json plus an xUnit test that replays them against the runtime.\n  `--backend induction` adds unbounded SMT proofs (see `aorg prove`).\n  `--refine-domains` asks the SMT encoding for values on the boundaries of every numeric guard and invariant (and CTI/witness values), adds them to the derived domains, re-runs BFS and reports `[DOMAIN]` findings the derived domains missed.\n  Counterexamples show each step's guards, state diff, and `.aorg` source line; `--trace-json` writes the structured trace; `--mutate` runs `aorg mutate`.\n  Ends with an assurance matrix (strongest evidence, main gap and fix per declared property); --json prints only the matrix.",
        ["report"] = ReportCommand.Usage,
        ["prove"] = ProveCommand.Usage,
        ["discover"] = DiscoverCommand.Usage,
        ["bindings"] = BindingsCommand.Usage,
        ["mutate"] = "aorg mutate <spec.aorg> [--verify <Name>] [--operators <op,op,...>] [--max-mutants N] [--max-states N] [--json] [--allow-survivors]\n  Test guards, decisions, approvals and committed actions against unchanged verify blocks.\n  Exits 1 for incomplete runs or surviving mutants (unless --allow-survivors).\n  Operators: " + string.Join(", ", SpecMutator.AllOperators),
        ["build"] = "aorg build <spec.aorg> [-o <bundle.orgir.json>] [--backend bfs|tlc|apalache|z3|induction] [--sign-key <key.pem>] [--strict] [--alethe-evidence] [--tlog <log-dir>] [--refine-domains]\n  Verify spec and emit a proof-carrying Plane 1 OrgBundle with a proof certificate (`dev_bfs` or `strict_formal`), DSSE-signed with --sign-key or AORG_PROOF_SIGNING_KEY.\n  --backend induction embeds checkable evidence for unbounded proofs (--alethe-evidence adds Carcara-checkable Alethe proofs; needs cvc5 and carcara).\n  --tlog appends the signed certificate to a local transparency log (see `aorg tlog`).",
        ["keygen"] = "aorg keygen [-o <prefix>] [--force]\n  Generate an ECDSA P-256 proof signing key pair (<prefix>.key.pem, <prefix>.pub.pem).",
        ["verify-bundle"] = "aorg verify-bundle <bundle.orgir.json> [--policy dev|strict|unsafe] [--trusted-key <pub.pem>]... [--reverify] [--min-verifier-version <semver>]\n      [--check-evidence] [--require-checked] [--advisories <file> [--advisory-key <pub.pem>]... [--advisories-sha256 <hex>]]\n      [--tlog-key <pub.pem>]... [--require-tlog] [--require-runtime-conformance]\n  Check a bundle's hashes and proof certificate the way a runtime would (default policy: strict).\n  --check-evidence re-derives and discharges embedded unbounded-proof evidence; --require-checked demands checked_formal.",
        ["tlog"] = "aorg tlog init <log-dir> [--origin <name>]\n  Create a local append-only transparency log with its signing key (log.pub.pem is the key runtimes trust).\naorg tlog append <bundle.orgir.json> --log <log-dir>\n  Log a bundle's signed certificate and attach the inclusion proof to the bundle.",
        ["advisories"] = "aorg advisories sign <advisories.json> --sign-key <key.pem> [-o <out.json>]\n  DSSE-sign a verifier soundness advisory list (trust its key with AORG_PROOF_ADVISORY_KEYS or --advisory-key).",
        ["simulate"] = "aorg simulate <spec.aorg> [--world <Name>] [--runs N] [--seed N] [--bindings <aorg.dev.toml>] [--json]\n  Run deterministic seeded Monte Carlo world simulation against OrgStepKernel.",
        ["fetch"] = "aorg fetch <spec.aorg> [--update]\n  Resolve remote `github:` / `https:` imports and skills, pin digests in `aorg.lock`, and populate `.aorg/cache/`.",
        ["skill"] = "aorg skill install [--target agents|copilot|claude|codex|all] [--global] [--dir <path>] [--only author|implement]\n  Install bundled coding-agent skills (`auto-org-author`, `auto-org-implement`) matching this CLI version.\n" +
                    "aorg skill add <github:...|https://...> [--dir <org-dir>] [--name <SkillName>]\n  Fetch and pin a single remote skill into `aorg.lock` and print its `.aorg` snippet.",
        ["mcp"] = McpImportCommand.Usage,
        ["contracts"] = "aorg contracts <spec.aorg> --lang <csharp|python> [-o <output-file>]\n  Project Plane 2 zero-logic DTOs and typed tool/extern interfaces.",
        ["diff"] = DiffImpactCommand.Usage,
        ["conformance"] = "aorg conformance <spec.aorg> -o <vectors.json>\n  Export golden .NET OrgStepKernel conformance vectors for cross-language runtime parity.",
        ["replay"] = "aorg replay <bundle.orgir.json> <trace.json>\n  Deterministically replay recorded envelopes through OrgStepKernel and verify invariants.\naorg replay <scenario.replay.json>\n  Replay a model-checker counterexample (from `aorg verify --emit-test`) against the runtime with scripted agents.\n  Exit code 1 when the violation reproduces, 2 when the replay is inconclusive.",
        ["curate"] = "aorg curate <spec.aorg> [--bindings <aorg.dev.toml>] [--store <MemName>] [--list | --approve <idx|all> | --reject <idx|all>]\n  Inspect quarantine-staged memory proposals and promote or reject entries.",
        ["learn"] = "aorg learn <spec.aorg> --trace <flight.jsonl> --labels <eval.jsonl> [--learn <Name>] [--bindings <toml>] [--out <candidate.toml>] [--apply] [--approved-by <Role>]\n  Run bounded counterfactual replay optimization inside proven tunable [min..max] intervals.",
        ["redesign"] = RedesignCommand.Usage,
        ["shadow-report"] = "aorg shadow-report <shadow-diff.jsonl> [--json]\n  Summarize primary vs shadow turn divergences, decision deltas, and outbox intent diffs.",
        ["certify"] = "aorg certify (--builtin dotnet | --builtin orleans | --adapter \"<command>\") [--suite <number|id>] [--verbose] [--json]\n"
            + "  --report-dir <root> saves an isolated evidence bundle.\n"
            + BenchmarkCommand.Usage + "\n"
            + ProfileCommand.Usage + "\n"
            + CapabilityCommand.Usage + "\n"
            + InteropCommand.Usage + "\n"
            + ModelCommand.Usage + "\n"
            + CompareCommand.Usage + "\n"
            + $"  Run TCK {RuntimeCertificationHarness.ProtocolVersion}. Only a full pass is CERTIFIED. --suite runs a partial check.\n"
            + $"  Suites: {RuntimeCertificationHarness.SuiteNames}\n"
            + $"  Orleans profile (requires aorg-server alongside aorg or on PATH): {OrleansCertificationHarness.SuiteNames}\n"
            + "  Exit: 0 selected checks passed, 1 failure or incomplete run, 2 usage error, 130 cancelled.",
        ["init"] = "aorg init <dir> --target <maf|langgraph>\n  Scaffold a clean starter autonomous organization project.",
        ["run"] = "aorg run <spec.aorg> [--bindings <aorg.dev.toml>] [--tools-assembly <path.dll>] [--opt k=v] [--mock-tools] [--auto-approve]\n  Execute scenarios for any .aorg spec in the terminal.",
        ["viz"] = "aorg viz <spec.aorg> [--port 5179] [--bindings <aorg.dev.toml>] [--tools-assembly <path.dll>] [--opt k=v] [--mock-tools] [--prove]\n  Launch the interactive real-time SVG network visualizer.\n  --prove also runs `aorg prove` and, when BFS passes, animates its first reachable violation or counterexample to induction.",
        ["ui"] = UiCommand.Usage,
        ["lsp"] = "aorg lsp\n  Start the stdio JSON-RPC 2.0 Language Server for VS Code.",
        ["upgrade"] = "aorg upgrade [--check] [--version <tag>] [--prerelease | --stable]\n  Check for or install a newer `aorg` release (verifies SHA256SUMS.txt for standalone binaries or runs `dotnet tool update` for global tools).",
        ["deploy"] = "aorg deploy <aws|azure|gcp|kubernetes> [spec.aorg|bundle.orgir.json] [options]\n  Deploy aorg-server to AWS (ECS Fargate + RDS), Azure (Container Apps + PostgreSQL 16), Google Cloud (Cloud Run or VMs + Cloud SQL), or any Kubernetes cluster (Helm chart).\n  Run `aorg deploy aws --help`, `aorg deploy azure --help`, `aorg deploy gcp --help`, or `aorg deploy kubernetes --help` for provider-specific options.",
        ["undeploy"] = "aorg undeploy <aws|azure|gcp|kubernetes> [options]\n  Delete a stack, resource group, or Helm release created by `aorg deploy aws`, `aorg deploy azure`, `aorg deploy gcp`, or `aorg deploy kubernetes`."
    };

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        if (string.Equals(args.FirstOrDefault(a => a != "--no-color"), "bindings", StringComparison.OrdinalIgnoreCase))
            return await RunCoreAsync(args, stdout, stderr, ct).ConfigureAwait(false);

        AutoOrgSelfUpdater.CleanupStaleBackup();
        FoundryModelDriver.Register();
        BedrockModelDriver.Register();
        OpenRouterModelDriver.Register();
        VertexModelDriver.Register();
        GitHubCopilotModelDriver.Register();
        CopilotSdkModelDriver.Register();
        DaytonaSandboxProviders.Register();
        DockerSandboxProviders.Register();
        E2BSandboxProviders.Register();
        KubernetesSandboxProviders.Register();
        return await RunCoreAsync(args, stdout, stderr, ct).ConfigureAwait(false);
    }

    private static async Task<int> RunCoreAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        bool noColorFlag = args.Any(a => a == "--no-color");
        bool jsonFlag = args.Any(a => a == "--json");
        var filteredArgs = noColorFlag ? args.Where(a => a != "--no-color").ToArray() : args;
        var theme = new CliTheme(stdout, forceNoColor: noColorFlag || jsonFlag);
        var errTheme = new CliTheme(stderr, forceNoColor: noColorFlag || jsonFlag);

        if (filteredArgs.Length == 0 || filteredArgs[0] is "-h" or "--help" or "help")
        {
            if (filteredArgs.Length >= 2 && filteredArgs[0] == "help" && CommandUsage.TryGetValue(filteredArgs[1], out var helpText))
            {
                stdout.WriteLine(helpText);
                return 0;
            }
            PrintUsage(stdout, theme);
            return 0;
        }

        if (filteredArgs[0] is "-V" or "--version" or "version")
        {
            stdout.WriteLine($"aorg {CliTheme.Version}");
            return 0;
        }

        string? candidateSpecPath = filteredArgs.Length >= 2 && filteredArgs[1].EndsWith(".aorg", StringComparison.OrdinalIgnoreCase)
            ? filteredArgs[1]
            : null;

        try
        {
            var cmd = filteredArgs[0].ToLowerInvariant();
            var rest = filteredArgs[1..];

            if (cmd is not ("deploy" or "undeploy" or "mcp") && CommandUsage.TryGetValue(cmd, out var cmdHelp) && rest.Any(a => a is "-h" or "--help"))
            {
                stdout.WriteLine(cmdHelp);
                return 0;
            }

            CliOptions.Validate(cmd, rest);

            int exitCode = cmd switch
            {
                "fmt" => await CmdFormatAsync(rest, stdout, stderr, ct),
                "certify" => await CmdCertifyAsync(rest, stdout, stderr, theme, ct),
                "verify" => await CmdVerifyAsync(rest, stdout, stderr, theme, errTheme, jsonFlag),
                "report" => ReportCommand.Run(rest, stdout, stderr, theme, errTheme),
                "bindings" => BindingsCommand.Run(rest, stdout),
                "prove" or "discover" => CmdProof(cmd, rest, stdout, stderr, theme, errTheme, jsonFlag),
                "mutate" => AorgMutateCommand.Run(rest, stdout, stderr, theme, errTheme),
                "build" => await CmdBuildAsync(rest, stdout, stderr, theme, errTheme),
                "keygen" => await CmdKeygenAsync(rest, stdout, stderr),
                "verify-bundle" => await CmdVerifyBundleAsync(rest, stdout, stderr, theme, errTheme),
                "tlog" => await CmdTlogAsync(rest, stdout, stderr),
                "advisories" => await CmdAdvisoriesAsync(rest, stdout, stderr),
                "fetch" => await CmdFetchAsync(rest, stdout, stderr, theme, ct),
                "skill" => await CmdSkillAsync(rest, stdout, stderr, ct),
                "mcp" => await McpImportCommand.RunAsync(rest, stdout, stderr, ct),
                "contracts" => await CmdContractsAsync(rest, stdout, stderr),
                "diff" => await CmdDiffAsync(rest, stdout, stderr, theme, jsonFlag, ct),
                "conformance" => await CmdConformanceAsync(rest, stdout, stderr),
                "replay" => await CmdReplayAsync(rest, stdout, stderr),
                "curate" => await CmdCurateAsync(rest, stdout, stderr),
                "learn" => await CmdLearnAsync(rest, stdout, stderr),
                "redesign" => RedesignCommand.Run(rest, stdout, stderr),
                "shadow-report" => await CmdShadowReportAsync(rest, stdout, stderr),
                "simulate" => await CmdSimulateAsync(rest, stdout, stderr),
                "init" => await CmdInitAsync(rest, stdout, stderr),
                "run" => await CmdRunAsync(rest, stdout, stderr, ct),
                "viz" => await CmdVizAsync(rest, stdout, stderr, ct),
                "ui" => await UiCommand.RunAsync(rest, stdout, ct),
                "lsp" => await CmdLspAsync(ct),
                "upgrade" or "update" => await CmdUpgradeAsync(rest, stdout, stderr, theme, ct),
                "deploy" => await DispatchDeployAsync(rest, forceDestroy: false, stdout, stderr, ct),
                "undeploy" => await DispatchDeployAsync(rest, forceDestroy: true, stdout, stderr, ct),
                _ => UnknownCommand(cmd, stderr, errTheme)
            };

            if (exitCode == 0 && theme.Enabled && !jsonFlag && cmd is not ("bindings" or "lsp" or "upgrade" or "update"))
            {
                var notice = AutoOrgSelfUpdater.CheckCachedUpdateNotice("aorg", CliTheme.Version);
                if (!string.IsNullOrWhiteSpace(notice))
                    stdout.WriteLine(theme.Dim(notice));
            }
            return exitCode;
        }
        catch (OperationCanceledException)
        {
            stdout.WriteLine("\nCancelled.");
            return 130;
        }
        catch (ArgumentException ex) when (filteredArgs[0].Equals("certify", StringComparison.OrdinalIgnoreCase))
        {
            return CertifyError(stdout, stderr, jsonFlag, "usage_error", CertifyDiagnostics.Safe(ex.Message), 2);
        }
        catch (Exception ex) when (jsonFlag && filteredArgs[0].Equals("verify", StringComparison.OrdinalIgnoreCase))
        {
            stdout.WriteLine(AssuranceReport.MatrixJson(new
            {
                OrgName = (string?)null, Passed = false, AssuranceMatrix = Array.Empty<object>(), Error = ex.Message
            }));
            return 1;
        }
        catch (FormatException fex)
        {
            stderr.WriteLine(errTheme.FormatParseError(candidateSpecPath, fex));
            return 1;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"{errTheme.BoldRed("error:")} {ex.Message}");
            if (ex.Message.Contains("tla2tools.jar", StringComparison.OrdinalIgnoreCase))
                stderr.WriteLine(errTheme.Dim("  hint: mkdir -p ~/.aorg/tools && curl -fsSL https://github.com/tlaplus/tlaplus/releases/latest/download/tla2tools.jar -o ~/.aorg/tools/tla2tools.jar"));
            else if (ex.Message.Contains("Java runtime not found", StringComparison.OrdinalIgnoreCase))
                stderr.WriteLine(errTheme.Dim("  hint: install Temurin 21 (e.g. `mise install` or `brew install --cask temurin@21`) or set JAVA_HOME."));
            return 1;
        }
    }

    private static int UnknownCommand(string cmd, TextWriter stderr, CliTheme errTheme)
    {
        var suggestion = CliTheme.SuggestCommand(cmd, CommandUsage.Keys);
        var hint = suggestion is not null ? $" Did you mean '{errTheme.Bold(suggestion)}'?" : "";
        stderr.WriteLine($"{errTheme.BoldRed("error:")} Unknown command '{cmd}'.{hint} Run `aorg --help` for usage.");
        return 1;
    }

    private static void PrintUsage(TextWriter w, CliTheme t)
    {
        string Cmd(string name, string args) => $"  {t.BoldCyan($"aorg {name}")} {t.Dim(args)}";
        w.WriteLine($"{t.BoldCyan("aorg")} {t.Bold(CliTheme.Version)} {t.Dim("— Autonomous Organization Language CLI (Three-Plane Architecture)")}");
        w.WriteLine();
        w.WriteLine(t.Bold("Verify & Build"));
        w.WriteLine(Cmd("fmt", "<file> [--check]"));
        w.WriteLine("      Format an .aorg file in place or check formatting without writing.");
        w.WriteLine(Cmd("verify", "<spec.aorg> [--emit-tla <dir>] [--emit-test <dir>] [--backend bfs|tlc|apalache|z3|induction] [--trace-json <file>] [--mutate] [--json]"));
        w.WriteLine(Cmd("report", "[path|glob]... [--out <dir>] [--json [file]] [--sarif <file>] [--markdown <file>] [--mutate] [--expected-fail <glob>]"));
        w.WriteLine("      Verify all matching specs and emit a CI report (JSON, SARIF 2.1.0, Markdown summary, and static HTML dashboard).");
        w.WriteLine(Cmd("mutate", "<spec.aorg> [--verify <Name>] [--operators <ops>] [--json] [--allow-survivors]"));
        w.WriteLine("      Static/taint checks, tunable interval proofs, domain composition, and model checking.");
        w.WriteLine(Cmd("prove", "<spec.aorg> [--depth N] [--no-strengthen] [--learn-clauses] [--propose-cmd \"<cmd>\"] [--json] [--apply [--write]]"));
        w.WriteLine("      Unbounded SMT proofs: inductive actor invariants + assume/guarantee contracts, with CTIs and lemmas.");
        w.WriteLine(Cmd("discover", "<spec.aorg> [--max-states N] [--json]"));
        w.WriteLine("      Suggest checked actor invariants and flag gaps in irreversible effect contracts.");
        w.WriteLine(Cmd("build", "<spec.aorg> [-o <bundle.orgir.json>] [--backend bfs|tlc|apalache|z3|induction] [--sign-key <key.pem>] [--strict]"));
        w.WriteLine("      Verify spec and emit a proof-carrying Plane 1 OrgBundle (`dev_bfs` or `strict_formal`).");
        w.WriteLine(Cmd("keygen", "[-o <prefix>]"));
        w.WriteLine("      Generate an ECDSA P-256 key pair for signing proof certificates.");
        w.WriteLine(Cmd("verify-bundle", "<bundle.orgir.json> [--policy dev|strict] [--trusted-key <pub.pem>] [--reverify] [--require-checked]"));
        w.WriteLine("      Check a bundle's hashes and proof certificate the way a runtime would.");
        w.WriteLine(Cmd("tlog", "init <log-dir> | append <bundle.orgir.json> --log <log-dir>"));
        w.WriteLine("      Local transparency log for signed proof certificates.");
        w.WriteLine(Cmd("advisories", "sign <advisories.json> --sign-key <key.pem>"));
        w.WriteLine("      Sign a verifier soundness advisory list.");
        w.WriteLine(Cmd("contracts", "<spec.aorg> --lang <csharp|python> [-o <output-file>]"));
        w.WriteLine("      Project Plane 2 zero-logic DTOs and typed tool/extern interfaces.");
        w.WriteLine(Cmd("diff", "<old.aorg> <new.aorg> [--impact [--trace [<flight.jsonl>]] [--markdown <file>] [--fail-on confirmed|review]]"));
        w.WriteLine("      Compare contract_sha256 & law_sha256 (safe hot-swap vs breaking contract redeploy).");
        w.WriteLine("      --impact re-checks the old guarantees on the new org and reports what becomes possible.");
        w.WriteLine();
        w.WriteLine(t.Bold("Run & Inspect"));
        w.WriteLine(Cmd("bindings", BindingsCommand.Arguments));
        w.WriteLine("      Test a messaging mapping offline with a JSON fixture.");
        w.WriteLine(Cmd("run", "<spec.aorg> [--bindings <toml>] [--tools-assembly <dll>] [--mock-tools] [--auto-approve]"));
        w.WriteLine("      Execute scenarios for any .aorg spec in the terminal.");
        w.WriteLine(Cmd("viz", "<spec.aorg> [--port 5179] [--bindings <toml>] [--tools-assembly <dll>] [--mock-tools] [--prove]"));
        w.WriteLine("      Launch the interactive real-time SVG network visualizer.");
        w.WriteLine(Cmd("ui", "[--connect <url>]... [--port N] [--config path.json]"));
        w.WriteLine("      Open a loopback-only, read-only Mission Control fleet gateway.");
        w.WriteLine(Cmd("simulate", "<spec.aorg> [--world <Name>] [--runs N] [--seed N] [--bindings <toml>] [--json]"));
        w.WriteLine("      Run seeded Monte Carlo simulation (latency percentiles, queue load, mean USD cost).");
        w.WriteLine(Cmd("replay", "<bundle.orgir.json> <trace.json>"));
        w.WriteLine("      Deterministically replay recorded envelopes through OrgStepKernel.");
        w.WriteLine(Cmd("replay", "<scenario.replay.json>"));
        w.WriteLine("      Replay a model-checker counterexample against the runtime with scripted agents.");
        w.WriteLine();
        w.WriteLine(t.Bold("Learn, Curate & Certify"));
        w.WriteLine(Cmd("curate", "<spec.aorg> [--bindings <toml>] [--store <Mem>] [--list | --approve <i|all> | --reject <i|all>]"));
        w.WriteLine("      Inspect quarantine-staged memory proposals and promote or reject entries.");
        w.WriteLine(Cmd("learn", "<spec.aorg> --trace <flight.jsonl> --labels <eval.jsonl> [--apply --approved-by <Role>]"));
        w.WriteLine("      Bounded counterfactual replay tuning strictly inside proven tunable [min..max] bounds.");
        w.WriteLine(Cmd("redesign", "propose|show|approve|promote <args> (see aorg help redesign)"));
        w.WriteLine("      Approval-gated structural redesign (routes, delegates, reviewers, escalations) from replayed history.");
        w.WriteLine(Cmd("shadow-report", "<shadow-diff.jsonl> [--json]"));
        w.WriteLine("      Summarize primary vs shadow turn divergences and outbox deltas.");
        w.WriteLine(Cmd("certify", "(--builtin dotnet | --builtin orleans | --adapter \"<cmd>\") [--suite <number|id>] [--verbose] [--json]"));
        w.WriteLine(CompareCommand.Usage);
        w.WriteLine(ModelCommand.Usage);
        w.WriteLine("      Run the Runtime Certification Harness (TCK). Use --suite actor-features for runtime parity checks.");
        w.WriteLine(Cmd("conformance", "<spec.aorg> -o <vectors.json>"));
        w.WriteLine("      Export golden OrgStepKernel conformance vectors for cross-runtime parity.");
        w.WriteLine();
        w.WriteLine(t.Bold("Author & Tooling"));
        w.WriteLine(Cmd("init", "<dir> --target <maf|langgraph>"));
        w.WriteLine("      Scaffold a clean starter autonomous organization project.");
        w.WriteLine(Cmd("fetch", "<spec.aorg> [--update]"));
        w.WriteLine("      Resolve and pin remote `github:` / `https:` imports & skills in `aorg.lock`.");
        w.WriteLine(Cmd("skill", "install [--target agents|copilot|claude|codex|all] [--global] [--dir <path>] [--only author|implement]"));
        w.WriteLine(Cmd("skill", "add <github:...|https://...> [--dir <org-dir>] [--name <SkillName>]"));
        w.WriteLine("      Fetch and pin a single remote skill into `aorg.lock`.");
        w.WriteLine(Cmd("mcp", "import (--url <url> | --cmd <cmd> | --stdio \"<cmd>\" | --bindings <toml> --tool <Name> | --mcp-json <json>) [-o <file.aorg>] [--emit-bindings <toml>]"));
        w.WriteLine("      Introspect an MCP server (`tools/list`) and generate `.aorg` tool definitions and TOML bindings.");
        w.WriteLine(Cmd("lsp", ""));
        w.WriteLine("      Start the stdio JSON-RPC 2.0 Language Server for VS Code.");
        w.WriteLine(Cmd("upgrade", "[--check] [--version <tag>] [--prerelease | --stable]"));
        w.WriteLine("      Check for or install a newer `aorg` release (SHA-256 verified).");
        w.WriteLine();
        w.WriteLine(t.Bold("Deploy"));
        w.WriteLine(Cmd("deploy", "aws [spec.aorg|bundle.orgir.json] [--stack auto-org] [--region R] [--profile P] [--dry-run]"));
        w.WriteLine("      Create or update the AWS ECS Fargate stack and print its URL.");
        w.WriteLine(Cmd("deploy", "azure [spec.aorg|bundle.orgir.json] [-g auto-org-rg] [-l westus] [--dry-run]"));
        w.WriteLine("      Create or update the Azure Container Apps + PostgreSQL 16 stack and print its HTTPS URLs.");
        w.WriteLine(Cmd("deploy", "gcp [spec.aorg|bundle.orgir.json] [--stack auto-org] [--project P] [--region R] [--dry-run]"));
        w.WriteLine("      Create or update the Google Cloud stack with Terraform and print its URL.");
        w.WriteLine(Cmd("deploy", "kubernetes [spec.aorg|bundle.orgir.json] [--namespace auto-org] [--context C] [--dry-run]"));
        w.WriteLine("      Install or upgrade the auto-org Helm chart on any Kubernetes cluster and check it.");
        w.WriteLine(Cmd("undeploy", "<aws|azure|gcp|kubernetes> [options]"));
        w.WriteLine("      Delete the stack or resource group created by `aorg deploy`.");
        w.WriteLine();
        w.WriteLine($"{t.Bold("Global Options:")} {t.Dim("-V, --version  |  -h, --help  |  --no-color  |  Run `aorg <command> --help` for details")}");
    }

    private static Task<int> DispatchDeployAsync(string[] rest, bool forceDestroy, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        if (rest.Length == 0 || rest[0] is "-h" or "--help")
        {
            stdout.WriteLine(CommandUsage[forceDestroy ? "undeploy" : "deploy"]);
            return Task.FromResult(0);
        }
        if (rest[0].Equals("azure", StringComparison.OrdinalIgnoreCase))
            return AzureDeployRunner.RunAsync(rest, forceDestroy, stdout, stderr, ct);
        if (rest[0].Equals("aws", StringComparison.OrdinalIgnoreCase))
            return AwsDeployRunner.RunAsync(rest, forceDestroy, stdout, stderr, ct);
        if (rest[0].Equals("gcp", StringComparison.OrdinalIgnoreCase))
            return GcpDeployRunner.RunAsync(rest, forceDestroy, stdout, stderr, ct);
        if (KubernetesDeploy.IsTarget(rest[0]))
            return KubernetesDeployRunner.RunAsync(rest, forceDestroy, stdout, stderr, ct);

        stderr.WriteLine($"error: Unknown deploy target '{rest[0]}'. Expected 'aws', 'azure', 'gcp', or 'kubernetes'.");
        return Task.FromResult(1);
    }

    private static async Task<int> CmdUpgradeAsync(string[] args, TextWriter stdout, TextWriter stderr, CliTheme t, CancellationToken ct)
    {
        if (!AutoOrgSelfUpdater.ParseUpgradeArgs(args, out var checkOnly, out var targetVersion, out var includePre, out var showHelp, out var err))
        {
            stderr.WriteLine($"error: {err}");
            return 1;
        }
        if (showHelp)
        {
            stdout.WriteLine(CommandUsage["upgrade"]);
            return 0;
        }

        var opts = new SelfUpdateOptions(
            ToolName: "aorg",
            NuGetPackageId: "AutoOrg.Cli",
            CurrentVersion: CliTheme.Version,
            TargetVersion: targetVersion,
            IncludePrerelease: includePre,
            CheckOnly: checkOnly);

        var res = await AutoOrgSelfUpdater.RunAsync(opts, stdout, stderr, ct: ct);
        return res.ExitCode;
    }

    private static async Task<int> CmdFetchAsync(string[] args, TextWriter stdout, TextWriter stderr, CliTheme t, CancellationToken ct)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg fetch <spec.aorg> [--update]"); return 1; }
        var specPath = args[0];
        bool forceUpdate = args.Contains("--update");

        var results = await t.RunWithSpinnerAsync(
            $"Fetching remote imports/skills for {Path.GetFileName(specPath)}...",
            () => RemoteSourceResolver.FetchAllForSpecAsync(specPath, forceUpdate, ct: ct), ct);
        if (results.Count == 0)
        {
            stdout.WriteLine($"No remote `github:` or `https:` imports/skills declared in '{specPath}'.");
            return 0;
        }
        foreach (var r in results)
        {
            var tag = r.FromCache ? t.Dim("[CACHED ]") : t.BoldGreen("[FETCHED]");
            var commit = r.ResolvedCommit is not null ? $" commit={r.ResolvedCommit[..10]}" : "";
            stdout.WriteLine($"{tag} {r.Kind,-5} {r.Uri} -> sha256={r.ContentSha256[..12]}{commit}");
        }
        var lockPath = RemoteSourceResolver.GetLockfilePath(Path.GetDirectoryName(Path.GetFullPath(specPath))!);
        stdout.WriteLine($"Pinned {results.Count} remote artifact(s) in {lockPath}. `aorg verify` and `aorg build` now run 100% offline.");
        return 0;
    }

    private static readonly (string Key, string DirName, string ResourceName)[] BundledCodingSkills =
    [
        ("author", "auto-org-author", "skills/auto-org-author/SKILL.md"),
        ("implement", "auto-org-implement", "skills/auto-org-implement/SKILL.md"),
    ];

    private static async Task<int> CmdSkillAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        if (args.Length >= 1 && args[0].Equals("install", StringComparison.OrdinalIgnoreCase))
            return await CmdSkillInstallAsync(args[1..], stdout, stderr, ct);

        if (args.Length < 2 || !args[0].Equals("add", StringComparison.OrdinalIgnoreCase))
        {
            stderr.WriteLine("Usage:\n  aorg skill install [--target agents|copilot|claude|codex|all] [--global] [--dir <path>] [--only author|implement]\n  aorg skill add <github:owner/repo/path@ref|https://...> [--dir <org-dir>] [--name <SkillName>]");
            return 1;
        }
        var uri = args[1];
        if (!RemoteSourceResolver.IsRemoteUri(uri))
        {
            stderr.WriteLine($"Expected a remote 'github:' or 'https://' URI, got '{uri}'.");
            return 1;
        }
        var targetDir = Path.GetFullPath(GetOption(args, "--dir") ?? Directory.GetCurrentDirectory());
        var skillName = GetOption(args, "--name") ?? InferSkillName(uri);
        var lockfile = RemoteSourceResolver.LoadLockfile(targetDir);
        using var http = RemoteSourceResolver.CreateDefaultHttpClient();
        var res = await RemoteSourceResolver.FetchSingleUriAsync(uri, "skill", targetDir, lockfile, forceUpdate: true, http, ct);
        RemoteSourceResolver.SaveLockfile(targetDir, lockfile);

        var commit = res.ResolvedCommit is not null ? $" (commit {res.ResolvedCommit[..10]})" : "";
        stdout.WriteLine($"Pinned skill '{skillName}' -> sha256={res.ContentSha256[..12]}{commit} in {RemoteSourceResolver.GetLockfilePath(targetDir)}");
        stdout.WriteLine("Add to your .aorg spec:");
        stdout.WriteLine($"  skill {skillName} {{");
        stdout.WriteLine($"    source: \"{uri}\"");
        stdout.WriteLine("  }");
        return 0;
    }

    private static async Task<int> CmdSkillInstallAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        var target = (GetOption(args, "--target") ?? "agents").Trim().ToLowerInvariant();
        if (target is not ("agents" or "copilot" or "claude" or "codex" or "all"))
        {
            stderr.WriteLine($"Unknown --target '{target}'. Expected 'agents', 'copilot', 'claude', 'codex', or 'all'.");
            return 1;
        }

        var only = GetOption(args, "--only")?.Trim().ToLowerInvariant();
        if (only is not null && only is not ("author" or "implement"))
        {
            stderr.WriteLine($"Unknown --only '{only}'. Expected 'author' or 'implement'.");
            return 1;
        }

        bool isGlobal = args.Contains("--global");
        var customDir = GetOption(args, "--dir");
        if (isGlobal && customDir is not null)
        {
            stderr.WriteLine("Cannot combine --global with --dir.");
            return 1;
        }

        var baseDir = isGlobal
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(customDir ?? Directory.GetCurrentDirectory());

        var targetRoots = new List<string>();
        if (target is "agents" or "all")
            targetRoots.Add(Path.Combine(baseDir, ".agents", "skills"));
        if (target is "copilot" or "all")
            targetRoots.Add(isGlobal
                ? Path.Combine(baseDir, ".copilot", "skills")
                : Path.Combine(baseDir, ".github", "skills"));
        if (target is "claude" or "all")
            targetRoots.Add(Path.Combine(baseDir, ".claude", "skills"));
        if (target == "codex" || (target == "all" && isGlobal))
            targetRoots.Add(isGlobal
                ? Path.Combine(baseDir, ".codex", "skills")
                : Path.Combine(baseDir, ".agents", "skills"));

        var uniqueRoots = targetRoots.Distinct(StringComparer.Ordinal).ToList();
        var selectedSkills = only is null
            ? BundledCodingSkills
            : BundledCodingSkills.Where(s => s.Key == only).ToArray();

        var asm = typeof(AorgCliRunner).Assembly;
        foreach (var root in uniqueRoots)
        {
            foreach (var (_, dirName, resourceName) in selectedSkills)
            {
                await using var stream = asm.GetManifestResourceStream(resourceName)
                    ?? throw new InvalidOperationException($"Embedded skill resource '{resourceName}' is missing from AutoOrg.Cli.");
                using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
                var content = await reader.ReadToEndAsync(ct);

                var destDir = Path.Combine(root, dirName);
                Directory.CreateDirectory(destDir);
                var destPath = Path.Combine(destDir, "SKILL.md");
                await File.WriteAllTextAsync(destPath, content, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
                stdout.WriteLine($"Installed {dirName} -> {destPath}");
            }
        }

        return 0;
    }

    private static string InferSkillName(string uri)
    {
        var body = uri.Split('@')[0].TrimEnd('/');
        var parts = body.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var raw = parts.LastOrDefault() ?? "RemoteSkill";
        if (raw.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
            raw = parts[^2];
        raw = Path.GetFileNameWithoutExtension(raw);
        var tokens = raw.Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        var pascal = string.Concat(tokens.Select(t => char.ToUpperInvariant(t[0]) + (t.Length > 1 ? t[1..] : "")));
        return string.IsNullOrWhiteSpace(pascal) || !char.IsLetter(pascal[0]) ? "RemoteSkill" : pascal;
    }

    private static async Task<int> CmdVerifyAsync(string[] args, TextWriter stdout, TextWriter stderr, CliTheme t, CliTheme et, bool json)
    {
        var gathered = new AssuranceEvidence();
        if (args.Contains("--mutate")) return await CmdVerifyCoreAsync(args, stdout, stderr, t, et, gathered);
        var code = await CmdVerifyCoreAsync(args, json ? TextWriter.Null : stdout, stderr, t, et, gathered);
        // Every exit path (violations, state limits, vacuity, failed proofs) still reports what was established.
        if (json)
            stdout.WriteLine(AssuranceReport.MatrixJson(new { OrgName = gathered.Spec?.Name, Passed = code == 0, AssuranceMatrix = gathered.Rows() }));
        else if (!gathered.MatrixPrinted)
            AssuranceReport.Matrix(stdout, gathered.Rows(), t);
        return code;
    }

    private static async Task<int> CmdVerifyCoreAsync(string[] args, TextWriter stdout, TextWriter stderr, CliTheme t, CliTheme et, AssuranceEvidence gathered)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg verify <spec.aorg> [--emit-tla <dir>] [--emit-test <dir>] [--backend bfs|tlc|apalache|z3|induction] [--fail-on-vacuity] [--show-domains] [--refine-domains] [--trace-json <file>] [--mutate] [--json]"); return 1; }
        var backend = (GetOption(args, "--backend") ?? "bfs").ToLowerInvariant();
        if ((backend != "induction" || args.Contains("--mutate")) && ProveCommand.HasArtifactOptions(args))
            throw new ArgumentException("SMT artifacts require aorg prove or aorg verify --backend induction without --mutate.");
        if (args.Contains("--mutate"))
            return AorgMutateCommand.Run(args.Where(a => a != "--mutate").ToArray(), stdout, stderr, t, et, verifying: true);
        var specPath = args[0];
        var emitTlaDir = GetOption(args, "--emit-tla");
        var emitTestDir = GetOption(args, "--emit-test");
        var failOnVacuity = args.Contains("--fail-on-vacuity");
        var showDomains = args.Contains("--show-domains");
        var refineDomains = args.Contains("--refine-domains");
        var traceJsonPath = GetOption(args, "--trace-json");
        if (backend is not ("bfs" or "tlc" or "apalache" or "z3" or "induction"))
        {
            stderr.WriteLine($"Unsupported --backend '{backend}'. Expected bfs, tlc, apalache, z3, or induction.");
            return 1;
        }

        var totalSw = System.Diagnostics.Stopwatch.StartNew();
        var spec = AorgParser.ParseFile(specPath);
        gathered.Spec = spec;
        var (contractHash, lawHash) = OrgBundle.ComputeHashes(spec);
        stdout.WriteLine($"{t.Cyan("[PARSE]")}  {t.Bold(spec.Name)} v{spec.Version} {t.Dim($"| contract={contractHash[..12]} | law={lawHash[..12]}")}");

        var diags = StaticAnalyzer.Analyze(spec);
        foreach (var d in diags)
        {
            var sevTag = d.Severity == "ERROR" ? t.Fail(d.Severity) : t.Warn(d.Severity);
            stdout.WriteLine($"  [{sevTag}] {t.Bold(d.Code)}: {d.Message}");
        }
        if (diags.Any(d => d.Severity == "ERROR"))
        {
            stderr.WriteLine($"{et.Fail("FAIL:")} Static analysis errors detected.");
            return 1;
        }
        stdout.WriteLine($"{t.Cyan("[STATIC]")} {t.Pass()} {t.Dim($"({diags.Count} warning(s))")}");
        DomainHarvest? harvest = null;
        var refinements = new Dictionary<VerifyDecl, DomainRefinement>();
        DomainRefinement Refinement(VerifyDecl v)
        {
            if (refinements.TryGetValue(v, out var known)) return known;
            harvest ??= HarvestDomains(spec, args, stdout, stderr, t);
            return refinements[v] = DomainRefiner.Plan(spec, v.BoundedPart(), harvest);
        }
        ProofCertificationResult? assured = null;
        var models = new Dictionary<VerifyDecl, VerificationReport>();
        if (spec.Assurance is not null)
        {
            assured = ProofCertifier.Certify(spec, backend, emitTlaDir,
                inductionOptions: ProveCommand.ParseOptions(args, GetOption, stderr), failOnVacuity: failOnVacuity,
                onModel: (v, report) => models.Add(v, report), refineDomains: refineDomains ? Refinement : null);
            gathered.Certificate = assured.Certificate ?? assured.RejectedEvidence;
            gathered.Induction = assured.FailedInduction;
        }
        else if (backend != "induction") AssuranceReport.DeclaredAssumptions(stdout, spec);

        if (assured is null && spec.Verifications.Any(v => v.ConservationClaims.Count > 0) && backend != "induction")
        {
            stderr.WriteLine(ConservationDecl.RequiresInduction);
            return 1;
        }
        if (assured is null && spec.Verifications.Any(v => v.KeyRelationClaims.Count > 0) && backend != "induction")
        {
            stderr.WriteLine(KeyRelationDecl.RequiresInduction);
            return 1;
        }

        foreach (var dp in assured is null ? DecisionIntervalProver.VerifyAll(spec) : [])
        {
            var outcome = dp.Proved ? t.Pass("PROVED") + (dp.ProofDetail is null ? "" : $" ({dp.ProofDetail})")
                : dp.SkipReason is { } reason ? t.Warn($"SKIPPED (bounded only): {reason}")
                : t.Fail($"COUNTEREXAMPLE {dp.Counterexample}");
            stdout.WriteLine($"{t.Cyan("[SMT]")}    {dp.DecisionName}.{dp.PropertyName}: {outcome}");
            if (dp.Failed) return 1;
        }

        foreach (var v in spec.Verifications)
        {
            if (assured is not null && !models.ContainsKey(v)) break;
            var bounded = v.BoundedPart();
            if (assured is null && spec.Domains.Count > 0)
            {
                var comp = CompositionalVerifier.Verify(spec, bounded);
                foreach (var dr in comp.Domains)
                {
                    var dStatus = dr.Passed ? t.Pass() : t.Fail($"FAIL ({dr.ViolatedProperty})");
                    stdout.WriteLine($"{t.Cyan("[DOMAIN]")} {dr.DomainName}: {dStatus} {t.Dim($"(states={dr.ExploredStates}, transitions={dr.TransitionsExplored}, {dr.ElapsedMs}ms)")}");
                }
                if (!comp.Passed && !comp.Inconclusive)
                {
                    stderr.WriteLine($"{et.Fail("FAIL:")} Compositional domain verification failed ({comp.FailureSummary}).");
                    return 1;
                }
                foreach (var w in comp.Warnings)
                    stdout.WriteLine($"  [{t.Warn("WARN")}] {w}");
                if (comp.Inconclusive)
                    stdout.WriteLine($"{t.Cyan("[COMP]")}   {t.Warn("INCONCLUSIVE")} ({string.Join("; ", comp.InconclusiveReasons)}); the whole-org check decides.");
                else
                    stdout.WriteLine($"{t.Cyan("[COMP]")}   {t.Pass()} {t.Dim($"({comp.Domains.Count} domains, total_states={comp.TotalExploredStates}, {comp.ElapsedMs}ms)")}");
            }

            var rep = assured is null ? OrgModelChecker.Verify(spec, bounded, failOnVacuity: failOnVacuity) : models[v];
            var checkedVerify = v;
            stdout.WriteLine($"{t.Cyan("[MODEL]")}  {v.Name}: {(rep.Passed ? t.Pass() : t.Fail())} {t.Dim($"(states={rep.ExploredStates}, transitions={rep.TransitionsExplored}, {rep.ElapsedMs}ms)")}");
            AssuranceReport.Model(stdout, v, rep, showDomains);
            if (rep.Coverage is { } cov)
            {
                var keysPart = cov.ActorKeyCounts is { Count: > 0 } ak
                    ? " keys=" + string.Join(",", ak.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}:{kv.Value}"))
                    : "";
                var vacuity = rep.ExploredAllStates
                    ? $"vacuous_invariants={cov.VacuousInvariants.Count} vacuous_temporals={cov.VacuousTemporals.Count}"
                    : "partial exploration; vacuity unknown";
                stdout.WriteLine($"{t.Cyan("[COVER]")}  handlers={cov.HandlersCompleted}/{cov.HandlersTotal} branches={cov.BranchesTaken}/{cov.BranchesTotal} decision_rows={cov.DecisionRowsHit}/{cov.DecisionRowsTotal} {vacuity}{keysPart}");
            }
            foreach (var r in rep.Reductions ?? [])
                stdout.WriteLine($"{t.Cyan("[REDUCE]")} {r}");
            foreach (var w in rep.Warnings ?? [])
                if (w.StartsWith("Coverage: effect ", StringComparison.Ordinal))
                    stdout.WriteLine($"{t.Cyan("[EFFECT]")} bounded {w["Coverage: effect ".Length..]}");
                else
                    stdout.WriteLine($"  [{t.Warn("WARN")}] {w}");
            if (showDomains)
            {
                if (rep.DerivedDomains is { } dd)
                    foreach (var (k, dv) in dd.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                        stdout.WriteLine($"  {t.Dim("[DOMAIN]")} {k} = {dv}");
                if (rep.Coverage?.ActorKeyCounts is { Count: > 0 } ak)
                    foreach (var (actor, count) in ak.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                        stdout.WriteLine($"  {t.Dim("[KEYS]")}   {actor} = {count}");
            }
            if (refineDomains && assured is not null)
            {
                if (assured.AppliedRefinements.TryGetValue(v.Name, out var certified))
                {
                    PrintRefinement(stdout, t, v, certified);
                    checkedVerify = certified.Apply(v);
                }
                else if (refinements.TryGetValue(v, out var planned) && !planned.IsEmpty)
                    stdout.WriteLine($"  [{t.Warn("DOMAIN")}] {v.Name}: refined domains exceed the state budget; checked and certified the derived domains. Planned {planned.Describe()}.");
            }
            else if (refineDomains && rep.Passed)
            {
                var refinement = Refinement(v);
                PrintRefinement(stdout, t, v, refinement);
                if (!refinement.IsEmpty)
                {
                    var outcome = DomainRefiner.Refine(spec, v, refinement, failOnVacuity);
                    var refined = outcome.Report;
                    stdout.WriteLine($"{t.Cyan("[MODEL]")}  {v.Name} (refined domains): {(refined.Passed ? t.Pass() : t.Fail())} {t.Dim($"(states={refined.ExploredStates}, transitions={refined.TransitionsExplored}, {refined.ElapsedMs}ms)")}");
                    foreach (var finding in outcome.Findings())
                        stdout.WriteLine($"  [{t.Warn("DOMAIN")}] {finding}");
                    if (!outcome.Changed)
                        stdout.WriteLine(t.Dim($"  [DOMAIN] {v.Name}: refined domains reached no new branch, invariant boundary or verdict."));
                    // The other backends (and emitted TLA+) check the same refined abstraction. A refined space that no
                    // longer fits MaxStates is reported above and keeps the derived domains' verdict.
                    checkedVerify = outcome.Refined;
                    if (!refined.Passed && refined.FailureKind != "StateLimitExceeded") rep = refined;
                }
            }
            gathered.AddModel(checkedVerify, rep);
            if (emitTlaDir is not null)
            {
                Directory.CreateDirectory(emitTlaDir);
                var tlaFile = Path.Combine(emitTlaDir, $"{spec.Name}_{v.Name}.tla");
                var cfgFile = Path.Combine(emitTlaDir, $"{spec.Name}_{v.Name}.cfg");
                try
                {
                    var content = backend == "apalache"
                        ? SymbolicBackends.EmitTypedTlaModule(spec, checkedVerify)
                        : TlaEmitter.EmitTlaModule(spec, checkedVerify);
                    await File.WriteAllTextAsync(tlaFile, content);
                    await File.WriteAllTextAsync(cfgFile, TlaEmitter.EmitTlcConfig(spec, checkedVerify, snowcatTyped: backend == "apalache"));
                    stdout.WriteLine($"{t.Cyan("[TLA+]")}   Emitted {tlaFile} + {cfgFile}");
                }
                catch (TlaEmitException ex)
                {
                    stdout.WriteLine($"{t.Cyan("[TLA+]")}   {t.Warn("not emitted")}: {ex.Message}");
                    if (rep.Passed && (v.HasMonitors || v.FairDeliveryPerKey || v.ConservationClaims.Count > 0 || v.KeyRelationClaims.Count > 0 ||
                        spec.Verifications.Any(s => s.EffectList.Count > 0))) return 1;
                }
            }
            if (emitTestDir is not null && rep.MonitorViolation is not null)
                stderr.WriteLine("Runtime replay does not support recurring response or precedence; use --trace-json for the BFS witness.");
            else if (emitTestDir is not null && rep.FailureKind is "SafetyInvariant" or "TemporalLiveness" && rep.CounterexampleTrace is { Count: > 0 })
            {
                var emitted = CounterexampleTestEmitter.Write(emitTestDir, spec, specPath, rep);
                stdout.WriteLine($"{t.Cyan("[TEST]")}   Emitted {emitted.ScenarioPath} + {emitted.TestPath}");
                if (emitted.Scenario.StepsWithoutEvent > 0)
                    stdout.WriteLine($"  [{t.Warn("WARN")}] {emitted.Scenario.StepsWithoutEvent} counterexample step(s) carry no replayable event; the emitted test is inconclusive until they do.");
            }
            if (!rep.Passed)
            {
                var verdict = rep.FailureKind switch
                {
                    "StateLimitExceeded" => "INCONCLUSIVE:",
                    "Vacuity" => "VACUOUS:",
                    _ => "VIOLATION:"
                };
                stderr.WriteLine($"{et.Fail(verdict)} [{rep.FailureKind}] {et.Bold(rep.ViolatedProperty ?? "")}");
                var why = OrgModelChecker.ExplainViolation(spec, checkedVerify, rep);
                if (rep.CounterexampleTrace is not null)
                    CounterexampleRenderer.Render(stderr, et, rep.CounterexampleTrace, why, rep.LoopStartIndex);
                if (traceJsonPath is not null)
                {
                    CounterexampleRenderer.WriteTraceJson(traceJsonPath, rep, why, OrgModelChecker.InitialTraceState(spec, checkedVerify));
                    var hint = spec.Verifications.Any(block => block.ConservationClaims.Count > 0)
                        ? "inspect the bounded trace in JSON; `aorg viz` does not verify conservation"
                        : "open the spec with `aorg viz` to animate it";
                    stderr.WriteLine(et.Dim($"  counterexample written to {traceJsonPath} ({hint})"));
                }
                return 1;
            }
            if (assured is not null) continue;
            if (backend == "tlc")
            {
                var tlc = await t.RunWithSpinnerAsync($"Running TLA+ TLC on {v.Name}...", () => Task.Run(() => TlcRunner.VerifyOrgSpec(spec, checkedVerify, emitTlaDir)));
                stdout.WriteLine($"{t.Cyan("[TLC]")}    {v.Name}: {(tlc.Passed ? t.Pass() : tlc.BackendError is not null ? t.Fail("ERROR") : t.Fail())} {t.Dim($"(generated={tlc.StatesGenerated}, distinct={tlc.DistinctStates}, {tlc.ElapsedMs}ms)")}");
                if (tlc.BackendError is { } backendError)
                {
                    // Not a verdict on the spec: TLC could not check it, so no counterexample is shown.
                    stderr.WriteLine($"{et.Fail("TLC BACKEND ERROR:")} {backendError}");
                    if (args.Contains("--verbose") && tlc.RawOutput.Length > 0) stderr.WriteLine(tlc.RawOutput);
                    return 1;
                }
                if (!tlc.Passed)
                {
                    if (tlc.Counterexample is { } cx)
                    {
                        var prop = cx.AorgProperty ?? tlc.ViolatedProperty;
                        stderr.WriteLine($"{et.Fail("TLC VIOLATION:")} [{cx.FailureKind}] {et.Bold(prop ?? "")}");
                        var loc = TraceLocator.LocateProperty(v, cx.AorgProperty);
                        if (loc is not null) stderr.WriteLine(et.Dim($"  property declared at {CounterexampleRenderer.Where(loc)}"));
                        CounterexampleRenderer.Render(stderr, et, cx.Steps, null, cx.LoopStartIndex);
                        if (args.Contains("--verbose")) stderr.WriteLine(tlc.RawOutput);
                    }
                    else
                    {
                        stderr.WriteLine($"{et.Fail("TLC VIOLATION:")} {tlc.ViolatedProperty}\n{tlc.RawOutput}");
                    }
                    return 1;
                }
            }
            else if (backend == "apalache")
            {
                var apa = await t.RunWithSpinnerAsync($"Running Apalache symbolic check on {v.Name}...", () => Task.Run(() => SymbolicBackends.RunApalache(spec, checkedVerify, emitTlaDir)));
                stdout.WriteLine($"{t.Cyan("[APALACHE]")} {v.Name}: {(apa.Passed ? t.Pass() : t.Fail())} {t.Dim($"({apa.Summary}, {apa.ElapsedMs}ms)")}");
                if (!apa.Passed)
                {
                    stderr.WriteLine($"{et.Fail("APALACHE FAIL:")} {apa.Summary}");
                    return 1;
                }
            }
            else if (backend == "z3")
            {
                var z3 = await t.RunWithSpinnerAsync($"Running Z3 symbolic check on {v.Name}...", () => Task.Run(() => SymbolicBackends.RunZ3Symbolic(spec, v)));
                var verdict = !z3.Passed ? t.Fail() : z3.DecisionsSkipped > 0 ? t.Warn("INCOMPLETE") : t.Pass();
                stdout.WriteLine($"{t.Cyan("[Z3]")}     {v.Name}: {verdict} {t.Dim($"({z3.Summary}, {z3.ElapsedMs}ms)")}");
                if (!z3.Passed)
                {
                    stderr.WriteLine($"{et.Fail("Z3 FAIL:")} {z3.Summary}");
                    return 1;
                }
            }
        }

        if (spec.Verifications.Count == 0)
            stdout.WriteLine("  No verify blocks: no bounded properties checked. Add a verify block to check invariants or liveness.");
        if (assured is not null)
        {
            if ((assured.Certificate ?? assured.RejectedEvidence) is { } evidence)
                AssuranceReport.Certificate(stdout, spec, evidence, modelsReported: true);
            if (assured.FailedInduction is { } report)
                ProveCommand.PrintReport(spec, report, ProveCommand.ParseOptions(args, GetOption, stderr), stdout, stderr, t, et);
            foreach (var failure in assured.Failures) stderr.WriteLine(et.Fail(failure));
            if (!assured.Passed) return 1;
        }
        if (backend == "induction" && (assured is null || ProveCommand.HasArtifactOptions(args)))
        {
            stdout.WriteLine(t.Dim("  Running unbounded inductive proofs..."));
            if (ProveCommand.Run(spec, args, GetOption, stdout, stderr, t, et, json: false, onReport: r => gathered.Induction ??= r, matrix: false) != 0)
                return 1;
        }
        // Printed before the final [OK] here; the wrapper prints it for every other exit path.
        AssuranceReport.Matrix(stdout, gathered.Rows(), t);
        gathered.MatrixPrinted = true;

        totalSw.Stop();
        stdout.WriteLine($"{t.BoldGreen("[OK]")}     Verification completed. {t.Dim($"({totalSw.ElapsedMilliseconds}ms)")}");
        return 0;
    }

    private static DomainHarvest HarvestDomains(OrgSpec spec, string[] args, TextWriter stdout, TextWriter stderr, CliTheme t)
    {
        var proveOptions = ProveCommand.ParseOptions(args, GetOption, stderr);
        var report = InductiveInvariantProver.Prove(spec, proveOptions);
        var depth = int.TryParse(GetOption(args, "--refine-depth"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var d) && d > 0 ? d : 2;
        var harvest = InductiveInvariantProver.HarvestDomainValues(spec, new DomainHarvestOptions
        {
            Depth = depth,
            Solver = proveOptions.Solver,
            Report = report.SolverAvailable ? report : null
        });
        stdout.WriteLine($"{t.Cyan("[REFINE]")} harvested {harvest.Values.Count} value(s) with {harvest.Solver} {t.Dim($"({harvest.Queries} SMT queries, depth {depth})")}");
        foreach (var note in harvest.Notes) stdout.WriteLine(t.Dim($"  [REFINE] {note}"));
        return harvest;
    }

    private static void PrintRefinement(TextWriter stdout, CliTheme t, VerifyDecl v, DomainRefinement refinement)
    {
        foreach (var note in refinement.Notes) stdout.WriteLine(t.Dim($"  [REFINE] {note}"));
        if (refinement.IsEmpty)
        {
            stdout.WriteLine($"{t.Cyan("[REFINE]")} {v.Name}: the derived domains already contain every harvested value.");
            return;
        }
        stdout.WriteLine($"{t.Cyan("[REFINE]")} {v.Name}: added {refinement.Describe()}");
        foreach (var (bound, values) in refinement.Added)
            foreach (var value in values)
                stdout.WriteLine(t.Dim($"  [REFINE] {bound}={ValueDomains.FormatValue(value.Value)}: {value.Source}"));
    }

    private static int CmdProof(string command, string[] args, TextWriter stdout, TextWriter stderr, CliTheme t, CliTheme et, bool json)
    {
        if (args.Length < 1 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            stderr.WriteLine("Usage: " + CommandUsage[command].Split('\n')[0]);
            return 1;
        }
        var spec = AorgParser.ParseFile(args[0]);
        var diags = StaticAnalyzer.Analyze(spec);
        if (diags.Any(d => d.Severity == "ERROR"))
        {
            foreach (var d in diags.Where(d => d.Severity == "ERROR"))
                stderr.WriteLine($"  [{et.Fail(d.Severity)}] {et.Bold(d.Code)}: {d.Message}");
            stderr.WriteLine($"{et.Fail("FAIL:")} Static analysis errors detected.");
            return 1;
        }
        if (command == "discover") return DiscoverCommand.Run(spec, args[1..], stdout, stderr, json);
        return ProveCommand.Run(spec, args, GetOption, stdout, stderr, t, et, json);
    }

    private static async Task<int> CmdBuildAsync(string[] args, TextWriter stdout, TextWriter stderr, CliTheme t, CliTheme et)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg build <spec.aorg> [-o <bundle.orgir.json>] [--backend bfs|tlc|apalache|z3|induction] [--sign-key <key.pem>] [--strict] [--refine-domains]"); return 1; }
        var specPath = args[0];
        var outPath = GetOption(args, "-o") ?? Path.ChangeExtension(specPath, ".orgir.json");
        var backend = (GetOption(args, "--backend") ?? "bfs").ToLowerInvariant();
        if (!ProofCertifier.Backends.Contains(backend))
        {
            stderr.WriteLine($"Unsupported --backend '{backend}'. Expected bfs, tlc, apalache, z3, or induction.");
            return 1;
        }
        var signKeyPath = GetOption(args, "--sign-key") ?? NullIfEmpty(Environment.GetEnvironmentVariable(SigningKeyEnvVar));
        bool requireStrict = args.Contains("--strict");
        bool alethe = args.Contains("--alethe-evidence");
        var tlogDir = GetOption(args, "--tlog");
        if (tlogDir is not null && signKeyPath is null)
        {
            stderr.WriteLine("--tlog logs a signed certificate: pass --sign-key or set " + SigningKeyEnvVar + ".");
            return 1;
        }

        using var signingKey = signKeyPath is null ? null : ProofSigning.LoadPrivateKeyPem(await File.ReadAllTextAsync(signKeyPath));

        var src = await File.ReadAllTextAsync(specPath);
        var spec = AorgParser.ParseFile(specPath);
        Func<VerifyDecl, DomainRefinement>? refine = null;
        if (args.Contains("--refine-domains"))
        {
            var harvest = HarvestDomains(spec, args, stdout, stderr, t);
            refine = v => DomainRefiner.Plan(spec, v.BoundedPart(), harvest);
        }
        var result = backend == "bfs"
            ? ProofCertifier.Certify(spec, backend, refineDomains: refine)
            : await t.RunWithSpinnerAsync($"Verifying {spec.Name} with {backend}...", () => Task.Run(() => ProofCertifier.Certify(spec, backend, aletheEvidence: alethe, refineDomains: refine)));
        if (!result.Passed)
        {
            foreach (var f in result.Failures) stderr.WriteLine(et.Fail(f));
            if (result.RejectedEvidence is { } evidence)
                AssuranceReport.Certificate(stderr, spec, evidence);
            if (result.FailedModel is { } model)
                AssuranceReport.Model(stderr, model.Verify, model.Report);
            if (result.FailedInduction is { } induction)
            {
                if (spec.Verifications.Count > 0)
                    stdout.WriteLine(induction.Obligations.Any(o => o.Status == InductionStatus.Violated)
                        ? "  Finite BFS checks passed, but induction found a violation. No certificate issued."
                        : spec.Verifications.Any(v => v.ConservationClaims.Count > 0)
                            ? "  Finite BFS checks passed, but conservation was not proved. No certificate issued."
                            : "  Finite BFS checks passed, but induction could not prove all effect obligations. No certificate issued.");
                ProveCommand.PrintReport(spec, induction, new(), stdout, stderr, t, et);
            }
            return 1;
        }

        var cert = result.Certificate!;
        var blockers = cert.StrictFormalBlockers();
        if (requireStrict && blockers.Count > 0)
        {
            stderr.WriteLine($"{et.Fail("[NOT STRICT]")} --strict requires a strict_formal certificate:");
            foreach (var b in blockers) stderr.WriteLine($"  - {b}");
            AssuranceReport.Certificate(stderr, spec, cert);
            return 1;
        }

        var bundle = ProofCertifier.Seal(spec, src, cert, signingKey);
        if (tlogDir is not null)
            bundle = bundle with { Attestation = bundle.Attestation! with { Transparency = LocalTransparencyLog.Open(tlogDir).Append(bundle.Attestation.Envelope!) } };
        var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(outPath, bundle.ToManifestJson());

        stdout.WriteLine($"{t.BoldGreen("Built verified OrgBundle")} -> {t.Bold(outPath)}");
        stdout.WriteLine($"  {t.Dim("contract_sha256:")} {bundle.ContractSha256}");
        stdout.WriteLine($"  {t.Dim("law_sha256     :")} {bundle.LawSha256}");
        stdout.WriteLine($"  {t.Dim("ir_sha256      :")} {cert.IrSha256}");
        stdout.WriteLine($"  {t.Dim("attestation    :")} {t.Cyan(cert.Tier)} {t.Dim($"(completed engines={cert.Engine}, {cert.Coverage.DecisionsTotal} decision table(s))")}");
        AssuranceReport.Certificate(stdout, spec, cert);
        stdout.WriteLine($"  {t.Dim("signature      :")} {(bundle.Attestation?.Envelope is { } env ? $"DSSE ECDSA-P256 keyid={env.Signatures[0].Keyid[..16]}..." : "unsigned (StrictFormal runtimes must re-verify on load)")}");
        if (bundle.Attestation?.Transparency is { } logged)
            stdout.WriteLine($"  {t.Dim("transparency   :")} log index {logged.LogIndex} (tree size {logged.InclusionProof.TreeSize}, log {logged.LogId[..16]}...)");
        if (cert.Evidence is { } carried)
            stdout.WriteLine($"  {t.Dim("evidence       :")} {carried.Obligations.Count} checkable inductive step(s) covering " +
                $"{carried.Obligations.SelectMany(o => o.Covers).Distinct().Count()} invariant claim(s)" +
                (carried.Obligations.Any(o => o.Queries.Any(q => q.Proof is not null)) ? " with Alethe proofs" : ""));
        if (blockers.Count > 0)
        {
            stdout.WriteLine($"  {t.Yellow("not strict_formal:")}");
            foreach (var b in blockers) stdout.WriteLine($"    - {b}");
        }
        return 0;
    }

    private const string SigningKeyEnvVar = "AORG_PROOF_SIGNING_KEY";

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static async Task<int> CmdKeygenAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var prefix = GetOption(args, "-o") ?? "aorg-proof";
        var privPath = prefix + ".key.pem";
        var pubPath = prefix + ".pub.pem";
        if (File.Exists(privPath) && !args.Contains("--force"))
        {
            stderr.WriteLine($"{privPath} already exists. Pass --force to overwrite.");
            return 1;
        }
        var dir = Path.GetDirectoryName(Path.GetFullPath(privPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var (priv, pub, keyId) = ProofSigning.GenerateKeyPair();
        await File.WriteAllTextAsync(privPath, priv);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(privPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await File.WriteAllTextAsync(pubPath, pub);
        stdout.WriteLine($"Generated ECDSA P-256 proof signing key (keyid {keyId})");
        stdout.WriteLine($"  private: {privPath}  (aorg build --sign-key {privPath})");
        stdout.WriteLine($"  public : {pubPath}  (trust with {ProofTrustOptions.TrustedKeysEnvVar} or --trusted-key)");
        return 0;
    }

    private static async Task<int> CmdVerifyBundleAsync(string[] args, TextWriter stdout, TextWriter stderr, CliTheme t, CliTheme et)
    {
        if (args.Length < 1)
        {
            stderr.WriteLine("Usage: aorg verify-bundle <bundle.orgir.json> [--policy dev|strict|unsafe] [--trusted-key <pub.pem>]... [--reverify]");
            return 1;
        }
        var policy = (GetOption(args, "--policy") ?? "strict").ToLowerInvariant() switch
        {
            "unsafe" or "unsafe_unverified" => ProofPolicy.UnsafeUnverified,
            "dev" or "dev_bfs" => ProofPolicy.DevBfs,
            "strict" or "strict_formal" or "production" => ProofPolicy.StrictFormal,
            var p => throw new ArgumentException($"Unsupported --policy '{p}'. Expected dev, strict, or unsafe.")
        };
        var keyPaths = GetOptions(args, "--trusted-key");
        var minVer = GetOption(args, "--min-verifier-version");
        var envMinVer = Environment.GetEnvironmentVariable(ProofTrustOptions.MinVerifierVersionEnvVar);
        var effectiveMinVer = !string.IsNullOrWhiteSpace(minVer)
            ? minVer.Trim()
            : (!string.IsNullOrWhiteSpace(envMinVer) ? envMinVer.Trim() : null);
        ProofTrustOptions trust;
        try
        {
            trust = ProofTrustOptions.FromEnvironment(includeTrustedKeys: keyPaths.Count == 0) with { MinVerifierVersion = effectiveMinVer };
            if (keyPaths.Count > 0) trust = trust with { TrustedKeys = ProofTrustOptions.LoadKeys(keyPaths) };
            if (GetOption(args, "--advisories") is { } advisories)
            {
                // Flags override, but never drop, the environment's advisory authentication and pin.
                var advisoryKeys = GetOptions(args, "--advisory-key");
                if (advisoryKeys.Count == 0 && NullIfEmpty(Environment.GetEnvironmentVariable(ProofTrustOptions.AdvisoryKeysEnvVar)) is { } envKeys)
                    advisoryKeys = [.. ProofTrustOptions.SplitPathList(envKeys)];
                trust = trust with { Advisories = ProofAdvisoryList.Load(advisories, advisoryKeys.Count > 0 ? ProofTrustOptions.LoadKeys(advisoryKeys) : null,
                    GetOption(args, "--advisories-sha256") ?? Environment.GetEnvironmentVariable(ProofTrustOptions.AdvisoriesSha256EnvVar)) };
            }
            if (GetOptions(args, "--tlog-key") is { Count: > 0 } logKeys) trust = trust with { TransparencyLogKeys = ProofTrustOptions.LoadKeys(logKeys) };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException or ArgumentException)
        {
            stderr.WriteLine($"{et.Fail("REJECTED")} cannot load proof trust settings: {ex.Message}");
            return 1;
        }
        if (args.Contains("--require-tlog")) trust = trust with { RequireTransparency = true };
        if (args.Contains("--require-runtime-conformance")) trust = trust with { RequireRuntimeConformance = true };
        if (args.Contains("--require-checked")) trust = trust with { RequireCheckedEvidence = true };
        if (args.Contains("--check-evidence") || trust.RequireCheckedEvidence) trust = trust.WithEvidenceChecking();
        if (args.Contains("--reverify")) trust = trust.WithReverification();

        var json = await File.ReadAllTextAsync(args[0]);
        OrgBundle bundle;
        AcceptedProof? accepted;
        try
        {
            bundle = OrgBundle.FromManifestJson(json, policy, trust, out accepted);
        }
        catch (OrgBundleIntegrityException ex)
        {
            stderr.WriteLine($"{et.Fail("REJECTED")} {ex.Message}");
            return 1;
        }

        var (ir, abstraction) = bundle.GetProofDigests();
        var effective = bundle.Spec.Assurance is null ? policy : ProofPolicy.StrictFormal;
        stdout.WriteLine($"{t.BoldGreen("ACCEPTED")} {bundle.Spec.Name} v{bundle.Spec.Version} under ProofPolicy.{effective}");
        stdout.WriteLine($"  {t.Dim("contract_sha256   :")} {bundle.ContractSha256}");
        stdout.WriteLine($"  {t.Dim("law_sha256        :")} {bundle.LawSha256}");
        stdout.WriteLine($"  {t.Dim("ir_sha256         :")} {ir}");
        stdout.WriteLine($"  {t.Dim("abstraction_sha256:")} {abstraction}");
        var supplied = bundle.Attestation?.Certificate;
        stdout.WriteLine($"  Supplied (informational): {(supplied is null ? "no certificate copy" : $"tier={supplied.Tier} engine={supplied.Engine}")}; " +
            $"{bundle.Attestation?.Envelope?.Signatures?.Count ?? 0} DSSE signature(s)");
        if (accepted is null)
        {
            stdout.WriteLine(policy switch
            {
                ProofPolicy.DevBfs when bundle.Spec.Verifications.Any(v => v.ConservationClaims.Count > 0)
                    => "  Accepted on attestation and matching conservation evidence; no trusted signature or local proof required.",
                ProofPolicy.DevBfs => "  Accepted on attestation only; no trusted signature or local proof required.",
                _ => "  Integrity checks only; proof policy disabled."
            });
            return 0;
        }
        if (accepted is AcceptedProof.Signed signed)
            stdout.WriteLine($"  Accepted evidence: trusted DSSE signature (keyid={signed.KeyId})");
        else if (accepted is AcceptedProof.Reverified local)
        {
            if (local.SignatureFailure is { } reason) stdout.WriteLine($"  Not accepted: {reason}");
            stdout.WriteLine("  Accepted evidence: local BFS re-verification (not the supplied certificate)");
        }
        var cert = accepted.Certificate;
        stdout.WriteLine($"  {t.Dim("certificate       :")} tier={accepted.Tier} completed engines={cert.Engine} verifier={cert.Verifier.Tool}/{cert.Verifier.Version}");
        var admission = accepted.Admission;
        if (admission.Transparency is { } logged)
            stdout.WriteLine($"  transparency log: entry {logged.LogIndex} of {logged.TreeSize} in '{logged.Origin}' (log {logged.LogId[..16]}...)");
        if (admission.AdvisoriesChecked > 0)
            stdout.WriteLine($"  soundness advisories: none of {admission.AdvisoriesChecked} affect verifier {cert.Verifier.Tool}/{cert.Verifier.Version}");
        if (admission.RuntimeVectorsMatched is { } matched)
            stdout.WriteLine($"  runtime conformance: {matched}/{cert.Runtime?.Vectors.Count ?? 0} golden vector(s) reproduced by this kernel");
        if (admission.Evidence is { } evidence)
        {
            stdout.WriteLine($"  proof evidence: {evidence.CheckedClaims.Count} unbounded claim(s) independently checked; " +
                $"{evidence.UncheckedValidatedClaims.Count} of {evidence.ValidatedClaims} fuzz-validated claim(s) unchecked");
            foreach (var o in evidence.Obligations)
                stdout.WriteLine($"    {(o.Checked ? t.Green("checked") : t.Yellow("unchecked"))} {o.Kind} {o.Subject}: {o.Detail} [{o.Mode}]");
            stdout.WriteLine("    Bounded BFS results are not re-checked; they rest on the trusted signature or on-load re-verification.");
        }
        AssuranceReport.Certificate(stdout, bundle.Spec, cert);
        return 0;
    }

    private static async Task<int> CmdTlogAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args is ["init", var dir, ..])
        {
            var log = LocalTransparencyLog.Init(dir, GetOption(args, "--origin") ?? $"aorg-tlog/{Path.GetFileName(Path.GetFullPath(dir))}");
            stdout.WriteLine($"Created transparency log {log.LogId} in {dir}");
            stdout.WriteLine($"  trust with {ProofTrustOptions.TransparencyLogKeysEnvVar} or --tlog-key {Path.Combine(dir, "log.pub.pem")}");
            return 0;
        }
        if (args is ["append", var bundlePath, ..] && GetOption(args, "--log") is { } logDir)
        {
            // Edit only the attestation so the hashed `ir` bytes stay exactly as built.
            var manifest = JsonNode.Parse(await File.ReadAllTextAsync(bundlePath))?.AsObject();
            var envelope = manifest?["attestation"]?["envelope"]?.Deserialize<DsseEnvelope>(ProofSigning.JsonOptions);
            if (manifest is null || envelope is null)
            {
                stderr.WriteLine($"{bundlePath} has no signed certificate envelope to log.");
                return 1;
            }
            var entry = LocalTransparencyLog.Open(logDir).Append(envelope);
            manifest["attestation"]!["transparency"] = JsonSerializer.SerializeToNode(entry, ProofSigning.JsonOptions);
            await File.WriteAllTextAsync(bundlePath, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }));
            stdout.WriteLine($"Logged {bundlePath} at index {entry.LogIndex} (tree size {entry.InclusionProof.TreeSize})");
            return 0;
        }
        stderr.WriteLine("Usage: " + CommandUsage["tlog"]);
        return 1;
    }

    private static async Task<int> CmdAdvisoriesAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args is not ["sign", var path, ..] || GetOption(args, "--sign-key") is not { } keyPath)
        {
            stderr.WriteLine("Usage: " + CommandUsage["advisories"]);
            return 1;
        }
        var list = ProofAdvisoryList.Parse(await File.ReadAllBytesAsync(path));
        using var key = ProofSigning.LoadPrivateKeyPem(await File.ReadAllTextAsync(keyPath));
        var outPath = GetOption(args, "-o") ?? Path.ChangeExtension(path, ".signed.json");
        await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(list.Sign(key), new JsonSerializerOptions(ProofSigning.JsonOptions) { WriteIndented = true }));
        stdout.WriteLine($"Signed {list.Advisories.Count} advisory(ies) -> {outPath} (keyid {ProofSigning.KeyId(key)})");
        return 0;
    }

    private static async Task<int> CmdContractsAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg contracts <spec.aorg> --lang <csharp|python> [-o <file>]"); return 1; }
        var specPath = args[0];
        var lang = (GetOption(args, "--lang") ?? "python").ToLowerInvariant();
        var outPath = GetOption(args, "-o");

        var spec = AorgParser.ParseFile(specPath);
        var code = lang switch
        {
            "python" or "py" => ContractCodeEmitter.EmitPythonContracts(spec),
            "csharp" or "cs" or "c#" => ContractCodeEmitter.EmitCSharpContracts(spec),
            _ => throw new ArgumentException($"Unsupported --lang '{lang}'. Use 'csharp' or 'python'.")
        };

        if (outPath is not null)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(outPath, code);
            stdout.WriteLine($"Emitted {lang} Plane 2 zero-logic contracts -> {outPath}");
        }
        else
        {
            stdout.Write(code);
        }
        return 0;
    }

    private static async Task<int> CmdDiffAsync(string[] args, TextWriter stdout, TextWriter stderr, CliTheme theme, bool json, CancellationToken ct)
    {
        if (args.Length < 2) { stderr.WriteLine("Usage: aorg diff <old.aorg> <new.aorg> [--impact]"); return 1; }
        bool impact = args.Contains("--impact");
        var failOn = GetOption(args, "--fail-on");
        if (failOn is not null && !impact)
        {
            stderr.WriteLine("--fail-on requires --impact.");
            return 1;
        }
        if (failOn is not (null or "confirmed" or "review"))
        {
            stderr.WriteLine("--fail-on must be `confirmed` or `review`.");
            return 1;
        }
        var oldSpec = AorgParser.ParseFile(args[0]);
        OrgSpec newSpec;
        try { newSpec = AorgParser.ParseFile(args[1]); }
        catch (FormatException ex)
        {
            stderr.WriteLine(theme.FormatParseError(args[1], ex));
            return 1;
        }

        if (!(impact && json))
        {
            var oldB = OrgBundle.ComputeHashes(oldSpec);
            var newB = OrgBundle.ComputeHashes(newSpec);
            var cls = StateMigrator.ClassifyUpgrade(oldSpec, newSpec);
            stdout.WriteLine($"Old: {oldSpec.Name} v{oldSpec.Version} | contract={oldB.ContractSha256[..12]} | law={oldB.LawSha256[..12]}");
            stdout.WriteLine($"New: {newSpec.Name} v{newSpec.Version} | contract={newB.ContractSha256[..12]} | law={newB.LawSha256[..12]}");
            stdout.WriteLine($"Status: {cls.Classification} ({cls.Detail})");
        }
        if (!impact) return 0;

        var oldLabel = GetOption(args, "--old-label") ?? args[0];
        var newLabel = GetOption(args, "--new-label") ?? args[1];
        int maxStates = 200_000;
        if (args.Contains("--max-states") && (!int.TryParse(GetOption(args, "--max-states"), out maxStates) || maxStates <= 0))
        {
            stderr.WriteLine("--max-states must be a positive integer.");
            return 1;
        }
        var tracePath = GetOption(args, "--trace");
        CounterfactualTraceParse? trace = null;
        CounterfactualOptions? replay = null;
        if (tracePath is not null && !tracePath.StartsWith("--", StringComparison.Ordinal))
        {
            trace = CounterfactualComparer.ParseTrace(await File.ReadAllTextAsync(tracePath, ct));
            if (trace.MalformedLines > 0 || trace.Records.Count == 0)
            {
                stderr.WriteLine(trace.MalformedLines > 0
                    ? $"Malformed replay record(s) in {tracePath}: {string.Join(", ", trace.MalformedLineNumbers)}."
                    : $"No replayable turns in {tracePath}.");
                return 1;
            }
            var bindings = GetOption(args, "--bindings") is { } path ? OrgBindingsLoader.LoadFile(path) : null;
            replay = new CounterfactualOptions
            {
                TraceTruncated = trace.Truncated,
                BaselineTunables = bindings?.Tunables,
                CandidateTunables = bindings?.Tunables,
                Costs = new CounterfactualCostModel
                {
                    ToolUsd = bindings?.Tools?.Where(p => p.Value.CostUsdPerCall > 0)
                        .ToDictionary(p => p.Key, p => p.Value.CostUsdPerCall, StringComparer.Ordinal),
                    Sources = ["Tool prices: configured cost_usd_per_call or the spec's declared cost_usd."]
                }
            };
        }
        if (args.Contains("--bindings") && (trace is null || GetOption(args, "--bindings") is null))
        {
            stderr.WriteLine("Use --bindings <file.toml> with --impact --trace <flight.jsonl>.");
            return 1;
        }
        var report = PolicyImpactAnalyzer.Analyze(oldSpec, newSpec, new PolicyImpactOptions
        {
            MaxStates = maxStates,
            BaselinePath = args[0],
            CandidatePath = args[1],
            BaselineLabel = oldLabel,
            CandidateLabel = newLabel,
            ReplayTrace = trace?.Records,
            ReplayOptions = replay
        }, ct);
        if (json) stdout.WriteLine(DiffImpactCommand.ToJson(report));
        else DiffImpactCommand.RenderText(stdout, theme, report, args.Contains("--trace"));
        if (GetOption(args, "--json-out") is { } jsonOut)
            await WriteOutputAsync(jsonOut, DiffImpactCommand.ToJson(report));
        if (GetOption(args, "--markdown") is { } markdownOut)
            await WriteOutputAsync(markdownOut, DiffImpactCommand.RenderMarkdown(report, oldLabel, newLabel));

        bool fail = failOn switch
        {
            "confirmed" => report.Verdict == ImpactVerdicts.BehaviorChanged,
            "review" => report.Verdict != ImpactVerdicts.NoChangeFound,
            _ => false
        };
        return fail ? 1 : 0;

        static async Task WriteOutputAsync(string path, string content)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(path, content);
        }
    }

    private static Task<int> CmdSimulateAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1)
        {
            stderr.WriteLine("Usage: aorg simulate <spec.aorg> [--world <Name>] [--runs N] [--seed N] [--bindings <aorg.dev.toml>] [--json]");
            return Task.FromResult(1);
        }
        var specPath = args[0];
        var worldName = GetOption(args, "--world");
        int? runsOverride = int.TryParse(GetOption(args, "--runs"), out var r) ? r : null;
        int? seedOverride = int.TryParse(GetOption(args, "--seed"), out var s) ? s : null;
        var bindingsPath = GetOption(args, "--bindings");
        bool asJson = args.Contains("--json");

        var spec = AorgParser.ParseFile(specPath);
        WorldDecl? world = null;
        if (worldName is not null)
        {
            world = spec.Worlds.FirstOrDefault(w => string.Equals(w.Name, worldName, StringComparison.Ordinal));
            if (world is null)
            {
                stderr.WriteLine($"World '{worldName}' not found. Available: {string.Join(", ", spec.Worlds.Select(w => w.Name))}");
                return Task.FromResult(1);
            }
        }

        IReadOnlyDictionary<string, double>? tunables = null;
        IReadOnlyDictionary<string, double>? toolCosts = null;
        if (bindingsPath is not null)
        {
            var cfg = OrgBindingsLoader.LoadFile(bindingsPath);
            tunables = cfg.Tunables;
            toolCosts = (cfg.Tools ?? new Dictionary<string, ToolBindingEntry>())
                .ToDictionary(kv => kv.Key, kv => kv.Value.CostUsdPerCall, StringComparer.Ordinal);
        }

        var report = WorldSimulator.Run(spec, world, runsOverride, seedOverride, tunables, toolCosts);
        if (asJson)
        {
            stdout.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return Task.FromResult(0);
        }

        var slaPct = (report.SlaBreachRate * 100.0).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        stdout.WriteLine($"[SIMULATE] {report.OrgName} | world={report.WorldName} | runs={report.Runs} | seed={report.Seed} | {report.ElapsedMs}ms");
        stdout.WriteLine($"  Latency (ms)   : p50={report.LatencyP50Ms.ToString("0.0", CultureInfo.InvariantCulture)} | p95={report.LatencyP95Ms.ToString("0.0", CultureInfo.InvariantCulture)} | p99={report.LatencyP99Ms.ToString("0.0", CultureInfo.InvariantCulture)}");
        stdout.WriteLine($"  Cost & Breaches: mean=${report.MeanCostUsd.ToString("0.0000", CultureInfo.InvariantCulture)} | role_tasks={report.TotalRoleTasksAssigned} | sla_breaches={report.SlaBreaches} ({slaPct}) | budget_breaches={report.BudgetBreaches}");
        if (report.EscalationsByRole.Count > 0)
            stdout.WriteLine($"  Role Queue     : {string.Join(", ", report.EscalationsByRole.Select(kv => $"{kv.Key}={kv.Value}"))}");
        if (report.DecisionCounts.Count > 0)
            stdout.WriteLine($"  Decisions      : {string.Join(", ", report.DecisionCounts.Select(kv => $"{kv.Key}:{kv.Value}"))}");
        return Task.FromResult(0);
    }

    private static async Task<int> CmdConformanceAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg conformance <spec.aorg> -o <vectors.json>"); return 1; }
        var specPath = args[0];
        var outPath = GetOption(args, "-o") ?? Path.ChangeExtension(specPath, ".conformance.json");
        var src = await File.ReadAllTextAsync(specPath);
        var spec = AorgParser.ParseFile(specPath);
        var bundle = OrgBundle.Build(spec, src);
        var suite = ConformanceExporter.GenerateForSpec(bundle);
        await File.WriteAllTextAsync(outPath, ConformanceExporter.ToJson(suite));
        stdout.WriteLine($"Exported {suite.Vectors.Count} golden OrgStepKernel conformance vectors -> {outPath}");
        return 0;
    }

    private static async Task<int> CmdReplayAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 1 || (args.Length > 0 && args[0].EndsWith(CounterexampleScenario.FileSuffix, StringComparison.OrdinalIgnoreCase)))
            return await CmdReplayCounterexampleAsync(args[0], stdout);
        if (args.Length < 2) { stderr.WriteLine("Usage: aorg replay <bundle.orgir.json> <trace.json|trace.jsonl> | aorg replay <scenario.replay.json>"); return 1; }
        var bundle = OrgBundle.FromManifestJson(await File.ReadAllTextAsync(args[0]), ProofPolicy.DevBfs);
        var entries = LearnLoopEngine.LoadTraces(args[1]);
        var messages = bundle.Spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        var kernel = new OrgStepKernel(bundle.Spec);
        var states = new Dictionary<string, ActorInstanceState>(StringComparer.Ordinal);
        var queue = new Queue<(OrgEnvelope Env, IReadOnlyList<object?>? Effects)>(
            entries.Select(e => (e.RestoreEnvelope(messages), (IReadOnlyList<object?>?)e.EffectResults)));
        int idx = 0;

        while (queue.Count > 0)
        {
            var (env, effects) = queue.Dequeue();
            idx++;
            var actor = bundle.Spec.Actors.First(a => a.Name == env.Target);
            var key = actor.KeyBy is not null && env.Payload.TryGetValue(actor.KeyBy.Name, out var kv) ? kv?.ToString() ?? env.CorrelationId : env.CorrelationId;
            var skey = $"{actor.Name}::{key}";
            if (!states.TryGetValue(skey, out var st)) st = ActorInstanceState.CreateInitial(actor);

            var session = kernel.BeginTurn(actor, key, st, env);
            var step = session.Advance();
            int effIdx = 0;
            while (step is NeedPreCommitEffect need)
            {
                if (effects is null || effIdx >= effects.Count)
                {
                    stderr.WriteLine($"  [{idx}] MISSING_EFFECT {skey}: recorded EffectResults required for {need.Effect.GetType().Name} (envelope={env.EnvelopeId})");
                    return 1;
                }
                step = session.Resume(need.ContinuationId, OrgValueTypes.Coerce(effects[effIdx++], null));
            }

            if (step is Committed c)
            {
                // A stateless turn that was retried is recorded again and has to run again.
                if (!actor.IsStateless) states[skey] = c.NewState;
                stdout.WriteLine($"  [{idx}] COMMIT {skey} on {env.MsgType} -> outbox={c.Outbox.Count}");
                foreach (var unstashed in c.UnstashedToReplay)
                    queue.Enqueue((unstashed, null));
            }
            else if (step is Stashed s)
            {
                states[skey] = s.UpdatedState;
                stdout.WriteLine($"  [{idx}] STASH  {skey} deferred {env.EnvelopeId}");
            }
            else if (step is DuplicateEnvelopeIgnored)
            {
                stdout.WriteLine($"  [{idx}] DEDUP  {skey} ignored {env.EnvelopeId}");
            }
            else if (step is ContractViolation cv)
            {
                stderr.WriteLine($"  [{idx}] VIOLATION {skey}: {cv.Code} {cv.Detail}");
                return 1;
            }
            else
            {
                stdout.WriteLine($"  [{idx}] {step.GetType().Name} {skey}");
            }
        }

        stdout.WriteLine($"Replayed {idx} envelope(s) with 0 invariant violations.");
        return 0;
    }

    private static async Task<int> CmdReplayCounterexampleAsync(string scenarioPath, TextWriter stdout)
    {
        var result = await CounterexampleReplayer.ReplayFileAsync(scenarioPath);
        stdout.Write(result.Describe());
        return result.Verdict switch
        {
            ReplayVerdict.Reproduced => 1,
            ReplayVerdict.Inconclusive => 2,
            _ => 0
        };
    }

    private static async Task<int> CmdFormatAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        if (args is not ([_] or [_, "--check"]) || args[0].StartsWith('-'))
        {
            stderr.WriteLine(CommandUsage["fmt"]);
            return 1;
        }
        var path = Path.GetFullPath(args[0]);
        var bytes = await File.ReadAllBytesAsync(path, ct);
        var hasBom = bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble);
        string source;
        try
        {
            source = new System.Text.UTF8Encoding(false, true).GetString(bytes.AsSpan(hasBom ? 3 : 0));
        }
        catch (System.Text.DecoderFallbackException)
        {
            throw new FormatException("Formatting requires a valid UTF-8 source file.");
        }
        if (source.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
            throw new FormatException("Cannot format a file containing binary control characters.");

        AorgParser.ValidateSyntax(source);
        var formatted = AorgFormatter.Format(source);
        if (source == formatted) return 0;
        if (args.Length == 2)
        {
            stderr.WriteLine($"Needs formatting: {args[0]}");
            return 1;
        }
        AorgParser.ValidateSyntax(formatted);
        WriteFileAtomic(path, hasBom ? "\uFEFF" + formatted : formatted);
        stdout.WriteLine($"Formatted {args[0]}");
        return 0;
    }

    private static async Task<int> CmdInitAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg init <dir> --target <maf|langgraph>"); return 1; }
        var targetDir = args[0];
        var target = (GetOption(args, "--target") ?? "maf").ToLowerInvariant();
        if (target is not ("maf" or "langgraph"))
        {
            stderr.WriteLine($"Unknown --target '{target}'. Expected 'maf' or 'langgraph'.");
            return 1;
        }
        Directory.CreateDirectory(Path.Combine(targetDir, "specs"));
        Directory.CreateDirectory(Path.Combine(targetDir, "bindings"));

        const string starterSpec = """
            org StarterOrg version "0.1.0"

            msg WorkRequest(req_id: Id, body: Str, amount: Int)
            msg WorkProposal(req_id: Id, summary: Str, amount: Int)
            msg WorkDone(req_id: Id, amount: Int)

            approval ApproveWork(summary: Str, amount: Int) {
              prompt "Approve this work request?"
              optional reason: Str = ""
            }

            irreversible tool ActionApi {
              execute_action(req_id: Id, amount: Int) -> Str
            }

            memory OrgRules: artifact Internal
            group WorkerContext {
              OrgRules: read
            }

            decision PolicyTier(amount: Int) first {
              amount <= 100 => Auto
              else => RoleReview
            }

            role Lead sla 4h timeout expire

            agent WorkerAgent {
              model "default-llm" turns 4
              memory WorkerContext
              decisions PolicyTier
              receives WorkRequest
              emits WorkProposal -> GateActor
              escalates Lead
              "Analyze WorkRequest against OrgRules and emit WorkProposal to GateActor."
            }

            actor GateActor[req_id: Id] {
              state {
                done = false
                amount = 0
                pending_amount = 0
                approvals: Set<Role> = {}
              }
              action execute(n: Int) {
                done = true
                amount = n
                call ActionApi.execute_action(req_id, n)
                emit WorkDone(req_id, n) -> External
              }
              on r: WorkRequest from Client {
                require !done
                emit WorkRequest(req_id, r.body, r.amount) -> WorkerAgent
              }
              on WorkProposal {summary, amount: proposed} from WorkerAgent {
                require !done && pending_amount == 0
                match PolicyTier(proposed) {
                  Auto => do execute(proposed)
                  RoleReview => {
                    pending_amount = proposed
                    assign ApproveWork(summary, proposed) -> Lead on_hash req_id
                  }
                }
              }
              on sig: ApproveWork from Lead {
                require !done && pending_amount > 0
                if sig.approved {
                  approvals += sig.role
                  do execute(pending_amount)
                } else {
                  pending_amount = 0
                }
              }
            }

            policy Controls {
              deny agent(*) -> tool(ActionApi)
            }

            verify StarterProof {
              bounds {
                Id: {"R1"}
                amount: {50, 500}
                max_mailboxes: 4
                max_agent_steps: 2
              }
              input Client: WorkRequest -> GateActor
              for GateActor {
                invariant HighAmountRequiresLead: (done && amount > 100) implies (Lead in approvals)
              }
            }

            """;

        const string starterBindings = """
            [foundry]
            endpoint = "https://your-foundry-account.cognitiveservices.azure.com"

            [models.tiers."default-llm"]
            provider = "foundry"
            deployment = "gpt-5.4-mini"
            protocol = "chat_completions"
            """;

        await File.WriteAllTextAsync(Path.Combine(targetDir, "specs", "org.aorg"), starterSpec);
        await File.WriteAllTextAsync(Path.Combine(targetDir, "bindings", "aorg.dev.toml"), starterBindings);

        if (target == "langgraph")
        {
            var spec = AorgParser.Parse(starterSpec);
            await File.WriteAllTextAsync(Path.Combine(targetDir, "contracts.py"), ContractCodeEmitter.EmitPythonContracts(spec));
        }

        stdout.WriteLine($"Initialized auto-org ({target}) starter project in {targetDir}");
        stdout.WriteLine($"  Next: aorg verify {Path.Combine(targetDir, "specs", "org.aorg")}");
        stdout.WriteLine($"  Skills: aorg skill install --dir {targetDir}");
        return 0;
    }

    private sealed class AutoApproveHandler(OrgSpec spec) : IRoleTaskHandler
    {
        public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest req, CancellationToken ct = default)
            => new AutoRespondRoleTaskHandler(spec, preferAuthorize: true, principal: $"auto-{req.RoleName.ToLowerInvariant()}@local")
                .AssignRoleTaskAsync(req, ct);
    }

    private sealed class AutoRejectHandler(OrgSpec spec) : IRoleTaskHandler
    {
        public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest req, CancellationToken ct = default)
            => new AutoRespondRoleTaskHandler(spec, preferAuthorize: false, principal: $"auto-{req.RoleName.ToLowerInvariant()}@local")
                .AssignRoleTaskAsync(req, ct);
    }

    private static bool CheckDecisions(OrgSpec spec, TextWriter stderr)
    {
        var results = DecisionIntervalProver.VerifyAll(spec);
        foreach (var r in results.Where(r => !r.Proved))
            stderr.WriteLine($"[SMT] {r.DecisionName}.{r.PropertyName}: {(r.Failed ? "FAIL" : "SKIPPED")} ({r.SkipReason ?? r.Counterexample})");
        return !results.Any(r => r.Failed);
    }

    private static async Task<int> CmdRunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg run <spec.aorg> [--bindings <aorg.dev.toml>] [--tools-assembly <path.dll>] [--opt k=v] [--mock-tools] [--auto-approve]"); return 1; }
        var specPath = args[0];
        var bindingsPath = GetOption(args, "--bindings");
        var toolsAssembly = GetOption(args, "--tools-assembly");
        var moduleOpts = ParseKeyValueOptions(args, "--opt");
        bool mockTools = args.Contains("--mock-tools");
        bool autoApprove = args.Contains("--auto-approve");

        var src = await File.ReadAllTextAsync(specPath, ct);
        var spec = AorgParser.ParseFile(specPath);
        var diags = StaticAnalyzer.Analyze(spec);
        if (diags.Any(d => d.Severity == "ERROR"))
        {
            foreach (var d in diags) stderr.WriteLine($"[{d.Severity}] {d.Code}: {d.Message}");
            return 1;
        }
        if (!CheckDecisions(spec, stderr)) return 1;

        VerificationReport? proof = null;
        foreach (var v in spec.Verifications)
        {
            var r = OrgModelChecker.Verify(spec, v);
            proof ??= r;
            if (!r.Passed)
            {
                stderr.WriteLine($"Spec failed verification before run: {r.ViolatedProperty}");
                return 1;
            }
        }

        var attest = new ProofAttestation("dev_bfs", true, proof?.ExploredStates ?? 0, proof?.TransitionsExplored ?? 0, [], $"aorg/{CliTheme.Version}");
        var bundle = OrgBundle.Build(spec, src, attest);
        var foundryConfig = BuildRuntimeConfig(spec, bindingsPath);

        var (module, toolAdapters, externs, moduleRoleTasks, modulePresets) = LoadToolModule(spec, toolsAssembly, moduleOpts, mockTools);
        IRoleTaskHandler roleTasks = moduleRoleTasks ?? (autoApprove ? new AutoApproveHandler(spec) : new AutoRejectHandler(spec));

        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, foundryConfig, toolAdapters, roleTasks, externs,
            proofTrust: spec.Assurance is null ? null : ProofTrustOptions.FromEnvironment().WithReverification());
        if (module is not null && engine.Sandboxes is not null)
            module.AttachSandboxes(engine.Sandboxes, engine.Sandboxes.Binding.ProfileMap.Values.FirstOrDefault());
        var scenarios = modulePresets.Count > 0 ? modulePresets : WorldScenarioDeriver.DeriveFromSpec(spec);

        stdout.WriteLine($"Running `{spec.Name}` v{spec.Version} ({scenarios.Count} scenario(s), mockTools={mockTools}, plugin={(module?.GetType().Name ?? "none")})");
        foreach (var sc in scenarios)
        {
            ct.ThrowIfCancellationRequested();
            var corrId = sc.Id;
            var payload = new Dictionary<string, object?>(sc.Payload, StringComparer.Ordinal);
            if (module is not null)
                payload = await module.PrepareInboundPayloadAsync(sc.MsgType, payload, moduleOpts, ct);
            var mdecl = spec.Messages.FirstOrDefault(m => m.Name == sc.MsgType);
            var idField = mdecl?.Fields.FirstOrDefault(f => f.TypeName == "Id")?.Name;
            if (idField is not null && (module is null || !payload.ContainsKey(idField) || string.IsNullOrWhiteSpace(payload[idField]?.ToString())))
                payload[idField] = corrId;

            stdout.WriteLine($"\n--- [{corrId}] {sc.Description} ---");
            await engine.SubmitExternalAsync(corrId, sc.ExternalSender, sc.TargetActor, sc.MsgType, payload, ct: ct);
            foreach (var ev in engine.FlightLog.Where(f => f.CorrelationId == corrId))
                stdout.WriteLine($"  • {ev.EventKind,-24} | {ev.Principal,-30} | {ev.Detail}");
        }

        return 0;
    }

    private static async Task<int> CmdVizAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg viz <spec.aorg> [--port 5179] [--bindings <aorg.dev.toml>] [--tools-assembly <path.dll>] [--opt k=v] [--mock-tools] [--prove]"); return 1; }
        var specPath = args[0];
        int port = int.TryParse(GetOption(args, "--port"), out var p) ? p : 5179;
        var bindingsPath = GetOption(args, "--bindings");
        var toolsAssembly = GetOption(args, "--tools-assembly");
        var moduleOpts = ParseKeyValueOptions(args, "--opt");
        bool mockTools = args.Contains("--mock-tools");
        bool prove = args.Contains("--prove");

        var src = await File.ReadAllTextAsync(specPath, ct);
        var spec = AorgParser.ParseFile(specPath);
        if (spec.Verifications.Any(v => v.ConservationClaims.Count > 0))
        {
            stderr.WriteLine("`aorg viz` cannot verify conservation. Use `aorg build <spec.aorg> --backend induction` " +
                "then `aorg-server --bundle <bundle.orgir.json> --proof-policy dev --ui`.");
            return 1;
        }
        var diags = StaticAnalyzer.Analyze(spec);
        if (diags.Any(d => d.Severity == "ERROR"))
        {
            foreach (var d in diags) stderr.WriteLine($"[{d.Severity}] {d.Code}: {d.Message}");
            return 1;
        }
        if (!CheckDecisions(spec, stderr)) return 1;
        VerificationReport? proof = null;
        foreach (var v in spec.Verifications)
        {
            var r = OrgModelChecker.Verify(spec, v);
            proof ??= r;
            if (!r.Passed) { proof = r; break; }
        }
        var attest = new ProofAttestation("dev_bfs", proof?.Passed ?? true, proof?.ExploredStates ?? 0, proof?.TransitionsExplored ?? 0, [], $"aorg/{CliTheme.Version}");
        var bundle = OrgBundle.Build(spec, src, attest);
        var foundryConfig = BuildRuntimeConfig(spec, bindingsPath);
        // A failing proof still opens the visualizer (unverified dev mode) so its counterexample can be animated.
        var vizPolicy = proof is { Passed: false } ? ProofPolicy.UnsafeUnverified : ProofPolicy.DevBfs;
        if (proof is { Passed: false })
            stderr.WriteLine($"[MODEL] {proof.VerifyName}: FAIL ({proof.ViolatedProperty}) — opening the counterexample player in unverified dev mode.");
        object? inductionCounterexample = null;
        if (prove && proof is not { Passed: false })
        {
            var induction = InductiveInvariantProver.Prove(spec);
            if (!induction.SolverAvailable)
                stderr.WriteLine($"[PROVE] UNAVAILABLE — {induction.Obligations.FirstOrDefault()?.Detail}");
            else if (InductionCounterexample.Select(induction) is { } failed)
            {
                inductionCounterexample = InductionCounterexample.BuildPayload(spec, failed);
                stderr.WriteLine($"[PROVE] {failed.Subject}: {(failed.Holds ? "not inductive as stated (proved with lemmas)" : AssuranceReport.Label(failed.Status))}" +
                    " — opening the induction counterexample player.");
            }
            else stdout.WriteLine("[PROVE] No induction counterexample to animate.");
        }

        var (module, toolAdapters, externs, moduleRoleTasks, modulePresets) = LoadToolModule(spec, toolsAssembly, moduleOpts, mockTools);

        var broker = new InteractiveRoleTaskBroker(moduleRoleTasks ?? new AutoApproveHandler(spec), interactiveByDefault: true);
        await using var engine = new OrgFabricEngine(bundle, vizPolicy, foundryConfig, toolAdapters, broker, externs,
            proofTrust: spec.Assurance is null ? null : ProofTrustOptions.FromEnvironment().WithReverification());
        if (module is not null && engine.Sandboxes is not null)
            module.AttachSandboxes(engine.Sandboxes, engine.Sandboxes.Binding.ProfileMap.Values.FirstOrDefault());
        var tla = TlaEmitter.EmitPreview(spec);
        var scenarios = module is not null ? modulePresets : WorldScenarioDeriver.DeriveFromSpec(spec);

        Func<string, Dictionary<string, object?>, CancellationToken, Task<Dictionary<string, object?>>>? prepare =
            module is null ? null : (msgType, payload, token) => module.PrepareInboundPayloadAsync(msgType, payload, moduleOpts, token);
        // UI dispatches go through the durable inbox like server ingress (lanes, dedup, visible queue depth) unless `[ingress] inbox = "off"`.
        await using var inbox = InboxStoreFactory.IsEnabled(foundryConfig.IngressBinding, foundryConfig.ActorBinding, stderr.WriteLine)
            ? new IngressInbox(engine, InboxStoreFactory.Create(foundryConfig.ActorBinding, foundryConfig.BaseDirectory),
                foundryConfig.IngressBinding, ownsStore: true, recoverOutboxes: true)
            : null;

        var app = AutoOrgVisualizerHost.BuildApp(new VisualizerOptions(
            spec, src, tla, proof, null, engine, foundryConfig, broker, scenarios, port, prepare,
            Inbox: inbox, InductionCounterexample: inductionCounterexample, AllowAnonymousLoopback: true));
        inbox?.Start();

        using var reg = ct.Register(() => app.Lifetime.StopApplication());
        stdout.WriteLine($"auto-org visualizer for `{spec.Name}` listening on http://127.0.0.1:{port} (plugin={(module?.GetType().Name ?? "none")}, mockTools={mockTools}, presets={scenarios.Count})");
        stdout.WriteLine("Press Ctrl+C to stop.");
        await app.RunAsync();
        return 0;
    }

    private static (
        IOrgToolModule? Module,
        IOrgToolAdapter[] Tools,
        IOrgExternDispatcher? Externs,
        IRoleTaskHandler? RoleTasks,
        IReadOnlyList<VisualizerScenario> Presets)
        LoadToolModule(OrgSpec spec, string? assemblyPath, Dictionary<string, string> opts, bool mockFallback)
    {
        IOrgToolModule? module = null;
        var toolsByName = new Dictionary<string, IOrgToolAdapter>(StringComparer.Ordinal);
        IOrgExternDispatcher? externs = null;
        IRoleTaskHandler? roleTasks = null;
        var presets = new List<VisualizerScenario>();

        if (!string.IsNullOrWhiteSpace(assemblyPath))
        {
            var fullPath = Path.GetFullPath(assemblyPath);
            var asm = System.Reflection.Assembly.LoadFrom(fullPath);
            var modType = asm.GetTypes().FirstOrDefault(t => !t.IsAbstract && !t.IsInterface && typeof(IOrgToolModule).IsAssignableFrom(t))
                ?? throw new InvalidOperationException($"No public IOrgToolModule implementation found in '{fullPath}'.");
            module = (IOrgToolModule)Activator.CreateInstance(modType)!;
            foreach (var t in module.CreateTools(opts))
                toolsByName[t.ToolName] = t;
            externs = module.CreateExterns(opts);
            roleTasks = module.CreateRoleTaskHandler(opts);
            foreach (var pr in module.GetPresets(opts))
                presets.Add(new VisualizerScenario(pr.Id, pr.Title, pr.Description, pr.ExternalSender, pr.TargetActor, pr.MsgType, pr.Payload));
        }

        if (mockFallback)
        {
            foreach (var td in spec.Tools)
                toolsByName.TryAdd(td.Name, new RecordingMockToolAdapter(td) { Enums = spec.Enums });
            externs ??= spec.ExternFunctions.Count > 0 ? new ContractSatisfyingMockExternDispatcher(spec) : null;
        }

        return (module, toolsByName.Values.ToArray(), externs, roleTasks, presets);
    }

    private static Dictionary<string, string> ParseKeyValueOptions(string[] args, string flag)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] != flag) continue;
            var kv = args[i + 1];
            var eq = kv.IndexOf('=');
            if (eq > 0) dict[kv[..eq]] = kv[(eq + 1)..];
        }
        return dict;
    }

    private static OrgRuntimeConfig BuildRuntimeConfig(OrgSpec spec, string? bindingsPath)
    {
        if (bindingsPath is not null)
            return OrgRuntimeConfig.FromBindingsFile(bindingsPath, spec);

        return new OrgRuntimeConfig(
            spec.Agents.Select(a => a.ModelTier).Distinct().ToDictionary(t => t, t => new ModelTierBinding(t)),
            spec.Judges.Select(j => j.DecisionTier).Distinct().ToDictionary(t => t, t => new DecisionTierBinding(t)),
            OrgRuntimeConfig.Section("foundry", ("endpoint", "https://localhost.invalid")));
    }

    private static async Task<int> CmdLspAsync(CancellationToken ct)
    {
        var server = new AorgLspServer(Console.OpenStandardInput(), Console.OpenStandardOutput());
        await server.RunAsync(ct).ConfigureAwait(false);
        return 0;
    }

    private static Task<int> CmdCurateAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1)
        {
            stderr.WriteLine("Usage: aorg curate <spec.aorg> [--bindings <toml>] [--store <MemName>] [--list | --approve <idx|all> | --reject <idx|all>]");
            return Task.FromResult(1);
        }

        var specPath = args[0];
        var bindingsPath = GetOption(args, "--bindings");
        var storeFilter = GetOption(args, "--store");
        var approveArg = GetOption(args, "--approve");
        var rejectArg = GetOption(args, "--reject");

        var spec = AorgParser.ParseFile(specPath);
        var config = BuildRuntimeConfig(spec, bindingsPath);
        var broker = new ScopedMemoryBroker(spec, config.MemoryBindings, config.BaseDirectory);

        var stores = storeFilter is not null
            ? spec.Memories.Where(m => string.Equals(m.Name, storeFilter, StringComparison.Ordinal)).ToList()
            : spec.Memories.ToList();
        if (stores.Count == 0)
        {
            stderr.WriteLine($"Memory store '{storeFilter}' not found in `{spec.Name}`.");
            return Task.FromResult(1);
        }

        if (approveArg is not null || rejectArg is not null)
        {
            if (storeFilter is null && stores.Count > 1)
            {
                stderr.WriteLine("Specify --store <MemName> when using --approve or --reject on a spec with multiple memories.");
                return Task.FromResult(1);
            }
            var targetStore = stores[0].Name;
            bool isApprove = approveArg is not null;
            var sel = (approveArg ?? rejectArg)!.Trim();
            if (string.Equals(sel, "all", StringComparison.OrdinalIgnoreCase))
            {
                if (isApprove)
                {
                    int n = broker.CurateStagedProposals("CliCurator", targetStore);
                    stdout.WriteLine($"Approved and promoted {n} staged proposal(s) into `{targetStore}`.");
                }
                else
                {
                    int n = broker.PeekStaged(targetStore).Count;
                    broker.ClearStaged(targetStore);
                    stdout.WriteLine($"Rejected and discarded {n} staged proposal(s) from `{targetStore}`.");
                }
                return Task.FromResult(0);
            }
            if (!int.TryParse(sel, out var idx))
            {
                stderr.WriteLine($"Invalid index '{sel}'. Use a 0-based integer index or 'all'.");
                return Task.FromResult(1);
            }
            var countBefore = broker.PeekStaged(targetStore).Count;
            if (idx < 0 || idx >= countBefore)
            {
                stderr.WriteLine($"Index {idx} out of range (staged count: {countBefore}).");
                return Task.FromResult(1);
            }
            broker.CurateStagedAtIndex("CliCurator", targetStore, idx, isApprove);
            stdout.WriteLine(isApprove
                ? $"Approved and promoted proposal [{idx}] into `{targetStore}`."
                : $"Rejected and discarded proposal [{idx}] from `{targetStore}`.");
            return Task.FromResult(0);
        }

        int totalStaged = 0;
        foreach (var mem in stores)
        {
            var staged = broker.PeekStaged(mem.Name);
            var canonical = broker.PeekCanonical(mem.Name);
            stdout.WriteLine($"Memory `{mem.Name}` ({mem.Kind}, {mem.Classification}): {canonical.Count} canonical, {staged.Count} staged");
            for (int i = 0; i < staged.Count; i++)
            {
                var (author, entry) = staged[i];
                totalStaged++;
                stdout.WriteLine($"  [{i}] author={author}");
                stdout.WriteLine($"      + {entry}");
                var closest = FindClosestCanonical(entry, canonical);
                if (closest is not null)
                    stdout.WriteLine($"      ~ closest canonical ({(closest.Value.Score * 100.0).ToString("0", System.Globalization.CultureInfo.InvariantCulture)}% overlap): {closest.Value.Entry}");
            }
        }
        if (totalStaged == 0)
            stdout.WriteLine("No staged quarantine proposals pending.");
        return Task.FromResult(0);
    }

    private static (string Entry, double Score)? FindClosestCanonical(string proposal, IReadOnlyList<string> canonical)
    {
        if (canonical.Count == 0) return null;
        var pTokens = proposal.ToLowerInvariant().Split([' ', '\t', '\r', '\n', ',', '.', ';', ':', '(', ')'], StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        if (pTokens.Count == 0) return null;
        string? best = null;
        double bestScore = 0.0;
        foreach (var c in canonical)
        {
            var cTokens = c.ToLowerInvariant().Split([' ', '\t', '\r', '\n', ',', '.', ';', ':', '(', ')'], StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            if (cTokens.Count == 0) continue;
            int inter = pTokens.Intersect(cTokens).Count();
            double jaccard = (double)inter / pTokens.Union(cTokens).Count();
            if (jaccard > bestScore)
            {
                bestScore = jaccard;
                best = c;
            }
        }
        return best is not null && bestScore >= 0.15 ? (best, bestScore) : null;
    }

    private static Task<int> CmdLearnAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1)
        {
            stderr.WriteLine("Usage: aorg learn <spec.aorg> --trace <flight.jsonl> --labels <eval.jsonl> [--learn <Name>] [--bindings <toml>] [--out <candidate.toml>] [--apply] [--approved-by <Role>]");
            return Task.FromResult(1);
        }

        var specPath = args[0];
        var tracePath = GetOption(args, "--trace");
        var labelsPath = GetOption(args, "--labels");
        var learnName = GetOption(args, "--learn");
        var bindingsPath = GetOption(args, "--bindings");
        var outPath = GetOption(args, "--out");
        var apply = args.Contains("--apply", StringComparer.Ordinal);
        var approvedBy = GetOption(args, "--approved-by");

        var spec = AorgParser.ParseFile(specPath);
        var diags = StaticAnalyzer.Analyze(spec);
        var errs = diags.Where(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase)).ToList();
        if (errs.Count > 0)
        {
            foreach (var e in errs) stderr.WriteLine($"error {e.Code}: {e.Message}");
            return Task.FromResult(1);
        }
        if (!CheckDecisions(spec, stderr)) return Task.FromResult(1);

        var learnDecl = learnName is not null
            ? spec.LearnLoops.FirstOrDefault(l => string.Equals(l.Name, learnName, StringComparison.Ordinal))
            : spec.LearnLoops.FirstOrDefault();
        if (learnName is not null && learnDecl is null)
        {
            stderr.WriteLine($"Learn block '{learnName}' not found in `{spec.Name}`.");
            return Task.FromResult(1);
        }

        if (string.IsNullOrWhiteSpace(tracePath))
        {
            stderr.WriteLine("Missing required --trace <flight.jsonl>.");
            return Task.FromResult(1);
        }
        var effectiveLabels = labelsPath ?? learnDecl?.FrozenEvaluatorPath;
        if (string.IsNullOrWhiteSpace(effectiveLabels))
        {
            stderr.WriteLine("Missing required --labels <eval.jsonl> (or declare `evaluator: frozen(\"...\")` in a `learn` block).");
            return Task.FromResult(1);
        }
        if (!Path.IsPathRooted(effectiveLabels) && !File.Exists(effectiveLabels))
        {
            var relToSpec = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(specPath))!, effectiveLabels));
            if (File.Exists(relToSpec)) effectiveLabels = relToSpec;
        }

        IReadOnlyDictionary<string, double>? baselineOverrides = null;
        if (bindingsPath is not null)
        {
            var cfg = OrgBindingsLoader.LoadFile(bindingsPath);
            OrgBindingsLoader.ValidateAgainstSpec(cfg, spec);
            baselineOverrides = cfg.Tunables;
        }

        var traces = LearnLoopEngine.LoadTraces(tracePath);
        var labels = LearnLoopEngine.LoadFrozenLabels(effectiveLabels);
        var report = LearnLoopEngine.Optimize(spec, traces, labels, baselineOverrides, learnDecl);

        // Validate candidate tunables strictly against `.aorg` proven intervals
        var candidateToml = LearnLoopEngine.RenderTunablesToml(report.CandidateTunables);
        var parsedCandidate = OrgBindingsLoader.Parse(candidateToml);
        OrgBindingsLoader.ValidateAgainstSpec(parsedCandidate, spec);

        stdout.WriteLine($"Learn `{report.LearnName}` on `{spec.Name}` ({traces.Count} trace turn(s), {report.TotalLabeled} frozen label(s))");
        stdout.WriteLine($"  Baseline score : {(report.BaselineScore * 100.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}% ({report.BaselineMatches}/{report.TotalLabeled})");
        stdout.WriteLine($"  Candidate score: {(report.CandidateScore * 100.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}% ({report.CandidateMatches}/{report.TotalLabeled})");
        stdout.WriteLine($"  Zero violations: {report.ZeroContractViolations}");
        stdout.WriteLine("  Tunables:");
        foreach (var (k, v) in report.CandidateTunables.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var bv = report.BaselineTunables.GetValueOrDefault(k);
            var delta = v != bv ? $" (was {bv.ToString("R", CultureInfo.InvariantCulture)})" : " (unchanged)";
            stdout.WriteLine($"    {k} = {v.ToString("R", CultureInfo.InvariantCulture)}{delta}");
        }
        if (report.Diffs.Count > 0)
        {
            stdout.WriteLine($"  Counterfactual diffs ({report.Diffs.Count}):");
            foreach (var d in report.Diffs)
                stdout.WriteLine($"    [{d.CorrelationId}] expected={d.Expected} baseline={d.BaselineActual} -> candidate={d.CandidateActual}");
        }

        if (!report.ZeroContractViolations)
        {
            stderr.WriteLine("Refusing to write or promote candidate [tunables] because counterfactual replay detected contract violations.");
            return Task.FromResult(1);
        }

        if (!string.IsNullOrWhiteSpace(outPath))
        {
            var fullOut = Path.GetFullPath(outPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
            WriteFileAtomic(fullOut, candidateToml);
            stdout.WriteLine($"Wrote candidate [tunables] TOML to {outPath}");
        }

        if (apply)
        {
            if (bindingsPath is null)
            {
                stderr.WriteLine("--apply requires --bindings <aorg.toml>.");
                return Task.FromResult(1);
            }
            if (learnDecl?.RequireApprovalRole is not null
                && !string.Equals(approvedBy, learnDecl.RequireApprovalRole, StringComparison.Ordinal))
            {
                stderr.WriteLine($"Promotion requires human approval from role `{learnDecl.RequireApprovalRole}`. Pass --approved-by {learnDecl.RequireApprovalRole} after review.");
                return Task.FromResult(1);
            }
            var orig = File.ReadAllText(bindingsPath);
            var updated = ReplaceTunablesSection(orig, candidateToml);
            WriteFileAtomic(Path.GetFullPath(bindingsPath), updated);
            stdout.WriteLine($"Applied bounded [tunables] promotion to {bindingsPath}");
        }

        return Task.FromResult(0);
    }

    private static string ReplaceTunablesSection(string origToml, string candidateSectionToml)
    {
        var lines = origToml.Replace("\r\n", "\n").Split('\n').ToList();
        int startLine = -1;
        int endLine = lines.Count;
        for (int i = 0; i < lines.Count; i++)
        {
            var stripped = StripTomlComment(lines[i]).Trim();
            if (startLine < 0)
            {
                if (string.Equals(stripped, "[tunables]", StringComparison.Ordinal))
                    startLine = i;
            }
            else if (stripped.StartsWith('[') && stripped.EndsWith(']'))
            {
                endLine = i;
                break;
            }
        }

        var replacementLines = candidateSectionToml.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList();
        if (startLine >= 0)
        {
            lines.RemoveRange(startLine, endLine - startLine);
            if (startLine < lines.Count) replacementLines.Add("");
            lines.InsertRange(startLine, replacementLines);
        }
        else
        {
            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1])) lines.Add("");
            lines.AddRange(replacementLines);
        }
        return string.Join(Environment.NewLine, lines).TrimEnd() + Environment.NewLine;
    }

    private static string StripTomlComment(string line)
    {
        bool inStr = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"' && (i == 0 || line[i - 1] != '\\')) inStr = !inStr;
            else if (line[i] == '#' && !inStr) return line[..i];
        }
        return line;
    }

    private static void WriteFileAtomic(string fullPath, string content)
    {
        var dir = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tmp, content, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, fullPath, overwrite: true);
    }

    private static Task<int> CmdShadowReportAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1)
        {
            stderr.WriteLine("Usage: aorg shadow-report <shadow-diff.jsonl> [--json]");
            return Task.FromResult(1);
        }

        var path = args[0];
        var asJson = args.Contains("--json", StringComparer.Ordinal);
        if (!File.Exists(path))
        {
            stderr.WriteLine($"Shadow divergence log not found: {path}");
            return Task.FromResult(1);
        }

        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var records = new List<ShadowComparisonRecord>();
        foreach (var line in File.ReadLines(path))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            var rec = JsonSerializer.Deserialize<ShadowComparisonRecord>(trimmed, opts);
            if (rec is not null) records.Add(rec);
        }

        var diverged = records.Where(r => r.Diverged).ToList();
        double rate = records.Count > 0 ? (double)diverged.Count / records.Count : 0.0;

        if (asJson)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                totalTurns = records.Count,
                divergedTurns = diverged.Count,
                divergenceRate = Math.Round(rate, 4),
                byActor = diverged.GroupBy(r => r.ActorName).ToDictionary(g => g.Key, g => g.Count()),
                divergences = diverged
            }, new JsonSerializerOptions { WriteIndented = true }));
            return Task.FromResult(0);
        }

        stdout.WriteLine($"Shadow Divergence Report ({path})");
        stdout.WriteLine($"  Sampled turns : {records.Count}");
        stdout.WriteLine($"  Diverged turns: {diverged.Count} ({(rate * 100.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}%)");
        if (records.Count > 0)
        {
            stdout.WriteLine($"  Primary law   : {records[0].PrimaryLawSha256[..Math.Min(16, records[0].PrimaryLawSha256.Length)]}...");
            stdout.WriteLine($"  Candidate law : {records[0].CandidateLawSha256[..Math.Min(16, records[0].CandidateLawSha256.Length)]}...");
        }
        foreach (var d in diverged.Take(20))
        {
            stdout.WriteLine($"  [DIVERGED] corr={d.CorrelationId} actor={d.ActorName} msg={d.MsgType}");
            stdout.WriteLine($"    outcome  : {d.PrimaryOutcome} -> {d.ShadowOutcome}");
            if (!d.PrimaryDecisions.SequenceEqual(d.ShadowDecisions))
                stdout.WriteLine($"    decisions: [{string.Join(", ", d.PrimaryDecisions)}] -> [{string.Join(", ", d.ShadowDecisions)}]");
            if (!d.PrimaryOutboxIntents.SequenceEqual(d.ShadowOutboxIntents))
                stdout.WriteLine($"    outbox   : [{string.Join(", ", d.PrimaryOutboxIntents)}] -> [{string.Join(", ", d.ShadowOutboxIntents)}]");
        }
        return Task.FromResult(0);
    }

    private static int CertifyError(TextWriter stdout, TextWriter stderr, bool json, string kind, string error, int code)
    {
        if (json) stdout.WriteLine(JsonSerializer.Serialize(new { passed = false, certified = false, kind, error }));
        else stderr.WriteLine($"error: {error}");
        return code;
    }

    internal static StdioRuntimeTckAdapter OrleansAdapter(TimeSpan? timeout = null)
    {
        var sibling = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "aorg-server.exe" : "aorg-server");
        return new StdioRuntimeTckAdapter(OrleansCommand(File.Exists(sibling) ? sibling : "aorg-server"), timeout: timeout);
    }

    internal static string[] OrleansCommand(string executable) => [executable, "certify-orleans"];

    private static async Task<int> CmdCertifyAsync(string[] args, TextWriter stdout, TextWriter stderr, CliTheme t, CancellationToken ct)
    {
        if (GetOptions(args, "--report-dir").Count > 1) throw new ArgumentException("Choose one --report-dir.");
        if (GetOption(args, "--report-dir") is not { } root)
            return await RunCertificationAsync(args, stdout, stderr, t, ct, null);
        EvidenceRun? run = null;
        try
        {
            run = new EvidenceRun(root, args);
            int index = Array.IndexOf(args, "--report-dir");
            args = [..args[..index], ..args[(index+2)..]];
            if (args.Contains("--interop") || GetOption(args, "--profile") is "interoperable" or "distributed" or "integration")
                args = [..args, "--report-dir", run.ProviderDirectory];
            int exit = await RunCertificationAsync(args, stdout, stderr, t, ct, run);
            run.Finish(exit);
            return exit;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return 130; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CertifyError(stdout, stderr, args.Contains("--json"), "report_error",
                "Cannot write certification evidence. Choose a writable --report-dir and check available space.", 1);
        }
    }

    private static async Task<int> RunCertificationAsync(string[] args, TextWriter stdout, TextWriter stderr, CliTheme t,
        CancellationToken ct, EvidenceRun? run)
    {
        bool verbose = args.Contains("--verbose");
        args = args.Where(a => a != "--verbose").ToArray();
        if (GetOption(args, "--replay") is { } path)
        {
            if (GetOptions(args,"--replay").Count != 1) throw new ArgumentException("Specify one replay file.");
            if (await CertifyDiagnostics.ReplayAsync(args, path, ct) is { } replay)
            {
                CliOptions.Validate("certify", replay);
                args = replay;
            }
        }
        if (args.Contains("--benchmark")) return await BenchmarkCommand.RunAsync(args, stdout, ct, run);
        if (args.Contains("--capabilities"))
        {
            if (GetOptions(args, "--builtin").Count + GetOptions(args, "--adapter").Count != 1 ||
                GetOptions(args, "--timeout-ms").Count > 1 || args.Count(a => a == "--capabilities") != 1)
                throw new ArgumentException(CapabilityCommand.Usage);
            return await CapabilityCommand.RunAsync(GetOption(args, "--builtin"), GetOption(args, "--adapter"),
                GetOption(args, "--timeout-ms"), args.Contains("--json"), stdout, ct);
        }
        if (args.Contains("--interop"))
        {
            if (run == null) return await InteropCommand.RunAsync(args, stdout, stderr, ct);
            var capture = new StringWriter();
            var exit = await InteropCommand.RunAsync(args, capture, stderr, ct);
            stdout.Write(capture.ToString());
            run.Interop(capture.ToString(), exit);
            return exit;
        }
        if (args.Contains("--model") || args.Contains("--replay")) return await ModelCommand.RunAsync(args, stdout, ct, verbose, run);
        if (args.Contains("--compare")) return await CompareCommand.RunAsync(args, stdout, stderr, ct, verbose, run);
        var builtin = GetOption(args, "--builtin");
        var adapterCmd = GetOption(args, "--adapter");
        var suiteFilter = GetOption(args, "--suite");
        var asJson = args.Contains("--json", StringComparer.Ordinal);

        if (!int.TryParse(GetOption(args, "--timeout-ms") ?? "30000", out int ms) || ms <= 0 ||
            GetOptions(args, "--timeout-ms").Count > 1) throw new ArgumentException("Use a positive --timeout-ms.");
        var timeout = TimeSpan.FromMilliseconds(ms);
        bool orleans = string.Equals(builtin, "orleans", StringComparison.OrdinalIgnoreCase);
        var profile = GetOption(args, "--profile");
        if (profile != null)
        {
            if (new[] { "--profile", "--suite", "--store", "--report-dir", "--faults" }.Any(k => args.Count(x => x == k) > 1)
                || profile != "interoperable" && args.Count(a => a is "--adapter" or "--builtin") > 1)
                throw new ArgumentException(ProfileCommand.Usage);
        }
        else
        {
            if (orleans) OrleansCertificationHarness.ValidateSuite(suiteFilter);
            else RuntimeCertificationHarness.ValidateSuite(suiteFilter);
            if (GetOptions(args, "--builtin").Count + GetOptions(args, "--adapter").Count != 1
                || GetOptions(args, "--suite").Count > 1)
                throw new ArgumentException(CommandUsage["certify"]);
            if (!orleans && builtin is not null && !builtin.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Unknown --builtin adapter '{builtin}'. Supported: dotnet, orleans.");
        }
        async Task<CertificationReport> RunAsync()
        {
            if (profile != null)
                return await ProfileCommand.RunAsync(profile, args, builtin, adapterCmd, suiteFilter, GetOption(args, "--report-dir"), ct);
            if (orleans)
            {
                await using var server = OrleansAdapter(timeout);
                return await OrleansCertificationHarness.RunAsync(server, ct, suiteFilter);
            }
            await using IRuntimeTckAdapter adapter = builtin is not null
                ? CertificationWorker.Start(timeout)
                : new StdioRuntimeTckAdapter(adapterCmd!, timeout: timeout);
            return await RuntimeCertificationHarness.RunAsync(adapter, suiteFilter, ct);
        }

        CertificationReport report;
        try
        {
            var targetLabel = profile ?? (builtin is not null ? $"builtin:{builtin}" : "external");
            report = await t.RunWithSpinnerAsync(
                $"Running Runtime Certification Harness ({targetLabel})...", RunAsync, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ArgumentException)
        {
            if (profile == null) return CertifyError(stdout, stderr, asJson, "adapter_error", CertifyDiagnostics.Safe(ex.Message), 1);
            report = ProfileCommand.Error(profile, ex);
        }

        report = CertifyDiagnostics.Clean(report);
        var summary = CertifyDiagnostics.Summary(report, builtin, adapterCmd);
        if (asJson || run != null)
        {
            var json = JsonSerializer.SerializeToNode(report, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
            foreach (var field in summary) json[field.Key] = field.Value?.DeepClone();
            run?.Capture(json);
            if (asJson)
            {
                stdout.WriteLine(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return report.Passed ? 0 : 1;
            }
        }

        stdout.WriteLine($"{report.RuntimeName} | TCK {report.ProtocolVersion} | {summary["profile"]} | {report.Suites.Count} {(report.Suites.Count == 1 ? "suite" : "suites")}");
        stdout.WriteLine($"Checks: {report.PassedChecks} passed, {summary["failedChecks"]} failed, {summary["skippedChecks"]} not run, {summary["unsupportedChecks"]} unsupported");
        foreach (var suite in report.Suites)
        {
            stdout.WriteLine($"  {suite.Number} {suite.Id} {suite.Checks.Count(c => c.Passed)}/{suite.Checks.Count}");
            if (verbose)
                foreach (var c in suite.Checks)
                {
                    var state = CertifyDiagnostics.Unsupported(c) ? "UNSUPPORTED" : c.NotRun ? "NOT RUN" : c.Passed ? "PASS" : "FAIL";
                    stdout.WriteLine($"    [{state}] {c.Id} {c.Name} {c.Detail}");
                }
            else if (suite.Checks.FirstOrDefault(c => c.NotRun) is { } skipped)
                stdout.WriteLine($"    {skipped.Id} {skipped.Detail}");
        }
        var failures = summary["failures"]!.AsArray();
        foreach (var failure in failures.Take(verbose ? failures.Count : 3))
        {
            stdout.WriteLine($"  {failure!["id"]} {failure["step"]} | expected {failure["expected"]} | observed {failure["observed"]}");
            stdout.WriteLine($"    Replay: {failure["reproduce"]}");
        }
        if (!verbose && failures.Count > 3) stdout.WriteLine($"  {failures.Count - 3} more. Use --verbose for all checks.");
        if (report.Evidence != null) stdout.WriteLine(report.Evidence);
        foreach (var reason in report.NotApplicable ?? []) stdout.WriteLine($"  [N/A] {reason}");
        var verdict = report switch
        {
            { Unavailable: true } => "UNAVAILABLE",
            { Profile: not null and not "orleans", Partial: false } => $"{report.Profile} {report.Verdict}",
            { Partial: true } => report.Passed ? t.Pass("PARTIAL PASS") : t.Fail("PARTIAL FAILED"),
            { Profile: "orleans" } => report.Passed ? t.Pass("ORLEANS PROFILE PASS") : t.Fail("ORLEANS PROFILE FAILED"),
            _ => report.Certified ? t.Pass("CERTIFIED") : t.Fail("FAILED")
        };
        stdout.WriteLine($"\nResult: {verdict} ({report.PassedChecks}/{report.TotalChecks} checks passed in {report.ElapsedMs}ms)");
        return report.Passed ? 0 : 1;
    }

    private static string? GetOption(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == flag) return args[i + 1];
        return null;
    }

    private static List<string> GetOptions(string[] args, string flag)
    {
        var values = new List<string>();
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == flag) values.Add(args[++i]);
        return values;
    }
}
