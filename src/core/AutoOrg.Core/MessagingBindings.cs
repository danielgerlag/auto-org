using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoOrg.Core;

public sealed record MessagingBindings(
    IReadOnlyDictionary<string, MessagingConnection> Connections,
    IReadOnlyDictionary<string, MessagingInput> Inputs,
    IReadOnlyDictionary<string, MessagingOutput> Outputs)
{
    public static MessagingBindings Empty { get; } = new(
        new Dictionary<string, MessagingConnection>().AsReadOnly(),
        new Dictionary<string, MessagingInput>().AsReadOnly(),
        new Dictionary<string, MessagingOutput>().AsReadOnly());

    public void Validate(OrgSpec spec)
    {
        foreach (var input in Inputs.Values) ValidateInput(spec, input);
        foreach (var output in Outputs.Values)
        {
            var msg = Declaration(spec, output.Message);
            void Check(string? path)
            {
                if (path?.StartsWith("payload.", StringComparison.Ordinal) == true &&
                    !msg.Fields.Any(f => f.Name == path.Split('.')[1]))
                    throw new OrgBindingsValidationException($"Unknown field in [outputs.{output.Name}]: {path}.");
            }
            Check(output.Key?.Path);
            Check(output.Filter?.Path);
            foreach (var value in output.Body?.Values ?? []) Check(value.Path);
            foreach (var value in output.Headers?.Values ?? []) Check(value.Path);
        }
    }

    private static MsgDecl Declaration(OrgSpec spec, string message) =>
        spec.Messages.FirstOrDefault(m => m.Name == message)
        ?? throw new OrgBindingsValidationException($"Unknown messaging message '{message}'.");

    internal static MsgDecl ValidateInput(OrgSpec spec, MessagingInput input)
    {
        var msg = Declaration(spec, input.Message);
        if (!ExternalIngressGuard.Validate(spec, input.Sender, input.Message, out var error)
            || !ExternalIngressGuard.ValidateTarget(spec, input.Target, out error)
            || !ExternalIngressGuard.ValidateRoute(spec, input.Target, input.Sender, input.Message, out error))
            throw new OrgBindingsValidationException($"[inputs.{input.Name}] {error}");
        if (input.Map is { } map)
        {
            foreach (var key in map.Keys)
                if (!msg.Fields.Any(f => f.Name == key))
                    throw new OrgBindingsValidationException($"Unknown field '{key}' in [inputs.{input.Name}.map].");
            foreach (var f in msg.Fields)
                if (!map.ContainsKey(f.Name) && !OrgFile.IsOptionalType(f.TypeName))
                    throw new OrgBindingsValidationException($"Missing field '{f.Name}' in [inputs.{input.Name}.map].");
        }
        return msg;
    }
}

internal sealed class MessagingTables
{
    private readonly Dictionary<string, Dictionary<string, object>> tables = new(StringComparer.Ordinal);

    public static bool Owns(string section) => section is "messaging" or "inputs" or "outputs"
        || section.StartsWith("messaging.", StringComparison.Ordinal)
        || section.StartsWith("inputs.", StringComparison.Ordinal)
        || section.StartsWith("outputs.", StringComparison.Ordinal);

    public void Add(string section, bool array, Dictionary<string, string> raw, Func<string, JsonElement?> parse)
    {
        if (array || tables.ContainsKey(section) ||
            !Regex.IsMatch(section, @"\A(?:messaging\.[\w-]+|inputs\.[\w-]+(?:\.map)?|outputs\.[\w-]+(?:\.body|\.headers)?)\z"))
            throw new OrgBindingsValidationException($"Invalid or duplicate messaging table [{section}].");
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (key, text) in raw)
        {
            if (!Regex.IsMatch(key, @"\A[\w-]+(?:\.[\w-]+)*\z") ||
                parse(text) is not { } json || OrgValueTypes.FromJson(json) is not { } value)
                throw new OrgBindingsValidationException($"Invalid TOML value for [{section}].{key}.");
            values.Add(key, value);
        }
        tables.Add(section, values);
    }

    public MessagingBindings Build()
    {
        if (tables.Count == 0) return MessagingBindings.Empty;
        var connections = new Dictionary<string, MessagingConnection>();
        var inputs = new Dictionary<string, MessagingInput>();
        var outputs = new Dictionary<string, MessagingOutput>();
        foreach (var (section, props) in tables)
        {
            var parts = section.Split('.');
            if (parts.Length == 3)
            {
                if (!tables.ContainsKey($"{parts[0]}.{parts[1]}"))
                    throw new OrgBindingsValidationException($"Missing parent of [{section}].");
                continue;
            }
            var name = parts[1];
            bool incoming = parts[0] == "inputs";
            OrgBindingsValidationException Bad(string key) => new($"Invalid or missing [{section}].{key}.");
            string Required(string key) => props.Remove(key, out var item) && item is string s && !string.IsNullOrWhiteSpace(s)
                ? s : throw Bad(key);
            IReadOnlyDictionary<string, string> Options() => props.ToDictionary(p => p.Key, p =>
                p.Key is "map" or "body" or "headers" or "filter" or "correlation_id" or "key" or "target" or "sender"
                    ? throw Bad(p.Key) : Scalar(p.Value) ? Text(p.Value) : throw Bad(p.Key)).AsReadOnly();
            string Path(string key, object? raw)
            {
                if (raw is not string path || !Regex.IsMatch(path, @"\A[\w-]+(?:\.[\w-]+)*\z")) throw Bad(key);
                var root = path.Split('.')[0];
                if (incoming ? root == "body" || root is "headers" or "metadata" && path.Contains('.')
                    : root == "payload" || path is "envelope.id" or "envelope.correlation_id" or "envelope.sender"
                        or "envelope.target" or "envelope.message" or "envelope.root_envelope_id")
                    return path;
                throw Bad(key);
            }
            MessageValue Value(string key, object? raw)
            {
                if (raw is string) return new(Path(key, raw));
                if (raw is not Dictionary<string, object?> rule) throw Bad(key);
                if (rule.Count == 1 && rule.TryGetValue("literal", out var literal) && Scalar(literal))
                    return new(null, literal);
                if (rule.Keys.Any(k => k is not ("path" or "default" or "convert")) ||
                    rule.TryGetValue("convert", out var conversion) && conversion is not ("int" or "float" or "bool" or "string") ||
                    rule.TryGetValue("default", out var fallback) && !Scalar(fallback)) throw Bad(key);
                return new(Path(key, rule.GetValueOrDefault("path")), Convert: rule.GetValueOrDefault("convert") as string,
                    Default: rule.GetValueOrDefault("default"));
            }
            MessageValue? Optional(string key) => props.Remove(key, out var raw) ? Value(key, raw) : null;
            IReadOnlyDictionary<string, MessageValue>? Fields(string group)
            {
                if (!tables.TryGetValue($"{section}.{group}", out var fields)) return null;
                foreach (var key in fields.Keys)
                {
                    if (!Regex.IsMatch(key, @"\A[\w-]+(?:\.[\w-]+)*\z") || group == "map" && key.Contains('.'))
                        throw Bad($"{group}.{key}");
                    if (group == "body")
                        for (int i = key.IndexOf('.'); i >= 0; i = key.IndexOf('.', i + 1))
                            if (fields.ContainsKey(key[..i])) throw Bad($"{group}.{key}");
                }
                return fields.ToDictionary(p => p.Key, p => Value($"{group}.{p.Key}", p.Value)).AsReadOnly();
            }
            if (parts[0] == "messaging")
            {
                connections.Add(name, new(name, Required("provider"), Options()));
                continue;
            }
            string connection = Required("connection"), message = Required("message");
            if (!tables.ContainsKey($"messaging.{connection}")) throw Bad("connection");
            MessageFilter? filter = null;
            if (props.Remove("filter", out var raw))
            {
                if (raw is not Dictionary<string, object?> f || f.Count != 2 ||
                    !f.TryGetValue("equals", out var expected) || !Scalar(expected)) throw Bad("filter");
                filter = new(Path("filter", f.GetValueOrDefault("path")), expected!);
            }
            if (incoming)
            {
                var target = Required("target");
                var sender = props.ContainsKey("sender") ? Required("sender") : "External";
                var correlation = Optional("correlation_id");
                inputs.Add(name, new(name, connection, message, target, sender, Options(), Fields("map"), correlation, filter));
            }
            else
            {
                var key = Optional("key");
                outputs.Add(name, new(name, connection, message, Options(), Fields("body"), Fields("headers"), key, filter));
            }
        }
        return new(connections.AsReadOnly(), inputs.AsReadOnly(), outputs.AsReadOnly());
    }

    private static bool Scalar(object? value) => value is string or bool or int or long || value is double d && double.IsFinite(d);

    internal static string Text(object value)
    {
        if (value is JsonElement { ValueKind: JsonValueKind.Number } number) value = number.GetDouble();
        return Scalar(value) ? IngressLane.CanonicalKey(value)!
            : throw new FormatException("A messaging string requires a finite JSON scalar.");
    }
}
