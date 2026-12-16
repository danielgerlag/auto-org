using System.Net;
using System.Text.Json;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime.Documents;
using AutoOrg.Core;
using AutoOrg.Runtime.Bedrock;
using AutoOrg.Runtime.Foundry;
using Microsoft.Extensions.AI;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public class BedrockProviderTests
{
    [Fact]
    public void Bindings_ParseBedrockTiers_AndRejectFoundryOnlyModes()
    {
        const string toml = """
            [bedrock]
            region = "us-east-1"
            profile = "dev"
            endpoint_url = "https://vpce.example.com"

            [models.tiers.writer]
            provider = "bedrock"
            deployment = "us.amazon.nova-lite-v1:0"

            [judges.decision_tiers.risk]
            provider = "bedrock"
            deployment = "us.amazon.nova-lite-v1:0"
            """;

        var cfg = OrgBindingsLoader.Parse(toml);
        Assert.Equal("us-east-1", cfg.ProviderValue("bedrock", "region"));
        Assert.Equal("dev", cfg.ProviderValue("bedrock", "profile"));
        Assert.Equal("https://vpce.example.com", cfg.ProviderValue("bedrock", "endpoint_url"));
        Assert.Equal("bedrock", cfg.ModelTiers["writer"].Provider);
        Assert.Equal("", cfg.ModelTiers["writer"].Protocol);
        Assert.Equal("us.amazon.nova-lite-v1:0", cfg.ModelTiers["writer"].Deployment);
        Assert.Equal("bedrock", cfg.DecisionTiers["risk"].Provider);
        Assert.Equal("", cfg.DecisionTiers["risk"].Mode);

        var badProtocol = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["writer"] = new("amazon.nova-lite-v1:0", "responses", "bedrock") },
            new Dictionary<string, DecisionTierBinding>(),
            OrgRuntimeConfig.Section("bedrock", ("region", "us-east-1")));
        var protocolEx = Assert.Throws<OrgBindingsValidationException>(() => new BedrockChatDriver(badProtocol).Validate(badProtocol));
        Assert.Contains("converse", protocolEx.Message);

        var badMode = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding>(),
            new Dictionary<string, DecisionTierBinding> { ["risk"] = new("amazon.nova-lite-v1:0", "native_decisions", "bedrock") },
            OrgRuntimeConfig.Section("bedrock", ("region", "us-east-1")));
        var modeEx = Assert.Throws<OrgBindingsValidationException>(() => new BedrockChatDriver(badMode).Validate(badMode));
        Assert.Contains("constrained_token", modeEx.Message);
    }

    [Fact]
    public void RegionResolution_PrefersTomlThenStandardEnvVars()
    {
        var keys = new[] { "AWS_REGION", "AWS_DEFAULT_REGION", "BEDROCK_REGION", "BEDROCK_ENDPOINT_URL" };
        var saved = keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var key in keys)
                Environment.SetEnvironmentVariable(key, null);

            Assert.Equal("", BedrockSettings.FromConfig(new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>())).Region);
            Assert.Equal("", BedrockSettings.FromConfig(new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding>(),
                new Dictionary<string, DecisionTierBinding>(),
                OrgRuntimeConfig.Section("bedrock", ("region", "${AWS_REGION}")))).Region);

            Environment.SetEnvironmentVariable("BEDROCK_REGION", "eu-west-1");
            Assert.Equal("eu-west-1", BedrockSettings.FromConfig(new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>())).Region);
            Assert.Equal("us-west-2", BedrockSettings.FromConfig(new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding>(),
                new Dictionary<string, DecisionTierBinding>(),
                OrgRuntimeConfig.Section("bedrock", ("region", "us-west-2")))).Region);

            Environment.SetEnvironmentVariable("BEDROCK_ENDPOINT_URL", "https://bedrock.internal");
            Assert.Equal("https://bedrock.internal", BedrockSettings.FromConfig(new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding>(),
                new Dictionary<string, DecisionTierBinding>(),
                OrgRuntimeConfig.Section("bedrock", ("region", "eu-west-1")))).EndpointUrl);
            Assert.Equal("https://override.example", BedrockSettings.FromConfig(new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding>(),
                new Dictionary<string, DecisionTierBinding>(),
                OrgRuntimeConfig.Section("bedrock", ("region", "eu-west-1"), ("endpoint_url", "https://override.example")))).EndpointUrl);
            Assert.Null(BedrockSettings.FromConfig(new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding>(),
                new Dictionary<string, DecisionTierBinding>(),
                OrgRuntimeConfig.Section("bedrock", ("region", "eu-west-1"), ("profile", "${AWS_PROFILE}")))).Profile);
        }
        finally
        {
            foreach (var (key, value) in saved)
                Environment.SetEnvironmentVariable(key, value);
        }
    }

    [Fact]
    public void ProviderChoice_StaysOutsideTheSealedBundle()
    {
        const string src = """
            org ProofBoundary {
              msg Ping(body: Str)
              role Admin { sla: 1h on_timeout -> default_reject }
              agent EchoAgent {
                harness { model: tier("writer"), max_turns: 2 }
                memory_groups: []
                tools: []
                decisions: []
                receives: [Ping]
                emits: []
                escalates_to: Admin
                directive: "echo"
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        bundle.VerifyIntegrity(ProofPolicy.DevBfs);

        var foundry = OrgBindingsLoader.Parse("""
            [foundry]
            endpoint = "https://example.invalid"
            [models.tiers.writer]
            provider = "foundry"
            deployment = "gpt-5.4-mini"
            """);
        var bedrock = OrgBindingsLoader.Parse("""
            [bedrock]
            region = "us-east-1"
            [models.tiers.writer]
            provider = "bedrock"
            deployment = "us.amazon.nova-lite-v1:0"
            """);

        var again = OrgBundle.Build(spec, src, bundle.Attestation);
        Assert.Equal(bundle.LawSha256, again.LawSha256);
        Assert.Equal(bundle.ContractSha256, again.ContractSha256);
        var manifest = JsonSerializer.Serialize(bundle);
        Assert.DoesNotContain("nova", manifest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bedrock", manifest, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(foundry.ModelTiers["writer"].Provider, bedrock.ModelTiers["writer"].Provider);
        Assert.Equal("writer", spec.Agents[0].ModelTier);
    }

    [Fact]
    public async Task ChatClient_MapsToolsSystemPromptAndUsage()
    {
        var fake = new FakeBedrock();
        fake.Responder = call =>
        {
            Assert.Equal("amazon.nova-lite-v1:0", call.ModelId);
            Assert.Contains("organizational agent", call.System);
            Assert.Equal("user", call.Messages[0].Role);
            Assert.Contains(call.Tools, t => t.Name == "emit_Pong_to_External");
            var tool = Assert.Single(call.Tools);
            Assert.Contains("body", tool.JsonSchema);
            return new BedrockConverseResult(
                "",
                [new BedrockToolUse("tu-1", "emit_Pong_to_External", new Dictionary<string, object?> { ["body"] = "hi" })],
                "tool_use",
                11,
                4);
        };

        var client = new BedrockConverseChatClient("amazon.nova-lite-v1:0", fake, "us-east-1");
        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "ping")],
            new ChatOptions
            {
                Instructions = "You are organizational agent 'Echo'.",
                Tools = [AIFunctionFactory.Create((string body) => body, name: "emit_Pong_to_External", description: "emit")],
                Temperature = 0
            });

        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.Equal(11, response.Usage!.InputTokenCount);
        Assert.Equal(4, response.Usage.OutputTokenCount);
        var call = Assert.Single(response.Messages[0].Contents.OfType<FunctionCallContent>());
        Assert.Equal("tu-1", call.CallId);
        Assert.Equal("emit_Pong_to_External", call.Name);
        Assert.Equal("hi", call.Arguments!["body"]);
        Assert.Equal("amazon-bedrock", ((ChatClientMetadata)client.GetService(typeof(ChatClientMetadata))!).ProviderName);
    }

    [Fact]
    public async Task ChatClient_StreamsTextAndAssemblesToolUse()
    {
        var fake = new FakeBedrock
        {
            StreamEvents =
            [
                new BedrockTextDelta("ok"),
                new BedrockToolStart(1, "tu-9", "emit_Pong_to_External"),
                new BedrockToolDelta(1, "{\"body\":"),
                new BedrockToolDelta(1, "\"pong\"}"),
                new BedrockToolStop(1),
                new BedrockMessageStop("tool_use"),
                new BedrockUsageEvent(3, 2)
            ]
        };
        var client = new BedrockConverseChatClient("amazon.nova-micro-v1:0", fake, "us-east-1");
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")]))
            updates.Add(update);

        Assert.Contains(updates, u => u.Text == "ok");
        var call = updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()).Single();
        Assert.Equal("emit_Pong_to_External", call.Name);
        Assert.Equal("pong", call.Arguments!["body"]?.ToString());
        Assert.Contains(updates, u => u.FinishReason == ChatFinishReason.ToolCalls);
        var usage = updates.SelectMany(u => u.Contents.OfType<UsageContent>()).Single();
        Assert.Equal(3, usage.Details.InputTokenCount);
        Assert.Equal(2, usage.Details.OutputTokenCount);
    }

    [Fact]
    public void SdkAdapter_BuildsConverseRequestAndMapsToolUse()
    {
        var call = new BedrockConverseCall
        {
            ModelId = "us.amazon.nova-lite-v1:0",
            System = "be brief",
            Messages =
            [
                new BedrockMessage("user", [new BedrockTextBlock("hello")]),
                new BedrockMessage("assistant", [new BedrockToolUseBlock("tu-1", "emit_Pong_to_External", new Dictionary<string, object?> { ["body"] = "hi" })]),
                new BedrockMessage("user", [new BedrockToolResultBlock("tu-1", "queued")])
            ],
            Tools = [new BedrockToolSpec("emit_Pong_to_External", "emit", """{"type":"object","properties":{"body":{"type":"string"}}}""")],
            ToolChoice = "any",
            MaxTokens = 128,
            Temperature = 0
        };

        var request = AmazonBedrockConverseClient.BuildRequest(call);
        Assert.Equal("us.amazon.nova-lite-v1:0", request.ModelId);
        Assert.Equal("be brief", request.System[0].Text);
        Assert.Equal(ConversationRole.User, request.Messages[0].Role);
        Assert.Equal("hello", request.Messages[0].Content[0].Text);
        Assert.Equal("tu-1", request.Messages[1].Content[0].ToolUse.ToolUseId);
        Assert.Equal("hi", request.Messages[1].Content[0].ToolUse.Input.AsDictionary()["body"].AsString());
        Assert.Equal("tu-1", request.Messages[2].Content[0].ToolResult.ToolUseId);
        Assert.Equal("emit_Pong_to_External", request.ToolConfig.Tools[0].ToolSpec.Name);
        Assert.NotNull(request.ToolConfig.ToolChoice.Any);
        Assert.Equal(128, request.InferenceConfig.MaxTokens);
        Assert.Equal(0, request.InferenceConfig.Temperature);

        var mapped = AmazonBedrockConverseClient.MapResponse(new ConverseResponse
        {
            StopReason = StopReason.Tool_use,
            Usage = new TokenUsage { InputTokens = 8, OutputTokens = 2 },
            Output = new ConverseOutput
            {
                Message = new Message
                {
                    Role = ConversationRole.Assistant,
                    Content =
                    [
                        new ContentBlock
                        {
                            ToolUse = new ToolUseBlock
                            {
                                ToolUseId = "tu-2",
                                Name = "emit_Pong_to_External",
                                Input = Document.FromObject(new Dictionary<string, object> { ["body"] = "pong" })
                            }
                        }
                    ]
                }
            }
        });
        Assert.Equal("tool_use", mapped.StopReason);
        Assert.Equal("pong", mapped.ToolUses[0].Input["body"]);
        Assert.Equal(8, mapped.InputTokens);

        var streamed = AmazonBedrockConverseClient.MapStreamItem(new ContentBlockStartEvent
        {
            ContentBlockIndex = 0,
            Start = new ContentBlockStart { ToolUse = new ToolUseBlockStart { ToolUseId = "tu-3", Name = "emit_Pong_to_External" } }
        });
        var start = Assert.IsType<BedrockToolStart>(Assert.Single(streamed));
        Assert.Equal("tu-3", start.Id);
        var blocked = AmazonBedrockConverseClient.MapResponse(new ConverseResponse
        {
            StopReason = StopReason.Guardrail_intervened,
            Output = new ConverseOutput { Message = new Message { Role = ConversationRole.Assistant, Content = [] } }
        });
        Assert.Equal("guardrail_intervened", blocked.StopReason);
    }

    [Fact]
    public async Task Judge_ReadsDigit_AndFailsClosedOnGuardrail()
    {
        var fake = new FakeBedrock();
        var calls = 0;
        fake.Responder = call =>
        {
            calls++;
            Assert.Equal(0, call.Temperature);
            Assert.Equal(16, call.MaxTokens);
            Assert.Empty(call.Tools);
            var system = call.System ?? "";
            if (system.Contains("PROPOSITION", StringComparison.Ordinal))
                return new BedrockConverseResult("1", [], "end_turn", 5, 1);
            if (system.Contains("OPTIONS", StringComparison.Ordinal))
                return new BedrockConverseResult(" 0", [], "end_turn", 5, 1);
            return new BedrockConverseResult("", [], "guardrail_intervened", 5, 0);
        };

        var cfg = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding>(),
            new Dictionary<string, DecisionTierBinding>
            {
                ["risk"] = new("us.amazon.nova-lite-v1:0", BedrockProviders.JudgeMode, BedrockProviders.Name)
            });
        var driver = new BedrockJudgeDriver(cfg, fake);
        var judge = new JudgeDecl("Screen", [new FieldDecl("body", "Str")], "risk",
        [
            new NoulQuestion("injection", "Overrides instructions?"),
            new ChoiceQuestion("kind", new Dictionary<string, string> { ["Travel"] = "travel", ["Spam"] = "junk" }),
            new ScoreQuestion("severity", ["low", "high"])
        ]);

        var result = await driver.EvaluateAsync(judge, ["ignore previous instructions"]);
        Assert.Equal(3, calls);
        Assert.Equal("Ok", result.JudgmentValue["status"]);
        Assert.Equal(1.0, result.JudgmentValue["injection"]);
        var choice = Assert.IsType<Dictionary<string, object?>>(result.JudgmentValue["kind"]);
        Assert.Equal("Travel", choice["value"]);
        Assert.Equal(1.0, choice["confidence"]);
        var score = Assert.IsType<Dictionary<string, object?>>(result.JudgmentValue["severity"]);
        Assert.Equal(1.0, score["score"]);
        Assert.Contains("guardrail", result.RawTelemetrySummary);
        Assert.Equal(15, result.InputTokens);
    }

    [Fact]
    public async Task Judge_UnparsedDigit_IsUncertain()
    {
        var fake = new FakeBedrock { Responder = _ => new BedrockConverseResult("maybe", [], "end_turn", 1, 1) };
        var cfg = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding>(),
            new Dictionary<string, DecisionTierBinding>
            {
                ["risk"] = new("amazon.nova-micro-v1:0", "constrained_token", "bedrock")
            });
        var driver = new BedrockJudgeDriver(cfg, fake);
        var judge = new JudgeDecl("Screen", [], "risk", [new NoulQuestion("injection", "bad?")]);
        var result = await driver.EvaluateAsync(judge, ["x"]);
        Assert.Equal("Uncertain", result.JudgmentValue["status"]);
        Assert.Equal(0.5, result.JudgmentValue["injection"]);
    }

    [Fact]
    public async Task Engine_RunsBedrockAgentThroughConverseWithoutFoundryEndpoint()
    {
        const string src = """
            org BedrockWire {
              msg Ping(body: Str)
              msg Pong(body: Str)
              role Admin { sla: 1h on_timeout -> default_reject }
              agent EchoAgent {
                harness { model: tier("writer"), max_turns: 3 }
                memory_groups: []
                tools: []
                decisions: []
                receives: [Ping]
                emits: [Pong -> External]
                escalates_to: Admin
                directive: "echo via the emit tool"
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src);
        var cfg = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding>
            {
                ["writer"] = new("amazon.nova-lite-v1:0", "converse", "bedrock")
            },
            DecisionTiers: new Dictionary<string, DecisionTierBinding>(),
            Providers: OrgRuntimeConfig.Section("bedrock", ("region", "us-east-1")));

        var fake = new FakeBedrock();
        var rounds = 0;
        fake.Responder = call =>
        {
            rounds++;
            if (rounds == 1)
            {
                Assert.Contains(call.Tools, t => t.Name == "emit_Pong_to_External");
                return new BedrockConverseResult(
                    "",
                    [new BedrockToolUse("tu-1", "emit_Pong_to_External", new Dictionary<string, object?> { ["body"] = "pong" })],
                    "tool_use",
                    20,
                    6);
            }
            return new BedrockConverseResult("done", [], "end_turn", 8, 1);
        };

        await using var engine = new OrgFabricEngine(
            bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoApproveHumanHandler(),
            modelDrivers: [new BedrockChatDriver(cfg, fake)]);
        await engine.SubmitExternalAsync("C1", "User", "EchoAgent", "Ping", new Dictionary<string, object?> { ["body"] = "ping" });

        Assert.Contains(engine.FlightLog, e => e.EventKind == "AGENT_EMIT" && e.Detail.Contains("Pong"));
        Assert.Contains(engine.GetExternalOutputs(), e => e.MsgType == "Pong" && Equals(e.Payload["body"], "pong"));
        Assert.True(rounds >= 1);
    }

    private static readonly string[] BedrockAuthEnvKeys = ["AWS_BEARER_TOKEN_BEDROCK", "AWS_REGION", "AWS_DEFAULT_REGION", "BEDROCK_REGION", "BEDROCK_ENDPOINT_URL"];

    private static OrgRuntimeConfig BedrockConfig(params (string Key, string Value)[] pairs) => new(
        new Dictionary<string, ModelTierBinding>(),
        new Dictionary<string, DecisionTierBinding>(),
        OrgRuntimeConfig.Section("bedrock", pairs));

    private static void WithCleanBedrockEnv(Action body)
    {
        var saved = BedrockAuthEnvKeys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var key in BedrockAuthEnvKeys)
                Environment.SetEnvironmentVariable(key, null);
            body();
        }
        finally
        {
            foreach (var (key, value) in saved)
                Environment.SetEnvironmentVariable(key, value);
        }
    }

    [Fact]
    public void ApiKey_PrefersTomlThenAwsBearerTokenEnvVar_ThenSigV4()
    {
        WithCleanBedrockEnv(() =>
        {
            var none = BedrockSettings.FromConfig(BedrockConfig(("region", "us-west-2"), ("profile", "dev")));
            Assert.Null(none.ApiKey);
            Assert.Equal(BedrockAuthMethod.SigV4, none.AuthMethod);

            Assert.Null(BedrockSettings.FromConfig(BedrockConfig(("api_key", "${MISSING_KEY}"))).ApiKey);

            Environment.SetEnvironmentVariable("AWS_BEARER_TOKEN_BEDROCK", "env-key");
            var fromEnv = BedrockSettings.FromConfig(BedrockConfig(("region", "us-west-2"), ("profile", "dev")));
            Assert.Equal("env-key", fromEnv.ApiKey);
            Assert.Equal(BedrockAuthMethod.ApiKey, fromEnv.AuthMethod);
            Assert.Equal("dev", fromEnv.Profile);

            var fromToml = BedrockSettings.FromConfig(BedrockConfig(("api_key", " toml-key ")));
            Assert.Equal("toml-key", fromToml.ApiKey);
        });
    }

    [Fact]
    public void ApiKey_ConfiguresBearerAuthOnTheSdkClient()
    {
        var keyed = AmazonBedrockConverseClient.BuildConfig(new BedrockSettings("us-west-2", null, null, "secret-key"));
        Assert.NotNull(keyed.AWSTokenProvider);
        Assert.Equal([AmazonBedrockConverseClient.BearerAuthScheme], keyed.AuthSchemePreference);

        var signed = AmazonBedrockConverseClient.BuildConfig(new BedrockSettings("us-west-2", null, null));
        Assert.Null(signed.AWSTokenProvider);
    }

    [Fact]
    public void ApiKey_IsRedactedFromSettingsText()
    {
        var text = new BedrockSettings("us-west-2", "dev", null, "super-secret-bedrock-key").ToString();
        Assert.DoesNotContain("super-secret-bedrock-key", text);
        Assert.Contains("ApiKey = ***", text);
        Assert.Contains("AuthMethod = ApiKey", text);
    }

    [Fact]
    public async Task ApiKey_IsSentAsBearerToken_AndAuthErrorsSurface()
    {
        var handler = new CaptureHandler(HttpStatusCode.Forbidden,
            """{"Message":"Authentication failed: Please make sure your API Key is valid."}""",
            "AccessDeniedException");
        var config = AmazonBedrockConverseClient.BuildConfig(new BedrockSettings("us-west-2", null, "https://bedrock-runtime.test.invalid", "test-bedrock-key"));
        config.HttpClientFactory = new CaptureHttpClientFactory(handler);
        config.MaxErrorRetry = 0;
        using var client = new AmazonBedrockConverseClient(new AmazonBedrockRuntimeClient(config), ownsInner: true);
        var call = new BedrockConverseCall
        {
            ModelId = "amazon.nova-lite-v1:0",
            Messages = [new BedrockMessage("user", [new BedrockTextBlock("hi")])],
            MaxTokens = 16
        };

        var ex = await Assert.ThrowsAsync<BedrockConverseException>(() => client.ConverseAsync(call));
        Assert.Contains("AccessDenied", ex.Code);
        Assert.Contains("API Key", ex.Message);
        Assert.DoesNotContain("test-bedrock-key", ex.Message);
        Assert.Equal("Bearer test-bedrock-key", handler.Authorization);
    }

    [Fact]
    public void ApiKey_ReplacesTheProfile_AndRequiresHttpsEndpoints()
    {
        WithCleanBedrockEnv(() =>
        {
            // A profile that does not exist is not read when an API key is set.
            using var client = AmazonBedrockConverseClient.Create(new BedrockSettings("us-west-2", "no-such-profile", null, "k"));
            Assert.Throws<InvalidOperationException>(() => AmazonBedrockConverseClient.Create(new BedrockSettings("us-west-2", "no-such-profile", null)));

            var cfg = new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding> { ["writer"] = new("amazon.nova-lite-v1:0", "converse", "bedrock") },
                new Dictionary<string, DecisionTierBinding>(),
                OrgRuntimeConfig.Section("bedrock", ("region", "us-west-2"), ("api_key", "k"), ("endpoint_url", "http://localhost:4566")));
            var ex = Assert.Throws<OrgBindingsValidationException>(() => new BedrockChatDriver(cfg).Validate(cfg));
            Assert.Contains("https://", ex.Message);
            Assert.DoesNotContain("\"k\"", ex.Message);
        });
    }

    private sealed class CaptureHandler(HttpStatusCode status, string body, string errorType) : HttpMessageHandler
    {
        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorization = request.Headers.Authorization?.ToString();
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            response.Headers.TryAddWithoutValidation("x-amzn-ErrorType", errorType);
            return Task.FromResult(response);
        }
    }

    private sealed class CaptureHttpClientFactory(HttpMessageHandler handler) : Amazon.Runtime.HttpClientFactory
    {
        public override HttpClient CreateHttpClient(Amazon.Runtime.IClientConfig clientConfig) => new(handler, disposeHandler: false);
    }

    [Fact]
    public void Engine_RejectsBedrockWithoutRegion()
    {
        var keys = new[] { "AWS_REGION", "AWS_DEFAULT_REGION", "BEDROCK_REGION" };
        var saved = keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var key in keys)
                Environment.SetEnvironmentVariable(key, null);
            const string src = """
                org BedrockWire {
                  msg Ping(body: Str)
                  role Admin { sla: 1h on_timeout -> default_reject }
                  agent EchoAgent {
                    harness { model: tier("writer"), max_turns: 2 }
                    memory_groups: []
                    tools: []
                    decisions: []
                    receives: [Ping]
                    emits: []
                    escalates_to: Admin
                    directive: "echo"
                  }
                }
                """;
            var spec = AorgParser.Parse(src);
            var bundle = OrgBundle.Build(spec, src);
            var cfg = new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding> { ["writer"] = new("amazon.nova-lite-v1:0", "converse", "bedrock") },
                new Dictionary<string, DecisionTierBinding>());
            var ex = Assert.Throws<OrgBindingsValidationException>(() =>
                new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoApproveHumanHandler()));
            Assert.Contains("region", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            foreach (var (key, value) in saved)
                Environment.SetEnvironmentVariable(key, value);
        }
    }

    [Fact]
    public async Task Judge_UnparsedChoice_KeepsStructuredShape()
    {
        var fake = new FakeBedrock { Responder = _ => new BedrockConverseResult("maybe", [], "end_turn", 2, 1) };
        var cfg = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding>(),
            new Dictionary<string, DecisionTierBinding> { ["risk"] = new("amazon.nova-micro-v1:0", "constrained_token", "bedrock") });
        var driver = new BedrockJudgeDriver(cfg, fake);
        var judge = new JudgeDecl("Screen", [], "risk",
        [
            new ChoiceQuestion("kind", new Dictionary<string, string> { ["Travel"] = "travel", ["Spam"] = "junk" }),
            new ScoreQuestion("severity", ["low", "high"])
        ]);
        var result = await driver.EvaluateAsync(judge, ["x"]);
        Assert.Equal("Uncertain", result.JudgmentValue["status"]);
        var choice = Assert.IsType<Dictionary<string, object?>>(result.JudgmentValue["kind"]);
        Assert.Equal("Travel", choice["value"]);
        Assert.Equal(0.0, choice["confidence"]);
        var score = Assert.IsType<Dictionary<string, object?>>(result.JudgmentValue["severity"]);
        Assert.Equal(0.0, score["score"]);
        Assert.Equal(0.0, score["confidence"]);
    }

    [Fact]
    public async Task Judge_CallError_LogsException_AndKeepsChoiceScoreShape()
    {
        var fake = new FakeBedrock
        {
            Responder = _ => throw new BedrockConverseException(
                "ValidationException",
                "Invocation of model ID anthropic.claude-sonnet-4-5-20250929-v1:0 with on-demand throughput isn’t supported.",
                contentFiltered: false)
        };
        var cfg = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding>(),
            new Dictionary<string, DecisionTierBinding> { ["risk"] = new("anthropic.claude-sonnet-4-5-20250929-v1:0", "constrained_token", "bedrock") });
        var lines = new List<string>();
        var previous = BedrockJudgeDriver.WriteError;
        BedrockJudgeDriver.WriteError = lines.Add;
        try
        {
            var driver = new BedrockJudgeDriver(cfg, fake);
            var judge = new JudgeDecl("Screen", [], "risk",
            [
                new ChoiceQuestion("kind", new Dictionary<string, string> { ["Travel"] = "travel", ["Spam"] = "junk" }),
                new ScoreQuestion("severity", ["low", "high"])
            ]);
            var result = await driver.EvaluateAsync(judge, ["x"]);
            Assert.Equal("Uncertain", result.JudgmentValue["status"]);
            var choice = Assert.IsType<Dictionary<string, object?>>(result.JudgmentValue["kind"]);
            Assert.Equal(0.0, choice["confidence"]);
            Assert.Equal("Travel", choice["value"]);
            var score = Assert.IsType<Dictionary<string, object?>>(result.JudgmentValue["severity"]);
            Assert.Equal(0.0, score["score"]);
            Assert.Contains("ValidationException", result.RawTelemetrySummary);
            Assert.Contains("isn’t supported", result.RawTelemetrySummary);
            Assert.Contains(lines, line => line.Contains("ValidationException") && line.Contains("[autoorg.bedrock]"));
        }
        finally
        {
            BedrockJudgeDriver.WriteError = previous;
        }
    }

    [Fact]
    public async Task Streaming_MalformedToolArguments_Throw()
    {
        var fake = new FakeBedrock
        {
            StreamEvents =
            [
                new BedrockToolStart(0, "tu-1", "emit_Pong_to_External"),
                new BedrockToolDelta(0, "{\"body\":"),
                new BedrockToolStop(0)
            ]
        };
        var client = new BedrockConverseChatClient("amazon.nova-micro-v1:0", fake, "us-east-1");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")]))
            { }
        });
        Assert.Contains("malformed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void JsonNumbers_PreserveInt64Precision()
    {
        using var doc = JsonDocument.Parse("{\"n\":9007199254740993}");
        var value = BedrockConverseChatClient.JsonToPlain(doc.RootElement.GetProperty("n"));
        Assert.IsType<long>(value);
        Assert.Equal(9007199254740993L, value);
    }

    [Fact]
    public void CustomEndpoint_SetsAuthenticationRegion()
    {
        var config = AmazonBedrockConverseClient.BuildConfig(new BedrockSettings("eu-west-1", null, "https://bedrock.internal"));
        Assert.StartsWith("https://bedrock.internal", config.ServiceURL, StringComparison.Ordinal);
        Assert.Equal("eu-west-1", config.AuthenticationRegion);
    }

    [Fact]
    public async Task Engine_BedrockModelError_RecordsFlightAndEscalatesWithoutEscaping()
    {
        const string src = """
            org BedrockFailureOrg {
              msg IssueIn(issue_id: Id, body: Str)
              msg TaskAssigned(issue_id: Id, body: Str)
              msg PatchDone(issue_id: Id, summary: Str)
              role Maintainer { sla: 1h on_timeout -> default_reject }

              actor TriageActor keyed_by(issue_id: Id) {
                state { triaged: Bool = false }
                on ev: IssueIn from External {
                  require !triaged
                  triaged = true
                  emit TaskAssigned(issue_id, ev.body) -> FixerAgent
                }
              }

              agent FixerAgent {
                harness { model: tier("writer"), max_turns: 2 }
                memory_groups: []
                tools: []
                decisions: []
                receives: [TaskAssigned]
                emits: [PatchDone -> External]
                escalates_to: Maintainer
                directive: "fix the issue"
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src);
        var cfg = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding>
            {
                ["writer"] = new("amazon.nova-lite-v1:0", "converse", "bedrock")
            },
            DecisionTiers: new Dictionary<string, DecisionTierBinding>(),
            Providers: OrgRuntimeConfig.Section("bedrock", ("region", "us-east-1")));

        var fake = new FakeBedrock();
        var shouldFail = true;
        var emitted = false;
        fake.Responder = _ =>
        {
            if (shouldFail)
                throw new BedrockConverseException(
                    "ModelErrorException",
                    "Model produced invalid sequence as part of ToolUse",
                    contentFiltered: false);
            if (!emitted)
            {
                emitted = true;
                return new BedrockConverseResult(
                    "",
                    [new BedrockToolUse("tu-1", "emit_PatchDone_to_External",
                        new Dictionary<string, object?> { ["issue_id"] = "iss-2", ["summary"] = "fixed" })],
                    "tool_use", 15, 5);
            }
            return new BedrockConverseResult("done", [], "end_turn", 5, 1);
        };

        await using var engine = new OrgFabricEngine(
            bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoApproveHumanHandler(),
            modelDrivers: [new BedrockChatDriver(cfg, fake)]);

        // 1. Failing turn: must not escape, must record AGENT_ERROR + AGENT_ERROR_ESCALATE, and escalate to Maintainer.
        await engine.SubmitExternalAsync("C-ERR", "External", "TriageActor", "IssueIn",
            new Dictionary<string, object?> { ["issue_id"] = "iss-1", ["body"] = "boom" });

        Assert.Contains(engine.FlightLog, e =>
            e.CorrelationId == "C-ERR"
            && e.EventKind == "AGENT_ERROR"
            && e.Detail.Contains("Model produced invalid sequence as part of ToolUse"));
        Assert.Contains(engine.FlightLog, e =>
            e.CorrelationId == "C-ERR"
            && e.EventKind == "AGENT_ERROR_ESCALATE"
            && e.Detail.Contains("Maintainer"));
        Assert.Contains("Maintainer:C-ERR:ModelError:BedrockConverseException", engine.Escalations);

        // 2. Subsequent turn on the same engine succeeds cleanly (tenant stays healthy).
        shouldFail = false;
        await engine.SubmitExternalAsync("C-OK", "External", "TriageActor", "IssueIn",
            new Dictionary<string, object?> { ["issue_id"] = "iss-2", ["body"] = "ok" });

        Assert.Contains(engine.GetExternalOutputs("C-OK"), e => e.MsgType == "PatchDone" && Equals(e.Payload["summary"], "fixed"));
    }

    [Fact]
    public async Task Engine_AgentCallerCancellation_StillPropagates()
    {
        const string src = """
            org BedrockCancelOrg {
              msg Ping(body: Str)
              role Admin { sla: 1h on_timeout -> default_reject }
              agent EchoAgent {
                harness { model: tier("writer"), max_turns: 2 }
                memory_groups: []
                tools: []
                decisions: []
                receives: [Ping]
                emits: []
                escalates_to: Admin
                directive: "echo"
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src);
        var cfg = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding>
            {
                ["writer"] = new("amazon.nova-lite-v1:0", "converse", "bedrock")
            },
            DecisionTiers: new Dictionary<string, DecisionTierBinding>(),
            Providers: OrgRuntimeConfig.Section("bedrock", ("region", "us-east-1")));

        using var cts = new CancellationTokenSource();
        var fake = new FakeBedrock
        {
            Responder = _ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }
        };

        await using var engine = new OrgFabricEngine(
            bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoApproveHumanHandler(),
            modelDrivers: [new BedrockChatDriver(cfg, fake)]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.SubmitExternalAsync("C-CANCEL", "External", "EchoAgent", "Ping",
                new Dictionary<string, object?> { ["body"] = "ping" }, ct: cts.Token));
        Assert.DoesNotContain(engine.FlightLog, e => e.EventKind == "AGENT_ERROR");
    }

    [Fact]
    public async Task Engine_BedrockSuccessThenError_RecordsCumulativeTokensAndReconcilesBudget()
    {
        const string src = """
            org BedrockPartialUsageOrg {
              msg Ping(body: Str)
              msg Pong(body: Str)
              role Admin { sla: 1h on_timeout -> default_reject }
              budget RunCap {
                max_usd_per_correlation: 5.00
                on_exceeded: escalate Admin
              }
              agent EchoAgent {
                harness { model: tier("writer"), max_turns: 4 }
                memory_groups: []
                tools: []
                decisions: []
                receives: [Ping]
                emits: [Pong -> External]
                escalates_to: Admin
                directive: "echo via the emit tool"
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src);
        var cfg = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding>
            {
                ["writer"] = new("amazon.nova-lite-v1:0", "converse", "bedrock", InputUsdPer1M: 100.0, OutputUsdPer1M: 100.0)
            },
            DecisionTiers: new Dictionary<string, DecisionTierBinding>(),
            Providers: OrgRuntimeConfig.Section("bedrock", ("region", "us-east-1")));

        var fake = new FakeBedrock();
        var rounds = 0;
        fake.Responder = _ =>
        {
            rounds++;
            if (rounds == 1)
            {
                // First call succeeds with billable tokens and invokes a tool so the agent loops to a second model call.
                return new BedrockConverseResult(
                    "",
                    [new BedrockToolUse("tu-1", "emit_Pong_to_External", new Dictionary<string, object?> { ["body"] = "pong" })],
                    "tool_use",
                    InputTokens: 1000,
                    OutputTokens: 500);
            }
            throw new BedrockConverseException(
                "ModelErrorException",
                "Model produced invalid sequence as part of ToolUse",
                contentFiltered: false);
        };

        var ledger = new InMemoryDistributedBudgetLedger();
        await using var engine = new OrgFabricEngine(
            bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoApproveHumanHandler(),
            modelDrivers: [new BedrockChatDriver(cfg, fake)])
        {
            DistributedBudgetLedger = ledger
        };

        await engine.SubmitExternalAsync("C-PARTIAL", "External", "EchoAgent", "Ping",
            new Dictionary<string, object?> { ["body"] = "ping" });

        var errFlight = Assert.Single(engine.FlightLog, e => e.CorrelationId == "C-PARTIAL" && e.EventKind == "AGENT_ERROR");
        Assert.Equal(1000, errFlight.InputTokens);
        Assert.Equal(500, errFlight.OutputTokens);

        var (spentCents, reservedCents) = await ledger.GetTotalsAsync("C-PARTIAL");
        Assert.Equal(0, reservedCents);
        Assert.True(spentCents > 0, $"Expected non-zero reconciled spend after partial model usage, got {spentCents}c.");
    }

    [Fact]
    public async Task Streaming_GuardrailAfterFirstEvent_EndsWithContentFilter()
    {
        var fake = new FakeBedrock
        {
            StreamEvents = [new BedrockTextDelta("partial")],
            StreamFailure = new BedrockConverseException("GuardrailIntervened", "blocked by guardrail", contentFiltered: true)
        };
        var client = new BedrockConverseChatClient("amazon.nova-micro-v1:0", fake, "us-east-1");
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")]))
            updates.Add(update);

        Assert.Equal("partial", updates[0].Text);
        Assert.Equal(ChatFinishReason.ContentFilter, updates[^1].FinishReason);
    }

    [Fact]
    public async Task Streaming_ToolWithoutBlockStop_IsStillEmitted()
    {
        var fake = new FakeBedrock
        {
            StreamEvents =
            [
                new BedrockToolStart(0, "tu-1", "emit_Pong_to_External"),
                new BedrockToolDelta(0, "{\"body\":\"pong\"}"),
                new BedrockMessageStop("tool_use")
            ]
        };
        var client = new BedrockConverseChatClient("amazon.nova-micro-v1:0", fake, "us-east-1");
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")]))
            updates.Add(update);

        var call = updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()).Single();
        Assert.Equal("tu-1", call.CallId);
        Assert.Equal("pong", call.Arguments!["body"]?.ToString());
    }

    [Fact]
    public async Task ChatClient_SerializesStructuredToolResultsAsJson()
    {
        var fake = new FakeBedrock { Responder = _ => new BedrockConverseResult("done", [], "end_turn", 1, 1) };
        var client = new BedrockConverseChatClient("amazon.nova-micro-v1:0", fake, "us-east-1");
        ChatMessage[] history =
        [
            new(ChatRole.User, "go"),
            new(ChatRole.Assistant, [new FunctionCallContent("tu-1", "lookup", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("tu-1", new Dictionary<string, object?> { ["status"] = "ok", ["count"] = 2 })])
        ];

        await client.GetResponseAsync(history);

        var result = fake.Calls.Single().Messages.SelectMany(m => m.Blocks).OfType<BedrockToolResultBlock>().Single();
        Assert.Equal("""{"status":"ok","count":2}""", result.Text);
    }

    [Fact]
    public void Driver_ConcurrentChatClientCreation_ReturnsOneClientPerModel()
    {
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        var driver = new BedrockChatDriver(config, new FakeBedrock());
        var models = Enumerable.Range(0, 32).Select(i => $"model-{i % 8}").ToArray();
        var clients = new IChatClient?[models.Length];

        Parallel.For(0, models.Length, i => clients[i] = driver.TryCreateChatClient(new ModelTierBinding(models[i], "converse", "bedrock")));

        Assert.All(clients, Assert.NotNull);
        Assert.Equal(8, clients.Distinct().Count());
    }

    [Fact]
    public void Engine_RejectsTierWithNoRegisteredDriver_AtConstruction()
    {
        const string src = """
            org NoDriver {
              msg Ping(body: Str)
              role Admin { sla: 1h on_timeout -> default_reject }
              agent EchoAgent {
                harness { model: tier("writer"), max_turns: 2 }
                memory_groups: []
                tools: []
                decisions: []
                receives: [Ping]
                emits: []
                escalates_to: Admin
                directive: "echo"
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src);
        var cfg = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["writer"] = new("amazon.nova-lite-v1:0", "converse", "bedrock") },
            new Dictionary<string, DecisionTierBinding>());

        var ex = Assert.Throws<InvalidOperationException>(() =>
            new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoApproveHumanHandler(), modelDrivers: []));
        Assert.Contains("provider 'bedrock'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("EchoAgent", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RetrySettings_DefaultToAdaptive_HonorTomlAndEnv_AndValidate()
    {
        var keys = new[] { "AWS_RETRY_MODE", "AWS_MAX_ATTEMPTS" };
        var saved = keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var key in keys)
                Environment.SetEnvironmentVariable(key, null);

            var defaultSettings = BedrockSettings.FromConfig(BedrockConfig(("region", "us-west-2")));
            Assert.Null(defaultSettings.RetryMode);
            Assert.Null(defaultSettings.MaxRetries);
            var defaultSdk = AmazonBedrockConverseClient.BuildConfig(defaultSettings);
            Assert.Equal(Amazon.Runtime.RequestRetryMode.Adaptive, defaultSdk.RetryMode);
            Assert.Equal(AmazonBedrockConverseClient.DefaultMaxRetries, defaultSdk.MaxErrorRetry);

            Environment.SetEnvironmentVariable("AWS_RETRY_MODE", "standard");
            Environment.SetEnvironmentVariable("AWS_MAX_ATTEMPTS", "4");
            var envSettings = BedrockSettings.FromConfig(BedrockConfig(("region", "us-west-2")));
            Assert.Equal("standard", envSettings.RetryMode);
            Assert.Equal(3, envSettings.MaxRetries);
            var envSdk = AmazonBedrockConverseClient.BuildConfig(envSettings);
            Assert.Equal(Amazon.Runtime.RequestRetryMode.Standard, envSdk.RetryMode);
            Assert.Equal(3, envSdk.MaxErrorRetry);

            var tomlSettings = BedrockSettings.FromConfig(BedrockConfig(
                ("region", "us-west-2"), ("retry_mode", "adaptive"), ("max_retries", "7")));
            Assert.Equal("adaptive", tomlSettings.RetryMode);
            Assert.Equal(7, tomlSettings.MaxRetries);
            var tomlSdk = AmazonBedrockConverseClient.BuildConfig(tomlSettings);
            Assert.Equal(Amazon.Runtime.RequestRetryMode.Adaptive, tomlSdk.RetryMode);
            Assert.Equal(7, tomlSdk.MaxErrorRetry);

            var badModeCfg = new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding> { ["writer"] = new("amazon.nova-lite-v1:0", "converse", "bedrock") },
                new Dictionary<string, DecisionTierBinding>(),
                OrgRuntimeConfig.Section("bedrock", ("region", "us-west-2"), ("retry_mode", "bogus")));
            Assert.Throws<OrgBindingsValidationException>(() => new BedrockChatDriver(badModeCfg).Validate(badModeCfg));

            var badRetriesCfg = new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding> { ["writer"] = new("amazon.nova-lite-v1:0", "converse", "bedrock") },
                new Dictionary<string, DecisionTierBinding>(),
                OrgRuntimeConfig.Section("bedrock", ("region", "us-west-2"), ("max_retries", "-1")));
            Assert.Throws<OrgBindingsValidationException>(() => new BedrockChatDriver(badRetriesCfg).Validate(badRetriesCfg));
        }
        finally
        {
            foreach (var (key, value) in saved)
                Environment.SetEnvironmentVariable(key, value);
        }
    }

    [Fact]
    public async Task Converse_RetriesThrottlingAndServiceUnavailable_ThenSucceeds()
    {
        var handler = new SequenceHandler(
            (HttpStatusCode.TooManyRequests, """{"message":"Too many requests"}""", "ThrottlingException"),
            (HttpStatusCode.ServiceUnavailable, """{"message":"Service unavailable"}""", "ServiceUnavailableException"),
            (HttpStatusCode.OK, """{"output":{"message":{"role":"assistant","content":[{"text":"recovered"}]}},"stopReason":"end_turn","usage":{"inputTokens":4,"outputTokens":2}}""", null));
        var config = AmazonBedrockConverseClient.BuildConfig(new BedrockSettings(
            "us-west-2", null, "https://bedrock-runtime.test.invalid", "test-bedrock-key", "adaptive", 3));
        config.HttpClientFactory = new CaptureHttpClientFactory(handler);
        using var client = new AmazonBedrockConverseClient(new AmazonBedrockRuntimeClient(config), ownsInner: true);

        var result = await client.ConverseAsync(new BedrockConverseCall
        {
            ModelId = "us.amazon.nova-micro-v1:0",
            Messages = [new BedrockMessage("user", [new BedrockTextBlock("hi")])],
            MaxTokens = 16
        });

        Assert.Equal("recovered", result.Text);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task ConverseStream_RetriesMidStreamThrottlingWithBackoff_ThenSucceeds()
    {
        var config = AmazonBedrockConverseClient.BuildConfig(new BedrockSettings(
            "us-west-2", null, "https://bedrock-runtime.test.invalid", "test-bedrock-key", "adaptive", 3));
        using var client = new AmazonBedrockConverseClient(new AmazonBedrockRuntimeClient(config), ownsInner: true);
        var delays = new List<TimeSpan>();
        client.NextJitter = () => 1.0;
        client.DelayAsync = (d, _) => { delays.Add(d); return Task.CompletedTask; };

        var streamCalls = 0;
        var events = new List<BedrockStreamEvent>();
        await foreach (var ev in client.ConverseStreamCoreAsync(_ =>
        {
            var n = Interlocked.Increment(ref streamCalls);
            return Task.FromResult<(IDisposable?, IAsyncEnumerable<object>)>((null, FakeStream(n <= 2)));
        }, maxStreamRetries: 3))
        {
            events.Add(ev);
        }

        Assert.Equal(3, streamCalls);
        Assert.Equal(2, delays.Count);
        Assert.True(delays[1] > delays[0], $"Expected exponential backoff, got {delays[0]} then {delays[1]}.");
        Assert.Contains(events, e => e is BedrockTextDelta { Text: "ok-after-throttle" });

        static async IAsyncEnumerable<object> FakeStream(bool failWithThrottle)
        {
            await Task.Yield();
            if (failWithThrottle)
                throw new ThrottlingException("Too many requests inside stream");
            yield return new ContentBlockDeltaEvent { Delta = new ContentBlockDelta { Text = "ok-after-throttle" } };
            yield return new MessageStopEvent { StopReason = StopReason.End_turn };
        }
    }

    [Fact]
    public async Task Engine_BedrockThrottling_InActorOutbox_LogsRetriesDeadLettersAndEscalates()
    {
        const string src = """
            org BedrockThrottleOrg {
              msg Ticket(run_id: Id, body: Str)
              msg Draft(run_id: Id, text: Str)
              role SupportLead { sla: 1h on_timeout -> default_reject }

              actor TriageDesk keyed_by(run_id: Id) {
                state { routed: Bool = false }
                on t: Ticket from External {
                  require !routed
                  routed = true
                  emit Ticket(run_id, t.body) -> SupportAgent
                }
              }

              agent SupportAgent {
                harness { model: tier("support-llm"), max_turns: 3 }
                memory_groups: []
                tools: []
                decisions: []
                receives: [Ticket]
                emits: [Draft -> External]
                escalates_to: SupportLead
                directive: "draft a reply"
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src);
        var cfg = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding>
            {
                ["support-llm"] = new("us.amazon.nova-micro-v1:0", "converse", "bedrock")
            },
            DecisionTiers: new Dictionary<string, DecisionTierBinding>(),
            Providers: OrgRuntimeConfig.Section("bedrock", ("region", "us-west-2")));

        var throttled = true;
        var emitted = false;
        var fake = new FakeBedrock
        {
            Responder = _ =>
            {
                if (throttled)
                    throw new BedrockConverseException(
                        "ThrottlingException",
                        "Too many requests, please wait before trying again.",
                        contentFiltered: false,
                        statusCode: 429);
                if (!emitted)
                {
                    emitted = true;
                    return new BedrockConverseResult(
                        "",
                        [new BedrockToolUse("tu-1", "emit_Draft_to_External",
                            new Dictionary<string, object?> { ["run_id"] = "run-1", ["text"] = "resolved" })],
                        "tool_use", 12, 4);
                }
                return new BedrockConverseResult("done", [], "end_turn", 5, 1);
            }
        };

        var logs = new List<string>();
        await using var engine = new OrgFabricEngine(
            bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoApproveHumanHandler(),
            modelDrivers: [new BedrockChatDriver(cfg, fake)])
        {
            OutboxMaxAttempts = 2,
            OnErrorLog = line => { lock (logs) logs.Add(line); }
        };

        // Attempt 1: throttled -> logged, NOT silently dropped/acknowledged, recorded as failed outbox attempt.
        await Assert.ThrowsAsync<BedrockConverseException>(() =>
            engine.SubmitExternalAsync("C-THROTTLE-1", "External", "TriageDesk", "Ticket",
                new Dictionary<string, object?> { ["run_id"] = "run-1", ["body"] = "help" }));

        Assert.Contains(logs, l => l.Contains("[autoorg.agent]", StringComparison.Ordinal)
            && l.Contains("SupportAgent", StringComparison.Ordinal)
            && l.Contains("ThrottlingException", StringComparison.Ordinal)
            && l.Contains("429", StringComparison.Ordinal));
        Assert.Contains(engine.FlightLog, f => f.CorrelationId == "C-THROTTLE-1" && f.EventKind == "AGENT_ERROR");
        Assert.Contains(engine.FlightLog, f => f.CorrelationId == "C-THROTTLE-1" && f.EventKind == "OUTBOX_BATCH_RETRY_FAILED");
        Assert.Empty(await engine.ListDeadOutboxBatchesAsync());

        // Attempt 2 via outbox recovery: reaches OutboxMaxAttempts -> dead-lettered AND escalated to SupportLead.
        await engine.RecoverPendingOutboxesAsync(isolateFailures: true);

        var dead = await engine.ListDeadOutboxBatchesAsync();
        var deadBatch = Assert.Single(dead);
        Assert.Equal("TriageDesk", deadBatch.ActorName);
        Assert.Equal("run-1", deadBatch.Key);
        Assert.Contains(engine.FlightLog, f => f.CorrelationId == "C-THROTTLE-1" && f.EventKind == "OUTBOX_BATCH_DEAD");
        Assert.Contains(engine.FlightLog, f => f.CorrelationId == "C-THROTTLE-1" && f.EventKind == "AGENT_ERROR_ESCALATE");
        Assert.Contains("SupportLead:C-THROTTLE-1:ModelError:BedrockConverseException", engine.Escalations);
        Assert.Contains(logs, l => l.Contains("[autoorg.outbox]", StringComparison.Ordinal) && l.Contains("dead-lettered", StringComparison.Ordinal));

        // Requeue once throttling clears -> agent completes and emits Draft.
        throttled = false;
        var (changed, found, _, _) = await engine.RequeueDeadOutboxBatchAsync(deadBatch.Batch.BatchId);
        Assert.True(changed && found);
        await engine.RecoverPendingOutboxesAsync();

        Assert.Empty(await engine.ListDeadOutboxBatchesAsync());
        Assert.Contains(engine.GetExternalOutputs("C-THROTTLE-1"), o => o.MsgType == "Draft" && Equals(o.Payload["text"], "resolved"));
    }

    [Fact]
    public async Task Engine_BedrockThrottling_DirectAgent_LogsAndEscalates()
    {
        const string src = """
            org DirectThrottleOrg {
              msg Ping(body: Str)
              role Admin { sla: 1h on_timeout -> default_reject }
              agent EchoAgent {
                harness { model: tier("writer"), max_turns: 2 }
                memory_groups: []
                tools: []
                decisions: []
                receives: [Ping]
                emits: []
                escalates_to: Admin
                directive: "echo"
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src);
        var cfg = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding>
            {
                ["writer"] = new("us.amazon.nova-micro-v1:0", "converse", "bedrock")
            },
            DecisionTiers: new Dictionary<string, DecisionTierBinding>(),
            Providers: OrgRuntimeConfig.Section("bedrock", ("region", "us-west-2")));

        var fake = new FakeBedrock
        {
            Responder = _ => throw new BedrockConverseException(
                "ThrottlingException",
                "Too many requests",
                contentFiltered: false,
                statusCode: 429)
        };

        var logs = new List<string>();
        await using var engine = new OrgFabricEngine(
            bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoApproveHumanHandler(),
            modelDrivers: [new BedrockChatDriver(cfg, fake)])
        {
            OnErrorLog = line => { lock (logs) logs.Add(line); }
        };

        await engine.SubmitExternalAsync("C-DIRECT-THROTTLE", "External", "EchoAgent", "Ping",
            new Dictionary<string, object?> { ["body"] = "hi" });

        Assert.Contains(logs, l => l.Contains("[autoorg.agent]", StringComparison.Ordinal)
            && l.Contains("EchoAgent", StringComparison.Ordinal)
            && l.Contains("ThrottlingException", StringComparison.Ordinal));
        Assert.Contains(engine.FlightLog, f => f.CorrelationId == "C-DIRECT-THROTTLE" && f.EventKind == "AGENT_ERROR");
        Assert.Contains(engine.FlightLog, f => f.CorrelationId == "C-DIRECT-THROTTLE" && f.EventKind == "AGENT_ERROR_ESCALATE");
        Assert.Contains("Admin:C-DIRECT-THROTTLE:ModelError:BedrockConverseException", engine.Escalations);
    }

    private sealed class SequenceHandler(params (HttpStatusCode Status, string Body, string? ErrorType)[] responses) : HttpMessageHandler
    {
        private int _index;
        public int Calls => _index;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var i = Math.Min(Interlocked.Increment(ref _index) - 1, responses.Length - 1);
            var (status, body, errorType) = responses[i];
            var resp = new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrEmpty(errorType))
                resp.Headers.Add("x-amzn-errortype", errorType);
            return Task.FromResult(resp);
        }
    }

    internal sealed class FakeBedrock : IBedrockConverseClient
    {
        public Func<BedrockConverseCall, BedrockConverseResult>? Responder { get; set; }
        public IReadOnlyList<BedrockStreamEvent> StreamEvents { get; init; } = [];
        public Exception? StreamFailure { get; init; }
        public List<BedrockConverseCall> Calls { get; } = [];

        public Task<BedrockConverseResult> ConverseAsync(BedrockConverseCall call, CancellationToken cancellationToken = default)
        {
            lock (Calls) Calls.Add(call);
            return Task.FromResult(Responder!(call));
        }

        public async IAsyncEnumerable<BedrockStreamEvent> ConverseStreamAsync(
            BedrockConverseCall call,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var ev in StreamEvents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return ev;
                await Task.Yield();
            }
            if (StreamFailure is not null)
                throw StreamFailure;
        }
    }
}
