using AutoOrg.Cli;
using System.Text.Json.Nodes;

namespace AutoOrg.Tests;

[Collection(nameof(SerialTimingCollection))]
public sealed class CertifyDiagnosticsTests
{
    private static async Task<string> Run(int status, params string[] args)
    {
        var text = new StringWriter();
        int actual = await AorgCliRunner.RunAsync(["certify","--no-color",..args],text,text);
        Assert.Equal(status, actual);
        var output = text.ToString();
        Assert.DoesNotContain("sentinel",output);
        Assert.DoesNotContain("\u001b",output, StringComparison.Ordinal);
        return output;
    }

    [Fact]
    public async Task Partial_summary_is_compact()
    {
        var result = await Run(0,"--builtin","dotnet","--suite","4");
        Assert.StartsWith("dotnet-maf-runtime/10.0 | TCK 4.0 | portable | 1 suite\nChecks: 5 passed, 0 failed, 0 not run, 0 unsupported\n  4 crash-recovery 5/5",result.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("4.3",result);
        Assert.Contains("PARTIAL PASS",result);
    }

    [Fact]
    public async Task Failure_replay_uses_only_explicit_targets()
    {
        var file = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../tck_fault.py"));
        string peer = $"python \"{file}\" refuse 4.0 sentinel";
        var output = await Run(1,"--adapter",peer,"--suite","13","--verbose");
        Assert.Contains("0 failed, 0 not run, 19 unsupported",output);
        Assert.Contains("[UNSUPPORTED] 13.19", output);
        Assert.Contains("Replay: aorg certify --adapter \"$AORG_ADAPTER\" --suite 13",output);
        var report = JsonNode.Parse(await Run(1,"--adapter",peer,"--suite","13","--json"))!;
        Assert.Equal("13.19",report["failures"]![18]!["id"]!.ToString());
        var path = Path.GetTempFileName();
        try
        {
            report["adapter"] = "untrusted";
            await File.WriteAllTextAsync(path,report.ToJsonString());
            Assert.Contains("trusted replay targets",await Run(2,"--replay",path));
            var replay = JsonNode.Parse(await Run(1,"--adapter",peer,"--replay",path,"--json"))!;
            Assert.True(JsonNode.DeepEquals(report["failures"],replay["failures"]));
            report["protocolVersion"] = "3.0";
            await File.WriteAllTextAsync(path,report.ToJsonString());
            Assert.Contains("Incompatible replay",await Run(2,"--builtin","dotnet","--replay",path));
            await File.WriteAllTextAsync(path,"{");
            Assert.Contains("Cannot read replay",await Run(2,"--builtin","dotnet","--replay",path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Unavailable_capability_names_the_affected_suite()
    {
        var file = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../tck_fault.py"));
        var result = await Run(1, "--profile", "durable", "--adapter", $"python \"{file}\" refuse 4.0", "--suite", "4");
        Assert.Contains("0 passed, 0 failed, 0 not run, 5 unsupported", result);
        Assert.Contains("4.1 hello.capabilities lacks 'crash_recovery'", result);
        Assert.Contains("UNAVAILABLE", result);
    }

    [Fact]
    public async Task Timeout_and_sensitive_evidence()
    {
        string peer = "python -c \"import time; time.sleep(5)\"";
        Assert.Contains("timed out",await Run(1,"--adapter",peer,"--timeout-ms","100"));
        Assert.Equal("[redacted]", CertifyDiagnostics.Safe("payload=sentinel"));
        Assert.Equal("failed", CertifyDiagnostics.Safe("failed stderr: private data"));
        Assert.Equal(512,CertifyDiagnostics.Safe(new string('x',1000)).Length);
    }
}
