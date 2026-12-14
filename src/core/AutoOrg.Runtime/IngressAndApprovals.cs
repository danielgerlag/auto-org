using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    string SignatureHex);

/// <summary>
/// Cryptographically verifies out-of-band human role approvals (`Manager`, `TechLead`, `Founder`)
/// by checking BOTH principal-to-role authorization (e.g., Entra ID UPN / OIDC email / `*@domain`)
/// AND constant-time HMAC-SHA256 signature over the exact hash-pinned approval tuple.
/// Canonical payload matches Python's `SignedApprovalVerifier` bit-for-bit.
/// </summary>
public sealed class SignedApprovalVerifier
{
    private readonly string _orgName;
    private readonly byte[] _secretKey;
    private readonly bool _enforceRolePolicy;
    private readonly Dictionary<string, HashSet<string>> _rolePrincipals;

    public SignedApprovalVerifier(
        string orgName,
        string hmacSecret,
        IReadOnlyDictionary<string, IEnumerable<string>>? rolePrincipals = null)
    {
        if (string.IsNullOrWhiteSpace(hmacSecret))
            throw new ArgumentException("HMAC secret must not be empty.", nameof(hmacSecret));
        _orgName = orgName;
        _secretKey = Encoding.UTF8.GetBytes(hmacSecret);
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

        var expectedHex = Sign(
            decision.CorrelationId, decision.ActorName, decision.RoleName,
            decision.BoundHash, decision.PrincipalId, decision.Approved);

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
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly ConcurrentDictionary<string, (HumanApprovalRequest Request, TaskCompletionSource<HumanApprovalDecision> Tcs)> _pending = new(StringComparer.Ordinal);

    public WebhookHumanApprovalBroker(
        SignedApprovalVerifier verifier,
        string? notifyWebhookUrl = null,
        string cardFormat = "generic",
        TimeSpan? timeout = null)
    {
        _verifier = verifier;
        _notifyWebhookUrl = notifyWebhookUrl;
        _cardFormat = cardFormat;
        _timeout = timeout ?? TimeSpan.FromMinutes(30);
    }

    public IReadOnlyList<HumanApprovalRequest> ListPending()
        => _pending.Values.Select(v => v.Request).ToList();

    public async Task<HumanApprovalDecision> RequestApprovalAsync(HumanApprovalRequest request, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<HumanApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = (request, tcs);
        if (!_pending.TryAdd(request.CorrelationId, entry))
            throw new InvalidOperationException($"An approval request is already pending for correlation '{request.CorrelationId}'.");

        try
        {
            if (!string.IsNullOrWhiteSpace(_notifyWebhookUrl))
            {
                object card = _cardFormat.ToLowerInvariant() switch
                {
                    "slack" => new
                    {
                        text = $"Approval required from {request.RoleName} for {request.ActorName}[{request.CorrelationId}] (hash={request.BoundHash})",
                        blocks = new object[]
                        {
                            new { type = "section", text = new { type = "mrkdwn", text = $"*auto-org Governance Gate*\nRole: `{request.RoleName}` | Actor: `{request.ActorName}` | Correlation: `{request.CorrelationId}` | Hash: `{request.BoundHash}`" } }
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
                                        new { type = "TextBlock", text = $"auto-org Approval Required ({request.RoleName})", weight = "Bolder" },
                                        new { type = "TextBlock", text = $"Actor: {request.ActorName} | Correlation: {request.CorrelationId} | Hash: {request.BoundHash}" }
                                    }
                                }
                            }
                        }
                    },
                    _ => new
                    {
                        event_type = "approval_requested",
                        correlation_id = request.CorrelationId,
                        actor = request.ActorName,
                        role = request.RoleName,
                        bound_hash = request.BoundHash,
                        actor_state = request.ActorStateSnapshot
                    }
                };
                using var content = new StringContent(JsonSerializer.Serialize(card), Encoding.UTF8, "application/json");
                using var resp = await _http.PostAsync(_notifyWebhookUrl, content, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
            }

            using var timeoutCts = new CancellationTokenSource(_timeout);
            using var regCancel = ct.Register(() => tcs.TrySetCanceled(ct));
            using var regTimeout = timeoutCts.Token.Register(() =>
                tcs.TrySetResult(new HumanApprovalDecision(false, "sla-timeout", $"Approval SLA timed out after {_timeout.TotalSeconds:0.#}s")));

            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(new KeyValuePair<string, (HumanApprovalRequest, TaskCompletionSource<HumanApprovalDecision>)>(request.CorrelationId, entry));
        }
    }

    public bool TrySubmitSignedDecision(SignedApprovalDecision decision, out string error, out bool conflict)
    {
        conflict = false;
        if (!_verifier.TryVerify(decision, out error))
            return false;
        if (!_pending.TryGetValue(decision.CorrelationId, out var entry))
        {
            error = $"No pending approval for correlation '{decision.CorrelationId}'.";
            return false;
        }
        if (!string.Equals(entry.Request.RoleName, decision.RoleName, StringComparison.Ordinal)
            || !string.Equals(entry.Request.BoundHash, decision.BoundHash, StringComparison.Ordinal)
            || !string.Equals(entry.Request.ActorName, decision.ActorName, StringComparison.Ordinal))
        {
            error = "Decision role, actor, or bound hash does not match pending approval request.";
            return false;
        }

        if (!_pending.TryRemove(new KeyValuePair<string, (HumanApprovalRequest, TaskCompletionSource<HumanApprovalDecision>)>(decision.CorrelationId, entry)))
        {
            conflict = true;
            error = $"Approval for correlation '{decision.CorrelationId}' was already resolved.";
            return false;
        }
        entry.Tcs.TrySetResult(new HumanApprovalDecision(decision.Approved, decision.PrincipalId, decision.Reason));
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
    private readonly WebhookHumanApprovalBroker? _approvalBroker;
    private readonly string? _ingressHmacSecret;
    private readonly HashSet<string> _internalPrincipals;
    private readonly HashSet<string>? _allowedExternalSenders;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;

    public string BaseUrl { get; }

    public OrgHttpIngressHost(
        IOrgIngressEngine engine,
        int port,
        string? ingressHmacSecret = null,
        WebhookHumanApprovalBroker? approvalBroker = null,
        IEnumerable<string>? allowedExternalSenders = null)
    {
        _engine = engine;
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
                    await WriteJsonAsync(ctx.Response, 400, new { error = "Expected /approvals/{correlationId}/decide" }).ConfigureAwait(false);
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
                if (!string.Equals(pathCorrId, decision.CorrelationId, StringComparison.Ordinal))
                {
                    await WriteJsonAsync(ctx.Response, 400, new { error = "URL correlationId does not match body correlationId" }).ConfigureAwait(false);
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

                var submitTask = _engine.SubmitExternalAsync(corrId, sender, actorName, msgType, payload, envId, ct);
                var completed = await Task.WhenAny(submitTask, Task.Delay(150, ct)).ConfigureAwait(false);
                if (completed == submitTask)
                {
                    await submitTask.ConfigureAwait(false);
                }
                else
                {
                    // Observe background faults to prevent UnobservedTaskException
                    _ = submitTask.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                }

                await WriteJsonAsync(ctx.Response, 202, new { accepted = true, correlationId = corrId, actor = actorName, msgType }).ConfigureAwait(false);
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
            await WriteJsonAsync(ctx.Response, 500, new { error = ex.Message }).ConfigureAwait(false);
        }
    }

    private static object? Unwrap(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt32(out var i) ? i : el.TryGetInt64(out var l) ? l : el.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Array => el.EnumerateArray().Select(Unwrap).ToList(),
        JsonValueKind.Object => el.EnumerateObject().ToDictionary(p => p.Name, p => Unwrap(p.Value), StringComparer.Ordinal),
        _ => el.GetRawText()
    };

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
        _cts.Dispose();
    }
}
