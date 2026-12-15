using AutoOrg.Core;
using AutoOrg.Verify.Induction;
using Xunit;

namespace AutoOrg.Tests;

public sealed class ExternalZ3TheoryAttribute : TheoryAttribute
{
    public ExternalZ3TheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_RUN_Z3") != "1")
            Skip = "External Z3 checks require AUTOORG_RUN_Z3=1 and an SMT solver (z3/cvc5 on PATH or Python z3-solver).";
    }
}

/// <summary>
/// Unbounded inductive proofs (`aorg prove`): per-key actor invariants, CTIs + solver-checked strengthening,
/// symbolic BMC for real bugs, reentrancy, and assume/guarantee message contracts.
/// </summary>
public sealed class InductiveProofTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate AutoOrg.slnx");
    }

    private static InductionReport Prove(string source, InductionOptions? options = null)
        => InductiveInvariantProver.Prove(AorgParser.Parse(source), options);

    private static InductionObligation Single(InductionReport r, string subject)
        => Assert.Single(r.Obligations, o => o.Subject == subject);

    // Payment gate parameterised by the auto-pay threshold. The invariant demands approval above $50.
    private static string PayDesk(int autoPayLimit) => $$"""
        org PayDesk version "1.0.0" {
          msg Pay(id: Id, amount: Int)
          msg ApprovalGranted(id: Id, role: Str, payload_hash: Hash)
          role Manager { sla: 4h on_timeout -> default_reject }
          actor Gate keyed_by(id: Id) {
            state { paid: Bool = false amount: Int = 0 pending: Int = 0 approvals: Set<Role> = {} }
            on p: Pay from Customer {
              require !paid
              if p.amount <= {{autoPayLimit}} {
                paid = true
                amount = p.amount
              } else {
                pending = p.amount
                request_approval {Manager} on_hash id
              }
            }
            on a: ApprovalGranted from Manager {
              require !paid && pending > 0
              approvals += a.role
              paid = true
              amount = pending
            }
          }
          verify V {
            world_emit Customer : Pay -> Gate
            invariant ApprovalAbove50: always forall g in Gate: (g.paid && g.amount > 50) implies (Manager in g.approvals)
          }
        }
        """;

    [ExternalZ3Fact]
    public void KeyedActorInvariant_IsProvenInductively_ForAllKeysAndPayloads()
    {
        var report = Prove(PayDesk(50));
        Assert.True(report.Passed, string.Join("\n", report.Obligations.Select(o => $"{o.Subject}: {o.Status} {o.Detail}")));
        var ob = Single(report, "Gate.ApprovalAbove50");
        Assert.Equal(InductionStatus.Proved, ob.Status);
        Assert.Null(ob.SuggestedLemmas);
    }

    [ExternalZ3Fact]
    public void SyntheticEscalationInvariant_IsReportedAsUnsupported()
    {
        var src = PayDesk(50).Replace("g.paid && g.amount > 50", "g.escalated && g.amount > 50");
        var ob = Single(Prove(src), "Gate.ApprovalAbove50");
        Assert.Equal(InductionStatus.Unsupported, ob.Status);
        Assert.Contains("bounded model checking", ob.Detail);
    }

    [ExternalZ3Fact]
    public void RealBug_IsFoundWithoutAnyBounds_AsAReachableTrace()
    {
        // Auto-pays up to $100 while the invariant requires approval above $50; the verify block has no `bounds`.
        var report = Prove(PayDesk(100));
        Assert.False(report.Passed);
        var ob = Single(report, "Gate.ApprovalAbove50");
        Assert.Equal(InductionStatus.Violated, ob.Status);
        var step = Assert.Single(ob.Trace!);
        var amount = decimal.Parse(step.Message.Single(b => b.Name == "p.amount").Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(amount, 50.000000001m, 100m);
        Assert.Contains(step.StateAfter, b => b.Name == "paid" && b.Value == "true");
    }

    private const string Machine = """
        org Phases version "1.0.0" {
          msg Go(id: Id)
          msg Fire(id: Id)
          msg Disarm(id: Id)
          actor Machine keyed_by(id: Id) {
            state { armed: Bool = false fired: Bool = false locked: Bool = false }
            on g: Go from Ext { require !armed  armed = true }
            on g: Fire from Ext { require armed && !fired  fired = true  locked = true }
            on g: Disarm from Ext { require !locked  armed = false }
          }
          verify V {
            invariant FiredOnlyWhenArmed: always forall m in Machine: m.fired implies m.armed
            __LEMMA__
          }
        }
        """;

    [ExternalZ3Fact]
    public void TrueButNonInductiveInvariant_YieldsCti_AndIsProvenAfterStrengthening()
    {
        var report = Prove(Machine.Replace("__LEMMA__", ""));
        var ob = Single(report, "Machine.FiredOnlyWhenArmed");
        Assert.Equal(InductionStatus.ProvedWithLemmas, ob.Status);

        // CTI: an invariant-satisfying pre-state (fired && armed && !locked) that Disarm breaks.
        Assert.NotNull(ob.Cti);
        Assert.Contains("Disarm", ob.Cti!.Handler);
        Assert.Contains(ob.Cti.PreState, b => b.Name == "locked" && b.Value == "false");
        Assert.Contains(ob.Cti.PostState, b => b.Name == "armed" && b.Value == "false");

        var lemma = Assert.Single(ob.SuggestedLemmas!);
        Assert.Equal("forall m in Machine: m.fired implies m.locked", lemma);

        // Adding the suggested lemma makes the invariant set inductive as stated.
        var strengthened = Prove(Machine.Replace("__LEMMA__", $"invariant Lemma: always {lemma}"), new InductionOptions { Strengthen = false });
        Assert.True(strengthened.Passed);
        Assert.All(strengthened.Obligations, o => Assert.Equal(InductionStatus.Proved, o.Status));

        // Without strengthening the same CTI is reported as not inductive (and not a reachable bug).
        var raw = Prove(Machine.Replace("__LEMMA__", ""), new InductionOptions { Strengthen = false });
        Assert.Equal(InductionStatus.NotInductive, Single(raw, "Machine.FiredOnlyWhenArmed").Status);
    }

    [ExternalZ3Fact]
    public void ExternalLemmaProposals_AreSolverChecked_NeverTrusted()
    {
        var proposals = new[] { "not valid ((", "!m.fired", "m.fired implies (m.locked && Typo == Typo)", "m.fired implies m.locked" };
        var report = Prove(Machine.Replace("__LEMMA__", ""), new InductionOptions
        {
            MaxCandidates = 0, // only the proposer's candidates
            CandidateProposer = req =>
            {
                Assert.Equal("Machine", req.Actor);
                Assert.Equal("m", req.QuantVar);
                Assert.NotNull(req.Cti);
                return proposals;
            }
        });
        var ob = Single(report, "Machine.FiredOnlyWhenArmed");
        Assert.Equal(InductionStatus.ProvedWithLemmas, ob.Status);
        Assert.Equal(["forall m in Machine: m.fired implies m.locked"], ob.SuggestedLemmas);
        Assert.Contains(report.Notes, n => n.Contains("not valid", StringComparison.Ordinal));
        Assert.Contains(report.Notes, n => n.Contains("AORG030") && n.Contains("Typo"));
    }

    private const string Reentrant = """
        org Reent version "1.0.0" {
          msg Ask(id: Id, amount: Int)
          extern fn quote(x: Int) -> Int ensures result >= 0
          __RE__ actor Q keyed_by(id: Id) {
            state { total: Int = 0 count: Int = 0 }
            on a: Ask from Ext {
              count = count + 1
              let q = extern quote(a.amount)
              total = total + 1
            }
          }
          verify V { invariant InSync: always forall x in Q: x.total == x.count }
        }
        """;

    [ExternalZ3Fact]
    public void ReentrantSuspension_IsRebasedSoundly_LostUpdateIsNotProven()
    {
        Assert.Equal(InductionStatus.Proved, Single(Prove(Reentrant.Replace("__RE__", "")), "Q.InSync").Status);

        var ob = Single(Prove(Reentrant.Replace("__RE__", "reentrant")), "Q.InSync");
        Assert.Equal(InductionStatus.NotInductive, ob.Status);
        Assert.Contains(ob.Cti!.Effects, b => b.Name.StartsWith("resumed-on", StringComparison.Ordinal));
    }

    private const string Shop = """
        org Shop version "1.0.0" {
          msg Req(id: Id, total: Int)
          msg Order(id: Id, total: Int)
          actor Intake keyed_by(id: Id) {
            state { sent: Bool = false }
            on r: Req from Customer {
              require !sent
              __REQ__
              sent = true
              emit Order(r.id, r.total) -> Billing
            }
          }
          actor Billing keyed_by(id: Id) {
            state { billed: Bool = false amount: Int = 0 }
            on o: Order from Intake {
              require !billed
              billed = true
              amount = o.total
            }
          }
          domain Front {
            actors: [Intake]
            exports: [Order]
            guarantee PositiveTotal: forall m in Order: __GUAR__
          }
          domain Back {
            actors: [Billing]
            imports: [Order]
            assume NeedPositive: forall m in Order: m.total > 0
          }
          verify V {
            invariant BilledPositive: always forall b in Billing: b.billed implies b.amount > 0
          }
        }
        """;

    [ExternalZ3Fact]
    public void AssumeGuarantee_ProducerGuaranteeIsProven_AndConstrainsConsumer()
    {
        var report = Prove(Shop.Replace("__REQ__", "require r.total > 0").Replace("__GUAR__", "m.total > 0"));
        Assert.True(report.Passed, string.Join("\n", report.Obligations.Select(o => $"{o.Subject}: {o.Status} {o.Detail}")));
        Assert.Equal(InductionStatus.Proved, Single(report, "Front.PositiveTotal").Status);
        Assert.Equal(InductionStatus.Proved, Single(report, "Back.NeedPositive").Status);
        Assert.Equal(InductionStatus.Proved, Single(report, "Billing.BilledPositive").Status);
    }

    [ExternalZ3Fact]
    public void AssumeGuarantee_GuaranteeViolationInProducer_IsReportedWithCti()
    {
        var report = Prove(Shop.Replace("__REQ__", "").Replace("__GUAR__", "m.total > 0"));
        Assert.False(report.Passed);
        var g = Single(report, "Front.PositiveTotal");
        Assert.Equal(InductionStatus.Violated, g.Status);
        Assert.Contains(g.Cti!.Effects, b => b.Name == "emit Order.total" && decimal.Parse(b.Value, System.Globalization.CultureInfo.InvariantCulture) <= 0);
        // Everything that relied on it is no longer reported as proven.
        Assert.Equal(InductionStatus.Undischarged, Single(report, "Back.NeedPositive").Status);
        Assert.Equal(InductionStatus.Undischarged, Single(report, "Billing.BilledPositive").Status);
    }

    [ExternalZ3Fact]
    public void AssumeGuarantee_ConsumerRelyingOnUndischargedAssumption_Fails()
    {
        // The producer only guarantees `>= 0`; the consumer's proof needs `> 0`.
        var report = Prove(Shop.Replace("__REQ__", "require r.total >= 0").Replace("__GUAR__", "m.total >= 0"));
        Assert.False(report.Passed);
        Assert.Equal(InductionStatus.Proved, Single(report, "Front.PositiveTotal").Status);
        var a = Single(report, "Back.NeedPositive");
        Assert.Equal(InductionStatus.Undischarged, a.Status);
        Assert.Contains("do not entail", a.Detail);
        var consumer = Single(report, "Billing.BilledPositive");
        Assert.Equal(InductionStatus.Undischarged, consumer.Status);
        Assert.Contains("Back.NeedPositive", consumer.Detail);
    }

    [ExternalZ3Fact]
    public void EnterpriseOrderFlowExample_ProvesItsPredicateContractsUnboundedly()
    {
        var spec = AorgParser.ParseFile(Path.Combine(RepoRoot(), "examples", "EnterpriseOrderFlow", "order-flow.aorg"));
        var report = InductiveInvariantProver.Prove(spec);
        Assert.True(report.Passed, string.Join("\n", report.Obligations.Select(o => $"{o.Subject}: {o.Status} {o.Detail}")));
        Assert.Contains(report.Obligations, o => o.Subject == "Intake.OrderValidated" && o.Status == InductionStatus.Proved);
        Assert.Contains(report.BoundedOnly, b => b.Contains("BoundedCorrelationCost", StringComparison.Ordinal));
    }

    // A producer domain whose single actor emits `Out` from an external `In`; `guarantee G` is checked at that emit.
    private static string Emitter(string outField, string decls, string body, string guarantee) => $$"""
        org T version "1.0.0" {
          msg In(id: Id, n: Int)
          msg Out(x: {{outField}})
          {{decls}}
          actor A keyed_by(id: Id) {
            state { done: Bool = false }
            on m: In from Ext {
              {{body}}
            }
          }
          domain D {
            actors: [A]
            exports: [Out]
            guarantee G: forall o in Out: {{guarantee}}
          }
        }
        """;

    // Regression cases for false proofs found in review: each guarantee is violated by the real runtime.
    [ExternalZ3Theory]
    [InlineData("Bool", "decision Partial(x: Int) -> Int by table(first) {\n when x > 0 => 1\n }",
        "let r = decide Partial(m.n)\n emit Out(!r) -> External", "!o.x")] // no row matches => null => !null == true
    [InlineData("Float", "", "emit Out((10000000000000000.0 + 1.0) - 10000000000000000.0) -> External", "o.x == 1")] // IEEE-754 rounding
    [InlineData("Bool", "judge J(t: Str) {\n questions { q: score [\"only\"] }\n }",
        "let j = judge J(m.id)\n emit Out(j.q != 0) -> External", "!o.x")] // score answers are {score, confidence} records
    [InlineData("Float", "decision D(x: Int) -> Float by table(first) {\n when true => tunable(2.0, 0.0..1.0)\n }",
        "let r = decide D(m.n)\n emit Out(r) -> External", "o.x <= 1")] // out-of-range default is used without overrides
    [InlineData("Int", "", "emit Out(m.n + 1) -> External", "o.x > m.n")] // `o.x > m.n`: m is not bound in the guarantee
    public void RuntimeBehaviours_TheModelCannotRuleOut_AreNeverReportedAsProved(string outField, string decls, string body, string guarantee)
    {
        var report = Prove(Emitter(outField, decls, body, guarantee));
        var g = Single(report, "D.G");
        Assert.False(g.Holds, $"{g.Status}: {g.Detail}");
        Assert.False(report.Passed);
    }

    [ExternalZ3Fact]
    public void Int32Overflow_AbortsTheTurn_SoGuaranteesHoldOnCommittedRuns()
    {
        // `checked` int addition throws on overflow and rolls the turn back; exact int arithmetic otherwise.
        var report = Prove(Emitter("Int", "", "require m.n > 0\n emit Out(m.n + 1) -> External", "o.x > 1"));
        Assert.Equal(InductionStatus.Proved, Single(report, "D.G").Status);
    }

    [ExternalZ3Fact]
    public void ScoreJudgeQuestion_ConfidenceAndScoreBranches_AreEncodedConsistently()
    {
        const string guarded = """
            org ScoreInductionGuarded version "1.0.0" {
              msg Sub(id: Id, txt: Str)
              msg Out(score: Float, conf: Float)
              judge SevJ(txt: Str) {
                model: decision_tier("fast")
                questions {
                  sev: score ["None", "Low", "Med", "High"]
                }
              }
              actor Gate keyed_by(id: Id) {
                state { ok: Bool = true }
                on s: Sub from Ext {
                  let j = judge SevJ(s.txt)
                  if j.sev.score >= 2 && j.sev.confidence >= 0.65 {
                    emit Out(j.sev.score, j.sev.confidence) -> External
                  }
                }
              }
              domain D {
                actors: [Gate]
                exports: [Out]
                guarantee HighConfidenceScore: forall o in Out: o.score >= 2 && o.conf >= 0.65
              }
            }
            """;
        var guardedReport = Prove(guarded);
        Assert.Equal(InductionStatus.Proved, Single(guardedReport, "D.HighConfidenceScore").Status);

        const string unguarded = """
            org ScoreInductionUnguarded version "1.0.0" {
              msg Sub(id: Id, txt: Str)
              msg Out(score: Float, conf: Float)
              judge SevJ(txt: Str) {
                model: decision_tier("fast")
                questions {
                  sev: score ["None", "Low", "Med", "High"]
                }
              }
              actor Gate keyed_by(id: Id) {
                state { ok: Bool = true }
                on s: Sub from Ext {
                  let j = judge SevJ(s.txt)
                  if j.sev.score >= 2 {
                    emit Out(j.sev.score, j.sev.confidence) -> External
                  }
                }
              }
              domain D {
                actors: [Gate]
                exports: [Out]
                guarantee HighConfidenceScore: forall o in Out: o.score >= 2 && o.conf >= 0.65
              }
            }
            """;
        var unguardedReport = Prove(unguarded);
        Assert.False(Single(unguardedReport, "D.HighConfidenceScore").Holds);
    }

    [ExternalZ3Fact]
    public void UndeclaredDomainMembers_NeverMakeExternalInputTrusted()
    {
        const string ghost = """
            org Ghost version "1.0.0" {
              msg Input(id: Id, n: Int)
              msg Out(n: Int)
              actor Sink keyed_by(id: Id) {
                state { done: Bool = false }
                on m: Input from Customer { emit Out(m.n) -> External }
              }
              domain Producer {
                actors: [Customer]
                exports: [Input]
                guarantee Positive: forall m in Input: m.n > 0
              }
              domain Consumer {
                actors: [Sink]
                imports: [Input]
                exports: [Out]
                assume NeedPositive: forall m in Input: m.n > 0
                guarantee Safe: forall m in Out: m.n > 0
              }
            }
            """;
        var report = Prove(ghost);
        Assert.False(report.Passed);
        Assert.False(Single(report, "Consumer.Safe").Holds);
    }

    [Fact]
    public void MissingSolver_IsReportedAsUnavailable_NeverAsPass()
    {
        var previous = Environment.GetEnvironmentVariable(SmtSolverLocator.EnvVar);
        try
        {
            Environment.SetEnvironmentVariable(SmtSolverLocator.EnvVar, "none");
            var report = Prove(PayDesk(50));
            Assert.False(report.SolverAvailable);
            Assert.False(report.Passed);
            Assert.Equal(InductionStatus.Unavailable, Assert.Single(report.Obligations).Status);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SmtSolverLocator.EnvVar, previous);
        }
    }

    [Fact]
    public void PredicateContracts_Parse_Hash_And_SurviveBundleRoundTrip()
    {
        var src = Shop.Replace("__REQ__", "").Replace("__GUAR__", "m.total > 0");
        var spec = AorgParser.Parse(src);
        var front = spec.Domains.Single(d => d.Name == "Front");
        var g = Assert.Single(front.ContractList);
        Assert.Equal((DomainContract.GuaranteeKind, "PositiveTotal", "m", "Order"), (g.Kind, g.Name, g.QuantifierVar, g.MsgType));
        Assert.Contains("PositiveTotal", front.Guarantees);
        Assert.DoesNotContain(StaticAnalyzer.Analyze(spec), d => d.Severity == "ERROR");

        var weaker = AorgParser.Parse(Shop.Replace("__REQ__", "").Replace("__GUAR__", "m.total >= 0"));
        Assert.NotEqual(OrgBundle.ComputeHashes(spec).LawSha256, OrgBundle.ComputeHashes(weaker).LawSha256);

        var bundle = OrgBundle.Build(spec, src, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var reloaded = OrgBundle.FromManifestJson(bundle.ToManifestJson(), ProofPolicy.DevBfs);
        Assert.Equal(AorgExprPrinter.Print(g.Predicate),
            AorgExprPrinter.Print(reloaded.Spec.Domains.Single(d => d.Name == "Front").ContractList.Single().Predicate));
        // Int literals must stay ints after a bundle round-trip (they used to come back as doubles).
        var lit = Assert.IsType<LiteralExpr>(((BinaryExpr)reloaded.Spec.Domains.Single(d => d.Name == "Front").ContractList.Single().Predicate).Right);
        Assert.IsType<int>(lit.Value);
    }

    [Fact]
    public void StaticAnalysis_Rejects_PredicateAssumptionWithoutPeerGuarantee()
    {
        var src = System.Text.RegularExpressions.Regex.Replace(Shop.Replace("__REQ__", ""), @"guarantee PositiveTotal:[^\r\n]*", "");
        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        Assert.Contains(diags, d => d.Code == "AORG023" && d.Message.Contains("NeedPositive", StringComparison.Ordinal));
    }
}
