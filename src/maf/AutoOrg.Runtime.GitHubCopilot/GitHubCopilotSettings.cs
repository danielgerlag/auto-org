using AutoOrg.Runtime;

namespace AutoOrg.Runtime.GitHubCopilot;

public static class GitHubCopilotProviders
{
    public const string Name = "github_copilot";
    public const string DefaultEndpoint = "https://api.githubcopilot.com";
    public const string DefaultIntegrationId = "copilot-developer-cli";

    public static bool IsGitHubCopilot(string? provider)
        => string.Equals(provider?.Trim(), Name, StringComparison.OrdinalIgnoreCase);

    public static string EffectiveProtocol(string? protocol)
        => string.IsNullOrWhiteSpace(protocol) ? "chat_completions" : protocol.Trim().ToLowerInvariant();
}

/// <summary>Direct model API settings. The bearer token must already be authorized for Copilot requests.</summary>
public sealed record GitHubCopilotSettings(string ApiKey, string Endpoint, string IntegrationId)
{
    public static GitHubCopilotSettings FromConfig(OrgRuntimeConfig config) => new(
        First(config.ProviderValue(GitHubCopilotProviders.Name, "api_key"),
            Environment.GetEnvironmentVariable("GITHUB_COPILOT_TOKEN")),
        First(config.ProviderValue(GitHubCopilotProviders.Name, "endpoint"),
            GitHubCopilotProviders.DefaultEndpoint).TrimEnd('/'),
        First(config.ProviderValue(GitHubCopilotProviders.Name, "integration_id"),
            GitHubCopilotProviders.DefaultIntegrationId));

    private static string First(params string?[] values)
        => values.Select(v => v?.Trim())
            .FirstOrDefault(v => !string.IsNullOrEmpty(v) && !v.Contains("${", StringComparison.Ordinal)) ?? "";
}
