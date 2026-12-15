using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Orleans;
using Orleans;

namespace AutoOrg.Server;

/// <summary>
/// <see cref="IDeferredApprovalStore"/> over the cluster-wide <see cref="IOrgApprovalInboxGrain"/>,
/// so every silo lists and decides the same parked gates.
/// </summary>
internal sealed class OrleansDeferredApprovalStore(IGrainFactory grains) : IDeferredApprovalStore
{
    private IOrgApprovalInboxGrain Inbox(string scope) => grains.GetGrain<IOrgApprovalInboxGrain>(scope);

    public Task UpsertAsync(DeferredApprovalRecord record, CancellationToken ct)
        => Inbox(record.Scope).UpsertAsync(ToDto(record));

    public async Task<IReadOnlyList<DeferredApprovalRecord>> ListAsync(string scope, CancellationToken ct)
        => (await Inbox(scope).ListAsync().ConfigureAwait(false)).Select(g => FromDto(scope, g)).ToList();

    public async Task<IReadOnlyList<DeferredApprovalRecord>> ListExpiredAsync(string scope, DateTimeOffset now, CancellationToken ct)
        => (await Inbox(scope).ListExpiredAsync(now).ConfigureAwait(false)).Select(g => FromDto(scope, g)).ToList();

    public async Task<DeferredApprovalRecord?> FindAsync(string scope, string requestId, CancellationToken ct)
        => await Inbox(scope).FindAsync(requestId).ConfigureAwait(false) is { } g ? FromDto(scope, g) : null;

    public async Task<DeferredApprovalRecord?> TryClaimAsync(string scope, string requestId, bool approved, CancellationToken ct)
        => await Inbox(scope).TryClaimAsync(requestId, approved).ConfigureAwait(false) is { } g ? FromDto(scope, g) : null;

    public async Task<DeferredApprovalRecord?> TryResolveExpiredAsync(
        string scope, string requestId, DateTimeOffset now, DeferredApprovalRecord? replacement, CancellationToken ct)
        => await Inbox(scope).TryResolveExpiredAsync(requestId, now, replacement is null ? null : ToDto(replacement)).ConfigureAwait(false) is { } g
            ? FromDto(scope, g)
            : null;

    public Task BackfillExpiresAtAsync(string scope, IReadOnlyDictionary<string, TimeSpan> roleSlas, CancellationToken ct)
        => Inbox(scope).BackfillExpiresAtAsync(new Dictionary<string, TimeSpan>(roleSlas, StringComparer.Ordinal));

    public Task ReleaseClaimAsync(string scope, string requestId, CancellationToken ct)
        => Inbox(scope).ReleaseClaimAsync(requestId);

    public async Task<DeferredApprovalRecord?> TryRemoveAsync(string scope, string requestId, CancellationToken ct)
        => await Inbox(scope).TryRemoveAsync(requestId).ConfigureAwait(false) is { } g ? FromDto(scope, g) : null;

    private static PendingApprovalGateDto ToDto(DeferredApprovalRecord r) => new()
    {
        RequestId = r.RequestId,
        CorrelationId = r.CorrelationId,
        ActorName = r.ActorName,
        ActorKey = r.ActorKey,
        KeyField = r.KeyField,
        RoleName = r.RoleName,
        BoundHash = r.BoundHash,
        ActorStateJson = r.ActorStateSnapshot.ToDictionary(kv => kv.Key, kv => JsonSerializer.Serialize(kv.Value), StringComparer.Ordinal),
        RequestedAt = r.RequestedAt,
        Resolving = r.Resolving,
        ClaimedDecision = r.ClaimedDecision,
        ExpiresAt = r.ExpiresAt
    };

    private static DeferredApprovalRecord FromDto(string scope, PendingApprovalGateDto g) => new(
        g.RequestId,
        scope,
        g.CorrelationId,
        g.ActorName,
        g.ActorKey,
        g.KeyField,
        g.RoleName,
        g.BoundHash,
        g.ActorStateJson.ToDictionary(kv => kv.Key, kv => ServerJsonHelpers.DeserializeScalar(kv.Value), StringComparer.Ordinal),
        g.RequestedAt,
        g.Resolving,
        g.ClaimedDecision,
        g.ExpiresAt);
}

/// <summary>
/// Human approval gates for <c>--cluster orleans</c>. A grain's <c>request_approval</c> outbox item parks the gate
/// in the cluster-wide inbox; a decision delivers <c>ApprovalGranted</c> to the gated actor grain.
/// <c>auto</c> mode decides each gate as soon as it is parked.
/// </summary>
internal sealed class OrleansApprovalGateway
{
    private readonly OrgBundle _bundle;
    private readonly IGrainFactory _grains;
    private readonly bool _autoApprove;

    public OrleansApprovalGateway(OrgBundle bundle, IGrainFactory grains, OrgRuntimeConfig config, bool autoApprove)
    {
        _bundle = bundle;
        _grains = grains;
        _autoApprove = autoApprove;
        Inbox = new DeferredApprovalInbox(
            new OrleansDeferredApprovalStore(grains), bundle.Spec.Name, DeferredApprovalInbox.IdKeyFrom(config.ServerBinding), bundle.Spec.Roles);
    }

    public DeferredApprovalInbox Inbox { get; }

    public async Task ParkAsync(HumanApprovalRequest request, CancellationToken ct)
    {
        await Inbox.RequestApprovalAsync(request, ct).ConfigureAwait(false);
        if (!_autoApprove) return;
        var requestId = DeferredApprovalInbox.RequestIdFor(
            _bundle.Spec.Name, request.CorrelationId, request.ActorName, request.ActorKey, request.RoleName,
            request.BoundHash, request.EffectId, Inbox.IdKey);
        // Runs outside the grain turn that parked the gate; delivering into that same grain inline would deadlock.
        _ = Task.Run(async () =>
        {
            try
            {
                var gate = await Inbox.ClaimAsync(requestId, approved: true, CancellationToken.None).ConfigureAwait(false);
                if (gate is null) return;
                await SubmitGrantedAsync(gate, DeferredApprovalInbox.GrantedEnvelopeId(gate.RequestId), DeferredApprovalInbox.GrantedPayload(gate), CancellationToken.None).ConfigureAwait(false);
                await Inbox.RemoveAsync(requestId, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                try { await Inbox.ReleaseClaimAsync(requestId, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        });
    }

    public async Task SubmitGrantedAsync(DeferredApprovalRecord gate, string envelopeId, Dictionary<string, object?> payload, CancellationToken ct)
    {
        var actor = _bundle.Spec.Actors.FirstOrDefault(a => a.Name == gate.ActorName)
            ?? throw new OrgSecurityViolationException($"Unknown actor '{gate.ActorName}' for approval '{gate.RequestId}'.");
        var dto = new OrleansEnvelopeDto
        {
            EnvelopeId = envelopeId,
            CorrelationId = gate.CorrelationId,
            Sender = gate.RoleName,
            Target = gate.ActorName,
            MsgType = "ApprovalGranted",
            PayloadJson = payload.ToDictionary(kv => kv.Key, kv => JsonSerializer.Serialize(kv.Value), StringComparer.Ordinal)
        };
        var outcome = await OrleansOrgRouter.DeliverAsync(_grains, actor, gate.ActorKey, dto).ConfigureAwait(false);
        if (outcome == "ApprovalGateExpired")
            throw new OrgSecurityViolationException($"Approval gate '{gate.RequestId}' already expired by its role SLA.");
    }

    public Task HandleReminderTimeoutAsync(
        string correlationId, string actorName, string actorKey, string roleName, CancellationToken ct = default)
        => Inbox.ResolveTimedOutMatchesAsync(correlationId, actorName, actorKey, roleName, ct);

    public async Task NotifyActorTimeoutAsync(DeferredApprovalTimeoutEvent ev)
    {
        var actor = _bundle.Spec.Actors.FirstOrDefault(a => a.Name == ev.ExpiredGate.ActorName);
        if (actor is null || actor.IsStateless) return;
        try
        {
            await OrleansOrgRouter.ResolveSlaTimeoutAsync(
                _grains, actor, ev.ExpiredGate.ActorKey,
                ev.ExpiredGate.RoleName, ev.ExpiredGate.CorrelationId, ev.ExpiredGate.BoundHash).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[approvals] Orleans actor SLA sync failed for {ev.ExpiredGate.ActorName}[{ev.ExpiredGate.ActorKey}]: {ex.Message}");
        }
    }
}
