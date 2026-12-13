using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Runtime.Bedrock;

/// <summary>Resolved <c>[bedrock]</c> settings. Credentials stay in the AWS SDK chain.</summary>
public sealed record BedrockSettings(string Region, string? Profile, string? EndpointUrl)
{
    public static BedrockSettings FromConfig(OrgRuntimeConfig config)
    {
        var region = First(
            config.ProviderValue("bedrock", "region"),
            Environment.GetEnvironmentVariable("AWS_REGION"),
            Environment.GetEnvironmentVariable("AWS_DEFAULT_REGION"),
            Environment.GetEnvironmentVariable("BEDROCK_REGION"));
        var profile = Clean(config.ProviderValue("bedrock", "profile"));
        var endpoint = First(config.ProviderValue("bedrock", "endpoint_url"), Environment.GetEnvironmentVariable("BEDROCK_ENDPOINT_URL"));
        return new BedrockSettings(region, profile.Length == 0 ? null : profile, endpoint.Length == 0 ? null : endpoint);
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
