using AutoOrg.Core;
using AutoOrg.Verify;
using AutoOrg.Tests.Fuzz;
using AutoOrg.Verify.Induction;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>
/// Per-spec translation validation: proved obligations carry evidence that real kernel turns of their handlers are
/// outcomes the SMT encoding admits, and a kernel that disagrees with the encoding unvalidates the proof.
/// </summary>
public sealed class TranslationValidationTests
{
    private const string Counter = """
        org Counter version "1.0.0" {
          msg Bump(id: Id, by: Int)
          actor Tally keyed_by(id: Id) {
            state { total: Int = 0 big: Bool = false }
            on b: Bump from Client {
              require b.by > 0 && b.by < 100
              require total < 1000000
              total = total + b.by
              if total > 10 { big = true }
            }
          }
          verify V {
            world_emit Client : Bump -> Tally
            invariant NonNegative: always forall t in Tally: t.total >= 0
            invariant BigWhenLarge: always forall t in Tally: t.total > 10 implies t.big
          }
        }
        """;

    private static InductionReport Prove(string source, OrgSpec? kernel = null) =>
        InductiveInvariantProver.Prove(AorgParser.Parse(source),
            new() { Solver = SmtSolverFactAttribute.Info, ValidationSeed = 7, ValidationKernelSpec = kernel });

    [SmtSolverFact]
    public void ProvedObligationsCarryAgreeingKernelEvidence()
    {
        var report = Prove(Counter);
        foreach (var o in report.Obligations)
        {
            Assert.True(o.Holds, o.Detail);
            var v = Assert.IsType<TranslationValidationEvidence>(o.Validation);
            Assert.Equal(0, v.Mismatches);
            Assert.True(v.Committed > 0 && v.RolledBack > 0 && v.SolverGenerated > 0, v.ToString());
            Assert.Equal(v.BranchesFeasible, v.BranchesCovered);
            Assert.Equal(7, v.Seed);
            Assert.Equal(["Tally on Bump"], v.Handlers);
            Assert.True(o.FuzzValidated);
        }
    }

    [SmtSolverTheory]
    [InlineData("total = total + b.by", "total = total + b.by + 1")]
    [InlineData("if total > 10", "if !(total > 10)")]
    [InlineData("require b.by > 0 && b.by < 100", "require b.by > 0")]
    public void KernelOutsideTheEncodingIsAMismatchAndUnvalidatesTheProof(string encoded, string executed)
    {
        // A kernel that rolls back where the encoding commits is a sound over-approximation, not a mismatch.
        var report = Prove(Counter, AorgParser.Parse(Counter.Replace(encoded, executed)));
        var proved = report.Obligations.Where(o => o.Holds).ToList();
        Assert.NotEmpty(proved);
        foreach (var o in proved)
        {
            Assert.True(o.Validation!.Mismatches > 0, o.Validation.ToString());
            Assert.Contains("Tally on Bump", o.Validation.FirstMismatch);
            Assert.False(o.FuzzValidated);
        }
        Assert.Contains(report.Notes, n => n.Contains("likely encoder bug", StringComparison.Ordinal));
    }

    private const string Calls = """
        org Calls version "1.0.0" {
          tool Db { effect: read_only op get(x: Int) -> Int }
          tool Pay { effect: external_irreversible op send(x: Int) -> Str }
          msg Go(id: Id, n: Int)
          actor Caller keyed_by(id: Id) {
            state { runs: Int = 0 }
            on g: Go from Client {
              require g.n > 0 && g.n < 1000 && runs < 1000
              let v = call Db.get(g.n)
              call Pay.send(g.n)
              runs = runs + 1
            }
          }
          verify V {
            world_emit Client : Go -> Caller
            invariant NonNegative: always forall c in Caller: c.runs >= 0
          }
        }
        """;

    [SmtSolverTheory]
    [InlineData("call Db.get(g.n)", "call Db.get(g.n + 1)")]
    [InlineData("call Pay.send(g.n)", "call Pay.send(g.n + 1)")]
    public void RequestArgumentsAndIrreversibleIntentsMustMatch(string encoded, string executed)
    {
        Assert.Equal(0, Assert.Single(Prove(Calls).Obligations).Validation!.Mismatches);
        var o = Assert.Single(Prove(Calls, AorgParser.Parse(Calls.Replace(encoded, executed))).Obligations);
        Assert.True(o.Validation!.Mismatches > 0, o.Validation.ToString());
        Assert.False(o.FuzzValidated);
    }

    [SmtSolverFact]
    public void AProducerMismatchUnvalidatesProofsThatAssumedItsGuarantee()
    {
        var example = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "EnterpriseOrderFlow"));
        var copy = Directory.CreateTempSubdirectory("aorg-tv-ag-");
        try
        {
            foreach (var file in Directory.GetFiles(example, "*.aorg", SearchOption.AllDirectories))
            {
                var target = Path.Combine(copy.FullName, Path.GetRelativePath(example, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            var spec = AorgParser.ParseFile(Path.Combine(copy.FullName, "order-flow.aorg"));
            var intake = Path.Combine(copy.FullName, "domains", "intake.aorg");
            File.WriteAllText(intake, File.ReadAllText(intake).Replace("emit OrderApproved(req.order_id, req.amount)", "emit OrderApproved(req.order_id, req.amount + 1)"));
            var report = InductiveInvariantProver.Prove(spec, new()
            {
                Solver = SmtSolverFactAttribute.Info, ValidationSeed = 7,
                ValidationKernelSpec = AorgParser.ParseFile(Path.Combine(copy.FullName, "order-flow.aorg"))
            });
            foreach (var subject in new[] { "FulfillmentActor.NonNegativeShipped", "Fulfillment.PositiveOrders" })
            {
                var o = Assert.Single(report.Obligations, o => o.Subject == subject);
                Assert.True(o.Holds, o.Detail);
                Assert.True(o.Validation!.Mismatches > 0, o.Validation.ToString());
                Assert.False(o.FuzzValidated);
            }
        }
        finally
        {
            copy.Delete(recursive: true);
        }
    }

    /// <summary>
    /// On generated specs (the differential fuzzer's fragment), every committed kernel turn of a proved obligation's
    /// handlers must be an outcome the encoding admits. Budget: AORG_TV_SPECS (default 6), AORG_TV_SEED (default 1).
    /// </summary>
    [SmtSolverFact]
    public void GeneratedSpecs_KernelTurnsStayInsideTheEncoding()
    {
        int specs = int.TryParse(Environment.GetEnvironmentVariable("AORG_TV_SPECS"), out var n) && n > 0 ? n : 6;
        int seed = int.TryParse(Environment.GetEnvironmentVariable("AORG_TV_SEED"), out var s) ? s : 1;
        var mismatches = new List<string>();
        int validated = 0;
        for (int i = int.Parse(Environment.GetEnvironmentVariable("AORG_TV_FIRST") ?? "0"); i < specs; i++)
        {
            var text = new FuzzGenerator(unchecked(seed * 7919 + i)).Generate().Render();
            if (Environment.GetEnvironmentVariable("AORG_TV_DUMP") is { Length: > 0 } dumpDir) File.WriteAllText(Path.Combine(dumpDir, $"tv_{unchecked(seed * 7919 + i)}.aorg"), text);
            var spec = AorgParser.Parse(text);
            var report = InductiveInvariantProver.Prove(spec, InductionFuzzer.Options(SmtSolverFactAttribute.Info));
            foreach (var o in report.Obligations.Where(o => o.Validation is not null))
            {
                validated++;
                if (o.Validation!.Mismatches > 0) mismatches.Add($"seed {unchecked(seed * 7919 + i)} {o.Subject}: {o.Validation.FirstMismatch}");
            }
        }
        Assert.True(validated > 0, "no obligation was validated");
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }

    [SmtSolverFact]
    public void ValidationCanBeDisabled()
    {
        var report = InductiveInvariantProver.Prove(AorgParser.Parse(Counter), new() { Solver = SmtSolverFactAttribute.Info, ValidationSamples = 0 });
        Assert.All(report.Obligations, o => Assert.Null(o.Validation));
        Assert.All(report.Obligations, o => Assert.True(o.FuzzValidated));
    }

    [SmtSolverFact]
    public void CertificatesRecordTheEvidence()
    {
        var result = ProofCertifier.Certify(AorgParser.Parse(Counter), "induction",
            inductionOptions: new() { Solver = SmtSolverFactAttribute.Info, ValidationSeed = 7 });
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var unbounded = result.Certificate!.Properties.Where(p => p.IsUnbounded).ToList();
        Assert.NotEmpty(unbounded);
        Assert.All(unbounded, p => Assert.Equal(0, p.TranslationValidation!.Mismatches));
    }
}

public sealed class SmtSolverTheoryAttribute : TheoryAttribute
{
    public SmtSolverTheoryAttribute()
    {
        if (SmtSolverLocator.Locate(out _) is null)
            Skip = "No SMT solver available (install z3/cvc5, or `pip install z3-solver`, or set AORG_SMT_SOLVER).";
    }
}
