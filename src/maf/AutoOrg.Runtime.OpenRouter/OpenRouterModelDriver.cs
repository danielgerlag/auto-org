using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;

[assembly: OrgModelDriverFactory(typeof(AutoOrg.Runtime.OpenRouter.OpenRouterDriverFactory))]

namespace AutoOrg.Runtime.OpenRouter;

public static class OpenRouterModelDriver
{
    public static void Register() => OrgModelDriverRegistry.Register(new OpenRouterDriverFactory());
}

public sealed partial class OpenRouterDriverFactory : IModelConnectionProvider, IModelSignInProvider, IModelCatalogProvider, IModelPricingProvider
{
    public string Name => OpenRouterProviders.Name;
    public IOrgModelDriver Create(OrgRuntimeConfig config) => new OpenRouterChatDriver(config);
}

public sealed class OpenRouterChatDriver : IOrgModelDriver
{
    private readonly OrgRuntimeConfig _config;
    private readonly OpenRouterSettings _settings;
    /// <summary>For embeddings, which only the SDK retries.</summary>
    private readonly Lazy<OpenAIClient?> _client;
    private readonly Lazy<OpenAIClient?> _turnClient;
    private readonly Lazy<OpenRouterJudgeDriver> _judge;
    private readonly ConcurrentDictionary<string, IChatClient> _chats = new(StringComparer.Ordinal);
    private readonly HttpClient? _injectedJudgeHttp;

    public OpenRouterChatDriver(OrgRuntimeConfig config, HttpClient? judgeHttpClient = null, HttpClient? httpClient = null)
    {
        _config = config;
        _settings = OpenRouterSettings.FromConfig(config);
        _injectedJudgeHttp = judgeHttpClient;
        _client = new Lazy<OpenAIClient?>(() => CreateClient(_settings, httpClient), LazyThreadSafetyMode.ExecutionAndPublication);
        _turnClient = new Lazy<OpenAIClient?>(
            () => CreateClient(_settings, httpClient, new HostRetriedClientPolicy()), LazyThreadSafetyMode.ExecutionAndPublication);
        _judge = new Lazy<OpenRouterJudgeDriver>(
            () => new OpenRouterJudgeDriver(_config, _settings, _injectedJudgeHttp),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string Name => OpenRouterProviders.Name;

    public void Validate(OrgRuntimeConfig config)
    {
        bool uses = config.ModelTiers.Values.Any(t => OpenRouterProviders.IsOpenRouter(t.Provider))
                    || config.DecisionTiers.Values.Any(t => OpenRouterProviders.IsOpenRouter(t.Provider));
        if (!uses) return;

        foreach (var (tierName, tier) in config.ModelTiers)
        {
            if (!OpenRouterProviders.IsOpenRouter(tier.Provider)) continue;
            if (!OpenRouterProviders.IsSupportedProtocol(tier.Protocol))
                throw new OrgBindingsValidationException(
                    $"Model tier '{tierName}' uses provider 'openrouter', which only supports protocol 'chat_completions' (got '{tier.Protocol}').");
            if (string.IsNullOrWhiteSpace(tier.Deployment))
                throw new OrgBindingsValidationException(
                    $"Model tier '{tierName}' uses provider 'openrouter' and requires deployment set to an OpenRouter model slug (e.g. 'anthropic/claude-sonnet-4.5').");
        }

        foreach (var (tierName, tier) in config.DecisionTiers)
        {
            if (!OpenRouterProviders.IsOpenRouter(tier.Provider)) continue;
            if (!OpenRouterProviders.IsSupportedJudgeMode(tier.Mode))
                throw new OrgBindingsValidationException(
                    $"Decision tier '{tierName}' uses provider 'openrouter', which supports mode 'calibrated_logprobs' or 'constrained_token' (got '{tier.Mode}').");
            if (string.IsNullOrWhiteSpace(tier.Deployment))
                throw new OrgBindingsValidationException(
                    $"Decision tier '{tierName}' uses provider 'openrouter' and requires deployment set to an OpenRouter model slug.");
        }

        var settings = OpenRouterSettings.FromConfig(config);
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new OrgBindingsValidationException(
                "OpenRouter provider is configured but no API key was found. Set [openrouter].api_key or OPENROUTER_API_KEY.");
        if (!Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out var endpointUri)
            || (endpointUri.Scheme != Uri.UriSchemeHttps && endpointUri.Scheme != Uri.UriSchemeHttp))
        {
            throw new OrgBindingsValidationException(
                $"Invalid [openrouter].endpoint '{settings.Endpoint}'. Expected an absolute http:// or https:// URL.");
        }
    }

    public IChatClient? TryCreateChatClient(ModelTierBinding tier)
    {
        if (!OpenRouterProviders.IsOpenRouter(tier.Provider) || string.IsNullOrWhiteSpace(tier.Deployment))
            return null;
        var client = _turnClient.Value;
        if (client is null) return null;
        return _chats.GetOrAdd(tier.Deployment, dep => client.GetChatClient(dep).AsIChatClient());
    }

    public bool HandlesJudge(DecisionTierBinding tier) => OpenRouterProviders.IsOpenRouter(tier.Provider);

    public Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
            throw new InvalidOperationException(
                "Judge uses provider 'openrouter' but no API key is configured. Set [openrouter].api_key or OPENROUTER_API_KEY.");
        return _judge.Value.EvaluateAsync(judge, evidence, cancellationToken);
    }

    public Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request)
    {
        if (!OpenRouterProviders.IsSupportedProtocol(request.Tier.Protocol))
            throw new InvalidOperationException(
                $"Model tier '{request.Agent.ModelTier}' uses provider 'openrouter', which only supports protocol 'chat_completions' (got '{request.Tier.Protocol}').");
        var chat = TryCreateChatClient(request.Tier) ?? throw new InvalidOperationException(
            $"Model tier '{request.Agent.ModelTier}' uses provider 'openrouter' but no API key is configured. Set [openrouter].api_key or OPENROUTER_API_KEY.");

        AIAgent agent = new ChatClientAgent(
            chatClient: request.Wrap(chat),
            instructions: request.Instructions,
            name: request.Agent.Name,
            description: $"AutoOrg agent {request.Agent.Name}",
            tools: request.Tools);

        return Task.FromResult(new PreparedModelAgent { Agent = agent, RunToken = request.CancellationToken });
    }

    public Func<string, string, float[]?>? TryCreateEmbedder()
    {
        var client = _client.Value;
        if (client is null) return null;
        return (deployment, text) => client.GetEmbeddingClient(deployment).GenerateEmbedding(text).Value.ToFloats().ToArray();
    }

    public ValueTask DisposeAsync()
    {
        if (_judge.IsValueCreated)
            _judge.Value.Dispose();
        foreach (var client in new[] { _client, _turnClient })
            if (client.IsValueCreated)
                (client.Value as IDisposable)?.Dispose();
        return ValueTask.CompletedTask;
    }

    private static OpenAIClient? CreateClient(OpenRouterSettings settings, HttpClient? httpClient, PipelinePolicy? retryPolicy = null)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) return null;
        var opts = new OpenAIClientOptions { Endpoint = new Uri(settings.Endpoint), RetryPolicy = retryPolicy };
        if (httpClient is not null) opts.Transport = new HttpClientPipelineTransport(httpClient);
        if (!string.IsNullOrWhiteSpace(settings.SiteUrl) || !string.IsNullOrWhiteSpace(settings.AppName))
            opts.AddPolicy(new OpenRouterHeadersPolicy(settings.SiteUrl, settings.AppName), PipelinePosition.PerCall);
        return new OpenAIClient(new ApiKeyCredential(settings.ApiKey), opts);
    }

    private sealed class OpenRouterHeadersPolicy(string? siteUrl, string? appName) : PipelinePolicy
    {
        public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            ApplyHeaders(message);
            ProcessNext(message, pipeline, currentIndex);
        }

        public override ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            ApplyHeaders(message);
            return ProcessNextAsync(message, pipeline, currentIndex);
        }

        private void ApplyHeaders(PipelineMessage message)
        {
            if (!string.IsNullOrWhiteSpace(siteUrl))
                message.Request.Headers.Set("HTTP-Referer", siteUrl);
            if (!string.IsNullOrWhiteSpace(appName))
                message.Request.Headers.Set("X-Title", appName);
        }
    }
}
