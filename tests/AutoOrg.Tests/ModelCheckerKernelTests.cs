using AutoOrg.Cli;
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

    [Fact]
    public void TypedSets_AreUnorderedButPreserveMemberTypesInStateAndReplay()
    {
        var spec = Parse("""
            org Tags
              msg Add(id: Id, n: Int)
              actor A[id: Id] {
                state { seen: Set<Float> = {} }
                on m: Add from Client { seen += m.n }
              }
              verify V {
                bounds { Id: {"K"} n: {1, 2} auto_domains: false max_world_inputs_per_key: 2 }
                input Client: Add -> A
                invariant Capacity: forall a in A: size(a.seen) <= 2
              }
            """);
        var verify = spec.Verifications.Single();
        var seen = new List<HashSet<object?>>();
        var result = OrgModelChecker.VerifyObservingInstances(spec, verify, false,
            (_, fields) => seen.Add(Assert.IsType<HashSet<object?>>(fields["seen"])));
        Assert.True(result.Passed, result.ViolatedProperty);
        Assert.Contains(seen, s => s.SetEquals([1d]));
        Assert.Contains(seen, s => s.SetEquals([2d]));
        var both = Assert.Single(seen, s => s.SetEquals([1d, 2d]));
        Assert.Equal("{1, 2}", TraceValue.Format(both));
        var json = ReplayValues.Write(both)!.ToJsonString();
        Assert.True(Assert.IsType<HashSet<object?>>(ReplayValues.Read(System.Text.Json.Nodes.JsonNode.Parse(json))).SetEquals(both));
        Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(spec, verify));
    }

    [Theory]
    [InlineData("1.5", "0")]
    [InlineData("0", "1.5")]
    [InlineData("0", "2147483648.0")]
    public void InvalidIntState_IsAnEvaluationError(string initial, string assignment)
    {
        var spec = Parse($$"""
            org InvalidState
              msg Go(id: Id)
              actor A[id: Id] {
                state { n: Int = 0 }
                on m: Go from Client { n = {{assignment}} }
              }
              verify V {
                input Client: Go -> A
                invariant Safe: forall a in A: a.n >= 0
              }
            """);
        // Exercise programmatically constructed IR as well as parsed assignments.
        var actor = spec.Actors.Single();
        spec = spec with { Actors = [actor with { StateFields = [new("n", "Int", AorgParser.ParseExpression(initial))] }] };
        var verify = spec.Verifications.Single();
        var result = OrgModelChecker.Verify(spec, verify);
        Assert.False(result.Passed);
        Assert.Contains("EVAL_ERROR", result.ViolatedProperty);
        Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(spec, verify));
    }

    internal const string FilteredTags = """
        org Registry
          msg Add(id: Id, tag: Str, serial: Int64)
          actor A[id: Id] {
            state { tags: Set<Str> = {} }
            on m: Add from Env { require non_empty(m.tag) tags += m.tag }
          }
          verify V {
            bounds { max_world_inputs_per_key: 3 max_mailboxes: 3 }
            input Env: Add -> A
            invariant Capacity: forall a in A: size(a.tags) <= 2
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
            org Collision
              msg Input(id: Id, value: Str)
              msg Output(id: Id, value: Int)
              actor A[id: Id] {
                state { hit: Bool = false }
                on m: Input from Env { hit = m.value == "" emit Output(m.id, 42) -> External }
              }
              verify V {
                bounds { auto_domains: false value: {"known"} }
                input Env: Input -> A
                invariant Safe: forall a in A: !a.hit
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
            org Keys
              msg Input(value: Int)
              actor A[value: Int] {
                state { hit: Bool = false }
                on m: Input from Env { hit = m.value != 2 }
              }
              verify V {
                bounds { {{bounds}} }
                input Env: Input -> A
                invariant Safe: forall a in A: !a.hit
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
            org Boundary
              msg Input(id: Id, x: Int)
              extern next(x: Int) -> Int ensures {{ensures}}
              actor A[id: Id] {
                state { hit: Bool = false }
                on m: Input from Env { let r = extern next(m.x) hit = m.x != 2147483647 && m.x + 1 < m.x }
              }
              verify V {
                bounds { max_world_inputs_per_key: 1 }
                input Env: Input -> A
                invariant Safe: forall a in A: !a.hit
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
        org Probe
          msg Input(id: Id, {{fields}})
          actor A[id: Id] {
            state { hit: Bool = false }
            on m: Input from Env { hit = {{condition}} }
          }
          verify V {
            bounds { Id: {"K1"} max_world_inputs_per_key: 1 {{bounds}} }
            input Env: Input -> A
            invariant Safe: forall a in A: !a.hit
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
            org Tags
              msg Add(id: Id, tag: Str)
              actor Registry[id: Id] {
                state { tags: Set<Str> = {} }
                on m: Add from Env { tags += m.tag }
              }
              verify V {
                bounds { max_world_inputs_per_key: 5 max_mailboxes: 5 }
                input Env: Add -> Registry
                invariant Capacity: forall r in Registry: size(r.tags) <= 4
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
            org Reports
              msg Input(id: Id, text: Str, first: Str, second: Str, third: Str)
              msg Report(id: Id, detail: Str)
              actor A[id: Id] {
                state { seen: Bool = false }
                on m: Input from Env {
                  emit Report(m.id, m.text) -> External
                  emit Report(m.id, m.first) -> External
                  seen = m.first != m.second && m.second != m.third && m.first != m.third
                }
              }
              verify V {
                bounds { max_states: 40 max_world_inputs_per_key: 1 }
                input Env: Input -> A
                invariant Never: forall a in A: !a.seen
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
            org Aliases
              msg Input(id: Id, x: Int)
              actor A[id: Id] {
                state { hit: Bool = false }
                on m: Input from Env { let y = m.x hit = {{condition}} let alias = y }
              }
              verify V {
                input Env: Input -> A
                invariant Safe: forall a in A: !a.hit
              }
            """);
        var result = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.StartsWith("EVAL_ERROR", result.ViolatedProperty);
        Assert.Contains(edge, result.CounterexampleTrace![0].Action);
    }

    [Fact]
    public void StateBudget_AppliesWithinOneWorldExpansion()
    {
        var spec = Probe(string.Join(", ", Enumerable.Range(1, 16).Select(i => $"b{i}: Bool")), "m.b1", "max_states: 100");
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
                org Questions
                  msg Check(id: Id)
                  judge Review(text: Str) {
                    model: decision_tier("fast")
                    questions { rating: {{question}} }
                  }
                  actor A[id: Id] {
                    state { done: Bool = false }
                    on m: Check from Env { let j = judge Review(m.id) done = true }
                  }
                  verify V {
                    bounds { max_states: 5 max_world_inputs_per_key: 1 }
                    input Env: Check -> A
                    invariant Idle: forall a in A: !a.done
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
            org Questions
              msg Check(id: Id)
              judge Review(text: Str) {
                model: decision_tier("fast")
                questions { first: noul("first") second: noul("second") third: noul("third") }
              }
              actor A[id: Id] {
                state { done: Bool = false }
                on m: Check from Env { let j = judge Review(m.id) done = true }
              }
              verify V {
                bounds { max_states: 5 max_world_inputs_per_key: 1 }
                input Env: Check -> A
                invariant Idle: forall a in A: !a.done
              }
            """);
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.Equal("StateLimitExceeded", report.FailureKind);
        Assert.Contains("Review", report.ViolatedProperty);
        Assert.Null(report.CounterexampleTrace);
    }

    private static string Pipeline(int cap = 1) => $$"""
        org KeyPipeline version "0.1.0"
          msg Start(id: Id, amount: Int)
          msg Step(id: Id, amount: Int)
          msg Done(id: Id, amount: Int)
          actor Intake[id: Id] {
            state { seen: Int = 0 }
            on s: Start from Client {
              seen = seen + 1
              emit Step(s.id, s.amount) -> Middle
            }
          }
          actor Middle[id: Id] {
            state { forwarded: Bool = false }
            on s: Step from Intake {
              forwarded = true
              emit Done(s.id, s.amount) -> Sink
            }
          }
          actor Sink[id: Id] {
            state { deliveries: Int = 0 }
            on d: Done from Middle { deliveries = deliveries + 1 }
          }
          verify V {
            bounds {
              Id: {"K1", "K2", "K3"}
              amount: {1, 2}
              max_mailboxes: 6
              max_world_inputs_per_key: {{cap}}
              __EXTRA__
            }
            input Client: Start -> Intake
            invariant OneDeliveryPerKey: forall s in Sink: s.deliveries <= __LIMIT__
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
        var full = RunPipeline("1", "symmetry_reduction: false partial_order_reduction: false", 2);
        var symmetric = RunPipeline("1", "partial_order_reduction: false", 2);
        var por = RunPipeline("1", "symmetry_reduction: false", 2);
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
        var full = RunPipeline(limit, "symmetry_reduction: false partial_order_reduction: false");
        var reduced = RunPipeline(limit, "partial_order_reduction: false");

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
        var full = RunPipeline(limit, "symmetry_reduction: false partial_order_reduction: false");
        var reduced = RunPipeline(limit, "symmetry_reduction: false");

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

        var withTemporal = Pipeline().Replace("__LIMIT__", "1").Replace("__EXTRA__", "symmetry_reduction: false")
            .Replace("invariant OneDeliveryPerKey", "temporal Settles: eventually forall s in Sink: s.deliveries >= 0\n            invariant OneDeliveryPerKey");
        spec = Parse(withTemporal);
        rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed);
        Assert.Empty(rep.Reductions ?? []);
    }

    [Fact]
    public async Task InvariantThatCannotBeEvaluated_IsViolated_ForTheKernelTheCheckerAndTheReplay()
    {
        // State remains finite, but the invariant's addition overflows, so evaluating its comparison fails.
        var big = new string('9', 308) + ".0";
        var bigger = new string('8', 308) + ".0";
        var src = $$"""
            org InfTotal version "1.0"
              msg Add(id: Id, amount: Float)
              actor Acc[id: Id] {
                state { total: Float = 0.0 }
                on p: Add from Ext { total = p.amount }
              }
              verify V {
                bounds { Id: {"K1"} amount: {{{big}}, {{bigger}}} auto_domains: false max_world_inputs_per_key: 2 }
                input Ext: Add -> Acc
                invariant NonNeg: forall x in Acc: x.total + x.total >= 0.0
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
    public void InvariantOverBuiltInEscalated_IsVerified_ButNotEnforcedByTheLiveGuard()
    {
        // The checker exposes `d.escalated`; the live guard sees stored fields only, so it used to roll back every
        // turn that satisfied `d.parked implies d.escalated`.
        const string src = """
            org EscInv version "1.0.0"
              msg Claim(id: Id)
              role Lead sla 1h timeout expire
              actor Desk[id: Id] {
                state { parked = false }
                on c: Claim from Client {
                  require !parked
                  parked = true
                  escalate Lead reason "over limit"
                }
              }
              verify Safety {
                input Client: Claim -> Desk
                invariant ParkedIsEscalated: forall d in Desk: d.parked implies d.escalated
              }
            """;
        var spec = Parse(src);
        Assert.True(OrgModelChecker.Verify(spec, spec.Verifications[0]).Passed);
        Assert.Contains(StaticAnalyzer.Analyze(spec), d => d.Code == "AORG037" && d.Severity == "WARNING" && d.Message.Contains("ParkedIsEscalated"));

        var actor = spec.Actors[0];
        var env = new OrgEnvelope("e1", "c1", "Client", "Desk", "Claim", new Dictionary<string, object?> { ["id"] = "K1" });
        var outcome = new OrgStepKernel(spec).BeginTurn(actor, "K1", ActorInstanceState.CreateInitial(actor), env).Advance();
        Assert.Equal(true, Assert.IsType<Committed>(outcome).NewState.Fields["parked"]);

        // An actor that declares its own `escalated` field is still guarded on that stored field.
        var own = Parse(src.Replace("state { parked = false }", "state { parked = false  escalated = false }"));
        Assert.DoesNotContain(StaticAnalyzer.Analyze(own), d => d.Code == "AORG037");
        var ownActor = own.Actors[0];
        var violation = Assert.IsType<ContractViolation>(new OrgStepKernel(own).BeginTurn(ownActor, "K1", ActorInstanceState.CreateInitial(ownActor), env).Advance());
        Assert.Equal("INVARIANT_VIOLATION", violation.Code);
    }

    [Fact]
    public void ReentrantTurn_KeepsEmitsMadeBeforeItYields_LikeTheRuntimeKernel()
    {
        // The kernel stages `emit` in the turn's outbox and flushes it at commit, even when the turn yielded at the
        // tool call in between. The old checker interpreter dropped such emits on the yield path, so this property
        // used to fail spuriously.
        const string src = """
            org ReentrantEmit version "0.1.0"
              msg Go(id: Id)
              msg Ping(id: Id)
              readonly tool Api {
                check(id: Id) -> Str
              }
              reentrant actor Worker[id: Id] {
                state { done: Bool = false }
                on g: Go from Client {
                  emit Ping(g.id) -> Counter
                  let r = call Api.check(g.id)
                  done = true
                }
              }
              actor Counter[id: Id] {
                state { pings: Int = 0 }
                on p: Ping from Worker { pings = pings + 1 }
              }
              verify V {
                bounds { Id: {"K1"} max_world_inputs_per_key: 1 }
                input Client: Go -> Worker
                invariant AtMostOnePing: forall c in Counter: c.pings <= 1
                temporal EveryGoPings: eventually forall c in Counter: c.pings == 1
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
            org FairSpin version "0.1.0"
              msg Kick(id: Id)
              msg Again(id: Id)
              msg Finish(id: Id)
              actor Spinner[id: Id] {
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
              actor Target[id: Id] {
                state { done: Bool = false }
                on f: Finish from Spinner { done = true }
              }
              verify V {
                bounds { Id: {"K1"} max_world_inputs_per_key: 1 }
                input Client: Kick -> Spinner
                temporal Finishes: eventually forall t in Target: t.done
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
            org TimerProgress version "0.1.0"
              msg Begin(id: Id)
              actor Job[id: Id] {
                state { done: Bool = false }
                on b: Begin from Client { timer Tick after 5m }
                on timer Tick { done = true }
              }
              verify V {
                bounds { Id: {"K1"} max_world_inputs_per_key: 1 }
                input Client: Begin -> Job
                temporal Completes: eventually forall j in Job: j.done
              }
            """;
        var spec = Parse(src);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(rep.Passed);
        Assert.Equal("TemporalLiveness", rep.FailureKind);
        Assert.Contains(rep.CounterexampleTrace!, s => s.Action.Contains("lost", StringComparison.Ordinal));

        spec = Parse(src.Replace("timer Tick", "reminder Tick"));
        rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed, $"{rep.FailureKind}: {rep.ViolatedProperty}");
    }

    private static VerificationReport VerifySource(string src)
    {
        var spec = Parse(src);
        return OrgModelChecker.Verify(spec, spec.Verifications[0]);
    }

    private const string SingletonProbe = """
        org Probe version "0.1.0"
          __DECLS__
          msg Go(id: Id)
          actor P {
            state { bad: Bool = false }
            on g: Go from Client {
              __BODY__
            }
          }
          verify V {
            bounds { Id: {__IDS__} max_world_inputs_per_key: 1 }
            input Client: Go -> P
            invariant NeverBad: forall p in P: !p.bad
          }
        """;

    [Fact]
    public void SymmetryReduction_IsOff_WhenAnOperationBuildsAnId()
    {
        var first = EffectContracts.Hash(["T.op", "a"]);
        var second = EffectContracts.Hash(["T.op", "b"]);
        SymmetryReduction_IsOff_WhenTheEvaluatorCanTellIdsApart($"\"{first}\", \"{second}\"", "",
            "if g.id == effect_hash(\"T.op\", \"b\") { bad = true }");
    }

    [Theory]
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
            org Rebind version "0.1.0"
              msg Boot(id: Id)
              msg Check(id: Id)
              msg Start(id: Id)
              msg Set(id: Id)
              msg Hold(id: Id)
              actor Worker[id: Id] {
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
                bounds { Id: {"A", "B"} max_world_inputs_per_key: 1 symmetry_reduction: false }
                input Client: Boot -> Worker
                invariant NeverBad: forall w in Worker: !w.bad
              }
            """;
        var rep = VerifySource(src);
        Assert.False(rep.Passed);
        Assert.Equal("NeverBad", rep.ViolatedProperty);
        Assert.Empty(rep.Reductions ?? []);
    }

    [Fact]
    public void FloatState_PromotesIntWritesBeforeSubsequentTurns()
    {
        // Both message types store the same double, so no input ordering overflows on `r + 1`.
        const string src = """
            org NumericKinds version "0.1.0"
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
                bounds { n: {2147483647} x: {2147483647.0} k: {0} auto_domains: false max_world_inputs_per_key: 1 max_mailboxes: 3 }
                input CF: SetF -> P
                input CI: SetI -> P
                input CB: Bump -> P
                invariant NonNegative: forall p in P: p.r >= 0
              }
            """;
        var rep = VerifySource(src);
        Assert.True(rep.Passed, rep.ViolatedProperty);
    }

    [Fact]
    public void Delivery_CoercesPayloadsToTheirDeclaredTypes_LikeTheRuntime()
    {
        // An Int emitted into a Float field arrives as a double at runtime, so 2000000000 + 2000000000 is 4e9. The
        // checker used to hand the raw int to the kernel, where the sum overflowed and failed the turn.
        const string src = """
            org IntIntoFloat version "0.1.0"
              msg Seed(id: Id)
              msg Relay(id: Id, amount: Float)
              actor Source[id: Id] {
                on s: Seed from Client { emit Relay(s.id, 2000000000) -> Sink }
              }
              actor Sink[id: Id] {
                state { total: Float = 0.0 }
                on r: Relay from Source { total = r.amount + r.amount }
              }
              verify V {
                bounds { Id: {"K1"} max_world_inputs_per_key: 1 }
                input Client: Seed -> Source
                invariant Big: forall k in Sink: k.total == 0.0 || k.total == 4000000000.0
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
            org WideBound version "0.1.0"
              msg In(id: Id, n: Int)
              actor A[id: Id] {
                state { last: Int = 0 }
                on m: In from W { last = m.n }
              }
              verify V {
                bounds { Id: {"K1"} n: {3000000000} max_world_inputs_per_key: 1 }
                input W: In -> A
                invariant Any: forall a in A: a.last == a.last
              }
            """;
        var rep = VerifySource(src);
        Assert.Equal("ContractViolation", rep.FailureKind);
        Assert.StartsWith("PAYLOAD_TYPE:", rep.ViolatedProperty);
    }

    private const string ResearchThenEscalate = """
        org EscSpend version "1.0.0"
          msg Ask(id: Id)
          role Lead sla 1h timeout expire
          readonly tool Search {
            cost_usd: 1.00
            query(q: Str) -> Str
          }
          agent Bot {
            model "chat-llm" turns 4
            tools Search
            receives Ask
            escalates Lead
            "Research, then escalate."
          }
          verify Cost {
            bounds { max_world_inputs_per_key: 1 }
            input Client: Ask -> Bot
            invariant Bound: correlation_cost <= __LIMIT__
          }
        """;

    [Theory]
    [InlineData("0.0", false)]
    [InlineData("4.0", false)]
    [InlineData("4.25", true)]
    public async Task VoluntaryEscalation_ChargesTheStepAndToolCallsOnEveryTurn(string limit, bool passes)
    {
        // One $0.25 step plus up to four $1.00 searches (all four turns) before giving up.
        var src = ResearchThenEscalate.Replace("__LIMIT__", limit, StringComparison.Ordinal);
        var rep = VerifySource(src);
        Assert.Equal(passes, rep.Passed);
        if (passes) return;
        var escalation = rep.CounterexampleTrace!.Select(s => s.Event).OfType<AgentEscalateEvent>().Single();
        Assert.Equal("voluntary", escalation.Reason);
        Assert.Equal(limit == "0.0" ? 0.0 : 4.0, escalation.ToolSpendUsd);
        // Four calls use every turn, so the runtime charges the step on the last call rather than a fifth response.
        var replay = await ReplayCounterexample(src, rep);
        Assert.True(replay.Reproduced, replay.Describe());
    }

    private static async Task<CounterexampleReplayResult> ReplayCounterexample(string src, VerificationReport rep)
    {
        var spec = AorgParser.Parse(src);
        return await CounterexampleReplayer.ReplayAsync(spec, CounterexampleScenario.FromReport(rep, spec.Name, null, src));
    }

    [Fact]
    public async Task VoluntaryEscalation_CountsAsAnAgentStep()
    {
        const string src = """
            org EscStep
              msg Ask(id: Id)
              role Lead sla 1h timeout expire
              agent Bot { model "m" turns 1 receives Ask escalates Lead "Escalate." }
              verify V {
                input Client: Ask -> Bot
                invariant Free: agent_steps <= 0
              }
            """;
        var rep = VerifySource(src);
        Assert.Equal("Free", rep.ViolatedProperty);
        var replay = await ReplayCounterexample(src, rep);
        Assert.True(replay.Reproduced, replay.Describe());
    }

    [Fact]
    public void GlobalSpendInvariants_DoNotCombineDifferentRequestsTallies()
    {
        // One request can make a $1.00 call and emit once ($1.25, one step), or emit twice without calls ($0.50, two
        // steps), but no single request does both. (Escalating after two calls costs $2.25 in one step.)
        var rep = VerifySource("""
            org Mixed version "1"
              msg Ask(id: Id)
              msg Reply(id: Id)
              role Lead sla 1h timeout expire
              readonly tool Search { query(q: Str) -> Str cost_usd: 1.00 }
              agent Bot { model "m" turns 2 tools Search receives Ask emits Reply -> External escalates Lead "x" }
              verify V {
                bounds { Id: {"K1"} max_agent_steps: 2 max_world_inputs_per_key: 2 }
                input Client: Ask -> Bot
                invariant CostlyIsShort: correlation_cost > 1.0 implies agent_steps <= 1
              }
            """);
        Assert.True(rep.Passed, rep.ViolatedProperty);
        Assert.True(rep.MaxObservedCostUsd > 1.0);
        Assert.Equal(2, rep.MaxObservedAgentSteps);
    }

    [Fact]
    public void GlobalSpendTemporal_HoldsOnceEveryRequestHasSpent()
    {
        var rep = VerifySource("""
            org Spends version "1"
              msg Go(id: Id)
              irreversible tool Pay { pay(id: Id) -> Str cost_usd: 0.30 }
              actor A[id: Id] {
                state { paid: Bool = false }
                on g: Go from Client { require !paid call Pay.pay(g.id) paid = true }
              }
              verify V {
                bounds { Id: {"K1"} max_world_inputs_per_key: 1 }
                input Client: Go -> A
                temporal Spent: eventually correlation_cost > 0
              }
            """);
        Assert.True(rep.Passed, rep.ViolatedProperty);
    }

    [Fact]
    public async Task Replay_IsInconclusiveWhenAnActorSpendsAfterAnotherRequestSpent()
    {
        // Each request pays $0.30, so no single request reaches $0.50; replay would sum both payments to $0.60.
        const string src = """
            org Spends version "1"
              msg Go(id: Id)
              irreversible tool Pay { pay(id: Id) -> Str cost_usd: 0.30 }
              actor A[id: Id] {
                state { paid: Bool = false }
                on g: Go from Client { require !paid call Pay.pay(g.id) paid = true }
              }
              verify V {
                bounds { Id: {"K1", "K2"} max_world_inputs_per_key: 1 }
                input Client: Go -> A
                temporal Costly: eventually correlation_cost > 0.50
              }
            """;
        var rep = VerifySource(src);
        Assert.Equal("Costly", rep.ViolatedProperty);
        var replay = await ReplayCounterexample(src, rep);
        Assert.Equal(ReplayVerdict.Inconclusive, replay.Verdict);
        Assert.Contains("after another request has spent", replay.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replay_IsInconclusiveWhenRequestsTogetherExceedOneRequestsStepCap()
    {
        var src = BudgetAcrossRequests.Replace("__BUDGET__", "", StringComparison.Ordinal)
            .Replace("__INPUTS__", "2", StringComparison.Ordinal)
            .Replace("max_agent_steps: 8", "max_agent_steps: 1", StringComparison.Ordinal);
        var rep = VerifySource(src);
        Assert.Equal("AtMostOneReply", rep.ViolatedProperty);
        var replay = await ReplayCounterexample(src, rep);
        Assert.Equal(ReplayVerdict.Inconclusive, replay.Verdict);
    }

    private const string BudgetAcrossRequests = """
        org BudgetScope version "1.0.0"
          msg Ask(id: Id)
          msg Reply(id: Id)
          role Lead sla 1h timeout expire
          __BUDGET__
          agent Bot {
            model "chat-llm" turns 1
            receives Ask
            emits Reply -> Desk
            escalates Lead
            "Reply once per request."
          }
          actor Desk[id: Id] {
            state { replies = 0 }
            on r: Reply from Bot { replies = replies + 1 }
          }
          verify Replies {
            bounds { max_agent_steps: 8 max_world_inputs_per_key: __INPUTS__ }
            input Client: Ask -> Bot
            invariant AtMostOneReply: forall d in Desk: d.replies <= 1
          }
        """;

    private const string PerRequestBudget = "budget PerRequest { max_usd_per_correlation: 0.30 on_exceeded: escalate(Lead) }";

    [Fact]
    public void Budget_DoesNotStopARequestBecauseOfAnotherRequestsSpend()
    {
        var rep = VerifySource(BudgetAcrossRequests.Replace("__INPUTS__", "2", StringComparison.Ordinal)
            .Replace("__BUDGET__", PerRequestBudget, StringComparison.Ordinal));
        Assert.Equal("AtMostOneReply", rep.ViolatedProperty);
        var emits = rep.CounterexampleTrace!.Select(s => s.Event).OfType<AgentEmitEvent>().ToList();
        Assert.Equal(2, emits.Count);
        Assert.False(emits[0].OtherRequestsSpent);
        Assert.True(emits[1].OtherRequestsSpent);
    }

    [Fact]
    public void GlobalSpendInvariants_CheckEachRequestsOwnTotal()
    {
        // Both requests reply, but each stays within its own $0.30 budget, so no single correlation exceeds $0.25.
        var rep = VerifySource(BudgetAcrossRequests.Replace("__INPUTS__", "2", StringComparison.Ordinal)
            .Replace("__BUDGET__", PerRequestBudget, StringComparison.Ordinal)
            .Replace("invariant AtMostOneReply: forall d in Desk: d.replies <= 1", "invariant PerRequest: correlation_cost <= 0.25 && agent_steps <= 1", StringComparison.Ordinal));
        Assert.True(rep.Passed, rep.ViolatedProperty);
        Assert.Equal(0.25, rep.MaxObservedCostUsd);
    }

    [Fact]
    public void Budget_StopsDeterministicallyWithinOneRequest()
    {
        var rep = VerifySource(BudgetAcrossRequests.Replace("__INPUTS__", "1", StringComparison.Ordinal)
            .Replace("__BUDGET__", "budget PerRequest { max_usd_per_correlation: 0.20 on_exceeded: halt }", StringComparison.Ordinal)
            .Replace("invariant AtMostOneReply: forall d in Desk: d.replies <= 1", "invariant NoReply: forall d in Desk: d.replies == 0", StringComparison.Ordinal));
        Assert.True(rep.Passed, rep.ViolatedProperty);
    }

    private const string Nagger = """
        org RemindLimit version "1.0.0"
          msg Start(id: Id)
          actor Nagger[id: Id] {
            state {
              started = false
              nags = 0
            }
            on s: Start from Client {
              require !started
              started = true
              reminder nag after 5m every 5m
            }
            on reminder nag { nags = nags + 1 }
          }
          verify NagSafety {
            input Client: Start -> Nagger
            __PROPERTY__
          }
        """;

    [Fact]
    public void RepeatTickLimit_IsReportedAsABoundAndInTheCertificate()
    {
        var spec = Parse(Nagger.Replace("__PROPERTY__", "invariant AtMostTwoNags: forall n in Nagger: n.nags <= 2", StringComparison.Ordinal));
        var rep = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.True(rep.Passed);
        Assert.Contains(rep.Warnings!, w => w.StartsWith("Bound: Repeating timers and reminders were limited to 2", StringComparison.Ordinal));
        var bounds = ProofCertifier.Certify(spec).Certificate!.Bounds.Single();
        Assert.Contains(bounds.LimitsHit!, l => l.Contains("max_repeat_ticks", StringComparison.Ordinal));
    }

    [Fact]
    public void RepeatTickLimit_FlagsALivenessStopItCaused()
    {
        var rep = VerifySource(Nagger.Replace("__PROPERTY__", "temporal ThreeNags: eventually forall n in Nagger: n.nags >= 3", StringComparison.Ordinal));
        Assert.Equal("ThreeNags", rep.ViolatedProperty);
        Assert.Contains(rep.Warnings!, w => w.Contains("scope limit suppressed further steps", StringComparison.Ordinal));
    }

    [Fact]
    public void RepeatTickLimit_FlagsAPendingResponseStopItCaused()
    {
        var rep = VerifySource(Nagger.Replace("__PROPERTY__", "temporal ThreeNags: forall n in Nagger: whenever n.started eventually n.nags >= 3", StringComparison.Ordinal));
        Assert.Equal("TemporalLiveness", rep.FailureKind);
        Assert.Contains(rep.Warnings!, w => w.Contains("scope limit suppressed further steps", StringComparison.Ordinal));
    }

    [Fact]
    public void AgentStepAndMailboxLimits_AreReportedAsBounds()
    {
        var steps = VerifySource(BudgetAcrossRequests.Replace("__BUDGET__", "", StringComparison.Ordinal)
            .Replace("turns 1", "turns 2", StringComparison.Ordinal)
            .Replace("invariant AtMostOneReply: forall d in Desk: d.replies <= 1", "invariant AtMostOneStep: agent_steps <= 1", StringComparison.Ordinal)
            .Replace("max_agent_steps: 8", "max_agent_steps: 1", StringComparison.Ordinal)
            .Replace("__INPUTS__", "2", StringComparison.Ordinal));
        Assert.True(steps.Passed);
        Assert.Contains(steps.Warnings!, w => w.StartsWith("Bound: Agent steps were limited to 1", StringComparison.Ordinal));

        var mailbox = VerifySource(Nagger.Replace("__PROPERTY__", "invariant Any: forall n in Nagger: n.nags >= 0", StringComparison.Ordinal)
            .Replace("input Client: Start -> Nagger", "bounds { max_mailboxes: 1 max_world_inputs_per_key: 2 }\n            input Client: Start -> Nagger", StringComparison.Ordinal));
        Assert.Contains(mailbox.Warnings!, w => w.StartsWith("Bound: Pending messages were limited to 1", StringComparison.Ordinal));
    }

    [Fact]
    public void RoleWithoutSla_TimesOutWithTheHostDefault()
    {
        var rep = VerifySource("""
            org NoSla version "1.0.0"
              msg Go(id: Id)
              approval Ok(id: Id) { prompt "ok?" }
              role Lead
              actor A[id: Id] {
                state { asked = false  done = false }
                on m: Go from Client {
                  require !asked
                  asked = true
                  assign Ok(id) -> Lead
                }
                on r: Ok from Lead { done = true }
              }
              verify V {
                input Client: Go -> A
                invariant NeverEscalates: forall a in A: !a.escalated
              }
            """);
        Assert.Equal("NeverEscalates", rep.ViolatedProperty);
        Assert.EndsWith("[host default timeout]", rep.CounterexampleTrace!.Last().Action, StringComparison.Ordinal);
    }

    [Fact]
    public void UnboundedResponseLassoWithMultipleParkedTurns_PreservesSuspensionOrderAndReplays()
    {
        // Only an unbounded `whenever ... eventually` response is declared (no `eventually forall` temporal),
        // so fair-cycle search must still preserve suspended-turn ordering for lasso closure and replay.
        const string failingSrc = """
            org ParkedResponseLoop version "1.0"
              msg First(id: Id)
              msg Second(id: Id)
              msg Seal(id: Id)
              msg Job(id: Id, repeat: Bool)
              readonly tool Probe { check(id: Id) -> Bool }
              reentrant actor A[id: Id] {
                state { sent: Int = 0 ready: Bool = false done: Bool = false }
                on f: First from Env { sent = sent + 1 emit Job(id, true) -> A }
                on s: Second from Env { sent = sent + 1 emit Job(id, false) -> A }
                on s: Seal from Env {
                  if sent == 2 { ready = true } else { done = true }
                }
                on j: Job from A {
                  call Probe.check(id)
                  if ready && j.repeat { emit Job(id, true) -> A } else { done = true }
                }
              }
              verify V {
                bounds { Id: {"K"} max_mailboxes: 1 max_world_inputs_per_key: 1 }
                input Env: First -> A
                input Env: Second -> A
                input Env: Seal -> A
                temporal Finishes: forall a in A: whenever a.ready eventually a.done
              }
            """;

        var spec = Parse(failingSrc);
        var verify = spec.Verifications.Single();
        Assert.Empty(verify.Temporals);
        Assert.True(verify.ChecksFairCycles);

        var report = OrgModelChecker.Verify(spec, verify);
        Assert.False(report.Passed);
        Assert.Equal("Finishes", report.ViolatedProperty);
        Assert.Equal("TemporalLiveness", report.FailureKind);
        Assert.NotNull(report.LoopStartIndex);
        Assert.NotNull(report.CounterexampleTrace);

        // Unroll the lasso for two full iterations and track the ordered suspended-turn queue.
        // Without preserveSuspensionOrder on ChecksFairCycles, the loop closes after swapping
        // the two parked turns, causing SuspendedIndex on iteration 2 to hit the wrong turn.
        var trace = report.CounterexampleTrace!;
        int loopStart = report.LoopStartIndex!.Value;
        var unrolled = trace.Take(loopStart)
            .Concat(trace.Skip(loopStart))
            .Concat(trace.Skip(loopStart))
            .ToList();
        var suspended = new List<TraceMessage>();
        List<bool>? loopStartOrder = null;
        int loopResumeCount = 0;
        for (int i = 0; i < unrolled.Count; i++)
        {
            if (i == loopStart)
                loopStartOrder = suspended.Select(m => (bool)m.Payload["repeat"]!).ToList();

            switch (unrolled[i].Event)
            {
                case ActorTurnEvent turn when turn.Outcome == TurnOutcome.Suspended:
                    suspended.Add(turn.Message);
                    break;
                case ActorResumeEvent resume:
                    Assert.True(resume.SuspendedIndex.HasValue);
                    int idx = resume.SuspendedIndex!.Value;
                    Assert.InRange(idx, 0, suspended.Count - 1);
                    var parked = suspended[idx];
                    Assert.Equal(resume.Message.MsgType, parked.MsgType);
                    Assert.Equal(resume.Message.Payload["repeat"], parked.Payload["repeat"]);
                    suspended.RemoveAt(idx);
                    if (resume.Outcome == TurnOutcome.Suspended)
                        suspended.Add(resume.Message);
                    if (i >= loopStart) loopResumeCount++;
                    break;
            }

            if (i == trace.Count - 1)
                Assert.Equal(loopStartOrder, suspended.Select(m => (bool)m.Payload["repeat"]!).ToList());
        }
        Assert.True(loopResumeCount >= 2);
        Assert.Equal(loopStartOrder, suspended.Select(m => (bool)m.Payload["repeat"]!).ToList());

        // Passing counterpart: once Job no longer re-enqueues itself, both parked turns drain and satisfy the response.
        var passingSpec = Parse(failingSrc.Replace(
            "if ready && j.repeat { emit Job(id, true) -> A } else { done = true }",
            "done = true",
            StringComparison.Ordinal));
        var passing = OrgModelChecker.Verify(passingSpec, passingSpec.Verifications.Single(), failOnVacuity: true);
        Assert.True(passing.Passed);
        Assert.True(passing.Coverage!.TriggerCounts["Finishes"] > 0);
    }
}