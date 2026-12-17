using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Server;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Runtime;

namespace AutoOrg.Tests;

public sealed class OrleansProviderTheoryAttribute : TheoryAttribute
{
    public OrleansProviderTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_RUN_ORLEANS") != "1")
            Skip = "Run scripts/verify_orleans.sh for disposable PostgreSQL and Redis end-to-end coverage.";
    }
}

public sealed class OrleansProviderTests
{
    [Theory]
    [InlineData(null, null, null, false, "memory")]
    [InlineData(null, "azure-connection", null, false, "azure")]
    [InlineData(null, null, "https://example.table.core.windows.net", false, "azure")]
    [InlineData(null, "azure-connection", null, true, "memory")]
    [InlineData("POSTGRES", "Host=localhost", null, false, "postgres")]
    [InlineData("redis", "localhost:6379", null, false, "redis")]
    public void ProviderSelectionPreservesDefaults(string? provider, string? connection, string? uri, bool localhost, string expected)
    {
        var options = new AutoOrgServerOptions
        {
            OrleansProvider = provider, OrleansStorageConn = connection,
            OrleansTableUri = uri, OrleansUseLocalhost = localhost
        };
        Assert.Equal(expected, options.EffectiveOrleansProvider);
    }

    [Theory]
    [InlineData("postgrez", "connection", false)]
    [InlineData("postgres", null, false)]
    [InlineData("redis", "", false)]
    [InlineData("azure", null, false)]
    [InlineData("redis", "connection", true)]
    public async Task InvalidProviderConfigurationFailsBeforeLoadingSpec(string provider, string? connection, bool localhost)
    {
        var options = new AutoOrgServerOptions
        {
            ClusterMode = "orleans", SpecPath = "does-not-exist.aorg",
            OrleansProvider = provider, OrleansStorageConn = connection,
            OrleansTableUri = null, OrleansUseLocalhost = localhost
        };
        await Assert.ThrowsAsync<ArgumentException>(() => ApplianceHostBuilder.BuildAsync(options));
    }

    [Fact]
    public void ProviderCanBeSelectedOnCommandLine()
        => Assert.Equal("postgres", AutoOrgServerOptions.ParseArgs(["--orleans-provider", "postgres"]).OrleansProvider);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [OrleansProviderTheory]
    [InlineData("postgres", "AUTOORG_ORLEANS_POSTGRES")]
    [InlineData("redis", "AUTOORG_ORLEANS_REDIS")]
    public async Task TwoSilosShareStateAndRecoverStateDeduplicationAndRealReminderAfterRestart(string provider, string connectionVariable)
    {
        var connection = Environment.GetEnvironmentVariable(connectionVariable);
        Assert.False(string.IsNullOrWhiteSpace(connection), $"Missing {connectionVariable}.");
        var directory = Path.Combine(Path.GetTempPath(), $"aorg-orleans-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var org = $"Provider{Guid.NewGuid():N}";
        var spec = $$"""
            org {{org}} version "1.0.0" {
              msg Add(id: Id, amount: Int)
              msg Arm(id: Id)
              actor Counter keyed_by(id: Id) {
                state { total: Int = 0 fired: Int = 0 }
                on a: Add from Client { total = total + a.amount }
                on a: Arm from Client { schedule_reminder wake after 1m }
                on reminder wake { fired = fired + 1 }
              }
            }
            """;
        var specPath = Path.Combine(directory, "provider.aorg");
        await File.WriteAllTextAsync(specPath, spec);

        async Task<BuiltApplianceServer> Build()
            => await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, ClusterMode = "orleans", OrleansProvider = provider,
                OrleansStorageConn = connection, OrleansTableUri = null,
                ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
                Port = FreePort(), BindHost = "127.0.0.1", PodIp = "127.0.0.1",
                OrleansSiloPort = FreePort(), OrleansGatewayPort = FreePort()
            });

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        static string Url(BuiltApplianceServer server, string path) => server.App.Urls.Single() + path;
        async Task<(string Outcome, bool Replay)> Send(BuiltApplianceServer server, string type, string envelopeId, int amount = 0)
        {
            using var response = await http.PostAsJsonAsync(Url(server, $"/v1/ingress/Counter/{type}"),
                new { sender = "Client", envelopeId, correlationId = "entity", payload = new { id = "entity", amount } });
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return (json.RootElement.GetProperty("outcome").GetString()!,
                response.Headers.TryGetValues("X-AutoOrg-Idempotent-Replay", out var replay) && replay.Single() == "true");
        }
        async Task<(int Total, int Fired, int Processed)> State(BuiltApplianceServer server)
        {
            using var json = JsonDocument.Parse(await http.GetStringAsync(Url(server, "/v1/state/Counter/entity")));
            var fields = json.RootElement.GetProperty("fields");
            return (fields.GetProperty("total").GetInt32(), fields.GetProperty("fired").GetInt32(),
                json.RootElement.GetProperty("processedCount").GetInt32());
        }

        try
        {
            await using (var first = await Build())
            await using (var second = await Build())
            {
                await first.App.StartAsync();
                await second.App.StartAsync();
                var management = second.App.Services.GetRequiredService<IGrainFactory>().GetGrain<IManagementGrain>(0);
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while ((await management.GetDetailedHosts(true)).Count(h => h.Status == SiloStatus.Active) != 2 && DateTime.UtcNow < deadline)
                    await Task.Delay(200);
                Assert.Equal(2, (await management.GetDetailedHosts(true)).Count(h => h.Status == SiloStatus.Active));
                using var health = await http.GetAsync(Url(second, "/healthz"));
                health.EnsureSuccessStatusCode();
                Assert.Equal(("committed", false), await Send(first, "Add", "add-1", 10));
                Assert.Equal(("committed", false), await Send(second, "Add", "add-2", 7));
                Assert.Equal((17, 0, 2), await State(second));
                await first.App.StopAsync();
                Assert.Equal((17, 0, 2), await State(second));
                Assert.Equal(("committed", false), await Send(second, "Arm", "arm"));
                await second.App.StopAsync();
            }

            await using var restarted = await Build();
            await restarted.App.StartAsync();
            try
            {
                Assert.Equal((17, 0, 3), await State(restarted));
                // The inbox receipt survives the restart in provider storage, so the replay is deduplicated at admission.
                Assert.Equal(("committed", true), await Send(restarted, "Add", "add-1", 10));
                Assert.Equal((17, 0, 3), await State(restarted));
                // Wait for the provider's actual reminder delivery, never the test-only trigger.
                var deadline = DateTime.UtcNow.AddSeconds(150);
                while ((await State(restarted)).Fired == 0 && DateTime.UtcNow < deadline)
                    await Task.Delay(500);
                Assert.Equal((17, 1, 4), await State(restarted));
                Assert.Equal(("committed", false), await Send(restarted, "Add", "add-3", 5));
                Assert.Equal((22, 1, 5), await State(restarted));
            }
            finally { await restarted.App.StopAsync(); }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, string what, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await predicate()) return;
            await Task.Delay(30);
        }
        Assert.True(await predicate(), $"Timed out waiting for {what}.");
    }

    private sealed class DelegatingFakeChatClient(Func<IEnumerable<ChatMessage>, ChatMessage> respond) : IChatClient
    {
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(respond(messages)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
                yield return update;
        }
    }

    [Fact]
    public async Task OrleansAppliance_AgentIngress_RoutesLevel03ThroughAgentToActorGrain_DedupsReplay_AndHandlesApproval()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var specPath = Path.Combine(repoRoot, "examples", "learning-curve", "03-add-an-agent.aorg");
        var directory = Path.Combine(Path.GetTempPath(), $"aorg-orleans-agent-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var bindingsPath = Path.Combine(directory, "bindings.toml");
        await File.WriteAllTextAsync(bindingsPath, """
            [models.tiers."fast-llm"]
            provider = "foundry"
            deployment = "mock-fast"
            """);

        try
        {
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath,
                BindingsPath = bindingsPath,
                MockTools = true,
                RoleTaskModeOverride = "deferred",
                ClusterMode = "orleans",
                OrleansUseLocalhost = true,
                Port = FreePort(),
                BindHost = "127.0.0.1",
                PodIp = "127.0.0.1",
                OrleansSiloPort = FreePort(),
                OrleansGatewayPort = FreePort()
            });

            server.Engine!.RegisterExternalAgent("ReceiptAnalystAgent", shell =>
            {
                var client = new DelegatingFakeChatClient(messages =>
                {
                    if (messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any()))
                        return new ChatMessage(ChatRole.Assistant, "parsed");

                    var prompt = messages.Last(m => m.Role == ChatRole.User).Text ?? "";
                    var claimMatch = Regex.Match(prompt, "\"claim_id\"\\s*:\\s*\"([^\"]+)\"");
                    var amountMatch = Regex.Match(prompt, "\\$(\\d+)");
                    var claimId = claimMatch.Success ? claimMatch.Groups[1].Value : "C-0";
                    var amount = amountMatch.Success ? int.Parse(amountMatch.Groups[1].Value) : 10;

                    return new ChatMessage(ChatRole.Assistant,
                    [
                        new FunctionCallContent("call_mem", "propose_memory_VendorPatterns", new Dictionary<string, object?>
                        {
                            ["lesson"] = $"vendor:{claimId}:{amount}"
                        }),
                        new FunctionCallContent("call_emit", "emit_ReceiptParsed_to_ExpenseGateActor", new Dictionary<string, object?>
                        {
                            ["claim_id"] = claimId,
                            ["amount_usd"] = amount,
                            ["category"] = "travel"
                        })
                    ]);
                });
                return new ChatClientAgent(client, instructions: shell.CompiledInstructions, name: shell.AgentName, tools: shell.BoundTools);
            });

            await server.App.StartAsync();
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                string Url(string path) => server.App.Urls.Single() + path;

                // 1. Auto-paid claim <= $50 addressed directly to ReceiptAnalystAgent
                using (var resp = await http.PostAsJsonAsync(Url("/v1/ingress/ReceiptAnalystAgent/ReceiptSubmitted"), new
                {
                    sender = "Employee",
                    correlationId = "C-25",
                    envelopeId = "env-c25",
                    payload = new { claim_id = "C-25", raw_receipt = "Coffee $25" }
                }))
                {
                    resp.EnsureSuccessStatusCode();
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                    Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                }

                using (var stateDoc = JsonDocument.Parse(await http.GetStringAsync(Url("/v1/state/ExpenseGateActor/C-25"))))
                {
                    var fields = stateDoc.RootElement.GetProperty("fields");
                    Assert.True(fields.GetProperty("paid").GetBoolean());
                    Assert.Equal(25, fields.GetProperty("paid_usd").GetInt32());
                    Assert.Equal(1, stateDoc.RootElement.GetProperty("processedCount").GetInt32());
                }

                // Shared memory broker reflects the agent's staged proposal
                using (var memDoc = JsonDocument.Parse(await http.GetStringAsync(Url("/v1/memories/VendorPatterns"))))
                {
                    Assert.Contains(memDoc.RootElement.GetProperty("staged").EnumerateArray(),
                        e => e.GetProperty("entry").GetString() == "vendor:C-25:25");
                }

                // 2. Duplicate envelope replay deduplicates on ExpenseGateActor grain
                using (var replayResp = await http.PostAsJsonAsync(Url("/v1/ingress/ReceiptAnalystAgent/ReceiptSubmitted"), new
                {
                    sender = "Employee",
                    correlationId = "C-25",
                    envelopeId = "env-c25",
                    payload = new { claim_id = "C-25", raw_receipt = "Coffee $25" }
                }))
                {
                    replayResp.EnsureSuccessStatusCode();
                }

                using (var stateDoc = JsonDocument.Parse(await http.GetStringAsync(Url("/v1/state/ExpenseGateActor/C-25"))))
                {
                    Assert.Equal(1, stateDoc.RootElement.GetProperty("processedCount").GetInt32());
                }

                // 3. High-value claim > $50 parks FinanceLead approval in Orleans inbox, then completes on decide
                using (var highResp = await http.PostAsJsonAsync(Url("/v1/ingress/ReceiptAnalystAgent/ReceiptSubmitted"), new
                {
                    sender = "Employee",
                    correlationId = "C-500",
                    envelopeId = "env-c500",
                    payload = new { claim_id = "C-500", raw_receipt = "Flight $500" }
                }))
                {
                    highResp.EnsureSuccessStatusCode();
                }

                string requestId = "";
                await WaitUntilAsync(async () =>
                {
                    using var pendingDoc = JsonDocument.Parse(await http.GetStringAsync(Url("/v1/role-tasks/pending")));
                    var items = pendingDoc.RootElement.GetProperty("pending").EnumerateArray().ToList();
                    if (items.Count != 1) return false;
                    Assert.Equal("FinanceLead", items[0].GetProperty("roleName").GetString());
                    Assert.Equal("C-500", items[0].GetProperty("actorKey").GetString());
                    requestId = items[0].GetProperty("taskId").GetString()!;
                    return true;
                }, "FinanceLead role task to park");

                using (var decideResp = await http.PostAsJsonAsync(Url($"/v1/role-tasks/{requestId}/respond"), new
                {
                    response = new { approved = true },
                    principal = "cfo@company.com",
                    reason = "Approved"
                }))
                {
                    decideResp.EnsureSuccessStatusCode();
                }

                using (var stateDoc = JsonDocument.Parse(await http.GetStringAsync(Url("/v1/state/ExpenseGateActor/C-500"))))
                {
                    var fields = stateDoc.RootElement.GetProperty("fields");
                    Assert.True(fields.GetProperty("paid").GetBoolean());
                    Assert.Equal(500, fields.GetProperty("paid_usd").GetInt32());
                }

                // 4. Disallowed message type for agent returns 422
                using (var badMsg = await http.PostAsJsonAsync(Url("/v1/ingress/ReceiptAnalystAgent/ExpensePaid"), new
                {
                    sender = "Employee",
                    correlationId = "C-BAD",
                    payload = new { claim_id = "C-BAD", amount_usd = 10 }
                }))
                {
                    Assert.Equal(HttpStatusCode.UnprocessableEntity, badMsg.StatusCode);
                }

                // 5. Unknown target returns 404
                using (var unknown = await http.PostAsJsonAsync(Url("/v1/ingress/UnknownTarget/ReceiptSubmitted"), new
                {
                    sender = "Employee",
                    correlationId = "C-404",
                    payload = new { claim_id = "C-404", raw_receipt = "Test $5" }
                }))
                {
                    Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
                }
            }
            finally { await server.App.StopAsync(); }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task OrleansAppliance_ActorEmitToAgent_ContinuesFlowToDownstreamActorGrain()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"aorg-orleans-actor-agent-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var specPath = Path.Combine(directory, "chain.aorg");
        await File.WriteAllTextAsync(specPath, """
            org ActorAgentActor version "1.0.0" {
              msg RawItem(id: Id, note: Str)
              msg WorkItem(id: Id, note: Str)
              msg DoneItem(id: Id, score: Int)
              role OpsLead { sla: 1h on_timeout -> expire }

              actor IntakeActor keyed_by(id: Id) {
                state { seen: Bool = false }
                on r: RawItem from Client {
                  seen = true
                  emit WorkItem(r.id, r.note) -> TriageAgent
                }
              }

              agent TriageAgent {
                harness { model: tier("fast-llm"), max_turns: 2 }
                tools: []
                decisions: []
                receives: [WorkItem]
                emits: [DoneItem -> SinkActor]
                escalates_to: OpsLead
                directive: "Score the item and emit DoneItem."
              }

              actor SinkActor keyed_by(id: Id) {
                state { score: Int = 0 }
                on d: DoneItem from TriageAgent {
                  score = d.score
                }
              }
            }
            """);
        var bindingsPath = Path.Combine(directory, "bindings.toml");
        await File.WriteAllTextAsync(bindingsPath, """
            [models.tiers."fast-llm"]
            provider = "foundry"
            deployment = "mock-fast"
            """);

        try
        {
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath,
                BindingsPath = bindingsPath,
                ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
                ClusterMode = "orleans",
                OrleansUseLocalhost = true,
                Port = FreePort(),
                BindHost = "127.0.0.1",
                PodIp = "127.0.0.1",
                OrleansSiloPort = FreePort(),
                OrleansGatewayPort = FreePort()
            });

            server.Engine!.RegisterExternalAgent("TriageAgent", shell =>
            {
                var client = new DelegatingFakeChatClient(messages =>
                    messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any())
                        ? new ChatMessage(ChatRole.Assistant, "done")
                        : new ChatMessage(ChatRole.Assistant,
                        [
                            new FunctionCallContent("call_1", "emit_DoneItem_to_SinkActor", new Dictionary<string, object?>
                            {
                                ["id"] = "ITEM-1",
                                ["score"] = 42
                            })
                        ]));
                return new ChatClientAgent(client, instructions: shell.CompiledInstructions, name: shell.AgentName, tools: shell.BoundTools);
            });

            await server.App.StartAsync();
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                string Url(string path) => server.App.Urls.Single() + path;

                using var resp = await http.PostAsJsonAsync(Url("/v1/ingress/IntakeActor/RawItem"), new
                {
                    sender = "Client",
                    correlationId = "ITEM-1",
                    envelopeId = "env-item-1",
                    payload = new { id = "ITEM-1", note = "hello" }
                });
                resp.EnsureSuccessStatusCode();

                await WaitUntilAsync(async () =>
                {
                    using var sinkResp = await http.GetAsync(Url("/v1/state/SinkActor/ITEM-1"));
                    if (!sinkResp.IsSuccessStatusCode) return false;
                    using var sinkDoc = JsonDocument.Parse(await sinkResp.Content.ReadAsStringAsync());
                    return sinkDoc.RootElement.GetProperty("fields").GetProperty("score").GetInt32() == 42;
                }, "SinkActor::ITEM-1 score to reach 42");
            }
            finally { await server.App.StopAsync(); }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task OrleansAppliance_ActorToAgentSameKeyCallback_DoesNotDeadlock_AndFlushesCallbackOutbox()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"aorg-orleans-callback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var specPath = Path.Combine(directory, "callback.aorg");
        await File.WriteAllTextAsync(specPath, """
            org SameKeyCallback version "1.0.0" {
              msg Start(id: Id)
              msg Analyze(id: Id)
              msg Analyzed(id: Id, score: Int)
              msg Finished(id: Id, score: Int)
              role OpsLead { sla: 1h on_timeout -> expire }

              actor Coordinator keyed_by(id: Id) {
                state { started: Bool = false score: Int = 0 }
                on s: Start from Client {
                  started = true
                  emit Analyze(s.id) -> AnalystAgent
                }
                on a: Analyzed from AnalystAgent {
                  score = a.score
                  emit Finished(a.id, a.score) -> SinkActor
                }
              }

              agent AnalystAgent {
                harness { model: tier("fast-llm"), max_turns: 2 }
                tools: []
                decisions: []
                receives: [Analyze]
                emits: [Analyzed -> Coordinator]
                escalates_to: OpsLead
                directive: "Analyze and emit Analyzed back to Coordinator."
              }

              actor SinkActor keyed_by(id: Id) {
                state { final_score: Int = 0 }
                on f: Finished from Coordinator {
                  final_score = f.score
                }
              }
            }
            """);
        var bindingsPath = Path.Combine(directory, "bindings.toml");
        await File.WriteAllTextAsync(bindingsPath, """
            [models.tiers."fast-llm"]
            provider = "foundry"
            deployment = "mock-fast"
            """);

        try
        {
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath,
                BindingsPath = bindingsPath,
                ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
                ClusterMode = "orleans",
                OrleansUseLocalhost = true,
                Port = FreePort(),
                BindHost = "127.0.0.1",
                PodIp = "127.0.0.1",
                OrleansSiloPort = FreePort(),
                OrleansGatewayPort = FreePort()
            });

            server.Engine!.RegisterExternalAgent("AnalystAgent", shell =>
            {
                var client = new DelegatingFakeChatClient(messages =>
                    messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any())
                        ? new ChatMessage(ChatRole.Assistant, "done")
                        : new ChatMessage(ChatRole.Assistant,
                        [
                            new FunctionCallContent("call_1", "emit_Analyzed_to_Coordinator", new Dictionary<string, object?>
                            {
                                ["id"] = "CB-1",
                                ["score"] = 99
                            })
                        ]));
                return new ChatClientAgent(client, instructions: shell.CompiledInstructions, name: shell.AgentName, tools: shell.BoundTools);
            });

            await server.App.StartAsync();
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                string Url(string path) => server.App.Urls.Single() + path;

                using var resp = await http.PostAsJsonAsync(Url("/v1/ingress/Coordinator/Start"), new
                {
                    sender = "Client",
                    correlationId = "CB-1",
                    envelopeId = "env-cb-1",
                    payload = new { id = "CB-1" }
                });
                resp.EnsureSuccessStatusCode();

                await WaitUntilAsync(async () =>
                {
                    using var coordResp = await http.GetAsync(Url("/v1/state/Coordinator/CB-1"));
                    using var sinkResp = await http.GetAsync(Url("/v1/state/SinkActor/CB-1"));
                    if (!coordResp.IsSuccessStatusCode || !sinkResp.IsSuccessStatusCode) return false;
                    using var coordDoc = JsonDocument.Parse(await coordResp.Content.ReadAsStringAsync());
                    using var sinkDoc = JsonDocument.Parse(await sinkResp.Content.ReadAsStringAsync());
                    return coordDoc.RootElement.GetProperty("fields").GetProperty("started").GetBoolean()
                        && coordDoc.RootElement.GetProperty("fields").GetProperty("score").GetInt32() == 99
                        && sinkDoc.RootElement.GetProperty("fields").GetProperty("final_score").GetInt32() == 99;
                }, "Coordinator and SinkActor callback states to converge");
            }
            finally { await server.App.StopAsync(); }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task OrleansAppliance_AgentEmitToStatelessActor_RoutesThroughOrleans_AndNormalizesAclDenialTo422()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"aorg-orleans-stateless-acl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var specPath = Path.Combine(directory, "stateless_acl.aorg");
        await File.WriteAllTextAsync(specPath, """
            org StatelessAndAcl version "1.0.0" {
              msg Trigger(id: Id)
              msg CheckApproval(id: Id)
              msg Restricted(id: Id)
              role_task ApproveCheck(id: Id) { prompt: "Approve?" response { approved: Bool } authorizes when approved }
              role Reviewer { sla: 1h on_timeout -> expire }

              agent IntakeAgent {
                harness { model: tier("fast-llm"), max_turns: 2 }
                tools: []
                decisions: []
                receives: [Trigger]
                emits: [CheckApproval -> GateWorker, Restricted -> StrictActor]
                escalates_to: Reviewer
                directive: "Forward to stateless gate or strict actor."
              }

              stateless actor GateWorker {
                on c: CheckApproval from IntakeAgent {
                  assign ApproveCheck(c.id) -> {Reviewer} on_hash c.id
                }
              }

              actor StrictActor keyed_by(id: Id) {
                state { count: Int = 0 }
                on r: Restricted from TrustedCaller {
                  count = count + 1
                }
              }
            }
            """);
        var bindingsPath = Path.Combine(directory, "bindings.toml");
        await File.WriteAllTextAsync(bindingsPath, """
            [models.tiers."fast-llm"]
            provider = "foundry"
            deployment = "mock-fast"
            """);

        try
        {
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath,
                BindingsPath = bindingsPath,
                RoleTaskModeOverride = "deferred",
                ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
                ClusterMode = "orleans",
                OrleansUseLocalhost = true,
                Port = FreePort(),
                BindHost = "127.0.0.1",
                PodIp = "127.0.0.1",
                OrleansSiloPort = FreePort(),
                OrleansGatewayPort = FreePort()
            });

            server.Engine!.RegisterExternalAgent("IntakeAgent", shell =>
            {
                var client = new DelegatingFakeChatClient(messages =>
                {
                    if (messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any()))
                        return new ChatMessage(ChatRole.Assistant, "done");
                    var prompt = messages.Last(m => m.Role == ChatRole.User).Text ?? "";
                    var emitRestricted = prompt.Contains("DENY-1", StringComparison.Ordinal);
                    return new ChatMessage(ChatRole.Assistant,
                    [
                        new FunctionCallContent("call_1",
                            emitRestricted ? "emit_Restricted_to_StrictActor" : "emit_CheckApproval_to_GateWorker",
                            new Dictionary<string, object?> { ["id"] = emitRestricted ? "DENY-1" : "STATELESS-1" })
                    ]);
                });
                return new ChatClientAgent(client, instructions: shell.CompiledInstructions, name: shell.AgentName, tools: shell.BoundTools);
            });

            await server.App.StartAsync();
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                string Url(string path) => server.App.Urls.Single() + path;

                // 1. Agent emit to stateless actor must route through Orleans and park in Orleans deferred inbox
                using (var resp = await http.PostAsJsonAsync(Url("/v1/ingress/IntakeAgent/Trigger"), new
                {
                    sender = "Client",
                    correlationId = "STATELESS-1",
                    envelopeId = "env-sl-1",
                    payload = new { id = "STATELESS-1" }
                }))
                {
                    resp.EnsureSuccessStatusCode();
                }

                using (var pendingDoc = JsonDocument.Parse(await http.GetStringAsync(Url("/v1/role-tasks/pending"))))
                {
                    var gate = Assert.Single(pendingDoc.RootElement.GetProperty("pending").EnumerateArray());
                    Assert.Equal("GateWorker", gate.GetProperty("actorName").GetString());
                    Assert.Equal("Reviewer", gate.GetProperty("roleName").GetString());
                }

                // 2. Agent emit to actor denying that agent as a source must return 422, not 500
                using (var aclResp = await http.PostAsJsonAsync(Url("/v1/ingress/IntakeAgent/Trigger"), new
                {
                    sender = "Client",
                    correlationId = "DENY-1",
                    envelopeId = "env-deny-1",
                    payload = new { id = "DENY-1" }
                }))
                {
                    Assert.Equal(HttpStatusCode.UnprocessableEntity, aclResp.StatusCode);
                }
            }
            finally { await server.App.StopAsync(); }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
