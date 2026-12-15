using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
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
    DateTimeOffset RequestedAt,
    bool Resolving = false,
    bool? ClaimedDecision = null,
    DateTimeOffset? ExpiresAt = null,
    string? EffectId = null)
{
    public bool CanClaim(bool approved) => !Resolving || ClaimedDecision == approved;
    public bool IsExpired(DateTimeOffset now) => ExpiresAt is { } exp && now >= exp;
}

public sealed record DeferredApprovalTimeoutEvent(
    DeferredApprovalRecord ExpiredGate,
    string Action,
    DeferredApprovalRecord? EscalatedGate);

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
    private readonly string? _idKey;
    private readonly TimeProvider _time;
    private volatile Dictionary<string, RoleDecl> _roles;

    public Action<DeferredApprovalTimeoutEvent>? OnTimeout { get; set; }

    public DeferredApprovalInbox(
        IDeferredApprovalStore store,
        string scope,
        string? idKey = null,
        IReadOnlyList<RoleDecl>? roles = null,
        TimeProvider? timeProvider = null)
    {
        _store = store;
        _scope = scope;
        _idKey = string.IsNullOrWhiteSpace(idKey) ? null : idKey;
        _time = timeProvider ?? TimeProvider.System;
        _roles = BuildRoleMap(roles);
    }

    public void UpdateRoles(IReadOnlyList<RoleDecl>? roles) => _roles = BuildRoleMap(roles);

    private static Dictionary<string, RoleDecl> BuildRoleMap(IReadOnlyList<RoleDecl>? roles)
    {
        var map = new Dictionary<string, RoleDecl>(StringComparer.Ordinal);
        if (roles is not null)
            foreach (var r in roles) map[r.Name] = r;
        return map;
    }

    public DateTimeOffset? ComputeExpiresAt(string roleName, DateTimeOffset requestedAt)
    {
        if (!_roles.TryGetValue(roleName, out var role)) return null;
        return DurationParser.TryParse(role.SlaDuration, out var sla) ? requestedAt + sla : null;
    }

    public static DeferredApprovalInbox Create(
        OrgRuntimeConfig config,
        string scope,
        string? idKey = null,
        IReadOnlyList<RoleDecl>? roles = null,
        TimeProvider? timeProvider = null)
    {
        var binding = config.ActorBinding;
        var backend = binding?.Backend ?? "in_memory";
        IDeferredApprovalStore store;
        if (string.Equals(backend, "postgres", StringComparison.OrdinalIgnoreCase))
            store = new PostgresDeferredApprovalStore(PostgresConnectionSource.ForBinding(binding!.Options, "approvals.postgres"));
        else if (string.Equals(backend, "json_dir", StringComparison.OrdinalIgnoreCase))
        {
            var path = string.IsNullOrWhiteSpace(binding?.Path) ? "data/actors" : binding!.Path;
            var dir = Path.IsPathRooted(path)
                ? path
                : Path.Combine(config.BaseDirectory ?? Directory.GetCurrentDirectory(), path);
            store = new JsonFileDeferredApprovalStore(dir);
        }
        else
        {
            store = new InMemoryDeferredApprovalStore();
            if (!string.Equals(backend, "in_memory", StringComparison.OrdinalIgnoreCase))
                Console.Error.WriteLine($"[aorg-server] WARNING: deferred approval inbox is process-local for actor backend '{backend}'. Use postgres so every replica lists the same parked approvals.");
        }
        return new DeferredApprovalInbox(store, scope, idKey ?? IdKeyFrom(config.ServerBinding), roles, timeProvider);
    }

    /// <summary>
    /// Shared secret mixed into deferred request ids. The admin API key wins when both
    /// are set, so replicas that share it still compute one id for a gate.
    /// </summary>
    public static string? IdKeyFrom(ServerBindingEntry? server)
    {
        if (!string.IsNullOrWhiteSpace(server?.AdminApiKey)) return server.AdminApiKey;
        if (!string.IsNullOrWhiteSpace(server?.ApprovalHmacSecret)) return server.ApprovalHmacSecret;
        return null;
    }

    public async Task<HumanApprovalDecision> RequestApprovalAsync(HumanApprovalRequest request, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var record = new DeferredApprovalRecord(
            RequestIdFor(_scope, request.CorrelationId, request.ActorName, request.ActorKey, request.RoleName, request.BoundHash, request.EffectId, _idKey),
            _scope,
            request.CorrelationId,
            request.ActorName,
            request.ActorKey,
            request.KeyField,
            request.RoleName,
            request.BoundHash,
            request.ActorStateSnapshot,
            now,
            ExpiresAt: ComputeExpiresAt(request.RoleName, now),
            EffectId: request.EffectId);
        await _store.UpsertAsync(record, ct).ConfigureAwait(false);
        return new HumanApprovalDecision(false, "deferred", "PARKED") { Parked = true };
    }

    public async Task<IReadOnlyList<DeferredApprovalRecord>> ListAsync(CancellationToken ct = default)
    {
        await SweepExpiredAsync(ct: ct).ConfigureAwait(false);
        return await _store.ListAsync(_scope, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves all parked gates whose role SLA has elapsed: removes <c>default_reject</c> gates and
    /// replaces <c>escalate(Role)</c> gates with a new pending gate for the target role.
    /// </summary>
    public async Task<IReadOnlyList<DeferredApprovalTimeoutEvent>> SweepExpiredAsync(
        Action<DeferredApprovalTimeoutEvent>? onTimeout = null,
        CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var expired = await _store.ListExpiredAsync(_scope, now, ct).ConfigureAwait(false);
        if (expired.Count == 0) return [];
        var resolved = new List<DeferredApprovalTimeoutEvent>(expired.Count);
        foreach (var gate in expired)
        {
            var ev = await ResolveExpiredGateAsync(gate, now, onTimeout, ct).ConfigureAwait(false);
            if (ev is not null) resolved.Add(ev);
        }
        return resolved;
    }

    public Task<IReadOnlyList<DeferredApprovalTimeoutEvent>> SweepExpiredAsync(
        OrgFabricEngine engine,
        CancellationToken ct = default)
        => SweepExpiredAsync(
            ev => engine.RecordApprovalSlaTimeout(
                ev.ExpiredGate.CorrelationId,
                ev.ExpiredGate.ActorName,
                ev.ExpiredGate.ActorKey,
                ev.ExpiredGate.RoleName,
                ev.ExpiredGate.BoundHash,
                ev.EscalatedGate?.RoleName),
            ct);

    private async Task<DeferredApprovalTimeoutEvent?> ResolveExpiredGateAsync(
        DeferredApprovalRecord gate,
        DateTimeOffset now,
        Action<DeferredApprovalTimeoutEvent>? onTimeout,
        CancellationToken ct)
    {
        var claimed = await _store.TryClaimExpiredAsync(_scope, gate.RequestId, now, ct).ConfigureAwait(false);
        if (claimed is null) return null;

        _roles.TryGetValue(claimed.RoleName, out var roleDecl);
        DeferredApprovalTimeoutEvent ev;
        try
        {
            if (roleDecl is { TimeoutAction: "escalate", EscalateTarget: { Length: > 0 } target })
            {
                var escalatedId = RequestIdFor(
                    _scope, claimed.CorrelationId, claimed.ActorName, claimed.ActorKey,
                    target, claimed.BoundHash, claimed.EffectId, _idKey);
                var escalated = new DeferredApprovalRecord(
                    escalatedId,
                    _scope,
                    claimed.CorrelationId,
                    claimed.ActorName,
                    claimed.ActorKey,
                    claimed.KeyField,
                    target,
                    claimed.BoundHash,
                    claimed.ActorStateSnapshot,
                    now,
                    Resolving: false,
                    ClaimedDecision: null,
                    ExpiresAt: ComputeExpiresAt(target, now),
                    EffectId: claimed.EffectId);
                await _store.UpsertAsync(escalated, ct).ConfigureAwait(false);
                if (!string.Equals(escalated.RequestId, claimed.RequestId, StringComparison.Ordinal))
                    await _store.TryRemoveAsync(_scope, claimed.RequestId, CancellationToken.None).ConfigureAwait(false);
                ev = new DeferredApprovalTimeoutEvent(claimed, "escalate", escalated);
            }
            else
            {
                await _store.TryRemoveAsync(_scope, claimed.RequestId, CancellationToken.None).ConfigureAwait(false);
                ev = new DeferredApprovalTimeoutEvent(claimed, "default_reject", null);
            }
        }
        catch
        {
            try { await _store.ReleaseClaimAsync(_scope, claimed.RequestId, CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }

        OnTimeout?.Invoke(ev);
        onTimeout?.Invoke(ev);
        return ev;
    }

    internal string? IdKey => _idKey;
    internal Task<DeferredApprovalRecord?> ClaimAsync(string requestId, bool approved, CancellationToken ct)
        => _store.TryClaimAsync(_scope, requestId, approved, ct);
    internal Task ReleaseClaimAsync(string requestId, CancellationToken ct) => _store.ReleaseClaimAsync(_scope, requestId, ct);
    internal Task<DeferredApprovalRecord?> RemoveAsync(string requestId, CancellationToken ct) => _store.TryRemoveAsync(_scope, requestId, ct);

    /// <summary>Deterministic so a retried decision resubmits an envelope the actor deduplicates.</summary>
    public static string GrantedEnvelopeId(string requestId) => "aprv_" + requestId;

    public static Dictionary<string, object?> GrantedPayload(DeferredApprovalRecord gate)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["role"] = gate.RoleName,
            ["payload_hash"] = gate.BoundHash
        };
        payload[string.IsNullOrWhiteSpace(gate.KeyField) ? "task_id" : gate.KeyField] = gate.ActorKey;
        return payload;
    }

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
        CancellationToken ct,
        long? expiresAtUnix = null)
        => await DecideCoreAsync(
            async (record, envelopeId, payload, submitCt) =>
            {
                var env = new OrgEnvelope(envelopeId, record.CorrelationId, record.RoleName, record.ActorName, "ApprovalGranted", payload);
                var handoff = await engine.SubmitExternalWithHandoffAsync(env, submitCt).ConfigureAwait(false);
                return cascadeCt => engine.DeliverPendingAsync(handoff, cascadeCt);
            },
            requestId, approved, principal, reason, signatureHex, verifier, security, ctx, ingressPod, ct, expiresAtUnix).ConfigureAwait(false);

    /// <summary>
    /// Authorizes and applies a decision for a parked gate. <paramref name="submitGranted"/> delivers the
    /// <c>ApprovalGranted</c> envelope to the gated actor (in-process engine or Orleans grain).
    /// </summary>
    public Task<IResult> DecideAsync(
        Func<DeferredApprovalRecord, string, Dictionary<string, object?>, CancellationToken, Task> submitGranted,
        string requestId,
        bool approved,
        string principal,
        string reason,
        string signatureHex,
        SignedApprovalVerifier? verifier,
        ServerSecurityPolicy security,
        HttpContext ctx,
        string ingressPod,
        CancellationToken ct,
        long? expiresAtUnix = null)
        => DecideCoreAsync(
            async (record, envelopeId, payload, submitCt) =>
            {
                await submitGranted(record, envelopeId, payload, submitCt).ConfigureAwait(false);
                return null;
            },
            requestId, approved, principal, reason, signatureHex, verifier, security, ctx, ingressPod, ct, expiresAtUnix);

    internal async Task<IResult> DecideCoreAsync(
        Func<DeferredApprovalRecord, string, Dictionary<string, object?>, CancellationToken, Task<Func<CancellationToken, Task>?>> commitGranted,
        string requestId,
        bool approved,
        string principal,
        string reason,
        string signatureHex,
        SignedApprovalVerifier? verifier,
        ServerSecurityPolicy security,
        HttpContext ctx,
        string ingressPod,
        CancellationToken ct,
        long? expiresAtUnix = null)
    {
        if (verifier is null)
        {
            var denied = security.UnsignedApprovalFailure(ctx);
            if (denied is not null)
                return denied;
        }

        IResult TransientUnavailable(int retryAfter)
        {
            ctx.Response.Headers.RetryAfter = Math.Max(1, retryAfter).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Json(new
            {
                resolved = false,
                applied = false,
                code = StoreErrorHttp.StoreUnavailableCode,
                error = StoreErrorHttp.StoreUnavailableMessage,
                ingressPod
            }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        DeferredApprovalRecord? pending;
        try
        {
            pending = await _store.FindAsync(_scope, requestId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
        {
            return TransientUnavailable(retryAfter);
        }
        if (pending is null)
            return Results.NotFound(new { resolved = false, applied = false, error = "Pending approval not found." });
        var now = _time.GetUtcNow();
        if (pending.IsExpired(now))
        {
            try
            {
                await ResolveExpiredGateAsync(pending, now, null, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
            {
                return TransientUnavailable(retryAfter);
            }
            return Results.NotFound(new { resolved = false, applied = false, error = "Pending approval has expired." });
        }
        SignedApprovalDecision? signedDecision = null;

        if (security.JwtEnabled && ctx.User.Identity?.IsAuthenticated == true && string.IsNullOrWhiteSpace(signatureHex))
        {
            if (!security.TryAuthorizeJwtApproval(ctx, pending.RoleName, out var jwtPrincipal, out var jwtErr))
                return Results.Json(new { resolved = false, applied = false, error = jwtErr }, statusCode: 403);
            principal = jwtPrincipal;
        }
        else if (verifier is not null)
        {
            signedDecision = new SignedApprovalDecision(
                pending.CorrelationId, pending.ActorName, pending.RoleName,
                pending.BoundHash, principal, approved, reason, signatureHex)
            {
                RequestId = requestId, ActorKey = pending.ActorKey, ExpiresAtUnix = expiresAtUnix
            };
            if (!verifier.TryVerify(signedDecision, out var err))
                return Results.Json(new { resolved = false, applied = false, error = err }, statusCode: 403);
            // Reserve the signature for this gate before delivery so concurrent requests can't spend it on two gates.
            // Retrying the same decision for the same gate stays allowed.
            bool consumed;
            string? usedErr;
            try
            {
                consumed = verifier.TryConsume(signedDecision, out usedErr);
            }
            catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
            {
                return TransientUnavailable(retryAfter);
            }
            if (!consumed)
                return Results.Json(new { resolved = false, applied = false, error = usedErr }, statusCode: 409);
        }
        else if (security.JwtEnabled)
        {
            return Results.Json(new { resolved = false, applied = false, error = "Bearer JWT authentication is required to decide approvals." }, statusCode: 401);
        }

        DeferredApprovalRecord? claimed;
        try
        {
            claimed = await _store.TryClaimAsync(_scope, requestId, approved, ct).ConfigureAwait(false);
            if (claimed is null)
            {
                var still = await _store.FindAsync(_scope, requestId, ct).ConfigureAwait(false);
                return still is null
                    ? Results.NotFound(new { resolved = false, applied = false, error = "Pending approval not found." })
                    : Results.Json(new { resolved = false, applied = false, error = "Pending approval is already being resolved with a different decision." }, statusCode: 409);
            }
        }
        catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
        {
            return TransientUnavailable(retryAfter);
        }

        if (!approved)
        {
            try
            {
                await _store.TryRemoveAsync(_scope, requestId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
            {
                return TransientUnavailable(retryAfter);
            }
            return Results.Json(new { resolved = true, applied = true, approved = false, ingressPod });
        }

        var payload = GrantedPayload(claimed);
        var envelopeId = GrantedEnvelopeId(claimed.RequestId);
        Func<CancellationToken, Task>? deliverCascade;
        try
        {
            deliverCascade = await commitGranted(claimed, envelopeId, payload, ct).ConfigureAwait(false);
        }
        catch (OrgSecurityViolationException ex)
        {
            try { await _store.ReleaseClaimAsync(_scope, requestId, CancellationToken.None).ConfigureAwait(false); } catch { }
            return Results.Json(new { resolved = false, applied = false, error = ex.Message }, statusCode: 422);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { await _store.ReleaseClaimAsync(_scope, requestId, CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
        catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
        {
            try { await _store.ReleaseClaimAsync(_scope, requestId, CancellationToken.None).ConfigureAwait(false); } catch { }
            return TransientUnavailable(retryAfter);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[approvals] decide delivery failed for {_scope}/{requestId}: {ex}");
            try { await _store.ReleaseClaimAsync(_scope, requestId, CancellationToken.None).ConfigureAwait(false); } catch { }
            return Results.Json(new
            {
                resolved = false,
                applied = false,
                code = "internal_error",
                error = "Internal server error.",
                ingressPod
            }, statusCode: StatusCodes.Status500InternalServerError);
        }
        // The approval decision is now durably committed on the receiving actor. Any subsequent failure
        // flushing its outbox cascade or removing the pending row must NOT release the claim or report
        // applied=false; the outbox reaper finishes any remaining pending batch.
        if (deliverCascade is not null)
        {
            try
            {
                await deliverCascade(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { await _store.TryRemoveAsync(_scope, requestId, CancellationToken.None).ConfigureAwait(false); } catch { }
                throw;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[approvals] post-commit cascade failed for {_scope}/{requestId}: {ex.Message}");
            }
        }
        try
        {
            await _store.TryRemoveAsync(_scope, requestId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[approvals] post-apply cleanup failed for {_scope}/{requestId}: {ex.Message}");
        }
        return Results.Json(new { resolved = true, applied = true, approved = true, ingressPod });
    }

    public static string RequestIdFor(
        string scope,
        string correlationId,
        string actorName,
        string actorKey,
        string roleName,
        string boundHash,
        string? effectId,
        string? idKey = null)
    {
        // Pure function of the gate (and the shared secret, when one is configured) so a
        // retry upserts the same row and resubmits the same ApprovalGranted envelope id.
        // The secret keeps that id stable across replicas and unguessable without it.
        var raw = string.Join("\n", scope, correlationId, actorName, actorKey, roleName, boundHash, effectId ?? "");
        var bytes = Encoding.UTF8.GetBytes(raw);
        var hash = string.IsNullOrWhiteSpace(idKey)
            ? SHA256.HashData(bytes)
            : HMACSHA256.HashData(Encoding.UTF8.GetBytes(idKey), bytes);
        return "apr_" + Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }
}

public interface IDeferredApprovalStore
{
    Task UpsertAsync(DeferredApprovalRecord record, CancellationToken ct);
    Task<IReadOnlyList<DeferredApprovalRecord>> ListAsync(string scope, CancellationToken ct);
    Task<IReadOnlyList<DeferredApprovalRecord>> ListExpiredAsync(string scope, DateTimeOffset now, CancellationToken ct);
    Task<DeferredApprovalRecord?> FindAsync(string scope, string requestId, CancellationToken ct);
    /// <summary>
    /// Marks the gate resolving without deleting it. A later retry of the same decision
    /// claims the same row so a crash before the actor commit can resubmit the deterministic envelope.
    /// </summary>
    Task<DeferredApprovalRecord?> TryClaimAsync(string scope, string requestId, bool approved, CancellationToken ct);
    /// <summary>
    /// Atomically claims an un-claimed gate whose <see cref="DeferredApprovalRecord.ExpiresAt"/> is at or before <paramref name="now"/>.
    /// Returns null if the gate is missing, not yet expired, or already claimed by a decision or another replica.
    /// </summary>
    Task<DeferredApprovalRecord?> TryClaimExpiredAsync(string scope, string requestId, DateTimeOffset now, CancellationToken ct);
    Task ReleaseClaimAsync(string scope, string requestId, CancellationToken ct);
    Task<DeferredApprovalRecord?> TryRemoveAsync(string scope, string requestId, CancellationToken ct);
}

public sealed class InMemoryDeferredApprovalStore : IDeferredApprovalStore
{
    private readonly ConcurrentDictionary<string, DeferredApprovalRecord> _rows = new(StringComparer.Ordinal);

    public Task UpsertAsync(DeferredApprovalRecord record, CancellationToken ct)
    {
        var key = Key(record.Scope, record.RequestId);
        _rows.AddOrUpdate(key, record, (_, existing) => existing.Resolving ? existing : record);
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

    public Task<IReadOnlyList<DeferredApprovalRecord>> ListExpiredAsync(string scope, DateTimeOffset now, CancellationToken ct)
    {
        var prefix = scope + "\n";
        IReadOnlyList<DeferredApprovalRecord> rows = _rows
            .Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal) && !kv.Value.Resolving && kv.Value.IsExpired(now))
            .Select(kv => kv.Value)
            .OrderBy(r => r.ExpiresAt)
            .ToArray();
        return Task.FromResult(rows);
    }

    public Task<DeferredApprovalRecord?> FindAsync(string scope, string requestId, CancellationToken ct)
        => Task.FromResult(_rows.TryGetValue(Key(scope, requestId), out var row) ? row : null);

    public Task<DeferredApprovalRecord?> TryClaimAsync(string scope, string requestId, bool approved, CancellationToken ct)
    {
        var key = Key(scope, requestId);
        while (_rows.TryGetValue(key, out var current))
        {
            if (!current.CanClaim(approved))
                return Task.FromResult<DeferredApprovalRecord?>(null);
            var next = current with { Resolving = true, ClaimedDecision = approved };
            if (_rows.TryUpdate(key, next, current))
                return Task.FromResult<DeferredApprovalRecord?>(next);
        }
        return Task.FromResult<DeferredApprovalRecord?>(null);
    }

    public Task<DeferredApprovalRecord?> TryClaimExpiredAsync(string scope, string requestId, DateTimeOffset now, CancellationToken ct)
    {
        var key = Key(scope, requestId);
        while (_rows.TryGetValue(key, out var current))
        {
            if (current.Resolving || !current.IsExpired(now))
                return Task.FromResult<DeferredApprovalRecord?>(null);
            var next = current with { Resolving = true, ClaimedDecision = false };
            if (_rows.TryUpdate(key, next, current))
                return Task.FromResult<DeferredApprovalRecord?>(next);
        }
        return Task.FromResult<DeferredApprovalRecord?>(null);
    }

    public Task ReleaseClaimAsync(string scope, string requestId, CancellationToken ct)
    {
        var key = Key(scope, requestId);
        while (_rows.TryGetValue(key, out var current))
        {
            var next = current with { Resolving = false, ClaimedDecision = null };
            if (_rows.TryUpdate(key, next, current)) break;
        }
        return Task.CompletedTask;
    }

    public Task<DeferredApprovalRecord?> TryRemoveAsync(string scope, string requestId, CancellationToken ct)
        => Task.FromResult(_rows.TryRemove(Key(scope, requestId), out var row) ? row : null);

    private static string Key(string scope, string requestId) => scope + "\n" + requestId;
}

public sealed class JsonFileDeferredApprovalStore : IDeferredApprovalStore
{
    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.Ordinal);
    private readonly string _path;
    private readonly object _gate;

    public JsonFileDeferredApprovalStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.GetFullPath(Path.Combine(directory, "pending-approvals.json"));
        _gate = Gates.GetOrAdd(_path, _ => new object());
    }

    public Task UpsertAsync(DeferredApprovalRecord record, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            var index = rows.FindIndex(r => r.Scope == record.Scope && r.RequestId == record.RequestId);
            if (index >= 0)
            {
                if (!rows[index].Resolving) rows[index] = record;
            }
            else rows.Add(record);
            Write(rows);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DeferredApprovalRecord>> ListAsync(string scope, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<DeferredApprovalRecord>>(Read().Where(r => r.Scope == scope).OrderBy(r => r.RequestedAt).ToArray());
    }

    public Task<IReadOnlyList<DeferredApprovalRecord>> ListExpiredAsync(string scope, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<DeferredApprovalRecord>>(
                Read().Where(r => r.Scope == scope && !r.Resolving && r.IsExpired(now)).OrderBy(r => r.ExpiresAt).ToArray());
    }

    public Task<DeferredApprovalRecord?> FindAsync(string scope, string requestId, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(Read().FirstOrDefault(r => r.Scope == scope && r.RequestId == requestId));
    }

    public Task<DeferredApprovalRecord?> TryClaimAsync(string scope, string requestId, bool approved, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            var index = rows.FindIndex(r => r.Scope == scope && r.RequestId == requestId);
            if (index < 0 || !rows[index].CanClaim(approved))
                return Task.FromResult<DeferredApprovalRecord?>(null);
            rows[index] = rows[index] with { Resolving = true, ClaimedDecision = approved };
            Write(rows);
            return Task.FromResult<DeferredApprovalRecord?>(rows[index]);
        }
    }

    public Task<DeferredApprovalRecord?> TryClaimExpiredAsync(string scope, string requestId, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            var index = rows.FindIndex(r => r.Scope == scope && r.RequestId == requestId);
            if (index < 0 || rows[index].Resolving || !rows[index].IsExpired(now))
                return Task.FromResult<DeferredApprovalRecord?>(null);
            rows[index] = rows[index] with { Resolving = true, ClaimedDecision = false };
            Write(rows);
            return Task.FromResult<DeferredApprovalRecord?>(rows[index]);
        }
    }

    public Task ReleaseClaimAsync(string scope, string requestId, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            var index = rows.FindIndex(r => r.Scope == scope && r.RequestId == requestId);
            if (index >= 0)
            {
                rows[index] = rows[index] with { Resolving = false, ClaimedDecision = null };
                Write(rows);
            }
        }
        return Task.CompletedTask;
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
    {
        var full = _path;
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        var json = JsonSerializer.Serialize(rows, JsonOpts);
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}

public sealed class PostgresDeferredApprovalStore : IDeferredApprovalStore
{
    private readonly PostgresConnectionSource _db;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public PostgresDeferredApprovalStore(PostgresConnectionSource db)
    {
        _db = db;
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS autoorg_pending_approvals (
                scope TEXT NOT NULL,
                request_id TEXT NOT NULL,
                payload_json JSONB NOT NULL,
                requested_at TIMESTAMPTZ NOT NULL,
                expires_at TIMESTAMPTZ,
                PRIMARY KEY (scope, request_id)
            );
            ALTER TABLE autoorg_pending_approvals ADD COLUMN IF NOT EXISTS expires_at TIMESTAMPTZ;
            CREATE INDEX IF NOT EXISTS ix_autoorg_pending_approvals_expires
                ON autoorg_pending_approvals (scope, expires_at)
                WHERE expires_at IS NOT NULL;
            """;
        cmd.ExecuteNonQuery();
    }

    public async Task UpsertAsync(DeferredApprovalRecord record, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO autoorg_pending_approvals (scope, request_id, payload_json, requested_at, expires_at)
            VALUES (@scope, @id, @payload::jsonb, @at, @exp)
            ON CONFLICT (scope, request_id) DO UPDATE
              SET payload_json = EXCLUDED.payload_json,
                  expires_at = EXCLUDED.expires_at
              WHERE COALESCE((autoorg_pending_approvals.payload_json->>'resolving')::boolean, false) = false
            """, conn);
        cmd.Parameters.AddWithValue("scope", record.Scope);
        cmd.Parameters.AddWithValue("id", record.RequestId);
        cmd.Parameters.AddWithValue("payload", JsonSerializer.Serialize(record, JsonOpts));
        cmd.Parameters.AddWithValue("at", record.RequestedAt);
        cmd.Parameters.AddWithValue("exp", record.ExpiresAt is { } exp ? exp : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DeferredApprovalRecord>> ListAsync(string scope, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_approvals WHERE scope = @scope ORDER BY requested_at", conn);
        cmd.Parameters.AddWithValue("scope", scope);
        var rows = new List<DeferredApprovalRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(JsonSerializer.Deserialize<DeferredApprovalRecord>(reader.GetString(0), JsonOpts)!);
        return rows;
    }

    public async Task<IReadOnlyList<DeferredApprovalRecord>> ListExpiredAsync(string scope, DateTimeOffset now, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT payload_json::text FROM autoorg_pending_approvals
            WHERE scope = @scope
              AND expires_at IS NOT NULL
              AND expires_at <= @now
              AND COALESCE((payload_json->>'resolving')::boolean, false) = false
            ORDER BY expires_at
            """, conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("now", now);
        var rows = new List<DeferredApprovalRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(JsonSerializer.Deserialize<DeferredApprovalRecord>(reader.GetString(0), JsonOpts)!);
        return rows;
    }

    public async Task<DeferredApprovalRecord?> FindAsync(string scope, string requestId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_approvals WHERE scope = @scope AND request_id = @id", conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("id", requestId);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return string.IsNullOrWhiteSpace(raw) ? null : JsonSerializer.Deserialize<DeferredApprovalRecord>(raw, JsonOpts);
    }

    public async Task<DeferredApprovalRecord?> TryClaimAsync(string scope, string requestId, bool approved, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var select = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_approvals WHERE scope = @scope AND request_id = @id FOR UPDATE", conn, tx);
        select.Parameters.AddWithValue("scope", scope);
        select.Parameters.AddWithValue("id", requestId);
        var raw = await select.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        var current = JsonSerializer.Deserialize<DeferredApprovalRecord>(raw, JsonOpts);
        if (current is null || !current.CanClaim(approved))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        var next = current with { Resolving = true, ClaimedDecision = approved };
        await using var update = new NpgsqlCommand(
            "UPDATE autoorg_pending_approvals SET payload_json = @payload::jsonb WHERE scope = @scope AND request_id = @id", conn, tx);
        update.Parameters.AddWithValue("payload", JsonSerializer.Serialize(next, JsonOpts));
        update.Parameters.AddWithValue("scope", scope);
        update.Parameters.AddWithValue("id", requestId);
        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return next;
    }

    public async Task<DeferredApprovalRecord?> TryClaimExpiredAsync(string scope, string requestId, DateTimeOffset now, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var select = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_approvals WHERE scope = @scope AND request_id = @id FOR UPDATE", conn, tx);
        select.Parameters.AddWithValue("scope", scope);
        select.Parameters.AddWithValue("id", requestId);
        var raw = await select.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        var current = JsonSerializer.Deserialize<DeferredApprovalRecord>(raw, JsonOpts);
        if (current is null || current.Resolving || !current.IsExpired(now))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        var next = current with { Resolving = true, ClaimedDecision = false };
        await using var update = new NpgsqlCommand(
            "UPDATE autoorg_pending_approvals SET payload_json = @payload::jsonb WHERE scope = @scope AND request_id = @id", conn, tx);
        update.Parameters.AddWithValue("payload", JsonSerializer.Serialize(next, JsonOpts));
        update.Parameters.AddWithValue("scope", scope);
        update.Parameters.AddWithValue("id", requestId);
        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return next;
    }

    public async Task ReleaseClaimAsync(string scope, string requestId, CancellationToken ct)
    {
        var current = await FindAsync(scope, requestId, ct).ConfigureAwait(false);
        if (current is null) return;
        var released = current with { Resolving = false, ClaimedDecision = null };
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "UPDATE autoorg_pending_approvals SET payload_json = @payload::jsonb WHERE scope = @scope AND request_id = @id", conn);
        cmd.Parameters.AddWithValue("payload", JsonSerializer.Serialize(released, JsonOpts));
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("id", requestId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<DeferredApprovalRecord?> TryRemoveAsync(string scope, string requestId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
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
