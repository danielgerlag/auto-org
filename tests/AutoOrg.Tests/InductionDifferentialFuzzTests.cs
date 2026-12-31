using AutoOrg.Core;
using AutoOrg.Tests.Fuzz;
using AutoOrg.Verify.Induction;
using Xunit;
using Xunit.Abstractions;

namespace AutoOrg.Tests;

/// <summary>Runs only when an SMT solver is available (z3/cvc5 on PATH, Python z3-solver, or AORG_SMT_SOLVER).</summary>
public sealed class SmtSolverFactAttribute : FactAttribute
{
    private static readonly Lazy<SmtSolverInfo?> Solver = new(() => SmtSolverLocator.Locate(out _));

    public SmtSolverFactAttribute()
    {
        if (Solver.Value is null)
            Skip = "No SMT solver available (install z3/cvc5, or `pip install z3-solver`, or set AORG_SMT_SOLVER).";
    }

    internal static SmtSolverInfo Info => Solver.Value!;
}

/// <summary>
/// Differential soundness fuzzing of `aorg prove`: random specs are proved, and every PROVED invariant, suggested lemma
/// and guarantee is checked against random concrete executions of the real <see cref="AutoOrg.Core.OrgStepKernel"/>.
/// Any break is a false proof; it is shrunk and printed with its runtime trace.
/// <para>
/// Budget (environment): AORG_FUZZ_SPECS (default 24), AORG_FUZZ_SEED (default 1), AORG_FUZZ_RUNS executions per spec
/// (default 150), AORG_FUZZ_STEPS messages per execution (default 14), AORG_FUZZ_PARALLEL (default: half the processors),
/// AORG_FUZZ_REPORT (optional file for the full report). Large opt-in run: AORG_FUZZ_SPECS=2000.
/// </para>
/// </summary>
/// <summary>Runs alone so its solver processes do not starve timing-sensitive tests.</summary>
[CollectionDefinition(nameof(InductionDifferentialFuzzCollection), DisableParallelization = true)]
public sealed class InductionDifferentialFuzzCollection;

[Collection(nameof(InductionDifferentialFuzzCollection))]
public sealed class InductionDifferentialFuzzTests(ITestOutputHelper output)
{
    private static int Env(string name, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : fallback;

    [SmtSolverFact]
    public void ProvedClaims_NeverBreak_OnTheRuntimeKernel()
    {
        int specs = Env("AORG_FUZZ_SPECS", 24);
        int seed = Env("AORG_FUZZ_SEED", 1);
        int runs = Env("AORG_FUZZ_RUNS", 150);
        int steps = Env("AORG_FUZZ_STEPS", 14);
        int parallel = Env("AORG_FUZZ_PARALLEL", Math.Max(1, Environment.ProcessorCount / 2));
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (stats, failures) = InductionFuzzer.Run(SmtSolverFactAttribute.Info, seed, specs, runs, steps, parallel, log.Enqueue);
        sw.Stop();

        var report = new System.Text.StringBuilder();
        report.AppendLine($"seed={seed} {stats} elapsed={sw.Elapsed.TotalSeconds:F0}s");
        foreach (var l in log) report.AppendLine(l);
        foreach (var f in failures.OrderBy(f => f.Seed)) report.AppendLine(InductionFuzzer.Report(f));
        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("AORG_FUZZ_REPORT") is { Length: > 0 } path)
            File.WriteAllText(path, report.ToString());

        Assert.True(stats.HarnessErrors == 0, "fuzz harness errors:\n" + report);
        Assert.True(stats.ParseErrors == 0, "generator produced unparsable specs:\n" + report);
        Assert.True(stats.ProverErrors == 0, "prover errors:\n" + report);
        Assert.True(stats.ProvedInvariants + stats.ProvedGuarantees > 0, "fuzzing proved nothing, so it checked nothing:\n" + report);
        Assert.True(stats.ProvedEffects > 0, "fuzzing proved no effect contracts, so it checked none:\n" + report);
        Assert.True(failures.Count == 0, $"{failures.Count} false proof(s):\n{report}");
    }

    [SmtSolverFact]
    public void GeneratedEffectTurns_CheckProvedEffectsAndEffectHashOnTheRuntimeKernel()
    {
        int committedCalls = 0;
        int matchingHashCommits = 0;
        int hashCheckEnsuresViolations = 0;
        int provedEffectInvariants = 0;
        int provedEffectOnce = 0;
        int unsupportedApprovals = 0;
        string? hashCheckSource = null;

        for (int seed = 1; seed <= 12; seed++)
        {
            var source = new FuzzGenerator(seed).EffectTurns().Render();
            var spec = AorgParser.Parse(source);
            Assert.DoesNotContain(StaticAnalyzer.Analyze(spec), d => d.Severity == "ERROR");
            Assert.Empty(InductionFuzzFragment.OutsideReasons(spec));
            var report = InductiveInvariantProver.Prove(spec, InductionFuzzer.Options(SmtSolverFactAttribute.Info));
            var claims = InductionFuzzer.Claims(spec, report);
            provedEffectInvariants += claims.Count(c => c.Kind == "effect_invariant");
            provedEffectOnce += claims.Count(c => c.Kind == "effect_once");
            unsupportedApprovals += report.Obligations.Count(o => o.Kind == "effect" && o.Status == InductionStatus.Unsupported && o.Detail.Contains("approved_by"));

            bool usesHashCheck = source.Contains("let eh = extern HashCheck(", StringComparison.Ordinal);
            if (usesHashCheck && hashCheckSource is null
                && claims.Any(c => c.Kind == "invariant" && c.Subject == "Gate.PaidPositive")
                && claims.Any(c => c.Kind == "effect_invariant" && c.Subject == "V.MatchesState"))
            {
                hashCheckSource = source;
            }

            var executor = new FuzzExecutor(spec, claims);
            for (int run = 1; run <= 30; run++)
            {
                var failure = executor.Run(
                    seed * 1000 + run,
                    16,
                    onCommit: (env, c) =>
                    {
                        var calls = c.Outbox.OfType<InvokeIrreversibleToolOutbox>().ToList();
                        committedCalls += calls.Count;
                        if (usesHashCheck && env.Target == "Gate" && calls.Count > 0
                            && c.NewState.Fields.GetValueOrDefault("total") is int total && total > 0
                            && c.NewState.Fields.GetValueOrDefault("digest") is string digest
                            && env.Payload.GetValueOrDefault("id") is string key
                            && digest == EffectContracts.Hash(["Bank.pay", key, total]))
                        {
                            matchingHashCommits++;
                        }
                    },
                    onOutcome: (_, outcome) =>
                    {
                        if (outcome is ContractViolation { Code: "ENSURES_VIOLATION" } cv
                            && cv.Detail.Contains("HashCheck", StringComparison.Ordinal))
                        {
                            hashCheckEnsuresViolations++;
                        }
                    });
                Assert.Null(failure);
            }
        }

        Assert.True(provedEffectInvariants > 0, "expected proved effect invariants");
        Assert.True(provedEffectOnce > 0, "expected proved at_most_once effect contracts");
        Assert.True(unsupportedApprovals > 0, "expected mixed approved_by obligations to remain unsupported");
        Assert.True(committedCalls > 0, "expected committed irreversible tool calls to be exercised on the runtime kernel");
        Assert.True(matchingHashCommits > 0, "expected matching effect_hash extern responses to commit");
        Assert.True(hashCheckEnsuresViolations > 0, "expected non-matching extern responses to trigger HashCheck ENSURES_VIOLATION rollback");

        // Confirm the proved claims genuinely rely on HashCheck's effect_hash postcondition:
        // weakening HashCheck's ensures must stop PaidPositive and MatchesState from being proved.
        Assert.NotNull(hashCheckSource);
        var weakenedSource = System.Text.RegularExpressions.Regex.Replace(
            hashCheckSource!,
            @"extern HashCheck\(k: Id, amt: Int\)[^\n]+",
            "extern HashCheck(k: Id, amt: Int) -> Hash ensures non_empty(result) || result == \"\"");
        Assert.NotEqual(hashCheckSource, weakenedSource);
        var weakenedReport = InductiveInvariantProver.Prove(AorgParser.Parse(weakenedSource), InductionFuzzer.Options(SmtSolverFactAttribute.Info));
        Assert.DoesNotContain(weakenedReport.Obligations, o => o.Subject == "Gate.PaidPositive" && o.Status == InductionStatus.Proved);
        Assert.DoesNotContain(weakenedReport.Obligations, o => o.Subject == "V.MatchesState" && o.Status == InductionStatus.Proved);

        // Oracle self-check: a false effect_invariant claim and a false at_most_once claim must be caught by FuzzExecutor.
        var badSpec = AorgParser.Parse("""
            org BadEffects version "1.0.0"
              msg Pay(id: Id, amount: Int)
              irreversible tool Bank { pay(id: Id, amount: Int) -> Str }
              actor Gate[id: Id] {
                state { total: Int = 0 }
                on p: Pay from Ext {
                  total = p.amount
                  call Bank.pay(id, p.amount)
                }
              }
              verify V {
                effect Bank.pay from Gate {
                  invariant Positive: amount > 0
                  at_most_once Once by id
                }
              }
            """);
        var falseInv = new FuzzClaim("effect_invariant", "V.Positive", "Gate", "Bank.pay", "", AorgParser.ParseExpression("amount > 0"));
        var invBreak = Enumerable.Range(1, 32).Select(s => new FuzzExecutor(badSpec, [falseInv]).Run(s, 6)).FirstOrDefault(b => b is not null);
        Assert.NotNull(invBreak);
        var falseOnce = new FuzzClaim("effect_once", "V.Once", "Gate", "Bank.pay", "", null, "id");
        var onceBreak = Enumerable.Range(1, 32).Select(s => new FuzzExecutor(badSpec, [falseOnce]).Run(s, 10)).FirstOrDefault(b => b is not null);
        Assert.NotNull(onceBreak);
    }

    [SmtSolverFact]
    public void GeneratedRoleTurns_CheckProvedClaimsOnBothOutboxBranches()
    {
        foreach (var (size, empty) in new[] { ("size", "is_empty"), ("len", "non_empty"), ("count", "not_empty") })
        {
            var generated = new FuzzGenerator(42).RoleTurns(size, empty);
            FInvariant[] probes =
            [
                new("V", "ZeroWidth", "A", "a", "a.width == 0"),
                new("V", "NoRoles", "A", "a", "a.nr == 0"),
                new("V", "NoTags", "A", "a", "a.nt == 0"),
                new("V", "AlwaysBoss", "A", "a", "a.seen implies Boss in a.roles"),
                new("V", "AlwaysLead", "A", "a", "a.seen implies Lead in a.roles")
            ];
            var spec = AorgParser.Parse((generated with { Invariants = [.. generated.Invariants, .. probes] }).Render());
            Assert.Empty(InductionFuzzFragment.OutsideReasons(spec));
            Assert.DoesNotContain(StaticAnalyzer.Analyze(spec), d => d.Severity == "ERROR");
            var report = InductiveInvariantProver.Prove(spec, InductionFuzzer.Options(SmtSolverFactAttribute.Info));
            var claims = InductionFuzzer.Claims(spec, report);
            Assert.True(claims.Where(c => c.Kind == "invariant").Select(c => c.Subject).ToHashSet().SetEquals(["A.Members", "A.Sizes"]),
                string.Join("\n", report.Obligations.Select(o => $"{o.Subject}: {o.Status} {o.Detail}")));
            var executor = new FuzzExecutor(spec, claims);
            var roles = new HashSet<string>();
            var tags = new HashSet<string>();
            int escalations = 0, curations = 0;
            var failure = executor.Run(42, 100, (env, c) =>
            {
                var fields = c.NewState.Fields;
                var text = Assert.IsType<string>(env.Payload["hash"]);
                Assert.Equal(text, fields["s"]);
                Assert.Equal(2, c.Outbox.Count);
                Assert.Equal(new AppendMemoryOutbox("LogEntries", env.Sender), c.Outbox[0]);
                roles.Add(env.Sender);
                tags.Add(text);
                Assert.True(roles.SetEquals(Assert.IsType<HashSet<string>>(fields["roles"])));
                Assert.True(tags.SetEquals(Assert.IsType<HashSet<string>>(fields["tags"])));
                Assert.Equal(text.Length, fields["width"]);
                Assert.Equal(roles.Count, fields["nr"]);
                Assert.Equal(tags.Count, fields["nt"]);
                if (text.Length == 0)
                {
                    Assert.Equal(new EscalateOutbox("Lead", "blank"), c.Outbox[1]);
                    escalations++;
                }
                else
                {
                    Assert.Equal(new CurateMemoryOutbox("Notes", text), c.Outbox[1]);
                    curations++;
                }
            });
            Assert.Null(failure);
            Assert.True(roles.SetEquals(["Boss", "Lead"]));
            Assert.True(escalations > 0 && curations > tags.Count);

            // Each probe holds initially but must break on a commit, including either role arriving first. Nothing in
            // this family assigns the task, so the runtime would reject the responses: the trace is only local.
            foreach (var probe in probes)
            {
                var result = Assert.Single(report.Obligations, o => o.Subject == $"A.{probe.Name}");
                Assert.True(result.Status == InductionStatus.LocallyReachable && result.Trace is { Count: > 0 },
                    $"{result.Subject}: {result.Status} {result.Detail}");
                var falseClaim = new FuzzClaim("invariant", probe.Name, "A", null, "a", AorgParser.ParseExpression(probe.Expr));
                var probeExecutor = new FuzzExecutor(spec, [falseClaim]);
                var failureProbe = Enumerable.Range(1, 32).Select(seed => probeExecutor.Run(seed, 1)).FirstOrDefault(b => b is not null);
                Assert.NotNull(failureProbe);
                Assert.Contains(failureProbe.Trace, t => t.Contains("COMMITTED", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public void FuzzGeneratedSpecs_LieInsideTheCertifiedFuzzFragment()
    {
        for (int seed = 1; seed <= 300; seed++)
        {
            var spec = AorgParser.Parse(new FuzzGenerator(seed).Generate().Render());
            Assert.True(InductionFuzzFragment.OutsideReasons(spec).Count == 0,
                $"seed {seed}: {string.Join("; ", InductionFuzzFragment.OutsideReasons(spec))}");
        }
    }
}
