using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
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

    public static (string Owner, string Key) AddressOf(AgentActivation activation)
        => activation.ThreadKey is { } key
            ? (activation.Agent.Name, key)
            : (AgentThread.ProcessedName(activation.Agent.Name), activation.EnvelopeId);
}

/// <summary>A held agent thread: its saved session, and what it emitted for each envelope it processed.</summary>
internal sealed class AgentThread(AgentActivation activation, IThreadTurn turn, SemaphoreSlim gate) : IAsyncDisposable
{
    private readonly string _agentName = activation.Agent.Name;
    private readonly string _processedName = ProcessedName(activation.Agent.Name);
    private readonly SortedDictionary<string, JsonElement> _processed = new(StringComparer.Ordinal);

    public static string ProcessedName(string agentName) => $"__agent_processed__:{agentName}";

    /// <summary>The store lock this turn holds.</summary>
    public (string Name, string Key) Lock { get; } = AgentThreads.AddressOf(activation);

    /// <summary>The saved conversation. <see cref="FindReplayAsync"/> loads it, unless the envelope was already processed.</summary>
    public JsonElement? Session { get; private set; }

    /// <summary>The messages an earlier turn emitted for this envelope, or null when no turn processed it.</summary>
    public async Task<IReadOnlyList<OrgEnvelope>?> FindReplayAsync(CancellationToken ct)
    {
        if (await turn.LoadAsync(_processedName, ct).ConfigureAwait(false) is { ValueKind: JsonValueKind.Array } entries)
            foreach (var entry in entries.EnumerateArray()) AddProcessed(entry);

        if (!_processed.ContainsKey(activation.EnvelopeId) && activation.ThreadKey is not null
            && await turn.LoadAsync(_agentName, ct).ConfigureAwait(false) is { ValueKind: JsonValueKind.Object } saved)
        {
            // Not every store writes the session and the processed list together. After a crash in between, only the session
            // has its turn. List it before another turn replaces the session.
            if (AddProcessed(saved)) await turn.SaveAsync(_processedName, SerializeProcessed(), ct).ConfigureAwait(false);
            Session = saved.TryGetProperty("session", out var session) ? session : saved;
        }
        return _processed.TryGetValue(activation.EnvelopeId, out var emitted) ? ReadEmits(emitted) : null;
    }

    /// <summary>Marks the envelope processed, together with the session when there is one to save.</summary>
    public async Task SaveAsync(JsonElement? session, IReadOnlyList<OrgEnvelope> emits, CancellationToken ct)
    {
        var emitted = JsonSerializer.SerializeToElement(emits.Select(e => new
        {
            envelope_id = e.EnvelopeId,
            sender = e.Sender,
            target = e.Target,
            msg_type = e.MsgType,
            payload = JsonNode.Parse(InboxEntryCodec.SerializePayload(e.Payload))
        }));
        _processed[activation.EnvelopeId] = emitted;
        var processed = SerializeProcessed();
        if (session is { } updated)
            await turn.SaveWithProcessedAsync(_agentName,
                JsonSerializer.SerializeToElement(new { envelope_id = activation.EnvelopeId, emitted, session = updated }), processed, ct).ConfigureAwait(false);
        else
            await turn.SaveAsync(_processedName, processed, ct).ConfigureAwait(false);
    }

    private JsonElement SerializeProcessed()
        => JsonSerializer.SerializeToElement(_processed.Select(p => new { envelope_id = p.Key, emitted = p.Value }));

    /// <summary>Adds an entry unless it is known. One without emits, or that is only an envelope id, replays nothing.</summary>
    private bool AddProcessed(JsonElement entry)
    {
        JsonElement id = entry, emitted = default;
        if (entry.ValueKind == JsonValueKind.Object)
        {
            entry.TryGetProperty("envelope_id", out id);
            entry.TryGetProperty("emitted", out emitted);
        }
        return id.ValueKind == JsonValueKind.String && _processed.TryAdd(id.GetString()!,
            emitted.ValueKind == JsonValueKind.Array ? emitted : JsonSerializer.SerializeToElement(Array.Empty<object>()));
    }

    private List<OrgEnvelope> ReadEmits(JsonElement emitted)
        => emitted.EnumerateArray().Select(e => new OrgEnvelope(
            e.GetProperty("envelope_id").GetString()!, activation.CorrelationId, _agentName, e.GetProperty("target").GetString()!,
            e.GetProperty("msg_type").GetString()!, InboxEntryCodec.ParsePayload(e.GetProperty("payload").GetRawText()))).ToList();

    public async ValueTask DisposeAsync()
    {
        try { await turn.DisposeAsync().ConfigureAwait(false); }
        finally { gate.Release(); }
    }
}
