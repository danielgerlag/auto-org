using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;
using AutoOrg.Visualizer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Tests;

public sealed class VisualizerAuthorizationTests
{
    private const string Source = """
        org AuthDemo version "1.0"
          msg Ping(id: Id)
          actor Worker[id: Id] {
            state { count: Int = 0 }
            on ev: Ping from World { count = count + 1 }
          }
        """;

    [Fact]
    public async Task MissingCallbacks_DenyVisualizerSandboxPostAndSseEndpoints()
    {
        await using var fixture = await Fixture.StartAsync();

        foreach (var path in new[]
        {
            "/", "/api/bootstrap", "/api/role-tasks/pending", "/api/telemetry", "/api/correlations",
            "/api/flights", "/api/state/Worker/keys", "/mission", "/mission/discovery",
            "/api/stream", "/api/counterfactual", "/v1/sandboxes"
        })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await fixture.Client.GetAsync(path)).StatusCode);
        }

        foreach (var path in new[]
        {
            "/api/dispatch", "/api/role-tasks/mode", "/api/memory/Notes/curate",
            "/api/counterfactual", "/v1/sandboxes/lease/snapshot"
        })
        {
            using var content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.Unauthorized, (await fixture.Client.PostAsync(path, content)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await fixture.Client.DeleteAsync("/v1/sandboxes/lease?agent=Worker&thread=one")).StatusCode);
    }

    [Fact]
    public async Task AnonymousLocalDevelopment_AllowsOnlyLoopbackReadsWritesAndStreams()
    {
        await using var fixture = await Fixture.StartAsync(allowAnonymousLocalDevelopment: true);

        Assert.Equal(HttpStatusCode.OK, (await fixture.Client.GetAsync("/api/bootstrap")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fixture.Client.GetAsync("/v1/sandboxes")).StatusCode);
        var discovery = await fixture.Client.GetFromJsonAsync<JsonElement>("/mission/discovery");
        Assert.False(discovery.GetProperty("requiresAdminAuthorization").GetBoolean());
        using var sse = await fixture.Client.GetAsync("/api/stream", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, sse.StatusCode);
        Assert.Equal("text/event-stream", sse.Content.Headers.ContentType?.MediaType);

        using var content = new StringContent("""{"interactive":false}""", System.Text.Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await fixture.Client.PostAsync("/api/role-tasks/mode", content)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await fixture.Client.PostAsync("/v1/sandboxes/lease/snapshot", new StringContent("{}"))).StatusCode);

        var remote = NewContext(IPAddress.Loopback, IPAddress.Parse("203.0.113.10"));
        Assert.False(VisualizerAuthorization.IsLoopbackRequest(remote));
        Assert.False(VisualizerAuthorization.ReadPolicy(null, allowAnonymousLocalDevelopment: true)(remote));
    }

    [Fact]
    public async Task AnonymousLocalDevelopment_DeniesWildcardListenerEvenForLoopbackPeer()
    {
        await using var fixture = await Fixture.StartAsync(
            allowAnonymousLocalDevelopment: true,
            wildcardListener: true);

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await fixture.Client.GetAsync("/api/bootstrap")).StatusCode);
        using var write = new StringContent("""{"interactive":false}""", System.Text.Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await fixture.Client.PostAsync("/api/role-tasks/mode", write)).StatusCode);
    }

    [Fact]
    public async Task ExplicitCallbacks_RemainAuthoritativeForReadWriteAndSandboxRoutes()
    {
        await using var fixture = await Fixture.StartAsync(
            authorizeRead: ctx => ctx.Request.Headers["X-Reader"] == "yes",
            authorizeWrite: (ctx, _) => ctx.Request.Headers["X-Writer"] == "yes");

        Assert.Equal(HttpStatusCode.Unauthorized, (await fixture.Client.GetAsync("/api/bootstrap")).StatusCode);
        fixture.Client.DefaultRequestHeaders.Add("X-Reader", "yes");
        Assert.Equal(HttpStatusCode.OK, (await fixture.Client.GetAsync("/api/bootstrap")).StatusCode);

        using var denied = new StringContent("""{"interactive":true}""", System.Text.Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.Unauthorized, (await fixture.Client.PostAsync("/api/role-tasks/mode", denied)).StatusCode);
        fixture.Client.DefaultRequestHeaders.Add("X-Writer", "yes");
        using var allowed = new StringContent("""{"interactive":true}""", System.Text.Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await fixture.Client.PostAsync("/api/role-tasks/mode", allowed)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await fixture.Client.PostAsync("/v1/sandboxes/lease/snapshot", new StringContent("{}"))).StatusCode);
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1", true)]
    [InlineData("::1", "::1", true)]
    [InlineData("0.0.0.0", "127.0.0.1", false)]
    [InlineData("127.0.0.1", "203.0.113.10", false)]
    public void AnonymousLoopbackPolicy_RequiresLoopbackListenerAndPeer(string local, string remote, bool expected)
    {
        var ctx = NewContext(IPAddress.Parse(local), IPAddress.Parse(remote));
        Assert.Equal(expected, VisualizerAuthorization.IsLoopbackRequest(ctx));
    }

    private static DefaultHttpContext NewContext(IPAddress local, IPAddress remote)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.LocalIpAddress = local;
        ctx.Connection.RemoteIpAddress = remote;
        return ctx;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(WebApplication app, OrgFabricEngine engine, HttpClient client)
        {
            App = app;
            Engine = engine;
            Client = client;
        }

        private WebApplication App { get; }
        private OrgFabricEngine Engine { get; }
        public HttpClient Client { get; }

        public static async Task<Fixture> StartAsync(
            bool allowAnonymousLocalDevelopment = false,
            Func<HttpContext, bool>? authorizeRead = null,
            Func<HttpContext, string, bool>? authorizeWrite = null,
            bool wildcardListener = false)
        {
            var spec = AorgParser.Parse(Source);
            var bundle = OrgBundle.Build(spec, Source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
            var config = new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding>(),
                new Dictionary<string, DecisionTierBinding>());
            var broker = new InteractiveRoleTaskBroker();
            var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, config, [], broker);
            var port = GetFreePort();
            var options = new VisualizerOptions(
                spec, Source, "", null, null, engine, config, broker, [], port,
                AuthorizeWrite: authorizeWrite,
                AuthorizeRead: authorizeRead,
                AllowAnonymousLocalDevelopment: allowAnonymousLocalDevelopment);
            WebApplication app;
            if (wildcardListener)
            {
                var builder = WebApplication.CreateBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
                app = builder.Build();
                AutoOrgVisualizerHost.MapVisualizerEndpoints(app, options);
            }
            else
            {
                app = AutoOrgVisualizerHost.BuildApp(options);
            }
            await app.StartAsync();
            return new Fixture(app, engine, new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromSeconds(10)
            });
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
            await Engine.DisposeAsync();
        }

        private static int GetFreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
    }
}
