using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public sealed class EffectModelCheckerTests
{
    private const string Once = "effect Once: at_most_once on Bank.pay(id, amount) from Desk by id";
    private const string Approval = "effect Approval: always on Bank.pay(id, amount) from Desk: amount > 100 implies approved_by(Lead, id, amount)";

    private static OrgSpec Payments(string body, string properties, string bounds = "AutoDomains: {false} value: {101}",
        string handlers = "", bool reentrant = false) => AorgParser.Parse($$"""
        org Payments version "1.0" {
          msg Pay(id: Id, value: Int)
          msg Retry(id: Id)
          role_task ApprovePay(id: Id) { prompt: "Approve?" response { approved: Bool } authorizes when approved }
          role Lead { sla: 1h on_timeout -> expire }
          tool Bank { effect: external_irreversible op pay(id: Id, amount: Int) -> Str op refund(id: Id) -> Str }
          tool Api { effect: read_only op check(id: Id) -> Bool }
          {{(reentrant ? "reentrant " : "")}}actor Desk keyed_by(id: Id) {
            state { total: Int = 0 }
            on p: Pay from Client { {{body}} }
            {{handlers}}
          }
          verify V {
            bounds { {{bounds}} }
            world_emit Client : Pay -> Desk
            {{properties}}
          }
        }
        """);

    [Fact]
    public void DetachedScenario_ChecksFinalDraftAndExplainsActualArguments()
    {
        var spec = Payments("call Bank.pay(p.id, p.value) total = 50",
            "effect Total: always on Bank.pay(id, amount) from Desk: amount == state.total");
        var verify = spec.Verifications.Single();
        var detached = spec with { Verifications = [] };
        var report = OrgModelChecker.Verify(detached, verify);

        Assert.Equal("EffectViolation", report.FailureKind);
        Assert.Equal("Total", report.ViolatedProperty);
        var last = report.CounterexampleTrace![^1];
        Assert.Contains("amount=101", last.Action);
        Assert.Equal("0", last.State!.Actors["Desk"]["K1"]["total"]);
        Assert.Equal("Desk[K1]", OrgModelChecker.ExplainViolation(detached, verify, report)!.Instance);
        Assert.NotNull(TraceLocator.LocateProperty(verify, report.ViolatedProperty));
        Assert.True(OrgModelChecker.Verify(spec, verify with { Effects = null }).Passed);
    }

    [Fact]
    public void DerivedDomains_FollowEffectThresholdThroughActualArguments()
    {
        var spec = Payments("call Bank.pay(p.id, p.value + 5)", Approval, "value: {1} MaxWorldInputsPerKey: {1}");
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.Equal("Approval", report.ViolatedProperty);
        Assert.Contains("amount=101", report.CounterexampleTrace![^1].Action);
    }

    [Theory]
    [InlineData("total", true)]
    [InlineData("total + 1", false)]
    public void Approval_RequiresTheExactCurrentGrant(string amount, bool expected)
    {
        const string request = """
            total = p.value
            assign ApprovePay(p.id) -> {Lead} on_hash effect_hash("Bank.pay", p.id, total)
            """;
        var grant = $"on g: ApprovePay from Lead {{ require g.approved call Bank.pay(g.id, {amount}) }}";
        var spec = Payments("require total == 0 " + request, Approval, handlers: grant);
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single(), failOnVacuity: true);
        Assert.Equal(expected, report.Passed);
        if (expected)
        {
            // The grant can commit before the second Pay, while it is pending or after its guard blocks it.
            Assert.Equal(3, report.Coverage!.EffectTriggers!["Approval"]);
            // Without the guard two identical requests can overlap, but only one grant can spend the gate.
            var overlap = Payments(request, Approval, handlers: grant);
            Assert.Equal("Approval", OrgModelChecker.Verify(overlap, overlap.Verifications.Single()).ViolatedProperty);
        }
        else
        {
            Assert.Equal("Approval", report.ViolatedProperty);
            Assert.Contains("amount=102", report.CounterexampleTrace![^1].Action);
        }
    }

    [Fact]
    public void SameFieldsAndMailbox_DifferentCommittedHistory_MustNotMerge()
    {
        var spec = Payments("""
            let payNow = call Api.check(p.id)
            if payNow { call Bank.pay(p.id, p.value) }
            emit Retry(p.id) -> Desk
            """, Once, handlers: "on r: Retry from Desk { call Bank.pay(r.id, 1) }");
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.Equal("Once", report.ViolatedProperty);
        Assert.Contains("Desk[K1]:once:Bank.pay", report.CounterexampleTrace![^1].PreviousState!.Globals["effectLedger"]);
    }

    [Fact]
    public void ReentrantResume_SeesTheInterveningCommit()
    {
        var spec = Payments("""
            require total == 0
            call Api.check(p.id)
            total = p.value
            call Bank.pay(p.id, p.value)
            """, Once, "AutoDomains: {false} value: {1, 2} MaxWorldInputsPerKey: {2}", reentrant: true);
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.Equal("Once", report.ViolatedProperty);
        Assert.IsType<ActorResumeEvent>(report.CounterexampleTrace![^1].Event);
    }

    [Fact]
    public void Once_IsPerInstanceAndReductionsStayOff()
    {
        const string bounds = """Id: {"K1", "K2"} AutoDomains: {false} value: {5}""";
        var unguarded = Payments("call Bank.pay(p.id, p.value)", Once, bounds);
        Assert.Equal("Once", OrgModelChecker.Verify(unguarded, unguarded.Verifications.Single()).ViolatedProperty);

        var spec = Payments("require total == 0 total = p.value call Bank.pay(p.id, total)", Once, bounds);
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single(), failOnVacuity: true);
        Assert.True(report.Passed, report.ViolatedProperty);
        Assert.Empty(report.Reductions!);
        Assert.True(report.Coverage!.EffectTriggers!["Once"] >= 2);
    }

    [Fact]
    public void Once_RejectsAnActualKeyOutsideTheWriterInstance()
    {
        var spec = Payments("""call Bank.pay("other", p.value)""", Once);
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.Equal("Once", report.ViolatedProperty);
        Assert.Contains("id=other", report.CounterexampleTrace![^1].Action);
    }

    [Theory]
    // One delivery with only the first input, either of two in flight, and the last remaining copy.
    [InlineData("call Bank.pay(p.id, p.value)", 4)]
    [InlineData("call Bank.pay(p.id, p.value) require false", 0)]
    public void Coverage_SeparatesCommittedMatchesFromTriggers(string body, int matches)
    {
        var spec = Payments(body, Approval, "AutoDomains: {false} value: {5}");
        var verify = spec.Verifications.Single();
        var report = OrgModelChecker.Verify(spec, verify);
        Assert.True(report.Passed, report.ViolatedProperty);
        Assert.Equal(0, report.Coverage!.EffectTriggers!["Approval"]);
        Assert.Contains(report.Coverage.Findings, f => f.Contains($"matches={matches}, triggers=0"));
        Assert.Contains(report.Coverage.Findings, f => f.Contains("unprotected irreversible operation: Bank.refund"));
        var strict = OrgModelChecker.Verify(spec, verify, failOnVacuity: true);
        Assert.Equal("Vacuity", strict.FailureKind);
        Assert.Equal("Approval", strict.ViolatedProperty);
    }
}
