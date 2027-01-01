using System.Text.Json;
using AutoOrg.Cli;
using AutoOrg.Core;

namespace AutoOrg.Tests;

public sealed class BindingsCommandTests
{
    private const string Source = """
        org Metering
        msg Reading(id: Id, value: Int)
        actor Meter[id: Id] {
          state { last: Int = 0 }
          on r: Reading from Client { last = r.value }
        }
        """;

    private const string Config = """
        [messaging.bus]
        provider = "not-installed"
        password = "private-connection-value"

        [inputs.readings]
        connection = "bus"
        message = "Reading"
        sender = "Client"
        target = "Meter"
        correlation_id = { path = "metadata.trace" }
        filter = { path = "headers.type", equals = "sample" }
        [inputs.readings.map]
        id = { path = "headers.device" }
        value = { path = "body.data.n", convert = "int" }

        [outputs.events]
        connection = "bus"
        message = "Reading"
        [outputs.events.body]
        sample = { path = "payload.value" }
        [outputs.events.headers]
        device = { path = "payload.id" }
        """;

    private const string Incoming = """
        {"id":"event-1","headers":{"device":"A","type":"sample"},"metadata":{"trace":"t1"},"body":{"data":{"n":"42"}}}
        """;

    private static async Task<(int Code, string Output, string Error)> Run(
        string fixture, string[] selector, string config = Config, bool bundle = false)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string Write(string name, string content)
            {
                var path = Path.Combine(dir.FullName, name);
                File.WriteAllText(path, content);
                return path;
            }

            var spec = bundle
                ? Write("meter.orgir.json", OrgBundle.Build(AorgParser.Parse(Source), Source,
                    new ProofAttestation("dev_bfs", true, 1, 1, [], "test")).ToManifestJson())
                : Write("meter.aorg", Source);
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var code = await AorgCliRunner.RunAsync(["bindings", "test", spec, .. selector,
                "--fixture", Write("fixture.json", fixture), "--bindings", Write("bindings.toml", config)], stdout, stderr);
            Assert.DoesNotContain("private-connection-value", stdout.ToString() + stderr);
            return (code, stdout.ToString(), stderr.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task MapsBrokerInputAndExternalOutputFromBundle()
    {
        var input = await Run(Incoming, ["--input", "readings"]);
        Assert.True(input.Code == 0, input.Error);
        using var mapped = JsonDocument.Parse(input.Output);
        Assert.False(mapped.RootElement.GetProperty("filtered").GetBoolean());
        var envelope = mapped.RootElement.GetProperty("envelope");
        Assert.Equal("t1", envelope.GetProperty("correlationId").GetString());
        Assert.Equal(42, envelope.GetProperty("payload").GetProperty("value").GetInt32());

        var output = await Run("""
            {"envelopeId":"e","correlationId":"t1","sender":"Meter","target":"External","msgType":"Reading","payload":{"id":"A","value":42}}
            """, ["--output", "events"], bundle: true);
        Assert.True(output.Code == 0, output.Error);
        using var result = JsonDocument.Parse(output.Output);
        var message = result.RootElement.GetProperty("message");
        Assert.Equal("A", message.GetProperty("headers").GetProperty("device").GetString());
        Assert.Equal(42, message.GetProperty("body").GetProperty("sample").GetInt32());
    }

    [Fact]
    public async Task FilterMismatchIsNotAnError()
    {
        var result = await Run(Incoming.Replace("sample", "other"), ["--input", "readings"]);
        Assert.True(result.Code == 0, result.Error);
        using var json = JsonDocument.Parse(result.Output);
        Assert.True(json.RootElement.GetProperty("filtered").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("envelope").ValueKind);
    }

    [Theory]
    [InlineData("--input", "missing", Incoming, "missing")]
    [InlineData("--input", "readings", """{"id":"e","body":{},"headers":{"type":42}}""", "headers")]
    [InlineData("--input", "readings", """{"id":"e"}""", "body")]
    [InlineData("--output", "events", """{"envelopeId":"e","correlationId":"c","sender":"A","target":"B","msgType":"Other","payload":{}}""", "msgType")]
    [InlineData("--output", "events", """{"envelopeId":"e","correlationId":"c","sender":"A","target":"External","msgType":"Reading","payload":{"id":false,"value":42}}""", "Reading.id")]
    public async Task InvalidFixtureOrBindingFails(string flag, string name, string fixture, string diagnostic)
    {
        var result = await Run(fixture, [flag, name]);
        Assert.Equal(1, result.Code);
        Assert.Empty(result.Output);
        Assert.Contains(diagnostic, result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RejectsAmbiguousDirection()
    {
        var ambiguous = await Run(Incoming, ["--input", "readings", "--output", "events"]);
        Assert.Equal(1, ambiguous.Code);
        Assert.Contains("--input NAME | --output NAME", ambiguous.Error);
    }

    [Fact]
    public async Task ConversionErrorIdentifiesMappingSource()
    {
        var invalid = await Run(Incoming.Replace("42", "not-a-number"), ["--input", "readings"]);
        Assert.Equal(1, invalid.Code);
        Assert.Empty(invalid.Output);
        Assert.Contains("body.data.n", invalid.Error);
    }

    [Fact]
    public async Task ParserErrorsDoNotRevealSettings()
    {
        var badConfig = await Run(Incoming, ["--input", "readings"], "[server]\ncluster_forward_timeout_sec = \"private-connection-value\"");
        Assert.Equal(1, badConfig.Code);
        Assert.Contains("Invalid bindings", badConfig.Error);
        Assert.Empty(badConfig.Output);
    }
}
