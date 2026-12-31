using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public sealed record ClusterPeer(string PeerId, string BaseUrl);

/// <summary>
/// Deterministic Rendezvous (Highest Random Weight) consistent-hash actor cluster router.
/// Discovers live peer pods via Kubernetes Headless Service DNS (or static peer lists) and maps
/// every `(actorName, entityKey)` deterministically to its authoritative owner pod, ensuring
/// minimal key migration on scale-up/scale-down and exact single-node actor affinity behind a load balancer.
/// </summary>
public sealed class OrgClusterRouter
{
    private readonly string _selfPeerId;
    private readonly string _selfBaseUrl;
    private readonly string? _headlessDnsHost;
    private readonly int _peerPort;
    private readonly IReadOnlyList<ClusterPeer>? _staticPeers;
    private readonly HttpClient _http;
    private readonly TimeSpan _dnsCacheTtl;
    private readonly string? _clusterSecret;
    private readonly object _cacheLock = new();
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private IReadOnlyList<ClusterPeer> _cachedPeers = [];

    public string SelfPeerId => _selfPeerId;
    public string SelfBaseUrl => _selfBaseUrl;

    public const int DefaultForwardTimeoutSeconds = 15;

    public OrgClusterRouter(
        string selfPeerId,
        string selfBaseUrl,
        string? headlessDnsHost = null,
        int peerPort = 8080,
        IReadOnlyList<ClusterPeer>? staticPeers = null,
        HttpClient? httpClient = null,
        TimeSpan? dnsCacheTtl = null,
        string? clusterSecret = null,
        TimeSpan? forwardTimeout = null)
    {
        _selfPeerId = selfPeerId;
        _selfBaseUrl = selfBaseUrl.TrimEnd('/');
        _headlessDnsHost = string.IsNullOrWhiteSpace(headlessDnsHost) ? null : headlessDnsHost.Trim();
        _peerPort = peerPort;
        _staticPeers = staticPeers;
        _http = httpClient ?? NoRedirectHttp.CreateClient(forwardTimeout ?? TimeSpan.FromSeconds(DefaultForwardTimeoutSeconds));
        _dnsCacheTtl = dnsCacheTtl ?? TimeSpan.FromMilliseconds(500);
        _clusterSecret = string.IsNullOrWhiteSpace(clusterSecret) ? null : clusterSecret;
    }

    public static ulong RendezvousScore(string resourceKey, string peerId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{resourceKey}@{peerId}"));
        ulong score = 0;
        for (int i = 0; i < 8; i++)
            score = (score << 8) | bytes[i];
        return score;
    }

    public static ClusterPeer PickOwner(string actorName, string entityKey, IReadOnlyList<ClusterPeer> peers)
    {
        if (peers.Count == 0)
            throw new InvalidOperationException("Cannot route actor with an empty peer ring.");
        var resourceKey = $"{actorName}::{entityKey}";
        ClusterPeer best = peers[0];
        ulong bestScore = RendezvousScore(resourceKey, best.PeerId);
        for (int i = 1; i < peers.Count; i++)
        {
            var s = RendezvousScore(resourceKey, peers[i].PeerId);
            if (s > bestScore || (s == bestScore && string.CompareOrdinal(peers[i].PeerId, best.PeerId) < 0))
            {
                best = peers[i];
                bestScore = s;
            }
        }
        return best;
    }

    public async Task<IReadOnlyList<ClusterPeer>> GetLivePeersAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (_staticPeers is not null)
            return _staticPeers;

        if (!forceRefresh)
        {
            lock (_cacheLock)
            {
                if (_cachedPeers.Count > 0 && (DateTimeOffset.UtcNow - _cachedAt) < _dnsCacheTtl)
                    return _cachedPeers;
            }
        }

        var discovered = new SortedDictionary<string, ClusterPeer>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(_headlessDnsHost))
        {
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(_headlessDnsHost, ct).ConfigureAwait(false);
                foreach (var ip in addrs.Where(a => a.AddressFamily == AddressFamily.InterNetwork))
                {
                    var ipStr = ip.ToString();
                    discovered[ipStr] = new ClusterPeer(ipStr, $"http://{ipStr}:{_peerPort}");
                }
            }
            catch
            {
                // Fall back to self when headless DNS has not propagated yet
            }
        }

        if (!discovered.ContainsKey(_selfPeerId))
            discovered[_selfPeerId] = new ClusterPeer(_selfPeerId, _selfBaseUrl);

        var list = discovered.Values.ToList();
        lock (_cacheLock)
        {
            _cachedPeers = list;
            _cachedAt = DateTimeOffset.UtcNow;
        }
        return list;
    }

    public async Task<(ClusterPeer Owner, bool IsLocal, IReadOnlyList<ClusterPeer> Ring)> ResolveOwnerAsync(
        string actorName,
        string entityKey,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        var ring = await GetLivePeersAsync(forceRefresh, ct).ConfigureAwait(false);
        var owner = PickOwner(actorName, entityKey, ring);
        bool isLocal = string.Equals(owner.PeerId, _selfPeerId, StringComparison.Ordinal);
        return (owner, isLocal, ring);
    }

    /// <summary>
    /// Forwards an actor envelope to its Rendezvous-hash owner pod if remote.
    /// Returns true if forwarded remotely (caller should NOT execute locally); returns false if this pod IS the owner.
    /// Retries with fresh DNS discovery on transient transport errors during scale-down/scale-up transitions.
    /// </summary>
    public async Task<(bool Forwarded, string ExecutedOnPeer)> RouteOrForwardAsync(
        string actorName,
        string entityKey,
        OrgEnvelope envelope,
        string ingressPod,
        CancellationToken ct = default,
        string deliverPath = "/internal/deliver",
        bool receiverCommitOnly = false,
        bool ingressRoot = false,
        Action<string?>? onOutcome = null,
        bool awaitCascade = false,
        bool inboxRoot = false,
        string? inboxRootEnvelopeId = null,
        int hopCount = 0)
    {
        Exception? lastErr = null;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var (owner, isLocal, _) = await ResolveOwnerAsync(actorName, entityKey, forceRefresh: attempt > 0, ct).ConfigureAwait(false);
            if (isLocal)
                return (false, _selfPeerId);

            long attemptStart = Stopwatch.GetTimestamp();
            try
            {
                var body = JsonSerializer.Serialize(new
                {
                    envelopeId = envelope.EnvelopeId,
                    correlationId = envelope.CorrelationId,
                    sender = envelope.Sender,
                    target = envelope.Target,
                    msgType = envelope.MsgType,
                    payload = envelope.Payload,
                    rootEnvelopeId = envelope.RootEnvelopeId ?? inboxRootEnvelopeId,
                    receiverCommitOnly,
                    ingressRoot,
                    awaitCascade,
                    inboxRoot,
                    inboxRootEnvelopeId = envelope.RootEnvelopeId ?? inboxRootEnvelopeId,
                    hopCount,
                    ingressPod,
                    routedBy = _selfPeerId
                });
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{owner.BaseUrl}{deliverPath}")
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                if (_clusterSecret is not null)
                    req.Headers.TryAddWithoutValidation("X-AutoOrg-Cluster-Secret", _clusterSecret);
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    OrgTelemetry.ClusterForwardLatency.Record(Stopwatch.GetElapsedTime(attemptStart).TotalSeconds,
                        new KeyValuePair<string, object?>("outcome", "ok"));
                    var execPeer = resp.Headers.TryGetValues("X-AutoOrg-Executed-Pod", out var vals)
                        ? vals.FirstOrDefault() ?? owner.PeerId
                        : owner.PeerId;
                    onOutcome?.Invoke(resp.Headers.TryGetValues("X-AutoOrg-Outcome", out var outcomes) ? outcomes.FirstOrDefault() : null);
                    return (true, execPeer);
                }
                OrgTelemetry.ClusterForwardLatency.Record(Stopwatch.GetElapsedTime(attemptStart).TotalSeconds,
                    new KeyValuePair<string, object?>("outcome", "error"));
                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                    throw await BackpressureFromAsync(resp, owner, ct).ConfigureAwait(false);
                // The owner may already have committed the turn and parked a denied tool batch.
                // Distinguish this from an ordinary validation rejection without parsing peer error text.
                if (resp.StatusCode == HttpStatusCode.UnprocessableEntity
                    && resp.Headers.TryGetValues("X-AutoOrg-Outcome", out var refused)
                    && refused.FirstOrDefault() == InboxOutcome.BudgetExceeded)
                    throw new ToolBudgetExceededException(IngressDispatcher.BudgetExceededError(envelope));
                if ((int)resp.StatusCode >= 400 && (int)resp.StatusCode < 500)
                {
                    var errText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    throw new InvalidOperationException($"Peer '{owner.PeerId}' rejected envelope ({(int)resp.StatusCode}): {errText}");
                }
                // A peer answers 503 when its failure can pass and 500 for every other one. Without a status, the sender's
                // outbox limits its attempts, as it would for the same failure in this process.
                lastErr = new HttpRequestException($"Peer '{owner.PeerId}' returned HTTP {(int)resp.StatusCode}", null,
                    resp.StatusCode == HttpStatusCode.InternalServerError ? null : resp.StatusCode);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                bool isTimeout = ex is TaskCanceledException && !ct.IsCancellationRequested;
                OrgTelemetry.ClusterForwardLatency.Record(Stopwatch.GetElapsedTime(attemptStart).TotalSeconds,
                    new KeyValuePair<string, object?>("outcome", isTimeout ? "timeout" : "error"));
                if (isTimeout)
                    OrgTelemetry.ClusterForwardTimeouts.Add(1);
                lastErr = ex;
                await Task.Delay(150 * (attempt + 1), ct).ConfigureAwait(false);
            }
        }
        throw new InvalidOperationException($"Failed to forward envelope '{envelope.EnvelopeId}' for {actorName}::{entityKey} after retries.", lastErr);
    }

    /// <summary>The owner shed the forwarded ingress root; surface it as the owner's `429` rather than a generic peer error.</summary>
    private static async Task<IngressBackpressureException> BackpressureFromAsync(HttpResponseMessage resp, ClusterPeer owner, CancellationToken ct)
    {
        int retryAfter = resp.Headers.RetryAfter?.Delta is { } delta
            ? Math.Clamp((int)Math.Ceiling(delta.TotalSeconds), IngressAdmissionController.MinRetryAfterSeconds, IngressAdmissionController.MaxRetryAfterSeconds)
            : IngressAdmissionController.MinRetryAfterSeconds;
        string code = IngressBackpressureException.KeySaturated;
        string message = $"Owner pod '{owner.PeerId}' is saturated.";
        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString()!;
            if (doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String) message = e.GetString()!;
        }
        catch (JsonException) { }
        return new IngressBackpressureException(code, retryAfter, message);
    }
}
