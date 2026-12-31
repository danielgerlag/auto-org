using System.Net;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Bedrock;
using AutoOrg.Runtime.Maf;
using AutoOrg.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Npgsql;

namespace AutoOrg.Tests;

public class PostgresBackpressureAndHttpErrorTests
{
    [Fact]
    public void PostgresConnectionSettings_DefaultsPoolBudget_AndRespectsOverrides()
    {
        var defaults = PostgresConnectionSettings.Resolve(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["host"] = "db.internal",
                ["database"] = "aorg",
                ["username"] = "aorgadmin",
                ["password"] = "secret"
            },
            "actors.postgres",
            _ => null);
        var defaultConn = new NpgsqlConnectionStringBuilder(defaults.ToConnectionString());
        Assert.Equal(PostgresConnectionSettings.DefaultMaxPoolSize, defaultConn.MaxPoolSize);
        Assert.Equal(PostgresConnectionSettings.DefaultPoolTimeoutSeconds, defaultConn.Timeout);
        Assert.Equal(PostgresConnectionSettings.DefaultMaxPoolSize * 2, defaults.EffectiveMaxPoolWaiters);

        var fromEnv = PostgresConnectionSettings.Resolve(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["connection_string"] = "Host=db.internal;Database=aorg;Username=aorgadmin;Password=secret"
            },
            "actors.postgres",
            name => name switch
            {
                "AORG_PG_MAX_POOL_SIZE" => "18",
                "AORG_PG_POOL_TIMEOUT_SEC" => "3",
                "AORG_PG_MAX_POOL_WAITERS" => "30",
                _ => null
            });
        var envConn = new NpgsqlConnectionStringBuilder(fromEnv.ToConnectionString());
        Assert.Equal(18, envConn.MaxPoolSize);
        Assert.Equal(3, envConn.Timeout);
        Assert.Equal(30, fromEnv.EffectiveMaxPoolWaiters);

        // Explicit values in connection_string take precedence over env vars.
        var explicitConnStr = PostgresConnectionSettings.Resolve(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["connection_string"] = "Host=db.internal;Database=aorg;Username=aorgadmin;Password=secret;Maximum Pool Size=40;Timeout=9"
            },
            "actors.postgres",
            name => name switch
            {
                "AORG_PG_MAX_POOL_SIZE" => "18",
                "AORG_PG_POOL_TIMEOUT_SEC" => "3",
                _ => null
            });
        var explicitParsed = new NpgsqlConnectionStringBuilder(explicitConnStr.ToConnectionString());
        Assert.Equal(40, explicitParsed.MaxPoolSize);
        Assert.Equal(9, explicitParsed.Timeout);

        // Binding options override connection_string and env.
        var optOverride = PostgresConnectionSettings.Resolve(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["connection_string"] = "Host=db.internal;Database=aorg;Username=aorgadmin;Password=secret;Maximum Pool Size=40",
                ["max_pool_size"] = "12",
                ["pool_timeout_sec"] = "4",
                ["max_pool_waiters"] = "0"
            },
            "actors.postgres",
            _ => null);
        Assert.Equal(12, optOverride.EffectiveMaxPoolSize);
        Assert.Equal(4, optOverride.EffectivePoolTimeoutSeconds);
        Assert.Equal(0, optOverride.EffectiveMaxPoolWaiters);

        Assert.Throws<InvalidOperationException>(() => PostgresConnectionSettings.Resolve(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["host"] = "db.internal", ["max_pool_size"] = "0" },
            "actors.postgres", _ => null));
        Assert.Throws<InvalidOperationException>(() => PostgresConnectionSettings.Resolve(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["host"] = "db.internal", ["pool_timeout_sec"] = "0" },
            "actors.postgres", _ => null));
        Assert.Throws<InvalidOperationException>(() => PostgresConnectionSettings.Resolve(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["host"] = "db.internal", ["max_pool_waiters"] = "-1" },
            "actors.postgres", _ => null));

        // Identical bindings share one PostgresConnectionSource instance.
        var sharedOpts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = "shared-pool-test.internal",
            ["database"] = "aorg",
            ["username"] = "aorgadmin",
            ["password"] = "secret",
            ["max_pool_size"] = "16"
        };
        var s1 = PostgresConnectionSource.ForBinding(sharedOpts, "actors.postgres");
        var s2 = PostgresConnectionSource.ForBinding(sharedOpts, "inbox.postgres");
        Assert.Same(s1, s2);
        Assert.Equal(16, s1.MaxPoolSize);
    }

    [Fact]
    public async Task PostgresPoolBudget_ShedsEarlyWhenWaitersExceedCap_AndBoundsAdvisoryLocks()
    {
        // With 2 listener slots reserved, pool=4 allows 1 lock (leaving 1 query slot), pool=6 allows 2 locks (leaving 2 query slots).
        Assert.Equal(1, new PostgresPoolBudget(maxPoolSize: 4, poolTimeout: TimeSpan.FromMilliseconds(50), maxPoolWaiters: 2).MaxConcurrentLocks);

        var budget = new PostgresPoolBudget(maxPoolSize: 6, poolTimeout: TimeSpan.FromMilliseconds(50), maxPoolWaiters: 2);
        Assert.Equal(2, budget.MaxConcurrentLocks);

        using (var slot1 = budget.AcquireOpenSlot())
        using (var slot2 = budget.AcquireOpenSlot())
        {
            Assert.Equal(2, budget.PendingOpens);
            var sat = Assert.Throws<PostgresPoolSaturatedException>(() => budget.AcquireOpenSlot());
            Assert.True(sat.RetryAfterSeconds >= 1);
            Assert.Equal(2, budget.PendingOpens);
        }
        Assert.Equal(0, budget.PendingOpens);
        using (var recovered = budget.AcquireOpenSlot())
            Assert.Equal(1, budget.PendingOpens);

        // Advisory locks leave headroom for listeners and queries.
        using (var l1 = await budget.AcquireLockSlotAsync())
        using (var l2 = await budget.AcquireLockSlotAsync())
        {
            Assert.Equal(0, budget.AvailableLockSlots);
            await Assert.ThrowsAsync<PostgresPoolSaturatedException>(async () => await budget.AcquireLockSlotAsync());
        }
        Assert.Equal(2, budget.AvailableLockSlots);
    }

    [Fact]
    public void AwsEcsTemplate_SizesDbPoolWithInstanceClass_AndOrleansConnectionString()
    {
        var root = FindRepoRoot();
        var ecsYaml = File.ReadAllText(Path.Combine(root, "infra", "aws", "ecs", "aorg-ecs.yaml"));
        Assert.Contains("DbMaxPoolSize:", ecsYaml, StringComparison.Ordinal);
        Assert.Contains("AORG_PG_MAX_POOL_SIZE", ecsYaml, StringComparison.Ordinal);
        Assert.Contains("max_pool_size = \"${!AORG_PG_MAX_POOL_SIZE}\"", ecsYaml, StringComparison.Ordinal);
        Assert.Contains("Maximum Pool Size=${DbMaxPoolSize}", ecsYaml, StringComparison.Ordinal);
    }

    [Fact]
    public void StoreErrorHttp_ClassifiesTransientPostgresAndPoolErrors()
    {
        Assert.True(StoreErrorHttp.IsTransientStoreError(new PostgresPoolSaturatedException("busy", retryAfterSeconds: 3), out var retry));
        Assert.Equal(3, retry);

        var tooMany = new PostgresException("sorry, too many clients already", "FATAL", "FATAL", "53300");
        Assert.True(StoreErrorHttp.IsTransientStoreError(tooMany, out _));
        Assert.True(StartupRetry.IsTransient(tooMany));

        var connBroken = new PostgresException("connection failure", "ERROR", "ERROR", "08006");
        Assert.True(StoreErrorHttp.IsTransientStoreError(connBroken, out _));

        var deadlock = new PostgresException("deadlock detected", "ERROR", "ERROR", "40P01");
        Assert.True(StoreErrorHttp.IsTransientStoreError(deadlock, out _));

        var poolTimeout = new NpgsqlException("The connection pool has been exhausted", new TimeoutException());
        Assert.True(StoreErrorHttp.IsTransientStoreError(poolTimeout, out _));

        var uniqueViolation = new PostgresException("duplicate key", "ERROR", "ERROR", "23505");
        Assert.False(StoreErrorHttp.IsTransientStoreError(uniqueViolation, out _));

        Assert.False(StoreErrorHttp.IsTransientStoreError(new InvalidOperationException("bug"), out _));
    }

    [Fact]
    public async Task StructuredErrorMiddleware_Returns503WithRetryAfter_OnTransientStoreError_AndStructured500Otherwise()
    {
        var port = GetFreePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = builder.Build();
        StoreErrorHttp.UseStructuredErrorHandling(app);
        app.MapGet("/v1/state", () =>
        {
            throw new PostgresException("sorry, too many clients already", "FATAL", "FATAL", "53300");
        });
        app.MapGet("/v1/approvals/pending", () =>
        {
            throw new PostgresPoolSaturatedException("pool saturated", retryAfterSeconds: 2);
        });
        app.MapGet("/v1/boom", () =>
        {
            throw new InvalidOperationException("internal secret detail");
        });

        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            using (var r1 = await http.GetAsync("/v1/state"))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, r1.StatusCode);
                Assert.Equal("1", r1.Headers.GetValues("Retry-After").Single());
                var body = await r1.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(StoreErrorHttp.StoreUnavailableCode, doc.RootElement.GetProperty("code").GetString());
                Assert.DoesNotContain("53300", body, StringComparison.Ordinal);
            }

            using (var r2 = await http.GetAsync("/v1/approvals/pending"))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, r2.StatusCode);
                Assert.Equal("2", r2.Headers.GetValues("Retry-After").Single());
                using var doc = JsonDocument.Parse(await r2.Content.ReadAsStringAsync());
                Assert.Equal(StoreErrorHttp.StoreUnavailableCode, doc.RootElement.GetProperty("code").GetString());
            }

            using (var r3 = await http.GetAsync("/v1/boom"))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, r3.StatusCode);
                var body = await r3.Content.ReadAsStringAsync();
                Assert.False(string.IsNullOrWhiteSpace(body));
                using var doc = JsonDocument.Parse(body);
                Assert.Equal("internal_error", doc.RootElement.GetProperty("code").GetString());
                Assert.DoesNotContain("internal secret detail", body, StringComparison.Ordinal);
            }
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task InboxHttp_PostAdmissionWaitFailure_Returns202WithReceipt_Not500()
    {
        var spec = AorgParser.Parse("""
            org EchoOrg version "1.0.0"
              msg Ping(run_id: Id)
              actor Echo[run_id: Id] {
                state { n: Int = 0 }
                on p: Ping from Client { n = n + 1 }
              }
            """);
        var bundle = OrgBundle.Build(spec, "", new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var emptyConfig = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding>(StringComparer.Ordinal),
            new Dictionary<string, DecisionTierBinding>(StringComparer.Ordinal));
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, emptyConfig, [], new AutoRespondRoleTaskHandler());
        var innerStore = new InMemoryInboxStore();
        var faultyStore = new FaultyGetInboxStore(innerStore);
        await using var inbox = new IngressInbox(engine, faultyStore, new IngressBindingEntry(Inbox: "on", Mode: "sync", SyncWaitSeconds: 5));
        inbox.Start();

        var port = GetFreePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = builder.Build();
        var security = new ServerSecurityPolicy(null);
        StoreErrorHttp.UseStructuredErrorHandling(app);
        app.MapPost("/v1/ingress/{target}/{msgType}", async (string target, string msgType, HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var raw = await reader.ReadToEndAsync(ctx.RequestAborted);
            var env = new OrgEnvelope("env_post_admit_1", "corr_1", "Client", target, msgType, new Dictionary<string, object?> { ["run_id"] = "R1" });
            return await InboxHttp.SubmitAsync(ctx, inbox, env, raw, explicitEnvelopeId: true, authenticated: "none", ingressPod: "127.0.0.1");
        });
        InboxHttp.MapEndpoints(OrgRoutes.ForOne(app, security, new ServedOrg { Engine = engine, Security = security, Inbox = inbox }));

        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // Admit succeeds, then WaitForTerminalAsync's GetAsync throws Postgres 53300.
            // Caller must receive 202 + receipt (not 500) so it can poll the real outcome.
            faultyStore.FailGet = true;
            using var resp = await http.PostAsync("/v1/ingress/Echo/Ping",
                new StringContent("""{"payload":{"run_id":"R1"}}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
            Assert.True(resp.Headers.Location is not null);
            Assert.True(resp.Headers.Contains("Retry-After"));
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("accepted").GetBoolean());
            var receiptId = doc.RootElement.GetProperty("receiptId").GetString();
            Assert.StartsWith("rcpt_", receiptId, StringComparison.Ordinal);

            // Once store recovers, polling the receipt returns the committed outcome.
            faultyStore.FailGet = false;
            using var poll = await http.GetAsync($"/v1/inbox/{receiptId}");
            Assert.Equal(HttpStatusCode.OK, poll.StatusCode);
            using var pollDoc = JsonDocument.Parse(await poll.Content.ReadAsStringAsync());
            Assert.Equal(receiptId, pollDoc.RootElement.GetProperty("receiptId").GetString());
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [PersistenceProviderFact]
    public Task PostgresAcceptedCascade_RecoversAfterDownstreamPoolSaturation()
        => AssertPostgresAcceptedCascadeAsync(recover: true);

    [PersistenceProviderFact]
    public Task PostgresAcceptedCascade_DeadLettersWhenDownstreamPoolStaysSaturated()
        => AssertPostgresAcceptedCascadeAsync(recover: false);

    private static async Task AssertPostgresAcceptedCascadeAsync(bool recover)
    {
        const string src = """
            org PostgresCascadeOrg version "1.0.0"
              msg Ticket(run_id: Id)
              msg Draft(run_id: Id)
              role SupportLead sla 1h timeout expire
              actor TriageDesk[run_id: Id] {
                state { routed: Bool = false }
                on t: Ticket from Client {
                  routed = true
                  emit Ticket(t.run_id) -> SupportAgent
                }
              }
              agent SupportAgent[run_id] {
                model "support" turns 3
                receives Ticket
                emits Draft -> ResolutionGate
                escalates SupportLead
                "Draft a reply"
              }
              actor ResolutionGate[run_id: Id] {
                state { drafted: Bool = false }
                on d: Draft from SupportAgent { drafted = true }
              }
            """;
        var run = Guid.NewGuid().ToString("N");
        var connection = Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_POSTGRES")
            ?? throw new InvalidOperationException("Set AUTOORG_PERSISTENCE_POSTGRES to a disposable PostgreSQL instance.");
        PostgresPersistence.Register();
        // Isolate the downstream thread pool so saturation cannot prevent the upstream actor commit.
        var threadOptions = new Dictionary<string, string>
        {
            ["connection_string"] = new NpgsqlConnectionStringBuilder(connection) { ApplicationName = $"cascade-thread-{run}" }.ConnectionString,
            ["max_pool_waiters"] = "1"
        };
        var threadSource = PostgresConnectionSource.ForBinding(threadOptions, "threads.postgres");
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src);
        var config = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["support"] = new("fake-model", "converse", "bedrock") },
            new Dictionary<string, DecisionTierBinding>(),
            ThreadBinding: new ThreadStoreBindingEntry("postgres", Options: threadOptions),
            Providers: OrgRuntimeConfig.Section("bedrock", ("region", "us-west-2")));
        var modelCalls = 0;
        var fake = new BedrockProviderTests.FakeBedrock
        {
            Responder = _ => Interlocked.Increment(ref modelCalls) == 1
                ? new BedrockConverseResult("", [new BedrockToolUse("draft-1", "emit_Draft_to_ResolutionGate",
                    new Dictionary<string, object?> { ["run_id"] = run })], "tool_use", 12, 4)
                : new BedrockConverseResult("done", [], "end_turn", 5, 1)
        };
        var actors = new PostgresActorStateStore(connection);
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, config, [], new AutoRespondRoleTaskHandler(),
            actorStateStore: actors, modelDrivers: [new BedrockChatDriver(config, fake)]) { OutboxRetry = OutboxRetryTests.WithoutWaiting(maxAttempts: 2) };
        using IDisposable saturation = threadSource.Budget.AcquireOpenSlot();
        using var store = new PostgresInboxStore(connection);
        var faultyStore = new FaultyGetInboxStore(store) { FailGet = true };
        await using var inbox = new IngressInbox(engine, faultyStore,
            new IngressBindingEntry(Inbox: "on", Mode: "sync", SyncWaitSeconds: 5), scope: run);
        inbox.Start();

        var port = GetFreePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        await using var app = builder.Build();
        var envelope = new OrgEnvelope(run, run, "Client", "TriageDesk", "Ticket", new Dictionary<string, object?> { ["run_id"] = run });
        const string payload = "{}";
        app.MapPost("/ingress", Task<IResult> (HttpContext ctx, CancellationToken _) =>
            InboxHttp.SubmitAsync(ctx, inbox, envelope, payload, explicitEnvelopeId: true, authenticated: "none", ingressPod: "local"));
        var adminKey = Guid.NewGuid().ToString("N");
        var security = new ServerSecurityPolicy(new ServerBindingEntry(AdminApiKey: adminKey));
        OutboxHttp.MapEndpoints(OrgRoutes.ForOne(app, security, new ServedOrg { Engine = engine, Security = security }));
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        using var response = await http.PostAsync("/ingress", new StringContent(payload, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.NotNull(response.Headers.Location);
        faultyStore.FailGet = false;

        var triage = spec.Actors.Single(a => a.Name == "TriageDesk");
        var gate = spec.Actors.Single(a => a.Name == "ResolutionGate");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        ActorPersistedEntry? upstream;
        do
        {
            await Task.Delay(25, deadline.Token);
            upstream = await actors.LoadOneAsync(triage.Name, run, triage, deadline.Token);
        } while (upstream?.PendingBatches.SingleOrDefault()?.Attempts != 1);
        // The failed attempt gives up its claim after it is recorded, and recovery skips what is still claimed.
        while ((await actors.LoadStalePendingOutboxesAsync(new Dictionary<string, ActorDecl> { [triage.Name] = triage }, TimeSpan.Zero, deadline.Token)).All(e => e.Key != run))
            await Task.Delay(25, deadline.Token);

        Assert.Contains(run, upstream.State.ProcessedEnvelopeIds);
        var failed = Assert.Single(upstream.PendingBatches);
        Assert.Equal(run, failed.InputEnvelopeId);
        Assert.Contains("PostgreSQL connection pool is saturated", failed.LastError);
        Assert.Equal(0, Volatile.Read(ref modelCalls));
        Assert.Null(await actors.LoadOneAsync(gate.Name, run, gate));

        if (recover) saturation.Dispose();
        // Run the appliance's stale-batch recovery without waiting for its production timer.
        await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero, deadline.Token);
        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/outbox/retrying");
        listRequest.Headers.Add("X-AutoOrg-Api-Key", adminKey);
        using var listResponse = await http.SendAsync(listRequest, deadline.Token);
        listResponse.EnsureSuccessStatusCode();
        using var listBody = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync(deadline.Token));
        var retrying = listBody.RootElement.GetProperty("batches").EnumerateArray()
            .Where(b => b.GetProperty("inputEnvelopeId").GetString() == run);
        var downstream = await actors.LoadOneAsync(gate.Name, run, gate);
        if (recover)
        {
            Assert.NotNull(downstream);
            Assert.True(Assert.IsType<bool>(downstream.State.Fields["drafted"]));
            Assert.Empty(retrying);
            Assert.Empty((await actors.LoadOneAsync(triage.Name, run, triage))!.PendingBatches);
        }
        else
        {
            Assert.Null(downstream);
            var batch = Assert.Single(retrying);
            Assert.Equal(run, batch.GetProperty("correlationId").GetString());
            Assert.Equal(2, batch.GetProperty("attempts").GetInt32());
            Assert.Contains("PostgreSQL connection pool is saturated", batch.GetProperty("lastError").GetString());
            // The other case shares the database, and its recovery would deliver this batch too.
            Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await engine.StopRetryingOutboxBatchAsync(failed.BatchId)).Change);
            Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await engine.DiscardDeadOutboxBatchAsync(failed.BatchId)).Change);
        }
    }

    [Fact]
    public async Task DeferredApprovalDecide_MapsTransientErrorsTo503_AndReportsAppliedOnPostCommitCleanupError()
    {
        var inner = new InMemoryDeferredRoleTaskStore();
        var faulty = new FaultyDeferredApprovalStore(inner);
        var inbox = new DeferredRoleTaskInbox(faulty, "TestOrg");
        var security = new ServerSecurityPolicy(null);
        security.UseListenerBind("127.0.0.1");

        var spec = AorgParser.Parse("""
            org TestOrg version "1.0.0"
              role FinanceLead sla 1h timeout expire
              task Approve() { prompt "Approve?" response { approved: Bool } authorizes when approved }
              actor Gate[run_id: Id] {
                state { done: Bool = false }
                on r: Approve from FinanceLead { done = r.approved }
              }
            """);
        var approveBody = new Dictionary<string, object?> { ["approved"] = true };
        var gate = new DeferredRoleTaskRecord(
            "rt_test_1", "TestOrg", "corr_1", "Gate", "R1", "run_id", "FinanceLead", "Approve", "hash1",
            new Dictionary<string, object?>(), RoleTaskCodec.BuildSchema(spec, spec.RoleTaskDecls[0]),
            new Dictionary<string, object?>(), DateTimeOffset.UtcNow);
        await inner.UpsertAsync(gate, CancellationToken.None);

        var port = GetFreePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = builder.Build();
        StoreErrorHttp.UseStructuredErrorHandling(app);
        bool throwOnSubmit = false;
        int submitCount = 0;
        app.MapPost("/v1/role-tasks/{taskId}/respond", (string taskId, HttpContext ctx) =>
            inbox.RespondAsync(
                spec,
                (_, _, _, _) =>
                {
                    if (throwOnSubmit) throw new PostgresPoolSaturatedException("saturated", retryAfterSeconds: 2);
                    submitCount++;
                    return Task.CompletedTask;
                },
                taskId, approveBody, principal: "op@local", reason: "ok", signatureHex: "", expiresAtUnix: 0,
                verifier: null, security: security, ctx: ctx, ingressPod: "127.0.0.1", ct: ctx.RequestAborted));

        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // 1. Transient error during FindAsync -> structured 503 + Retry-After + applied=false.
            faulty.FailFind = true;
            using (var r1 = await http.PostAsync("/v1/role-tasks/rt_test_1/respond", new StringContent("{}", Encoding.UTF8, "application/json")))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, r1.StatusCode);
                Assert.Equal("1", r1.Headers.GetValues("Retry-After").Single());
                using var doc = JsonDocument.Parse(await r1.Content.ReadAsStringAsync());
                Assert.False(doc.RootElement.GetProperty("resolved").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("applied").GetBoolean());
                Assert.Equal(StoreErrorHttp.StoreUnavailableCode, doc.RootElement.GetProperty("code").GetString());
            }
            faulty.FailFind = false;

            // 2. Transient error during submit -> releases claim and returns 503 + applied=false.
            throwOnSubmit = true;
            using (var r2 = await http.PostAsync("/v1/role-tasks/rt_test_1/respond", new StringContent("{}", Encoding.UTF8, "application/json")))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, r2.StatusCode);
                Assert.Equal("2", r2.Headers.GetValues("Retry-After").Single());
                using var doc = JsonDocument.Parse(await r2.Content.ReadAsStringAsync());
                Assert.False(doc.RootElement.GetProperty("applied").GetBoolean());
                Assert.Equal(StoreErrorHttp.StoreUnavailableCode, doc.RootElement.GetProperty("code").GetString());
            }
            var afterFail = await inner.FindAsync("TestOrg", "rt_test_1", CancellationToken.None);
            Assert.NotNull(afterFail);
            Assert.False(afterFail!.Resolving);
            throwOnSubmit = false;

            // 3. submit succeeds, then post-apply TryRemoveAsync hits transient 53300 -> still returns 200 with applied=true.
            faulty.FailRemove = true;
            using (var r3 = await http.PostAsync("/v1/role-tasks/rt_test_1/respond", new StringContent("{}", Encoding.UTF8, "application/json")))
            {
                Assert.Equal(HttpStatusCode.OK, r3.StatusCode);
                using var doc = JsonDocument.Parse(await r3.Content.ReadAsStringAsync());
                Assert.True(doc.RootElement.GetProperty("resolved").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("applied").GetBoolean());
            }
            Assert.Equal(1, submitCount);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task DeferredApprovalDecide_PostCommitCascadeFailureReportsApplied_AndPreCommitCancelReleasesClaim()
    {
        var store = new InMemoryDeferredRoleTaskStore();
        var inbox = new DeferredRoleTaskInbox(store, "TestOrg");
        var security = new ServerSecurityPolicy(null);
        security.UseListenerBind("127.0.0.1");
        var spec = AorgParser.Parse("""
            org TestOrg version "1.0.0"
              role FinanceLead sla 1h timeout expire
              task Approve() { prompt "Approve?" response { approved: Bool } authorizes when approved }
              actor Gate[run_id: Id] {
                state { done: Bool = false }
                on r: Approve from FinanceLead { done = r.approved }
              }
            """);
        var approveBody = new Dictionary<string, object?> { ["approved"] = true };
        var rejectBody = new Dictionary<string, object?> { ["approved"] = false };
        var rejectSha = RoleTaskCodec.ComputeResponseSha256(spec.RoleTaskDecls[0], rejectBody);

        var gateCancel = new DeferredRoleTaskRecord(
            "rt_cancel_1", "TestOrg", "corr_c", "Gate", "RC", "run_id", "FinanceLead", "Approve", "hashc",
            new Dictionary<string, object?>(), RoleTaskCodec.BuildSchema(spec, spec.RoleTaskDecls[0]),
            new Dictionary<string, object?>(), DateTimeOffset.UtcNow);
        var gateCascade = new DeferredRoleTaskRecord(
            "rt_cascade_1", "TestOrg", "corr_k", "Gate", "RK", "run_id", "FinanceLead", "Approve", "hashk",
            new Dictionary<string, object?>(), RoleTaskCodec.BuildSchema(spec, spec.RoleTaskDecls[0]),
            new Dictionary<string, object?>(), DateTimeOffset.UtcNow);
        await store.UpsertAsync(gateCancel, CancellationToken.None);
        await store.UpsertAsync(gateCascade, CancellationToken.None);

        // 1. Pre-commit cancellation releases the claim so a subsequent opposite response can claim the task.
        using (var cts = new CancellationTokenSource())
        {
            var httpCtx = new DefaultHttpContext();
            httpCtx.Connection.RemoteIpAddress = IPAddress.Loopback;
            await Assert.ThrowsAsync<OperationCanceledException>(() => inbox.RespondCoreAsync(
                spec,
                (_, _, _, ct) =>
                {
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult<Func<CancellationToken, Task>?>(null);
                },
                "rt_cancel_1", approveBody, principal: "op@local", reason: "ok", signatureHex: "", expiresAtUnix: 0,
                verifier: null, security: security, ctx: httpCtx, ingressPod: "127.0.0.1", ct: cts.Token));
        }
        var afterCancel = await store.FindAsync("TestOrg", "rt_cancel_1", CancellationToken.None);
        Assert.NotNull(afterCancel);
        Assert.False(afterCancel!.Resolving);
        Assert.True(afterCancel.CanClaim(JsonSerializer.Serialize(rejectBody), "op@local"));

        // 2. Post-commit cascade failure still reports applied=true and removes the pending row.
        var port = GetFreePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = builder.Build();
        StoreErrorHttp.UseStructuredErrorHandling(app);
        app.MapPost("/v1/role-tasks/{taskId}/respond", (string taskId, HttpContext ctx) =>
            inbox.RespondCoreAsync(
                spec,
                (_, _, _, _) => Task.FromResult<Func<CancellationToken, Task>?>(
                    _ => Task.FromException(new PostgresException("sorry, too many clients already", "FATAL", "FATAL", "53300"))),
                taskId, approveBody, principal: "op@local", reason: "ok", signatureHex: "", expiresAtUnix: 0,
                verifier: null, security: security, ctx: ctx, ingressPod: "127.0.0.1", ct: ctx.RequestAborted));

        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using var resp = await http.PostAsync("/v1/role-tasks/rt_cascade_1/respond", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("resolved").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("applied").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("response").GetProperty("approved").GetBoolean());
            Assert.Null(await store.FindAsync("TestOrg", "rt_cascade_1", CancellationToken.None));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private sealed class FaultyGetInboxStore(IInboxStore inner) : IInboxStore
    {
        public volatile bool FailGet;
        public string Capabilities => inner.Capabilities;
        public TimeSpan SafetyReconcileInterval => inner.SafetyReconcileInterval;
        public Task<InboxAdmitResult> TryAdmitAsync(InboxEntry entry, InboxLimits limits, CancellationToken ct = default) => inner.TryAdmitAsync(entry, limits, ct);
        public Task<IReadOnlyList<InboxClaim>> ClaimLaneHeadsAsync(string scope, string owner, int max, TimeSpan lease, IReadOnlyCollection<string>? excludedTargets = null, CancellationToken ct = default)
            => inner.ClaimLaneHeadsAsync(scope, owner, max, lease, excludedTargets, ct);
        public Task<InboxClaim?> TryClaimLaneAsync(string scope, string laneKey, string owner, TimeSpan lease, CancellationToken ct = default)
            => inner.TryClaimLaneAsync(scope, laneKey, owner, lease, ct);
        public Task<bool> RenewAsync(InboxClaim claim, TimeSpan lease, CancellationToken ct = default) => inner.RenewAsync(claim, lease, ct);
        public Task<bool> TransitionAsync(InboxClaim claim, InboxTransition transition, CancellationToken ct = default) => inner.TransitionAsync(claim, transition, ct);
        public Task ReleaseAsync(InboxClaim claim, CancellationToken ct = default) => inner.ReleaseAsync(claim, ct);
        public Task<bool> CompleteAsync(string scope, string envelopeId, bool outputsComplete, TimeSpan retention, CancellationToken ct = default)
            => inner.CompleteAsync(scope, envelopeId, outputsComplete, retention, ct);
        public Task<bool> RenewHandoffAsync(string scope, string envelopeId, TimeSpan lease, CancellationToken ct = default)
            => inner.RenewHandoffAsync(scope, envelopeId, lease, ct);
        public Task<InboxEntry?> GetAsync(string scope, string envelopeId, CancellationToken ct = default)
            => FailGet
                ? Task.FromException<InboxEntry?>(new PostgresException("sorry, too many clients already", "FATAL", "FATAL", "53300"))
                : inner.GetAsync(scope, envelopeId, ct);
        public Task<InboxEntry?> FindByReceiptAsync(string scope, string receiptIdSha256, CancellationToken ct = default) => inner.FindByReceiptAsync(scope, receiptIdSha256, ct);
        public Task<long?> LanePositionAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.LanePositionAsync(scope, envelopeId, ct);
        public Task<InboxStats> StatsAsync(string scope, int topLanes = 10, CancellationToken ct = default) => inner.StatsAsync(scope, topLanes, ct);
        public Task<InboxPage> ListAsync(string scope, string? status, string? cursor, int limit, CancellationToken ct = default) => inner.ListAsync(scope, status, cursor, limit, ct);
        public Task<bool> RequeueAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.RequeueAsync(scope, envelopeId, ct);
        public Task<bool> CancelAsync(string scope, string envelopeId, TimeSpan retention, CancellationToken ct = default) => inner.CancelAsync(scope, envelopeId, retention, ct);
        public Task<bool> DeleteAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.DeleteAsync(scope, envelopeId, ct);
        public Task AppendOutputAsync(string scope, InboxOutput output, CancellationToken ct = default) => inner.AppendOutputAsync(scope, output, ct);
        public Task<IReadOnlyList<InboxOutput>> ListOutputsAsync(string scope, string correlationId, DateTimeOffset since, CancellationToken ct = default) => inner.ListOutputsAsync(scope, correlationId, since, ct);
        public Task<int> SweepHandedOffAsync(string scope, TimeSpan olderThan, TimeSpan retention, CancellationToken ct = default) => inner.SweepHandedOffAsync(scope, olderThan, retention, ct);
        public Task<int> PurgeExpiredAsync(TimeSpan outputRetention, int max, CancellationToken ct = default) => inner.PurgeExpiredAsync(outputRetention, max, ct);
        public Task<int> DeleteScopeAsync(string scope, CancellationToken ct = default) => inner.DeleteScopeAsync(scope, ct);
        public Task<byte[]> GetScopeSecretAsync(string scope, CancellationToken ct = default) => inner.GetScopeSecretAsync(scope, ct);
        public Task StartWakeupListenerAsync(Action<string> onReady, CancellationToken ct = default) => inner.StartWakeupListenerAsync(onReady, ct);
    }

    private sealed class FaultyDeferredApprovalStore(IDeferredRoleTaskStore inner) : IDeferredRoleTaskStore
    {
        public volatile bool FailFind;
        public volatile bool FailRemove;

        public Task UpsertAsync(DeferredRoleTaskRecord record, CancellationToken ct) => inner.UpsertAsync(record, ct);
        public Task<IReadOnlyList<DeferredRoleTaskRecord>> ListAsync(string scope, CancellationToken ct) => inner.ListAsync(scope, ct);
        public Task<IReadOnlyList<DeferredRoleTaskRecord>> ListExpiredAsync(string scope, DateTimeOffset now, CancellationToken ct)
            => inner.ListExpiredAsync(scope, now, ct);
        public Task<DeferredRoleTaskRecord?> FindAsync(string scope, string taskId, CancellationToken ct)
            => FailFind
                ? Task.FromException<DeferredRoleTaskRecord?>(new PostgresException("sorry, too many clients already", "FATAL", "FATAL", "53300"))
                : inner.FindAsync(scope, taskId, ct);
        public Task<DeferredRoleTaskRecord?> TryClaimAsync(string scope, string taskId, string responseJson, string responseSha256, CancellationToken ct)
            => inner.TryClaimAsync(scope, taskId, responseJson, responseSha256, ct);
        public Task<DeferredRoleTaskRecord?> TryResolveExpiredAsync(string scope, string taskId, DateTimeOffset now, DeferredRoleTaskRecord? replacement, CancellationToken ct)
            => inner.TryResolveExpiredAsync(scope, taskId, now, replacement, ct);
        public Task ApplyRoleSlasAsync(string scope, IReadOnlyDictionary<string, TimeSpan?> roleSlas, CancellationToken ct)
            => inner.ApplyRoleSlasAsync(scope, roleSlas, ct);
        public Task ReleaseClaimAsync(string scope, string taskId, CancellationToken ct)
            => inner.ReleaseClaimAsync(scope, taskId, ct);
        public Task<DeferredRoleTaskRecord?> TryRemoveAsync(string scope, string taskId, CancellationToken ct)
            => FailRemove
                ? Task.FromException<DeferredRoleTaskRecord?>(new PostgresException("sorry, too many clients already", "FATAL", "FATAL", "53300"))
                : inner.TryRemoveAsync(scope, taskId, ct);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "infra", "aws", "ecs")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
