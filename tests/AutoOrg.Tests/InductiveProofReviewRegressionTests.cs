using AutoOrg.Core;
using AutoOrg.Verify.Induction;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>
/// Specs that an independent soundness review showed were reported PROVED although the runtime can break them.
/// Each must now come back as something other than proven (VIOLATED, UNSUPPORTED or UNDISCHARGED).
/// </summary>
public sealed class InductiveProofReviewRegressionTests
{
    public static TheoryData<string, string, string> FalseProofs => new()
    {
        {
            // `||` short-circuits: `m.n + 1` (which would overflow) is never evaluated when n == int.MaxValue.
            "short-circuit overflow", "D.NotMax", """
            org ShortCircuit version "1.0.0" {
              msg In(id: Id, n: Int)
              msg Out(v: Int)
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on m: In from Ext {
                  require m.n == 2147483647 || m.n + 1 > 0
                  emit Out(m.n) -> External
                }
              }
              domain D { actors: [A] exports: [Out] guarantee NotMax: forall o in Out: o.v != 2147483647 }
            }
            """
        },
        {
            // `table(first)` never evaluates later rows once an earlier row matches.
            "decision row overflow", "D.NotMax", """
            org RowGuard version "1.0.0" {
              msg In(id: Id, n: Int)
              msg Out(v: Int)
              decision Next(x: Int) -> Int by table(first) {
                when x == 2147483647 => 0
                when true => x + 1
              }
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on m: In from Ext {
                  let r = decide Next(m.n)
                  emit Out(m.n) -> External
                }
              }
              domain D { actors: [A] exports: [Out] guarantee NotMax: forall o in Out: o.v != 2147483647 }
            }
            """
        },
        {
            // Decision arguments beyond the declared parameters are never evaluated.
            "extra decision argument", "D.NotMax", """
            org ExtraArg version "1.0.0" {
              msg In(id: Id, n: Int)
              msg Out(v: Int)
              decision Id1(x: Int) -> Int by table(first) {
                when true => x
              }
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on m: In from Ext {
                  let r = decide Id1(m.n, m.n + 1)
                  emit Out(r) -> External
                }
              }
              domain D { actors: [A] exports: [Out] guarantee NotMax: forall o in Out: o.v != 2147483647 }
            }
            """
        },
        {
            // Math.Round(score, 6) moves large scores by far more than 1e-6.
            "utility rounding", "D.Exact", """
            org BigScore version "1.0.0" {
              msg In(id: Id)
              msg Out(r: Float)
              decision Score(a: Int) -> Float by utility {
                maximize 9781603789786624.0 * linear(a, 0.0..1.0)
              }
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on m: In from Ext {
                  let r = decide Score(1)
                  emit Out(r) -> External
                }
              }
              domain D { actors: [A] exports: [Out] guarantee Exact: forall o in Out: o.r == 9781603789786624.0 }
            }
            """
        },
        {
            // A missing emit argument leaves the field absent (null) at runtime.
            "missing emit argument", "D.Typed", """
            org MissingArg version "1.0.0" {
              msg In(id: Id)
              msg Out(id: Id, ok: Bool)
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on m: In from Ext { emit Out(m.id) -> External }
              }
              domain D { actors: [A] exports: [Out] guarantee Typed: forall o in Out: o.ok == true || o.ok == false }
            }
            """
        },
        {
            // A string emitted into an Int field made the consumer's assumption vacuous (`is_empty` of an Int is false).
            "ill-typed emit makes assumption vacuous", "DC.AlwaysOk", """
            org IllTyped version "1.0.0" {
              msg Go(id: Id)
              msg Mid(id: Id, n: Int)
              msg Res(ok: Bool)
              actor P keyed_by(id: Id) {
                state { done: Bool = false }
                on g: Go from Ext { emit Mid(g.id, "") -> C }
              }
              actor C keyed_by(id: Id) {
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
            }
            """
        },
        {
            // An actor named like a role can send ApprovalGranted with any payload.
            "role/actor name collision", "D.FromLead", """
            org Collide version "1.0.0" {
              msg Go(id: Id)
              msg ApprovalGranted(id: Id, role: Str, payload_hash: Hash)
              msg Out(role: Str)
              role Lead { sla: 4h on_timeout -> default_reject }
              actor Lead keyed_by(id: Id) {
                state { done: Bool = false }
                on g: Go from Ext { emit ApprovalGranted(g.id, "Intruder", "h") -> Gate }
              }
              actor Gate keyed_by(id: Id) {
                state { done: Bool = false }
                on a: ApprovalGranted from Lead { emit Out(a.role) -> External }
              }
              domain D { actors: [Gate] exports: [Out] guarantee FromLead: forall o in Out: o.role == "Lead" }
            }
            """
        },
        {
            // Set-typed message fields are delivered as JSON lists, not sets.
            "set-typed payload field", "DC.HasX", """
            org SetMat version "1.0.0" {
              msg Go(id: Id)
              msg Mid(id: Id, tags: Set<Str>)
              msg Out(id: Id, tags: Set<Str>)
              actor P keyed_by(id: Id) {
                state { done: Bool = false }
                on g: Go from Ext { emit Mid(g.id, {"a"}) -> C }
              }
              actor C keyed_by(id: Id) {
                state { s: Set<Str> = {"x"} }
                on m: Mid from P {
                  s = m.tags
                  s += "x"
                  emit Out(m.id, s) -> External
                }
              }
              domain DC { actors: [C] exports: [Out] guarantee HasX: forall o in Out: "x" in o.tags }
            }
            """
        },
        {
            // A whole-number Float is delivered as an int, and -int.MinValue == int.MinValue.
            "float delivered as int", "DC.Positive", """
            org FloatNeg version "1.0.0" {
              msg Go(id: Id)
              msg Mid(id: Id, v: Float)
              msg Out(v: Float)
              actor P keyed_by(id: Id) {
                state { done: Bool = false }
                on g: Go from Ext { emit Mid(g.id, 0.0 - 2147483648.0) -> C }
              }
              actor C keyed_by(id: Id) {
                state { done: Bool = false }
                on m: Mid from P {
                  require m.v < 0.0
                  emit Out(-m.v) -> External
                }
              }
              domain DC { actors: [C] exports: [Out] guarantee Positive: forall o in Out: o.v > 0.0 }
            }
            """
        },
        {
            // Evaluating `o.v + 1` overflows (throws) at int.MaxValue, so the predicate does not hold there.
            "overflow inside a predicate", "D.Grows", """
            org PredOverflow version "1.0.0" {
              msg In(id: Id, n: Int)
              msg Out(v: Int)
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on m: In from Ext { emit Out(m.n) -> External }
              }
              domain D { actors: [A] exports: [Out] guarantee Grows: forall o in Out: o.v + 1 > o.v }
            }
            """
        },
        {
            // Found by the differential fuzzer (with lazy-evaluation guards disabled): an overflow in the unevaluated
            // consequent of I1 must not make I1 (a hypothesis for I2) stronger than it is.
            "overflow in an unevaluated invariant consequent", "A.I2", """
            org LazyInvariant version "1.0.0" {
              msg In(id: Id)
              actor A keyed_by(id: Id) {
                state { x: Int = 0 y: Int = 0 b: Bool = false s: Str = "A" tags: Set<Str> = {} }
                on m: In from Ext { tags += s }
              }
              verify V {
                invariant I1: always forall a in A: (max(a.x, a.y) == 2) implies ((size(a.tags) + 1) >= (51 - (0 - 2147483647 - 1)))
                invariant I2: always forall a in A: ("A" in a.tags) implies a.b
              }
            }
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

    [ExternalZ3Fact]
    public void SameNamedInvariantsInDifferentVerifyBlocks_AreAllChecked()
    {
        const string src = """
            org DupInv version "1.0.0" {
              msg In(id: Id, n: Int)
              actor A keyed_by(id: Id) {
                state { n: Int = 0 }
                on m: In from Ext { n = m.n }
              }
              verify V1 { invariant Inv: always forall a in A: a.n == a.n }
              verify V2 { invariant Inv: always forall a in A: a.n >= 0 }
            }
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
            org Guarded version "1.0.0" {
              msg In(id: Id, n: Int)
              msg Out(v: Int)
              actor A keyed_by(id: Id) {
                state { done: Bool = false }
                on m: In from Ext {
                  require m.n < 2147483647 && m.n + 1 > 0
                  emit Out(m.n + 1) -> External
                }
              }
              domain D { actors: [A] exports: [Out] guarantee Positive: forall o in Out: o.v > 0 }
            }
            """;
        var report = InductiveInvariantProver.Prove(AorgParser.Parse(src));
        Assert.Equal(InductionStatus.Proved, Assert.Single(report.Obligations).Status);
    }
}
