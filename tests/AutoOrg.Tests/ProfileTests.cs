using AutoOrg.Cli;
using System.Text.Json.Nodes;

namespace AutoOrg.Tests;

[Collection(nameof(SerialTimingCollection))]
public sealed class ProfileTests
{
    private static async Task<JsonNode> Run(int code, params string[] args)
    {
        var output = new StringWriter();
        Assert.Equal(code, await AorgCliRunner.RunAsync(["certify", "--profile", ..args, "--json"], output, new StringWriter()));
        return JsonNode.Parse(output.ToString())!;
    }

    [Theory]
    [InlineData("distributed", "orleans", 3)]
    [InlineData("portable", "orleans", 118)]
    [InlineData("integration", "dotnet", 3)]
    [InlineData("interoperable", "dotnet", 6)]
    public async Task Missing_prerequisites_never_certify(string profile, string target, int count)
    {
        var result = await Run(1, profile, "--builtin", target);
        Assert.Equal("unavailable", result["verdict"]!.ToString());
        Assert.False(result["certified"]!.GetValue<bool>());
        Assert.Equal(count, result["notRunChecks"]!.GetValue<int>());
    }

    [Fact]
    public async Task Profile_and_suite_are_checked()
    {
        Assert.Equal("usage_error", (await Run(2,"unknown"))["kind"]!.ToString());
        Assert.Equal("usage_error", (await Run(2,"durable","--builtin","dotnet","--suite","1"))["kind"]!.ToString());
        var partial = await Run(0,"portable","--builtin","dotnet","--suite","4");
        Assert.Equal("partial", partial["verdict"]!.ToString());
        Assert.False(partial["certified"]!.GetValue<bool>());
        var full = await Run(0,"durable","--builtin","dotnet");
        Assert.Equal(24, full["passedChecks"]!.GetValue<int>());
        Assert.True(full["certified"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("3.0", "unavailable")]
    [InlineData("4.0", "failed")]
    public async Task Refusing_adapter_cannot_pass(string version, string verdict)
    {
        var file = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../tck_fault.py"));
        var result = await Run(1,"durable","--adapter",$"python \"{file}\" refuse {version}","--suite","13");
        Assert.False(result["certified"]!.GetValue<bool>());
        Assert.Equal(verdict, result["verdict"]!.ToString());
    }
}
