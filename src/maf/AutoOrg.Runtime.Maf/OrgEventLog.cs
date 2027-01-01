using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// What one organization's engine records about its work: the bounded in-memory flight log, telemetry rollups,
/// escalations, live signals and the error log. Observers never disrupt the caller.
/// </summary>
internal sealed class OrgEventLog
{
    public const int MaxInMemoryEntries = 10_000;

    private readonly Queue<FlightEvent> _flights = new();
    private readonly OrgTelemetryTracker _telemetry = new();
    private readonly OrderedDictionary<string, bool> _escalations = new(StringComparer.Ordinal);

    public event Action<RealtimeOrgSignal>? OnSignal;
    public bool HasSignalObservers => OnSignal is not null;
    public Action<string>? OnErrorLog { get; set; }
    public OrgTelemetryTracker Telemetry => _telemetry;

    public IReadOnlyList<FlightEvent> Flights { get { lock (_flights) return _flights.ToList(); } }
    public int FlightCount { get { lock (_flights) return _flights.Count; } }
    public IReadOnlyCollection<string> Escalations { get { lock (_escalations) return _escalations.Keys.ToList(); } }

    public void WriteError(string line) => (OnErrorLog ?? Console.Error.WriteLine)(line);

    public void EmitSignal(string type, string corrId, object data)
    {
        if (OnSignal is not { } handler) return;
        try { handler(new RealtimeOrgSignal(type, corrId, data)); }
        catch { /* observer exceptions never disrupt runtime */ }
    }

    public void EmitPacket(string corrId, string from, string to, string label, string category = "message")
    {
        if (OnSignal is null) return;
        EmitSignal("packet", corrId, new { from, to, label, category, ts = DateTimeOffset.UtcNow });
    }

    public void EmitNodeStatus(string corrId, string nodeId, string status, string? badge = null)
    {
        if (OnSignal is null) return;
        EmitSignal("node_status", corrId, new { nodeId, status, badge, ts = DateTimeOffset.UtcNow });
    }

    /// <summary>Shows a store's content after a change, and returns it. Null when an upgrade has removed the store since.</summary>
    public MemoryStoreView? BroadcastMemorySnapshot(ScopedMemoryBroker memory, string storeName, string corrId)
    {
        var view = memory.FindView(storeName);
        if (view is not null) EmitSignal("memory_state", corrId, OrgFabricEngine.MemorySnapshot(view, storeName));
        return view;
    }

    public void RecordFlight(string corrId, string principal, string kind, string detail, long ms = 0, int inTok = 0, int outTok = 0, double? costUsd = null)
    {
        var ev = new FlightEvent(DateTimeOffset.UtcNow, corrId, principal, kind, detail, ms, inTok, outTok, costUsd);
        lock (_flights)
        {
            if (_flights.Count >= MaxInMemoryEntries)
                _flights.Dequeue();
            _flights.Enqueue(ev);
        }
        _telemetry.Record(ev);
        EmitSignal("flight", corrId, ev);
    }

    /// <summary>Records a message whose receiver the active bundle no longer declares.</summary>
    public void RecordEmitTargetRemoved(string orgName, string corrId, string sender, string target, string msgType)
    {
        RecordFlight(corrId, sender, "EMIT_TARGET_REMOVED", $"{msgType} -> {target} (target not found)");
        OrgTelemetry.DeliveryDroppedUnknownTarget.Add(1,
            new KeyValuePair<string, object?>("org.name", orgName),
            new KeyValuePair<string, object?>("org.sender", sender),
            new KeyValuePair<string, object?>("org.target", target),
            new KeyValuePair<string, object?>("org.msg_type", msgType));
    }

    /// <summary>Records an emit that was dropped because <paramref name="hop"/> exceeds <c>[delivery] max_hops</c>.</summary>
    public void RecordHopLimitExceeded(string corrId, string principal, string msgType, string target, int hop, int maxHops)
        => RecordFlight(corrId, principal, "DELIVERY_MAX_HOPS_EXCEEDED", $"dropped emit {msgType} -> {target} at hop {hop} (max_hops={maxHops})");

    public void RecordEscalation(string escalation)
    {
        lock (_escalations) _escalations.TryAdd(escalation, true);
    }

    /// <summary>
    /// Escalates an agent's unfinished turn to its role. <paramref name="flightReason"/> replaces
    /// <paramref name="reason"/> in the flight detail only.
    /// </summary>
    public void RecordHarnessEscalation(string corrId, AgentDecl agent, string kind, string reason, string? flightReason = null)
    {
        if (string.IsNullOrWhiteSpace(agent.EscalatesToRole)) return;
        RecordEscalation($"{agent.EscalatesToRole}:{corrId}:{reason}");
        EmitPacket(corrId, agent.Name, agent.EscalatesToRole, kind, "governance");
        EmitNodeStatus(corrId, agent.EscalatesToRole, "waiting_role", $"Escalated from {agent.Name}");
        RecordFlight(corrId, $"Harness:{agent.Name}", kind,
            $"Deterministic harness escalation ({flightReason ?? reason}) -> {agent.EscalatesToRole}");
    }

    public void Restore(IReadOnlyList<FlightEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        lock (_flights)
        {
            var existing = _flights.ToArray();
            _flights.Clear();
            foreach (var ev in events.TakeLast(MaxInMemoryEntries - existing.Length)) _flights.Enqueue(ev);
            foreach (var ev in existing) _flights.Enqueue(ev);
        }
        foreach (var ev in events) _telemetry.Record(ev);
    }

    public void Add(IReadOnlyList<FlightEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        lock (_flights)
        {
            // Preserve arrival order for equal timestamps. Local appends stay O(1).
            if (events.Count > 0)
            {
                var merged = _flights.Concat(events).OrderBy(e => e.Timestamp).TakeLast(MaxInMemoryEntries).ToArray();
                _flights.Clear();
                foreach (var ev in merged) _flights.Enqueue(ev);
            }
        }
        foreach (var ev in events) _telemetry.Record(ev);
    }

    public FlightQueryPage Query(string? correlationId, string? actor, string? kind, DateTimeOffset? since, int limit, int offset)
    {
        limit = Math.Clamp(limit, 1, 2000);
        offset = Math.Max(0, offset);
        List<FlightEvent> matched;
        lock (_flights)
        {
            matched = new List<FlightEvent>();
            foreach (var ev in _flights)
            {
                if (!string.IsNullOrEmpty(correlationId) && !string.Equals(ev.CorrelationId, correlationId, StringComparison.Ordinal))
                    continue;
                if (!string.IsNullOrEmpty(actor) && !string.Equals(OrgTelemetryTracker.ParseActorName(ev.Principal), actor, StringComparison.Ordinal))
                    continue;
                if (!string.IsNullOrEmpty(kind) && !string.Equals(ev.EventKind, kind, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (since is DateTimeOffset s && ev.Timestamp < s)
                    continue;
                matched.Add(ev);
            }
        }
        var total = matched.Count;
        var page = offset >= total ? [] : matched.Skip(offset).Take(limit).ToArray();
        return new FlightQueryPage(total, page);
    }

    public static string FormatPayload(IReadOnlyDictionary<string, object?> payload) =>
        string.Join(", ", payload.Select(kv =>
        {
            var s = FormatValueCompact(kv.Value);
            return $"{kv.Key}={(s.Length > 36 ? s[..36] + "..." : s)}";
        }));

    private static string FormatValueCompact(object? v) => v switch
    {
        null => "null",
        OrgFile f => $"File({f.Id})",
        IReadOnlyDictionary<string, object?> d when d.TryGetValue("id", out var fid) && d.ContainsKey("sha256") => $"File({fid})",
        System.Collections.IList list => "[" + string.Join(",", list.Cast<object?>().Select(FormatValueCompact)) + "]",
        _ => v.ToString() ?? "null"
    };
}
