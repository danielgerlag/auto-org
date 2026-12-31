using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Orleans;
using Azure.Data.Tables;
using Azure.Identity;
using Npgsql;
using Orleans;
using Orleans.Configuration;
using Orleans.Runtime;

PostgresPersistence.Register();

var bundlePath = Environment.GetEnvironmentVariable("BUNDLE_PATH") ?? "/app/order-mesh.orgir.json";
var bindingsPath = Environment.GetEnvironmentVariable("BINDINGS_PATH");
var connStr = Environment.GetEnvironmentVariable("POSTGRES_CONN")
    ?? throw new InvalidOperationException("POSTGRES_CONN env var is required.");
var storageConn = Environment.GetEnvironmentVariable("ORLEANS_STORAGE_CONN");
var tableUri = Environment.GetEnvironmentVariable("ORLEANS_TABLE_URI");
if (string.IsNullOrWhiteSpace(storageConn) && string.IsNullOrWhiteSpace(tableUri))
    throw new InvalidOperationException("Either ORLEANS_STORAGE_CONN or ORLEANS_TABLE_URI env var is required.");

var podIp = Environment.GetEnvironmentVariable("POD_IP") ?? "127.0.0.1";
var podName = Environment.GetEnvironmentVariable("POD_NAME") ?? Environment.MachineName;

// Ensure scale-test observability tables exist (retry briefly while Postgres warms up)
for (int attempt = 1; attempt <= 60; attempt++)
{
    try
    {
        using var conn = new NpgsqlConnection(connStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS scale_executions (
                id BIGSERIAL PRIMARY KEY,
                runtime TEXT NOT NULL,
                correlation_id TEXT NOT NULL,
                actor_name TEXT NOT NULL,
                actor_key TEXT NOT NULL,
                msg_type TEXT NOT NULL,
                outcome TEXT NOT NULL,
                ingress_pod TEXT NOT NULL,
                executed_pod TEXT NOT NULL,
                executed_pod_name TEXT NOT NULL,
                peer_ring TEXT NOT NULL,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            CREATE TABLE IF NOT EXISTS scale_captures (
                idempotency_key TEXT PRIMARY KEY,
                runtime TEXT NOT NULL,
                order_id TEXT NOT NULL,
                amount_usd INT NOT NULL,
                executed_pod TEXT NOT NULL,
                capture_count INT NOT NULL DEFAULT 1,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """;
        cmd.ExecuteNonQuery();
        break;
    }
    catch when (attempt < 60)
    {
        Thread.Sleep(1000);
    }
}

// The scale test runs unsigned development bundles. A production host requires StrictFormal and its trusted keys.
const ProofPolicy proofPolicy = ProofPolicy.DevBfs;
var proofTrust = ProofTrustOptions.None;
var bundle = OrgBundle.FromManifestJson(await File.ReadAllTextAsync(bundlePath), proofPolicy, proofTrust);
// This host wires its own tools and stores, so the bindings only supply [tunables] and [delivery].
var config = string.IsNullOrWhiteSpace(bindingsPath)
    ? new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>())
    : OrgRuntimeConfig.FromBindingsFile(bindingsPath, bundle.Spec);
var auditLog = new PostgresHashLogMemoryBackend("OrderAuditLog", connStr);

TableServiceClient CreateTableClient() => !string.IsNullOrWhiteSpace(storageConn)
    ? new TableServiceClient(storageConn)
    : new TableServiceClient(new Uri(tableUri!), new DefaultAzureCredential());

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://0.0.0.0:8080");

builder.Services.AddOrgActorGrains(new OrleansActorSettings(bundle, config, proofPolicy, proofTrust));
builder.Services.AddSingleton(auditLog);
builder.Services.AddSingleton<SiloRingCache>(sp => new SiloRingCache(sp.GetRequiredService<IGrainFactory>(), podIp));
builder.Services.AddSingleton<IOrleansEffectHost>(sp =>
    new ScaleOrleansEffectHost(
        bundle,
        sp.GetRequiredService<IGrainFactory>(),
        sp.GetRequiredService<SiloRingCache>(),
        auditLog,
        connStr,
        podIp,
        podName));

builder.UseOrleans(silo =>
{
    silo.Configure<ClusterOptions>(o =>
    {
        o.ClusterId = "autoorg-order-mesh";
        o.ServiceId = "autoorg-order-mesh";
    });
    silo.Configure<EndpointOptions>(o =>
    {
        o.AdvertisedIPAddress = IPAddress.Parse(podIp);
        o.SiloPort = 11111;
        o.GatewayPort = 30000;
        o.SiloListeningEndpoint = new IPEndPoint(IPAddress.Any, 11111);
        o.GatewayListeningEndpoint = new IPEndPoint(IPAddress.Any, 30000);
    });
    silo.Configure<ClusterMembershipOptions>(o =>
    {
        o.IAmAliveTablePublishTimeout = TimeSpan.FromSeconds(5);
        o.ProbeTimeout = TimeSpan.FromSeconds(2);
        o.NumMissedProbesLimit = 2;
        o.TableRefreshTimeout = TimeSpan.FromSeconds(3);
        o.DefunctSiloCleanupPeriod = TimeSpan.FromSeconds(30);
    });
    silo.UseAzureStorageClustering(o =>
    {
        o.TableName = "AutoOrgOrleansMembership";
        o.TableServiceClient = CreateTableClient();
    });
    silo.AddAzureTableGrainStorage("AutoOrgStore", o =>
    {
        o.TableName = "AutoOrgOrleansGrainState";
        o.TableServiceClient = CreateTableClient();
    });
    silo.UseAzureTableReminderService(o =>
    {
        o.TableName = "AutoOrgOrleansReminders";
        o.TableServiceClient = CreateTableClient();
    });
});

var app = builder.Build();

app.MapGet("/healthz", () => Results.Json(new { ok = true, runtime = "orleans", podIp, podName }));

app.MapGet("/ring", async (SiloRingCache ringCache) =>
{
    var peers = await ringCache.GetActiveSiloIpsAsync(forceRefresh: true);
    return Results.Json(new { runtime = "orleans", self = podIp, podName, peers });
});

app.MapPost("/ingress/{target}/{msgType}", async (string target, string msgType, HttpContext ctx, IGrainFactory grains, SiloRingCache ringCache) =>
{
    var doc = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
    var obj = doc!.AsObject();
    var corrId = obj["correlationId"]!.GetValue<string>();
    var sender = obj["sender"]?.GetValue<string>() ?? "Gateway";
    var envId = obj["envelopeId"]?.GetValue<string>() ?? $"env_{Guid.NewGuid():N}"[..16];
    var payload = ConvertPayload(obj["payload"]?.AsObject());

    var actor = bundle.Spec.Actors.FirstOrDefault(a => a.Name == target);
    if (actor is null) return Results.NotFound(new { error = $"Unknown actor '{target}'" });

    var key = actor.KeyBy is not null && payload.TryGetValue(actor.KeyBy.Name, out var kv) && kv is not null
        ? kv.ToString()!
        : "__singleton__";

    RequestContext.Set("ingressPod", podIp);
    var dto = new OrleansEnvelopeDto
    {
        EnvelopeId = envId,
        CorrelationId = corrId,
        Sender = sender,
        Target = target,
        MsgType = msgType,
        PayloadJson = payload.ToDictionary(k => k.Key, k => JsonSerializer.Serialize(k.Value), StringComparer.Ordinal)
    };

    var grain = grains.GetGrain<IOrgActorGrain>($"{target}::{key}");
    var outcome = await grain.ReceiveEnvelopeAsync(dto);

    var ring = await ringCache.GetActiveSiloIpsAsync();
    ctx.Response.Headers["X-AutoOrg-Ingress-Pod"] = podIp;
    return Results.Json(new { ok = true, runtime = "orleans", outcome, ingressPod = podIp, ingressPodName = podName, envelopeId = envId, ring });
});

app.MapGet("/state/{actor}/{key}", async (string actor, string key, IGrainFactory grains) =>
{
    var decl = bundle.Spec.Actors.FirstOrDefault(a => a.Name == actor);
    if (decl is null) return Results.NotFound(new { error = $"Unknown actor '{actor}'" });
    var grain = grains.GetGrain<IOrgActorGrain>($"{actor}::{key}");
    var rec = await grain.InspectStateAsync();
    if (!rec.Initialized) return Results.NotFound(new { error = $"No state for {actor}::{key}" });
    var fields = rec.FieldsJson.ToDictionary(kv => kv.Key, kv => JsonHelpers.DeserializeScalar(kv.Value), StringComparer.Ordinal);
    return Results.Json(new { actor, key, fields, processedCount = rec.ProcessedEnvelopeIds.Count });
});

app.Run();

static Dictionary<string, object?> ConvertPayload(JsonObject? obj)
{
    var d = new Dictionary<string, object?>(StringComparer.Ordinal);
    if (obj is null) return d;
    foreach (var (k, v) in obj)
        d[k] = v is null ? null : OrgValueTypes.FromJson(v.GetValue<JsonElement>());
    return d;
}

static class JsonHelpers
{
    public static object? DeserializeScalar(string json) => OrgValueTypes.FromJson(json, null);
}

sealed class SiloRingCache(IGrainFactory grains, string selfIp)
{
    private readonly object _lock = new();
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private string[] _cached = [selfIp];

    public async Task<string[]> GetActiveSiloIpsAsync(bool forceRefresh = false)
    {
        if (!forceRefresh)
        {
            lock (_lock)
            {
                if (_cached.Length > 0 && (DateTimeOffset.UtcNow - _cachedAt) < TimeSpan.FromSeconds(1))
                    return _cached;
            }
        }
        try
        {
            var mgmt = grains.GetGrain<IManagementGrain>(0);
            var hosts = await mgmt.GetDetailedHosts(onlyActive: true);
            var ips = hosts
                .Where(h => h.Status == SiloStatus.Active)
                .Select(h => h.SiloAddress.Endpoint.Address.ToString())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(ip => ip, StringComparer.Ordinal)
                .ToArray();
            if (ips.Length == 0) ips = [selfIp];
            lock (_lock)
            {
                _cached = ips;
                _cachedAt = DateTimeOffset.UtcNow;
            }
            return ips;
        }
        catch
        {
            lock (_lock) return _cached;
        }
    }
}

sealed class ScaleOrleansEffectHost(
    OrgBundle bundle,
    IGrainFactory grains,
    SiloRingCache ringCache,
    PostgresHashLogMemoryBackend auditLog,
    string connStr,
    string podIp,
    string podName) : IOrleansEffectHost
{
    public Task<object?> ExecutePreCommitAsync(string correlationId, string actorName, string entityKey, PreCommitEffect effect, CancellationToken ct = default)
        => Task.FromResult<object?>("OK");

    public async Task OnTurnExecutedAsync(OrgEnvelope envelope, string actorName, string entityKey, StepOutcome outcome, TimeSpan elapsed, CancellationToken ct = default)
    {
        var ingress = RequestContext.Get("ingressPod") as string ?? podIp;
        var ring = await ringCache.GetActiveSiloIpsAsync();
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO scale_executions
                (runtime, correlation_id, actor_name, actor_key, msg_type, outcome, ingress_pod, executed_pod, executed_pod_name, peer_ring)
            VALUES ('orleans', @c, @a, @k, @m, @o, @ing, @ex, @exn, @ring)
            """, conn);
        cmd.Parameters.AddWithValue("c", envelope.CorrelationId);
        cmd.Parameters.AddWithValue("a", actorName);
        cmd.Parameters.AddWithValue("k", entityKey);
        cmd.Parameters.AddWithValue("m", envelope.MsgType);
        cmd.Parameters.AddWithValue("o", outcome.GetType().Name);
        cmd.Parameters.AddWithValue("ing", ingress);
        cmd.Parameters.AddWithValue("ex", podIp);
        cmd.Parameters.AddWithValue("exn", podName);
        cmd.Parameters.AddWithValue("ring", string.Join(",", ring));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DispatchOutboxItemAsync(string correlationId, string actorName, string entityKey, PendingOutboxItemDto item, CancellationToken ct = default)
    {
        switch (item.Kind)
        {
            case "irreversible_tool" when item.TargetOrTool == "PaymentApi":
            {
                var orderId = item.ArgsJson.TryGetValue("order_id", out var oj) ? JsonHelpers.DeserializeScalar(oj)?.ToString() ?? correlationId : correlationId;
                var amount = item.ArgsJson.TryGetValue("amount_usd", out var aj) ? Convert.ToInt32(JsonHelpers.DeserializeScalar(aj)) : 0;
                await using var conn = new NpgsqlConnection(connStr);
                await conn.OpenAsync(ct);
                await using var cmd = new NpgsqlCommand("""
                    INSERT INTO scale_captures (idempotency_key, runtime, order_id, amount_usd, executed_pod, capture_count)
                    VALUES (@ik, 'orleans', @o, @a, @p, 1)
                    ON CONFLICT (idempotency_key) DO UPDATE SET capture_count = scale_captures.capture_count + 1
                    """, conn);
                cmd.Parameters.AddWithValue("ik", item.IdempotencyKey);
                cmd.Parameters.AddWithValue("o", orderId);
                cmd.Parameters.AddWithValue("a", amount);
                cmd.Parameters.AddWithValue("p", podIp);
                await cmd.ExecuteNonQueryAsync(ct);
                break;
            }
            case "append_memory" when item.TargetOrTool == "OrderAuditLog":
                auditLog.WriteOrAppend(null, item.OpOrMsgType, actorName);
                break;

            case "emit":
            {
                var targetActor = bundle.Spec.Actors.FirstOrDefault(a => a.Name == item.TargetOrTool);
                if (targetActor is null) return; // External output
                string targetKey = "__singleton__";
                if (targetActor.KeyBy is not null && item.ArgsJson.TryGetValue(targetActor.KeyBy.Name, out var kj))
                    targetKey = JsonHelpers.DeserializeScalar(kj)?.ToString() ?? "__singleton__";

                var nextDto = new OrleansEnvelopeDto
                {
                    EnvelopeId = string.IsNullOrWhiteSpace(item.IdempotencyKey) ? $"em_{Guid.NewGuid():N}"[..16] : item.IdempotencyKey,
                    CorrelationId = correlationId,
                    Sender = actorName,
                    Target = item.TargetOrTool,
                    MsgType = item.OpOrMsgType,
                    PayloadJson = new Dictionary<string, string>(item.ArgsJson, StringComparer.Ordinal),
                    FromOutbox = item.ItemId != Guid.Empty,
                    IsRetry = item.IsRetry
                };
                var targetGrain = grains.GetGrain<IOrgActorGrain>($"{item.TargetOrTool}::{targetKey}");
                await targetGrain.ReceiveEnvelopeAsync(nextDto);
                break;
            }

            case "request_approval":
                // Deferred out-of-band; verifier explicitly sends ApprovalGranted after scale-up/scale-down
                break;
        }
    }

    public Task RecordSlaEscalationAsync(string correlationId, string actorName, string entityKey, string roleName, string outcome, CancellationToken ct = default)
        => Task.CompletedTask;
}
