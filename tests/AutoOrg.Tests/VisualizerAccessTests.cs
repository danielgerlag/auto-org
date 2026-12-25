using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using AutoOrg.Visualizer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Tests;

public sealed class VisualizerAccessTests
{
    private const string Spec = """
        org AccessDemo version "1.0"
          msg Pay(id: Id, amount: Int)
          actor PayActor[id: Id] {
            state { paid: Bool = false }
            on ev: Pay from Customer { paid = true }
          }
        """;

    private static readonly string[] ReadRoutes =
    [
        "/", "/api/bootstrap", "/api/role-tasks/pending", "/api/telemetry", "/api/correlations", "/api/flights",
        "/api/state/PayActor/keys", "/api/stream", "/api/counterfactual", "/v1/sandboxes", "/mission/discovery", "/mission/index.html"
    ];

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<(WebApplication App, OrgFabricEngine Engine, HttpClient Http)> StartAsync(bool? allowAnonymousLoopback)
    {
        var spec = AorgParser.Parse(Spec);
        var bundle = OrgBundle.Build(spec, Spec, new ProofAttestation("dev_bfs", false, 0, 0, [], "test"));
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        var broker = new InteractiveRoleTaskBroker();
        var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], broker);
        var port = GetFreePort();
        var options = new VisualizerOptions(spec, Spec, "", null, null, engine, cfg, broker, [], port);
        if (allowAnonymousLoopback is { } allow)
            options = options with { AllowAnonymousLoopback = allow };
        var app = AutoOrgVisualizerHost.BuildApp(options);
        await app.StartAsync();
        return (app, engine, new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) });
    }

    private static async Task<HttpStatusCode> SendAsync(HttpClient http, HttpMethod method, string path, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (method == HttpMethod.Post)
            request.Content = JsonContent.Create(new { interactive = true });
        configure?.Invoke(request);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        return response.StatusCode;
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1", null, true)]
    [InlineData("::1", "localhost", null, true)]
    [InlineData("::ffff:127.0.0.1", "[::1]", null, true)]
    [InlineData("10.0.0.5", "127.0.0.1", null, false)]
    [InlineData(null, "127.0.0.1", null, false)]
    [InlineData("127.0.0.1", "viz.example.com", null, false)]
    [InlineData("127.0.0.1", "127.0.0.1", "X-Forwarded-For", false)]
    [InlineData("127.0.0.1", "127.0.0.1", "Forwarded", false)]
    public void DirectLoopbackRequest_RequiresLoopbackPeerHostAndNoProxyHeaders(string? remote, string host, string? forwardingHeader, bool expected)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = remote is null ? null : IPAddress.Parse(remote);
        ctx.Request.Host = new HostString(host, 5179);
        if (forwardingHeader is not null)
            ctx.Request.Headers[forwardingHeader] = "203.0.113.9";
        Assert.Equal(expected, VisualizerAccess.IsDirectLoopbackRequest(ctx));
    }

    [Fact]
    public async Task AnonymousLoopbackOptIn_AllowsDirectLoopbackButRejectsCrossSiteProxiedOrRebound()
    {
        var (app, engine, http) = await StartAsync(allowAnonymousLoopback: true);
        await using (app)
        await using (engine)
        using (http)
        {
            Assert.Equal(HttpStatusCode.OK, await SendAsync(http, HttpMethod.Get, "/api/telemetry"));
            Assert.Equal(HttpStatusCode.OK, await SendAsync(http, HttpMethod.Post, "/api/role-tasks/mode"));

            void CrossSite(HttpRequestMessage r) => r.Headers.Add("Origin", "http://attacker.example");
            Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(http, HttpMethod.Post, "/v1/sandboxes/a/t/snapshot", CrossSite));
            Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(http, HttpMethod.Post, "/v1/sandboxes/lease/revoke-identity?agent=a&thread=t", CrossSite));
            Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(http, HttpMethod.Post, "/api/role-tasks/mode", CrossSite));
            void SchemeMismatch(HttpRequestMessage r) => r.Headers.Add("Origin", $"https://{http.BaseAddress!.Authority}");
            Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(http, HttpMethod.Post, "/api/role-tasks/mode", SchemeMismatch));
            Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(http, HttpMethod.Post, "/v1/sandboxes/a/t/snapshot", SchemeMismatch));
            void SameOrigin(HttpRequestMessage r) => r.Headers.Add("Origin", $"http://{http.BaseAddress!.Authority}");
            Assert.Equal(HttpStatusCode.OK, await SendAsync(http, HttpMethod.Post, "/api/role-tasks/mode", SameOrigin));

            void Proxied(HttpRequestMessage r) => r.Headers.Add("X-Forwarded-For", "203.0.113.9");
            void Rebound(HttpRequestMessage r) => r.Headers.Host = "attacker.example";
            foreach (var configure in new Action<HttpRequestMessage>[] { Proxied, Rebound })
            {
                foreach (var route in ReadRoutes)
                    Assert.True(HttpStatusCode.Unauthorized == await SendAsync(http, HttpMethod.Get, route, configure), route);
                Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(http, HttpMethod.Post, "/api/role-tasks/mode", configure));
                Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(http, HttpMethod.Post, "/v1/sandboxes/a/t/snapshot", configure));
                Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(http, HttpMethod.Delete, "/v1/sandboxes/a/t", configure));
            }
        }
    }

    [Fact]
    public async Task StandaloneMappers_WithoutCallbacks_DenyEvenDirectLoopback()
    {
        var port = GetFreePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        await using var app = builder.Build();
        MissionHost.Map(app, "test", "none", null, ["stream"], null, null);
        _ = new MissionStream(app, null, TimeSpan.FromSeconds(15));
        CounterfactualHttp.Map(app, "/api/counterfactual", () => throw new InvalidOperationException(), () => null, () => null, null);
        SandboxHttp.Map(app, "/v1", () => null, null, null);
        SandboxHttp.MapPerOrg(app, (_, _) => Task.FromResult<AutoOrg.Runtime.AgentSandboxManager?>(null), null, null);
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) };

        foreach (var route in new[] { "/mission/discovery", "/mission/index.html", "/api/stream", "/api/counterfactual", "/v1/sandboxes", "/v1/orgs/o/sandboxes" })
            Assert.True(HttpStatusCode.Unauthorized == await SendAsync(http, HttpMethod.Get, route), route);
        foreach (var route in new[] { "/v1/sandboxes/a/t/snapshot", "/v1/orgs/o/sandboxes/a/t/revoke-identity" })
            Assert.True(HttpStatusCode.Unauthorized == await SendAsync(http, HttpMethod.Post, route), route);
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(http, HttpMethod.Delete, "/v1/orgs/o/sandboxes/a/t"));
    }

    [Fact]
    public async Task MissingCallbacks_ByDefault_DenyEveryRoute()
    {
        var (app, engine, http) = await StartAsync(allowAnonymousLoopback: null);
        await using (app)
        await using (engine)
        using (http)
        {
            foreach (var route in ReadRoutes)
                Assert.True(HttpStatusCode.Unauthorized == await SendAsync(http, HttpMethod.Get, route), route);
            foreach (var route in new[] { "/api/dispatch", "/api/role-tasks/mode", "/api/role-tasks/x/respond", "/api/memory/Notes/curate", "/v1/sandboxes/a/t/snapshot" })
                Assert.True(HttpStatusCode.Unauthorized == await SendAsync(http, HttpMethod.Post, route), route);
            Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(http, HttpMethod.Delete, "/v1/sandboxes/a/t"));
        }
    }
}
