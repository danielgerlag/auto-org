using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using Xunit;

namespace AutoOrg.Tests;

public class MessagingTests
{
    public sealed class TestFactory : IMessagingProviderFactory
    {
        public string Provider => "mapping-test";
        public IMessagingProvider Create(MessagingConnection connection) => throw new NotSupportedException();
    }

    [Fact]
    public void DiscoveryUsesOnlySuppliedAssembliesAndDoesNotOpenConnections()
    {
        Assert.Empty(MessagingProviders.Discover([]));
        var assembly = typeof(TestFactory).Assembly;
        Assert.IsType<TestFactory>(MessagingProviders.Discover([assembly, assembly])["mapping-test"]);
    }

    private static string Fixture(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir!.FullName, "tests", "fixtures", "messaging", name));
    }

    private static readonly JsonNode V = JsonNode.Parse(Fixture("vectors.json"))!;
    private static readonly OrgSpec Spec = AorgParser.Parse(V["aorg"]!.GetValue<string>());
    private static readonly string Toml = Fixture("bindings.toml");
    private static readonly OrgBindingsConfig Config = OrgBindingsLoader.Parse(Toml);
    private static readonly MessagingInput Input = Config.Messaging.Inputs["read"];
    private static readonly MessagingOutput Output = Config.Messaging.Outputs["write"];
    private static readonly BrokerMessage Message = new("stable-1", JsonSerializer.SerializeToUtf8Bytes(V["body"]),
        V["headers"]!.Deserialize<Dictionary<string, string>>()!, new Dictionary<string, string> { ["id"] = "ignored" });

    [Fact]
    public void MapsBothDirectionsWithoutForwardingPrivateHeaders()
    {
        Config.Messaging.Validate(Spec);
        Assert.Empty(Config.Providers);
        Assert.Equal("4", Config.Messaging.Connections["bus"].Options["prefetch"]);
        Assert.Equal("in", Assert.Single(Input.Options).Value);
        var envelope = MessagingMapper.MapInput(Spec, Input, Message)!;
        Assert.True(JsonNode.DeepEquals(V["payload"], JsonSerializer.SerializeToNode(envelope.Payload)));
        Assert.Equal("stable-1", envelope.EnvelopeId);
        Assert.Equal("request-1", envelope.CorrelationId);
        Assert.Null(MessagingMapper.MapOutput(Output, envelope));
        var external = envelope with { Target = "External", Sender = "Meter", EnvelopeId = "out-1" };
        var sent = MessagingMapper.MapOutput(Output, external)!;
        Assert.Equal("out-1", sent.Id);
        Assert.Equal("stable-1", sent.Key);
        Assert.Empty(sent.Metadata);
        Assert.True(JsonNode.DeepEquals(V["outputHeaders"], JsonSerializer.SerializeToNode(sent.Headers)));
        Assert.True(JsonNode.DeepEquals(V["output"], JsonNode.Parse(sent.Body)));
        Assert.Null(MessagingMapper.MapOutput(Output, external with
        {
            Payload = new Dictionary<string, object?>(external.Payload) { ["live"] = true }
        }));
        Assert.Null(MessagingMapper.MapInput(Spec, Input, Message with { Headers = new Dictionary<string, string>() }));
    }

    [Fact]
    public void IdentityMappingStillChecksDeclaredTypes()
    {
        var input = Input with { Map = null, CorrelationId = null };
        var wire = Message with { Body = JsonSerializer.SerializeToUtf8Bytes(V["payload"]) };
        var mapped = MessagingMapper.MapInput(Spec, input, wire)!;
        Assert.Equal(wire.Id, mapped.CorrelationId);
        var sent = MessagingMapper.MapOutput(Output with { Body = null, Headers = null }, mapped with { Target = "External" })!;
        Assert.Empty(sent.Headers);
        Assert.True(JsonNode.DeepEquals(V["payload"], JsonNode.Parse(sent.Body)));
        foreach (var (field, value) in new Dictionary<string, object?>
            { ["count"] = true, ["id"] = 1, ["live"] = "false", ["extra"] = 1, ["rate"] = null })
        {
            var payload = V["payload"]!.DeepClone();
            payload[field] = JsonSerializer.SerializeToNode(value);
            Assert.Throws<FormatException>(() => MessagingMapper.MapInput(Spec, input,
                wire with { Body = JsonSerializer.SerializeToUtf8Bytes(payload) }));
        }
    }

    [Fact]
    public void NumericAndRoleBoundaries()
    {
        var vectors = JsonNode.Parse(Fixture("boundaries.json"))!;
        var spec = AorgParser.Parse(vectors["aorg"]!.GetValue<string>());
        var toml = vectors["toml"]!.GetValue<string>();
        var direct = OrgBindingsLoader.Parse(toml).Messaging.Inputs["receive"];
        var input = OrgBindingsLoader.Parse(toml + vectors["numbers"] + vectors["map"]).Messaging.Inputs["receive"];
        Assert.True(JsonNode.DeepEquals(vectors["options"], JsonSerializer.SerializeToNode(input.Options)));
        foreach (var invalid in vectors["invalidNumbers"]!.AsArray())
            Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse(toml + $"prefetch={invalid}"));
        OrgEnvelope Map(MessagingInput route, string json) =>
            MessagingMapper.MapInput(spec, route, Message with { Body = Encoding.UTF8.GetBytes(json) })!;
        foreach (var item in vectors["valid"]!.AsArray())
        {
            var payload = Map(input, item!["body"]!.GetValue<string>()).Payload;
            Assert.Equal(item["n"]!.GetValue<string>(), IngressLane.CanonicalKey(payload["n"]));
            Assert.Equal(item["value"]!.GetValue<double>(), payload["value"]);
            Assert.Equal(item["text"]!.GetValue<string>(), payload["text"]);
            Assert.Equal("Reviewer", payload["owner"]);
            Assert.Equal("Reviewer", Assert.Single(Assert.IsType<HashSet<string>>(payload["team"])));
        }
        foreach (var n in vectors["invalidIntegers"]!.AsArray())
        {
            Assert.Throws<FormatException>(() => Map(input, $$"""{"n":{{n}},"team":["Reviewer"]}"""));
            var json = $$"""{"n":{{n}},"value":1,"text":"x","owner":"Reviewer","team":[]}""";
            Assert.Throws<FormatException>(() => Map(direct, json));
            Assert.Throws<FormatException>(() => MessagingMapper.ValidatePayload(spec, spec.Messages.Single(),
                JsonSerializer.Deserialize<Dictionary<string, object?>>(json)!));
        }
        foreach (var roles in vectors["invalidRoles"]!.AsArray())
        {
            var body = roles!.DeepClone();
            body["n"] = 0;
            body["value"] = 1;
            body["text"] = "x";
            Assert.Throws<FormatException>(() => Map(direct, body.ToJsonString()));
        }
        var huge = "1" + new string('0', 400);
        Assert.Throws<FormatException>(() => Map(input, $$"""{"n":0,"value":{{huge}},"team":[]}"""));
        Assert.Throws<FormatException>(() => Map(direct,
            $$"""{"n":0,"value":{{huge}},"text":"x","owner":"Reviewer","team":[]}"""));
    }

    [Fact]
    public void RejectsInvalidPayloadsAndConfigurations()
    {
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("[inputs.unclosed"));
        foreach (var body in V["invalidBodies"]!.AsArray())
            Assert.Throws<FormatException>(() => MessagingMapper.MapInput(Spec, Input,
                Message with { Body = Encoding.UTF8.GetBytes(body!.GetValue<string>()) }));
        foreach (var edit in V["invalidEdits"]!.AsArray())
        {
            var toml = Toml.Replace(edit![0]!.GetValue<string>(), edit[1]!.GetValue<string>());
            Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse(toml).Messaging.Validate(Spec));
        }
    }

    [Theory]
    [InlineData("messaging.bus")]
    [InlineData("inputs.read")]
    [InlineData("inputs.read.map")]
    [InlineData("outputs.write")]
    [InlineData("outputs.write.body")]
    [InlineData("outputs.write.headers")]
    public void MessagingArrayTablesRetainTheirSpecificValidationError(string section)
    {
        var ex = Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse($"[[{section}]]"));
        Assert.Equal($"Invalid or duplicate messaging table [{section}].", ex.Message);
    }
}
