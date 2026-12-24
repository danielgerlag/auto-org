using AutoOrg.Core;

namespace AutoOrg.Tests;

public sealed class TemporalBindingTests
{
    private static OrgSpec Parse(string claims, string extra = "") => AorgParser.Parse($$"""
        org Monitor version "1"
          enum Stage { Ready, Done }
          msg Paid(id: Id, amount: Int, stage: Stage, tags: Set<Str>, rate: Float)
          msg Approved(id: Id, amount: Int, stage: Stage, tags: Set<Str>, rate: Int)
          actor Job[id: Id] {
            state { started: Bool = false done: Bool = false count: Int = 0 stage: Stage = Ready }
          }
          verify Check { {{claims}} }
          {{extra}}
        """);

    [Fact]
    public void BindsScalarPredicatesAndCompositeMessageKey()
    {
        var spec = Parse("""
            temporal Resolves: forall j in Job: whenever j.started && j.count >= -1.5 && Ready == j.stage
                eventually (j.done && j.stage != Ready) || j.escalated within 0 steps
            temporal Order: Paid must_be_preceded_by Approved matching id, amount, stage
            """);
        Assert.Empty(StaticAnalyzer.Analyze(spec));
    }

    [Theory]
    [InlineData("forall j in Missing: whenever true eventually true", "Missing")]
    [InlineData("forall j in Job: whenever x.started eventually j.done", "variable 'x'")]
    [InlineData("forall j in Job: whenever false && j.typo eventually j.done", "typo")]
    [InlineData("forall j in Job: whenever j.started eventually true || bogus(j.done)", "bogus")]
    [InlineData("forall j in Job: whenever j.stage == Typo eventually j.done", "Typo")]
    [InlineData("forall j in Job: whenever j.stage == \"Typo\" eventually j.done", "trigger")]
    [InlineData("forall j in Job: whenever j.count eventually j.done", "Bool")]
    [InlineData("forall j in Job: whenever j.started eventually j.stage", "Bool")]
    [InlineData("forall j in Job: whenever !j.count eventually j.done", "Bool")]
    [InlineData("forall j in Job: whenever j.started eventually j.done > 0", "response")]
    [InlineData("forall j in Job: whenever j.started == 1 eventually true", "trigger")]
    [InlineData("forall j in Job: whenever j.started eventually j.done || j.count", "response")]
    [InlineData("forall j in Job: whenever j.started eventually j.count + 1 > 0", "response")]
    [InlineData("Paid must_be_preceded_by Unknown matching id", "Unknown")]
    [InlineData("Unknown must_be_preceded_by Approved matching id", "Unknown")]
    [InlineData("Paid must_be_preceded_by Approved matching id, id", "duplicate")]
    [InlineData("Paid must_be_preceded_by Approved matching id, typo", "typo")]
    [InlineData("Paid must_be_preceded_by Approved matching id, rate", "rate")]
    [InlineData("Paid must_be_preceded_by Approved matching id, tags", "tags")]
    [InlineData("Paid must_be_preceded_by Approved matching amount", "shared Id")]
    public void RejectsInvalidClaimsBeforeExploration(string claim, string detail)
    {
        var spec = Parse($"temporal Invalid: {claim}");
        Assert.Contains(StaticAnalyzer.Analyze(spec), d => d is { Code: "AORG031", Severity: "ERROR" } &&
            d.Message.Contains("Invalid") && d.Message.Contains(detail));
    }

    [Fact]
    public void DeclaredEscalatedFieldShadowsVirtualBool()
    {
        var spec = Parse("temporal Test: forall x in Other: whenever true eventually x.escalated",
            "actor Other { state { escalated: Int = 0 } }");
        Assert.Contains(StaticAnalyzer.Analyze(spec), d => d.Code == "AORG031" && d.Message.Contains("Int"));
    }

    [Fact]
    public void EverySharedIdMustBeMatched()
    {
        var spec = Parse("temporal Order: A must_be_preceded_by B matching id",
            "msg A(id: Id, tenant: Id) msg B(tenant: Id, id: Id)");
        Assert.Contains(StaticAnalyzer.Analyze(spec), d => d.Code == "AORG031" && d.Message.Contains("tenant"));
    }

    [Fact]
    public void SharedNonIdFieldsCanMatchWhenThereIsNoSharedId()
    {
        var spec = Parse("temporal Order: A must_be_preceded_by B matching token, ok, label",
            "msg A(token: Hash, ok: Bool, label: Str) msg B(token: Hash, ok: Bool, label: Str)");
        Assert.Empty(StaticAnalyzer.Analyze(spec));
    }

    [Fact]
    public void RejectsInvalidBoundsAndEmptyKeysEvenForDirectAstCallers()
    {
        var spec = Parse("");
        var verify = spec.Verifications.Single() with
        {
            Responses = [new("Late", "j", "Job", new LiteralExpr(true), new LiteralExpr(true), -1)],
            Precedences = [new("Unkeyed", "Paid", "Approved", [])]
        };
        var errors = TemporalBindings.Validate(spec, verify);
        Assert.Contains(errors, d => d.Message.Contains("Late") && d.Message.Contains("deadline"));
        Assert.Contains(errors, d => d.Message.Contains("Unkeyed") && d.Message.Contains("at least one"));
    }

    [Theory]
    [InlineData("invariant Same: true")]
    [InlineData("temporal Same: eventually true")]
    [InlineData("temporal Same: Paid must_be_preceded_by Approved matching id")]
    [InlineData("temporal Same: forall j in Job: whenever j.started eventually true")]
    public void ClaimNamesShareOneNamespace(string other)
    {
        var spec = Parse($"{other} temporal Same: forall j in Job: whenever j.started eventually j.done");
        Assert.Contains(StaticAnalyzer.Analyze(spec), d => d.Code == "AORG031" && d.Message.Contains("duplicate property"));
    }

    [Fact]
    public void DuplicateBlockNameChecksApplyWithoutMonitors()
    {
        var monitored = Parse("temporal Order: Paid must_be_preceded_by Approved matching id", "verify Check {}");
        Assert.Contains(StaticAnalyzer.Analyze(monitored), d => d.Code == "AORG031" && d.Message.Contains("duplicate verify"));
        var legacy = Parse("temporal Old: eventually true", "verify Check {}");
        Assert.Contains(StaticAnalyzer.Analyze(legacy), d => d is { Code: "AORG031", Location: not null } &&
            d.Message.Contains("duplicate verify"));
    }
}
