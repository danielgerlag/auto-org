using System.Text.Json;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Tests;

[CollectionDefinition(nameof(DiscoveryEnvironment), DisableParallelization = true)]
public sealed class DiscoveryEnvironment;

[Collection(nameof(DiscoveryEnvironment))]
public sealed class InvariantDiscoveryTests
{
    private static string Mixed => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "tests", "fixtures", "bundles", "mixed-effects-progress.aorg"));

    private static string Countdown => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "examples", "RankedCountdown", "countdown.aorg"));

    [SmtSolverFact]
    public void RankingIsConditionalAndIndependentOfDiscoveredConjectures()
    {
        var original = InvariantDiscovery.Discover(AorgParser.Parse(Countdown));
        var monitor = Assert.Single(Assert.Single(original.Scenarios).Monitors);
        Assert.Equal(ProofScopes.Bounded, monitor.Scope);
        Assert.Equal(2, monitor.TriggerCount);
        var rank = Assert.Single(original.Rankings);
        Assert.Equal("Jobs.Drains", rank.Subject);
        Assert.Equal(DiscoveryEvidence.Conditional, rank.Evidence);
        Assert.Equal(new ResponseRanking("remaining", "Tick"), rank.Ranking);
        Assert.False(rank.FuzzValidated);

        // The sample is nonnegative in the finite world but not for arbitrary payloads.
        var noisy = Countdown.Replace("remaining: Int = 0", "remaining: Int = 0 sample: Int = 0")
            .Replace("if remaining == 0", "sample = s.count if remaining == 0");
        var report = InvariantDiscovery.Discover(AorgParser.Parse(noisy));
        Assert.Contains(report.Diagnostics, d => d.Contains("refuted"));
        Assert.Equal(rank, Assert.Single(report.Rankings));
        var broken = InvariantDiscovery.Discover(AorgParser.Parse(Countdown.Replace("remaining - 1", "remaining")));
        Assert.Null(Assert.Single(broken.Rankings).Evidence);
    }

    [SmtSolverFact]
    public void DiscoveredDeclarationsRemainUsableAlongsideNamedMonitors()
    {
        static OrgSpec AddSuggestions(string source, DiscoveryReport report)
        {
            var declarations = string.Join("\n", report.Invariants.Select(i => i.Declaration));
            return AorgParser.Parse(source.Insert(source.LastIndexOf('}'), declarations + "\n"));
        }

        var report = InvariantDiscovery.Discover(AorgParser.Parse(Mixed));
        Assert.Contains(report.Invariants, i => i.Declaration.EndsWith("!x.paid implies x.total == 0") &&
            i.Witnesses == 3 && i.Evidence == DiscoveryEvidence.Proved);
        var assertions = AddSuggestions(Mixed, report).Verifications.Single().Invariants;
        var source = Mixed.Replace("temporal Resolves:", $"temporal {assertions[0].Name}:")
            .Replace("temporal Order:", $"temporal {assertions[1].Name}:");
        var result = InvariantDiscovery.Discover(AorgParser.Parse(source));
        Assert.NotEmpty(result.Invariants);
        Assert.Empty(ProofReferenceBinder.Analyze(AddSuggestions(source, result)));
    }

    private const string Meter = """
        org Measures version "1.0.0"
          msg Sample(id: Id, level: Int)
          msg Override(id: Id)
          actor Meter[id: Id] {
            state { last: Int = 0 copy: Int = 0 ready: Bool = false idle: Bool = false }
            on s: Sample from Station {
              require s.level > 0 && s.level <= 7
              last = s.level
              copy = s.level
              ready = true
            }
          }
          verify V {
            bounds { Id: {"K"} level: {1, 6} max_world_inputs_per_key: 1 }
            input Station: Sample -> Meter
          }
        """;

    [SmtSolverFact]
    public void MinesRelationsGuardsAndThresholds_AndPrintedDeclarationsProve()
    {
        var spec = AorgParser.Parse(Meter);
        var report = InvariantDiscovery.Discover(spec);
        Assert.True(report.SolverQueries > 0);
        Assert.Empty(spec.Verifications.Single().Invariants);
        Assert.DoesNotContain(report.Invariants, i => i.Declaration.Contains("idle"));
        var proved = report.Invariants.Where(i => i.Evidence == DiscoveryEvidence.Proved).ToList();
        Assert.Contains(proved, i => i.Declaration.EndsWith("x.last == x.copy"));
        Assert.Contains(proved, i => i.Declaration.EndsWith("x.ready implies x.last > 0"));
        Assert.Contains(proved, i => i.Declaration.EndsWith("x.last <= 7"));
        Assert.All(proved, i => Assert.True(i.Witnesses > 0));

        var edited = AorgParser.Parse(Meter.Insert(Meter.LastIndexOf('}'),
            string.Join("\n", proved.Select(i => i.Declaration)) + "\n"));
        Assert.True(OrgModelChecker.Verify(edited, edited.Verifications.Single()).Passed);
        Assert.True(InductiveInvariantProver.Prove(edited).Passed);
    }

    [SmtSolverFact]
    public void SymbolicRefutationDropsAConjectureEvenWhenTheScenarioNeverSendsThatMessage()
    {
        var spec = AorgParser.Parse(Meter.Replace("on s:", "on o: Override from Admin { last = -1 }\n    on s:"));
        var report = InvariantDiscovery.Discover(spec);
        Assert.True(report.Scenarios.Single().Complete);
        Assert.Contains(report.Diagnostics, d => d.Contains("refuted"));
        Assert.DoesNotContain(report.Invariants, i => i.Declaration.EndsWith("x.last == x.copy"));
        Assert.Contains(report.Invariants, i => i.Declaration.EndsWith("x.copy >= 0") && i.Evidence == DiscoveryEvidence.Proved);
    }

    [SmtSolverFact]
    public void AnUndischargedImportIsConditional_NotProved()
    {
        var report = InvariantDiscovery.Discover(AorgParser.Parse("""
            org Queue version "1.0.0"
              msg Start(id: Id)
              msg Task(id: Id, units: Int)
              actor Sender[id: Id] {
                state { sent: Bool = false }
                on s: Start from User { sent = true emit Task(id, 2) -> Worker }
              }
              actor Worker[id: Id] {
                state { units: Int = 0 busy: Bool = false }
                on t: Task from Sender { units = t.units busy = true }
              }
              domain Front { actors: [Sender] exports: [Task] guarantee Valid: forall m in Task: m.units >= 0 }
              domain Back { actors: [Worker] imports: [Task] assume Positive: forall m in Task: m.units > 0 }
              verify V { bounds { Id: {"K"} } input User: Start -> Sender }
            """));
        var item = Assert.Single(report.Invariants, i => i.Declaration.EndsWith("x.busy implies x.units > 0"));
        Assert.Equal(DiscoveryEvidence.Conditional, item.Evidence);
        Assert.Contains("Back.Positive", item.Detail);
    }

    [Fact]
    public async Task MissingSolverAndIncompleteExplorationAreExplicitInReadOnlyJson()
    {
        var previous = Environment.GetEnvironmentVariable(SmtSolverLocator.EnvVar);
        var path = Path.GetTempFileName();
        try
        {
            Environment.SetEnvironmentVariable(SmtSolverLocator.EnvVar, "none");
            File.WriteAllText(path, Meter);
            var output = new StringWriter();
            var errors = new StringWriter();
            Assert.Equal(0, await AorgCliRunner.RunAsync(["discover", path, "--json"], output, errors));
            Assert.Equal(Meter, File.ReadAllText(path));
            using var json = JsonDocument.Parse(output.ToString());
            var root = json.RootElement;
            Assert.Equal("unavailable", root.GetProperty("Solver").GetString());
            Assert.Contains("AORG_SMT_SOLVER", root.GetProperty("Diagnostics").ToString());
            var items = root.GetProperty("Invariants").EnumerateArray().ToList();
            Assert.NotEmpty(items);
            Assert.All(items, i => Assert.Equal("Bounded", i.GetProperty("Evidence").GetString()));
            Assert.DoesNotContain(items, i => i.GetProperty("Declaration").GetString()!.EndsWith(": x.last == 0"));

            var truncated = InvariantDiscovery.Discover(AorgParser.Parse(Meter +
                "\nverify Partial { bounds { max_states: 1 } }"));
            Assert.False(truncated.Scenarios.Last().Complete);
            Assert.NotEmpty(truncated.Invariants);
            Assert.All(truncated.Invariants, i => Assert.Equal(DiscoveryEvidence.Suggested, i.Evidence));
            Assert.Empty(InvariantDiscovery.Discover(AorgParser.Parse(Meter), maxStates: 1).Invariants);
            Assert.Equal(1, await AorgCliRunner.RunAsync(["discover", path, "--max-states", "0"], output, errors));
        }
        finally
        {
            Environment.SetEnvironmentVariable(SmtSolverLocator.EnvVar, previous);
            File.Delete(path);
        }
    }

    [Fact]
    public void MixedCoverageSeparatesActorWitnessesFromFiniteMonitorsAndCommittedCalls()
    {
        var previous = Environment.GetEnvironmentVariable(SmtSolverLocator.EnvVar);
        try
        {
            Environment.SetEnvironmentVariable(SmtSolverLocator.EnvVar, "none");
            var mixed = AorgParser.Parse(Mixed);
            var full = InvariantDiscovery.Discover(mixed);
            var scenario = Assert.Single(full.Scenarios);
            Assert.Equal(2, scenario.EffectTriggers!["Matches"]);
            Assert.Equal(2, scenario.EffectTriggers["Once"]);
            Assert.Equal(1, Assert.Single(scenario.Monitors, m => m.Kind == "response").TriggerCount);
            Assert.Equal(2, Assert.Single(scenario.Monitors, m => m.Kind == "precedence").TriggerCount);
            Assert.All(scenario.Monitors, m => Assert.Equal(ProofScopes.Bounded, m.Scope));
            Assert.Contains(full.Invariants, i => i.Declaration.EndsWith("x.paid implies x.total > 0")
                && i.Witnesses == 2 && i.Evidence == DiscoveryEvidence.Bounded);
            var partial = InvariantDiscovery.Discover(mixed, maxStates: scenario.States - 1);
            Assert.NotEmpty(partial.Invariants);
            Assert.All(partial.Invariants, i => Assert.Equal(DiscoveryEvidence.Suggested, i.Evidence));
            var stopped = Assert.Single(partial.Scenarios);
            Assert.Null(stopped.EffectTriggers);
            Assert.All(stopped.Monitors, m =>
            {
                Assert.Null(m.TriggerCount);
                Assert.Equal(ProofPropertyResults.Skipped, m.Result);
            });

            var countdown = InvariantDiscovery.Discover(AorgParser.Parse(Countdown));
            var rank = Assert.Single(countdown.Rankings);
            Assert.Equal(InductionStatus.Unavailable, rank.Induction);
            Assert.Null(rank.Evidence);
            Assert.Equal(ProofPropertyResults.Proved, Assert.Single(Assert.Single(countdown.Scenarios).Monitors).Result);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SmtSolverLocator.EnvVar, previous);
        }
    }

    [Fact]
    public void DiscoveryUsesTheOriginalDomainsAndRuntimeBooleanSemantics()
    {
        var spec = AorgParser.Parse("""
            org Samples version "1.0.0"
              msg Input(id: Id, n: Float, flag: Bool)
              actor Sensor[id: Id] {
                state { value: Float = 0.0 ready: Bool = false ok: Bool = false }
                on s: Input from World {
                  require s.n >= 0.0 && s.n <= 2.0
                  value = abs(s.n + s.n - 2.0) - 0.25
                  if s.flag { ready = true ok = true } else { ready = 1 ok = false }
                }
              }
              verify V {
                bounds { Id: {"K"} max_world_inputs_per_key: 1 }
                input World: Input -> Sensor
              }
            """);
        var baseline = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.True(baseline.Passed);
        var report = InvariantDiscovery.Discover(spec);
        var scenario = Assert.Single(report.Scenarios);
        Assert.True(scenario.Complete);
        Assert.Equal(baseline.DerivedDomains, scenario.Domains);
        Assert.NotEmpty(report.Invariants);
        Assert.DoesNotContain(report.Invariants, i => i.Declaration.EndsWith(": x.value >= 0")
            || i.Declaration.EndsWith(": x.ready implies x.ok"));
    }

    [Theory]
    [InlineData("false", true)]
    [InlineData("true", false)]
    public void ImplicationSkipsInvalidConsequentOnlyBehindFalseGuard(string ready, bool expected)
    {
        var spec = AorgParser.Parse($$"""
            org Reading
              msg Sample(id: Id, valid: Bool, level: Int)
              actor Meter[id: Id] {
                state { ready: Bool = false last: Int = 0 }
                on s: Sample from Station {
                  if s.valid { require s.level > 0 ready = true last = s.level }
                  else { ready = {{ready}} last = "missing" }
                }
              }
              verify V {
                bounds { Id: {"K"} valid: {true, false} level: {2} auto_domains: false max_world_inputs_per_key: 1 }
                input Station: Sample -> Meter
              }
            """);
        var report = InvariantDiscovery.Discover(spec);
        Assert.True(Assert.Single(report.Scenarios).Complete);
        var matches = report.Invariants.Where(i => i.Declaration.EndsWith("x.ready implies x.last > 0")).ToList();
        if (expected) Assert.Equal(1, Assert.Single(matches).Witnesses);
        else Assert.Empty(matches);
    }

    private const string Dispatch = """
            org Dispatch version "1.0.0"
              msg Send(id: Id, size: Int)
              task ApproveRoute(id: Id) { prompt "Approve?" response { approved: Bool } authorizes when approved }
              role Reviewer sla 4h timeout expire
              role Other sla 4h timeout expire
              irreversible tool Courier {
                route(id: Id, size: Int) -> Str
                cancel(id: Id) -> Str
              }
              actor Desk[id: Id] {
                state { size: Int = 0 }
                on s: Send from User {
                  size = s.size
                  assign ApproveRoute(id) -> {Reviewer} for Courier.route(id, size)
                  if size > 0 { call Courier.route(id, size) }
                }
              }
              verify V {
                effect Courier.route from Desk { invariant Consent: size > 5 implies approved_by(Reviewer) }
              }
            """;

    [Theory]
    [InlineData("size <= 5 || approved_by(Reviewer)", "", true)]
    [InlineData("size <= 5 || approved_by(Reviewer)", "Reviewer", false)]
    [InlineData("approved_by(Reviewer) || size <= 5", "Other", true)]
    [InlineData("approved_by(Reviewer) || approved_by(Other)", "", true)]
    [InlineData("approved_by(Reviewer) || approved_by(Other)", "Other", false)]
    [InlineData("size > 5 implies (approved_by(Reviewer) || approved_by(Other))", "Reviewer", false)]
    [InlineData("(size > 5 && approved_by(Reviewer)) || approved_by(Other)", "Reviewer", true)]
    [InlineData("!approved_by(Reviewer)", "", true)]
    public void DisjunctiveApprovalsMatchAlternativesWithoutDroppingUnboundRequirements(
        string predicate, string requestedRole, bool expectGap)
    {
        const string request = "assign ApproveRoute(id) -> {Reviewer} for Courier.route(id, size)";
        var source = Dispatch.Replace("size > 5 implies approved_by(Reviewer)", predicate)
            .Replace(request, requestedRole == "" ? "" : request.Replace("Reviewer", requestedRole));
        var gaps = InvariantDiscovery.Discover(AorgParser.Parse(source)).EffectGaps;
        Assert.Equal(expectGap, gaps.Any(g => g.Operation == "Courier.route" && g.Kind == "ApprovalBinding"));
    }

    [Fact]
    public void ChecksEffectCoveragePerOperation_AndRecognizesArgumentBoundApproval()
    {
        var source = Dispatch;
        var report = InvariantDiscovery.Discover(AorgParser.Parse(source));
        Assert.Equal("Courier.cancel", Assert.Single(report.EffectGaps).Operation);
        var twoSites = source.Replace("call Courier.route(id, size) }",
            "call Courier.route(id, size) } else { call Courier.route(id, size + 10) }");
        Assert.Contains(InvariantDiscovery.Discover(AorgParser.Parse(twoSites)).EffectGaps,
            gap => gap.Operation == "Courier.route" && gap.Kind == "ApprovalBinding");
        var bothBound = twoSites.Replace("if size > 0",
            "assign ApproveRoute(id) -> {Reviewer} for Courier.route(id, size + 10)\n if size > 0");
        Assert.Equal("Courier.cancel", Assert.Single(InvariantDiscovery.Discover(AorgParser.Parse(bothBound)).EffectGaps).Operation);
        var missingRole = bothBound.Replace("approved_by(Reviewer)",
            "approved_by(Reviewer) && approved_by(Other)");
        Assert.Contains(InvariantDiscovery.Discover(AorgParser.Parse(missingRole)).EffectGaps,
            gap => gap.Operation == "Courier.route" && gap.Kind == "ApprovalBinding");
        foreach (var mismatch in new[] { source.Replace("{Reviewer}", "{Other}"),
                     source.Replace("for Courier.route(id, size)", "for Courier.route(id, 0)") })
            Assert.Contains(InvariantDiscovery.Discover(AorgParser.Parse(mismatch)).EffectGaps,
                gap => gap.Operation == "Courier.route" && gap.Kind == "ApprovalBinding");
        var weak = InvariantDiscovery.Discover(AorgParser.Parse(source.Replace("for Courier.route(id, size)", "on_hash id")
            .Replace("approved_by(Reviewer)", "state.size > 0")));
        var gap = Assert.Single(weak.EffectGaps, g => g.Operation == "Courier.route");
        Assert.Equal("ApprovalBinding", gap.Kind);
        Assert.Contains("for Courier.route(id, size)", gap.Advice);
        Assert.Contains("approved_by(role)", gap.Advice);
        Assert.Empty(weak.Invariants);
    }

    [SmtSolverFact]
    public void AutomaticCallsOutsideTheApprovalGuardDoNotNeedARequest()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "examples", "SimpleSupportDesk", "desk.aorg");
        var report = InvariantDiscovery.Discover(AorgParser.ParseFile(path), maxStates: 1);
        Assert.Empty(report.EffectGaps);
    }

    [Fact]
    public void DropsStrictlySubsumedNumericBounds_RespectingGuardsAndEvidence()
    {
        static (NamedAssertion Assertion, DiscoveredInvariant Finding) Item(
            string name, string actor, string exprText, DiscoveryEvidence evidence)
        {
            var expr = AorgParser.ParseExpression(exprText);
            var assertion = new NamedAssertion(name, "x", actor, expr);
            var decl = $"invariant {name}: forall x in {actor}: {exprText}";
            var status = evidence switch
            {
                DiscoveryEvidence.Proved => InductionStatus.Proved,
                DiscoveryEvidence.Conditional => InductionStatus.Undischarged,
                _ => InductionStatus.Unavailable
            };
            return (assertion, new DiscoveredInvariant(actor, decl, evidence, 1, status, "", null));
        }

        var intFields = new HashSet<(string Actor, string Field)> { ("A", "total"), ("A", "n"), ("B", "n") };

        // 1. Equality on declared Int fields with exact integer constants subsumes weaker upper and lower bounds.
        var eqKept = InvariantDiscovery.DropSubsumedNumericBounds([
            Item("Eq", "A", "!x.paid implies x.total == 0", DiscoveryEvidence.Proved),
            Item("Le0", "A", "!x.paid implies x.total <= 0", DiscoveryEvidence.Proved),
            Item("Ge0", "A", "!x.paid implies x.total >= 0", DiscoveryEvidence.Proved),
            Item("Le100", "A", "!x.paid implies x.total <= 100", DiscoveryEvidence.Proved),
            Item("Lt100", "A", "!x.paid implies x.total < 100", DiscoveryEvidence.Proved),
            Item("GeNeg", "A", "!x.paid implies x.total >= -5", DiscoveryEvidence.Bounded),
            Item("GtNeg", "A", "!x.paid implies x.total > -5", DiscoveryEvidence.Suggested),
        ], intFields);
        Assert.Equal(["Eq"], eqKept.Select(f => f.Declaration.Split(':')[0].Split(' ')[1]).ToArray());

        // 2. Strict vs non-strict upper and lower bounds (exact IEEE-754 order; applies to Float and Int alike).
        var rangeKept = InvariantDiscovery.DropSubsumedNumericBounds([
            Item("Lt10", "A", "x.n < 10", DiscoveryEvidence.Bounded),
            Item("Le10", "A", "x.n <= 10", DiscoveryEvidence.Bounded),
            Item("Lt50", "A", "x.n < 50", DiscoveryEvidence.Bounded),
            Item("Le50", "A", "x.n <= 50", DiscoveryEvidence.Bounded),
            Item("Gt2", "A", "x.n > 2", DiscoveryEvidence.Bounded),
            Item("Ge2", "A", "x.n >= 2", DiscoveryEvidence.Bounded),
            Item("Gt0", "A", "x.n > 0", DiscoveryEvidence.Bounded),
            Item("Ge0", "A", "x.n >= 0", DiscoveryEvidence.Bounded),
        ]);
        Assert.Equal(["Lt10", "Gt2"], rangeKept.Select(f => f.Declaration.Split(':')[0].Split(' ')[1]).ToArray());

        // 3. `<= c` subsumes `< c2` and `<= c2` for c2 > c, but NOT `< c` (and symmetrically for `>=`).
        var boundaryKept = InvariantDiscovery.DropSubsumedNumericBounds([
            Item("Le10", "A", "x.n <= 10", DiscoveryEvidence.Proved),
            Item("Lt20", "A", "x.n < 20", DiscoveryEvidence.Proved),
            Item("Le20", "A", "x.n <= 20", DiscoveryEvidence.Proved),
            Item("Ge5", "A", "x.n >= 5", DiscoveryEvidence.Proved),
            Item("Gt0", "A", "x.n > 0", DiscoveryEvidence.Proved),
            Item("Ge0", "A", "x.n >= 0", DiscoveryEvidence.Proved),
        ]);
        Assert.Equal(["Le10", "Ge5"], boundaryKept.Select(f => f.Declaration.Split(':')[0].Split(' ')[1]).ToArray());

        // 4. Never subsume across different guards, different actors, or weaker evidence.
        var preserved = InvariantDiscovery.DropSubsumedNumericBounds([
            Item("StrongBounded", "A", "x.n == 0", DiscoveryEvidence.Bounded),
            Item("WeakProved", "A", "x.n <= 10", DiscoveryEvidence.Proved),
            Item("GuardA", "A", "x.a implies x.n == 0", DiscoveryEvidence.Proved),
            Item("GuardB", "A", "x.b implies x.n <= 0", DiscoveryEvidence.Proved),
            Item("OtherActor", "B", "x.a implies x.n <= 0", DiscoveryEvidence.Proved),
            Item("ConditionalWeaker", "A", "x.c implies x.n <= 50", DiscoveryEvidence.Conditional),
            Item("SuggestedStronger", "A", "x.c implies x.n < 10", DiscoveryEvidence.Suggested),
        ], intFields);
        Assert.Equal(7, preserved.Count);

        // 5. Float / non-Int fields: `==` uses a 1e-9 tolerance, so `x.f == 0` must NOT subsume any inequality
        // (e.g., 5e-10 satisfies `== 0` but not `<= 0`), while exact inequalities still subsume weaker inequalities.
        var floatKept = InvariantDiscovery.DropSubsumedNumericBounds([
            Item("Eq0", "A", "x.f == 0", DiscoveryEvidence.Proved),
            Item("Le0", "A", "x.f <= 0", DiscoveryEvidence.Proved),
            Item("Ge0", "A", "x.f >= 0", DiscoveryEvidence.Proved),
            Item("LeHalfNano", "A", "x.f <= 0.0000000005", DiscoveryEvidence.Proved),
            Item("LtOneNano", "A", "x.f < 0.000000001", DiscoveryEvidence.Proved),
            Item("GeNegHalfNano", "A", "x.f >= -0.0000000005", DiscoveryEvidence.Proved),
            Item("GtNegOneNano", "A", "x.f > -0.000000001", DiscoveryEvidence.Proved),
        ], intFields);
        // `Le0` subsumes `LeHalfNano` and `LtOneNano`, and `Ge0` subsumes `GeNegHalfNano` and `GtNegOneNano`,
        // but `Eq0` does not subsume `Le0` or `Ge0`.
        Assert.Equal(["Eq0", "Le0", "Ge0"], floatKept.Select(f => f.Declaration.Split(':')[0].Split(' ')[1]).ToArray());

        // Without `Le0`/`Ge0`, nearby strict and non-strict fractional thresholds are also retained alongside `Eq0`.
        var nearThresholdKept = InvariantDiscovery.DropSubsumedNumericBounds([
            Item("Eq0", "A", "x.f == 0", DiscoveryEvidence.Proved),
            Item("LeHalfNano", "A", "x.f <= 0.0000000005", DiscoveryEvidence.Proved),
            Item("LtOneNano", "A", "x.f < 0.000000001", DiscoveryEvidence.Proved),
            Item("GtNegOneNano", "A", "x.f > -0.000000001", DiscoveryEvidence.Proved),
        ], intFields);
        Assert.Equal(["Eq0", "LeHalfNano", "GtNegOneNano"], nearThresholdKept.Select(f => f.Declaration.Split(':')[0].Split(' ')[1]).ToArray());

        // Fractional constant equality does not subsume inequalities even on an Int field.
        var fracOnInt = InvariantDiscovery.DropSubsumedNumericBounds([
            Item("EqHalf", "A", "x.n == 0.5", DiscoveryEvidence.Proved),
            Item("Le1", "A", "x.n <= 1", DiscoveryEvidence.Proved),
        ], intFields);
        Assert.Equal(["EqHalf", "Le1"], fracOnInt.Select(f => f.Declaration.Split(':')[0].Split(' ')[1]).ToArray());
    }

    [Fact]
    public void FloatFieldDiscovery_RetainsExactInequalitiesAlongsideEquality()
    {
        var previous = Environment.GetEnvironmentVariable(SmtSolverLocator.EnvVar);
        try
        {
            Environment.SetEnvironmentVariable(SmtSolverLocator.EnvVar, "none");
            const string src = """
                org FloatGauge version "1.0.0"
                  msg Settle(id: Id, ok: Bool)
                  actor Gauge[id: Id] {
                    state { err: Float = 1.0 settled: Bool = false }
                    on s: Settle from World {
                      if s.ok { settled = true err = 0.0 }
                      else { err = -1.0 }
                    }
                  }
                  verify V {
                    bounds { Id: {"K"} ok: {true, false} max_world_inputs_per_key: 1 }
                    input World: Settle -> Gauge
                  }
                """;
            var floatReport = InvariantDiscovery.Discover(AorgParser.Parse(src));
            Assert.Contains(floatReport.Invariants, i => i.Declaration.EndsWith("x.settled implies x.err == 0"));
            Assert.Contains(floatReport.Invariants, i => i.Declaration.EndsWith("x.settled implies x.err <= 0"));
            Assert.Contains(floatReport.Invariants, i => i.Declaration.EndsWith("x.settled implies x.err >= 0"));
            // Weaker upper bound `<= 1` / `< 1` is still subsumed by exact inequality `<= 0`.
            Assert.DoesNotContain(floatReport.Invariants, i => i.Declaration.EndsWith("x.settled implies x.err <= 1"));
            Assert.DoesNotContain(floatReport.Invariants, i => i.Declaration.EndsWith("x.settled implies x.err < 1"));

            // Equivalent Int field still subsumes `<= 0` and `>= 0` under `== 0`.
            var intReport = InvariantDiscovery.Discover(AorgParser.Parse(
                src.Replace("err: Float = 1.0", "err: Int = 1")
                    .Replace("err = 0.0", "err = 0")
                    .Replace("err = -1.0", "err = -1")));
            Assert.Contains(intReport.Invariants, i => i.Declaration.EndsWith("x.settled implies x.err == 0"));
            Assert.DoesNotContain(intReport.Invariants, i => i.Declaration.EndsWith("x.settled implies x.err <= 0"));
            Assert.DoesNotContain(intReport.Invariants, i => i.Declaration.EndsWith("x.settled implies x.err >= 0"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(SmtSolverLocator.EnvVar, previous);
        }
    }

    [Fact]
    public void DeclaredIntFieldWithFractionalWriteOrDefault_RetainsInequalitiesAlongsideEquality()
    {
        var previous = Environment.GetEnvironmentVariable(SmtSolverLocator.EnvVar);
        try
        {
            Environment.SetEnvironmentVariable(SmtSolverLocator.EnvVar, "none");

            // 1. Declared Int field with an unexplored handler writing 5e-10 (0.0000000005):
            // BFS only explores 0 under `settled`, yet `<= 0` and `>= 0` must NOT be dropped in favor of `== 0`.
            const string literalFracWrite = """
                org FractionalIntWrite version "1.0.0"
                  msg Settle(id: Id, ok: Bool)
                  msg Drift(id: Id)
                  actor Gauge[id: Id] {
                    state { n: Int = 1 settled: Bool = false }
                    on s: Settle from World {
                      if s.ok { settled = true n = 0 }
                      else { n = -1 }
                    }
                    on d: Drift from World {
                      settled = true
                      n = 0.0000000005
                    }
                  }
                  verify V {
                    bounds { Id: {"K"} ok: {true, false} max_world_inputs_per_key: 1 }
                    input World: Settle -> Gauge
                  }
                """;
            var litReport = InvariantDiscovery.Discover(AorgParser.Parse(literalFracWrite));
            Assert.Contains(litReport.Invariants, i => i.Declaration.EndsWith("x.settled implies x.n == 0"));
            Assert.Contains(litReport.Invariants, i => i.Declaration.EndsWith("x.settled implies x.n <= 0"));
            Assert.Contains(litReport.Invariants, i => i.Declaration.EndsWith("x.settled implies x.n >= 0"));

            // 2. Declared Int field written from a Float message field also retains `<= 0` and `>= 0`.
            const string floatMsgWrite = """
                org FloatPayloadToInt version "1.0.0"
                  msg Settle(id: Id, ok: Bool)
                  msg Drift(id: Id, frac: Float)
                  actor Gauge[id: Id] {
                    state { n: Int = 1 settled: Bool = false }
                    on s: Settle from World {
                      if s.ok { settled = true n = 0 }
                      else { n = -1 }
                    }
                    on d: Drift from World {
                      settled = true
                      n = d.frac
                    }
                  }
                  verify V {
                    bounds { Id: {"K"} ok: {true, false} max_world_inputs_per_key: 1 }
                    input World: Settle -> Gauge
                  }
                """;
            var msgReport = InvariantDiscovery.Discover(AorgParser.Parse(floatMsgWrite));
            Assert.Contains(msgReport.Invariants, i => i.Declaration.EndsWith("x.settled implies x.n == 0"));
            Assert.Contains(msgReport.Invariants, i => i.Declaration.EndsWith("x.settled implies x.n <= 0"));
            Assert.Contains(msgReport.Invariants, i => i.Declaration.EndsWith("x.settled implies x.n >= 0"));

            // 3. Direct GuaranteedIntegralFields checks: fractional defaults and transitive fractional writes are excluded.
            var fracDefaultAndTransitive = AorgParser.Parse("""
                org EdgeInts version "1.0.0"
                  msg Tick(id: Id, step: Int)
                  actor A[id: Id] {
                    state { badDefault: Int = 0.5 a: Int = 0 b: Int = 0 pure: Int = 0 }
                    on t: Tick from Env {
                      a = b
                      b = 0.0000000005
                      pure = pure + t.step
                    }
                  }
                """);
            var guaranteed = InvariantDiscovery.GuaranteedIntegralFields(fracDefaultAndTransitive, fracDefaultAndTransitive.Actors.Single());
            Assert.Contains("pure", guaranteed);
            Assert.DoesNotContain("badDefault", guaranteed);
            Assert.DoesNotContain("a", guaranteed);
            Assert.DoesNotContain("b", guaranteed);

            // 4. SimpleSupportDesk's `refund_usd` and `pending_usd` qualify as guaranteed-integral.
            var deskPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "examples", "SimpleSupportDesk", "desk.aorg");
            var desk = AorgParser.ParseFile(deskPath);
            var deskGuaranteed = InvariantDiscovery.GuaranteedIntegralFields(desk, desk.Actors.Single());
            Assert.Contains("refund_usd", deskGuaranteed);
            Assert.Contains("pending_usd", deskGuaranteed);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SmtSolverLocator.EnvVar, previous);
        }
    }

    [Fact]
    public async Task DiscoverCli_WhenSolverUnavailable_PrintsNoteOnceWithoutRepeatingPerCandidate()
    {
        var previous = Environment.GetEnvironmentVariable(SmtSolverLocator.EnvVar);
        var deskPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "examples", "SimpleSupportDesk", "desk.aorg");
        try
        {
            Environment.SetEnvironmentVariable(SmtSolverLocator.EnvVar, "none");
            var textOut = new StringWriter();
            var textErr = new StringWriter();
            Assert.Equal(0, await AorgCliRunner.RunAsync(["discover", deskPath], textOut, textErr));
            var text = textOut.ToString();

            Assert.Contains("[DISCOVER] SimpleSupportDesk: unavailable (0 solver queries)", text);
            var solverNoteCount = text.Split('\n')
                .Count(line => line.Contains("[NOTE] Unbounded proofs need an SMT solver.", StringComparison.Ordinal));
            Assert.Equal(1, solverNoteCount);
            Assert.Contains("[BOUNDED]", text);
            Assert.DoesNotContain("Unavailable:", text);

            // Redundant numeric bounds under `!self.resolved` and `!self.paid` are subsumed by `== 0`.
            Assert.Contains("!self.resolved implies self.refund_usd == 0", text);
            Assert.DoesNotContain("!self.resolved implies self.refund_usd <= 0", text);
            Assert.DoesNotContain("!self.resolved implies self.refund_usd <= 100", text);
            Assert.DoesNotContain("!self.resolved implies self.refund_usd < 100", text);
            Assert.Contains("!self.paid implies self.refund_usd == 0", text);
            Assert.DoesNotContain("!self.paid implies self.refund_usd <= 0", text);
            Assert.DoesNotContain("!self.paid implies self.refund_usd <= 100", text);
            Assert.DoesNotContain("!self.paid implies self.refund_usd < 100", text);

            // JSON output keeps all structured fields intact.
            var jsonOut = new StringWriter();
            var jsonErr = new StringWriter();
            Assert.Equal(0, await AorgCliRunner.RunAsync(["discover", deskPath, "--json"], jsonOut, jsonErr));
            using var doc = JsonDocument.Parse(jsonOut.ToString());
            var items = doc.RootElement.GetProperty("Invariants").EnumerateArray().ToList();
            Assert.NotEmpty(items);
            Assert.All(items, i =>
            {
                Assert.Equal("Unavailable", i.GetProperty("Induction").GetString());
                Assert.Contains("Unbounded proofs need an SMT solver", i.GetProperty("Detail").GetString());
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(SmtSolverLocator.EnvVar, previous);
        }
    }
}
