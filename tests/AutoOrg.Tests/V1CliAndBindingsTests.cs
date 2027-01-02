using System.Diagnostics;
using System.Net;
using System.Text.Json;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Server;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public class V1CliAndBindingsTests
{
    [Theory]
    [InlineData("verify-bundle", "--require-tlogs", "Did you mean '--require-tlog'?")]
    [InlineData("verify-bundle", "--require-check", "Did you mean '--require-checked'?")]
    [InlineData("verify-bundle", "--min-verifier-versn", "Did you mean '--min-verifier-version'?")]
    [InlineData("verify-bundle", "--min-verifier-version", "--min-verifier-version requires a value.")]
    [InlineData("verify", "--backend=induction", "Use '--backend <value>' instead.")]
    [InlineData("init", "--targt", "Did you mean '--target'?")]
    public async Task Cli_Rejects_Bad_Options_Before_Command_Execution(string command, string option, string expectedError)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var path = Path.Combine(Path.GetTempPath(), $"aorg-unused-{Guid.NewGuid():N}");
        var exit = await AorgCliRunner.RunAsync([command, path, option], stdout, stderr);
        Assert.Equal(1, exit);
        Assert.Contains(expectedError, stderr.ToString());
        Assert.Empty(stdout.ToString());
        Assert.False(Directory.Exists(path));
    }

    [Theory]
    [InlineData("confirmed")]
    [InlineData("review")]
    public async Task Diff_Requires_Impact_When_FailOn_Is_Specified(string gate)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await AorgCliRunner.RunAsync(["diff", "old.aorg", "new.aorg", "--fail-on", gate], stdout, stderr);
        Assert.Equal(1, exit);
        Assert.Contains("--fail-on requires --impact.", stderr.ToString());
        Assert.Empty(stdout.ToString());
    }

    [Fact]
    public void BindingsLoader_ParsesToml_AndRejectsOutOfBoundsTunableOverride()
    {
        const string specSrc = """
            org TunableOrg
              decision Gate(prob: Float) -> Str first {
                prob >= tunable(0.65, 0.50..0.85) => "Block"
                else                              => "Allow"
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

    [Theory]
    [InlineData("garbage [[[ not toml at all", "line 1")]
    [InlineData("[actors]\nbackend = \"json_dir\"\nthis is not toml [[[[", "line 3")]
    [InlineData("[actors]\nbackend = \"json_dir\n", "line 2")]
    [InlineData("[actors]\nbackend = \"json_dir\"\nbackend = \"in_memory\"", "backend")]
    [InlineData("[actors]\nbackend = \"json_dir\"\n[actors]\npath = \"state\"", "actors")]
    public void BindingsLoader_RejectsInvalidTomlWithLocation(string toml, string expected)
    {
        var ex = Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse(toml));
        Assert.Contains("Invalid TOML", ex.Message);
        Assert.Contains(expected, ex.Message);
    }

    [Theory]
    [InlineData("[actors]\nbackend = \"json_dir\"\npathh = \"./state\"", "actors", "pathh", "path")]
    [InlineData("[actors]\nbackend = \"in_memory\"\npathh = \"./state\"", "actors", "pathh", "path")]
    [InlineData("[actors]\nbackend = \"postgres\"\nconection_string = \"abc\"", "actors", "conection_string", "connection_string")]
    [InlineData("[actors]\nbackend = \"${AORG_TEST_ACTOR_BACKEND}\"\npathh = \"state\"", "actors", "pathh", "path")]
    [InlineData("[server]\nadmin_apikey = \"do-not-log-this\"", "server", "admin_apikey", "admin_api_key")]
    [InlineData("[tools.Payout]\nbackend = \"http\"\nheadeer.Authorization = \"secret\"", "tools.Payout", "headeer.Authorization", "header.<name>")]
    [InlineData("[externs.Discount]\nbackned = \"http\"", "externs.Discount", "backned", "backend")]
    [InlineData("[telemetry]\nreplay_path = \"trace\"", "telemetry", "replay_path", "replay_log")]
    [InlineData("[skills.Safety]\nsouce = \"skill.md\"", "skills.Safety", "souce", "source")]
    [InlineData("[threads.compaction]\ntrigger_tokes = 10", "threads.compaction", "trigger_tokes", "trigger_tokens")]
    [InlineData("[models]\ntier = \"wrong\"", "models", "tier", "tiers")]
    public void BindingsLoader_RejectsUnknownFixedKeys(string toml, string section, string key, string expected)
    {
        var ex = Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse(toml,
            new Dictionary<string, string> { ["AORG_TEST_ACTOR_BACKEND"] = "json_dir" }));
        Assert.Contains($"Unknown key '{key}' in [{section}]", ex.Message);
        Assert.Contains(expected, ex.Message);
        Assert.DoesNotContain("do-not-log-this", ex.Message);
    }

    [Fact]
    public void BindingsLoader_KeepsProviderAndBackendOptionBagsAndValidToml()
    {
        const string toml = """
            [my_provider]
            custom_option = "provider value # still text"

            [models.tiers."tier.with.dot"]
            provider = "my_provider"
            deployment = "model"
            future_option = "model option"

            [actors]
            backend = "custom_actor"
            pathh = "deliberately owned by the plugin"

            [memories."Agent.notes"]
            backend = "custom_memory"
            plugin_option = "memory option"

            [threads]
            backend = "custom_threads"
            plugin_option = "thread option"

            [sandboxes]
            backend = "custom_sandbox"
            plugin_option = "sandbox option"

            [tools.Job]
            backend = "cli"
            command = "echo"
            args = [
              "one", # a comment in a valid TOML array
              "two",
            ]
            header."X-Custom" = "value # still text"

            [server]
            role_principal.Reviewer = "one, two"
            [server.role_principals]
            Writer = "three"

            [tunables]
            "Gate#0" = 0.72
            """;
        var parsed = OrgBindingsLoader.Parse(toml);
        Assert.Equal("provider value # still text", parsed.ProviderValue("my_provider", "custom_option"));
        Assert.Equal("model", parsed.ModelTiers["tier.with.dot"].Deployment);
        Assert.Equal("deliberately owned by the plugin", parsed.Actors!.Options!["pathh"]);
        Assert.Equal("memory option", parsed.MemoryBindings["Agent.notes"].Options!["plugin_option"]);
        Assert.Equal("thread option", parsed.Threads!.Options!["plugin_option"]);
        Assert.Equal("sandbox option", parsed.Sandboxes!.Options!["plugin_option"]);
        Assert.Equal(["one", "two"], parsed.ToolBindings["Job"].Args);
        Assert.Equal("value # still text", parsed.ToolBindings["Job"].Headers!["X-Custom"]);
        Assert.Equal(["one", "two"], parsed.Server!.RolePrincipals!["Reviewer"]);
        Assert.Equal(["three"], parsed.Server.RolePrincipals!["Writer"]);
        Assert.Equal(0.72, parsed.Tunables["Gate#0"]);
    }

    [Fact]
    public void BindingsLoader_ValidKnownActorOptionsAndFileErrorContext()
    {
        var parsed = OrgBindingsLoader.Parse("""
            [actors]
            backend = "postgres"
            host = "db"
            port = 5432
            database = "org"
            username = "app"
            password = "test"
            password_refresh_sec = 60
            max_pool_size = 24
            searchpath = "other"
            custom_option = "provider option"
            """);
        Assert.Equal("db", parsed.Actors!.Options!["host"]);
        Assert.Equal("5432", parsed.Actors.Options!["port"]);
        Assert.Equal("other", parsed.Actors.Options!["searchpath"]);
        Assert.Equal("provider option", parsed.Actors.Options!["custom_option"]);

        var path = Path.Combine(Path.GetTempPath(), $"aorg-bindings-{Guid.NewGuid():N}.toml");
        try
        {
            File.WriteAllText(path, "[actors]\npathh = \"state\"\n");
            var ex = Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.LoadFile(path));
            Assert.Contains(path, ex.Message);
            Assert.Contains("Unknown key 'pathh' in [actors]", ex.Message);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void BindingsLoader_AcceptsExplicitParentTablesBeforeNamedBindings()
    {
        var parsed = OrgBindingsLoader.Parse("""
            [models]
            [models.tiers]
            [models.tiers.fast]
            deployment = "model"

            [judges]
            [judges.decision_tiers]
            [judges.decision_tiers.fast]
            deployment = "judge"

            [ingress]
            [ingress.targets]
            [ingress.targets.Worker]
            max_concurrency = 2

            [delivery]
            [delivery.targets]
            [delivery.targets.Worker]
            max_concurrency = 3

            [sandboxes]
            [sandboxes.profiles]
            [sandboxes.profiles.dev]
            image = "test"

            [mcp_server]
            [mcp_server.tools]
            [mcp_server.tools.probe]
            target = "Worker"
            message = "Ping"
            sender = "Client"
            """);

        Assert.Equal("model", parsed.ModelTiers["fast"].Deployment);
        Assert.Equal("judge", parsed.DecisionTiers["fast"].Deployment);
        Assert.Equal(2, parsed.Ingress!.Targets!["Worker"].MaxConcurrency);
        Assert.Equal(3, parsed.Delivery!.Targets!["Worker"].MaxConcurrency);
        Assert.Equal("test", parsed.Sandboxes!.ProfileMap["dev"].Image);
        Assert.Equal("Worker", parsed.McpServer!.ToolMap["probe"].Target);
    }

    [Theory]
    [InlineData("models.tiers", "fast = { deployment = \"model\" }")]
    [InlineData("ingress.targets", "Worker = { max_concurrency = 2 }")]
    [InlineData("sandboxes.profiles", "dev = { image = \"test\" }")]
    public void BindingsLoader_RejectsUnsupportedAssignmentsInExplicitParentTables(string section, string assignment)
    {
        var ex = Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse($"[{section}]\n{assignment}"));
        Assert.Contains($"Assignments in [{section}] are not supported", ex.Message);
    }

    [Fact]
    public void BindingsLoader_PreservesMultilineStringsAsSingleToolArguments()
    {
        var parsed = OrgBindingsLoader.Parse(""""
            [tools.Job]
            backend = "cli"
            command = "echo"
            args = [
              """first
            second""",
              '''literal
            #text''',
              "last",
            ]
            """");
        Assert.Equal(["first\nsecond", "literal\n#text", "last"],
            parsed.ToolBindings["Job"].Args!.Select(a => a.Replace("\r\n", "\n")));

        var events = OrgBindingsLoader.Parse(""""
            [events.changed]
            command = "echo"
            args = ["""first
            second"""]
            tool = "read"
            message = "Changed"
            sender = "Source"
            """");
        Assert.Equal(["first\nsecond"], events.Events["changed"].Source.Args!.Select(a => a.Replace("\r\n", "\n")));
    }

    [Fact]
    public void BindingsLoader_PreservesHashAndQuoteInMultilineArrayStrings()
    {
        var parsed = OrgBindingsLoader.Parse("[tools.Job]\nbackend = \"cli\"\ncommand = \"echo\"\nargs = [\n" +
            "\"\"\"first#inside\nends with quote\"\"\"\",\n\"second#still\", # an actual comment\n" +
            "'''literal#inside\nends with quote'''',\n\"last\"\n]");

        Assert.Equal(["first#inside\nends with quote\"", "second#still", "literal#inside\nends with quote'", "last"],
            parsed.ToolBindings["Job"].Args!.Select(a => a.Replace("\r\n", "\n")));
    }

    [Fact]
    public void BindingsLoader_RejectsStandaloneCarriageReturnsButAcceptsCrLf()
    {
        var parsed = OrgBindingsLoader.Parse("[actors]\r\nbackend = \"json_dir\" # note\r\n# more\r\npath = \"state\"\r\n");
        Assert.Equal("json_dir", parsed.Actors!.Backend);
        Assert.Equal("state", parsed.Actors.Path);
        foreach (var toml in new[] { "[actors]\npath = \"one\rtwo\"", "[actors]\nbackend = \"json_dir\" # note\r# more\npath = \"state\"" })
        {
            var ex = Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse(toml));
            Assert.Contains("Invalid TOML", ex.Message);
        }
    }

    [Fact]
    public void BindingsLoader_DecodesSingleLineBasicAndLiteralStrings()
    {
        var parsed = OrgBindingsLoader.Parse("""
            [my_provider]
            basic = "line\nnext\t\"quoted\"\\end"
            literal = 'line\nnext\t"quoted"\end'
            [tools.Job]
            backend = "cli"
            command = "echo\nnext"
            [events.changed]
            command = 'literal\ncommand'
            tool = "read\nnext"
            message = "Changed"
            sender = "Source"
            """);
        Assert.Equal("line\nnext\t\"quoted\"\\end", parsed.ProviderValue("my_provider", "basic"));
        Assert.Equal("line\\nnext\\t\"quoted\"\\end", parsed.ProviderValue("my_provider", "literal"));
        Assert.Equal("echo\nnext", parsed.ToolBindings["Job"].Command);
        Assert.Equal("literal\\ncommand", parsed.Events["changed"].Source.Command);
        Assert.Equal("read\nnext", parsed.Events["changed"].Tool);
    }

    [Theory]
    [InlineData("appliance", "garbage [[[ not toml at all", "Invalid TOML at line 1")]
    [InlineData("appliance", "[actors]\nbackend = \"json_dir\"\nthis is not toml [[[[", "Invalid TOML at line 3")]
    [InlineData("appliance", "[actors]\nbackend = \"json_dir\"\npathh = \"./state\"", "Unknown key 'pathh' in [actors]")]
    [InlineData("api", "[server]\nadmin_role = \"ops\"\nthis is not toml [[[[", "Invalid TOML at line 3")]
    [InlineData("api", "[actors]\nbackend = \"json_dir\"\npathh = \"./state\"", "Unknown key 'pathh' in [actors]")]
    public async Task Server_InvalidBindingsFailsStartupWithNonzeroExit(string mode, string toml, string expected)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"aorg-startup-bindings-{Guid.NewGuid():N}"));
        try
        {
            var spec = Path.Combine(dir.FullName, "org.aorg");
            var bindings = Path.Combine(dir.FullName, "bindings.toml");
            await File.WriteAllTextAsync(spec, """org StartupOrg version "1.0.0" """);
            await File.WriteAllTextAsync(bindings, toml);
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = dir.FullName, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[] { Path.Combine(AppContext.BaseDirectory, "aorg-server.dll"), "--mode", mode, "--spec", spec, "--bindings", bindings, "--port", GetFreePort().ToString() })
                start.ArgumentList.Add(arg);
            foreach (var name in new[] { "AORG_MODE", "AORG_SPEC", "AORG_BUNDLE", "AORG_BINDINGS", "AORG_CLUSTER", "AORG_PROOF_POLICY" })
                start.Environment.Remove(name);
            start.Environment["AORG_STARTUP_RETRY_SEC"] = "0";
            start.Environment["POD_IP"] = "127.0.0.1";
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await process.WaitForExitAsync(limit.Token);
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            Assert.Equal(1, process.ExitCode);
            var stdout = await output;
            var stderr = await error;
            Assert.Contains($"Invalid bindings file '{bindings}'", stderr);
            Assert.Contains(expected, stderr);
            Assert.DoesNotContain("listening on", stdout);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Server_ValidActorBindingsStartAndUseConfiguredDirectory()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"aorg-valid-bindings-{Guid.NewGuid():N}"));
        try
        {
            var spec = Path.Combine(dir.FullName, "org.aorg");
            var bindings = Path.Combine(dir.FullName, "bindings.toml");
            await File.WriteAllTextAsync(spec, """org StartupOrg version "1.0.0" """);
            await File.WriteAllTextAsync(bindings, "[actors]\nbackend = \"json_dir\"\npath = \"state\"\n");
            var port = GetFreePort();
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = spec, BindingsPath = bindings, BindHost = "127.0.0.1", Port = port
            });
            await server.App.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
            Assert.True(Directory.Exists(Path.Combine(dir.FullName, "state")));
            await server.App.StopAsync();
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void DecisionIntervalProver_CatchesContinuousTunableGapAndOverlapInPureCSharp()
    {
        const string badSrc = """
            org GapOrg
              decision BadTunableUnique(prob: Float) -> Str unique {
                prob >= tunable(0.65, 0.50..0.85) => "Block"
                prob <  0.65                      => "Allow"
              }
            """;
        var spec = AorgParser.Parse(badSrc);
        var proofs = DecisionIntervalProver.VerifyAll(spec);
        Assert.Contains(proofs, p => p.PropertyName == "UniversalCompleteness" && !p.Proved);
        Assert.Contains(proofs, p => p.PropertyName == "UniversalMutualExclusion" && !p.Proved);
    }

    [Theory]
    [InlineData("""abs(x) < 3 => "A"  x >= 3 => "B" """)]
    [InlineData("""-x < 5 => "A"  x <= -10 => "B" """)]
    [InlineData("""x >= y => "A"  x <= 0 => "B"  x >= 1 => "C"  y >= 1 => "D" """)]
    public void DecisionIntervalProver_FailsClosedOnUnmodeledNumericOperations(string rows)
    {
        var spec = AorgParser.Parse($$"""
            org Unmodeled
              decision D(x: Float, y: Float) -> Str unique { {{rows}} }
            """);
        var proofs = DecisionIntervalProver.VerifyAll(spec);
        Assert.Contains(proofs, p => p.PropertyName == "UniversalCompleteness" && !p.Proved);
    }

    [Fact]
    public void DecisionIntervalProver_FailsClosedOnUnknownParamType()
    {
        var spec = AorgParser.Parse("""
            org UnknownType
              decision D(r: Risk) -> Str unique { r == Low => "A" }
            """);
        var proofs = DecisionIntervalProver.VerifyAll(spec);
        Assert.Contains(proofs, p => p.PropertyName == "UniversalCompleteness" && !p.Proved);
    }

    [Fact]
    public void DecisionIntervalProver_RejectsArithmeticEvenWithJudgmentParam()
    {
        var spec = AorgParser.Parse("""
            org JudgmentArith
              enum Verdict { Ok, Bad }
              decision D(j: Judgment<Verdict>, x: Float) -> Str unique { x + x < 0 => "A" }
            """);
        var proofs = DecisionIntervalProver.VerifyAll(spec);
        Assert.Contains(proofs, p => p.PropertyName == "UniversalCompleteness" && !p.Proved);
    }

    [Fact]
    public void DecisionIntervalProver_UsesRuntimeEqualityOnBothSidesOfAnOrderCut()
    {
        var spec = AorgParser.Parse("""
            org Tolerant
              decision D(x: Float) -> Str unique {
                x < 1.0 => "small"
                x == 1.0 => "same"
                x > 1.0 => "large"
              }
            """);
        foreach (double x in new[] { 0.9999999995, 1.0000000005 })
            Assert.Throws<InvalidOperationException>(() => ExprEvaluator.EvaluateDecision(
                spec.Decisions.Single(), new Dictionary<string, object?> { ["x"] = x }));

        var proofs = DecisionIntervalProver.VerifyAll(spec);
        Assert.True(Assert.Single(proofs, p => p.PropertyName == "UniversalCompleteness").Proved);
        Assert.False(Assert.Single(proofs, p => p.PropertyName == "UniversalMutualExclusion").Proved);
        Assert.Contains(StaticAnalyzer.Analyze(spec), d => d.Code == "AORG011");
    }

    [Theory]
    [InlineData("x != 0.7 || x != tunable(0.5, 0.0..1.0)")]
    [InlineData("x == 0.7 implies tunable(0.5, 0.0..1.0) != x")]
    [InlineData("!(tunable(0.5, 0.0..1.0) == 0.7)")]
    [InlineData("x != 1.0 || x <= 1.0000000009")]
    [InlineData("x != 0.0 || x >= -0.0000000009")]
    [InlineData("x <= 1000000000000000.0")]
    public void DecisionIntervalProver_ReportsInteriorGapsInStaticDiagnosticsAndProofs(string condition)
    {
        var spec = AorgParser.Parse($$"""
            org Gap
              decision D(x: Float) -> Str first { {{condition}} => "ok" }
            """);
        var proof = Assert.Single(DecisionIntervalProver.VerifyAll(spec));
        Assert.False(proof.Proved);
        var diagnostic = Assert.Single(StaticAnalyzer.Analyze(spec), d => d.Code == "AORG010");
        Assert.Contains(proof.Counterexample!, diagnostic.Message);
        if (condition.Contains("tunable")) Assert.Contains("D#0=", proof.Counterexample);
    }

    [Theory]
    [InlineData("Float", "x == 0.7", "x != 0.7")]
    [InlineData("Float", "x < 1.0", "x >= 1.0")]
    [InlineData("Float", "x == 0.0", "x >= 0.000000001 || x <= -0.000000001")]
    [InlineData("Int", "x == 1.0", "x < 1.0 || x > 1.0")]
    [InlineData("Int", "x < tunable(0.3, 0.1..0.9)", "x >= 1")]
    public void DecisionIntervalProver_ProvesValidRuntimePartitions(string type, string first, string second)
    {
        var spec = AorgParser.Parse($$"""
            org Partition
              decision D(x: {{type}}) -> Str unique {
                {{first}} => "a"
                {{second}} => "b"
              }
            """);
        var proofs = DecisionIntervalProver.VerifyAll(spec);
        Assert.Equal(2, proofs.Count);
        Assert.All(proofs, p => Assert.True(p.Proved, p.Counterexample));
        Assert.DoesNotContain(StaticAnalyzer.Analyze(spec), d => d.Code is "AORG010" or "AORG011");
    }

    [Fact]
    public void DecisionIntervalProver_NumbersResultTunablesLikeRuntime()
    {
        var spec = AorgParser.Parse("""
            org ResultTunables
              decision D(x: Float) -> Float first {
                x < tunable(5.0, 5.0..10.0) => tunable(0.5, 0.0..1.0)
                x >= tunable(5.0, 4.0..6.0) => 2.0
              }
            """);
        var proofs = DecisionIntervalProver.VerifyAll(spec);
        var completeness = Assert.Single(proofs, p => p.PropertyName == "UniversalCompleteness");
        Assert.False(completeness.Proved);
        Assert.Contains("D#2=6", completeness.Counterexample);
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
    public async Task Cli_Init_DefaultsToMaf_AndRejectsUnknownTarget()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-init-test-{Guid.NewGuid():N}");
        try
        {
            var defaultDir = Path.Combine(tmp, "default");
            var (rcDefault, outDefault, errDefault) = await RunCliAsync(["init", defaultDir]);
            Assert.Equal(0, rcDefault);
            Assert.Equal("", errDefault);
            Assert.Contains("(maf)", outDefault);
            Assert.True(File.Exists(Path.Combine(defaultDir, "specs", "org.aorg")));
            Assert.False(File.Exists(Path.Combine(defaultDir, "contracts.py")));

            var mafDir = Path.Combine(tmp, "maf");
            var (rcMaf, outMaf, _) = await RunCliAsync(["init", mafDir, "--target", "maf"]);
            Assert.Equal(0, rcMaf);
            Assert.Contains("(maf)", outMaf);

            var badDir = Path.Combine(tmp, "bad");
            var (rcBad, _, errBad) = await RunCliAsync(["init", badDir, "--target", "foundry"]);
            Assert.Equal(1, rcBad);
            Assert.Contains("Expected 'maf' or 'langgraph'", errBad);
            Assert.False(Directory.Exists(badDir));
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

        // Level 02: role gate + post-commit Outbox idempotent PayoutApi
        var (rc2, out2, err2) = await RunCliAsync(["run", Path.Combine(dir, "02-human-gate.aorg"), "--mock-tools", "--auto-approve"]);
        Assert.True(rc2 == 0, err2);
        Assert.Contains("ROLE_TASK_RESPONDED", out2);
        Assert.Contains("OUTBOX_IRREVERSIBLE_CALL", out2);
        Assert.Contains("MOCK_OK(PayoutApi.transfer", out2);

        // Level 05: parallel fan-out + stash_until + ensures-checked extern + Outbox RefundApi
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
            await File.WriteAllTextAsync(tmp, "org Bad version \"1.0\"\n  msg Broken(id: Id\n");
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

        // 6. aorg upgrade --help works cleanly
        var (uCode, uOut, _) = await RunCliAsync(["upgrade", "--help"]);
        Assert.Equal(0, uCode);
        Assert.Contains("aorg upgrade [--check]", uOut);
    }

    [Fact]
    public async Task SelfUpdater_SemVer_InstallDetection_VerifiedAtomicUpgrade_And_ChecksumFailClosed()
    {
        // 1. SemVer comparison (numeric prerelease identifiers + prerelease < stable)
        Assert.True(AutoOrg.Runtime.AutoOrgSelfUpdater.IsNewerVersion("0.1.0-preview.4", "0.1.0-preview.10"));
        Assert.True(AutoOrg.Runtime.AutoOrgSelfUpdater.IsNewerVersion("0.1.0-preview.10", "0.1.0"));
        Assert.False(AutoOrg.Runtime.AutoOrgSelfUpdater.IsNewerVersion("0.1.0", "0.1.0-preview.9"));
        Assert.False(AutoOrg.Runtime.AutoOrgSelfUpdater.IsNewerVersion("v0.1.0-preview.4+abc123", "0.1.0-preview.4"));

        // 2. Install-method detection
        Assert.Equal(AutoOrg.Runtime.AutoOrgInstallMethod.DotNetHostOrSource,
            AutoOrg.Runtime.AutoOrgSelfUpdater.DetectInstallMethod("/usr/local/share/dotnet/dotnet"));
        Assert.Equal(AutoOrg.Runtime.AutoOrgInstallMethod.DotNetGlobalTool,
            AutoOrg.Runtime.AutoOrgSelfUpdater.DetectInstallMethod("/Users/dev/.dotnet/tools/aorg"));
        Assert.Equal(AutoOrg.Runtime.AutoOrgInstallMethod.ReadOnlyStandalone,
            AutoOrg.Runtime.AutoOrgSelfUpdater.DetectInstallMethod("/opt/ro/aorg", _ => false));

        // 3. End-to-end verified standalone upgrade + fail-closed SHA-256 mismatch
        var rid = AutoOrg.Runtime.AutoOrgSelfUpdater.ResolveCurrentRid();
        Assert.NotNull(rid);
        if (OperatingSystem.IsWindows()) return; // POSIX shell script smoke binary tested on macOS/Linux

        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-selfupdate-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var fakeExe = Path.Combine(tmpDir, "aorg");
            await File.WriteAllTextAsync(fakeExe, "#!/bin/sh\necho 'aorg 0.1.0-preview.3'\n");
            File.SetUnixFileMode(fakeExe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            // Build a valid .tar.gz containing the upgraded fake binary
            var newScriptBytes = System.Text.Encoding.UTF8.GetBytes("#!/bin/sh\necho 'aorg 9.9.9'\n");
            byte[] tarGzBytes;
            using (var ms = new MemoryStream())
            {
                using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
                using (var tar = new System.Formats.Tar.TarWriter(gz, leaveOpen: true))
                {
                    var entry = new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "aorg")
                    {
                        DataStream = new MemoryStream(newScriptBytes)
                    };
                    tar.WriteEntry(entry);
                }
                tarGzBytes = ms.ToArray();
            }

            string assetName = $"aorg-{rid}.tar.gz";
            string goodSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(tarGzBytes)).ToLowerInvariant();
            string goodSums = $"{goodSha}  {assetName}\n";
            string badSums = $"{new string('0', 64)}  {assetName}\n";

            string releaseJson = System.Text.Json.JsonSerializer.Serialize(new[]
            {
                new
                {
                    tag_name = "v9.9.9",
                    prerelease = false,
                    draft = false,
                    html_url = "https://github.com/danielgerlag/auto-org/releases/tag/v9.9.9",
                    assets = new[]
                    {
                        new { name = assetName, browser_download_url = $"https://dl.test/{assetName}" },
                        new { name = "SHA256SUMS.txt", browser_download_url = "https://dl.test/SHA256SUMS.txt" }
                    }
                }
            });

            // 3a. Fail-closed on bad checksum (must NOT overwrite fakeExe)
            using (var badHttp = new HttpClient(new StubReleaseHttpHandler(releaseJson, assetName, tarGzBytes, badSums)))
            {
                var swOut = new StringWriter();
                var swErr = new StringWriter();
                var badRes = await AutoOrg.Runtime.AutoOrgSelfUpdater.RunAsync(
                    new AutoOrg.Runtime.SelfUpdateOptions("aorg", "AutoOrg.Cli", "0.1.0-preview.3", ProcessPathOverride: fakeExe),
                    swOut, swErr, badHttp);
                Assert.Equal(1, badRes.ExitCode);
                Assert.False(badRes.Updated);
                Assert.Contains("SHA-256 checksum mismatch", swErr.ToString());
                Assert.Contains("0.1.0-preview.3", await File.ReadAllTextAsync(fakeExe));
            }

            // 3b. Valid checksum -> extracts, smoke-tests --version, and atomically replaces fakeExe
            using (var goodHttp = new HttpClient(new StubReleaseHttpHandler(releaseJson, assetName, tarGzBytes, goodSums)))
            {
                var swOut = new StringWriter();
                var swErr = new StringWriter();
                var okRes = await AutoOrg.Runtime.AutoOrgSelfUpdater.RunAsync(
                    new AutoOrg.Runtime.SelfUpdateOptions("aorg", "AutoOrg.Cli", "0.1.0-preview.3", ProcessPathOverride: fakeExe),
                    swOut, swErr, goodHttp);
                Assert.Equal(0, okRes.ExitCode);
                Assert.True(okRes.Updated);
                Assert.Contains("Upgraded aorg: 0.1.0-preview.3 -> 9.9.9", swOut.ToString());
                Assert.Contains("aorg 9.9.9", await File.ReadAllTextAsync(fakeExe));
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private sealed class StubReleaseHttpHandler(string releaseJson, string assetName, byte[] archiveBytes, string sumsText) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? "";
            if (url.Contains("/releases"))
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(releaseJson) });
            if (url.EndsWith(assetName, StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) });
            if (url.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(sumsText) });
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    [Fact]
    public async Task AorgCli_BuildWithTlcBackend_DoesNotAttestStrictFormalWithoutVerifyBlocks()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-tlc-noverify-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var specFile = Path.Combine(tmp, "org.aorg");
            var bundleFile = Path.Combine(tmp, "org.orgir.json");
            await File.WriteAllTextAsync(specFile, """
                org NoVerify version "1.0"
                  msg Ping(id: Id)
                  actor A[id: Id] {
                    state { n: Int = 0 }
                    on p: Ping from Ext { n = 1 }
                  }
                """);
            var (rc, _, err) = await RunCliAsync(["build", specFile, "-o", bundleFile, "--backend", "tlc"]);
            Assert.True(rc == 0, err);
            var manifest = await File.ReadAllTextAsync(bundleFile);
            Assert.DoesNotContain("strict_formal", manifest);
            Assert.Contains("dev_bfs", manifest);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TierResolution_FollowsExactThenWildcardThenDefaultPrecedence_AndPricingFallback()
    {
        var allTiers = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding>(StringComparer.Ordinal)
            {
                ["chat-llm"] = new("exact-chat", InputUsdPer1M: 10.0),
                ["*"] = new("wildcard-model", InputUsdPer1M: 5.0),
                ["default"] = new("default-model", InputUsdPer1M: 3.0),
                ["default-llm"] = new("default-llm-model", InputUsdPer1M: 1.0)
            },
            DecisionTiers: new Dictionary<string, DecisionTierBinding>(StringComparer.Ordinal)
            {
                ["fast-judge"] = new("exact-judge"),
                ["*"] = new("wildcard-judge"),
                ["default"] = new("default-judge-alias"),
                ["default-judge"] = new("default-judge-model")
            });

        // Exact wins over wildcard and defaults
        Assert.True(allTiers.TryResolveModelTier("chat-llm", out var mExact));
        Assert.Equal("exact-chat", mExact.Deployment);
        Assert.True(allTiers.TryResolveDecisionTier("fast-judge", out var dExact));
        Assert.Equal("exact-judge", dExact.Deployment);

        // Wildcard "*" wins over "default" and "default-llm"/"default-judge"
        Assert.True(allTiers.TryResolveModelTier("org-llm", out var mWild));
        Assert.Equal("wildcard-model", mWild.Deployment);
        Assert.True(allTiers.TryResolveDecisionTier("risk-judge", out var dWild));
        Assert.Equal("wildcard-judge", dWild.Deployment);

        // "default" wins over "default-llm" / "default-judge" when "*" is absent
        var defaultOnly = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding>(StringComparer.Ordinal)
            {
                ["default"] = new("default-model"),
                ["default-llm"] = new("default-llm-model")
            },
            DecisionTiers: new Dictionary<string, DecisionTierBinding>(StringComparer.Ordinal)
            {
                ["default"] = new("default-judge-alias"),
                ["default-judge"] = new("default-judge-model")
            });
        Assert.True(defaultOnly.TryResolveModelTier("org-llm", out var mDef));
        Assert.Equal("default-model", mDef.Deployment);
        Assert.True(defaultOnly.TryResolveDecisionTier("risk-judge", out var dDef));
        Assert.Equal("default-judge-alias", dDef.Deployment);

        // "default-llm" / "default-judge" fallback works when neither exact, "*", nor "default" exist
        var legacyDefault = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding>(StringComparer.Ordinal)
            {
                ["default-llm"] = new("default-llm-model")
            },
            DecisionTiers: new Dictionary<string, DecisionTierBinding>(StringComparer.Ordinal)
            {
                ["default-judge"] = new("default-judge-model")
            });
        Assert.True(legacyDefault.TryResolveModelTier("chat-llm", out var mLegacy));
        Assert.Equal("default-llm-model", mLegacy.Deployment);
        Assert.True(legacyDefault.TryResolveDecisionTier("fast-judge", out var dLegacy));
        Assert.Equal("default-judge-model", dLegacy.Deployment);

        // Missing when no exact match and no fallback configured
        var noFallback = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding>(StringComparer.Ordinal) { ["other-llm"] = new("other") },
            DecisionTiers: new Dictionary<string, DecisionTierBinding>(StringComparer.Ordinal) { ["other-judge"] = new("other") });
        Assert.False(noFallback.TryResolveModelTier("chat-llm", out _));
        Assert.False(noFallback.TryResolveDecisionTier("fast-judge", out _));

        // CorrelationBudgetTracker applies wildcard/default pricing when exact tier is absent,
        // and preserves zero-rate exact tiers without falling back to paid wildcards.
        var tracker = new CorrelationBudgetTracker(
            budgets: [],
            tierPricing: new Dictionary<string, (double, double)>(StringComparer.Ordinal)
            {
                ["free-llm"] = (0.0, 0.0),
                ["*"] = (2.0, 4.0)
            });
        var decision = tracker.RecordModelUsage("corr-1", "chat-llm", 1_000_000, 500_000);
        Assert.Equal(4.0, decision.Snapshot.TotalUsd, precision: 6);
        var freeDecision = tracker.RecordModelUsage("corr-2", "free-llm", 1_000_000, 500_000);
        Assert.Equal(0.0, freeDecision.Snapshot.TotalUsd, precision: 6);
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunCliAsync(string[] args)
    {
        var swOut = new StringWriter();
        var swErr = new StringWriter();
        int code = await AorgCliRunner.RunAsync(args, swOut, swErr);
        return (code, swOut.ToString(), swErr.ToString());
    }
}
