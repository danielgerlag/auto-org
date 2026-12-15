using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;

namespace AutoOrg.Tests;

[CollectionDefinition("Foundry environment", DisableParallelization = true)]
public class FoundryEnvironmentCollection;

[Collection("Foundry environment")]
public class FoundryProviderTests
{
    [Fact]
    public void EnvironmentKeyRequiresMatchingHttpsEndpoint()
    {
        var oldKey = Environment.GetEnvironmentVariable("FOUNDRY_API_KEY");
        var oldEndpoint = Environment.GetEnvironmentVariable("FOUNDRY_ENDPOINT");
        try
        {
            Environment.SetEnvironmentVariable("FOUNDRY_API_KEY", "test-key");
            Environment.SetEnvironmentVariable("FOUNDRY_ENDPOINT", "https://resource.example/");
            var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
            OrgRuntimeConfig At(string endpoint) => config.WithProviderValue("foundry", "endpoint", endpoint);

            FoundryModelDriver.ValidateAuthentication(At("https://resource.example"));
            Assert.Contains("only be used with", Assert.Throws<OrgBindingsValidationException>(
                () => FoundryModelDriver.ValidateAuthentication(At("https://other.example"))).Message);
            Assert.Contains("HTTPS endpoint", Assert.Throws<OrgBindingsValidationException>(
                () => FoundryModelDriver.ValidateAuthentication(At("http://resource.example"))).Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FOUNDRY_API_KEY", oldKey);
            Environment.SetEnvironmentVariable("FOUNDRY_ENDPOINT", oldEndpoint);
        }
    }

    [Fact]
    public async Task ApiKeyAuthenticatesFoundryRequestsOverHttp()
    {
        const string key = "foundry-loopback-key";
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapPost("/providers/microsoft/v1/systemone", (HttpContext ctx) =>
            ctx.Request.Headers["api-key"] == key && !ctx.Request.Headers.ContainsKey("Authorization")
                ? Results.Text("""{"answers":{"safe":{"type":"noul","noul":0.25}}}""", "application/json")
                : Results.Unauthorized());
        app.MapPost("/openai/v1/{operation}", (HttpContext ctx, string operation) =>
        {
            if (ctx.Request.Headers.Authorization != $"Bearer {key}" || ctx.Request.Headers.ContainsKey("api-key"))
                return Results.Unauthorized();
            return operation switch
            {
                "responses" => Results.Text("""
                    {"id":"resp_1","object":"response","created_at":1,"model":"test-model","status":"completed","output":[
                      {"id":"msg_1","type":"message","role":"assistant","status":"completed",
                       "content":[{"type":"output_text","text":"response ok","annotations":[]}]}
                    ],"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3}}
                    """, "application/json"),
                "embeddings" => Results.Text("""
                    {"object":"list","model":"test-model","data":[{"object":"embedding","index":0,"embedding":[0.25,0.75]}],
                     "usage":{"prompt_tokens":2,"total_tokens":2}}
                    """, "application/json"),
                _ => Results.NotFound()
            };
        });
        app.MapPost("/openai/v1/chat/completions", async (HttpContext ctx) =>
        {
            if (ctx.Request.Headers.Authorization != $"Bearer {key}" || ctx.Request.Headers.ContainsKey("api-key"))
                return Results.Unauthorized();
            using var body = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body);
            return body.RootElement.TryGetProperty("logprobs", out _)
                ? Results.Text("""
                    {"choices":[{"finish_reason":"stop","message":{"content":"0"},
                      "logprobs":{"content":[{"top_logprobs":[{"token":"0","logprob":-0.1},{"token":"1","logprob":-2.3}]}]}}]}
                    """, "application/json")
                : Results.Text("""
                    {"id":"chatcmpl_1","object":"chat.completion","created":1,"model":"test-model",
                     "choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"chat ok"}}]}
                    """, "application/json");
        });
        await app.StartAsync();

        var tier = new ModelTierBinding("test-model", "responses");
        var config = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["model"] = tier },
            new Dictionary<string, DecisionTierBinding>
            {
                ["native"] = new("test-judge", "native_decisions"),
                ["calibrated"] = new("test-judge", "calibrated_logprobs")
            },
            OrgRuntimeConfig.Section("foundry", ("endpoint", app.Urls.Single()), ("api_key", key)));
        await using var driver = new FoundryChatDriverFactory().Create(config);
        using var chat = driver.TryCreateChatClient(tier)!;
        Assert.Equal("chat ok", (await chat.GetResponseAsync("hello")).Text);
        Assert.Equal(new[] { 0.25f, 0.75f }, driver.TryCreateEmbedder()!("test-model", "hello"));

        var prepared = await driver.PrepareAgentAsync(new ModelAgentRequest
        {
            Agent = new AgentDecl("TestAgent", "model", 2, [], [], [], [], [], "Reviewer", "Reply"),
            Tier = tier,
            Instructions = "Reply",
            Tools = [],
            MaxTurns = 2,
            MaxTotalTokens = 1000,
            Wrap = client => client,
            Config = config,
        });
        Assert.Equal("response ok", (await prepared.Agent.RunAsync("hello")).Text);

        var judge = new JudgeDecl("Screen", [], "native", [new NoulQuestion("safe", "Is it safe?")]);
        var native = await driver.EvaluateJudgeAsync(judge, ["hello"], default);
        Assert.Equal(0.25, native.JudgmentValue["safe"]);
        var calibrated = await driver.EvaluateJudgeAsync(judge with { DecisionTier = "calibrated" }, ["hello"], default);
        Assert.Equal("Ok", calibrated.JudgmentValue["status"]);
        Assert.InRange(Assert.IsType<double>(calibrated.JudgmentValue["safe"]), 0.09, 0.11);
    }
}
