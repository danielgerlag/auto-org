using AutoOrg.Core;
using AutoOrg.Tests.Fuzz;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

/// <summary>
/// Differential fuzzing of the BFS checker (with and without reductions), TLC, the runtime replay, and two false-pass
/// oracles: random concrete executions and TLC with brute-force domains (tests/AutoOrg.Tests/Fuzz), plus regression
/// tests for the divergences they found.
/// Run more seeds with <c>AORG_FUZZ_SEEDS=&lt;count&gt;</c> (optionally <c>AORG_FUZZ_START</c>, <c>AORG_FUZZ_BRUTEFORCE=1</c>
/// for the brute-force oracle, and
/// <c>AORG_FUZZ_REPORT=&lt;absolute path&gt;</c> to write a per-seed report plus the specs that didn't agree or needed an explanation):
/// <c>dotnet test tests/AutoOrg.Tests --filter FullyQualifiedName~EngineDifferentialFuzzTests.EnvironmentSeeds</c>.
/// </summary>
public sealed class EngineDifferentialFuzzTests
{
    // 1-30 plus 66 cover every generator feature; the rest once exposed a divergence (see the regression tests). 651 and
    // 2307 once missed replay because of runtime delivery order and an ACL deny stopping a cascade (now reproduced via
    // the replay scheduler hook). 10, 26, 32, 34, 69 and 90 carry domain probes (extern ensures, offsets, judge
    // thresholds, typed bounds, abs, lengths) that the random-execution oracle caught as BFS false passes before
    // ValueDomains handled them.
    private static readonly int[] FixedSeeds = [.. Enumerable.Range(1, 19), .. Enumerable.Range(21, 11), 32, 34, 36, 66, 69, 73, 86, 90, 368, 651, 1713, 2284, 2307, 2668];

    private static string WorkDir()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "fuzz-work");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task<List<FuzzCaseResult>> RunSeedsAsync(IEnumerable<int> seeds, bool tlc, int parallelism, bool oracle = false, int? oracleTimeoutSeconds = null)
    {
        var work = WorkDir();
        var results = new System.Collections.Concurrent.ConcurrentBag<FuzzCaseResult>();
        await Parallel.ForEachAsync(seeds, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, async (seed, _) =>
        {
            FuzzCaseResult r;
            try
            {
                r = await EngineDifferentialHarness.RunAsync(SpecFuzzer.Generate(seed), tlc, runReplay: true, work, oracle && tlc, oracleTimeoutSeconds);
            }
            catch (Exception ex)
            {
                r = new FuzzCaseResult(seed, FuzzOutcome.Disagree, FuzzFeature.None, $"harness crashed: {ex}");
            }
            results.Add(r);
        });
        return [.. results.OrderBy(r => r.Seed)];
    }

    private static string Report(IReadOnlyList<FuzzCaseResult> results)
    {
        var oracle = results.Where(r => r.Oracle is not null).Select(r => r.Oracle!).ToList();
        var oracleSummary = oracle.Count == 0 ? "" :
            $"\n\nBrute-force oracle: ran {oracle.Count}, "
            + string.Join(", ", Enum.GetValues<OracleOutcome>().Select(o => $"{o} {oracle.Count(x => x.Outcome == o)}"))
            + "; levels " + string.Join(", ", oracle.Where(x => x.Level >= 0).GroupBy(x => x.Level).OrderBy(g => g.Key).Select(g => $"L{g.Key}: {g.Count()}"))
            + $"; int32 edges left out after a TLC overflow: {oracle.Count(x => !x.Int32Edges)}"
            + $"; oracle time {oracle.Sum(x => x.ElapsedMs) / 1000}s total, {oracle.Max(x => x.ElapsedMs) / 1000}s max";
        return string.Join("\n", results.GroupBy(r => r.Outcome).Select(g => $"{g.Key}: {g.Count()}"))
            + oracleSummary
            + "\n\n" + string.Join("\n", results.Select(r => r.ToString()));
    }

    [Fact]
    public void Generator_IsDeterministic_AndOnlyTriggersExpectedDiagnostics()
    {
        foreach (var seed in FixedSeeds)
        {
            var spec = SpecFuzzer.Generate(seed);
            Assert.Equal(spec.Source, SpecFuzzer.Generate(seed).Source);
            var parsed = AorgParser.Parse(spec.Source);
            var errors = StaticAnalyzer.Analyze(parsed).Where(d => d.Severity == "ERROR");
            if (spec.ExpectedError is { } expected) Assert.Equal(expected, Assert.Single(errors).Code);
            else Assert.Empty(errors);
        }
        var covered = FixedSeeds.Aggregate(FuzzFeature.None, (acc, s) => acc | SpecFuzzer.Generate(s).Features);
        foreach (var feature in Enum.GetValues<FuzzFeature>())
            Assert.True(covered.HasFlag(feature), $"fixed seeds never generate {feature}");
    }

    [Theory]
    [InlineData("when x > 5 => \"A\"", "AORG010")]
    [InlineData("when x >= 0 => \"A\" when x <= 2 => \"B\"", "AORG011")]
    public async Task InvalidUniqueProbe_RequiresBothDiagnosticAndRuntimeRejection(string rows, string expected)
    {
        var source = $$"""
            org InvalidTable {
              msg M(id: Id, n: Int)
              decision D(x: Int) -> Str by table(unique) { {{rows}} }
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on m: M from W { let r = decide D(m.n) done = true }
              }
              verify V {
                bounds { n: {1} AutoDomains: {false} MaxWorldInputsPerKey: {1} }
                world_emit W : M -> A
                invariant Ok: always forall a in A: a.done || !a.done
              }
            }
            """;
        var probe = new FuzzSpec(1, source, FuzzFeature.UniqueDecision, expected);
        var result = await EngineDifferentialHarness.RunAsync(probe, false, true, WorkDir());
        Assert.Equal(FuzzOutcome.Agree, result.Outcome);
        Assert.Equal("ContractViolation", result.Bfs?.Kind);
        Assert.Equal("EVAL_ERROR", result.Bfs?.Property);
        Assert.Equal($"Rejected({expected})", result.Replay);

        var valid = probe with { Source = source.Replace(rows, "when true => \"A\"") };
        var missing = await EngineDifferentialHarness.RunAsync(valid, false, true, WorkDir());
        Assert.Equal(FuzzOutcome.Disagree, missing.Outcome);
        Assert.Contains($"missing expected {expected}", missing.Detail);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(26)]
    [InlineData(32)]
    [InlineData(34)]
    [InlineData(69)]
    [InlineData(90)]
    public void RandomExecutionOracle_ReachesEachDomainProbeViolation_AndBfsFindsItToo(int seed)
    {
        var source = EngineDifferentialHarness.OnlyProperty(SpecFuzzer.Generate(seed).Source, new EngineVerdict(false, "SafetyInvariant", "NoHit"));
        var spec = AorgParser.Parse(source);
        var walk = RandomRuntimeWalker.FindViolation(spec, spec.Verifications[0], seed);
        Assert.True(walk is not null, source);
        Assert.Equal("NoHit", walk.Property);
        Assert.Equal("NoHit", OrgModelChecker.Verify(spec, spec.Verifications[0]).ViolatedProperty);
    }

    [Fact]
    public void RandomExecutionOracle_AdmitsIdenticalWorldInputsUpToThePerKeyLimit()
    {
        static RandomWalkViolation? Walk(int limit)
        {
            var spec = AorgParser.Parse($$"""
                org Repeat version "1.0" {
                  msg Ping(id: Id)
                  actor Counter keyed_by(id: Id) {
                    state { n: Int = 0 }
                    on p: Ping from Env { n = n + 1 }
                  }
                  verify V {
                    bounds { Id: {"K1"} MaxMailboxes: {1} MaxWorldInputsPerKey: { {{limit}} } }
                    world_emit Env : Ping -> Counter
                    invariant AtMostOnce: always forall c in Counter: c.n <= 1
                  }
                }
                """);
            // A single mailbox slot forces input, delivery, input, delivery.
            return RandomRuntimeWalker.FindViolation(spec, spec.Verifications[0], seed: 1, walks: 1, maxSteps: 4);
        }

        Assert.Null(Walk(1));
        Assert.Equal("AtMostOnce", Walk(2)?.Property);
    }

    private const string OffsetProbe = """
        org OffsetProbe version "1.0" {
          msg MD(id: Id, dn: Int, dx: Int)
          msg Other(id: Id)
          actor A keyed_by(id: Id) {
            state { hit: Bool = false c: Int = 0 }
            on m: MD from Env {
              if m.dn > m.dx + 4 { hit = true }
              c = c + 1
            }
            on o: Other from Env { c = 0 }
          }
          verify V {
            bounds { Id: {"K1"} MaxMailboxes: {2} MaxWorldInputsPerKey: {1} MaxAgentSteps: {1} }
            world_emit Env : MD -> A
            world_emit Env : Other -> A
            invariant NoHit: always forall a in A: !a.hit
            invariant Small: always forall a in A: a.c <= 3
          }
        }
        """;

    /// <summary>The derived domains with every `Int` value outside -1..1 dropped: a derivation that misses offsets.</summary>
    private sealed class NarrowIntDomains(OrgSpec spec, VerifyDecl verify) : ITlaValueDomains
    {
        private readonly ValueDomains _d = ValueDomains.For(spec, verify);
        public IReadOnlyList<object> MessageFieldDomain(MsgDecl msg, FieldDecl f, string? targetActor = null) =>
            f.TypeName == "Int" ? _d.MessageFieldDomain(msg, f, targetActor).Where(v => Convert.ToInt64(v) is >= -1 and <= 1).ToList() : _d.MessageFieldDomain(msg, f, targetActor);
        public IReadOnlyList<object> ExternReturnDomain(ExternFnDecl? ext, string fnName) => _d.ExternReturnDomain(ext, fnName);
        public IReadOnlyList<object> ToolReturnDomain(string toolName, string opName, string returnType) => _d.ToolReturnDomain(toolName, opName, returnType);
        public IReadOnlyList<double> JudgeProbabilitySamples(string judgeName, string path, string legacyMemberName) =>
            _d.JudgeProbabilitySamples(judgeName, path, legacyMemberName);
        public IReadOnlyList<double> TunableDomain(string decisionName, int index, TunableExpr tunable) =>
            _d.TunableDomain(decisionName, index, tunable);
        public IReadOnlyList<object> RoleTaskFieldDomain(RoleTaskDecl task, RoleTaskResponseFieldDecl field) =>
            _d.RoleTaskFieldDomain(task, field);
    }

    [Fact]
    public void BruteForceOracle_CatchesWhatWeakenedDomainsMiss()
    {
        var spec = AorgParser.Parse(OffsetProbe);
        Assert.Equal("NoHit", OrgModelChecker.Verify(spec, spec.Verifications[0]).ViolatedProperty);
        if (!TlcRunner.IsAvailable()) return;

        bool WeakTlcPasses(string src)
        {
            var s = AorgParser.Parse(src);
            var dir = Path.Combine(WorkDir(), $"weak-{Guid.NewGuid():N}");
            try { return TlcRunner.VerifyOrgSpec(s, s.Verifications[0], dir, workers: 1, domains: new NarrowIntDomains(s, s.Verifications[0])).Passed; }
            finally { try { Directory.Delete(dir, recursive: true); } catch { } }
        }
        Assert.True(WeakTlcPasses(OffsetProbe));

        var oracle = BruteForceOracle.Check(OffsetProbe, WorkDir(), WeakTlcPasses, minimize: false);
        Assert.Equal(OracleOutcome.FalsePass, oracle.Outcome);
        Assert.Equal(new EngineVerdict(false, "SafetyInvariant", "NoHit"), oracle.Verdict! with { Depth = null });
        Assert.Contains("MD", oracle.Trace);
    }

    [Fact]
    public void BruteForceOracle_Minimize_KeepsOnlyWhatTheFailureNeeds()
    {
        var minimized = BruteForceOracle.Minimize(OffsetProbe, src =>
        {
            var s = AorgParser.Parse(src);
            return OrgModelChecker.Verify(s, s.Verifications[0]).ViolatedProperty == "NoHit";
        });
        Assert.Contains("m.dn > m.dx + 4", minimized);
        Assert.DoesNotContain("Other", minimized);
        Assert.DoesNotContain("invariant Small", minimized);
        Assert.DoesNotContain("c = c + 1", minimized);
    }

    [Fact]
    public void BruteForceDomains_AreWideButStayInsideTheVerifiedScope()
    {
        const string src = """
            org Scope version "1.0" {
              enum Tier { Lo, Mid, Hi }
              msg In(id: Id, n: Int, x: Float, s: Str, t: Tier, b: Bool, p: Int)
              msg KIn(pk: Str, n: Int)
              actor A keyed_by(id: Id) {
                state { c: Int = 0 }
                on m: In from Env { if m.n > 40 && len(m.s) == 9 && m.x >= 1.5 && m.s != "lit" { c = 1 } }
              }
              actor P keyed_by(pk: Str) {
                state { c: Int = 0 }
                on m: KIn from EnvK { c = m.n }
              }
              verify V {
                bounds { Id: {"K1", "K2"} p: {7} pk: {"ab"} AutoDomains: {false} }
                world_emit Env : In -> A
                world_emit EnvK : KIn -> P
                invariant I: always forall a in A: a.c <= 1
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var verify = spec.Verifications[0];
        var d = new BruteForceDomains(spec, verify);
        var msg = spec.Messages.First(m => m.Name == "In");
        IReadOnlyList<object> Dom(string field, MsgDecl? m = null) => d.MessageFieldDomain(m ?? msg, (m ?? msg).Fields.First(f => f.Name == field));

        Assert.Equal(["K1", "K2"], Dom("id").Select(v => v.ToString()));
        Assert.Equal([7], Dom("p").Select(Convert.ToInt32));
        var n = Dom("n").Select(Convert.ToInt64).ToHashSet();
        Assert.Superset(new HashSet<long> { -3, 0, 3, 39, 40, 41, int.MaxValue, int.MinValue + 1L }, n);
        Assert.Contains(1.499, Dom("x").Select(Convert.ToDouble));
        Assert.Contains(-2.0, Dom("x").Select(Convert.ToDouble));
        var s = Dom("s").Select(v => (string)v).ToList();
        Assert.Contains("", s);
        Assert.Contains("lit", s);
        Assert.Contains(s, v => v.Length == 10);
        Assert.Equal(["Lo", "Mid", "Hi"], Dom("t").Select(v => v.ToString()));
        Assert.Equal([false, true], Dom("b").Cast<bool>());
        // A key field keeps the checker's key universe, here its bound.
        var kin = spec.Messages.First(m => m.Name == "KIn");
        Assert.Equal(["ab"], Dom("pk", kin).Select(v => v.ToString()));

        var narrow = new BruteForceDomains(spec, verify, BruteForceDomains.MaxLevel);
        Assert.True(narrow.LargestProduct() < d.LargestProduct());
        Assert.DoesNotContain((long)int.MaxValue, narrow.MessageFieldDomain(msg, msg.Fields.First(f => f.Name == "n")).Select(Convert.ToInt64));
    }

    [Fact]
    public void BruteForceDomains_KeepNegativeLiteralsAndSaturateLargeProducts()
    {
        var fields = string.Join(", ", Enumerable.Range(0, 20).Select(i => $"f{i}: Int"));
        var src = $$"""
            org Wide version "1.0" {
              msg W(id: Id, {{fields}})
              actor A keyed_by(id: Id) {
                state { c: Int = 0 }
                on m: W from Env { if m.f0 == -40 { c = 1 } }
              }
              verify V {
                bounds { Id: {"K1"} }
                world_emit Env : W -> A
                invariant I: always forall a in A: a.c == 0
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var verify = spec.Verifications[0];
        var d = new BruteForceDomains(spec, verify);
        var msg = spec.Messages[0];
        Assert.Superset(new HashSet<long> { -41, -40, -39 },
            d.MessageFieldDomain(msg, msg.Fields.First(f => f.Name == "f0")).Select(Convert.ToInt64).ToHashSet());

        // 20 fields of more than ten values each: the product must saturate instead of wrapping around.
        Assert.Equal(long.MaxValue, d.LargestProduct());
        Assert.Null(BruteForceDomains.Fitting(spec, verify, 160));
    }

    [Fact]
    public async Task FixedSeeds_AllEnginesAgree()
    {
        // The brute-force oracle runs on these seeds with a short TLC budget (`AORG_FUZZ_BRUTEFORCE=0` turns it off).
        var results = await RunSeedsAsync(FixedSeeds, TlcRunner.IsAvailable(), Math.Max(1, Environment.ProcessorCount / 3), !BruteForceOracle.Disabled, oracleTimeoutSeconds: 10);
        var report = Report(results);
        Assert.True(results.All(r => r.Outcome is FuzzOutcome.Agree or FuzzOutcome.Unrepresentable), report);
        Assert.Contains(results, r => r.Outcome == FuzzOutcome.Agree);
        Assert.Contains(results, r => r.Replay == "Reproduced");
    }

    [Fact]
    public async Task ScaledNumericRefusal_IsNotAnEngineVerdict()
    {
        var result = await EngineDifferentialHarness.RunAsync(SpecFuzzer.Generate(3182), false, true, WorkDir());
        Assert.Equal(FuzzOutcome.Unrepresentable, result.Outcome);
        Assert.Contains("32-bit", result.Detail);
        Assert.Equal("Reproduced", result.Replay);
    }

    [Fact]
    public async Task EnvironmentSeeds()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("AORG_FUZZ_SEEDS"), out var count)) return;
        int start = int.TryParse(Environment.GetEnvironmentVariable("AORG_FUZZ_START"), out var s) ? s : 1;
        var results = await RunSeedsAsync(Enumerable.Range(start, count), TlcRunner.IsAvailable(), Math.Max(1, Environment.ProcessorCount / 3), BruteForceOracle.Enabled);

        var report = Report(results);
        if (Environment.GetEnvironmentVariable("AORG_FUZZ_REPORT") is { Length: > 0 } path)
        {
            File.WriteAllText(Path.GetFullPath(path), report);
            var specs = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "fuzz-specs");
            Directory.CreateDirectory(specs);
            foreach (var r in results.Where(r => r.Outcome != FuzzOutcome.Agree || r.Detail.Length > 0))
                File.WriteAllText(Path.Combine(specs, $"seed-{r.Seed}.aorg"), SpecFuzzer.Generate(r.Seed).Source);
        }
        Assert.True(results.All(r => r.Outcome != FuzzOutcome.Disagree), report);
    }

    private static TlcRunResult Tlc(OrgSpec spec)
    {
        var dir = Path.Combine(WorkDir(), $"tlc-{Guid.NewGuid():N}");
        try { return TlcRunner.VerifyOrgSpec(spec, spec.Verifications[0], dir, workers: 1); }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void Bfs_ReportsTheShortestCounterexample_EvenWhenAFailingTransitionIsExpandedFirst()
    {
        // Handling one Go violates the invariant after 2 steps; two queued Gos overflow the mailbox after 3. The BFS
        // used to check invariants only when dequeuing a state, so the overflow out of a depth-2 state won.
        const string src = """
            org ShortestFirst version "1.0" {
              msg Go(id: Id, n: Int)
              msg Out(id: Id)
              actor A keyed_by(id: Id) {
                state { c: Int = 0 }
                on m: Go from Env {
                  emit Out(m.id) -> B
                  emit Out(m.id) -> B
                  c = c + 1
                }
              }
              actor B keyed_by(id: Id) {
                state { s: Int = 0 }
                on o: Out from A { s = s + 1 }
              }
              verify V {
                bounds { Id: {"K1"} n: {1, 2} MaxMailboxes: {2} MaxWorldInputsPerKey: {2} MaxAgentSteps: {1} }
                world_emit Env : Go -> A
                invariant NeverHandled: always forall a in A: a.c == 0
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bfs = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.Equal("SafetyInvariant", bfs.FailureKind);
        Assert.Equal("NeverHandled", bfs.ViolatedProperty);
        Assert.Equal(2, bfs.CounterexampleTrace!.Count);

        if (!TlcRunner.IsAvailable()) return;
        var tlc = EngineVerdict.FromTlc(Tlc(spec), null);
        Assert.Equal(new EngineVerdict(false, "SafetyInvariant", "NeverHandled", 2), tlc);
    }

    [Theory]
    [InlineData("priority: Int, id: Id", "3", 1, "", "voluntary")]
    [InlineData("priority: Int, id: Id", "3", 0, "", "max_agent_steps")]
    [InlineData("priority: Int, id: Id", "3", 1, "budget Cap { max_tokens_per_correlation: 1 on_exceeded: escalate(R) }", "budget:Cap")]
    [InlineData("priority: Str", "\"K1\"", 1, "", null)]
    public void AgentEscalation_UsesTheDeclaredInboundId(string fields, string priority, int maxAgentSteps, string budget, string? reason)
    {
        var src = $$"""
            org AgentEscKey version "1.0" {
              msg Job({{fields}})
              msg Done(id: Id)
              role R { sla: 1h on_timeout -> expire }
              {{budget}}
              agent G {
                harness { model: tier("m"), max_turns: 2 }
                memory_groups: []
                tools: []
                decisions: []
                receives: [Job]
                emits: [Done -> A]
                escalates_to: R
                directive: "work"
              }
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on d: Done from G { done = true }
              }
              verify V {
                bounds { Id: {"K1"} priority: { {{priority}} } MaxMailboxes: {2} MaxAgentSteps: { {{maxAgentSteps}} } MaxWorldInputsPerKey: {1} }
                world_emit Feed : Job -> G
                invariant NeverEscalated: always forall a in A: !a.escalated
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bfs = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.Equal(reason is null, bfs.Passed);
        if (reason is not null)
        {
            Assert.Equal("NeverEscalated", bfs.ViolatedProperty);
            Assert.Contains(bfs.CounterexampleTrace!, s => s.Event is AgentEscalateEvent e && e.Reason == reason);
        }

        if (!TlcRunner.IsAvailable()) return;
        var tlc = Tlc(spec);
        Assert.True(tlc.Passed == (reason is null), tlc.RawOutput);
        if (reason is not null)
            Assert.Contains("Inv_NeverEscalated", tlc.ViolatedProperty);
    }

    [Fact]
    public void Tlc_ReportsAReachableSafetyViolationBeforeATemporalOne_LikeTheBfsChecker()
    {
        // Generated by SpecFuzzer (seed 1329). `Live` fails from the start (nothing ever sets A1.f), while the mailbox
        // only overflows after 7 steps; without `-lncheck final` TLC's periodic liveness check reported `Live` first.
        const string src = """
            org Fuzz1329 version "1.0" {
              msg M0(id: Id)
              msg M1(id: Id, n: Int, b: Bool)
              role R { sla: 1h on_timeout -> expire }
              agent G {
                harness { model: tier("m"), max_turns: 3 }
                memory_groups: []
                tools: []
                decisions: []
                receives: [M0]
                emits: [M1 -> A2]
                escalates_to: R
                directive: "fuzz"
              }
              actor A0 keyed_by(id: Id) {
                state { c: Int = 0 f: Bool = false g: Bool = false tags: Set<Str> = {} }
                on m: M1 from Env {
                  require !m.b
                  g = !f
                  if m.n > 0 { if !f { tags += "a" c = m.n } emit M0(m.id) -> G } else { g = m.b }
                }
              }
              actor A1 keyed_by(id: Id) {
                state { c: Int = 0 f: Bool = false g: Bool = false tags: Set<Str> = {} }
              }
              actor A2 keyed_by(id: Id) {
                state { c: Int = 0 f: Bool = false g: Bool = false }
                on m: M1 from G {
                  stash_until !f
                  require m.b
                  if m.n <= 1 { if !f { g = m.b c = m.n } else { f = c > 0 } g = m.b }
                  schedule_timer t after 10s
                }
                on timer t {
                  emit M0(id) -> G
                  emit M0(id) -> G
                }
              }
              verify V {
                bounds { Id: {"K1", "K2"} MaxMailboxes: {3} MaxAgentSteps: {1} MaxWorldInputsPerKey: {2} }
                world_emit Env : M1 -> A0
                invariant Inv0: always forall x in A1: x.c <= 2
                temporal Live: eventually forall x in A1: x.f
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bfs = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.Equal("MailboxLimitExceeded", bfs.FailureKind);

        if (!TlcRunner.IsAvailable()) return;
        var tlc = Tlc(spec);
        Assert.Contains("Inv_MailboxLimitExceeded", tlc.ViolatedProperty ?? tlc.RawOutput);
    }

    [Fact]
    public void Tla_FailedRequire_ConsumesTheMessage_LikeTheKernel()
    {
        // Both Go inputs may pick false. A separate declaration must be able to send Finish after
        // a blocked Go frees the only mailbox slot; disabling the handler instead would starve it.
        const string src = """
            org GuardConsumes version "1.0" {
              msg Go(id: Id, ok: Bool)
              msg Finish(id: Id)
              actor A keyed_by(id: Id) {
                state { c: Int = 0 }
                on m: Go from Env {
                  require m.ok
                  c = c + 1
                }
                on f: Finish from Env { c = c + 1 }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {1} MaxWorldInputsPerKey: {2} MaxAgentSteps: {1} }
                world_emit Env : Go -> A
                world_emit Env : Finish -> A
                temporal Handled: eventually forall a in A: a.c >= 1
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bfs = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(bfs.Passed, bfs.ViolatedProperty);

        if (!TlcRunner.IsAvailable()) return;
        var tlc = Tlc(spec);
        Assert.True(tlc.Passed, tlc.RawOutput);
    }
}
