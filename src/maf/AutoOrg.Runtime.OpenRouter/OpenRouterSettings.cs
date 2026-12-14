using AutoOrg.Runtime;

namespace AutoOrg.Runtime.OpenRouter;

public static class OpenRouterProviders
{
    public const string Name = "openrouter";
    public const string DefaultEndpoint = "https://openrouter.ai/api/v1";
    public const string ChatProtocol = "chat_completions";
    public const string DefaultJudgeMode = "calibrated_logprobs";
    public const string ConstrainedTokenMode = "constrained_token";

    public static bool IsOpenRouter(string? provider)
        => string.Equals(provider?.Trim(), Name, StringComparison.OrdinalIgnoreCase);

    public static bool IsSupportedProtocol(string? protocol)
        => string.IsNullOrWhiteSpace(protocol)
           || string.Equals(protocol.Trim(), ChatProtocol, StringComparison.OrdinalIgnoreCase);

    public static bool IsSupportedJudgeMode(string? mode)
        => string.IsNullOrWhiteSpace(mode)
           || string.Equals(mode.Trim(), DefaultJudgeMode, StringComparison.OrdinalIgnoreCase)
           || string.Equals(mode.Trim(), ConstrainedTokenMode, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Resolved <c>[openrouter]</c> settings from TOML bindings and standard OpenRouter env vars.</summary>
public sealed record OpenRouterSettings(
    string ApiKey,
    string Endpoint,
    string? SiteUrl,
    string? AppName)
{
    public static OpenRouterSettings FromConfig(OrgRuntimeConfig config)
    {
        var apiKey = First(
            config.ProviderValue(OpenRouterProviders.Name, "api_key"),
            Environment.GetEnvironmentVariable("OPENROUTER_API_KEY"));
        var endpoint = First(
            config.ProviderValue(OpenRouterProviders.Name, "endpoint"),
            config.ProviderValue(OpenRouterProviders.Name, "base_url"),
            Environment.GetEnvironmentVariable("OPENROUTER_BASE_URL"),
            OpenRouterProviders.DefaultEndpoint).TrimEnd('/');
        var siteUrl = First(
            config.ProviderValue(OpenRouterProviders.Name, "site_url"),
            config.ProviderValue(OpenRouterProviders.Name, "http_referer"),
            Environment.GetEnvironmentVariable("OPENROUTER_SITE_URL"));
        var appName = First(
            config.ProviderValue(OpenRouterProviders.Name, "app_name"),
            config.ProviderValue(OpenRouterProviders.Name, "x_title"),
            Environment.GetEnvironmentVariable("OPENROUTER_APP_NAME"),
            "auto-org");

        return new OpenRouterSettings(
            ApiKey: apiKey,
            Endpoint: endpoint,
            SiteUrl: siteUrl.Length == 0 ? null : siteUrl,
            AppName: appName.Length == 0 ? null : appName);
    }

    private static string First(params string?[] values)
    {
        foreach (var value in values)
        {
            var cleaned = Clean(value);
            if (cleaned.Length > 0) return cleaned;
        }
        return "";
    }

    private static string Clean(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0 || text.Contains("${", StringComparison.Ordinal)) return "";
        return text;
    }
}
