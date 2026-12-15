using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Tests;

public sealed class ProofReferenceTests
{
    private const string Source = """
        org Demo version "1" {
          enum Status { Ready, Waiting }
          role Manager { sla: 1h on_timeout -> default_reject }
          msg Start(id: Id, amount: Int)
          actor Gate keyed_by(id: Id) {
            state { open: Bool = false status: Status = Waiting }
            on m: Start from Client { open = true }
          }
          verify V {
            world_emit Client : Start -> Gate
            invariant Closed: always forall g in Gate: !g.open
            temporal Opens: eventually forall g in Gate: g.open
          }
        }
        """;

    [Theory]
    [InlineData("always forall g in Gate: !g.open", "always forall g in Gaet: !g.open", "Closed", "Gaet")]
    [InlineData("eventually forall g in Gate:", "eventually forall g in Gaet:", "Opens", "Gaet")]
    [InlineData("!g.open", "true || !g.opne", "Closed", "opne")]
    [InlineData("!g.open", "!x.open", "Closed", "x")]
    [InlineData("!g.open", "!g.open.missing", "Closed", "missing")]
    [InlineData("!g.open", "is_empty({Manger})", "Closed", "Manger")]
    [InlineData("!g.open", "g.status != Waitng", "Closed", "Waitng")]
    [InlineData("!g.open", "counnt({Manager}) == 1", "Closed", "counnt")]
    [InlineData("!g.open", "min(1) == 1", "Closed", "min")]
    [InlineData("!g.open", "agent_steps >= 0", "Closed", "agent_steps")]
    [InlineData("forall g in Gate: !g.open", "correlation_costs == 0", "Closed", "correlation_costs")]
    [InlineData("Start -> Gate", "Strat -> Gate", "world_emit", "Strat")]
    [InlineData("Start -> Gate", "Start -> Gaet", "world_emit", "Gaet")]
    public void InvalidReferences_PreventCertification(string before, string after, string clause, string badName)
    {
        var spec = AorgParser.Parse(Source.Replace(before, after));
        var error = Assert.Single(StaticAnalyzer.Analyze(spec), d => d.Severity == "ERROR");
        Assert.Equal("AORG030", error.Code);
        Assert.Contains("V", error.Message);
        Assert.Contains(clause, error.Message);
        Assert.Contains(badName, error.Message);
        Assert.Contains("line ", error.Message);
        var result = ProofCertifier.Certify(spec);
        Assert.Null(result.Certificate);
        Assert.Contains(result.Failures, f => f.Contains(error.Message));
    }

    [Theory]
    [InlineData("verify", "--fail-on-vacuity")]
    [InlineData("build", "--strict")]
    [InlineData("prove", "--no-strengthen")]
    public async Task Cli_RejectsMisspelledActorAtItsSourceLocation(string command, string option)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.aorg");
        var bundle = Path.ChangeExtension(path, ".orgir.json");
        try
        {
            await File.WriteAllTextAsync(path, Source.Replace("always forall g in Gate:", "always forall g in\n      Gaet:"));
            var output = new StringWriter();
            var code = await AorgCliRunner.RunAsync([command, path, option, "--no-color"], output, output);
            Assert.Equal(1, code);
            Assert.Contains($"AORG030: {Path.GetFileName(path)}:12:7:", output.ToString());
            Assert.Contains("Gaet", output.ToString());
            Assert.False(File.Exists(bundle));
        }
        finally
        {
            File.Delete(path);
            File.Delete(bundle);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectEngines_RejectUnknownActorBeforeExplorationOrDomainFiltering(bool temporal)
    {
        var spec = AorgParser.Parse(Source.Replace("verify V", "domain D { actors: [Gate] } verify V"));
        var v = spec.Verifications.Single();
        var bad = (temporal ? v.Temporals : v.Invariants).Single() with { TargetCollection = "Gaet" };
        var detached = v with { Invariants = temporal ? [] : [bad], Temporals = temporal ? [bad] : [] };
        var result = OrgModelChecker.Verify(spec, detached, failOnVacuity: true);
        Assert.False(result.Passed);
        Assert.Equal(0, result.ExploredStates);
        Assert.Contains("Gaet", result.ViolatedProperty);
        Assert.False(CompositionalVerifier.Verify(spec, detached).Passed);
        Assert.Contains("Gaet", Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(spec, detached)).Message);
        Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlcConfig(spec, detached));
        var report = InductiveInvariantProver.Prove(spec with { Verifications = [detached] });
        Assert.False(report.Passed);
        Assert.Contains(report.Obligations, o => o.Detail.Contains("Gaet"));
    }

    [Fact]
    public void Contracts_BindMessageFieldsAndExternParametersInTheirOwnScope()
    {
        var spec = AorgParser.Parse("""
            org Contracts version "1" {
              msg M(n: Int)
              domain Producer { exports: [M] guarantee G: forall m in M: m.n >= 0 }
              domain Consumer { imports: [M] assume A: forall x in M: x.n >= 0 }
              extern fn cap(n: Int) -> Int ensures result <= n
            }
            """);
        Assert.Empty(StaticAnalyzer.Analyze(spec));
        var invalid = AorgParser.Parse("""
            org Contracts version "1" {
              msg M(n: Int)
              domain Producer { exports: [M] guarantee G: forall m in M: m.escalated }
              domain Consumer { imports: [M] assume A: forall x in M: m.n >= 0 }
              extern fn cap(n: Int) -> Int ensures result <= nn
            }
            """);
        var errors = StaticAnalyzer.Analyze(invalid);
        Assert.Contains(errors, d => d.Message.Contains("Producer") && d.Message.Contains("escalated") && d.Message.Contains("line 3:"));
        Assert.Contains(errors, d => d.Message.Contains("Consumer") && d.Message.Contains("line 4:"));
        Assert.Contains(errors, d => d.Message.Contains("cap") && d.Message.Contains("nn") && d.Message.Contains("line 5:"));
        Assert.False(InductiveInvariantProver.Prove(invalid).Passed);
    }

    [Fact]
    public void UnknownContractMessage_IsRejectedEvenWhenInvokingInductionDirectly()
    {
        var spec = AorgParser.Parse("""
            org Contracts version "1" {
              msg M(n: Int)
              domain D { exports: [M] guarantee G: forall m in Missing: true }
            }
            """);
        var error = Assert.Single(StaticAnalyzer.Analyze(spec));
        Assert.Equal("AORG023", error.Code);
        Assert.Contains("Missing", error.Message);
        var obligation = Assert.Single(InductiveInvariantProver.Prove(spec).Obligations);
        Assert.Equal("D.G", obligation.Subject);
        Assert.False(obligation.Holds);
    }

    [Fact]
    public void ValidScopes_StillCheckTheActualPredicate()
    {
        var spec = AorgParser.Parse(Source);
        Assert.Equal("Closed", OrgModelChecker.Verify(spec, spec.Verifications.Single()).ViolatedProperty);
        var valid = AorgParser.Parse(Source.Replace("!g.open", """
            (g.status == Waiting || g.escalated) && Manager in {Manager}
                invariant Budget: always correlation_cost <= 1 && correlation_tokens >= 0 && agent_steps == 0
                invariant Calls: always min(abs(-1), max(2, 3)) == 1 && size({Ready}) == len("x")
                  && count({}) == 0 && is_empty({}) && non_empty({Waiting}) && not_empty("ok")
            """));
        Assert.Empty(StaticAnalyzer.Analyze(valid));
        Assert.True(OrgModelChecker.Verify(valid, valid.Verifications.Single()).Passed);
        Assert.True(ProofCertifier.Certify(valid).Passed);
    }
}
