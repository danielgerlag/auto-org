using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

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
    private readonly IBedrockConverseClient? _injected;
    private readonly bool _ownsClient;
    private IBedrockConverseClient? _client;
    private BedrockJudgeDriver? _judge;
    private readonly Dictionary<string, IChatClient> _chats = new(StringComparer.Ordinal);

    public BedrockChatDriver(OrgRuntimeConfig config, IBedrockConverseClient? client = null)
    {
        _config = config;
        _injected = client;
        _ownsClient = client is null;
    }

    public string Name => BedrockProviders.Name;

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
            throw new InvalidOperationException(
                "Bedrock provider is configured but no region was found. Set [bedrock].region or one of AWS_REGION, AWS_DEFAULT_REGION, BEDROCK_REGION.");
    }

    public IChatClient? TryCreateChatClient(ModelTierBinding tier)
    {
        if (!BedrockProviders.IsBedrock(tier.Provider) || string.IsNullOrWhiteSpace(tier.Deployment)) return null;
        var runtime = Client();
        if (runtime is null) return null;
        if (_chats.TryGetValue(tier.Deployment, out var existing)) return existing;
        var created = new BedrockConverseChatClient(tier.Deployment, runtime, BedrockSettings.FromConfig(_config).Region);
        _chats[tier.Deployment] = created;
        return created;
    }

    public bool HandlesJudge(DecisionTierBinding tier) => BedrockProviders.IsBedrock(tier.Provider);

    public Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken)
    {
        var runtime = Client() ?? throw new InvalidOperationException(
            "Judge uses provider 'bedrock' but no Bedrock client is configured. Set [bedrock].region or AWS_REGION.");
        _judge ??= new BedrockJudgeDriver(_config, runtime);
        return _judge.EvaluateAsync(judge, evidence, cancellationToken);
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
        if (_ownsClient && _client is IDisposable disposable)
            disposable.Dispose();
        return ValueTask.CompletedTask;
    }

    private IBedrockConverseClient? Client()
    {
        if (_injected is not null) return _injected;
        if (_client is not null) return _client;
        if (!UsesBedrock(_config)) return null;
        _client = AmazonBedrockConverseClient.Create(BedrockSettings.FromConfig(_config));
        return _client;
    }

    private static bool UsesBedrock(OrgRuntimeConfig config) =>
        config.ModelTiers.Values.Any(t => BedrockProviders.IsBedrock(t.Provider))
        || config.DecisionTiers.Values.Any(t => BedrockProviders.IsBedrock(t.Provider));
}
