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
    string? EffectId = null,
    DateTimeOffset? ResolvingSince = null,
    bool RecoveryStarted = false)
{
    public bool CanClaim(bool approved) => !Resolving || ClaimedDecision == approved;
    public bool IsExpired(DateTimeOffset now) => ExpiresAt is { } exp && now >= exp;
    internal bool IsStaleClaim(DateTimeOffset cutoff)
        => Resolving && ClaimedDecision.HasValue && (ResolvingSince ?? ExpiresAt ?? RequestedAt) <= cutoff;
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
    private volatile int _backfillVersion = 1;
    private volatile int _completedBackfillVersion;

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

    public void UpdateRoles(IReadOnlyList<RoleDecl>? roles)
    {
        _roles = BuildRoleMap(roles);
        Interlocked.Increment(ref _backfillVersion);
    }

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

    private IReadOnlyDictionary<string, TimeSpan> BuildRoleSlaMap()
    {
        var slas = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        foreach (var (name, role) in _roles)
        {
            if (DurationParser.TryParse(role.SlaDuration, out var sla))
                slas[name] = sla;
        }
        return slas;
    }

    private async Task EnsureLegacyExpiriesBackfilledAsync(CancellationToken ct)
    {
        var targetVersion = _backfillVersion;
        if (_completedBackfillVersion == targetVersion) return;
        var slas = BuildRoleSlaMap();
        if (slas.Count > 0)
            await _store.BackfillExpiresAtAsync(_scope, slas, ct).ConfigureAwait(false);
        _completedBackfillVersion = targetVersion;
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
        await EnsureLegacyExpiriesBackfilledAsync(ct).ConfigureAwait(false);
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

    public async Task<int> RecoverStalledDecisionsAsync(
        OrgFabricEngine engine,
        TimeSpan? minimumAge = null,
        CancellationToken ct = default)
    {
        var staleBefore = _time.GetUtcNow() - (minimumAge ?? TimeSpan.FromMinutes(1));
        var rows = await _store.ListAsync(_scope, ct).ConfigureAwait(false);
        var recovered = 0;
        foreach (var candidate in rows.Where(r => r.IsStaleClaim(staleBefore)))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var gate = await _store.TryStartRecoveryAsync(candidate, staleBefore, ct).ConfigureAwait(false);
                if (gate is null) continue;
                if (gate.ClaimedDecision == false)
                {
                    await _store.TryRemoveAsync(_scope, gate.RequestId, CancellationToken.None).ConfigureAwait(false);
                    recovered++;
                    continue;
                }

                var envelope = new OrgEnvelope(
                    GrantedEnvelopeId(gate.RequestId),
                    gate.CorrelationId,
                    gate.RoleName,
                    gate.ActorName,
                    "ApprovalGranted",
                    GrantedPayload(gate));
                var handoff = await engine.SubmitExternalWithHandoffAsync(envelope, ct).ConfigureAwait(false);
                await engine.DeliverPendingAsync(handoff, ct).ConfigureAwait(false);
                await _store.TryRemoveAsync(_scope, gate.RequestId, CancellationToken.None).ConfigureAwait(false);
                recovered++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[approvals] stale decision recovery failed for {_scope}/{candidate.RequestId}: {ex.Message}");
            }
        }
        return recovered;
    }

    internal static async Task RunDecisionRecoveryAsync(
        Func<IEnumerable<(DeferredApprovalInbox Inbox, OrgFabricEngine Engine)>> getTargets,
        CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                foreach (var (inbox, engine) in getTargets())
                {
                    try
                    {
                        await inbox.RecoverStalledDecisionsAsync(engine, ct: ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        Console.Error.WriteLine($"[approvals] decision recovery failed for {inbox._scope}: {ex.Message}");
                    }
                }
            } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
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
        _roles.TryGetValue(gate.RoleName, out var roleDecl);
        DeferredApprovalRecord? replacement = null;
        string action = "default_reject";
        if (roleDecl is { TimeoutAction: "escalate", EscalateTarget: { Length: > 0 } target })
        {
            var escalatedId = RequestIdFor(
                _scope, gate.CorrelationId, gate.ActorName, gate.ActorKey,
                target, gate.BoundHash, gate.EffectId, _idKey);
            replacement = new DeferredApprovalRecord(
                escalatedId,
                _scope,
                gate.CorrelationId,
                gate.ActorName,
                gate.ActorKey,
                gate.KeyField,
                target,
                gate.BoundHash,
                gate.ActorStateSnapshot,
                now,
                Resolving: false,
                ClaimedDecision: null,
                ExpiresAt: ComputeExpiresAt(target, now),
                EffectId: gate.EffectId);
            action = "escalate";
        }

        var resolvedGate = await _store.TryResolveExpiredAsync(_scope, gate.RequestId, now, replacement, ct).ConfigureAwait(false);
        if (resolvedGate is null) return null;

        var ev = new DeferredApprovalTimeoutEvent(resolvedGate, action, replacement);
        OnTimeout?.Invoke(ev);
        onTimeout?.Invoke(ev);
        return ev;
    }

    /// <summary>
    /// Resolves any unclaimed gate matching <paramref name="correlationId"/>, <paramref name="actorName"/>,
    /// <paramref name="actorKey"/>, and <paramref name="roleName"/> as timed out (used when an external timer
    /// such as an Orleans reminder fires ahead of local wall-clock expiry).
    /// </summary>
    internal async Task<IReadOnlyList<DeferredApprovalTimeoutEvent>> ResolveTimedOutMatchesAsync(
        string correlationId,
        string actorName,
        string actorKey,
        string roleName,
        CancellationToken ct = default)
    {
        var results = new List<DeferredApprovalTimeoutEvent>();
        results.AddRange(await SweepExpiredAsync(ct: ct).ConfigureAwait(false));
        var remaining = await _store.ListAsync(_scope, ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        foreach (var gate in remaining)
        {
            if (gate.Resolving) continue;
            if (!string.Equals(gate.CorrelationId, correlationId, StringComparison.Ordinal)
                || !string.Equals(gate.ActorName, actorName, StringComparison.Ordinal)
                || !string.Equals(gate.ActorKey, actorKey, StringComparison.Ordinal)
                || !string.Equals(gate.RoleName, roleName, StringComparison.Ordinal))
                continue;
            var effectiveNow = gate.ExpiresAt is { } exp && exp > now ? exp : now;
            var ev = await ResolveExpiredGateAsync(gate, effectiveNow, null, ct).ConfigureAwait(false);
            if (ev is not null) results.Add(ev);
        }
        return results;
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
            await EnsureLegacyExpiriesBackfilledAsync(ct).ConfigureAwait(false);
            pending = await _store.FindAsync(_scope, requestId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
        {
            return TransientUnavailable(retryAfter);
        }
        if (pending is null)
            return Results.NotFound(new { resolved = false, applied = false, error = "Pending approval not found." });
        var now = _time.GetUtcNow();
        var effectiveExpiresAt = pending.ExpiresAt ?? ComputeExpiresAt(pending.RoleName, pending.RequestedAt);
        // Only treat an unclaimed gate as expired; a human decision claimed before expiry may still retry cleanup.
        if (!pending.Resolving && effectiveExpiresAt is { } exp && now >= exp)
        {
            try
            {
                var resolved = await ResolveExpiredGateAsync(pending with { ExpiresAt = exp }, now, null, ct).ConfigureAwait(false);
                if (resolved is not null)
                    return Results.NotFound(new { resolved = false, applied = false, error = "Pending approval has expired." });
                // A concurrent human decision may have claimed it first; re-read before rejecting.
                pending = await _store.FindAsync(_scope, requestId, ct).ConfigureAwait(false);
                if (pending is null || !pending.Resolving)
                    return Results.NotFound(new { resolved = false, applied = false, error = "Pending approval has expired." });
            }
            catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
            {
                return TransientUnavailable(retryAfter);
            }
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
            if (!_store.CommitsDecisionBeforeDelivery)
                try { await _store.ReleaseClaimAsync(_scope, requestId, CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
        catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
        {
            if (!_store.CommitsDecisionBeforeDelivery)
                try { await _store.ReleaseClaimAsync(_scope, requestId, CancellationToken.None).ConfigureAwait(false); } catch { }
            return TransientUnavailable(retryAfter);
        }
        catch (Exception ex) when (OrleansApprovalHttpErrors.IsTransientOrleansFailure(ex))
        {
            if (!_store.CommitsDecisionBeforeDelivery)
                try { await _store.ReleaseClaimAsync(_scope, requestId, CancellationToken.None).ConfigureAwait(false); } catch { }
            return OrleansApprovalHttpErrors.ServiceUnavailable(ctx, forDecide: true, ex);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[approvals] decide delivery failed for {_scope}/{requestId}: {ex}");
            if (!_store.CommitsDecisionBeforeDelivery)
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
    /// <summary>
    /// True when <see cref="TryClaimAsync"/> durably commits an approved decision as an outbox before delivery,
    /// so a transient delivery failure must keep the committed decision rather than re-exposing the gate as pending.
    /// </summary>
    bool CommitsDecisionBeforeDelivery => false;
    Task UpsertAsync(DeferredApprovalRecord record, CancellationToken ct);
    Task<IReadOnlyList<DeferredApprovalRecord>> ListAsync(string scope, CancellationToken ct);
    Task<IReadOnlyList<DeferredApprovalRecord>> ListExpiredAsync(string scope, DateTimeOffset now, CancellationToken ct);
    Task<DeferredApprovalRecord?> FindAsync(string scope, string requestId, CancellationToken ct);
    /// <summary>
    /// Marks the gate resolving without deleting it. A later retry of the same decision
    /// claims the same row so a crash before the actor commit can resubmit the deterministic envelope.
    /// </summary>
    Task<DeferredApprovalRecord?> TryClaimAsync(string scope, string requestId, bool approved, CancellationToken ct);
    // Atomically pin the same stale decision before replay. A pinned claim cannot be released,
    // but remains recoverable if the worker crashes or delivery fails.
    Task<DeferredApprovalRecord?> TryStartRecoveryAsync(DeferredApprovalRecord candidate, DateTimeOffset cutoff, CancellationToken ct)
        => Task.FromResult<DeferredApprovalRecord?>(null);
    /// <summary>
    /// Atomically resolves an unclaimed expired gate: removes it for <c>default_reject</c> (<paramref name="replacement"/> is null)
    /// or atomically replaces it with <paramref name="replacement"/> for <c>escalate(Role)</c>.
    /// Returns the expired record when the transition succeeded, or null if missing, already resolving, or not yet expired.
    /// </summary>
    Task<DeferredApprovalRecord?> TryResolveExpiredAsync(string scope, string requestId, DateTimeOffset now, DeferredApprovalRecord? replacement, CancellationToken ct);
    /// <summary>
    /// Backfills <see cref="DeferredApprovalRecord.ExpiresAt"/> for legacy records that lack a persisted deadline
    /// using <c>RequestedAt + roleSlas[RoleName]</c>.
    /// </summary>
    Task BackfillExpiresAtAsync(string scope, IReadOnlyDictionary<string, TimeSpan> roleSlas, CancellationToken ct);
    Task ReleaseClaimAsync(string scope, string requestId, CancellationToken ct);
    Task<DeferredApprovalRecord?> TryRemoveAsync(string scope, string requestId, CancellationToken ct);
}

public sealed class InMemoryDeferredApprovalStore : IDeferredApprovalStore
{
    private readonly ConcurrentDictionary<string, DeferredApprovalRecord> _rows = new(StringComparer.Ordinal);

    public Task UpsertAsync(DeferredApprovalRecord record, CancellationToken ct)
    {
        var key = Key(record.Scope, record.RequestId);
        // Preserve original RequestedAt/ExpiresAt on outbox redelivery.
        _rows.TryAdd(key, record);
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
            var next = current with
            {
                Resolving = true,
                ClaimedDecision = approved,
                ResolvingSince = current.ResolvingSince ?? DateTimeOffset.UtcNow
            };
            if (_rows.TryUpdate(key, next, current))
                return Task.FromResult<DeferredApprovalRecord?>(next);
        }
        return Task.FromResult<DeferredApprovalRecord?>(null);
    }

    public Task<DeferredApprovalRecord?> TryResolveExpiredAsync(
        string scope, string requestId, DateTimeOffset now, DeferredApprovalRecord? replacement, CancellationToken ct)
    {
        var key = Key(scope, requestId);
        while (_rows.TryGetValue(key, out var current))
        {
            if (current.Resolving || !current.IsExpired(now))
                return Task.FromResult<DeferredApprovalRecord?>(null);
            if (replacement is not null && string.Equals(replacement.RequestId, requestId, StringComparison.Ordinal))
            {
                if (_rows.TryUpdate(key, replacement, current))
                    return Task.FromResult<DeferredApprovalRecord?>(current);
                continue;
            }
            if (_rows.TryRemove(new KeyValuePair<string, DeferredApprovalRecord>(key, current)))
            {
                if (replacement is not null)
                    _rows.TryAdd(Key(replacement.Scope, replacement.RequestId), replacement);
                return Task.FromResult<DeferredApprovalRecord?>(current);
            }
        }
        return Task.FromResult<DeferredApprovalRecord?>(null);
    }

    public Task BackfillExpiresAtAsync(string scope, IReadOnlyDictionary<string, TimeSpan> roleSlas, CancellationToken ct)
    {
        var prefix = scope + "\n";
        foreach (var (key, current) in _rows)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal) || current.ExpiresAt is not null) continue;
            if (!roleSlas.TryGetValue(current.RoleName, out var sla)) continue;
            _rows.TryUpdate(key, current with { ExpiresAt = current.RequestedAt + sla }, current);
        }
        return Task.CompletedTask;
    }

    public Task ReleaseClaimAsync(string scope, string requestId, CancellationToken ct)
    {
        var key = Key(scope, requestId);
        while (_rows.TryGetValue(key, out var current))
        {
            if (current.RecoveryStarted) break;
            var next = current with { Resolving = false, ClaimedDecision = null, ResolvingSince = null };
            if (_rows.TryUpdate(key, next, current)) break;
        }
        return Task.CompletedTask;
    }

    public Task<DeferredApprovalRecord?> TryStartRecoveryAsync(DeferredApprovalRecord candidate, DateTimeOffset cutoff, CancellationToken ct)
    {
        var key = Key(candidate.Scope, candidate.RequestId);
        while (_rows.TryGetValue(key, out var current)
            && current.ClaimedDecision == candidate.ClaimedDecision && current.IsStaleClaim(cutoff))
        {
            var pinned = current with { RecoveryStarted = true };
            if (_rows.TryUpdate(key, pinned, current))
                return Task.FromResult<DeferredApprovalRecord?>(pinned);
        }
        return Task.FromResult<DeferredApprovalRecord?>(null);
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
            if (index >= 0) return Task.CompletedTask; // Preserve original RequestedAt/ExpiresAt on redelivery.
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
            rows[index] = rows[index] with
            {
                Resolving = true,
                ClaimedDecision = approved,
                ResolvingSince = rows[index].ResolvingSince ?? DateTimeOffset.UtcNow
            };
            Write(rows);
            return Task.FromResult<DeferredApprovalRecord?>(rows[index]);
        }
    }

    public Task<DeferredApprovalRecord?> TryResolveExpiredAsync(
        string scope, string requestId, DateTimeOffset now, DeferredApprovalRecord? replacement, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            var index = rows.FindIndex(r => r.Scope == scope && r.RequestId == requestId);
            if (index < 0 || rows[index].Resolving || !rows[index].IsExpired(now))
                return Task.FromResult<DeferredApprovalRecord?>(null);
            var expired = rows[index];
            if (replacement is not null && string.Equals(replacement.RequestId, requestId, StringComparison.Ordinal))
            {
                rows[index] = replacement;
            }
            else
            {
                rows.RemoveAt(index);
                if (replacement is not null && !rows.Any(r => r.Scope == replacement.Scope && r.RequestId == replacement.RequestId))
                    rows.Add(replacement);
            }
            Write(rows);
            return Task.FromResult<DeferredApprovalRecord?>(expired);
        }
    }

    public Task BackfillExpiresAtAsync(string scope, IReadOnlyDictionary<string, TimeSpan> roleSlas, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            bool changed = false;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.Scope != scope || r.ExpiresAt is not null) continue;
                if (!roleSlas.TryGetValue(r.RoleName, out var sla)) continue;
                rows[i] = r with { ExpiresAt = r.RequestedAt + sla };
                changed = true;
            }
            if (changed) Write(rows);
        }
        return Task.CompletedTask;
    }

    public Task ReleaseClaimAsync(string scope, string requestId, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            var index = rows.FindIndex(r => r.Scope == scope && r.RequestId == requestId);
            if (index >= 0 && !rows[index].RecoveryStarted)
            {
                rows[index] = rows[index] with { Resolving = false, ClaimedDecision = null, ResolvingSince = null };
                Write(rows);
            }
        }
        return Task.CompletedTask;
    }

    public Task<DeferredApprovalRecord?> TryStartRecoveryAsync(DeferredApprovalRecord candidate, DateTimeOffset cutoff, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            var index = rows.FindIndex(r => r.Scope == candidate.Scope && r.RequestId == candidate.RequestId);
            if (index < 0 || rows[index].ClaimedDecision != candidate.ClaimedDecision || !rows[index].IsStaleClaim(cutoff))
                return Task.FromResult<DeferredApprovalRecord?>(null);
            var pinned = rows[index] with { RecoveryStarted = true };
            rows[index] = pinned;
            Write(rows);
            return Task.FromResult<DeferredApprovalRecord?>(pinned);
        }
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
        PostgresPersistence.ExecuteSchemaDdl(_db, """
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
            """);
    }

    public async Task UpsertAsync(DeferredApprovalRecord record, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO autoorg_pending_approvals (scope, request_id, payload_json, requested_at, expires_at)
            VALUES (@scope, @id, @payload::jsonb, @at, @exp)
            ON CONFLICT (scope, request_id) DO NOTHING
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
        var next = current with
        {
            Resolving = true,
            ClaimedDecision = approved,
            ResolvingSince = current.ResolvingSince ?? DateTimeOffset.UtcNow
        };
        await using var update = new NpgsqlCommand(
            "UPDATE autoorg_pending_approvals SET payload_json = @payload::jsonb WHERE scope = @scope AND request_id = @id", conn, tx);
        update.Parameters.AddWithValue("payload", JsonSerializer.Serialize(next, JsonOpts));
        update.Parameters.AddWithValue("scope", scope);
        update.Parameters.AddWithValue("id", requestId);
        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return next;
    }

    public async Task<DeferredApprovalRecord?> TryResolveExpiredAsync(
        string scope, string requestId, DateTimeOffset now, DeferredApprovalRecord? replacement, CancellationToken ct)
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
        if (replacement is not null && string.Equals(replacement.RequestId, requestId, StringComparison.Ordinal))
        {
            await using var update = new NpgsqlCommand("""
                UPDATE autoorg_pending_approvals
                SET payload_json = @payload::jsonb, requested_at = @at, expires_at = @exp
                WHERE scope = @scope AND request_id = @id
                """, conn, tx);
            update.Parameters.AddWithValue("payload", JsonSerializer.Serialize(replacement, JsonOpts));
            update.Parameters.AddWithValue("at", replacement.RequestedAt);
            update.Parameters.AddWithValue("exp", replacement.ExpiresAt is { } rExp ? rExp : DBNull.Value);
            update.Parameters.AddWithValue("scope", scope);
            update.Parameters.AddWithValue("id", requestId);
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await using var delete = new NpgsqlCommand(
                "DELETE FROM autoorg_pending_approvals WHERE scope = @scope AND request_id = @id", conn, tx);
            delete.Parameters.AddWithValue("scope", scope);
            delete.Parameters.AddWithValue("id", requestId);
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            if (replacement is not null)
            {
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO autoorg_pending_approvals (scope, request_id, payload_json, requested_at, expires_at)
                    VALUES (@scope, @id, @payload::jsonb, @at, @exp)
                    ON CONFLICT (scope, request_id) DO NOTHING
                    """, conn, tx);
                insert.Parameters.AddWithValue("scope", replacement.Scope);
                insert.Parameters.AddWithValue("id", replacement.RequestId);
                insert.Parameters.AddWithValue("payload", JsonSerializer.Serialize(replacement, JsonOpts));
                insert.Parameters.AddWithValue("at", replacement.RequestedAt);
                insert.Parameters.AddWithValue("exp", replacement.ExpiresAt is { } rExp ? rExp : DBNull.Value);
                await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return current;
    }

    public async Task BackfillExpiresAtAsync(string scope, IReadOnlyDictionary<string, TimeSpan> roleSlas, CancellationToken ct)
    {
        if (roleSlas.Count == 0) return;
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var select = new NpgsqlCommand(
            "SELECT request_id, payload_json::text FROM autoorg_pending_approvals WHERE scope = @scope AND expires_at IS NULL FOR UPDATE", conn, tx);
        select.Parameters.AddWithValue("scope", scope);
        var toUpdate = new List<(string RequestId, DeferredApprovalRecord Updated)>();
        await using (var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var reqId = reader.GetString(0);
                var rec = JsonSerializer.Deserialize<DeferredApprovalRecord>(reader.GetString(1), JsonOpts);
                if (rec is null) continue;
                var exp = rec.ExpiresAt ?? (roleSlas.TryGetValue(rec.RoleName, out var sla) ? rec.RequestedAt + sla : (DateTimeOffset?)null);
                if (exp is not null)
                    toUpdate.Add((reqId, rec with { ExpiresAt = exp }));
            }
        }
        foreach (var (reqId, updated) in toUpdate)
        {
            await using var update = new NpgsqlCommand(
                "UPDATE autoorg_pending_approvals SET payload_json = @payload::jsonb, expires_at = @exp WHERE scope = @scope AND request_id = @id", conn, tx);
            update.Parameters.AddWithValue("payload", JsonSerializer.Serialize(updated, JsonOpts));
            update.Parameters.AddWithValue("exp", updated.ExpiresAt!.Value);
            update.Parameters.AddWithValue("scope", scope);
            update.Parameters.AddWithValue("id", reqId);
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task ReleaseClaimAsync(string scope, string requestId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            UPDATE autoorg_pending_approvals
            SET payload_json = payload_json || '{"resolving":false,"claimedDecision":null,"resolvingSince":null}'::jsonb
            WHERE scope = @scope AND request_id = @id
              AND (payload_json->>'recoveryStarted') IS DISTINCT FROM 'true'
            """, conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("id", requestId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<DeferredApprovalRecord?> TryStartRecoveryAsync(DeferredApprovalRecord candidate, DateTimeOffset cutoff, CancellationToken ct)
    {
        if (candidate.ClaimedDecision is not { } approved) return null;
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            UPDATE autoorg_pending_approvals
            SET payload_json = payload_json || '{"recoveryStarted":true}'::jsonb
            WHERE scope = @scope AND request_id = @id
              AND (payload_json->>'resolving')::boolean = true
              AND (payload_json->>'claimedDecision')::boolean = @approved
              AND COALESCE((payload_json->>'resolvingSince')::timestamptz, expires_at, requested_at) <= @cutoff
            RETURNING payload_json::text
            """, conn);
        cmd.Parameters.AddWithValue("scope", candidate.Scope);
        cmd.Parameters.AddWithValue("id", candidate.RequestId);
        cmd.Parameters.AddWithValue("approved", approved);
        cmd.Parameters.AddWithValue("cutoff", cutoff);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return raw is null ? null : JsonSerializer.Deserialize<DeferredApprovalRecord>(raw, JsonOpts);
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
