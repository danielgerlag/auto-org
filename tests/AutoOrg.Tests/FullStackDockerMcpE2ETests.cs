using System.Text.Json;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Persistence.AzureStorage;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Telemetry.Otlp;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenTelemetry.Trace;
using Xunit;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public sealed class FullStackDockerMcpE2ETests
{
    // The committed infra bundles are unsigned; StrictFormal accepts them by re-proving them on load.
    private static readonly ProofTrustOptions ReverifyTrust = ProofTrustOptions.None.WithReverification();

    private const string AzuriteConn =
        "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;" +
        "AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;" +
        "BlobEndpoint=http://127.0.0.1:11000/devstoreaccount1;" +
        "QueueEndpoint=http://127.0.0.1:11001/devstoreaccount1;" +
        "TableEndpoint=http://127.0.0.1:11002/devstoreaccount1;";

    private const string PostgresConn = "Host=127.0.0.1;Port=15432;Database=autoorg;Username=autoorg;Password=autoorg";
    private const string JaegerOtlpHttp = "http://127.0.0.1:14318";
    private const string JaegerApiBase = "http://127.0.0.1:16686";
    private const string McpHttpBase = "http://127.0.0.1:18120";

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate AutoOrg.slnx");
    }

    [Fact]
    public async Task FullStack_Docker_StdioMcp_HttpMcp_Azurite_Postgres_Jaeger_And_Replay()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_RUN_EMULATORS") != "1")
            return;

        AzureStoragePersistence.Register();
        PostgresPersistence.Register();

        var repoRoot = FindRepoRoot();
        var bundlePath = Path.Combine(repoRoot, "infra", "e2e", "full-stack.orgir.json");
        Assert.True(File.Exists(bundlePath), $"Missing compiled bundle: {bundlePath}");

        var bundle = OrgBundle.FromManifestJson(await File.ReadAllTextAsync(bundlePath), ProofPolicy.StrictFormal, ReverifyTrust);
        var runId = Guid.NewGuid().ToString("N")[..8];
        var svcName = $"autoorg-fullstack-dotnet-{runId}";
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-fullstack-net-{runId}");
        Directory.CreateDirectory(tmpDir);

        try
        {
            var replayPath = Path.Combine(tmpDir, "dotnet-fullstack.jsonl");
            var tomlPath = Path.Combine(tmpDir, "aorg.fullstack.toml");
            await File.WriteAllTextAsync(tomlPath, $"""
                [actors]
                backend = "postgres"
                connection_string = "{PostgresConn}"

                [threads]
                backend = "postgres"
                connection_string = "{PostgresConn}"
                ttl_hours = 1.0

                [memories.OrderNotes]
                backend = "azure_table"
                connection_string = "{AzuriteConn}"
                table = "FsNotes{runId}"

                [memories.OrderContracts]
                backend = "azure_blob"
                connection_string = "{AzuriteConn}"
                container = "fscontracts-{runId}"

                [memories.ComplianceKB]
                backend = "postgres_pgvector"
                connection_string = "{PostgresConn}"
                dimensions = 64

                [memories.SettlementAudit]
                backend = "postgres_log"
                connection_string = "{PostgresConn}"

                [tools.CatalogMcp]
                backend = "mcp"
                transport = "stdio"
                command = "docker"
                args = ["exec", "-i", "autoorg-e2e-mcp-stdio", "python3", "/app/stdio_mcp_server.py"]

                [tools.SettlementMcp]
                backend = "mcp"
                transport = "http"
                url = "{McpHttpBase}/mcp"

                [telemetry]
                otlp_endpoint = "{JaegerOtlpHttp}"
                service_name = "{svcName}"
                replay_log = "dotnet-fullstack.jsonl"
                """);

            var cfg = OrgRuntimeConfig.FromBindingsFile(tomlPath, bundle.Spec);
            using var tracerProvider = AutoOrgOtlpTelemetry.StartFromBindings(cfg.TelemetryBinding);
            Assert.NotNull(tracerProvider);

            var blockedId = $"BLK-NET-{runId}";
            var smallId = $"SM-NET-{runId}";
            var entId = $"ENT-NET-{runId}";

            await using (var engine = new OrgFabricEngine(bundle, ProofPolicy.StrictFormal, cfg, [], new AutoRespondRoleTaskHandler(principal: "mgr@acme.test"), proofTrust: ReverifyTrust))
            {
                // Exercise Azurite Table KV + Blob Artifact + Postgres pgvector
                engine.Memory.SeedKeyValue("OrderNotes", $"note/{runId}", "azurite-table-ok");
                engine.Memory.SeedKeyValue("OrderNotes", $"note_{runId}", "distinct-key-no-collision");
                Assert.Equal(2, engine.Memory.PeekCanonical("OrderNotes").Count);

                engine.Memory.SeedCanonical("OrderContracts", $"Master Services Agreement {runId}");
                engine.Memory.GetSharedBackend("OrderContracts").Propose("staged-addendum", "legal-agent");
                Assert.Equal(1, engine.Memory.CurateStagedProposals("curator", "OrderContracts"));
                Assert.Equal(2, engine.Memory.PeekCanonical("OrderContracts").Count);

                engine.Memory.SeedCanonical("ComplianceKB", "SOC2 audit logging retention policy", "blocked SKU export compliance rules");
                var hits = engine.Memory.GetSharedBackend("ComplianceKB").Query("export compliance", topK: 1);
                Assert.Single(hits);
                Assert.Contains("export compliance", hits[0]);

                // 1. Blocked SKU via Dockerized stdio MCP -> rejected, never hits HTTP MCP
                await engine.SubmitExternalAsync(blockedId, "Client", "OrderActor", "PlaceOrder",
                    new() { ["order_id"] = blockedId, ["sku"] = "RESTRICTED-SKU", ["amount_usd"] = 50 }, envelopeId: $"e-{blockedId}");

                // 2. Small standard order ($50) -> stdio MCP ("standard") -> AutoSettle -> Dockerized HTTP MCP!
                await engine.SubmitExternalAsync(smallId, "Client", "OrderActor", "PlaceOrder",
                    new() { ["order_id"] = smallId, ["sku"] = "PRO-SEAT", ["amount_usd"] = 50 }, envelopeId: $"e-{smallId}");

                // 3. Enterprise order ($250) -> stdio MCP ("enterprise") -> Manager gate -> Dockerized HTTP MCP!
                await engine.SubmitExternalAsync(entId, "Client", "OrderActor", "PlaceOrder",
                    new() { ["order_id"] = entId, ["sku"] = "ENT-CLUSTER", ["amount_usd"] = 250 }, envelopeId: $"e-{entId}");

                var outs = engine.GetExternalOutputs();
                Assert.Equal("Rejected", outs.Single(o => o.CorrelationId == blockedId).Payload["status"]);
                Assert.Equal("AutoSettled", outs.Single(o => o.CorrelationId == smallId).Payload["status"]);
                Assert.Equal("ApprovedAndSettled", outs.Single(o => o.CorrelationId == entId).Payload["status"]);

                var audit = (PostgresHashLogMemoryBackend)engine.Memory.GetSharedBackend("SettlementAudit");
                Assert.True(audit.VerifyHashChain());
            }

            // Verify HTTP MCP container actually recorded smallId & entId and NEVER recorded blockedId!
            using var http = new HttpClient();
            var mcpStateJson = await http.GetStringAsync($"{McpHttpBase}/state");
            using (var mcpDoc = JsonDocument.Parse(mcpStateJson))
            {
                var settledIds = mcpDoc.RootElement.GetProperty("settlements").EnumerateArray()
                    .Select(x => x.GetProperty("order_id").GetString())
                    .ToHashSet();
                Assert.DoesNotContain(blockedId, settledIds);
                Assert.Contains(smallId, settledIds);
                Assert.Contains(entId, settledIds);
            }

            // Verify fresh engine hydrates Postgres actor states and deduplicates replay of smallId!
            await using (var engine2 = new OrgFabricEngine(bundle, ProofPolicy.StrictFormal, cfg, [], new AutoRespondRoleTaskHandler(), proofTrust: ReverifyTrust))
            {
                var st = engine2.GetActorState("OrderActor", entId);
                Assert.NotNull(st);
                Assert.Equal(true, st!["settled"]);
                await engine2.SubmitExternalAsync(smallId, "Client", "OrderActor", "PlaceOrder",
                    new() { ["order_id"] = smallId, ["sku"] = "PRO-SEAT", ["amount_usd"] = 50 }, envelopeId: $"e-{smallId}");
                Assert.Contains(engine2.FlightLog, f => f.EventKind == "ACTOR_DEDUP");
            }

            // Verify W3C spans landed in live Jaeger!
            tracerProvider!.ForceFlush(5000);
            var spanNames = new HashSet<string>();
            for (int attempt = 0; attempt < 25; attempt++)
            {
                var body = await http.GetStringAsync($"{JaegerApiBase}/api/traces?service={svcName}&limit=20");
                using var doc = JsonDocument.Parse(body);
                foreach (var tr in doc.RootElement.GetProperty("data").EnumerateArray())
                    foreach (var sp in tr.GetProperty("spans").EnumerateArray())
                        if (sp.GetProperty("operationName").GetString() is { } op) spanNames.Add(op);
                if (spanNames.Contains("org.turn") && spanNames.Contains("org.human_gate") && spanNames.Contains("org.outbox"))
                    break;
                await Task.Delay(250);
            }
            Assert.Contains("org.turn", spanNames);
            Assert.Contains("org.human_gate", spanNames);
            Assert.Contains("org.outbox", spanNames);

            // Offline deterministic `aorg replay` on the recorded JSONL trace!
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var rc = await AorgCliRunner.RunAsync(["replay", bundlePath, replayPath], stdout, stderr);
            Assert.Equal(0, rc);
            Assert.Contains("0 invariant violations", stdout.ToString());
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    /// <summary>
    /// Deterministic IChatClient plugged into a real Microsoft Agent Framework `ChatClientAgent`
    /// so MAF's real `FunctionInvokingChatClient`, `OrgHarnessEnforcingChatClient`, `AgentSession`
    /// serialization (`PostgresAgentThreadStore`), Dockerized stdio MCP tool calls, Azurite private
    /// memory writes, and Postgres pgvector proposals all execute end-to-end without flaky LLM output.
    /// </summary>
    private sealed class DeterministicTriageChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            var list = messages.ToList();
            // Extract inbound order fields from the user message JSON
            string orderId = "", sku = "";
            int amount = 0;
            foreach (var m in list.Where(x => x.Role == ChatRole.User))
            {
                var txt = m.Text ?? "";
                var idx = txt.IndexOf('{');
                if (idx >= 0)
                {
                    using var doc = JsonDocument.Parse(txt[idx..]);
                    orderId = doc.RootElement.GetProperty("order_id").GetString() ?? "";
                    sku = doc.RootElement.GetProperty("sku").GetString() ?? "";
                    amount = doc.RootElement.GetProperty("amount_usd").GetInt32();
                }
            }

            // Look for tool results already in the conversation
            string? catalogTier = null;
            bool wrotePrivate = false;
            bool proposedKb = false;
            bool emitted = false;
            foreach (var m in list)
            {
                foreach (var c in m.Contents)
                {
                    if (c is FunctionCallContent fc)
                    {
                        if (fc.Name == "private_write_triage_notes") wrotePrivate = true;
                        if (fc.Name == "propose_memory_ComplianceKB") proposedKb = true;
                        if (fc.Name == "emit_TriageDecision_to_SettlementActor") emitted = true;
                    }
                    else if (c is FunctionResultContent fr && fr.CallId == "call-catalog")
                    {
                        catalogTier = fr.Result?.ToString()?.Trim();
                    }
                }
            }

            ChatMessage reply;
            if (catalogTier is null)
            {
                reply = new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("call-catalog", "CatalogMcp_lookup_catalog", new Dictionary<string, object?> { ["sku"] = sku })
                ]);
            }
            else if (!wrotePrivate)
            {
                reply = new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("call-priv", "private_write_triage_notes", new Dictionary<string, object?>
                    {
                        ["key"] = orderId,
                        ["value"] = $"triaged {sku} as {catalogTier}"
                    })
                ]);
            }
            else if (!proposedKb)
            {
                reply = new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("call-prop", "propose_memory_ComplianceKB", new Dictionary<string, object?>
                    {
                        ["entry"] = $"Verified {sku} resolves to tier={catalogTier}"
                    })
                ]);
            }
            else if (!emitted)
            {
                reply = new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("call-emit", "emit_TriageDecision_to_SettlementActor", new Dictionary<string, object?>
                    {
                        ["order_id"] = orderId,
                        ["sku"] = sku,
                        ["tier"] = catalogTier,
                        ["amount_usd"] = amount
                    })
                ]);
            }
            else
            {
                reply = new ChatMessage(ChatRole.Assistant, $"Completed triage for {orderId} ({sku} => {catalogTier}).");
            }

            return Task.FromResult(new ChatResponse(reply) { Usage = new UsageDetails { InputTokenCount = 42, OutputTokenCount = 18 } });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task FullStack_MafChatClientAgent_DockerStdioHttpMcp_PostgresThreads_Azurite_Jaeger_And_Replay()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_RUN_EMULATORS") != "1")
            return;

        AzureStoragePersistence.Register();
        PostgresPersistence.Register();

        var repoRoot = FindRepoRoot();
        var bundlePath = Path.Combine(repoRoot, "infra", "e2e", "maf-agent-mcp.orgir.json");
        Assert.True(File.Exists(bundlePath), $"Missing compiled bundle: {bundlePath}");

        var bundle = OrgBundle.FromManifestJson(await File.ReadAllTextAsync(bundlePath), ProofPolicy.StrictFormal, ReverifyTrust);
        var runId = Guid.NewGuid().ToString("N")[..8];
        var svcName = $"autoorg-maf-agent-{runId}";
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-maf-agent-{runId}");
        Directory.CreateDirectory(tmpDir);

        try
        {
            var replayPath = Path.Combine(tmpDir, "maf-agent-fullstack.jsonl");
            var tomlPath = Path.Combine(tmpDir, "aorg.maf-agent.toml");
            await File.WriteAllTextAsync(tomlPath, $"""
                [models.tiers."triage-llm"]
                provider = "foundry"
                deployment = "deterministic-maf-test"

                [actors]
                backend = "postgres"
                connection_string = "{PostgresConn}"

                [threads]
                backend = "postgres"
                connection_string = "{PostgresConn}"
                ttl_hours = 1.0

                [memories."TriageAgent.triage_notes"]
                backend = "azure_table"
                connection_string = "{AzuriteConn}"
                table = "MafPriv{runId}"

                [memories.OrderContracts]
                backend = "azure_blob"
                connection_string = "{AzuriteConn}"
                container = "mafcontracts-{runId}"

                [memories.ComplianceKB]
                backend = "postgres_pgvector"
                connection_string = "{PostgresConn}"
                dimensions = 64

                [memories.SettlementAudit]
                backend = "postgres_log"
                connection_string = "{PostgresConn}"

                [tools.CatalogMcp]
                backend = "mcp"
                transport = "stdio"
                command = "docker"
                args = ["exec", "-i", "autoorg-e2e-mcp-stdio", "python3", "/app/stdio_mcp_server.py"]

                [tools.SettlementMcp]
                backend = "mcp"
                transport = "http"
                url = "{McpHttpBase}/mcp"

                [telemetry]
                otlp_endpoint = "{JaegerOtlpHttp}"
                service_name = "{svcName}"
                replay_log = "maf-agent-fullstack.jsonl"
                """);

            var cfg = OrgRuntimeConfig.FromBindingsFile(tomlPath, bundle.Spec);
            using var tracerProvider = AutoOrgOtlpTelemetry.StartFromBindings(cfg.TelemetryBinding);
            Assert.NotNull(tracerProvider);

            var blockedId = $"MAF-BLK-{runId}";
            var entId = $"MAF-ENT-{runId}";

            void WireMafTriageAgent(OrgFabricEngine eng)
            {
                eng.RegisterExternalAgent("TriageAgent", shell =>
                {
                    // Ensure static capability jail excluded SettlementMcp from the MAF agent's BoundTools!
                    Assert.DoesNotContain(shell.BoundTools, t => t.Name.Contains("SettlementMcp", StringComparison.OrdinalIgnoreCase));
                    Assert.Contains(shell.BoundTools, t => t.Name == "CatalogMcp_lookup_catalog");

                    IChatClient guarded = new OrgHarnessEnforcingChatClient(
                        new DeterministicTriageChatClient(), shell.AgentName, shell.MaxTurns, 50_000);
                    return new ChatClientAgent(
                        chatClient: guarded,
                        instructions: shell.CompiledInstructions,
                        name: shell.AgentName,
                        description: "E2E MAF TriageAgent",
                        tools: shell.BoundTools);
                });
            }

            await using (var engine = new OrgFabricEngine(bundle, ProofPolicy.StrictFormal, cfg, [], new AutoRespondRoleTaskHandler(principal: "mgr@maf.test"), proofTrust: ReverifyTrust))
            {
                WireMafTriageAgent(engine);
                engine.Memory.SeedCanonical("OrderContracts", $"MAF MSA {runId}");

                // 1. Blocked SKU: MAF ChatClientAgent calls Dockerized stdio MCP -> "blocked" -> SettlementActor rejects (no HTTP MCP call)
                await engine.SubmitExternalAsync(blockedId, "Client", "IntakeActor", "InboundOrder",
                    new() { ["order_id"] = blockedId, ["sku"] = "RESTRICTED-SKU", ["amount_usd"] = 50 });

                // 2. Enterprise SKU ($250): MAF ChatClientAgent calls Dockerized stdio MCP -> writes Azurite private memory
                //    -> proposes to Postgres pgvector quarantine -> emits to SettlementActor -> Manager gate -> Dockerized HTTP MCP!
                await engine.SubmitExternalAsync(entId, "Client", "IntakeActor", "InboundOrder",
                    new() { ["order_id"] = entId, ["sku"] = "ENT-CLUSTER", ["amount_usd"] = 250 });

                var outs = engine.GetExternalOutputs();
                Assert.Equal("Rejected", outs.Single(o => o.CorrelationId == blockedId).Payload["status"]);
                Assert.Equal("ApprovedAndSettled", outs.Single(o => o.CorrelationId == entId).Payload["status"]);

                // Verify Azurite Table private memory persisted TriageAgent's notes
                var privEntries = engine.Memory.ReadPrivate("TriageAgent", "TriageAgent", "triage_notes");
                Assert.Contains(privEntries, e => e.Contains(entId) && e.Contains("enterprise"));

                // Verify Postgres pgvector quarantine received proposals and curates cleanly
                Assert.True(engine.Memory.PeekStaged("ComplianceKB").Count >= 2);
                Assert.True(engine.Memory.CurateStagedProposals("curator", "ComplianceKB") >= 2);

                // Verify Postgres SHA-256 hash-chained audit log
                var audit = (PostgresHashLogMemoryBackend)engine.Memory.GetSharedBackend("SettlementAudit");
                Assert.True(audit.VerifyHashChain());
            }

            // Restart a fresh MAF OrgFabricEngine -> verify serialized MAF AgentSession thread persisted in Postgres!
            await using (var engine2 = new OrgFabricEngine(bundle, ProofPolicy.StrictFormal, cfg, [], new AutoRespondRoleTaskHandler(), proofTrust: ReverifyTrust))
            {
                Assert.Contains(entId, engine2.Threads.ListThreadKeys("TriageAgent"));
                Assert.NotNull(await engine2.Threads.LoadAsync("TriageAgent", entId));
                var st = engine2.GetActorState("SettlementActor", entId);
                Assert.NotNull(st);
                Assert.Equal(true, st!["settled"]);
            }

            // Verify Dockerized HTTP MCP server recorded entId and NEVER recorded blockedId!
            using var http = new HttpClient();
            var mcpStateJson = await http.GetStringAsync($"{McpHttpBase}/state");
            using (var mcpDoc = JsonDocument.Parse(mcpStateJson))
            {
                var settledIds = mcpDoc.RootElement.GetProperty("settlements").EnumerateArray()
                    .Select(x => x.GetProperty("order_id").GetString())
                    .ToHashSet();
                Assert.DoesNotContain(blockedId, settledIds);
                Assert.Contains(entId, settledIds);
            }

            // Verify ALL 4 W3C span types (including org.agent!) landed in live Jaeger!
            tracerProvider!.ForceFlush(5000);
            var spanNames = new HashSet<string>();
            for (int attempt = 0; attempt < 25; attempt++)
            {
                var body = await http.GetStringAsync($"{JaegerApiBase}/api/traces?service={svcName}&limit=20");
                using var doc = JsonDocument.Parse(body);
                foreach (var tr in doc.RootElement.GetProperty("data").EnumerateArray())
                    foreach (var sp in tr.GetProperty("spans").EnumerateArray())
                        if (sp.GetProperty("operationName").GetString() is { } op) spanNames.Add(op);
                if (new[] { "org.agent", "org.turn", "org.human_gate", "org.outbox" }.All(spanNames.Contains))
                    break;
                await Task.Delay(250);
            }
            Assert.Contains("org.agent", spanNames);
            Assert.Contains("org.turn", spanNames);
            Assert.Contains("org.human_gate", spanNames);
            Assert.Contains("org.outbox", spanNames);

            // Offline deterministic `aorg replay` on the recorded MAF JSONL trace!
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var rc = await AorgCliRunner.RunAsync(["replay", bundlePath, replayPath], stdout, stderr);
            Assert.Equal(0, rc);
            Assert.Contains("0 invariant violations", stdout.ToString());
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}
