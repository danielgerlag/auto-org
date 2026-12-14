using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Google.GenAI;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

[assembly: OrgModelDriverFactory(typeof(AutoOrg.Runtime.Vertex.VertexDriverFactory))]

namespace AutoOrg.Runtime.Vertex;

public static class VertexModelDriver
{
    public static void Register() => OrgModelDriverRegistry.Register(new VertexDriverFactory());
}

public sealed class VertexDriverFactory : IOrgModelDriverFactory
{
    public string Name => VertexProviders.Name;
    public IOrgModelDriver Create(OrgRuntimeConfig config) => new VertexChatDriver(config);
}

/// <summary>
/// Google Vertex AI (Gemini) model, judge, and embedding driver. Chat goes through the Google Gen AI SDK's
/// <see cref="IChatClient"/> adapter, which carries Gemini function calling and thought signatures across turns.
/// </summary>
public sealed class VertexChatDriver : IOrgModelDriver
{
    private readonly OrgRuntimeConfig _config;
    private readonly Lazy<Client?> _client;
    private readonly Lazy<VertexJudgeDriver?> _judge;
    private readonly Func<string, IChatClient>? _chatFactory;
    private readonly ConcurrentDictionary<string, IChatClient> _chats = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IEmbeddingGenerator<string, Embedding<float>>> _embedders = new(StringComparer.Ordinal);

    public VertexChatDriver(OrgRuntimeConfig config)
        : this(config, judgeClient: null, chatFactory: null)
    {
    }

    /// <summary>Test seam: inject the judge transport and the per-model chat client factory.</summary>
    internal VertexChatDriver(OrgRuntimeConfig config, IVertexGenerateClient? judgeClient, Func<string, IChatClient>? chatFactory)
    {
        _config = config;
        _chatFactory = chatFactory;
        _client = new Lazy<Client?>(
            () => UsesVertex(config) ? VertexClientFactory.Create(VertexSettings.FromConfig(config)) : null,
            LazyThreadSafetyMode.ExecutionAndPublication);
        _judge = new Lazy<VertexJudgeDriver?>(
            () =>
            {
                if (judgeClient is not null) return new VertexJudgeDriver(config, judgeClient);
                return _client.Value is { } client ? new VertexJudgeDriver(config, new GoogleGenAIGenerateClient(client)) : null;
            },
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string Name => VertexProviders.Name;

    public void Validate(OrgRuntimeConfig config)
    {
        if (!UsesVertex(config)) return;

        foreach (var (tierName, tier) in config.ModelTiers)
        {
            if (!VertexProviders.IsVertex(tier.Provider)) continue;
            if (!VertexProviders.IsGenerateContentProtocol(tier.Protocol))
                throw new OrgBindingsValidationException(
                    $"Model tier '{tierName}' uses provider 'vertex', which only supports protocol '{VertexProviders.Protocol}' (got '{tier.Protocol}').");
            if (string.IsNullOrWhiteSpace(tier.Deployment))
                throw new OrgBindingsValidationException(
                    $"Model tier '{tierName}' uses provider 'vertex' and requires deployment set to a Vertex AI model id (for example 'gemini-3.5-flash').");
        }
        foreach (var (tierName, tier) in config.DecisionTiers)
        {
            if (!VertexProviders.IsVertex(tier.Provider)) continue;
            if (!VertexProviders.IsSupportedJudgeMode(tier.Mode))
                throw new OrgBindingsValidationException(
                    $"Decision tier '{tierName}' uses provider 'vertex', which only supports mode '{VertexProviders.JudgeMode}' (got '{tier.Mode}'). " +
                    "Gemini models on Vertex AI do not return token logprobs, so 'calibrated_logprobs' and 'native_decisions' are not available.");
            if (string.IsNullOrWhiteSpace(tier.Deployment))
                throw new OrgBindingsValidationException(
                    $"Decision tier '{tierName}' uses provider 'vertex' and requires deployment set to a Vertex AI model id.");
        }

        var settings = VertexSettings.FromConfig(config);
        if (settings.AuthMethod == VertexAuthMethod.ApplicationDefaultCredentials && string.IsNullOrWhiteSpace(settings.Project))
            throw new OrgBindingsValidationException(VertexClientFactory.MissingAuthMessage);
        if (settings.Endpoint is { } endpoint
            && (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)))
            throw new OrgBindingsValidationException(
                $"Invalid [vertex].endpoint '{endpoint}'. Expected an absolute http:// or https:// URL.");
    }

    public IChatClient? TryCreateChatClient(ModelTierBinding tier)
    {
        if (!VertexProviders.IsVertex(tier.Provider) || string.IsNullOrWhiteSpace(tier.Deployment)) return null;
        if (_chatFactory is not null) return _chats.GetOrAdd(tier.Deployment, model => new VertexUsageChatClient(_chatFactory(model)));
        var client = _client.Value;
        if (client is null) return null;
        return _chats.GetOrAdd(tier.Deployment, model => new VertexUsageChatClient(client.AsIChatClient(model)));
    }

    public bool HandlesJudge(DecisionTierBinding tier) => VertexProviders.IsVertex(tier.Provider);

    public Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken)
    {
        var driver = _judge.Value ?? throw new InvalidOperationException(
            "Judge uses provider 'vertex' but no Vertex AI client is configured. Set [vertex].project or GOOGLE_CLOUD_PROJECT, or [vertex].api_key or VERTEX_API_KEY.");
        return driver.EvaluateAsync(judge, evidence, cancellationToken);
    }

    public Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request)
    {
        if (!VertexProviders.IsGenerateContentProtocol(request.Tier.Protocol))
            throw new InvalidOperationException(
                $"Model tier '{request.Agent.ModelTier}' uses provider 'vertex', which only supports protocol '{VertexProviders.Protocol}' (got '{request.Tier.Protocol}').");
        var chat = TryCreateChatClient(request.Tier) ?? throw new InvalidOperationException(
            $"Model tier '{request.Agent.ModelTier}' uses provider 'vertex' but no Vertex AI client is configured. Set [vertex].project or GOOGLE_CLOUD_PROJECT, or [vertex].api_key or VERTEX_API_KEY.");
        AIAgent agent = new ChatClientAgent(
            chatClient: request.Wrap(chat),
            instructions: request.Instructions,
            name: request.Agent.Name,
            description: $"AutoOrg agent {request.Agent.Name}",
            tools: request.Tools);
        return Task.FromResult(new PreparedModelAgent { Agent = agent, RunToken = request.CancellationToken });
    }

    /// <summary>Embeds memory text with a Vertex AI embedding model such as <c>gemini-embedding-001</c>.</summary>
    public Func<string, string, float[]?>? TryCreateEmbedder()
    {
        // The engine asks every driver for an embedder at startup. Resolve credentials only when
        // a memory store actually embeds text, so startup does not depend on them.
        if (!UsesVertex(_config)) return null;
        return (model, text) =>
        {
            var client = _client.Value;
            if (client is null) return null;
            var generator = _embedders.GetOrAdd(model, m => client.AsIEmbeddingGenerator(m));
            var embedding = generator.GenerateAsync([text]).GetAwaiter().GetResult();
            return embedding.Count == 0 ? null : embedding[0].Vector.ToArray();
        };
    }

    public ValueTask DisposeAsync()
    {
        foreach (var chat in _chats.Values) chat.Dispose();
        foreach (var embedder in _embedders.Values) embedder.Dispose();
        if (_client.IsValueCreated && _client.Value is IDisposable disposable)
            disposable.Dispose();
        return ValueTask.CompletedTask;
    }

    private static bool UsesVertex(OrgRuntimeConfig config) =>
        config.ModelTiers.Values.Any(t => VertexProviders.IsVertex(t.Provider))
        || config.DecisionTiers.Values.Any(t => VertexProviders.IsVertex(t.Provider));
}
