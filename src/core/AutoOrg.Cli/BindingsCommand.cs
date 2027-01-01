using System.Text.Json;
using System.Text.Json.Serialization;
using AutoOrg.Core;

namespace AutoOrg.Cli;

internal static class BindingsCommand
{
    internal const string Arguments = "test <spec.aorg|bundle.orgir.json> (--input NAME | --output NAME) --bindings FILE --fixture FILE";
    internal const string Usage = "aorg bindings " + Arguments +
        "\n  Test a messaging mapping offline. Supply JSON {id, body, headers?, metadata?, key?} for input" +
        "\n  or {envelopeId, correlationId, sender, target, msgType, payload, rootEnvelopeId?} for output.";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true
    };

    private sealed record InputFixture(string Id, JsonElement Body, Dictionary<string, string>? Headers = null,
        Dictionary<string, string>? Metadata = null, string? Key = null);

    internal static int Run(string[] args, TextWriter stdout)
    {
        if (args is not ["test", var path, ..] || path.StartsWith('-') || args.Length % 2 != 0)
            throw new ArgumentException(Usage);

        var options = new Dictionary<string, string>();
        for (int i = 2; i < args.Length; i += 2)
            if (!args[i].StartsWith("--") || !options.TryAdd(args[i], args[i + 1]))
                throw new ArgumentException(Usage);
        if (!options.TryGetValue("--bindings", out var file) || !options.TryGetValue("--fixture", out var fixture))
            throw new ArgumentException(Usage);
        if (options.ContainsKey("--input") == options.ContainsKey("--output"))
            throw new ArgumentException("Choose exactly one direction: --input NAME | --output NAME.");

        var spec = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? OrgBundle.FromManifestJson(File.ReadAllText(path), ProofPolicy.DevBfs, ProofTrustOptions.None).Spec
            : AorgParser.ParseFile(path);
        var toml = File.ReadAllText(file);
        OrgBindingsConfig config;
        try { config = OrgBindingsLoader.ParseRaw(toml); }
        catch (Exception ex) when (ex is OrgBindingsValidationException or FormatException or OverflowException or ArgumentException)
        {
            // Parser errors can quote raw connection settings.
            throw new ArgumentException($"Invalid bindings in '{file}'. Check TOML sections and values.");
        }

        var bindings = config.Messaging;
        bindings.Validate(spec);
        object result;
        if (options.TryGetValue("--input", out var name))
        {
            if (!bindings.Inputs.TryGetValue(name, out var input))
                throw new ArgumentException($"Unknown messaging input '{name}'.");
            var data = Read<InputFixture>(fixture);
            if (string.IsNullOrWhiteSpace(data.Id) || data.Headers?.Values.Any(v => v is null) == true ||
                data.Metadata?.Values.Any(v => v is null) == true)
                throw new ArgumentException("Expected a nonempty id and string values in headers and metadata.");
            var message = new BrokerMessage(data.Id, JsonSerializer.SerializeToUtf8Bytes(data.Body),
                data.Headers ?? [], data.Metadata ?? [], data.Key);
            var envelope = MessagingMapper.MapInput(spec, input, message);
            result = new { filtered = envelope is null, envelope };
        }
        else
        {
            name = options["--output"];
            if (!bindings.Outputs.TryGetValue(name, out var output))
                throw new ArgumentException($"Unknown messaging output '{name}'.");
            var envelope = Read<OrgEnvelope>(fixture);
            if (envelope.MsgType != output.Message)
                throw new ArgumentException($"Expected msgType '{output.Message}' for output '{name}'.");
            if (envelope.Target != ExternalIngressGuard.ExternalTarget)
                throw new ArgumentException("An outbound fixture must target 'External'.");
            if (string.IsNullOrWhiteSpace(envelope.CorrelationId) || string.IsNullOrWhiteSpace(envelope.Sender))
                throw new ArgumentException("Expected nonempty correlationId and sender.");
            var declaration = spec.Messages.Single(m => m.Name == envelope.MsgType);
            var payload = MessagingMapper.ValidatePayload(spec, declaration, envelope.Payload);
            var message = MessagingMapper.MapOutput(output, envelope with { Payload = payload });
            result = new
            {
                filtered = message is null,
                message = message is null ? null : new
                {
                    message.Id, body = JsonSerializer.Deserialize<JsonElement>(message.Body),
                    message.Headers, message.Metadata, message.Key
                }
            };
        }
        stdout.WriteLine(JsonSerializer.Serialize(result, Json));
        return 0;
    }

    private static T Read<T>(string path) where T : class =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? throw new JsonException("Expected a JSON fixture object.");
}
