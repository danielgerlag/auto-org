using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime.Foundry;
using Npgsql;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

FoundryModelDriver.Register();

PostgresPersistence.Register();

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://0.0.0.0:8080");
var app = builder.Build();

var bundlePath = Environment.GetEnvironmentVariable("BUNDLE_PATH") ?? "/app/order-mesh.orgir.json";
var bindingsPath = Environment.GetEnvironmentVariable("BINDINGS_PATH") ?? "/app/aorg.k8s.toml";
var connStr = Environment.GetEnvironmentVariable("POSTGRES_CONN")
    ?? throw new InvalidOperationException("POSTGRES_CONN env var is required.");
var podIp = Environment.GetEnvironmentVariable("POD_IP") ?? "127.0.0.1";
var podName = Environment.GetEnvironmentVariable("POD_NAME") ?? Environment.MachineName;
var headlessHost = Environment.GetEnvironmentVariable("CLUSTER_HEADLESS_HOST");
var peerPort = int.TryParse(Environment.GetEnvironmentVariable("CLUSTER_PORT"), out var pp) ? pp : 8080;

// Ensure scale-test observability tables exist (retry briefly while Postgres starts)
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

var bundle = OrgBundle.FromManifestJson(await File.ReadAllTextAsync(bundlePath), ProofPolicy.DevBfs);
var config = OrgRuntimeConfig.FromBindingsFile(bindingsPath, bundle.Spec);
var router = new OrgClusterRouter(podIp, $"http://{podIp}:{peerPort}", headlessHost, peerPort);
var currentIngressPod = new AsyncLocal<string>();

var engine = new OrgFabricEngine(
    bundle,
    ProofPolicy.DevBfs,
    config,
    toolAdapters: [new InventoryTool(), new PostgresPaymentTool(connStr, podIp)],
    approvalHandler: new DeferOutOfBandApprovalHandler());

engine.ClusterActorForwarder = async (actorName, key, env, receiverCommitOnly, ct) =>
{
    var ingress = currentIngressPod.Value ?? podIp;
    var (forwarded, _) = await router.RouteOrForwardAsync(actorName, key, env, ingress, ct, receiverCommitOnly: receiverCommitOnly);
    return forwarded;
};

engine.OnActorTurnExecuted = (corrId, actorName, key, msgType, outcome) =>
{
    var ring = router.GetLivePeersAsync().GetAwaiter().GetResult();
    var ringStr = string.Join(",", ring.Select(p => p.PeerId));
    using var conn = new NpgsqlConnection(connStr);
    conn.Open();
    using var cmd = new NpgsqlCommand("""
        INSERT INTO scale_executions
            (runtime, correlation_id, actor_name, actor_key, msg_type, outcome, ingress_pod, executed_pod, executed_pod_name, peer_ring)
        VALUES ('dotnet', @c, @a, @k, @m, @o, @ing, @ex, @exn, @ring)
        """, conn);
    cmd.Parameters.AddWithValue("c", corrId);
    cmd.Parameters.AddWithValue("a", actorName);
    cmd.Parameters.AddWithValue("k", key);
    cmd.Parameters.AddWithValue("m", msgType);
    cmd.Parameters.AddWithValue("o", outcome);
    cmd.Parameters.AddWithValue("ing", currentIngressPod.Value ?? podIp);
    cmd.Parameters.AddWithValue("ex", podIp);
    cmd.Parameters.AddWithValue("exn", podName);
    cmd.Parameters.AddWithValue("ring", ringStr);
    cmd.ExecuteNonQuery();
};

app.MapGet("/healthz", () => Results.Json(new { ok = true, runtime = "dotnet", podIp, podName }));

app.MapGet("/ring", async (CancellationToken ct) =>
{
    var peers = await router.GetLivePeersAsync(forceRefresh: true, ct);
    return Results.Json(new { runtime = "dotnet", self = podIp, podName, peers = peers.Select(p => p.PeerId).ToArray() });
});

app.MapPost("/ingress/{target}/{msgType}", async (string target, string msgType, HttpContext ctx) =>
{
    var doc = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
    var obj = doc!.AsObject();
    var corrId = obj["correlationId"]!.GetValue<string>();
    var sender = obj["sender"]?.GetValue<string>() ?? "Gateway";
    var envId = obj["envelopeId"]?.GetValue<string>() ?? $"env_{Guid.NewGuid():N}"[..16];
    var payload = ConvertPayload(obj["payload"]?.AsObject());

    currentIngressPod.Value = podIp;
    await engine.SubmitExternalAsync(corrId, sender, target, msgType, payload, envId, ctx.RequestAborted);

    var ring = await router.GetLivePeersAsync(ct: ctx.RequestAborted);
    ctx.Response.Headers["X-AutoOrg-Ingress-Pod"] = podIp;
    return Results.Json(new { ok = true, runtime = "dotnet", ingressPod = podIp, ingressPodName = podName, envelopeId = envId, ring = ring.Select(p => p.PeerId).ToArray() });
});

app.MapPost("/internal/deliver", async (HttpContext ctx) =>
{
    var doc = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
    var obj = doc!.AsObject();
    var envId = obj["envelopeId"]!.GetValue<string>();
    var corrId = obj["correlationId"]!.GetValue<string>();
    var sender = obj["sender"]!.GetValue<string>();
    var target = obj["target"]!.GetValue<string>();
    var msgType = obj["msgType"]!.GetValue<string>();
    var ingress = obj["ingressPod"]?.GetValue<string>() ?? podIp;
    var payload = ConvertPayload(obj["payload"]?.AsObject());

    currentIngressPod.Value = ingress;
    var receiverCommitOnly = obj["receiverCommitOnly"]?.GetValue<bool>() ?? false;
    await engine.SubmitExternalAsync(corrId, sender, target, msgType, payload, envId,
        receiverCommitOnly ? app.Lifetime.ApplicationStopping : ctx.RequestAborted,
        receiverCommitOnly: receiverCommitOnly);

    ctx.Response.Headers["X-AutoOrg-Executed-Pod"] = podIp;
    return Results.Json(new { ok = true, executedPod = podIp, executedPodName = podName });
});

app.MapGet("/state/{actor}/{key}", async (string actor, string key, CancellationToken ct) =>
{
    var decl = bundle.Spec.Actors.FirstOrDefault(a => a.Name == actor);
    if (decl is null) return Results.NotFound(new { error = $"Unknown actor '{actor}'" });
    var persisted = await engine.ActorStore.LoadOneAsync(actor, key, decl, ct);
    if (persisted is null) return Results.NotFound(new { error = $"No state for {actor}::{key}" });
    return Results.Json(new { actor, key, fields = persisted.State.SnapshotForSerialization(), processedCount = persisted.State.ProcessedEnvelopeIds.Count });
});

// Autonomous background stale-outbox reaper: recovers any outbox abandoned by a SIGKILLed peer pod
_ = Task.Run(async () =>
{
    while (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), app.Lifetime.ApplicationStopping);
            currentIngressPod.Value = podIp;
            await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(3), app.Lifetime.ApplicationStopping);
        }
        catch (OperationCanceledException) { break; }
        catch { /* retry next tick */ }
    }
});

app.Run();

static Dictionary<string, object?> ConvertPayload(JsonObject? obj)
{
    var d = new Dictionary<string, object?>(StringComparer.Ordinal);
    if (obj is null) return d;
    foreach (var (k, v) in obj)
    {
        if (v is null) { d[k] = null; continue; }
        var je = v.GetValue<JsonElement>();
        d[k] = je.ValueKind switch
        {
            JsonValueKind.String => je.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => je.TryGetInt32(out var iv) ? iv : je.GetDouble(),
            _ => je.ToString()
        };
    }
    return d;
}

sealed class DeferOutOfBandApprovalHandler : IHumanApprovalHandler
{
    public Task<HumanApprovalDecision> RequestApprovalAsync(HumanApprovalRequest req, CancellationToken ct = default)
        => Task.FromResult(new HumanApprovalDecision(false, "deferred", "DEFERRED_OUT_OF_BAND"));
}

sealed class InventoryTool : IOrgToolAdapter
{
    public string ToolName => "InventoryApi";
    public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        => Task.FromResult<object?>("OK");
}

sealed class PostgresPaymentTool(string connStr, string podIp) : IOrgToolAdapter
{
    public string ToolName => "PaymentApi";
    public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
    {
        var idem = ctx.IdempotencyKey ?? $"{ctx.CorrelationId}:{Guid.NewGuid():N}";
        var orderId = args.TryGetValue("order_id", out var oid) ? oid?.ToString() ?? ctx.CorrelationId : ctx.CorrelationId;
        var amount = args.TryGetValue("amount_usd", out var amt) && amt is not null ? Convert.ToInt32(amt) : 0;
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO scale_captures (idempotency_key, runtime, order_id, amount_usd, executed_pod, capture_count)
            VALUES (@ik, 'dotnet', @o, @a, @p, 1)
            ON CONFLICT (idempotency_key) DO UPDATE SET capture_count = scale_captures.capture_count + 1
            """, conn);
        cmd.Parameters.AddWithValue("ik", idem);
        cmd.Parameters.AddWithValue("o", orderId);
        cmd.Parameters.AddWithValue("a", amount);
        cmd.Parameters.AddWithValue("p", podIp);
        await cmd.ExecuteNonQueryAsync(ct);
        return "CAPTURED";
    }
}
