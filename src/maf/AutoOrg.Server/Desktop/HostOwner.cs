using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoOrg.Server;

/// <summary>
/// One person and everything a host keeps for them. A desktop host has one, whose organizations have plain ids. On a
/// server for several people each has a random key that starts the ids of their organizations inside the server, so an id
/// from outside can only ever mean one of the asker's own.
/// </summary>
internal sealed class HostOwner
{
    public const char KeySeparator = '-';
    public const string AuditLog = "audit";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly DesktopProfile _profile;

    public HostOwner(DesktopProfile profile, string key, IHostStore store, ISecretStore secrets)
    {
        _profile = profile;
        Key = key;
        Store = store;
        Passkey = new OwnerPasskey(store, profile.Origin);
        Proposals = new ChangeProposalStore(store);
        // A computer with one user has nobody to share with.
        SlowLocks = new(key.Length == 0 ? 1_000 : 2);
        Connections = new DesktopConnections(profile, this, secrets);
    }

    public string Key { get; }
    public string Prefix => Key.Length == 0 ? "" : Key + KeySeparator;
    public IHostStore Store { get; }
    public OwnerPasskey Passkey { get; }
    public ChangeProposalStore Proposals { get; }
    public DesktopConnections Connections { get; }
    public TurnShare Turns { get; } = new(3);
    /// <summary>For what keeps a lock of the gate while it waits for somebody's service. Pausing and approving never count.</summary>
    public TurnShare SlowLocks { get; }

    public bool Owns(string orgId) => orgId.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>The id an organization has inside the host.</summary>
    public string Inside(string id) => Prefix + id;
    /// <summary>The id its owner knows it by.</summary>
    public string Outside(string orgId) => Owns(orgId) ? orgId[Prefix.Length..] : orgId;

    public Task<IReadOnlyList<OrgDeploymentRecord>> OrgsAsync(CancellationToken ct) => _profile.Registry.ListAsync(Prefix, ct);

    public void Audit(object entry) => Store.Append(AuditLog, JsonSerializer.Serialize(entry, Json));

    public IReadOnlyList<JsonNode?> ReadAudit(int limit) => Store.ReadLog(AuditLog, limit).Select(line =>
    {
        try { return JsonNode.Parse(line); }
        catch (JsonException) { return null; }
    }).ToList();
}
