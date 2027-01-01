using System.Net;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>What every host shares: one ingress contract, and background work that lives exactly as long as the host.</summary>
public sealed class ServerHostPipelineTests : IDisposable
{
    private const string EchoSource = """
        org PipelineOrg version "1.0.0"
          msg Ping(id: Id)
          msg Pong(id: Id)
          actor Echo[id: Id] {
            state { hits: Int = 0 }
            on p: Ping from Client {
              hits = hits + 1
              emit Pong(p.id) -> External
            }
          }
          verify P {
            bounds { Id: {"1"} max_mailboxes: 2 max_agent_steps: 0 }
            input Client: Ping -> Echo
            invariant NonNeg: forall e in Echo: e.hits >= 0
          }
        """;

    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"aorg-pipeline-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private async Task<string> FileAsync(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        await File.WriteAllTextAsync(path, content);
        return path;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> Body(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static async Task Eventually(Func<bool> condition, string what)
    {
        for (var i = 0; i < 400; i++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail($"Timed out waiting for {what}.");
    }

    [Fact]
    public async Task Orleans_SynchronousIngress_AnswersLikeTheOtherHosts()
    {
        var port = GetFreePort();
        await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = await FileAsync("org.aorg", EchoSource),
            BindingsPath = await FileAsync("aorg.toml", "[ingress]\ninbox = \"off\"\n"),
            ClusterMode = "orleans", OrleansUseLocalhost = true, OrleansSiloPort = GetFreePort(), OrleansGatewayPort = GetFreePort(),
            BindHost = "127.0.0.1", Port = port, PodIp = "127.0.0.1"
        });
        var hosted = server.App.Services.GetServices<IHostedService>().ToList();
        Assert.True(hosted.FindIndex(s => s is ServerBackgroundServices) > hosted.FindIndex(s => s.GetType().FullName!.StartsWith("Orleans.", StringComparison.Ordinal)),
            "Background services call grains, so they must start after the silo and stop before it.");

        await server.App.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        var ok = await http.PostAsync("/v1/ingress/Echo/Ping", Json("""{"sender":"Client","payload":{"id":"K1"}}"""));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("127.0.0.1", ok.Headers.GetValues("X-AutoOrg-Ingress-Pod").Single());
        Assert.Equal("Committed", (await Body(ok)).GetProperty("outcome").GetString());
        Assert.False((await Body(ok)).TryGetProperty("externalOutputs", out _));

        var denied = await http.PostAsync("/v1/ingress/Echo/Ping", Json("""{"sender":"Stranger","correlationId":"C2","payload":{"id":"K1"}}"""));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, denied.StatusCode);
        Assert.Contains("Stranger", (await Body(denied)).GetProperty("error").GetString());
        Assert.Equal("C2", (await Body(denied)).GetProperty("correlationId").GetString());
        await server.App.StopAsync();
    }

    [Fact]
    public async Task ControlPlane_EveryIngressRefusalNamesTheOrg()
    {
        const string secret = "pipeline-secret";
        const string clientBody = """{"sender":"Client","payload":{"id":"K1"}}""";
        var port = GetFreePort();
        await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            Mode = "api", BindingsPath = await FileAsync("server.toml", $"[server]\ningress_hmac_secret = \"{secret}\"\n"),
            BindHost = "127.0.0.1", Port = port
        });
        await server.App.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        (await http.PostAsync("/v1/orgs/acme/deploy", Json(JsonSerializer.Serialize(new { aorgSource = EchoSource })))).EnsureSuccessStatusCode();

        async Task AssertRefused(HttpStatusCode expected, string target, string body, string sender = "Client", bool sign = true)
        {
            var path = $"/v1/orgs/acme/ingress/{target}/Ping";
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = Json(body) };
            if (sign)
            {
                var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
                request.Headers.Add("X-AutoOrg-Timestamp", timestamp);
                request.Headers.Add("X-AutoOrg-Signature", SignedRoleTaskVerifier.ComputeIngressSignature(
                    secret, "POST", path, sender, null, null, timestamp, Encoding.UTF8.GetBytes(body)));
            }
            var response = await http.SendAsync(request);
            Assert.Equal(expected, response.StatusCode);
            Assert.Equal("acme", (await Body(response)).GetProperty("orgId").GetString());
        }

        await AssertRefused(HttpStatusCode.BadRequest, "Echo", "{not json", sender: "External");
        await AssertRefused(HttpStatusCode.Unauthorized, "Echo", "{not json", sign: false);
        await AssertRefused(HttpStatusCode.Unauthorized, "Echo", clientBody, sign: false);
        await AssertRefused(HttpStatusCode.Forbidden, "Echo", clientBody.Replace("Client", "Echo"), sender: "Echo");
        await AssertRefused(HttpStatusCode.NotFound, "Nope", clientBody);
        await server.App.StopAsync();
    }

    [Fact]
    public async Task AnUpgradeDuringTheUpload_DecidesWhichSendersAreInternal()
    {
        var before = EchoSource.Replace("from Client {", "from Client | Approver {");
        var after = before.Replace("  verify P {", "  actor Approver { on p: Ping from Client { emit Ping(p.id) -> Echo } }\n  verify P {");
        var port = GetFreePort();
        await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = await FileAsync("org.aorg", before), BindingsPath = await FileAsync("aorg.toml", "[ingress]\ninbox = \"off\"\n"),
            BindHost = "127.0.0.1", Port = port
        });
        await server.App.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        const string body = """{"sender":"Approver","payload":{"id":"K1"}}""";
        (await http.PostAsync("/v1/ingress/Echo/Ping", Json(body))).EnsureSuccessStatusCode();

        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upload = new HeldContent(Encoding.UTF8.GetBytes(body), finish.Task);
        var pending = http.PostAsync("/v1/ingress/Echo/Ping", upload);
        await upload.Started.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(300);
        await server.Engine!.UpgradeBundleAsync(
            OrgBundle.Build(AorgParser.Parse(after), after, new ProofAttestation("dev_bfs", true, 1, 1, [], "test")), UpgradePolicy.MigrateInPlace);
        finish.SetResult();

        Assert.Equal(HttpStatusCode.Forbidden, (await pending).StatusCode);
        Assert.Equal(1, server.Engine.GetActorState("Echo", "K1")!["hits"]);
        await server.App.StopAsync();
    }

    [Fact]
    public async Task ControlPlane_ReadsTheUploadBeforeItLooksUpTheOrg()
    {
        await using var server = await ControlPlaneAsync();
        using var http = server.Http;
        var deployment = new { aorgSource = EchoSource };
        (await http.PostAsync("/v1/orgs/acme/deploy", Json(JsonSerializer.Serialize(deployment)))).EnsureSuccessStatusCode();

        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upload = new HeldContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(deployment)), finish.Task);
        var pending = http.PostAsync("/v1/orgs/acme/diff", upload);
        await upload.Started.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(300);
        // Other bindings, so the org is mounted anew instead of upgraded in place.
        (await http.PostAsync("/v1/orgs/acme/deploy", Json(JsonSerializer.Serialize(new
        {
            aorgSource = EchoSource.Replace("1.0.0", "1.1.0"), bindingsToml = "[server]\nrole_task_mode = \"auto\"\n"
        })))).EnsureSuccessStatusCode();
        finish.SetResult();

        Assert.Equal("1.1.0", (await Body(await pending)).GetProperty("currentVersion").GetString());
    }

    [Fact]
    public async Task VerifyHandlesNestingLimitsAndContinuesServingRequests()
    {
        await using var server = await ControlPlaneAsync("[server]\nadmin_api_key = \"key\"\n");
        using var http = server.Http;
        http.DefaultRequestHeaders.Add("X-AutoOrg-Api-Key", "key");
        Task<HttpResponseMessage> Verify(string aorgSource) =>
            http.PostAsync("/v1/verify", Json(JsonSerializer.Serialize(new { aorgSource })));

        var tooDeep = new[]
        {
            AorgInputValidationTests.NestedProgram(25, 0),
            AorgInputValidationTests.NestedProgram(0, 201),
            AorgInputValidationTests.ExpandedProgram(13)
        };
        foreach (var program in tooDeep)
        {
            using var rejected = await Verify(program);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Contains("nesting", (await Body(rejected)).GetProperty("error").GetString());
        }
        using var valid = await Verify(EchoSource);
        valid.EnsureSuccessStatusCode();
        Assert.True((await Body(valid)).GetProperty("parse").GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task ControlPlane_AnswersMistakesLikeTheAppliance()
    {
        await using var server = await ControlPlaneAsync("[server]\nadmin_api_key = \"key\"\n");
        using var http = server.Http;

        foreach (var page in new[] { "/", "/ui" })
        {
            using var browser = new HttpRequestMessage(HttpMethod.Get, page) { Headers = { { "Accept", "text/html" } } };
            var response = await http.SendAsync(browser);
            Assert.Equal((HttpStatusCode.Redirect, "/ui/login"), (response.StatusCode, response.Headers.Location?.OriginalString));
        }

        http.DefaultRequestHeaders.Add("X-AutoOrg-Api-Key", "key");
        foreach (var body in new[] { "{not json", "[]" })
            Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync("/v1/verify", Json(body))).StatusCode);
        foreach (var (path, status) in new[] { ("/v1/orgs/nope/state", 404), ("/v1/orgs/nope", 404), ("/api/orgs/nope/topology", 404), ("/api/orgs/a!b/topology", 400) })
        {
            var response = await http.GetAsync(path);
            Assert.Equal(status, (int)response.StatusCode);
            Assert.False((await Body(response)).GetProperty("ok").GetBoolean());
        }
    }

    [Theory]
    [InlineData("respond")]
    [InlineData("callback")]
    public async Task ControlPlane_TakesSignedWebhookDecisions_AtBothAddresses(string address)
    {
        const string source = """
            org WebhookOrg version "1.0.0"
              msg Claim(id: Id)
              task Approve(id: Id) { prompt "ok?" response { approved: Bool } authorizes when approved }
              role Lead sla 1h timeout expire
              actor Gate[id: Id] {
                state { paid: Bool = false }
                on c: Claim from Employee { require !paid assign Approve(id) -> {Lead} on_hash id }
                on a: Approve from Lead { require a.approved paid = true }
              }
            """;
        await using var receiver = await WebhookReceiverAsync();
        await using var server = await ControlPlaneAsync($"""
            [server]
            role_task_mode = "webhook"
            role_task_webhook_url = "{receiver.Url}"
            role_task_hmac_secret = "secret"
            [ingress]
            inbox = "off"
            """);
        using var http = server.Http;
        (await http.PostAsync("/v1/orgs/acme/deploy", Json(JsonSerializer.Serialize(new { aorgSource = source })))).EnsureSuccessStatusCode();
        var claim = http.PostAsync("/v1/orgs/acme/ingress/Gate/Claim", Json("""{"sender":"Employee","correlationId":"C1","payload":{"id":"K1"}}"""));

        JsonElement task = default;
        for (var i = 0; i < 200 && task.ValueKind == JsonValueKind.Undefined; i++)
        {
            await Task.Delay(50);
            var pending = (await Body(await http.GetAsync("/v1/orgs/acme/role-tasks/pending"))).GetProperty("pending");
            if (pending.GetArrayLength() > 0) task = pending[0];
        }
        string Field(string name) => task.GetProperty(name).GetString()!;
        var path = address == "respond" ? $"/v1/orgs/acme/role-tasks/{Field("taskId")}/respond" : "/v1/orgs/acme/role-tasks/callback";

        var expires = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var response = new Dictionary<string, object?> { ["approved"] = true };
        var responseSha = RoleTaskCodec.ComputeResponseSha256(AorgParser.Parse(source).RoleTaskDecls[0], response);
        var signature = new SignedRoleTaskVerifier("WebhookOrg", "secret").Sign(
            "C1", "Gate", "K1", "Lead", "Approve", Field("boundHash"), Field("taskId"), "lead@corp", responseSha, expires);
        StringContent Decision(string signatureHex) => Json(JsonSerializer.Serialize(new
        {
            taskId = Field("taskId"), correlationId = "C1", principalId = "lead@corp", response, expiresAt = expires, signatureHex
        }));

        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync(path, Decision(new string('0', 64)))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync(path, Decision(signature))).StatusCode);
        (await claim).EnsureSuccessStatusCode();
        Assert.True((await Body(await http.GetAsync("/v1/orgs/acme/state/Gate/K1"))).GetProperty("fields").GetProperty("paid").GetBoolean());
    }

    [Fact]
    public async Task Curate_Discards_HoweverTheActionIsSpelled()
    {
        var port = GetFreePort();
        await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = await FileAsync("org.aorg", EchoSource.Replace("  msg Ping", "  memory Notes: log Public\n  msg Ping")), BindHost = "127.0.0.1", Port = port
        });
        await server.App.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        server.Engine!.Memory.GetSharedBackend("Notes").Propose("unverified", "Agent");

        (await http.PostAsync("/v1/memories/Notes/curate", Json("""{"action":"Discard"}"""))).EnsureSuccessStatusCode();
        Assert.Empty(server.Engine.Memory.PeekStaged("Notes"));
        Assert.Empty(server.Engine.Memory.PeekCanonical("Notes"));
        await server.App.StopAsync();
    }

    [Fact]
    public async Task MemoryEndpoints_ServeTheStoresOfTheActiveBundle()
    {
        string With(string store) => EchoSource.Replace("  msg Ping", $"  memory {store}: kv Public\n  msg Ping");
        var port = GetFreePort();
        await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = await FileAsync("org.aorg", With("Notes")), BindHost = "127.0.0.1", Port = port
        });
        await server.App.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        async Task AssertServedAsync(string store, HttpStatusCode expected)
        {
            Assert.Equal(expected, (await http.GetAsync($"/v1/memories/{store}")).StatusCode);
            Assert.Equal(expected, (await http.PostAsync($"/v1/memories/{store}/curate", Json("{}"))).StatusCode);
        }

        await AssertServedAsync("Notes", HttpStatusCode.OK);
        await AssertServedAsync("Ideas", HttpStatusCode.NotFound);
        var next = With("Ideas");
        await server.Engine!.UpgradeBundleAsync(OrgBundle.Build(AorgParser.Parse(next), next, new ProofAttestation("dev_bfs", true, 1, 1, [], "test")));
        await AssertServedAsync("Notes", HttpStatusCode.NotFound);
        await AssertServedAsync("Ideas", HttpStatusCode.OK);
        await server.App.StopAsync();
    }

    [Fact]
    public async Task Watch_ReloadsAnEditedSpec_UntilTheServerStops()
    {
        var port = GetFreePort();
        var specPath = await FileAsync("org.aorg", EchoSource);
        await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = specPath, Watch = true, BindHost = "127.0.0.1", Port = port
        });
        await server.App.StartAsync();

        var original = server.Engine!.ActiveBundle.LawSha256;
        await File.WriteAllTextAsync(specPath, EchoSource.Replace("hits + 1", "hits + 2"));
        await Eventually(() => server.Engine!.ActiveBundle.LawSha256 != original, "the edited spec to load");

        await server.App.StopAsync();
        var stoppedOn = server.Engine!.ActiveBundle.LawSha256;
        await File.WriteAllTextAsync(specPath, EchoSource.Replace("hits + 1", "hits + 3"));
        await Task.Delay(700);
        Assert.Equal(stoppedOn, server.Engine.ActiveBundle.LawSha256);
    }

    [Fact]
    public async Task PeriodicService_OutlivesFailuresAndForeignCancellation_AndStopWaitsForThePassInProgress()
    {
        using var lifetime = new FakeLifetime();
        var lastPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new Repeating(lifetime, async pass =>
        {
            if (pass == 1) throw new InvalidOperationException("store down");
            // What an HttpClient timeout looks like: a cancellation that has nothing to do with stopping.
            if (pass == 2) throw new TaskCanceledException("timed out");
            lastPass.TrySetResult();
            await release.Task;
        });
        await service.StartAsync(CancellationToken.None);
        await lastPass.Task.WaitAsync(TimeSpan.FromSeconds(10));

        lifetime.StopApplication();
        var stopped = service.StopAsync(CancellationToken.None);
        await Task.Delay(50);
        Assert.False(stopped.IsCompleted);
        release.SetResult();
        await stopped.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(3, service.Passes);
    }

    [Fact]
    public async Task DisposingARunningServer_EndsItsBackgroundWorkFirst()
    {
        using var lifetime = new FakeLifetime();
        var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = await FileAsync("org.aorg", EchoSource), BindHost = "127.0.0.1", Port = GetFreePort()
        });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new Repeating(lifetime, _ => { started.TrySetResult(); return Task.CompletedTask; });
        server.Background!.Add(probe);
        Assert.Null(probe.ExecuteTask);

        await server.App.StartAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Throws<InvalidOperationException>(() => server.Background.Add(probe));

        var endedBeforeDisposables = false;
        server.TrackDisposable(new ActionDisposable(() => endedBeforeDisposables = probe.ExecuteTask!.IsCompleted));
        await server.DisposeAsync();
        Assert.True(endedBeforeDisposables);
    }

    private sealed record RunningControlPlane(BuiltApplianceServer Server, HttpClient Http) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Server.App.StopAsync();
            await Server.DisposeAsync();
        }
    }

    private async Task<RunningControlPlane> ControlPlaneAsync(string bindings = "")
    {
        var port = GetFreePort();
        var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            Mode = "api", EnableUi = true, BindingsPath = await FileAsync("server.toml", bindings), BindHost = "127.0.0.1", Port = port
        });
        await server.App.StartAsync();
        return new(server, new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}") });
    }

    private sealed record WebhookReceiver(WebApplication App, string Url) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    private static async Task<WebhookReceiver> WebhookReceiverAsync()
    {
        var url = $"http://127.0.0.1:{GetFreePort()}/";
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(url);
        var app = builder.Build();
        app.MapPost("/", () => Results.Ok());
        await app.StartAsync();
        return new(app, url);
    }

    /// <summary>Sends half of the body, and the rest once told to.</summary>
    private sealed class HeldContent(byte[] body, Task finish) : HttpContent
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Started => _started.Task;

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(body.AsMemory(0, body.Length / 2));
            await stream.FlushAsync();
            _started.SetResult();
            await finish;
            await stream.WriteAsync(body.AsMemory(body.Length / 2));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = body.Length;
            return true;
        }
    }

    private sealed class Repeating(IHostApplicationLifetime lifetime, Func<int, Task> pass)
        : PeriodicService(TimeSpan.FromMilliseconds(10), lifetime, NullLogger.Instance)
    {
        public int Passes { get; private set; }
        protected override Task RunOnceAsync(CancellationToken stopping) => pass(++Passes);
    }

    private sealed class FakeLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
        public void Dispose() => _stopping.Dispose();
    }
}
