using AutoOrg.Core;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>
/// Tier 1 checker behavior: the BFS checker runs the runtime's OrgStepKernel, checks liveness under the declared
/// weak fairness with lasso counterexamples, and applies symmetry / partial-order reductions without changing verdicts.
/// </summary>
public sealed class ModelCheckerKernelTests
{
    private static OrgSpec Parse(string src) => AorgParser.Parse(src);

    internal const string FilteredTags = """
        org Registry {
          msg Add(id: Id, tag: Str, serial: Int64)
          actor A keyed_by(id: Id) {
            state { tags: Set<Str> = {} }
            on m: Add from Env { require non_empty(m.tag) tags += m.tag }
          }
          verify V {
            bounds { MaxWorldInputsPerKey: {3} MaxMailboxes: {3} }
            world_emit Env : Add -> A
            invariant Capacity: always forall a in A: size(a.tags) <= 2
          }
        }
        """;

    [Theory]
    [InlineData("non_empty(m.tag)")]
    [InlineData("m.tag != \"reserved\" && m.tag != \"str_0\"")]
    public void SetCapacity_RequiresEnoughDistinctValuesAfterFiltering(string guard)
    {
        var spec = Parse(FilteredTags.Replace("non_empty(m.tag)", guard));
        var verify = spec.Verifications.Single();
        var result = OrgModelChecker.Verify(spec, verify, failOnVacuity: true);
        Assert.Equal("Capacity", result.ViolatedProperty);
        Assert.Equal(6, result.CounterexampleTrace!.Count);
        Assert.False(ProofCertifier.Certify(spec).Passed);
        if (TlcRunner.IsAvailable())
            Assert.Equal("Capacity", TlcRunner.VerifyOrgSpec(spec, verify, workers: 1).Counterexample?.AorgProperty);
    }

    [Fact]
    public void Bounds_IgnoreSameNamedFieldsOnDeterministicOutputs()
    {
        var spec = Parse("""
            org Collision {
              msg Input(id: Id, value: Str)
              msg Output(id: Id, value: Int)
              actor A keyed_by(id: Id) {
                state { hit: Bool = false }
                on m: Input from Env { hit = m.value == "" emit Output(m.id, 42) -> External }
              }
              verify V {
                bounds { AutoDomains: {false} value: {"known"} }
                world_emit Env : Input -> A
                invariant Safe: always forall a in A: !a.hit
              }
            }
            """);
        Assert.DoesNotContain(StaticAnalyzer.Analyze(spec), d => d.Severity == "ERROR");
        Assert.True(OrgModelChecker.Verify(spec, spec.Verifications.Single()).Passed);
    }

    [Theory]
    [InlineData("value: {1.5} Keys_A: {2}", true)]
    [InlineData("value: {2} Keys_A: {1.5}", false)]
    public void NumericKeyValidation_UsesTheTargetActorOverride(string bounds, bool valid)
    {
        var spec = Parse($$"""
            org Keys {
              msg Input(value: Int)
              actor A keyed_by(value: Int) {
                state { hit: Bool = false }
                on m: Input from Env { hit = m.value != 2 }
              }
              verify V {
                bounds { {{bounds}} }
                world_emit Env : Input -> A
                invariant Safe: always forall a in A: !a.hit
              }
            }
            """);
        var result = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.Equal(valid, result.Passed);
        if (!valid) Assert.Contains("Keys_A", result.ViolatedProperty);
    }

    [Theory]
    [InlineData("result == x + 1", false)]
    [InlineData("x == 2147483647 || result == x + 1", true)]
    public void ExternOverflow_OnlyFailsWhenThePostconditionEvaluatesTheOffset(string ensures, bool safe)
    {
        var spec = Parse($$"""
            org Boundary {
              msg Input(id: Id, x: Int)
              extern fn next(x: Int) -> Int ensures {{ensures}}
              actor A keyed_by(id: Id) {
                state { hit: Bool = false }
                on m: Input from Env { let r = extern next(m.x) hit = m.x != 2147483647 && m.x + 1 < m.x }
              }
              verify V {
                bounds { MaxWorldInputsPerKey: {1} }
                world_emit Env : Input -> A
                invariant Safe: always forall a in A: !a.hit
              }
            }
            """);
        var result = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.Equal(safe, result.Passed);
        if (safe) return;
        Assert.Equal("ContractViolation", result.FailureKind);
        Assert.StartsWith("EVAL_ERROR:", result.ViolatedProperty);
        Assert.Contains("next", result.ViolatedProperty);
        Assert.Equal(2, result.CounterexampleTrace!.Count);
    }

    private static OrgSpec Probe(string fields, string condition, string bounds = "") => Parse($$"""
        org Probe {
          msg Input(id: Id, {{fields}})
          actor A keyed_by(id: Id) {
            state { hit: Bool = false }
            on m: Input from Env { hit = {{condition}} }
          }
          verify V {
            bounds { Id: {"K1"} MaxWorldInputsPerKey: {1} {{bounds}} }
            world_emit Env : Input -> A
            invariant Safe: always forall a in A: !a.hit
          }
        }
        """);

    [Theory]
    [InlineData("x: Int, y: Int", "0 < m.x && m.x < m.y && m.y < 10")]
    [InlineData("x: Int, y: Int, z: Int", "m.x < m.y && m.y < m.z")]
    [InlineData("x: Float, y: Float", "0 < m.x && m.x < m.y && m.y < 10")]
    [InlineData("x: Str, y: Str", "len(m.x) == 1 && len(m.y) == 1 && m.x != m.y")]
    [InlineData("x: Int, y: Int", "m.x > 0 && m.y > 0 && m.x + m.y == 10")]
    [InlineData("x: Int, y: Int", "m.x > 2 && m.y > 2 && m.x + m.y == 10")]
    [InlineData("x: Double", "m.x == 42")]
    [InlineData("x: Decimal", "m.x > 10")]
    [InlineData("x: Int64", "m.x == 42")]
    [InlineData("x: Int64", "m.x > 3000000000.0", false)]
    public void DerivedInputs_ReachJointAndTypedWitnesses(string fields, string condition, bool tlcRepresentable = true)
    {
        var spec = Probe(fields, condition);
        var verify = spec.Verifications.Single();
        var report = OrgModelChecker.Verify(spec, verify);
        Assert.Equal("Safe", report.ViolatedProperty);
        Assert.Equal(2, report.CounterexampleTrace!.Count);
        if (fields is "x: Double" or "x: Decimal" or "x: Int64")
        {
            var input = spec.Messages.Single();
            Assert.All(new BruteForceDomains(spec, verify).MessageFieldDomain(input, input.Fields[1]),
                value => Assert.True(ExprEvaluator.IsNumeric(value)));
        }
        if (!TlcRunner.IsAvailable()) return;
        var tlc = TlcRunner.VerifyOrgSpec(spec, verify, workers: 1);
        if (!tlcRepresentable)
            Assert.Contains("32-bit", tlc.BackendError);
        else
        {
            Assert.Null(tlc.BackendError);
            Assert.Equal("Safe", tlc.Counterexample?.AorgProperty);
        }
    }

    [Fact]
    public void DerivedInputs_CrossSetCardinalityWithRepeatedDistinctValues()
    {
        var spec = Parse("""
            org Tags {
              msg Add(id: Id, tag: Str)
              actor Registry keyed_by(id: Id) {
                state { tags: Set<Str> = {} }
                on m: Add from Env { tags += m.tag }
              }
              verify V {
                bounds { MaxWorldInputsPerKey: {5} MaxMailboxes: {5} }
                world_emit Env : Add -> Registry
                invariant Capacity: always forall r in Registry: size(r.tags) <= 4
              }
            }
            """);
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.Equal("Capacity", report.ViolatedProperty);
        Assert.Equal(10, report.CounterexampleTrace!.Count);
        if (TlcRunner.IsAvailable())
            Assert.Equal("Capacity", TlcRunner.VerifyOrgSpec(spec, spec.Verifications.Single(), workers: 1).Counterexample?.AorgProperty);
    }

    [Fact]
    public void DerivedInputs_CheckOverflowWithoutSilentlyTruncatingFractionalBounds()
    {
        var spec = Probe("x: Int", "m.x + 1 < m.x");
        Assert.StartsWith("EVAL_ERROR", OrgModelChecker.Verify(spec, spec.Verifications.Single()).ViolatedProperty);
        var invalid = Probe("x: Int", "m.x != m.x", "x: {1.5}");
        Assert.Contains(StaticAnalyzer.Analyze(invalid), d => d.Severity == "ERROR" && d.Message.Contains("Input.x"));
        Assert.False(OrgModelChecker.Verify(invalid, invalid.Verifications.Single()).Passed);
    }

    [Fact]
    public void ExternalOnlyOutputs_DoNotJoinUnrelatedInputDomains()
    {
        var spec = Parse("""
            org Reports {
              msg Input(id: Id, text: Str, first: Str, second: Str, third: Str)
              msg Report(id: Id, detail: Str)
              actor A keyed_by(id: Id) {
                state { seen: Bool = false }
                on m: Input from Env {
                  emit Report(m.id, m.text) -> External
                  emit Report(m.id, m.first) -> External
                  seen = m.first != m.second && m.second != m.third && m.first != m.third
                }
              }
              verify V {
                bounds { MaxStates: {40} MaxWorldInputsPerKey: {1} }
                world_emit Env : Input -> A
                invariant Never: always forall a in A: !a.seen
              }
            }
            """);
        var result = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.Equal("Never", result.ViolatedProperty);
    }

    [Theory]
    [InlineData("y + 1 < y", "2147483647")]
    [InlineData("y - 1 > y", "-2147483648")]
    public void CheckedOverflow_ReachesTheInputThroughLocalAliases(string condition, string edge)
    {
        var spec = Parse($$"""
            org Aliases {
              msg Input(id: Id, x: Int)
              actor A keyed_by(id: Id) {
                state { hit: Bool = false }
                on m: Input from Env { let y = m.x hit = {{condition}} let alias = y }
              }
              verify V {
                world_emit Env : Input -> A
                invariant Safe: always forall a in A: !a.hit
              }
            }
            """);
        var result = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.StartsWith("EVAL_ERROR", result.ViolatedProperty);
        Assert.Contains(edge, result.CounterexampleTrace![0].Action);
    }

    [Fact]
    public void StateBudget_AppliesWithinOneWorldExpansion()
    {
        var spec = Probe(string.Join(", ", Enumerable.Range(1, 16).Select(i => $"b{i}: Bool")), "m.b1", "MaxStates: {100}");
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.Equal("StateLimitExceeded", report.FailureKind);
        Assert.InRange(report.ExploredStates, 1, 100);
        Assert.False(report.ExploredAllStates);
    }

    [Fact]
    public void StateBudget_StopsAtTheLimitAcrossSmallerExpansions()
    {
        var spec = Probe("b1: Bool, b2: Bool", "m.b1 && !m.b1");
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single(), maxStatesCap: 4);
        Assert.Equal("StateLimitExceeded", report.FailureKind);
        Assert.Equal(4, report.ExploredStates);
    }

    [Fact]
    public void StateBudget_ChecksChoiceAndScoreProductsBeforeBuildingCells()
    {
        foreach (var question in new[] { "choice { A: \"a\", B: \"b\" }", "score [\"low\", \"high\"]" })
        {
            var spec = Parse($$"""
                org Questions {
                  msg Check(id: Id)
                  judge Review(text: Str) {
                    model: decision_tier("fast")
                    questions { rating: {{question}} }
                  }
                  actor A keyed_by(id: Id) {
                    state { done: Bool = false }
                    on m: Check from Env { let j = judge Review(m.id) done = true }
                  }
                  verify V {
                    bounds { MaxStates: {5} MaxWorldInputsPerKey: {1} }
                    world_emit Env : Check -> A
                    invariant Idle: always forall a in A: !a.done
                  }
                }
                """);
            var report = OrgModelChecker.Verify(spec, spec.Verifications.Single());
            Assert.Equal("StateLimitExceeded", report.FailureKind);
            Assert.Contains("Review.rating", report.ViolatedProperty);
        }
    }

    [Fact]
    public void StateBudget_RejectsOversizedJudgeProductBeforeEvaluatingIt()
    {
        var spec = Parse("""
            org Questions {
              msg Check(id: Id)
              judge Review(text: Str) {
                model: decision_tier("fast")
                questions { first: noul("first") second: noul("second") third: noul("third") }
              }
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on m: Check from Env { let j = judge Review(m.id) done = true }
              }
              verify V {
                bounds { MaxStates: {5} MaxWorldInputsPerKey: {1} }
                world_emit Env : Check -> A
                invariant Idle: always forall a in A: !a.done
              }
            }
            """);
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.Equal("StateLimitExceeded", report.FailureKind);
        Assert.Contains("Review", report.ViolatedProperty);
        Assert.Null(report.CounterexampleTrace);
    }

    private static string Pipeline(int cap = 1) => $$"""
        org KeyPipeline version "0.1.0" {
          msg Start(id: Id, amount: Int)
          msg Step(id: Id, amount: Int)
          msg Done(id: Id, amount: Int)
          actor Intake keyed_by(id: Id) {
            state { seen: Int = 0 }
            on s: Start from Client {
              seen = seen + 1
              emit Step(s.id, s.amount) -> Middle
            }
          }
          actor Middle keyed_by(id: Id) {
            state { forwarded: Bool = false }
            on s: Step from Intake {
              forwarded = true
              emit Done(s.id, s.amount) -> Sink
            }
          }
          actor Sink keyed_by(id: Id) {
            state { deliveries: Int = 0 }
            on d: Done from Middle { deliveries = deliveries + 1 }
          }
          verify V {
            bounds {
              Id: {"K1", "K2", "K3"}
              amount: {1, 2}
              MaxMailboxes: {6}
              MaxWorldInputsPerKey: { {{cap}} }
              __EXTRA__
            }
            world_emit Client : Start -> Intake
            invariant OneDeliveryPerKey: always forall s in Sink: s.deliveries <= __LIMIT__
          }
        }
        """;

    private static VerificationReport RunPipeline(string limit, string extraBounds, int cap = 1)
    {
        var spec = Parse(Pipeline(cap).Replace("__LIMIT__", limit).Replace("__EXTRA__", extraBounds));
        return OrgModelChecker.Verify(spec, spec.Verifications[0]);
    }

    [Fact]
    public void RepeatedWorldInputs_PreservePerKeyViolationsUnderBothReductions()
    {
        var full = RunPipeline("1", "SymmetryReduction: {false} PartialOrderReduction: {false}", 2);
        var symmetric = RunPipeline("1", "PartialOrderReduction: {false}", 2);
        var por = RunPipeline("1", "SymmetryReduction: {false}", 2);
        Assert.Empty(full.Reductions!);
        Assert.Contains(symmetric.Reductions!, r => r.StartsWith("symmetry", StringComparison.Ordinal));
        Assert.Contains(por.Reductions!, r => r.StartsWith("partial-order", StringComparison.Ordinal));
        foreach (var report in new[] { full, symmetric, por })
        {
            Assert.Equal("OneDeliveryPerKey", report.ViolatedProperty);
            var inputs = report.CounterexampleTrace!.Select(s => s.Event).OfType<WorldInputEvent>().ToArray();
            Assert.Equal(2, inputs.Length);
            Assert.Equal(inputs[0].Message.Payload, inputs[1].Message.Payload);
        }
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    public void SymmetryReduction_GivesTheSameVerdictWithFewerStates(string limit, bool expectPass)
    {
        var full = RunPipeline(limit, "SymmetryReduction: {false} PartialOrderReduction: {false}");
        var reduced = RunPipeline(limit, "PartialOrderReduction: {false}");

        Assert.True(expectPass == full.Passed, $"{full.FailureKind}: {full.ViolatedProperty}");
        Assert.Equal(expectPass, reduced.Passed);
        Assert.Empty(full.Reductions ?? []);
        Assert.Contains(reduced.Reductions ?? [], r => r.StartsWith("symmetry", StringComparison.Ordinal));
        if (expectPass)
        {
            Assert.True(reduced.ExploredStates * 3 < full.ExploredStates, $"symmetry explored {reduced.ExploredStates} of {full.ExploredStates} states");
            Assert.Equal(full.Coverage!.BranchesTaken, reduced.Coverage!.BranchesTaken);
            Assert.Equal(full.Coverage.HandlersCompleted, reduced.Coverage.HandlersCompleted);
        }
        else
        {
            Assert.Equal(full.ViolatedProperty, reduced.ViolatedProperty);
            Assert.All(reduced.CounterexampleTrace!, s => Assert.NotNull(s.Event));
        }
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    public void PartialOrderReduction_GivesTheSameVerdictWithFewerStates(string limit, bool expectPass)
    {
        var full = RunPipeline(limit, "SymmetryReduction: {false} PartialOrderReduction: {false}");
        var reduced = RunPipeline(limit, "SymmetryReduction: {false}");

        Assert.True(expectPass == full.Passed, $"{full.FailureKind}: {full.ViolatedProperty}");
        Assert.Equal(expectPass, reduced.Passed);
        Assert.Contains(reduced.Reductions ?? [], r => r.StartsWith("partial-order", StringComparison.Ordinal));
        if (expectPass)
        {
            Assert.True(reduced.ExploredStates < full.ExploredStates, $"POR explored {reduced.ExploredStates} of {full.ExploredStates} states");
            Assert.Equal(full.Coverage!.BranchesTaken, reduced.Coverage!.BranchesTaken);
            Assert.Equal(full.Coverage.HandlersCompleted, reduced.Coverage.HandlersCompleted);
        }
        else
        {
            Assert.Equal(full.ViolatedProperty, reduced.ViolatedProperty);
        }
    }

    [Fact]
    public void Reductions_AreOff_WhenTheModelCanTellIdsApart_OrHasTemporals()
    {
        // A literal naming one Id breaks symmetry; a key-changing emit breaks the per-key split.
        var asymmetric = Pipeline().Replace("seen = seen + 1", "require s.id != \"K2\"\n              seen = seen + 1")
            .Replace("emit Done(s.id, s.amount) -> Sink", "emit Done(\"K1\", s.amount) -> Sink")
            .Replace("__LIMIT__", "3").Replace("__EXTRA__", "");
        var spec = Parse(asymmetric);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed, $"{rep.FailureKind}: {rep.ViolatedProperty}");
        Assert.Empty(rep.Reductions ?? []);

        var withTemporal = Pipeline().Replace("__LIMIT__", "1").Replace("__EXTRA__", "SymmetryReduction: {false}")
            .Replace("invariant OneDeliveryPerKey", "temporal Settles: eventually forall s in Sink: s.deliveries >= 0\n            invariant OneDeliveryPerKey");
        spec = Parse(withTemporal);
        rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed);
        Assert.Empty(rep.Reductions ?? []);
    }

    [Fact]
    public async Task InvariantThatCannotBeEvaluated_IsViolated_ForTheKernelTheCheckerAndTheReplay()
    {
        // Two inputs overflow `total` to +inf; `x.total >= 0.0` then has a non-finite operand. With live invariants
        // enforced the kernel used to throw from Advance(), and the checker crashed evaluating the invariant.
        var big = new string('9', 308) + ".0";
        var bigger = new string('8', 308) + ".0";
        var src = $$"""
            org InfTotal version "1.0" {
              msg Add(id: Id, amount: Float)
              actor Acc keyed_by(id: Id) {
                state { total: Float = 0.0 }
                on p: Add from Ext { total = total + p.amount }
              }
              verify V {
                bounds { Id: {"K1"} amount: {{{big}}, {{bigger}}} AutoDomains: {false} MaxWorldInputsPerKey: {2} }
                world_emit Ext : Add -> Acc
                invariant NonNeg: always forall x in Acc: x.total >= 0.0
              }
            }
            """;
        var spec = Parse(src);
        var actor = spec.Actors[0];
        var kernel = new OrgStepKernel(spec, enforceLocalInvariants: true);
        var committed = ActorInstanceState.CreateInitial(actor);
        committed.Fields["total"] = 1.7e308;
        var env = new OrgEnvelope("e1", "c1", "Ext", "Acc", "Add", new Dictionary<string, object?> { ["id"] = "K1", ["amount"] = 1.7e308 });
        var outcome = Assert.IsType<ContractViolation>(kernel.BeginTurn(actor, "K1", committed, env).Advance());
        Assert.Equal("INVARIANT_VIOLATION", outcome.Code);
        Assert.Contains("'NonNeg'", outcome.Detail);
        Assert.Equal(1.7e308, committed.Fields["total"]);

        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.Equal("SafetyInvariant", rep.FailureKind);
        Assert.Equal("NonNeg", rep.ViolatedProperty);

        var replay = await AutoOrg.Cli.CounterexampleReplayer.ReplayAsync(spec, AutoOrg.Cli.CounterexampleScenario.FromReport(rep, spec.Name, null, src));
        Assert.True(replay.Reproduced, replay.Describe());
    }

    [Fact]
    public void ReentrantTurn_KeepsEmitsMadeBeforeItYields_LikeTheRuntimeKernel()
    {
        // The kernel stages `emit` in the turn's outbox and flushes it at commit, even when the turn yielded at the
        // tool call in between. The old checker interpreter dropped such emits on the yield path, so this property
        // used to fail spuriously.
        const string src = """
            org ReentrantEmit version "0.1.0" {
              msg Go(id: Id)
              msg Ping(id: Id)
              tool Api {
                effect: read_only
                op check(id: Id) -> Str
              }
              reentrant actor Worker keyed_by(id: Id) {
                state { done: Bool = false }
                on g: Go from Client {
                  emit Ping(g.id) -> Counter
                  let r = call Api.check(g.id)
                  done = true
                }
              }
              actor Counter keyed_by(id: Id) {
                state { pings: Int = 0 }
                on p: Ping from Worker { pings = pings + 1 }
              }
              verify V {
                bounds { Id: {"K1"} MaxWorldInputsPerKey: {1} }
                world_emit Client : Go -> Worker
                invariant AtMostOnePing: always forall c in Counter: c.pings <= 1
                temporal EveryGoPings: eventually forall c in Counter: c.pings == 1
              }
            }
            """;
        var spec = Parse(src);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed, $"{rep.FailureKind}: {rep.ViolatedProperty}");
    }

    [Fact]
    public void Liveness_RespectsPerHandlerFairness_AndReportsAFullLasso()
    {
        // `Spin` can re-trigger itself forever; under weak fairness per handler `Finish` still runs eventually.
        const string fair = """
            org FairSpin version "0.1.0" {
              msg Kick(id: Id)
              msg Again(id: Id)
              msg Finish(id: Id)
              actor Spinner keyed_by(id: Id) {
                state { spins: Int = 0 }
                on k: Kick from Client {
                  emit Again(k.id) -> Spinner
                  emit Finish(k.id) -> Target
                }
                on a: Again from Spinner {
                  spins = 1
                  emit Again(a.id) -> Spinner
                }
              }
              actor Target keyed_by(id: Id) {
                state { done: Bool = false }
                on f: Finish from Spinner { done = true }
              }
              verify V {
                bounds { Id: {"K1"} MaxWorldInputsPerKey: {1} }
                world_emit Client : Kick -> Spinner
                temporal Finishes: eventually forall t in Target: t.done
              }
            }
            """;
        var spec = Parse(fair);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed, $"{rep.FailureKind}: {rep.ViolatedProperty}");

        // Without the Finish message nothing ever sets `done`, while Spinner loops forever: a fair lasso.
        spec = Parse(fair.Replace("emit Finish(k.id) -> Target", ""));
        rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(rep.Passed);
        Assert.Equal("TemporalLiveness", rep.FailureKind);
        Assert.NotNull(rep.LoopStartIndex);
        var trace = rep.CounterexampleTrace!;
        int loop = rep.LoopStartIndex!.Value;
        Assert.InRange(loop, 1, trace.Count - 1);
        Assert.Equal(trace[loop - 1].StateSummary, trace[^1].StateSummary);
        Assert.Contains(trace.Skip(loop), s => s.Action.Contains("on Again", StringComparison.Ordinal));
        Assert.All(trace, s => Assert.NotNull(s.Event));
    }

    [Fact]
    public void Liveness_FailsWhenProgressDependsOnAnEphemeralTimer()
    {
        const string src = """
            org TimerProgress version "0.1.0" {
              msg Begin(id: Id)
              actor Job keyed_by(id: Id) {
                state { done: Bool = false }
                on b: Begin from Client { schedule_timer Tick after 5m }
                on timer Tick { done = true }
              }
              verify V {
                bounds { Id: {"K1"} MaxWorldInputsPerKey: {1} }
                world_emit Client : Begin -> Job
                temporal Completes: eventually forall j in Job: j.done
              }
            }
            """;
        var spec = Parse(src);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(rep.Passed);
        Assert.Equal("TemporalLiveness", rep.FailureKind);
        Assert.Contains(rep.CounterexampleTrace!, s => s.Action.Contains("lost", StringComparison.Ordinal));

        spec = Parse(src.Replace("schedule_timer Tick", "schedule_reminder Tick").Replace("on timer Tick", "on reminder Tick"));
        rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed, $"{rep.FailureKind}: {rep.ViolatedProperty}");
    }

    private static VerificationReport VerifySource(string src)
    {
        var spec = Parse(src);
        return OrgModelChecker.Verify(spec, spec.Verifications[0]);
    }

    private const string SingletonProbe = """
        org Probe version "0.1.0" {
          __DECLS__
          msg Go(id: Id)
          actor P {
            state { bad: Bool = false }
            on g: Go from Client {
              __BODY__
            }
          }
          verify V {
            bounds { Id: {__IDS__} MaxWorldInputsPerKey: {1} }
            world_emit Client : Go -> P
            invariant NeverBad: always forall p in P: !p.bad
          }
        }
        """;

    [Theory]
    [InlineData("\"b:a\", \"a:b\"", "", "if g.id == size(\"a\", \"b\") { bad = true }")]
    [InlineData("\"zz\", \"Ok\"", "judge Screen(x: Str) {\n model: decision_tier(\"fast\")\n questions { risky: noul(\"risky\") }\n }",
        "let j = judge Screen(g.id)\n if g.id == j.status { bad = true }")]
    [InlineData("\"nope\", \"TRUE\"", "", "if g.id { bad = true }")]
    public void SymmetryReduction_IsOff_WhenTheEvaluatorCanTellIdsApart(string ids, string decls, string body)
    {
        var src = SingletonProbe.Replace("__IDS__", ids).Replace("__DECLS__", decls).Replace("__BODY__", body);
        var rep = VerifySource(src);
        Assert.False(rep.Passed);
        Assert.Equal("NeverBad", rep.ViolatedProperty);
        Assert.Empty(rep.Reductions ?? []);
    }

    [Fact]
    public void PartialOrderReduction_IsOff_WhenAHandlerRebindsTheKey()
    {
        const string src = """
            org Rebind version "0.1.0" {
              msg Boot(id: Id)
              msg Check(id: Id)
              msg Start(id: Id)
              msg Set(id: Id)
              msg Hold(id: Id)
              actor Worker keyed_by(id: Id) {
                state { flag: Bool = false  bad: Bool = false }
                on g: Boot from Client {
                  emit Check(g.id) -> Worker
                  id = "B"
                  emit Start(id) -> Worker
                }
                on s: Start from Worker {
                  id = "A"
                  emit Set(id) -> Worker
                }
                on s: Set from Worker { flag = true }
                on c: Check from Worker {
                  bad = flag
                  emit Hold(c.id) -> Worker
                }
              }
              verify V {
                bounds { Id: {"A", "B"} MaxWorldInputsPerKey: {1} SymmetryReduction: {false} }
                world_emit Client : Boot -> Worker
                invariant NeverBad: always forall w in Worker: !w.bad
              }
            }
            """;
        var rep = VerifySource(src);
        Assert.False(rep.Passed);
        Assert.Equal("NeverBad", rep.ViolatedProperty);
        Assert.Empty(rep.Reductions ?? []);
    }

    [Fact]
    public void Fingerprints_KeepIntAndDoubleValuesApart()
    {
        // State is not coerced: `r = s.n` stores an int, `r = s.x` a double. Both orders of the two inputs reach the
        // same state except for that kind, and only the int one overflows on `r + 1`; the states must not merge.
        const string src = """
            org NumericKinds version "0.1.0" {
              msg SetI(n: Int)
              msg SetF(x: Float)
              msg Bump(k: Int)
              actor P {
                state { r: Float = 0 }
                on s: SetI from CI { r = s.n }
                on s: SetF from CF { r = s.x }
                on b: Bump from CB { r = r + 1 }
              }
              verify V {
                bounds { n: {2147483647} x: {2147483647.0} k: {0} AutoDomains: {false} MaxWorldInputsPerKey: {1} MaxMailboxes: {3} }
                world_emit CF : SetF -> P
                world_emit CI : SetI -> P
                world_emit CB : Bump -> P
                invariant NonNegative: always forall p in P: p.r >= 0
              }
            }
            """;
        var rep = VerifySource(src);
        Assert.False(rep.Passed);
        Assert.Equal("ContractViolation", rep.FailureKind);
        Assert.StartsWith("EVAL_ERROR", rep.ViolatedProperty);
    }

    [Fact]
    public void Delivery_CoercesPayloadsToTheirDeclaredTypes_LikeTheRuntime()
    {
        // An Int emitted into a Float field arrives as a double at runtime, so 2000000000 + 2000000000 is 4e9. The
        // checker used to hand the raw int to the kernel, where the sum overflowed and failed the turn.
        const string src = """
            org IntIntoFloat version "0.1.0" {
              msg Seed(id: Id)
              msg Relay(id: Id, amount: Float)
              actor Source keyed_by(id: Id) {
                on s: Seed from Client { emit Relay(s.id, 2000000000) -> Sink }
              }
              actor Sink keyed_by(id: Id) {
                state { total: Float = 0.0 }
                on r: Relay from Source { total = r.amount + r.amount }
              }
              verify V {
                bounds { Id: {"K1"} MaxWorldInputsPerKey: {1} }
                world_emit Client : Seed -> Source
                invariant Big: always forall k in Sink: k.total == 0.0 || k.total == 4000000000.0
              }
            }
            """;
        var rep = VerifySource(src);
        Assert.True(rep.Passed, $"{rep.FailureKind}: {rep.ViolatedProperty}");
    }

    [Fact]
    public void AnIntBoundBeyondInt32_FailsAsARejectedPayload_InsteadOfBeingClamped()
    {
        // The bound used to be clamped to 2147483646 silently; the runtime rejects 3000000000 for an Int field.
        const string src = """
            org WideBound version "0.1.0" {
              msg In(id: Id, n: Int)
              actor A keyed_by(id: Id) {
                state { last: Int = 0 }
                on m: In from W { last = m.n }
              }
              verify V {
                bounds { Id: {"K1"} n: {3000000000} MaxWorldInputsPerKey: {1} }
                world_emit W : In -> A
                invariant Any: always forall a in A: a.last == a.last
              }
            }
            """;
        var rep = VerifySource(src);
        Assert.Equal("ContractViolation", rep.FailureKind);
        Assert.StartsWith("PAYLOAD_TYPE:", rep.ViolatedProperty);
    }
}