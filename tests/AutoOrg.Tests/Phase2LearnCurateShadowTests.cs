using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using Xunit;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public sealed class Phase2LearnCurateShadowTests
{
    private const string SpecWithLearnAndCurate = """
        org PlasticityOrg version "1.2.0"
          msg ReviewReq(req_id: Id, score: Float)
          msg CurateReq(req_id: Id, note: Str)
          msg VerdictOut(req_id: Id, verdict: Str)

          irreversible tool ActionApi {
            commit_auto(req_id: Id) -> Str
          }

          memory Playbook: kv Internal
          group OpsGroup { Playbook: read | propose | curate }

          decision RiskGate(score: Float) -> Str first {
            score >= tunable(0.80, 0.40..0.90) => "Escalate"
            else                               => "Auto"
          }

          role OpsLead sla 2h timeout expire

          actor GateActor[req_id: Id] {
            memory OpsGroup
            state { done: Bool = false }

            on r: ReviewReq from Client {
              require !done
              let v = RiskGate(r.score)
              done = true
              if v == "Auto" {
                call ActionApi.commit_auto(req_id)
              }
              emit VerdictOut(req_id, v) -> External
            }

            on c: CurateReq from OpsLead {
              curate Playbook(c.note)
            }
          }

          learn TuneRiskGate {
            targets: [RiskGate#0]
            evaluator: frozen("eval/golden.jsonl")
            metric: accuracy
            step_size: 0.05
            require_approval: OpsLead
          }

          verify SafetyProof {
            bounds { Id: {"R1"} score: {0.2, 0.95} max_mailboxes: 2 max_agent_steps: 1 }
            input Client: ReviewReq -> GateActor
            invariant AlwaysFinishes: forall g in GateActor: (g.done || !g.done)
          }
        """;

    [Fact]
    public void StaticAnalyzer_Enforces_AntiWireheading_And_Curate_Rules_AORG018_To_AORG021()
    {
        var goodSpec = AorgParser.Parse(SpecWithLearnAndCurate);
        var goodDiags = StaticAnalyzer.Analyze(goodSpec);
        Assert.DoesNotContain(goodDiags, d => d.Severity == "ERROR");
        Assert.Single(goodSpec.LearnLoops);
        Assert.Equal("TuneRiskGate", goodSpec.LearnLoops[0].Name);
        Assert.True(goodSpec.LearnLoops[0].EvaluatorIsFrozen);

        // Violation spec: unknown tunable (AORG018), non-frozen memory evaluator (AORG019),
        // non-positive step_size + unknown role (AORG020), curate without curate grant (AORG021)
        const string badSpecSrc = """
            org BadPlasticity version "1.0.0"
              msg CurateReq(req_id: Id, note: Str)
              memory Playbook: kv Internal
              group ReadOnlyGroup { Playbook: read }
              role OpsLead sla 2h timeout expire

              actor BadActor[req_id: Id] {
                memory ReadOnlyGroup
                state { x: Int = 0 }
                on c: CurateReq from OpsLead {
                  curate Playbook(c.note)
                }
              }

              learn BadLearn {
                targets: [MissingDecision#0]
                evaluator: Playbook
                metric: accuracy
                step_size: 0.0
                require_approval: GhostRole
              }
            """;

        var badSpec = AorgParser.Parse(badSpecSrc);
        var diags = StaticAnalyzer.Analyze(badSpec);
        Assert.Contains(diags, d => d.Code == "AORG018" && d.Severity == "ERROR");
        Assert.Contains(diags, d => d.Code == "AORG019" && d.Severity == "ERROR");
        Assert.Contains(diags, d => d.Code == "AORG020" && d.Severity == "ERROR");
        Assert.Contains(diags, d => d.Code == "AORG021" && d.Severity == "ERROR");
    }

    [Fact]
    public async Task InSpec_Curate_Statement_And_Aorg_Curate_Cli_Work_End_To_End()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-curate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var specPath = Path.Combine(tmpDir, "org.aorg");
            var bindingsPath = Path.Combine(tmpDir, "aorg.toml");
            var memDir = Path.Combine(tmpDir, "mem");
            File.WriteAllText(specPath, SpecWithLearnAndCurate);
            File.WriteAllText(bindingsPath, $"""
                [memories.Playbook]
                backend = "json_kv"
                path = "{memDir.Replace("\\", "/")}/playbook.json"
                """);

            var spec = AorgParser.ParseFile(specPath);
            var verified = OrgModelChecker.Verify(spec, spec.Verifications[0]);
            Assert.True(verified.Passed);
            var bundle = OrgBundle.Build(spec, SpecWithLearnAndCurate, new ProofAttestation("dev_bfs", verified.Passed, verified.ExploredStates, verified.TransitionsExplored, ["AlwaysFinishes"], "test"));
            var cfg = OrgRuntimeConfig.FromBindingsFile(bindingsPath, spec);

            var engine = new OrgFabricEngine(
                bundle,
                ProofPolicy.DevBfs,
                cfg,
                [new RecordingMockToolAdapter(spec.Tools[0])],
                new AutoRespondRoleTaskHandler());

            // Seed canonical memory and stage two quarantine proposals
            engine.Memory.SeedCanonical("Playbook", "retry_policy=exponential backoff 3x");
            engine.Memory.GetSharedBackend("Playbook").Propose("retry_policy=exponential backoff 5x", "Worker");
            engine.Memory.GetSharedBackend("Playbook").Propose("timeout_sec=30", "Worker");
            Assert.Equal(2, engine.Memory.PeekStaged("Playbook").Count);

            // 1. In-spec `curate Playbook(c.note)` promotes matching staged proposal directly!
            await engine.SubmitExternalAsync("c1", "OpsLead", "GateActor", "CurateReq",
                new Dictionary<string, object?> { ["req_id"] = "c1", ["note"] = "timeout_sec=30" });

            Assert.Contains(engine.Memory.PeekCanonical("Playbook"), e => e.Contains("timeout_sec=30", StringComparison.Ordinal));
            Assert.Single(engine.Memory.PeekStaged("Playbook"));

            // 2. CLI `aorg curate --list` shows closest canonical diff preview for remaining proposal
            var listOut = new StringWriter();
            var listErr = new StringWriter();
            int listRc = await AorgCliRunner.RunAsync(["curate", specPath, "--bindings", bindingsPath, "--list"], listOut, listErr);
            Assert.Equal(0, listRc);
            Assert.Contains("retry_policy=exponential backoff 5x", listOut.ToString());
            Assert.Contains("closest canonical", listOut.ToString());

            // 3. CLI `aorg curate --approve 0` promotes the remaining staged proposal
            var appOut = new StringWriter();
            int appRc = await AorgCliRunner.RunAsync(["curate", specPath, "--bindings", bindingsPath, "--store", "Playbook", "--approve", "0"], appOut, new StringWriter());
            Assert.Equal(0, appRc);
            Assert.Contains("Approved and promoted proposal [0]", appOut.ToString());

            var reloadedBroker = new ScopedMemoryBroker(spec, cfg.MemoryBindings, cfg.BaseDirectory);
            Assert.Empty(reloadedBroker.PeekStaged("Playbook"));
            Assert.Contains(reloadedBroker.PeekCanonical("Playbook"), e => e.Contains("retry_policy=exponential backoff 5x", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task Bounded_Learn_Loop_Optimizes_Within_Proven_Bounds_And_Enforces_Approval_Gate()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-learn-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var specPath = Path.Combine(tmpDir, "org.aorg");
            var bindingsPath = Path.Combine(tmpDir, "aorg.toml");
            var tracePath = Path.Combine(tmpDir, "flight.jsonl");
            var labelsPath = Path.Combine(tmpDir, "golden.jsonl");
            var outPath = Path.Combine(tmpDir, "candidate.toml");

            File.WriteAllText(specPath, SpecWithLearnAndCurate);
            File.WriteAllText(bindingsPath, """
                [tunables]
                "RiskGate#0" = 0.80
                """);

            // Baseline threshold 0.80 classifies 0.55 and 0.65 as "Auto", but frozen labels mark >= 0.55 as "Escalate".
            // Proven bounds are [0.40..0.90], so optimizer should move RiskGate#0 down to ~0.50-0.55 for 100% accuracy!
            var traces = new[]
            {
                new ReplayTraceRecord("e1", "r1", "Client", "GateActor", "ReviewReq", new() { ["req_id"] = "r1", ["score"] = 0.30 }),
                new ReplayTraceRecord("e2", "r2", "Client", "GateActor", "ReviewReq", new() { ["req_id"] = "r2", ["score"] = 0.55 }),
                new ReplayTraceRecord("e3", "r3", "Client", "GateActor", "ReviewReq", new() { ["req_id"] = "r3", ["score"] = 0.65 }),
                new ReplayTraceRecord("e4", "r4", "Client", "GateActor", "ReviewReq", new() { ["req_id"] = "r4", ["score"] = 0.85 }),
            };
            File.WriteAllLines(tracePath, traces.Select(t => JsonSerializer.Serialize(t)));

            var labels = new[]
            {
                new FrozenEvalLabel("r1", "Auto"),
                new FrozenEvalLabel("r2", "Escalate"),
                new FrozenEvalLabel("r3", "Escalate"),
                new FrozenEvalLabel("r4", "Escalate"),
            };
            File.WriteAllLines(labelsPath, labels.Select(l => JsonSerializer.Serialize(l)));

            // Run CLI without --approved-by first: --apply must fail closed because require_approval: OpsLead
            var blockedOut = new StringWriter();
            var blockedErr = new StringWriter();
            int blockedRc = await AorgCliRunner.RunAsync(
                ["learn", specPath, "--trace", tracePath, "--labels", labelsPath, "--bindings", bindingsPath, "--out", outPath, "--apply"],
                blockedOut, blockedErr);
            Assert.Equal(1, blockedRc);
            Assert.Contains("OpsLead", blockedErr.ToString());

            // Now apply with --approved-by OpsLead
            var okOut = new StringWriter();
            var okErr = new StringWriter();
            int okRc = await AorgCliRunner.RunAsync(
                ["learn", specPath, "--trace", tracePath, "--labels", labelsPath, "--bindings", bindingsPath, "--out", outPath, "--apply", "--approved-by", "OpsLead"],
                okOut, okErr);
            Assert.Equal(0, okRc);
            Assert.Contains("Baseline score : 50.0%", okOut.ToString());
            Assert.Contains("Candidate score: 100.0%", okOut.ToString());
            Assert.Contains("Zero violations: True", okOut.ToString());

            var promoted = OrgBindingsLoader.LoadFile(bindingsPath);
            var spec = AorgParser.ParseFile(specPath);
            OrgBindingsLoader.ValidateAgainstSpec(promoted, spec);
            Assert.InRange(promoted.Tunables["RiskGate#0"], 0.40, 0.55);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("0.6124", "0.61236", "0.61237")]
    [InlineData("0.85", "0.61234", "0.61235")]
    [InlineData("0.85", "0.6123604", "0.6123605")]
    [InlineData("0.85", "0.000000005", "0.000000006")]
    public async Task Learn_Publishes_The_Exact_Scored_Tunable(string baseline, string lowerBound, string score)
    {
        var dir = Directory.CreateTempSubdirectory("aorg-learn-precision-");
        try
        {
            var spec = Path.Combine(dir.FullName, "org.aorg");
            var trace = Path.Combine(dir.FullName, "trace.jsonl");
            var labels = Path.Combine(dir.FullName, "labels.jsonl");
            var candidate = Path.Combine(dir.FullName, "candidate.toml");
            File.WriteAllText(spec, SpecWithLearnAndCurate
                .Replace("tunable(0.80, 0.40..0.90)", $"tunable({baseline}, {lowerBound}..0.90)", StringComparison.Ordinal)
                .Replace("step_size: 0.05", "step_size: 0.5", StringComparison.Ordinal));
            File.WriteAllText(trace, $$$"""
                {"envelopeId":"e1","correlationId":"r1","sender":"Client","target":"GateActor","msgType":"ReviewReq","payload":{"req_id":"r1","score":{{{score}}}}}
                {"envelopeId":"e2","correlationId":"r2","sender":"Client","target":"GateActor","msgType":"ReviewReq","payload":{"req_id":"r2","score":0.0}}
                """);
            File.WriteAllText(labels, """
                {"correlationId":"r1","expectedVerdict":"Escalate"}
                {"correlationId":"r2","expectedVerdict":"Auto"}
                """);

            string[] args = ["learn", spec, "--trace", trace, "--labels", labels];
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            Assert.True(await AorgCliRunner.RunAsync([.. args, "--out", candidate], stdout, stderr) == 0, stderr.ToString());
            var expected = double.Parse(lowerBound, CultureInfo.InvariantCulture);
            Assert.Equal(expected, OrgBindingsLoader.LoadFile(candidate).Tunables["RiskGate#0"]);
            Assert.Contains($"RiskGate#0 = {expected.ToString("R", CultureInfo.InvariantCulture)} (was {baseline})", stdout.ToString());
            Assert.Contains("Candidate score: 100.0%", stdout.ToString());

            stdout.GetStringBuilder().Clear();
            Assert.True(await AorgCliRunner.RunAsync([.. args, "--bindings", candidate], stdout, stderr) == 0, stderr.ToString());
            Assert.Contains("Baseline score : 100.0%", stdout.ToString());
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void Learn_Grid_Hits_Decimal_Step_Boundary()
    {
        var spec = AorgParser.Parse(SpecWithLearnAndCurate.Replace("tunable(0.80,", "tunable(0.85,", StringComparison.Ordinal));
        ReplayTraceRecord[] trace =
        [
            new("e1", "r1", "Client", "GateActor", "ReviewReq", new() { ["req_id"] = "r1", ["score"] = 0.59 }),
            new("e2", "r2", "Client", "GateActor", "ReviewReq", new() { ["req_id"] = "r2", ["score"] = 0.60 })
        ];
        FrozenEvalLabel[] labels = [new("r1", "Auto"), new("r2", "Escalate")];

        var report = LearnLoopEngine.Optimize(spec, trace, labels, learnDecl: Assert.Single(spec.LearnLoops));

        Assert.Equal(1.0, report.CandidateScore);
        Assert.Equal(0.60, report.CandidateTunables["RiskGate#0"]);
    }

    [Theory]
    [InlineData("learn")]
    [InlineData("replay")]
    public async Task Trace_Commands_Restore_Int_Payloads_For_Effect_Contracts(string command)
    {
        const string source = """
            org TypedTrace version "1.0.0"
            msg Pay(id: Id, usd: Int, risk: Float)
            irreversible tool Bank { send(id: Id, usd: Int) -> Str }
            decision Route(risk: Float) -> Str first {
              risk >= tunable(0.85, 0.45..0.90) => "Review"
              else => "Auto"
            }
            actor Till[id: Id] {
              state { paid = 0 }
              on p: Pay from Client {
                require paid == 0 && p.usd > 0
                let r = Route(p.risk)
                if r == "Auto" {
                  paid = p.usd
                  call Bank.send(id, p.usd)
                }
              }
            }
            verify V {
              bounds { Id: {"T1"} usd: {50} risk: {0.2, 0.7} }
              input Client: Pay -> Till
              effect Bank.send from Till { invariant Exact: usd == state.paid }
            }
            """;
        var dir = Directory.CreateTempSubdirectory("aorg-typed-trace-");
        try
        {
            var spec = Path.Combine(dir.FullName, "org.aorg");
            var bundle = Path.Combine(dir.FullName, "bundle.orgir.json");
            var trace = Path.Combine(dir.FullName, "trace.jsonl");
            var labels = Path.Combine(dir.FullName, "labels.jsonl");
            File.WriteAllText(spec, source);
            File.WriteAllText(trace, """
                {"envelopeId":"e1","correlationId":"r1","sender":"Client","target":"Till","msgType":"Pay","payload":{"id":"T1","usd":50,"risk":0.7}}
                {"envelopeId":"e2","correlationId":"r2","sender":"Client","target":"Till","msgType":"Pay","payload":{"id":"T2","usd":60.0,"risk":0.2}}
                """);
            File.WriteAllText(labels, """
                {"correlationId":"r1","expectedVerdict":"Review"}
                {"correlationId":"r2","expectedVerdict":"Auto"}
                """);

            var stdout = new StringWriter();
            var stderr = new StringWriter();
            if (command == "learn")
            {
                Assert.True(await AorgCliRunner.RunAsync(["learn", spec, "--trace", trace, "--labels", labels], stdout, stderr) == 0, stderr.ToString());
                Assert.Contains("Candidate score: 100.0%", stdout.ToString());
                Assert.Contains("Zero violations: True", stdout.ToString());
            }
            else
            {
                Assert.True(await AorgCliRunner.RunAsync(["build", spec, "-o", bundle], TextWriter.Null, stderr) == 0, stderr.ToString());
                Assert.True(await AorgCliRunner.RunAsync(["replay", bundle, trace], stdout, stderr) == 0, stderr.ToString());
                Assert.Contains("Replayed 2 envelope(s) with 0 invariant violations.", stdout.ToString());
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task ShadowMode_Reuses_Effects_Executes_Zero_Shadow_SideEffects_Emits_Otel_And_Report()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-shadow-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var spec = AorgParser.Parse(SpecWithLearnAndCurate);
            var verified = OrgModelChecker.Verify(spec, spec.Verifications[0]);
            var bundle = OrgBundle.Build(spec, SpecWithLearnAndCurate, new ProofAttestation("dev_bfs", verified.Passed, verified.ExploredStates, verified.TransitionsExplored, ["AlwaysFinishes"], "test"));

            var candidateTunablesPath = Path.Combine(tmpDir, "candidate.toml");
            var diffLogPath = Path.Combine(tmpDir, "shadow-diff.jsonl");
            var bindingsPath = Path.Combine(tmpDir, "aorg.toml");
            File.WriteAllText(candidateTunablesPath, """
                [tunables]
                "RiskGate#0" = 0.50
                """);
            File.WriteAllText(bindingsPath, $"""
                [tunables]
                "RiskGate#0" = 0.80

                [shadow]
                tunables_file = "{candidateTunablesPath.Replace("\\", "/")}"
                divergence_log = "{diffLogPath.Replace("\\", "/")}"
                sample_rate = 1.0
                """);

            var shadowSpans = new List<Activity>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = src => src.Name == OrgTelemetry.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                // Other tests run shadows at the same time.
                ActivityStopped = act =>
                {
                    if (act.DisplayName == "org.shadow" && Equals(act.GetTagItem("org.shadow.primary_law"), bundle.LawSha256)) shadowSpans.Add(act);
                }
            };
            ActivitySource.AddActivityListener(listener);

            var mockTool = new RecordingMockToolAdapter(spec.Tools[0]);
            var cfg = OrgRuntimeConfig.FromBindingsFile(bindingsPath, spec);
            var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [mockTool], new AutoRespondRoleTaskHandler());

            // Score 0.65: primary (0.80) => Auto + ActionApi.commit_auto; shadow (0.50) => Escalate (diverged!)
            await engine.SubmitExternalAsync("s1", "Client", "GateActor", "ReviewReq",
                new Dictionary<string, object?> { ["req_id"] = "s1", ["score"] = 0.65 });
            // Score 0.30: both primary and shadow => Auto (no divergence; tool called once for primary, NEVER for shadow)
            await engine.SubmitExternalAsync("s2", "Client", "GateActor", "ReviewReq",
                new Dictionary<string, object?> { ["req_id"] = "s2", ["score"] = 0.30 });

            // Tool must have been called ONLY twice (once per primary turn), NEVER for shadow!
            Assert.Equal(2, mockTool.Calls.Count);
            Assert.NotNull(engine.ShadowRunner);
            Assert.Equal(2, engine.ShadowRunner!.Records.Count);
            Assert.True(engine.ShadowRunner.Records[0].Diverged);
            Assert.False(engine.ShadowRunner.Records[1].Diverged);

            // Verify org.shadow OTel spans
            Assert.Equal(2, shadowSpans.Count);
            Assert.Contains(shadowSpans, a => Equals(a.GetTagItem("org.shadow.diverged"), true));
            Assert.Contains(shadowSpans, a => Equals(a.GetTagItem("org.shadow.diverged"), false));

            // Verify `aorg shadow-report` CLI summary
            var repOut = new StringWriter();
            int repRc = await AorgCliRunner.RunAsync(["shadow-report", diffLogPath], repOut, new StringWriter());
            Assert.Equal(0, repRc);
            Assert.Contains("Sampled turns : 2", repOut.ToString());
            Assert.Contains("Diverged turns: 1 (50.0%)", repOut.ToString());
            Assert.Contains("[DIVERGED] corr=s1", repOut.ToString());
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task ReviewRegressions_WideIntervalGrid_CommentSafeToml_LearnHashIntegrity_And_ShadowMissingEffect()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-p2reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 1. Wide interval [100..2000] with fine step_size 0.05 must scale uniformly to reach optimum at ~1500
            const string wideSpecSrc = """
                org WideOrg version "1.0.0"
                  msg Check(id: Id, amt: Float)
                  msg Out(id: Id, verdict: Str)
                  role Lead sla 1h timeout expire
                  decision LimitGate(amt: Float) -> Str first {
                    amt >= tunable(200, 100..2000) => "Escalate"
                    else                           => "Auto"
                  }
                  actor A[id: Id] {
                    state { done: Bool = false }
                    on c: Check from Client {
                      let v = LimitGate(c.amt)
                      done = true
                      emit Out(id, v) -> External
                    }
                  }
                  learn TuneLimit {
                    targets: [LimitGate#0]
                    evaluator: frozen("eval.jsonl")
                    metric: accuracy
                    step_size: 0.05
                    require_approval: Lead
                  }
                """;
            var specPath = Path.Combine(tmpDir, "wide.aorg");
            var bindingsPath = Path.Combine(tmpDir, "aorg.toml");
            var tracePath = Path.Combine(tmpDir, "trace.jsonl");
            var labelsPath = Path.Combine(tmpDir, "eval.jsonl");
            File.WriteAllText(specPath, wideSpecSrc);
            // Comment mentioning [tunables] BEFORE the real [tunables] table must NOT corrupt TOML
            File.WriteAllText(bindingsPath, """
                # Do not edit [tunables] manually
                [foundry]
                endpoint = "https://example.invalid"

                [tunables]
                "LimitGate#0" = 200
                """);
            File.WriteAllLines(tracePath, new[]
            {
                JsonSerializer.Serialize(new ReplayTraceRecord("e1", "c1", "Client", "A", "Check", new() { ["id"] = "c1", ["amt"] = 1200.0 })),
                JsonSerializer.Serialize(new ReplayTraceRecord("e2", "c2", "Client", "A", "Check", new() { ["id"] = "c2", ["amt"] = 1800.0 })),
            });
            File.WriteAllLines(labelsPath, new[]
            {
                JsonSerializer.Serialize(new FrozenEvalLabel("c1", "Auto")),
                JsonSerializer.Serialize(new FrozenEvalLabel("c2", "Escalate")),
            });

            var outBuf = new StringWriter();
            var errBuf = new StringWriter();
            int rc = await AorgCliRunner.RunAsync(
                ["learn", specPath, "--trace", tracePath, "--labels", labelsPath, "--bindings", bindingsPath, "--apply", "--approved-by", "Lead"],
                outBuf, errBuf);
            Assert.Equal(0, rc);
            var reloaded = OrgBindingsLoader.LoadFile(bindingsPath);
            Assert.Equal("https://example.invalid", reloaded.ProviderValue("foundry", "endpoint"));
            Assert.InRange(reloaded.Tunables["LimitGate#0"], 1201.0, 1800.0);

            // 2. OrgBundle.LawSha256 must cover LearnLoops so tampering with learnDecls fails VerifyIntegrity
            var spec = AorgParser.ParseFile(specPath);
            var bundle = OrgBundle.Build(spec, wideSpecSrc, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
            var tamperedJson = bundle.ToManifestJson().Replace("\"requireApprovalRole\": \"Lead\"", "\"requireApprovalRole\": null");
            Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(tamperedJson, ProofPolicy.DevBfs));

            // 3. Shadow runner reports SHADOW_MISSING_EFFECT instead of silently passing null when candidate needs an extra pre-commit effect
            const string extraEffectSpecSrc = """
                org ExtraEff version "1.0.0"
                  msg Check(id: Id, amt: Float)
                  readonly tool ProbeApi { score(id: Id) -> Float }
                  actor A[id: Id] {
                    state { done: Bool = false }
                    on c: Check from Client {
                      let s = call ProbeApi.score(id)
                      done = true
                    }
                  }
                """;
            var extraSpec = AorgParser.Parse(extraEffectSpecSrc);
            var extraBundle = OrgBundle.Build(extraSpec, extraEffectSpecSrc, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
            var extraBundlePath = Path.Combine(tmpDir, "extra.orgir.json");
            File.WriteAllText(extraBundlePath, extraBundle.ToManifestJson());
            var runner = new ShadowEvaluationRunner(bundle, new ShadowBindingEntry(extraBundlePath, null, null, 1.0), tmpDir, ProofPolicy.DevBfs);
            var env = new OrgEnvelope("e1", "c1", "Client", "A", "Check", new Dictionary<string, object?> { ["id"] = "c1", ["amt"] = 100.0 });
            var rec = runner.EvaluateTurn(bundle.LawSha256, "A", "c1", ActorInstanceState.CreateInitial(spec.Actors[0]), env, [], new Committed(ActorInstanceState.CreateInitial(spec.Actors[0]), [], [], []));
            Assert.NotNull(rec);
            Assert.True(rec!.Diverged);
            Assert.Equal(nameof(ContractViolation), rec.ShadowOutcome);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task SelfTuningFraudDesk_Example_Runs_Full_ClosedLoop_End_To_End()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var exampleDir = Path.Combine(repoRoot, "examples", "SelfTuningFraudDesk");
        var specPath = Path.Combine(exampleDir, "fraud-desk.aorg");
        var labelsPath = Path.Combine(exampleDir, "eval", "golden-labels.jsonl");
        Assert.True(File.Exists(specPath));

        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-fraud-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var flightPath = Path.Combine(tmpDir, "flight.jsonl");
            var candPath = Path.Combine(tmpDir, "candidate.toml");
            var diffPath = Path.Combine(tmpDir, "shadow-diff.jsonl");
            var devToml = Path.Combine(tmpDir, "aorg.dev.toml");
            var shadowToml = Path.Combine(tmpDir, "aorg.shadow.toml");

            File.WriteAllText(devToml, $"""
                [memories.FraudPlaybook]
                backend = "json_kv"
                path = "{Path.Combine(tmpDir, "playbook.json").Replace("\\", "/")}"

                [telemetry]
                replay_log = "{flightPath.Replace("\\", "/")}"

                [tunables]
                "FraudRoute#0" = 0.85
                """);

            var spec = AorgParser.ParseFile(specPath);
            var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
            Assert.True(proof.Passed);
            var bundle = OrgBundle.Build(spec, File.ReadAllText(specPath),
                new ProofAttestation("dev_bfs", true, proof.ExploredStates, proof.TransitionsExplored, ["HighAmountAlwaysReviewed"], "test"));

            var cfg = OrgRuntimeConfig.FromBindingsFile(devToml, spec);
            var mockLedger = new RecordingMockToolAdapter(spec.Tools[0]);
            var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [mockLedger], new AutoRespondRoleTaskHandler(principal: "risk-lead@example.com"));

            (string Id, int Amt, double Risk)[] batch =
            [
                ("TX-101", 80, 0.18), ("TX-102", 420, 0.42), ("TX-103", 310, 0.58),
                ("TX-104", 950, 0.72), ("TX-105", 600, 0.89), ("TX-106", 7200, 0.20)
            ];
            foreach (var (id, amt, risk) in batch)
            {
                await engine.SubmitExternalAsync(id, "PaymentGateway", "FraudGateActor", "TransactionSubmitted",
                    new Dictionary<string, object?> { ["tx_id"] = id, ["amount_usd"] = amt, ["risk_score"] = risk });
            }

            // `aorg learn` must improve baseline 66.7% (4/6) -> 100.0% (6/6) even with TX-105/TX-106 ApprovalGranted follow-up turns
            var learnOut = new StringWriter();
            int learnRc = await AorgCliRunner.RunAsync(
                ["learn", specPath, "--trace", flightPath, "--labels", labelsPath, "--bindings", devToml, "--out", candPath],
                learnOut, new StringWriter());
            Assert.Equal(0, learnRc);
            Assert.Contains("Baseline score : 66.7% (4/6)", learnOut.ToString());
            Assert.Contains("Candidate score: 100.0% (6/6)", learnOut.ToString());

            // Run shadow mode against candidate.toml: primary settles 6 charges, shadow settles 0, diverges on TX-103 and TX-104
            File.WriteAllText(shadowToml, $"""
                [tunables]
                "FraudRoute#0" = 0.85

                [shadow]
                tunables_file = "{candPath.Replace("\\", "/")}"
                divergence_log = "{diffPath.Replace("\\", "/")}"
                sample_rate = 1.0
                """);
            var shadowLedger = new RecordingMockToolAdapter(spec.Tools[0]);
            var shadowEng = new OrgFabricEngine(bundle, ProofPolicy.DevBfs,
                OrgRuntimeConfig.FromBindingsFile(shadowToml, spec), [shadowLedger], new AutoRespondRoleTaskHandler(principal: "risk-lead@example.com"));
            foreach (var (id, amt, risk) in batch)
            {
                await shadowEng.SubmitExternalAsync(id, "PaymentGateway", "FraudGateActor", "TransactionSubmitted",
                    new Dictionary<string, object?> { ["tx_id"] = id, ["amount_usd"] = amt, ["risk_score"] = risk });
            }
            Assert.Equal(6, shadowLedger.Calls.Count);
            Assert.Equal(2, shadowEng.ShadowRunner!.Records.Count(r => r.Diverged));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}
