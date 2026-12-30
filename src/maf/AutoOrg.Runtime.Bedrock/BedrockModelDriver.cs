using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

[assembly: OrgModelDriverFactory(typeof(AutoOrg.Runtime.Bedrock.BedrockDriverFactory))]

namespace AutoOrg.Runtime.Bedrock;

public static class BedrockModelDriver
{
    public static void Register() => OrgModelDriverRegistry.Register(new BedrockDriverFactory());
}

public sealed class BedrockDriverFactory : IOrgModelDriverFactory
{
    public string Name => BedrockProviders.Name;
    public IOrgModelDriver Create(OrgRuntimeConfig config) => new BedrockChatDriver(config);
}

public sealed class BedrockChatDriver : IOrgModelDriver
{
    private readonly OrgRuntimeConfig _config;
    private readonly bool _ownsClient, _ownsTurnClient;
    /// <summary>For judges, which only the SDK retries.</summary>
    private readonly Lazy<IBedrockConverseClient?> _client;
    private readonly Lazy<IBedrockConverseClient?> _turnClient;
    private readonly Lazy<BedrockJudgeDriver?> _judge;
    private readonly ConcurrentDictionary<string, IChatClient> _chats = new(StringComparer.Ordinal);

    /// <param name="client">Replaces the client for judges, whose calls only this client retries.</param>
    /// <param name="turnClient">
    /// Replaces the client for agent turns and summaries. It must not retry (<see cref="BedrockSettings.MaxRetries"/> 0),
    /// because <see cref="Retry"/> does. Defaults to <paramref name="client"/>, so pass both if that one retries.
    /// </param>
    public BedrockChatDriver(OrgRuntimeConfig config, IBedrockConverseClient? client = null, IBedrockConverseClient? turnClient = null)
    {
        _config = config;
        _ownsClient = client is null;
        _ownsTurnClient = (turnClient ?? client) is null;
        var settings = BedrockSettings.FromConfig(config);
        Retry = new ModelRetryPolicy(settings.MaxRetries ?? AmazonBedrockConverseClient.DefaultMaxRetries, AllTransient: true);
        _client = Open(client, settings);
        _turnClient = Open(turnClient ?? client, settings with { MaxRetries = 0 });
        Lazy<IBedrockConverseClient?> Open(IBedrockConverseClient? injected, BedrockSettings settings) => new(
            () => injected ?? (UsesBedrock(config) ? AmazonBedrockConverseClient.Create(settings) : null),
            LazyThreadSafetyMode.ExecutionAndPublication);
        _judge = new Lazy<BedrockJudgeDriver?>(
            () => _client.Value is { } runtime ? new BedrockJudgeDriver(config, runtime) : null,
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string Name => BedrockProviders.Name;

    /// <summary>Repeats agent turns and summaries instead of the AWS SDK, whose <c>retry_mode</c> still paces the requests.</summary>
    public ModelRetryPolicy Retry { get; }

    public void Validate(OrgRuntimeConfig config)
    {
        var uses = config.ModelTiers.Values.Any(t => BedrockProviders.IsBedrock(t.Provider))
                   || config.DecisionTiers.Values.Any(t => BedrockProviders.IsBedrock(t.Provider));
        if (!uses) return;

        foreach (var (tierName, tier) in config.ModelTiers)
        {
            if (!BedrockProviders.IsBedrock(tier.Provider)) continue;
            if (!BedrockProviders.IsConverseProtocol(tier.Protocol))
                throw new OrgBindingsValidationException(
                    $"Model tier '{tierName}' uses provider 'bedrock', which only supports protocol 'converse' (got '{tier.Protocol}').");
            if (string.IsNullOrWhiteSpace(tier.Deployment))
                throw new OrgBindingsValidationException(
                    $"Model tier '{tierName}' uses provider 'bedrock' and requires deployment set to a Bedrock model id or inference profile id.");
        }
        foreach (var (tierName, tier) in config.DecisionTiers)
        {
            if (!BedrockProviders.IsBedrock(tier.Provider)) continue;
            var mode = string.IsNullOrWhiteSpace(tier.Mode) ? BedrockProviders.JudgeMode : tier.Mode;
            if (!string.Equals(mode, BedrockProviders.JudgeMode, StringComparison.OrdinalIgnoreCase))
                throw new OrgBindingsValidationException(
                    $"Decision tier '{tierName}' uses provider 'bedrock', which only supports mode '{BedrockProviders.JudgeMode}' (got '{tier.Mode}'). " +
                    "Foundry modes 'calibrated_logprobs' and 'native_decisions' are not available on Bedrock.");
            if (string.IsNullOrWhiteSpace(tier.Deployment))
                throw new OrgBindingsValidationException(
                    $"Decision tier '{tierName}' uses provider 'bedrock' and requires deployment set to a Bedrock model id or inference profile id.");
        }

        var settings = BedrockSettings.FromConfig(config);
        if (string.IsNullOrWhiteSpace(settings.Region))
            throw new OrgBindingsValidationException(
                "Bedrock provider is configured but no region was found. Set [bedrock].region or one of AWS_REGION, AWS_DEFAULT_REGION, BEDROCK_REGION.");
        if (settings.AuthMethod == BedrockAuthMethod.ApiKey
            && settings.EndpointUrl is { } endpoint
            && endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            throw new OrgBindingsValidationException(
                $"[bedrock].endpoint_url '{endpoint}' uses http://, but a Bedrock API key is only sent over https://.");
        var rawRetryMode = (config.ProviderValue("bedrock", "retry_mode") ?? "").Trim();
        if (rawRetryMode.Length > 0 && !rawRetryMode.Contains("${", StringComparison.Ordinal)
            && AmazonBedrockConverseClient.ParseRetryMode(rawRetryMode) is null)
            throw new OrgBindingsValidationException(
                $"[bedrock].retry_mode '{rawRetryMode}' is invalid. Expected 'adaptive' or 'standard'.");
        var rawMaxRetries = (config.ProviderValue("bedrock", "max_retries") ?? "").Trim();
        if (rawMaxRetries.Length > 0 && !rawMaxRetries.Contains("${", StringComparison.Ordinal)
            && (!int.TryParse(rawMaxRetries, out var maxRetries) || maxRetries < 0))
            throw new OrgBindingsValidationException(
                $"[bedrock].max_retries '{rawMaxRetries}' must be a non-negative integer.");
    }

    public IChatClient? TryCreateChatClient(ModelTierBinding tier)
    {
        if (!BedrockProviders.IsBedrock(tier.Provider) || string.IsNullOrWhiteSpace(tier.Deployment)) return null;
        var runtime = _turnClient.Value;
        if (runtime is null) return null;
        var region = BedrockSettings.FromConfig(_config).Region;
        return _chats.GetOrAdd(tier.Deployment, deployment => new BedrockConverseChatClient(deployment, runtime, region));
    }

    public bool HandlesJudge(DecisionTierBinding tier) => BedrockProviders.IsBedrock(tier.Provider);

    public Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken)
    {
        var driver = _judge.Value ?? throw new InvalidOperationException(
            "Judge uses provider 'bedrock' but no Bedrock client is configured. Set [bedrock].region or AWS_REGION.");
        return driver.EvaluateAsync(judge, evidence, cancellationToken);
    }

    public Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request)
    {
        if (!BedrockProviders.IsConverseProtocol(request.Tier.Protocol))
            throw new InvalidOperationException(
                $"Model tier '{request.Agent.ModelTier}' uses provider 'bedrock', which only supports protocol 'converse' (got '{request.Tier.Protocol}').");
        var chat = TryCreateChatClient(request.Tier) ?? throw new InvalidOperationException(
            $"Model tier '{request.Agent.ModelTier}' uses provider 'bedrock' but no Bedrock client is configured. Set [bedrock].region or AWS_REGION.");
        AIAgent agent = new ChatClientAgent(
            chatClient: request.Wrap(chat),
            instructions: request.Instructions,
            name: request.Agent.Name,
            description: $"AutoOrg agent {request.Agent.Name}",
            tools: request.Tools);
        return Task.FromResult(new PreparedModelAgent { Agent = agent, RunToken = request.CancellationToken });
    }

    public Func<string, string, float[]?>? TryCreateEmbedder() => null;

    public ValueTask DisposeAsync()
    {
        foreach (var (client, owned) in new[] { (_client, _ownsClient), (_turnClient, _ownsTurnClient) })
            if (owned && client.IsValueCreated)
                (client.Value as IDisposable)?.Dispose();
        return ValueTask.CompletedTask;
    }


    private static bool UsesBedrock(OrgRuntimeConfig config) =>
        config.ModelTiers.Values.Any(t => BedrockProviders.IsBedrock(t.Provider))
        || config.DecisionTiers.Values.Any(t => BedrockProviders.IsBedrock(t.Provider));
}
