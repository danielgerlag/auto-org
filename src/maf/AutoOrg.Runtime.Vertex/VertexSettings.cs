using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Vertex;

public static class VertexProviders
{
    public const string Name = "vertex";
    public const string Protocol = "generate_content";
    public const string JudgeMode = "constrained_token";
    public const string DefaultLocation = "global";
    public const int DefaultMaxTokens = 4096;

    private static readonly HashSet<string> BlockedFinishReasons = new(StringComparer.OrdinalIgnoreCase)
    {
        "SAFETY",
        "PROHIBITED_CONTENT",
        "BLOCKLIST",
        "SPII",
        "RECITATION",
        "MODEL_ARMOR",
        "IMAGE_SAFETY",
        "IMAGE_PROHIBITED_CONTENT"
    };

    public static bool IsVertex(string? provider)
        => string.Equals(provider?.Trim(), Name, StringComparison.OrdinalIgnoreCase);

    public static bool IsGenerateContentProtocol(string? protocol)
        => string.IsNullOrWhiteSpace(protocol)
           || string.Equals(protocol.Trim(), Protocol, StringComparison.OrdinalIgnoreCase);

    public static bool IsSupportedJudgeMode(string? mode)
        => string.IsNullOrWhiteSpace(mode)
           || string.Equals(mode.Trim(), JudgeMode, StringComparison.OrdinalIgnoreCase);

    /// <summary>True for Gemini finish reasons that mean a safety or policy filter stopped the answer.</summary>
    public static bool IsBlockedFinish(string? finishReason)
        => !string.IsNullOrWhiteSpace(finishReason) && BlockedFinishReasons.Contains(finishReason.Trim());
}

/// <summary>
/// Resolved <c>[vertex]</c> settings. Credentials come from Google Application Default Credentials
/// (the attached service account on Cloud Run, GKE, and Compute Engine, or <c>GOOGLE_APPLICATION_CREDENTIALS</c>).
/// </summary>
public sealed record VertexSettings(string Project, string Location, string? Endpoint)
{
    public static VertexSettings FromConfig(OrgRuntimeConfig config)
    {
        var project = First(
            config.ProviderValue(VertexProviders.Name, "project"),
            Environment.GetEnvironmentVariable("GOOGLE_CLOUD_PROJECT"),
            Environment.GetEnvironmentVariable("GCLOUD_PROJECT"));
        var location = First(
            config.ProviderValue(VertexProviders.Name, "location"),
            Environment.GetEnvironmentVariable("GOOGLE_CLOUD_LOCATION"),
            VertexProviders.DefaultLocation);
        var endpoint = First(
            config.ProviderValue(VertexProviders.Name, "endpoint"),
            Environment.GetEnvironmentVariable("VERTEX_ENDPOINT"));
        return new VertexSettings(project, location, endpoint.Length == 0 ? null : endpoint);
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
