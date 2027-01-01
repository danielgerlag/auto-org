using AutoOrg.Core;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>
/// Specs where the emitted TLA+ module once disagreed with the kernel and BFS checker, or stopped TLC with a backend
/// error (#254-#259). Each must now reach the BFS verdict under TLC.
/// </summary>
public sealed class TlaKernelParityTests
{
    private static void Agrees(string src, bool expectedPass, string? property = null)
        => TlaVerificationTests.AssertTlcAgreesWithBfs(src, expectedPass, property);

    [Theory]
    [InlineData("Set<Str>", "Set<Int>")]
    [InlineData("List<Set<Str>>", "List<Set<Int>>")]
    public void TypedSetTaskArgument_RequiresElementValidation(string source, string target)
    {
        var spec = AorgParser.Parse($$"""
            org Tasks
              msg Go(id: Id)
              role Boss sla 1h timeout expire
              task Review(tags: {{target}}) { prompt "rate" response { approved: Bool } }
              actor A[id: Id] {
                state { sent: Bool = false tags: {{source}} = {} }
                on m: Go from Client { sent = true assign Review(tags) -> Boss }
              }
              verify V {
                input Client: Go -> A
                invariant NotSent: forall a in A: !a.sent
              }
            """);
        var ex = Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(spec, spec.Verifications.Single()));
        Assert.Contains("task argument Review.tags requires typed set conversion", ex.Message);
    }

    [Fact]
    public void SignedFloatZero_AgreesWithPositiveZero()
        => Agrees("""
            org Zero
              msg Go(id: Id)
              actor A[id: Id] {
                state { n: Float = 1.0 }
                on m: Go from Client { n = -0.0 }
              }
              verify V {
                input Client: Go -> A
                invariant Normalized: forall a in A: a.n == 1.0 || a.n == 0.0
              }
            """, expectedPass: true);

    [Fact]
    public void StructuredSetElements_RequireJsonConversion()
    {
        var spec = AorgParser.Parse("""
            org Nested
              msg Go(id: Id)
              actor A[id: Id] {
                state { seen: Set<Str> = {} }
                on m: Go from Client { seen = {{1}} }
              }
              verify V {
                input Client: Go -> A
                invariant Correct: forall a in A: len(a.seen) <= 1
              }
            """);
        var ex = Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(spec, spec.Verifications.Single()));
        Assert.Contains("structured JSON", ex.Message);
    }

    [Fact]
    public void NumericStateDefaultsAndWrites_UseTheDeclaredRepresentation()
    {
        var spec = AorgParser.Parse("""
            org StateTypes
              msg Go(id: Id, n: Int)
              actor A[id: Id] {
                state { label: Str = 2.5 count: Int = 1.0 ratio: Float = 2 }
                on m: Go from Client { label = m.n ratio = m.n }
              }
              verify V {
                bounds { n: {3} auto_domains: false }
                input Client: Go -> A
                invariant Correct: forall a in A: a.count == 1 && ((a.ratio == 2 && len(a.label) == 3) || (a.ratio == 3 && a.label == "3"))
              }
            """);
        var module = TlaEmitter.EmitTlaModule(spec, spec.Verifications.Single());
        Assert.Contains("label |-> \"2.5\"", module);
        Assert.Contains("ELSE ToString(", module);
        TlaVerificationTests.AssertTlcAgreesWithBfs(spec, true);
    }

    // Check both a witness and complete exploration. A missing alternative can still pass an
    // invariant, so pin the distinct state count on the complete runs against the old emitter.
    private static void CheckBranches(string source, string? violated, int traceLength, int? completeStates)
    {
        var spec = AorgParser.Parse(source);
        var verify = spec.Verifications.Single();
        var bfs = OrgModelChecker.Verify(spec, verify);
        Assert.Equal(violated is null, bfs.Passed);
        Assert.Equal(violated, bfs.ViolatedProperty);
        Assert.Empty(SymbolicBackends.UntypedVariables(SymbolicBackends.EmitTypedTlaModule(spec, verify)));
        if (!TlcRunner.IsAvailable()) return;

        foreach (bool typed in new[] { false, true })
        {
            var tlc = TlcRunner.VerifyOrgSpec(spec, verify, workers: 1, snowcatTyped: typed);
            Assert.Null(tlc.BackendError);
            Assert.Equal(bfs.Passed, tlc.Passed);
            Assert.Equal(violated, tlc.Counterexample?.AorgProperty);
            Assert.Equal(traceLength, tlc.Counterexample?.Steps.Count ?? 0);
            if (completeStates is int states) Assert.Equal(states, tlc.DistinctStates);
        }
    }

    [Theory]
    [InlineData("1.00", "Spend", 3, null)]
    [InlineData("1.25", null, 0, 12)]
    public void PricedEscalationAndAgentEmitsHaveIndependentFrames(string limit, string? violated, int length, int? states)
        => CheckBranches($$"""
            org PaidChoice version "1.0"
            msg Request(id: Id)
            msg Work(id: Id)
            msg Reply(id: Id)
            msg Notice(id: Id)
            role Boss sla 1h timeout expire
            readonly tool Look { get(id: Id) -> Str cost_usd: 0.50 }
            agent Worker {
              model "fast" turns 2
              tools Look
              receives Work
              emits Reply -> Desk, Notice -> External
              escalates Boss
              "go"
            }
            actor Desk[id: Id] {
              state { done: Bool = false }
              on r: Request from Client { emit Work(id) -> Worker }
              on r: Reply from Worker { done = true }
            }
            verify V {
              bounds { Id: {"A"} max_world_inputs_per_key: 1 max_agent_steps: 1 }
              input Client: Request -> Desk
              invariant Spend: correlation_cost <= {{limit}}
            }
            """, violated, length, states);

    [Theory]
    [InlineData("!d.timedOut", "Resolved", 5, null)]
    [InlineData("!(d.granted && d.timedOut)", null, 0, 12)]
    public void RoleResponseAndEscalatedTimeoutKeepSeparateFrames(string condition, string? violated, int length, int? states)
        => CheckBranches($$"""
            org Resolution version "1.0"
            msg Request(id: Id)
            role Review sla 1h timeout escalate(Boss)
            role Boss sla 1h timeout expire
            task Vote() { prompt "Approve?" response { approved: Bool } authorizes when approved }
            actor Desk[id: Id] {
              state { granted: Bool = false timedOut: Bool = false }
              on r: Request from Client { assign Vote() -> {Review} on_hash id }
              on v: Vote from Review | Boss { require v.approved granted = true }
              on timeout t: Vote { timedOut = true }
            }
            verify V {
              bounds { Id: {"A"} max_world_inputs_per_key: 1 max_agent_steps: 0 }
              input Client: Request -> Desk
              invariant Resolved: forall d in Desk: {{condition}}
            }
            """, violated, length, states);

    [Fact]
    public void StashedAndBlockedResumptionsLeaveTheRightVariablesUnchanged()
        => CheckBranches("""
            org Interrupted version "1.0"
            msg Open(id: Id)
            msg Request(id: Id)
            readonly tool Look { get(id: Id) -> Str cost_usd: 0.50 }
            actor Desk[id: Id] {
              state { opened: Bool = false done: Bool = false }
              on o: Open from Client { opened = true }
              reentrant on r: Request from Client {
                stash_until opened
                call Look.get(id)
                require !opened
                done = true
              }
            }
            verify V {
              bounds { Id: {"A"} max_world_inputs_per_key: 1 max_agent_steps: 0 }
              input Client: Request -> Desk
              input Client: Open -> Desk
              invariant Blocked: forall d in Desk: !d.done
              temporal Opened: eventually forall d in Desk: d.opened
            }
            """, null, 0, 13);

    // --- #254: strings and null stay distinct ---

    [Fact]
    public void NonAsciiStrings_StayDistinct()
        => Agrees("""
            org Uni version "1.0"
            msg Put(id: Id, k: Int)
            actor A[id: Id] {
              state { s: Str = "é" }
              on p: Put from Ext { s = "ü" }
            }
            verify V {
              input Ext: Put -> A
              invariant Keep: forall a in A: a.s == "é"
            }
            """, expectedPass: false, "Keep");

    [Fact]
    public void DashesAndCarriageReturns_StayDistinctAndKeepTheirLength()
        => Agrees("""
            org Dash version "1.0"
            msg Put(id: Id, k: Int)
            actor A[id: Id] {
              state { s: Str = "a–b" t: Str = "x\r\ny" }
              on p: Put from Ext { s = "a-b" }
            }
            verify V {
              input Ext: Put -> A
              invariant Keep: forall a in A: a.s == "a–b" && len(a.t) == 4
            }
            """, expectedPass: false, "Keep");

    [Fact]
    public void AMissingEmitArgument_IsNull_NotTheEmptyString()
        => Agrees("""
            org Ari version "1.0"
            msg P1(id: Id, n: Int)
            msg Q(id: Id, note: Str)
            actor A[id: Id] {
              state { n: Int = 0 }
              on p: P1 from Ext { emit Q(id) -> B }
            }
            actor B[id: Id] {
              state { empty: Bool = false }
              on q: Q from A { empty = q.note == "" }
            }
            verify V {
              input Ext: P1 -> A
              invariant T: forall b in B: !b.empty
            }
            """, expectedPass: true);

    [Fact]
    public void AFirstDecisionWithNoMatchingRow_IsNull()
        => Agrees("""
            org NoRow version "1.0"
            msg P1(id: Id, n: Int)
            decision Tier(n: Int) -> Str first {
              n > 100 => "big"
            }
            actor A[id: Id] {
              state { empty: Bool = false }
              on p: P1 from Ext { require p.n <= 100 let t = Tier(p.n) empty = t == "" }
            }
            verify V {
              input Ext: P1 -> A
              invariant T: forall a in A: !a.empty
            }
            """, expectedPass: true);

    [Theory]
    [InlineData("n: Int?", "m.n == 3", false)]
    [InlineData("note: Str?", "is_empty(m.note) && m.note != \"\"", false)]
    [InlineData("note: Str?", "len(m.note) > 0 && is_empty(m.note)", true)]
    [InlineData("n: Int?", "m.n == 0.5", true)]
    [InlineData("x: Float?", "m.x != 0.5 && m.x != 0", false)]
    [InlineData("b: Bool?", "m.b != \"True\" && m.b != \"False\"", false)]
    [InlineData("n: Int?", "m.n == \"AoNull\"", true)]
    [InlineData("b: Bool?", "!m.b && m.b != false", false)]
    [InlineData("note: Str?", "m.note in {\"\", \"x\"} && m.note != \"\"", false)]
    [InlineData("n: Int?", "size({m.n}) == 0", true)]
    public void OptionalFields_CanBeNull(string field, string condition, bool expectedPass)
        => Agrees($$"""
            org Opt version "1.0"
            msg Go(id: Id, {{field}})
            actor A[id: Id] {
              state { bad: Bool = false }
              on m: Go from Ext { if {{condition}} { bad = true } }
            }
            verify V {
              input Ext: Go -> A
              invariant NotBad: forall a in A: !a.bad
            }
            """, expectedPass, "NotBad");

    [Fact]
    public void ANullActorKey_RoutesToTheSingleton()
        => Agrees("""
            org NullKey version "1.0"
            msg Go(id: Int?)
            msg H(x: Int)
            actor A[id: Id] {
              state { g: Bool = false h: Bool = false }
              on m: Go from Ext { g = true }
              on m: H from Ext { h = true }
            }
            verify V {
              bounds { Go.id: {1} H.x: {1} auto_domains: false }
              input Ext: Go -> A
              input Ext: H -> A
              invariant Apart: forall a in A: !(a.g && a.h)
            }
            """, expectedPass: false, "Apart");

    // --- #255: valid specs that stopped TLC with a backend error ---

    [Fact]
    public void SameFieldName_DifferentTypes_InTwoMessages()
        => Agrees("""
            org Mix version "1.0"
            msg P1(id: Id, v: Int)
            msg P2(id: Id, v: Str)
            actor A[id: Id] {
              state { n: Int = 0 }
              on p: P1 from Ext { n = p.v }
              on q: P2 from Ext { n = 1 }
            }
            verify V {
              input Ext: P1 -> A
              input Ext: P2 -> A
              invariant Keep: forall a in A: a.n >= 0 || a.n < 0
            }
            """, expectedPass: true);

    [Fact]
    public void ANullIntInAFloatSlot_StaysNull()
        => Agrees("""
            org NullSlot version "1.0"
            msg P1(id: Id, n: Int?)
            msg Q(id: Id, x: Float?)
            actor A[id: Id] {
              state { k: Int = 0 }
              on p: P1 from Ext { emit Q(id, p.n) -> B }
            }
            actor B[id: Id] {
              state { bad: Bool = false }
              on q: Q from A { if q.x == 0.5 { bad = true } }
            }
            verify V {
              input Ext: P1 -> A
              invariant NotBad: forall b in B: !b.bad
            }
            """, expectedPass: true);

    [Fact]
    public void NonAsciiAndEscapeShapedFieldNames_StayDistinct()
        => Agrees("""
            org Esc version "1.0"
            msg P1(id: Id, xé: Int, x_u00E9_: Int)
            actor A[id: Id] {
              state { a: Int = 0 b: Int = 0 }
              on p: P1 from Ext { a = p.xé b = p.x_u00E9_ }
            }
            verify V {
              bounds { P1.xé: {1} P1.x_u00E9_: {2} auto_domains: false }
              input Ext: P1 -> A
              invariant Same: forall a in A: a.a == a.b
            }
            """, expectedPass: false, "Same");

    [Theory]
    [InlineData("WF_x", "u_WF_x")]
    [InlineData("AoNull", "u_AoNull")]
    public void PrefixedAndLiteralPrefixFieldNames_StayDistinct(string plain, string prefixed)
        => Agrees($$"""
            org Pre version "1.0"
            msg P1(id: Id, {{plain}}: Int, {{prefixed}}: Int)
            actor A[id: Id] {
              state { a: Int = 0 b: Int = 0 }
              on p: P1 from Ext { a = p.{{plain}} b = p.{{prefixed}} }
            }
            verify V {
              bounds { P1.{{plain}}: {1} P1.{{prefixed}}: {2} auto_domains: false }
              input Ext: P1 -> A
              invariant Same: forall a in A: a.a == a.b
            }
            """, expectedPass: false, "Same");

    [Fact]
    public void SnowcatTyped_RefusesAnAbsentNumber()
    {
        var spec = AorgParser.Parse("""
            org OptN version "1.0"
            msg Go(id: Id, n: Int?)
            actor A[id: Id] {
              state { bad: Bool = false }
              on m: Go from Ext { if m.n == 3 { bad = true } }
            }
            verify V {
              input Ext: Go -> A
              invariant NotBad: forall a in A: !a.bad
            }
            """);
        var ex = Assert.Throws<TlaEmitException>(() => SymbolicBackends.EmitTypedTlaModule(spec, spec.Verifications[0]));
        Assert.Contains("Go.n includes null", ex.Message);
    }

    [Theory]
    [InlineData("is_empty(m.note) && m.note != \"\"", false)]
    [InlineData("len(m.note) > 0 && is_empty(m.note)", true)]
    [InlineData("m.note in {\"\", \"x\"} && m.note != \"\"", false)]
    [InlineData("size({m.note}) == 0", true)]
    [InlineData("m.note == \"_ao_null\" && is_empty(m.note)", true)]
    public void SnowcatTyped_ExploresAnAbsentString(string condition, bool expectedPass)
    {
        var spec = AorgParser.Parse($$"""
            org OptS version "1.0"
            msg Go(id: Id, note: Str?)
            actor A[id: Id] {
              state { bad: Bool = false }
              on m: Go from Ext { if {{condition}} { bad = true } }
            }
            verify V {
              input Ext: Go -> A
              invariant NotBad: forall a in A: !a.bad
            }
            """);
        var verify = spec.Verifications[0];
        Assert.Equal(expectedPass, OrgModelChecker.Verify(spec, verify).Passed);
        Assert.Empty(SymbolicBackends.UntypedVariables(SymbolicBackends.EmitTypedTlaModule(spec, verify)));
        if (!TlcRunner.IsAvailable()) return;
        var typed = TlcRunner.VerifyOrgSpec(spec, verify, workers: 1, snowcatTyped: true);
        Assert.True(typed.BackendError is null, typed.BackendError);
        Assert.True(expectedPass == typed.Passed, typed.RawOutput);
    }

    [Fact]
    public void PinningAnIdFromANumber_IsRefused()
    {
        var spec = AorgParser.Parse("""
            org PinX version "1.0"
            msg Ask(id: Int)
            msg Reply(id: Id)
            agent G {
              model "fast" turns 1
              receives Ask
              emits Reply -> B
              "go"
            }
            actor A[id: Id] {
              state { n: Int = 0 }
              on p: Reply from Ext { emit Ask(7) -> G }
            }
            actor B[id: Id] {
              state { c: Int = 0 }
              on r: Reply from G { c = 1 }
            }
            verify V {
              input Ext: Reply -> A
              invariant Ok: forall b in B: b.c <= 1
            }
            """);
        var ex = Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(spec, spec.Verifications[0]));
        Assert.Contains("exactly", ex.Message);
    }

    [Fact]
    public void ATypeSuffixedName_NeverCollidesWithADeclaredField()
        => Agrees("""
            org Mix2 version "1.0"
            msg P1(id: Id, v: Int, v__Int: Str)
            msg P2(id: Id, v: Str)
            actor A[id: Id] {
              state { n: Int = 0 s: Str = "" }
              on p: P1 from Ext { n = p.v s = p.v__Int }
              on q: P2 from Ext { s = q.v }
            }
            verify V {
              bounds { P1.v: {2} P1.v__Int: {"w"} P2.v: {"q"} auto_domains: false }
              input Ext: P1 -> A
              input Ext: P2 -> A
              invariant NotBoth: forall a in A: !(a.n == 2 && a.s == "w")
            }
            """, expectedPass: false, "NotBoth");

    [Fact]
    public void SnowcatNullEncoding_LeavesStringLiteralsAlone()
    {
        var spec = AorgParser.Parse("""
            org NullStr version "1.0"
            msg P1(id: Id, n: Int)
            actor A[id: Id] {
              state { s: Str = "AoNull" t: Str = "x AoNull y" }
              on p: P1 from Ext { s = "AoNull" }
            }
            verify V {
              input Ext: P1 -> A
              invariant Keep: forall a in A: a.s == "AoNull"
            }
            """);
        var typed = SymbolicBackends.EmitTypedTlaModule(spec, spec.Verifications[0]);
        Assert.Contains("\"AoNull\"", typed);
        Assert.Contains("\"x AoNull y\"", typed);
    }

    [Fact]
    public void DecisionFromAnAliasedImport()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-tla-alias-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            File.WriteAllText(Path.Combine(tmp, "lib.aorg"), """
                lib L version "1.0.0"
                  decision Tier(n: Int) -> Str first {
                    n > 5 => "big"
                    else => "small"
                  }
                """);
            File.WriteAllText(Path.Combine(tmp, "app.aorg"), """
                import "./lib.aorg" as lib
                org AliasT version "1.0"
                msg P1(id: Id, n: Int)
                decision lib_Tier(n: Int) -> Str first {
                  else => "local"
                }
                actor A[id: Id] {
                  state { big: Bool = false }
                  on p: P1 from Ext { big = lib.Tier(p.n) == "big" && lib_Tier(p.n) == "local" }
                }
                verify V {
                  bounds { P1.n: {1, 9} }
                  input Ext: P1 -> A
                  invariant Small: forall a in A: !a.big
                }
                """);
            TlaVerificationTests.AssertTlcAgreesWithBfs(AorgParser.ParseFile(Path.Combine(tmp, "app.aorg")), expectedPass: false, "Small");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FractionalThresholdOnATaskResponseField()
        => Agrees("""
            org Rev version "1.0"
            msg P1(id: Id, n: Int)
            role Boss sla 1h timeout expire
            task Review(id: Id) { prompt "rate" response { ratio: Float } }
            actor A[id: Id] {
              state { low: Bool = false }
              on p: P1 from Ext { assign Review(id) -> Boss }
              on r: Review from Boss { if r.ratio < 0.5 { low = true } }
            }
            verify V {
              input Ext: P1 -> A
              invariant NotLow: forall a in A: !a.low
            }
            """, expectedPass: false, "NotLow");

    [Fact]
    public void BareChoiceOption()
        => Agrees("""
            org Bare version "1.0"
            msg P1(id: Id, body: Str)
            judge Intent(body: Str) {
              questions { intent: choice { Refund: "refund", Other: "other" } }
            }
            actor A[id: Id] {
              state { refund: Bool = false }
              on p: P1 from Ext {
                let j = judge Intent(p.body)
                if j.intent.value == Refund { refund = true }
              }
            }
            verify V {
              input Ext: P1 -> A
              invariant NoRefund: forall a in A: !a.refund
            }
            """, expectedPass: false, "NoRefund");

    [Fact]
    public void NumericKeys()
        => Agrees("""
            org NumKey version "1.0"
            msg P1(id: Id, n: Int)
            actor A[id: Id] {
              state { n: Int = 0 }
              on p: P1 from Ext { n = 1 }
            }
            verify V {
              bounds { Id: {1, 2} }
              input Ext: P1 -> A
              invariant Zero: forall a in A: a.n == 0
            }
            """, expectedPass: false, "Zero");

    [Fact]
    public void FieldNamesThatLookLikeFairnessOperators()
        => Agrees("""
            org Fair version "1.0"
            msg P1(id: Id, WF_x: Int, SF_y: Int)
            actor A[id: Id] {
              state { WF_n: Int = 0 }
              on p: P1 from Ext { WF_n = p.WF_x + p.SF_y }
            }
            verify V {
              bounds { P1.WF_x: {1} P1.SF_y: {2} }
              input Ext: P1 -> A
              invariant Small: forall a in A: a.WF_n < 3
            }
            """, expectedPass: false, "Small");

    [Fact]
    public void NonAsciiFieldNames()
        => Agrees("""
            org Umlaut version "1.0"
            msg P1(id: Id, größe: Int)
            actor A[id: Id] {
              state { maß: Int = 0 }
              on p: P1 from Ext { maß = p.größe }
            }
            verify V {
              bounds { P1.größe: {1} }
              input Ext: P1 -> A
              invariant Small: forall a in A: a.maß < 1
            }
            """, expectedPass: false, "Small");

    [Fact]
    public void AnEnumWhoseNameStartsWithSet()
        => Agrees("""
            org SetEnum version "1.0"
            enum SettlementStatus { Open, Closed }
            msg P1(id: Id, st: SettlementStatus)
            actor A[id: Id] {
              state { closed: Bool = false }
              on p: P1 from Ext { if p.st == Closed { closed = true } }
            }
            verify V {
              input Ext: P1 -> A
              invariant NeverClosed: forall a in A: !a.closed
            }
            """, expectedPass: false, "NeverClosed");

    [Fact]
    public void ComparisonWithMinusIntMaxValue()
        => Agrees("""
            org Edge version "1.0"
            msg P1(id: Id, n: Int)
            actor A[id: Id] {
              state { low: Bool = false }
              on p: P1 from Ext { if p.n < -2147483647 { low = true } }
            }
            verify V {
              input Ext: P1 -> A
              invariant NotLow: forall a in A: !a.low
            }
            """, expectedPass: false, "NotLow");

    // --- #256: Float rounding through message fields is refused ---

    [Theory]
    [InlineData("emit Q(id, p.x + 0.2) -> B")]
    [InlineData("let y = Same(p.x + 0.2) emit Q(id, y) -> B")]
    [InlineData("emit Q(id, p.x + 0.2) -> B", "let c = q if c.t > 0.3 { over = true }")]
    [InlineData("emit Q(id, p.x + 0.2) -> B", "let c = q if c.t > 0.3 { over = true }", true)]
    public void FloatRoundingThroughAMessageField_IsABackendError(string body, string check = "if q.t > 0.3 { over = true }", bool typed = false)
    {
        var spec = AorgParser.Parse($$"""
            org FMsg version "1.0"
            msg P1(id: Id, x: Float)
            msg Q(id: Id, t: Float)
            decision Same(x: Float) -> Float first {
              true => x
            }
            actor A[id: Id] {
              state { n: Int = 0 }
              on p: P1 from Ext { {{body}} }
            }
            actor B[id: Id] {
              state { over: Bool = false }
              on q: Q from A { require q.t < 0.35 && q.t > 0.25 {{check}} }
            }
            verify V {
              bounds { P1.x: {0.1} auto_domains: false }
              input Ext: P1 -> A
              invariant NotOver: forall b in B: !b.over
            }
            """);
        Assert.False(OrgModelChecker.Verify(spec, spec.Verifications[0]).Passed);
        if (!TlcRunner.IsAvailable()) return;
        var tlc = TlcRunner.VerifyOrgSpec(spec, spec.Verifications[0], workers: 1, snowcatTyped: typed);
        Assert.False(tlc.Passed);
        Assert.True(tlc.BackendError is not null, tlc.RawOutput);
        Assert.Contains("rounding", tlc.BackendError, StringComparison.OrdinalIgnoreCase);
    }

    // --- #257: trace labels ---

    [Fact]
    public void TraceLabels_ShowRoleResponsesAndHandledDropMessages()
    {
        if (!TlcRunner.IsAvailable()) return;
        var spec = AorgParser.Parse("""
            org DropN version "1.0"
            msg Drop(id: Id, n: Int)
            msg Other(id: Id, approved: Str)
            approval Ok(id: Id) { prompt "ok?" }
            role Boss sla 1h timeout expire
            actor A[id: Id] {
              state { done: Bool = false }
              on p: Drop from Ext { assign Ok(id) -> Boss }
              on s: Ok from Boss { done = true }
            }
            verify V {
              bounds { Id: {"K1"} }
              input Ext: Drop -> A
              invariant NotDone: forall a in A: !a.done
            }
            """);
        var tlc = TlcRunner.VerifyOrgSpec(spec, spec.Verifications[0], workers: 1);
        Assert.False(tlc.Passed, tlc.RawOutput);
        var steps = tlc.Counterexample!.Steps.Select(s => $"[{s.Principal}] {s.Action}").ToList();
        var text = string.Join("\n", steps);
        Assert.DoesNotContain("drop unhandled Drop", text);
        Assert.DoesNotContain("sla_expire(, )", text);
        Assert.Contains(steps, s => s.Contains("on Drop"));
        Assert.Contains(steps, s => s.StartsWith("[Role:Boss] respond Ok", StringComparison.Ordinal));
        // `approved` is type-suffixed in the module (it is a Str in Other); traces show the declared name.
        var okPayloads = tlc.Counterexample.Steps.SelectMany(s => s.State?.Mailbox ?? []).Where(m => m.Type == "Ok").ToList();
        Assert.NotEmpty(okPayloads);
        Assert.All(okPayloads, m => Assert.DoesNotContain(m.Payload.Keys, k => k.Contains("__", StringComparison.Ordinal)));
    }

    // --- #258: transitions match the kernel ---

    [Fact]
    public void OnlyTheFirstAcceptingHandlerRuns()
        => Agrees("""
            org Two version "1.0"
            msg P1(id: Id, n: Int)
            actor A[id: Id] {
              state { s: Str = "" }
              on p: P1 from Ext { s = "ext" }
              on q: P1 from Ext | Other { s = "any" }
            }
            verify V {
              input Ext: P1 -> A
              invariant OnlyExt: forall a in A: a.s != "any"
            }
            """, expectedPass: true);

    [Theory]
    [InlineData("a.who == \"\" || a.who == \"role:Boss\"", true)]
    [InlineData("a.who == \"\" || a.who == \"role\"", false)]
    public void RoleResponsePrincipal_IsRoleColonName(string invariant, bool expectedPass)
        => Agrees($$"""
            org Prin version "1.0"
            msg P1(id: Id, n: Int)
            approval Ok(id: Id) { prompt "ok?" }
            role Boss sla 1h timeout expire
            actor A[id: Id] {
              state { who: Str = "" }
              on p: P1 from Ext { assign Ok(id) -> Boss }
              on s: Ok from Boss { who = s.principal }
            }
            verify V {
              input Ext: P1 -> A
              invariant Who: forall a in A: {{invariant}}
            }
            """, expectedPass, "Who");

    [Theory]
    [InlineData("halt", true)]
    [InlineData("escalate(Boss)", false)]
    public void OnlyTheExceededBudgetsActionApplies(string hardAction, bool expectedPass)
        => Agrees($$"""
            org Bud version "1.0"
            msg P1(id: Id, n: Int)
            msg Q(id: Id)
            role Boss sla 1h timeout expire
            budget Hard { max_tokens_per_correlation: 500 on_exceeded: {{hardAction}} }
            budget Soft { max_usd_per_correlation: 100.0 on_exceeded: {{(hardAction == "halt" ? "escalate(Boss)" : "halt")}} }
            agent G {
              model "fast" turns 2
              receives P1
              emits Q -> A
              escalates Boss
              "go"
            }
            actor A[id: Id] {
              state { n: Int = 0 }
              on p: P1 from Ext { emit P1(id, p.n) -> G }
              on q: Q from G { n = 1 }
            }
            verify V {
              bounds { Id: {"K1"} max_agent_steps: 1 }
              input Ext: P1 -> A
              invariant Inv: forall a in A: !a.escalated
            }
            """, expectedPass, "Inv");

    // --- Spend is tallied per request (correlation), as in the kernel and the BFS checker ---

    [Theory]
    [InlineData("0.20", false)]
    [InlineData("0.25", true)]
    public void AnAgentThatOnlyEscalates_PaysForItsModelCall(string limit, bool expectedPass)
        => Agrees($$"""
            org EscPay version "1.0"
            msg P1(id: Id, n: Int)
            role Boss sla 1h timeout expire
            agent G {
              model "fast" turns 2
              receives P1
              escalates Boss
              "go"
            }
            actor A[id: Id] {
              state { n: Int = 0 }
              on p: P1 from Ext { emit P1(id, p.n) -> G }
            }
            verify V {
              bounds { Id: {"K1"} max_agent_steps: 1 }
              input Ext: P1 -> A
              invariant Cap: correlation_cost <= {{limit}}
            }
            """, expectedPass, "Cap");

    [Fact]
    public void BudgetsApplyToEachRequestsOwnSpend()
        => Agrees("""
            org PerReq version "1.0"
            msg P1(id: Id, n: Int)
            msg Q(id: Id)
            role Boss sla 1h timeout expire
            budget Small { max_usd_per_correlation: 0.30 on_exceeded: halt }
            agent G {
              model "fast" turns 1
              receives P1
              emits Q -> B
              escalates Boss
              "go"
            }
            actor A[id: Id] {
              state { n: Int = 0 }
              on p: P1 from Ext { emit P1(id, p.n) -> G }
            }
            actor B {
              state { c: Int = 0 }
              on q: Q from G { c = c + 1 }
            }
            verify V {
              bounds { Id: {"K1", "K2"} max_agent_steps: 1 }
              input Ext: P1 -> A
              invariant AtMostOne: forall b in B: b.c < 2
            }
            """, expectedPass: false, "AtMostOne");

    [Theory]
    [InlineData("correlation_cost > 0", true)]
    [InlineData("1 > 0", false)]
    public void GlobalTemporalProperties_AreRefusedOnlyWhenTheyReadPerRequestSpend(string predicate, bool refused)
    {
        var spec = AorgParser.Parse($$"""
            org TempSpend version "1.0"
            msg P1(id: Id, n: Int)
            role Boss sla 1h timeout expire
            agent G {
              model "fast" turns 1
              receives P1
              escalates Boss
              "go"
            }
            actor A[id: Id] {
              state { n: Int = 0 }
              on p: P1 from Ext { emit P1(id, p.n) -> G }
            }
            verify V {
              input Ext: P1 -> A
              temporal Spends: eventually {{predicate}}
            }
            """);
        string Emit() => TlaEmitter.EmitTlaModule(spec, spec.Verifications[0]);
        if (refused)
            Assert.Contains("per-request spend", Assert.Throws<TlaEmitException>(Emit).Message);
        else
            Assert.Contains("Prop_Spends ==", Emit());
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void MaxRepeatTicksZero_AllowsNoTick(int ticks, bool expectedPass)
        => Agrees($$"""
            org Rep0 version "1.0"
            msg P1(id: Id, n: Int)
            actor A[id: Id] {
              state { n: Int = 0 }
              on p: P1 from Ext { reminder R after 1m every 1m }
              on reminder R { n = 1 }
            }
            verify V {
              bounds { max_repeat_ticks: {{ticks}} }
              input Ext: P1 -> A
              invariant T: forall a in A: a.n == 0
            }
            """, expectedPass, "T");

    // --- #259: decisions over a Judgment ---

    [Fact]
    public void JudgmentDecision_ComparesProbabilitiesByValue()
        => Agrees("""
            org JInt version "1.0"
            msg P1(id: Id, body: Str)
            judge Scr(body: Str) {
              questions { fraud: noul("fraud") }
            }
            decision Gate(j: Judgment) -> Str first {
              j.fraud >= 1 => "Block"
              else => "Pass"
            }
            actor A[id: Id] {
              state { r: Str = "" f: Float = 0.0 }
              on p: P1 from Ext {
                let j = judge Scr(p.body)
                let g = Gate(j)
                r = g
                f = j.fraud
              }
            }
            verify V {
              input Ext: P1 -> A
              invariant BlockOnlyCertain: forall a in A: a.r == "Block" implies a.f >= 1.0
            }
            """, expectedPass: true);

    [Fact]
    public void JudgmentDecision_ComparesScoresWithTunables()
        => Agrees("""
            org ScoreT version "1.0"
            msg P1(id: Id, body: Str)
            judge Sev(body: Str) {
              questions { sev: score ["low", "mid", "high"] }
            }
            decision Gate(j: Judgment) -> Str first {
              j.sev.score >= tunable(2, 1..2) => "Page"
              else => "Ignore"
            }
            actor A[id: Id] {
              state { r: Str = "" }
              on p: P1 from Ext {
                let j = judge Sev(p.body)
                let g = Gate(j)
                r = g
              }
            }
            verify V {
              input Ext: P1 -> A
              invariant NeverPage: forall a in A: a.r != "Page"
            }
            """, expectedPass: false, "NeverPage");

    [Fact]
    public void JudgmentDecision_FromTwoJudges_RefusesUntypedEquality()
    {
        var spec = AorgParser.Parse("""
            org TwoJ version "1.0"
            msg P1(id: Id, body: Str)
            judge Ja(body: Str) {
              questions { p: noul("p") s: score ["a", "b"] }
            }
            judge Jb(body: Str) {
              questions { p: score ["a", "b"] s: noul("s") }
            }
            decision Gate(j: Judgment) -> Str first {
              j.p == j.s => "Eq"
              else => "Ne"
            }
            actor A[id: Id] {
              state { r: Str = "" }
              on p: P1 from Ext {
                let a = judge Ja(p.body)
                let b = judge Jb(p.body)
                r = Gate(a)
                r = Gate(b)
              }
            }
            verify V {
              input Ext: P1 -> A
              invariant T: forall a in A: a.r != "x"
            }
            """);
        var ex = Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(spec, spec.Verifications[0]));
        Assert.Contains("can't type", ex.Message);
    }
}
