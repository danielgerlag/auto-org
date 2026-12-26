using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.GitHubCopilot;
using AutoOrg.Runtime.OpenRouter;

namespace AutoOrg.Server;

/// <summary>
/// What an organization on a server for several people may be bound to: services on the public internet, and nothing of the
/// server's own. This lists what is allowed, so a kind of binding added later is refused until somebody adds it here. It is
/// checked when bindings arrive and again when the organization starts.
/// </summary>
internal static class HostedBindings
{
    private static readonly string[] ModelProviders = [OpenRouterProviders.Name, GitHubCopilotProviders.Name];

    public static void Check(OrgBindingsConfig bindings, OutboundHttp outbound)
    {
        var refused = new (string Section, bool Present)[]
        {
            ("[memories]", bindings.MemoryBindings.Count > 0), ("[skills]", bindings.SkillBindings.Count > 0), ("[copilot]", bindings.Copilot is not null),
            ("[telemetry]", bindings.Telemetry is not null), ("[shadow]", bindings.Shadow is not null), ("[delivery]", bindings.Delivery is not null),
            ("[sandboxes]", bindings.Sandboxes is not null), ("[agents] sandboxes", bindings.AgentSandboxBindings.Count > 0)
        }.Where(s => s.Present).Select(s => s.Section).ToList();
        if (refused.Count > 0) throw No($"{string.Join(", ", refused)} can't be set on this server.");

        foreach (var (name, tool) in bindings.ToolBindings)
        {
            var where = $"[tools.{name}]";
            var mcp = Is(tool.Backend, "mcp");
            if (!mcp && !Is(tool.Backend, "http")) throw No($"{where} uses the backend '{tool.Backend}'. On this server a tool is a web service: use `http` or `mcp` with a url.");
            if (tool.UsesSandbox || tool.Command is not null || tool.Args is { Count: > 0 } || tool.Env is { Count: > 0 } || tool.WorkingDirectory is not null
                || tool.Subcommands is { Count: > 0 } || (tool.Transport is { } transport && !Is(transport, "http") && !Is(transport, "streamable_http")))
                throw No($"{where} runs a program. This server doesn't run programs for organizations: use a url.");
            Address(where, tool.Url, outbound);
            if (!mcp)
                foreach (var target in (tool.OpMap ?? new Dictionary<string, string>()).Values.Where(t => t.Contains("://", StringComparison.Ordinal))) Address(where, target, outbound);
        }
        foreach (var (name, listened) in bindings.Events)
        {
            if (listened.Source.Url is null) throw No($"[events.{name}] runs a program. This server doesn't run programs for organizations: use a url.");
            Address($"[events.{name}]", listened.Source.Url, outbound);
        }
        foreach (var (name, function) in bindings.ExternBindings)
        {
            if (!Is(function.Backend, "http") || function.ModulePath is not null) throw No($"[externs.{name}] must be a web service on this server: use the backend `http` with a url.");
            Address($"[externs.{name}]", function.Url, outbound);
        }
        foreach (var (name, settings) in bindings.Providers)
        {
            RequireProvider($"[{name}]", name);
            if (string.IsNullOrWhiteSpace(settings.GetValueOrDefault("api_key"))) throw No($"[{name}] needs its own api_key. Store it as a secret and use ${{secret:name}}.");
            foreach (var key in new[] { "endpoint", "base_url" })
                if (settings.TryGetValue(key, out var address)) Address($"[{name}] {key}", address, outbound);
        }
        foreach (var (name, tier) in bindings.ModelTiers) RequireProvider($"[models.tiers.{name}]", tier.Provider);
        foreach (var (name, tier) in bindings.DecisionTiers) RequireProvider($"[decisions.tiers.{name}]", tier.Provider);
    }

    /// <summary>A tier that names a provider nobody gave a key for has no model, rather than whatever key the server's environment holds.</summary>
    public static OrgBindingsConfig WithoutServerKeys(OrgBindingsConfig config)
    {
        bool HasKey(string provider) => provider == UnconnectedModelDriver.Provider || config.ProviderValue(provider, "api_key") is not null;
        return config with
        {
            ModelTiers = config.ModelTiers.ToDictionary(t => t.Key, t => HasKey(t.Value.Provider) ? t.Value : new("none", Provider: UnconnectedModelDriver.Provider), StringComparer.Ordinal),
            DecisionTiers = config.DecisionTiers.ToDictionary(t => t.Key, t => HasKey(t.Value.Provider) ? t.Value : new("none", Provider: UnconnectedModelDriver.Provider), StringComparer.Ordinal)
        };
    }

    /// <summary>The only adapters a hosted organization gets. All of them connect through <paramref name="outbound"/>.</summary>
    public static IEnumerable<IOrgToolAdapter> Tools(OrgRuntimeConfig config, OutboundHttp outbound, Func<string, ToolBindingEntry, IOrgToolAdapter> mcp)
        => (config.ToolBindings ?? new Dictionary<string, ToolBindingEntry>()).Select(t => t.Value.Backend.ToLowerInvariant() switch
        {
            "http" => new HttpToolAdapter(t.Key, t.Value, outbound.Create(TimeSpan.FromSeconds(Math.Clamp(t.Value.TimeoutSeconds, 1, 300)))),
            "mcp" => mcp(t.Key, t.Value),
            var other => throw No($"[tools.{t.Key}] uses the backend '{other}', which isn't available on this server.")
        });

    public static IOrgExternDispatcher? Externs(OrgRuntimeConfig config, OutboundHttp outbound)
        => config.ExternBindings is { Count: > 0 } externs ? new HttpExternDispatcher(externs, outbound.Create(TimeSpan.FromMinutes(5))) : null;

    private static bool Is(string? value, string expected) => string.Equals(value?.Trim(), expected, StringComparison.OrdinalIgnoreCase);

    private static void RequireProvider(string where, string provider)
    {
        if (!ModelProviders.Contains(provider, StringComparer.OrdinalIgnoreCase))
            throw No($"{where} uses the model provider '{provider}'. This server offers {string.Join(" and ", ModelProviders)}. Leave model settings out to use the connected model.");
    }

    private static void Address(string where, string? address, OutboundHttp outbound)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)) throw No($"{where} needs the full web address of a service, starting with https://.");
        try { outbound.Check(uri); }
        catch (InvalidOperationException ex) { throw No($"{where}: {ex.Message}"); }
    }

    private static OrgBindingsValidationException No(string message) => new(message);
}
