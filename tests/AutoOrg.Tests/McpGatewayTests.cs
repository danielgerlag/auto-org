using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Server;

namespace AutoOrg.Tests;

/// <summary>Inbound MCP gateway (`[mcp_server]`, docs/server.md section 9) on a real appliance.</summary>
public sealed class McpGatewayTests
{
    private const string Token = "mcp-test-token-0123456789";
    private const string ProtocolVersion = "2025-06-18";

    // Level 01 plus a second, ACL-permitted route that no `verify` block declares as an input.
    private const string ProbeSpec = """
        org McpProbe version "0.1.0"

        msg ExpenseClaim(claim_id: Id, amount_usd: Int)
        msg ClaimWithdrawn(claim_id: Id)
        msg ClaimDecided(claim_id: Id, approved: Bool)

        actor ExpenseActor[claim_id: Id] {
          state {
            decided = false
            approved = false
            amount = 0
          }

          on c: ExpenseClaim from Employee {
            require !decided
            decided = true
            amount = c.amount_usd
            if c.amount_usd > 0 && c.amount_usd <= 50 {
              approved = true
            }
            emit ClaimDecided(claim_id, approved) -> External
          }

          on ClaimWithdrawn from Employee {
            require decided
            approved = false
          }
        }

        verify LimitProof {
          bounds { Id: {"C1"} amount_usd: {0, 25, 100} max_mailboxes: 3 max_agent_steps: 0 }
          input Employee: ExpenseClaim -> ExpenseActor

          for ExpenseActor {
            invariant NeverApproveOver50: approved implies (amount > 0 && amount <= 50)
          }
        }
        """;

    private const string ProbeTool = """

        [mcp_server.tools.submit_claim]
        target = "ExpenseActor"
        message = "ExpenseClaim"
        sender = "Employee"
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExampleWorkflow_RunsThroughIngress_ApprovalAndReceipts(bool orleans)
    {
        var root = RepoRoot();
        await using var app = await Start(
            Path.Combine(root, "examples", "learning-curve", "02-human-gate.aorg"),
            File.ReadAllText(Path.Combine(root, "examples", "learning-curve", "aorg.mcp.toml")), orleans: orleans);

        var init = await Rpc(app.Http, "initialize", new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" }
        });
        Assert.Equal(ProtocolVersion, init["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal("aorg-Level02HumanGate", init["result"]!["serverInfo"]!["name"]!.GetValue<string>());
        Assert.NotNull(init["result"]!["capabilities"]!["tools"]);

        using (var note = await Post(app.Http, new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }))
            Assert.Equal(HttpStatusCode.Accepted, note.StatusCode);

        var tools = (await Rpc(app.Http, "tools/list"))["result"]!["tools"]!.AsArray();
        Assert.Equal(["submit_expense_claim", McpGateway.StatusToolName], tools.Select(t => t!["name"]!.GetValue<string>()).ToArray());
        var schema = tools[0]!["inputSchema"]!;
        Assert.Equal(["claim_id", "amount_usd"], schema["required"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.False(schema["additionalProperties"]!.GetValue<bool>());
        Assert.Equal("integer", schema["properties"]!["amount_usd"]!["type"]!.GetValue<string>());

        // Under the auto-pay limit: the turn, the irreversible payout and the External output all happen within the wait.
        var small = await Call(app.Http, "submit_expense_claim", new JsonObject { ["claim_id"] = "C-SMALL", ["amount_usd"] = 25 });
        Assert.False(small["isError"]!.GetValue<bool>());
        var smallOut = small["structuredContent"]!;
        Assert.Equal("completed", smallOut["status"]!.GetValue<string>());
        Assert.Equal("ExpensePaid", smallOut["outputs"]![0]!["msgType"]!.GetValue<string>());
        Assert.Contains("\"completed\"", small["content"]![0]!["text"]!.GetValue<string>());

        // A retry with the same idempotency key is the same envelope: same receipt, applied once.
        var keyed = new JsonObject { ["claim_id"] = "C-KEY", ["amount_usd"] = 10, ["idempotency_key"] = "retry-1" };
        var first = (await Call(app.Http, "submit_expense_claim", keyed))["structuredContent"]!;
        var reordered = new JsonObject { ["amount_usd"] = 10, ["claim_id"] = "C-KEY", ["idempotency_key"] = "retry-1" };
        var second = (await Call(app.Http, "submit_expense_claim", reordered))["structuredContent"]!;
        Assert.Equal(first["receipt_id"]!.GetValue<string>(), second["receipt_id"]!.GetValue<string>());
        Assert.Equal(first["correlation_id"]!.GetValue<string>(), second["correlation_id"]!.GetValue<string>());
        var changed = new JsonObject { ["claim_id"] = "C-KEY", ["amount_usd"] = 11, ["idempotency_key"] = "retry-1" };
        Assert.Equal("idempotency_conflict", (await Call(app.Http, "submit_expense_claim", changed))["structuredContent"]!["code"]!.GetValue<string>());

        // Over the limit: the actor parks on FinanceLead. The MCP client learns who must act, but cannot act for them.
        var big = (await Call(app.Http, "submit_expense_claim", new JsonObject { ["claim_id"] = "C-BIG", ["amount_usd"] = 300 }))["structuredContent"]!;
        Assert.Equal("awaiting_role_task", big["status"]!.GetValue<string>());
        Assert.False(big["outputs_complete"]!.GetValue<bool>());
        Assert.Equal("FinanceLead", big["pending_role_tasks"]![0]!["role"]!.GetValue<string>());
        Assert.Equal("ApproveExpense", big["pending_role_tasks"]![0]!["task"]!.GetValue<string>());
        Assert.Empty(big["outputs"]!.AsArray());
        var receiptId = big["receipt_id"]!.GetValue<string>();
        Assert.Contains(receiptId, big["next"]!.GetValue<string>());

        var pending = JsonNode.Parse(await app.Http.GetStringAsync("/v1/role-tasks/pending"))!["pending"]!.AsArray();
        var task = pending.Single(p => p!["correlationId"]!.GetValue<string>() == big["correlation_id"]!.GetValue<string>())!;
        using (var respond = await app.Http.PostAsync($"/v1/role-tasks/{task["taskId"]!.GetValue<string>()}/respond",
                   new StringContent("""{"response":{"approved":true},"principal":"cfo@corp"}""", Encoding.UTF8, "application/json")))
            respond.EnsureSuccessStatusCode();

        JsonNode? followed = null;
        for (var i = 0; i < 50; i++)
        {
            followed = (await Call(app.Http, McpGateway.StatusToolName, new JsonObject { ["receipt_id"] = receiptId, ["wait_sec"] = 1 }))["structuredContent"]!;
            if (followed["status"]!.GetValue<string>() == "completed" && followed["outputs"]!.AsArray().Count > 0) break;
            await Task.Delay(100);
        }
        Assert.Equal("completed", followed!["status"]!.GetValue<string>());
        var paid = followed["outputs"]!.AsArray().Single()!;
        Assert.Equal("ExpensePaid", paid["msgType"]!.GetValue<string>());
        Assert.Equal(300, paid["payload"]!["amount_usd"]!.GetValue<int>());

        // Payloads are checked against the message schema before they reach the inbox.
        var bad = await Call(app.Http, "submit_expense_claim", new JsonObject { ["claim_id"] = "C-BAD", ["amount_usd"] = "lots" });
        Assert.True(bad["isError"]!.GetValue<bool>());
        Assert.Equal("invalid_arguments", bad["structuredContent"]!["code"]!.GetValue<string>());
        var extra = await Call(app.Http, "submit_expense_claim", new JsonObject { ["claim_id"] = "C-X", ["amount_usd"] = 1, ["sender"] = "FinanceLead" });
        Assert.Contains("not a field", extra["structuredContent"]!["error"]!.GetValue<string>());

        // The actor's own guard still decides: a second claim for a paid id is admitted but does nothing.
        var replay = (await Call(app.Http, "submit_expense_claim", new JsonObject { ["claim_id"] = "C-SMALL", ["amount_usd"] = 25 }))["structuredContent"]!;
        Assert.Equal("completed", replay["status"]!.GetValue<string>());
        Assert.Empty(replay["outputs"]!.AsArray());
        Assert.NotEqual(smallOut["receipt_id"]!.GetValue<string>(), replay["receipt_id"]!.GetValue<string>());

        // Unknown tools and methods are protocol errors.
        Assert.Equal(-32602, (await Rpc(app.Http, "tools/call", new JsonObject { ["name"] = "transfer", ["arguments"] = new JsonObject() }))["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32601, (await Rpc(app.Http, "resources/list"))["error"]!["code"]!.GetValue<int>());

        // Receipts of ordinary HTTP ingress are not visible through MCP.
        using (var http = await app.Http.PostAsync("/v1/ingress/ExpenseGateActor/ExpenseClaim", new StringContent(
                   """{"sender":"Employee","payload":{"claim_id":"C-HTTP","amount_usd":5}}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, http.StatusCode);
            var httpReceipt = JsonNode.Parse(await http.Content.ReadAsStringAsync())!["receiptId"]!.GetValue<string>();
            var foreign = await Call(app.Http, McpGateway.StatusToolName, new JsonObject { ["receipt_id"] = httpReceipt });
            Assert.Equal("unknown_receipt", foreign["structuredContent"]!["code"]!.GetValue<string>());
        }

        // Stateless Streamable HTTP: no GET stream; browsers from other origins are refused.
        using (var get = await app.Http.GetAsync("/mcp"))
            Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        using (var req = Request(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "ping" }))
        {
            req.Headers.Add("Origin", "https://evil.example");
            using var resp = await app.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // AutoOrg's own MCP client (used by `aorg mcp import` and backend = "mcp" tools) can consume the gateway.
        using var adapter = new McpToolAdapter("Expenses", new ToolBindingEntry(Backend: "mcp", Transport: "http", Url: $"{app.Http.BaseAddress}mcp"));
        var catalog = await adapter.ListToolsAsync();
        Assert.Equal("aorg-Level02HumanGate", catalog.ServerName);
        Assert.Contains(catalog.Tools, t => t.Name == "submit_expense_claim" && t.Annotations?.DestructiveHint == true);
    }

    [Fact]
    public async Task InvalidRetryIdentifiers_AreNotSilentlyAdmittedAsNewWork()
    {
        var dir = TempDir();
        var specPath = Path.Combine(dir, "org.aorg");
        await File.WriteAllTextAsync(specPath, ProbeSpec);
        await using var app = await Start(specPath, ProbeTool, ownsDir: dir);
        var args = new JsonObject { ["claim_id"] = "C1", ["amount_usd"] = 20 };
        var invalid = (JsonObject)args.DeepClone();
        invalid["idempotency_key"] = null;
        var result = await Call(app.Http, "submit_claim", invalid);
        Assert.Equal("invalid_arguments", result["structuredContent"]!["code"]!.GetValue<string>());

        using var request = Request(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "submit_claim", ["arguments"] = args.DeepClone() }
        });
        request.Headers.Add("Idempotency-Key", new string('a', 201));
        using var response = await app.Http.SendAsync(request);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("invalid_arguments", body["result"]!["structuredContent"]!["code"]!.GetValue<string>());

        using var repeated = await app.Http.PostAsync("mcp", new StringContent(
            """{"jsonrpc":"2.0","id":1,"method":"ping","method":"tools/list"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, repeated.StatusCode);
        var admitted = await Call(app.Http, "submit_claim", args);
        Assert.Single(admitted["structuredContent"]!["outputs"]!.AsArray());
    }

    [Fact]
    public async Task Status_IsScopedToTheMcpEntry_NotItsCorrelation_OrAnEnvelopeIdPrefix()
    {
        var root = RepoRoot();
        await using var app = await Start(
            Path.Combine(root, "examples", "learning-curve", "02-human-gate.aorg"),
            File.ReadAllText(Path.Combine(root, "examples", "learning-curve", "aorg.mcp.toml")));

        var big = (await Call(app.Http, "submit_expense_claim", new JsonObject { ["claim_id"] = "C-ROOT", ["amount_usd"] = 300 }))["structuredContent"]!;
        Assert.Equal("awaiting_role_task", big["status"]!.GetValue<string>());
        var receiptId = big["receipt_id"]!.GetValue<string>();
        var correlationId = big["correlation_id"]!.GetValue<string>();

        // Unrelated HTTP work on the same correlation, while the MCP role task is pending: one paid claim and one parked claim.
        foreach (var (claim, amount) in new[] { ("C-HTTP-SMALL", 7), ("C-HTTP-BIG", 400) })
        {
            using var http = await app.Http.PostAsync("/v1/ingress/ExpenseGateActor/ExpenseClaim", new StringContent(
                $$$"""{"sender":"Employee","correlationId":"{{{correlationId}}}","payload":{"claim_id":"{{{claim}}}","amount_usd":{{{amount}}}}}""",
                Encoding.UTF8, "application/json"));
            Assert.True(http.IsSuccessStatusCode, await http.Content.ReadAsStringAsync());
        }
        var stillPending = (await Call(app.Http, McpGateway.StatusToolName, new JsonObject { ["receipt_id"] = receiptId }))["structuredContent"]!;
        Assert.Equal("awaiting_role_task", stillPending["status"]!.GetValue<string>());
        Assert.Single(stillPending["pending_role_tasks"]!.AsArray());
        Assert.Empty(stillPending["outputs"]!.AsArray());

        // Approving the MCP claim attributes the resumed cascade to the original MCP entry, not to the fresh rtr_ envelope.
        var pending = JsonNode.Parse(await app.Http.GetStringAsync("/v1/role-tasks/pending"))!["pending"]!.AsArray();
        var task = pending.Single(p => p!["contextArgs"]?.ToJsonString().Contains("C-ROOT") == true
            || p!.ToJsonString().Contains("C-ROOT"))!;
        using (var respond = await app.Http.PostAsync($"/v1/role-tasks/{task["taskId"]!.GetValue<string>()}/respond",
                   new StringContent("""{"response":{"approved":true},"principal":"cfo@corp"}""", Encoding.UTF8, "application/json")))
            respond.EnsureSuccessStatusCode();
        var done = (await Call(app.Http, McpGateway.StatusToolName, new JsonObject { ["receipt_id"] = receiptId, ["wait_sec"] = 1 }))["structuredContent"]!;
        Assert.Equal("completed", done["status"]!.GetValue<string>());
        Assert.True(done["outputs_complete"]!.GetValue<bool>());
        var paid = Assert.Single(done["outputs"]!.AsArray())!;
        Assert.Equal("C-ROOT", paid["payload"]!["claim_id"]!.GetValue<string>());

        // An HTTP admission whose client chose an mcp_ envelope id is still HTTP work.
        using (var spoof = await app.Http.PostAsync("/v1/ingress/ExpenseGateActor/ExpenseClaim", new StringContent(
                   """{"sender":"Employee","envelopeId":"mcp_0123456789abcdef0123456789abcdef","payload":{"claim_id":"C-PREFIX","amount_usd":3}}""",
                   Encoding.UTF8, "application/json")))
        {
            Assert.True(spoof.IsSuccessStatusCode, await spoof.Content.ReadAsStringAsync());
            var spoofReceipt = JsonNode.Parse(await spoof.Content.ReadAsStringAsync())!["receiptId"]!.GetValue<string>();
            var foreign = await Call(app.Http, McpGateway.StatusToolName, new JsonObject { ["receipt_id"] = spoofReceipt });
            Assert.Equal("unknown_receipt", foreign["structuredContent"]!["code"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task JwtWorkflow_RequiresTheConfiguredRoleAndKeepsReceiptsPerSubject()
    {
        var dir = TempDir();
        var specPath = Path.Combine(dir, "org.aorg");
        await File.WriteAllTextAsync(specPath, ProbeSpec);
        var secret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await using var app = await Start(specPath, $$"""
            [server]
            jwt_hmac_secret = "{{secret}}"
            jwt_issuer = "workflow-test"
            jwt_audience = "mcp"
            [mcp_server]
            jwt_role = "submit"
            {{ProbeTool}}
            """, ownsDir: dir);
        string Jwt(string subject, string role) => ApplianceServerTests.CreateTestJwt(secret, "workflow-test", "mcp", subject, role);
        using var notAuthorized = await Post(app.Http, Ping(), Jwt("one", "other"));
        Assert.Equal(HttpStatusCode.Unauthorized, notAuthorized.StatusCode);
        using var noSubject = await Post(app.Http, Ping(), Jwt("", "submit"));
        Assert.Equal(HttpStatusCode.Unauthorized, noSubject.StatusCode);

        async Task<string> Submit(string subject)
        {
            var args = new JsonObject { ["claim_id"] = subject, ["amount_usd"] = 10, ["idempotency_key"] = "shared" };
            var r = await Call(app.Http, "submit_claim", args, Jwt(subject, "submit"));
            return r["structuredContent"]!["receipt_id"]!.GetValue<string>();
        }

        var first = await Submit("one");
        Assert.NotEqual(first, await Submit("two"));
        var other = await Call(app.Http, McpGateway.StatusToolName, new JsonObject { ["receipt_id"] = first }, Jwt("two", "submit"));
        Assert.Equal("unknown_receipt", other["structuredContent"]!["code"]!.GetValue<string>());
        var own = await Call(app.Http, McpGateway.StatusToolName, new JsonObject { ["receipt_id"] = first }, Jwt("one", "submit"));
        Assert.Equal("completed", own["structuredContent"]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Token_IsRequired_AndTheAdminKeyIsNotAccepted_OnThePublicPort()
    {
        var dir = TempDir();
        var specPath = Path.Combine(dir, "org.aorg");
        await File.WriteAllTextAsync(specPath, ProbeSpec);
        await using var app = await Start(specPath, $$"""
            [server]
            admin_api_key = "admin-key-0123456789abcdef"

            [mcp_server]
            token = "{{Token}}"
            {{ProbeTool}}
            """, adminPort: true, ownsDir: dir);

        using (var anonymous = await Post(app.Http, Ping(), bearer: null))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal("Bearer", anonymous.Headers.WwwAuthenticate.Single().Scheme);
        }
        using (var admin = await Post(app.Http, Ping(), bearer: "admin-key-0123456789abcdef"))
            Assert.Equal(HttpStatusCode.Unauthorized, admin.StatusCode);
        using (var ok = await Post(app.Http, Ping(), bearer: Token))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        var result = await Call(app.Http, "submit_claim", new JsonObject { ["claim_id"] = "C1", ["amount_usd"] = 20 }, Token);
        Assert.Equal("completed", result["structuredContent"]!["status"]!.GetValue<string>());
        Assert.True(result["structuredContent"]!["outputs"]![0]!["payload"]!["approved"]!.GetValue<bool>());

        // Ordinary HTTP ingress is unchanged and the admin surface stays off the public port.
        using (var ingress = await app.Http.PostAsync("/v1/ingress/ExpenseActor/ExpenseClaim", new StringContent(
                   """{"sender":"Employee","payload":{"claim_id":"C2","amount_usd":5}}""", Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.OK, ingress.StatusCode);
        using (var flights = await app.Http.GetAsync("/v1/flights"))
            Assert.Equal(HttpStatusCode.NotFound, flights.StatusCode);
    }

    [Theory]
    [InlineData("""
        [server]
        role_task_mode = "auto"
        [mcp_server.tools.submit_claim]
        target = "ExpenseActor"
        message = "ExpenseClaim"
        sender = "Employee"
        """, "automatic role-task responses")]
    [InlineData("""
        [mcp_server.tools.withdraw]
        target = "ExpenseActor"
        message = "ClaimWithdrawn"
        sender = "Employee"
        """, "not an `input` of any `verify` block")]
    [InlineData("""
        [mcp_server.tools.spoof]
        target = "ExpenseActor"
        message = "ExpenseClaim"
        sender = "ExpenseActor"
        """, "cannot be spoofed")]
    [InlineData("""
        [mcp_server.tools.wrong_sender]
        target = "ExpenseActor"
        message = "ExpenseClaim"
        sender = "Contractor"
        """, "not permitted to send")]
    [InlineData("""
        [mcp_server.tools.output_channel]
        target = "External"
        message = "ClaimDecided"
        sender = "Employee"
        """, "org output channel")]
    [InlineData("""
        [mcp_server]
        enabled = true
        """, "exposes no tools")]
    [InlineData("""
        [ingress]
        inbox = "off"
        [mcp_server.tools.submit_claim]
        target = "ExpenseActor"
        message = "ExpenseClaim"
        sender = "Employee"
        """, "durable ingress inbox")]
    [InlineData("""
        [server]
        ingress_hmac_secret = "ingress-secret-0123456789"
        [mcp_server.tools.submit_claim]
        target = "ExpenseActor"
        message = "ExpenseClaim"
        sender = "Employee"
        """, "needs token or jwt_role")]
    [InlineData("""
        [server]
        admin_api_key = "shared-secret-0123456789"
        [mcp_server]
        token = "shared-secret-0123456789"
        [mcp_server.tools.submit_claim]
        target = "ExpenseActor"
        message = "ExpenseClaim"
        sender = "Employee"
        """, "must not reuse [server].admin_api_key")]
    public async Task OnlyVerifiedRoutes_AndSafeAuth_AreAccepted(string toml, string expected)
    {
        var dir = TempDir();
        try
        {
            var specPath = Path.Combine(dir, "org.aorg");
            await File.WriteAllTextAsync(specPath, ProbeSpec);
            var tomlPath = Path.Combine(dir, "aorg.toml");
            await File.WriteAllTextAsync(tomlPath, toml);
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = tomlPath, BindHost = "127.0.0.1", Port = GetFreePort()
            }));
            Assert.Contains(expected, ex.Message);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task InputWithoutAProperty_IsNotAVerifiedWorkflow()
    {
        var dir = TempDir();
        try
        {
            var source = ProbeSpec[..ProbeSpec.IndexOf("for ExpenseActor {", StringComparison.Ordinal)] + "}";
            var specPath = Path.Combine(dir, "org.aorg");
            var bindings = Path.Combine(dir, "aorg.toml");
            await File.WriteAllTextAsync(specPath, source);
            await File.WriteAllTextAsync(bindings, ProbeTool);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions { SpecPath = specPath, BindingsPath = bindings }));
            Assert.Contains("with a checked property", error.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task NonLoopbackBind_WithoutCredential_RefusesToStart()
    {
        var dir = TempDir();
        try
        {
            var specPath = Path.Combine(dir, "org.aorg");
            await File.WriteAllTextAsync(specPath, ProbeSpec);
            var tomlPath = Path.Combine(dir, "aorg.toml");
            await File.WriteAllTextAsync(tomlPath, ProbeTool);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = tomlPath, BindHost = "0.0.0.0", Port = GetFreePort()
            }));
            Assert.Contains("unless every listener is bound to localhost", ex.Message);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Bindings_RejectUnknownKeysAndBadToolNames()
    {
        Assert.Contains("Unknown key 'sender'",
            Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("[mcp_server]\nsender = \"x\"\n")).Message);
        Assert.Contains("MCP tool names",
            Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse(
                "[mcp_server.tools.\"bad name\"]\ntarget = \"A\"\nmessage = \"M\"\nsender = \"S\"\n")).Message);
        Assert.Contains("target is required",
            Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("[mcp_server.tools.t]\nmessage = \"M\"\nsender = \"S\"\n")).Message);
        Assert.Contains("token is empty",
            Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("[mcp_server]\ntoken = \"\"\n")).Message);
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("[mcp_server]\nenabled = false\n[mcp_server]\nwait_sec = 3\n" + ProbeTool));
        var parsed = OrgBindingsLoader.Parse("[mcp_server]\nallowed_origins = [\"http://localhost:6274\"]\nwait_sec = 3\n" + ProbeTool);
        Assert.Equal(["http://localhost:6274"], parsed.McpServer!.AllowedOrigins);
        Assert.Equal("Employee", parsed.McpServer.ToolMap["submit_claim"].Sender);
    }

    // ---- helpers ----

    private sealed class Appliance : IAsyncDisposable
    {
        public required BuiltApplianceServer Server { get; init; }
        public required HttpClient Http { get; init; }
        public string? Dir { get; init; }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            try { await Server.App.StopAsync(); } catch { }
            await Server.DisposeAsync();
            if (Dir is not null) try { Directory.Delete(Dir, true); } catch { }
        }
    }

    private static async Task<Appliance> Start(string specPath, string toml, bool adminPort = false, string? ownsDir = null, bool orleans = false)
    {
        var dir = ownsDir ?? TempDir();
        var tomlPath = Path.Combine(dir, "aorg.toml");
        await File.WriteAllTextAsync(tomlPath, toml);
        var port = GetFreePort();
        var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = specPath, BindingsPath = tomlPath, MockTools = true, BindHost = "127.0.0.1", Port = port,
            AdminPort = adminPort ? GetFreePort() : null,
            ClusterMode = orleans ? "orleans" : "none", OrleansUseLocalhost = orleans,
            OrleansSiloPort = GetFreePort(), OrleansGatewayPort = GetFreePort()
        });
        await server.App.StartAsync();
        return new Appliance
        {
            Server = server,
            Dir = dir,
            Http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(30) }
        };
    }

    private static JsonObject Ping() => new() { ["jsonrpc"] = "2.0", ["id"] = 7, ["method"] = "ping" };

    private static int _nextId;

    private static HttpRequestMessage Request(JsonObject body, string? bearer = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "mcp")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
        if (bearer is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return req;
    }

    private static async Task<HttpResponseMessage> Post(HttpClient http, JsonObject body, string? bearer = null)
    {
        using var req = Request(body, bearer);
        return await http.SendAsync(req);
    }

    private static async Task<JsonNode> Rpc(HttpClient http, string method, JsonObject? parameters = null, string? bearer = null)
    {
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = Interlocked.Increment(ref _nextId), ["method"] = method };
        if (parameters is not null) body["params"] = parameters;
        using var resp = await Post(http, body, bearer);
        Assert.Equal("application/json", resp.Content.Headers.ContentType?.MediaType);
        return JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
    }

    private static async Task<JsonNode> Call(HttpClient http, string tool, JsonObject arguments, string? bearer = null)
    {
        var resp = await Rpc(http, "tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }, bearer);
        Assert.Null(resp["error"]);
        return resp["result"]!;
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-mcp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static int GetFreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
