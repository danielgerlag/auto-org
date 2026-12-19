using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>`Msg.field` bounds, the static domain-gap detector and `--refine-domains`.</summary>
public sealed class DomainRefinementTests
{
    // Deposits accumulate into an Int balance: the derived domains stay near the compared constants, so two large
    // deposits (an int overflow, which aborts the turn) are never tried.
    private const string Ledger = """
        org Ledger version "1.0.0" {
          msg Deposit(acct: Id, amount: Int)
          msg Withdraw(acct: Id, amount: Int, memo_count: Int)
          actor Account keyed_by(acct: Id) {
            state { balance: Int = 100 }
            on d: Deposit from Client {
              require d.amount > 0
              balance = balance + d.amount
            }
            on w: Withdraw from Client {
              require w.amount > 0 && w.amount <= balance
              balance = balance - w.amount
            }
          }
          verify Safety {
            bounds { Id: {"A1"} MaxWorldInputsPerKey: {2} }
            world_emit Client : Deposit -> Account
            world_emit Client : Withdraw -> Account
            invariant NonNegative: always forall a in Account: a.balance >= 0
          }
        }
        """;

    private static IReadOnlyList<object> AmountDomain(OrgSpec spec, VerifyDecl verify, string message)
    {
        var msg = spec.Messages.Single(m => m.Name == message);
        return ValueDomains.For(spec, verify).MessageFieldDomain(msg, msg.Fields.Single(f => f.Name == "amount"), "Account");
    }

    [Fact]
    public void QualifiedBound_AddsValuesToThatMessageFieldOnly()
    {
        var spec = AorgParser.Parse(Ledger.Replace("MaxWorldInputsPerKey: {2}", "MaxWorldInputsPerKey: {2} Deposit.amount: {4242}"));
        var verify = spec.Verifications[0];
        Assert.Equal(new object[] { 4242 }, verify.Bounds["Deposit.amount"]);
        Assert.Contains(4242, AmountDomain(spec, verify, "Deposit"));
        Assert.DoesNotContain(4242, AmountDomain(spec, verify, "Withdraw"));
        Assert.Empty(ProofReferenceBinder.Analyze(spec));
    }

    [Fact]
    public void QualifiedBound_ForAnUndeclaredFieldIsRejected()
    {
        var spec = AorgParser.Parse(Ledger.Replace("MaxWorldInputsPerKey: {2}", "MaxWorldInputsPerKey: {2} Deposit.amout: {1}"));
        Assert.Contains(ProofReferenceBinder.Analyze(spec), e => e.ToString().Contains("Deposit.amout", StringComparison.Ordinal));
    }

    [Fact]
    public void GapDetector_NamesTheAccumulationAndSuggestsCandidateValues()
    {
        var spec = AorgParser.Parse(Ledger);
        var verify = spec.Verifications[0];
        var domain = AmountDomain(spec, verify, "Deposit");
        var gap = ValueDomains.For(spec, verify).GapOf("msg:Deposit.amount", "Int", domain);

        Assert.NotNull(gap);
        Assert.Contains(gap.Constructs, c => c == "accumulation `balance = balance + d.amount`");
        Assert.NotEmpty(gap.Suggested);
        Assert.All(gap.Suggested, v => Assert.DoesNotContain(v, domain));
        Assert.Contains("Deposit.amount: {", gap.Note, StringComparison.Ordinal);
        Assert.Contains(gap.Note, OrgModelChecker.Verify(spec, verify).Warnings!);
    }

    [Fact]
    public void GapDetector_IsSilentForAScalarComparedWithConstants()
    {
        var spec = AorgParser.Parse("""
            org Gate version "1.0.0" {
              msg Pay(id: Id, amount: Int)
              actor Payer keyed_by(id: Id) {
                state { big: Bool = false }
                on p: Pay from Client { if p.amount > 500 { big = true } }
              }
              verify V {
                world_emit Client : Pay -> Payer
                invariant Ok: always forall x in Payer: x.big || !x.big
              }
            }
            """);
        var verify = spec.Verifications[0];
        var msg = spec.Messages[0];
        var domain = ValueDomains.For(spec, verify).MessageFieldDomain(msg, msg.Fields[1], "Payer");
        Assert.Null(ValueDomains.For(spec, verify).GapOf("msg:Pay.amount", "Int", domain));
    }

    private static DomainRefinement Manual(string bound, params object[] values) => new(
        new Dictionary<string, IReadOnlyList<RefinedValue>> { [bound] = values.Select(v => new RefinedValue(v, "test")).ToList() }, []);

    [Fact]
    public void Refine_ReportsAVerdictTheDerivedDomainsMissed()
    {
        var spec = AorgParser.Parse(Ledger);
        var verify = spec.Verifications[0];
        Assert.True(OrgModelChecker.Verify(spec, verify).Passed);

        var outcome = DomainRefiner.Refine(spec, verify, Manual("Deposit.amount", 1_073_741_823));

        Assert.True(outcome.Baseline.Passed);
        Assert.False(outcome.Report.Passed);
        Assert.True(outcome.VerdictChanged);
        Assert.Contains(outcome.Findings(), f => f.Contains("PASS -> VIOLATION", StringComparison.Ordinal)
            && f.Contains("Deposit.amount={1073741823}", StringComparison.Ordinal));
        Assert.Equal(new object[] { 1_073_741_823 }, outcome.Refined.Bounds["Deposit.amount"]);
    }

    [Fact]
    public void Refine_ReportsNewlyReachedInvariantBoundaries()
    {
        // With amounts of 60 only, the balance (100, 40, 160, ...) is never exactly 0, so `balance >= 0` is never tight.
        var spec = AorgParser.Parse(Ledger.Replace("MaxWorldInputsPerKey: {2}", "MaxWorldInputsPerKey: {2} amount: {60} AutoDomains: {false}"));
        var outcome = DomainRefiner.Refine(spec, spec.Verifications[0], Manual("Withdraw.amount", 100));

        Assert.False(outcome.VerdictChanged);
        Assert.Equal(["Account `a.balance >= 0` (a.balance = 0)"], outcome.NewBoundaries);
        Assert.Contains(outcome.Findings(), f => f.Contains("reach the boundary of Account `a.balance >= 0`", StringComparison.Ordinal));
    }

    [Fact]
    public void Plan_SkipsBoundsOnlyBlocks()
    {
        var spec = AorgParser.Parse(Ledger.Replace("MaxWorldInputsPerKey: {2}", "MaxWorldInputsPerKey: {2} AutoDomains: {false}"));
        var harvest = new DomainHarvest(true, "test", [new("msg:Deposit.amount", 7777, "test")], [], 0);
        var plan = DomainRefiner.Plan(spec, spec.Verifications[0], harvest);
        Assert.True(plan.IsEmpty);
        Assert.Single(plan.Notes);
    }

    [Fact]
    public void Plan_PrefersTheFieldsOwnValuesAndMapsOthersThroughTheirClass()
    {
        var spec = AorgParser.Parse(Ledger);
        var verify = spec.Verifications[0];
        var harvest = new DomainHarvest(true, "test",
        [
            new("msg:Withdraw.amount", 7777, "own"),
            new("state:Account.balance", 8888, "pre-state"),
            new("msg:Withdraw.memo_count", 9999, "unrelated"),
            new("msg:Withdraw.amount", 2.5, "not an Int")
        ], [], 0);

        var plan = DomainRefiner.Plan(spec, verify, harvest);
        var withdraw = plan.Added["Withdraw.amount"].Select(v => v.Value).ToList();

        Assert.Equal(7777, withdraw[0]);
        Assert.Contains(8888, withdraw);
        Assert.DoesNotContain(9999, withdraw);
        Assert.DoesNotContain(2.5, withdraw);
        Assert.Equal(9999, plan.Added["Withdraw.memo_count"].Single().Value);
        Assert.Contains(plan.Added["Deposit.amount"], v => Equals(v.Value, 7777) && v.Source == "own, via Withdraw.amount");
    }

    [Fact]
    public void Certificate_RecordsTheRefinedBounds()
    {
        var spec = AorgParser.Parse(Ledger);
        var result = ProofCertifier.Certify(spec, refineDomains: _ => Manual("Withdraw.amount", 4242));

        var bounds = Assert.Single(result.Certificate!.Bounds);
        Assert.Equal(["4242"], bounds.RefinedBounds!["Withdraw.amount"]);
        Assert.Contains("4242", bounds.DerivedDomains!["msg:Withdraw.amount"], StringComparison.Ordinal);
        Assert.False(bounds.Bounds.ContainsKey("Withdraw.amount"));
    }

    [Fact]
    public void QualifiedBound_SplitsAtTheLastDotForAliasedMessages()
    {
        var spec = AorgParser.Parse(Ledger);
        var aliased = spec with
        {
            Messages = spec.Messages.Select(m => m.Name == "Deposit" ? m with { Name = "lib.Deposit" } : m).ToList(),
            Verifications = [spec.Verifications[0] with
            {
                Bounds = new Dictionary<string, IReadOnlyList<object>>(spec.Verifications[0].Bounds) { ["lib.Deposit.amount"] = [5] }
            }]
        };
        Assert.DoesNotContain(ProofReferenceBinder.Analyze(aliased), e => e.ToString().Contains("lib.Deposit.amount", StringComparison.Ordinal));
    }

    [Fact]
    public void QualifiedBound_OnlyAddsTunableRepresentatives()
    {
        const string source = """
            org Tuned version "1.0.0" {
              msg Pay(id: Id, amount: Int)
              decision Big(a: Int) -> Bool by table(first) {
                when a > tunable(50, 0..100) => true
                when true => false
              }
              actor Payer keyed_by(id: Id) {
                state { hit: Bool = false }
                on p: Pay from Client {
                  require p.amount != 40
                  let big = decide Big(p.amount)
                  if big == true { hit = true }
                }
              }
              verify V {
                BOUNDS
                world_emit Client : Pay -> Payer
                invariant Ok: always forall x in Payer: x.hit || !x.hit
              }
            }
            """;
        IReadOnlyList<double> Tunable(string bounds)
        {
            var spec = AorgParser.Parse(source.Replace("BOUNDS", bounds));
            var verify = spec.Verifications[0];
            var tunable = ExprEvaluator.TunablesInEvaluationOrder(spec.Decisions[0].Rows[0].Condition).Single();
            return ValueDomains.For(spec, verify).TunableDomain("Big", 0, tunable);
        }
        var derived = Tunable("");
        var refined = Tunable("bounds { Pay.amount: {10} }");
        Assert.Contains(10.0, refined);
        Assert.All(derived, v => Assert.Contains(v, refined));
    }

    [Fact]
    public void FormatValue_WritesBoundSyntaxWithoutExponents()
    {
        Assert.Equal("0.00001", ValueDomains.FormatValue(1e-5));
        Assert.Equal("-2.5", ValueDomains.FormatValue(-2.5));
        Assert.Equal("7", ValueDomains.FormatValue(7));
    }

    [Fact]
    public void Certify_KeepsTheDerivedDomainsWhenTheRefinementExceedsMaxStates()
    {
        var baseline = OrgModelChecker.Verify(AorgParser.Parse(Ledger), AorgParser.Parse(Ledger).Verifications[0]);
        var spec = AorgParser.Parse(Ledger.Replace("MaxWorldInputsPerKey: {2}", $"MaxWorldInputsPerKey: {{2}} MaxStates: {{{baseline.ExploredStates + 1}}}"));
        Assert.True(OrgModelChecker.Verify(spec, spec.Verifications[0]).Passed);

        var result = ProofCertifier.Certify(spec, refineDomains: _ => Manual("Withdraw.amount", 1, 2, 3, 4, 5, 6, 7, 8, 9, 11, 12, 13));

        Assert.True(result.Passed, string.Join("; ", result.Failures));
        Assert.Empty(result.AppliedRefinements);
        Assert.Null(Assert.Single(result.Certificate!.Bounds).RefinedBounds);
    }

    [SmtSolverFact]
    public void Harvest_UsesTheLocalBindingAtTheComparison()
    {
        var spec = AorgParser.Parse(Ledger.Replace("""
                  require w.amount > 0 && w.amount <= balance
                  balance = balance - w.amount
            """, """
                  x = w.amount
                  require x > 0 && x <= balance
                  balance = balance - x
                  x = w.memo_count
            """));
        var harvest = InductiveInvariantProver.HarvestDomainValues(spec, new DomainHarvestOptions { Solver = SmtSolverFactAttribute.Info });

        Assert.Contains(harvest.Values, v => v.Origin == "msg:Withdraw.amount" && Equals(v.Value, 100)
            && v.Source.Contains("`x <= balance`", StringComparison.Ordinal));
        Assert.DoesNotContain(harvest.Values, v => v.Origin == "msg:Withdraw.memo_count");
    }

    [SmtSolverFact]
    public void Harvest_FindsTheJointBoundaryAndSkipsDontCareFields()
    {
        var spec = AorgParser.Parse(Ledger);
        var harvest = InductiveInvariantProver.HarvestDomainValues(spec, new DomainHarvestOptions { Solver = SmtSolverFactAttribute.Info });

        Assert.True(harvest.SolverAvailable);
        // From the initial balance of 100, withdrawing exactly 100 puts `w.amount <= balance` on its boundary.
        Assert.Contains(harvest.Values, v => v.Origin == "msg:Withdraw.amount" && Equals(v.Value, 100)
            && v.Source.Contains("`w.amount <= balance`", StringComparison.Ordinal));
        Assert.DoesNotContain(harvest.Values, v => v.Origin == "msg:Withdraw.memo_count");
    }

    [SmtSolverFact]
    public async Task WalkthroughBlindSpot_PassesPlainVerifyAndFailsWithRefinement()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx"))) dir = dir.Parent;
        var path = Path.Combine(dir!.FullName, "examples", "VerificationWalkthrough", "08-domain-blind-spot.aorg");

        Assert.Equal(0, await AorgCliRunner.RunAsync(["verify", path], new StringWriter(), new StringWriter()));
        var output = new StringWriter();
        Assert.Equal(1, await AorgCliRunner.RunAsync(["verify", path, "--refine-domains"], output, new StringWriter()));
        Assert.Contains("refined domains change the verdict PASS -> VIOLATION (NeverOverdrawn)", output.ToString(), StringComparison.Ordinal);
    }

    [SmtSolverFact]
    public async Task Cli_RefineDomains_ReportsTheRefinement()
    {
        var path = Path.Combine(Path.GetTempPath(), $"refine-{Guid.NewGuid():N}.aorg");
        await File.WriteAllTextAsync(path, Ledger);
        try
        {
            var output = new StringWriter();
            var errors = new StringWriter();
            await AorgCliRunner.RunAsync(["verify", path, "--refine-domains"], output, errors);
            var text = output.ToString();
            Assert.Contains("[REFINE] harvested", text, StringComparison.Ordinal);
            Assert.Contains("[REFINE] Safety: added", text, StringComparison.Ordinal);
            Assert.Contains("(refined domains)", text, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }
}
