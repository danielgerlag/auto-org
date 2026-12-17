using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Cli;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Verify;
using AutoOrg.Visualizer;
using Orleans;
using Orleans.Runtime;
using Orleans.Timers;
using Xunit;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public sealed class ExternalZ3FactAttribute : FactAttribute
{
    public ExternalZ3FactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_RUN_Z3") != "1")
            Skip = "External Z3 checks require AUTOORG_RUN_Z3=1 and a python on PATH with autoorg-core[z3] installed.";
    }
}

public class Phase3EnterpriseTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate AutoOrg.slnx");
    }

    // --- Pillar 1: Cost, Token & Latency Budgets ---

    [Fact]
    public void Budget_StaticAnalysis_Catches_AORG022_For_NegativeCap_And_UndeclaredRole()
    {
        const string badSpec = """
            org BadBudgetOrg version "1.0.0" {
              budget Broken {
                max_usd_per_correlation: -1.0
                on_exceeded: escalate(GhostRole)
              }
            }
            """;
        var spec = AorgParser.Parse(badSpec);
        var diags = StaticAnalyzer.Analyze(spec);
        Assert.Contains(diags, d => d.Code == "AORG022" && d.Message.Contains("max_usd_per_correlation"));
        Assert.Contains(diags, d => d.Code == "AORG022" && d.Message.Contains("GhostRole"));
    }

    [Fact]
    public void Budget_ModelChecker_Rejects_Spec_Exceeding_Formal_Cost_Cap()
    {
        const string expensiveSpec = """
            org ExpensiveOrg version "1.0.0" {
              msg Go(id: Id)
              tool ExpensiveApi {
                effect: external_irreversible
                ops: [run]
                cost_usd: 5.0
              }
              budget TightCap {
                max_usd_per_correlation: 1.0
                on_exceeded: halt
              }
              actor Runner keyed_by(id: Id) {
                state { done: Bool = false }
                on g: Go from Client {
                  require !done
                  done = true
                  call ExpensiveApi.run(g.id)
                }
              }
              verify CostCheck {
                bounds { Id: {"C1"} MaxMailboxes: {2} MaxAgentSteps: {1} }
                world_emit Client : Go -> Runner
                invariant UnderOneDollar: always correlation_cost <= 1.0
              }
            }
            """;
        var spec = AorgParser.Parse(expensiveSpec);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(report.Passed);
        Assert.Contains("UnderOneDollar", report.ViolatedProperty ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void CorrelationBudgetTracker_Enforces_Usd_And_Token_Caps()
    {
        var budgets = new List<BudgetDecl>
        {
            new("Cap", MaxUsdPerCorrelation: 0.25, MaxTokensPerCorrelation: 1000, OnExceededAction: "escalate", EscalateRole: "OpsLead")
        };
        var tracker = new CorrelationBudgetTracker(
            budgets,
            tierPricing: new Dictionary<string, (double, double)> { ["fast"] = (100.0, 200.0) },
            toolCallPricing: new Dictionary<string, double> { ["PayApi"] = 0.20 });

        var d1 = tracker.RecordToolCall("c1", "PayApi");
        Assert.True(d1.Allowed);
        var d2 = tracker.RecordModelUsage("c1", "fast", inputTokens: 500, outputTokens: 200);
        Assert.False(d2.Allowed);
        Assert.Equal("escalate", d2.Snapshot.OnExceededAction);
        Assert.Equal("OpsLead", d2.Snapshot.EscalateRole);
        Assert.True(tracker.GetSnapshot("c1").Breached);
    }

    // --- Pillar 2: Multi-Domain Assume-Guarantee Composition ---

    [Fact]
    public void Domains_StaticAnalysis_Catches_AORG023_And_AORG024()
    {
        const string badDom = """
            org BadDomainOrg version "1.0.0" {
              msg Ping(id: Id)
              memory SecretVault : kv {
                classification: Restricted
              }
              domain Alpha {
                exports: [Ping]
                exports_memory: [SecretVault]
                assumes: [UnmetGuarantee]
                guarantees: [AlphaReady]
              }
            }
            """;
        var spec = AorgParser.Parse(badDom);
        var diags = StaticAnalyzer.Analyze(spec);
        Assert.Contains(diags, d => d.Code == "AORG023" && d.Message.Contains("UnmetGuarantee"));
        Assert.Contains(diags, d => d.Code == "AORG024" && d.Message.Contains("SecretVault"));
    }

    [ExternalZ3Fact]
    public void Z3Backend_Discharges_Enum_Decision_Tables_With_External_Solver()
    {
        var spec = AorgParser.ParseFile(Path.Combine(RepoRoot(), "examples", "MiniSoftwareFactory", "factory.aorg"));
        var result = SymbolicBackends.RunZ3Symbolic(spec, spec.Verifications[0]);
        Assert.True(result.Passed, result.Summary);
        Assert.True(result.UsedExternalSolver, result.Summary);
        // RequiredSignoffs (enum-typed) is proved; TriageRoute's nested judgment members are skipped.
        Assert.Contains("1 decision(s) proved, 1 skipped", result.Summary);
    }

    [Fact]
    public async Task EnterpriseOrderFlow_MultiFile_Domains_Verify_And_Simulate_Via_Cli()
    {
        var root = RepoRoot();
        var v1Path = Path.Combine(root, "examples", "EnterpriseOrderFlow", "order-flow.aorg");
        var v2Path = Path.Combine(root, "examples", "EnterpriseOrderFlow", "order-flow-v2.aorg");
        var bindingsPath = Path.Combine(root, "examples", "EnterpriseOrderFlow", "bindings", "aorg.dev.toml");

        // 1. aorg verify (BFS + compositional domains)
        var sw1 = new StringWriter();
        var se1 = new StringWriter();
        int rc1 = await AorgCliRunner.RunAsync(["verify", v1Path], sw1, se1);
        Assert.Equal(0, rc1);
        Assert.Contains("[DOMAIN] Intake: PASS", sw1.ToString());
        Assert.Contains("[DOMAIN] Fulfillment: PASS", sw1.ToString());
        Assert.Contains("[COMP]   PASS", sw1.ToString());

        // 2. aorg verify --backend z3
        var sw2 = new StringWriter();
        var se2 = new StringWriter();
        int rc2 = await AorgCliRunner.RunAsync(["verify", v1Path, "--backend", "z3"], sw2, se2);
        Assert.Equal(0, rc2);
        Assert.Contains("[Z3]", sw2.ToString());

        // 3. aorg simulate --json (deterministic seeded Monte Carlo)
        var sw3a = new StringWriter();
        var sw3b = new StringWriter();
        int rc3a = await AorgCliRunner.RunAsync(["simulate", v1Path, "--runs", "50", "--seed", "77", "--bindings", bindingsPath, "--json"], sw3a, new StringWriter());
        int rc3b = await AorgCliRunner.RunAsync(["simulate", v1Path, "--runs", "50", "--seed", "77", "--bindings", bindingsPath, "--json"], sw3b, new StringWriter());
        Assert.Equal(0, rc3a);
        Assert.Equal(0, rc3b);
        var repA = JsonSerializer.Deserialize<WorldSimulationReport>(sw3a.ToString(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var repB = JsonSerializer.Deserialize<WorldSimulationReport>(sw3b.ToString(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal(50, repA.Runs);
        Assert.Equal(repA.LatencyP95Ms, repB.LatencyP95Ms);
        Assert.Equal(repA.MeanCostUsd, repB.MeanCostUsd);
        Assert.Equal(repA.TotalRoleTasksAssigned, repB.TotalRoleTasksAssigned);

        // 4. aorg diff v1 -> v2 reports MIGRATION_SAFE
        var sw4 = new StringWriter();
        int rc4 = await AorgCliRunner.RunAsync(["diff", v1Path, v2Path], sw4, new StringWriter());
        Assert.Equal(0, rc4);
        Assert.Contains("MIGRATION_SAFE", sw4.ToString());

        // 5. Visualizer topology exposes department clusters
        var spec = AorgParser.ParseFile(v1Path);
        var topoJson = JsonSerializer.Serialize(OrgTopologyBuilder.BuildTopology(spec, new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(), OrgRuntimeConfig.Section("foundry", ("endpoint", "https://localhost.invalid"))), null));
        Assert.Contains("Intake", topoJson);
        Assert.Contains("Fulfillment", topoJson);
    }

    // --- Pillar 3: Symbolic Apalache Typed TLA+ Emission ---

    [Fact]
    public void Apalache_Emits_Snowcat_Typed_Tla_Header()
    {
        var v1Path = Path.Combine(RepoRoot(), "examples", "EnterpriseOrderFlow", "order-flow.aorg");
        var spec = AorgParser.ParseFile(v1Path);
        var tla = SymbolicBackends.EmitTypedTlaModule(spec, spec.Verifications[0]);
        Assert.Contains("@type:", tla);
        Assert.Contains("VARIABLE ", tla);
    }

    [Fact]
    public void Apalache_Emits_Fully_Typed_Snowcat_Module_Without_Untyped_Variables()
    {
        var spec = AorgParser.ParseFile(Path.Combine(RepoRoot(), "examples", "EnterpriseOrderFlow", "order-flow.aorg"));
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-apa-{Guid.NewGuid():N}");
        try
        {
            var r = SymbolicBackends.RunApalache(spec, spec.Verifications[0], dir);
            Assert.False(r.Exhaustive);
            Assert.NotNull(r.EmittedPath);
            var emitted = File.ReadAllText(r.EmittedPath!);
            Assert.Empty(SymbolicBackends.UntypedVariables(emitted));
            Assert.DoesNotContain("_ao_turn", emitted);
            Assert.Contains("EXTENDS Integers, Sequences, FiniteSets, TLC", emitted);
            Assert.DoesNotContain("BagCardinality", emitted);
            Assert.DoesNotContain("RECURSIVE", emitted);
            Assert.Contains("EmptyMailboxes", emitted);
            Assert.Contains("turn: Int", emitted);
            Assert.Contains("VARIABLE pendingCount", emitted);

            if (r.Available)
            {
                Assert.True(r.Passed, r.Summary);
                Assert.True(r.UsedExternalSolver);
            }
            else
            {
                Assert.False(r.Passed);
                Assert.False(r.UsedExternalSolver);
                Assert.Contains("apalache-mc", r.Summary);
                Assert.DoesNotContain("cannot type", r.Summary, StringComparison.OrdinalIgnoreCase);
            }

            if (TlcRunner.IsAvailable())
            {
                var tlc = TlcRunner.VerifyOrgSpec(spec, spec.Verifications[0], snowcatTyped: true);
                Assert.Null(tlc.BackendError);
                Assert.True(tlc.Passed, tlc.RawOutput);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Apalache_TypedEmitter_ReentrantHasNoBagsOrRecursive_RejectsNonStringKeyPin_AndParsesTraces()
    {
        // 1. Reentrant suspend/resume emits no Bags module and no RECURSIVE ApplyOutbox.
        const string reentrantSrc = """
            org ReentrantTyped version "1.0" {
              msg Req(id: Id)
              msg Done(id: Id)
              tool Lookup {
                effect: read_only
                op get(id: Id) -> Str
              }
              reentrant actor Worker keyed_by(id: Id) {
                state { count: Int = 0 }
                on r: Req from Env {
                  let v = call Lookup.get(r.id)
                  count = count + 1
                  emit Done(r.id) -> Sink
                }
              }
              actor Sink keyed_by(id: Id) {
                state { seen: Int = 0 }
                on d: Done from Worker {
                  seen = seen + 1
                }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {2} MaxWorldInputsPerKey: {2} }
                world_emit Env : Req -> Worker
                invariant ZeroDone: always forall s in Sink: s.seen == 0
              }
            }
            """;
        var reentrantSpec = AorgParser.Parse(reentrantSrc);
        var typed = SymbolicBackends.EmitTypedTlaModule(reentrantSpec, reentrantSpec.Verifications[0]);
        Assert.Empty(SymbolicBackends.UntypedVariables(typed));
        Assert.DoesNotContain("Bags", typed);
        Assert.DoesNotContain("RECURSIVE", typed);
        Assert.Contains("EmptyOutbox", typed);

        if (TlcRunner.IsAvailable())
        {
            // 2. TLC finds the counterexample on the typed module and TlcTraceParser preserves mailbox deltas & entries.
            var tlc = TlcRunner.VerifyOrgSpec(reentrantSpec, reentrantSpec.Verifications[0], workers: 1, snowcatTyped: true);
            Assert.Null(tlc.BackendError);
            Assert.False(tlc.Passed);
            Assert.NotNull(tlc.Counterexample);
            Assert.Equal("ZeroDone", tlc.Counterexample!.AorgProperty);
            Assert.Contains(tlc.Counterexample.Steps, s => s.Action.Contains("emit Done", StringComparison.Ordinal));
            Assert.Contains(tlc.Counterexample.Steps, s => s.State is not null && s.State.Mailbox.Count > 0);
        }

        // 3. Pinning an outbound Id field from a non-string inbound field fails closed with TlaEmitException.
        const string nonStrPinSrc = """
            org NonStrPin version "1.0" {
              msg InMsg(k: Int)
              msg OutMsg(k: Id)
              agent Bot {
                emits: [OutMsg -> Sink]
              }
              actor Sink keyed_by(k: Id) {
                state { ok: Bool = false }
                on m: OutMsg from Bot { ok = true }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {2} MaxAgentSteps: {1} }
                world_emit Env : InMsg -> Bot
                invariant Safe: always forall s in Sink: !s.ok
              }
            }
            """;
        var pinSpec = AorgParser.Parse(nonStrPinSrc);
        var ex = Assert.Throws<TlaEmitException>(() => SymbolicBackends.EmitTypedTlaModule(pinSpec, pinSpec.Verifications[0]));
        Assert.Contains("non-string inbound field", ex.Message);
    }

    // --- Pillar 4: State Migration Static Analysis & Zero-Downtime Upgrade ---

    [Fact]
    public void Migrate_StaticAnalysis_Catches_AORG025_Invalid_Target_And_Duplicate()
    {
        const string badMig = """
            org BadMigOrg version "2.0.0" {
              actor Gate {
                state { keep_field: Int = 0 }
              }
              migrate from "1.0.0" {
                actor Gate {
                  map old_x -> ghost_field
                  init keep_field = 1
                  init keep_field = 2
                  drop keep_field
                }
              }
            }
            """;
        var spec = AorgParser.Parse(badMig);
        var diags = StaticAnalyzer.Analyze(spec);
        Assert.Contains(diags, d => d.Code == "AORG025" && d.Message.Contains("ghost_field"));
        Assert.Contains(diags, d => d.Code == "AORG025" && d.Message.Contains("duplicate"));
        Assert.Contains(diags, d => d.Code == "AORG025" && d.Message.Contains("still exists"));
    }

    [Fact]
    public async Task UpgradeBundle_MigrateInPlace_And_DrainInFlight_Work_EndToEnd_On_EnterpriseOrderFlow()
    {
        var root = RepoRoot();
        var v1Path = Path.Combine(root, "examples", "EnterpriseOrderFlow", "order-flow.aorg");
        var v2Path = Path.Combine(root, "examples", "EnterpriseOrderFlow", "order-flow-v2.aorg");
        var bindingsPath = Path.Combine(root, "examples", "EnterpriseOrderFlow", "bindings", "aorg.dev.toml");

        var s1 = AorgParser.ParseFile(v1Path);
        var s2 = AorgParser.ParseFile(v2Path);
        var b1 = OrgBundle.Build(s1, await File.ReadAllTextAsync(v1Path), new ProofAttestation("dev_bfs", true, 10, 10, ["NonNegativeShipped"], "test"));
        var b2 = OrgBundle.Build(s2, await File.ReadAllTextAsync(v2Path), new ProofAttestation("dev_bfs", true, 10, 10, ["NonNegativeShipped"], "test"));
        var cfg = OrgRuntimeConfig.FromBindingsFile(bindingsPath, s1);

        var shippingTool = new RecordingMockToolAdapter(s1.Tools.First(t => t.Name == "ShippingApi"));
        await using var engine = new OrgFabricEngine(b1, ProofPolicy.DevBfs, cfg, [shippingTool], new AutoRespondRoleTaskHandler());

        // Submit ORD-1 on v1 (amount 1200 -> AutoApprove -> approved_amount=1200, legacy_checked=true)
        await engine.SubmitExternalAsync("ORD-1", "Customer", "IntakeActor", "OrderSubmitted",
            new Dictionary<string, object?> { ["order_id"] = "ORD-1", ["amount"] = 1200, ["risk"] = 0.25 }, "env-ord-1");

        // Upgrade in-place to v2: maps approved_amount -> settled_amount, inits fulfillment_tier="Express", drops legacy_checked!
        int migrated = await engine.UpgradeBundleAsync(b2, UpgradePolicy.MigrateInPlace);
        Assert.True(migrated >= 1);

        var st = engine.GetActorState("IntakeActor", "ORD-1");
        Assert.NotNull(st);
        Assert.Equal(1200, Convert.ToInt32(st!["settled_amount"]));
        Assert.Equal("Express", st["fulfillment_tier"]);
        Assert.False(st.ContainsKey("legacy_checked"));
    }

    // --- Code Review Regression Tests (Issues #1 - #9) ---

    [Fact]
    public void Issue2_OrgBundle_Normalizes_Migrate_InitExpr_FromJson_And_Hashes_InitExpr()
    {
        const string specA = """
            org MigHashOrg version "2.0.0" {
              actor Gate {
                state {
                  bonus: Int = 0
                  flag: Bool = true
                }
              }
              migrate from "1.0.0" {
                actor Gate {
                  init bonus = 100
                  init flag = false
                }
              }
            }
            """;
        var specB = specA.Replace("init bonus = 100", "init bonus = 999");

        var bA = OrgBundle.Build(AorgParser.Parse(specA), specA, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var bB = OrgBundle.Build(AorgParser.Parse(specB), specB, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        Assert.NotEqual(bA.LawSha256, bB.LawSha256);

        // Round-trip through JSON manifest and verify numeric/bool init expressions do NOT remain JsonElement
        var reloaded = OrgBundle.FromManifestJson(bA.ToManifestJson(), ProofPolicy.DevBfs);
        var migrated = StateMigrator.MigrateActorState(
            reloaded.Spec.Actors[0],
            new ActorInstanceState(new Dictionary<string, object?>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), []),
            reloaded.Spec.Migrations[0]);
        Assert.Equal(100, Convert.ToInt32(migrated.Fields["bonus"]));
        Assert.Equal(false, migrated.Fields["flag"]);
    }

    [Fact]
    public void Issue3_ModelChecker_DoesNotPrune_HigherCostBranch_WithSameActorState()
    {
        // Two paths reach identical actor state `done = true`, but one path costs $0.10 and the other costs $5.00!
        const string specSrc = """
            org CostBranchOrg version "1.0.0" {
              msg Go(id: Id, branch: Int)
              tool CheapApi { effect: external_irreversible ops: [run] cost_usd: 0.10 }
              tool PriceyApi { effect: external_irreversible ops: [run] cost_usd: 5.00 }
              actor Runner keyed_by(id: Id) {
                state { done: Bool = false }
                on g: Go from Client {
                  require !done
                  done = true
                  if g.branch == 1 {
                    call CheapApi.run(g.id)
                  } else {
                    call PriceyApi.run(g.id)
                  }
                }
              }
              verify CostSoundness {
                bounds { Id: {"C1"} branch: {1, 2} MaxMailboxes: {2} MaxAgentSteps: {1} }
                world_emit Client : Go -> Runner
                invariant UnderOneDollar: always correlation_cost <= 1.0
              }
            }
            """;
        var spec = AorgParser.Parse(specSrc);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(report.Passed);
        Assert.Contains("UnderOneDollar", report.ViolatedProperty ?? "");
    }

    [Fact]
    public void Issue5_TlaEmitter_Handles_GlobalCostInvariants_And_Valid_Apalache_Annotations()
    {
        var v1Path = Path.Combine(RepoRoot(), "examples", "EnterpriseOrderFlow", "order-flow.aorg");
        var spec = AorgParser.ParseFile(v1Path);
        var tla = SymbolicBackends.EmitTypedTlaModule(spec, spec.Verifications[0]);
        Assert.DoesNotContain("Keys___global__", tla);
        Assert.DoesNotContain("actor___global__", tla);
        Assert.Contains("correlationCostCents", tla);
        Assert.Contains(@"\* @type: Int;", tla);
        Assert.Contains("VARIABLE correlationCostCents", tla);
    }

    [Fact]
    public void Issue6_WorldSimulator_Delivers_ApprovalGranted_And_Handles_Judges()
    {
        var v1Path = Path.Combine(RepoRoot(), "examples", "EnterpriseOrderFlow", "order-flow.aorg");
        var spec = AorgParser.ParseFile(v1Path);
        var rep = WorldSimulator.Run(spec, runsOverride: 50, seedOverride: 42, toolCosts: new Dictionary<string, double> { ["ShippingApi"] = 0.04 });
        // Previously only ~18 auto-approved orders called ShippingApi ($0.0144 mean); with ApprovalGranted delivered, >$0.03 mean!
        Assert.True(rep.MeanCostUsd > 0.025, $"Expected approved orders to deliver ApprovalGranted and incur ShippingApi cost, got MeanCostUsd={rep.MeanCostUsd}");
    }

    [Fact]
    public void Issue8_StaticAnalyzer_Rejects_SelfDischargedAssume_And_Parser_Rejects_CyclicDomains()
    {
        const string selfAssume = """
            org SelfAssumeOrg version "1.0.0" {
              domain Loop {
                assumes: [Ready]
                guarantees: [Ready]
              }
            }
            """;
        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(selfAssume));
        Assert.Contains(diags, d => d.Code == "AORG023" && d.Message.Contains("Ready"));

        // Cyclic domain `from` import must raise FormatException instead of StackOverflowException
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg_cycle_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var aPath = Path.Combine(tmpDir, "a.aorg");
            var bPath = Path.Combine(tmpDir, "b.aorg");
            File.WriteAllText(aPath, "org A version \"1.0.0\" { domain B from \"./b.aorg\" { guarantees: [G1] } }");
            File.WriteAllText(bPath, "org B version \"1.0.0\" { domain A from \"./a.aorg\" { guarantees: [G2] } }");
            Assert.Throws<FormatException>(() => AorgParser.ParseFile(aPath));
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void Issue9_ClassifyUpgrade_Rejects_RemovedStatefulActor_And_IncompleteMigration()
    {
        const string v1 = """
            org MigClsOrg version "1.0.0" {
              actor Gate {
                state { a: Int = 0 b: Int = 0 }
              }
            }
            """;
        const string v2RemovedActor = """
            org MigClsOrg version "2.0.0" {
              actor RenamedGate {
                state { a: Int = 0 b: Int = 0 }
              }
            }
            """;
        const string v2EmptyMigrate = """
            org MigClsOrg version "2.0.0" {
              actor Gate {
                state { c: Int = 0 }
              }
              migrate from "1.0.0" {
              }
            }
            """;
        Assert.Equal("REDEPLOY_REQUIRED", StateMigrator.ClassifyUpgrade(AorgParser.Parse(v1), AorgParser.Parse(v2RemovedActor)).Classification);
        Assert.Equal("REDEPLOY_REQUIRED", StateMigrator.ClassifyUpgrade(AorgParser.Parse(v1), AorgParser.Parse(v2EmptyMigrate)).Classification);
    }

    [Fact]
    public async Task Issue4_And_Issue7_RepeatedDrainInFlight_PreservesV1Pin_And_PreservesBudgetLedgers()
    {
        var root = RepoRoot();
        var v1Path = Path.Combine(root, "examples", "EnterpriseOrderFlow", "order-flow.aorg");
        var v2Path = Path.Combine(root, "examples", "EnterpriseOrderFlow", "order-flow-v2.aorg");
        var bindingsPath = Path.Combine(root, "examples", "EnterpriseOrderFlow", "bindings", "aorg.dev.toml");

        var s1 = AorgParser.ParseFile(v1Path);
        var s2 = AorgParser.ParseFile(v2Path);
        var v3Src = (await File.ReadAllTextAsync(v2Path)).Replace("version \"2.0.0\"", "version \"3.0.0\"").Replace("tunable(0.65", "tunable(0.60");
        var s3 = AorgParser.Parse(v3Src);

        var b1 = OrgBundle.Build(s1, await File.ReadAllTextAsync(v1Path), new ProofAttestation("dev_bfs", true, 10, 10, ["NonNegativeShipped"], "test"));
        var b2 = OrgBundle.Build(s2, await File.ReadAllTextAsync(v2Path), new ProofAttestation("dev_bfs", true, 10, 10, ["NonNegativeShipped"], "test"));
        var b3 = OrgBundle.Build(s3, v3Src, new ProofAttestation("dev_bfs", true, 10, 10, ["NonNegativeShipped"], "test"));
        var cfg = OrgRuntimeConfig.FromBindingsFile(bindingsPath, s1);

        var shippingTool = new RecordingMockToolAdapter(s1.Tools.First(t => t.Name == "ShippingApi"));
        await using var engine = new OrgFabricEngine(b1, ProofPolicy.DevBfs, cfg, [shippingTool], new AutoRespondRoleTaskHandler());

        // Trigger ORD-1 on v1 -> incurs $0.04 ShippingApi cost
        await engine.SubmitExternalAsync("ORD-1", "Customer", "IntakeActor", "OrderSubmitted",
            new Dictionary<string, object?> { ["order_id"] = "ORD-1", ["amount"] = 1200, ["risk"] = 0.25 }, "env-ord-1");
        double spendBeforeUpgrade = engine.Budgets.GetSnapshot("ORD-1").TotalUsd;
        Assert.True(spendBeforeUpgrade >= 0.04);

        // Two sequential DrainInFlight upgrades (v1 -> v2 -> v3)
        await engine.UpgradeBundleAsync(b2, UpgradePolicy.DrainInFlight);
        await engine.UpgradeBundleAsync(b3, UpgradePolicy.DrainInFlight);

        // In-flight correlation budget ledger MUST be preserved across upgrades!
        Assert.Equal(spendBeforeUpgrade, engine.Budgets.GetSnapshot("ORD-1").TotalUsd);

        // ORD-1 must still retain v1 schema (approved_amount) while ORD-3 runs on v3 (settled_amount)
        await engine.SubmitExternalAsync("ORD-3", "Customer", "IntakeActor", "OrderSubmitted",
            new Dictionary<string, object?> { ["order_id"] = "ORD-3", ["amount"] = 700, ["risk"] = 0.20 }, "env-ord-3");
        var st1 = engine.GetActorState("IntakeActor", "ORD-1");
        var st3 = engine.GetActorState("IntakeActor", "ORD-3");
        Assert.True(st1!.ContainsKey("approved_amount") && !st1.ContainsKey("settled_amount"));
        Assert.Equal(700, Convert.ToInt32(st3!["settled_amount"]));
    }
}
