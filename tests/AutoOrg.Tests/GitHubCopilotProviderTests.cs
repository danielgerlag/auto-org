using System.ClientModel;
using System.Net;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.GitHubCopilot;
using AutoOrg.Runtime.Maf;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AutoOrg.Tests;

public sealed class GitHubCopilotProviderTests
{
    private const string AgentSpec = """
        org DirectCopilot version "1.0" {
          msg Task(id: Id)
          msg Done(id: Id)
          role Lead { sla: 1h on_timeout -> default_reject }
          agent Worker {
            harness { model: tier("chat"), max_turns: 2 }
            tools: []
            decisions: []
            receives: [Task]
            emits: [Done -> External]
            escalates_to: Lead
            directive: "Complete the task."
          }
        }
        """;

    [Fact]
    public async Task Settings_ParseSeparateProviderSection_AndPreferExplicitToken()
    {
        var parsed = OrgBindingsLoader.Parse("""
            [github_copilot]
            api_key = "explicit-copilot-token"
            endpoint = "https://copilot.example/api/"
            integration_id = "registered-integration"

            [models.tiers.chat]
            provider = "github_copilot"
            deployment = "gpt-4.1"
            protocol = "responses"
            """);
        var config = OrgRuntimeConfig.FromParsed(parsed, AorgParser.Parse(AgentSpec), null);
        var settings = GitHubCopilotSettings.FromConfig(config);
        Assert.Equal("explicit-copilot-token", settings.ApiKey);
        Assert.Equal("https://copilot.example/api", settings.Endpoint);
        Assert.Equal("registered-integration", settings.IntegrationId);
        Assert.Null(config.CopilotBinding);
        await using var driver = new GitHubCopilotChatDriver(config);
        driver.Validate(config);
    }

    [Fact]
    public async Task Credentials_RequireExplicitCopilotToken_AndNeverUseGenericGitHubCredentials()
    {
        var previous = Environment.GetEnvironmentVariable("GITHUB_COPILOT_TOKEN");
        var previousGitHub = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("GITHUB_COPILOT_TOKEN", null);
            Environment.SetEnvironmentVariable("GITHUB_TOKEN", "not-a-copilot-credential");
            var config = Config() with { Providers = null };
            await using var driver = new GitHubCopilotChatDriver(config);
            Assert.Contains("GITHUB_COPILOT_TOKEN",
                Assert.Throws<OrgBindingsValidationException>(() => driver.Validate(config)).Message);
            Assert.Throws<OrgBindingsValidationException>(() => driver.TryCreateChatClient(config.ModelTiers["chat"]));

            Environment.SetEnvironmentVariable("GITHUB_COPILOT_TOKEN", "environment-copilot-token");
            Assert.Equal("environment-copilot-token", GitHubCopilotSettings.FromConfig(config).ApiKey);
            Assert.Equal("test-copilot-token", GitHubCopilotSettings.FromConfig(Config()).ApiKey);
            Assert.Equal("environment-copilot-token", GitHubCopilotSettings.FromConfig(
                config.WithProviderValue("github_copilot", "api_key", "${UNRESOLVED_COPILOT_TOKEN}")).ApiKey);
            await using var fromEnvironment = new GitHubCopilotChatDriver(config);
            fromEnvironment.Validate(config);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_COPILOT_TOKEN", previous);
            Environment.SetEnvironmentVariable("GITHUB_TOKEN", previousGitHub);
        }
    }

    [Theory]
    [InlineData("copilot_sdk", "gpt-4.1", "protocol")]
    [InlineData("completions", "gpt-4.1", "protocol")]
    [InlineData("chat_completions", "", "model ID")]
    [InlineData("responses", "  ", "model ID")]
    public async Task Validation_RejectsUnsupportedProtocolsAndMissingModels(string protocol, string model, string error)
    {
        var tier = new ModelTierBinding(model, Protocol: protocol, Provider: "github_copilot");
        var config = Config(tier);
        await using var driver = new GitHubCopilotChatDriver(config);
        Assert.Contains(error, Assert.Throws<OrgBindingsValidationException>(() => driver.Validate(config)).Message);
        Assert.Throws<OrgBindingsValidationException>(() => driver.TryCreateChatClient(tier));
    }

    [Theory]
    [InlineData("tools")]
    [InlineData("empty_tools")]
    [InlineData("system")]
    public async Task Validation_RejectsHarnessOnlyOptions(string option)
    {
        var tier = Tier("chat_completions") with
        {
            AllowBuiltinTools = option == "tools" ? ["shell"] : option == "empty_tools" ? [] : null,
            SystemMessageMode = option == "system" ? "replace" : null
        };
        var config = Config(tier);
        await using var driver = new GitHubCopilotChatDriver(config);
        Assert.Contains("copilot_sdk",
            Assert.Throws<OrgBindingsValidationException>(() => driver.Validate(config)).Message);
    }

    [Theory]
    [InlineData("endpoint", "not-a-url")]
    [InlineData("endpoint", "file:///copilot")]
    [InlineData("integration_id", "bad\r\nInjected: true")]
    public async Task Validation_RejectsInvalidEndpointAndHeaders(string key, string value)
    {
        var config = Config().WithProviderValue("github_copilot", key, value);
        await using var driver = new GitHubCopilotChatDriver(config);
        Assert.Throws<OrgBindingsValidationException>(() => driver.Validate(config));
    }

    [Fact]
    public async Task Validation_RejectsJudges_AndDoesNotOfferEmbeddingsOrClaimSdkTiers()
    {
        var config = Config() with
        {
            DecisionTiers = new Dictionary<string, DecisionTierBinding>
            {
                ["judge"] = new("gpt-4.1", Provider: "github_copilot")
            }
        };
        await using var driver = new GitHubCopilotChatDriver(config);
        Assert.Contains("does not support judges",
            Assert.Throws<OrgBindingsValidationException>(() => driver.Validate(config)).Message);
        Assert.False(driver.HandlesJudge(config.DecisionTiers["judge"]));
        await Assert.ThrowsAsync<NotSupportedException>(() => driver.EvaluateJudgeAsync(null!, [], default));
        Assert.Null(driver.TryCreateEmbedder());
        Assert.Null(driver.TryCreateChatClient(Tier("") with { Provider = "copilot_sdk" }));
        var unrelated = config with
        {
            ModelTiers = new Dictionary<string, ModelTierBinding> { ["sdk"] = Tier("copilot_sdk") with { Provider = "copilot_sdk" } },
            DecisionTiers = new Dictionary<string, DecisionTierBinding>(),
            Providers = null
        };
        driver.Validate(unrelated);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" CHAT_COMPLETIONS ")]
    [InlineData("responses")]
    public async Task DirectClient_SendsModelAndRequiredHeaders_ReturnsToolProposalAndUsage_WithoutExecuting(string protocol)
    {
        using var handler = new CopilotHandler(_ => Json(ToolProposal(protocol)));
        using var http = new HttpClient(handler);
        var config = Config(Tier(protocol));
        await using var driver = new GitHubCopilotChatDriver(config, http);
        driver.Validate(config);
        var client = Assert.IsAssignableFrom<IChatClient>(driver.TryCreateChatClient(config.ModelTiers["chat"]));
        var executions = 0;
        var tool = AIFunctionFactory.Create((string value) => { executions++; return value; }, "lookup");
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Look up hello")],
            new ChatOptions { Tools = [tool] });

        Assert.Equal(0, executions);
        var proposal = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        Assert.Equal("lookup", proposal.Name);
        Assert.Equal("call_1", proposal.CallId);
        Assert.Equal("hello", proposal.Arguments!["value"]!.ToString());
        Assert.Equal(17, response.Usage!.InputTokenCount);
        Assert.Equal(6, response.Usage.OutputTokenCount);

        var request = Assert.Single(handler.Requests);
        AssertWire(request, protocol, "https://api.githubcopilot.com", "copilot-developer-cli");
        using var body = JsonDocument.Parse(request.Body);
        var function = body.RootElement.GetProperty("tools")[0];
        if (!IsResponses(protocol)) function = function.GetProperty("function");
        Assert.Equal("lookup", function.GetProperty("name").GetString());
        Assert.True(body.RootElement.TryGetProperty(IsResponses(protocol) ? "input" : "messages", out _));
    }

    [Fact]
    public async Task SummarizerClients_UseTheirTierProtocol_NotTheFirstClientCachedForTheModel()
    {
        using var handler = new CopilotHandler(r => Json(FinalResponse(
            r.Uri.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal) ? "responses" : "chat_completions")));
        using var http = new HttpClient(handler);
        await using var driver = new GitHubCopilotChatDriver(Config(), http);
        foreach (var protocol in new[] { "responses", "chat_completions" })
        {
            var client = driver.TryCreateChatClient(Tier(protocol))!;
            var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Summarize")]);
            Assert.Equal("Finished", response.Text);
        }
        Assert.Equal(["/responses", "/chat/completions"], handler.Requests.Select(r => r.Uri.AbsolutePath));
    }

    [Theory]
    [InlineData("chat_completions")]
    [InlineData("responses")]
    public async Task PreparedAgent_UsesNativeMafToolsAndWrappedBudgetClient(string protocol)
    {
        using var handler = new CopilotHandler(r => Json(r.Index == 0 ? ToolProposal(protocol) : FinalResponse(protocol)));
        using var http = new HttpClient(handler);
        var config = Config(Tier(protocol))
            .WithProviderValue("github_copilot", "endpoint", "https://copilot.example/api/")
            .WithProviderValue("github_copilot", "integration_id", "my-registered-integration");
        await using var driver = new GitHubCopilotChatDriver(config, http);
        var executions = 0;
        OrgHarnessEnforcingChatClient? wrapped = null;
        using var cts = new CancellationTokenSource();
        var request = Request(config, [AIFunctionFactory.Create((string value) => { executions++; return value; }, "lookup")],
            inner => wrapped = new OrgHarnessEnforcingChatClient(inner, "Worker", 2, 100), cts.Token);
        var prepared = await driver.PrepareAgentAsync(request);
        Assert.IsType<ChatClientAgent>(prepared.Agent);
        Assert.Equal(cts.Token, prepared.RunToken);
        var result = await prepared.Agent.RunAsync("Look up hello", cancellationToken: prepared.RunToken);

        Assert.Contains("Finished", result.ToString());
        Assert.Equal(1, executions);
        Assert.NotNull(wrapped);
        Assert.Equal(2, wrapped.TurnsUsed);
        Assert.Equal(46, wrapped.TokensUsed);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => AssertWire(r, protocol, "https://copilot.example/api", "my-registered-integration"));
        Assert.Contains("hello", handler.Requests[1].Body);
        if (IsResponses(protocol))
        {
            using var next = JsonDocument.Parse(handler.Requests[1].Body);
            var reasoning = Assert.Single(next.RootElement.GetProperty("input").EnumerateArray(),
                item => item.GetProperty("type").GetString() == "reasoning");
            Assert.Equal("opaque-reasoning-context", reasoning.GetProperty("encrypted_content").GetString());
        }
    }

    [Theory]
    [InlineData("chat_completions", "none", "none")]
    [InlineData("chat_completions", "minimal", "minimal")]
    [InlineData("chat_completions", "low", "low")]
    [InlineData("chat_completions", "medium", "medium")]
    [InlineData("chat_completions", " HIGH ", "high")]
    [InlineData("chat_completions", " ", null)]
    [InlineData("responses", "none", "none")]
    [InlineData("responses", "minimal", "minimal")]
    [InlineData("responses", "low", "low")]
    [InlineData("responses", "medium", "medium")]
    [InlineData("responses", "high", "high")]
    [InlineData("responses", " XHIGH ", "xhigh")]
    [InlineData("responses", "max", "max")]
    [InlineData("responses", " ", null)]
    public async Task PreparedAgent_ForwardsProtocolSpecificReasoningEffort(string protocol, string effort, string? expected)
    {
        using var handler = new CopilotHandler(_ => Json(FinalResponse(protocol)));
        using var http = new HttpClient(handler);
        var config = Config(Tier(protocol) with { ReasoningEffort = effort });
        await using var driver = new GitHubCopilotChatDriver(config, http);
        driver.Validate(config);
        var prepared = await driver.PrepareAgentAsync(Request(config, [], inner => inner));
        await prepared.Agent.RunAsync("Hello");

        var request = Assert.Single(handler.Requests);
        AssertWire(request, protocol, "https://api.githubcopilot.com", "copilot-developer-cli");
        using var body = JsonDocument.Parse(request.Body);
        var options = body.RootElement;
        if (IsResponses(protocol))
            options = options.TryGetProperty("reasoning", out var reasoning) ? reasoning : default;
        var hasEffort = options.ValueKind == JsonValueKind.Object
            && options.TryGetProperty(IsResponses(protocol) ? "effort" : "reasoning_effort", out _);
        Assert.Equal(expected is not null, hasEffort);
        if (expected is not null)
            Assert.Equal(expected, options.GetProperty(IsResponses(protocol) ? "effort" : "reasoning_effort").GetString());
    }

    [Theory]
    [InlineData("chat_completions", "xhigh")]
    [InlineData("chat_completions", "max")]
    [InlineData("chat_completions", "urgent")]
    [InlineData("responses", "urgent")]
    public async Task Validation_RejectsReasoningEffortOutsideTheProtocolSdkEnum(string protocol, string effort)
    {
        var config = Config(Tier(protocol) with { ReasoningEffort = effort });
        await using var driver = new GitHubCopilotChatDriver(config);
        var error = Assert.Throws<OrgBindingsValidationException>(() => driver.Validate(config));
        Assert.Contains("reasoning_effort", error.Message);
        Assert.Contains(protocol, error.Message);
        Assert.Contains(effort, error.Message);
        await Assert.ThrowsAsync<OrgBindingsValidationException>(() =>
            driver.PrepareAgentAsync(Request(config, [], inner => inner)));
    }

    [Fact]
    public async Task ResponsesThread_RoundTripsEncryptedReasoningThroughMafSessionSerialization()
    {
        using var handler = new CopilotHandler(r => Json(r.Index == 0 ? ToolProposal("responses") : FinalResponse("responses")));
        using var http = new HttpClient(handler);
        var config = Config(Tier("responses"));
        await using var driver = new GitHubCopilotChatDriver(config, http);
        var tool = AIFunctionFactory.Create((string value) => value, "lookup");
        var request = Request(config, [tool],
            inner => new OrgHarnessEnforcingChatClient(inner, "Worker", 2, 100));
        var prepared = await driver.PrepareAgentAsync(request);
        var session = await prepared.Agent.CreateSessionAsync();
        await prepared.Agent.RunAsync("Look up hello", session);
        var saved = await prepared.Agent.SerializeSessionAsync(session);

        var resumed = await driver.PrepareAgentAsync(request);
        var restored = await resumed.Agent.DeserializeSessionAsync(saved);
        await resumed.Agent.RunAsync("Continue", restored);
        Assert.Equal(3, handler.Requests.Count);
        using var body = JsonDocument.Parse(handler.Requests[2].Body);
        Assert.False(body.RootElement.TryGetProperty("previous_response_id", out _));
        var reasoning = Assert.Single(body.RootElement.GetProperty("input").EnumerateArray(),
            item => item.GetProperty("type").GetString() == "reasoning");
        Assert.Equal("rs_1", reasoning.GetProperty("id").GetString());
        Assert.Equal("opaque-reasoning-context", reasoning.GetProperty("encrypted_content").GetString());
    }

    [Theory]
    [InlineData("chat_completions", 1, 100, 1)]
    [InlineData("responses", 1, 100, 1)]
    [InlineData("chat_completions", 5, 22, 0)]
    [InlineData("responses", 5, 22, 0)]
    public async Task PreparedAgent_NativeHarnessRejectsTurnAndTokenOverruns(
        string protocol, int maxTurns, int maxTokens, int expectedToolExecutions)
    {
        using var handler = new CopilotHandler(_ => Json(ToolProposal(protocol)));
        using var http = new HttpClient(handler);
        var config = Config(Tier(protocol));
        await using var driver = new GitHubCopilotChatDriver(config, http);
        var executions = 0;
        var request = Request(config, [AIFunctionFactory.Create((string value) => { executions++; return value; }, "lookup")],
            inner => new OrgHarnessEnforcingChatClient(inner, "Worker", maxTurns, maxTokens));
        var prepared = await driver.PrepareAgentAsync(request);
        await Assert.ThrowsAsync<OrgHarnessBudgetExceededException>(() => prepared.Agent.RunAsync("Keep looking up hello"));
        Assert.Single(handler.Requests);
        Assert.Equal(expectedToolExecutions, executions);
    }

    [Theory]
    [InlineData("chat_completions", 401, "invalid_api_key", "Copilot token is not authorized")]
    [InlineData("responses", 403, "permission_denied", "Integration is not permitted")]
    [InlineData("chat_completions", 404, "model_not_found", "Model is not available")]
    [InlineData("responses", 400, "unsupported_model", "Model does not support responses")]
    public async Task ApiErrors_PreserveExplicitAuthModelAndProtocolFailures(
        string protocol, int status, string code, string message)
    {
        using var handler = new CopilotHandler(_ => new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { error = new { code, message, type = code } }),
                Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler);
        var tier = Tier(protocol);
        await using var driver = new GitHubCopilotChatDriver(Config(tier), http);
        var client = driver.TryCreateChatClient(tier)!;
        var error = await Assert.ThrowsAsync<ClientResultException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hello")]));
        Assert.Equal(status, error.Status);
        Assert.Contains(message, error.Message);
        Assert.Single(handler.Requests);
    }

    private static ModelTierBinding Tier(string protocol)
        => new("gpt-4.1", Protocol: protocol, Provider: "github_copilot");

    private static OrgRuntimeConfig Config(ModelTierBinding? tier = null) => new(
        ModelTiers: new Dictionary<string, ModelTierBinding> { ["chat"] = tier ?? Tier("") },
        DecisionTiers: new Dictionary<string, DecisionTierBinding>(),
        Providers: OrgRuntimeConfig.Section("github_copilot", ("api_key", "test-copilot-token")));

    private static ModelAgentRequest Request(
        OrgRuntimeConfig config, IList<AITool> tools, Func<IChatClient, IChatClient> wrap, CancellationToken token = default)
        => new()
        {
            Agent = AorgParser.Parse(AgentSpec).Agents[0],
            Tier = config.ModelTiers["chat"],
            Config = config,
            Instructions = "Use lookup before answering.",
            Tools = tools,
            MaxTurns = 2,
            MaxTotalTokens = 100,
            Wrap = wrap,
            CancellationToken = token
        };

    private static void AssertWire(CapturedRequest request, string protocol, string endpoint, string integration)
    {
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(endpoint + (IsResponses(protocol) ? "/responses" : "/chat/completions"), request.Uri.ToString());
        Assert.Equal("Bearer test-copilot-token", request.Headers["Authorization"]);
        Assert.Equal(integration, request.Headers["Copilot-Integration-Id"]);
        Assert.Equal("agent", request.Headers["X-Initiator"]);
        Assert.Equal("auto-org", request.Headers["User-Agent"]);
        Assert.Equal("2025-04-01", request.Headers["X-GitHub-Api-Version"]);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal("gpt-4.1", body.RootElement.GetProperty("model").GetString());
        if (IsResponses(protocol))
        {
            Assert.False(body.RootElement.GetProperty("store").GetBoolean());
            Assert.Contains(body.RootElement.GetProperty("include").EnumerateArray(),
                value => value.GetString() == "reasoning.encrypted_content");
            Assert.False(body.RootElement.TryGetProperty("previous_response_id", out _));
        }
    }

    private static bool IsResponses(string protocol) => GitHubCopilotProviders.EffectiveProtocol(protocol) == "responses";

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    private static string ToolProposal(string protocol) => IsResponses(protocol)
        ? """
          {"id":"resp_1","object":"response","created_at":1700000000,"status":"completed","model":"gpt-4.1",
           "output":[{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"opaque-reasoning-context"},
                     {"type":"function_call","id":"fc_1","call_id":"call_1","name":"lookup","arguments":"{\"value\":\"hello\"}","status":"completed"}],
           "usage":{"input_tokens":17,"output_tokens":6,"total_tokens":23,"input_tokens_details":{"cached_tokens":0},"output_tokens_details":{"reasoning_tokens":0}}}
          """
        : """
          {"id":"chatcmpl_1","object":"chat.completion","created":1700000000,"model":"gpt-4.1",
           "choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{\"value\":\"hello\"}"}}]},"finish_reason":"tool_calls"}],
           "usage":{"prompt_tokens":17,"completion_tokens":6,"total_tokens":23}}
          """;

    private static string FinalResponse(string protocol) => IsResponses(protocol)
        ? """
          {"id":"resp_2","object":"response","created_at":1700000001,"status":"completed","model":"gpt-4.1",
           "output":[{"type":"message","id":"msg_2","role":"assistant","status":"completed","content":[{"type":"output_text","text":"Finished","annotations":[]}]}],
           "usage":{"input_tokens":17,"output_tokens":6,"total_tokens":23,"input_tokens_details":{"cached_tokens":0},"output_tokens_details":{"reasoning_tokens":0}}}
          """
        : """
          {"id":"chatcmpl_2","object":"chat.completion","created":1700000001,"model":"gpt-4.1",
           "choices":[{"index":0,"message":{"role":"assistant","content":"Finished"},"finish_reason":"stop"}],
           "usage":{"prompt_tokens":17,"completion_tokens":6,"total_tokens":23}}
          """;

    private sealed record CapturedRequest(
        int Index, HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string Body);

    private sealed class CopilotHandler(Func<CapturedRequest, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var captured = new CapturedRequest(Requests.Count, request.Method, request.RequestUri!,
                request.Headers.ToDictionary(h => h.Key, h => string.Join(" ", h.Value), StringComparer.OrdinalIgnoreCase),
                await request.Content!.ReadAsStringAsync(cancellationToken));
            Requests.Add(captured);
            return respond(captured);
        }
    }
}
