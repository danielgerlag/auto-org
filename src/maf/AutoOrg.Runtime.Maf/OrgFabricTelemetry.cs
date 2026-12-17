using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

public sealed record NodeTelemetryRollup(
    long Events,
    long Failures,
    int Timed,
    long? P50Ms,
    long? P95Ms,
    long? MaxMs,
    long? Tokens,
    int TokensCount,
    double? CostUsd,
    int CostCount,
    DateTimeOffset? LastEventAt);

public sealed record EdgeTelemetryRollup(
    string Source,
    string Target,
    string Label,
    long Count,
    DateTimeOffset LastSeenAt);

public sealed record OrgTelemetrySnapshot(
    long TotalEvents,
    int RetainedEvents,
    double? TotalCostUsd,
    IReadOnlyDictionary<string, NodeTelemetryRollup> Nodes,
    IReadOnlyList<EdgeTelemetryRollup> Edges);

public sealed record CorrelationSummary(
    string CorrelationId,
    int EventCount,
    int FailureCount,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    long SpanMs,
    long ModelMs,
    long ExecutionMs,
    long? MaxLatencyMs,
    long? Tokens,
    double? CostUsd,
    IReadOnlyList<string> Participants);

public sealed record CorrelationQueryPage(int Total, IReadOnlyList<CorrelationSummary> Items);
public sealed record FlightQueryPage(int Total, IReadOnlyList<FlightEvent> Items);
public sealed record ActorKeyPage(string Actor, int Total, IReadOnlyList<string> Keys);

internal sealed partial class OrgTelemetryTracker
{
    private const int LatencyReservoirSize = 512;
    private const int MaxTrackedCorrelations = 2_000;
    private const int MaxParticipantsPerCorrelation = 16;
    private const int MaxTrackedNodes = 4_096;
    private const int MaxTrackedEdges = 16_384;

    private static readonly HashSet<string> TopologyPrefixes = new(StringComparer.Ordinal)
    {
        "World", "Agent", "Harness", "Role", "HumanGate", "Escalate", "Tool", "Judge", "Decision", "Memory"
    };

    private static readonly HashSet<string> ModelKinds = new(StringComparer.Ordinal)
    {
        "AGENT_RUN", "AGENT_ERROR", "JUDGE_EVAL"
    };

    private static readonly HashSet<string> ExecutionKinds = new(StringComparer.Ordinal)
    {
        "ACTOR_TURN", "ACTOR_TOOL_CALL", "AGENT_TOOL_CALL", "OUTBOX_IRREVERSIBLE_CALL",
        "EXTERN_FN_CALL", "ACTOR_GUARD_BLOCK", "ACTOR_STASHED", "CONTRACT_VIOLATION"
    };

    private long _totalEvents;
    private readonly ConcurrentDictionary<string, NodeBucket> _nodes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Source, string Target, string Label), EdgeBucket> _edges = new();
    private readonly object _corrGate = new();
    private readonly Dictionary<string, CorrelationBucket> _correlations = new(StringComparer.Ordinal);
    private readonly Queue<string> _corrOrder = new();

    private sealed class NodeBucket
    {
        public readonly object Gate = new();
        public long Events;
        public long Failures;
        public readonly long[] Latencies = new long[LatencyReservoirSize];
        public int LatencyCount;
        public int LatencyCursor;
        public long Tokens;
        public int TokensCount;
        public double CostUsd;
        public int CostCount;
        public DateTimeOffset LastEventAt;
    }

    private sealed class EdgeBucket
    {
        public long Count;
        public long LastSeenTicks;
    }

    private sealed class CorrelationBucket
    {
        public int EventCount;
        public int FailureCount;
        public DateTimeOffset FirstSeenAt;
        public DateTimeOffset LastSeenAt;
        public long ModelMs;
        public long ExecutionMs;
        public long? MaxLatencyMs;
        public long Tokens;
        public int TokensCount;
        public double CostUsd;
        public int CostCount;
        public readonly List<string> Participants = [];
    }

    public void Record(FlightEvent ev)
    {
        Interlocked.Increment(ref _totalEvents);
        var nodeId = ParseNodeId(ev.Principal);
        var isFailure = IsFailureKind(ev.EventKind);
        var isModel = ModelKinds.Contains(ev.EventKind);
        var isExec = ExecutionKinds.Contains(ev.EventKind);
        long? latency = isModel || isExec
            ? (ev.LatencyMs >= 0 ? ev.LatencyMs : null)
            : (ev.LatencyMs > 0 ? ev.LatencyMs : null);
        long totalTok = (long)ev.InputTokens + ev.OutputTokens;
        long? tokens = ev.InputTokens >= 0 && ev.OutputTokens >= 0 && totalTok > 0
            ? totalTok
            : null;
        double? costUsd = ev.CostUsd is double c && double.IsFinite(c) && c >= 0.0 ? c : null;

        if (!string.IsNullOrEmpty(nodeId) && (_nodes.ContainsKey(nodeId) || _nodes.Count < MaxTrackedNodes))
        {
            var bucket = _nodes.GetOrAdd(nodeId, static _ => new NodeBucket());
            lock (bucket.Gate)
            {
                bucket.Events++;
                if (isFailure) bucket.Failures++;
                if (latency is long ms)
                {
                    bucket.Latencies[bucket.LatencyCursor] = ms;
                    bucket.LatencyCursor = (bucket.LatencyCursor + 1) % LatencyReservoirSize;
                    if (bucket.LatencyCount < LatencyReservoirSize) bucket.LatencyCount++;
                }
                if (tokens is long tok)
                {
                    bucket.Tokens += tok;
                    bucket.TokensCount++;
                }
                if (costUsd is double usd)
                {
                    bucket.CostUsd += usd;
                    bucket.CostCount++;
                }
                bucket.LastEventAt = ev.Timestamp;
            }

            if (ParseRoute(ev, nodeId) is { } route && (_edges.ContainsKey(route) || _edges.Count < MaxTrackedEdges))
            {
                var edge = _edges.GetOrAdd(route, static _ => new EdgeBucket());
                Interlocked.Increment(ref edge.Count);
                Interlocked.Exchange(ref edge.LastSeenTicks, ev.Timestamp.UtcTicks);
            }
        }

        if (!string.IsNullOrWhiteSpace(ev.CorrelationId))
        {
            lock (_corrGate)
            {
                if (!_correlations.TryGetValue(ev.CorrelationId, out var corr))
                {
                    while (_correlations.Count >= MaxTrackedCorrelations && _corrOrder.Count > 0)
                    {
                        var oldest = _corrOrder.Dequeue();
                        _correlations.Remove(oldest);
                    }
                    corr = new CorrelationBucket
                    {
                        FirstSeenAt = ev.Timestamp,
                        LastSeenAt = ev.Timestamp
                    };
                    _correlations[ev.CorrelationId] = corr;
                    _corrOrder.Enqueue(ev.CorrelationId);
                }

                corr.EventCount++;
                if (isFailure) corr.FailureCount++;
                if (ev.Timestamp > corr.LastSeenAt) corr.LastSeenAt = ev.Timestamp;
                if (ev.Timestamp < corr.FirstSeenAt) corr.FirstSeenAt = ev.Timestamp;
                if (latency is long ms)
                {
                    if (isModel) corr.ModelMs += ms;
                    else if (isExec) corr.ExecutionMs += ms;
                    if (corr.MaxLatencyMs is null || ms > corr.MaxLatencyMs) corr.MaxLatencyMs = ms;
                }
                if (tokens is long tok)
                {
                    corr.Tokens += tok;
                    corr.TokensCount++;
                }
                if (costUsd is double usd)
                {
                    corr.CostUsd += usd;
                    corr.CostCount++;
                }
                if (!string.IsNullOrEmpty(nodeId)
                    && corr.Participants.Count < MaxParticipantsPerCorrelation
                    && !corr.Participants.Contains(nodeId, StringComparer.Ordinal))
                {
                    corr.Participants.Add(nodeId);
                }
            }
        }
    }

    public OrgTelemetrySnapshot GetSnapshot(int retainedEvents)
    {
        var nodes = new Dictionary<string, NodeTelemetryRollup>(StringComparer.Ordinal);
        double totalCost = 0.0;
        int totalCostCount = 0;
        foreach (var (id, bucket) in _nodes)
        {
            lock (bucket.Gate)
            {
                long? p50 = null, p95 = null, max = null;
                if (bucket.LatencyCount > 0)
                {
                    var copy = new long[bucket.LatencyCount];
                    Array.Copy(bucket.Latencies, copy, bucket.LatencyCount);
                    Array.Sort(copy);
                    p50 = copy[(int)Math.Ceiling(copy.Length * 0.50) - 1];
                    p95 = copy[(int)Math.Ceiling(copy.Length * 0.95) - 1];
                    max = copy[^1];
                }
                if (bucket.CostCount > 0)
                {
                    totalCost += bucket.CostUsd;
                    totalCostCount += bucket.CostCount;
                }
                nodes[id] = new NodeTelemetryRollup(
                    bucket.Events,
                    bucket.Failures,
                    bucket.LatencyCount,
                    p50,
                    p95,
                    max,
                    bucket.TokensCount > 0 ? bucket.Tokens : null,
                    bucket.TokensCount,
                    bucket.CostCount > 0 ? Math.Round(bucket.CostUsd, 6) : null,
                    bucket.CostCount,
                    bucket.Events > 0 ? bucket.LastEventAt : null);
            }
        }

        var edges = new List<EdgeTelemetryRollup>(_edges.Count);
        foreach (var (key, bucket) in _edges)
        {
            var ticks = Interlocked.Read(ref bucket.LastSeenTicks);
            edges.Add(new EdgeTelemetryRollup(
                key.Source,
                key.Target,
                key.Label,
                Interlocked.Read(ref bucket.Count),
                new DateTimeOffset(ticks, TimeSpan.Zero)));
        }

        return new OrgTelemetrySnapshot(
            Interlocked.Read(ref _totalEvents),
            retainedEvents,
            totalCostCount > 0 ? Math.Round(totalCost, 6) : null,
            nodes,
            edges);
    }

    public CorrelationQueryPage QueryCorrelations(
        string? actor,
        string? status,
        long? minLatencyMs,
        string? query,
        string? sort,
        int limit,
        int offset)
    {
        limit = Math.Clamp(limit, 1, 200);
        offset = Math.Max(0, offset);
        List<CorrelationSummary> matches;
        lock (_corrGate)
        {
            matches = new List<CorrelationSummary>(_correlations.Count);
            foreach (var (id, c) in _correlations)
            {
                if (!string.IsNullOrWhiteSpace(actor) && !c.Participants.Contains(actor, StringComparer.Ordinal))
                    continue;
                if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) && c.FailureCount == 0)
                    continue;
                if (string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase) && c.FailureCount > 0)
                    continue;
                var spanMs = Math.Max(0L, (long)(c.LastSeenAt - c.FirstSeenAt).TotalMilliseconds);
                var effectiveLatency = Math.Max(spanMs, c.MaxLatencyMs ?? 0L);
                if (minLatencyMs is long minLat && effectiveLatency < minLat)
                    continue;
                if (!string.IsNullOrWhiteSpace(query))
                {
                    var q = query.Trim();
                    bool hit = id.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || c.Participants.Any(p => p.Contains(q, StringComparison.OrdinalIgnoreCase));
                    if (!hit) continue;
                }
                matches.Add(new CorrelationSummary(
                    id,
                    c.EventCount,
                    c.FailureCount,
                    c.FirstSeenAt,
                    c.LastSeenAt,
                    spanMs,
                    c.ModelMs,
                    c.ExecutionMs,
                    c.MaxLatencyMs,
                    c.TokensCount > 0 ? c.Tokens : null,
                    c.CostCount > 0 ? Math.Round(c.CostUsd, 6) : null,
                    c.Participants.ToArray()));
            }
        }

        if (string.Equals(sort, "latency", StringComparison.OrdinalIgnoreCase))
            matches.Sort((a, b) => (b.MaxLatencyMs ?? b.SpanMs).CompareTo(a.MaxLatencyMs ?? a.SpanMs));
        else if (string.Equals(sort, "failures", StringComparison.OrdinalIgnoreCase))
            matches.Sort((a, b) => b.FailureCount != a.FailureCount ? b.FailureCount.CompareTo(a.FailureCount) : b.LastSeenAt.CompareTo(a.LastSeenAt));
        else
            matches.Sort((a, b) => b.LastSeenAt.CompareTo(a.LastSeenAt));

        var total = matches.Count;
        var page = offset >= total ? [] : matches.Skip(offset).Take(limit).ToArray();
        return new CorrelationQueryPage(total, page);
    }

    internal static string ParseActorName(string? principal)
    {
        if (string.IsNullOrWhiteSpace(principal)) return "";
        var bracket = principal.IndexOf('[');
        var head = bracket >= 0 ? principal[..bracket] : principal;
        return head.Contains(':') ? "" : head;
    }

    internal static string ParseNodeId(string? principal)
    {
        if (string.IsNullOrWhiteSpace(principal)) return "";
        var bracket = principal.IndexOf('[');
        var head = bracket >= 0 ? principal[..bracket] : principal;
        var colon = head.IndexOf(':');
        if (colon < 0) return head is "Ingress" or "OrgFabric" ? "" : head;
        var prefix = head[..colon];
        if (!TopologyPrefixes.Contains(prefix)) return "";
        var name = head[(colon + 1)..];
        if (prefix == "Tool")
        {
            var dot = name.IndexOf('.');
            return dot >= 0 ? name[..dot] : name;
        }
        if (prefix == "Agent")
        {
            var paren = name.IndexOf('(');
            return paren >= 0 ? name[..paren] : name;
        }
        return name;
    }

    private static (string Source, string Target, string Label)? ParseRoute(FlightEvent ev, string nodeId)
    {
        if (string.IsNullOrEmpty(ev.Detail)) return null;
        if (ev.EventKind == "ACTOR_TURN")
        {
            var m = ActorTurnRegex().Match(ev.Detail);
            if (m.Success) return (m.Groups[2].Value, nodeId, m.Groups[1].Value);
        }
        else if (ev.EventKind == "EXTERNAL_OUT")
        {
            var m = ExternalOutRegex().Match(ev.Detail);
            if (m.Success) return (nodeId, "External", m.Groups[1].Value);
        }
        else if (ev.EventKind == "APPROVAL_REQUESTED")
        {
            var m = ApprovalRequestedRegex().Match(ev.Detail);
            if (m.Success) return (m.Groups[1].Value, nodeId, "request_approval");
        }
        else if (ev.EventKind is "ACTOR_TOOL_CALL" or "AGENT_TOOL_CALL")
        {
            var caller = ToolCallerRegex().Match(ev.Detail);
            var op = ToolOpRegex().Match(ev.Principal ?? "");
            if (caller.Success && op.Success) return (caller.Groups[1].Value, nodeId, op.Groups[1].Value);
        }
        return null;
    }

    private static bool IsFailureKind(string kind) => FailureKindRegex().IsMatch(kind);

    [GeneratedRegex(@"(^|_)(FAIL(?:ED|URE)?|ERROR|DEAD|VIOLATION|TIMEOUT|EXCEEDED|LOST|REMOVED)(_|$)", RegexOptions.IgnoreCase)]
    private static partial Regex FailureKindRegex();

    [GeneratedRegex(@"^on (\S+) from (\S+)$")]
    private static partial Regex ActorTurnRegex();

    [GeneratedRegex(@"^(\S+?)\(")]
    private static partial Regex ExternalOutRegex();

    [GeneratedRegex(@"^actor=([^\s\[]+)")]
    private static partial Regex ApprovalRequestedRegex();

    [GeneratedRegex(@"^caller=(\S+)")]
    private static partial Regex ToolCallerRegex();

    [GeneratedRegex(@"^Tool:[^.]+\.(.+)$")]
    private static partial Regex ToolOpRegex();
}
