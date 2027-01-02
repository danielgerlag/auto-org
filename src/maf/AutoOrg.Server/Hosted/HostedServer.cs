using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

/// <summary>What `--profile hosted` adds to the host: many people instead of one, and a database instead of files.</summary>
internal sealed class HostedServer
{
    private const string KeyAlphabet = "abcdefghijklmnopqrstuvwxyz234567";
    public const int KeyLength = 20;
    private const int MaxNameLength = 200;

    private readonly ConcurrentDictionary<string, HostOwner> _owners = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HostedPerson> _people = new(StringComparer.Ordinal);
    private Func<string, HostOwner> _create = _ => throw new InvalidOperationException("The hosted server isn't ready.");

    public HostedServer(HostedOptions options)
    {
        Options = options;
        Database = ServerPlugins.Storage(options.StorageName, options.Plugins).OpenHosted(options.StorageOptions, options.Sealer);
        History = new HostedHistory(Database);
        Outbound = new OutboundHttp(publicOnly: true, options.TestOutbound);
        Actors = Database.Actors;
        StorageSelection.RequireDistributed(Actors);
        Reminders = Database.Reminders;
        Threads = Database.Threads;
        Access = new HostedAccess(this);
        DecisionKey = Database.For(IHostedAccountStore.Everyone).Update<string>("decision-key", known => known ?? RandomNumberGenerator.GetHexString(64, lowercase: true))!;
    }

    /// <summary>
    /// Names waiting decisions. The same on every replica and after a restart: work that is delivered again has to find the
    /// decision that was already asked for, or it asks a second time.
    /// </summary>
    public string DecisionKey { get; }

    internal bool PluginsStarted { get; init; }
    public HostedOptions Options { get; }
    public IHostedAccountStore Database { get; }
    public HostedAccess Access { get; }
    public HostedHistory History { get; }
    public OutboundHttp Outbound { get; }
    // One of each for all organizations: every reminder store holds a connection open to listen on.
    public IActorStateStore Actors { get; }
    public IReminderStore Reminders { get; }
    public IAgentThreadStore Threads { get; }

    public void Use(DesktopProfile profile)
        => _create = key =>
        {
            var store = Database.For(key);
            return new HostOwner(profile, key, store, new SealedSecretStore(store, Options.Sealer, key));
        };

    public HostOwner Owner(string key) => _owners.GetOrAdd(key, _create);

    public HostOwner OwnerOf(string orgId) => orgId.Length > KeyLength && orgId[KeyLength] == HostOwner.KeySeparator
        ? Owner(orgId[..KeyLength]) : throw new InvalidOperationException($"'{orgId}' doesn't belong to anyone on this server.");

    /// <summary>
    /// The person an identity stands for. Only the provider and its own name for them count: an email address can be given to
    /// somebody else. The key is random rather than computed, so that nobody can write text that contains it.
    /// </summary>
    public HostedPerson Recognize(string issuer, string subject, string? name)
    {
        name = Tidy(name);
        var known = _people.GetValueOrDefault($"{issuer}\n{subject}");
        if (known is not null && (name is null || name == known.Name)) return known;
        known = Database.Recognize(RandomNumberGenerator.GetString(KeyAlphabet, KeyLength), issuer, subject, name);
        return _people[$"{issuer}\n{subject}"] = known;
    }

    public IReadOnlyList<HostedPerson> People() => Database.People();

    private static string? Tidy(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var text = new string(name.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray()).Trim();
        return text.Length == 0 ? null : text.Length <= MaxNameLength ? text : text[..MaxNameLength];
    }

    /// <summary>Moves every stored secret to the newest key.</summary>
    public int RenewSecrets()
        => Database.SecretOwners()
            .Sum(owner => new SealedSecretStore(Database.For(owner), Options.Sealer, owner).Renew());

    /// <summary>Hides secrets in the server's own log, whoever they belong to.</summary>
    public string RedactForLog(string text) => _owners.Values.Aggregate(text, (t, owner) => owner.Connections.Redactor.Redact(t));
}

/// <summary>Conversations of one organization's agents in a store that all organizations share.</summary>
internal sealed class NamespacedThreadStore(string scope, IAgentThreadStore inner, TurnShare? share = null) : IAgentThreadStore
{
    /// <summary>What the engine puts in front of an agent's name for the list of work it already did.</summary>
    private const string Processed = "__agent_processed__:";

    private string Name(string agent) => agent.StartsWith(Processed, StringComparison.Ordinal) ? $"{Processed}{scope}::{agent[Processed.Length..]}" : $"{scope}::{agent}";

    public string BackendDescription => inner.BackendDescription;
    public string Capabilities => inner.Capabilities;
    public Task<JsonElement?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default) => inner.LoadAsync(Name(agentName), threadKey, ct);
    public Task SaveAsync(string agentName, string threadKey, JsonElement serializedSession, CancellationToken ct = default) => inner.SaveAsync(Name(agentName), threadKey, serializedSession, ct);
    public IReadOnlyList<string> ListThreadKeys(string agentName) => inner.ListThreadKeys(Name(agentName));
    public Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default) => inner.DeleteAsync(Name(agentName), threadKey, ct);
    public Task<IAsyncDisposable> AcquireDistributedLockAsync(string agentName, string threadKey, CancellationToken ct = default) => inner.AcquireDistributedLockAsync(Name(agentName), threadKey, ct);

    public async Task<IThreadTurn> OpenTurnAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        var place = share is null ? null : await share.EnterAsync(ct).ConfigureAwait(false);
        try { return new Turn(this, await inner.OpenTurnAsync(Name(agentName), threadKey, ct).ConfigureAwait(false), place); }
        catch
        {
            place?.Dispose();
            throw;
        }
    }

    private sealed class Turn(NamespacedThreadStore owner, IThreadTurn turn, IDisposable? place) : IThreadTurn
    {
        public Task<JsonElement?> LoadAsync(string name, CancellationToken ct) => turn.LoadAsync(owner.Name(name), ct);
        public Task SaveAsync(string name, JsonElement session, CancellationToken ct) => turn.SaveAsync(owner.Name(name), session, ct);
        public Task SaveWithProcessedAsync(string agent, JsonElement session, JsonElement processed, CancellationToken ct) => turn.SaveWithProcessedAsync(owner.Name(agent), session, processed, ct);
        public async ValueTask DisposeAsync()
        {
            try { await turn.DisposeAsync().ConfigureAwait(false); }
            finally { place?.Dispose(); }
        }
    }
}
