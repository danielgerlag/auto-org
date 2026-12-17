using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using Xunit;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public sealed class IngressAndSignedApprovalTests
{
    private const string SpecSrc = """
        org IngressDemo version "0.1.0" {
          msg PayOrder(order_id: Id, amount_usd: Int)
          role_task ApproveOrder(order_id: Id) {
            prompt: "Approve order over $100"
            response { approved: Bool }
            authorizes when approved
          }
          msg Paid(order_id: Id, amount_usd: Int)

          tool PayoutApi {
            effect: external_irreversible
            op pay(order_id: Id, amount_usd: Int) -> Str
          }

          role Manager { sla: 4h on_timeout -> expire }

          actor OrderActor keyed_by(order_id: Id) {
            state {
              amount: Int = 0
              paid: Bool = false
              approvals: Set<Role> = {}
            }

            on p: PayOrder from WebhookClient {
              require !paid && amount == 0
              amount = p.amount_usd
              if p.amount_usd > 100 {
                assign ApproveOrder(order_id) -> {Manager} on_hash order_id
              } else {
                paid = true
                call PayoutApi.pay(order_id, p.amount_usd)
                emit Paid(order_id, p.amount_usd) -> External
              }
            }

            on sig: ApproveOrder from Manager {
              require !paid && amount > 100 && sig.approved
              approvals += sig.role
              paid = true
              call PayoutApi.pay(order_id, amount)
              emit Paid(order_id, amount) -> External
            }
          }

          verify IngressProof {
            bounds { Id: {"O1"} amount_usd: {50, 200} MaxMailboxes: {4} MaxAgentSteps: {0} }
            world_emit WebhookClient : PayOrder -> OrderActor
            invariant HighNeedsManager:
              always forall o in OrderActor:
                (o.paid && o.amount > 100) implies (Manager in o.approvals)
          }
        }
        """;

    private sealed class MemPayoutTool : IOrgToolAdapter
    {
        public string ToolName => "PayoutApi";
        public List<int> Paid { get; } = [];
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            Paid.Add(Convert.ToInt32(args["amount_usd"]));
            return Task.FromResult<object?>("ok");
        }
    }

    private static int GetFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    [Fact]
    public async Task WebhookIngress_HmacEgress_And_SignedApprovalBroker_EndToEnd()
    {
        var spec = AorgParser.Parse(SpecSrc);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed);
        var bundle = OrgBundle.Build(spec, SpecSrc, new ProofAttestation("dev_bfs", true, rep.ExploredStates, rep.TransitionsExplored, ["HighNeedsManager"], "test"));

        const string ingressSecret = "ing-secret-123";
        const string egressSecret = "egr-secret-456";
        const string approvalSecret = "apr-secret-789";

        // Start a local webhook receiver for both approval notifications and egress callbacks
        var receiverPort = GetFreePort();
        var receivedNotifications = new List<string>();
        var receivedEgress = new List<(string Body, string? Sig)>();
        using var receiver = new HttpListener();
        receiver.Prefixes.Add($"http://127.0.0.1:{receiverPort}/");
        receiver.Start();
        using var receiverCts = new CancellationTokenSource();
        var receiverTask = Task.Run(async () =>
        {
            while (!receiverCts.IsCancellationRequested)
            {
                HttpListenerContext c;
                try { c = await receiver.GetContextAsync().WaitAsync(receiverCts.Token); }
                catch { break; }
                using var sr = new StreamReader(c.Request.InputStream);
                var body = await sr.ReadToEndAsync();
                if (c.Request.Url!.AbsolutePath == "/notify")
                    lock (receivedNotifications) receivedNotifications.Add(body);
                else if (c.Request.Url!.AbsolutePath == "/egress")
                    lock (receivedEgress) receivedEgress.Add((body, c.Request.Headers["X-AutoOrg-Signature"]));
                c.Response.StatusCode = 200;
                c.Response.Close();
            }
        });

        var verifier = new SignedRoleTaskVerifier(spec.Name, approvalSecret, new Dictionary<string, IEnumerable<string>>
        {
            ["Manager"] = ["*@managers.acme.test"]
        });
        using var broker = new WebhookRoleTaskBroker(verifier, $"http://127.0.0.1:{receiverPort}/notify", cardFormat: "slack", timeout: TimeSpan.FromSeconds(10), spec: spec);
        var payout = new MemPayoutTool();
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [payout], broker);
        using var egress = new WebhookEgressDispatcher(engine, $"http://127.0.0.1:{receiverPort}/egress", egressSecret);

        var ingressPort = GetFreePort();
        await using var host = new OrgHttpIngressHost(engine, ingressPort, ingressSecret, broker);
        host.Start();

        using var http = new HttpClient();

        // 1. Unsigned ingress request is rejected with 401
        var rawOrder = Encoding.UTF8.GetBytes("""{"order_id":"O-250","amount_usd":250}""");
        using (var badReq = new HttpRequestMessage(HttpMethod.Post, $"{host.BaseUrl}/ingress/OrderActor/PayOrder")
        {
            Content = new ByteArrayContent(rawOrder)
        })
        {
            badReq.Headers.Add("X-Sender", "WebhookClient");
            var badResp = await http.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
        }

        // 1b. Spoofing internal role `Manager` or `ApproveOrder` over `/ingress/*` is blocked with 403!
        var spoofBody = Encoding.UTF8.GetBytes("""{"order_id":"O-250","role":"Manager","principal":"m","hash":"O-250","approved":true}""");
        using (var spoofReq = new HttpRequestMessage(HttpMethod.Post, $"{host.BaseUrl}/ingress/OrderActor/ApproveOrder")
        {
            Content = new ByteArrayContent(spoofBody)
        })
        {
            spoofReq.Headers.Add("X-Sender", "Manager");
            spoofReq.Headers.Add("X-AutoOrg-Signature",
                SignedRoleTaskVerifier.ComputeIngressSignature(ingressSecret, "POST", "/ingress/OrderActor/ApproveOrder", "Manager", null, null, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), spoofBody));
            var spoofResp = await http.SendAsync(spoofReq);
            Assert.Equal(HttpStatusCode.Forbidden, spoofResp.StatusCode);
        }

        // 2. Properly HMAC-signed ingress request enters OrderActor and parks on Manager approval (notifies Slack webhook)
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        using (var goodReq = new HttpRequestMessage(HttpMethod.Post, $"{host.BaseUrl}/ingress/OrderActor/PayOrder")
        {
            Content = new ByteArrayContent(rawOrder)
        })
        {
            goodReq.Headers.Add("X-Sender", "WebhookClient");
            goodReq.Headers.Add("X-Correlation-Id", "O-250");
            goodReq.Headers.Add("X-Idempotency-Key", "idem-o-250");
            goodReq.Headers.Add("X-AutoOrg-Timestamp", ts);
            goodReq.Headers.Add("X-AutoOrg-Signature",
                SignedRoleTaskVerifier.ComputeIngressSignature(ingressSecret, "POST", "/ingress/OrderActor/PayOrder", "WebhookClient", "O-250", "idem-o-250", ts, rawOrder));
            var okResp = await http.SendAsync(goodReq);
            Assert.Equal(HttpStatusCode.Accepted, okResp.StatusCode);
        }

        // Pending is registered before the notify POST returns, so wait for both.
        for (int i = 0; i < 40; i++)
        {
            bool notified;
            lock (receivedNotifications) notified = receivedNotifications.Count > 0;
            if (broker.ListPending().Count > 0 && notified) break;
            await Task.Delay(50);
        }
        var pendingTask = Assert.Single(broker.ListPending());
        lock (receivedNotifications) Assert.NotEmpty(receivedNotifications);
        var taskDecl = spec.RoleTaskDecls.First(t => t.Name == "ApproveOrder");
        var approvedBody = new Dictionary<string, object?> { ["approved"] = true };
        var approvedSha = RoleTaskCodec.ComputeResponseSha256(taskDecl, approvedBody);
        var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();

        // 3. Unauthorized principal (including malformed `@managers.acme.test` / `evil@x@managers.acme.test`) rejected with 403!
        foreach (var badPrincipal in new[] { "intern@other.test", "@managers.acme.test", "evil@x@managers.acme.test" })
        {
            var wrongPrincipalSig = verifier.Sign("O-250", "OrderActor", "O-250", "Manager", "ApproveOrder", "O-250", pendingTask.GateId, badPrincipal, approvedSha, exp);
            var wrongDec = new SignedRoleTaskResponse("O-250", "OrderActor", "O-250", "Manager", "ApproveOrder", "O-250", pendingTask.GateId, badPrincipal, approvedBody, approvedSha, exp, wrongPrincipalSig, "sneaky");
            var respWrong = await http.PostAsync($"{host.BaseUrl}/role-tasks/{pendingTask.GateId}/respond",
                new StringContent(JsonSerializer.Serialize(wrongDec), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, respWrong.StatusCode);
        }
        Assert.Empty(payout.Paid);

        // 3b. Path taskId mismatch is rejected with 400!
        var validSig = verifier.Sign("O-250", "OrderActor", "O-250", "Manager", "ApproveOrder", "O-250", pendingTask.GateId, "alice@managers.acme.test", approvedSha, exp);
        var validDec = new SignedRoleTaskResponse("O-250", "OrderActor", "O-250", "Manager", "ApproveOrder", "O-250", pendingTask.GateId, "alice@managers.acme.test", approvedBody, approvedSha, exp, validSig, "Approved");
        var respMismatch = await http.PostAsync($"{host.BaseUrl}/role-tasks/OTHER-ID/respond",
            new StringContent(JsonSerializer.Serialize(validDec), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, respMismatch.StatusCode);

        // 4. Forged HMAC signature from an authorized principal is rejected with 403!
        var forgedDec = validDec with { SignatureHex = "deadbeef" };
        var respForged = await http.PostAsync($"{host.BaseUrl}/role-tasks/{pendingTask.GateId}/respond",
            new StringContent(JsonSerializer.Serialize(forgedDec), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, respForged.StatusCode);

        // 5. Valid signed Manager response resumes OrderActor -> flushes PayoutApi + HMAC-signed egress webhook!
        var respOk = await http.PostAsync($"{host.BaseUrl}/role-tasks/{pendingTask.GateId}/respond",
            new StringContent(JsonSerializer.Serialize(validDec), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, respOk.StatusCode);

        for (int i = 0; i < 30 && receivedEgress.Count == 0; i++) await Task.Delay(50);

        Assert.Equal([250], payout.Paid);
        Assert.Single(receivedEgress);
        Assert.True(SignedRoleTaskVerifier.VerifyWebhookSignature(egressSecret, Encoding.UTF8.GetBytes(receivedEgress[0].Body), receivedEgress[0].Sig));

        receiverCts.Cancel();
        receiver.Stop();
        try { await receiverTask; } catch { }
    }
}
