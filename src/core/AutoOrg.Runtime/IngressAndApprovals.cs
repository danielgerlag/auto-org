using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public sealed record SignedApprovalDecision(
    string CorrelationId,
    string ActorName,
    string RoleName,
    string BoundHash,
    string PrincipalId,
    bool Approved,
    string Reason,
    string SignatureHex)
{
    /// <summary>
    /// The gate this decision answers (the pending listing's <c>requestId</c>). Selects the gate; with
    /// <see cref="ExpiresAtUnix"/> it is also part of the signed payload.
    /// </summary>
    public string? RequestId { get; init; }
    /// <summary>The gated actor instance key. Signed together with <see cref="RequestId"/>.</summary>
    public string? ActorKey { get; init; }
    /// <summary>
    /// Unix seconds after which the decision is refused. Its presence selects the gate-bound
    /// <c>autoorg.approval.v2</c> signature, which also covers <see cref="RequestId"/> and <see cref="ActorKey"/>.
    /// </summary>
    public long? ExpiresAtUnix { get; init; }

    public bool IsGateBound => ExpiresAtUnix is not null;
}

/// <summary>
/// Cryptographically verifies out-of-band human role approvals (`Manager`, `TechLead`, `Founder`)
/// by checking BOTH principal-to-role authorization (e.g., Entra ID UPN / OIDC email / `*@domain`)
/// AND constant-time HMAC-SHA256 signature over the exact hash-pinned approval tuple.
/// <para>
/// Gate-bound (v2) decisions sign
/// <c>("autoorg.approval.v2", org, correlation, actor, actorKey, role, boundHash, requestId, principal, approved, expiresAtUnix)</c>,
/// so a signature answers one gate only and stops working at its expiry. Legacy (v1) decisions sign
/// <c>(org, correlation, actor, role, boundHash, principal, approved)</c>, matching Python's
/// <c>SignedApprovalVerifier</c> bit-for-bit; they are accepted unless <c>requireGateBound</c> is set.
/// </para>
/// Brokers call <see cref="TryConsume"/> once a decision resolves a gate so the same signature cannot answer another one.
/// </summary>
public sealed class SignedApprovalVerifier
{
    private const string GateBoundDomain = "autoorg.approval.v2";
    private static readonly TimeSpan LegacyConsumedRetention = TimeSpan.FromDays(30);

    private readonly string _orgName;
    private readonly byte[] _secretKey;
    private readonly bool _enforceRolePolicy;
    private readonly Dictionary<string, HashSet<string>> _rolePrincipals;
    private readonly bool _requireGateBound;
    private readonly TimeProvider _time;
    private readonly IApprovalSignatureLedger _consumed;

    /// <param name="consumedSignatures">
    /// Where used signatures are recorded. Defaults to a process-local ledger; pass a shared durable one so replay
    /// protection survives restarts and spans replicas.
    /// </param>
    public SignedApprovalVerifier(
        string orgName,
        string hmacSecret,
        IReadOnlyDictionary<string, IEnumerable<string>>? rolePrincipals = null,
        bool requireGateBound = false,
        TimeProvider? timeProvider = null,
        IApprovalSignatureLedger? consumedSignatures = null)
    {
        if (string.IsNullOrWhiteSpace(hmacSecret))
            throw new ArgumentException("HMAC secret must not be empty.", nameof(hmacSecret));
        _orgName = orgName;
        _secretKey = Encoding.UTF8.GetBytes(hmacSecret);
        _requireGateBound = requireGateBound;
        _time = timeProvider ?? TimeProvider.System;
        _consumed = consumedSignatures ?? new InMemoryApprovalSignatureLedger();
        _enforceRolePolicy = rolePrincipals is not null;
        _rolePrincipals = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (rolePrincipals is not null)
        {
            foreach (var (role, principals) in rolePrincipals)
                _rolePrincipals[role] = new HashSet<string>(principals, StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string EncodeLengthPrefixed(params string[] fields)
        => string.Join(";", fields.Select(f => $"{Encoding.UTF8.GetByteCount(f)}:{f}"));

    public string Sign(
        string correlationId,
        string actorName,
        string roleName,
        string boundHash,
        string principalId,
        bool approved)
    {
        var canonical = EncodeLengthPrefixed(
            _orgName, correlationId, actorName, roleName, boundHash, principalId, approved ? "true" : "false");
        var mac = HMACSHA256.HashData(_secretKey, Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(mac).ToLowerInvariant();
    }

    /// <summary>Signs a gate-bound (v2) decision for one pending gate.</summary>
    public string SignGate(
        string correlationId,
        string actorName,
        string actorKey,
        string roleName,
        string boundHash,
        string requestId,
        string principalId,
        bool approved,
        long expiresAtUnix)
    {
        var canonical = EncodeLengthPrefixed(
            GateBoundDomain, _orgName, correlationId, actorName, actorKey, roleName, boundHash, requestId,
            principalId, approved ? "true" : "false", expiresAtUnix.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var mac = HMACSHA256.HashData(_secretKey, Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(mac).ToLowerInvariant();
    }

    /// <summary>
    /// Records a verified decision as used by the gate it names. Returns false when the same signature is already
    /// recorded for another gate; a retry for the same gate (same <c>RequestId</c>) succeeds.
    /// The record is kept until the decision's <c>expiresAt</c> (v2) or for a fixed retention (legacy v1).
    /// </summary>
    public bool TryConsume(SignedApprovalDecision decision, out string error)
    {
        var holder = string.IsNullOrEmpty(decision.RequestId) ? Guid.NewGuid().ToString("N") : decision.RequestId;
        var now = _time.GetUtcNow();
        var retainUntil = decision.ExpiresAtUnix is { } exp
            ? DateTimeOffset.FromUnixTimeSeconds(exp)
            : now + LegacyConsumedRetention;
        if (!_consumed.TryRecord(SignatureId(decision), holder, retainUntil, now))
        {
            error = "Approval decision signature was already used.";
            return false;
        }
        error = "";
        return true;
    }

    public bool IsConsumed(SignedApprovalDecision decision)
        => _consumed.Contains(SignatureId(decision), _time.GetUtcNow());

    /// <summary>
    /// Verifies a decision and records its signature as used, the shared path for every endpoint that resolves a gate
    /// directly. <paramref name="conflict"/> is set when the signature was valid but already used.
    /// </summary>
    public bool TryAccept(SignedApprovalDecision decision, out string error, out bool conflict)
    {
        conflict = false;
        if (!TryVerify(decision, out error))
            return false;
        conflict = !TryConsume(decision, out error);
        return !conflict;
    }

    private static string SignatureId(SignedApprovalDecision decision) => decision.SignatureHex.Trim().ToLowerInvariant();

    private static bool MatchesPrincipalPattern(string pattern, string principalId)
    {
        if (string.IsNullOrWhiteSpace(principalId)) return false;
        if (pattern == "*") return true;
        if (string.Equals(pattern, principalId, StringComparison.OrdinalIgnoreCase)) return true;
        if (pattern.StartsWith("*@", StringComparison.Ordinal))
        {
            var at = principalId.IndexOf('@');
            if (at <= 0 || at != principalId.LastIndexOf('@')) return false;
            var domain = principalId[(at + 1)..];
            return string.Equals(domain, pattern[2..], StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    public bool TryVerify(SignedApprovalDecision decision, out string error)
    {
        if (string.IsNullOrWhiteSpace(decision.CorrelationId)
            || string.IsNullOrWhiteSpace(decision.ActorName)
            || string.IsNullOrWhiteSpace(decision.RoleName)
            || string.IsNullOrWhiteSpace(decision.BoundHash)
            || string.IsNullOrWhiteSpace(decision.PrincipalId)
            || string.IsNullOrWhiteSpace(decision.SignatureHex))
        {
            error = "Missing required signed approval fields.";
            return false;
        }

        if (_enforceRolePolicy)
        {
            if (!_rolePrincipals.TryGetValue(decision.RoleName, out var allowed)
                || allowed.Count == 0
                || !allowed.Any(p => MatchesPrincipalPattern(p, decision.PrincipalId)))
            {
                error = $"Principal '{decision.PrincipalId}' is not authorized for role '{decision.RoleName}'.";
                return false;
            }
        }

        string expectedHex;
        if (decision.ExpiresAtUnix is { } expiresAt)
        {
            if (string.IsNullOrWhiteSpace(decision.RequestId) || string.IsNullOrWhiteSpace(decision.ActorKey))
            {
                error = "Gate-bound approval decisions require requestId and actorKey.";
                return false;
            }
            if (_time.GetUtcNow().ToUnixTimeSeconds() > expiresAt)
            {
                error = "Approval decision has expired.";
                return false;
            }
            expectedHex = SignGate(
                decision.CorrelationId, decision.ActorName, decision.ActorKey, decision.RoleName, decision.BoundHash,
                decision.RequestId, decision.PrincipalId, decision.Approved, expiresAt);
        }
        else if (_requireGateBound)
        {
            error = "Approval decisions must be gate-bound (requestId, actorKey, expiresAt).";
            return false;
        }
        else
        {
            expectedHex = Sign(
                decision.CorrelationId, decision.ActorName, decision.RoleName,
                decision.BoundHash, decision.PrincipalId, decision.Approved);
        }

        byte[] expectedBytes, providedBytes;
        try
        {
            expectedBytes = Convert.FromHexString(expectedHex);
            providedBytes = Convert.FromHexString(decision.SignatureHex.Trim());
        }
        catch (FormatException)
        {
            error = "Invalid signature hex encoding.";
            return false;
        }

        if (expectedBytes.Length != providedBytes.Length || !CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes))
        {
            error = "Cryptographic approval signature verification failed.";
            return false;
        }

        error = "";
        return true;
    }

    public static string ComputeWebhookSignature(string secret, ReadOnlySpan<byte> rawBody)
        => "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), rawBody)).ToLowerInvariant();

    public static bool VerifyWebhookSignature(string secret, ReadOnlySpan<byte> rawBody, string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue)) return false;
        var expected = Encoding.ASCII.GetBytes(ComputeWebhookSignature(secret, rawBody));
        var actual = Encoding.ASCII.GetBytes(headerValue.Trim().ToLowerInvariant());
        return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    /// <summary>
    /// Canonical ingress signature shared by every runtime:
    /// <c>"sha256=" + lowerhex(HMAC-SHA256(secret, LP(METHOD, path, sender, correlationId, idempotencyKey, timestamp) + "\n" + rawBody))</c>,
    /// where <c>LP</c> joins each field as <c>{utf8ByteLength}:{value}</c> with <c>;</c>. Absent optional fields are empty strings.
    /// </summary>
    public static string ComputeIngressSignature(
        string secret,
        string method,
        string path,
        string sender,
        string? correlationId,
        string? idempotencyKey,
        string timestamp,
        ReadOnlySpan<byte> rawBody)
    {
        var prefix = Encoding.UTF8.GetBytes(
            EncodeLengthPrefixed(method.ToUpperInvariant(), path, sender, correlationId ?? "", idempotencyKey ?? "", timestamp) + "\n");
        var combined = new byte[prefix.Length + rawBody.Length];
        prefix.CopyTo(combined, 0);
        rawBody.CopyTo(combined.AsSpan(prefix.Length));
        return ComputeWebhookSignature(secret, combined);
    }

    /// <summary>
    /// Verifies a canonical ingress signature. The timestamp is required and must be a Unix-seconds
    /// value within <paramref name="maxSkewSeconds"/> of now, so a captured request cannot be replayed later.
    /// </summary>
    public static bool VerifyIngressSignature(
        string secret,
        string method,
        string path,
        string sender,
        string? correlationId,
        string? idempotencyKey,
        string? timestamp,
        ReadOnlySpan<byte> rawBody,
        string? headerValue,
        int maxSkewSeconds = 300)
    {
        if (string.IsNullOrWhiteSpace(headerValue) || string.IsNullOrWhiteSpace(timestamp)) return false;
        if (!long.TryParse(timestamp, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var unixSec)) return false;
        var skew = Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - unixSec);
        if (skew > maxSkewSeconds) return false;
        var expected = Encoding.ASCII.GetBytes(ComputeIngressSignature(secret, method, path, sender, correlationId, idempotencyKey, timestamp, rawBody));
        var actual = Encoding.ASCII.GetBytes(headerValue.Trim().ToLowerInvariant());
        return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    public const string IngressEnvelopeIdDomain = "autoorg.ingress_env.v1";

    /// <summary>
    /// Envelope id for a verified signed ingress request that carries no envelope id or idempotency key:
    /// <c>"ing_" + lowerhex(SHA256(LP(domain, scope, METHOD, path, sender, correlationId, timestamp, lowerhex(SHA256(rawBody)))))[..32]</c>.
    /// A replay inside the skew window then resolves to the same id and dedups at the receiver.
    /// <paramref name="scope"/> is the org name (appliance) or orgId (control plane); <paramref name="path"/> and
    /// <paramref name="correlationId"/> are the values that were signed (empty when the caller sent none).
    /// </summary>
    public static string DeriveIngressEnvelopeId(
        string scope,
        string method,
        string path,
        string sender,
        string? correlationId,
        string timestamp,
        ReadOnlySpan<byte> rawBody)
    {
        var bodyHex = Convert.ToHexString(SHA256.HashData(rawBody)).ToLowerInvariant();
        var canonical = EncodeLengthPrefixed(IngressEnvelopeIdDomain, scope, method.ToUpperInvariant(), path, sender,
            correlationId ?? "", timestamp, bodyHex);
        return "ing_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant()[..32];
    }
}

/// <summary>Record of approval signatures that already resolved a gate.</summary>
public interface IApprovalSignatureLedger
{
    /// <summary>
    /// Atomically records <paramref name="signature"/> for <paramref name="holder"/> until <paramref name="retainUntil"/>.
    /// False when it is already recorded, unexpired, for a different holder.
    /// </summary>
    bool TryRecord(string signature, string holder, DateTimeOffset retainUntil, DateTimeOffset now);
    bool Contains(string signature, DateTimeOffset now);
}

/// <summary>Process-local, bounded signature ledger. Replay protection lasts until the process restarts.</summary>
public sealed class InMemoryApprovalSignatureLedger : IApprovalSignatureLedger
{
    private const int MaxEntries = 100_000;
    private readonly Dictionary<string, (string Holder, DateTimeOffset Until)> _entries = new(StringComparer.Ordinal);

    public bool TryRecord(string signature, string holder, DateTimeOffset retainUntil, DateTimeOffset now)
    {
        lock (_entries)
        {
            if (_entries.TryGetValue(signature, out var existing) && existing.Until > now && existing.Holder != holder)
                return false;
            if (_entries.Count >= MaxEntries)
            {
                foreach (var stale in _entries.Where(kv => kv.Value.Until <= now).Select(kv => kv.Key).ToList())
                    _entries.Remove(stale);
                if (_entries.Count >= MaxEntries)
                    _entries.Remove(_entries.MinBy(kv => kv.Value.Until).Key);
            }
            _entries[signature] = (holder, retainUntil);
            return true;
        }
    }

    public bool Contains(string signature, DateTimeOffset now)
    {
        lock (_entries)
            return _entries.TryGetValue(signature, out var existing) && existing.Until > now;
    }
}

/// <summary>
/// Reads the gate-binding fields (<c>requestId</c>, <c>actorKey</c>, <c>expiresAt</c>) of a decide/resolve body,
/// so a decision can address one gate and carry the gate-bound (v2) signature inputs.
/// </summary>
public static class ApprovalDecisionBinding
{
    public static long? ExpiresAt(JsonObject body)
        => body["expiresAt"] is JsonValue v && v.TryGetValue<long>(out var unix) ? unix : null;

    /// <summary>
    /// <paramref name="requestId"/> and <paramref name="actorKey"/> are the addressed gate's values and win over the body,
    /// so a signature for one gate cannot resolve another; pass null to take them from the body.
    /// </summary>
    public static SignedApprovalDecision Bind(SignedApprovalDecision decision, JsonObject body, string? requestId, string? actorKey)
        => decision with
        {
            RequestId = requestId ?? body["requestId"]?.GetValue<string>(),
            ActorKey = actorKey ?? body["actorKey"]?.GetValue<string>(),
            ExpiresAtUnix = ExpiresAt(body)
        };
}

/// <summary>
/// Async out-of-band human approval broker dispatching notifications to Slack, Teams Adaptive Cards,
/// or generic webhooks, parking until a cryptographically verified callback arrives or SLA expires.
/// </summary>
public sealed class WebhookHumanApprovalBroker : IHumanApprovalHandler, IDisposable
{
    private readonly SignedApprovalVerifier _verifier;
    private readonly string? _notifyWebhookUrl;
    private readonly string _cardFormat; // "generic" | "slack" | "teams"
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _time;
    private volatile Dictionary<string, RoleDecl> _roles;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly ConcurrentDictionary<string, TaskCompletionSource<HumanApprovalDecision>> _chains = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (HumanApprovalRequest Request, TaskCompletionSource<(HumanApprovalDecision Decision, bool TimedOut)> Tcs)> _pending = new(StringComparer.Ordinal);
    /// <summary>Gates whose approver notification was delivered: only these are listed as pending.</summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(HumanApprovalDecision Decision, bool TimedOut)>> _announced = new(StringComparer.Ordinal);

    public WebhookHumanApprovalBroker(
        SignedApprovalVerifier verifier,
        string? notifyWebhookUrl = null,
        string cardFormat = "generic",
        TimeSpan? timeout = null,
        IReadOnlyList<RoleDecl>? roles = null,
        TimeProvider? timeProvider = null)
    {
        _verifier = verifier;
        _notifyWebhookUrl = notifyWebhookUrl;
        _cardFormat = cardFormat;
        _timeout = timeout ?? TimeSpan.FromMinutes(30);
        _time = timeProvider ?? TimeProvider.System;
        _roles = BuildRoleMap(roles);
    }

    public void UpdateRoles(IReadOnlyList<RoleDecl>? roles) => _roles = BuildRoleMap(roles);

    private static Dictionary<string, RoleDecl> BuildRoleMap(IReadOnlyList<RoleDecl>? roles)
    {
        var map = new Dictionary<string, RoleDecl>(StringComparer.Ordinal);
        if (roles is not null)
            foreach (var r in roles) map[r.Name] = r;
        return map;
    }

    private TimeSpan ResolveTimeout(string roleName, out RoleDecl? role)
    {
        if (_roles.TryGetValue(roleName, out role) && DurationParser.TryParse(role.SlaDuration, out var sla))
            return sla;
        return _timeout;
    }

    /// <summary>
    /// Gates awaiting a decision whose approver has been notified. A gate whose notification is still in flight (or
    /// failed, which ends the request) is not listed yet, so a listed gate is always one the approver was told about.
    /// </summary>
    public IReadOnlyList<HumanApprovalRequest> ListPending()
        => _pending.Values.Where(Announced).Select(v => v.Request).ToList();

    private bool Announced((HumanApprovalRequest Request, TaskCompletionSource<(HumanApprovalDecision Decision, bool TimedOut)> Tcs) gate)
        => _announced.TryGetValue(gate.Request.GateId, out var tcs) && ReferenceEquals(tcs, gate.Tcs);

    /// <summary>
    /// Pending gates addressed by <paramref name="id"/>: the gate whose <see cref="HumanApprovalRequest.GateId"/> matches,
    /// otherwise every gate in that correlation (legacy callbacks addressed gates by correlation id).
    /// </summary>
    public IReadOnlyList<HumanApprovalRequest> FindPending(string id)
        => _pending.TryGetValue(id, out var gate) && Announced(gate)
            ? [gate.Request]
            : _pending.Values.Where(Announced).Select(v => v.Request).Where(r => r.CorrelationId == id).ToList();

    public async Task<HumanApprovalDecision> RequestApprovalAsync(HumanApprovalRequest request, CancellationToken ct = default)
    {
        var rootGateId = request.GateId;
        var chainTcs = new TaskCompletionSource<HumanApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        // A redelivered outbox effect asks for the same gate again: await the single shared decision across the entire escalation chain.
        var existingChain = _chains.GetOrAdd(rootGateId, chainTcs);
        if (!ReferenceEquals(existingChain, chainTcs))
            return await existingChain.Task.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var finalDecision = await RunApprovalChainAsync(request, ct).ConfigureAwait(false);
            chainTcs.TrySetResult(finalDecision);
            return finalDecision;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            chainTcs.TrySetCanceled(ct);
            throw;
        }
        catch (Exception ex)
        {
            chainTcs.TrySetException(ex);
            throw;
        }
        finally
        {
            _chains.TryRemove(new KeyValuePair<string, TaskCompletionSource<HumanApprovalDecision>>(rootGateId, chainTcs));
        }
    }

    private async Task<HumanApprovalDecision> RunApprovalChainAsync(HumanApprovalRequest request, CancellationToken ct)
    {
        var currentRequest = request;
        var visitedRoles = new HashSet<string>(StringComparer.Ordinal);

        while (true)
        {
            visitedRoles.Add(currentRequest.RoleName);
            var effectiveTimeout = ResolveTimeout(currentRequest.RoleName, out var roleDecl);
            var expiresAt = _time.GetUtcNow() + effectiveTimeout;
            var timedRequest = currentRequest with { ExpiresAt = expiresAt };
            var timeoutDecision = new HumanApprovalDecision(false, "sla-timeout",
                $"Approval SLA timed out for role '{timedRequest.RoleName}' after {effectiveTimeout.TotalSeconds:0.#}s")
            {
                ResolvedRole = timedRequest.RoleName
            };

            var stageTcs = new TaskCompletionSource<(HumanApprovalDecision Decision, bool TimedOut)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entry = (timedRequest, stageTcs);
            var gateId = timedRequest.GateId;
            _pending[gateId] = entry;

            using var timeoutCts = new CancellationTokenSource(effectiveTimeout, _time);
            try
            {
                bool notifyTimedOut = false;
                if (!string.IsNullOrWhiteSpace(_notifyWebhookUrl))
                {
                    object card = _cardFormat.ToLowerInvariant() switch
                    {
                        "slack" => new
                        {
                            text = $"Approval required from {timedRequest.RoleName} for {timedRequest.ActorName}[{timedRequest.CorrelationId}] (hash={timedRequest.BoundHash})",
                            request_id = gateId,
                            blocks = new object[]
                            {
                                new { type = "section", text = new { type = "mrkdwn", text = $"*auto-org Governance Gate*\nRole: `{timedRequest.RoleName}` | Actor: `{timedRequest.ActorName}[{timedRequest.ActorKey}]` | Correlation: `{timedRequest.CorrelationId}` | Hash: `{timedRequest.BoundHash}` | Request: `{gateId}`" } }
                            }
                        },
                        "teams" => new
                        {
                            type = "message",
                            attachments = new object[]
                            {
                                new
                                {
                                    contentType = "application/vnd.microsoft.card.adaptive",
                                    content = new
                                    {
                                        type = "AdaptiveCard",
                                        version = "1.4",
                                        body = new object[]
                                        {
                                            new { type = "TextBlock", text = $"auto-org Approval Required ({timedRequest.RoleName})", weight = "Bolder" },
                                            new { type = "TextBlock", text = $"Actor: {timedRequest.ActorName}[{timedRequest.ActorKey}] | Correlation: {timedRequest.CorrelationId} | Hash: {timedRequest.BoundHash} | Request: {gateId}" }
                                        }
                                    }
                                }
                            }
                        },
                        _ => new
                        {
                            event_type = "approval_requested",
                            request_id = gateId,
                            correlation_id = timedRequest.CorrelationId,
                            actor = timedRequest.ActorName,
                            actor_key = timedRequest.ActorKey,
                            role = timedRequest.RoleName,
                            bound_hash = timedRequest.BoundHash,
                            expires_at = timedRequest.ExpiresAt,
                            actor_state = timedRequest.ActorStateSnapshot
                        }
                    };
                    using var content = new StringContent(JsonSerializer.Serialize(card), Encoding.UTF8, "application/json");
                    using var notifyCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
                    try
                    {
                        using var resp = await _http.PostAsync(_notifyWebhookUrl, content, notifyCts.Token).ConfigureAwait(false);
                        resp.EnsureSuccessStatusCode();
                    }
                    catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        notifyTimedOut = true;
                    }
                }

                HumanApprovalDecision result;
                bool timedOut;
                if (notifyTimedOut || timeoutCts.IsCancellationRequested || _time.GetUtcNow() >= expiresAt)
                {
                    result = timeoutDecision;
                    timedOut = true;
                }
                else
                {
                    _announced[gateId] = stageTcs;
                    using var regCancel = ct.Register(() => stageTcs.TrySetCanceled(ct));
                    using var regTimeout = timeoutCts.Token.Register(() =>
                        stageTcs.TrySetResult((timeoutDecision, TimedOut: true)));
                    (result, timedOut) = await stageTcs.Task.ConfigureAwait(false);
                }

                if (!timedOut)
                    return result with { ResolvedRole = timedRequest.RoleName };

                if (roleDecl is { TimeoutAction: "escalate", EscalateTarget: { Length: > 0 } target }
                    && !visitedRoles.Contains(target))
                {
                    var escalatedEffectId = string.IsNullOrWhiteSpace(request.EffectId)
                        ? null
                        : $"{request.EffectId}:esc:{target}";
                    currentRequest = request with { RoleName = target, EffectId = escalatedEffectId };
                    continue;
                }

                return result;
            }
            finally
            {
                _announced.TryRemove(new KeyValuePair<string, TaskCompletionSource<(HumanApprovalDecision Decision, bool TimedOut)>>(gateId, stageTcs));
                _pending.TryRemove(new KeyValuePair<string, (HumanApprovalRequest, TaskCompletionSource<(HumanApprovalDecision Decision, bool TimedOut)>)>(gateId, entry));
            }
        }
    }

    /// <summary>
    /// Resolves one pending gate. A decision with <see cref="SignedApprovalDecision.RequestId"/> addresses that gate;
    /// otherwise it must match exactly one pending gate on correlation, actor, role, bound hash (and actor key when given).
    /// <paramref name="conflict"/> is set when the gate was already resolved, the signature was already used,
    /// or a legacy decision matches several gates.
    /// </summary>
    public bool TrySubmitSignedDecision(SignedApprovalDecision decision, out string error, out bool conflict)
    {
        conflict = false;
        if (!_verifier.TryVerify(decision, out error))
            return false;

        KeyValuePair<string, (HumanApprovalRequest Request, TaskCompletionSource<(HumanApprovalDecision Decision, bool TimedOut)> Tcs)> target;
        if (!string.IsNullOrWhiteSpace(decision.RequestId))
        {
            if (!_pending.TryGetValue(decision.RequestId, out var byId))
            {
                error = $"No pending approval '{decision.RequestId}'.";
                return false;
            }
            target = new(decision.RequestId, byId);
        }
        else
        {
            var matches = _pending.Where(kv => kv.Value.Request.CorrelationId == decision.CorrelationId
                && (decision.ActorKey is null || kv.Value.Request.ActorKey == decision.ActorKey)
                && MatchesTuple(kv.Value.Request, decision)).ToList();
            if (matches.Count == 0)
            {
                error = _pending.Values.Any(v => v.Request.CorrelationId == decision.CorrelationId)
                    ? "Decision role, actor, or bound hash does not match pending approval request."
                    : $"No pending approval for correlation '{decision.CorrelationId}'.";
                return false;
            }
            if (matches.Count > 1)
            {
                conflict = true;
                error = $"Several approvals are pending for correlation '{decision.CorrelationId}' with this role and bound hash; address one by requestId.";
                return false;
            }
            target = matches[0];
        }

        var request = target.Value.Request;
        if (request.ExpiresAt is { } exp && _time.GetUtcNow() >= exp)
        {
            error = $"Approval '{target.Key}' has expired.";
            return false;
        }
        if (!string.Equals(request.CorrelationId, decision.CorrelationId, StringComparison.Ordinal)
            || !MatchesTuple(request, decision)
            || (decision.ActorKey is not null && !string.Equals(request.ActorKey, decision.ActorKey, StringComparison.Ordinal)))
        {
            error = "Decision correlation, role, actor, actor key, or bound hash does not match pending approval request.";
            return false;
        }

        if (!_verifier.TryConsume(decision, out error))
        {
            conflict = true;
            return false;
        }
        if (!_pending.TryRemove(target))
        {
            conflict = true;
            error = $"Approval '{target.Key}' was already resolved.";
            return false;
        }
        target.Value.Tcs.TrySetResult((new HumanApprovalDecision(decision.Approved, decision.PrincipalId, decision.Reason), TimedOut: false));
        return true;
    }

    private static bool MatchesTuple(HumanApprovalRequest request, SignedApprovalDecision decision)
        => string.Equals(request.RoleName, decision.RoleName, StringComparison.Ordinal)
           && string.Equals(request.BoundHash, decision.BoundHash, StringComparison.Ordinal)
           && string.Equals(request.ActorName, decision.ActorName, StringComparison.Ordinal);

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// Delivers HMAC-signed JSON webhooks before the source outbox is acknowledged.
/// </summary>
public sealed class WebhookEgressDispatcher : IDisposable
{
    private readonly IOrgIngressEngine _engine;
    private readonly string _egressUrl;
    private readonly string? _hmacSecret;
    private readonly int _maxRetries;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public WebhookEgressDispatcher(IOrgIngressEngine engine, string egressUrl, string? hmacSecret = null, int maxRetries = 3)
    {
        _engine = engine;
        _egressUrl = egressUrl;
        _hmacSecret = hmacSecret;
        _maxRetries = Math.Max(1, maxRetries);
        _engine.DeliverExternalOutput += DeliverAsync;
    }

    private Task DeliverAsync(ExternalOutputEvent ev, CancellationToken ct)
        => PostAsync(_http, _egressUrl, _hmacSecret, ev, _maxRetries, ct);

    public static async Task PostAsync(
        HttpClient http,
        string egressUrl,
        string? hmacSecret,
        ExternalOutputEvent ev,
        int maxRetries = 3,
        CancellationToken ct = default)
    {
        var retries = Math.Max(1, maxRetries);
        var json = JsonSerializer.Serialize(new
        {
            envelope_id = ev.EnvelopeId,
            correlation_id = ev.CorrelationId,
            sender = ev.Sender,
            msg_type = ev.MsgType,
            payload = ev.Payload,
            timestamp = ev.Timestamp
        });
        var raw = Encoding.UTF8.GetBytes(json);

        for (int attempt = 1; attempt <= retries; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, egressUrl)
                {
                    Content = new ByteArrayContent(raw)
                };
                req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                if (!string.IsNullOrWhiteSpace(hmacSecret))
                    req.Headers.Add("X-AutoOrg-Signature", SignedApprovalVerifier.ComputeWebhookSignature(hmacSecret, raw));
                using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                return;
            }
            catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && attempt < retries && !ct.IsCancellationRequested) { }
            if (attempt < retries)
                await Task.Delay(100 * attempt, ct).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _engine.DeliverExternalOutput -= DeliverAsync;
        _http.Dispose();
    }
}

/// <summary>
/// Turnkey zero-dependency HTTP/Webhook ingress and signed approval server for `OrgFabricEngine`:
///   - `GET  /health`
///   - `POST /ingress/{actor}/{msgType}` (blocks internal principal spoofing &amp; `ApprovalGranted`; verifies canonical HMAC)
///   - `GET  /approvals/pending`
///   - `POST /approvals/{correlationId}/decide`
/// </summary>
public sealed class OrgHttpIngressHost : IAsyncDisposable
{
    public const int MaxBodyBytes = 1024 * 1024; // 1 MiB

    private readonly IOrgIngressEngine _engine;
    private readonly IngressAdmissionController _admission;
    private readonly IngressInbox? _inbox;
    private readonly WebhookHumanApprovalBroker? _approvalBroker;
    private readonly string? _ingressHmacSecret;
    private readonly HashSet<string> _internalPrincipals;
    private readonly HashSet<string>? _allowedExternalSenders;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;

    public string BaseUrl { get; }
    /// <summary>The durable inbox, unless constructed with `[ingress] inbox = "off"`.</summary>
    public IngressInbox? Inbox => _inbox;

    /// <param name="inboxBinding">
    /// `[ingress]` settings (null = defaults, so the inbox is on): requests are admitted to a durable inbox and answered
    /// `202` with a receipt (`GET /inbox/{receiptId}`) unless the client sends `Prefer: wait=N`. The inbox uses
    /// <paramref name="inboxStore"/>, or a bounded in-memory store when none is given. `inbox = "off"` runs requests on
    /// the synchronous path.
    /// </param>
    public OrgHttpIngressHost(
        IOrgIngressEngine engine,
        int port,
        string? ingressHmacSecret = null,
        WebhookHumanApprovalBroker? approvalBroker = null,
        IEnumerable<string>? allowedExternalSenders = null,
        IngressBindingEntry? inboxBinding = null,
        IInboxStore? inboxStore = null)
    {
        _engine = engine;
        _admission = engine.IngressAdmission ?? new IngressAdmissionController(engine.ActiveBundle.Spec.Name);
        if ((inboxBinding ?? IngressBindingEntry.Default).InboxEnabled)
            // A standalone host runs no stale-batch reaper, so the inbox recovers the outbox itself.
            _inbox = new IngressInbox(engine, inboxStore ?? new InMemoryInboxStore(), inboxBinding ?? IngressBindingEntry.Default,
                ownsStore: inboxStore is null, recoverOutboxes: true);
        _ingressHmacSecret = ingressHmacSecret;
        _approvalBroker = approvalBroker;
        _allowedExternalSenders = allowedExternalSenders is not null
            ? new HashSet<string>(allowedExternalSenders, StringComparer.Ordinal)
            : null;
        _internalPrincipals = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in engine.ActiveBundle.Spec.Roles) _internalPrincipals.Add(r.Name);
        foreach (var a in engine.ActiveBundle.Spec.Actors) _internalPrincipals.Add(a.Name);
        foreach (var ag in engine.ActiveBundle.Spec.Agents) _internalPrincipals.Add(ag.Name);

        BaseUrl = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add($"{BaseUrl}/");
    }

    public void Start()
    {
        _inbox?.Start();
        _listener.Start();
        _loopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().WaitAsync(ct).ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => HandleRequestAsync(ctx, ct), ct);
        }
    }

    private static async Task<(byte[]? Bytes, bool TooLarge)> ReadBoundedBodyAsync(HttpListenerRequest req, CancellationToken ct)
    {
        if (req.ContentLength64 > MaxBodyBytes) return (null, true);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int total = 0;
        while (true)
        {
            int n = await req.InputStream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
            if (total > MaxBodyBytes) return (null, true);
            ms.Write(buf, 0, n);
        }
        return (ms.ToArray(), false);
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            var path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');
            var method = ctx.Request.HttpMethod.ToUpperInvariant();

            if (method == "GET" && path == "/health")
            {
                await WriteJsonAsync(ctx.Response, 200, new
                {
                    ok = true,
                    org = _engine.ActiveBundle.Spec.Name,
                    law_sha256 = _engine.ActiveBundle.LawSha256
                }).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/approvals/pending")
            {
                await WriteJsonAsync(ctx.Response, 200, new { pending = _approvalBroker?.ListPending() ?? [] }).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.StartsWith("/approvals/", StringComparison.Ordinal) && path.EndsWith("/decide", StringComparison.Ordinal))
            {
                if (_approvalBroker is null)
                {
                    await WriteJsonAsync(ctx.Response, 404, new { error = "No approval broker configured" }).ConfigureAwait(false);
                    return;
                }
                var inner = path["/approvals/".Length..^"/decide".Length];
                if (string.IsNullOrWhiteSpace(inner) || inner.Contains('/'))
                {
                    await WriteJsonAsync(ctx.Response, 400, new { error = "Expected /approvals/{correlationId|requestId}/decide" }).ConfigureAwait(false);
                    return;
                }
                var pathCorrId = Uri.UnescapeDataString(inner);

                var (rawBody, tooLarge) = await ReadBoundedBodyAsync(ctx.Request, ct).ConfigureAwait(false);
                if (tooLarge)
                {
                    await WriteJsonAsync(ctx.Response, 413, new { error = "Request body exceeds 1 MiB limit" }).ConfigureAwait(false);
                    return;
                }

                SignedApprovalDecision? decision;
                try
                {
                    decision = JsonSerializer.Deserialize<SignedApprovalDecision>(
                        rawBody!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
                catch (JsonException)
                {
                    await WriteJsonAsync(ctx.Response, 400, new { error = "Malformed JSON body" }).ConfigureAwait(false);
                    return;
                }
                if (decision is null || string.IsNullOrWhiteSpace(decision.CorrelationId))
                {
                    await WriteJsonAsync(ctx.Response, 400, new { error = "Invalid decision JSON" }).ConfigureAwait(false);
                    return;
                }
                if (!string.Equals(pathCorrId, decision.CorrelationId, StringComparison.Ordinal)
                    && !string.Equals(pathCorrId, decision.RequestId, StringComparison.Ordinal))
                {
                    await WriteJsonAsync(ctx.Response, 400, new { error = "URL id does not match body correlationId or requestId" }).ConfigureAwait(false);
                    return;
                }
                if (!_approvalBroker.TrySubmitSignedDecision(decision, out var err, out var conflict))
                {
                    await WriteJsonAsync(ctx.Response, conflict ? 409 : 403, new { error = err }).ConfigureAwait(false);
                    return;
                }
                await WriteJsonAsync(ctx.Response, 200, new { accepted = true, correlationId = decision.CorrelationId }).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.StartsWith("/ingress/", StringComparison.Ordinal))
            {
                var parts = path["/ingress/".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2)
                {
                    await WriteJsonAsync(ctx.Response, 400, new { error = "Expected /ingress/{actor}/{msgType}" }).ConfigureAwait(false);
                    return;
                }
                var actorName = Uri.UnescapeDataString(parts[0]);
                var msgType = Uri.UnescapeDataString(parts[1]);
                var sender = ctx.Request.Headers["X-Sender"] ?? "External";
                var envId = ctx.Request.Headers["X-Idempotency-Key"];
                var ts = ctx.Request.Headers["X-AutoOrg-Timestamp"];

                // Block internal governance & principal spoofing at the ingress boundary
                if (string.Equals(msgType, ExternalIngressGuard.ApprovalGrantedMsgType, StringComparison.Ordinal)
                    || ExternalIngressGuard.IsReservedInternalEnvelope(sender, msgType)
                    || _internalPrincipals.Contains(sender))
                {
                    await WriteJsonAsync(ctx.Response, 403, new { error = $"Ingress cannot spoof internal principal '{sender}' or governance message '{msgType}'." }).ConfigureAwait(false);
                    return;
                }
                if (_allowedExternalSenders is not null && !_allowedExternalSenders.Contains(sender))
                {
                    await WriteJsonAsync(ctx.Response, 403, new { error = $"External sender '{sender}' is not allow-listed for ingress." }).ConfigureAwait(false);
                    return;
                }

                var (rawBody, tooLarge) = await ReadBoundedBodyAsync(ctx.Request, ct).ConfigureAwait(false);
                if (tooLarge)
                {
                    await WriteJsonAsync(ctx.Response, 413, new { error = "Request body exceeds 1 MiB limit" }).ConfigureAwait(false);
                    return;
                }

                if (!string.IsNullOrWhiteSpace(_ingressHmacSecret)
                    && !SignedApprovalVerifier.VerifyIngressSignature(
                        _ingressHmacSecret, method, path, sender, ctx.Request.Headers["X-Correlation-Id"], envId, ts, rawBody!, ctx.Request.Headers["X-AutoOrg-Signature"]))
                {
                    await WriteJsonAsync(ctx.Response, 401, new { error = "Invalid webhook signature" }).ConfigureAwait(false);
                    return;
                }

                if (!ExternalIngressGuard.ValidateTarget(_engine.ActiveBundle.Spec, actorName, out var targetErr))
                {
                    await WriteJsonAsync(ctx.Response, 404, new { ok = false, error = targetErr }).ConfigureAwait(false);
                    return;
                }
                if (string.IsNullOrEmpty(envId) && !string.IsNullOrWhiteSpace(_ingressHmacSecret))
                    envId = SignedApprovalVerifier.DeriveIngressEnvelopeId(
                        _engine.ActiveBundle.Spec.Name, method, path, sender, ctx.Request.Headers["X-Correlation-Id"], ts!, rawBody!);

                var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
                try
                {
                    using var doc = JsonDocument.Parse(rawBody!);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        await WriteJsonAsync(ctx.Response, 400, new { error = "Payload must be a JSON object" }).ConfigureAwait(false);
                        return;
                    }
                    foreach (var p in doc.RootElement.EnumerateObject())
                        payload[p.Name] = Unwrap(p.Value);
                }
                catch (JsonException)
                {
                    await WriteJsonAsync(ctx.Response, 400, new { error = "Malformed JSON body" }).ConfigureAwait(false);
                    return;
                }

                var corrId = ctx.Request.Headers["X-Correlation-Id"] ?? Guid.NewGuid().ToString("N")[..12];

                if (_inbox is not null)
                {
                    await HandleInboxSubmitAsync(ctx, new OrgEnvelope(envId ?? $"env_{Guid.NewGuid():N}"[..16], corrId, sender, actorName, msgType, payload),
                        rawBody!, explicitEnvelopeId: !string.IsNullOrEmpty(ctx.Request.Headers["X-Idempotency-Key"])).ConfigureAwait(false);
                    return;
                }

                IDisposable admission;
                try { admission = _admission.Admit(); }
                catch (IngressBackpressureException ex)
                {
                    await WriteBackpressureAsync(ctx.Response, ex, corrId).ConfigureAwait(false);
                    return;
                }

                // The lease lives as long as the submit, which may outlast this response, so max_inflight bounds background work too.
                Task submitTask;
                try { submitTask = _engine.SubmitExternalAsync(corrId, sender, actorName, msgType, payload, envId, ct, ingressRoot: true); }
                catch { admission.Dispose(); throw; }
                _ = submitTask.ContinueWith(_ => admission.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                var completed = await Task.WhenAny(submitTask, Task.Delay(150, ct)).ConfigureAwait(false);
                if (completed == submitTask)
                {
                    try { await submitTask.ConfigureAwait(false); }
                    catch (IngressBackpressureException ex)
                    {
                        await WriteBackpressureAsync(ctx.Response, ex, corrId).ConfigureAwait(false);
                        return;
                    }
                }
                else
                {
                    // Observe background faults to prevent UnobservedTaskException
                    _ = submitTask.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                }

                await WriteJsonAsync(ctx.Response, 202, new { accepted = true, correlationId = corrId, actor = actorName, msgType }).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && _inbox is not null && path.StartsWith("/inbox/", StringComparison.Ordinal))
            {
                await HandleReceiptAsync(ctx, path).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(ctx.Response, 404, new { error = "not_found" }).ConfigureAwait(false);
        }
        catch (OrgSecurityViolationException ex)
        {
            await WriteJsonAsync(ctx.Response, 403, new { error = ex.Message }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ingress] {ctx.Request.HttpMethod} {ctx.Request.Url?.AbsolutePath} failed: {ex}");
            await WriteJsonAsync(ctx.Response, 500, new { error = "Internal server error." }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Inbox mode: admit durably, then answer `202` + receipt at once, or wait up to `Prefer: wait=N` (capped at
    /// `max_prefer_wait_sec`) for a terminal status. The work never runs on the request.
    /// </summary>
    private async Task HandleInboxSubmitAsync(HttpListenerContext ctx, OrgEnvelope env, byte[] rawBody, bool explicitEnvelopeId)
    {
        var inbox = _inbox!;
        if (inbox.Options.RequireIdempotencyKey && !explicitEnvelopeId)
        {
            await WriteJsonAsync(ctx.Response, 400, new { ok = false, code = "idempotency_key_required", error = "X-Idempotency-Key is required." }).ConfigureAwait(false);
            return;
        }
        if (!ExternalIngressGuard.ValidateRoute(_engine.ActiveBundle.Spec, env.Target, env.Sender, env.MsgType, out var routeErr))
        {
            await WriteJsonAsync(ctx.Response, 403, new { ok = false, error = routeErr }).ConfigureAwait(false);
            return;
        }
        var (respondAsync, waitSeconds) = IngressInboxOptions.ParsePrefer(ctx.Request.Headers["Prefer"]);
        var wait = waitSeconds is { } w ? TimeSpan.FromSeconds(Math.Min(w, inbox.Options.MaxPreferWait.TotalSeconds)) : TimeSpan.Zero;

        IngressAdmitted admitted;
        try
        {
            admitted = await inbox.AdmitAsync(new IngressSubmission(env, InboxEntryCodec.Sha256Hex(rawBody), Environment.MachineName,
                string.IsNullOrWhiteSpace(_ingressHmacSecret) ? "none" : "hmac", wait == TimeSpan.Zero ? "async" : "sync")).ConfigureAwait(false);
        }
        catch (IngressRejectedException ex)
        {
            if (ex.RetryAfterSeconds is { } retry) ctx.Response.Headers["Retry-After"] = retry.ToString(CultureInfo.InvariantCulture);
            await WriteJsonAsync(ctx.Response, ex.StatusCode, new { ok = false, code = ex.Code, error = ex.Message, correlationId = env.CorrelationId }).ConfigureAwait(false);
            return;
        }
        if (waitSeconds is not null)
            ctx.Response.Headers["Preference-Applied"] = $"{(respondAsync ? "respond-async, " : "")}wait={wait.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)}";
        else if (respondAsync)
            ctx.Response.Headers["Preference-Applied"] = "respond-async";
        if (admitted.Duplicate) ctx.Response.Headers["X-AutoOrg-Idempotent-Replay"] = "true";

        var entry = admitted.Entry;
        if (wait > TimeSpan.Zero && !InboxStatus.IsTerminal(entry.Status))
            entry = await inbox.WaitForTerminalAsync(entry.EnvelopeId, wait, _cts.Token).ConfigureAwait(false) ?? entry;

        if (InboxStatus.IsTerminal(entry.Status))
        {
            var receipt = await inbox.ReceiptAsync(entry, admitted.ReceiptId).ConfigureAwait(false);
            receipt["ok"] = entry.Status == InboxStatus.Completed;
            await WriteJsonAsync(ctx.Response, IngressInbox.TerminalStatusCode(entry), receipt).ConfigureAwait(false);
            return;
        }
        var position = await inbox.Store.LanePositionAsync(inbox.Scope, entry.EnvelopeId).ConfigureAwait(false);
        ctx.Response.Headers["Location"] = $"/inbox/{admitted.ReceiptId}";
        ctx.Response.Headers["Retry-After"] = inbox.ReceiptRetryAfterSeconds(position).ToString(CultureInfo.InvariantCulture);
        await WriteJsonAsync(ctx.Response, 202, new
        {
            accepted = true,
            receiptId = admitted.ReceiptId,
            status = entry.Status,
            correlationId = env.CorrelationId,
            envelopeId = entry.EnvelopeId,
            actor = env.Target,
            msgType = env.MsgType,
            lanePosition = position
        }).ConfigureAwait(false);
    }

    /// <summary>`GET /inbox/{receiptId}`: the receipt is the capability; with an ingress secret the GET must also be signed (empty body).</summary>
    private async Task HandleReceiptAsync(HttpListenerContext ctx, string path)
    {
        var inbox = _inbox!;
        if (!string.IsNullOrWhiteSpace(_ingressHmacSecret)
            && !SignedApprovalVerifier.VerifyIngressSignature(
                _ingressHmacSecret, "GET", path, ctx.Request.Headers["X-Sender"] ?? "External", ctx.Request.Headers["X-Correlation-Id"],
                ctx.Request.Headers["X-Idempotency-Key"], ctx.Request.Headers["X-AutoOrg-Timestamp"], [], ctx.Request.Headers["X-AutoOrg-Signature"]))
        {
            await WriteJsonAsync(ctx.Response, 401, new { error = "Invalid webhook signature" }).ConfigureAwait(false);
            return;
        }
        var receiptId = Uri.UnescapeDataString(path["/inbox/".Length..]);
        var entry = await inbox.FindByReceiptAsync(receiptId).ConfigureAwait(false);
        if (entry is null)
        {
            await WriteJsonAsync(ctx.Response, 404, new { error = "Unknown or expired receipt." }).ConfigureAwait(false);
            return;
        }
        var (_, waitSeconds) = IngressInboxOptions.ParsePrefer(ctx.Request.Headers["Prefer"]);
        if (waitSeconds is { } w && !InboxStatus.IsTerminal(entry.Status))
            entry = await inbox.WaitForTerminalAsync(entry.EnvelopeId, TimeSpan.FromSeconds(Math.Min(w, inbox.Options.MaxPreferWait.TotalSeconds)), _cts.Token).ConfigureAwait(false) ?? entry;
        var body = await inbox.ReceiptAsync(entry, receiptId).ConfigureAwait(false);
        if (!InboxStatus.IsTerminal(entry.Status))
            ctx.Response.Headers["Retry-After"] = inbox.ReceiptRetryAfterSeconds(body["lanePosition"] as long?).ToString(CultureInfo.InvariantCulture);
        await WriteJsonAsync(ctx.Response, 200, body).ConfigureAwait(false);
    }

    private static object? Unwrap(JsonElement el) => OrgValueTypes.FromJson(el);

    private static async Task WriteBackpressureAsync(HttpListenerResponse resp, IngressBackpressureException ex, string correlationId)
    {
        resp.Headers["Retry-After"] = ex.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        await WriteJsonAsync(resp, 429, new { ok = false, code = ex.Code, error = ex.Message, correlationId }).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int status, object body)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));
        resp.StatusCode = status;
        resp.ContentType = "application/json";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        resp.OutputStream.Close();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        if (_loopTask is not null)
        {
            try { await _loopTask.ConfigureAwait(false); } catch { }
        }
        if (_inbox is not null) await _inbox.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
