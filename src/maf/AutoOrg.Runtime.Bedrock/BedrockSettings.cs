using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Runtime.Bedrock;

/// <summary>How the Bedrock client authenticates.</summary>
public enum BedrockAuthMethod
{
    /// <summary>AWS Signature Version 4 with credentials from the AWS SDK chain or a named profile.</summary>
    SigV4,

    /// <summary>An Amazon Bedrock API key sent as a bearer token.</summary>
    ApiKey
}

/// <summary>
/// Resolved <c>[bedrock]</c> settings.
/// <para>
/// Authentication precedence: <c>[bedrock].api_key</c>, then <c>AWS_BEARER_TOKEN_BEDROCK</c>, then SigV4 with
/// <c>[bedrock].profile</c> or the default AWS credential chain. When an API key is found, the profile and the
/// credential chain are not used.
/// </para>
/// </summary>
public sealed record BedrockSettings(
    string Region,
    string? Profile,
    string? EndpointUrl,
    string? ApiKey = null,
    string? RetryMode = null,
    int? MaxRetries = null)
{
    public const string ApiKeyEnvironmentVariable = "AWS_BEARER_TOKEN_BEDROCK";

    public BedrockAuthMethod AuthMethod => string.IsNullOrEmpty(ApiKey) ? BedrockAuthMethod.SigV4 : BedrockAuthMethod.ApiKey;

    public static BedrockSettings FromConfig(OrgRuntimeConfig config)
    {
        var region = First(
            config.ProviderValue("bedrock", "region"),
            Environment.GetEnvironmentVariable("AWS_REGION"),
            Environment.GetEnvironmentVariable("AWS_DEFAULT_REGION"),
            Environment.GetEnvironmentVariable("BEDROCK_REGION"));
        var profile = Clean(config.ProviderValue("bedrock", "profile"));
        var endpoint = First(config.ProviderValue("bedrock", "endpoint_url"), Environment.GetEnvironmentVariable("BEDROCK_ENDPOINT_URL"));
        var apiKey = First(config.ProviderValue("bedrock", "api_key"), Environment.GetEnvironmentVariable(ApiKeyEnvironmentVariable));
        var retryMode = First(config.ProviderValue("bedrock", "retry_mode"), Environment.GetEnvironmentVariable("AWS_RETRY_MODE"));
        int? maxRetries = ParseMaxRetries(config.ProviderValue("bedrock", "max_retries"), Environment.GetEnvironmentVariable("AWS_MAX_ATTEMPTS"));
        return new BedrockSettings(
            region,
            profile.Length == 0 ? null : profile,
            endpoint.Length == 0 ? null : endpoint,
            apiKey.Length == 0 ? null : apiKey,
            retryMode.Length == 0 ? null : retryMode,
            maxRetries);
    }

    private static int? ParseMaxRetries(string? configValue, string? envMaxAttempts)
    {
        var cleaned = Clean(configValue);
        if (cleaned.Length > 0 && int.TryParse(cleaned, out var parsed) && parsed >= 0)
            return parsed;
        var envCleaned = Clean(envMaxAttempts);
        if (envCleaned.Length > 0 && int.TryParse(envCleaned, out var attempts) && attempts >= 1)
            return attempts - 1;
        return null;
    }

    /// <summary>Keeps the API key out of logs and diagnostics.</summary>
    public override string ToString() =>
        $"BedrockSettings {{ Region = {Region}, Profile = {Profile}, EndpointUrl = {EndpointUrl}, AuthMethod = {AuthMethod}, ApiKey = {(ApiKey is null ? "" : "***")}, RetryMode = {RetryMode}, MaxRetries = {MaxRetries} }}";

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
