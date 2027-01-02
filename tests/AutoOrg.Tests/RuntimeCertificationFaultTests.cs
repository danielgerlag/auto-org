using System.Text.Json.Nodes;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

[Collection(nameof(SerialTimingCollection))]
[Trait("Category", "CertificationFault")]
public sealed class RuntimeCertificationFaultTests
{
    private static string Peer(string fault, string version = RuntimeCertificationHarness.ProtocolVersion)
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "tck_fault.py"));
        return $"python \"{script}\" {fault} {version}";
    }

    [Fact]
    public async Task Unsupported_operations_never_pass_even_with_every_capability()
    {
        var output = new StringWriter();
        Assert.Equal(1, await AorgCliRunner.RunAsync(["certify", "--adapter", Peer("refuse"), "--json"], output, new StringWriter()));
        var report = JsonNode.Parse(output.ToString())!;
        Assert.Equal(118, report["totalChecks"]!.GetValue<int>());
        Assert.Equal(0, report["passedChecks"]!.GetValue<int>());
        Assert.Equal(0, report["notRunChecks"]!.GetValue<int>());
        Assert.Contains("Expected SIGNATURE_REQUIRED, got UNSUPPORTED_OP", output.ToString());
    }

    [Theory]
    [InlineData("crash", "exited unexpectedly")]
    [InlineData("timeout", "timed out")]
    [InlineData("refuse", "UNSUPPORTED_OP")]
    [InlineData("empty", "Missing elapsedMs")]
    public async Task Matching_adapter_failures_are_not_agreement_or_a_difference(string fault, string detail)
    {
        var output = new StringWriter();
        var errors = new StringWriter();
        var result = await AorgCliRunner.RunAsync(["certify", "--compare", "--adapter", Peer(fault), "--adapter", Peer(fault),
            "--seed", "42", "--case", "0", "--timeout-ms", "3000"], output, errors);
        Assert.Equal(1, result);
        Assert.Contains("Incomplete", errors.ToString());
        Assert.Contains(detail, errors.ToString());
        Assert.Contains("--seed 42 --case 0", errors.ToString());
        Assert.DoesNotContain("Difference", output.ToString());
        Assert.DoesNotContain("Agree:", output.ToString());
    }

    [Theory]
    [InlineData("crash", "exited unexpectedly")]
    [InlineData("invalid", "JSON")]
    [InlineData("missing-ok", "Expected ok")]
    [InlineData("bad-field", "String")]
    [InlineData("timeout", "timed out")]
    public async Task Broken_response_preserves_progress_and_restarts_for_the_next_suite(string fault, string detail)
    {
        await using var peer = new StdioRuntimeTckAdapter(Peer(fault), timeout: TimeSpan.FromSeconds(3));
        var report = await RuntimeCertificationHarness.RunAsync(peer);
        Assert.False(report.Passed);
        Assert.True(report.Suites[0].Checks[0].Passed);
        var kernel = report.Suites[1].Checks;
        Assert.True(kernel[0].Passed);
        Assert.Equal("2.2", kernel[1].Id);
        Assert.False(kernel[1].Passed);
        Assert.False(kernel[1].NotRun);
        Assert.Contains(detail, kernel[1].Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("last diagnostic", kernel[1].Detail);
        Assert.All(kernel.Skip(2), c => Assert.True(c.NotRun));
        Assert.Contains("UNSUPPORTED_OP", report.Suites[2].Checks[1].Detail);
        Assert.False(report.Suites[^1].NotRun);
    }

    [Fact]
    public async Task Failed_restart_lists_remaining_suites_as_not_run()
    {
        var marker = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            var output = new StringWriter();
            var command = $"{Peer("permanent")} \"{marker}\"";
            Assert.Equal(1, await AorgCliRunner.RunAsync(["certify", "--adapter", command, "--json"], output, new StringWriter()));
            var report = JsonNode.Parse(output.ToString())!;
            Assert.False(report["certified"]!.GetValue<bool>());
            Assert.Equal(106, report["notRunChecks"]!.GetValue<int>());
            var suites = report["suites"]!.AsArray();
            Assert.Equal(15, suites.Count);
            Assert.All(suites.Skip(2), s =>
            {
                Assert.True(s!["notRun"]!.GetValue<bool>());
                Assert.False(s["passed"]!.GetValue<bool>());
            });
            Assert.Contains("Restart failed:", output.ToString());
            Assert.DoesNotContain("stderr:", output.ToString());
        }
        finally { File.Delete(marker); }
    }

    [Fact]
    public async Task Version_mismatch_and_bad_suite_have_distinct_errors()
    {
        var output = new StringWriter();
        var errors = new StringWriter();
        Assert.Equal(1, await AorgCliRunner.RunAsync(["certify", "--adapter", Peer("refuse", "9.9"), "--json"], output, errors));
        var error = JsonNode.Parse(output.ToString())!;
        Assert.Equal("adapter_error", error["kind"]!.GetValue<string>());
        Assert.Contains("9.9", error["error"]!.GetValue<string>());
        Assert.Contains(RuntimeCertificationHarness.ProtocolVersion, error["error"]!.GetValue<string>());
        output.GetStringBuilder().Clear();
        Assert.Equal(2, await AorgCliRunner.RunAsync(["certify", "--adapter", "nonexistent", "--suite", "nope", "--json"], output, errors));
        error = JsonNode.Parse(output.ToString())!;
        Assert.Equal("usage_error", error["kind"]!.GetValue<string>());
        Assert.Contains("nope", error["error"]!.GetValue<string>());
        Assert.Contains("15 (runtime-events)", error["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Passing_one_suite_is_not_certification()
    {
        var output = new StringWriter();
        Assert.Equal(0, await AorgCliRunner.RunAsync(["certify", "--builtin", "dotnet", "--suite", "7"], output, new StringWriter()));
        Assert.Contains("PARTIAL PASS", output.ToString());
        Assert.DoesNotContain("CERTIFIED", output.ToString());
        output.GetStringBuilder().Clear();
        Assert.Equal(0, await AorgCliRunner.RunAsync(["certify", "--builtin", "dotnet", "--suite", "ingress-role-tasks", "--json"], output, new StringWriter()));
        var report = JsonNode.Parse(output.ToString())!;
        Assert.True(report["passed"]!.GetValue<bool>());
        Assert.True(report["partial"]!.GetValue<bool>());
        Assert.False(report["certified"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("malformed-outbox", "2.5")]
    [InlineData("malformed-remaining", "4.2")]
    [InlineData("malformed-quarantine", "5.5")]
    [InlineData("malformed-divergence", "8.2")]
    [InlineData("malformed-edges", "9.2")]
    public async Task Malformed_later_field_keeps_earlier_results_from_the_same_response(string fault, string check)
    {
        await using var broken = new BrokenAdapter(fault);
        var report = await RuntimeCertificationHarness.RunAsync(broken, check.Split('.')[0]);
        var checks = Assert.Single(report.Suites).Checks;
        var failed = Assert.Single(checks, c => !c.Passed && !c.NotRun);
        Assert.Equal(check, failed.Id);
        Assert.All(checks.TakeWhile(c => c != failed), c => Assert.True(c.Passed));
        Assert.All(checks.SkipWhile(c => c != failed).Skip(1), c => Assert.True(c.NotRun));
    }

    [Theory]
    [InlineData("untrusted-signature", "1.7", "UNTRUSTED_SIGNATURE")]
    [InlineData("wrong-acl", "2.1", "UNSUPPORTED_OP")]
    [InlineData("lost-key", "2.5", "Expected distinct keys")]
    [InlineData("skip-dedup", "2.6", "committed")]
    [InlineData("wrong-postcondition", "2.7", "EVAL_ERROR")]
    [InlineData("stale-grants", "3.3", "revokedRead")]
    [InlineData("lost-recovery-key", "4.1", "matchCall=False")]
    [InlineData("allow-write", "5.3", "sharedWrite")]
    [InlineData("wrong-egress", "6.6", "UNKNOWN_SANDBOX_PROFILE")]
    [InlineData("unsigned-ingress", "7.1", "INVALID_SIGNATURE")]
    [InlineData("unsigned-role", "7.3", "INVALID_SIGNATURE")]
    [InlineData("lost-answer", "10.1", "outputs=[]")]
    [InlineData("extra-answer", "10.1", "unexpected-answer")]
    [InlineData("wrong-schema", "12.3", "UNKNOWN_TARGET")]
    [InlineData("wrong-backoff", "13.1", "DELIVERY_WINDOW")]
    [InlineData("wrong-jail", "14.2", "NOT_FOUND")]
    public async Task One_fault_fails_only_the_matching_check(string fault, string check, string evidence)
    {
        await using var broken = new BrokenAdapter(fault);
        var report = await RuntimeCertificationHarness.RunAsync(broken, check.Split('.')[0]);
        Assert.False(report.Passed);
        Assert.Equal(0, report.NotRunChecks);
        var failed = Assert.Single(Assert.Single(report.Suites).Checks, c => !c.Passed);
        Assert.Equal(check, failed.Id);
        Assert.Contains(evidence, failed.Detail);
    }

    [Theory]
    [InlineData("stale-law", "3", "3.1", "ACTOR_DEDUP")]
    [InlineData("live-shadow", "8", "8.1", "SH-1")]
    [InlineData("drop-tunables", "8", "8.1,8.2,8.3", "SH-1")]
    [InlineData("drop-key", "11", "11.7", "key=")]
    public async Task Engine_faults_change_the_observed_effects(string fault, string suite, string ids, string evidence)
    {
        await using var adapter = new FaultyHost(fault);
        await CheckHostAsync(adapter, suite, ids, evidence);
    }

    [PythonLangGraphVenvFact]
    public async Task LangGraph_host_faults_change_the_observed_effects()
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "tck_host_fault.py"));
        foreach (var (fault, suite, ids, evidence) in new[]
        {
            ("stale-law", "3", "3.1", "ACTOR_DEDUP"),
            ("live-shadow", "8", "8.1", "SH-1"),
            ("drop-tunables", "8", "8.1,8.2,8.3", "SH-1")
        })
        {
            await using var adapter = new StdioRuntimeTckAdapter($"\"{PythonLangGraphVenvFactAttribute.PythonPath}\" \"{script}\" {fault}");
            await CheckHostAsync(adapter, suite, ids, evidence);
        }
    }

    private static async Task CheckHostAsync(IRuntimeTckAdapter adapter, string suite, string ids, string evidence)
    {
        var report = await RuntimeCertificationHarness.RunAsync(adapter, suite);
        Assert.Equal(0, report.NotRunChecks);
        var failures = Assert.Single(report.Suites).Checks.Where(c => !c.Passed).ToArray();
        Assert.Equal(ids.Split(','), failures.Select(c => c.Id));
        Assert.Contains(evidence, failures[0].Detail);
    }

    private sealed class FaultyHost(string fault) : DotNetRuntimeTckAdapter
    {
        internal override void Swap(OrgFabricEngine engine, OrgBundle next)
        {
            if (fault != "stale-law" || engine.ActiveBundle.ContractSha256 != next.ContractSha256)
                base.Swap(engine, next);
        }

        internal override IOrgToolAdapter BindAuditTool(IOrgToolAdapter tool) => new WithoutKey(tool);

        internal override async Task<IReadOnlyList<ShadowComparisonRecord>> RunShadowAsync(
            OrgBundle bundle, OrgRuntimeConfig cfg, IOrgToolAdapter[] tools, JsonArray envelopes, CancellationToken ct)
        {
            if (fault == "drop-tunables") cfg = cfg with { TunableOverrides = null };
            var records = await base.RunShadowAsync(bundle, cfg, tools, envelopes, ct);
            if (fault == "live-shadow" && cfg.TunableOverrides is not null)
            {
                // Miswire the candidate as another live engine on the same external adapters.
                var candidate = OrgRuntimeConfig.FromBindingsFile(cfg.ShadowBinding!.TunablesFile!, bundle.Spec);
                await base.RunShadowAsync(bundle, candidate, tools, envelopes, ct);
            }
            return records;
        }
    }

    private sealed class WithoutKey(IOrgToolAdapter inner) : IOrgToolAdapter
    {
        public string ToolName => inner.ToolName;
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
            => inner.InvokeAsync(opName, ctx with { IdempotencyKey = null }, args, ct);
    }

    private sealed class BrokenAdapter(string fault) : IRuntimeTckAdapter
    {
        private readonly DotNetRuntimeTckAdapter _real = new();
        public ValueTask DisposeAsync() => _real.DisposeAsync();

        public async Task<TckResponse> InvokeAsync(string op, JsonObject p, CancellationToken ct = default)
        {
            // Break the input before execution where possible; otherwise change one observation.
            if (fault == "skip-dedup" && op == "step_turn" && p["state"] is JsonObject state)
                state["processedIds"] = new JsonArray();
            var r = await _real.InvokeAsync(op, p, ct);
            var result = r.Result;
            switch (fault)
            {
                case "malformed-outbox" when (p["envelope"]?["envelopeId"]?.ToString() == "c"):
                    result!["outbox"] = "not an array";
                    break;
                case "malformed-remaining" when op == "recover_outbox":
                    result!["replayEvents"] = "not an array";
                    break;
                case "malformed-quarantine" when op == "memory_test":
                    result!["reopened"] = "not a snapshot";
                    break;
                case "malformed-divergence" when op == "shadow_turn":
                    result!["records"] = "not an array";
                    break;
                case "malformed-edges" when op == "build_topology":
                    result!["edges"] = "not an array";
                    break;
                case "untrusted-signature" when r.Rejected("UNTRUSTED_SIGNATURE"):
                    return new(true, new JsonObject { ["contractSha256"] = p["bundle"]!["contractSha256"]!.DeepClone(),
                        ["lawSha256"] = p["bundle"]!["lawSha256"]!.DeepClone() });
                case "wrong-acl" when (result?["outcome"]?.ToString() == "acl_denied"):
                    return new(false, null, "UNSUPPORTED_OP", op);
                case "lost-key" when (result?["outbox"] is JsonArray outbox):
                    foreach (var item in outbox.OfType<JsonObject>()) item.Remove("idempotencyKey");
                    break;
                case "wrong-postcondition" when (result?["errorCode"]?.ToString() == "ENSURES_VIOLATION"):
                    result["errorCode"] = "EVAL_ERROR";
                    break;
                case "stale-grants" when op == "memory_upgrade_test" && p["policy"]?.ToString() == "migrate_in_place":
                    result!["revokedRead"] = null;
                    break;
                case "lost-recovery-key" when op == "recover_outbox":
                    result!["toolCalls"]![0]!["idempotencyKey"] = "lost";
                    break;
                case "allow-write" when op == "memory_test":
                    result!["sharedWrite"] = null;
                    break;
                case "wrong-egress" when r.Rejected("SANDBOX_EGRESS"):
                    return r with { ErrorCode = "UNKNOWN_SANDBOX_PROFILE" };
                case "unsigned-ingress" when r.Rejected("INVALID_SIGNATURE") && p["mode"]?.ToString() == "ingress":
                case "unsigned-role" when r.Rejected("INVALID_SIGNATURE") && p["mode"]?.ToString() == "role_task":
                    return new(true, new JsonObject { ["valid"] = true });
                case "lost-answer" when op == "budget_test":
                    result!["outputs"]!.AsArray().Clear();
                    break;
                case "extra-answer" when op == "budget_test":
                    var outputs = result!["outputs"]!.AsArray();
                    var extra = outputs[0]!.DeepClone();
                    extra["envelopeId"] = "unexpected-answer";
                    outputs.Add(extra);
                    break;
                case "wrong-schema" when r.Rejected("UNKNOWN_INBOX_SCHEMA"):
                    return r with { ErrorCode = "UNKNOWN_TARGET" };
                case "wrong-backoff" when r.Rejected("DELIVERY_BACKOFF"):
                    return r with { ErrorCode = "DELIVERY_WINDOW" };
                case "wrong-jail" when (result?["errorCode"]?.ToString() == "PATH_JAIL_VIOLATION"):
                    result["errorCode"] = "NOT_FOUND";
                    break;
            }
            return r;
        }
    }
}
