using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Server;

namespace AutoOrg.Plugin.Testing;

/// <summary>Behavioral probes for disposable test data. Callers own supplied instances.</summary>
public static class ProviderChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string Id() => "probe" + Guid.NewGuid().ToString("N");

    public static void KeyValue(IMemoryStoreBackend first, IMemoryStoreBackend second)
    {
        var key = Id();
        var value = Id();
        Require(first.Kind == MemoryKind.Kv && second.Kind == MemoryKind.Kv, "Expected two KV stores.");
        first.WriteOrAppend(key, value, "tester");
        Require(first.ReadAll().Any(s => s.Contains(value, StringComparison.Ordinal)), "Missing KV write.");
        Require(!second.ReadAll().Any(s => s.Contains(value, StringComparison.Ordinal)), "KV write crossed host scopes.");
        var replacement = Id();
        first.WriteOrAppend(key, replacement, "tester");
        var updated = first.ReadAll();
        Require(!updated.Any(s => s.Contains(value, StringComparison.Ordinal)), "KV overwrite retained the old value.");
        Require(updated.Any(s => s.Contains(replacement, StringComparison.Ordinal)), "KV overwrite lost the replacement value.");
        Require(!second.ReadAll().Any(s => s.Contains(replacement, StringComparison.Ordinal)), "KV overwrite crossed host scopes.");
    }

    public static async Task ThreadAsync(IAgentThreadStore store, CancellationToken ct = default)
    {
        var key = Id();
        var session = JsonSerializer.SerializeToElement(new { key });
        try
        {
            await store.SaveAsync("Agent", key, session, ct);
            Require(await store.LoadAsync("Agent", key, ct) is { } value && JsonElement.DeepEquals(session, value), "Thread read differed from write.");
            Require(await store.LoadAsync("Other", key, ct) is null, "Thread state crossed agent scopes.");
        }
        finally { await store.DeleteAsync("Agent", key, CancellationToken.None); }
        Require(await store.LoadAsync("Agent", key, ct) is null, "Deleted thread remained visible.");
    }

    public static async Task FileAsync(IFileStore store, CancellationToken ct = default)
    {
        var scope = Id();
        var bytes = Guid.NewGuid().ToByteArray();
        var file = await store.PutBytesAsync(scope, bytes, "application/octet-stream", ct: ct);
        try
        {
            Require(file.Sha256 == OrgFile.ComputeSha256Hex(bytes), "File checksum mismatch.");
            Require(await store.ReadBytesAsync(scope, file.Id, ct: ct) is { } result && result.Bytes.SequenceEqual(bytes), "File bytes did not round-trip.");
            Require(await store.StatAsync(Id(), file.Id, ct) is null, "File crossed scopes.");
        }
        finally { await store.DeleteAsync(scope, file.Id, CancellationToken.None); }
        Require(await store.StatAsync(scope, file.Id, ct) is null, "Deleted file remained visible.");
    }

    public static async Task ActorAsync(IActorStateStore store, CancellationToken ct = default)
    {
        var key = Id();
        var actor = new ActorDecl("Probe", null, [], [], []);
        var state = new ActorInstanceState(new(), processedEnvelopeIds: [key]);
        await using (var turn = await store.OpenTurnAsync(actor.Name, key, ct))
            await turn.CommitAsync(state, ct: ct);
        var persisted = await store.LoadOneAsync(actor.Name, key, actor, ct);
        Require(persisted?.State.ProcessedEnvelopeIds.Contains(key) == true, "Committed message identity was lost.");
        Require(await store.LoadOneAsync(actor.Name, Id(), actor, ct) is null, "Actor state crossed keys.");
    }

    public static async Task ReminderAsync(IReminderStore store, CancellationToken ct = default)
    {
        var key = Id();
        try
        {
            await store.ScheduleAsync("Probe", key, "tick", key, TimeSpan.FromHours(1), ct: ct);
            Require((await store.ListActiveAsync(ct: ct)).Count(t => t.Key == key && t.ReminderName == "tick") == 1, "Expected a scheduled reminder.");
        }
        finally { await store.CancelAsync("Probe", key, "tick", CancellationToken.None); }
        Require(!(await store.ListActiveAsync(ct: ct)).Any(t => t.Key == key), "Cancelled reminder remained active.");
    }

    public static async Task InboxAsync(IInboxStore store, CancellationToken ct = default)
    {
        var id = Id();
        var envelope = new OrgEnvelope(id, id, "Client", "Desk", "Ping", new Dictionary<string, object?>());
        var entry = new InboxEntry(id, envelope, "lane", 0, new InboxAdmissionInfo(DateTimeOffset.UtcNow, "tester", "hash"), "receipt-" + id);
        var limits = new InboxLimits(5, 10);
        Require((await store.TryAdmitAsync(entry, limits, ct)).Decision == InboxAdmitDecision.Admitted, "First admission failed.");
        Require((await store.TryAdmitAsync(entry, limits, ct)).Decision == InboxAdmitDecision.Duplicate, "Duplicate admission was not recognized.");
        Require(await store.GetAsync(Id(), id, ct) is null, "Inbox entry crossed scopes.");
    }

    public static async Task SandboxAsync(IAgentSandboxProvider provider, SandboxProfileEntry profile, CancellationToken ct = default)
    {
        var key = Id();
        var result = await provider.AcquireAsync("Agent", key, profile, ct);
        try
        {
            await using var sandbox = result.Sandbox;
            Require(result.Lease.ThreadKey == key && result.Lease.SandboxId == sandbox.SandboxId, "Lease identity mismatch.");
            await sandbox.WriteFileTextAsync("probe.txt", key, ct);
            Require(await sandbox.ReadFileTextAsync("probe.txt", ct: ct) == key, "Workspace file did not round-trip.");
        }
        finally { await provider.DestroyAsync("Agent", key, purgeWorkspace: true, ct: CancellationToken.None); }
    }

    public static async Task ModelAsync(IOrgModelDriverFactory factory, OrgRuntimeConfig config)
    {
        await using var driver = factory.Create(config);
        Require(driver.Name == factory.Name, "Driver and factory names differ.");
        driver.Validate(config);
    }

    public static async Task MessagingAsync(IMessagingProviderFactory factory, MessagingConnection connection,
        MessagingOutput output, BrokerMessage message, CancellationToken ct = default)
    {
        Require(connection.Provider == factory.Provider && output.Connection == connection.Name, "Mismatched broker binding.");
        factory.Validate(connection, [], [output]);
        await using var provider = factory.Create(connection);
        await provider.SendAsync(output, message, ct);
    }

    public static void Storage(IControlPlaneStorage storage, IEnumerable<string> exports, Exception transient, Exception permanent)
    {
        Require(!string.IsNullOrWhiteSpace(storage.Name), "Missing storage name.");
        if (storage is IStorageCapabilities { Capabilities: { Hosted: not null } declared })
            declared.RequireHosted(storage.Name, exports);
        Require(storage.IsTransient(transient), "Expected a transient classification.");
        Require(!storage.IsTransient(permanent), "Expected a permanent classification.");
    }
}
