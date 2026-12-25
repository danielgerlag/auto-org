using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

internal sealed record HostedPerson(string Key, string Issuer, string Subject, string Name);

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
        Database = new HostedDatabase(options.Postgres, options.Sealer);
        History = new HostedHistory(Database);
        Outbound = new OutboundHttp(publicOnly: true, options.TestOutbound);
        Actors = new PostgresActorStateStore(Database.Db);
        Reminders = new PostgresReminderStore(Database.Db);
        Threads = new PostgresAgentThreadStore(Database.Db);
        Access = new HostedAccess(this);
        DecisionKey = Database.For(HostedDatabase.Everyone).Update<string>("decision-key", known => known ?? RandomNumberGenerator.GetHexString(64, lowercase: true))!;
    }

    /// <summary>
    /// Names waiting decisions. The same on every replica and after a restart: work that is delivered again has to find the
    /// decision that was already asked for, or it asks a second time.
    /// </summary>
    public string DecisionKey { get; }

    public HostedOptions Options { get; }
    public HostedDatabase Database { get; }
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
        known = Database.Run("""
            INSERT INTO autoorg_host_people (owner, issuer, subject, name) VALUES (@k, @i, @s, COALESCE(NULLIF(@n, ''), @s))
            ON CONFLICT (issuer, subject) DO UPDATE SET name = COALESCE(NULLIF(@n, ''), autoorg_host_people.name)
            RETURNING owner, issuer, subject, name
            """, Read, ("k", RandomNumberGenerator.GetString(KeyAlphabet, KeyLength)), ("i", issuer), ("s", subject), ("n", name ?? "")).Single();
        return _people[$"{issuer}\n{subject}"] = known;
    }

    public IReadOnlyList<HostedPerson> People() => Database.Run("SELECT owner, issuer, subject, name FROM autoorg_host_people ORDER BY created_at", Read);

    private static List<HostedPerson> Read(Npgsql.NpgsqlCommand command)
        => HostedDatabase.Rows(command, r => new HostedPerson(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)));

    private static string? Tidy(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var text = new string(name.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray()).Trim();
        return text.Length == 0 ? null : text.Length <= MaxNameLength ? text : text[..MaxNameLength];
    }

    /// <summary>Moves every stored secret to the newest key.</summary>
    public int RenewSecrets()
        => Database.Run("SELECT DISTINCT owner FROM autoorg_host_documents WHERE STARTS_WITH(name, 'secret-values/')", c => HostedDatabase.Rows(c, r => r.GetString(0)))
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
