using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace AutoOrg.Server;

public sealed class ServerSecurityPolicy
{
    private readonly string? _adminApiKey;
    private readonly bool _jwtEnabled;
    private readonly string? _ingressSecret;
    private readonly int _ingressMaxSkewSeconds;
    private readonly string _adminRole;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>>? _rolePrincipals;

    public bool JwtEnabled => _jwtEnabled;
    public bool HasAdminApiKey => _adminApiKey is not null;
    public bool HasIngressSecret => _ingressSecret is not null;
    public bool ReadAuthRequired => !string.IsNullOrWhiteSpace(_adminApiKey) || _jwtEnabled;
    public bool IngressAuthRequired => !string.IsNullOrWhiteSpace(_ingressSecret);

    /// <summary>JWT role claim that authorizes admin mutations. Set with <c>[server] admin_role</c>.</summary>
    public const string DefaultAdminRole = "aorg-admin";

    public ServerSecurityPolicy(ServerBindingEntry? cfg)
    {
        _adminApiKey = string.IsNullOrWhiteSpace(cfg?.AdminApiKey) ? null : cfg.AdminApiKey;
        _jwtEnabled = !string.IsNullOrWhiteSpace(cfg?.OidcAuthority) || !string.IsNullOrWhiteSpace(cfg?.JwtHmacSecret);
        _ingressSecret = string.IsNullOrWhiteSpace(cfg?.IngressHmacSecret) ? null : cfg.IngressHmacSecret;
        _adminRole = string.IsNullOrWhiteSpace(cfg?.AdminRole) ? DefaultAdminRole : cfg.AdminRole.Trim();
        _ingressMaxSkewSeconds = cfg is { IngressMaxSkewSeconds: > 0 } ? cfg.IngressMaxSkewSeconds : 300;
        _rolePrincipals = cfg?.RolePrincipals;
    }

    public static void ConfigureBuilder(WebApplicationBuilder builder, AutoOrgServerOptions options, ServerBindingEntry? cfg)
    {
        ConfigureLogging(builder, options);
        if (options.Plugins is { } plugins) builder.Services.AddSingleton(plugins);

        var urls = new List<string> { $"http://{options.BindHost}:{options.Port}" };
        if (options.AdminPort is { } adminPort && adminPort != options.Port)
            urls.Add($"http://{options.BindHost}:{adminPort}");
        builder.WebHost.UseUrls(urls.ToArray());

        bool hasOidc = !string.IsNullOrWhiteSpace(cfg?.OidcAuthority);
        bool hasHmacJwt = !string.IsNullOrWhiteSpace(cfg?.JwtHmacSecret);
        if (hasOidc || hasHmacJwt)
        {
            builder.Services
                .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(o =>
                {
                    o.MapInboundClaims = false;
                    if (hasOidc)
                    {
                        o.Authority = cfg!.OidcAuthority;
                        o.Audience = cfg.OidcAudience;
                        o.RequireHttpsMetadata = !cfg.OidcAuthority!.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase)
                                                 && !cfg.OidcAuthority.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase);
                    }
                    else
                    {
                        var keyBytes = Encoding.UTF8.GetBytes(cfg!.JwtHmacSecret!);
                        o.TokenValidationParameters = new TokenValidationParameters
                        {
                            ValidateIssuerSigningKey = true,
                            IssuerSigningKey = new SymmetricSecurityKey(keyBytes),
                            ValidateIssuer = !string.IsNullOrWhiteSpace(cfg.JwtIssuer),
                            ValidIssuer = cfg.JwtIssuer,
                            ValidateAudience = !string.IsNullOrWhiteSpace(cfg.JwtAudience),
                            ValidAudience = cfg.JwtAudience,
                            ValidateLifetime = true,
                            ClockSkew = TimeSpan.FromSeconds(30)
                        };
                    }
                });
        }
    }

    internal static void ConfigureLogging(WebApplicationBuilder builder, AutoOrgServerOptions options)
    {
        var explicitAspNet = builder.Configuration["Logging:LogLevel:Microsoft.AspNetCore"];
        var explicitMicrosoft = builder.Configuration["Logging:LogLevel:Microsoft"];
        var explicitDefault = builder.Configuration["Logging:LogLevel:Default"];
        LogLevel? parsedOverride = !string.IsNullOrWhiteSpace(options.LogLevel)
            ? AutoOrgServerOptions.ParseLogLevel(options.LogLevel, "--log-level / AORG_LOG_LEVEL")
            : null;

        if (parsedOverride is { } overrideLevel)
        {
            builder.Logging.SetMinimumLevel(overrideLevel);
            builder.Logging.AddFilter(null, overrideLevel);
            if (overrideLevel > LogLevel.Warning)
                builder.Logging.Services.Configure<LoggerFilterOptions>(o =>
                    o.Rules.Add(new LoggerFilterRule("Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider", null, overrideLevel, null)));
            if (string.IsNullOrWhiteSpace(explicitAspNet) && string.IsNullOrWhiteSpace(explicitMicrosoft))
                builder.Logging.AddFilter("Microsoft.AspNetCore", overrideLevel);
        }
        else if (string.IsNullOrWhiteSpace(explicitAspNet)
            && string.IsNullOrWhiteSpace(explicitMicrosoft)
            && string.IsNullOrWhiteSpace(explicitDefault))
        {
            builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
            // The CLI reports bind failures on stderr. Avoid printing the host's
            // duplicate stack trace on stdout while starting with default logging.
            if (options.ReportingStartupErrors is { } starting)
                builder.Logging.AddFilter<Microsoft.Extensions.Logging.Console.ConsoleLoggerProvider>(
                    "Microsoft.Extensions.Hosting.Internal.Host", level => level >= LogLevel.Information && (level != LogLevel.Error || !starting()));
        }
    }

    public void ConfigureMiddleware(WebApplication app, AutoOrgServerOptions options)
    {
        StoreErrorHttp.UseStructuredErrorHandling(app);

        if (options.AdminPort is { } adminPort && adminPort != options.Port)
        {
            // Enforce strict Kestrel port isolation: admin/internal endpoints are unreachable on the public data-plane port
            app.Use(async (ctx, next) =>
            {
                if (ctx.Connection.LocalPort == options.Port && IsAdminOrInternalPath(ctx.Request.Method, ctx.Request.Path))
                {
                    ctx.Response.StatusCode = 404;
                    await ctx.Response.WriteAsJsonAsync(new { ok = false, error = "Not found on public port." });
                    return;
                }
                await next();
            });
        }

        if (_jwtEnabled)
            app.UseAuthentication();
    }

    public const int MaxIngressBodyBytes = 1_048_576;

    public static async Task<(bool TooLarge, string Body)> TryReadBoundedBodyAsync(
        HttpContext ctx,
        CancellationToken ct,
        int maxBytes = MaxIngressBodyBytes)
    {
        if (ctx.Request.ContentLength is { } len && len > maxBytes)
            return (true, "");

        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int total = 0;
        while (true)
        {
            int read = await ctx.Request.Body.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, maxBytes - total + 1)), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                return (true, "");
            ms.Write(buf, 0, read);
        }
        return (false, Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
    }

    public static bool IsReservedInternalEnvelope(string? sender, string? msgType)
        => ExternalIngressGuard.IsReservedInternalEnvelope(sender, msgType);

    public static bool ValidateExternalIngressEnvelope(OrgSpec spec, string? sender, string? msgType, out string error)
        => ExternalIngressGuard.Validate(spec, sender, msgType, out error);

    /// <summary>
    /// Deny-by-default classification for the public data-plane port when <c>--admin-port</c> is set.
    /// Only the public routes below are reachable there; every other path is admin-only. The path is
    /// normalized first (empty segments from <c>//</c> and a trailing <c>/</c> are dropped, case-insensitive)
    /// so <c>/v1/flights/</c> or <c>//ring</c> cannot slip past the check. Receipt reads
    /// (<c>GET /v1/inbox/rcpt_…</c>, <c>GET /v1/orgs/{orgId}/inbox/rcpt_…</c>) are public only for <c>GET</c>; the admin
    /// inbox endpoints (list, stats, requeue, cancel, delete, under either prefix) never are. Without a method, receipt
    /// paths are not public.
    /// </summary>
    public static bool IsAdminOrInternalPath(PathString path) => !IsPublicDataPlanePath(path);

    public static bool IsAdminOrInternalPath(string? method, PathString path) => !IsPublicDataPlanePath(method, path);

    public static bool IsPublicDataPlanePath(PathString path) => IsPublicDataPlanePath(null, path);

    public static bool IsPublicDataPlanePath(string? method, PathString path)
    {
        var segs = (path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool Is(int i, string value) => segs[i].Equals(value, StringComparison.OrdinalIgnoreCase);

        switch (segs.Length)
        {
            case 1:
                // GET /healthz, POST /mcp (the MCP gateway answers other methods with 405 itself)
                return Is(0, "healthz") || Is(0, "mcp");
            case 2:
                // POST /v1/files
                return HttpMethods.IsPost(method ?? "") && Is(0, "v1") && Is(1, "files");
            case 3:
                // POST /ingress/{target}/{msgType}, POST /v1/role-tasks/callback, GET /v1/inbox/{receiptId}, GET /v1/files/{fileId}
                return Is(0, "ingress") || (Is(0, "v1") && Is(1, "role-tasks") && Is(2, "callback"))
                    || (HttpMethods.IsGet(method ?? "") && Is(0, "v1") && Is(1, "inbox")
                        && segs[2].StartsWith(IngressInbox.ReceiptPrefix, StringComparison.Ordinal))
                    || (HttpMethods.IsGet(method ?? "") && Is(0, "v1") && Is(1, "files"));
            case 4:
                // POST /v1/ingress/{target}/{msgType}, POST /v1/role-tasks/{taskId}/respond, POST /v1/orgs/{orgId}/files
                return Is(0, "v1") && (Is(1, "ingress") || (Is(1, "role-tasks") && Is(3, "respond"))
                    || (HttpMethods.IsPost(method ?? "") && Is(1, "orgs") && Is(3, "files")));
            case 5:
                // POST /v1/orgs/{orgId}/role-tasks/callback, GET /v1/orgs/{orgId}/inbox/{receiptId}, GET /v1/orgs/{orgId}/files/{fileId}
                return Is(0, "v1") && Is(1, "orgs") && ((Is(3, "role-tasks") && Is(4, "callback"))
                    || (HttpMethods.IsGet(method ?? "") && Is(3, "inbox") && segs[4].StartsWith(IngressInbox.ReceiptPrefix, StringComparison.Ordinal))
                    || (HttpMethods.IsGet(method ?? "") && Is(3, "files")));
            case 6:
                // POST /v1/orgs/{orgId}/ingress/{target}/{msgType}, POST /v1/orgs/{orgId}/role-tasks/{taskId}/respond
                return Is(0, "v1") && Is(1, "orgs") && (Is(3, "ingress") || (Is(3, "role-tasks") && Is(5, "respond")));
            default:
                return false;
        }
    }

    /// <summary>
    /// Authorizes an admin mutation: control-plane deploy/upgrade/pause/resume/delete, memory curation,
    /// and visualizer writes. Accepts the admin API key (<c>X-AutoOrg-Api-Key</c> or <c>Authorization: Bearer</c>),
    /// the UI session cookie when <paramref name="allowSessionCookie"/> is true, or a verified JWT that carries the
    /// <c>admin_role</c> role claim. The ingress HMAC never authorizes admin mutations. With no admin key and no JWT
    /// issuer configured, the call is allowed only when every listener is bound to loopback.
    /// </summary>
    public bool AuthorizeAdmin(HttpContext ctx, bool allowSessionCookie)
    {
        if (!ReadAuthRequired)
            return LoopbackListenersOnly;

        if (_adminApiKey is not null)
        {
            if (FixedTimeEquals(ctx.Request.Headers["X-AutoOrg-Api-Key"].FirstOrDefault(), _adminApiKey))
                return true;
            var auth = ctx.Request.Headers.Authorization.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                && FixedTimeEquals(auth["Bearer ".Length..].Trim(), _adminApiKey))
                return true;
            if (allowSessionCookie && ctx.Request.Cookies.TryGetValue(SessionCookieName, out var cookie) && SessionCookieAuthorizes(cookie))
                return true;
        }

        return _jwtEnabled && ctx.User.Identity?.IsAuthenticated == true && JwtRoles(ctx).Contains(_adminRole);
    }

    public bool AuthorizeControlPlaneMutation(HttpContext ctx) => AuthorizeAdmin(ctx, allowSessionCookie: false);

    public bool AuthorizeAdminWrite(HttpContext ctx) => AuthorizeAdmin(ctx, allowSessionCookie: true);

    public const string AdminUnauthorizedError =
        "Unauthorized. Send admin_api_key or a JWT with the admin role, or bind to localhost for local use.";

    /// <summary>
    /// Authorizes a decide or resolve call that is not using an approval HMAC verifier.
    /// When a JWT issuer is configured, an authenticated caller is accepted only after
    /// <paramref name="roleName"/> is supplied and matches the gate. When it is not,
    /// the admin API key is required. With neither a JWT issuer nor an admin key, the call is allowed only when every listener is bound to loopback.
    /// Pass <paramref name="roleName"/> as null to reject an unauthenticated JWT caller before the gate is loaded.
    /// </summary>
    public (bool Allowed, int StatusCode, string? Error, string? Principal) AuthorizeUnsignedRoleTask(HttpContext ctx, string? roleName)
    {
        if (_jwtEnabled)
        {
            if (ctx.User.Identity?.IsAuthenticated != true)
                return (false, 401, "Bearer JWT authentication is required to respond to role tasks.", null);
            if (roleName is null)
                return (true, 200, null, null);
            if (string.IsNullOrWhiteSpace(roleName))
                return (false, 403, "JWT principal is not authorized for this role task.", null);
            if (!TryAuthorizeJwtRoleTask(ctx, roleName, out var jwtPrincipal, out var jwtErr))
                return (false, 403, jwtErr, null);
            return (true, 200, null, jwtPrincipal);
        }

        if (HasAdminApiKey && AuthorizeRead(ctx))
            return (true, 200, null, null);

        if (HasAdminApiKey)
            return (false, 401, "Unauthorized. Send the admin API key, a signed response, or a verified JWT.", null);

        if (LoopbackListenersOnly)
            return (true, 200, null, null);

        return (false, 401, MissingRoleTaskCredentialError, null);
    }

    public const string MissingRoleTaskCredentialError =
        "Unauthorized. Set admin_api_key, role_task_hmac_secret, or an OIDC/JWT issuer, or bind to localhost for local use.";

    /// <summary>
    /// True when every HTTP listener uses a loopback bind (<c>127.0.0.1</c>, <c>::1</c>, or <c>localhost</c>).
    /// Both ports share <see cref="AutoOrgServerOptions.BindHost"/>.
    /// </summary>
    public bool LoopbackListenersOnly { get; private set; }

    public void UseListenerBind(string? bindHost) => LoopbackListenersOnly = IsLoopbackHost(bindHost);

    /// <summary>
    /// Refuses to start rendezvous clustering without a cluster secret unless every listener is bound to loopback.
    /// The peer delivery endpoint accepts forwarded envelopes with any sender, so it must not be reachable unauthenticated.
    /// </summary>
    public static void RequireClusterSecret(bool rendezvousEnabled, string? clusterSecret, string? bindHost, string deliverPath)
    {
        if (!rendezvousEnabled || !string.IsNullOrWhiteSpace(clusterSecret))
            return;
        if (IsLoopbackHost(bindHost))
        {
            Console.Error.WriteLine($"[aorg-server] WARNING: --cluster rendezvous without --cluster-secret / AORG_CLUSTER_SECRET; {deliverPath} is unauthenticated (allowed because the server is bound to loopback).");
            return;
        }
        throw new InvalidOperationException(
            $"--cluster rendezvous requires --cluster-secret (or AORG_CLUSTER_SECRET) when bound to '{bindHost}'. Without it, {deliverPath} would accept unauthenticated envelopes from any network peer.");
    }

    public static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;
        var value = host.Trim();
        if (value.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (value.Length >= 2 && value[0] == '[' && value[^1] == ']')
            value = value[1..^1];
        return IPAddress.TryParse(value, out var address) && IPAddress.IsLoopback(address);
    }

    /// <summary>
    /// Refuses an unsigned decide before the gate is loaded. An anonymous JWT caller is refused
    /// here. An authenticated JWT caller is allowed through so the role check can run against the loaded gate.
    /// </summary>
    public IResult? UnsignedRoleTaskFailure(HttpContext ctx)
    {
        var auth = AuthorizeUnsignedRoleTask(ctx, null);
        if (auth.Allowed)
            return null;
        return Results.Json(new { resolved = false, error = auth.Error }, statusCode: auth.StatusCode);
    }

    public bool AuthorizeRead(HttpContext ctx)
    {
        if (!ReadAuthRequired) return true;
        if (_jwtEnabled && ctx.User.Identity?.IsAuthenticated == true) return true;

        if (_adminApiKey is not null)
        {
            var apiKeyHeader = ctx.Request.Headers["X-AutoOrg-Api-Key"].FirstOrDefault();
            if (FixedTimeEquals(apiKeyHeader, _adminApiKey)) return true;

            var auth = ctx.Request.Headers.Authorization.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var token = auth["Bearer ".Length..].Trim();
                if (FixedTimeEquals(token, _adminApiKey)) return true;
            }

            if (ctx.Request.Cookies.TryGetValue(SessionCookieName, out var cookie) && SessionCookieAuthorizes(cookie))
                return true;
        }
        return false;
    }

    public const string SessionCookieName = "aorg_admin_session";

    public string? CreateSessionCookie(string? presented)
    {
        if (_adminApiKey is null || !FixedTimeEquals(presented, _adminApiKey))
            return null;
        var exp = DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds();
        return $"{exp}.{SessionMac(exp)}";
    }

    public bool SessionCookieAuthorizes(string? raw)
    {
        if (_adminApiKey is null || string.IsNullOrWhiteSpace(raw))
            return false;
        var dot = raw.LastIndexOf('.');
        if (dot <= 0)
            return false;
        if (!long.TryParse(raw[..dot], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var exp))
            return false;
        if (exp < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            return false;
        return FixedTimeEquals(raw[(dot + 1)..], SessionMac(exp));
    }

    public void MapUiLogin(WebApplication app)
    {
        if (_adminApiKey is null)
            return;
        static string Destination(HttpContext ctx) => ctx.Request.Query["mission"] == "1" ? "/mission" : "/ui";
        app.MapGet("/ui/login", (HttpContext ctx) =>
            AuthorizeRead(ctx)
                ? Results.Redirect(Destination(ctx))
                : Results.Content(LoginPage(null), "text/html; charset=utf-8"));
        app.MapPost("/ui/login", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync().ConfigureAwait(false);
            var cookie = CreateSessionCookie(form["key"].ToString());
            if (cookie is null)
                return Results.Content(LoginPage("That key was not accepted."), "text/html; charset=utf-8");
            ctx.Response.Cookies.Append(SessionCookieName, cookie, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Path = "/",
                MaxAge = TimeSpan.FromHours(12),
                IsEssential = true
            });
            return Results.Redirect(Destination(ctx));
        });
    }

    private static string LoginPage(string? error) => $$"""
        <!DOCTYPE html>
        <html lang="en">
        <head><meta charset="utf-8"><title>auto-org</title></head>
        <body>
        <h1>auto-org</h1>
        <p>The visualizer needs the admin API key. On AWS it is the Secrets Manager secret <code>&lt;stack&gt;/admin-api-key</code>.</p>
        {{(error is null ? "" : "<p>" + System.Net.WebUtility.HtmlEncode(error) + "</p>")}}
        <form method="post">
          <label>Admin API key <input type="password" name="key" autocomplete="current-password" required></label>
          <button type="submit">Open UI</button>
        </form>
        </body>
        </html>
        """;

    private string SessionMac(long exp)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_adminApiKey!));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"aorg-ui|{exp}")));
    }

    /// <summary>
    /// Verifies <c>X-AutoOrg-Signature</c> on an ingress request when <c>ingress_hmac_secret</c> is set.
    /// The signature must cover the canonical string from <see cref="SignedApprovalVerifier.ComputeIngressSignature"/>
    /// with a fresh <c>X-AutoOrg-Timestamp</c>; a body-only signature or a missing timestamp is refused.
    /// The signed sender, correlation id, and idempotency key are resolved from the request the same way the
    /// ingress handlers resolve them (see <see cref="ResolveSignedIngressFields"/>).
    /// </summary>
    public bool VerifyIngress(HttpContext ctx, string rawBody, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(_ingressSecret)) return true;

        var sigHeader = ctx.Request.Headers["X-AutoOrg-Signature"].FirstOrDefault();
        var tsHeader = ctx.Request.Headers["X-AutoOrg-Timestamp"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(tsHeader))
        {
            error = "Missing required X-AutoOrg-Timestamp header.";
            return false;
        }

        var (sender, correlationId, idempotencyKey) = ResolveSignedIngressFields(ctx, rawBody);
        var ok = SignedRoleTaskVerifier.VerifyIngressSignature(
            _ingressSecret,
            ctx.Request.Method,
            ctx.Request.Path.Value ?? "/",
            sender,
            correlationId,
            idempotencyKey,
            tsHeader,
            Encoding.UTF8.GetBytes(rawBody),
            sigHeader,
            _ingressMaxSkewSeconds);
        if (!ok)
            error = "Invalid or expired timestamped X-AutoOrg-Signature.";
        return ok;
    }

    /// <summary>
    /// Envelope id for a keyless ingress request. With <c>ingress_hmac_secret</c> set (the request is then only
    /// accepted once verified), the id is derived from the signed fields so an in-window replay dedups (see
    /// <see cref="SignedApprovalVerifier.DeriveIngressEnvelopeId"/>); without it a random id is minted as before.
    /// </summary>
    public string KeylessIngressEnvelopeId(HttpContext ctx, string rawBody, string scope)
    {
        if (string.IsNullOrWhiteSpace(_ingressSecret))
            return $"env_{Guid.NewGuid():N}"[..16];
        var (sender, correlationId, _) = ResolveSignedIngressFields(ctx, rawBody);
        return SignedRoleTaskVerifier.DeriveIngressEnvelopeId(
            scope,
            ctx.Request.Method,
            ctx.Request.Path.Value ?? "/",
            sender,
            correlationId,
            ctx.Request.Headers["X-AutoOrg-Timestamp"].FirstOrDefault() ?? "",
            Encoding.UTF8.GetBytes(rawBody));
    }

    /// <summary>
    /// Resolves the signed ingress fields: body <c>sender</c>, else <c>X-Sender</c>, else <c>External</c>;
    /// body <c>correlationId</c>, else <c>X-Correlation-Id</c>, else empty; body <c>envelopeId</c>, else
    /// <c>X-Idempotency-Key</c>, else <c>Idempotency-Key</c>, else empty.
    /// </summary>
    public static (string Sender, string CorrelationId, string IdempotencyKey) ResolveSignedIngressFields(HttpContext ctx, string rawBody)
    {
        string? bodySender = null, bodyCorr = null, bodyEnv = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(rawBody))
            {
                using var doc = JsonDocument.Parse(rawBody, new JsonDocumentOptions { AllowDuplicateProperties = true });
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    bodySender = BodyString(doc.RootElement, "sender");
                    bodyCorr = BodyString(doc.RootElement, "correlationId");
                    bodyEnv = BodyString(doc.RootElement, "envelopeId");
                }
            }
        }
        catch (JsonException) { } // Malformed bodies still use header fallbacks for signature verification.
        var headers = ctx.Request.Headers;
        return (
            bodySender ?? headers["X-Sender"].FirstOrDefault() ?? "External",
            bodyCorr ?? headers["X-Correlation-Id"].FirstOrDefault() ?? "",
            bodyEnv ?? headers["X-Idempotency-Key"].FirstOrDefault() ?? headers["Idempotency-Key"].FirstOrDefault() ?? "");

        static string? BodyString(JsonElement o, string name)
            => o.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public bool TryAuthorizeJwtRoleTask(HttpContext ctx, string roleName, out string principalId, out string error)
    {
        principalId = "";
        error = "";
        if (!_jwtEnabled || ctx.User.Identity?.IsAuthenticated != true)
            return false;

        principalId = ctx.User.FindFirst("preferred_username")?.Value
            ?? ctx.User.FindFirst("upn")?.Value
            ?? ctx.User.FindFirst("email")?.Value
            ?? ctx.User.FindFirst(ClaimTypes.Email)?.Value
            ?? ctx.User.FindFirst(ClaimTypes.Name)?.Value
            ?? ctx.User.FindFirst("sub")?.Value
            ?? "jwt-principal";

        if (JwtRoles(ctx).Contains(roleName))
            return true;

        if (_rolePrincipals is not null && _rolePrincipals.TryGetValue(roleName, out var allowed))
        {
            foreach (var pattern in allowed)
            {
                if (MatchesPrincipalPattern(pattern, principalId))
                    return true;
            }
            error = $"JWT principal '{principalId}' is not authorized for role '{roleName}'.";
            return false;
        }

        // If no role mapping is configured at all, require explicit role claim match on JWT
        error = $"JWT principal '{principalId}' lacks role claim '{roleName}'.";
        return false;
    }

    private static HashSet<string> JwtRoles(HttpContext ctx)
        => ctx.User.FindAll("roles")
            .Concat(ctx.User.FindAll(ClaimTypes.Role))
            .Concat(ctx.User.FindAll("role"))
            .Select(c => c.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The verified JWT subject when JWT auth is configured and the caller carries <paramref name="role"/>; otherwise null.</summary>
    public string? JwtPrincipalWithRole(HttpContext ctx, string role)
    {
        if (!_jwtEnabled || ctx.User.Identity?.IsAuthenticated != true || !JwtRoles(ctx).Contains(role))
            return null;
        var subject = ctx.User.FindFirst("sub")?.Value;
        return string.IsNullOrWhiteSpace(subject) ? null : subject;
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
            return string.Equals(principalId[(at + 1)..], pattern[2..], StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    public static bool FixedTimeEquals(string? a, string b)
    {
        if (string.IsNullOrEmpty(a)) return false;
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }
}
