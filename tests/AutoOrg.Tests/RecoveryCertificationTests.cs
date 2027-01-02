using System.Text.Json.Nodes;
using AutoOrg.Cli;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

[Collection(nameof(SerialTimingCollection))]
public sealed class RecoveryCertificationTests
{
    private sealed class Peer(bool outdated = false) : IRuntimeTckAdapter
    {
        private readonly DotNetRuntimeTckAdapter _inner = new();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();

        public async Task<TckResponse> InvokeAsync(string op, JsonObject parameters, CancellationToken ct = default)
        {
            var response = await _inner.InvokeAsync(op, parameters, ct);
            if (outdated && op == "hello")
            {
                response.Result!["protocolVersion"] = "3.0";
            }
            if (op != "run_recovery") return response;
            var evidence = response.Result!;
            switch (parameters["mode"]!.ToString())
            {
                case "retry": evidence["keys"]![0] = "rotated"; break;
                case "late": evidence["cutoff"] = 82920; break;
                case "confirm": evidence["eligible"] = false; break;
                case "fence": evidence["checkpoint"] = true; break;
                case "unsent": evidence["eligible"] = true; break;
                case "discard": evidence["audit"] = new JsonArray("OUTBOX_CALL_CONFIRMED"); break;
            }
            return response;
        }
    }

    [Theory]
    [InlineData("4", "4.3", "4.4", "4.5")]
    [InlineData("13", "13.17", "13.18", "13.19")]
    public async Task Independent_verdicts_reject_incorrect_recovery_evidence(string suite, params string[] expected)
    {
        await using var adapter = new Peer();
        var report = await RuntimeCertificationHarness.RunAsync(adapter, suite);
        Assert.False(report.Passed);
        Assert.Equal(expected, report.Suites.Single().Checks.Where(c => !c.Passed).Select(c => c.Id));
        Assert.Equal(0, report.NotRunChecks);
    }

    [Fact]
    public async Task Tck_3_adapter_is_rejected_before_certification()
    {
        await using var adapter = new Peer(outdated: true);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RuntimeCertificationHarness.RunAsync(adapter));
        Assert.Contains("Expected TCK protocolVersion '4.0', got '3.0'", error.Message);
    }
}
