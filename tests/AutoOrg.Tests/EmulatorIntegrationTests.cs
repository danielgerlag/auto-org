using System.Text.Json;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Persistence.AzureStorage;
using AutoOrg.Persistence.Cosmos;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Telemetry.Otlp;
using AutoOrg.Verify;
using OpenTelemetry.Trace;
using Xunit;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public sealed class EmulatorIntegrationTests
{
    private const string AzuriteConn =
        "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;" +
        "AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;" +
        "BlobEndpoint=http://127.0.0.1:11000/devstoreaccount1;" +
        "QueueEndpoint=http://127.0.0.1:11001/devstoreaccount1;" +
        "TableEndpoint=http://127.0.0.1:11002/devstoreaccount1;";

    private const string PostgresConn = "Host=127.0.0.1;Port=15432;Database=autoorg;Username=autoorg;Password=autoorg";
    private const string JaegerOtlpHttp = "http://127.0.0.1:14318";
    private const string JaegerApiBase = "http://127.0.0.1:16686";

    private const string CloudSpec = """
        org CloudDemo version "0.1.0" {
          msg SubmitOrder(order_id: Id, amount_usd: Int)
          msg OrderDone(order_id: Id, amount_usd: Int)
          role_task ApproveOrder(order_id: Id, amount_usd: Int) {
            prompt: "Approve high-value order?"
            response { approved: Bool }
            authorizes when approved
          }

          tool PayoutApi {
            effect: external_irreversible
            op pay(order_id: Id, amount_usd: Int) -> Str
          }

          memory Notes   : kv       { classification: Internal }
          memory Docs    : artifact { classification: Internal }
          memory Vectors : semantic { classification: Internal }
          memory Audit   : log      { classification: Confidential }

          memory_group AuditGroup {
            Audit: read | append
          }

          role Manager { sla: 4h on_timeout -> expire }

          actor OrderActor keyed_by(order_id: Id) {
            memory_groups: [AuditGroup]
            state {
              amount: Int = 0
              paid: Bool = false
              approvals: Set<Role> = {}
            }

            on s: SubmitOrder from Client {
              require !paid && amount == 0
              amount = s.amount_usd
              if s.amount_usd > 100 {
                assign ApproveOrder(order_id, s.amount_usd) -> {Manager} on_hash order_id
              } else {
                paid = true
                call PayoutApi.pay(order_id, s.amount_usd)
                append Audit(order_id)
                emit OrderDone(order_id, s.amount_usd) -> External
              }
            }

            on a: ApproveOrder from Manager {
              require !paid && amount > 100 && a.approved
              approvals += a.role
              paid = true
              call PayoutApi.pay(order_id, amount)
              append Audit(order_id)
              emit OrderDone(order_id, amount) -> External
            }
          }

          verify CloudProof {
            bounds { Id: {"O1"} amount_usd: {50, 200} MaxMailboxes: {4} MaxAgentSteps: {0} }
            world_emit Client : SubmitOrder -> OrderActor
            invariant HighRequiresManager:
              always forall o in OrderActor:
                (o.paid && o.amount > 100) implies (Manager in o.approvals)
          }
        }
        """;

    private sealed class RecordingPayoutTool(bool failOnce = false) : IOrgToolAdapter
    {
        public string ToolName => "PayoutApi";
        public List<(string Key, int Amount)> Calls { get; } = [];
        private bool _fail = failOnce;

        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            if (_fail)
            {
                _fail = false;
                throw new IOException("Simulated crash during outbox flush");
            }
            Calls.Add((ctx.IdempotencyKey ?? "", Convert.ToInt32(args["amount_usd"])));
            return Task.FromResult<object?>("paid");
        }
    }

    private static OrgBundle BuildBundle()
    {
        var spec = AorgParser.Parse(CloudSpec);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed);
        return OrgBundle.Build(spec, CloudSpec, new ProofAttestation(
            "dev_bfs", true, rep.ExploredStates, rep.TransitionsExplored, ["HighRequiresManager"], "test"));
    }

    [Fact]
    public async Task ThreadTtl_And_EnvExpansion_And_JsonlReplay_WorkOffline()
    {
        Environment.SetEnvironmentVariable("AUTOORG_TEST_SVC", "unit-replay-svc");
        try
        {
            var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-replay-unit-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            try
            {
                var tomlPath = Path.Combine(tmpDir, "aorg.dev.toml");
                var replayPath = Path.Combine(tmpDir, "flight.jsonl");
                var bundlePath = Path.Combine(tmpDir, "cloud.orgir.json");

                await File.WriteAllTextAsync(tomlPath, """
                    [threads]
                    backend = "json_dir"
                    path = "threads"
                    ttl_hours = 0.0005

                    [telemetry]
                    service_name = "${AUTOORG_TEST_SVC}"
                    replay_log = "flight.jsonl"
                    """);

                var bundle = BuildBundle();
                await File.WriteAllTextAsync(bundlePath, bundle.ToManifestJson());
                var cfg = OrgRuntimeConfig.FromBindingsFile(tomlPath, bundle.Spec);
                Assert.Equal("unit-replay-svc", cfg.TelemetryBinding?.ServiceName);

                var payout = new RecordingPayoutTool();
                await using (var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [payout], new AutoRespondRoleTaskHandler()))
                {
                    await engine.SubmitExternalAsync("O-200", "Client", "OrderActor", "SubmitOrder",
                        new() { ["order_id"] = "O-200", ["amount_usd"] = 200 });
                    Assert.Single(payout.Calls);

                    // Verify thread TTL expiry (0.0005h = 1.8s)
                    await engine.Threads.SaveAsync("DemoAgent", "k1", JsonSerializer.SerializeToElement(new { turn = 1 }));
                    Assert.NotNull(await engine.Threads.LoadAsync("DemoAgent", "k1"));
                    await Task.Delay(2500);
                    Assert.Null(await engine.Threads.LoadAsync("DemoAgent", "k1"));
                }

                // Replay the recorded JSONL trace offline through `aorg replay`!
                Assert.True(File.Exists(replayPath));
                var lines = (await File.ReadAllLinesAsync(replayPath)).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
                Assert.True(lines.Count >= 2);

                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                var exit = await AorgCliRunner.RunAsync(["replay", bundlePath, replayPath], stdout, stderr);
                Assert.Equal(0, exit);
                Assert.Contains("0 invariant violations", stdout.ToString());
            }
            finally
            {
                if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOORG_TEST_SVC", null);
        }
    }

    [Fact]
    public async Task Emulators_Azurite_Postgres_Jaeger_And_Replay_EndToEnd()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_RUN_EMULATORS") != "1")
            return;

        AzureStoragePersistence.Register();
        PostgresPersistence.Register();

        var runId = Guid.NewGuid().ToString("N")[..8];
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-emu-{runId}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var bundle = BuildBundle();
            var bundlePath = Path.Combine(tmpDir, "cloud.orgir.json");
            await File.WriteAllTextAsync(bundlePath, bundle.ToManifestJson());

            // 1. Azurite Blob + Table (memories + durable actor outbox crash recovery + thread TTL)
            var azToml = Path.Combine(tmpDir, "aorg.azurite.toml");
            await File.WriteAllTextAsync(azToml, $"""
                [actors]
                backend = "azure_table"
                connection_string = "{AzuriteConn}"
                table = "Actors{runId}"

                [threads]
                backend = "azure_table"
                connection_string = "{AzuriteConn}"
                table = "Threads{runId}"
                ttl_hours = 0.0005

                [memories.Notes]
                backend = "azure_table"
                connection_string = "{AzuriteConn}"
                table = "Notes{runId}"

                [memories.Docs]
                backend = "azure_blob"
                connection_string = "{AzuriteConn}"
                container = "docs-{runId}"

                [memories.Audit]
                backend = "azure_table"
                connection_string = "{AzuriteConn}"
                table = "Audit{runId}"
                """);

            var azCfg = OrgRuntimeConfig.FromBindingsFile(azToml, bundle.Spec);
            var flakyAz = new RecordingPayoutTool(failOnce: true);
            await using (var eng1 = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, azCfg, [flakyAz], new AutoRespondRoleTaskHandler()))
            {
                eng1.Memory.SeedKeyValue("Notes", "k1", "azurite-kv-ok");
                eng1.Memory.SeedCanonical("Docs", "content-addressed-blob-doc");
                eng1.Memory.GetSharedBackend("Docs").Propose("staged-doc", "agent");
                Assert.Equal(1, eng1.Memory.CurateStagedProposals("curator", "Docs"));

                await eng1.Threads.SaveAsync("AgentA", "th1", JsonSerializer.SerializeToElement(new { ok = true }));
                Assert.NotNull(await eng1.Threads.LoadAsync("AgentA", "th1"));
                await Task.Delay(2500);
                Assert.Null(await eng1.Threads.LoadAsync("AgentA", "th1"));

                await Assert.ThrowsAsync<IOException>(() =>
                    eng1.SubmitExternalAsync($"AZ-{runId}", "Client", "OrderActor", "SubmitOrder",
                        new() { ["order_id"] = $"AZ-{runId}", ["amount_usd"] = 50 }, envelopeId: $"env-az-{runId}"));
            }

            var healthyAz = new RecordingPayoutTool();
            await using (var eng2 = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, azCfg, [healthyAz], new AutoRespondRoleTaskHandler()))
            {
                Assert.Contains("k1=azurite-kv-ok", eng2.Memory.PeekCanonical("Notes"));
                Assert.True(eng2.Memory.PeekCanonical("Docs").Count >= 2);
                var rec = await eng2.RecoverPendingOutboxesAsync();
                Assert.True(rec >= 2);
                Assert.Single(healthyAz.Calls);
                Assert.Equal(50, healthyAz.Calls[0].Amount);
            }

            // 2. PostgreSQL + pgvector + HashLog + Actors + Threads + Jaeger OTLP + Replay
            var svcName = $"autoorg-dotnet-{runId}";
            var replayPath = Path.Combine(tmpDir, "pg-flight.jsonl");
            var pgToml = Path.Combine(tmpDir, "aorg.pg.toml");
            await File.WriteAllTextAsync(pgToml, $"""
                [actors]
                backend = "postgres"
                connection_string = "{PostgresConn}"

                [threads]
                backend = "postgres"
                connection_string = "{PostgresConn}"
                ttl_hours = 1.0

                [memories.Notes]
                backend = "postgres_kv"
                connection_string = "{PostgresConn}"

                [memories.Vectors]
                backend = "postgres_pgvector"
                connection_string = "{PostgresConn}"
                dimensions = 64

                [memories.Audit]
                backend = "postgres_log"
                connection_string = "{PostgresConn}"

                [telemetry]
                otlp_endpoint = "{JaegerOtlpHttp}"
                service_name = "{svcName}"
                replay_log = "pg-flight.jsonl"
                """);

            var pgCfg = OrgRuntimeConfig.FromBindingsFile(pgToml, bundle.Spec);
            using var tracerProvider = AutoOrgOtlpTelemetry.StartFromBindings(pgCfg.TelemetryBinding);
            Assert.NotNull(tracerProvider);

            var pgPayout = new RecordingPayoutTool();
            await using (var pgEng = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, pgCfg, [pgPayout], new AutoRespondRoleTaskHandler()))
            {
                pgEng.Memory.SeedKeyValue("Notes", $"pg-{runId}", "postgres-ok");
                pgEng.Memory.SeedCanonical("Vectors", "kubernetes helm chart deployment guide", "quarterly finance ledger reconciliation");
                var hits = pgEng.Memory.GetSharedBackend("Vectors").Query("finance ledger", topK: 1);
                Assert.Single(hits);
                Assert.Contains("finance ledger", hits[0]);

                await pgEng.Threads.SaveAsync("AgentPg", $"t-{runId}", JsonSerializer.SerializeToElement(new { step = 42 }));
                Assert.NotNull(await pgEng.Threads.LoadAsync("AgentPg", $"t-{runId}"));

                await pgEng.SubmitExternalAsync($"PG-{runId}", "Client", "OrderActor", "SubmitOrder",
                    new() { ["order_id"] = $"PG-{runId}", ["amount_usd"] = 250 }, envelopeId: $"env-pg-{runId}");
                Assert.Single(pgPayout.Calls);

                var auditLog = (PostgresHashLogMemoryBackend)pgEng.Memory.GetSharedBackend("Audit");
                Assert.True(auditLog.VerifyHashChain());
            }

            tracerProvider!.ForceFlush(5000);

            // Verify exported W3C spans landed in live Jaeger!
            using var http = new HttpClient();
            JsonDocument? traceDoc = null;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                var body = await http.GetStringAsync($"{JaegerApiBase}/api/traces?service={svcName}&limit=10");
                var parsed = JsonDocument.Parse(body);
                if (parsed.RootElement.GetProperty("data").GetArrayLength() > 0)
                {
                    traceDoc = parsed;
                    break;
                }
                parsed.Dispose();
                await Task.Delay(250);
            }
            Assert.NotNull(traceDoc);
            var spanNames = traceDoc!.RootElement.GetProperty("data").EnumerateArray()
                .SelectMany(t => t.GetProperty("spans").EnumerateArray())
                .Select(s => s.GetProperty("operationName").GetString())
                .ToHashSet();
            Assert.Contains("org.turn", spanNames);
            Assert.Contains("org.human_gate", spanNames);
            Assert.Contains("org.outbox", spanNames);
            traceDoc.Dispose();

            // Deterministically replay the Postgres run's JSONL trace offline via `aorg replay`!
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

    [Fact]
    public async Task Emulator_Cosmos_EndToEnd()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_COSMOS_EMULATOR") != "1")
            return;

        CosmosPersistence.Register();
        var conn = Environment.GetEnvironmentVariable("AUTOORG_COSMOS_CONN")
            ?? "AccountEndpoint=http://127.0.0.1:18081/;AccountKey=C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw==";
        var runId = Guid.NewGuid().ToString("N")[..8];
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-cosmos-{runId}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var bundle = BuildBundle();
            var toml = Path.Combine(tmpDir, "aorg.cosmos.toml");
            await File.WriteAllTextAsync(toml, $"""
                [actors]
                backend = "cosmos"
                connection_string = "{conn}"
                database = "autoorg"
                disable_ssl_verify = "true"

                [threads]
                backend = "cosmos"
                connection_string = "{conn}"
                database = "autoorg"
                disable_ssl_verify = "true"
                ttl_hours = 1.0

                [memories.Notes]
                backend = "cosmos_kv"
                connection_string = "{conn}"
                database = "autoorg"
                disable_ssl_verify = "true"
                """);

            var cfg = OrgRuntimeConfig.FromBindingsFile(toml, bundle.Spec);
            var payout = new RecordingPayoutTool();
            await using var eng = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [payout], new AutoRespondRoleTaskHandler());
            eng.Memory.SeedKeyValue("Notes", $"c-{runId}", "cosmos-ok");
            Assert.Contains($"c-{runId}=cosmos-ok", eng.Memory.PeekCanonical("Notes"));
            await eng.SubmitExternalAsync($"CS-{runId}", "Client", "OrderActor", "SubmitOrder",
                new() { ["order_id"] = $"CS-{runId}", ["amount_usd"] = 50 });
            Assert.Single(payout.Calls);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}
