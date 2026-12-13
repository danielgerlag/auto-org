using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime.Foundry;
using Microsoft.AspNetCore.Http;
using Npgsql;

namespace AutoOrg.Server;

public sealed record DeferredApprovalRecord(
    string RequestId,
    string Scope,
    string CorrelationId,
    string ActorName,
    string ActorKey,
    string? KeyField,
    string RoleName,
    string BoundHash,
    IReadOnlyDictionary<string, object?> ActorStateSnapshot,
    DateTimeOffset RequestedAt);

/// <summary>
/// Durable out-of-band inbox for <c>--approvals deferred</c>.
/// <c>request_approval</c> parks the actor and records the gate here, then returns so the
/// ingress call can finish. Any replica that can see the store lists it from
/// <c>GET /v1/approvals/pending</c> and completes it with
/// <c>POST /v1/approvals/{id}/decide</c>, which submits <c>ApprovalGranted</c> inside the process.
/// Postgres actor backends share one table so a load balancer can list and decide on different tasks.
/// </summary>
public sealed class DeferredApprovalInbox : IHumanApprovalHandler
{
    private readonly IDeferredApprovalStore _store;
    private readonly string _scope;

    public DeferredApprovalInbox(IDeferredApprovalStore store, string scope)
    {
        _store = store;
        _scope = scope;
    }

    public static DeferredApprovalInbox Create(FoundryRuntimeConfig config, string scope)
    {
        var binding = config.ActorBinding;
        var backend = binding?.Backend ?? "in_memory";
        IDeferredApprovalStore store;
        if (string.Equals(backend, "postgres", StringComparison.OrdinalIgnoreCase))
            store = new PostgresDeferredApprovalStore(PostgresConnectionSource.ForBinding(binding!.Options, "approvals.postgres"));
        else if (string.Equals(backend, "json_dir", StringComparison.OrdinalIgnoreCase))
            store = new JsonFileDeferredApprovalStore(binding?.Path ?? Path.Combine(config.BaseDirectory ?? ".", "actors"));
        else
        {
            store = new InMemoryDeferredApprovalStore();
            if (!string.Equals(backend, "in_memory", StringComparison.OrdinalIgnoreCase))
                Console.Error.WriteLine($"[aorg-server] WARNING: deferred approval inbox is process-local for actor backend '{backend}'. Use postgres so every replica lists the same parked approvals.");
        }
        return new DeferredApprovalInbox(store, scope);
    }

    public async Task<HumanApprovalDecision> RequestApprovalAsync(HumanApprovalRequest request, CancellationToken ct = default)
    {
        var record = new DeferredApprovalRecord(
            RequestIdFor(_scope, request.CorrelationId, request.ActorName, request.ActorKey, request.RoleName),
            _scope,
            request.CorrelationId,
            request.ActorName,
            request.ActorKey,
            request.KeyField,
            request.RoleName,
            request.BoundHash,
            request.ActorStateSnapshot,
            DateTimeOffset.UtcNow);
        await _store.UpsertAsync(record, ct).ConfigureAwait(false);
        return new HumanApprovalDecision(false, "deferred", "PARKED") { Parked = true };
    }

    public Task<IReadOnlyList<DeferredApprovalRecord>> ListAsync(CancellationToken ct = default)
        => _store.ListAsync(_scope, ct);

    public async Task<IResult> DecideAsync(
        OrgFabricEngine engine,
        string requestId,
        bool approved,
        string principal,
        string reason,
        string signatureHex,
        SignedApprovalVerifier? verifier,
        ServerSecurityPolicy security,
        HttpContext ctx,
        string ingressPod,
        CancellationToken ct)
    {
        var pending = await _store.FindAsync(_scope, requestId, ct).ConfigureAwait(false);
        if (pending is null)
            return Results.NotFound(new { resolved = false, error = "Pending approval not found." });

        if (security.JwtEnabled && ctx.User.Identity?.IsAuthenticated == true && string.IsNullOrWhiteSpace(signatureHex))
        {
            if (!security.TryAuthorizeJwtApproval(ctx, pending.RoleName, out var jwtPrincipal, out var jwtErr))
                return Results.Json(new { resolved = false, error = jwtErr }, statusCode: 403);
            principal = jwtPrincipal;
        }
        else if (verifier is not null)
        {
            var decision = new SignedApprovalDecision(
                pending.CorrelationId, pending.ActorName, pending.RoleName,
                pending.BoundHash, principal, approved, reason, signatureHex);
            if (!verifier.TryVerify(decision, out var err))
                return Results.Json(new { resolved = false, error = err }, statusCode: 403);
        }
        else if (security.JwtEnabled)
        {
            return Results.Json(new { resolved = false, error = "Bearer JWT authentication is required to decide approvals." }, statusCode: 401);
        }

        var claimed = await _store.TryRemoveAsync(_scope, requestId, ct).ConfigureAwait(false);
        if (claimed is null)
            return Results.Json(new { resolved = false, error = "Pending approval was already resolved." }, statusCode: 409);

        if (!approved)
            return Results.Json(new { resolved = true, approved = false, ingressPod });

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["role"] = claimed.RoleName,
            ["payload_hash"] = claimed.BoundHash
        };
        payload[string.IsNullOrWhiteSpace(claimed.KeyField) ? "task_id" : claimed.KeyField] = claimed.ActorKey;
        var envelopeId = "aprv_" + claimed.RequestId;
        try
        {
            await engine.SubmitExternalAsync(
                claimed.CorrelationId,
                claimed.RoleName,
                claimed.ActorName,
                "ApprovalGranted",
                payload,
                envelopeId,
                ct).ConfigureAwait(false);
        }
        catch (OrgSecurityViolationException ex)
        {
            await _store.UpsertAsync(claimed, CancellationToken.None).ConfigureAwait(false);
            return Results.Json(new { resolved = false, error = ex.Message }, statusCode: 422);
        }
        catch
        {
            await _store.UpsertAsync(claimed, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        return Results.Json(new { resolved = true, approved = true, ingressPod });
    }

    public static string RequestIdFor(string scope, string correlationId, string actorName, string actorKey, string roleName)
    {
        var raw = string.Join("\n", scope, correlationId, actorName, actorKey, roleName);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
        return "apr_" + hash[..32];
    }
}

public interface IDeferredApprovalStore
{
    Task UpsertAsync(DeferredApprovalRecord record, CancellationToken ct);
    Task<IReadOnlyList<DeferredApprovalRecord>> ListAsync(string scope, CancellationToken ct);
    Task<DeferredApprovalRecord?> FindAsync(string scope, string requestId, CancellationToken ct);
    Task<DeferredApprovalRecord?> TryRemoveAsync(string scope, string requestId, CancellationToken ct);
}

public sealed class InMemoryDeferredApprovalStore : IDeferredApprovalStore
{
    private readonly ConcurrentDictionary<string, DeferredApprovalRecord> _rows = new(StringComparer.Ordinal);

    public Task UpsertAsync(DeferredApprovalRecord record, CancellationToken ct)
    {
        _rows[Key(record.Scope, record.RequestId)] = record;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DeferredApprovalRecord>> ListAsync(string scope, CancellationToken ct)
    {
        var prefix = scope + "\n";
        IReadOnlyList<DeferredApprovalRecord> rows = _rows
            .Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(kv => kv.Value)
            .OrderBy(r => r.RequestedAt)
            .ToArray();
        return Task.FromResult(rows);
    }

    public Task<DeferredApprovalRecord?> FindAsync(string scope, string requestId, CancellationToken ct)
        => Task.FromResult(_rows.TryGetValue(Key(scope, requestId), out var row) ? row : null);

    public Task<DeferredApprovalRecord?> TryRemoveAsync(string scope, string requestId, CancellationToken ct)
        => Task.FromResult(_rows.TryRemove(Key(scope, requestId), out var row) ? row : null);

    private static string Key(string scope, string requestId) => scope + "\n" + requestId;
}

public sealed class JsonFileDeferredApprovalStore : IDeferredApprovalStore
{
    private readonly string _path;
    private readonly object _gate = new();

    public JsonFileDeferredApprovalStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "pending-approvals.json");
    }

    public Task UpsertAsync(DeferredApprovalRecord record, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            rows.RemoveAll(r => r.Scope == record.Scope && r.RequestId == record.RequestId);
            rows.Add(record);
            Write(rows);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DeferredApprovalRecord>> ListAsync(string scope, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<DeferredApprovalRecord>>(Read().Where(r => r.Scope == scope).OrderBy(r => r.RequestedAt).ToArray());
    }

    public Task<DeferredApprovalRecord?> FindAsync(string scope, string requestId, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(Read().FirstOrDefault(r => r.Scope == scope && r.RequestId == requestId));
    }

    public Task<DeferredApprovalRecord?> TryRemoveAsync(string scope, string requestId, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            var row = rows.FirstOrDefault(r => r.Scope == scope && r.RequestId == requestId);
            if (row is null) return Task.FromResult<DeferredApprovalRecord?>(null);
            rows.RemoveAll(r => r.Scope == scope && r.RequestId == requestId);
            Write(rows);
            return Task.FromResult<DeferredApprovalRecord?>(row);
        }
    }

    private List<DeferredApprovalRecord> Read()
    {
        if (!File.Exists(_path)) return [];
        var json = File.ReadAllText(_path);
        if (string.IsNullOrWhiteSpace(json)) return [];
        return JsonSerializer.Deserialize<List<DeferredApprovalRecord>>(json, JsonOpts) ?? [];
    }

    private void Write(List<DeferredApprovalRecord> rows)
        => File.WriteAllText(_path, JsonSerializer.Serialize(rows, JsonOpts));

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}

public sealed class PostgresDeferredApprovalStore : IDeferredApprovalStore
{
    private readonly PostgresConnectionSource _db;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public PostgresDeferredApprovalStore(PostgresConnectionSource db)
    {
        _db = db;
        using var conn = _db.CreateConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS autoorg_pending_approvals (
                scope TEXT NOT NULL,
                request_id TEXT NOT NULL,
                payload_json JSONB NOT NULL,
                requested_at TIMESTAMPTZ NOT NULL,
                PRIMARY KEY (scope, request_id)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public async Task UpsertAsync(DeferredApprovalRecord record, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO autoorg_pending_approvals (scope, request_id, payload_json, requested_at)
            VALUES (@scope, @id, @payload::jsonb, @at)
            ON CONFLICT (scope, request_id) DO UPDATE
              SET payload_json = EXCLUDED.payload_json
            """, conn);
        cmd.Parameters.AddWithValue("scope", record.Scope);
        cmd.Parameters.AddWithValue("id", record.RequestId);
        cmd.Parameters.AddWithValue("payload", JsonSerializer.Serialize(record, JsonOpts));
        cmd.Parameters.AddWithValue("at", record.RequestedAt);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DeferredApprovalRecord>> ListAsync(string scope, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_approvals WHERE scope = @scope ORDER BY requested_at", conn);
        cmd.Parameters.AddWithValue("scope", scope);
        var rows = new List<DeferredApprovalRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(JsonSerializer.Deserialize<DeferredApprovalRecord>(reader.GetString(0), JsonOpts)!);
        return rows;
    }

    public async Task<DeferredApprovalRecord?> FindAsync(string scope, string requestId, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_approvals WHERE scope = @scope AND request_id = @id", conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("id", requestId);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return string.IsNullOrWhiteSpace(raw) ? null : JsonSerializer.Deserialize<DeferredApprovalRecord>(raw, JsonOpts);
    }

    public async Task<DeferredApprovalRecord?> TryRemoveAsync(string scope, string requestId, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            DELETE FROM autoorg_pending_approvals
            WHERE scope = @scope AND request_id = @id
            RETURNING payload_json::text
            """, conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("id", requestId);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return string.IsNullOrWhiteSpace(raw) ? null : JsonSerializer.Deserialize<DeferredApprovalRecord>(raw, JsonOpts);
    }
}
