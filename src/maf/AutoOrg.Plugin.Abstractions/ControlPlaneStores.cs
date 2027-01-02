using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Server;

public static partial class OrgIdValidator
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z")]
    private static partial Regex ValidOrgIdRegex();

    public static bool IsValid(string? orgId)
        => !string.IsNullOrWhiteSpace(orgId) && ValidOrgIdRegex().IsMatch(orgId);

    public static void ThrowIfInvalid(string? orgId)
    {
        if (!IsValid(orgId))
            throw new ArgumentException(
                $"Invalid orgId '{orgId}'. Must match ^[A-Za-z0-9][A-Za-z0-9_-]{{0,63}}$ (no slashes, dots, or colons).");
    }
}

public sealed class DeploymentConflictException() : Exception(
    "The deployment changed or is incompatible. Refresh before retrying; use a fresh org ID for a different conservation program or actor store.");

public sealed record OrgDeploymentRecord(
    string OrgId,
    long Generation,
    string Status, // "active", "paused", or one of the constants below
    string OrgName,
    string OrgVersion,
    string ContractSha256,
    string LawSha256,
    string BundleJson,
    string RawAorgSource,
    string? BindingsToml,
    DateTimeOffset UpdatedAt,
    string UpgradePolicyName = "MigrateInPlace",
    string? Incarnation = null)
{
    /// <summary>
    /// The deployment incarnation's durable scope (its inbox): assigned by the registry at first deploy, kept across
    /// compatible updates, pause, and resume, and new after a delete and redeploy. A legacy record has
    /// none and keeps the bare org id.
    /// </summary>
    [JsonIgnore]
    public string InboxScope => string.IsNullOrEmpty(Incarnation) ? OrgId : Incarnation;

    public string? ConservationStoreId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConservationInboxLocator { get; init; }
    /// <summary>Stopped to be moved to another host, given to it for good, being received from one, or received but missing something it needs.</summary>
    public const string Moving = "moving", Moved = "moved", Arriving = "arriving", NeedsSetup = "needs_setup";
    /// <summary>Runs on no replica of this host.</summary>
    [JsonIgnore]
    public bool IsStopped => Status is Moving or Moved or Arriving or NeedsSetup;
    /// <summary>Only the move itself may change it, whatever else is asked for at the same time.</summary>
    [JsonIgnore]
    public bool IsMoving => Status is Moving or Moved or Arriving;
    public static bool IsMoveAction(string action) => action.StartsWith("move:", StringComparison.Ordinal);
    public const string DraftMode = "draft";
    public const string LiveMode = "live";
    /// <summary>Whether tools reach the outside world: `draft` (all simulated), `live`, or null when the host decides (`--mock-tools`).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolMode { get; init; }
    [JsonIgnore]
    public bool IsDraft => ToolMode == DraftMode;
    [JsonIgnore]
    public bool RequiresFreshState => ConservationStoreId is not null;

    public void ValidateSave(OrgDeploymentRecord? previous, string action)
    {
        if (action != "deploy" && (previous is null || Generation != previous.Generation))
            throw new DeploymentConflictException();
        if (previous is { IsMoving: true } && !IsMoveAction(action)) throw new DeploymentConflictException();
        if (previous is null || !(RequiresFreshState || previous.RequiresFreshState)) return;
        if (ContractSha256 != previous.ContractSha256 || ConservationStoreId != previous.ConservationStoreId ||
            ConservationInboxLocator != previous.ConservationInboxLocator ||
            (action != "deploy" && Incarnation != previous.Incarnation))
            throw new DeploymentConflictException();
    }

    public static string NewIncarnation(string orgId) => $"{orgId}#{Guid.NewGuid():N}";
}

public sealed record OrgDeploymentHistoryEntry(
    long Generation,
    string OrgVersion,
    string ContractSha256,
    string LawSha256,
    string Action,
    DateTimeOffset Timestamp);

/// <summary>
/// Durable multi-org registry powering `aorg-server --mode api` across horizontally scaled pods.
/// Implements the authoritative registry side of `specs/tla/MultiOrgControlPlane.tla`.
/// </summary>
public interface IOrgRegistryStore : IDisposable
{
    string BackendDescription { get; }
    bool SupportsConditionalDelete => false;
    /// <summary>Every save checks conservation compatibility against the current row atomically with publication,
    /// including ordinary replacements, and preserves the incarnation until deletion.</summary>
    bool SupportsAtomicConservationSave => false;
    Task<IReadOnlyList<OrgDeploymentRecord>> ListAsync(CancellationToken ct = default);
    /// <summary>The organizations whose id starts with <paramref name="prefix"/>.</summary>
    async Task<IReadOnlyList<OrgDeploymentRecord>> ListAsync(string prefix, CancellationToken ct = default)
        => (await ListAsync(ct).ConfigureAwait(false)).Where(o => o.OrgId.StartsWith(prefix, StringComparison.Ordinal)).ToList();
    Task<OrgDeploymentRecord?> GetAsync(string orgId, CancellationToken ct = default);
    Task<IReadOnlyList<OrgDeploymentHistoryEntry>> GetHistoryAsync(string orgId, CancellationToken ct = default);
    Task<OrgDeploymentRecord> SaveAsync(OrgDeploymentRecord record, string action, CancellationToken ct = default);
    Task<bool> DeleteAsync(string orgId, CancellationToken ct = default);
    Task<bool> DeleteIfCurrentAsync(OrgDeploymentRecord expected, CancellationToken ct = default)
        => throw new NotSupportedException("This registry does not support conditional retirement of a conservation deployment.");
    Task StartChangeListenerAsync(Func<string, long, Task> onOrgChanged, CancellationToken ct = default) => Task.CompletedTask;
    /// <summary>Has every process look at these organizations again, for a change that isn't in their records.</summary>
    Task AnnounceAsync(IReadOnlyCollection<string> orgIds, CancellationToken ct = default) => Task.CompletedTask;
}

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
    public bool IsStaleClaim(DateTimeOffset cutoff)
        => Resolving && ClaimedResponseJson is not null && (ResolvingSince ?? ExpiresAt ?? RequestedAt) <= cutoff;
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

public sealed record StoredDocument(string Name, string Json, string Version, string? Path = null);

/// <summary>
/// Where a host keeps what isn't an organization's own state: proposals, the passkey, connections, spending and history.
/// Everything belongs to one person. Documents are replaced only by someone who saw the current version, so any number of
/// processes can share a store.
/// </summary>
public interface IHostStore
{
    StoredDocument? Read(string name);
    /// <summary>Stores only when the current version is still <paramref name="expected"/> (null: when there is none).</summary>
    bool TryWrite(string name, string json, string? expected);
    void Delete(string name);
    IReadOnlyList<StoredDocument> List(string prefix);

    void Append(string log, string line);
    /// <summary>The newest entries, oldest first.</summary>
    IReadOnlyList<string> ReadLog(string log, int limit);

    /// <summary>Keeps a value that can be taken once, by whichever process is asked first. It can hold a secret, so it is never written readably.</summary>
    void Keep(string id, string value, TimeSpan lifetime);
    string? Take(string id);

    /// <summary>One holder at a time, in every process that shares the store.</summary>
    Task<IAsyncDisposable> LockAsync(string name, CancellationToken ct);
}


public interface ISharedOrgRegistryStore : IOrgRegistryStore;

public interface IPagedRoleTaskStore : IDeferredRoleTaskStore
{
    Task<(IReadOnlyList<DeferredRoleTaskRecord> Rows, int Total)> PageAsync(string scope, int offset, int limit, CancellationToken ct);
}

public interface IStoreErrorClassifier
{
    bool IsTransient(Exception error);
}

public interface IControlPlaneStorage : IStoreErrorClassifier
{
    string Name { get; }
    string RegisterAdoNetDriver();
    void ValidateHosted(IReadOnlyDictionary<string, string> options, Func<string, string?> variable);
    IHostedAccountStore OpenHosted(IReadOnlyDictionary<string, string> options, IHostSealer sealer);
    IOrgRegistryStore Registry(string connection);
    IOrgRegistryStore Registry(IReadOnlyDictionary<string, string>? options);
    IInboxStore OrderedInbox(IReadOnlyDictionary<string, string>? options);
    IDeferredRoleTaskStore Tasks(IReadOnlyDictionary<string, string>? options);
    IRoleTaskSignatureLedger Ledger(IReadOnlyDictionary<string, string>? options, string scope);
    string ActorStoreId(IReadOnlyDictionary<string, string>? options);
}

public interface IHostSealer
{
    string Seal(string value, string purpose);
    string Open(string value, string purpose);
}

public sealed record HostedPerson(string Key, string Issuer, string Subject, string Name);

public interface IHostedAccountStore : IHostedHistoryStore
{
    const string Everyone = "";
    IHostStore For(string owner);
    IReadOnlyList<string> OwnersWith(string prefix);
    IReadOnlyList<string> SecretOwners();
    HostedPerson Recognize(string key, string issuer, string subject, string? name);
    IReadOnlyList<HostedPerson> People();
    IActorStateStore Actors { get; }
    IReminderStore Reminders { get; }
    IAgentThreadStore Threads { get; }
    IOrgRegistryStore Registry();
    IDeferredRoleTaskStore Tasks();
}

public interface IHostedHistoryStore
{
    string Writer { get; }
    long LastId();
    List<(long Id, string Log, string Line)> Restore(string owner, string log, int limit);
    List<(long Id, string Log, string Line)> Follow(long after, string prefix, int limit);
    void Import(string owner, string log, string[] lines);
    Task AppendAsync(List<(string Owner, string Log, string Line)> batch, int? keep, CancellationToken stopping);
}
