using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Cli;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

public sealed class RuntimeCertificationTests
{
    [Fact]
    public async Task AorgCertify_Certifies_Builtin_DotNet_Runtime_34_Of_34()
    {
        var outBuf = new StringWriter();
        var errBuf = new StringWriter();
        int rc = await AorgCliRunner.RunAsync(["certify", "--builtin", "dotnet"], outBuf, errBuf);
        Assert.Equal(0, rc);
        Assert.Contains("CERTIFIED (34/34 checks passed", outBuf.ToString());

        // Also verify --json machine-readable certification report
        var jsonOut = new StringWriter();
        int jrc = await AorgCliRunner.RunAsync(["certify", "--builtin", "dotnet", "--json"], jsonOut, new StringWriter());
        Assert.Equal(0, jrc);
        using var doc = JsonDocument.Parse(jsonOut.ToString());
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal(34, doc.RootElement.GetProperty("passedChecks").GetInt32());
        Assert.Equal(34, doc.RootElement.GetProperty("totalChecks").GetInt32());
    }

    [Fact]
    public async Task AorgCertify_Certifies_Python_LangGraph_Runtime_Over_Stdio_Protocol()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var venvPy = Path.Combine(repoRoot, "src", "langgraph", ".venv", "bin", "python");
        if (!File.Exists(venvPy))
            return; // Python venv not provisioned in standalone .NET-only CI job (covered by python-langgraph CI job)

        var outBuf = new StringWriter();
        var errBuf = new StringWriter();
        int rc = await AorgCliRunner.RunAsync(
            ["certify", "--adapter", $"\"{venvPy}\" -m autoorg.tck_adapter"],
            outBuf, errBuf);
        Assert.Equal(0, rc);
        Assert.Contains("autoorg-langgraph/python", outBuf.ToString());
        Assert.Contains("CERTIFIED (34/34 checks passed", outBuf.ToString());
    }

    [Fact]
    public async Task StdioRuntimeTckAdapter_Drains_Heavy_Stderr_Handles_SingleQuotes_And_Validates_ResponseId()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var venvPy = Path.Combine(repoRoot, "src", "langgraph", ".venv", "bin", "python");
        if (!File.Exists(venvPy)) return;

        // 1. Single-quoted argument containing spaces + >100 KiB stderr write must NOT deadlock
        await using (var noisy = new StdioRuntimeTckAdapter(
            $"'{venvPy}' -c 'import json, sys; sys.stderr.write(\"x\" * 120000); sys.stderr.flush(); req = json.loads(sys.stdin.readline()); print(json.dumps({{\"id\": req[\"id\"], \"ok\": True, \"result\": {{\"runtime\": \"noisy\"}}}}), flush=True)'"))
        {
            var resp = await noisy.InvokeAsync("hello", new JsonObject());
            Assert.True(resp.Ok);
            Assert.Equal("noisy", resp.Result?["runtime"]?.GetValue<string>());
        }

        // 2. Mismatched response id must raise protocol error
        await using (var badId = new StdioRuntimeTckAdapter(
            $"'{venvPy}' -c 'import json, sys; sys.stdin.readline(); print(json.dumps({{\"id\": 999, \"ok\": True, \"result\": {{}}}}), flush=True)'"))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => badId.InvokeAsync("hello", new JsonObject()));
            Assert.Contains("response id mismatch", ex.Message);
        }
    }
}
