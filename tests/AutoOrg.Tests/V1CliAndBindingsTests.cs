using System.Text.Json;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public class V1CliAndBindingsTests
{
    [Fact]
    public void BindingsLoader_ParsesToml_AndRejectsOutOfBoundsTunableOverride()
    {
        const string specSrc = """
            org TunableOrg {
              decision Gate(prob: Float) -> Str by table(first) {
                when prob >= tunable(0.65, 0.50..0.85) => "Block"
                when true                              => "Allow"
              }
            }
            """;
        var spec = AorgParser.Parse(specSrc);

        const string validToml = """
            [foundry]
            endpoint = "https://example-foundry.cognitiveservices.azure.com"

            [models.tiers."coding-frontier"]
            provider = "foundry"
            deployment = "gpt-6.2-sol"
            protocol = "responses"

            [judges.decision_tiers."fast-judge"]
            provider = "foundry"
            deployment = "microsoft-decision-1-1"
            mode = "native_decisions"

            [tunables]
            "Gate#0" = 0.72
            """;

        var cfg = OrgBindingsLoader.Parse(validToml);
        Assert.Equal("https://example-foundry.cognitiveservices.azure.com", cfg.ProviderValue("foundry", "endpoint"));
        Assert.Equal("responses", cfg.ModelTiers["coding-frontier"].Protocol);
        Assert.Equal("native_decisions", cfg.DecisionTiers["fast-judge"].Mode);
        OrgBindingsLoader.ValidateAgainstSpec(cfg, spec); // passes (0.72 in [0.50..0.85])

        // Out-of-bounds tunable MUST throw OrgBindingsValidationException!
        var badToml = validToml.Replace("0.72", "0.95");
        var badCfg = OrgBindingsLoader.Parse(badToml);
        var ex = Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.ValidateAgainstSpec(badCfg, spec));
        Assert.Contains("[0.5..0.85]", ex.Message);

        // Automatic `.env` discovery walks up from bindings directory and expands ${ENV_VAR}
        var tmpRoot = Path.Combine(Path.GetTempPath(), $"aorg-dotenv-{Guid.NewGuid():N}");
        var subDir = Path.Combine(tmpRoot, "examples", "demo", "bindings");
        Directory.CreateDirectory(subDir);
        try
        {
            File.WriteAllText(Path.Combine(tmpRoot, ".env"), "AUTOORG_TEST_EP=https://dotenv-resolved.example.com\n");
            var bFile = Path.Combine(subDir, "aorg.dev.toml");
            File.WriteAllText(bFile, "[foundry]\nendpoint = \"${AUTOORG_TEST_EP}\"\n");
            var loaded = OrgBindingsLoader.LoadFile(bFile);
            Assert.Equal("https://dotenv-resolved.example.com", loaded.ProviderValue("foundry", "endpoint"));
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, recursive: true);
        }
    }

    [Fact]
    public void DecisionIntervalProver_CatchesContinuousTunableGapAndOverlapInPureCSharp()
    {
        const string badSrc = """
            org GapOrg {
              decision BadTunableUnique(prob: Float) -> Str by table(unique) {
                when prob >= tunable(0.65, 0.50..0.85) => "Block"
                when prob <  0.65                      => "Allow"
              }
            }
            """;
        var spec = AorgParser.Parse(badSrc);
        var proofs = DecisionIntervalProver.VerifyAll(spec);
        Assert.Contains(proofs, p => p.PropertyName == "UniversalCompleteness" && !p.Proved);
        Assert.Contains(proofs, p => p.PropertyName == "UniversalMutualExclusion" && !p.Proved);
    }

    [Fact]
    public async Task AorgCli_EndToEnd_InitVerifyBuildContractsDiffConformanceReplay()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "aorg-cli-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            var projectDir = Path.Combine(tmp, "starter");
            var specFile = Path.Combine(projectDir, "specs", "org.aorg");
            var bundleFile = Path.Combine(tmp, "starter.orgir.json");
            var pyContracts = Path.Combine(tmp, "contracts.py");
            var csContracts = Path.Combine(tmp, "Contracts.g.cs");
            var tlaDir = Path.Combine(tmp, "tla");
            var confFile = Path.Combine(tmp, "conformance.json");
            var traceFile = Path.Combine(tmp, "trace.json");

            // 1. init
            var (rcInit, outInit, _) = await RunCliAsync(["init", projectDir, "--target", "langgraph"]);
            Assert.Equal(0, rcInit);
            Assert.True(File.Exists(specFile));
            Assert.True(File.Exists(Path.Combine(projectDir, "contracts.py")));

            // 2. verify + emit-tla
            var (rcVer, outVer, _) = await RunCliAsync(["verify", specFile, "--emit-tla", tlaDir]);
            Assert.Equal(0, rcVer);
            Assert.Contains("[OK]", outVer);
            Assert.Single(Directory.GetFiles(tlaDir, "*.tla"));
            Assert.Single(Directory.GetFiles(tlaDir, "*.cfg"));

            // 3. build -> proof-carrying OrgBundle
            var (rcBuild, outBuild, _) = await RunCliAsync(["build", specFile, "-o", bundleFile]);
            Assert.Equal(0, rcBuild);
            Assert.Contains("contract_sha256", outBuild);
            Assert.True(File.Exists(bundleFile));

            // 4. contracts (python + csharp)
            var (rcPy, _, _) = await RunCliAsync(["contracts", specFile, "--lang", "python", "-o", pyContracts]);
            var (rcCs, _, _) = await RunCliAsync(["contracts", specFile, "--lang", "csharp", "-o", csContracts]);
            Assert.Equal(0, rcPy);
            Assert.Equal(0, rcCs);
            Assert.Contains("class ActionApiTool(Protocol):", await File.ReadAllTextAsync(pyContracts));
            Assert.Contains("public interface IActionApiTool", await File.ReadAllTextAsync(csContracts));

            // 5. diff (law-only edit -> HOT_SWAP_SAFE)
            var lawEdited = Path.Combine(tmp, "org_v2.aorg");
            await File.WriteAllTextAsync(lawEdited, (await File.ReadAllTextAsync(specFile)).Replace("amount <= 100", "amount <= 200"));
            var (rcDiff, outDiff, _) = await RunCliAsync(["diff", specFile, lawEdited]);
            Assert.Equal(0, rcDiff);
            Assert.Contains("HOT_SWAP_SAFE", outDiff);

            // 6. conformance export
            var (rcConf, outConf, _) = await RunCliAsync(["conformance", specFile, "-o", confFile]);
            Assert.Equal(0, rcConf);
            Assert.Contains("conformance vectors", outConf);

            // 7. replay (including duplicate envelope_id dedup check!)
            var trace = new[]
            {
                new OrgEnvelope("e-replay-1", "R-1", "WorkerAgent", "GateActor", "WorkProposal",
                    new Dictionary<string, object?> { ["req_id"] = "R-1", ["summary"] = "ok", ["amount"] = 50 }),
                new OrgEnvelope("e-replay-1", "R-1", "WorkerAgent", "GateActor", "WorkProposal",
                    new Dictionary<string, object?> { ["req_id"] = "R-1", ["summary"] = "ok", ["amount"] = 50 })
            };
            await File.WriteAllTextAsync(traceFile, JsonSerializer.Serialize(trace));
            var (rcRep, outRep, _) = await RunCliAsync(["replay", bundleFile, traceFile]);
            Assert.Equal(0, rcRep);
            Assert.Contains("COMMIT", outRep);
            Assert.Contains("DEDUP", outRep);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AllLearningCurveSpecs_PassAorgVerify()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var dir = Path.Combine(repoRoot, "examples", "learning-curve");
        var files = Directory.GetFiles(dir, "*.aorg").OrderBy(f => f).ToList();
        Assert.Equal(6, files.Count);

        foreach (var file in files)
        {
            var (rc, stdout, stderr) = await RunCliAsync(["verify", file]);
            Assert.True(rc == 0, $"Expected {Path.GetFileName(file)} to pass `aorg verify`, got:\n{stdout}\n{stderr}");
        }
    }

    [Fact]
    public async Task AorgRun_ExecutesZeroLlmLearningCurveSpecsWithMockToolsAndAutoApprove()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var dir = Path.Combine(repoRoot, "examples", "learning-curve");

        // Level 01: deterministic table(unique)
        var (rc1, out1, err1) = await RunCliAsync(["run", Path.Combine(dir, "01-hello-actor.aorg"), "--mock-tools"]);
        Assert.True(rc1 == 0, err1);
        Assert.Contains("EXTERNAL_OUT", out1);

        // Level 02: human gate + post-commit Outbox idempotent PayoutApi
        var (rc2, out2, err2) = await RunCliAsync(["run", Path.Combine(dir, "02-human-gate.aorg"), "--mock-tools", "--auto-approve"]);
        Assert.True(rc2 == 0, err2);
        Assert.Contains("APPROVAL_GRANTED", out2);
        Assert.Contains("OUTBOX_IRREVERSIBLE_CALL", out2);
        Assert.Contains("MOCK_OK(PayoutApi.transfer", out2);

        // Level 05: parallel fan-out + stash_until + ensures-checked extern fn + Outbox RefundApi
        var (rc5, out5, err5) = await RunCliAsync(["run", Path.Combine(dir, "05-concurrency-and-extern.aorg"), "--mock-tools"]);
        Assert.True(rc5 == 0, err5);
        Assert.Contains("EXTERN_FN_CALL", out5);
        Assert.Contains("OUTBOX_IRREVERSIBLE_CALL", out5);
        Assert.Contains("MOCK_OK(RefundApi.refund_card", out5);
    }

    [Fact]
    public async Task Cli_Version_PerCommandHelp_TypoSuggestion_And_ParseErrorContext()
    {
        // 1. Dynamic --version / -V matches assembly version (NOT hardcoded 1.0.0)
        var (vCode, vOut, _) = await RunCliAsync(["--version"]);
        Assert.Equal(0, vCode);
        Assert.StartsWith("aorg 0.1.0-preview.", vOut.Trim());

        var (vShortCode, vShortOut, _) = await RunCliAsync(["-V"]);
        Assert.Equal(0, vShortCode);
        Assert.Equal(vOut.Trim(), vShortOut.Trim());

        // 2. Per-command --help prints focused command usage without treating --help as a file
        var (hCode, hOut, _) = await RunCliAsync(["verify", "--help"]);
        Assert.Equal(0, hCode);
        Assert.Contains("aorg verify <spec.aorg>", hOut);

        // 3. Unknown command suggests closest valid command
        var (tCode, _, tErr) = await RunCliAsync(["verfy"]);
        Assert.Equal(1, tCode);
        Assert.Contains("Did you mean 'verify'", tErr);

        // 4. Parse error includes source line context from the .aorg file
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-bad-syntax-{Guid.NewGuid():N}.aorg");
        try
        {
            await File.WriteAllTextAsync(tmp, "org Bad version \"1.0\" {\n  msg Broken(id: Id\n}\n");
            var (pCode, _, pErr) = await RunCliAsync(["verify", tmp]);
            Assert.Equal(1, pCode);
            Assert.Contains("-->", pErr);
            Assert.Contains("msg Broken", pErr);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }

        // 5. Server --version flag parses cleanly and exposes non-1.0.0 assembly version
        var srvOpts = AutoOrg.Server.AutoOrgServerOptions.ParseArgs(["--version"]);
        Assert.True(srvOpts.ShowVersion);
        Assert.StartsWith("0.1.0-preview.", AutoOrg.Server.AutoOrgServerOptions.ServerVersion);
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunCliAsync(string[] args)
    {
        var swOut = new StringWriter();
        var swErr = new StringWriter();
        int code = await AorgCliRunner.RunAsync(args, swOut, swErr);
        return (code, swOut.ToString(), swErr.ToString());
    }
}
