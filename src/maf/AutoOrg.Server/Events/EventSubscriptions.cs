using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;

namespace AutoOrg.Server;

/// <summary>What an organization may listen to, and what its owner is told about it.</summary>
internal static class EventSubscriptions
{
    /// <summary>The checked route an event's message takes. The same ones `send_work` accepts, so an event can't reach further.</summary>
    public static (McpServerToolEntry Route, JsonObject Schema) RouteOf(OrgSpec spec, string name, EventBindingEntry entry)
    {
        var routes = McpGateway.VerifiedInputs(spec);
        var matches = routes.Where(r => r.Route.Message == entry.Message && r.Route.Sender == entry.Sender && (entry.Target ?? r.Route.Target) == r.Route.Target).ToList();
        if (matches.Count == 1) return matches[0];
        throw No(name, matches.Count > 1
            ? $"{entry.Message} from {entry.Sender} goes to more than one part. Add 'target': {string.Join(" or ", matches.Select(m => m.Route.Target))}."
            : $"no checked input takes {entry.Message} from {entry.Sender}{(entry.Target is { } target ? $" to {target}" : "")}. "
                + (routes.Count > 0 ? $"This organization accepts: {string.Join("; ", routes.Select(r => $"{r.Route.Message} from {r.Route.Sender} to {r.Route.Target}"))}."
                    : "Add an `input` line to a `verify` block."));
    }

    public static void Check(OrgSpec spec, OrgBindingsConfig? bindings)
    {
        foreach (var (name, entry) in bindings?.Events ?? new Dictionary<string, EventBindingEntry>())
        {
            var schema = RouteOf(spec, name, entry).Schema;
            var fields = schema["properties"]!.AsObject().Select(p => p.Key).Where(f => f != McpGateway.IdempotencyArgument).ToList();
            if (entry.Map.Keys.FirstOrDefault(f => !fields.Contains(f)) is { } unknown)
                throw No(name, $"{entry.Message} has no field '{unknown}'. It has: {string.Join(", ", fields)}.");
            var required = (schema["required"] as JsonArray)?.Select(r => r!.GetValue<string>()) ?? [];
            if (required.Where(f => !entry.Map.ContainsKey(f)).ToList() is { Count: > 0 } missing)
                throw No(name, $"say where {string.Join(", ", missing)} of {entry.Message} come{(missing.Count == 1 ? "s" : "")} from, with map.{missing[0]} = \"<path>\".");
        }
    }

    /// <summary>Why listening can't start yet, or null.</summary>
    public static string? LiveProblem(OrgBindingsConfig? bindings, ToolConnections tools)
    {
        foreach (var (name, entry) in bindings?.Events ?? new Dictionary<string, EventBindingEntry>())
        {
            if (tools.ForSource(entry.Source) is not { } connection)
                return $"[events.{name}] listens to {Address(entry)}, which isn't connected. Connect it with connect_tool first";
            if (connection is { Status: ToolConnection.Connected, Catalog: { } catalog } && entry.Tool is { } tool && catalog.Tools.All(t => t.Name != tool))
                return $"[events.{name}] reads '{tool}', which {connection.Name} doesn't offer. It offers: {string.Join(", ", catalog.Tools.Select(t => t.Name))}";
            if (connection.Status == ToolConnection.Connected && entry.Event is not null && EventProblem(entry, connection.Events) is { } problem)
                return $"[events.{name}]: {connection.Name} {problem}";
        }
        return null;
    }

    /// <summary>Why a service can't tell about what a subscription asks for, or null.</summary>
    public static string? EventProblem(EventBindingEntry entry, IReadOnlyList<ConnectedEvent> offered)
    {
        if (offered.FirstOrDefault(e => e.Name == entry.Event) is not { } type)
            return $"doesn't tell about '{entry.Event}'. {(offered.Count == 0 ? "It tells about nothing by itself. Read a tool or resource on a timer instead." : $"It tells about: {string.Join(", ", offered.Select(e => e.Name))}.")}";
        if (!type.Pushes && !type.Polls) return $"tells about '{entry.Event}' only by calling a web address, which aorg doesn't have. Read a tool or resource on a timer instead.";
        if (PathsOf(entry).Select(path => McpEvents.Missing(type, path)).FirstOrDefault(m => m?.Never == true) is { } missing) return $"tells about '{entry.Event}', which {missing.Problem}.";
        var required = type.InputSchema is { } schema && schema.TryGetProperty("required", out var names) && names.ValueKind == JsonValueKind.Array
            ? names.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString()!) : [];
        return required.FirstOrDefault(r => !entry.Arguments.ContainsKey(r)) is { } argument ? $"needs with.{argument} for '{entry.Event}'." : null;
    }

    private static IEnumerable<string> PathsOf(EventBindingEntry entry) => entry.Map.Values.Concat(entry.Ignore.Keys);

    public static IEnumerable<ProposalPoint> Points(OrgSpec spec, OrgBindingsConfig? bindings, ToolConnections tools)
    {
        if (bindings is null || bindings.Events.Count == 0) yield break;
        foreach (var (name, entry) in bindings.Events)
        {
            var target = RouteOf(spec, name, entry).Route.Target;
            var arguments = string.Concat(entry.Arguments.Select(a => $"\n{a.Key} = {a.Value.GetRawText()}"));
            var labelled = entry.Tool is null || tools.ForSource(entry.Source)?.Catalog?.Tools.FirstOrDefault(t => t.Name == entry.Tool)?.Annotations?.ReadOnlyHint == true;
            if (entry.Event is not null)
            {
                yield return new("warning", $"Is told about {entry.Event} as it happens, without asking you, and sends each one to {target}. If the service keeps no past events, those from while it isn't connected are lost.",
                    $"{(entry.Source.Url is null ? "Keeps running on this computer: " : "Stays connected to ")}{Address(entry)}{arguments}");
                if (tools.ForSource(entry.Source)?.Events.FirstOrDefault(e => e.Name == entry.Event) is { } type
                    && PathsOf(entry).Distinct().Where(path => McpEvents.Missing(type, path) is not null).ToList() is { Count: > 0 } unlisted)
                    yield return new("warning", $"The service doesn't list {string.Join(", ", unlisted)} in {entry.Event}, so it may never be there.");
            }
            else yield return new(labelled ? "warning" : "danger",
                $"Reads {entry.Reads} {Often(entry.Every)} without asking you, and sends {(entry.ComparesWholeResult ? "the result to " : "each new item to ")}{target}{(entry.ComparesWholeResult ? " when it changes" : "")}."
                    + (labelled ? "" : $" The service doesn't say that {entry.Tool} only reads."),
                $"{(entry.Source.Url is null ? "Runs on this computer: " : "Connects to ")}{Address(entry)}{arguments}");
            if (bindings.ToolBindings.Where(t => SameSource(t.Value, entry.Source)).Select(t => t.Key).ToList() is { Count: > 0 } acts)
                yield return new("warning", $"It also uses {string.Join(", ", acts)} at the same service, so something it does there could come back to it as new. It stops listening after {entry.MaxPerHour} messages in an hour.");
        }
        if (spec.Agents.Count > 0)
            yield return new("warning", $"What it hears is written by others, and can reach its AI agents: {string.Join(", ", spec.Agents.Select(a => a.Name))}.");
    }

    public static bool SameSource(ToolBindingEntry a, ToolBindingEntry b)
        => a.Url is not null ? b.Url is not null && a.Url.TrimEnd('/') == b.Url.TrimEnd('/') : b.Url is null && a.Command is not null && a.Command == b.Command && (a.Args ?? []).SequenceEqual(b.Args ?? []);

    public static string Address(EventBindingEntry entry) => entry.Source.Url ?? string.Join(' ', new[] { entry.Source.Command! }.Concat(entry.Source.Args ?? []));

    public static string Often(EventBindingEntry entry) => entry.Event is not null ? "as it happens" : Often(entry.Every);

    private static string Often(TimeSpan every)
    {
        var (count, unit) = every.TotalDays >= 1 && every.TotalDays % 1 == 0 ? ((int)every.TotalDays, "day")
            : every.TotalHours >= 1 && every.TotalHours % 1 == 0 ? ((int)every.TotalHours, "hour") : ((int)every.TotalMinutes, "minute");
        return count == 1 ? $"every {unit}" : $"every {count} {unit}s";
    }

    private static OrgBindingsValidationException No(string name, string what) => new($"[events.{name}]: {what}");
}
