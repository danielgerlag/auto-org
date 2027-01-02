using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public sealed record SignedRoleTaskResponse(
    string CorrelationId,
    string ActorName,
    string ActorKey,
    string RoleName,
    string TaskName,
    string BoundHash,
    string TaskId,
    string PrincipalId,
    IReadOnlyDictionary<string, object?> Response,
    string ResponseSha256,
    long ExpiresAtUnix,
    string SignatureHex,
    string? Reason = null);

/// <summary>
/// Cryptographically verifies out-of-band role task responses by checking BOTH principal-to-role authorization
/// (e.g., Entra ID UPN / OIDC email / service principal / `*@domain`) AND constant-time HMAC-SHA256 signature
/// over the exact gate-bound tuple:
/// <c>("autoorg.role_task.v1", org, correlation, actor, actorKey, role, taskName, boundHash, taskId, principal, responseSha256, expiresAtUnix)</c>.
/// Brokers call <see cref="TryConsume"/> once a response resolves a task so the same signature cannot answer another one.
/// </summary>
public sealed class SignedRoleTaskVerifier
{
    public const string Domain = "autoorg.role_task.v1";

    private readonly string _orgName;
    private readonly byte[] _secretKey;
    private readonly bool _enforceRolePolicy;
    private readonly Dictionary<string, HashSet<string>> _rolePrincipals;
    private readonly TimeProvider _time;
    private readonly IRoleTaskSignatureLedger _consumed;

    public SignedRoleTaskVerifier(
        string orgName,
        string hmacSecret,
        IReadOnlyDictionary<string, IEnumerable<string>>? rolePrincipals = null,
        TimeProvider? timeProvider = null,
        IRoleTaskSignatureLedger? consumedSignatures = null)
    {
        if (string.IsNullOrWhiteSpace(hmacSecret))
            throw new ArgumentException("HMAC secret must not be empty.", nameof(hmacSecret));
        _orgName = orgName;
        _secretKey = Encoding.UTF8.GetBytes(hmacSecret);
        _time = timeProvider ?? TimeProvider.System;
        _consumed = consumedSignatures ?? new InMemoryRoleTaskSignatureLedger();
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
        string actorKey,
        string roleName,
        string taskName,
        string boundHash,
        string taskId,
        string principalId,
        string responseSha256,
        long expiresAtUnix)
    {
        var canonical = EncodeLengthPrefixed(
            Domain, _orgName, correlationId, actorName, actorKey, roleName, taskName, boundHash, taskId,
            principalId, responseSha256, expiresAtUnix.ToString(CultureInfo.InvariantCulture));
        var mac = HMACSHA256.HashData(_secretKey, Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(mac).ToLowerInvariant();
    }

    /// <summary>
    /// Records a verified response signature as used by the task it names. Returns false when the same signature
    /// is already recorded for another task; a retry for the same taskId succeeds.
    /// </summary>
    public bool TryConsume(SignedRoleTaskResponse decision, out string error)
    {
        var holder = string.IsNullOrEmpty(decision.TaskId) ? Guid.NewGuid().ToString("N") : decision.TaskId;
        var now = _time.GetUtcNow();
        var retainUntil = DateTimeOffset.FromUnixTimeSeconds(decision.ExpiresAtUnix);
        if (!_consumed.TryRecord(SignatureId(decision), holder, retainUntil, now))
        {
            error = "Role task response signature was already used.";
            return false;
        }
        error = "";
        return true;
    }

    public bool IsConsumed(SignedRoleTaskResponse decision)
        => _consumed.Contains(SignatureId(decision), _time.GetUtcNow());

    public bool TryAccept(SignedRoleTaskResponse decision, out string error, out bool conflict)
    {
        conflict = false;
        if (!TryVerify(decision, out error))
            return false;
        conflict = !TryConsume(decision, out error);
        return !conflict;
    }

    private static string SignatureId(SignedRoleTaskResponse decision) => decision.SignatureHex.Trim().ToLowerInvariant();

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

    public bool TryVerify(SignedRoleTaskResponse decision, out string error)
    {
        if (string.IsNullOrWhiteSpace(decision.CorrelationId)
            || string.IsNullOrWhiteSpace(decision.ActorName)
            || string.IsNullOrWhiteSpace(decision.ActorKey)
            || string.IsNullOrWhiteSpace(decision.RoleName)
            || string.IsNullOrWhiteSpace(decision.TaskName)
            || string.IsNullOrWhiteSpace(decision.TaskId)
            || string.IsNullOrWhiteSpace(decision.PrincipalId)
            || string.IsNullOrWhiteSpace(decision.ResponseSha256)
            || string.IsNullOrWhiteSpace(decision.SignatureHex))
        {
            error = "Missing required signed role task response fields.";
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

        if (_time.GetUtcNow().ToUnixTimeSeconds() > decision.ExpiresAtUnix)
        {
            error = "Role task response signature has expired.";
            return false;
        }

        var expectedHex = Sign(
            decision.CorrelationId, decision.ActorName, decision.ActorKey, decision.RoleName, decision.TaskName,
            decision.BoundHash ?? "", decision.TaskId, decision.PrincipalId, decision.ResponseSha256, decision.ExpiresAtUnix);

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
            error = "Cryptographic role task response signature verification failed.";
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
        => IngressSignatureError(secret, method, path, sender, correlationId, idempotencyKey, timestamp, rawBody, headerValue, maxSkewSeconds) is null;

    public static string? IngressSignatureError(
        string secret, string method, string path, string sender, string? correlationId,
        string? idempotencyKey, string? timestamp, ReadOnlySpan<byte> rawBody, string? headerValue,
        int maxSkewSeconds = 300)
    {
        if (string.IsNullOrWhiteSpace(headerValue)) return "INVALID_SIGNATURE";
        if (string.IsNullOrWhiteSpace(timestamp)) return "TIMESTAMP_REQUIRED";
        if (!long.TryParse(timestamp, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var unixSec)) return "INVALID_TIMESTAMP";
        var skew = Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - unixSec);
        if (skew > maxSkewSeconds) return "TIMESTAMP_EXPIRED";
        var expected = Encoding.ASCII.GetBytes(ComputeIngressSignature(secret, method, path, sender, correlationId, idempotencyKey, timestamp, rawBody));
        var actual = Encoding.ASCII.GetBytes(headerValue.Trim().ToLowerInvariant());
        return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual) ? null : "INVALID_SIGNATURE";
    }

    public const string IngressEnvelopeIdDomain = "autoorg.ingress_env.v1";
    public const string MultipartIngressDomain = "autoorg.multipart_ingress.v1";

    /// <summary>
    /// Canonical signing and deduplication body for <c>multipart/form-data</c> ingress: binds the JSON
    /// <c>envelope</c> part together with every attachment's field name, filename, media type, byte length,
    /// and content SHA-256 (matching Python <c>SignedRoleTaskVerifier.compute_multipart_signing_body</c>).
    /// </summary>
    public static string ComputeMultipartSigningBody(
        string rawEnvelopeJson,
        IReadOnlyList<(string FieldName, string Filename, string MediaType, long SizeBytes, string Sha256)> attachments)
    {
        if (attachments.Count == 0) return rawEnvelopeJson;
        var parts = new string[2 + attachments.Count];
        parts[0] = MultipartIngressDomain;
        parts[1] = rawEnvelopeJson;
        for (int i = 0; i < attachments.Count; i++)
        {
            var a = attachments[i];
            parts[2 + i] = EncodeLengthPrefixed(
                a.FieldName,
                OrgFile.SanitizeFilename(a.Filename),
                OrgFile.NormalizeMediaType(a.MediaType),
                a.SizeBytes.ToString(CultureInfo.InvariantCulture),
                a.Sha256.ToLowerInvariant());
        }
        return EncodeLengthPrefixed(parts);
    }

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

/// <summary>Record of role task signatures that already resolved a task.</summary>
public interface IRoleTaskSignatureLedger
{
    bool TryRecord(string signature, string holder, DateTimeOffset retainUntil, DateTimeOffset now);
    bool Contains(string signature, DateTimeOffset now);
}

public sealed class InMemoryRoleTaskSignatureLedger : IRoleTaskSignatureLedger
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

public static class RoleTaskResponseBinding
{
    public static long ExpiresAt(JsonObject body)
        => (body["expiresAt"] ?? body["ExpiresAt"] ?? body["expiresAtUnix"] ?? body["ExpiresAtUnix"]) is JsonValue v
            && v.TryGetValue<long>(out var unix) ? unix : 0;

    public static Dictionary<string, object?> ReadResponseObject(JsonObject body)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if ((body["response"] ?? body["Response"]) is JsonObject obj)
        {
            foreach (var (k, node) in obj)
            {
                if (node is null) { result[k] = null; continue; }
                using var doc = JsonDocument.Parse(node.ToJsonString());
                result[k] = OrgValueTypes.FromJson(doc.RootElement);
            }
        }
        return result;
    }
}

/// <summary>
/// Async out-of-band role task broker dispatching schema-driven notifications to Slack, Teams Adaptive Cards,
/// or generic webhooks, parking until a cryptographically verified response arrives or SLA expires.
/// </summary>
public sealed class WebhookRoleTaskBroker : IRoleTaskHandler, IDisposable
{
    private readonly SignedRoleTaskVerifier _verifier;
    private readonly string? _notifyWebhookUrl;
    private readonly string _cardFormat; // "generic" | "slack" | "teams"
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _time;
    private volatile OrgSpec? _spec;
    private volatile Dictionary<string, RoleDecl> _roles;
    private readonly HttpClient _http = NoRedirectHttp.CreateClient(TimeSpan.FromSeconds(15));
    private readonly ConcurrentDictionary<string, TaskCompletionSource<RoleTaskResponse>> _chains = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (RoleTaskRequest Request, TaskCompletionSource<(RoleTaskResponse Response, bool TimedOut)> Tcs)> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(RoleTaskResponse Response, bool TimedOut)>> _announced = new(StringComparer.Ordinal);

    public WebhookRoleTaskBroker(
        SignedRoleTaskVerifier verifier,
        string? notifyWebhookUrl = null,
        string cardFormat = "generic",
        TimeSpan? timeout = null,
        IReadOnlyList<RoleDecl>? roles = null,
        TimeProvider? timeProvider = null,
        OrgSpec? spec = null)
    {
        _verifier = verifier;
        _notifyWebhookUrl = notifyWebhookUrl;
        _cardFormat = cardFormat;
        _timeout = timeout ?? TimeSpan.FromMinutes(30);
        _time = timeProvider ?? TimeProvider.System;
        _spec = spec;
        _roles = BuildRoleMap(roles ?? spec?.Roles);
    }

    public void UpdateSpec(OrgSpec spec)
    {
        _spec = spec;
        _roles = BuildRoleMap(spec.Roles);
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

    public IReadOnlyList<RoleTaskRequest> ListPending()
        => _pending.Values.Where(Announced).Select(v => v.Request).ToList();

    private bool Announced((RoleTaskRequest Request, TaskCompletionSource<(RoleTaskResponse Response, bool TimedOut)> Tcs) gate)
        => _announced.TryGetValue(gate.Request.GateId, out var tcs) && ReferenceEquals(tcs, gate.Tcs);

    public IReadOnlyList<RoleTaskRequest> FindPending(string id)
        => _pending.TryGetValue(id, out var gate) && Announced(gate)
            ? [gate.Request]
            : _pending.Values.Where(Announced).Select(v => v.Request).Where(r => r.CorrelationId == id).ToList();

    public async Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct = default)
    {
        var rootGateId = request.GateId;
        var chainTcs = new TaskCompletionSource<RoleTaskResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var existingChain = _chains.GetOrAdd(rootGateId, chainTcs);
        if (!ReferenceEquals(existingChain, chainTcs))
            return await existingChain.Task.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var finalResponse = await RunChainAsync(request, ct).ConfigureAwait(false);
            chainTcs.TrySetResult(finalResponse);
            return finalResponse;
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
            _chains.TryRemove(new KeyValuePair<string, TaskCompletionSource<RoleTaskResponse>>(rootGateId, chainTcs));
        }
    }

    private async Task<RoleTaskResponse> RunChainAsync(RoleTaskRequest request, CancellationToken ct)
    {
        var currentRequest = request;
        var visitedRoles = new HashSet<string>(StringComparer.Ordinal);

        while (true)
        {
            visitedRoles.Add(currentRequest.RoleName);
            var effectiveTimeout = ResolveTimeout(currentRequest.RoleName, out var roleDecl);
            var expiresAt = _time.GetUtcNow() + effectiveTimeout;
            var timedRequest = currentRequest with { ExpiresAt = expiresAt };
            var timeoutResponse = new RoleTaskResponse(
                new Dictionary<string, object?>(StringComparer.Ordinal),
                "sla-timeout",
                TimedOut: true,
                Reason: $"Role task '{timedRequest.TaskName}' SLA timed out for role '{timedRequest.RoleName}' after {effectiveTimeout.TotalSeconds:0.#}s")
            {
                ResolvedRole = timedRequest.RoleName
            };

            var stageTcs = new TaskCompletionSource<(RoleTaskResponse Response, bool TimedOut)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entry = (timedRequest, stageTcs);
            var gateId = timedRequest.GateId;
            _pending[gateId] = entry;

            using var timeoutCts = new CancellationTokenSource(effectiveTimeout, _time);
            try
            {
                bool notifyTimedOut = false;
                if (!string.IsNullOrWhiteSpace(_notifyWebhookUrl))
                {
                    object card = BuildCard(timedRequest, gateId, _cardFormat);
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

                RoleTaskResponse result;
                bool timedOut;
                if (notifyTimedOut || timeoutCts.IsCancellationRequested || _time.GetUtcNow() >= expiresAt)
                {
                    result = timeoutResponse;
                    timedOut = true;
                }
                else
                {
                    _announced[gateId] = stageTcs;
                    using var regCancel = ct.Register(() => stageTcs.TrySetCanceled(ct));
                    using var regTimeout = timeoutCts.Token.Register(() =>
                        stageTcs.TrySetResult((timeoutResponse, TimedOut: true)));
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
                _announced.TryRemove(new KeyValuePair<string, TaskCompletionSource<(RoleTaskResponse Response, bool TimedOut)>>(gateId, stageTcs));
                _pending.TryRemove(new KeyValuePair<string, (RoleTaskRequest, TaskCompletionSource<(RoleTaskResponse Response, bool TimedOut)>)>(gateId, entry));
            }
        }
    }

    public static object BuildCard(RoleTaskRequest req, string taskId, string cardFormat = "generic")
    {
        var prompt = string.IsNullOrWhiteSpace(req.Schema?.Prompt) ? req.TaskName : req.Schema!.Prompt;
        return cardFormat.ToLowerInvariant() switch
        {
            "slack" => new
            {
                text = $"Role task {req.TaskName} assigned to {req.RoleName} for {req.ActorName}[{req.ActorKey}]: {prompt}",
                task_id = taskId,
                blocks = new object[]
                {
                    new { type = "section", text = new { type = "mrkdwn", text = $"*auto-org Role Task: `{req.TaskName}`*\n{prompt}\nRole: `{req.RoleName}` | Actor: `{req.ActorName}[{req.ActorKey}]` | Correlation: `{req.CorrelationId}` | Task: `{taskId}`" } }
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
                            body = BuildTeamsAdaptiveBody(req, taskId, prompt)
                        }
                    }
                }
            },
            _ => new
            {
                event_type = "role_task_assigned",
                task_id = taskId,
                correlation_id = req.CorrelationId,
                actor = req.ActorName,
                actor_key = req.ActorKey,
                role = req.RoleName,
                task_name = req.TaskName,
                prompt,
                bound_hash = req.BoundHash,
                expires_at = req.ExpiresAt,
                context = req.ContextArgs,
                schema = req.Schema
            }
        };
    }

    private static object[] BuildTeamsAdaptiveBody(RoleTaskRequest req, string taskId, string prompt)
    {
        var items = new List<object>
        {
            new { type = "TextBlock", text = $"auto-org Role Task: {req.TaskName} ({req.RoleName})", weight = "Bolder" },
            new { type = "TextBlock", text = prompt, wrap = true },
            new { type = "TextBlock", text = $"Actor: {req.ActorName}[{req.ActorKey}] | Correlation: {req.CorrelationId} | Task: {taskId}", isSubtle = true }
        };
        if (req.Schema is { } schema)
        {
            foreach (var f in schema.ResponseFields)
            {
                if (f.Options is { Count: > 0 } opts)
                {
                    items.Add(new
                    {
                        type = "Input.ChoiceSet",
                        id = f.Name,
                        label = f.Name,
                        isRequired = !f.Optional,
                        choices = opts.Select(o => new { title = o, value = o }).ToArray()
                    });
                }
                else if (f.Type == "Bool")
                {
                    items.Add(new
                    {
                        type = "Input.ChoiceSet",
                        id = f.Name,
                        label = f.Name,
                        isRequired = !f.Optional,
                        choices = new[] { new { title = "Yes / Approve", value = "true" }, new { title = "No / Reject", value = "false" } }
                    });
                }
                else if (f.Type is "Int" or "Float")
                {
                    items.Add(new { type = "Input.Number", id = f.Name, label = f.Name, isRequired = !f.Optional });
                }
                else
                {
                    items.Add(new { type = "Input.Text", id = f.Name, label = f.Name, isMultiline = true, isRequired = !f.Optional });
                }
            }
        }
        return items.ToArray();
    }

    public bool TrySubmitSignedResponse(SignedRoleTaskResponse submission, out string error, out bool conflict)
    {
        conflict = false;
        if (!_verifier.TryVerify(submission, out error))
            return false;

        if (!_pending.TryGetValue(submission.TaskId, out var target))
        {
            error = $"No pending role task '{submission.TaskId}'.";
            return false;
        }

        var request = target.Request;
        if (request.ExpiresAt is { } exp && _time.GetUtcNow() >= exp)
        {
            error = $"Role task '{submission.TaskId}' has expired.";
            return false;
        }
        if (!string.Equals(request.CorrelationId, submission.CorrelationId, StringComparison.Ordinal)
            || !string.Equals(request.ActorName, submission.ActorName, StringComparison.Ordinal)
            || !string.Equals(request.ActorKey, submission.ActorKey, StringComparison.Ordinal)
            || !string.Equals(request.RoleName, submission.RoleName, StringComparison.Ordinal)
            || !string.Equals(request.TaskName, submission.TaskName, StringComparison.Ordinal)
            || !string.Equals(request.BoundHash, submission.BoundHash, StringComparison.Ordinal))
        {
            error = "Submission correlation, actor, actor key, role, task name, or bound hash does not match pending role task.";
            return false;
        }

        if (_spec is not { } spec || spec.RoleTaskDecls.FirstOrDefault(t => t.Name == request.TaskName) is not { } taskDecl)
        {
            error = $"Role task schema for '{request.TaskName}' is unavailable; configure WebhookRoleTaskBroker with the active OrgSpec.";
            return false;
        }
        if (!RoleTaskCodec.TryValidateResponse(spec, taskDecl, submission.Response, out var coerced, out error))
            return false;
        var expectedSha = RoleTaskCodec.ComputeResponseSha256(taskDecl, coerced);
        if (!string.Equals(expectedSha, submission.ResponseSha256, StringComparison.OrdinalIgnoreCase))
        {
            error = "Response payload does not match signed responseSha256.";
            return false;
        }
        IReadOnlyDictionary<string, object?> validated = coerced;

        if (!_verifier.TryConsume(submission, out error))
        {
            conflict = true;
            return false;
        }
        if (!_pending.TryRemove(new KeyValuePair<string, (RoleTaskRequest, TaskCompletionSource<(RoleTaskResponse, bool)>)>(submission.TaskId, target)))
        {
            conflict = true;
            error = $"Role task '{submission.TaskId}' was already resolved.";
            return false;
        }
        target.Tcs.TrySetResult((new RoleTaskResponse(validated, submission.PrincipalId, TimedOut: false, Reason: submission.Reason), TimedOut: false));
        return true;
    }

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
    private readonly HttpClient _http = NoRedirectHttp.CreateClient(TimeSpan.FromSeconds(15));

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

    /// <summary>Posts one signed output. <paramref name="http"/> must not follow redirects (see <see cref="NoRedirectHttp"/>).</summary>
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
                    req.Headers.Add("X-AutoOrg-Signature", SignedRoleTaskVerifier.ComputeWebhookSignature(hmacSecret, raw));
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
/// Turnkey zero-dependency HTTP/Webhook ingress and signed role-task server for `OrgFabricEngine`:
///   - `GET  /health`
///   - `POST /ingress/{actor}/{msgType}` (blocks internal principal spoofing &amp; role_task responses; verifies canonical HMAC)
///   - `GET  /role-tasks/pending`
///   - `POST /role-tasks/{taskId}/respond`
/// </summary>
public sealed class OrgHttpIngressHost : IAsyncDisposable
{
    public const int MaxBodyBytes = 1024 * 1024; // 1 MiB

    private readonly IOrgIngressEngine _engine;
    private readonly IngressAdmissionController _admission;
    private readonly IngressInbox? _inbox;
    private readonly WebhookRoleTaskBroker? _roleTaskBroker;
    private readonly string? _ingressHmacSecret;
    private readonly HashSet<string> _internalPrincipals;
    private readonly HashSet<string>? _allowedExternalSenders;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;

    public string BaseUrl { get; }
    public IngressInbox? Inbox => _inbox;

    public OrgHttpIngressHost(
        IOrgIngressEngine engine,
        int port,
        string? ingressHmacSecret = null,
        WebhookRoleTaskBroker? roleTaskBroker = null,
        IEnumerable<string>? allowedExternalSenders = null,
        IngressBindingEntry? inboxBinding = null,
        IInboxStore? inboxStore = null)
    {
        _engine = engine;
        _admission = engine.IngressAdmission ?? new IngressAdmissionController(engine.ActiveBundle.Spec.Name);
        if ((inboxBinding ?? IngressBindingEntry.Default).InboxEnabled)
            _inbox = new IngressInbox(engine, inboxStore ?? new InMemoryInboxStore(), inboxBinding ?? IngressBindingEntry.Default,
                ownsStore: inboxStore is null, recoverOutboxes: true);
        _ingressHmacSecret = ingressHmacSecret;
        _roleTaskBroker = roleTaskBroker;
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

            if (method == "GET" && path == "/role-tasks/pending")
            {
                await WriteJsonAsync(ctx.Response, 200, new { pending = _roleTaskBroker?.ListPending() ?? [] }).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.StartsWith("/role-tasks/", StringComparison.Ordinal) && path.EndsWith("/respond", StringComparison.Ordinal))
            {
                if (_roleTaskBroker is null)
                {
                    await WriteJsonAsync(ctx.Response, 404, new { error = "No role task broker configured" }).ConfigureAwait(false);
                    return;
                }
                var inner = path["/role-tasks/".Length..^"/respond".Length];
                if (string.IsNullOrWhiteSpace(inner) || inner.Contains('/'))
                {
                    await WriteJsonAsync(ctx.Response, 400, new { error = "Expected /role-tasks/{taskId}/respond" }).ConfigureAwait(false);
                    return;
                }
                var pathTaskId = Uri.UnescapeDataString(inner);

                var (rawBody, tooLarge) = await ReadBoundedBodyAsync(ctx.Request, ct).ConfigureAwait(false);
                if (tooLarge)
                {
                    await WriteJsonAsync(ctx.Response, 413, new { error = "Request body exceeds 1 MiB limit" }).ConfigureAwait(false);
                    return;
                }

                JsonObject? bodyObj;
                try { bodyObj = JsonNode.Parse(rawBody!)?.AsObject(); }
                catch (JsonException)
                {
                    await WriteJsonAsync(ctx.Response, 400, new { error = "Malformed JSON body" }).ConfigureAwait(false);
                    return;
                }
                if (bodyObj is null)
                {
                    await WriteJsonAsync(ctx.Response, 400, new { error = "Invalid response JSON" }).ConfigureAwait(false);
                    return;
                }

                string? ReadStr(params string[] keys)
                {
                    foreach (var k in keys)
                        if (bodyObj.TryGetPropertyValue(k, out var n) && n is not null)
                            return n.GetValue<string>();
                    return null;
                }
                var bodyTaskId = ReadStr("taskId", "TaskId");
                if (!string.IsNullOrEmpty(bodyTaskId) && !string.Equals(bodyTaskId, pathTaskId, StringComparison.Ordinal))
                {
                    await WriteJsonAsync(ctx.Response, 400, new { error = $"Path taskId '{pathTaskId}' does not match body taskId '{bodyTaskId}'." }).ConfigureAwait(false);
                    return;
                }

                var pending = _roleTaskBroker.FindPending(pathTaskId).FirstOrDefault();
                var respDict = RoleTaskResponseBinding.ReadResponseObject(bodyObj);
                var taskName = ReadStr("taskName", "TaskName") ?? pending?.TaskName ?? "";
                var respSha = ReadStr("responseSha256", "ResponseSha256") ?? "";
                if (_engine.ActiveBundle.Spec.RoleTaskDecls.FirstOrDefault(t => t.Name == taskName) is { } td)
                {
                    if (!RoleTaskCodec.TryValidateResponse(_engine.ActiveBundle.Spec, td, respDict, out var coerced, out var verr))
                    {
                        await WriteJsonAsync(ctx.Response, 400, new { error = verr }).ConfigureAwait(false);
                        return;
                    }
                    respDict = coerced;
                    var expectedSha = RoleTaskCodec.ComputeResponseSha256(td, coerced);
                    if (!string.IsNullOrEmpty(respSha) && !string.Equals(respSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteJsonAsync(ctx.Response, 403, new { error = "Response payload does not match signed responseSha256." }).ConfigureAwait(false);
                        return;
                    }
                    respSha = expectedSha;
                }

                var submission = new SignedRoleTaskResponse(
                    CorrelationId: ReadStr("correlationId", "CorrelationId") ?? pending?.CorrelationId ?? "",
                    ActorName: ReadStr("actorName", "ActorName") ?? pending?.ActorName ?? "",
                    ActorKey: ReadStr("actorKey", "ActorKey") ?? pending?.ActorKey ?? "",
                    RoleName: ReadStr("roleName", "RoleName") ?? pending?.RoleName ?? "",
                    TaskName: taskName,
                    BoundHash: ReadStr("boundHash", "BoundHash") ?? pending?.BoundHash ?? "",
                    TaskId: pathTaskId,
                    PrincipalId: ReadStr("principalId", "PrincipalId", "principal", "Principal") ?? "",
                    Response: respDict,
                    ResponseSha256: respSha,
                    ExpiresAtUnix: RoleTaskResponseBinding.ExpiresAt(bodyObj),
                    SignatureHex: ReadStr("signatureHex", "SignatureHex", "signature", "Signature") ?? "",
                    Reason: ReadStr("reason", "Reason"));

                if (!_roleTaskBroker.TrySubmitSignedResponse(submission, out var err, out var conflict))
                {
                    await WriteJsonAsync(ctx.Response, conflict ? 409 : 403, new { error = err }).ConfigureAwait(false);
                    return;
                }
                await WriteJsonAsync(ctx.Response, 200, new { accepted = true, taskId = pathTaskId, correlationId = submission.CorrelationId }).ConfigureAwait(false);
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

                if (!ExternalIngressGuard.Validate(_engine.ActiveBundle.Spec, sender, msgType, out var guardErr))
                {
                    await WriteJsonAsync(ctx.Response, 403, new { error = guardErr }).ConfigureAwait(false);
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
                    && !SignedRoleTaskVerifier.VerifyIngressSignature(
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
                    envId = SignedRoleTaskVerifier.DeriveIngressEnvelopeId(
                        _engine.ActiveBundle.Spec.Name, method, path, sender, ctx.Request.Headers["X-Correlation-Id"], ts!, rawBody!);

                var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
                try
                {
                    using var doc = JsonDocument.Parse(rawBody!, new JsonDocumentOptions { AllowDuplicateProperties = false });
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        await WriteJsonAsync(ctx.Response, 400, new { error = "Payload must be a JSON object" }).ConfigureAwait(false);
                        return;
                    }
                    foreach (var p in doc.RootElement.EnumerateObject())
                        payload[p.Name] = Unwrap(p.Value);
                }
                catch (JsonException ex)
                {
                    await WriteJsonAsync(ctx.Response, 400, new { ok = false, code = "invalid_payload", error = $"Malformed JSON body: {ex.Message}" }).ConfigureAwait(false);
                    return;
                }

                var corrId = ctx.Request.Headers["X-Correlation-Id"] ?? Guid.NewGuid().ToString("N")[..12];
                try { OrgValueTypes.ValidateIngressPayload(_engine.ActiveBundle.Spec, msgType, payload); }
                catch (OrgValueTypeException ex)
                {
                    await WriteJsonAsync(ctx.Response, 400, new { ok = false, code = "invalid_payload", error = ex.Message, correlationId = corrId }).ConfigureAwait(false);
                    return;
                }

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

    private async Task HandleReceiptAsync(HttpListenerContext ctx, string path)
    {
        var inbox = _inbox!;
        if (!string.IsNullOrWhiteSpace(_ingressHmacSecret)
            && !SignedRoleTaskVerifier.VerifyIngressSignature(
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
