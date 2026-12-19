using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>`aorg diff --impact`: baseline guarantees re-checked against a candidate, plus structural policy diffs.</summary>
public sealed class PolicyImpactTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate AutoOrg.slnx");
    }

    private static string Example(params string[] parts) => File.ReadAllText(Path.Combine([RepoRoot(), "examples", .. parts]));

    /// <summary>The $100 desk with every threshold (prompt, AutoPay row and both guarantees) raised to $500.</summary>
    private static string RaisedDesk(string desk) => desk
        .Replace("refund over $100", "refund over $500")
        .Replace("usd <= 100 => \"AutoPay\"", "usd <= 500 => \"AutoPay\"")
        .Replace("amount_usd > 100 implies", "amount_usd > 500 implies")
        .Replace("refund_usd > 100) implies", "refund_usd > 500) implies");

    private static PolicyImpactReport Analyze(string baseline, string candidate) =>
        PolicyImpactAnalyzer.Analyze(AorgParser.Parse(baseline), AorgParser.Parse(candidate));

    [Fact]
    public void RaisedThresholdThatStillProvesItsOwnClaims_IsAConfirmedChangeWithTrace()
    {
        var desk = Example("SimpleSupportDesk", "desk.aorg");
        var raised = RaisedDesk(desk);
        var candidate = AorgParser.Parse(raised);
        Assert.All(candidate.Verifications, v => Assert.True(OrgModelChecker.Verify(candidate, v).Passed));

        var report = Analyze(desk, raised);

        Assert.Equal("HOT_SWAP_SAFE", report.UpgradeClassification);
        Assert.Equal(ImpactVerdicts.BehaviorChanged, report.Verdict);
        var approval = Assert.Single(report.Guarantees, g => g.Name == "RefundRequiresApproval");
        Assert.Equal(ImpactStatus.Confirmed, approval.Status);
        Assert.Equal("changed", approval.Declaration);
        Assert.Contains("violates it in 4 steps", approval.Detail);
        Assert.EndsWith("The candidate declares a different guarantee.", approval.Detail);
        Assert.Contains("> 100", approval.BaselineText);
        var trace = Assert.IsType<ImpactTrace>(approval.Trace);
        Assert.Equal(4, trace.Steps.Count);
        Assert.Contains("refund_usd=101", trace.Steps[2].Action);
        Assert.All(trace.Steps, s => Assert.NotNull(s.Location));
        Assert.Equal(ImpactStatus.Confirmed, report.Guarantees.Single(g => g.Name == "HighRefundRequiresManager").Status);
        Assert.Equal(ImpactStatus.Bounded, report.Guarantees.Single(g => g.Name == "OneRefundPerTicket").Status);
        Assert.Contains(report.Findings, f => f.Category == "routing" && f.Title.Contains("RefundTier") && f.Detail.Contains("usd <= 500"));
    }

    [Fact]
    public void IdenticalSpecs_OnlyReportBoundedGuarantees()
    {
        var desk = Example("SimpleSupportDesk", "desk.aorg");
        var report = Analyze(desk, desk);
        Assert.Equal(ImpactVerdicts.NoChangeFound, report.Verdict);
        Assert.Empty(report.Findings);
        Assert.All(report.Guarantees, g => Assert.Equal(ImpactStatus.Bounded, g.Status));
    }

    [Fact]
    public void RemovedApprovalGateAndWithdrawnInvariant_AreConfirmedWithStructuralFindings()
    {
        var gate = Example("learning-curve", "02-human-gate.aorg").ReplaceLineEndings();
        var ungated = gate
            .Replace("""
                      NeedsFinanceLead => {
                        pending_usd = amount_usd
                        assign ApproveExpense(claim_id, pending_usd) -> FinanceLead
                          for PayoutApi.transfer(claim_id, pending_usd)
                      }
                """.ReplaceLineEndings(), "      NeedsFinanceLead => do pay(amount_usd)" + Environment.NewLine)
            .Replace("amount_usd > 50 implies approved_by", "amount_usd > 5000 implies approved_by")
            .Replace("""
                  for ExpenseGateActor {
                    invariant Over50RequiresFinanceLead:
                      (paid && paid_usd > 50) implies (FinanceLead in approvals)
                  }
                """.ReplaceLineEndings(), "");
        Assert.NotEqual(gate, ungated);

        var report = Analyze(gate, ungated);

        Assert.Equal(ImpactVerdicts.BehaviorChanged, report.Verdict);
        var withdrawn = report.Guarantees.Single(g => g.Name == "Over50RequiresFinanceLead");
        Assert.Equal(("withdrawn", ImpactStatus.Confirmed), (withdrawn.Declaration, withdrawn.Status));
        Assert.EndsWith("The candidate no longer declares it.", withdrawn.Detail);
        Assert.Equal(ImpactStatus.Confirmed, report.Guarantees.Single(g => g.Name == "ExactApproval").Status);
        Assert.Contains(report.Findings, f => f.Category == "approval-gate" && f.Detail.Contains("assign ApproveExpense"));
    }

    [Fact]
    public void WithdrawnGuaranteeThatStillHolds_IsPotentialNotBlessed()
    {
        var gate = Example("learning-curve", "02-human-gate.aorg").ReplaceLineEndings();
        var withdrawn = gate.Replace("""
              for ExpenseGateActor {
                invariant Over50RequiresFinanceLead:
                  (paid && paid_usd > 50) implies (FinanceLead in approvals)
              }
            """.ReplaceLineEndings(), "");
        Assert.NotEqual(gate, withdrawn);

        var report = Analyze(gate, withdrawn);

        var claim = report.Guarantees.Single(g => g.Name == "Over50RequiresFinanceLead");
        Assert.Equal(("withdrawn", "held", ImpactStatus.Potential), (claim.Declaration, claim.CandidateResult, claim.Status));
        Assert.Equal(ImpactVerdicts.ReviewRequired, report.Verdict);
    }

    [Fact]
    public void GuaranteeThatNoLongerBinds_IsUnsupported()
    {
        var gate = Example("learning-curve", "02-human-gate.aorg").ReplaceLineEndings();
        var renamed = gate.Replace("paid_usd", "paid_amount");

        var report = Analyze(gate, renamed);

        var claim = report.Guarantees.Single(g => g.Name == "Over50RequiresFinanceLead");
        Assert.Equal(ImpactStatus.Unsupported, claim.Status);
        Assert.Contains("no longer binds", claim.Detail);
        Assert.Equal(ImpactStatus.Bounded, report.Guarantees.Single(g => g.Name == "ExactApproval").Status);
        Assert.Equal(ImpactVerdicts.ReviewRequired, report.Verdict);
    }

    [Fact]
    public void ComparisonBudget_IsACapEvenWhenTheSpecRequestsMore()
    {
        var source = Example("learning-curve", "01-hello-actor.aorg").Replace("bounds {", "bounds { max_states: 1000");
        var spec = AorgParser.Parse(source);
        var report = PolicyImpactAnalyzer.Analyze(spec, spec, new PolicyImpactOptions { MaxStates = 2 });

        Assert.Equal(ImpactVerdicts.ReviewRequired, report.Verdict);
        Assert.Equal("inconclusive", Assert.Single(report.Guarantees).CandidateResult);
    }

    [Fact]
    public void CandidateBoundaryThatExposesAnExistingFailure_IsNotANewViolation()
    {
        var baseline = Example("VerificationWalkthrough", "08-domain-blind-spot.aorg");
        var candidate = baseline.Replace("w.amount >= 20", "(w.amount == 30 || w.amount >= 20)");
        var claim = Assert.Single(Analyze(baseline, candidate).Guarantees);

        Assert.Equal("violated", claim.CandidateResult);
        Assert.Equal("violated", claim.BaselineResult);
        Assert.Equal(ImpactStatus.Unsupported, claim.Status);
    }

    [Fact]
    public void WidenedPermissionsAndNarrowedScope_ArePotentialFindings()
    {
        const string Baseline = """
            org Perms version "1.0"
            msg Job(id: Id, n: Int)
            irreversible tool Bank { pay(id: Id, n: Int) -> Str }
            readonly tool Search { find(q: Str) -> Str }
            memory Notes: kv Internal
            group NotesRead { Notes: read }
            actor Gate[id: Id] {
              state { done = false }
              on j: Job from Client {
                require !done
                done = true
              }
            }
            agent Worker {
              model "m" turns 2
              memory NotesRead
              tools Search
              receives Job
              emits Job -> Gate
            }
            policy Controls { deny agent(*) -> tool(Bank) }
            verify V {
              bounds { Id: {"A"} n: {1, 2, 3} max_mailboxes: 3 max_agent_steps: 1 }
              input Client: Job -> Gate
              for Gate { invariant Sane: done implies done }
            }
            assurance Production { require no_vacuity }
            """;
        var candidate = Baseline
            .Replace("group NotesRead { Notes: read }", "group NotesRead { Notes: read | append }")
            .Replace("tools Search", "tools Search, Bank")
            .Replace("find(q: Str) -> Str", "find(q: Str) -> Str\n  inspect(id: Id) -> Str")
            .Replace("policy Controls { deny agent(*) -> tool(Bank) }", "")
            .Replace("on j: Job from Client {", "on j: Job from Client | Worker {")
            .Replace("assurance Production { require no_vacuity }", "")
            .Replace("max_mailboxes: 3", "max_mailboxes: 3 max_world_inputs_per_key: 1")
            .Replace("n: {1, 2, 3}", "n: {1}");

        var report = Analyze(Baseline, candidate);

        string[] expected =
        [
            "Agent `Worker` gained tool `Bank`",
            "Agent `Worker` gained `Search` operations",
            "Assurance `Production` weakened",
            "Memory group `NotesRead` grants more on `Notes`",
            "Policy `Controls` rule removed",
            "`Gate` accepts `Job` from Worker",
            "`V` domain `n` narrowed",
            "`V` bound `MaxWorldInputsPerKey` reduced",
        ];
        foreach (var title in expected)
            Assert.Contains(report.Findings, f => f.Title == title && f.Status == ImpactStatus.Potential);
    }

    [Fact]
    public void Markdown_NeutralisesUntrustedSpecText()
    {
        Assert.Equal("``a`b``", DiffImpactCommand.Code("a`b"));
        Assert.Equal("`` `x` ``", DiffImpactCommand.Code("`x`"));
        Assert.Equal("`line one line two`", DiffImpactCommand.Code("line one\nline two"));
        var text = DiffImpactCommand.Text("<img src=x> [link](http://e) @team **b**\n# h");
        Assert.DoesNotContain("<img", text);
        Assert.DoesNotContain("](", text);
        Assert.DoesNotContain("@team", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", text);
        Assert.Equal("Agent `Wor<k>er` gained", DiffImpactCommand.Rich("Agent `Wor<k>er` gained"));
        Assert.Equal("a \\` b &lt;", DiffImpactCommand.Rich("a ` b <"));
    }

    [Fact]
    public async Task Cli_HistoricalImpact_SeparatesReplayedRequestsFromProofAndDoesNotPublishIdentifiersToMarkdown()
    {
        var dir = Directory.CreateTempSubdirectory("aorg-impact-trace-");
        try
        {
            var baseline = Example("learning-curve", "02-human-gate.aorg");
            var oldPath = Path.Combine(dir.FullName, "old.aorg");
            var newPath = Path.Combine(dir.FullName, "new.aorg");
            var trace = Path.Combine(dir.FullName, "flight.jsonl");
            var bindings = Path.Combine(dir.FullName, "aorg.toml");
            var md = Path.Combine(dir.FullName, "result.md");
            await File.WriteAllTextAsync(oldPath, baseline);
            await File.WriteAllTextAsync(newPath, baseline.Replace("amount_usd <= 50 => Auto", "amount_usd <= 30 => Auto"));
            await File.WriteAllTextAsync(trace, """
                {"envelopeId":"e1","correlationId":"internal-A","sender":"Employee","target":"ExpenseGateActor","msgType":"ExpenseClaim","payload":{"claim_id":"A","amount_usd":20}}
                {"envelopeId":"e2","correlationId":"internal-B","sender":"Employee","target":"ExpenseGateActor","msgType":"ExpenseClaim","payload":{"claim_id":"B","amount_usd":40}}
                """);
            await File.WriteAllTextAsync(bindings, "[tools.PayoutApi]\ncost_usd_per_call = 0.25\n");
            var output = new StringWriter();
            var error = new StringWriter();
            string[] args = ["diff", oldPath, newPath, "--impact", "--trace", trace, "--bindings", bindings, "--markdown", md, "--json"];
            Assert.True(await AorgCliRunner.RunAsync(args, output, error) == 0, error.ToString());
            var json = System.Text.Json.Nodes.JsonNode.Parse(output.ToString())!;
            Assert.Equal(ImpactVerdicts.ReviewRequired, (string?)json["verdict"]);
            Assert.Equal(1, (int)json["replay"]!["population"]!["changed"]!);
            Assert.False((bool)json["replay"]!["proof"]!["established"]!);
            var summary = await File.ReadAllTextAsync(md);
            Assert.Contains("1/2 changed", summary);
            Assert.Contains("Approval requests 0 -> 1", summary);
            Assert.Contains("USD 0.5 -> 0.25", summary);
            Assert.DoesNotContain("internal-B", summary);

            await File.AppendAllTextAsync(trace, "\nnot a replay record");
            Assert.NotEqual(0, await AorgCliRunner.RunAsync(args, new StringWriter(), error));
            Assert.Contains("Malformed replay record", error.ToString());
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Cli_KeepsLegacyOutputAndAddsImpactOnRequest()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aorg-impact-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var desk = Example("SimpleSupportDesk", "desk.aorg");
            var oldPath = Path.Combine(dir, "old.aorg");
            var newPath = Path.Combine(dir, "new.aorg");
            var md = Path.Combine(dir, "impact.md");
            await File.WriteAllTextAsync(oldPath, desk);
            await File.WriteAllTextAsync(newPath, RaisedDesk(desk));

            var legacyOut = new StringWriter();
            Assert.Equal(0, await AorgCliRunner.RunAsync(["diff", oldPath, newPath, "--no-color"], legacyOut, new StringWriter()));
            var legacyLines = legacyOut.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(3, legacyLines.Length);
            Assert.StartsWith("Status: HOT_SWAP_SAFE", legacyLines[2]);

            var impactOut = new StringWriter();
            int rc = await AorgCliRunner.RunAsync(
                ["diff", oldPath, newPath, "--impact", "--no-color", "--fail-on", "confirmed", "--markdown", md, "--new-label", "desk.aorg"],
                impactOut, new StringWriter());
            Assert.Equal(1, rc);
            Assert.Contains("Status: HOT_SWAP_SAFE", impactOut.ToString());
            Assert.Contains("Behavioral impact: BEHAVIOR_CHANGED", impactOut.ToString());
            Assert.Contains("CONFIRMED SupportGuarantees.RefundRequiresApproval", impactOut.ToString());
            Assert.Contains("(desk.aorg:107)", impactOut.ToString());
            Assert.Contains("#### Confirmed behavior changes", await File.ReadAllTextAsync(md));

            var jsonOut = new StringWriter();
            Assert.Equal(0, await AorgCliRunner.RunAsync(["diff", oldPath, newPath, "--impact", "--json"], jsonOut, new StringWriter()));
            var json = System.Text.Json.Nodes.JsonNode.Parse(jsonOut.ToString())!;
            Assert.Equal(ImpactVerdicts.BehaviorChanged, (string?)json["verdict"]);
            Assert.Equal("HOT_SWAP_SAFE", (string?)json["upgradeClassification"]);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
