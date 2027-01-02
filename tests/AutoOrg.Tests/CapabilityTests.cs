using AutoOrg.Cli;
using AutoOrg.Server;
using AutoOrg.Verify;
using System.Text.Json.Nodes;

namespace AutoOrg.Tests;

public sealed class CapabilityTests
{
    private static async Task<JsonNode> Discover(int code, params string[] args)
    {
        var output = new StringWriter();
        Assert.Equal(code, await AorgCliRunner.RunAsync(["certify","--capabilities","--json", ..args], output, new StringWriter()));
        var result = JsonNode.Parse(output.ToString())!;
        Assert.Null(result["certified"]);
        return result;
    }

    [Fact]
    public async Task Portable_inventory_maps_recovery()
    {
        var result = await Discover(0, "--builtin", "dotnet");
        Assert.Contains("13.19", result.ToString());
        Assert.Contains("run_recovery", result.ToString());
        Assert.DoesNotContain("unsupported", result["entries"]!.ToString());
    }

    [Fact]
    public async Task Missing_server_has_install_hint()
    {
        var output = new StringWriter();
        Assert.Equal(1, await CapabilityCommand.RunAsync("orleans", null, null, false, output, default,
            _ => throw new System.ComponentModel.Win32Exception()));
        Assert.Contains("Install aorg-server", output.ToString());
    }

    [PythonLangGraphVenvFact]
    public async Task Python_inventory_requires_no_store()
    {
        var result = await Discover(0, "--timeout-ms", "60000", "--adapter", $"'{PythonLangGraphVenvFactAttribute.PythonPath}' -m autoorg.tck_adapter");
        Assert.Contains("handoff_postgres", result.ToString());
        Assert.Contains("langgraph", result["runtime"]!.ToString());
    }

    [Fact]
    public async Task Orleans_inventory_does_not_start_silos()
    {
        await using var adapter = new OrleansCertificationAdapter();
        var hello = await RuntimeCertificationHarness.HelloAsync(adapter, default);
        Assert.Contains("recovery", hello.Capabilities);
        Assert.Contains("O1.4", OrleansCertificationHarness.Operations["recovery"]);
    }

    [Theory]
    [InlineData("import time; time.sleep(10)", "timed out")]
    [InlineData("import missing_tck_package", "packages")]
    [InlineData("print(42)", "Malformed hello")]
    public async Task Unavailable_peer(string script, string message)
    {
        var result = await Discover(1, "--adapter", $"python -c \"{script}\"", "--timeout-ms", "1000");
        Assert.Contains(message, result["error"]!.ToString());
    }

    [Theory]
    [InlineData("3.0", 1, "Expected TCK protocolVersion '4.0', got '3.0'")]
    [InlineData("4.0", 0, "unsupported")]
    public async Task Only_hello_is_sent(string version, int code, string message)
    {
        var result = await Discover(code, "--adapter",
            $"python -c \"import json; r=json.loads(input()); assert r['op']=='hello'; print(json.dumps(dict(id=r['id'],ok=True,result=dict(runtime='probe',protocolVersion='{version}',capabilities=['custom']))))\"");
        Assert.Contains(message, result["error"]?.ToString() ?? result.ToString());
        if (code == 0) Assert.Contains("unknown", result["entries"]!.ToString());
    }
}
