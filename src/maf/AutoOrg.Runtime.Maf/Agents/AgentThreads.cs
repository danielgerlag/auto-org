using System.Collections.Concurrent;
using System.Text.Json;
using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// Serializes agent turns and remembers which envelopes they processed. A threaded agent's turns queue on its
/// conversation; any other agent's queue on the envelope. The process-local lock is always taken before the store's.
/// </summary>
internal sealed class AgentThreads(IAgentThreadStore store, ReceiverWaitMeter waits)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    /// <summary>The lock a threaded activation will queue on, or null when it has no conversation.</summary>
    public (string Name, bool IsBusy)? FindConversationLock(AgentActivation activation)
    {
        if (activation.ThreadKey is null) return null;
        var (name, gate) = LockFor(activation);
        return (name, gate.CurrentCount == 0);
    }

    /// <summary>
    /// Takes the activation's lock. <paramref name="ingressWait"/> is its place in the ingress queue, given up as soon as
    /// the local lock is held.
    /// </summary>
    public async Task<AgentThread> EnterAsync(AgentActivation activation, IDisposable? ingressWait, CancellationToken ct)
    {
        using var wait = activation.ThreadKey is not null ? waits.Begin("agent") : null;
        return await OpenAsync(activation, ingressWait, ct).ConfigureAwait(false);
    }

    /// <summary>Marks an envelope processed after its turn gave up the lock, keeping what other turns saved since.</summary>
    public async Task MarkProcessedAsync(AgentActivation activation, CancellationToken ct)
    {
        await using var thread = await OpenAsync(activation, ingressWait: null, ct).ConfigureAwait(false);
        await thread.LoadProcessedAsync(ct).ConfigureAwait(false);
        await thread.SaveAsync(session: null, markProcessed: true, ct).ConfigureAwait(false);
    }

    private async Task<AgentThread> OpenAsync(AgentActivation activation, IDisposable? ingressWait, CancellationToken ct)
    {
        var (_, gate) = LockFor(activation);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ingressWait?.Dispose();
            var (owner, key) = AddressOf(activation);
            return new AgentThread(activation, await store.OpenTurnAsync(owner, key, ct).ConfigureAwait(false), gate);
        }
        catch
        {
            gate.Release();
            throw;
        }
    }

    private (string Name, SemaphoreSlim Gate) LockFor(AgentActivation activation)
    {
        var (owner, key) = AddressOf(activation);
        var name = $"{owner}::{key}";
        return (name, _locks.GetOrAdd(name, _ => new SemaphoreSlim(1, 1)));
    }

    private static (string Owner, string Key) AddressOf(AgentActivation activation)
        => activation.ThreadKey is { } key
            ? (activation.Agent.Name, key)
            : (AgentThread.ProcessedName(activation.Agent.Name), activation.EnvelopeId);
}

/// <summary>A held agent thread: its saved session and the envelope ids it processed.</summary>
internal sealed class AgentThread(AgentActivation activation, IThreadTurn turn, SemaphoreSlim gate) : IAsyncDisposable
{
    private readonly string _agentName = activation.Agent.Name;
    private readonly string _processedName = ProcessedName(activation.Agent.Name);
    private readonly HashSet<string> _processed = new(StringComparer.Ordinal);

    public static string ProcessedName(string agentName) => $"__agent_processed__:{agentName}";

    /// <summary>Loads the processed envelope ids and returns whether this activation's is among them.</summary>
    public async Task<bool> LoadProcessedAsync(CancellationToken ct)
    {
        var saved = await turn.LoadAsync(_processedName, ct).ConfigureAwait(false);
        if (saved is { ValueKind: JsonValueKind.Array } ids)
        {
            foreach (var item in ids.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("envelope_id", out var id) && id.ValueKind == JsonValueKind.String)
                    _processed.Add(id.GetString()!);
                else if (item.ValueKind == JsonValueKind.String)
                    _processed.Add(item.GetString()!);
            }
        }
        return _processed.Contains(activation.EnvelopeId);
    }

    public Task<JsonElement?> LoadSessionAsync(CancellationToken ct) => turn.LoadAsync(_agentName, ct);

    /// <summary>Saves the session, the processed marker, or both together.</summary>
    public async Task SaveAsync(JsonElement? session, bool markProcessed, CancellationToken ct)
    {
        if (!markProcessed)
        {
            if (session is { } only) await turn.SaveAsync(_agentName, only, ct).ConfigureAwait(false);
            return;
        }
        _processed.Add(activation.EnvelopeId);
        var processed = JsonSerializer.SerializeToElement(_processed.Order(StringComparer.Ordinal)
            .Select(id => new Dictionary<string, string>(StringComparer.Ordinal) { ["envelope_id"] = id }).ToArray());
        if (session is { } updated)
            await turn.SaveWithProcessedAsync(_agentName, updated, processed, ct).ConfigureAwait(false);
        else
            await turn.SaveAsync(_processedName, processed, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try { await turn.DisposeAsync().ConfigureAwait(false); }
        finally { gate.Release(); }
    }
}
