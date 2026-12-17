using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Server;
using AutoOrg.Visualizer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace AutoOrg.Tests;

public sealed class KubernetesScaleTests
{
    private readonly ServerSecurityPolicy _security = new(new ServerBindingEntry(AdminApiKey: "local-key"));

    [Fact]
    public async Task RequiresExplicitValidTargetAdminAuthAndServiceAccount()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        static KubernetesScale.Connection Unexpected() => throw new Exception("Unexpected service account access.");
        foreach (var name in new[] { null, "", "../other", "a/b", "a..b", "A", "a?b", "-a", new string('a', 254) })
            Assert.Empty(KubernetesScale.MapIfConfigured(app, _security, name, Unexpected));
        Assert.Empty(KubernetesScale.MapIfConfigured(app, new ServerSecurityPolicy(null), "worker", Unexpected));
        Assert.Empty(KubernetesScale.MapIfConfigured(app, _security, "worker", () => throw new IOException()));
    }

    [Fact]
    public async Task DiscoveryReadAndConditionalWriteUseOnlyConfiguredScaleAndRotatedToken()
    {
        using var api = new FakeApi();
        await using var app = await Start(api);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.True(ServerSecurityPolicy.IsAdminOrInternalPath("POST", "/mission/scale"));
        Assert.True(ServerSecurityPolicy.IsAdminOrInternalPath("GET", "/mission/scale"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/mission/scale")).StatusCode);
        client.DefaultRequestHeaders.Add("Cookie", $"{ServerSecurityPolicy.SessionCookieName}={_security.CreateSessionCookie("local-key")}");
        var discovery = await client.GetFromJsonAsync<JsonElement>("/mission/discovery");
        Assert.Equal("scale", discovery.GetProperty("capabilities")[0].GetString());
        var current = await client.GetFromJsonAsync<JsonElement>("/mission/scale");
        Assert.Equal(2, current.GetProperty("replicas").GetInt32());
        Assert.False(current.TryGetProperty("readyReplicas", out _));
        var update = new { replicas = 3, resourceVersion = current.GetProperty("resourceVersion").GetString() };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/mission/scale", update)).StatusCode);
        Assert.Single(api.Requests);
        client.DefaultRequestHeaders.Add("X-AutoOrg-Api-Key", "local-key");
        var result = await client.PostAsJsonAsync("/mission/scale", update);
        result.EnsureSuccessStatusCode();
        var next = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(3, next.GetProperty("replicas").GetInt32());
        Assert.Equal("43", next.GetProperty("resourceVersion").GetString());
        var stale = await client.PostAsJsonAsync("/mission/scale", update);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.DoesNotContain("sensitive", await stale.Content.ReadAsStringAsync());
        Assert.Equal(new[] { "GET Bearer token1", "PUT Bearer token2", "PUT Bearer token3" }, api.Requests);
    }

    [Fact]
    public async Task InvalidChangesStayLocalAndUpstreamFailuresAreSanitized()
    {
        using var api = new FakeApi { Fail = true };
        await using var app = await Start(api);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add("X-AutoOrg-Api-Key", "local-key");
        foreach (var body in new[] { "{", "{}", """{"replicas":2}""", """{"replicas":0,"resourceVersion":"42"}""",
            """{"replicas":101,"resourceVersion":"42"}""", """{"replicas":1,"resourceVersion":" "}""",
            """{"replicas":1,"resourceVersion":"00"}""" })
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/mission/scale", content)).StatusCode);
        }
        using var oversized = new StringContent(new string(' ', 4097), Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsync("/mission/scale", oversized)).StatusCode);
        Assert.Empty(api.Requests);
        var error = await client.GetAsync("/mission/scale");
        Assert.Equal(HttpStatusCode.BadGateway, error.StatusCode);
        Assert.DoesNotContain("sensitive", await error.Content.ReadAsStringAsync());
    }

    private async Task<WebApplication> Start(FakeApi api)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var token = 0;
        var capabilities = KubernetesScale.MapIfConfigured(app, _security, "worker.v1",
            () => new("shop", api, _ => Task.FromResult($"token{++token}\n")));
        MissionHost.Map(app, "appliance", "none", "local", capabilities, _security.AuthorizeRead, null);
        await app.StartAsync();
        return app;
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public bool Fail { get; init; }
        private int _version = 42;
        private int _replicas = 2;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("https://kubernetes.default.svc/apis/apps/v1/namespaces/shop/deployments/worker.v1/scale",
                request.RequestUri!.AbsoluteUri);
            Requests.Add($"{request.Method} {request.Headers.Authorization}");
            if (Fail) throw new HttpRequestException("sensitive");
            if (request.Method == HttpMethod.Put)
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Assert.Equal("autoscaling/v1", body.GetProperty("apiVersion").GetString());
                Assert.Equal("Scale", body.GetProperty("kind").GetString());
                if (body.GetProperty("metadata").GetProperty("resourceVersion").GetString() != _version.ToString())
                    return new(HttpStatusCode.Conflict) { Content = new StringContent("sensitive") };
                _replicas = body.GetProperty("spec").GetProperty("replicas").GetInt32();
                _version++;
            }
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    metadata = new { resourceVersion = _version.ToString() },
                    spec = new { replicas = _replicas }, status = new { replicas = 1 }
                })
            };
        }
    }
}
