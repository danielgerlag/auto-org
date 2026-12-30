using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using AutoOrg.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Wasmtime;
using Xunit;

namespace AutoOrg.Tests;

public sealed class ControlPlaneAndWasmTests
{
    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private const string WasmOrderSpec = """
        org WasmPricingOrg version "1.0.0"
          msg PlaceOrder(order_id: Id, amount_usd: Int)
          msg Settled(order_id: Id, net_usd: Int)

          extern calc_discount(amount_usd: Int) -> Int
            ensures result >= 0 && result <= amount_usd

          actor CheckoutActor[order_id: Id] {
            state {
              settled: Bool = false
              net_usd: Int = 0
            }
            on o: PlaceOrder from Gateway {
              require !settled
              // No discount can satisfy `ensures` for a negative amount.
              require o.amount_usd >= 0
              let disc = extern calc_discount(o.amount_usd)
              net_usd = o.amount_usd - disc
              settled = true
              emit Settled(o.order_id, net_usd) -> External
            }
          }

          verify PricingProof {
            bounds { Id: {"O1"} amount_usd: {100, 300} calc_discount: {0, 10, 30} max_mailboxes: 3 max_agent_steps: 0 }
            input Gateway: PlaceOrder -> CheckoutActor
            invariant NonNegNet: forall c in CheckoutActor: c.net_usd >= 0
          }
        """;

    // Valid WASM 1.0 binary: (module (func (export "calc_discount") (param i32) (result i32) (i32.div_s (local.get 0) (i32.const 10))))
    private static readonly byte[] ValidDiscountWasm =
    [
        0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00, // magic + version 1
        0x01, 0x06, 0x01, 0x60, 0x01, 0x7F, 0x01, 0x7F, // type section: (i32) -> i32
        0x03, 0x02, 0x01, 0x00,                         // func section: 1 func of type 0
        0x07, 0x11, 0x01, 0x0D,                         // export section: "calc_discount" -> func 0
        (byte)'c',(byte)'a',(byte)'l',(byte)'c',(byte)'_',(byte)'d',(byte)'i',(byte)'s',(byte)'c',(byte)'o',(byte)'u',(byte)'n',(byte)'t',
        0x00, 0x00,
        0x0A, 0x09, 0x01, 0x07, 0x00,                   // code section: 0 locals
        0x20, 0x00,                                     // local.get 0
        0x41, 0x0A,                                     // i32.const 10
        0x6D,                                           // i32.div_s
        0x0B                                            // end
    ];

    // Valid WASM 1.0 binary: (module (func (export "calc_discount") (param i32) (result i32) (i32.const 9999))) -> violates ensures!
    private static readonly byte[] BuggyDiscountWasm =
    [
        0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00,
        0x01, 0x06, 0x01, 0x60, 0x01, 0x7F, 0x01, 0x7F,
        0x03, 0x02, 0x01, 0x00,
        0x07, 0x11, 0x01, 0x0D,
        (byte)'c',(byte)'a',(byte)'l',(byte)'c',(byte)'_',(byte)'d',(byte)'i',(byte)'s',(byte)'c',(byte)'o',(byte)'u',(byte)'n',(byte)'t',
        0x00, 0x00,
        0x0A, 0x08, 0x01, 0x06, 0x00,
        0x41, 0x8F, 0xCE, 0x00,                         // i32.const 9999 (SLEB128: 0x8F 0xCE 0x00)
        0x0B
    ];

    // Valid WASM 1.0 binary: (module (func (export "spin") (param i32) (result i32) (loop (br 0)) (i32.const 0))) -> fuel exhaustion trap!
    private static readonly byte[] InfiniteLoopWasm =
    [
        0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00,
        0x01, 0x06, 0x01, 0x60, 0x01, 0x7F, 0x01, 0x7F,
        0x03, 0x02, 0x01, 0x00,
        0x07, 0x08, 0x01, 0x04, (byte)'s',(byte)'p',(byte)'i',(byte)'n', 0x00, 0x00,
        0x0A, 0x0B, 0x01, 0x09, 0x00,
        0x03, 0x40,                                     // loop void
        0x0C, 0x00,                                     // br 0
        0x0B,                                           // end loop
        0x41, 0x00,                                     // i32.const 0
        0x0B                                            // end func
    ];

    [Fact]
    public async Task WasmExternDispatcher_RunsSandboxedWasm_EnforcesEnsuresRollback_And_StopsInfiniteLoopWithFuel()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-wasm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var goodWasm = Path.Combine(tmpDir, "good.wasm");
            var badWasm = Path.Combine(tmpDir, "bad.wasm");
            var loopWasm = Path.Combine(tmpDir, "loop.wasm");
            await File.WriteAllBytesAsync(goodWasm, ValidDiscountWasm);
            await File.WriteAllBytesAsync(badWasm, BuggyDiscountWasm);
            await File.WriteAllBytesAsync(loopWasm, InfiniteLoopWasm);

            var specPath = Path.Combine(tmpDir, "pricing.aorg");
            await File.WriteAllTextAsync(specPath, WasmOrderSpec);

            // 1. Valid WASM module inside aorg-server: 200 - (200 / 10) = 180
            var goodToml = Path.Combine(tmpDir, "good.toml");
            await File.WriteAllTextAsync(goodToml, """
                [externs.calc_discount]
                backend = "wasm"
                module = "good.wasm"
                export = "calc_discount"
                fuel = 10000
                """);

            var port1 = GetFreePort();
            await using var srv1 = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = goodToml, BindHost = "127.0.0.1", Port = port1
            });
            await srv1.App.StartAsync();
            using var http1 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port1}") };
            var resp1 = await http1.PostAsync("/v1/ingress/CheckoutActor/PlaceOrder", new StringContent(
                JsonSerializer.Serialize(new { correlationId = "W1", sender = "Gateway", envelopeId = "ew1", payload = new { order_id = "W1", amount_usd = 200 } }),
                Encoding.UTF8, "application/json"));
            resp1.EnsureSuccessStatusCode();
            var st1 = JsonDocument.Parse(await http1.GetStringAsync("/v1/state/CheckoutActor/W1")).RootElement;
            Assert.Equal(180, st1.GetProperty("fields").GetProperty("net_usd").GetInt32());
            await srv1.App.StopAsync();

            // 2. Buggy WASM module returning 9999 -> MUST fail with 422 ENSURES_VIOLATION and keep actor clean!
            var badToml = Path.Combine(tmpDir, "bad.toml");
            await File.WriteAllTextAsync(badToml, """
                [externs.calc_discount]
                backend = "wasm"
                module = "bad.wasm"
                export = "calc_discount"
                fuel = 10000
                """);

            var port2 = GetFreePort();
            await using var srv2 = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = badToml, BindHost = "127.0.0.1", Port = port2
            });
            await srv2.App.StartAsync();
            using var http2 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port2}") };
            var resp2 = await http2.PostAsync("/v1/ingress/CheckoutActor/PlaceOrder", new StringContent(
                JsonSerializer.Serialize(new { correlationId = "W2", sender = "Gateway", envelopeId = "ew2", payload = new { order_id = "W2", amount_usd = 200 } }),
                Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, resp2.StatusCode);
            Assert.Contains("ENSURES_VIOLATION", await resp2.Content.ReadAsStringAsync());
            await srv2.App.StopAsync();

            // 3. Infinite-loop WASM module -> MUST trap on fuel exhaustion instead of hanging!
            var parsedSpec = AorgParser.Parse(WasmOrderSpec);
            using var loopDisp = new WasmExternDispatcher(
                new Dictionary<string, ExternBindingEntry>
                {
                    ["calc_discount"] = new("wasm", ModulePath: loopWasm, ExportName: "spin", FuelLimit: 500)
                },
                parsedSpec.ExternFunctions);
            await Assert.ThrowsAsync<TrapException>(async () =>
                await loopDisp.InvokeAsync("calc_discount", new OrgCallContext("W3", "CheckoutActor"), new Dictionary<string, object?> { ["amount_usd"] = 100 }));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ControlPlaneApiMode_MultiOrgDeploy_TenantIsolation_TwoNodeRendezvous_DiffUpgrade_PauseDelete_And_Ui()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-cp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            const string orgV1 = """
                org TenantLedger version "1.0.0"
                  msg Credit(acct_id: Id, amount_usd: Int)
                  msg Credited(acct_id: Id, balance_usd: Int)

                  actor AccountActor[acct_id: Id] {
                    state { balance_usd: Int = 0 }
                    on c: Credit from Gateway {
                      require c.amount_usd >= 0
                      balance_usd = balance_usd + c.amount_usd
                      emit Credited(c.acct_id, balance_usd) -> External
                    }
                  }

                  verify LedgerProof {
                    bounds { Id: {"A1"} amount_usd: {10} max_mailboxes: 3 max_agent_steps: 0 }
                    input Gateway: Credit -> AccountActor
                    invariant NonNeg: forall a in AccountActor: a.balance_usd >= 0
                  }
                """;

            // Compatible law-only upgrade (adds bonus +1 on credit!)
            var orgV2 = orgV1
                .Replace("version \"1.0.0\"", "version \"1.1.0\"")
                .Replace("balance_usd = balance_usd + c.amount_usd", "balance_usd = balance_usd + c.amount_usd + 1");

            const string adminKey = "cp-admin-key-777";
            const string clusterSecret = "cp-cluster-secret-777";
            var srvToml = Path.Combine(tmpDir, "server.toml");
            await File.WriteAllTextAsync(srvToml, $"""
                [server]
                admin_api_key = "{adminKey}"
                """);

            // Shared registry across 2 clustered API-mode nodes!
            using var sharedRegistry = new InMemoryOrgRegistryStore();
            var n1Pub = GetFreePort();
            var n1Admin = GetFreePort();
            var n2Pub = GetFreePort();
            var n2Admin = GetFreePort();
            var ring = new[]
            {
                new ClusterPeer("cp-1", $"http://127.0.0.1:{n1Admin}"),
                new ClusterPeer("cp-2", $"http://127.0.0.1:{n2Admin}"),
            };

            await using var node1 = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "api", BindingsPath = srvToml, ClusterMode = "rendezvous", ClusterSecret = clusterSecret,
                RegistryStoreOverride = sharedRegistry,
                BindHost = "127.0.0.1", Port = n1Pub, AdminPort = n1Admin,
                PodIp = "cp-1", PodName = "cp-1", StaticPeers = ring, EnableUi = true
            });
            await using var node2 = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "api", BindingsPath = srvToml, ClusterMode = "rendezvous", ClusterSecret = clusterSecret,
                RegistryStoreOverride = sharedRegistry,
                BindHost = "127.0.0.1", Port = n2Pub, AdminPort = n2Admin,
                PodIp = "cp-2", PodName = "cp-2", StaticPeers = ring
            });
            await node1.App.StartAsync();
            await node2.App.StartAsync();

            using var pub1 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{n1Pub}") };
            using var adm1 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{n1Admin}") };
            using var adm2 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{n2Admin}") };
            adm1.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
            adm2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);

            // 1. Admin port isolation: control plane /v1/orgs and /ui return 404 on public port!
            Assert.Equal(HttpStatusCode.NotFound, (await pub1.GetAsync("/v1/orgs")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await pub1.GetAsync("/ui")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await pub1.GetAsync("/mission/discovery")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await adm2.GetAsync("/mission")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await pub1.GetAsync("/api/stream", HttpCompletionOption.ResponseHeadersRead)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await adm2.GetAsync("/api/stream", HttpCompletionOption.ResponseHeadersRead)).StatusCode);
            using var anonymous = new HttpClient { BaseAddress = adm1.BaseAddress };
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/stream", HttpCompletionOption.ResponseHeadersRead)).StatusCode);
            using var discovery = JsonDocument.Parse(await adm1.GetStringAsync("/mission/discovery"));
            Assert.Equal("control", discovery.RootElement.GetProperty("mode").GetString());
            Assert.Equal("cp-1", discovery.RootElement.GetProperty("node").GetProperty("id").GetString());
            Assert.Contains(discovery.RootElement.GetProperty("capabilities").EnumerateArray(), cap => cap.GetString() == "topology");
            Assert.Contains(discovery.RootElement.GetProperty("capabilities").EnumerateArray(), cap => cap.GetString() == "stream");

            using var stream = await adm1.GetAsync("/api/stream", HttpCompletionOption.ResponseHeadersRead);
            stream.EnsureSuccessStatusCode();
            Assert.Equal("text/event-stream", stream.Content.Headers.ContentType?.MediaType);
            using var lines = new StreamReader(await stream.Content.ReadAsStreamAsync());
            async Task<JsonElement> NextEvent(string type, string? orgId)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (await lines.ReadLineAsync(timeout.Token) is { } line)
                {
                    if (line.Length == 0 || line.StartsWith(':')) continue;
                    Assert.StartsWith("data: ", line);
                    using var doc = JsonDocument.Parse(line[6..]);
                    var message = doc.RootElement;
                    var eventType = message.GetProperty("eventType").GetString();
                    if (eventType != type && eventType is not ("deployment" or "connected")) continue;
                    Assert.Equal(type, eventType);
                    Assert.Equal(orgId, message.GetProperty("orgId").GetString());
                    return message.GetProperty("payload").Clone();
                }
                throw new EndOfStreamException();
            }
            Assert.True((await NextEvent("connected", null)).TryGetProperty("subscriberId", out _));

            // 2. Deploy two independent orgs (org-alpha & org-beta) on node-1
            foreach (var orgId in new[] { "org-alpha", "org-beta" })
            {
                var dep = await adm1.PostAsync($"/v1/orgs/{orgId}/deploy", new StringContent(
                    JsonSerializer.Serialize(new { aorgSource = orgV1 }), Encoding.UTF8, "application/json"));
                dep.EnsureSuccessStatusCode();
                Assert.Equal(1, (await NextEvent("deployment", orgId)).GetProperty("generation").GetInt64());
            }

            var localKey = Enumerable.Range(1, 50).Select(i => $"local-{i}")
                .First(k => OrgClusterRouter.PickOwner("org-beta::AccountActor", k, ring).PeerId == "cp-1");
            (await pub1.PostAsync("/v1/orgs/org-beta/ingress/AccountActor/Credit", new StringContent(
                JsonSerializer.Serialize(new { correlationId = localKey, sender = "Gateway", envelopeId = "e-local", payload = new { acct_id = localKey, amount_usd = 10 } }),
                Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
            var actor = await NextEvent("actor_state", "org-beta");
            Assert.Equal(localKey, actor.GetProperty("correlationId").GetString());
            Assert.Equal("AccountActor", actor.GetProperty("data").GetProperty("actorName").GetString());
            Assert.Equal(localKey, actor.GetProperty("data").GetProperty("key").GetString());

            var listJson = JsonDocument.Parse(await adm1.GetStringAsync("/v1/orgs")).RootElement;
            Assert.Equal(2, listJson.GetProperty("orgs").GetArrayLength());

            using var snapshot = JsonDocument.Parse(await adm1.GetStringAsync("/api/orgs/org-alpha/topology"));
            var evidence = snapshot.RootElement.GetProperty("bundle");
            var expected = OrgBundle.Build(AorgParser.Parse(orgV1), orgV1);
            Assert.Equal(expected.ContractSha256, evidence.GetProperty("contractSha256").GetString());
            Assert.Equal(expected.LawSha256, evidence.GetProperty("lawSha256").GetString());
            var attestation = evidence.GetProperty("attestation");
            Assert.Equal("dev_bfs", attestation.GetProperty("tier").GetString());
            Assert.Equal("NonNeg", Assert.Single(attestation.GetProperty("propertiesProved").EnumerateArray()).GetString());
            Assert.False(evidence.TryGetProperty("rawSource", out _));

            // Multi-org Visualizer dashboard renders on admin port!
            var uiHtml = await adm1.GetStringAsync("/ui");
            Assert.Contains("Multi-Org Control Plane", uiHtml);

            // 3. Pick a key owned by cp-2 for org-alpha, send via node-1 public ingress -> must forward to cp-2!
            string keyForNode2 = Enumerable.Range(1, 50)
                .Select(i => $"acct-{i}")
                .First(k => OrgClusterRouter.PickOwner("org-alpha::AccountActor", k, ring).PeerId == "cp-2");

            var alphaResp = await pub1.PostAsync("/v1/orgs/org-alpha/ingress/AccountActor/Credit", new StringContent(
                JsonSerializer.Serialize(new { correlationId = keyForNode2, sender = "Gateway", envelopeId = "e-a1", payload = new { acct_id = keyForNode2, amount_usd = 100 } }),
                Encoding.UTF8, "application/json"));
            alphaResp.EnsureSuccessStatusCode();

            // Same key on org-beta with different amount -> strict tenant isolation!
            var betaResp = await pub1.PostAsync("/v1/orgs/org-beta/ingress/AccountActor/Credit", new StringContent(
                JsonSerializer.Serialize(new { correlationId = keyForNode2, sender = "Gateway", envelopeId = "e-b1", payload = new { acct_id = keyForNode2, amount_usd = 500 } }),
                Encoding.UTF8, "application/json"));
            betaResp.EnsureSuccessStatusCode();

            var alphaSt = JsonDocument.Parse(await adm2.GetStringAsync($"/v1/orgs/org-alpha/state/AccountActor/{keyForNode2}")).RootElement;
            Assert.Equal(100, alphaSt.GetProperty("fields").GetProperty("balance_usd").GetInt32());

            // 4. Diff & Upgrade org-alpha (v1.0.0 -> v1.1.0) on node-1 -> version fence propagates to node-2!
            var diffResp = await adm1.PostAsync("/v1/orgs/org-alpha/diff", new StringContent(
                JsonSerializer.Serialize(new { aorgSource = orgV2 }), Encoding.UTF8, "application/json"));
            diffResp.EnsureSuccessStatusCode();
            var diffJson = JsonDocument.Parse(await diffResp.Content.ReadAsStringAsync()).RootElement;
            Assert.True(diffJson.GetProperty("canHotSwap").GetBoolean());

            var upgResp = await adm1.PostAsync("/v1/orgs/org-alpha/upgrade", new StringContent(
                JsonSerializer.Serialize(new { aorgSource = orgV2, policy = "migrate_in_place" }), Encoding.UTF8, "application/json"));
            upgResp.EnsureSuccessStatusCode();
            var upgJson = JsonDocument.Parse(await upgResp.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(2, upgJson.GetProperty("generation").GetInt64());
            Assert.Equal(2, (await NextEvent("deployment", "org-alpha")).GetProperty("generation").GetInt64());
            using var updated = JsonDocument.Parse(await adm1.GetStringAsync("/api/orgs/org-alpha/topology"));
            Assert.Equal(OrgBundle.Build(AorgParser.Parse(orgV2), orgV2).LawSha256,
                updated.RootElement.GetProperty("bundle").GetProperty("lawSha256").GetString());

            // Second credit on org-alpha uses v1.1.0 (+1 bonus -> 100 + 50 + 1 = 151) on cp-2!
            var alphaResp2 = await pub1.PostAsync("/v1/orgs/org-alpha/ingress/AccountActor/Credit", new StringContent(
                JsonSerializer.Serialize(new { correlationId = keyForNode2, sender = "Gateway", envelopeId = "e-a2", payload = new { acct_id = keyForNode2, amount_usd = 50 } }),
                Encoding.UTF8, "application/json"));
            alphaResp2.EnsureSuccessStatusCode();
            var alphaSt2 = JsonDocument.Parse(await adm2.GetStringAsync($"/v1/orgs/org-alpha/state/AccountActor/{keyForNode2}")).RootElement;
            Assert.Equal(151, alphaSt2.GetProperty("fields").GetProperty("balance_usd").GetInt32());

            // 5. Pause -> 503, Resume -> 200, Delete -> 404 on org-beta
            const string beta = "/v1/orgs/org-beta";
            async Task<string> ReviewedDeleteAsync()
            {
                using var details = JsonDocument.Parse(await adm1.GetStringAsync(beta));
                return $"{beta}?expectedRevision={Uri.EscapeDataString(details.RootElement.GetProperty("deleteRevision").GetString()!)}";
            }
            var reviewed = await ReviewedDeleteAsync();
            (await adm1.PostAsync("/v1/orgs/org-beta/pause", null)).EnsureSuccessStatusCode();
            Assert.Equal("paused", (await NextEvent("deployment", "org-beta")).GetProperty("status").GetString());
            var pausedResp = await pub1.PostAsync("/v1/orgs/org-beta/ingress/AccountActor/Credit", new StringContent(
                JsonSerializer.Serialize(new { correlationId = "acct-p", sender = "Gateway", envelopeId = "e-bp", payload = new { acct_id = "acct-p", amount_usd = 10 } }),
                Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, pausedResp.StatusCode);

            (await adm1.PostAsync("/v1/orgs/org-beta/resume", null)).EnsureSuccessStatusCode();
            Assert.Equal("active", (await NextEvent("deployment", "org-beta")).GetProperty("status").GetString());
            Assert.Equal(HttpStatusCode.Conflict, (await adm2.DeleteAsync(reviewed)).StatusCode);
            (await adm1.DeleteAsync("/v1/orgs/org-beta")).EnsureSuccessStatusCode();
            Assert.Equal("retired", (await NextEvent("deployment", "org-beta")).GetProperty("status").GetString());
            var deletedResp = await pub1.PostAsync("/v1/orgs/org-beta/ingress/AccountActor/Credit", new StringContent(
                JsonSerializer.Serialize(new { correlationId = "acct-d", sender = "Gateway", envelopeId = "e-bd", payload = new { acct_id = "acct-d", amount_usd = 10 } }),
                Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.NotFound, deletedResp.StatusCode);

            // Reusing the same ID, source and generation must not revive an old review.
            (await adm2.PostAsync($"{beta}/deploy", new StringContent(
                JsonSerializer.Serialize(new { aorgSource = orgV1 }), Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Conflict, (await adm2.DeleteAsync(reviewed)).StatusCode);
            (await adm2.DeleteAsync(await ReviewedDeleteAsync())).EnsureSuccessStatusCode();

            await node1.App.StopAsync();
            await node2.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DistributedBudgetLedger_EnforcesCeiling_RefundsUnusedReserve_And_ReapsExpiredLeases()
    {
        var ledger = new InMemoryDistributedBudgetLedger();

        // Ceiling = 500 cents; two concurrent pods reserve 200c each (400c reserved <= 500c)
        var r1 = await ledger.TryReserveAsync("CORR-B1", reserveCents: 200, maxCents: 500, TimeSpan.FromMinutes(1));
        var r2 = await ledger.TryReserveAsync("CORR-B1", reserveCents: 200, maxCents: 500, TimeSpan.FromMilliseconds(50));
        Assert.True(r1.Allowed);
        Assert.True(r2.Allowed);

        // Third pod trying to reserve 200c would exceed 500c -> DENIED!
        var r3 = await ledger.TryReserveAsync("CORR-B1", reserveCents: 200, maxCents: 500, TimeSpan.FromMinutes(1));
        Assert.False(r3.Allowed);

        // Pod 1 finishes with actual 60c -> refunds 140c!
        await ledger.ReconcileAsync("CORR-B1", r1.ReservationId!, actualCents: 60);

        // Pod 2 crashes (SIGKILL); after 50ms lease expires, reaper conservatively settles full 200c
        await Task.Delay(80);
        int reaped = await ledger.ReapExpiredReservationsAsync();
        Assert.Equal(1, reaped);

        var (spent, reserved) = await ledger.GetTotalsAsync("CORR-B1");
        Assert.Equal(260, spent); // 60 actual + 200 conservative expired lease
        Assert.Equal(0, reserved);
    }

    [Fact]
    public async Task DistributedBudgetReservation_IsReleased_WhenAgentTurnFailsBeforeItsModelRuns()
    {
        const string src = """
            org UnboundTier version "1.0.0"
              msg Ping(id: Id)
              role Admin sla 1h timeout expire
              budget Cap {
                max_usd_per_correlation: 1.00
                on_exceeded: escalate Admin
              }
              agent Echo {
                model "unbound" turns 2
                receives Ping
                escalates Admin
                "echo"
              }
            """;
        var ledger = new InMemoryDistributedBudgetLedger();
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(
            OrgBundle.Build(AorgParser.Parse(src), src), ProofPolicy.UnsafeUnverified, config, [], new AutoRespondRoleTaskHandler(), modelDrivers: [])
        {
            DistributedBudgetLedger = ledger
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.SubmitExternalAsync("C-LEAK", "Client", "Echo", "Ping", new() { ["id"] = "A" }));

        Assert.Equal((0L, 0L), await ledger.GetTotalsAsync("C-LEAK"));
    }

    [Fact]
    public async Task ControlPlane_JsonDirRegistry_PersistsDeployedOrgsAcrossServerRestarts()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-regdir-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var regDir = Path.Combine(tmpDir, "registry");
            var stateDir = Path.Combine(tmpDir, "state").Replace("\\", "/");
            var bindingsPath = Path.Combine(tmpDir, "server.toml");
            await File.WriteAllTextAsync(bindingsPath, $"""
                [actors]
                backend = "json_dir"
                path = "{stateDir}"
                """);
            const string spec = """
                org PersistOrg version "1.0.0"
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

            var p1 = GetFreePort();
            await using (var s1 = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "api", RegistryDir = regDir, BindingsPath = bindingsPath, BindHost = "127.0.0.1", Port = p1
            }))
            {
                await s1.App.StartAsync();
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{p1}") };
                (await http.PostAsync("/v1/orgs/persist-one/deploy", new StringContent(
                    JsonSerializer.Serialize(new { aorgSource = spec }), Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
                foreach (var (bindingsToml, message) in new[]
                {
                    ("[foundry]\napi_key = \"inline-test-key\"", "[foundry].api_key cannot be set"),
                    ("[foundry]\napi_key = \"${UNSET_TEST_KEY}\"", "[foundry].api_key cannot be set"),
                    ("[foundry]\nendpoint = \"${FOUNDRY_API_KEY}\"", "cannot be referenced")
                })
                {
                    using var rejected = await http.PostAsync("/v1/orgs/rejected/deploy", new StringContent(
                        JsonSerializer.Serialize(new { aorgSource = spec, bindingsToml }), Encoding.UTF8, "application/json"));
                    Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
                    Assert.Contains(message, await rejected.Content.ReadAsStringAsync());
                }
                (await http.PostAsync("/v1/orgs/persist-one/ingress/Echo/Ping", new StringContent(
                    JsonSerializer.Serialize(new { correlationId = "K1", sender = "Client", envelopeId = "e1", payload = new { id = "K1" } }),
                    Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
                await s1.App.StopAsync();
            }

            // Boot brand-new server pointing at the same --registry-dir and json_file state -> org & state survive!
            var p2 = GetFreePort();
            await using (var s2 = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "api", RegistryDir = regDir, BindingsPath = bindingsPath, BindHost = "127.0.0.1", Port = p2
            }))
            {
                await s2.App.StartAsync();
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{p2}") };
                var list = JsonDocument.Parse(await http.GetStringAsync("/v1/orgs")).RootElement;
                Assert.Single(list.GetProperty("orgs").EnumerateArray());
                var st = JsonDocument.Parse(await http.GetStringAsync("/v1/orgs/persist-one/state/Echo/K1")).RootElement;
                Assert.Equal(1, st.GetProperty("fields").GetProperty("hits").GetInt32());
                await s2.App.StopAsync();
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ControlPlane_SecurityAndHardening_Regressions()
    {
        // 1. Strict admin-port path-segment matching (no bypass via /v1/orgs/ingress/deploy or /state/Actor/decide)
        Assert.True(ServerSecurityPolicy.IsAdminOrInternalPath("/v1/orgs/ingress/deploy"));
        Assert.True(ServerSecurityPolicy.IsAdminOrInternalPath("/v1/orgs/org1/state/Actor/decide"));
        Assert.True(ServerSecurityPolicy.IsAdminOrInternalPath("/v1/orgs/org1/memories/KB/curate"));
        Assert.False(ServerSecurityPolicy.IsAdminOrInternalPath("/v1/orgs/org1/ingress/Actor/Msg"));
        Assert.False(ServerSecurityPolicy.IsAdminOrInternalPath("/v1/orgs/org1/role-tasks/req-1/respond"));
        Assert.False(ServerSecurityPolicy.IsAdminOrInternalPath("/v1/orgs/org1/role-tasks/callback"));

        // 2. Strict OrgId validation
        Assert.True(OrgIdValidator.IsValid("org-alpha_01"));
        Assert.False(OrgIdValidator.IsValid(".."));
        Assert.False(OrgIdValidator.IsValid("org:colon"));
        Assert.False(OrgIdValidator.IsValid("org/slash"));
        Assert.False(OrgIdValidator.IsValid("<script>"));

        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-sec4b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 3. WASM path traversal blocked when restrictToBaseDir=true + mtime cache reloads updated .wasm binary!
            var wasmFile = Path.Combine(tmpDir, "calc.wasm");
            await File.WriteAllBytesAsync(wasmFile, ValidDiscountWasm);
            var parsedSpec = AorgParser.Parse(WasmOrderSpec);

            using (var restricted = new WasmExternDispatcher(
                new Dictionary<string, ExternBindingEntry> { ["calc_discount"] = new("wasm", ModulePath: "../outside.wasm", FuelLimit: 10000) },
                parsedSpec.ExternFunctions, tmpDir, restrictToBaseDir: true))
            {
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    restricted.InvokeAsync("calc_discount", new OrgCallContext("C1", "CheckoutActor"), new Dictionary<string, object?> { ["amount_usd"] = 100 }));
            }

            using (var reloadable = new WasmExternDispatcher(
                new Dictionary<string, ExternBindingEntry> { ["calc_discount"] = new("wasm", ModulePath: "calc.wasm", FuelLimit: 10000) },
                parsedSpec.ExternFunctions, tmpDir, restrictToBaseDir: true))
            {
                var r1 = await reloadable.InvokeAsync("calc_discount", new OrgCallContext("C1", "CheckoutActor"), new Dictionary<string, object?> { ["amount_usd"] = 200 });
                Assert.Equal(20, r1);

                await Task.Delay(20);
                await File.WriteAllBytesAsync(wasmFile, BuggyDiscountWasm);
                File.SetLastWriteTimeUtc(wasmFile, DateTime.UtcNow.AddSeconds(5));
                var r2 = await reloadable.InvokeAsync("calc_discount", new OrgCallContext("C2", "CheckoutActor"), new Dictionary<string, object?> { ["amount_usd"] = 200 });
                Assert.Equal(9999, r2);
            }

            // 4. API mode strict proof policy cannot be downgraded by caller + bad orgId returns 400 + XSS-safe /ui HTML
            const string adminKey = "strict-admin-999";
            var bindingsPath = Path.Combine(tmpDir, "srv.toml");
            await File.WriteAllTextAsync(bindingsPath, $"""
                [server]
                admin_api_key = "{adminKey}"
                """);

            var pubPort = GetFreePort();
            var admPort = GetFreePort();
            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "api", BindingsPath = bindingsPath, ProofPolicyOverride = ProofPolicy.StrictFormal,
                BindHost = "127.0.0.1", Port = pubPort, AdminPort = admPort, EnableUi = true
            });
            await srv.App.StartAsync();

            using var adm = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{admPort}") };
            adm.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);

            // Attempt to downgrade --proof-policy strict via request JSON body -> MUST fail with 422!
            var downgradeResp = await adm.PostAsync("/v1/orgs/strict-org/deploy", new StringContent(
                JsonSerializer.Serialize(new { aorgSource = WasmOrderSpec, proofPolicy = "unsafe" }),
                Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, downgradeResp.StatusCode);

            // Invalid orgId with colon -> MUST fail with 400!
            var badIdResp = await adm.PostAsync("/v1/orgs/bad:id/deploy", new StringContent(
                JsonSerializer.Serialize(new { aorgSource = WasmOrderSpec }), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, badIdResp.StatusCode);

            // /ui HTML uses safe DOM creation (no innerHTML interpolation!)
            var uiHtml = await adm.GetStringAsync("/ui");
            Assert.DoesNotContain("innerHTML", uiHtml);

            // /v1/orgs/{id}/memories/{store}/curate and /approvals/callback routes exist and enforce auth/validation
            var curateMissing = await adm.PostAsync("/v1/orgs/missing-org/memories/KB/curate", new StringContent(
                """{"action":"promote","index":0}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.NotFound, curateMissing.StatusCode);

            await srv.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ControlPlaneApiMode_ModelProviderErrorDuringAgentTurn_RecordsFlightAndKeepsTenantHealthy()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-cp-model-err-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Stub Bedrock Converse endpoint that fails once with ModelErrorException, then succeeds.
            var stubPort = GetFreePort();
            var stubBuilder = WebApplication.CreateBuilder();
            stubBuilder.WebHost.UseUrls($"http://127.0.0.1:{stubPort}");
            var stubApp = stubBuilder.Build();
            var callCount = 0;
            stubApp.MapPost("/model/{modelId}/converse", (HttpContext ctx) =>
            {
                var n = Interlocked.Increment(ref callCount);
                if (n == 1)
                {
                    ctx.Response.Headers["x-amzn-errortype"] = "ModelErrorException";
                    return Results.Json(new { message = "Model produced invalid sequence as part of ToolUse" }, statusCode: 424);
                }
                return Results.Json(new
                {
                    output = new
                    {
                        message = new
                        {
                            role = "assistant",
                            content = new object[] { new { text = "acknowledged" } }
                        }
                    },
                    stopReason = "end_turn",
                    usage = new { inputTokens = 10, outputTokens = 4, totalTokens = 14 }
                });
            });
            await stubApp.StartAsync();

            const string specSrc = """
                org BedrockApiOrg version "1.0.0"
                  msg IssueIn(issue_id: Id, body: Str)
                  msg TaskAssigned(issue_id: Id, body: Str)
                  role Maintainer sla 1h timeout expire

                  actor TriageActor[issue_id: Id] {
                    state { triaged: Bool = false }
                    on ev: IssueIn from External {
                      require !triaged
                      triaged = true
                      emit TaskAssigned(issue_id, ev.body) -> FixerAgent
                    }
                  }

                  agent FixerAgent {
                    model "builder-llm" turns 2
                    receives TaskAssigned
                    escalates Maintainer
                    "fix the issue"
                  }
                """;

            var bindingsToml = $"""
                [bedrock]
                region = "us-east-1"
                endpoint_url = "http://127.0.0.1:{stubPort}"

                [models.tiers.builder-llm]
                provider = "bedrock"
                protocol = "converse"
                deployment = "amazon.nova-lite-v1:0"
                """;

            var prevAccess = Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID");
            var prevSecret = Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY");
            Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", "test-access-key");
            Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", "test-secret-key");
            try
            {
                var pubPort = GetFreePort();
                await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
                {
                    Mode = "api",
                    ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
                    BindHost = "127.0.0.1",
                    Port = pubPort,
                    RegistryDir = Path.Combine(tmpDir, "registry")
                });
                await srv.App.StartAsync();

                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{pubPort}") };
                var deployResp = await http.PostAsync("/v1/orgs/factory/deploy", new StringContent(
                    JsonSerializer.Serialize(new { aorgSource = specSrc, bindingsToml }),
                    Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.OK, deployResp.StatusCode);

                // First ingress triggers Bedrock ModelErrorException -> must NOT return empty 500.
                var firstResp = await http.PostAsync("/v1/orgs/factory/ingress/TriageActor/IssueIn", new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        correlationId = "CORR-ERR-1",
                        sender = "External",
                        envelopeId = "env-err-1",
                        payload = new { issue_id = "iss-1", body = "broken tool sequence" }
                    }), Encoding.UTF8, "application/json"));
                var firstBody = await firstResp.Content.ReadAsStringAsync();
                Assert.True(firstResp.StatusCode == HttpStatusCode.OK, $"Status={firstResp.StatusCode}, Body={firstBody}");

                var flightsJson = await http.GetStringAsync("/v1/orgs/factory/flights");
                Assert.Contains("AGENT_ERROR", flightsJson);
                Assert.True(flightsJson.Contains("Model produced invalid sequence as part of ToolUse"), flightsJson);
                Assert.Contains("AGENT_ERROR_ESCALATE", flightsJson);
                Assert.Contains("CORR-ERR-1", flightsJson);

                // Second ingress confirms the tenant stays healthy.
                var secondResp = await http.PostAsync("/v1/orgs/factory/ingress/TriageActor/IssueIn", new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        correlationId = "CORR-OK-2",
                        sender = "External",
                        envelopeId = "env-ok-2",
                        payload = new { issue_id = "iss-2", body = "healthy follow-up" }
                    }), Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.OK, secondResp.StatusCode);

                await srv.App.StopAsync();
            }
            finally
            {
                Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", prevAccess);
                Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", prevSecret);
                await stubApp.StopAsync();
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }
}
