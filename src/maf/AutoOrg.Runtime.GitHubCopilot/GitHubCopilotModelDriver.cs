using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Responses;

[assembly: OrgModelDriverFactory(typeof(AutoOrg.Runtime.GitHubCopilot.GitHubCopilotDriverFactory))]

namespace AutoOrg.Runtime.GitHubCopilot;

public static class GitHubCopilotModelDriver
{
    public static void Register() => OrgModelDriverRegistry.Register(new GitHubCopilotDriverFactory());
}

public sealed class GitHubCopilotDriverFactory : IModelKeyConnectionProvider
{
    public ModelKeyForm KeyForm => new("GitHub Copilot", "claude-haiku-5.5", KeyLabel: "GitHub token",
        Description: "Uses your Copilot plan. Needs a GitHub token that is allowed to make Copilot requests. Copilot can’t run judges.",
        Button: "Connect Copilot");
    public string DefaultEndpoint => GitHubCopilotProviders.DefaultEndpoint;
    public IOrgModelDriver Create(OrgRuntimeConfig config, HttpClient outbound) => new GitHubCopilotChatDriver(config, outbound);
    public HttpRequestMessage Probe(string endpoint, bool defaultService)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"{endpoint}/models");
        request.Headers.Add("Copilot-Integration-Id", GitHubCopilotProviders.DefaultIntegrationId);
        return request;
    }

    public string Name => GitHubCopilotProviders.Name;
    public IOrgModelDriver Create(OrgRuntimeConfig config) => new GitHubCopilotChatDriver(config);
}

public sealed class GitHubCopilotChatDriver : IOrgModelDriver
{
    private readonly Lazy<OpenAIClient> _client;
    private readonly ConcurrentDictionary<(string Protocol, string Model), IChatClient> _chats = new();

    public GitHubCopilotChatDriver(OrgRuntimeConfig config, HttpClient? httpClient = null)
    {
        var settings = GitHubCopilotSettings.FromConfig(config);
        _client = new Lazy<OpenAIClient>(() => CreateClient(settings, httpClient),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string Name => GitHubCopilotProviders.Name;

    public void Validate(OrgRuntimeConfig config)
    {
        foreach (var (name, tier) in config.DecisionTiers)
            if (GitHubCopilotProviders.IsGitHubCopilot(tier.Provider))
                throw new OrgBindingsValidationException(
                    $"Decision tier '{name}' uses provider 'github_copilot', which does not support judges.");

        var tiers = config.ModelTiers.Where(t => GitHubCopilotProviders.IsGitHubCopilot(t.Value.Provider)).ToArray();
        if (tiers.Length == 0) return;
        foreach (var (name, tier) in tiers)
            ValidateTier(tier, name);
        ValidateSettings(GitHubCopilotSettings.FromConfig(config));
    }

    public IChatClient? TryCreateChatClient(ModelTierBinding tier)
    {
        if (!GitHubCopilotProviders.IsGitHubCopilot(tier.Provider)) return null;
        ValidateTier(tier, tier.Deployment);
        return _chats.GetOrAdd((GitHubCopilotProviders.EffectiveProtocol(tier.Protocol), tier.Deployment), key =>
        {
#pragma warning disable OPENAI001, MAAI001
            return key.Protocol == "responses"
                ? _client.Value.GetResponsesClient().AsIChatClientWithStoredOutputDisabled(key.Model)
                : _client.Value.GetChatClient(key.Model).AsIChatClient();
#pragma warning restore OPENAI001, MAAI001
        });
    }

    public Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request)
    {
        ValidateTier(request.Tier, request.Agent.ModelTier);
        if (!GitHubCopilotProviders.IsGitHubCopilot(request.Tier.Provider))
            throw new InvalidOperationException("The GitHub Copilot model driver requires provider 'github_copilot'.");

        var chatOptions = new ChatOptions { Instructions = request.Instructions, Tools = request.Tools };
        var agentOptions = new ChatClientAgentOptions
        {
            Name = request.Agent.Name,
            Description = $"AutoOrg agent {request.Agent.Name}",
            ChatOptions = chatOptions
        };
        AIAgent agent;
        if (GitHubCopilotProviders.EffectiveProtocol(request.Tier.Protocol) == "responses")
        {
#pragma warning disable OPENAI001
            var effort = ResponseEffort(request.Tier.ReasoningEffort, request.Agent.ModelTier);
            // Keep continuations local and replay opaque reasoning across tool turns.
            chatOptions.RawRepresentationFactory = _ => new CreateResponseOptions
            {
                StoredOutputEnabled = false,
                IncludedProperties = { "reasoning.encrypted_content" },
                ReasoningOptions = effort is null ? null : new ResponseReasoningOptions { ReasoningEffortLevel = effort }
            };
            agent = _client.Value.GetResponsesClient().AsAIAgent(
                agentOptions,
                model: request.Tier.Deployment,
                clientFactory: inner => request.Wrap(inner));
#pragma warning restore OPENAI001
        }
        else
        {
#pragma warning disable OPENAI001
            var effort = ChatEffort(request.Tier.ReasoningEffort, request.Agent.ModelTier);
            chatOptions.RawRepresentationFactory = _ => new ChatCompletionOptions { ReasoningEffortLevel = effort };
#pragma warning restore OPENAI001
            agent = new ChatClientAgent(
                chatClient: request.Wrap(TryCreateChatClient(request.Tier)!),
                options: agentOptions);
        }
        return Task.FromResult(new PreparedModelAgent { Agent = agent, RunToken = request.CancellationToken });
    }

    public bool HandlesJudge(DecisionTierBinding tier) => false;

    public Task<JudgeExecutionResult> EvaluateJudgeAsync(
        JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken)
        => throw new NotSupportedException("The GitHub Copilot model provider does not support judges.");

    public Func<string, string, float[]?>? TryCreateEmbedder() => null;

    public ValueTask DisposeAsync()
    {
        foreach (var chat in _chats.Values)
            chat.Dispose();
        _chats.Clear();
        if (_client.IsValueCreated)
            (_client.Value as IDisposable)?.Dispose();
        return ValueTask.CompletedTask;
    }

    private static void ValidateTier(ModelTierBinding tier, string name)
    {
        if (GitHubCopilotProviders.EffectiveProtocol(tier.Protocol) is not ("chat_completions" or "responses"))
            throw new OrgBindingsValidationException(
                $"Model tier '{name}' uses provider 'github_copilot', which supports protocol 'chat_completions' or 'responses' (got '{tier.Protocol}').");
        if (string.IsNullOrWhiteSpace(tier.Deployment))
            throw new OrgBindingsValidationException(
                $"Model tier '{name}' uses provider 'github_copilot' and requires deployment set to a Copilot model ID.");
        if (tier.AllowBuiltinTools is not null || tier.SystemMessageMode is not null)
            throw new OrgBindingsValidationException(
                $"Model tier '{name}' uses direct provider 'github_copilot'; allow_builtin_tools and system_message_mode are only supported by the 'copilot_sdk' harness.");
        if (GitHubCopilotProviders.EffectiveProtocol(tier.Protocol) == "responses")
            _ = ResponseEffort(tier.ReasoningEffort, name);
        else
            _ = ChatEffort(tier.ReasoningEffort, name);
    }

#pragma warning disable OPENAI001
    private static ChatReasoningEffortLevel? ChatEffort(string? effort, string name) => effort?.Trim().ToLowerInvariant() switch
    {
        null or "" => (ChatReasoningEffortLevel?)null,
        "none" => ChatReasoningEffortLevel.None,
        "minimal" => ChatReasoningEffortLevel.Minimal,
        "low" => ChatReasoningEffortLevel.Low,
        "medium" => ChatReasoningEffortLevel.Medium,
        "high" => ChatReasoningEffortLevel.High,
        _ => throw new OrgBindingsValidationException(
            $"Model tier '{name}' uses provider 'github_copilot' with unsupported reasoning_effort '{effort}' for protocol 'chat_completions'. Supported values: none, minimal, low, medium, high.")
    };

    private static ResponseReasoningEffortLevel? ResponseEffort(string? effort, string name) => effort?.Trim().ToLowerInvariant() switch
    {
        null or "" => (ResponseReasoningEffortLevel?)null,
        "none" => ResponseReasoningEffortLevel.None,
        "minimal" => ResponseReasoningEffortLevel.Minimal,
        "low" => ResponseReasoningEffortLevel.Low,
        "medium" => ResponseReasoningEffortLevel.Medium,
        "high" => ResponseReasoningEffortLevel.High,
        "xhigh" => ResponseReasoningEffortLevel.ExtraHigh,
        "max" => ResponseReasoningEffortLevel.Max,
        _ => throw new OrgBindingsValidationException(
            $"Model tier '{name}' uses provider 'github_copilot' with unsupported reasoning_effort '{effort}' for protocol 'responses'. Supported values: none, minimal, low, medium, high, xhigh, max.")
    };
#pragma warning restore OPENAI001

    private static void ValidateSettings(GitHubCopilotSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new OrgBindingsValidationException(
                "GitHub Copilot model provider requires a caller-supplied Copilot-authorized bearer token. Set [github_copilot].api_key or GITHUB_COPILOT_TOKEN; no login or token exchange is performed.");
        if (!Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new OrgBindingsValidationException(
                $"Invalid [github_copilot].endpoint '{settings.Endpoint}'. Expected an absolute http:// or https:// URL.");
        if (settings.IntegrationId.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new OrgBindingsValidationException(
                "[github_copilot].integration_id must be the token's registered integration ID, without whitespace or control characters.");
    }

    private static OpenAIClient CreateClient(GitHubCopilotSettings settings, HttpClient? httpClient)
    {
        ValidateSettings(settings);
        var options = new OpenAIClientOptions { Endpoint = new Uri(settings.Endpoint), RetryPolicy = new HostRetriedClientPolicy() };
        if (httpClient is not null)
            options.Transport = new HttpClientPipelineTransport(httpClient);
        options.AddPolicy(new CopilotHeadersPolicy(settings.IntegrationId), PipelinePosition.PerTry);
        return new OpenAIClient(new ApiKeyCredential(settings.ApiKey), options);
    }

    private sealed class CopilotHeadersPolicy(string integrationId) : PipelinePolicy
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
            message.Request.Headers.Set("Copilot-Integration-Id", integrationId);
            message.Request.Headers.Set("X-Initiator", "agent");
            message.Request.Headers.Set("User-Agent", "auto-org");
            message.Request.Headers.Set("X-GitHub-Api-Version", "2025-04-01");
        }
    }
}
