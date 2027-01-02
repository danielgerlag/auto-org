using System.Diagnostics.CodeAnalysis;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public sealed record ModelTierBinding(
    string Deployment,
    string Protocol = "",
    string Provider = "foundry",
    string? ReasoningEffort = null,
    IReadOnlyList<string>? AllowBuiltinTools = null,
    string? SystemMessageMode = null,
    double InputUsdPer1M = 0.0,
    double OutputUsdPer1M = 0.0,
    double CachedInputUsdPer1M = 0.0,
    string? BackendProvider = null);

public sealed record DecisionTierBinding(
    string Deployment,
    string Mode = "",
    string Provider = "foundry",
    double InputUsdPer1M = 0.0,
    double OutputUsdPer1M = 0.0);

/// <summary>
/// Provider-neutral runtime bindings. Model vendors read their own section from <see cref="Providers"/>
/// (<c>foundry</c>, <c>bedrock</c>, …). This type does not know what those keys mean.
/// </summary>
public sealed record OrgRuntimeConfig(
    IReadOnlyDictionary<string, ModelTierBinding> ModelTiers,
    IReadOnlyDictionary<string, DecisionTierBinding> DecisionTiers,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? Providers = null,
    IReadOnlyDictionary<string, double>? TunableOverrides = null,
    IReadOnlyDictionary<string, MemoryBindingEntry>? MemoryBindings = null,
    string? BaseDirectory = null,
    ThreadStoreBindingEntry? ThreadBinding = null,
    IReadOnlyDictionary<string, ToolBindingEntry>? ToolBindings = null,
    IReadOnlyDictionary<string, SkillBindingEntry>? SkillBindings = null,
    CopilotBindingEntry? CopilotBinding = null,
    CompactionBindingEntry? ThreadCompaction = null,
    IReadOnlyDictionary<string, CompactionBindingEntry>? AgentCompactions = null,
    ActorStoreBindingEntry? ActorBinding = null,
    CheckpointerBindingEntry? CheckpointerBinding = null,
    TelemetryBindingEntry? TelemetryBinding = null,
    ShadowBindingEntry? ShadowBinding = null,
    IReadOnlyDictionary<string, ExternBindingEntry>? ExternBindings = null,
    ServerBindingEntry? ServerBinding = null,
    IngressBindingEntry? IngressBinding = null,
    DeliveryBindingEntry? DeliveryBinding = null,
    FileStoreBindingEntry? FileBinding = null,
    SandboxBindingEntry? SandboxBinding = null,
    IReadOnlyDictionary<string, AgentSandboxBindingEntry>? AgentSandboxBindings = null,
    McpServerBindingEntry? McpServerBinding = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public RuntimeProviders? Plugins { get; init; }
    public MessagingBindings? Messaging { get; init; }

    /// <summary>
    /// When true (default), an agent's <c>emit_*</c> tool pins every outbound <c>Id</c> field to the
    /// same-named, non-empty field of the inbound message: omitted values are filled in and a different
    /// value is rejected back to the model. Matches the pinned agent emits the model checker assumes.
    /// </summary>
    public bool PinAgentCorrelationKeys { get; init; } = true;

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ProviderSettings =>
        Providers ?? new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

    public string? ProviderValue(string provider, string key)
    {
        if (ProviderSettings.TryGetValue(provider, out var section)
            && section.TryGetValue(key, out var value)
            && !string.IsNullOrWhiteSpace(value)
            && !value.Contains("${", StringComparison.Ordinal))
            return value;
        return null;
    }

    public OrgRuntimeConfig WithProviderValue(string provider, string key, string value)
    {
        var providers = new Dictionary<string, IReadOnlyDictionary<string, string>>(ProviderSettings, StringComparer.OrdinalIgnoreCase);
        var section = providers.TryGetValue(provider, out var existing)
            ? new Dictionary<string, string>(existing, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        section[key] = value;
        providers[provider] = section;
        return this with { Providers = providers };
    }

    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Section(
        string provider, params (string Key, string Value)[] pairs)
    {
        var section = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in pairs)
            section[key] = value;
        return new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
        {
            [provider] = section
        };
    }

    public bool TryResolveModelTier(string? tierName, [NotNullWhen(true)] out ModelTierBinding? binding)
    {
        if (!string.IsNullOrWhiteSpace(tierName) && ModelTiers.TryGetValue(tierName, out binding))
            return true;
        if (ModelTiers.TryGetValue("*", out binding))
            return true;
        if (ModelTiers.TryGetValue("default", out binding))
            return true;
        if (ModelTiers.TryGetValue("default-llm", out binding))
            return true;
        binding = null;
        return false;
    }

    public bool TryResolveDecisionTier(string? tierName, [NotNullWhen(true)] out DecisionTierBinding? binding)
    {
        if (!string.IsNullOrWhiteSpace(tierName) && DecisionTiers.TryGetValue(tierName, out binding))
            return true;
        if (DecisionTiers.TryGetValue("*", out binding))
            return true;
        if (DecisionTiers.TryGetValue("default", out binding))
            return true;
        if (DecisionTiers.TryGetValue("default-judge", out binding))
            return true;
        binding = null;
        return false;
    }

    public CompactionBindingEntry? ResolveCompaction(string agentName)
    {
        if (AgentCompactions is not null && AgentCompactions.TryGetValue(agentName, out var perAgent))
            return perAgent;
        return ThreadCompaction;
    }

    public AgentSandboxBindingEntry? ResolveAgentSandboxBinding(string agentName)
    {
        if (AgentSandboxBindings is null || SandboxBinding is null) return null;
        return AgentSandboxBindings.TryGetValue(agentName, out var binding) && !string.IsNullOrWhiteSpace(binding.SandboxProfile)
            ? binding
            : null;
    }

    public SandboxProfileEntry? ResolveSandboxProfile(string agentName)
    {
        var binding = ResolveAgentSandboxBinding(agentName);
        if (binding is null || SandboxBinding is null || string.IsNullOrWhiteSpace(binding.SandboxProfile))
            return null;
        return SandboxBinding.ProfileMap.TryGetValue(binding.SandboxProfile, out var profile) ? profile : null;
    }

    public SandboxProfileEntry? ResolveToolSandboxProfile(ToolBindingEntry tool)
    {
        if (SandboxBinding is null) return null;
        var profileName = OrgBindingsLoader.ResolveEffectiveToolSandboxProfileName(tool, AgentSandboxBindings);
        if (string.IsNullOrWhiteSpace(profileName)) return null;
        return SandboxBinding.ProfileMap.TryGetValue(profileName, out var profile) ? profile : null;
    }

    public static OrgRuntimeConfig FromBindingsFile(string tomlPath, OrgSpec spec)
    {
        var parsed = OrgBindingsLoader.LoadFile(tomlPath);
        return FromParsed(parsed, spec, Path.GetDirectoryName(Path.GetFullPath(tomlPath)));
    }

    public static OrgRuntimeConfig FromParsed(OrgBindingsConfig parsed, OrgSpec spec, string? baseDirectory)
    {
        OrgBindingsLoader.ValidateAgainstSpec(parsed, spec);
        return FromBindings(parsed, baseDirectory);
    }

    // Package preflight needs the same provider selection without requiring an organization.
    internal static OrgRuntimeConfig FromBindings(OrgBindingsConfig parsed, string? baseDirectory)
    {
        return new OrgRuntimeConfig(
            ModelTiers: parsed.ModelTiers.ToDictionary(
                kv => kv.Key,
                kv => new ModelTierBinding(
                    kv.Value.Deployment,
                    kv.Value.Protocol,
                    kv.Value.Provider,
                    kv.Value.ReasoningEffort,
                    kv.Value.AllowBuiltinTools,
                    kv.Value.SystemMessageMode,
                    kv.Value.InputUsdPer1M,
                    kv.Value.OutputUsdPer1M,
                    kv.Value.CachedInputUsdPer1M,
                    kv.Value.BackendProvider),
                StringComparer.Ordinal),
            DecisionTiers: parsed.DecisionTiers.ToDictionary(
                kv => kv.Key,
                kv => new DecisionTierBinding(kv.Value.Deployment, kv.Value.Mode, kv.Value.Provider, kv.Value.InputUsdPer1M, kv.Value.OutputUsdPer1M),
                StringComparer.Ordinal),
            Providers: parsed.Providers,
            TunableOverrides: parsed.Tunables.Count > 0 ? parsed.Tunables : null,
            MemoryBindings: parsed.MemoryBindings.Count > 0 ? parsed.MemoryBindings : null,
            BaseDirectory: baseDirectory,
            ThreadBinding: parsed.Threads,
            ToolBindings: parsed.ToolBindings.Count > 0 ? parsed.ToolBindings : null,
            SkillBindings: parsed.SkillBindings.Count > 0 ? parsed.SkillBindings : null,
            CopilotBinding: parsed.Copilot,
            ThreadCompaction: parsed.ThreadCompaction,
            AgentCompactions: parsed.AgentCompactionBindings.Count > 0 ? parsed.AgentCompactionBindings : null,
            ActorBinding: parsed.Actors,
            CheckpointerBinding: parsed.Checkpointer,
            TelemetryBinding: parsed.Telemetry,
            ShadowBinding: parsed.Shadow,
            ExternBindings: parsed.ExternBindings.Count > 0 ? parsed.ExternBindings : null,
            ServerBinding: parsed.Server,
            IngressBinding: parsed.Ingress,
            DeliveryBinding: parsed.Delivery,
            FileBinding: parsed.Files,
            SandboxBinding: parsed.Sandboxes,
            AgentSandboxBindings: parsed.AgentSandboxBindings.Count > 0 ? parsed.AgentSandboxBindings : null,
            McpServerBinding: parsed.McpServer) { Messaging = parsed.Messaging.Connections.Count == 0 ? null : parsed.Messaging };
    }
}

public sealed record JudgeExecutionResult(
    Dictionary<string, object?> JudgmentValue,
    long LatencyMs,
    int InputTokens,
    int OutputTokens,
    string RawTelemetrySummary);
