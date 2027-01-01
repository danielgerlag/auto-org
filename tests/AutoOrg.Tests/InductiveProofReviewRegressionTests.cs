using AutoOrg.Core;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>
/// Specs that an independent soundness review showed were reported PROVED although the runtime can break them.
/// Each must now come back as something other than proven (VIOLATED, UNSUPPORTED or UNDISCHARGED).
/// </summary>
public sealed class InductiveProofReviewRegressionTests
{
    [SmtSolverFact]
    public void UserInvariantNameCannotReplaceGeneratedCandidate()
    {
        var spec = AorgParser.Parse("""
            org Candidates
              msg Arm(id: Id)
              msg Go(id: Id)
              actor A[id: Id] {
                state { never: Bool = false x: Int = 0 }
                on a: Arm from Client { x = 5 }
                on g: Go from Client { require x > 0 x = 3 }
              }
              verify V { invariant cand0: forall a in A: a.x != 5 }
            """);
        var obligation = Assert.Single(InductiveInvariantProver.Prove(spec).Obligations);
        Assert.Equal("A.cand0", obligation.Subject);
        Assert.Equal(InductionStatus.Violated, obligation.Status);
    }

    [SmtSolverFact]
    public void SetInsertionPreservesNonnegativeCardinality()
    {
        var spec = AorgParser.Parse("""
            org SetSize
              msg Tag(id: Id, tag: Str)
              actor A[id: Id] {
                state { tags: Set<Str> = {} }
                on t: Tag from Client { tags += t.tag }
              }
              verify V { invariant NonNegative: forall a in A: size(a.tags) >= 0 }
            """);
        Assert.Equal(InductionStatus.Proved, Assert.Single(InductiveInvariantProver.Prove(spec).Obligations).Status);
    }

    [SmtSolverFact]
    public void TranslationValidationKeepsToolResultsWithTheirRequests()
    {
        var spec = AorgParser.Parse("""
            org ToolResults
              msg Go(id: Id)
              readonly tool Lookup { count(id: Id) -> Int label(id: Id) -> Str }
              actor A[id: Id] {
                state { tags: Set<Str> = {} n: Int = 0 }
                on m: Go from Client {
                  if size(tags) > 1 { let c = call Lookup.count(id) }
                  else { let l = call Lookup.label(id) }
                }
              }
              verify V {
                input Client: Go -> A
                invariant Zero: forall a in A: a.n == 0
              }
            """);
        var obligation = Assert.Single(InductiveInvariantProver.Prove(spec).Obligations);
        Assert.Equal(InductionStatus.Proved, obligation.Status);
        Assert.NotNull(obligation.Validation);
        Assert.Equal(0, obligation.Validation.Mismatches);
        Assert.True(obligation.FuzzValidated);
    }

    [SmtSolverTheory]
    [InlineData("Int", "0", false, false)]
    [InlineData("Bool", "false", false, false)]
    [InlineData("Int", "0", true, false)]
    [InlineData("Bool", "false", true, false)]
    [InlineData("Int", "0", false, true)]
    public void InductionRejectsReadsOfNonTextRoleTaskKeys(string type, string value, bool timeout, bool singleton)
    {
        var handler = timeout ? "on timeout r: Check" : "on r: Check from Lead";
        var startField = singleton ? "context" : "key";
        var spec = AorgParser.Parse($$"""
            org Review
              msg Start({{startField}}: {{type}})
              role Lead sla 1h timeout expire
              approval Check(context: {{type}}) { prompt "Review" }
              actor Reviewer[key: {{type}}] {
                state { stable: Bool = true recorded: Bool = false }
                on m: Start from Client { assign Check(m.{{startField}}) -> Lead }
                {{handler}} { recorded = r.key == {{value}} }
              }
              verify V {
                input Client: Start -> Reviewer
                invariant Stable: forall a in Reviewer: a.stable
              }
            """);
        var obligation = Assert.Single(InductiveInvariantProver.Prove(spec).Obligations);
        Assert.Equal(InductionStatus.Unsupported, obligation.Status);
        Assert.Contains("opaque routing string", obligation.Detail);
    }

    [SmtSolverFact]
    public void WitnessReplay_UsesTheSameSolverSelectedTunableOnEveryTurn()
    {
        var spec = AorgParser.Parse("""
            org Tuning
              msg Input(id: Id)
              decision Level(enabled: Bool) -> Float first {
                !enabled => tunable(0.0, 0.0..0.1)
                else => tunable(0.0, 0.0..1.0)
              }
              actor A[id: Id] {
                state { armed: Bool = false hit: Bool = false }
                on m: Input from Env {
                  let r = Level(true)
                  hit = armed && r > 0.5
                  armed = r > 0.5
                }
              }
              verify V { invariant Safe: forall a in A: !a.hit }
            """);
        var result = Assert.Single(InductiveInvariantProver.Prove(spec, new() { BmcDepth = 2 }).Obligations);
        Assert.True(result.Status == InductionStatus.Violated, result.Detail);
        Assert.Equal(2, result.Trace!.Count);
        Assert.Contains(result.Trace[1].StateAfter, field => field.Name == "hit" && field.Value == "true");
    }

    [SmtSolverFact]
    public void ReplayFillsUnusedUnsupportedFields_WithoutLosingTheViolation()
    {
        var spec = AorgParser.Parse(ModelCheckerKernelTests.FilteredTags);
        var result = Assert.Single(InductiveInvariantProver.Prove(spec).Obligations);
        Assert.Equal(InductionStatus.Violated, result.Status);
        Assert.Equal(3, result.Trace!.Count);
        Assert.All(result.Trace, step => Assert.Contains(step.Message, m => m.Name == "m.serial" && long.TryParse(m.Value, out _)));
        // With only one bounded tag, certification must still reject the unbounded violation.
        var narrow = AorgParser.Parse(ModelCheckerKernelTests.FilteredTags.Replace(
            "bounds {", "bounds { auto_domains: false tag: {\"one\"}"));
        Assert.True(OrgModelChecker.Verify(narrow, narrow.Verifications.Single()).Passed);
        Assert.NotNull(ProofCertifier.Certify(narrow, "induction").FailedInduction);
    }

    [SmtSolverFact]
    public void NumericStrings_ProduceConcreteWitnessesWithinTheRequestedLength()
    {
        var spec = AorgParser.Parse("""
            org Numeric
              msg Input(id: Id, x: Str)
              actor A[id: Id] {
                state { hit: Bool = false }
                on m: Input from Env { hit = len(m.x) == 1 && m.x > 7 }
              }
              verify V {
                bounds { auto_domains: false x: {"0"} }
                input Env: Input -> A
                invariant Safe: forall a in A: !a.hit
              }
            """);
        var result = Assert.Single(InductiveInvariantProver.Prove(spec).Obligations);
        Assert.Equal(InductionStatus.Violated, result.Status);
        var x = Assert.Single(result.Trace!).Message.Single(m => m.Name == "m.x").Value.Trim('"');
        Assert.Single(x);
        Assert.True(ExprEvaluator.ToDouble(x) > 7);
        Assert.False(ProofCertifier.Certify(spec, "induction").Passed);
    }

    [SmtSolverFact]
    public void StringLengths_AreConsistentAcrossCallsAndLiteralEquality()
    {
        var spec = AorgParser.Parse("""
            org Lengths
              msg Input(id: Id, text: Str)
              actor A[id: Id] {
                state { hit: Bool = false }
                on m: Input from Env {
                  hit = (m.text == "ok" && len(m.text) != 2) ||
                        (is_empty(m.text) && size(m.text) != 0) ||
                        (m.text != "" && count(m.text) == 0) ||
                        len(m.text) != size(m.text)
                }
              }
              verify V { invariant Safe: forall a in A: !a.hit }
            """);
        var result = Assert.Single(InductiveInvariantProver.Prove(spec).Obligations);
        Assert.True(result.Holds, result.Detail);
    }

    [SmtSolverFact]
    public void WitnessReplay_UsesOnlyTheTakenExternBranchAndConcreteStrings()
    {
        var spec = AorgParser.Parse("""
            org Concrete
              msg Input(id: Id, text: Str)
              extern read(x: Int) -> Int ensures result == x
              actor A[id: Id] {
                state { hit: Bool = false }
                on m: Input from Env {
                  if len(m.text) == 3 {
                    let answer = extern read(7)
                    hit = answer == 7
                  } else {
                    let other = extern read(8)
                    hit = other == 7
                  }
                }
              }
              verify V { invariant Safe: forall a in A: !a.hit }
            """);
        var result = Assert.Single(InductiveInvariantProver.Prove(spec, new() { BmcDepth = 1 }).Obligations);
        Assert.Equal(InductionStatus.Violated, result.Status);
        var step = Assert.Single(result.Trace!);
        Assert.Equal("7", Assert.Single(step.Effects).Value);
        Assert.Equal(3, step.Message.Single(m => m.Name == "m.text").Value.Trim('"').Length);
        Assert.Equal("true", Assert.Single(step.StateAfter).Value);
    }

    [SmtSolverFact]
    public void AbstractStringParsingWitness_IsNotReportedAsARealBug()
    {
        var spec = AorgParser.Parse("""
            org Parsing
              msg Input(id: Id, text: Str)
              actor A[id: Id] {
                state { hit: Bool = false }
                on m: Input from Env { hit = len(m.text) == 1 && m.text > 100 }
              }
              verify V { invariant Safe: forall a in A: !a.hit }
            """);
        var result = Assert.Single(InductiveInvariantProver.Prove(spec).Obligations);
        Assert.False(result.Holds);
        Assert.NotEqual(InductionStatus.Violated, result.Status);
        Assert.Null(result.Trace);
    }

    public static TheoryData<string, string, string> FalseProofs => new()
    {
        {
            // `||` short-circuits: `m.n + 1` (which would overflow) is never evaluated when n == int.MaxValue.
            "short-circuit overflow", "D.NotMax", """
            org ShortCircuit version "1.0.0"
              msg In(id: Id, n: Int)
              msg Out(v: Int)
              actor A[id: Id] {
                state { done: Bool = false }
                on m: In from Ext {
                  require m.n == 2147483647 || m.n + 1 > 0
                  emit Out(m.n) -> External
                }
              }
              domain D { actors: [A] exports: [Out] guarantee NotMax: forall o in Out: o.v != 2147483647 }
            """
        },
        {
            // `first` never evaluates later rows once an earlier row matches.
            "decision row overflow", "D.NotMax", """
            org RowGuard version "1.0.0"
              msg In(id: Id, n: Int)
              msg Out(v: Int)
              decision Next(x: Int) -> Int first {
                x == 2147483647 => 0
                else => x + 1
              }
              actor A[id: Id] {
                state { done: Bool = false }
                on m: In from Ext {
                  let r = Next(m.n)
                  emit Out(m.n) -> External
                }
              }
              domain D { actors: [A] exports: [Out] guarantee NotMax: forall o in Out: o.v != 2147483647 }
            """
        },
        {
            // Decision arguments beyond the declared parameters are never evaluated.
            "extra decision argument", "D.NotMax", """
            org ExtraArg version "1.0.0"
              msg In(id: Id, n: Int)
              msg Out(v: Int)
              decision Id1(x: Int) -> Int first {
                else => x
              }
              actor A[id: Id] {
                state { done: Bool = false }
                on m: In from Ext {
                  let r = Id1(m.n, m.n + 1)
                  emit Out(r) -> External
                }
              }
              domain D { actors: [A] exports: [Out] guarantee NotMax: forall o in Out: o.v != 2147483647 }
            """
        },
        {
            // Math.Round(score, 6) moves large scores by far more than 1e-6.
            "utility rounding", "D.Exact", """
            org BigScore version "1.0.0"
              msg In(id: Id)
              msg Out(r: Float)
              decision Score(a: Int) -> Float utility {
                maximize 9781603789786624.0 * linear(a, 0.0..1.0)
              }
              actor A[id: Id] {
                state { done: Bool = false }
                on m: In from Ext {
                  let r = Score(1)
                  emit Out(r) -> External
                }
              }
              domain D { actors: [A] exports: [Out] guarantee Exact: forall o in Out: o.r == 9781603789786624.0 }
            """
        },
        {
            // A missing emit argument leaves the field absent (null) at runtime.
            "missing emit argument", "D.Typed", """
            org MissingArg version "1.0.0"
              msg In(id: Id)
              msg Out(id: Id, ok: Bool)
              actor A[id: Id] {
                state { done: Bool = false }
                on m: In from Ext { emit Out(m.id) -> External }
              }
              domain D { actors: [A] exports: [Out] guarantee Typed: forall o in Out: o.ok == true || o.ok == false }
            """
        },
        {
            // A string emitted into an Int field made the consumer's assumption vacuous (`is_empty` of an Int is false).
            "ill-typed emit makes assumption vacuous", "DC.AlwaysOk", """
            org IllTyped version "1.0.0"
              msg Go(id: Id)
              msg Mid(id: Id, n: Int)
              msg Res(ok: Bool)
              actor P[id: Id] {
                state { done: Bool = false }
                on g: Go from Ext { emit Mid(g.id, "") -> C }
              }
              actor C[id: Id] {
                state { done: Bool = false }
                on m: Mid from P { emit Res(false) -> External }
              }
              domain DP { actors: [P] exports: [Mid] guarantee Blank: forall o in Mid: is_empty(o.n) }
              domain DC {
                actors: [C]
                imports: [Mid]
                exports: [Res]
                assume Blank2: forall m in Mid: is_empty(m.n)
                guarantee AlwaysOk: forall r in Res: r.ok
              }
            """
        },
        {
            // An actor named like a role can send ApprovalGranted with any payload.
            "role/actor name collision", "D.FromLead", """
            org Collide version "1.0.0"
              msg Go(id: Id)
              msg ApprovalGranted(id: Id, role: Str, payload_hash: Hash)
              msg Out(role: Str)
              role Lead sla 4h timeout expire
              actor Lead[id: Id] {
                state { done: Bool = false }
                on g: Go from Ext { emit ApprovalGranted(g.id, "Intruder", "h") -> Gate }
              }
              actor Gate[id: Id] {
                state { done: Bool = false }
                on a: ApprovalGranted from Lead { emit Out(a.role) -> External }
              }
              domain D { actors: [Gate] exports: [Out] guarantee FromLead: forall o in Out: o.role == "Lead" }
            """
        },
        {
            // Set-typed message fields are delivered as JSON lists, not sets.
            "set-typed payload field", "DC.HasX", """
            org SetMat version "1.0.0"
              msg Go(id: Id)
              msg Mid(id: Id, tags: Set<Str>)
              msg Out(id: Id, tags: Set<Str>)
              actor P[id: Id] {
                state { done: Bool = false }
                on g: Go from Ext { emit Mid(g.id, {"a"}) -> C }
              }
              actor C[id: Id] {
                state { s: Set<Str> = {"x"} }
                on m: Mid from P {
                  s = m.tags
                  s += "x"
                  emit Out(m.id, s) -> External
                }
              }
              domain DC { actors: [C] exports: [Out] guarantee HasX: forall o in Out: "x" in o.tags }
            """
        },
        {
            // A raw outbox contract can observe a boxed int before delivery promotes it.
            "int emitted as float", "DC.Positive", """
            org FloatNeg version "1.0.0"
              msg Go(id: Id)
              msg Mid(id: Id, v: Float)
              actor P[id: Id] {
                state { done: Bool = false }
                on g: Go from Ext { emit Mid(g.id, 0 - 2147483647 - 1) -> External }
              }
              domain DC { actors: [P] exports: [Mid] guarantee Positive: forall o in Mid: -o.v > 0.0 }
            """
        },
        {
            // Evaluating `o.v + 1` overflows (throws) at int.MaxValue, so the predicate does not hold there.
            "overflow inside a predicate", "D.Grows", """
            org PredOverflow version "1.0.0"
              msg In(id: Id, n: Int)
              msg Out(v: Int)
              actor A[id: Id] {
                state { done: Bool = false }
                on m: In from Ext { emit Out(m.n) -> External }
              }
              domain D { actors: [A] exports: [Out] guarantee Grows: forall o in Out: o.v + 1 > o.v }
            """
        },
        {
            // Found by the differential fuzzer (with lazy-evaluation guards disabled): an overflow in the unevaluated
            // consequent of I1 must not make I1 (a hypothesis for I2) stronger than it is.
            "overflow in an unevaluated invariant consequent", "A.I2", """
            org LazyInvariant version "1.0.0"
              msg In(id: Id)
              actor A[id: Id] {
                state { x: Int = 0 y: Int = 0 b: Bool = false s: Str = "A" tags: Set<Str> = {} }
                on m: In from Ext { tags += s }
              }
              verify V {
                invariant I1: forall a in A: (max(a.x, a.y) == 2) implies ((size(a.tags) + 1) >= (51 - (0 - 2147483647 - 1)))
                invariant I2: forall a in A: ("A" in a.tags) implies a.b
              }
            """
        },
        {
            // I1: an actor listed under `agents:` counted as a covered sender, but its emits were never checked.
            "actor listed under agents:", "C.LastPos", """
            org AgMix version "1.0.0"
              msg Go(id: Id, v: Int)
              msg Mid(id: Id, v: Int)
              actor P[id: Id] {
                state { done: Bool = false }
                on g: Go from Ext { emit Mid(g.id, g.v) -> C }
              }
              actor C[id: Id] {
                state { last: Int = 1 }
                on m: Mid from P { last = m.v }
              }
              domain DP { agents: [P] exports: [Mid] guarantee Pos: forall o in Mid: o.v > 0 }
              domain DC { actors: [C] imports: [Mid] assume Pos2: forall m in Mid: m.v > 0 }
              verify V { invariant LastPos: forall c in C: c.last > 0 }
            """
        },
        {
            // I1: an agent sharing an actor's name is a sender the domain vouches for; only the actor was checked.
            "actor/agent name collision", "C.LastPos", """
            org Collide2 version "1.0.0"
              msg Go(id: Id, v: Int)
              msg Mid(id: Id, v: Int)
              role Boss sla 4h timeout expire
              actor P[id: Id] {
                state { done: Bool = false }
                on g: Go from Ext { emit Mid(g.id, 1) -> C }
              }
              agent P {
                model "x" turns 2
                receives Go
                emits Mid -> C
                escalates Boss
                "x"
              }
              actor C[id: Id] {
                state { last: Int = 1 }
                on m: Mid from P { last = m.v }
              }
              domain DP { actors: [P] exports: [Mid] guarantee Pos: forall o in Mid: o.v > 0 }
              domain DC { actors: [C] imports: [Mid] assume Pos2: forall m in Mid: m.v > 0 }
              verify V { invariant LastPos: forall c in C: c.last > 0 }
            """
        },
        {
            // I3: Double values are doubles at runtime, and `==` has a 1e-9 tolerance (not transitive).
            "Double equality is not transitive", "D.Same", """
            org DoubleEq version "1.0.0"
              msg Put(id: Id, v: Double, w: Double, u: Double)
              msg Out(a: Double, c: Double)
              actor A[id: Id] {
                state { done: Bool = false }
                on p: Put from Ext {
                  require p.v == p.w && p.w == p.u
                  emit Out(p.v, p.u) -> External
                }
              }
              domain D { actors: [A] exports: [Out] guarantee Same: forall o in Out: o.a == o.c }
            """
        },
        {
            // I3: Decimal values are decoded to doubles too.
            "Decimal equality is not transitive", "D.Same", """
            org DecimalEq version "1.0.0"
              msg Put(id: Id, v: Decimal, w: Decimal, u: Decimal)
              msg Out(a: Decimal, c: Decimal)
              actor A[id: Id] {
                state { done: Bool = false }
                on p: Put from Ext {
                  require p.v == p.w && p.w == p.u
                  emit Out(p.v, p.u) -> External
                }
              }
              domain D { actors: [A] exports: [Out] guarantee Same: forall o in Out: o.a == o.c }
            """
        },
        {
            // I3: Int64 values beyond the int range are longs that compare through doubles (2^53 + 1 == 2^53),
            // while their string forms differ.
            "Int64 compares through doubles", "D.Member", """
            org LongEq version "1.0.0"
              msg Put(id: Id, v: Int64, w: Int64)
              msg Out(ok: Bool)
              actor A[id: Id] {
                state { done: Bool = false }
                on p: Put from Ext {
                  require p.v == p.w
                  emit Out(p.w in {p.v}) -> External
                }
              }
              domain D { actors: [A] exports: [Out] guarantee Member: forall o in Out: o.ok }
            """
        },
        {
            // I4: an infinite emitted value makes the guarantee's evaluation fail.
            "infinite emitted value", "D.NonNeg", """
            org InfEmit version "1.0.0"
              msg Add(id: Id, amount: Float)
              msg Out(v: Float)
              actor A[id: Id] {
                state { done: Bool = false }
                on p: Add from Ext {
                  require p.amount >= 0.0
                  emit Out(p.amount + p.amount) -> External
                }
              }
              domain D { actors: [A] exports: [Out] guarantee NonNeg: forall o in Out: o.v >= 0.0 }
            """
        },
        {
            // I4: a string that does not parse as a number fails numeric evaluation.
            "non-numeric string as a number", "Acc.Numeric", """
            org StrNum version "1.0.0"
              msg Rename(id: Id, name: Str)
              actor Acc[id: Id] {
                state { s: Str = "0" }
                on p: Rename from Ext { s = p.name }
              }
              verify V { invariant Numeric: forall x in Acc: max(x.s, 1.0) >= 1.0 }
            """
        },
        {
            // I4: a Bool is never a numeric operand.
            "bool as a number", "D.Big", """
            org BoolNum version "1.0.0"
              msg In(id: Id, flag: Bool)
              msg Out(f: Bool)
              actor A[id: Id] {
                state { done: Bool = false }
                on m: In from Ext { emit Out(m.flag) -> External }
              }
              domain D { actors: [A] exports: [Out] guarantee Big: forall o in Out: max(o.f, 1.0) >= 1.0 }
            """
        },
    };

    [ExternalZ3Theory]
    [MemberData(nameof(FalseProofs))]
    public void ReviewedFalseProofs_AreNoLongerReportedProved(string scenario, string subject, string source)
    {
        var report = InductiveInvariantProver.Prove(AorgParser.Parse(source));
        var ob = Assert.Single(report.Obligations, o => o.Subject == subject);
        Assert.False(ob.Holds, $"{scenario}: {ob.Status} {ob.Detail}");
        Assert.False(report.Passed, scenario);
    }

    [Theory]
    [InlineData(1e16)]
    [InlineData(100.0)]
    [InlineData(1e-9)]
    [InlineData(-2147483648.0)]
    [InlineData(1.5e-300)]
    [InlineData(1.7976931348623157e308)]
    public void SuggestedLemmaLiterals_ParseBackToTheSameDouble(double value)
    {
        // Found by the differential fuzzer: lemmas printed `1E+16`, which .aorg cannot parse, and whole doubles
        // printed without a '.', which re-parse as Int literals with different (checked int) semantics.
        var printed = AorgExprPrinter.Print(new BinaryExpr(">=", new IdentExpr("v"), new LiteralExpr(value)));
        var parsed = Assert.IsType<BinaryExpr>(AorgParser.ParseExpression(printed));
        var lit = parsed.Right is UnaryExpr { Op: "-", Operand: LiteralExpr inner } ? -(double)inner.Value! : (double)((LiteralExpr)parsed.Right).Value!;
        Assert.Equal(value, lit);
    }

    [Fact]
    public void DomainMembersOfTheWrongKind_AndActorAgentNameCollisions_AreRejected()
    {
        const string src = """
            org Members version "1.0.0"
              msg Go(id: Id)
              role Boss sla 4h timeout expire
              actor P[id: Id] { state { done: Bool = false } on g: Go from Ext { done = true } }
              actor Q[id: Id] { state { done: Bool = false } on g: Go from Ext { done = true } }
              agent Q {
                model "x" turns 2
                receives Go
                escalates Boss
                "x"
              }
              agent W {
                model "x" turns 2
                receives Go
                escalates Boss
                "x"
              }
              domain D { actors: [W] agents: [P] }
            """;
        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src)).Where(d => d.Code == "AORG023").Select(d => d.Message).ToList();
        Assert.Contains(diags, m => m.Contains("'Q' is declared as both an actor and an agent", StringComparison.Ordinal));
        Assert.Contains(diags, m => m.Contains("lists agent 'W' under `actors:`", StringComparison.Ordinal));
        Assert.Contains(diags, m => m.Contains("lists actor 'P' under `agents:`", StringComparison.Ordinal));
    }

    [SmtSolverFact]
    public void IntegerDefaultInFloatState_CanCertifyUnboundedSafety()
    {
        const string source = """
            org Test version "1.0"
              msg Ping(id: Id, b: Bool)
              actor A[id: Id] {
                state { f: Float = 2147483647 n: Int = 0 }
                on p: Ping from Client { n = n + 1 }
              }
              verify V {
                bounds { Id: {"K"} max_world_inputs_per_key: 1 }
                input Client: Ping -> A
                invariant Safe: forall a in A: a.f >= 0 && (a.n < 2 || a.f + 1 > 0)
              }
              assurance Production { require unbounded safety }
            """;
        var spec = AorgParser.Parse(source);
        Assert.Empty(InductionFuzzFragment.OutsideReasons(spec));
        Assert.True(OrgModelChecker.Verify(spec, spec.Verifications.Single()).Passed);
        var wider = AorgParser.Parse(source.Replace("max_world_inputs_per_key: 1", "max_world_inputs_per_key: 2"));
        Assert.True(OrgModelChecker.Verify(wider, wider.Verifications.Single()).Passed);

        foreach (var safe in new[] { source, source.Replace("2147483647", "2147483647.0"), source.Replace("+ 1 >", "+ 1.0 >") })
        {
            var result = ProofCertifier.Certify(AorgParser.Parse(safe), "induction");
            Assert.True(result.Passed, string.Join("; ", result.Failures));
            Assert.Contains(result.Certificate!.Properties, p => p.IsValidatedUnboundedProof);
        }
    }

    [ExternalZ3Theory]
    [InlineData("Double", "0 - 2147483647 - 1", "abs(a.f) >= 0")]
    [InlineData("Decimal", "0 - 2147483647 - 1", "min(a.f, 0) - 1 < 0")]
    [InlineData("Float", "2147483646 + 1", "1 + max(a.f, 0) > 0")]
    [InlineData("Float", "0 - 2147483647 - 1", "1 - (-a.f) < 0")]
    public void ComputedIntDefaults_ArePromotedBeforeNumericOperations(string type, string initial, string predicate)
    {
        var spec = AorgParser.Parse($$"""
            org Numeric version "1.0"
              msg Go(id: Id)
              actor A[id: Id] {
                state { f: {{type}} = {{initial}} done: Bool = false }
                on g: Go from Client { done = true }
              }
              verify V { invariant Safe: forall a in A: {{predicate}} }
            """);
        var result = Assert.Single(InductiveInvariantProver.Prove(spec).Obligations);
        Assert.True(result.Holds, result.Detail);
    }

    [SmtSolverFact]
    public void IntegerAssignment_IsPromotedWithinTheTurnAndAcrossTurns()
    {
        var spec = AorgParser.Parse("""
            org Copy version "1.0"
              msg Go(id: Id, copy: Bool)
              actor A[id: Id] {
                state { f: Double = 2147483647 g: Float = 0.0 }
                on m: Go from Client { if m.copy { f = 2147483647 g = f + 1 } }
              }
              verify V { invariant Safe: forall a in A: a.g >= 0 && a.g + 1 > 0 }
            """);
        var result = Assert.Single(InductiveInvariantProver.Prove(spec).Obligations);
        Assert.True(result.Holds, result.Detail);
    }

    [SmtSolverFact]
    public void MixedResults_ReachEffectPredicatesAndRawMessageContracts()
    {
        var spec = AorgParser.Parse("""
            org Contracts version "1.0"
              msg Go(id: Id, b: Bool)
              msg Mid(id: Id, n: Float)
              msg Out(n: Float)
              irreversible tool Bank { pay(id: Id) -> Str }
              decision Pick(f: Float, b: Bool) -> Float first {
                b => f
                else => 0.0
              }
              actor A[id: Id] {
                state { f: Float = 2147483647 }
                on m: Go from Client {
                  let n = Pick(f, m.b)
                  require n >= 0 && f >= 0
                  call Bank.pay(id)
                  f = n
                  emit Mid(id, 2147483647) -> B
                  emit Out(n) -> External
                }
              }
              actor B[id: Id] {
                state { done: Bool = false }
                on m: Mid from A { done = true }
              }
              domain DA {
                actors: [A]
                exports: [Mid, Out]
                guarantee Nonneg: forall m in Mid: m.n >= 0
                guarantee Grows: forall o in Out: o.n + 1 > 0
              }
              domain DB { actors: [B] imports: [Mid] assume Safe: forall m in Mid: m.n + 1 > 0 }
              verify V { effect Bank.pay from A { invariant SafePay: state.f + 1 > 0 } }
            """);
        var report = InductiveInvariantProver.Prove(spec);
        Assert.True(Assert.Single(report.Obligations, o => o.Subject == "DA.Nonneg").Holds);
        Assert.True(Assert.Single(report.Obligations, o => o.Subject == "V.SafePay").Holds);
        Assert.True(Assert.Single(report.Obligations, o => o.Subject == "DA.Grows").Holds);
        var raw = Assert.Single(report.Obligations, o => o.Subject == "DB.Safe");
        Assert.Equal(InductionStatus.Unsupported, raw.Status);
        Assert.Contains("Int32", raw.Detail);
    }

    [SmtSolverFact]
    public void TypedSetState_IsNotProvedUsingStringSetSemantics()
    {
        var spec = AorgParser.Parse("""
            org Numbers
              msg Add(id: Id, n: Float)
              actor A[id: Id] {
                state { seen: Set<Int> = {} }
                on m: Add from Client { seen += m.n }
              }
              verify V { invariant Nonnegative: forall a in A: size(a.seen) >= 0 }
            """);
        var result = Assert.Single(InductiveInvariantProver.Prove(spec).Obligations);
        Assert.Equal(InductionStatus.Unsupported, result.Status);
        Assert.Contains("Set<Int>", result.Detail);
        Assert.False(InductionFuzzFragment.Covers(spec, result));
    }

    [SmtSolverFact]
    public void InvalidRoleTaskArgument_AbortsTheTurnAndBlocksTlaEmission()
    {
        var spec = AorgParser.Parse("""
            org TaskArguments
              msg Go(id: Id)
              role Boss sla 1h timeout expire
              task Review(n: Int) { prompt "Review?" response { ok: Bool } }
              actor A[id: Id] {
                state { done: Bool = false }
                on m: Go from Client { done = true assign Review(0.5) -> Boss }
              }
              verify V {
                input Client: Go -> A
                invariant Idle: forall a in A: !a.done
              }
            """);
        var result = Assert.Single(InductiveInvariantProver.Prove(spec).Obligations);
        Assert.True(result.Holds, result.Detail);
        Assert.Contains("task argument Review.n", Assert.Throws<TlaEmitException>(() =>
            TlaEmitter.EmitTlaModule(spec, spec.Verifications.Single())).Message);
    }

    [SmtSolverFact]
    public void NonFiniteFloatToString_AbortsBeforeCommittingEarlierWrites()
    {
        var large = AorgExprPrinter.FormatDouble(double.MaxValue);
        var spec = AorgParser.Parse($$"""
            org TextOverflow
              msg Go(id: Id)
              actor A[id: Id] {
                state { done: Bool = false label: Str = "" }
                on m: Go from Client { done = true label = {{large}} + {{large}} }
              }
              verify V {
                invariant Idle: forall a in A: !a.done
              }
            """);
        var actor = spec.Actors.Single();
        var initial = ActorInstanceState.CreateInitial(actor);
        var env = new OrgEnvelope("e", "c", "Client", "A", "Go", new Dictionary<string, object?> { ["id"] = "k" });
        var turn = new OrgStepKernel(spec).BeginTurn(actor, "k", initial, env);
        Assert.Equal("EVAL_ERROR", Assert.IsType<ContractViolation>(turn.Advance()).Code);
        Assert.Equal(false, initial.Fields["done"]);
        var result = Assert.Single(InductiveInvariantProver.Prove(spec).Obligations);
        Assert.True(result.Holds, result.Detail);
    }

    [SmtSolverFact]
    public void StateWrites_RejectNonFiniteFractionalAndOutOfRangeValues()
    {
        var spec = AorgParser.Parse("""
            org NumberWrites version "1.0"
              msg Go(id: Id, value: Float)
              actor A[id: Id] {
                state { n: Int = 1.0 f: Float = 0 }
                on m: Go from Client {
                  f = m.value + m.value
                  if m.value > 0 { n = m.value }
                }
              }
              verify V {
                invariant Positive: forall a in A: a.n > 0
                invariant Finite: forall a in A: a.f == a.f
              }
            """);
        var result = InductiveInvariantProver.Prove(spec);
        Assert.Equal(2, result.Obligations.Count);
        Assert.All(result.Obligations, o => Assert.True(o.Holds, o.Detail));
    }

    [SmtSolverFact]
    public void IntRangeLongLiteral_DoesNotPruneACommittingHandlerAsIntOverflow()
    {
        var spec = AorgParser.Parse("""
            org Literal version "1.0"
              msg Go(id: Id)
              actor A[id: Id] {
                state { done: Bool = false }
                on m: Go from Client { done = true }
              }
              verify V { invariant Idle: forall a in A: !a.done }
            """);
        var actor = spec.Actors.Single();
        var handler = actor.Handlers.Single();
        var add = new BinaryExpr("+", new LiteralExpr(2147483647L), new LiteralExpr(1));
        var guard = new RequireStmt(new BinaryExpr(">", add, new LiteralExpr(0)));
        handler = handler with { Body = [guard, .. handler.Body] };
        spec = spec with { Actors = [actor with { Handlers = [handler] }] };
        Assert.Equal(InductionStatus.Violated, Assert.Single(InductiveInvariantProver.Prove(spec).Obligations).Status);
    }

    [ExternalZ3Fact]
    public void NumericStringLiterals_AndWholeNumberFloatDefaults_StillProve()
    {
        const string src = """
            org NumLits version "1.0.0"
              msg Bump(id: Id, amount: Float)
              actor Acc[id: Id] {
                state { s: Str = "2.5" total: Float = 0 }
                on p: Bump from Ext {
                  require p.amount >= 0.0 && p.amount <= 1.0
                  total = min(total + p.amount, 100.0)
                }
              }
              verify V {
                invariant Parsed: forall x in Acc: x.s >= 2.5
                invariant Bounded: forall x in Acc: x.total >= 0.0 && x.total <= 100.0
              }
            """;
        var report = InductiveInvariantProver.Prove(AorgParser.Parse(src));
        Assert.All(report.Obligations, o => Assert.True(o.Status == InductionStatus.Proved, $"{o.Subject}: {o.Status} {o.Detail}"));
        Assert.Equal(2, report.Obligations.Count);
    }

    [ExternalZ3Fact]
    public void SameNamedInvariantsInDifferentVerifyBlocks_AreAllChecked()
    {
        const string src = """
            org DupInv version "1.0.0"
              msg In(id: Id, n: Int)
              actor A[id: Id] {
                state { n: Int = 0 }
                on m: In from Ext { n = m.n }
              }
              verify V1 { invariant Inv: forall a in A: a.n == a.n }
              verify V2 { invariant Inv: forall a in A: a.n >= 0 }
            """;
        var report = InductiveInvariantProver.Prove(AorgParser.Parse(src));
        Assert.Equal(2, report.Obligations.Count);
        Assert.Equal(InductionStatus.Violated, Assert.Single(report.Obligations, o => o.Subject == "A.Inv@V2").Status);
        Assert.False(report.Passed);
    }

    [ExternalZ3Fact]
    public void ShortCircuitGuards_StillAllowProofsThatDependOnThem()
    {
        // The overflow in `m.n + 1` only matters where it is evaluated; here it is guarded and the turn commits.
        const string src = """
            org Guarded version "1.0.0"
              msg In(id: Id, n: Int)
              msg Out(v: Int)
              actor A[id: Id] {
                state { done: Bool = false }
                on m: In from Ext {
                  require m.n < 2147483647 && m.n + 1 > 0
                  emit Out(m.n + 1) -> External
                }
              }
              domain D { actors: [A] exports: [Out] guarantee Positive: forall o in Out: o.v > 0 }
            """;
        var report = InductiveInvariantProver.Prove(AorgParser.Parse(src));
        Assert.Equal(InductionStatus.Proved, Assert.Single(report.Obligations).Status);
    }

    [ExternalZ3Fact]
    public void FloatEquality_ReflexivityStillChecksFiniteness()
    {
        // Even when both sides of `==` are the same term, NaN/±∞ aborts ToDouble at runtime, so `o.a == o.c` must not
        // be proved without a finiteness guard.
        const string src = """
            org ReflInf version "1.0.0"
              msg Put(id: Id, v: Float)
              msg Out(a: Float, c: Float)
              actor A[id: Id] {
                state { done: Bool = false }
                on p: Put from Ext { emit Out(p.v, p.v) -> External }
              }
              domain D { actors: [A] exports: [Out] guarantee Refl: forall o in Out: o.a == o.c }
            """;
        var report = InductiveInvariantProver.Prove(AorgParser.Parse(src));
        // Not proved. The witness needs a non-finite payload, which replay never concretizes, so it is not a confirmed bug.
        Assert.Equal(InductionStatus.NotInductive, Assert.Single(report.Obligations).Status);
    }

    [ExternalZ3Fact]
    public void FloatEquality_SymmetryAndGuardedReflexivity_Prove()
    {
        const string src = """
            org SymRefl version "1.0.0"
              msg Put(id: Id, v: Double, w: Double)
              msg OutSym(a: Double, b: Double)
              msg OutRefl(a: Double, b: Double)
              actor A[id: Id] {
                state { done: Bool = false }
                on p: Put from Ext {
                  require p.v == p.w
                  emit OutSym(p.w, p.v) -> External
                  emit OutRefl(p.v, p.v) -> External
                }
              }
              domain D {
                actors: [A]
                exports: [OutSym, OutRefl]
                guarantee Sym: forall o in OutSym: o.a == o.b
                guarantee Refl: forall o in OutRefl: o.a == o.b
              }
            """;
        var report = InductiveInvariantProver.Prove(AorgParser.Parse(src));
        Assert.Equal(2, report.Obligations.Count);
        Assert.All(report.Obligations, o => Assert.Equal(InductionStatus.Proved, o.Status));
    }
}
