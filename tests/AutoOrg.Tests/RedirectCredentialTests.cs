using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.OpenRouter;
using AutoOrg.Runtime.Vertex;
using AutoOrg.Sandbox.Daytona;
using AutoOrg.Sandbox.E2B;
using AutoOrg.Sandbox.Kubernetes;
using AutoOrg.Verify;
using Azure.Core;

namespace AutoOrg.Tests;

/// <summary>Clients that send configured credentials must not follow a redirect to another server.</summary>
public sealed class RedirectCredentialTests
{
    private const string Secret = "configured-secret";
    private const string LocationSecret = "location-secret";

    private static readonly Dictionary<string, string> Headers = new() { ["X-Api-Key"] = Secret };
    private static readonly Dictionary<string, object?> Args = new() { ["order_id"] = "O1" };
    private static readonly OrgCallContext Ctx = new("corr-1", "OrderActor", "idem-1");

    [Theory]
    [InlineData("mcp", 302)]
    [InlineData("mcp", 307)]
    [InlineData("http", 302)]
    [InlineData("http", 307)]
    [InlineData("extern", 302)]
    [InlineData("extern", 307)]
    public async Task Tools_FailWithoutFollowingRedirects(string kind, int status)
    {
        await using var other = new Server();
        await using var first = new Server { Redirect = (status, $"{other.Url}/next?sig={LocationSecret}") };

        var error = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            switch (kind)
            {
                case "mcp":
                    using (var mcp = new McpToolAdapter("PayoutApi", new ToolBindingEntry("mcp", "http", Url: first.Url, Headers: Headers)))
                        await mcp.InvokeAsync("pay", Ctx, Args);
                    break;
                case "http":
                    using (var http = new HttpToolAdapter("PayoutApi", new ToolBindingEntry("http", Url: first.Url, Headers: Headers)))
                        await http.InvokeAsync("pay", Ctx, Args);
                    break;
                default:
                    using (var ext = new HttpExternDispatcher(new Dictionary<string, ExternBindingEntry> { ["PayoutApi"] = new("http", first.Url, Headers: Headers) }))
                        await ext.InvokeAsync("PayoutApi", Ctx, Args);
                    break;
            }
        });

        Assert.Empty(other.Requests);
        Assert.Contains(Secret, Assert.Single(first.Requests).Headers["X-Api-Key"]);
        Assert.Contains("PayoutApi", error.Message);
        Assert.Contains(status.ToString(), error.Message);
        Assert.DoesNotContain(Secret, error.ToString());
        Assert.DoesNotContain(LocationSecret, error.ToString());
    }

    [Theory]
    [InlineData("egress")]
    [InlineData("role-task")]
    [InlineData("cluster")]
    [InlineData("aca")]
    [InlineData("e2b")]
    [InlineData("daytona")]
    [InlineData("k8s-router")]
    [InlineData("openrouter-judge")]
    [InlineData("foundry-judge")]
    [InlineData("vertex")]
    public async Task OtherCredentialClients_DoNotFollowRedirects(string client)
    {
        await using var other = new Server();
        await using var first = new Server { Redirect = (307, $"{other.Url}/next?sig={LocationSecret}") };

        var error = await Record.ExceptionAsync(() => CallAsync(client, first.Url));

        Assert.NotEmpty(first.Requests);
        Assert.Empty(other.Requests);
        if (client.EndsWith("-judge", StringComparison.Ordinal))
            Assert.Null(error); // A failed judge call answers "Uncertain".
        else
            Assert.NotNull(error);
        Assert.DoesNotContain(LocationSecret, error?.ToString() ?? "");
    }

    private static async Task CallAsync(string client, string url)
    {
        switch (client)
        {
            case "egress":
                using (var http = NoRedirectHttp.CreateClient())
                    await WebhookEgressDispatcher.PostAsync(http, url, Secret,
                        new ExternalOutputEvent(DateTimeOffset.UtcNow, "env-1", "corr-1", "OrderActor", "Paid", Args), maxRetries: 1);
                break;
            case "role-task":
                using (var broker = new WebhookRoleTaskBroker(new SignedRoleTaskVerifier("Org", Secret), url, timeout: TimeSpan.FromSeconds(5)))
                    await broker.AssignRoleTaskAsync(new RoleTaskRequest("corr-1", "OrderActor", "Manager", "Approve", "hash", Args));
                break;
            case "cluster":
                var router = new OrgClusterRouter("self", "http://127.0.0.1:1", staticPeers: [new ClusterPeer("peer", url)], clusterSecret: Secret);
                await router.RouteOrForwardAsync("OrderActor", "O1", new OrgEnvelope("env-1", "corr-1", "Client", "OrderActor", "PayOrder", Args), "self");
                break;
            case "openrouter-judge":
                using (var judge = new OpenRouterJudgeDriver(JudgeConfig("openrouter", url)))
                    await judge.EvaluateAsync(Judge, ["evidence"]);
                break;
            case "foundry-judge":
                await new FoundryJudgeDriver(JudgeConfig("foundry", url), new StubCredential()).EvaluateAsync(Judge, ["evidence"]);
                break;
            case "vertex":
                await new GoogleGenAIGenerateClient(VertexClientFactory.Create(new VertexSettings("", "", url, Secret)))
                    .GenerateAsync(new VertexGenerateRequest("gemini", "system", "user", 16, 0, false));
                break;
            default:
                var context = new SandboxProviderContext(
                    new SandboxBindingEntry(client, Options: new Dictionary<string, string>
                    {
                        ["api_url"] = url, ["endpoint"] = url, ["api_endpoint"] = url, ["api_key"] = Secret, ["api_token"] = Secret
                    }),
                    null, new ThreadBackedSandboxLeaseStore(new InMemoryAgentThreadStore()), null, "node");
                await using (IAgentSandboxProvider provider = client switch
                {
                    "aca" => new AzureAcaSandboxProvider(context),
                    "e2b" => new E2BSandboxProvider(context),
                    "daytona" => new DaytonaSandboxProvider(context),
                    _ => new KubernetesAgentSandboxProvider(context)
                })
                {
                    var acquired = await provider.AcquireAsync("agent", "thread", new SandboxProfileEntry("p", Image: "base", Egress: "allow_all"));
                    await acquired.Sandbox.ExecAsync(new SandboxExecRequest("echo ok"));
                }
                break;
        }
    }

    [Fact]
    public async Task RedirectedIrreversibleCall_StaysInTheOutbox_AndDeliversWithTheSameKeyOnceFixed()
    {
        const string source = """
            org RedirectOrg version "0.1.0"
              msg PayOrder(order_id: Id)

              irreversible tool PayoutApi { pay(order_id: Id) -> Str }

              actor OrderActor[order_id: Id] {
                state { paid: Bool = false }
                on p: PayOrder from Client {
                  require !paid
                  paid = true
                  call PayoutApi.pay(order_id)
                }
              }

              verify PayProof {
                bounds { Id: {"O1"} max_mailboxes: 2 max_agent_steps: 0 }
                input Client: PayOrder -> OrderActor
                invariant PaidOk: forall o in OrderActor: o.paid || !o.paid
              }
            """;
        var spec = AorgParser.Parse(source);
        var bundle = OrgBundle.Build(spec, source, new ProofAttestation("dev_bfs", true, 1, 1, ["PaidOk"], "test"));
        await using var other = new Server();
        await using var payouts = new Server { Redirect = (307, other.Url) };
        using var tool = new HttpToolAdapter("PayoutApi", new ToolBindingEntry("http", Url: payouts.Url, Headers: Headers));
        var store = new InMemoryActorStateStore();
        var actor = spec.Actors[0];
        var state = new ActorInstanceState(new() { ["paid"] = true });
        await store.CommitAsync("OrderActor", "O1", state, ActorStateCodec.Materialize(spec.Name, actor, "O1",
            new OrgEnvelope("env-1", "corr-1", "Client", "OrderActor", "PayOrder", Args), bundle.LawSha256, [], state,
            [new InvokeIrreversibleToolOutbox("idem-1", "PayoutApi", "pay", Args)], []) with { CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5) });
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs,
            new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()),
            [tool], new AutoRespondRoleTaskHandler(), actorStateStore: store);

        Assert.Equal(0, await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(1)));
        var pending = Assert.Single((await store.LoadOneAsync("OrderActor", "O1", actor))!.PendingBatches);
        Assert.False(pending.Dead);
        Assert.Equal(1, pending.Attempts);
        Assert.Contains("307", pending.LastError);

        payouts.Redirect = null;
        Assert.Equal(1, await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(1)));
        Assert.Empty((await store.LoadOneAsync("OrderActor", "O1", actor))!.PendingBatches);
        Assert.Equal(2, payouts.Requests.Count);
        Assert.Single(payouts.Requests.Select(r => r.Headers["Idempotency-Key"]).Distinct());
        Assert.Empty(other.Requests);
    }

    private static readonly JudgeDecl Judge = new("Screen", [new FieldDecl("body", "Str")], "tier", [new NoulQuestion("bad", "Bad?")]);

    private static OrgRuntimeConfig JudgeConfig(string provider, string url) => new(
        ModelTiers: new Dictionary<string, ModelTierBinding>(),
        DecisionTiers: new Dictionary<string, DecisionTierBinding> { ["tier"] = new("model", Mode: provider == "foundry" ? "native_decisions" : "calibrated_logprobs", Provider: provider) },
        Providers: provider == "foundry" // Without a key, Foundry uses the bearer token.
            ? OrgRuntimeConfig.Section(provider, ("endpoint", url))
            : OrgRuntimeConfig.Section(provider, ("endpoint", url), ("api_key", Secret)));

    private sealed class StubCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new(Secret, DateTimeOffset.UtcNow.AddHours(1));
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => new(GetToken(requestContext, cancellationToken));
    }

    private sealed record Received(string Method, WebHeaderCollection Headers);

    /// <summary>Records every request, then answers <c>{"result":"ok"}</c> or the configured redirect.</summary>
    private sealed class Server : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;

        public Server()
        {
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                Url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
            }
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        public string Url { get; }
        public (int Status, string Location)? Redirect { get; set; }
        public ConcurrentQueue<Received> Requests { get; } = new();

        private async Task ServeAsync()
        {
            while (true)
            {
                HttpListenerContext call;
                try { call = await _listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                await call.Request.InputStream.CopyToAsync(Stream.Null);
                Requests.Enqueue(new(call.Request.HttpMethod, (WebHeaderCollection)call.Request.Headers));
                var body = """{"result":"ok"}""";
                if (Redirect is var (status, location))
                {
                    call.Response.StatusCode = status;
                    call.Response.Headers["Location"] = location;
                    body = $"""<a href="{location}">Moved</a>""";
                }
                await call.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
                call.Response.Close();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Close();
            await _loop;
        }
    }
}
