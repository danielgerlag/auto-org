using AutoOrg.Core;
using AutoOrg.Cli;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

public sealed class RecurringSemanticsTests
{
    private static VerificationReport Check(string source)
    {
        var spec = AorgParser.Parse(source);
        return OrgModelChecker.Verify(spec, spec.Verifications.Single());
    }

    private static void Passes(VerificationReport rep, string claim, int triggers)
    {
        Assert.True(rep.Passed, $"{rep.FailureKind}: {rep.ViolatedProperty}");
        Assert.Equal(triggers, rep.Coverage!.TriggerCounts[claim]);
    }

    private static void Fails(VerificationReport rep, string claim)
    {
        Assert.False(rep.Passed);
        Assert.Equal(claim, rep.ViolatedProperty);
    }

    private static VerificationReport Response(string handlers, string deadline = "", bool twoKeys = false) => Check($$"""
        org Jobs version "1.0"
          msg Begin(id: Id)
          msg Tick(id: Id)
          msg Finish(id: Id)
          actor Job[id: Id] {
            state { started: Bool = false done: Bool = false }
            {{handlers}}
          }
          verify V {
            bounds { Id: { {{(twoKeys ? "\"A\", \"B\"" : "\"A\"")}} } max_world_inputs_per_key: 1 }
            input Client: Begin -> Job
            temporal Resolves: forall j in Job: whenever j.started eventually j.done {{deadline}}
          }
        """);

    [Fact]
    public void SameStateAndExactDeadlineBothCount()
    {
        Passes(Response("on b: Begin from Client { started = true done = true }", "within 0 steps"), "Resolves", 1);
        const string chain = """
            on b: Begin from Client { started = true emit Tick(b.id) -> Job }
            on t: Tick from Job { started = false emit Finish(t.id) -> Job }
            on f: Finish from Job { done = true }
            """;
        Passes(Response(chain, "within 2 steps"), "Resolves", 1);
        Fails(Response(chain, "within 1 steps"), "Resolves");
        Fails(Response(chain, "within 0 steps"), "Resolves");
    }

    [Fact]
    public void RepeatedTrueDoesNotRestartDeadline_AndOtherKeysWorldInputAndTurnBothCount()
    {
        const string handlers = """
            on b: Begin from Client {
              if b.id == "A" { started = true emit Finish(b.id) -> Job }
            }
            on f: Finish from Job { done = true }
            """;
        // A starts, the world sends B, B runs, then A finishes.
        Fails(Response(handlers, "within 2 steps", twoKeys: true), "Resolves");
        Passes(Response(handlers, "within 3 steps", twoKeys: true), "Resolves", 1);
    }

    [Theory]
    [InlineData("b.spin")]
    [InlineData("!b.spin")]
    public void ShortestTerminalBeatsALaterDeadlineRegardlessOfBranchOrder(string condition)
    {
        var report = Check($$"""
            org Work version "1"
              msg Begin(id: Id, spin: Bool)
              msg Tick(id: Id)
              actor Job[id: Id] {
                state { active: Bool = false }
                on b: Begin from Client { active = true if {{condition}} { emit Tick(b.id) -> Job } }
                on t: Tick from Job { emit Tick(t.id) -> Job }
              }
              verify V {
                bounds { Id: {"A"} max_world_inputs_per_key: 1 }
                input Client: Begin -> Job
                temporal Finish: forall j in Job: whenever j.active eventually !j.active within 1 steps
              }
            """);
        Fails(report, "Finish");
        Assert.Equal(2, report.CounterexampleTrace!.Count);
        Assert.Contains(report.Warnings!, w => w.Contains("terminal state"));
        Assert.Empty(report.Coverage!.TriggerCounts);
    }

    [Theory]
    [InlineData("")]
    [InlineData("within 2 steps")]
    public void SecondTriggerAfterDischargeFailsAtTerminalEvenWithTimeLeft(string deadline)
    {
        Fails(Response("""
            on b: Begin from Client { started = true emit Finish(b.id) -> Job }
            on f: Finish from Job { started = false done = true emit Tick(f.id) -> Job }
            on t: Tick from Job { started = true done = false }
            """, deadline), "Resolves");
    }

    [Fact]
    public void AnotherKeysResponseCannotDischargeAPulse()
    {
        Fails(Response("""
            on b: Begin from Client {
              if b.id == "A" { started = true emit Tick(b.id) -> Job }
            }
            on t: Tick from Job { started = false emit Finish("B") -> Job }
            on f: Finish from Job { done = true }
            """, twoKeys: true), "Resolves");
    }

    [Fact]
    public void WeakFairnessRulesOutStarvingFinishForeverButNotForTwoSteps()
    {
        const string spin = """
            on b: Begin from Client { started = true emit Tick(b.id) -> Job emit Finish(b.id) -> Job }
            on t: Tick from Job { emit Tick(t.id) -> Job }
            on f: Finish from Job { done = true }
            """;
        Passes(Response(spin), "Resolves", 1);
        Fails(Response(spin, "within 2 steps"), "Resolves");
    }

    [Fact]
    public void OptionalOnlyStopFailsPendingDeadlineEvenWithTimeLeft()
    {
        var pending = Check("""
            org Jobs version "1"
              msg Finish(id: Id)
              actor Job[id: Id] {
                state { done: Bool = false }
                on f: Finish from Client { done = true }
              }
              verify V {
                input Client: Finish -> Job optional
                temporal Finish: forall j in Job: whenever !j.done eventually j.done within 3 steps
              }
            """);
        Fails(pending, "Finish");
        Assert.Empty(pending.CounterexampleTrace!);
        Assert.Contains(pending.Warnings!, w => w.Contains("only optional steps"));
    }

    [Theory]
    [InlineData("eventually forall j in Job: j.done")]
    [InlineData("forall j in Job: whenever j.started eventually j.done")]
    public void SameHandlerCanStarveAnotherKeyUnlessDeliveryIsFairPerKey(string goal)
    {
        string source = $$"""
            org Jobs version "1"
              msg Begin(id: Id)
              msg Tick(id: Id)
              actor Job[id: Id] {
                state { started: Bool = false done: Bool = false }
                on b: Begin from Client { started = true emit Tick(b.id) -> Job }
                on t: Tick from Job { done = true emit Tick(t.id) -> Job }
              }
              verify V {
                bounds { Id: {"A", "B"} max_world_inputs_per_key: 1 fair_delivery_per_key: true }
                input Client: Begin -> Job
                temporal Finish: {{goal}}
              }
            """;
        var coarse = Check(source.Replace("fair_delivery_per_key: true", ""));
        Fails(coarse, "Finish");
        Assert.NotNull(coarse.LoopStartIndex);
        var fine = Check(source);
        Assert.True(fine.Passed, fine.ViolatedProperty);
        Assert.Empty(fine.Reductions!);
        Assert.Empty(fine.Coverage!.VacuousTemporals);
        if (goal.Contains("whenever"))
        {
            Assert.Equal(2, fine.Coverage.TriggerCounts["Finish"]);
            Fails(Check(source.Replace(goal, goal + " within 4 steps")), "Finish");
        }
        else
        {
            Assert.Contains(coarse.Reductions!, r => r.StartsWith("symmetry"));
            var spec = AorgParser.Parse(source);
            var v = spec.Verifications.Single();
            Assert.Contains("FairDeliveryPerKey", TlcRunner.VerifyOrgSpec(spec, v).BackendError);
            Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlcConfig(spec, v));
            Assert.Throws<TlaEmitException>(() => SymbolicBackends.EmitTypedTlaModule(spec, v));
        }
    }

    [Fact]
    public void PerKeyFairnessUsesActualRoutingKeysButNotIndividualEnvelopes()
    {
        const string source = """
            org Jobs version "1"
              msg Begin(id: Id)
              msg Open(id: Id)
              msg Tick(id: Id, finish: Bool)
              actor Job[id: Id] {
                state { started: Bool = false done: Bool = false }
                on b: Begin from Client {
                  emit Open("C") -> Job
                  emit Tick("B", false) -> Job
                }
                on o: Open from Job { started = true emit Tick(o.id, true) -> Job }
                on t: Tick from Job {
                  if t.finish { done = true } else { emit Tick(t.id, false) -> Job }
                }
              }
              verify V {
                bounds { Id: {"A"} max_world_inputs_per_key: 1 fair_delivery_per_key: true }
                input Client: Begin -> Job
                temporal Finish: forall j in Job: whenever j.started eventually j.done
              }
            """;
        Passes(Check(source), "Finish", 1);
        Fails(Check(source.Replace("fair_delivery_per_key: true", "")), "Finish");
        var sameKey = Check(source.Replace("Tick(\"B\", false)", "Tick(\"C\", false)"));
        Fails(sameKey, "Finish");
        Assert.NotNull(sameKey.LoopStartIndex);
        Assert.Throws<FormatException>(() => AorgParser.Parse(source.Replace("fair_delivery_per_key: true", "fair_delivery_per_key: {true, false}")));
        var spec = AorgParser.Parse(source);
        var verify = spec.Verifications.Single();
        var invalid = verify with
        {
            Bounds = new Dictionary<string, IReadOnlyList<object>>(verify.Bounds) { [VerifyDecl.FairDeliveryPerKeyBound] = [true, false] }
        };
        Assert.Equal("InvalidProofReference", OrgModelChecker.Verify(spec, invalid).FailureKind);
    }

    [Fact]
    public void DeliveryClassesCanGrowBeyondTheInitialClassMask()
    {
        // One live key per execution, but many different classes across the reachable graph.
        var keys = string.Join(", ", Enumerable.Range(0, 140).Select(i => $"\"K{i}\""));
        var report = Check($$"""
            org Jobs version "1"
              msg Begin(id: Id)
              msg Tick(id: Id)
              actor Job[id: Id] {
                state { active: Bool = false }
                on b: Begin from Client { active = true emit Tick(b.id) -> Job }
                on t: Tick from Job { active = false emit Tick(t.id) -> Job }
              }
              verify V {
                bounds { Id: { {{keys}} } max_mailboxes: 1 fair_delivery_per_key: true }
                input Client: Begin -> Job
                temporal Finish: forall j in Job: whenever j.active eventually !j.active
              }
            """);
        Passes(report, "Finish", 140);
    }

    [Fact]
    public void FairLoopMustKeepOneParticularKeyPending_NotJustSomeKeyAtEveryState()
    {
        // Start A, start B, finish A, restart A, finish B, restart B, ...
        const string cycle = """
            on b: Begin from Client {
              if b.id == "A" { started = true emit Tick("B") -> Job }
            }
            on t: Tick from Job {
              started = true
              done = false
              if t.id == "A" { emit Finish("B") -> Job } else { emit Finish("A") -> Job }
            }
            on f: Finish from Job { started = false done = true emit Tick(f.id) -> Job }
            """;
        Passes(Response(cycle, twoKeys: true), "Resolves", 2);
        var report = Response(cycle.Replace("done = true", "done = f.id == \"B\""), twoKeys: true);
        Fails(report, "Resolves");
        Assert.Equal("Job[A]", report.MonitorViolation!.Instance);
        var trace = report.CounterexampleTrace!;
        var entry = Assert.IsType<int>(report.LoopStartIndex);
        Assert.Equal(trace[entry - 1].StateSummary, trace[^1].StateSummary);
        Assert.All(trace, step => Assert.NotNull(step.Event));
    }

    private static VerificationReport Order(string handlers, string input = "Begin") => Check($$"""
        org Payments version "1.0"
          msg Begin(id: Id)
          msg Choice(id: Id, amount: Int)
          msg Settle(id: Id)
          msg Approved(id: Id, amount: Int)
          msg Paid(id: Id, amount: Int)
          actor Cashier[id: Id] {
            state { seen: Bool = false }
            {{handlers}}
          }
          verify V {
            bounds { Id: {"A", "B"} amount: {1, 2} auto_domains: false max_world_inputs_per_key: 1 }
            input Client: {{input}} -> Cashier
            temporal Order: Paid must_be_preceded_by Approved matching id, amount
          }
        """);

    [Fact]
    public void WorldEmissionsCountOnBothSides_AndOnlyCommittedPaymentsCount()
    {
        Passes(Order("""
            on a: Approved from Client {
              emit Paid(a.id, a.amount) -> External
              emit Paid(a.id, a.amount) -> External
              emit Settle(a.id) -> Cashier
            }
            on s: Settle from Cashier { emit Paid(s.id, 99) -> External require false }
            """, "Approved"), "Order", 4);
        Fails(Order("on p: Paid from Client { seen = true }", "Paid"), "Order");
    }

    [Fact]
    public void EarlierInSameOutboxIsNotAnEarlierStep()
    {
        var report = Order("""
            on b: Begin from Client { emit Approved(b.id, 1) -> External emit Paid(b.id, 1) -> External }
            """);
        Fails(report, "Order");
        Assert.Equal("TemporalPrecedence", report.FailureKind);
        Assert.Equal(2, report.CounterexampleTrace!.Count);
        Assert.Equal("Paid[id=\"A\", amount=1]", report.MonitorViolation!.Instance);
        Assert.NotNull(report.MonitorViolation.Location);
    }

    [Fact]
    public void AllFieldsMustMatchOneEarlierExternalEmission()
    {
        static VerificationReport Pay(int amount) => Order($$"""
            on b: Begin from Client {
              emit Approved("A", 1) -> External
              emit Approved("B", 2) -> External
              emit Settle(b.id) -> Cashier
            }
            on s: Settle from Cashier {
              emit Paid("A", 1) -> External
              emit Paid("A", {{amount}}) -> External
            }
            """);
        Passes(Pay(1), "Order", 1);
        Fails(Pay(2), "Order");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ConvergedWorldMustRetainEachPathsExternalApprovalHistory(int approvedFirst)
    {
        // Reverse which ordering is safe so traversal order cannot hide an incorrect merge.
        Fails(Order($$"""
            on b: Begin from Client {
              if b.id == "A" { emit Choice(b.id, 1) -> Cashier emit Choice(b.id, 2) -> Cashier }
            }
            on c: Choice from Cashier {
              if seen { emit Settle(c.id) -> Cashier }
              else {
                seen = true
                if c.amount == {{approvedFirst}} { emit Approved(c.id, 1) -> External }
              }
            }
            on s: Settle from Cashier { emit Paid(s.id, 1) -> External }
            """), "Order");
    }

    private const string Mixed = """
        org Flow version "1"
          msg Start(id: Id)
          msg End(id: Id)
          actor Job[id: Id] {
            state { active: Bool = false }
            on s: Start from Client { active = true }
          }
          verify V {
            bounds { Id: {"A", "B"} }
            input Client: Start -> Job
            temporal Started: eventually forall j in Job: j.active
            temporal Immediate: forall j in Job: whenever j.active eventually j.active
            temporal Idle: forall j in Job: whenever false eventually j.active
            temporal Order: End must_be_preceded_by Start matching id
          }
        """;

    [Fact]
    public void MutationScoringRecognizesDeadlineAndPrecedenceWitnesses()
    {
        var spec = AorgParser.Parse("""
            org Jobs version "1"
              msg Start(id: Id)
              msg Approved(id: Id)
              msg Finish(id: Id)
              msg Paid(id: Id)
              actor Job[id: Id] {
                state { started: Bool = false ready: Bool = false }
                on s: Start from Client {
                  started = true ready = true
                  emit Approved(s.id) -> External
                  emit Finish(s.id) -> Job
                }
                on f: Finish from Job { emit Paid(f.id) -> External }
              }
              verify V {
                input Client: Start -> Job
                temporal Ready: forall j in Job: whenever j.started eventually j.ready within 0 steps
                temporal Order: Paid must_be_preceded_by Approved matching id
              }
            """);
        var mutations = MutationTester.Run(spec, new MutationOptions(new HashSet<string> { SpecMutator.DropAssign, SpecMutator.DropEmit }));
        Assert.Contains(mutations.Outcomes, m => m is { Status: "killed", KilledBy: "V.Ready" });
        Assert.Contains(mutations.Outcomes, m => m is { Status: "killed", KilledBy: "V.Order" });
    }

    [Fact]
    public void OnlyExhaustiveRunsClassifyNeverTriggeredClaims()
    {
        var spec = AorgParser.Parse(Mixed);
        var verify = spec.Verifications.Single();
        var report = OrgModelChecker.Verify(spec, verify);
        Passes(report, "Immediate", 2);
        Assert.Empty(report.Reductions!);
        Assert.Equal(0, report.Coverage!.TriggerCounts["Idle"]);
        Assert.Equal(0, report.Coverage.TriggerCounts["Order"]);
        Assert.Empty(report.Coverage.VacuousTemporals);
        Assert.Contains(report.Warnings!, w => w.Contains("Order") && w.Contains("never occurred"));
        Assert.Equal("Vacuity", OrgModelChecker.Verify(spec, verify, failOnVacuity: true).FailureKind);
        var limited = OrgModelChecker.Verify(spec, verify, maxStatesCap: 2, failOnVacuity: true);
        Assert.Equal("StateLimitExceeded", limited.FailureKind);
        Assert.Empty(limited.Coverage!.TriggerCounts);
        Assert.DoesNotContain(limited.Warnings!, w => w.Contains("never occurred"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedMonitorDoesNotBorrowTheLegacyTemporalIndex(bool loop)
    {
        var source = Mixed.Replace("whenever false eventually j.active", "whenever j.active eventually !j.active");
        if (loop)
            source = source.Replace("active = true }", "active = true emit End(s.id) -> Job } on e: End from Job { emit End(e.id) -> Job }");
        var spec = AorgParser.Parse(source);
        var verify = spec.Verifications.Single();
        var report = OrgModelChecker.Verify(spec, verify);
        Assert.Equal(loop, report.ExploredAllStates);
        Assert.Null(report.ViolatedPropertyIndex);
        Assert.Equal("Idle", report.MonitorViolation!.Property);
        var results = ProofCertifier.BoundedResults(verify, report).ToDictionary(p => p.Name);
        Assert.Equal("violated", results["Idle"].Result);
        Assert.Equal(loop ? 2 : (int?)null, results["Idle"].TriggerCount);
        Assert.Equal(loop ? "proved" : "skipped", results["Started"].Result);
        Assert.Equal(loop ? false : (bool?)null, results["Started"].HoldsInitially);
        Assert.Equal(loop ? "proved" : "skipped", results["Order"].Result);
    }

    [Fact]
    public void LegacyWitnessSkipsUnexaminedResponseCyclesEvenWithPositiveCoverage()
    {
        var spec = AorgParser.Parse(Mixed.Replace("temporal Immediate:", "temporal Started: eventually false temporal Immediate:"));
        var verify = spec.Verifications.Single();
        var report = OrgModelChecker.Verify(spec, verify);
        Assert.Equal(1, report.ViolatedPropertyIndex);
        Assert.Collection(ProofCertifier.BoundedResults(verify, report),
            first => Assert.Equal("proved", first.Result),
            second => Assert.Equal("violated", second.Result),
            triggered => Assert.True(triggered is { Result: "skipped", TriggerCount: 2 }),
            idle => Assert.True(idle is { Result: "vacuous", TriggerCount: 0 }),
            order => Assert.True(order is { Result: "vacuous", TriggerCount: 0 }));
    }

    [Fact]
    public void InitialTriggerAndUnsupportedEnginesCannotDisappear()
    {
        var spec = AorgParser.Parse(Mixed.Replace("whenever false eventually j.active", "whenever !j.active eventually j.active within 0 steps"));
        var verify = spec.Verifications.Single();
        var report = OrgModelChecker.Verify(spec, verify, failOnVacuity: true);
        Assert.Equal("TemporalDeadline", report.FailureKind);
        Assert.Equal("0", report.MonitorViolation!.Bindings["trigger step"]);
        Assert.Empty(report.CounterexampleTrace!);
        Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlcConfig(spec, verify));
        Assert.Contains("unsupported", TlcRunner.VerifyOrgSpec(spec, verify).BackendError);
        Assert.False(SymbolicBackends.RunApalache(spec, verify).Passed);
        var domain = new DomainDecl("Orders", [], [], [], ["Job"], [], [], []);
        Assert.False(CompositionalVerifier.Verify(spec with { DomainDecls = [domain] }, verify).Passed);
        Assert.Equal("InvalidProofReference", Check(Mixed.Replace("in Job: whenever false", "in Jobs: whenever false")).FailureKind);
    }

    [Fact]
    public async Task CliReportsTriggeredKeysAndDoesNotEmitAPartialTlaModule()
    {
        var tmp = Directory.CreateTempSubdirectory("recurring-");
        try
        {
            var path = Path.Combine(tmp.FullName, "flow.aorg");
            await File.WriteAllTextAsync(path, Mixed);
            var output = new StringWriter();
            Assert.Equal(1, await AorgCliRunner.RunAsync(["verify", path, "--no-color", "--emit-tla", tmp.FullName], output, new StringWriter()));
            Assert.Contains("Immediate: 2 distinct actor keys", output.ToString());
            Assert.Contains("Order: 0 distinct matching tuples", output.ToString());
            Assert.Contains("unsupported", output.ToString());
            Assert.Empty(tmp.GetFiles("*.tla"));
        }
        finally { tmp.Delete(recursive: true); }
    }
}
