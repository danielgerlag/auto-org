using AutoOrg.Core;
using AutoOrg.Tests.Fuzz;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

/// <summary>
/// Differential fuzzing of the BFS checker (with and without reductions), TLC, the runtime replay, and random concrete
/// executions (false-pass oracle) on generated specs
/// (tests/AutoOrg.Tests/Fuzz), plus regression tests for the divergences it found.
/// Run more seeds with <c>AORG_FUZZ_SEEDS=&lt;count&gt;</c> (optionally <c>AORG_FUZZ_START</c>, and
/// <c>AORG_FUZZ_REPORT=&lt;absolute path&gt;</c> to write a per-seed report plus the specs that didn't agree or needed an explanation):
/// <c>dotnet test tests/AutoOrg.Tests --filter FullyQualifiedName~EngineDifferentialFuzzTests.EnvironmentSeeds</c>.
/// </summary>
public sealed class EngineDifferentialFuzzTests
{
    // 1-30 plus 66 cover every generator feature; the rest once exposed a divergence (see the regression tests). 651 and
    // 2307 don't reproduce on the runtime because of its delivery order and an ACL deny that stops a cascade. 10, 26, 32,
    // 34, 69 and 90 carry domain probes (extern ensures, offsets, judge thresholds, typed bounds, abs, lengths) that the
    // random-execution oracle caught as BFS false passes before ValueDomains handled them.
    private static readonly int[] FixedSeeds = [.. Enumerable.Range(1, 30), 32, 34, 36, 66, 69, 86, 90, 368, 651, 1713, 2284, 2307, 2668];

    private static string WorkDir()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "fuzz-work");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task<List<FuzzCaseResult>> RunSeedsAsync(IEnumerable<int> seeds, bool tlc, int parallelism)
    {
        var work = WorkDir();
        var results = new System.Collections.Concurrent.ConcurrentBag<FuzzCaseResult>();
        await Parallel.ForEachAsync(seeds, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, async (seed, _) =>
        {
            FuzzCaseResult r;
            try
            {
                r = await EngineDifferentialHarness.RunAsync(SpecFuzzer.Generate(seed), tlc, runReplay: true, work);
            }
            catch (Exception ex)
            {
                r = new FuzzCaseResult(seed, FuzzOutcome.Disagree, FuzzFeature.None, $"harness crashed: {ex}");
            }
            results.Add(r);
        });
        return [.. results.OrderBy(r => r.Seed)];
    }

    private static string Report(IReadOnlyList<FuzzCaseResult> results) =>
        string.Join("\n", results.GroupBy(r => r.Outcome).Select(g => $"{g.Key}: {g.Count()}"))
        + "\n\n" + string.Join("\n", results.Select(r => r.ToString()));

    [Fact]
    public void Generator_IsDeterministic_AndProducesSpecsTheAnalyzerAccepts()
    {
        foreach (var seed in FixedSeeds)
        {
            var spec = SpecFuzzer.Generate(seed);
            Assert.Equal(spec.Source, SpecFuzzer.Generate(seed).Source);
            var parsed = AorgParser.Parse(spec.Source);
            Assert.DoesNotContain(StaticAnalyzer.Analyze(parsed), d => d.Severity == "ERROR");
        }
        var covered = FixedSeeds.Aggregate(FuzzFeature.None, (acc, s) => acc | SpecFuzzer.Generate(s).Features);
        foreach (var feature in Enum.GetValues<FuzzFeature>())
            Assert.True(covered.HasFlag(feature), $"fixed seeds never generate {feature}");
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
    public async Task FixedSeeds_AllEnginesAgree()
    {
        var results = await RunSeedsAsync(FixedSeeds, TlcRunner.IsAvailable(), Math.Max(1, Environment.ProcessorCount / 3));
        var report = Report(results);
        Assert.True(results.All(r => r.Outcome == FuzzOutcome.Agree), report);
        Assert.Contains(results, r => r.Replay == "Reproduced");
    }

    [Fact]
    public async Task EnvironmentSeeds()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("AORG_FUZZ_SEEDS"), out var count)) return;
        int start = int.TryParse(Environment.GetEnvironmentVariable("AORG_FUZZ_START"), out var s) ? s : 1;
        var results = await RunSeedsAsync(Enumerable.Range(start, count), TlcRunner.IsAvailable(), Math.Max(1, Environment.ProcessorCount / 3));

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
              role R { sla: 1h on_timeout -> default_reject }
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
              role R { sla: 1h on_timeout -> default_reject }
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
        // A guard-blocked Go(ok=false) is consumed by the kernel, freeing the one mailbox slot for Go(ok=true). TLA+
        // used to disable the step instead, leaving the message pending forever and starving the world input.
        const string src = """
            org GuardConsumes version "1.0" {
              msg Go(id: Id, ok: Bool)
              actor A keyed_by(id: Id) {
                state { c: Int = 0 }
                on m: Go from Env {
                  require m.ok
                  c = c + 1
                }
              }
              verify V {
                bounds { Id: {"K1"} MaxMailboxes: {1} MaxWorldInputsPerKey: {2} MaxAgentSteps: {1} }
                world_emit Env : Go -> A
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
