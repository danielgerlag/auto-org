using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using Microsoft.AspNetCore.Http;
using Npgsql;

namespace AutoOrg.Server;

public sealed record DeferredRoleTaskRecord(
    string TaskId,
    string Scope,
    string CorrelationId,
    string ActorName,
    string ActorKey,
    string? KeyField,
    string RoleName,
    string TaskName,
    string BoundHash,
    IReadOnlyDictionary<string, object?> ContextArgs,
    RoleTaskSchema? Schema,
    IReadOnlyDictionary<string, object?> ActorStateSnapshot,
    DateTimeOffset RequestedAt,
    bool Resolving = false,
    string? ClaimedResponseJson = null,
    string? ClaimedPrincipalId = null,
    DateTimeOffset? ExpiresAt = null,
    string? EffectId = null,
    DateTimeOffset? ResolvingSince = null,
    bool RecoveryStarted = false,
    string? RootEnvelopeId = null)
{
    /// <summary>The response envelope, attributed to the inbox entry whose cascade parked this task so its receipt sees the outputs.</summary>
    public OrgEnvelope ResponseEnvelope(string envelopeId, Dictionary<string, object?> payload)
        => new(envelopeId, CorrelationId, RoleName, ActorName, TaskName, payload, RootEnvelopeId);

    public bool CanClaim(string responseJson, string principalId)
        => !Resolving || (string.Equals(ClaimedResponseJson, responseJson, StringComparison.Ordinal)
            && string.Equals(ClaimedPrincipalId, principalId, StringComparison.Ordinal));
    public bool IsExpired(DateTimeOffset now) => ExpiresAt is { } exp && now >= exp;
    internal bool IsStaleClaim(DateTimeOffset cutoff)
        => Resolving && ClaimedResponseJson is not null && (ResolvingSince ?? ExpiresAt ?? RequestedAt) <= cutoff;
}

public sealed record DeferredRoleTaskTimeoutEvent(
    DeferredRoleTaskRecord ExpiredTask,
    string Action,
    DeferredRoleTaskRecord? EscalatedTask);

/// <summary>
/// Durable out-of-band inbox for <c>--role-tasks deferred</c>.
/// <c>assign</c> parks the actor and records the role task here, then returns so the ingress call can finish.
/// Any replica that sees the store lists it from <c>GET /v1/role-tasks/pending</c> and completes it with
/// <c>POST /v1/role-tasks/{taskId}/respond</c>, which validates the typed response and delivers it to the actor.
/// </summary>
public sealed class DeferredRoleTaskInbox : IRoleTaskHandler
{
    private readonly IDeferredRoleTaskStore _store;
    private readonly string _scope;
    private readonly string? _idKey;
    private readonly TimeProvider _time;
    private volatile Dictionary<string, RoleDecl> _roles;

    public const string TimeoutClaimSentinel = "__timeout__";
    public const string TimeoutClaimPrincipal = "__role_task_timeout__";

    public Action<DeferredRoleTaskTimeoutEvent>? OnTimeout { get; set; }
    public Func<DeferredRoleTaskTimeoutEvent, CancellationToken, Task>? OnTimeoutAsync { get; set; }

    public DeferredRoleTaskInbox(
        IDeferredRoleTaskStore store,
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

    public async Task UpdateRolesAsync(IReadOnlyList<RoleDecl>? roles, CancellationToken ct = default)
    {
        var next = BuildRoleMap(roles);
        await ApplyRoleChangesAsync(_roles, next, ct).ConfigureAwait(false);
        _roles = next;
    }

    internal Task ApplyChangesFromAsync(DeferredRoleTaskInbox previous, CancellationToken ct)
        => ApplyRoleChangesAsync(previous._roles, _roles, ct);

    private async Task ApplyRoleChangesAsync(Dictionary<string, RoleDecl> previous, Dictionary<string, RoleDecl> next, CancellationToken ct)
    {
        var changes = new Dictionary<string, TimeSpan?>(StringComparer.Ordinal);
        foreach (var name in previous.Keys.Union(next.Keys, StringComparer.Ordinal))
        {
            var duration = next.GetValueOrDefault(name)?.SlaDuration;
            if (previous.GetValueOrDefault(name)?.SlaDuration == duration)
                continue;
            changes[name] = DurationParser.TryParse(duration, out var sla) ? sla : null;
        }
        if (changes.Count > 0)
            await _store.ApplyRoleSlasAsync(_scope, changes, ct).ConfigureAwait(false);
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

    public static DeferredRoleTaskInbox Create(
        OrgRuntimeConfig config,
        string scope,
        string? idKey = null,
        IReadOnlyList<RoleDecl>? roles = null,
        TimeProvider? timeProvider = null)
    {
        var binding = config.ActorBinding;
        var backend = binding?.Backend ?? "in_memory";
        IDeferredRoleTaskStore store;
        if (string.Equals(backend, "postgres", StringComparison.OrdinalIgnoreCase))
            store = new PostgresDeferredRoleTaskStore(PostgresConnectionSource.ForBinding(binding!.Options, "role_tasks.postgres"));
        else if (string.Equals(backend, "json_dir", StringComparison.OrdinalIgnoreCase))
        {
            var path = string.IsNullOrWhiteSpace(binding?.Path) ? "data/actors" : binding!.Path;
            var dir = Path.IsPathRooted(path)
                ? path
                : Path.Combine(config.BaseDirectory ?? Directory.GetCurrentDirectory(), path);
            store = new JsonFileDeferredRoleTaskStore(dir);
        }
        else
        {
            store = new InMemoryDeferredRoleTaskStore();
            if (!string.Equals(backend, "in_memory", StringComparison.OrdinalIgnoreCase))
                Console.Error.WriteLine($"[aorg-server] WARNING: deferred role task inbox is process-local for actor backend '{backend}'. Use postgres so every replica lists the same parked role tasks.");
        }
        return new DeferredRoleTaskInbox(store, scope, idKey ?? IdKeyFrom(config.ServerBinding), roles, timeProvider);
    }

    public static string? IdKeyFrom(ServerBindingEntry? server)
    {
        if (!string.IsNullOrWhiteSpace(server?.AdminApiKey)) return server.AdminApiKey;
        if (!string.IsNullOrWhiteSpace(server?.RoleTaskHmacSecret)) return server.RoleTaskHmacSecret;
        return null;
    }

    public async Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var record = new DeferredRoleTaskRecord(
            TaskIdFor(_scope, request.CorrelationId, request.ActorName, request.ActorKey, request.RoleName, request.TaskName, request.BoundHash, request.EffectId, _idKey),
            _scope,
            request.CorrelationId,
            request.ActorName,
            request.ActorKey,
            request.KeyField,
            request.RoleName,
            request.TaskName,
            request.BoundHash,
            request.ContextArgs,
            request.Schema,
            request.ActorStateSnapshot ?? new Dictionary<string, object?>(StringComparer.Ordinal),
            now,
            ExpiresAt: ComputeExpiresAt(request.RoleName, now),
            EffectId: request.EffectId,
            RootEnvelopeId: request.RootEnvelopeId);
        await _store.UpsertAsync(record, ct).ConfigureAwait(false);
        return new RoleTaskResponse(new Dictionary<string, object?>(StringComparer.Ordinal), "deferred", TimedOut: false, Reason: "PARKED") { Parked = true };
    }

    public async Task<IReadOnlyList<DeferredRoleTaskRecord>> ListAsync(CancellationToken ct = default)
    {
        await SweepExpiredAsync(ct: ct).ConfigureAwait(false);
        return await _store.ListAsync(_scope, ct).ConfigureAwait(false);
    }

    internal async Task<(IReadOnlyList<DeferredRoleTaskRecord> Rows, int Total)> PageAsync(int offset, int limit, CancellationToken ct)
    {
        await SweepExpiredAsync(ct: ct).ConfigureAwait(false);
        if (_store is JsonFileDeferredRoleTaskStore files) return files.Page(_scope, offset, limit);
        if (_store is PostgresDeferredRoleTaskStore postgres)
            return await postgres.PageAsync(_scope, offset, limit, ct).ConfigureAwait(false);
        var rows = await _store.ListAsync(_scope, ct).ConfigureAwait(false);
        return (rows.Skip(offset).Take(limit).ToArray(), rows.Count);
    }

    public async Task<IReadOnlyList<DeferredRoleTaskTimeoutEvent>> SweepExpiredAsync(
        Func<DeferredRoleTaskTimeoutEvent, Task>? onTimeout = null,
        CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var expired = await _store.ListExpiredAsync(_scope, now, ct).ConfigureAwait(false);
        if (expired.Count == 0) return [];
        var resolved = new List<DeferredRoleTaskTimeoutEvent>(expired.Count);
        foreach (var gate in expired)
        {
            var ev = await ResolveExpiredTaskAsync(gate, now, onTimeout, ct).ConfigureAwait(false);
            if (ev is not null) resolved.Add(ev);
        }
        return resolved;
    }

    public async Task<int> RecoverStalledResponsesAsync(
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
                if (gate is null || gate.ClaimedResponseJson is null) continue;
                if (string.Equals(gate.ClaimedResponseJson, TimeoutClaimSentinel, StringComparison.Ordinal))
                {
                    await engine.RecordRoleTaskSlaTimeoutAsync(
                        gate.CorrelationId,
                        gate.ActorName,
                        gate.ActorKey,
                        gate.RoleName,
                        gate.TaskName,
                        gate.BoundHash,
                        null,
                        $"rtto_{gate.TaskId}",
                        ct).ConfigureAwait(false);
                    await _store.TryRemoveAsync(_scope, gate.TaskId, CancellationToken.None).ConfigureAwait(false);
                    recovered++;
                    continue;
                }
                var respDict = DeserializeResponseDict(gate.ClaimedResponseJson);
                var payload = BuildResponsePayload(engine.ActiveBundle.Spec, gate, respDict, gate.ClaimedPrincipalId ?? "operator");
                var envelope = gate.ResponseEnvelope(ResponseEnvelopeId(gate.TaskId), payload);
                var handoff = await engine.SubmitExternalWithHandoffAsync(envelope, ct).ConfigureAwait(false);
                await engine.DeliverPendingAsync(handoff, ct).ConfigureAwait(false);
                await _store.TryRemoveAsync(_scope, gate.TaskId, CancellationToken.None).ConfigureAwait(false);
                recovered++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[role-tasks] stale response recovery failed for {_scope}/{candidate.TaskId}: {ex.Message}");
            }
        }
        return recovered;
    }

    public Task<IReadOnlyList<DeferredRoleTaskTimeoutEvent>> SweepExpiredAsync(
        OrgFabricEngine engine,
        CancellationToken ct = default)
        => SweepExpiredAsync(
            ev => engine.RecordRoleTaskSlaTimeoutAsync(
                ev.ExpiredTask.CorrelationId,
                ev.ExpiredTask.ActorName,
                ev.ExpiredTask.ActorKey,
                ev.ExpiredTask.RoleName,
                ev.ExpiredTask.TaskName,
                ev.ExpiredTask.BoundHash,
                ev.EscalatedTask?.RoleName,
                $"rtto_{ev.ExpiredTask.TaskId}",
                ct),
            ct);

    private async Task<DeferredRoleTaskTimeoutEvent?> ResolveExpiredTaskAsync(
        DeferredRoleTaskRecord gate,
        DateTimeOffset now,
        Func<DeferredRoleTaskTimeoutEvent, Task>? onTimeout,
        CancellationToken ct)
    {
        _roles.TryGetValue(gate.RoleName, out var roleDecl);
        DeferredRoleTaskRecord? replacement = null;
        string action = "expire";
        if (roleDecl is { TimeoutAction: "escalate", EscalateTarget: { Length: > 0 } target })
        {
            var escalatedId = TaskIdFor(
                _scope, gate.CorrelationId, gate.ActorName, gate.ActorKey,
                target, gate.TaskName, gate.BoundHash, gate.EffectId, _idKey);
            replacement = new DeferredRoleTaskRecord(
                escalatedId,
                _scope,
                gate.CorrelationId,
                gate.ActorName,
                gate.ActorKey,
                gate.KeyField,
                target,
                gate.TaskName,
                gate.BoundHash,
                gate.ContextArgs,
                gate.Schema,
                gate.ActorStateSnapshot,
                now,
                Resolving: false,
                ClaimedResponseJson: null,
                ClaimedPrincipalId: null,
                ExpiresAt: ComputeExpiresAt(target, now),
                EffectId: gate.EffectId,
                RootEnvelopeId: gate.RootEnvelopeId);
            action = "escalate";
        }

        var asyncHandler = onTimeout is not null
            ? onTimeout
            : (OnTimeoutAsync is { } cb ? (Func<DeferredRoleTaskTimeoutEvent, Task>)(e => cb(e, ct)) : null);

        if (replacement is null && asyncHandler is not null)
        {
            var claimed = await _store.TryClaimAsync(_scope, gate.TaskId, TimeoutClaimSentinel, TimeoutClaimPrincipal, ct).ConfigureAwait(false);
            if (claimed is null) return null;
            var expiredEv = new DeferredRoleTaskTimeoutEvent(claimed, action, null);
            try
            {
                await asyncHandler(expiredEv).ConfigureAwait(false);
            }
            catch
            {
                if (!_store.CommitsDecisionBeforeDelivery)
                    try { await _store.ReleaseClaimAsync(_scope, gate.TaskId, CancellationToken.None).ConfigureAwait(false); } catch { }
                throw;
            }
            try
            {
                await _store.TryRemoveAsync(_scope, gate.TaskId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[role-tasks] post-timeout cleanup failed for {_scope}/{gate.TaskId}: {ex.Message}");
            }
            OnTimeout?.Invoke(expiredEv);
            return expiredEv;
        }

        var resolvedGate = await _store.TryResolveExpiredAsync(_scope, gate.TaskId, now, replacement, ct).ConfigureAwait(false);
        if (resolvedGate is null) return null;

        var ev = new DeferredRoleTaskTimeoutEvent(resolvedGate, action, replacement);
        OnTimeout?.Invoke(ev);
        if (asyncHandler is not null) await asyncHandler(ev).ConfigureAwait(false);
        return ev;
    }

    internal async Task<IReadOnlyList<DeferredRoleTaskTimeoutEvent>> ResolveTimedOutMatchesAsync(
        string correlationId,
        string actorName,
        string actorKey,
        string roleName,
        string? taskName = null,
        CancellationToken ct = default)
    {
        var results = new List<DeferredRoleTaskTimeoutEvent>();
        results.AddRange(await SweepExpiredAsync(ct: ct).ConfigureAwait(false));
        var remaining = await _store.ListAsync(_scope, ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        foreach (var gate in remaining)
        {
            if (gate.Resolving) continue;
            if (!string.Equals(gate.CorrelationId, correlationId, StringComparison.Ordinal)
                || !string.Equals(gate.ActorName, actorName, StringComparison.Ordinal)
                || !string.Equals(gate.ActorKey, actorKey, StringComparison.Ordinal)
                || !string.Equals(gate.RoleName, roleName, StringComparison.Ordinal)
                || (!string.IsNullOrEmpty(taskName) && !string.Equals(gate.TaskName, taskName, StringComparison.Ordinal)))
                continue;
            var effectiveNow = gate.ExpiresAt is { } exp && exp > now ? exp : now;
            var ev = await ResolveExpiredTaskAsync(gate, effectiveNow, null, ct).ConfigureAwait(false);
            if (ev is not null) results.Add(ev);
        }
        return results;
    }

    internal string? IdKey => _idKey;
    internal Task<DeferredRoleTaskRecord?> ClaimAsync(string taskId, string responseJson, string principalId, CancellationToken ct)
        => _store.TryClaimAsync(_scope, taskId, responseJson, principalId, ct);
    internal Task ReleaseClaimAsync(string taskId, CancellationToken ct) => _store.ReleaseClaimAsync(_scope, taskId, ct);
    internal Task<DeferredRoleTaskRecord?> RemoveAsync(string taskId, CancellationToken ct) => _store.TryRemoveAsync(_scope, taskId, ct);

    public static string ResponseEnvelopeId(string taskId) => "rtr_" + taskId;

    public static Dictionary<string, object?> DeserializeResponseDict(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (doc.RootElement.ValueKind == JsonValueKind.Object)
            foreach (var p in doc.RootElement.EnumerateObject())
                dict[p.Name] = OrgValueTypes.FromJson(p.Value);
        return dict;
    }

    public static Dictionary<string, object?> BuildResponsePayload(
        OrgSpec spec,
        DeferredRoleTaskRecord gate,
        IReadOnlyDictionary<string, object?> validatedResponse,
        string principalId)
    {
        var actor = spec.Actors.FirstOrDefault(a => a.Name == gate.ActorName);
        return RoleTaskCodec.MaterializeResponsePayload(actor, gate.ActorKey, gate.RoleName, principalId, gate.BoundHash, validatedResponse);
    }

    public async Task<IResult> RespondAsync(
        OrgFabricEngine engine,
        string taskId,
        IReadOnlyDictionary<string, object?> rawResponse,
        string principal,
        string? reason,
        string signatureHex,
        long expiresAtUnix,
        SignedRoleTaskVerifier? verifier,
        ServerSecurityPolicy security,
        HttpContext ctx,
        string ingressPod,
        CancellationToken ct)
        => await RespondCoreAsync(
            engine.ActiveBundle.Spec,
            async (record, envelopeId, payload, submitCt) =>
            {
                var env = record.ResponseEnvelope(envelopeId, payload);
                var handoff = await engine.SubmitExternalWithHandoffAsync(env, submitCt).ConfigureAwait(false);
                return cascadeCt => engine.DeliverPendingAsync(handoff, cascadeCt);
            },
            taskId, rawResponse, principal, reason, signatureHex, expiresAtUnix, verifier, security, ctx, ingressPod, ct).ConfigureAwait(false);

    public Task<IResult> RespondAsync(
        OrgSpec spec,
        Func<DeferredRoleTaskRecord, string, Dictionary<string, object?>, CancellationToken, Task> submitResponse,
        string taskId,
        IReadOnlyDictionary<string, object?> rawResponse,
        string principal,
        string? reason,
        string signatureHex,
        long expiresAtUnix,
        SignedRoleTaskVerifier? verifier,
        ServerSecurityPolicy security,
        HttpContext ctx,
        string ingressPod,
        CancellationToken ct)
        => RespondCoreAsync(
            spec,
            async (record, envelopeId, payload, submitCt) =>
            {
                await submitResponse(record, envelopeId, payload, submitCt).ConfigureAwait(false);
                return null;
            },
            taskId, rawResponse, principal, reason, signatureHex, expiresAtUnix, verifier, security, ctx, ingressPod, ct);

    internal async Task<IResult> RespondCoreAsync(
        OrgSpec spec,
        Func<DeferredRoleTaskRecord, string, Dictionary<string, object?>, CancellationToken, Task<Func<CancellationToken, Task>?>> commitResponse,
        string taskId,
        IReadOnlyDictionary<string, object?> rawResponse,
        string principal,
        string? reason,
        string signatureHex,
        long expiresAtUnix,
        SignedRoleTaskVerifier? verifier,
        ServerSecurityPolicy security,
        HttpContext ctx,
        string ingressPod,
        CancellationToken ct)
    {
        if (verifier is null)
        {
            var denied = security.UnsignedRoleTaskFailure(ctx);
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

        DeferredRoleTaskRecord? pending;
        try
        {
            pending = await _store.FindAsync(_scope, taskId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
        {
            return TransientUnavailable(retryAfter);
        }
        if (pending is null)
            return Results.NotFound(new { resolved = false, applied = false, error = "Pending role task not found." });

        var now = _time.GetUtcNow();
        if (!pending.Resolving && pending.IsExpired(now))
        {
            try
            {
                var resolved = await ResolveExpiredTaskAsync(pending, now, null, ct).ConfigureAwait(false);
                if (resolved is not null)
                    return Results.NotFound(new { resolved = false, applied = false, error = "Pending role task has expired." });
                pending = await _store.FindAsync(_scope, taskId, ct).ConfigureAwait(false);
                if (pending is null || !pending.Resolving)
                    return Results.NotFound(new { resolved = false, applied = false, error = "Pending role task has expired." });
            }
            catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
            {
                return TransientUnavailable(retryAfter);
            }
        }

        var taskDecl = spec.RoleTaskDecls.FirstOrDefault(t => t.Name == pending.TaskName);
        Dictionary<string, object?> validatedResponse = new(rawResponse, StringComparer.Ordinal);
        string responseSha256 = "";
        if (taskDecl is not null)
        {
            if (!RoleTaskCodec.TryValidateResponse(spec, taskDecl, rawResponse, out validatedResponse, out var verr))
                return Results.Json(new { resolved = false, applied = false, error = verr }, statusCode: 400);
            responseSha256 = RoleTaskCodec.ComputeResponseSha256(taskDecl, validatedResponse);
        }

        if (security.JwtEnabled && ctx.User.Identity?.IsAuthenticated == true && string.IsNullOrWhiteSpace(signatureHex))
        {
            if (!security.TryAuthorizeJwtRoleTask(ctx, pending.RoleName, out var jwtPrincipal, out var jwtErr))
                return Results.Json(new { resolved = false, applied = false, error = jwtErr }, statusCode: 403);
            principal = jwtPrincipal;
        }
        else if (verifier is not null)
        {
            var signedResponse = new SignedRoleTaskResponse(
                pending.CorrelationId, pending.ActorName, pending.ActorKey, pending.RoleName, pending.TaskName,
                pending.BoundHash, taskId, principal, validatedResponse, responseSha256, expiresAtUnix, signatureHex, reason);
            if (!verifier.TryVerify(signedResponse, out var err))
                return Results.Json(new { resolved = false, applied = false, error = err }, statusCode: 403);
            bool consumed;
            string? usedErr;
            try { consumed = verifier.TryConsume(signedResponse, out usedErr); }
            catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter)) { return TransientUnavailable(retryAfter); }
            if (!consumed)
                return Results.Json(new { resolved = false, applied = false, error = usedErr }, statusCode: 409);
        }
        else if (security.JwtEnabled)
        {
            return Results.Json(new { resolved = false, applied = false, error = "Bearer JWT authentication is required to respond to role tasks." }, statusCode: 401);
        }

        var responseJson = JsonSerializer.Serialize(validatedResponse);
        DeferredRoleTaskRecord? claimed;
        try
        {
            claimed = await _store.TryClaimAsync(_scope, taskId, responseJson, principal, ct).ConfigureAwait(false);
            if (claimed is null)
            {
                var still = await _store.FindAsync(_scope, taskId, ct).ConfigureAwait(false);
                return still is null
                    ? Results.NotFound(new { resolved = false, applied = false, error = "Pending role task not found." })
                    : Results.Json(new { resolved = false, applied = false, error = "Pending role task is already being resolved with a different response." }, statusCode: 409);
            }
        }
        catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
        {
            return TransientUnavailable(retryAfter);
        }

        var payload = BuildResponsePayload(spec, claimed, validatedResponse, principal);
        var envelopeId = ResponseEnvelopeId(claimed.TaskId);
        Func<CancellationToken, Task>? deliverCascade;
        try
        {
            deliverCascade = await commitResponse(claimed, envelopeId, payload, ct).ConfigureAwait(false);
        }
        catch (OrgSecurityViolationException ex)
        {
            try { await _store.ReleaseClaimAsync(_scope, taskId, CancellationToken.None).ConfigureAwait(false); } catch { }
            return Results.Json(new { resolved = false, applied = false, error = ex.Message }, statusCode: 422);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_store.CommitsDecisionBeforeDelivery)
                try { await _store.ReleaseClaimAsync(_scope, taskId, CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
        catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
        {
            if (!_store.CommitsDecisionBeforeDelivery)
                try { await _store.ReleaseClaimAsync(_scope, taskId, CancellationToken.None).ConfigureAwait(false); } catch { }
            return TransientUnavailable(retryAfter);
        }
        catch (Exception ex) when (OrleansRoleTaskHttpErrors.IsTransientOrleansFailure(ex))
        {
            if (!_store.CommitsDecisionBeforeDelivery)
                try { await _store.ReleaseClaimAsync(_scope, taskId, CancellationToken.None).ConfigureAwait(false); } catch { }
            return OrleansRoleTaskHttpErrors.ServiceUnavailable(ctx, forRespond: true, ex);
        }
        catch (ActorBundleRejectedException ex)
        {
            // Only grains throw this, and their store has the decision already. It is delivered once the actor is migrated.
            Console.Error.WriteLine($"[role-tasks] response held for {_scope}/{taskId}: {ex.Message}");
            return Results.Json(new
            {
                resolved = false,
                applied = false,
                code = "bundle_rejected",
                error = $"The response is recorded, but {claimed.ActorName} is stopped, because its stored bundle does not meet the server's proof policy. It is applied once the actor is migrated.",
                ingressPod
            }, statusCode: StatusCodes.Status409Conflict);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[role-tasks] response delivery failed for {_scope}/{taskId}: {ex}");
            if (!_store.CommitsDecisionBeforeDelivery)
                try { await _store.ReleaseClaimAsync(_scope, taskId, CancellationToken.None).ConfigureAwait(false); } catch { }
            return Results.Json(new
            {
                resolved = false,
                applied = false,
                code = "internal_error",
                error = "Internal server error.",
                ingressPod
            }, statusCode: StatusCodes.Status500InternalServerError);
        }

        if (deliverCascade is not null)
        {
            try
            {
                await deliverCascade(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { await _store.TryRemoveAsync(_scope, taskId, CancellationToken.None).ConfigureAwait(false); } catch { }
                throw;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[role-tasks] post-commit cascade failed for {_scope}/{taskId}: {ex.Message}");
            }
        }
        try
        {
            await _store.TryRemoveAsync(_scope, taskId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[role-tasks] post-apply cleanup failed for {_scope}/{taskId}: {ex.Message}");
        }
        return Results.Json(new { resolved = true, applied = true, taskId, response = validatedResponse, ingressPod });
    }

    public static string TaskIdFor(
        string scope,
        string correlationId,
        string actorName,
        string actorKey,
        string roleName,
        string taskName,
        string boundHash,
        string? effectId,
        string? idKey = null)
    {
        var raw = string.Join("\n", scope, correlationId, actorName, actorKey, roleName, taskName, boundHash, effectId ?? "");
        var bytes = Encoding.UTF8.GetBytes(raw);
        var hash = string.IsNullOrWhiteSpace(idKey)
            ? SHA256.HashData(bytes)
            : HMACSHA256.HashData(Encoding.UTF8.GetBytes(idKey), bytes);
        return "rt_" + Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }
}

public interface IDeferredRoleTaskStore
{
    bool CommitsDecisionBeforeDelivery => false;
    Task UpsertAsync(DeferredRoleTaskRecord record, CancellationToken ct);
    Task<IReadOnlyList<DeferredRoleTaskRecord>> ListAsync(string scope, CancellationToken ct);
    Task<IReadOnlyList<DeferredRoleTaskRecord>> ListExpiredAsync(string scope, DateTimeOffset now, CancellationToken ct);
    Task<DeferredRoleTaskRecord?> FindAsync(string scope, string taskId, CancellationToken ct);
    Task<DeferredRoleTaskRecord?> TryClaimAsync(string scope, string taskId, string responseJson, string principalId, CancellationToken ct);
    Task<DeferredRoleTaskRecord?> TryStartRecoveryAsync(DeferredRoleTaskRecord candidate, DateTimeOffset cutoff, CancellationToken ct)
        => Task.FromResult<DeferredRoleTaskRecord?>(null);
    Task<DeferredRoleTaskRecord?> TryResolveExpiredAsync(string scope, string taskId, DateTimeOffset now, DeferredRoleTaskRecord? replacement, CancellationToken ct);
    Task ApplyRoleSlasAsync(string scope, IReadOnlyDictionary<string, TimeSpan?> roleSlas, CancellationToken ct);
    Task ReleaseClaimAsync(string scope, string taskId, CancellationToken ct);
    Task<DeferredRoleTaskRecord?> TryRemoveAsync(string scope, string taskId, CancellationToken ct);
}

// Publish changes under the same gate as inserts, including writes from an older mount.
internal sealed class RoleSlaGate
{
    private readonly Dictionary<(string Scope, string Role), (long Revision, TimeSpan? Sla)> _changes = [];
    public long Revision { get; private set; }

    public void Publish(string scope, IReadOnlyDictionary<string, TimeSpan?> changes)
    {
        Revision++;
        foreach (var (role, sla) in changes)
            _changes[(scope, role)] = (Revision, sla);
    }

    public DeferredRoleTaskRecord ForInsert(DeferredRoleTaskRecord task, long mountedAt = 0)
        => _changes.TryGetValue((task.Scope, task.RoleName), out var change) && change.Revision > mountedAt
            ? task with { ExpiresAt = task.RequestedAt + change.Sla }
            : task;
}

public sealed class InMemoryDeferredRoleTaskStore : IDeferredRoleTaskStore
{
    private readonly ConcurrentDictionary<string, DeferredRoleTaskRecord> _rows = new(StringComparer.Ordinal);
    private readonly RoleSlaGate _gate = new();

    public Task UpsertAsync(DeferredRoleTaskRecord record, CancellationToken ct)
    {
        lock (_gate) _rows.TryAdd(Key(record.Scope, record.TaskId), _gate.ForInsert(record));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DeferredRoleTaskRecord>> ListAsync(string scope, CancellationToken ct)
    {
        var prefix = scope + "\n";
        IReadOnlyList<DeferredRoleTaskRecord> rows = _rows
            .Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(kv => kv.Value)
            .OrderBy(r => r.RequestedAt).ThenBy(r => r.TaskId, StringComparer.Ordinal)
            .ToArray();
        return Task.FromResult(rows);
    }

    public Task<IReadOnlyList<DeferredRoleTaskRecord>> ListExpiredAsync(string scope, DateTimeOffset now, CancellationToken ct)
    {
        var prefix = scope + "\n";
        IReadOnlyList<DeferredRoleTaskRecord> rows = _rows
            .Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal) && !kv.Value.Resolving && kv.Value.IsExpired(now))
            .Select(kv => kv.Value)
            .OrderBy(r => r.ExpiresAt)
            .ToArray();
        return Task.FromResult(rows);
    }

    public Task<DeferredRoleTaskRecord?> FindAsync(string scope, string taskId, CancellationToken ct)
        => Task.FromResult(_rows.TryGetValue(Key(scope, taskId), out var row) ? row : null);

    public Task<DeferredRoleTaskRecord?> TryClaimAsync(string scope, string taskId, string responseJson, string principalId, CancellationToken ct)
    {
        var key = Key(scope, taskId);
        while (_rows.TryGetValue(key, out var current))
        {
            if (!current.CanClaim(responseJson, principalId))
                return Task.FromResult<DeferredRoleTaskRecord?>(null);
            var next = current with
            {
                Resolving = true,
                ClaimedResponseJson = responseJson,
                ClaimedPrincipalId = principalId,
                ResolvingSince = current.ResolvingSince ?? DateTimeOffset.UtcNow
            };
            if (_rows.TryUpdate(key, next, current))
                return Task.FromResult<DeferredRoleTaskRecord?>(next);
        }
        return Task.FromResult<DeferredRoleTaskRecord?>(null);
    }

    public Task<DeferredRoleTaskRecord?> TryResolveExpiredAsync(
        string scope, string taskId, DateTimeOffset now, DeferredRoleTaskRecord? replacement, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(ResolveExpired(scope, taskId, now, replacement is null ? null : _gate.ForInsert(replacement)));
    }

    private DeferredRoleTaskRecord? ResolveExpired(string scope, string taskId, DateTimeOffset now, DeferredRoleTaskRecord? replacement)
    {
        var key = Key(scope, taskId);
        while (_rows.TryGetValue(key, out var current))
        {
            if (current.Resolving || !current.IsExpired(now))
                return null;
            if (replacement is not null && string.Equals(replacement.TaskId, taskId, StringComparison.Ordinal))
            {
                if (_rows.TryUpdate(key, replacement, current))
                    return current;
                continue;
            }
            if (_rows.TryRemove(new KeyValuePair<string, DeferredRoleTaskRecord>(key, current)))
            {
                if (replacement is not null)
                    _rows.TryAdd(Key(replacement.Scope, replacement.TaskId), replacement);
                return current;
            }
        }
        return null;
    }

    public Task ApplyRoleSlasAsync(string scope, IReadOnlyDictionary<string, TimeSpan?> roleSlas, CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var key in _rows.Keys)
            {
                while (_rows.TryGetValue(key, out var current) && current.Scope == scope && current.ExpiresAt is null
                    && roleSlas.GetValueOrDefault(current.RoleName) is { } sla)
                {
                    if (_rows.TryUpdate(key, current with { ExpiresAt = current.RequestedAt + sla }, current)) break;
                }
            }
            _gate.Publish(scope, roleSlas);
        }
        return Task.CompletedTask;
    }

    public Task ReleaseClaimAsync(string scope, string taskId, CancellationToken ct)
    {
        var key = Key(scope, taskId);
        while (_rows.TryGetValue(key, out var current))
        {
            if (current.RecoveryStarted) break;
            var next = current with { Resolving = false, ClaimedResponseJson = null, ClaimedPrincipalId = null, ResolvingSince = null };
            if (_rows.TryUpdate(key, next, current)) break;
        }
        return Task.CompletedTask;
    }

    public Task<DeferredRoleTaskRecord?> TryStartRecoveryAsync(DeferredRoleTaskRecord candidate, DateTimeOffset cutoff, CancellationToken ct)
    {
        var key = Key(candidate.Scope, candidate.TaskId);
        while (_rows.TryGetValue(key, out var current)
            && string.Equals(current.ClaimedResponseJson, candidate.ClaimedResponseJson, StringComparison.Ordinal)
            && current.IsStaleClaim(cutoff))
        {
            var pinned = current with { RecoveryStarted = true };
            if (_rows.TryUpdate(key, pinned, current))
                return Task.FromResult<DeferredRoleTaskRecord?>(pinned);
        }
        return Task.FromResult<DeferredRoleTaskRecord?>(null);
    }

    public Task<DeferredRoleTaskRecord?> TryRemoveAsync(string scope, string taskId, CancellationToken ct)
        => Task.FromResult(_rows.TryRemove(Key(scope, taskId), out var row) ? row : null);

    private static string Key(string scope, string taskId) => scope + "\n" + taskId;
}

public sealed class JsonFileDeferredRoleTaskStore : IDeferredRoleTaskStore
{
    private static readonly ConcurrentDictionary<string, RoleSlaGate> Gates = new(StringComparer.Ordinal);
    private readonly string _path;
    private readonly RoleSlaGate _gate;
    private readonly long _mountedAt;

    public JsonFileDeferredRoleTaskStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.GetFullPath(Path.Combine(directory, "pending-role-tasks.json"));
        _gate = Gates.GetOrAdd(_path, _ => new RoleSlaGate());
        lock (_gate) _mountedAt = _gate.Revision;
    }

    // A parked task is usually appended once and read many times. Keep a bounded
    // index over our last atomic write. Check the exact bytes under the path gate
    // so a second mount or a file replacement can never be masked by a stale index.
    private const int MaxSnapshotBytes = 8 * 1024 * 1024;
    private sealed record Row(string Scope, string TaskId, DateTimeOffset RequestedAt, DateTimeOffset? ExpiresAt, int Start, int Length);
    private sealed class Snapshot
    {
        public readonly MemoryStream Bytes = new();
        public readonly List<Row> Rows = [];
        public ReadOnlyMemory<byte> Json => Bytes.GetBuffer().AsMemory(0, (int)Bytes.Length);

        public void Append(DeferredRoleTaskRecord task)
        {
            Bytes.Position = Math.Max(0, Bytes.Length - 1);
            Bytes.WriteByte(Rows.Count == 0 ? (byte)'[' : (byte)',');
            var start = (int)Bytes.Position;
            JsonSerializer.Serialize(Bytes, task, JsonOpts);
            Rows.Add(new(task.Scope, task.TaskId, task.RequestedAt, task.Resolving ? null : task.ExpiresAt, start, (int)Bytes.Position - start));
            Bytes.WriteByte((byte)']');
        }

        public DeferredRoleTaskRecord Decode(Row row)
            => JsonSerializer.Deserialize<DeferredRoleTaskRecord>(Json.Span.Slice(row.Start, row.Length), JsonOpts)!;
    }

    private Snapshot? _snapshot;

    private Snapshot? CurrentSnapshot()
    {
        if (_snapshot is { } current && File.Exists(_path) && AtomicFileIO.Matches(_path, current.Json)) return current;
        _snapshot = null;
        return null;
    }

    public Task UpsertAsync(DeferredRoleTaskRecord record, CancellationToken ct)
    {
        lock (_gate)
        {
            var snapshot = CurrentSnapshot();
            if (snapshot is null)
            {
                var rows = Read();
                if (rows.Any(r => r.Scope == record.Scope && r.TaskId == record.TaskId)) return Task.CompletedTask;
                snapshot = new Snapshot();
                foreach (var row in rows) snapshot.Append(row);
            }
            else if (snapshot.Rows.Any(r => r.Scope == record.Scope && r.TaskId == record.TaskId)) return Task.CompletedTask;

            // On a serialization or IO failure the next operation must reread disk.
            _snapshot = null;
            snapshot.Append(_gate.ForInsert(record, _mountedAt));
            AtomicFileIO.WriteBytes(_path, snapshot.Json.Span);
            if (snapshot.Json.Length <= MaxSnapshotBytes) _snapshot = snapshot;
        }
        return Task.CompletedTask;
    }

    internal (IReadOnlyList<DeferredRoleTaskRecord> Rows, int Total) Page(string scope, int offset, int limit)
    {
        lock (_gate)
        {
            if (CurrentSnapshot() is { } snapshot)
            {
                var rows = snapshot.Rows.Where(r => r.Scope == scope).ToArray();
                return (rows.OrderBy(r => r.RequestedAt).ThenBy(r => r.TaskId, StringComparer.Ordinal)
                    .Skip(offset).Take(limit).Select(snapshot.Decode).ToArray(), rows.Length);
            }
            var all = Read().Where(r => r.Scope == scope).ToArray();
            return (all.OrderBy(r => r.RequestedAt).ThenBy(r => r.TaskId, StringComparer.Ordinal)
                .Skip(offset).Take(limit).ToArray(), all.Length);
        }
    }

    public Task<IReadOnlyList<DeferredRoleTaskRecord>> ListAsync(string scope, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<DeferredRoleTaskRecord>>(Read().Where(r => r.Scope == scope).OrderBy(r => r.RequestedAt).ThenBy(r => r.TaskId, StringComparer.Ordinal).ToArray());
    }

    public Task<IReadOnlyList<DeferredRoleTaskRecord>> ListExpiredAsync(string scope, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (CurrentSnapshot() is { } snapshot)
                return Task.FromResult<IReadOnlyList<DeferredRoleTaskRecord>>(snapshot.Rows
                    .Where(r => r.Scope == scope && r.ExpiresAt <= now).OrderBy(r => r.ExpiresAt).Select(snapshot.Decode).ToArray());
            return Task.FromResult<IReadOnlyList<DeferredRoleTaskRecord>>(
                Read().Where(r => r.Scope == scope && !r.Resolving && r.IsExpired(now)).OrderBy(r => r.ExpiresAt).ToArray());
        }
    }

    public Task<DeferredRoleTaskRecord?> FindAsync(string scope, string taskId, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(Read().FirstOrDefault(r => r.Scope == scope && r.TaskId == taskId));
    }

    public Task<DeferredRoleTaskRecord?> TryClaimAsync(string scope, string taskId, string responseJson, string principalId, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            var index = rows.FindIndex(r => r.Scope == scope && r.TaskId == taskId);
            if (index < 0 || !rows[index].CanClaim(responseJson, principalId))
                return Task.FromResult<DeferredRoleTaskRecord?>(null);
            rows[index] = rows[index] with
            {
                Resolving = true,
                ClaimedResponseJson = responseJson,
                ClaimedPrincipalId = principalId,
                ResolvingSince = rows[index].ResolvingSince ?? DateTimeOffset.UtcNow
            };
            Write(rows);
            return Task.FromResult<DeferredRoleTaskRecord?>(rows[index]);
        }
    }

    public Task<DeferredRoleTaskRecord?> TryResolveExpiredAsync(
        string scope, string taskId, DateTimeOffset now, DeferredRoleTaskRecord? replacement, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            var index = rows.FindIndex(r => r.Scope == scope && r.TaskId == taskId);
            if (index < 0 || rows[index].Resolving || !rows[index].IsExpired(now))
                return Task.FromResult<DeferredRoleTaskRecord?>(null);
            var expired = rows[index];
            if (replacement is not null) replacement = _gate.ForInsert(replacement, _mountedAt);
            if (replacement is not null && string.Equals(replacement.TaskId, taskId, StringComparison.Ordinal))
                rows[index] = replacement;
            else
            {
                rows.RemoveAt(index);
                if (replacement is not null && !rows.Any(r => r.Scope == replacement.Scope && r.TaskId == replacement.TaskId))
                    rows.Add(replacement);
            }
            Write(rows);
            return Task.FromResult<DeferredRoleTaskRecord?>(expired);
        }
    }

    public Task ApplyRoleSlasAsync(string scope, IReadOnlyDictionary<string, TimeSpan?> roleSlas, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            bool changed = false;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.Scope != scope || r.ExpiresAt is not null) continue;
                if (roleSlas.GetValueOrDefault(r.RoleName) is not { } sla) continue;
                rows[i] = r with { ExpiresAt = r.RequestedAt + sla };
                changed = true;
            }
            if (changed) Write(rows);
            _gate.Publish(scope, roleSlas);
        }
        return Task.CompletedTask;
    }

    public Task ReleaseClaimAsync(string scope, string taskId, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            var index = rows.FindIndex(r => r.Scope == scope && r.TaskId == taskId);
            if (index >= 0 && !rows[index].RecoveryStarted)
            {
                rows[index] = rows[index] with { Resolving = false, ClaimedResponseJson = null, ClaimedPrincipalId = null, ResolvingSince = null };
                Write(rows);
            }
        }
        return Task.CompletedTask;
    }

    public Task<DeferredRoleTaskRecord?> TryStartRecoveryAsync(DeferredRoleTaskRecord candidate, DateTimeOffset cutoff, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            var index = rows.FindIndex(r => r.Scope == candidate.Scope && r.TaskId == candidate.TaskId);
            if (index < 0 || !string.Equals(rows[index].ClaimedResponseJson, candidate.ClaimedResponseJson, StringComparison.Ordinal) || !rows[index].IsStaleClaim(cutoff))
                return Task.FromResult<DeferredRoleTaskRecord?>(null);
            var pinned = rows[index] with { RecoveryStarted = true };
            rows[index] = pinned;
            Write(rows);
            return Task.FromResult<DeferredRoleTaskRecord?>(pinned);
        }
    }

    public Task<DeferredRoleTaskRecord?> TryRemoveAsync(string scope, string taskId, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Read();
            var row = rows.FirstOrDefault(r => r.Scope == scope && r.TaskId == taskId);
            if (row is null) return Task.FromResult<DeferredRoleTaskRecord?>(null);
            rows.RemoveAll(r => r.Scope == scope && r.TaskId == taskId);
            Write(rows);
            return Task.FromResult<DeferredRoleTaskRecord?>(row);
        }
    }

    private List<DeferredRoleTaskRecord> Read()
    {
        if (!File.Exists(_path)) return [];
        var json = AtomicFileIO.ReadAllText(_path);
        if (string.IsNullOrWhiteSpace(json)) return [];
        return JsonSerializer.Deserialize<List<DeferredRoleTaskRecord>>(json, JsonOpts) ?? [];
    }

    private void Write(List<DeferredRoleTaskRecord> rows) => AtomicFileIO.WriteAllText(_path, JsonSerializer.Serialize(rows, JsonOpts));

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}

public sealed class PostgresDeferredRoleTaskStore : IDeferredRoleTaskStore
{
    private readonly PostgresConnectionSource _db;
    private readonly long _mountedAt;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public PostgresDeferredRoleTaskStore(PostgresConnectionSource db)
    {
        _db = db;
        PostgresPersistence.ExecuteSchemaDdl(_db, """
            CREATE TABLE IF NOT EXISTS autoorg_pending_role_tasks (
                scope TEXT NOT NULL,
                task_id TEXT NOT NULL,
                payload_json JSONB NOT NULL,
                requested_at TIMESTAMPTZ NOT NULL,
                expires_at TIMESTAMPTZ,
                PRIMARY KEY (scope, task_id)
            );
            CREATE INDEX IF NOT EXISTS ix_autoorg_pending_role_tasks_expires
                ON autoorg_pending_role_tasks (scope, expires_at)
                WHERE expires_at IS NOT NULL;
            CREATE SEQUENCE IF NOT EXISTS autoorg_role_sla_revision;
            CREATE TABLE IF NOT EXISTS autoorg_role_sla_changes (
                scope TEXT NOT NULL,
                role_name TEXT NOT NULL,
                revision BIGINT NOT NULL,
                sla_ticks BIGINT,
                PRIMARY KEY (scope, role_name)
            );
            """);
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("SELECT nextval('autoorg_role_sla_revision')", conn);
        _mountedAt = (long)cmd.ExecuteScalar()!;
    }

    // Shared locks allow concurrent writers. A reload takes the exclusive lock before scanning,
    // so a writer either commits before the scan or sees the new policy in its next statement.
    private async Task<DeferredRoleTaskRecord> ForInsertAsync(
        DeferredRoleTaskRecord task, NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock_shared(hashtext('autoorg:role-sla'), hashtext(@scope));
            SELECT sla_ticks FROM autoorg_role_sla_changes
            WHERE scope = @scope AND role_name = @role AND revision > @mounted
            """, conn, tx);
        cmd.Parameters.AddWithValue("scope", task.Scope);
        cmd.Parameters.AddWithValue("role", task.RoleName);
        cmd.Parameters.AddWithValue("mounted", _mountedAt);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return task;
        return task with { ExpiresAt = reader.IsDBNull(0) ? null : task.RequestedAt + TimeSpan.FromTicks(reader.GetInt64(0)) };
    }

    public async Task UpsertAsync(DeferredRoleTaskRecord record, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        record = await ForInsertAsync(record, conn, tx, ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO autoorg_pending_role_tasks (scope, task_id, payload_json, requested_at, expires_at)
            VALUES (@scope, @id, @payload::jsonb, @at, @exp)
            ON CONFLICT (scope, task_id) DO NOTHING
            """, conn, tx);
        cmd.Parameters.AddWithValue("scope", record.Scope);
        cmd.Parameters.AddWithValue("id", record.TaskId);
        cmd.Parameters.AddWithValue("payload", JsonSerializer.Serialize(record, JsonOpts));
        cmd.Parameters.AddWithValue("at", record.RequestedAt);
        cmd.Parameters.AddWithValue("exp", record.ExpiresAt is { } exp ? exp : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    internal async Task<(IReadOnlyList<DeferredRoleTaskRecord> Rows, int Total)> PageAsync(
        string scope, int offset, int limit, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        // One statement keeps count and data on the same snapshot even when the page is empty.
        await using var cmd = new NpgsqlCommand("""
            SELECT totals.n, page.payload_json::text
            FROM (SELECT count(*)::int AS n FROM autoorg_pending_role_tasks WHERE scope = @scope) totals
            LEFT JOIN (
                SELECT requested_at, task_id, payload_json FROM autoorg_pending_role_tasks
                WHERE scope = @scope ORDER BY requested_at, task_id LIMIT @take OFFSET @skip
            ) page ON true
            ORDER BY page.requested_at, page.task_id
            """, conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("take", limit);
        cmd.Parameters.AddWithValue("skip", offset);
        var rows = new List<DeferredRoleTaskRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        int total = 0;
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            total = reader.GetInt32(0);
            if (!reader.IsDBNull(1)) rows.Add(JsonSerializer.Deserialize<DeferredRoleTaskRecord>(reader.GetString(1), JsonOpts)!);
        }
        return (rows, total);
    }

    public async Task<IReadOnlyList<DeferredRoleTaskRecord>> ListAsync(string scope, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_role_tasks WHERE scope = @scope ORDER BY requested_at, task_id", conn);
        cmd.Parameters.AddWithValue("scope", scope);
        var rows = new List<DeferredRoleTaskRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(JsonSerializer.Deserialize<DeferredRoleTaskRecord>(reader.GetString(0), JsonOpts)!);
        return rows;
    }

    public async Task<IReadOnlyList<DeferredRoleTaskRecord>> ListExpiredAsync(string scope, DateTimeOffset now, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT payload_json::text FROM autoorg_pending_role_tasks
            WHERE scope = @scope
              AND expires_at IS NOT NULL
              AND expires_at <= @now
              AND COALESCE((payload_json->>'resolving')::boolean, false) = false
            ORDER BY expires_at
            """, conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("now", now);
        var rows = new List<DeferredRoleTaskRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(JsonSerializer.Deserialize<DeferredRoleTaskRecord>(reader.GetString(0), JsonOpts)!);
        return rows;
    }

    public async Task<DeferredRoleTaskRecord?> FindAsync(string scope, string taskId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_role_tasks WHERE scope = @scope AND task_id = @id", conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("id", taskId);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return string.IsNullOrWhiteSpace(raw) ? null : JsonSerializer.Deserialize<DeferredRoleTaskRecord>(raw, JsonOpts);
    }

    public async Task<DeferredRoleTaskRecord?> TryClaimAsync(string scope, string taskId, string responseJson, string principalId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var select = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_role_tasks WHERE scope = @scope AND task_id = @id FOR UPDATE", conn, tx);
        select.Parameters.AddWithValue("scope", scope);
        select.Parameters.AddWithValue("id", taskId);
        var raw = await select.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        var current = JsonSerializer.Deserialize<DeferredRoleTaskRecord>(raw, JsonOpts);
        if (current is null || !current.CanClaim(responseJson, principalId))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        var next = current with
        {
            Resolving = true,
            ClaimedResponseJson = responseJson,
            ClaimedPrincipalId = principalId,
            ResolvingSince = current.ResolvingSince ?? DateTimeOffset.UtcNow
        };
        await using var update = new NpgsqlCommand(
            "UPDATE autoorg_pending_role_tasks SET payload_json = @payload::jsonb WHERE scope = @scope AND task_id = @id", conn, tx);
        update.Parameters.AddWithValue("payload", JsonSerializer.Serialize(next, JsonOpts));
        update.Parameters.AddWithValue("scope", scope);
        update.Parameters.AddWithValue("id", taskId);
        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return next;
    }

    public async Task<DeferredRoleTaskRecord?> TryResolveExpiredAsync(
        string scope, string taskId, DateTimeOffset now, DeferredRoleTaskRecord? replacement, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (replacement is not null)
            replacement = await ForInsertAsync(replacement, conn, tx, ct).ConfigureAwait(false);
        await using var select = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_role_tasks WHERE scope = @scope AND task_id = @id FOR UPDATE", conn, tx);
        select.Parameters.AddWithValue("scope", scope);
        select.Parameters.AddWithValue("id", taskId);
        var raw = await select.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        var current = JsonSerializer.Deserialize<DeferredRoleTaskRecord>(raw, JsonOpts);
        if (current is null || current.Resolving || !current.IsExpired(now))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        if (replacement is not null && string.Equals(replacement.TaskId, taskId, StringComparison.Ordinal))
        {
            await using var update = new NpgsqlCommand("""
                UPDATE autoorg_pending_role_tasks
                SET payload_json = @payload::jsonb, requested_at = @at, expires_at = @exp
                WHERE scope = @scope AND task_id = @id
                """, conn, tx);
            update.Parameters.AddWithValue("payload", JsonSerializer.Serialize(replacement, JsonOpts));
            update.Parameters.AddWithValue("at", replacement.RequestedAt);
            update.Parameters.AddWithValue("exp", replacement.ExpiresAt is { } exp ? exp : DBNull.Value);
            update.Parameters.AddWithValue("scope", scope);
            update.Parameters.AddWithValue("id", taskId);
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await using var del = new NpgsqlCommand(
                "DELETE FROM autoorg_pending_role_tasks WHERE scope = @scope AND task_id = @id", conn, tx);
            del.Parameters.AddWithValue("scope", scope);
            del.Parameters.AddWithValue("id", taskId);
            await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (replacement is not null)
            {
                await using var ins = new NpgsqlCommand("""
                    INSERT INTO autoorg_pending_role_tasks (scope, task_id, payload_json, requested_at, expires_at)
                    VALUES (@scope, @id, @payload::jsonb, @at, @exp)
                    ON CONFLICT (scope, task_id) DO NOTHING
                    """, conn, tx);
                ins.Parameters.AddWithValue("scope", replacement.Scope);
                ins.Parameters.AddWithValue("id", replacement.TaskId);
                ins.Parameters.AddWithValue("payload", JsonSerializer.Serialize(replacement, JsonOpts));
                ins.Parameters.AddWithValue("at", replacement.RequestedAt);
                ins.Parameters.AddWithValue("exp", replacement.ExpiresAt is { } exp ? exp : DBNull.Value);
                await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return current;
    }

    public async Task ApplyRoleSlasAsync(string scope, IReadOnlyDictionary<string, TimeSpan?> roleSlas, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (var publish = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(hashtext('autoorg:role-sla'), hashtext(@scope));
            INSERT INTO autoorg_role_sla_changes (scope, role_name, revision, sla_ticks)
            SELECT @scope, role_name, nextval('autoorg_role_sla_revision'), ticks
            FROM unnest(@roles, @ticks) AS changes(role_name, ticks)
            ON CONFLICT (scope, role_name) DO UPDATE
            SET revision = EXCLUDED.revision, sla_ticks = EXCLUDED.sla_ticks
            """, conn, tx))
        {
            publish.Parameters.AddWithValue("scope", scope);
            publish.Parameters.AddWithValue("roles", roleSlas.Keys.ToArray());
            publish.Parameters.AddWithValue("ticks", roleSlas.Values.Select(s => s?.Ticks).ToArray());
            await publish.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        var toUpdate = new List<(string TaskId, DeferredRoleTaskRecord Updated)>();
        await using (var select = new NpgsqlCommand(
            "SELECT task_id, payload_json::text FROM autoorg_pending_role_tasks WHERE scope = @scope AND expires_at IS NULL AND payload_json->>'roleName' = ANY(@roles) FOR UPDATE", conn, tx))
        {
            select.Parameters.AddWithValue("scope", scope);
            select.Parameters.AddWithValue("roles", roleSlas.Keys.ToArray());
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetString(0);
                var rec = JsonSerializer.Deserialize<DeferredRoleTaskRecord>(reader.GetString(1), JsonOpts);
                if (rec is null || rec.ExpiresAt is not null) continue;
                if (roleSlas.GetValueOrDefault(rec.RoleName) is not { } sla) continue;
                toUpdate.Add((id, rec with { ExpiresAt = rec.RequestedAt + sla }));
            }
        }
        foreach (var (id, updated) in toUpdate)
        {
            await using var upd = new NpgsqlCommand(
                "UPDATE autoorg_pending_role_tasks SET payload_json = @payload::jsonb, expires_at = @exp WHERE scope = @scope AND task_id = @id", conn, tx);
            upd.Parameters.AddWithValue("payload", JsonSerializer.Serialize(updated, JsonOpts));
            upd.Parameters.AddWithValue("exp", updated.ExpiresAt!.Value);
            upd.Parameters.AddWithValue("scope", scope);
            upd.Parameters.AddWithValue("id", id);
            await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task ReleaseClaimAsync(string scope, string taskId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            UPDATE autoorg_pending_role_tasks
            SET payload_json = payload_json || '{"resolving":false,"claimedResponseJson":null,"claimedPrincipalId":null,"resolvingSince":null}'::jsonb
            WHERE scope = @scope AND task_id = @id AND COALESCE((payload_json->>'recoveryStarted')::boolean, false) = false
            """, conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("id", taskId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<DeferredRoleTaskRecord?> TryStartRecoveryAsync(DeferredRoleTaskRecord candidate, DateTimeOffset cutoff, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var select = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_role_tasks WHERE scope = @scope AND task_id = @id FOR UPDATE", conn, tx);
        select.Parameters.AddWithValue("scope", candidate.Scope);
        select.Parameters.AddWithValue("id", candidate.TaskId);
        var raw = await select.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        var current = JsonSerializer.Deserialize<DeferredRoleTaskRecord>(raw, JsonOpts);
        if (current is null || !string.Equals(current.ClaimedResponseJson, candidate.ClaimedResponseJson, StringComparison.Ordinal) || !current.IsStaleClaim(cutoff))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        var pinned = current with { RecoveryStarted = true };
        await using var update = new NpgsqlCommand(
            "UPDATE autoorg_pending_role_tasks SET payload_json = @payload::jsonb WHERE scope = @scope AND task_id = @id", conn, tx);
        update.Parameters.AddWithValue("payload", JsonSerializer.Serialize(pinned, JsonOpts));
        update.Parameters.AddWithValue("scope", candidate.Scope);
        update.Parameters.AddWithValue("id", candidate.TaskId);
        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return pinned;
    }

    public async Task<DeferredRoleTaskRecord?> TryRemoveAsync(string scope, string taskId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "DELETE FROM autoorg_pending_role_tasks WHERE scope = @scope AND task_id = @id RETURNING payload_json::text", conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("id", taskId);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return string.IsNullOrWhiteSpace(raw) ? null : JsonSerializer.Deserialize<DeferredRoleTaskRecord>(raw, JsonOpts);
    }
}
