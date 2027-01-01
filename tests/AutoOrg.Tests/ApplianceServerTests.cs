using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Server;
using AutoOrg.Verify;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AutoOrg.Tests;

public sealed class ApplianceServerTests
{
    private static string ComputeHmac(string body, string secret)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body));
        return "sha256=" + Convert.ToHexString(mac).ToLowerInvariant();
    }

    /// <summary>Adds the canonical timestamped ingress signature, resolving signed fields from the JSON body like the server does.</summary>
    internal static void SignIngress(HttpRequestMessage req, string body, string secret)
    {
        string? Field(string name)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                return doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            }
            catch (JsonException) { return null; }
        }
        var path = req.RequestUri!.IsAbsoluteUri ? req.RequestUri.AbsolutePath : req.RequestUri.OriginalString;
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        req.Headers.Add("X-AutoOrg-Timestamp", ts);
        req.Headers.Add("X-AutoOrg-Signature", SignedRoleTaskVerifier.ComputeIngressSignature(
            secret, req.Method.Method, path, Field("sender") ?? "External", Field("correlationId"), Field("envelopeId"), ts, Encoding.UTF8.GetBytes(body)));
    }

    private const string ApplianceSpecV1 = """
        org ApplianceShop version "1.0.0"
          msg PlaceOrder(order_id: Id, amount_usd: Int)
          msg OrderSettled(order_id: Id, net_usd: Int)
          task ApproveOrder(order_id: Id) {
            prompt "Approve order over $500"
            response { approved: Bool }
            authorizes when approved
          }

          role FinanceLead sla 4h timeout expire

          irreversible tool PayoutApi {
            pay(order_id: Id, net_usd: Int) -> Str
          }

          extern calc_discount(amount_usd: Int) -> Int
            ensures result >= 0 && result <= amount_usd

          memory OrderLog: log Public

          group OpsMem {
            OrderLog: read | append
          }

          actor CheckoutActor[order_id: Id] {
            memory OpsMem
            state {
              settled: Bool = false
              net_usd: Int = 0
              awaiting_approval: Bool = false
              approvals: Set<Role> = {}
            }

            on o: PlaceOrder from Gateway {
              require !settled
              // No discount can satisfy `ensures` for a negative amount.
              require o.amount_usd >= 0
              let disc = extern calc_discount(o.amount_usd)
              let net = o.amount_usd - disc
              net_usd = net
              if net > 500 {
                awaiting_approval = true
                assign ApproveOrder(o.order_id) -> {FinanceLead} on_hash o.order_id
              } else {
                settled = true
                call PayoutApi.pay(o.order_id, net)
                append OrderLog(o.order_id)
                emit OrderSettled(o.order_id, net) -> External
              }
            }

            on a: ApproveOrder from FinanceLead {
              require awaiting_approval
              require !settled
              require a.approved
              approvals += a.role
              if {FinanceLead} subset_of approvals {
                awaiting_approval = false
                settled = true
                call PayoutApi.pay(a.order_id, net_usd)
                append OrderLog(a.order_id)
                emit OrderSettled(a.order_id, net_usd) -> External
              }
            }
          }

          verify CheckoutProof {
            bounds { Id: {"O1"} amount_usd: {100, 800} calc_discount: {0, 10, 80} max_mailboxes: 4 max_agent_steps: 0 }
            input Gateway: PlaceOrder -> CheckoutActor
            invariant NeverNegativeNet:
              forall c in CheckoutActor: c.net_usd >= 0
          }
        """;

    [Fact]
    public async Task ApplianceServer_EndToEnd_HttpTool_HttpExternEnsuresRollback_SignedApprovals_Ui_And_HotSwap()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-srv-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 1. Real downstream HTTP mock microservice (PayoutApi HTTP tool + calc_discount HTTP extern + webhook egress)
            var extPort = GetFreePort();
            var payoutCalls = new ConcurrentBag<(string IdempotencyKey, string OrderId, int NetUsd)>();
            var egressCalls = new ConcurrentBag<string>();

            var extBuilder = WebApplication.CreateBuilder();
            extBuilder.WebHost.UseUrls($"http://127.0.0.1:{extPort}");
            await using var extApp = extBuilder.Build();

            extApp.MapPost("/tools/payout/pay", async (HttpContext ctx) =>
            {
                var idem = ctx.Request.Headers["Idempotency-Key"].FirstOrDefault() ?? "";
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var args = doc.RootElement.GetProperty("args");
                var oid = args.GetProperty("order_id").GetString()!;
                var net = args.GetProperty("net_usd").GetInt32();
                payoutCalls.Add((idem, oid, net));
                return Results.Json(new { result = $"paid:{oid}:{net}" });
            });

            extApp.MapPost("/externs/calc_discount", async (HttpContext ctx) =>
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var amount = doc.RootElement.GetProperty("args").GetProperty("amount_usd").GetInt32();
                // Amount == 777 triggers an intentional buggy extern returning 9999 (> amount_usd) to test `ensures` rollback!
                int disc = amount == 777 ? 9999 : amount / 10;
                return Results.Json(new { result = disc });
            });

            extApp.MapPost("/egress", async (HttpContext ctx) =>
            {
                using var reader = new StreamReader(ctx.Request.Body);
                egressCalls.Add(await reader.ReadToEndAsync());
                return Results.Ok();
            });

            await extApp.StartAsync();

            // 2. Write .aorg spec + declarative TOML bindings (zero C# glue!)
            var specPath = Path.Combine(tmpDir, "shop.aorg");
            await File.WriteAllTextAsync(specPath, ApplianceSpecV1);

            const string ingressSecret = "ing-secret-123";
            const string approvalSecret = "appr-secret-456";
            var bindingsPath = Path.Combine(tmpDir, "aorg.toml");
            await File.WriteAllTextAsync(bindingsPath, $"""
                [actors]
                backend = "json_dir"
                path = "actors"

                [memories.OrderLog]
                backend = "jsonl_hash_log"
                path = "order-log.jsonl"

                [tools.PayoutApi]
                backend = "http"
                url = "http://127.0.0.1:{extPort}/tools/payout"

                [externs.calc_discount]
                backend = "http"
                url = "http://127.0.0.1:{extPort}/externs/calc_discount"

                [server]
                ingress_hmac_secret = "{ingressSecret}"
                egress_webhook_url = "http://127.0.0.1:{extPort}/egress"
                role_task_mode = "interactive"
                role_task_hmac_secret = "{approvalSecret}"
                role_principal.FinanceLead = "*@finance.corp"
                """);

            // 3. Boot aorg-server in Appliance Mode with --ui enabled!
            var serverPort = GetFreePort();
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "appliance",
                SpecPath = specPath,
                BindingsPath = bindingsPath,
                BindHost = "127.0.0.1",
                Port = serverPort,
                EnableUi = true,
                Watch = false
            });
            await server.App.StartAsync();

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{serverPort}") };

            // 4. Verify /healthz, embedded Visualizer /ui, and /api/bootstrap
            var health = JsonDocument.Parse(await http.GetStringAsync("/healthz")).RootElement;
            Assert.True(health.GetProperty("ok").GetBoolean());
            Assert.Equal("ApplianceShop", health.GetProperty("org").GetString());
            var lawV1 = health.GetProperty("lawSha256").GetString()!;

            var uiHtml = await http.GetStringAsync("/ui");
            Assert.Contains("<html", uiHtml, StringComparison.OrdinalIgnoreCase);
            var bootJson = JsonDocument.Parse(await http.GetStringAsync("/api/bootstrap")).RootElement;
            Assert.Equal(lawV1, bootJson.GetProperty("bundle").GetProperty("lawSha256").GetString());

            // 5. Verify unsigned ingress request is rejected with 401
            var lowBody = JsonSerializer.Serialize(new
            {
                correlationId = "ORD-LOW-1",
                sender = "Gateway",
                envelopeId = "env-low-1",
                payload = new { order_id = "ORD-LOW-1", amount_usd = 200 }
            });
            var unauthResp = await http.PostAsync("/v1/ingress/CheckoutActor/PlaceOrder", new StringContent(lowBody, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

            // 6. Send HMAC-signed low-value order -> HTTP extern returns 20 discount -> net=180 -> HTTP PayoutApi called with Idempotency-Key!
            using (var req = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/CheckoutActor/PlaceOrder"))
            {
                SignIngress(req, lowBody, ingressSecret);
                req.Content = new StringContent(lowBody, Encoding.UTF8, "application/json");
                var resp = await http.SendAsync(req);
                resp.EnsureSuccessStatusCode();
                var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
                Assert.True(json.GetProperty("ok").GetBoolean());
                Assert.Single(json.GetProperty("externalOutputs").EnumerateArray());
            }

            var paidLow = Assert.Single(payoutCalls);
            Assert.Equal("ORD-LOW-1", paidLow.OrderId);
            Assert.Equal(180, paidLow.NetUsd);
            Assert.False(string.IsNullOrWhiteSpace(paidLow.IdempotencyKey));

            // Check persisted state & hash-chained memory via REST API
            var lowState = JsonDocument.Parse(await http.GetStringAsync("/v1/state/CheckoutActor/ORD-LOW-1")).RootElement;
            Assert.True(lowState.GetProperty("fields").GetProperty("settled").GetBoolean());
            Assert.Equal(180, lowState.GetProperty("fields").GetProperty("net_usd").GetInt32());

            var memResp = JsonDocument.Parse(await http.GetStringAsync("/v1/memories/OrderLog")).RootElement;
            Assert.False(memResp.TryGetProperty("conditionalCuration", out _));
            using var unsupported = await http.PostAsync("/v1/memories/OrderLog/curate", new StringContent(
                """{"index":0,"expectedProposal":{"proposedBy":"A","entry":"note"}}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Conflict, unsupported.StatusCode);
            Assert.Contains(memResp.GetProperty("canonical").EnumerateArray().Select(e => e.GetString() ?? ""), e => e.Contains("ORD-LOW-1"));

            // Wait briefly for async webhook egress delivery
            for (int i = 0; i < 20 && egressCalls.IsEmpty; i++) await Task.Delay(50);
            Assert.NotEmpty(egressCalls);

            // 7. Buggy HTTP extern (amount_usd = 777 -> returns 9999 > 777) MUST fail with 422 ENSURES_VIOLATION and ZERO PayoutApi call!
            var badBody = JsonSerializer.Serialize(new
            {
                correlationId = "ORD-BAD-1",
                sender = "Gateway",
                envelopeId = "env-bad-1",
                payload = new { order_id = "ORD-BAD-1", amount_usd = 777 }
            });
            using (var req = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/CheckoutActor/PlaceOrder"))
            {
                SignIngress(req, badBody, ingressSecret);
                req.Content = new StringContent(badBody, Encoding.UTF8, "application/json");
                var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
                var errText = await resp.Content.ReadAsStringAsync();
                Assert.Contains("ENSURES_VIOLATION", errText);
            }
            Assert.Single(payoutCalls); // Still ONLY ORD-LOW-1!
            // 7b. An Int beyond int32 is the client's error (400 invalid_payload), not a 500, and never reaches the kernel.
            var wideBody = JsonSerializer.Serialize(new
            {
                correlationId = "ORD-WIDE-1",
                sender = "Gateway",
                envelopeId = "env-wide-1",
                payload = new { order_id = "ORD-WIDE-1", amount_usd = 3_000_000_000L }
            });
            using (var req = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/CheckoutActor/PlaceOrder"))
            {
                SignIngress(req, wideBody, ingressSecret);
                req.Content = new StringContent(wideBody, Encoding.UTF8, "application/json");
                var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
                Assert.Contains("invalid_payload", await resp.Content.ReadAsStringAsync());
            }
            Assert.Single(payoutCalls);

            // 8. High-value order ($800 -> net=$720 > $500) parks in Interactive Approval Inbox, rejects unauthorized principal, accepts signed FinanceLead!
            var hiBody = JsonSerializer.Serialize(new
            {
                correlationId = "ORD-HI-1",
                sender = "Gateway",
                envelopeId = "env-hi-1",
                payload = new { order_id = "ORD-HI-1", amount_usd = 800 }
            });
            var hiTask = Task.Run(async () =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/CheckoutActor/PlaceOrder");
                SignIngress(req, hiBody, ingressSecret);
                req.Content = new StringContent(hiBody, Encoding.UTF8, "application/json");
                return await http.SendAsync(req);
            });

            string? reqId = null;
            for (int i = 0; i < 40 && reqId is null; i++)
            {
                var pend = JsonDocument.Parse(await http.GetStringAsync("/v1/role-tasks/pending")).RootElement.GetProperty("pending");
                if (pend.GetArrayLength() > 0)
                    reqId = pend[0].GetProperty("taskId").GetString();
                else
                    await Task.Delay(50);
            }
            Assert.NotNull(reqId);
            using var page = JsonDocument.Parse(await http.GetStringAsync("/v1/role-tasks/pending?limit=1&offset=1"));
            Assert.Equal(0, page.RootElement.GetProperty("pending").GetArrayLength());
            Assert.Equal(1, page.RootElement.GetProperty("total").GetInt32());
            foreach (var field in new[] { "reason", "principal", "principalId", "signatureHex", "responseSha256" })
            {
                using var invalid = await http.PostAsync($"/v1/role-tasks/{reqId}/respond", new StringContent(
                    JsonSerializer.Serialize(new Dictionary<string, object> { ["decision"] = "approve", [field] = 123 }), Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
                Assert.Contains(field, await invalid.Content.ReadAsStringAsync());
            }

            // Unauthorized principal must fail with 403
            var verifier = new SignedRoleTaskVerifier("ApplianceShop", approvalSecret);
            var apprBody = new Dictionary<string, object?> { ["approved"] = true };
            var apprSha = RoleTaskCodec.ComputeResponseSha256(
                new RoleTaskDecl("ApproveOrder", [], "Approve", [new RoleTaskResponseFieldDecl("approved", "Bool", false, null)], new IdentExpr("approved")),
                apprBody);
            var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
            var badSig = verifier.Sign("ORD-HI-1", "CheckoutActor", "ORD-HI-1", "FinanceLead", "ApproveOrder", "ORD-HI-1", reqId!, "intern@other.org", apprSha, exp);
            var denyResp = await http.PostAsync($"/v1/role-tasks/{reqId}/respond", new StringContent(
                JsonSerializer.Serialize(new { response = apprBody, principal = "intern@other.org", expiresAt = exp, signatureHex = badSig }),
                Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, denyResp.StatusCode);

            // Valid signed FinanceLead response unblocks & settles ORD-HI-1!
            var goodSig = verifier.Sign("ORD-HI-1", "CheckoutActor", "ORD-HI-1", "FinanceLead", "ApproveOrder", "ORD-HI-1", reqId!, "cfo@finance.corp", apprSha, exp);
            var okResp = await http.PostAsync($"/v1/role-tasks/{reqId}/respond", new StringContent(
                JsonSerializer.Serialize(new { response = apprBody, principal = "cfo@finance.corp", expiresAt = exp, signatureHex = goodSig }),
                Encoding.UTF8, "application/json"));
            okResp.EnsureSuccessStatusCode();

            var hiResult = await hiTask;
            hiResult.EnsureSuccessStatusCode();
            Assert.Equal(2, payoutCalls.Count);
            Assert.Contains(payoutCalls, c => c.OrderId == "ORD-HI-1" && c.NetUsd == 720);

            // 9. Hot-swap law reload: update threshold in .aorg from 500 -> 600 and reload live!
            await File.WriteAllTextAsync(specPath, ApplianceSpecV1.Replace("if net > 500", "if net > 600"));
            var (reloaded, detail) = await server.TryReloadSpecAsync!(CancellationToken.None);
            Assert.True(reloaded, detail);

            var healthAfter = JsonDocument.Parse(await http.GetStringAsync("/healthz")).RootElement;
            Assert.NotEqual(lawV1, healthAfter.GetProperty("lawSha256").GetString());
            // Previous state preserved across hot-swap!
            var lowAfter = JsonDocument.Parse(await http.GetStringAsync("/v1/state/CheckoutActor/ORD-LOW-1")).RootElement;
            Assert.True(lowAfter.GetProperty("fields").GetProperty("settled").GetBoolean());

            await server.App.StopAsync();
            await extApp.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ApplianceServer_RendezvousCluster_ForwardsAcrossRealHttpNodes_And_OrleansModeRunsSealedBundle()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-srv-cluster-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            const string simpleSpec = """
                org ClusterEcho version "1.0.0"
                  msg Ping(item_id: Id, value: Int)
                  irreversible tool SinkApi {
                    record(item_id: Id, value: Int) -> Str
                  }
                  actor ItemActor[item_id: Id] {
                    state { total: Int = 0 }
                    on p: Ping from Client {
                      require p.value >= 0
                      total = total + p.value
                      call SinkApi.record(p.item_id, p.value)
                    }
                  }
                  verify EchoProof {
                    bounds { Id: {"I1"} value: {10} max_mailboxes: 3 max_agent_steps: 0 }
                    input Client: Ping -> ItemActor
                    invariant NonNeg: forall i in ItemActor: i.total >= 0
                  }
                """;

            var sinkPort = GetFreePort();
            var sinkHits = new ConcurrentBag<string>();
            var sinkBuilder = WebApplication.CreateBuilder();
            sinkBuilder.WebHost.UseUrls($"http://127.0.0.1:{sinkPort}");
            await using var sinkApp = sinkBuilder.Build();
            sinkApp.MapPost("/sink/record", async (HttpContext ctx) =>
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                sinkHits.Add(doc.RootElement.GetProperty("args").GetProperty("item_id").GetString()!);
                return Results.Json(new { result = "ok" });
            });
            var mcpAuthCalls = new ConcurrentBag<(string ToolName, string Auth, string Idem)>();
            sinkApp.MapPost("/mcp", async (HttpContext ctx) =>
            {
                var auth = ctx.Request.Headers.Authorization.ToString();
                var idem = ctx.Request.Headers["Idempotency-Key"].ToString();
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var id = doc.RootElement.GetProperty("id").GetInt32();
                var method = doc.RootElement.GetProperty("method").GetString();
                if (method == "initialize")
                    return Results.Json(new { jsonrpc = "2.0", id, result = new { protocolVersion = "2024-11-05", capabilities = new { } } });
                var toolCallName = doc.RootElement.GetProperty("params").GetProperty("name").GetString()!;
                mcpAuthCalls.Add((toolCallName, auth, idem));
                return Results.Json(new { jsonrpc = "2.0", id, result = new { content = new[] { new { type = "text", text = "mcp-ok" } } } });
            });
            await sinkApp.StartAsync();

            // Verify McpToolAdapter forwards header.Authorization, Idempotency-Key, and map.* over Streamable HTTP MCP
            var mcpAdapter = new McpToolAdapter("SinkApi", new ToolBindingEntry(
                Backend: "mcp",
                Transport: "http",
                Url: $"http://127.0.0.1:{sinkPort}/mcp",
                OpMap: new Dictionary<string, string> { ["record"] = "mcp_record_item" },
                Headers: new Dictionary<string, string> { ["Authorization"] = "Bearer mcp-secret-token" }));
            var mcpRes = await mcpAdapter.InvokeAsync("record", new OrgCallContext("CORR-MCP", "ItemActor", "idem-mcp-1"), new Dictionary<string, object?> { ["item_id"] = "M1", ["value"] = 5 });
            Assert.Equal("mcp-ok", mcpRes);
            var mcpHit = Assert.Single(mcpAuthCalls);
            Assert.Equal("mcp_record_item", mcpHit.ToolName);
            Assert.Equal("Bearer mcp-secret-token", mcpHit.Auth);
            Assert.Equal("idem-mcp-1", mcpHit.Idem);
            mcpAdapter.Dispose();

            var specPath = Path.Combine(tmpDir, "echo.aorg");
            await File.WriteAllTextAsync(specPath, simpleSpec);
            var bindingsPath = Path.Combine(tmpDir, "aorg.toml");
            await File.WriteAllTextAsync(bindingsPath, $"""
                [tools.SinkApi]
                backend = "http"
                url = "http://127.0.0.1:{sinkPort}/sink"
                """);

            // 1. Two-node Rendezvous cluster over real HTTP (/internal/deliver)
            var p1 = GetFreePort();
            var p2 = GetFreePort();
            var ring = new[]
            {
                new ClusterPeer("node-1", $"http://127.0.0.1:{p1}"),
                new ClusterPeer("node-2", $"http://127.0.0.1:{p2}"),
            };

            await using var node1 = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = bindingsPath, ClusterMode = "rendezvous",
                BindHost = "127.0.0.1", Port = p1, PodIp = "node-1", PodName = "node-1", StaticPeers = ring
            });
            await using var node2 = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = bindingsPath, ClusterMode = "rendezvous",
                BindHost = "127.0.0.1", Port = p2, PodIp = "node-2", PodName = "node-2", StaticPeers = ring
            });
            await node1.App.StartAsync();
            await node2.App.StartAsync();

            // Pick a key guaranteed to be owned by node-2, send it to node-1 -> must forward to node-2!
            string keyForNode2 = Enumerable.Range(1, 50)
                .Select(i => $"item-{i}")
                .First(k => OrgClusterRouter.PickOwner("ItemActor", k, ring).PeerId == "node-2");

            using var http = new HttpClient();
            var ringJson = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{p1}/ring")).RootElement;
            Assert.Equal(2, ringJson.GetProperty("peers").GetArrayLength());

            var body = JsonSerializer.Serialize(new
            {
                correlationId = keyForNode2,
                sender = "Client",
                envelopeId = $"env-{keyForNode2}",
                payload = new { item_id = keyForNode2, value = 42 }
            });
            var resp = await http.PostAsync($"http://127.0.0.1:{p1}/v1/ingress/ItemActor/Ping", new StringContent(body, Encoding.UTF8, "application/json"));
            resp.EnsureSuccessStatusCode();

            // State must live on node-2 (owner), NOT node-1!
            var n2State = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{p2}/v1/state/ItemActor/{keyForNode2}")).RootElement;
            Assert.Equal(42, n2State.GetProperty("fields").GetProperty("total").GetInt32());
            var n1StateResp = await http.GetAsync($"http://127.0.0.1:{p1}/v1/state/ItemActor/{keyForNode2}");
            Assert.Equal(HttpStatusCode.NotFound, n1StateResp.StatusCode);

            await node1.App.StopAsync();
            await node2.App.StopAsync();

            // 2. Sealed StrictFormal --bundle + Orleans Appliance Mode (--cluster orleans --orleans-localhost)
            var parsed = AorgParser.Parse(simpleSpec);
            var devBundle = OrgBundle.Build(parsed, simpleSpec, new ProofAttestation("dev_bfs", true, 5, 5, ["NonNeg"], "test"));
            var devBundlePath = Path.Combine(tmpDir, "dev.orgir.json");
            await File.WriteAllTextAsync(devBundlePath, devBundle.ToManifestJson());

            // StrictFormal MUST reject an unsigned bundle when on-load re-verification is disabled and no key is trusted!
            await Assert.ThrowsAsync<OrgBundleIntegrityException>(async () =>
                await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
                {
                    BundlePath = devBundlePath, BindingsPath = bindingsPath, BindHost = "127.0.0.1", Port = GetFreePort(),
                    ProofReverify = false, ProofTrustedKeyPaths = []
                }));

            // A forged unsigned "strict_formal" tier claim is not trusted either.
            var forgedBundlePath = Path.Combine(tmpDir, "forged.orgir.json");
            await File.WriteAllTextAsync(forgedBundlePath, OrgBundle.Build(parsed, simpleSpec,
                new ProofAttestation("strict_formal", true, 5, 5, ["NonNeg"], "TLC")).ToManifestJson());
            await Assert.ThrowsAsync<OrgBundleIntegrityException>(async () =>
                await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
                {
                    BundlePath = forgedBundlePath, BindingsPath = bindingsPath, BindHost = "127.0.0.1", Port = GetFreePort(),
                    ProofReverify = false, ProofTrustedKeyPaths = []
                }));

            using var signingKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var trustedKeyPath = Path.Combine(tmpDir, "proof.pub.pem");
            await File.WriteAllTextAsync(trustedKeyPath, signingKey.ExportSubjectPublicKeyInfoPem());
            var strictBundle = ProofCertifier.Seal(parsed, simpleSpec, ProofCertifier.Certify(parsed).Certificate!, signingKey);
            Assert.Equal(ProofTiers.StrictFormal, strictBundle.Attestation!.Tier);
            var strictBundlePath = Path.Combine(tmpDir, "strict.orgir.json");
            await File.WriteAllTextAsync(strictBundlePath, strictBundle.ToManifestJson());

            var orlPort = GetFreePort();
            var siloPort = GetFreePort();
            var gwPort = GetFreePort();
            await using var orlServer = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                BundlePath = strictBundlePath, BindingsPath = bindingsPath, ClusterMode = "orleans",
                ProofReverify = false, ProofTrustedKeyPaths = [trustedKeyPath],
                OrleansUseLocalhost = true, OrleansSiloPort = siloPort, OrleansGatewayPort = gwPort,
                BindHost = "127.0.0.1", Port = orlPort, PodIp = "127.0.0.1", PodName = "orl-1"
            });
            await orlServer.App.StartAsync();

            var orlHealth = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{orlPort}/healthz")).RootElement;
            Assert.Equal("orleans", orlHealth.GetProperty("cluster").GetString());

            var orlBody = JsonSerializer.Serialize(new
            {
                correlationId = "ORL-99",
                sender = "Client",
                envelopeId = "env-orl-99",
                payload = new { item_id = "ORL-99", value = 99 }
            });
            var orlResp = await http.PostAsync($"http://127.0.0.1:{orlPort}/v1/ingress/ItemActor/Ping", new StringContent(orlBody, Encoding.UTF8, "application/json"));
            orlResp.EnsureSuccessStatusCode();

            var orlState = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{orlPort}/v1/state/ItemActor/ORL-99")).RootElement;
            Assert.Equal(99, orlState.GetProperty("fields").GetProperty("total").GetInt32());
            Assert.Contains("ORL-99", sinkHits);

            await orlServer.App.StopAsync();
            await sinkApp.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ApplianceServer_SecurityAndReliabilityRegressions_AllNineFixesVerified()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-srv-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 1. ServerOptions port validation + env vars
            Assert.Throws<ArgumentOutOfRangeException>(() => AutoOrgServerOptions.ParseArgs(["--port", "0"]));
            Assert.Throws<ArgumentOutOfRangeException>(() => AutoOrgServerOptions.ParseArgs(["--port", "70000"]));
            var parsedOpts = AutoOrgServerOptions.ParseArgs(["--cluster-secret", "sec-1", "--mock-tools", "--proof-policy", "dev"]);
            Assert.Equal("sec-1", parsedOpts.ClusterSecret);
            Assert.True(parsedOpts.MockTools);
            Assert.Equal(ProofPolicy.DevBfs, parsedOpts.ProofPolicyOverride);

            var specPath = Path.Combine(tmpDir, "shop.aorg");
            await File.WriteAllTextAsync(specPath, ApplianceSpecV1);

            // 2. Webhook approval mode without approval_hmac_secret MUST fail fast (no hardcoded dev secret!)
            var badWebhookToml = Path.Combine(tmpDir, "bad-webhook.toml");
            await File.WriteAllTextAsync(badWebhookToml, """
                [server]
                role_task_mode = "webhook"
                role_task_webhook_url = "http://127.0.0.1:9999/notify"
                """);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
                {
                    SpecPath = specPath, BindingsPath = badWebhookToml, MockTools = true, Port = GetFreePort()
                }));

            // 3. Real webhook server + Webhook approval mode end-to-end + /internal/deliver disabled on --cluster none + UI auth + 400 validation + hot-swap UI source
            var whPort = GetFreePort();
            var whNotifications = new ConcurrentBag<string>();
            var whEgress = new ConcurrentBag<(string Body, string Sig)>();
            var whBuilder = WebApplication.CreateBuilder();
            whBuilder.WebHost.UseUrls($"http://127.0.0.1:{whPort}");
            await using var whApp = whBuilder.Build();
            whApp.MapPost("/approve-notify", async (HttpContext ctx) =>
            {
                using var r = new StreamReader(ctx.Request.Body);
                whNotifications.Add(await r.ReadToEndAsync());
                return Results.Ok();
            });
            whApp.MapPost("/egress", async (HttpContext ctx) =>
            {
                var sig = ctx.Request.Headers["X-AutoOrg-Signature"].FirstOrDefault() ?? "";
                using var r = new StreamReader(ctx.Request.Body);
                whEgress.Add((await r.ReadToEndAsync(), sig));
                return Results.Ok();
            });
            await whApp.StartAsync();

            const string ingSecret = "ing-sec-999";
            const string whAdminKey = "wh-admin-key-999";
            const string apprSecret = "appr-sec-999";
            const string egSecret = "eg-sec-999";
            var whToml = Path.Combine(tmpDir, "wh.toml");
            await File.WriteAllTextAsync(whToml, $"""
                [server]
                ingress_hmac_secret = "{ingSecret}"
                admin_api_key = "{whAdminKey}"
                egress_webhook_url = "http://127.0.0.1:{whPort}/egress"
                egress_hmac_secret = "{egSecret}"
                role_task_mode = "webhook"
                role_task_webhook_url = "http://127.0.0.1:{whPort}/approve-notify"
                role_task_hmac_secret = "{apprSecret}"
                role_principal.FinanceLead = "*@finance.corp"
                """);

            var srvPort = GetFreePort();
            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = whToml, MockTools = true, EnableUi = true,
                BindHost = "127.0.0.1", Port = srvPort
            });
            await srv.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{srvPort}") };
            http.DefaultRequestHeaders.Add("X-AutoOrg-Api-Key", whAdminKey);
            using var anonHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{srvPort}") };

            // 3a. /internal/deliver MUST NOT be mapped when --cluster none (404)
            var intResp = await http.PostAsync("/internal/deliver", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.NotFound, intResp.StatusCode);

            // 3b. --ui write endpoints and curation MUST require the admin credential (no auth bypass!)
            var uiDispatchUnauth = await anonHttp.PostAsync("/api/dispatch", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, uiDispatchUnauth.StatusCode);
            var uiCurateUnauth = await anonHttp.PostAsync("/api/memory/OrderLog/curate", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, uiCurateUnauth.StatusCode);
            var v1CurateUnauth = await anonHttp.PostAsync("/v1/memories/OrderLog/curate", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, v1CurateUnauth.StatusCode);

            // 3c. The ingress HMAC does not authorize curation; the admin key does, and an unknown store returns 404 (not 500!)
            var curateBody = "{}";
            using (var req = new HttpRequestMessage(HttpMethod.Post, "/v1/memories/DoesNotExist/curate"))
            {
                req.Headers.Add("X-AutoOrg-Signature", ComputeHmac(curateBody, ingSecret));
                req.Content = new StringContent(curateBody, Encoding.UTF8, "application/json");
                Assert.Equal(HttpStatusCode.Unauthorized, (await anonHttp.SendAsync(req)).StatusCode);
            }
            var unknownCurate = await http.PostAsync("/v1/memories/DoesNotExist/curate", new StringContent(curateBody, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.NotFound, unknownCurate.StatusCode);

            // 3d. Malformed JSON on signed ingress MUST return 400 Bad Request (not 500!)
            var badJson = "{not-valid-json";
            using (var req = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/CheckoutActor/PlaceOrder"))
            {
                SignIngress(req, badJson, ingSecret);
                req.Content = new StringContent(badJson, Encoding.UTF8, "application/json");
                var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            }

            // 3e. Webhook approval end-to-end: send $800 order -> notifies webhook -> lists in /v1/role-tasks/pending -> resolves via /v1/role-tasks/callback!
            var hiBody = JsonSerializer.Serialize(new
            {
                correlationId = "WH-ORD-1",
                sender = "Gateway",
                envelopeId = "env-wh-1",
                payload = new { order_id = "WH-ORD-1", amount_usd = 800 }
            });
            var hiTask = Task.Run(async () =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/CheckoutActor/PlaceOrder");
                SignIngress(req, hiBody, ingSecret);
                req.Content = new StringContent(hiBody, Encoding.UTF8, "application/json");
                return await http.SendAsync(req);
            });

            bool seenPending = false;
            for (int i = 0; i < 40 && !seenPending; i++)
            {
                var pDoc = JsonDocument.Parse(await http.GetStringAsync("/v1/role-tasks/pending")).RootElement;
                if (pDoc.GetProperty("pending").GetArrayLength() > 0) seenPending = true;
                else await Task.Delay(50);
            }
            Assert.True(seenPending);
            Assert.NotEmpty(whNotifications);

            var whPending = JsonDocument.Parse(await http.GetStringAsync("/v1/role-tasks/pending")).RootElement.GetProperty("pending")[0];
            var whTaskId = whPending.GetProperty("taskId").GetString()!;
            var verifier = new SignedRoleTaskVerifier("ApplianceShop", apprSecret);
            var whBody = new Dictionary<string, object?> { ["approved"] = true };
            var whSha = RoleTaskCodec.ComputeResponseSha256(
                new RoleTaskDecl("ApproveOrder", [], "Approve", [new RoleTaskResponseFieldDecl("approved", "Bool", false, null)], new IdentExpr("approved")),
                whBody);
            var whExp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
            var badCbResp = await http.PostAsync("/v1/role-tasks/callback", new StringContent(
                JsonSerializer.Serialize(new { taskId = whTaskId, correlationId = "WH-ORD-1", response = whBody, principal = "cfo@finance.corp", expiresAt = whExp, signatureHex = "deadbeef" }),
                Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, badCbResp.StatusCode);

            var validSig = verifier.Sign("WH-ORD-1", "CheckoutActor", "WH-ORD-1", "FinanceLead", "ApproveOrder", "WH-ORD-1", whTaskId, "cfo@finance.corp", whSha, whExp);
            var cbResp = await http.PostAsync("/v1/role-tasks/callback", new StringContent(
                JsonSerializer.Serialize(new { taskId = whTaskId, correlationId = "WH-ORD-1", response = whBody, principal = "cfo@finance.corp", expiresAt = whExp, signatureHex = validSig }),
                Encoding.UTF8, "application/json"));
            cbResp.EnsureSuccessStatusCode();

            var hiResp = await hiTask;
            hiResp.EnsureSuccessStatusCode();

            // 3f. Hot-swap MUST refresh aorgSource in /api/bootstrap!
            await File.WriteAllTextAsync(specPath, ApplianceSpecV1.Replace("if net > 500", "if net > 650"));
            var (reloaded, _) = await srv.TryReloadSpecAsync!(CancellationToken.None);
            Assert.True(reloaded);
            var bootAfter = JsonDocument.Parse(await http.GetStringAsync("/api/bootstrap")).RootElement;
            Assert.Contains("if net > 650", bootAfter.GetProperty("aorgSource").GetString());
            Assert.Equal(JsonValueKind.Null, bootAfter.GetProperty("topology").GetProperty("verification").ValueKind);

            await srv.App.StopAsync();

            // 4. Rendezvous /internal/deliver MUST require X-AutoOrg-Cluster-Secret when clusterSecret is set!
            var rPort = GetFreePort();
            await using var rSrv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, MockTools = true, ClusterMode = "rendezvous", ClusterSecret = "cluster-key-xyz",
                BindHost = "127.0.0.1", Port = rPort, PodIp = "127.0.0.1",
                StaticPeers = [new ClusterPeer("127.0.0.1", $"http://127.0.0.1:{rPort}")]
            });
            await rSrv.App.StartAsync();
            var unauthDeliver = await new HttpClient().PostAsync($"http://127.0.0.1:{rPort}/internal/deliver",
                new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, unauthDeliver.StatusCode);
            await rSrv.App.StopAsync();

            // 5. Orleans supports the mission dashboard but still rejects --watch.
            await Assert.ThrowsAsync<NotSupportedException>(async () =>
                await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
                {
                    SpecPath = specPath, ClusterMode = "orleans", OrleansUseLocalhost = true, Watch = true, Port = GetFreePort()
                }));

            var orlToml = Path.Combine(tmpDir, "orl-egress.toml");
            await File.WriteAllTextAsync(orlToml, $"""
                [server]
                egress_webhook_url = "http://127.0.0.1:{whPort}/egress"
                egress_hmac_secret = "{egSecret}"
                """);
            var orlPort = GetFreePort();
            await using (var orlSrv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = orlToml, MockTools = true, ClusterMode = "orleans",
                OrleansUseLocalhost = true, OrleansSiloPort = GetFreePort(), OrleansGatewayPort = GetFreePort(),
                BindHost = "127.0.0.1", Port = orlPort, EnableUi = true
            }))
            {
                await orlSrv.App.StartAsync();
                using var orlHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{orlPort}") };
                using var orlDiscovery = JsonDocument.Parse(await orlHttp.GetStringAsync("/mission/discovery"));
                Assert.Equal("orleans", orlDiscovery.RootElement.GetProperty("cluster").GetString());
                var capabilities = orlDiscovery.RootElement.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()).ToArray();
                Assert.Contains("roleTasks", capabilities);
                Assert.DoesNotContain("stream", capabilities);
                Assert.DoesNotContain("bootstrap", capabilities);
                Assert.DoesNotContain("flights", capabilities);
                Assert.Contains("Mission Control", await orlHttp.GetStringAsync("/ui"));
                int beforeEgress = whEgress.Count;
                var orlIng = await new HttpClient().PostAsync($"http://127.0.0.1:{orlPort}/v1/ingress/CheckoutActor/PlaceOrder",
                    new StringContent(JsonSerializer.Serialize(new
                    {
                        correlationId = "ORL-EG-1", sender = "Gateway", envelopeId = "env-orl-eg-1",
                        payload = new { order_id = "ORL-EG-1", amount_usd = 100 }
                    }), Encoding.UTF8, "application/json"));
                orlIng.EnsureSuccessStatusCode();
                Assert.True(whEgress.Count > beforeEgress);
                Assert.Contains(whEgress, e =>
                    e.Body.Contains("\"correlation_id\":\"ORL-EG-1\"", StringComparison.Ordinal)
                    && e.Body.Contains("\"envelope_id\":", StringComparison.Ordinal)
                    && e.Body.Contains("\"msg_type\":\"OrderSettled\"", StringComparison.Ordinal)
                    && e.Body.Contains("\"timestamp\":", StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(e.Sig));
                orlSrv.App.Lifetime.ApplicationStopping.Register(() =>
                    orlSrv.Engine!.DeliverOutputAsync(new ExternalOutputEvent(DateTimeOffset.UtcNow, "last-emit",
                        "ORL-DRAIN", "CheckoutActor", "OrderSettled", new Dictionary<string, object?>()), default)
                        .GetAwaiter().GetResult());
            }
            Assert.Contains(whEgress, e => e.Body.Contains("\"correlation_id\":\"ORL-DRAIN\"", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(e.Sig));

            // 6. Bound misconfigured extern (missing url) MUST throw even when --mock-tools is enabled!
            var badExtToml = Path.Combine(tmpDir, "bad-ext.toml");
            await File.WriteAllTextAsync(badExtToml, """
                [ingress]
                max_attempts = 1

                [externs.calc_discount]
                backend = "http"
                """);
            var extSrvPort = GetFreePort();
            await using var extSrv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = badExtToml, MockTools = true,
                BindHost = "127.0.0.1", Port = extSrvPort
            });
            await extSrv.App.StartAsync();
            var badExtResp = await new HttpClient().PostAsync($"http://127.0.0.1:{extSrvPort}/v1/ingress/CheckoutActor/PlaceOrder",
                new StringContent(JsonSerializer.Serialize(new
                {
                    correlationId = "BAD-EXT-1", sender = "Gateway", envelopeId = "env-bad-ext-1",
                    payload = new { order_id = "BAD-EXT-1", amount_usd = 100 }
                }), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.InternalServerError, badExtResp.StatusCode);
            var badExtBody = await badExtResp.Content.ReadAsStringAsync();
            Assert.False(string.IsNullOrWhiteSpace(badExtBody));
            using (var badExtDoc = JsonDocument.Parse(badExtBody))
            {
                Assert.False(badExtDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("internal_error", badExtDoc.RootElement.GetProperty("code").GetString());
                Assert.Equal("BAD-EXT-1", badExtDoc.RootElement.GetProperty("correlationId").GetString());
                Assert.Equal("Internal server error.", badExtDoc.RootElement.GetProperty("error").GetString());
            }
            await extSrv.App.StopAsync();

            await whApp.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ApplianceIngressHardening_BodyCap_AntiSpoofing_And_StartupRecoveryEgress()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-srv-hardening-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var specPath = Path.Combine(tmpDir, "shop.aorg");
            await File.WriteAllTextAsync(specPath, ApplianceSpecV1);

            // Seed a persisted actor state + unacknowledged External emit outbox batch BEFORE booting ApplianceHostBuilder
            var actorsDir = Path.Combine(tmpDir, "actors");
            var spec = AorgParser.Parse(ApplianceSpecV1);
            var actor = spec.Actors.First(a => a.Name == "CheckoutActor");
            var state = ActorInstanceState.CreateInitial(actor);
            state.Fields["settled"] = true;
            state.Fields["net_usd"] = 90;
            var batch = ActorStateCodec.Materialize(
                spec.Name, actor, "REC-EG-1",
                new OrgEnvelope("env-rec-1", "REC-EG-1", "Gateway", "CheckoutActor", "PlaceOrder", new Dictionary<string, object?> { ["order_id"] = "REC-EG-1", ["amount_usd"] = 100 }),
                "law-hash", [], state,
                [new EmitMessageOutbox("External", "OrderDone", new Dictionary<string, object?> { ["order_id"] = "REC-EG-1", ["net_usd"] = 90 })],
                []);
            var jStore = new JsonDirActorStateStore(actorsDir);
            await jStore.CommitAsync("CheckoutActor", "REC-EG-1", state, batch);

            // Start an egress webhook receiver that fails once (500) then succeeds (200) to also test retry!
            var whPort = GetFreePort();
            var egressCalls = new ConcurrentBag<(string Body, string? Sig)>();
            int attemptCount = 0;
            var whBuilder = WebApplication.CreateBuilder();
            whBuilder.WebHost.UseUrls($"http://127.0.0.1:{whPort}");
            var whApp = whBuilder.Build();
            whApp.MapPost("/egress", async (HttpContext ctx) =>
            {
                using var r = new StreamReader(ctx.Request.Body);
                var body = await r.ReadToEndAsync();
                if (Interlocked.Increment(ref attemptCount) == 1)
                    return Results.StatusCode(500);
                egressCalls.Add((body, ctx.Request.Headers["X-AutoOrg-Signature"].FirstOrDefault()));
                return Results.Ok();
            });
            await whApp.StartAsync();

            var egSecret = "recover-egress-secret";
            var tomlPath = Path.Combine(tmpDir, "aorg.toml");
            await File.WriteAllTextAsync(tomlPath, $"""
                [actors]
                backend = "json_dir"
                path = "{actorsDir.Replace("\\", "/")}"

                [server]
                egress_webhook_url = "http://127.0.0.1:{whPort}/egress"
                egress_hmac_secret = "{egSecret}"
                """);

            var srvPort = GetFreePort();
            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = tomlPath, MockTools = true,
                BindHost = "127.0.0.1", Port = srvPort
            });
            await srv.App.StartAsync();

            // 1. Startup recovery MUST have dispatched the pending External emit to WebhookEgressDispatcher (with retry!)
            Assert.True(attemptCount >= 2, $"Expected transient 500 retry on startup recovery egress, attempts={attemptCount}");
            Assert.Contains(egressCalls, c => c.Body.Contains("\"correlation_id\":\"REC-EG-1\"", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(c.Sig));
            Assert.Empty((await jStore.LoadOneAsync("CheckoutActor", "REC-EG-1", actor))!.PendingBatches);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{srvPort}") };

            // 2. Oversized ingress body (> 1 MiB) MUST return 413 Payload Too Large!
            var hugeBody = "{\"payload\":{\"blob\":\"" + new string('x', ServerSecurityPolicy.MaxIngressBodyBytes + 64) + "\"}}";
            var resp413 = await http.PostAsync("/v1/ingress/CheckoutActor/PlaceOrder", new StringContent(hugeBody, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, resp413.StatusCode);

            // 3. Anti-spoofing: declared task response and internal Role/Actor senders MUST return 403 Forbidden!
            var spoofAppr = await http.PostAsync("/v1/ingress/CheckoutActor/ApproveOrder",
                new StringContent("""{"correlationId":"S1","sender":"Gateway","payload":{"order_id":"S1","role":"FinanceLead","principal":"x","hash":"H1","approved":true}}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, spoofAppr.StatusCode);

            var spoofRole = await http.PostAsync("/v1/ingress/CheckoutActor/PlaceOrder",
                new StringContent("""{"correlationId":"S2","sender":"FinanceLead","payload":{"order_id":"S2","amount_usd":10}}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, spoofRole.StatusCode);

            var spoofActor = await http.PostAsync("/v1/ingress/CheckoutActor/PlaceOrder",
                new StringContent("""{"correlationId":"S3","sender":"CheckoutActor","payload":{"order_id":"S3","amount_usd":10}}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, spoofActor.StatusCode);

            // 4. Header fallbacks (X-Sender, X-Correlation-Id, X-Idempotency-Key) work when omitted from JSON body!
            using (var hdrReq = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/CheckoutActor/PlaceOrder"))
            {
                hdrReq.Headers.Add("X-Sender", "Gateway");
                hdrReq.Headers.Add("X-Correlation-Id", "HDR-ORD-1");
                hdrReq.Headers.Add("X-Idempotency-Key", "env-hdr-1");
                hdrReq.Content = new StringContent("""{"payload":{"order_id":"HDR-ORD-1","amount_usd":50}}""", Encoding.UTF8, "application/json");
                var hdrResp = await http.SendAsync(hdrReq);
                hdrResp.EnsureSuccessStatusCode();
                var doc = JsonDocument.Parse(await hdrResp.Content.ReadAsStringAsync()).RootElement;
                Assert.Equal("HDR-ORD-1", doc.GetProperty("correlationId").GetString());
                Assert.Equal("env-hdr-1", doc.GetProperty("envelopeId").GetString());
            }

            await srv.App.StopAsync();
            await whApp.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    internal static string CreateTestJwt(string secret, string issuer, string audience, string username, string? role = null)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var claims = new List<Claim> { new("preferred_username", username), new("sub", username) };
        if (!string.IsNullOrWhiteSpace(role)) claims.Add(new Claim("roles", role));
        var token = new JwtSecurityToken(issuer, audience, claims, expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    [Fact]
    public async Task ApplianceServer_UiLogin_CookieOpensTheVisualizer()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-srv-login-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var specPath = Path.Combine(tmpDir, "shop.aorg");
            await File.WriteAllTextAsync(specPath, ApplianceSpecV1);
            var bindingsPath = Path.Combine(tmpDir, "aorg.toml");
            const string adminKey = "browser-admin-key";
            await File.WriteAllTextAsync(bindingsPath, $"""
                [server]
                admin_api_key = "{adminKey}"
                """);

            var port = GetFreePort();
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "appliance",
                SpecPath = specPath,
                BindingsPath = bindingsPath,
                BindHost = "127.0.0.1",
                Port = port,
                EnableUi = true
            });
            await server.App.StartAsync();

            using var handler = new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new System.Net.CookieContainer() };
            using var http = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            using (var browser = new HttpRequestMessage(HttpMethod.Get, "/"))
            {
                browser.Headers.Accept.ParseAdd("text/html");
                var home = await http.SendAsync(browser);
                Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
                Assert.Equal("/ui/login", home.Headers.Location?.OriginalString);
            }

            using (var api = new HttpRequestMessage(HttpMethod.Get, "/ui"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(api)).StatusCode);
            }

            var rejected = await http.PostAsync("/ui/login", new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = "nope" }));
            var rejectedBody = await rejected.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            Assert.Contains("not accepted", rejectedBody);
            Assert.DoesNotContain(adminKey, rejectedBody);

            var posted = await http.PostAsync("/ui/login", new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = adminKey }));
            Assert.Equal(HttpStatusCode.Redirect, posted.StatusCode);
            Assert.Equal("/ui", posted.Headers.Location?.OriginalString);
            var missionLogin = await http.GetAsync("/ui/login?mission=1");
            Assert.Equal("/mission", missionLogin.Headers.Location?.OriginalString);

            var ui = await http.GetAsync("/ui");
            Assert.Equal(HttpStatusCode.OK, ui.StatusCode);
            Assert.Contains("<html", await ui.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Mission Control", await http.GetStringAsync("/mission"));
            using var discovery = JsonDocument.Parse(await http.GetStringAsync("/mission/discovery"));
            Assert.Equal("appliance", discovery.RootElement.GetProperty("mode").GetString());
            Assert.Contains(discovery.RootElement.GetProperty("capabilities").EnumerateArray(), cap => cap.GetString() == "stream");
            Assert.Equal(server.Inbox is not null,
                discovery.RootElement.GetProperty("capabilities").EnumerateArray().Any(cap => cap.GetString() == "inbox"));
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task ApplianceServer_AdminPortIsolation_TimestampedIngress_ApiKey_And_JwtApprovals()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-srv-sec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var specPath = Path.Combine(tmpDir, "shop.aorg");
            await File.WriteAllTextAsync(specPath, ApplianceSpecV1);

            const string ingSecret = "timestamped-ingress-secret";
            const string adminKey = "super-admin-api-key-123";
            const string jwtSecret = "super-long-hs256-jwt-signing-secret-for-tests-32+bytes";
            const string jwtIssuer = "https://idp.autoorg.test";
            const string jwtAud = "api://autoorg-server";

            var bindingsPath = Path.Combine(tmpDir, "aorg.prod.toml");
            await File.WriteAllTextAsync(bindingsPath, $"""
                [server]
                ingress_hmac_secret = "{ingSecret}"
                ingress_require_timestamp = true
                ingress_max_skew_sec = 300
                admin_api_key = "{adminKey}"
                jwt_hmac_secret = "{jwtSecret}"
                jwt_issuer = "{jwtIssuer}"
                jwt_audience = "{jwtAud}"
                role_task_mode = "interactive"
                role_principal.FinanceLead = "*@finance.corp"
                """);

            var pubPort = GetFreePort();
            var adminPort = GetFreePort();
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath,
                BindingsPath = bindingsPath,
                MockTools = true,
                ClusterMode = "rendezvous",
                ClusterSecret = "internal-cluster-secret",
                BindHost = "127.0.0.1",
                Port = pubPort,
                AdminPort = adminPort,
                PodIp = "127.0.0.1",
                StaticPeers = [new ClusterPeer("127.0.0.1", $"http://127.0.0.1:{adminPort}")],
                EnableUi = true
            });
            await server.App.StartAsync();

            using var pubHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{pubPort}") };
            using var adminHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{adminPort}") };

            // 1. /healthz works on both ports; admin/internal endpoints MUST return 404 on the public port!
            Assert.Equal(HttpStatusCode.OK, (await pubHttp.GetAsync("/healthz")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await adminHttp.GetAsync("/healthz")).StatusCode);
            foreach (var adminPath in new[] { "/v1/state", "/v1/flights", "/ring", "/v1/role-tasks/pending", "/ui", "/api/bootstrap", "/openapi.json", "/docs" })
                Assert.Equal(HttpStatusCode.NotFound, (await pubHttp.GetAsync(adminPath)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await pubHttp.PostAsync("/internal/deliver", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);

            // 2. Admin port MUST require admin_api_key OR valid Bearer JWT for read/UI/OpenAPI endpoints!
            Assert.Equal(HttpStatusCode.Unauthorized, (await adminHttp.GetAsync("/v1/state")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await adminHttp.GetAsync("/ui")).StatusCode);
            foreach (var path in new[] { "/mission", "/mission/discovery", "/mission/api.js" })
            {
                Assert.Equal(HttpStatusCode.NotFound, (await pubHttp.GetAsync(path)).StatusCode);
                Assert.Equal(HttpStatusCode.Unauthorized, (await adminHttp.GetAsync(path)).StatusCode);
            }
            Assert.Equal(HttpStatusCode.Unauthorized, (await adminHttp.GetAsync("/api/bootstrap")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await adminHttp.GetAsync("/openapi.json")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await adminHttp.GetAsync("/docs")).StatusCode);

            using (var keyReq = new HttpRequestMessage(HttpMethod.Get, "/v1/state"))
            {
                keyReq.Headers.Add("X-AutoOrg-Api-Key", adminKey);
                Assert.Equal(HttpStatusCode.OK, (await adminHttp.SendAsync(keyReq)).StatusCode);
            }
            using (var bearerKeyReq = new HttpRequestMessage(HttpMethod.Get, "/ui"))
            {
                bearerKeyReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
                Assert.Equal(HttpStatusCode.OK, (await adminHttp.SendAsync(bearerKeyReq)).StatusCode);
            }

            // 3. Timestamped replay-protected ingress signatures (`ingress_require_timestamp = true`)
            var orderBody = JsonSerializer.Serialize(new
            {
                correlationId = "TS-ORD-1",
                sender = "Gateway",
                envelopeId = "env-ts-1",
                payload = new { order_id = "TS-ORD-1", amount_usd = 800 }
            });
            var orderBytes = Encoding.UTF8.GetBytes(orderBody);

            // 3a. Raw-body HMAC without X-AutoOrg-Timestamp MUST fail with 401
            using (var noTsReq = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/CheckoutActor/PlaceOrder"))
            {
                noTsReq.Headers.Add("X-AutoOrg-Signature", ComputeHmac(orderBody, ingSecret));
                noTsReq.Content = new StringContent(orderBody, Encoding.UTF8, "application/json");
                Assert.Equal(HttpStatusCode.Unauthorized, (await pubHttp.SendAsync(noTsReq)).StatusCode);
            }

            // 3b. Stale timestamp (10 min ago) MUST fail with 401 (replay protection!)
            var staleTs = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 600).ToString();
            var staleSig = SignedRoleTaskVerifier.ComputeIngressSignature(ingSecret, "POST", "/v1/ingress/CheckoutActor/PlaceOrder", "Gateway", "TS-ORD-1", "env-ts-1", staleTs, orderBytes);
            using (var staleReq = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/CheckoutActor/PlaceOrder"))
            {
                staleReq.Headers.Add("X-AutoOrg-Timestamp", staleTs);
                staleReq.Headers.Add("X-AutoOrg-Signature", staleSig);
                staleReq.Content = new StringContent(orderBody, Encoding.UTF8, "application/json");
                Assert.Equal(HttpStatusCode.Unauthorized, (await pubHttp.SendAsync(staleReq)).StatusCode);
            }

            // 3c. Fresh timestamped signature succeeds and parks high-value order on FinanceLead gate!
            var freshTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var freshSig = SignedRoleTaskVerifier.ComputeIngressSignature(ingSecret, "POST", "/v1/ingress/CheckoutActor/PlaceOrder", "Gateway", "TS-ORD-1", "env-ts-1", freshTs, orderBytes);
            var ingressTask = Task.Run(async () =>
            {
                using var freshReq = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/CheckoutActor/PlaceOrder");
                freshReq.Headers.Add("X-AutoOrg-Timestamp", freshTs);
                freshReq.Headers.Add("X-AutoOrg-Signature", freshSig);
                freshReq.Content = new StringContent(orderBody, Encoding.UTF8, "application/json");
                return await pubHttp.SendAsync(freshReq);
            });

            // 4. JWT Bearer auth on admin read + JWT-backed human role approval (zero HMAC needed!)
            var cfoJwt = CreateTestJwt(jwtSecret, jwtIssuer, jwtAud, "cfo@finance.corp", role: "FinanceLead");
            var internJwt = CreateTestJwt(jwtSecret, jwtIssuer, jwtAud, "intern@other.org", role: "Intern");

            string? reqId = null;
            for (int i = 0; i < 40 && reqId is null; i++)
            {
                using var pendReq = new HttpRequestMessage(HttpMethod.Get, "/v1/role-tasks/pending");
                pendReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfoJwt);
                var pResp = await adminHttp.SendAsync(pendReq);
                pResp.EnsureSuccessStatusCode();
                var pend = JsonDocument.Parse(await pResp.Content.ReadAsStringAsync()).RootElement.GetProperty("pending");
                if (pend.GetArrayLength() > 0) reqId = pend[0].GetProperty("taskId").GetString();
                else await Task.Delay(50);
            }
            Assert.NotNull(reqId);

            // 4a. Unauthenticated approval decision -> 401
            Assert.Equal(HttpStatusCode.Unauthorized, (await pubHttp.PostAsync($"/v1/role-tasks/{reqId}/respond",
                new StringContent("""{"response":{"approved":true}}""", Encoding.UTF8, "application/json"))).StatusCode);

            // 4b. Authenticated Intern JWT (wrong role & domain) -> 403
            using (var denyReq = new HttpRequestMessage(HttpMethod.Post, $"/v1/role-tasks/{reqId}/respond"))
            {
                denyReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", internJwt);
                denyReq.Content = new StringContent("""{"response":{"approved":true}}""", Encoding.UTF8, "application/json");
                Assert.Equal(HttpStatusCode.Forbidden, (await pubHttp.SendAsync(denyReq)).StatusCode);
            }

            // 4c. Authenticated FinanceLead JWT approves cleanly -> settles TS-ORD-1!
            using (var allowReq = new HttpRequestMessage(HttpMethod.Post, $"/v1/role-tasks/{reqId}/respond"))
            {
                allowReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfoJwt);
                allowReq.Content = new StringContent("""{"response":{"approved":true},"reason":"Approved via Entra JWT"}""", Encoding.UTF8, "application/json");
                var allowResp = await pubHttp.SendAsync(allowReq);
                allowResp.EnsureSuccessStatusCode();
            }

            var finalIngress = await ingressTask;
            finalIngress.EnsureSuccessStatusCode();

            using (var stateReq = new HttpRequestMessage(HttpMethod.Get, "/v1/state/CheckoutActor/TS-ORD-1"))
            {
                stateReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfoJwt);
                var stResp = await adminHttp.SendAsync(stateReq);
                stResp.EnsureSuccessStatusCode();
                var stJson = JsonDocument.Parse(await stResp.Content.ReadAsStringAsync()).RootElement;
                Assert.True(stJson.GetProperty("fields").GetProperty("settled").GetBoolean());
            }

            await server.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ServerOpenApi_MapsSetFields_ToUniqueItemArrays()
    {
        const string src = """
            org Tags version "1.0.0"
              msg Tagged(id: Id, tags: Set<Str>)
              actor T[id: Id] {
                state { n: Int = 0 }
                on m: Tagged from Client { n = 1 }
              }
            """;
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src);
        var doc = ServerOpenApi.BuildApplianceDocument(spec, bundle, new AutoOrgServerOptions());
        var props = doc["components"]!["schemas"]!["Msg_Tagged"]!["properties"]!;

        Assert.Equal("array", props["tags"]!["type"]!.GetValue<string>());
        Assert.True(props["tags"]!["uniqueItems"]!.GetValue<bool>());
        Assert.Equal("string", props["tags"]!["items"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task ServerOpenApi_ApplianceAndControlPlane_GenerateSpecAwareSchemasAndDocs()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-openapi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var specPath = Path.Combine(tmpDir, "shop.aorg");
            await File.WriteAllTextAsync(specPath, ApplianceSpecV1);

            // 1. Appliance mode: /openapi.json contains typed Msg_PlaceOrder schema & /v1/ingress/CheckoutActor/PlaceOrder route
            var appPort = GetFreePort();
            await using var appSrv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, MockTools = true, BindHost = "127.0.0.1", Port = appPort
            });
            await appSrv.App.StartAsync();

            using (var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{appPort}") })
            {
                var openApiJson = await http.GetStringAsync("/openapi.json");
                using var doc = JsonDocument.Parse(openApiJson);
                var root = doc.RootElement;
                Assert.Equal("3.1.0", root.GetProperty("openapi").GetString());
                Assert.Contains("ApplianceShop", root.GetProperty("info").GetProperty("title").GetString());
                var paths = root.GetProperty("paths");
                Assert.True(paths.TryGetProperty("/v1/ingress/CheckoutActor/PlaceOrder", out _));
                Assert.True(paths.TryGetProperty("/v1/ingress/{target}/{msgType}", out _));
                Assert.True(paths.TryGetProperty("/healthz", out _));
                var schemas = root.GetProperty("components").GetProperty("schemas");
                Assert.True(schemas.TryGetProperty("Msg_PlaceOrder", out var placeOrderSchema));
                Assert.Equal("integer", placeOrderSchema.GetProperty("properties").GetProperty("amount_usd").GetProperty("type").GetString());

                var docsHtml = await http.GetStringAsync("/docs");
                Assert.Contains("/openapi.json", docsHtml);
                Assert.Contains("ApplianceShop", docsHtml);
            }
            await appSrv.App.StopAsync();

            // 2. Control-Plane mode (--mode api): root /openapi.json + per-org /v1/orgs/{orgId}/openapi.json & /docs
            var cpPort = GetFreePort();
            var regDir = Path.Combine(tmpDir, "registry");
            await using var cpSrv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "api", RegistryDir = regDir, MockTools = true, BindHost = "127.0.0.1", Port = cpPort
            });
            await cpSrv.App.StartAsync();

            using (var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{cpPort}") })
            {
                using var health = JsonDocument.Parse(await http.GetStringAsync("/healthz"));
                Assert.Equal("json_dir", health.RootElement.GetProperty("registry").GetString());
                var cpDoc = JsonDocument.Parse(await http.GetStringAsync("/openapi.json")).RootElement;
                Assert.Equal("3.1.0", cpDoc.GetProperty("openapi").GetString());
                Assert.True(cpDoc.GetProperty("paths").TryGetProperty("/v1/orgs/{orgId}/deploy", out _));
                Assert.True(cpDoc.GetProperty("paths").TryGetProperty("/v1/orgs/{orgId}/openapi.json", out _));

                var deployResp = await http.PostAsync("/v1/orgs/acme/deploy",
                    new StringContent(JsonSerializer.Serialize(new { aorgSource = ApplianceSpecV1 }), Encoding.UTF8, "application/json"));
                deployResp.EnsureSuccessStatusCode();

                var orgDoc = JsonDocument.Parse(await http.GetStringAsync("/v1/orgs/acme/openapi.json")).RootElement;
                Assert.Equal("3.1.0", orgDoc.GetProperty("openapi").GetString());
                Assert.True(orgDoc.GetProperty("paths").TryGetProperty("/v1/orgs/acme/ingress/CheckoutActor/PlaceOrder", out _));
                Assert.True(orgDoc.GetProperty("components").GetProperty("schemas").TryGetProperty("Msg_PlaceOrder", out _));

                var orgDocsHtml = await http.GetStringAsync("/v1/orgs/acme/docs");
                Assert.Contains("/v1/orgs/acme/openapi.json", orgDocsHtml);
            }
            await cpSrv.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ApplianceServer_ScalableTelemetryCorrelationsFilteredFlightsAndStateKeys()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-scale-api-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var specPath = Path.Combine(tmpDir, "shop.aorg");
            await File.WriteAllTextAsync(specPath, ApplianceSpecV1);

            var port = GetFreePort();
            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath,
                MockTools = true,
                BindHost = "127.0.0.1",
                Port = port,
                EnableUi = true
            });
            await srv.App.StartAsync();

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            foreach (var id in new[] { "ORD-1", "ORD-2", "ORD-3" })
            {
                var body = JsonSerializer.Serialize(new
                {
                    correlationId = id,
                    sender = "Gateway",
                    payload = new { order_id = id, amount_usd = 25 }
                });
                var resp = await http.PostAsync("/v1/ingress/CheckoutActor/PlaceOrder",
                    new StringContent(body, Encoding.UTF8, "application/json"));
                resp.EnsureSuccessStatusCode();
            }

            using (var telDoc = JsonDocument.Parse(await http.GetStringAsync("/v1/telemetry")))
            {
                var root = telDoc.RootElement;
                Assert.True(root.GetProperty("totalEvents").GetInt64() >= 3);
                var checkout = root.GetProperty("nodes").GetProperty("CheckoutActor");
                Assert.True(checkout.GetProperty("events").GetInt64() >= 3);
                Assert.True(checkout.GetProperty("timed").GetInt32() >= 3);
            }

            using (var corrDoc = JsonDocument.Parse(await http.GetStringAsync("/v1/correlations?actor=CheckoutActor&limit=2&sort=recent")))
            {
                var root = corrDoc.RootElement;
                Assert.Equal(3, root.GetProperty("total").GetInt32());
                Assert.Equal(2, root.GetProperty("items").GetArrayLength());
            }

            var flResp = await http.GetAsync("/v1/flights?correlationId=ORD-2&limit=50");
            flResp.EnsureSuccessStatusCode();
            Assert.True(flResp.Headers.TryGetValues("X-Total-Count", out var totalVals));
            using (var flDoc = JsonDocument.Parse(await flResp.Content.ReadAsStringAsync()))
            {
                var arr = flDoc.RootElement;
                Assert.True(arr.GetArrayLength() > 0);
                Assert.Equal(arr.GetArrayLength().ToString(), totalVals.Single());
                foreach (var item in arr.EnumerateArray())
                    Assert.Equal("ORD-2", item.GetProperty("correlationId").GetString());
            }

            using (var keysDoc = JsonDocument.Parse(await http.GetStringAsync("/v1/state/CheckoutActor/keys?prefix=ORD-&limit=2")))
            {
                var root = keysDoc.RootElement;
                Assert.Equal("CheckoutActor", root.GetProperty("actor").GetString());
                Assert.Equal(3, root.GetProperty("total").GetInt32());
                var keys = root.GetProperty("keys").EnumerateArray().Select(k => k.GetString()).ToArray();
                Assert.Equal(["ORD-1", "ORD-2"], keys);
            }

            await srv.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }
}
