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
        var trace = CounterfactualComparer.ParseTrace("""
            {"envelopeId":"e1","correlationId":"c","sender":"PaymentGateway","target":"FraudGateActor","msgType":"TransactionSubmitted","payload":{"tx_id":"t","amount_usd":7000,"risk_score":0.9}}
            {"envelopeId":"e2","correlationId":"c","sender":"RiskLead","target":"FraudGateActor","msgType":"ReviewFraudCharge","payload":{"tx_id":"t","hash":"t","approved":true,"role":"RiskLead","principal":"operator"}}
            """);
        var report = CounterfactualComparer.Compare(baseline, candidate, trace.Records, new() { FocusCorrelationId = "c" });
        var diff = report.Focus!.Diff!;
        Assert.Equal(CounterfactualStatuses.Uncertain, diff.Status);
        Assert.Contains("RiskLeadApproved", diff.Baseline.Outcome);
        Assert.DoesNotContain(diff.Candidate.Intents, i => i.Contains("settle_charge"));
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
                spec, source, "", null, null, engine, cfg, broker, [], port));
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

    private static int GetFreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string FraudSpecPath()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        return Path.Combine(repoRoot, "examples", "SelfTuningFraudDesk", "fraud-desk.aorg");
    }
}
