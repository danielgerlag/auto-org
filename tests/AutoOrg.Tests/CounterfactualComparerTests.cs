using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using System.Net.Http.Json;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

public sealed class CounterfactualComparerTests
{
    private const string RefundSpec = """
        org RefundFlow version "0.1.0"

        msg CancelOrder(order_id: Id, captured_usd: Int, days_used: Int)
        msg OrderContext(order_id: Id, captured_usd: Int, days_used: Int)
        msg EligibilityReady(order_id: Id, eligible: Bool)
        msg RefundPaid(order_id: Id, amount_usd: Int)

        extern calc_prorated_refund(captured_usd: Int, days_used: Int) -> Int
          ensures result >= 0 && result <= captured_usd

        irreversible tool RefundApi {
          refund_card(order_id: Id, amount_usd: Int) -> Str
        }

        actor IntakeActor[order_id: Id] {
          on c: CancelOrder from Customer {
            emit OrderContext(order_id, c.captured_usd, c.days_used) -> SettlementActor, EligibilityActor
          }
        }

        actor EligibilityActor[order_id: Id] {
          on ctx: OrderContext from IntakeActor {
            emit EligibilityReady(order_id, ctx.days_used <= 30) -> SettlementActor
          }
        }

        actor SettlementActor[order_id: Id] {
          state {
            initialized = false
            settled = false
            captured_usd = 0
            days_used = 0
          }

          on ctx: OrderContext from IntakeActor {
            require !initialized
            initialized = true
            captured_usd = ctx.captured_usd
            days_used = ctx.days_used
          }

          on el: EligibilityReady from EligibilityActor {
            stash_until initialized
            require !settled
            settled = true
            if el.eligible {
              let amt = extern calc_prorated_refund(captured_usd, days_used)
              call RefundApi.refund_card(order_id, amt)
              emit RefundPaid(order_id, amt) -> External
            }
          }
        }
        """;

    // Recorded as the runtime writes it: EligibilityReady races ahead, is stashed, and is redelivered after OrderContext.
    private const string RefundTrace = """
        {"envelopeId":"e1","correlationId":"O1","sender":"Customer","target":"IntakeActor","msgType":"CancelOrder","payload":{"order_id":"O1","captured_usd":100,"days_used":10},"effectResults":[]}
        {"envelopeId":"e2","correlationId":"O1","sender":"IntakeActor","target":"EligibilityActor","msgType":"OrderContext","payload":{"order_id":"O1","captured_usd":100,"days_used":10},"effectResults":[]}
        {"envelopeId":"e3","correlationId":"O1","sender":"EligibilityActor","target":"SettlementActor","msgType":"EligibilityReady","payload":{"order_id":"O1","eligible":true},"effectResults":[]}
        {"envelopeId":"e4","correlationId":"O1","sender":"IntakeActor","target":"SettlementActor","msgType":"OrderContext","payload":{"order_id":"O1","captured_usd":100,"days_used":10},"effectResults":[]}
        {"envelopeId":"e3","correlationId":"O1","sender":"EligibilityActor","target":"SettlementActor","msgType":"EligibilityReady","payload":{"order_id":"O1","eligible":true},"effectResults":[65]}
        not json
        """;

    private static CounterfactualReport CompareRefund(string candidateSource, string? trace = null)
    {
        var baseline = AorgParser.Parse(RefundSpec);
        var candidate = CounterfactualComparer.ParseCandidateSource(candidateSource);
        var parsed = CounterfactualComparer.ParseTrace(trace ?? RefundTrace);
        return CounterfactualComparer.Compare(baseline, candidate, parsed.Records, new CounterfactualOptions { FocusCorrelationId = "O1" });
    }

    [Fact]
    public void Identical_law_reproduces_recording_with_stash_and_redelivery()
    {
        var parsed = CounterfactualComparer.ParseTrace(RefundTrace);
        Assert.Equal(5, parsed.Records.Count);
        Assert.Equal(1, parsed.MalformedLines);

        var report = CompareRefund(RefundSpec);
        Assert.Empty(report.Population.Differences);
        var diff = report.Focus!.Diff!;
        Assert.Equal(CounterfactualStatuses.Replayed, diff.Status);
        Assert.False(diff.OutcomeChanged || diff.IntentChanged);
        Assert.Equal("RefundPaid", diff.Baseline.Outcome);
        Assert.Equal(1, report.Population.Unchanged);
        Assert.Equal(0, report.Trace.BaselineUnreproducedDeliveries);
        Assert.Equal(0, report.Trace.BaselineUnrecordedEmits);
        Assert.Equal(["committed", "committed", "stashed", "committed", "committed"], report.Focus.Steps.Select(s => s.Baseline.Outcome));
        Assert.Equal("identical_law", report.Proof.Kind);
        Assert.False(report.Proof.Established);
    }

    [Fact]
    public void Changed_rule_suppresses_recorded_downstream_turns_and_changes_intent()
    {
        var report = CompareRefund(RefundSpec.Replace("ctx.days_used <= 30", "ctx.days_used <= 5"));

        var diff = report.Focus!.Diff!;
        Assert.Equal(CounterfactualStatuses.Replayed, diff.Status);
        Assert.True(diff.OutcomeChanged);
        Assert.True(diff.IntentChanged);
        Assert.Equal("RefundPaid", diff.Baseline.Outcome);
        Assert.DoesNotContain(diff.Candidate.Intents, i => i.Contains("RefundApi"));
        Assert.Equal(1, report.Population.Changed);

        var steps = report.Focus.Steps;
        Assert.Contains(steps, s => s.RecordIndex == 2 && s.Candidate.Outcome == "suppressed");
        Assert.Contains(steps, s => s.Origin == "candidate_only" && s.Candidate.Outcome == "stashed");
        Assert.Contains(steps, s => s.Origin == "candidate_only" && s.Candidate.Outcome == "committed");
        Assert.Contains(steps, s => s.RecordIndex == 4 && s.Candidate.Outcome == "suppressed");

        var irreversible = Assert.Single(report.Costs.Lines, l => l.Category == "irreversible_tool");
        Assert.Equal(1, irreversible.BaselineCount);
        Assert.Equal(0, irreversible.CandidateCount);
        Assert.Equal("none", report.Proof.Kind);
    }

    [Fact]
    public void Changed_effect_request_is_reported_uncertain_instead_of_reusing_the_recorded_result()
    {
        var report = CompareRefund(RefundSpec.Replace("calc_prorated_refund(captured_usd, days_used)", "calc_prorated_refund(captured_usd, days_used + 1)"));

        var diff = report.Focus!.Diff!;
        Assert.Equal(CounterfactualStatuses.Uncertain, diff.Status);
        Assert.Contains(diff.Reasons, r => r.Contains("different arguments", StringComparison.Ordinal));
        Assert.Contains(report.Focus.Steps, s => s.Candidate.Outcome == "unknown");
        Assert.Equal(1, report.Population.Uncertain);
        Assert.Equal(1, report.Population.AffectedUpperBound);
    }

    [Fact]
    public void Candidate_that_rejects_recorded_traffic_is_incompatible()
    {
        var report = CompareRefund(RefundSpec.Replace("from Customer", "from Admin"));

        Assert.Equal(CounterfactualStatuses.Incompatible, report.Focus!.Diff!.Status);
        Assert.Equal("rejected", report.Focus.Steps[0].Candidate.Outcome);
        Assert.NotEmpty(report.Compatibility.Incompatibilities);
    }

    [Fact]
    public void Missing_recorded_effect_results_mark_the_trace_incomplete()
    {
        var trace = RefundTrace.Replace("\"effectResults\":[65]", "\"effectResults\":[]");
        var report = CompareRefund(RefundSpec, trace);

        Assert.Equal(CounterfactualStatuses.IncompleteTrace, report.Focus!.Diff!.Status);
        Assert.Equal(1, report.Trace.BaselineMissingEffects);
    }

    [Fact]
    public void A_missing_delivery_is_not_evidence_of_a_behavior_change()
    {
        var report = CompareRefund(RefundSpec, RefundTrace.Split('\n')[0]);
        Assert.Equal(CounterfactualStatuses.IncompleteTrace, report.Focus!.Diff!.Status);
        Assert.Equal(1, report.Population.AffectedUpperBound);
        Assert.Equal(0, report.Population.Changed + report.Population.Unchanged);
    }

    [Theory]
    [InlineData("Attempts instruction override", "Contains duplicate tickets")]
    [InlineData("draft a helpful customer reply", "draft a formal customer reply")]
    public void Changing_a_judge_or_agent_invalidates_its_recorded_output(string before, string after)
    {
        var path = Path.Combine(Path.GetDirectoryName(FraudSpecPath())!, "..", "SimpleSupportDesk", "desk.aorg");
        var source = File.ReadAllText(path);
        var trace = CounterfactualComparer.ParseTrace("""
            {"envelopeId":"e1","correlationId":"t","sender":"Customer","target":"RefundGateActor","msgType":"CustomerTicket","payload":{"ticket_id":"t","body":"help"},"effectResults":[{"status":"Ok","prompt_injection":0.25}]}
            {"envelopeId":"e2","correlationId":"t","sender":"SupportAgent","target":"RefundGateActor","msgType":"DraftResolution","payload":{"ticket_id":"t","reply":"okay","refund_usd":40}}
            """);
        var baseline = AorgParser.Parse(source);
        var unchanged = CounterfactualComparer.Compare(baseline, AorgParser.Parse(source), trace.Records);
        Assert.Equal(1, unchanged.Population.Unchanged);
        var report = CounterfactualComparer.Compare(baseline, AorgParser.Parse(source.Replace(before, after)), trace.Records);
        Assert.Equal(1, report.Population.Uncertain);
        Assert.Equal(0, report.Costs.Lines.Single(l => l.Category == "irreversible_tool").CandidateCount);
    }

    [Fact]
    public void Changed_approval_prompts_do_not_inherit_a_human_response()
    {
        var source = File.ReadAllText(FraudSpecPath());
        var baseline = AorgParser.Parse(source);
        var candidate = AorgParser.Parse(source.Replace("Approve flagged card charge", "Approve an exception"));
        var trace = CounterfactualComparer.ParseTrace(ReviewedCharge + "\n" + """
            {"envelopeId":"e3","correlationId":"later","sender":"PaymentGateway","target":"FraudGateActor","msgType":"TransactionSubmitted","payload":{"tx_id":"t","amount_usd":20,"risk_score":0.1}}
            {"envelopeId":"e4","correlationId":"independent","sender":"PaymentGateway","target":"FraudGateActor","msgType":"TransactionSubmitted","payload":{"tx_id":"other","amount_usd":20,"risk_score":0.1}}
            """);
        var report = CounterfactualComparer.Compare(baseline, candidate, trace.Records, new() { FocusCorrelationId = "c" });
        var diff = report.Focus!.Diff!;
        Assert.Equal(CounterfactualStatuses.Uncertain, diff.Status);
        Assert.Contains("RiskLeadApproved", diff.Baseline.Outcome);
        Assert.DoesNotContain(diff.Candidate.Intents, i => i.Contains("settle_charge"));
        Assert.Contains(report.Population.Differences, d => d.CorrelationId == "later" && d.Status == CounterfactualStatuses.Uncertain);
        Assert.Equal(1, report.Population.Unchanged);
    }

    private const string ReviewedCharge = """
        {"envelopeId":"e1","correlationId":"c","sender":"PaymentGateway","target":"FraudGateActor","msgType":"TransactionSubmitted","payload":{"tx_id":"t","amount_usd":7000,"risk_score":0.9}}
        {"envelopeId":"e2","correlationId":"c","sender":"RiskLead","target":"FraudGateActor","msgType":"ReviewFraudCharge","payload":{"tx_id":"t","hash":"t","approved":true,"role":"RiskLead","principal":"operator"}}
        """;

    [Fact]
    public void Redesign_preserves_the_frozen_learn_verdict_instead_of_scoring_the_final_payment()
    {
        var spec = AorgParser.ParseFile(FraudSpecPath());
        var records = CounterfactualComparer.ParseTrace(ReviewedCharge).Records;
        FrozenEvalLabel[] labels = [new("c", "HumanReview")];
        var learned = LearnLoopEngine.Optimize(spec, records, labels, learnDecl: spec.LearnLoops.Single());
        var inherited = CounterfactualComparer.ReplayStructural(spec, spec, records, labels, null);
        Assert.Equal("HumanReview", inherited.Outcomes["c"]);
        Assert.Equal(learned.BaselineScore, inherited.Score);

        var standalone = spec with { LearnDecls = null };
        var explicitLabels = CounterfactualComparer.ReplayStructural(standalone, standalone, records, [new("c", "RiskLeadApproved")], null);
        Assert.Equal(1, explicitLabels.Matches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Opaque_replies_depend_on_delegated_decisions_and_their_tunables(bool stateless)
    {
        const string source = """
            org Desk
            msg Ask(id: Id, score: Float)
            msg Answer(id: Id, flagged: Bool)
            msg Inspect(id: Id)
            role Lead
            decision Govern(score: Float) -> Set<Role> protocol(daci) { approvers: Roles(score) }
            decision Roles(score: Float) -> Set<Role> collect { score >= tunable(0.5, 0.1..0.9) => {Lead} }
            decision Other(score: Float) -> Bool first { else => score >= tunable(0.5, 0.1..0.9) }
            actor DeskActor[id: Id] {
              state { flagged = false }
              on q: Ask from Client { emit Ask(id, q.score) -> Worker }
              on a: Answer from Worker { flagged = a.flagged }
              on Inspect from Client { emit Answer(id, flagged) -> External }
            }
            """;
        var law = source + "\n" + (stateless ? """
            stateless actor Worker {
              on q: Ask from DeskActor {
                if q.score > 0 {
                  let roles = Govern(q.score)
                  emit Answer(q.id, Lead in roles) -> DeskActor
                }
              }
            }
            """ : """
            agent Worker {
              model "m" turns 2
              receives Ask
              decisions Govern
              emits Answer -> DeskActor
              escalates Lead
            }
            """);
        var baseline = AorgParser.Parse(law);
        // Only actors' turns are recorded, not agents'.
        var workerTurn = stateless
            ? """{"envelopeId":"w","correlationId":"first","sender":"DeskActor","target":"Worker","msgType":"Ask","payload":{"id":"k","score":0.6}}"""
            : "";
        var records = CounterfactualComparer.ParseTrace($$$"""
            {"envelopeId":"a","correlationId":"first","sender":"Client","target":"DeskActor","msgType":"Ask","payload":{"id":"k","score":0.6}}
            {{{workerTurn}}}
            {"envelopeId":"b","correlationId":"first","sender":"Worker","target":"DeskActor","msgType":"Answer","payload":{"id":"k","flagged":true}}
            {"envelopeId":"c","correlationId":"later","sender":"Client","target":"DeskActor","msgType":"Inspect","payload":{"id":"k"}}
            """).Records;
        CounterfactualReport Run(string candidate, string tunable) =>
            CounterfactualComparer.Compare(baseline, AorgParser.Parse(candidate), records, new()
            {
                FocusCorrelationId = "first",
                CandidateTunables = new Dictionary<string, double> { [tunable] = 0.8 }
            });

        Assert.Equal(2, Run(law, "Other#0").Population.Unchanged);
        foreach (var report in new[] { Run(law.Replace("score >= tunable(0.5, 0.1..0.9) =>", "score < tunable(0.5, 0.1..0.9) =>"), "Other#0"),
                                         Run(law, "Roles#0") })
        {
            Assert.Equal("unknown", report.Focus!.Steps[^1].Candidate.Outcome);
            Assert.Equal(2, report.Population.Uncertain);
            Assert.Equal(0, report.Population.Changed + report.Population.Unchanged);
        }
    }

    [Theory]
    [InlineData("", "", "replayed", 1)]
    [InlineData("emit Ask(q.id) -> Second", "emit Ask(q.id) -> Second, Second", "uncertain", 0)]
    [InlineData("stateless actor Second {", "actor Second[id: Id] {", "uncertain", 0)]
    public void Recorded_stateless_turns_are_inputs_to_their_replies(string before, string after, string status, int counted)
    {
        const string source = """
            org Relays
            msg Ask(id: Id)
            msg Count(id: Id)
            stateless actor First { on q: Ask from Client { emit Ask(q.id) -> Second } }
            stateless actor Second { on q: Ask from First { emit Count(q.id) -> Total } }
            actor Total[id: Id] {
              state { n = 0 }
              on c: Count from Second { n = n + 1 emit Count(id) -> External }
            }
            """;
        var records = CounterfactualComparer.ParseTrace("""
            {"envelopeId":"a","correlationId":"x","sender":"Client","target":"First","msgType":"Ask","payload":{"id":"k"}}
            {"envelopeId":"b","correlationId":"x","sender":"First","target":"Second","msgType":"Ask","payload":{"id":"k"}}
            {"envelopeId":"b","correlationId":"x","sender":"First","target":"Second","msgType":"Ask","payload":{"id":"k"}}
            {"envelopeId":"c","correlationId":"x","sender":"Second","target":"Total","msgType":"Count","payload":{"id":"k"}}
            """).Records;
        var candidate = before == "" ? source : source.Replace(before, after);
        var report = CounterfactualComparer.Compare(AorgParser.Parse(source), AorgParser.Parse(candidate), records, new() { FocusCorrelationId = "x" });

        Assert.Equal(status, report.Focus!.Diff!.Status);
        Assert.Equal(counted, report.Focus.Diff.Candidate.Intents.Count);
        Assert.Equal(0, report.Trace.BaselineUnreproducedDeliveries);
    }

    [Theory]
    [InlineData("Owner", "Approve", "Go?", "replayed")]
    [InlineData("Owner", "Approve", "Stop?", "uncertain")]
    [InlineData("__role_task_timeout__", "__role_task_timeout__:Approve", "Go?", "replayed")]
    [InlineData("__role_task_timeout__", "__role_task_timeout__:Approve", "Stop?", "uncertain")]
    public void A_stateless_actors_self_sends_and_approvals_depend_on_their_cause(string sender, string msgType, string prompt, string status)
    {
        const string source = """
            org Gate
            msg Ask(id: Id)
            msg Again(id: Id)
            msg Count(id: Id)
            role Owner sla 1h timeout expire
            task Approve() { prompt "Go?" response { approved: Bool } authorizes when approved }
            stateless actor Relay {
              on q: Ask from Client { emit Again(q.id) -> Relay }
              on q: Again from Relay { assign Approve() -> {Owner} on_hash q.id }
              on a: Approve from Owner { emit Count("k") -> Total }
              on timeout Approve { emit Count("k") -> Total }
            }
            actor Total[id: Id] {
              state { n = 0 }
              on c: Count from Relay { n = n + 1 emit Count(id) -> External }
            }
            """;
        Assert.Equal("__role_task_timeout__", OrgStepKernel.RoleTaskTimeoutSender);
        var records = CounterfactualComparer.ParseTrace($$$"""
            {"envelopeId":"a","correlationId":"x","sender":"Client","target":"Relay","msgType":"Ask","payload":{"id":"k"}}
            {"envelopeId":"b","correlationId":"x","sender":"Relay","target":"Relay","msgType":"Again","payload":{"id":"k"}}
            {"envelopeId":"c","correlationId":"x","sender":"{{{sender}}}","target":"Relay","msgType":"{{{msgType}}}","payload":{"approved":true,"hash":"k","role":"Owner"}}
            {"envelopeId":"d","correlationId":"x","sender":"Relay","target":"Total","msgType":"Count","payload":{"id":"k"}}
            """).Records;
        var report = CounterfactualComparer.Compare(AorgParser.Parse(source), AorgParser.Parse(source.Replace("Go?", prompt)), records, new() { FocusCorrelationId = "x" });

        Assert.Equal(status, report.Focus!.Diff!.Status);
        Assert.Equal(status == "replayed" ? 1 : 0, report.Focus.Diff.Candidate.Intents.Count);
    }

    [Theory]
    [InlineData("Is it urgent?", "Is it urgent?", "replayed")]
    [InlineData("Is it urgent?", "Is it harmless?", "uncertain")]
    [InlineData("ensures result >= 0", "ensures result >= 5", "uncertain")]
    [InlineData("peek(id: Id) -> Str", "peek(id: Id) -> Int", "uncertain")]
    [InlineData("invariant Fine: true", "invariant Fine: false", "uncertain")]
    [InlineData("msg Count(id: Id, by: Id)", "msg Count(by: Id, id: Id)", "uncertain")]
    [InlineData("msg Ask(id: Id, score: Float)", "msg Ask(id: Id, score: Int)", "uncertain")]
    [InlineData("msg Pass(id: Id, score: Float)", "msg Pass(id: Id, score: Int)", "uncertain")]
    public void A_stateless_reply_depends_on_the_declarations_its_actor_uses(string before, string after, string status)
    {
        const string source = """
            org Triage
            msg Ask(id: Id, score: Float)
            msg Start(id: Id, score: Float)
            msg Pass(id: Id, score: Float)
            msg Count(id: Id, by: Id)
            judge Urgent(body: Str) {
              model: decision_tier("m")
              questions { prob: noul("Is it urgent?") }
            }
            extern rate(id: Id) -> Int ensures result >= 0
            readonly tool Lookup { peek(id: Id) -> Str }
            stateless actor Front {
              on q: Ask from Client { let seen = judge Urgent(q.id) let rated = extern rate(q.id) let hit = call Lookup.peek(q.id) emit Count(q.id, "front") -> Total }
              on p: Pass from Source { emit Count(p.id, "front") -> Total }
            }
            actor Source[id: Id] { on p: Start from Client { emit Pass(id, p.score) -> Front } }
            actor Total[id: Id] {
              state { n = 0 }
              on c: Count from Front { n = n + 1 emit Count(id, c.by) -> External }
            }
            verify Rules { for Front { invariant Fine: true } }
            """;
        var records = CounterfactualComparer.ParseTrace(before.Contains("Pass") ? """
            {"envelopeId":"a","correlationId":"x","sender":"Client","target":"Source","msgType":"Start","payload":{"id":"k","score":0.5}}
            {"envelopeId":"b","correlationId":"x","sender":"Source","target":"Front","msgType":"Pass","payload":{"id":"k","score":0.5}}
            {"envelopeId":"c","correlationId":"x","sender":"Front","target":"Total","msgType":"Count","payload":{"id":"k","by":"front"}}
            """ : """
            {"envelopeId":"a","correlationId":"x","sender":"Client","target":"Front","msgType":"Ask","payload":{"id":"k","score":2147483647},"effectResults":[{"status":"Ok","prob":0.5},1,"ok"]}
            {"envelopeId":"c","correlationId":"x","sender":"Front","target":"Total","msgType":"Count","payload":{"id":"k","by":"front"}}
            """).Records;
        var candidate = source.Replace(before, after);
        var report = CounterfactualComparer.Compare(AorgParser.Parse(source), AorgParser.Parse(candidate), records, new() { FocusCorrelationId = "x" });

        var diff = report.Focus!.Diff!;
        Assert.Equal(status, diff.Status);
        Assert.Equal(status == "replayed" ? 1 : 0, diff.Candidate.Intents.Count(i => i.Contains("Count")));
    }

    [Theory]
    [InlineData("Client", "0.5", "[]")]
    [InlineData("Stranger", "1", "[]")]
    [InlineData("Client", "7", "[]")]
    [InlineData("Client", "1", "[3]")]
    public void A_stateless_turn_that_does_not_run_under_the_baseline_makes_the_trace_incomplete(string sender, string score, string effects)
    {
        var spec = AorgParser.Parse("""
            org Old
            msg Ask(id: Id, score: Int)
            msg Count(id: Id)
            extern rate(id: Id) -> Int
            stateless actor Front {
              on q: Ask from Client {
                if q.score > 5 { let rated = extern rate(q.id) }
                emit Count(q.id) -> Total
              }
            }
            actor Total[id: Id] { on c: Count from Front { emit Count(id) -> External } }
            """);
        var records = CounterfactualComparer.ParseTrace($$$"""
            {"envelopeId":"a","correlationId":"x","sender":"{{{sender}}}","target":"Front","msgType":"Ask","payload":{"id":"k","score":{{{score}}}},"effectResults":{{{effects}}}}
            {"envelopeId":"b","correlationId":"x","sender":"Front","target":"Total","msgType":"Count","payload":{"id":"k"}}
            """).Records;
        var diff = CounterfactualComparer.Compare(spec, spec, records, new() { FocusCorrelationId = "x" }).Focus!.Diff!;
        Assert.Equal(CounterfactualStatuses.IncompleteTrace, diff.Status);
        Assert.Empty(diff.Candidate.Intents);
    }

    [Fact]
    public async Task A_retried_stateless_turn_is_replayed_again_not_ignored_as_a_duplicate()
    {
        const string source = """
            org Retried version "1.0.0"
              msg Ask(id: Id)
              msg Answer(id: Id, route: Str)
              extern score(id: Id) -> Float
              decision Route(risk: Float) -> Str first { risk >= tunable(0.80, 0.50..0.90) => "Review" else => "Auto" }
              stateless actor Relay {
                on a: Ask from Client {
                  let risk = extern score(a.id)
                  emit Answer(a.id, Route(risk)) -> External
                }
              }
            """;
        var spec = AorgParser.Parse(source);
        var bundle = OrgBundle.Build(spec, source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var dir = Directory.CreateTempSubdirectory("aorg-retried-");
        try
        {
            string bundlePath = Path.Combine(dir.FullName, "b.orgir.json"), tracePath = Path.Combine(dir.FullName, "t.jsonl");
            await File.WriteAllTextAsync(bundlePath, bundle.ToManifestJson());
            await File.WriteAllLinesAsync(tracePath, new[] { "0.2", "0.85" }.Select(risk =>
                $$"""{"envelopeId":"a","correlationId":"x","sender":"Client","target":"Relay","msgType":"Ask","payload":{"id":"k"},"effectResults":[{{risk}}]}"""));

            Assert.Equal(1, LearnLoopEngine.Optimize(spec, LearnLoopEngine.LoadTraces(tracePath), [new("x", "Review")]).BaselineMatches);
            var output = new StringWriter();
            Assert.Equal(0, await AutoOrg.Cli.AorgCliRunner.RunAsync(["replay", bundlePath, tracePath], output, new StringWriter()));
            Assert.Equal(2, output.ToString().Split("COMMIT").Length - 1);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void Later_contract_violation_overrides_an_earlier_external_output()
    {
        const string source = """
            org Orders
            msg Start(id: Id)
            msg Ack(id: Id)
            msg Finish(id: Id)
            actor Job[id: Id] {
              state { count = 0 }
              on Start from Client { emit Ack(id) -> External }
              on Finish from Client { count = 1 }
            }
            verify Safety { for Job { invariant Nonnegative: count >= 0 } }
            """;
        var trace = CounterfactualComparer.ParseTrace("""
            {"envelopeId":"e1","correlationId":"x","sender":"Client","target":"Job","msgType":"Start","payload":{"id":"A"}}
            {"envelopeId":"e2","correlationId":"x","sender":"Client","target":"Job","msgType":"Finish","payload":{"id":"A"}}
            """);
        var report = CounterfactualComparer.Compare(AorgParser.Parse(source),
            AorgParser.Parse(source.Replace("count = 1", "count = 0 - 1")), trace.Records, new() { FocusCorrelationId = "x" });
        var diff = report.Focus!.Diff!;
        Assert.Equal("Ack", diff.Baseline.Outcome);
        Assert.Equal("Contract violation", diff.Candidate.Outcome);
        Assert.Equal(1, report.Population.OutcomeChanged);
        Assert.False(diff.IntentChanged);
    }

    [Fact]
    public void Removed_precommit_requests_change_the_actions_even_with_the_same_output()
    {
        const string source = """
            org Lookup
            msg Start(id: Id)
            msg Ack(id: Id)
            readonly tool Catalog { read(id: Id) -> Str }
            extern price(id: Id) -> Int
            judge Screen(body: Str) {
              model: decision_tier("fast")
              questions { valid: noul("Valid") }
            }
            actor Job[id: Id] {
              on Start from Client {
                let title = call Catalog.read(id)
                let cost = extern price(id)
                let result = judge Screen(title)
                emit Ack(id) -> External
              }
            }
            """;
        var candidate = source.Remove(source.IndexOf("let title", StringComparison.Ordinal),
            source.IndexOf("emit Ack", StringComparison.Ordinal) - source.IndexOf("let title", StringComparison.Ordinal));
        var trace = CounterfactualComparer.ParseTrace("""
            {"envelopeId":"e1","correlationId":"x","sender":"Client","target":"Job","msgType":"Start","payload":{"id":"A"},"effectResults":["private-title",10,{"status":"Ok","valid":0.8}]}
            """);
        var report = CounterfactualComparer.Compare(AorgParser.Parse(source), AorgParser.Parse(candidate), trace.Records,
            new() { FocusCorrelationId = "x" });
        var diff = report.Focus!.Diff!;
        Assert.Equal(1, report.Population.IntentChanged);
        Assert.Equal(1, report.Population.Changed);
        Assert.False(diff.OutcomeChanged);
        Assert.True(Assert.Single(report.Focus.Steps).Diverged);
        Assert.Contains(diff.Baseline.Intents, i => i.Contains("Catalog.read"));
        Assert.Contains(diff.Baseline.Intents, i => i.Contains("price"));
        Assert.Contains(diff.Baseline.Intents, i => i.Contains("Screen"));
        Assert.DoesNotContain(diff.Baseline.Intents, i => i.Contains("private-title"));
    }

    [Fact]
    public void Duplicate_recorded_envelopes_are_deduplicated_on_both_sides()
    {
        var first = RefundTrace.Split('\n')[0];
        var report = CompareRefund(RefundSpec, RefundTrace + "\n" + first);

        var last = report.Focus!.Steps[^1];
        Assert.Equal("redelivery", last.Origin);
        Assert.Equal("duplicate", last.Baseline.Outcome);
        Assert.Equal("duplicate", last.Candidate.Outcome);
        Assert.Equal(CounterfactualStatuses.Replayed, report.Focus.Diff!.Status);
    }

    [Theory]
    [InlineData("import \"lib.aorg\"\n")]
    [InlineData("domain Billing from \"billing.aorg\" { }\n")]
    public void Submitted_candidates_cannot_load_files(string header)
    {
        var ex = Assert.Throws<CounterfactualInputException>(() => CounterfactualComparer.ParseCandidateSource(header + RefundSpec));
        Assert.Contains("self-contained", ex.Message);
    }

    [Fact]
    public void Deeply_nested_candidates_are_rejected_before_parsing()
    {
        var nested = RefundSpec.Replace("ctx.days_used <= 30", new string('(', 400) + "true" + new string(')', 400));
        Assert.Throws<CounterfactualInputException>(() => CounterfactualComparer.ParseCandidateSource(nested));
    }

    [Fact]
    public void Tunables_outside_declared_bounds_are_refused()
    {
        var spec = AorgParser.Parse(File.ReadAllText(FraudSpecPath()));
        Assert.Throws<CounterfactualInputException>(() =>
            CounterfactualComparer.ValidateTunables(spec, new Dictionary<string, double> { ["FraudRoute#0"] = 0.99 }));
        Assert.Throws<CounterfactualInputException>(() =>
            CounterfactualComparer.ValidateTunables(spec, new Dictionary<string, double> { ["Nope#0"] = 0.5 }));
    }

    [Fact]
    public async Task Tunable_fork_over_a_real_recording_reports_population_cost_and_approval_deltas()
    {
        var specPath = FraudSpecPath();
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-cf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var flightPath = Path.Combine(tmpDir, "flight.jsonl");
            var toml = Path.Combine(tmpDir, "aorg.dev.toml");
            File.WriteAllText(toml, $"""
                [memories.FraudPlaybook]
                backend = "json_kv"
                path = "{Path.Combine(tmpDir, "playbook.json").Replace("\\", "/")}"

                [telemetry]
                replay_log = "{flightPath.Replace("\\", "/")}"

                [tunables]
                "FraudRoute#0" = 0.85
                """);
            var spec = AorgParser.ParseFile(specPath);
            var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
            var bundle = OrgBundle.Build(spec, File.ReadAllText(specPath),
                new ProofAttestation("dev_bfs", proof.Passed, proof.ExploredStates, proof.TransitionsExplored, ["HighAmountAlwaysReviewed"], "test"));
            var cfg = OrgRuntimeConfig.FromBindingsFile(toml, spec);
            var ledger = new RecordingMockToolAdapter(spec.Tools[0]);
            await using (var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [ledger], new AutoRespondRoleTaskHandler(principal: "risk-lead@example.com")))
            {
                foreach (var (id, amt, risk) in new (string, int, double)[]
                         { ("TX-101", 80, 0.18), ("TX-103", 310, 0.58), ("TX-104", 950, 0.72), ("TX-105", 600, 0.89), ("TX-106", 7200, 0.20) })
                {
                    await engine.SubmitExternalAsync(id, "PaymentGateway", "FraudGateActor", "TransactionSubmitted",
                        new Dictionary<string, object?> { ["tx_id"] = id, ["amount_usd"] = amt, ["risk_score"] = risk });
                }
            }
            var ledgerCalls = ledger.Calls.Count;

            var parsed = CounterfactualComparer.ParseTrace(File.ReadAllText(flightPath));
            Assert.Equal(0, parsed.MalformedLines);
            var summaries = CounterfactualComparer.SummarizeCorrelations(parsed.Records);
            Assert.Equal(5, summaries.Count);

            var report = CounterfactualComparer.Compare(spec, spec, parsed.Records, new CounterfactualOptions
            {
                FocusCorrelationId = "TX-103",
                BaselineTunables = cfg.TunableOverrides,
                CandidateTunables = new Dictionary<string, double> { ["FraudRoute#0"] = 0.55 },
                Costs = new CounterfactualCostModel { ToolUsd = new Dictionary<string, double> { ["CardLedgerApi"] = 0.25 }, MinutesPerApproval = 10 }
            });

            // Recording is reproduced exactly by the baseline.
            Assert.Equal(0, report.Trace.BaselineUnreproducedDeliveries);
            Assert.Equal(0, report.Trace.BaselineMissingEffects);
            Assert.Equal(ledgerCalls, report.Costs.Lines.Single(l => l.Category == "irreversible_tool").BaselineCount);

            // TX-103 (0.58) and TX-104 (0.72) now need RiskLead approval; nothing else moves.
            Assert.Equal(5, report.Population.Correlations);
            Assert.Equal(2, report.Population.Changed);
            Assert.Equal(3, report.Population.Unchanged);
            Assert.Equal(["TX-103", "TX-104"], report.Population.Differences.Select(d => d.CorrelationId).Order());

            var focus = report.Focus!.Diff!;
            Assert.Equal("TransactionSettled: AutoApprove", focus.Baseline.Outcome);
            Assert.StartsWith("Awaiting ReviewFraudCharge", focus.Candidate.Outcome);
            Assert.True(focus.Candidate.OpenEnded);
            Assert.Contains(focus.Candidate.Decisions, d => d == "FraudRoute → HumanReview");

            Assert.Equal(report.Costs.BaselineApprovals + 2, report.Costs.CandidateApprovals);
            Assert.Equal(report.Costs.BaselineHumanMinutes + 20, report.Costs.CandidateHumanMinutes);
            Assert.Equal(report.Costs.BaselinePricedUsd - 0.5, report.Costs.CandidatePricedUsd, 6);
            Assert.Equal("tunable_envelope", report.Proof.Kind);
            // Proof scope must not read as "nothing changes" when the replay shows changes.
            Assert.Contains("2 of 5 recorded request(s)", report.Proof.Statement);
            Assert.Equal("NO_SEMANTIC_CHANGE", report.Compatibility.Classification);
            Assert.Contains("not behaviour", report.Compatibility.Detail);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task Mission_control_endpoint_compares_the_host_recording_without_leaking_paths_or_accepting_unsafe_candidates()
    {
        var specPath = FraudSpecPath();
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-cfh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var flightPath = Path.Combine(tmpDir, "flight.jsonl");
            var toml = Path.Combine(tmpDir, "aorg.dev.toml");
            File.WriteAllText(toml, $"""
                [memories.FraudPlaybook]
                backend = "json_kv"
                path = "{Path.Combine(tmpDir, "playbook.json").Replace("\\", "/")}"

                [telemetry]
                replay_log = "{flightPath.Replace("\\", "/")}"

                [tunables]
                "FraudRoute#0" = 0.85
                """);
            var source = File.ReadAllText(specPath);
            var spec = AorgParser.ParseFile(specPath);
            var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
            var bundle = OrgBundle.Build(spec, source,
                new ProofAttestation("dev_bfs", proof.Passed, proof.ExploredStates, proof.TransitionsExplored, ["HighAmountAlwaysReviewed"], "test"));
            var cfg = OrgRuntimeConfig.FromBindingsFile(toml, spec);
            var ledger = new RecordingMockToolAdapter(spec.Tools[0]);
            var broker = new AutoOrg.Visualizer.InteractiveRoleTaskBroker(new AutoRespondRoleTaskHandler(principal: "risk-lead@example.com"), interactiveByDefault: false);
            await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [ledger], broker);
            foreach (var (id, amt, risk) in new (string, int, double)[] { ("TX-101", 80, 0.18), ("TX-103", 310, 0.58) })
                await engine.SubmitExternalAsync(id, "PaymentGateway", "FraudGateActor", "TransactionSubmitted",
                    new Dictionary<string, object?> { ["tx_id"] = id, ["amount_usd"] = amt, ["risk_score"] = risk });
            var stateBefore = System.Text.Json.JsonSerializer.Serialize(engine.GetAllActorStates());
            var calls = ledger.Calls.Count;

            var port = GetFreePort();
            await using var app = AutoOrg.Visualizer.AutoOrgVisualizerHost.BuildApp(new AutoOrg.Visualizer.VisualizerOptions(
                spec, source, "", null, null, engine, cfg, broker, [], port, AllowAnonymousLoopback: true));
            await app.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            var infoText = await http.GetStringAsync("/api/counterfactual");
            Assert.DoesNotContain(tmpDir.Replace("\\", "\\\\"), infoText);
            Assert.DoesNotContain("flight.jsonl", infoText);
            using var info = System.Text.Json.JsonDocument.Parse(infoText);
            Assert.True(info.RootElement.GetProperty("recording").GetProperty("records").GetInt32() > 0);
            var tunable = Assert.Single(info.RootElement.GetProperty("baseline").GetProperty("tunables").EnumerateArray());
            Assert.Equal(0.85, tunable.GetProperty("current").GetDouble());
            Assert.Contains(info.RootElement.GetProperty("correlations").EnumerateArray(), c => c.GetProperty("correlationId").GetString() == "TX-103");

            var response = await http.PostAsJsonAsync("/api/counterfactual",
                new { correlationId = "TX-103", candidateTunables = new Dictionary<string, double> { ["FraudRoute#0"] = 0.55 }, minutesPerApproval = 5 });
            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            using var result = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var report = result.RootElement.GetProperty("report");
            Assert.Equal("host", result.RootElement.GetProperty("traceSource").GetString());
            Assert.Equal(1, report.GetProperty("population").GetProperty("changed").GetInt32());
            Assert.True(report.GetProperty("focus").GetProperty("diff").GetProperty("outcomeChanged").GetBoolean());
            Assert.Equal(5, report.GetProperty("costs").GetProperty("candidateHumanMinutes").GetDouble());

            var outOfBounds = await http.PostAsJsonAsync("/api/counterfactual", new { candidateTunables = new Dictionary<string, double> { ["FraudRoute#0"] = 5 } });
            Assert.Equal((System.Net.HttpStatusCode)422, outOfBounds.StatusCode);
            var stale = await http.PostAsJsonAsync("/api/counterfactual", new { baselineIrSha256 = "old" });
            Assert.Equal(System.Net.HttpStatusCode.Conflict, stale.StatusCode);
            var emptyUpload = await http.PostAsJsonAsync("/api/counterfactual", new { trace = "" });
            Assert.Equal((System.Net.HttpStatusCode)422, emptyUpload.StatusCode);
            var badMinutes = await http.PostAsJsonAsync("/api/counterfactual", new { minutesPerApproval = -1 });
            Assert.Equal((System.Net.HttpStatusCode)422, badMinutes.StatusCode);
            var import = await http.PostAsJsonAsync("/api/counterfactual", new { candidateSource = "import \"../secrets.aorg\"\n" + source });
            Assert.Equal((System.Net.HttpStatusCode)422, import.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.NotFound,
                (await http.PostAsJsonAsync("/api/counterfactual", new { correlationId = "nope" })).StatusCode);

            using var crossSite = new HttpRequestMessage(HttpMethod.Post, "/api/counterfactual") { Content = JsonContent.Create(new { }) };
            crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await http.SendAsync(crossSite)).StatusCode);

            // Comparisons never touch the live org.
            Assert.Equal(calls, ledger.Calls.Count);
            Assert.Equal(stateBefore, System.Text.Json.JsonSerializer.Serialize(engine.GetAllActorStates()));
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    private static string FraudSpecPath()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        return Path.Combine(repoRoot, "examples", "SelfTuningFraudDesk", "fraud-desk.aorg");
    }
}
