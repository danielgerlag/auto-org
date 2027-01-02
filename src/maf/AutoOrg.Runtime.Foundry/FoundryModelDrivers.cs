using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Azure.Core;
using Azure.Identity;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.OpenAI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using System.ClientModel;
using System.ClientModel.Primitives;

[assembly: OrgModelDriverFactory(typeof(AutoOrg.Runtime.Foundry.FoundryChatDriverFactory))]

namespace AutoOrg.Runtime.Foundry;

public static class FoundryModelDriver
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DefaultAzureCredential> s_acaCredentials = new(StringComparer.Ordinal);

    public static void ValidateAuthentication(OrgRuntimeConfig config) => FoundryAuthentication.ResolveApiKey(config);

    public static void Register()
    {
        OrgModelDriverRegistry.Register(new FoundryChatDriverFactory());
        RegisterSandboxAuthentication();
    }

    public static void RegisterSandboxAuthentication() =>
        AzureAcaSandboxProvider.RegisterDefaultTokenAcquirer(AcquireAcaTokenAsync);

    private static async Task<(string AccessToken, DateTimeOffset ExpiresOnUtc)> AcquireAcaTokenAsync(
        string scope,
        string? managedIdentityClientId,
        CancellationToken ct)
    {
        var key = managedIdentityClientId ?? "";
        var cred = s_acaCredentials.GetOrAdd(key, static cid => string.IsNullOrWhiteSpace(cid)
            ? new DefaultAzureCredential()
            : new DefaultAzureCredential(new DefaultAzureCredentialOptions { ManagedIdentityClientId = cid }));
        var token = await cred.GetTokenAsync(new TokenRequestContext([scope]), ct).ConfigureAwait(false);
        return (token.Token, token.ExpiresOn.ToUniversalTime());
    }
}

public sealed class FoundryChatDriverFactory : IOrgModelDriverFactory, IModelAuthenticationProvider, ISandboxCredentialProvider
{
    public void ValidateAuthentication(OrgRuntimeConfig config) => FoundryModelDriver.ValidateAuthentication(config);
    public void RegisterSandboxAuthentication() => FoundryModelDriver.RegisterSandboxAuthentication();
    public string Name => "foundry";
    public IOrgModelDriver Create(OrgRuntimeConfig config) => new FoundryChatDriver(config);
}

public sealed class FoundryChatDriver : IOrgModelDriver
{
    private readonly FoundryJudgeDriver _judge;
    /// <summary>For embeddings, which only the SDK retries.</summary>
    private readonly Lazy<OpenAIClient?> _client;
    private readonly Lazy<OpenAIClient?> _turnClient;

    public FoundryChatDriver(OrgRuntimeConfig config, TokenCredential? credential = null)
    {
        var apiKey = FoundryAuthentication.ResolveApiKey(config);
        _judge = new FoundryJudgeDriver(config, credential, httpClient: null, apiKey: apiKey);
        _client = new Lazy<OpenAIClient?>(() => CreateClient(config, credential, apiKey), LazyThreadSafetyMode.ExecutionAndPublication);
        _turnClient = new Lazy<OpenAIClient?>(
            () => CreateClient(config, credential, apiKey, new HostRetriedClientPolicy()), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string Name => "foundry";

    public void Validate(OrgRuntimeConfig config)
    {
        foreach (var (tierName, tier) in config.ModelTiers)
        {
            if (!IsFoundry(tier.Provider)) continue;
            var protocol = EffectiveProtocol(tier.Protocol);
            if (protocol is not ("chat_completions" or "responses"))
                throw new OrgBindingsValidationException(
                    $"Model tier '{tierName}' uses provider 'foundry', which supports protocol 'chat_completions' or 'responses' (got '{tier.Protocol}').");
        }
    }

    public IChatClient? TryCreateChatClient(ModelTierBinding tier)
    {
        if (!IsFoundry(tier.Provider) || string.IsNullOrWhiteSpace(tier.Deployment)) return null;
        var client = _turnClient.Value;
        return client is null ? null : client.GetChatClient(tier.Deployment).AsIChatClient();
    }

    public bool HandlesJudge(DecisionTierBinding tier) => IsFoundry(tier.Provider);

    public Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken)
        => _judge.EvaluateAsync(judge, evidence, cancellationToken);

    public async Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request)
    {
        var client = _turnClient.Value ?? throw new InvalidOperationException(
            $"Model tier '{request.Agent.ModelTier}' uses provider 'foundry' but [foundry].endpoint is empty.");
        var deployment = request.Tier.Deployment;
        AIAgent agent;
        if (EffectiveProtocol(request.Tier.Protocol) == "responses")
        {
#pragma warning disable OPENAI001
            agent = client.GetResponsesClient().AsAIAgent(
                instructions: request.Instructions,
                name: request.Agent.Name,
                description: $"AutoOrg agent {request.Agent.Name}",
                model: deployment,
                tools: request.Tools,
                clientFactory: inner => request.Wrap(inner));
#pragma warning restore OPENAI001
        }
        else
        {
            agent = new ChatClientAgent(
                chatClient: request.Wrap(client.GetChatClient(deployment).AsIChatClient()),
                instructions: request.Instructions,
                name: request.Agent.Name,
                description: $"AutoOrg agent {request.Agent.Name}",
                tools: request.Tools);
        }
        return new PreparedModelAgent { Agent = agent, RunToken = request.CancellationToken };
    }

    public Func<string, string, float[]?>? TryCreateEmbedder()
    {
        var client = _client.Value;
        if (client is null) return null;
        return (deployment, text) => client.GetEmbeddingClient(deployment).GenerateEmbedding(text).Value.ToFloats().ToArray();
    }

    public ValueTask DisposeAsync()
    {
        foreach (var client in new[] { _client, _turnClient })
            if (client.IsValueCreated)
                (client.Value as IDisposable)?.Dispose();
        return ValueTask.CompletedTask;
    }

    private static OpenAIClient? CreateClient(
        OrgRuntimeConfig config, TokenCredential? credential, string? apiKey, PipelinePolicy? retryPolicy = null)
    {
        var endpoint = config.ProviderValue("foundry", "endpoint");
        if (string.IsNullOrWhiteSpace(endpoint)) return null;
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri($"{endpoint.TrimEnd('/')}/openai/v1"),
            RetryPolicy = retryPolicy
        };
#pragma warning disable OPENAI001
        return apiKey is not null
            ? new OpenAIClient(new ApiKeyCredential(apiKey), options)
            : new OpenAIClient(new BearerTokenPolicy(credential ?? new DefaultAzureCredential(), FoundryAuthentication.Scope), options);
#pragma warning restore OPENAI001
    }

    private static bool IsFoundry(string? provider)
        => string.IsNullOrWhiteSpace(provider) || string.Equals(provider, "foundry", StringComparison.OrdinalIgnoreCase);

    internal static string EffectiveProtocol(string? protocol)
        => string.IsNullOrWhiteSpace(protocol) || string.Equals(protocol, "chat_completions", StringComparison.OrdinalIgnoreCase)
            ? "chat_completions"
            : protocol.Trim().ToLowerInvariant();
}
