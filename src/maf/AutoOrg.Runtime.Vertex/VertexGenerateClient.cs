using AutoOrg.Runtime.Maf;
using Google.GenAI;
using Google.GenAI.Types;

namespace AutoOrg.Runtime.Vertex;

/// <summary>One single-turn text request. The judge driver uses this seam so it can be tested without Google Cloud.</summary>
public sealed record VertexGenerateRequest(
    string Model,
    string System,
    string User,
    int MaxOutputTokens,
    float? Temperature,
    bool DisableThinking);

public sealed record VertexGenerateResult(
    string Text,
    string FinishReason,
    string? BlockReason,
    int InputTokens,
    int OutputTokens);

public sealed class VertexApiException(int statusCode, string status, string message, Exception? inner = null)
    : Exception(message, inner), ITransientModelError
{
    public int StatusCode { get; } = statusCode;
    public string Status { get; } = status;
    int? ITransientModelError.StatusCode => StatusCode;
    string ITransientModelError.ErrorCode => Status.Length > 0 ? Status : GetType().Name;

    /// <summary>
    /// The SDK's exception is an <see cref="HttpRequestException"/> whose own status is empty, which looks like a lost connection.
    /// </summary>
    internal static VertexApiException From(ApiException ex) => new(ex.StatusCode, ex.Status ?? "", ex.Message, ex);
}

public interface IVertexGenerateClient
{
    Task<VertexGenerateResult> GenerateAsync(VertexGenerateRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Creates the shared Google Gen AI client in Vertex AI mode, with an API key (express mode) when one is set and
/// Application Default Credentials otherwise.
/// </summary>
public static class VertexClientFactory
{
    public const string MissingAuthMessage =
        "Vertex AI provider is configured but no project or API key was found. Set [vertex].project or GOOGLE_CLOUD_PROJECT " +
        "to use Application Default Credentials, or set [vertex].api_key or VERTEX_API_KEY to use an API key.";

    // Like the SDK's own client this one has no timeout, but the SDK's would take the API key header to a redirect's server.
    private static readonly ClientOptions NoRedirects = new() { HttpClientFactory = () => NoRedirectHttp.CreateClient(Timeout.InfiniteTimeSpan) };

    public static Client Create(VertexSettings settings)
    {
        HttpOptions? http = string.IsNullOrWhiteSpace(settings.Endpoint)
            ? null
            : new HttpOptions { BaseUrl = settings.Endpoint };
        if (settings.AuthMethod == VertexAuthMethod.ApiKey)
            return new Client(apiKey: settings.ApiKey, vertexAI: true, httpOptions: http, clientOptions: NoRedirects);
        if (string.IsNullOrWhiteSpace(settings.Project))
            throw new InvalidOperationException(MissingAuthMessage);
        return new Client(vertexAI: true, project: settings.Project, location: settings.Location, httpOptions: http, clientOptions: NoRedirects);
    }
}

public sealed class GoogleGenAIGenerateClient(Client client) : IVertexGenerateClient
{
    public async Task<VertexGenerateResult> GenerateAsync(VertexGenerateRequest request, CancellationToken cancellationToken = default)
    {
        var config = new GenerateContentConfig
        {
            SystemInstruction = new Content { Parts = [new Part { Text = request.System }] },
            MaxOutputTokens = request.MaxOutputTokens,
            Temperature = request.Temperature
        };
        if (request.DisableThinking)
            config.ThinkingConfig = new ThinkingConfig { ThinkingBudget = 0 };

        GenerateContentResponse response;
        try
        {
            response = await client.Models.GenerateContentAsync(
                request.Model,
                [new Content { Role = "user", Parts = [new Part { Text = request.User }] }],
                config,
                cancellationToken).ConfigureAwait(false);
        }
        catch (ApiException ex)
        {
            throw VertexApiException.From(ex);
        }

        var candidate = response.Candidates?.FirstOrDefault();
        var text = string.Concat((candidate?.Content?.Parts ?? [])
            .Where(p => p.Thought != true && !string.IsNullOrEmpty(p.Text))
            .Select(p => p.Text));
        var usage = response.UsageMetadata;
        return new VertexGenerateResult(
            text,
            Wire(candidate?.FinishReason?.ToString()),
            Wire(response.PromptFeedback?.BlockReason?.ToString()) is { Length: > 0 } block ? block : null,
            usage?.PromptTokenCount ?? 0,
            (usage?.CandidatesTokenCount ?? 0) + (usage?.ThoughtsTokenCount ?? 0));
    }

    /// <summary>Normalizes an enum-like value such as <c>ProhibitedContent</c> to the wire form <c>PROHIBITED_CONTENT</c>.</summary>
    internal static string Wire(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = value.Trim();
        if (text.Contains('_') || text.All(c => !char.IsLetter(c) || char.IsUpper(c))) return text.ToUpperInvariant();
        var builder = new System.Text.StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (i > 0 && char.IsUpper(text[i]) && !char.IsUpper(text[i - 1])) builder.Append('_');
            builder.Append(char.ToUpperInvariant(text[i]));
        }
        return builder.ToString();
    }
}
