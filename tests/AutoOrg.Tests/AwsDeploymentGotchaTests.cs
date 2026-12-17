using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using AutoOrg.Server;
using Npgsql;

namespace AutoOrg.Tests;

public class AwsDeploymentGotchaTests
{
    [Fact]
    public async Task AdvertisedAddress_PrefersConfig_ThenPodIp_ThenEcsMetadata_ThenRoutableNic()
    {
        var ecsJson = """
            {"Networks":[{"NetworkMode":"awsvpc","IPv4Addresses":["10.40.0.174","127.0.0.1"]}]}
            """;
        Assert.Equal("10.40.0.174", AdvertisedAddressResolver.TryReadEcsIpv4(ecsJson));
        Assert.Null(AdvertisedAddressResolver.TryReadEcsIpv4("""{"Networks":[]}"""));

        Task<string?> Ecs(string uri, CancellationToken token) => Task.FromResult<string?>(AdvertisedAddressResolver.TryReadEcsIpv4(ecsJson));
        static IEnumerable<IPAddress> Nics() => [IPAddress.Parse("10.1.2.3"), IPAddress.Loopback];

        var fromConfig = await AdvertisedAddressResolver.ResolveAsync("10.9.9.9", "10.8.8.8", "http://169.254.170.2/v4", Ecs, Nics);
        Assert.Equal(("10.9.9.9", AdvertisedAddressResolver.ConfigSource), (fromConfig.Address, fromConfig.Source));

        var fromPod = await AdvertisedAddressResolver.ResolveAsync(null, "10.8.8.8", "http://169.254.170.2/v4", Ecs, Nics);
        Assert.Equal(("10.8.8.8", AdvertisedAddressResolver.PodIpSource), (fromPod.Address, fromPod.Source));

        var fromEcs = await AdvertisedAddressResolver.ResolveAsync("  ", null, "http://169.254.170.2/v4", Ecs, Nics);
        Assert.Equal(("10.40.0.174", AdvertisedAddressResolver.EcsSource), (fromEcs.Address, fromEcs.Source));

        var fromNic = await AdvertisedAddressResolver.ResolveAsync(null, null, null, (uri, token) => Task.FromResult<string?>(null), Nics);
        Assert.Equal(("10.1.2.3", AdvertisedAddressResolver.InterfaceSource), (fromNic.Address, fromNic.Source));

        var loopback = await AdvertisedAddressResolver.ResolveAsync(null, null, "http://169.254.170.2/v4", (uri, token) => throw new HttpRequestException("down"), () => []);
        Assert.Equal(("127.0.0.1", AdvertisedAddressResolver.LoopbackSource), (loopback.Address, loopback.Source));

        var cli = AutoOrgServerOptions.ParseArgs(["--pod-ip", "10.7.7.7", "--healthcheck", "--sse-heartbeat-sec", "0"]);
        Assert.Equal("10.7.7.7", cli.PodIp);
        Assert.Equal(AdvertisedAddressResolver.ConfigSource, cli.PodIpOrigin);
        Assert.True(cli.Healthcheck);
        Assert.Equal(TimeSpan.Zero, cli.SseHeartbeatInterval);
    }

    [Fact]
    public async Task Healthcheck_ExitsNonZeroWhenNothingListens()
    {
        var code = await ServerHealthcheck.ProbeAsync($"http://127.0.0.1:{FreePort()}/healthz");
        Assert.Equal(1, code);
    }

    [Fact]
    public async Task SseStream_EmitsCommentHeartbeat_AndHealthcheckPasses()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-sse-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        var spec = Path.Combine(tmp, "beat.aorg");
        await File.WriteAllTextAsync(spec, """
            org SseBeat version "1.0.0" {
              msg Ping(item_id: Id)
              actor Echo keyed_by(item_id: Id) {
                state { n: Int = 0 }
                on p: Ping from Client { n = n + 1 }
              }
              verify BeatProof {
                bounds { Id: {"I1"} MaxMailboxes: {2} MaxAgentSteps: {0} }
                world_emit Client : Ping -> Echo
                invariant NonNeg: always forall e in Echo: e.n >= 0
              }
            }
            """);
        var port = FreePort();
        await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = spec,
            BindHost = "127.0.0.1",
            Port = port,
            EnableUi = true,
            SseHeartbeatInterval = TimeSpan.FromMilliseconds(200),
            PodIp = "127.0.0.1",
            PodIpOrigin = AdvertisedAddressResolver.ConfigSource
        });
        await server.App.StartAsync();
        try
        {
            Assert.Equal(0, await ServerHealthcheck.ProbeAsync($"http://127.0.0.1:{port}/healthz"));

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/stream");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();
            await using var body = await resp.Content.ReadAsStreamAsync();
            var buf = new byte[2048];
            var text = new StringBuilder();
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!text.ToString().Contains(": ping", StringComparison.Ordinal))
            {
                var n = await body.ReadAsync(buf, readCts.Token);
                if (n == 0) break;
                text.Append(Encoding.UTF8.GetString(buf, 0, n));
            }
            var raw = text.ToString();
            Assert.Contains("connected", raw, StringComparison.Ordinal);
            Assert.Contains(": ping", raw, StringComparison.Ordinal);
        }
        finally
        {
            await server.App.StopAsync();
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void PostgresSettings_QuotePunctuation_AndReadRotatedPasswordFile()
    {
        var punctuated = PostgresConnectionSettings.Resolve(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = "db.internal",
            ["port"] = "5432",
            ["database"] = "aorg",
            ["username"] = "aorgadmin",
            ["password"] = "p@ss;w=ord 'x'",
            ["ssl_mode"] = "Require",
            ["trust_server_certificate"] = "true"
        }, "actors.postgres", _ => null);
        var parsed = new NpgsqlConnectionStringBuilder(punctuated.ToConnectionString());
        Assert.Equal("db.internal", parsed.Host);
        Assert.Equal(5432, parsed.Port);
        Assert.Equal("aorg", parsed.Database);
        Assert.Equal("aorgadmin", parsed.Username);
        Assert.Equal("p@ss;w=ord 'x'", parsed.Password);
        Assert.Equal(SslMode.Require, parsed.SslMode);

        var overlaid = PostgresConnectionSettings.Resolve(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["connection_string"] = "Host=db.internal;Database=aorg;Username=aorgadmin",
            ["password"] = "semi;colon"
        }, "actors.postgres", _ => null);
        Assert.Equal("semi;colon", new NpgsqlConnectionStringBuilder(overlaid.ToConnectionString()).Password);

        var fromEnv = PostgresConnectionSettings.Resolve(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["backend"] = "postgres" },
            "actors.postgres",
            name => name switch
            {
                "PG_HOST" => "env-host",
                "PG_DATABASE" => "envdb",
                "PG_USER" => "envuser",
                "PG_PASSWORD" => "env;pass",
                _ => null
            });
        var envParsed = new NpgsqlConnectionStringBuilder(fromEnv.ToConnectionString());
        Assert.Equal("env-host", envParsed.Host);
        Assert.Equal("env;pass", envParsed.Password);

        var dir = Path.Combine(Path.GetTempPath(), $"aorg-pgpw-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "password");
            File.WriteAllText(file, "first-secret\n");
            Assert.Equal("first-secret", PostgresConnectionSettings.ReadPasswordFile(file));
            File.WriteAllText(file, " secret \n");
            Assert.Equal(" secret ", PostgresConnectionSettings.ReadPasswordFile(file));
            File.WriteAllText(file, "{secret;123");
            Assert.Equal("{secret;123", PostgresConnectionSettings.ReadPasswordFile(file));
            File.WriteAllText(file, """{"username":"aorgadmin","password":" rotated;secret "}""");
            Assert.Equal(" rotated;secret ", PostgresConnectionSettings.ReadPasswordFile(file));
            var spaced = PostgresConnectionSettings.Resolve(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["host"] = "db.internal",
                ["database"] = "aorg",
                ["username"] = "aorgadmin",
                ["password"] = " secret "
            }, "actors.postgres", _ => null);
            Assert.Equal(" secret ", new NpgsqlConnectionStringBuilder(spaced.ToConnectionString()).Password);
            Assert.NotEqual(
                DeferredRoleTaskInbox.TaskIdFor("org", "C1", "Gate", "C1", "FinanceLead", "Approve", "h1", "effect-a"),
                DeferredRoleTaskInbox.TaskIdFor("org", "C1", "Gate", "C1", "FinanceLead", "Approve", "h2", "effect-a"));
            Assert.NotEqual(
                DeferredRoleTaskInbox.TaskIdFor("org", "C1", "Gate", "C1", "FinanceLead", "Approve", "h1", "effect-a"),
                DeferredRoleTaskInbox.TaskIdFor("org", "C1", "Gate", "C1", "FinanceLead", "Approve", "h1", "effect-b"));

            var fileSettings = PostgresConnectionSettings.Resolve(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["host"] = "db.internal",
                ["database"] = "aorg",
                ["username"] = "aorgadmin",
                ["password"] = "stale",
                ["password_file"] = file,
                ["password_refresh_sec"] = "15"
            }, "actors.postgres", _ => null);
            Assert.Equal(file, fileSettings.PasswordFile);
            Assert.Equal(TimeSpan.FromSeconds(15), fileSettings.PasswordRefresh);
            Assert.True(string.IsNullOrEmpty(new NpgsqlConnectionStringBuilder(fileSettings.ToConnectionString()).Password));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task DeferredApprovals_ListParkedGates_AndSignedDecideSubmitsApprovalGranted()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-appr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        var spec = Path.Combine(tmp, "gate.aorg");
        await File.WriteAllTextAsync(spec, """
            org DeferredGate version "1.0.0" {
              msg Claim(claim_id: Id, amount_usd: Int)
              role_task ApproveClaim(claim_id: Id) {
                prompt: "Approve claim over $50"
                response { approved: Bool }
                authorizes when approved
              }
              tool PayoutApi {
                effect: external_irreversible
                op transfer(claim_id: Id, amount_usd: Int) -> Str
              }
              role FinanceLead {
                sla: 1h on_timeout -> expire
              }
              decision Tier(amount_usd: Int) -> Str by table(first) {
                when amount_usd <= 50 => "Auto"
                when true => "Needs"
              }
              actor Gate keyed_by(claim_id: Id) {
                state {
                  paid: Bool = false
                  pending_usd: Int = 0
                  approvals: Set<Role> = {}
                }
                on c: Claim from Employee {
                  require !paid && c.amount_usd > 0
                  let tier = decide Tier(c.amount_usd)
                  if tier == "Auto" {
                    paid = true
                    call PayoutApi.transfer(claim_id, c.amount_usd)
                  } else {
                    pending_usd = c.amount_usd
                    assign ApproveClaim(claim_id) -> {FinanceLead} on_hash claim_id
                  }
                }
                on sig: ApproveClaim from FinanceLead {
                  require !paid && pending_usd > 0 && sig.approved
                  approvals += sig.role
                  paid = true
                  call PayoutApi.transfer(claim_id, pending_usd)
                }
              }
            }
            """);
        var bindings = Path.Combine(tmp, "aorg.toml");
        await File.WriteAllTextAsync(bindings, """
            [server]
            role_task_hmac_secret = "test-approval-secret"
            role_principal.FinanceLead = "*@finance.corp"
            """);
        var port = FreePort();
        await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = spec,
            BindingsPath = bindings,
            MockTools = true,
            RoleTaskModeOverride = "deferred",
            BindHost = "127.0.0.1",
            Port = port,
            PodIp = "127.0.0.1",
            PodIpOrigin = AdvertisedAddressResolver.ConfigSource
        });
        await server.App.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var blocked = await http.PostAsync("/v1/ingress/Gate/ApprovalGranted",
                new StringContent("""{"correlationId":"C-HI","sender":"FinanceLead","payload":{"claim_id":"C-HI","role":"FinanceLead","payload_hash":"C-HI"}}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);

            (await PostClaim(http, "C-LO", 25)).EnsureSuccessStatusCode();
            var empty = JsonDocument.Parse(await http.GetStringAsync("/v1/role-tasks/pending")).RootElement.GetProperty("pending");
            Assert.Equal(0, empty.GetArrayLength());

            (await PostClaim(http, "C-HI", 300)).EnsureSuccessStatusCode();
            var pendingDoc = JsonDocument.Parse(await http.GetStringAsync("/v1/role-tasks/pending")).RootElement;
            Assert.Equal("deferred", pendingDoc.GetProperty("mode").GetString());
            var pending = pendingDoc.GetProperty("pending");
            Assert.Equal(1, pending.GetArrayLength());
            Assert.Equal("C-HI", pending[0].GetProperty("correlationId").GetString());
            Assert.Equal("Gate", pending[0].GetProperty("actorName").GetString());
            Assert.Equal("C-HI", pending[0].GetProperty("actorKey").GetString());
            Assert.Equal("FinanceLead", pending[0].GetProperty("roleName").GetString());
            var taskId = pending[0].GetProperty("taskId").GetString()!;
            var taskName = pending[0].GetProperty("taskName").GetString()!;
            var approveBody = new Dictionary<string, object?> { ["approved"] = true };
            var approveSha = RoleTaskCodec.ComputeResponseSha256(
                new RoleTaskDecl(taskName, [], "Approve", [new RoleTaskResponseFieldDecl("approved", "Bool", false, null)], new IdentExpr("approved")),
                approveBody);
            var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();

            var verifier = new SignedRoleTaskVerifier("DeferredGate", "test-approval-secret");
            var badSig = verifier.Sign("C-HI", "Gate", "C-HI", "FinanceLead", taskName, "C-HI", taskId, "intern@other.org", approveSha, exp);
            var denied = await http.PostAsync($"/v1/role-tasks/{taskId}/respond",
                new StringContent(JsonSerializer.Serialize(new { response = approveBody, principal = "intern@other.org", expiresAt = exp, signatureHex = badSig }), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

            var goodSig = verifier.Sign("C-HI", "Gate", "C-HI", "FinanceLead", taskName, "C-HI", taskId, "cfo@finance.corp", approveSha, exp);
            var ok = await http.PostAsync($"/v1/role-tasks/{taskId}/respond",
                new StringContent(JsonSerializer.Serialize(new { response = approveBody, principal = "cfo@finance.corp", reason = "signed", expiresAt = exp, signatureHex = goodSig }), Encoding.UTF8, "application/json"));
            ok.EnsureSuccessStatusCode();
            var decided = JsonDocument.Parse(await ok.Content.ReadAsStringAsync()).RootElement;
            Assert.True(decided.GetProperty("resolved").GetBoolean());
            Assert.Equal("127.0.0.1", decided.GetProperty("ingressPod").GetString());

            var state = JsonDocument.Parse(await http.GetStringAsync("/v1/state/Gate/C-HI")).RootElement.GetProperty("fields");
            Assert.True(state.GetProperty("paid").GetBoolean());
            Assert.Equal(300, state.GetProperty("pending_usd").GetInt32());

            var after = JsonDocument.Parse(await http.GetStringAsync("/v1/role-tasks/pending")).RootElement.GetProperty("pending");
            Assert.Equal(0, after.GetArrayLength());
        }
        finally
        {
            await server.App.StopAsync();
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public async Task JsonApprovalInbox_RoundTripsParkedGate()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-inbox-{Guid.NewGuid():N}");
        try
        {
            var store = new JsonFileDeferredRoleTaskStore(dir);
            var record = new DeferredRoleTaskRecord(
                "rt_abc", "DeferredGate", "C-HI", "Gate", "C-HI", "claim_id", "FinanceLead", "Approve", "C-HI",
                new Dictionary<string, object?>(StringComparer.Ordinal), null,
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["pending_usd"] = 300 },
                DateTimeOffset.Parse("2026-12-13T00:00:00Z"));
            await store.UpsertAsync(record, CancellationToken.None);
            var listed = await store.ListAsync("DeferredGate", CancellationToken.None);
            Assert.Single(listed);
            Assert.Equal("C-HI", listed[0].ActorKey);
            Assert.Equal("claim_id", listed[0].KeyField);
            var claimed = await store.TryRemoveAsync("DeferredGate", "rt_abc", CancellationToken.None);
            Assert.NotNull(claimed);
            Assert.Empty(await store.ListAsync("DeferredGate", CancellationToken.None));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static async Task<HttpResponseMessage> PostClaim(HttpClient http, string id, int amount)
    {
        var body = JsonSerializer.Serialize(new
        {
            correlationId = id,
            sender = "Employee",
            envelopeId = "env-" + id,
            payload = new { claim_id = id, amount_usd = amount }
        });
        return await http.PostAsync("/v1/ingress/Gate/Claim", new StringContent(body, Encoding.UTF8, "application/json"));
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
