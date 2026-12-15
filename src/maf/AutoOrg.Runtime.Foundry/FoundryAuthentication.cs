using AutoOrg.Core;
using AutoOrg.Runtime;
using System.Net;

namespace AutoOrg.Runtime.Foundry;

internal static class FoundryAuthentication
{
    public const string Scope = "https://cognitiveservices.azure.com/.default";

    public static string? ResolveApiKey(OrgRuntimeConfig config)
    {
        var endpoint = config.ProviderValue("foundry", "endpoint");
        var bindingKey = config.ProviderValue("foundry", "api_key")?.Trim();
        if (bindingKey is not null)
        {
            RequireKeyEndpoint(endpoint);
            return bindingKey;
        }

        var key = Environment.GetEnvironmentVariable("FOUNDRY_API_KEY")?.Trim();
        if (string.IsNullOrEmpty(key) || key.Contains("${", StringComparison.Ordinal) || endpoint is null)
            return null;

        var hostEndpoint = RequireKeyEndpoint(Environment.GetEnvironmentVariable("FOUNDRY_ENDPOINT"));
        if (hostEndpoint != RequireKeyEndpoint(endpoint))
            throw new OrgBindingsValidationException("FOUNDRY_API_KEY can only be used with the configured FOUNDRY_ENDPOINT.");
        return key;
    }

    private static Uri RequireKeyEndpoint(string? endpoint)
    {
        if (endpoint is not null && !endpoint.Contains('\\') && Uri.TryCreate(endpoint.TrimEnd('/'), UriKind.Absolute, out var uri)
            && uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            && (uri.Scheme == Uri.UriSchemeHttps
                || (uri.Scheme == Uri.UriSchemeHttp && IPAddress.TryParse(uri.DnsSafeHost, out var ip) && IPAddress.IsLoopback(ip))))
            return uri;
        throw new OrgBindingsValidationException("Foundry API keys require an HTTPS endpoint without credentials, query, or fragment (HTTP is allowed on loopback IPs only).");
    }
}
