using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace AutoOrg.Server;

public sealed class ServerSecurityPolicy
{
    private readonly string? _adminApiKey;
    private readonly bool _jwtEnabled;
    private readonly string? _ingressSecret;
    private readonly bool _ingressRequireTimestamp;
    private readonly int _ingressMaxSkewSeconds;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>>? _rolePrincipals;

    public bool JwtEnabled => _jwtEnabled;
    public bool HasAdminApiKey => _adminApiKey is not null;
    public bool ReadAuthRequired => !string.IsNullOrWhiteSpace(_adminApiKey) || _jwtEnabled;
    public bool IngressAuthRequired => !string.IsNullOrWhiteSpace(_ingressSecret);

    public ServerSecurityPolicy(ServerBindingEntry? cfg)
    {
        _adminApiKey = string.IsNullOrWhiteSpace(cfg?.AdminApiKey) ? null : cfg.AdminApiKey;
        _jwtEnabled = !string.IsNullOrWhiteSpace(cfg?.OidcAuthority) || !string.IsNullOrWhiteSpace(cfg?.JwtHmacSecret);
        _ingressSecret = string.IsNullOrWhiteSpace(cfg?.IngressHmacSecret) ? null : cfg.IngressHmacSecret;
        _ingressRequireTimestamp = cfg?.IngressRequireTimestamp ?? false;
        _ingressMaxSkewSeconds = cfg is { IngressMaxSkewSeconds: > 0 } ? cfg.IngressMaxSkewSeconds : 300;
        _rolePrincipals = cfg?.ApprovalRolePrincipals;
    }

    public static void ConfigureBuilder(WebApplicationBuilder builder, AutoOrgServerOptions options, ServerBindingEntry? cfg)
    {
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

    public void ConfigureMiddleware(WebApplication app, AutoOrgServerOptions options)
    {
        if (options.AdminPort is { } adminPort && adminPort != options.Port)
        {
            // Enforce strict Kestrel port isolation: admin/internal endpoints are unreachable on the public data-plane port
            app.Use(async (ctx, next) =>
            {
                if (ctx.Connection.LocalPort == options.Port && IsAdminOrInternalPath(ctx.Request.Path))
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
        => string.Equals(sender, OrgStepKernel.TimerSender, StringComparison.Ordinal)
            || string.Equals(sender, OrgStepKernel.ReminderSender, StringComparison.Ordinal)
            || (msgType is not null && (msgType.StartsWith("__timer__:", StringComparison.Ordinal)
                || msgType.StartsWith("__reminder__:", StringComparison.Ordinal)));

    public static bool ValidateExternalIngressEnvelope(OrgSpec spec, string? sender, string? msgType, out string error)
    {
        if (IsReservedInternalEnvelope(sender, msgType))
        {
            error = "Reserved internal timer/reminder envelopes cannot be submitted via external ingress.";
            return false;
        }
        if (string.Equals(msgType, "ApprovalGranted", StringComparison.Ordinal))
        {
            error = "ApprovalGranted cannot be submitted via external ingress; use the signed approvals endpoint.";
            return false;
        }
        if (!string.IsNullOrEmpty(sender) && (
            spec.Roles.Any(r => string.Equals(r.Name, sender, StringComparison.Ordinal))
            || spec.Actors.Any(a => string.Equals(a.Name, sender, StringComparison.Ordinal))
            || spec.Agents.Any(ag => string.Equals(ag.Name, sender, StringComparison.Ordinal))))
        {
            error = $"Internal principal '{sender}' cannot be spoofed via external ingress.";
            return false;
        }
        error = "";
        return true;
    }

    public static bool IsAdminOrInternalPath(PathString path)
    {
        var p = path.Value ?? "";
        if (p.StartsWith("/internal/", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.Equals("/ring", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.Equals("/v1/state", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/v1/state/", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.StartsWith("/v1/memories/", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.Equals("/v1/flights", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.Equals("/v1/approvals/pending", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.Equals("/ui", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/ui/", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.Equals("/docs", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/docs/", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.Equals("/openapi.json", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/openapi/", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) return true;

        // Multi-org API mode: keep ONLY exact public data-plane routes on public port:
        //   /v1/orgs/{orgId}/ingress/{target}/{msgType}
        //   /v1/orgs/{orgId}/approvals/{requestId}/decide
        //   /v1/orgs/{orgId}/approvals/callback
        // Everything else under /v1/orgs (deploy/diff/upgrade/pause/resume/delete/state/memories/flights/pending) is admin-only!
        if (p.Equals("/v1/orgs", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.StartsWith("/v1/orgs/", StringComparison.OrdinalIgnoreCase))
        {
            var segs = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length == 6 && segs[3].Equals("ingress", StringComparison.OrdinalIgnoreCase))
                return false;
            if (segs.Length == 6 && segs[3].Equals("approvals", StringComparison.OrdinalIgnoreCase) && segs[5].Equals("decide", StringComparison.OrdinalIgnoreCase))
                return false;
            if (segs.Length == 5 && segs[3].Equals("approvals", StringComparison.OrdinalIgnoreCase) && segs[4].Equals("callback", StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }
        return false;
    }

    public bool AuthorizeControlPlaneMutation(HttpContext ctx, string? rawBody = null)
    {
        if (ReadAuthRequired)
            return AuthorizeRead(ctx);
        if (!string.IsNullOrWhiteSpace(_ingressSecret))
            return VerifyRawWrite(ctx, rawBody ?? "");
        return true;
    }

    /// <summary>
    /// Authorizes a decide or resolve call that is not using an approval HMAC verifier.
    /// When a JWT issuer is configured, an authenticated caller is accepted only after
    /// <paramref name="roleName"/> is supplied and matches the gate. When it is not,
    /// the admin API key is required. With neither a JWT issuer nor an admin key, the call is allowed only when every listener is bound to loopback.
    /// Pass <paramref name="roleName"/> as null to reject an unauthenticated JWT caller before the gate is loaded.
    /// </summary>
    public (bool Allowed, int StatusCode, string? Error, string? Principal) AuthorizeUnsignedApproval(HttpContext ctx, string? roleName)
    {
        if (_jwtEnabled)
        {
            if (ctx.User.Identity?.IsAuthenticated != true)
                return (false, 401, "Bearer JWT authentication is required to decide approvals.", null);
            if (roleName is null)
                return (true, 200, null, null);
            if (string.IsNullOrWhiteSpace(roleName))
                return (false, 403, "JWT principal is not authorized for this approval.", null);
            if (!TryAuthorizeJwtApproval(ctx, roleName, out var jwtPrincipal, out var jwtErr))
                return (false, 403, jwtErr, null);
            return (true, 200, null, jwtPrincipal);
        }

        if (HasAdminApiKey && AuthorizeRead(ctx))
            return (true, 200, null, null);

        if (HasAdminApiKey)
            return (false, 401, "Unauthorized. Send the admin API key, a signed decision, or a verified JWT.", null);

        // No approval credential is configured. Allow the call only when every listener
        // is a loopback bind. The decision uses the configured bind address, not the caller IP.
        if (LoopbackListenersOnly)
            return (true, 200, null, null);

        return (false, 401, MissingApprovalCredentialError, null);
    }

    public const string MissingApprovalCredentialError =
        "Unauthorized. Set admin_api_key, approval_hmac_secret, or an OIDC/JWT issuer, or bind to localhost for local use.";

    /// <summary>
    /// True when every HTTP listener uses a loopback bind (<c>127.0.0.1</c>, <c>::1</c>, or <c>localhost</c>).
    /// Both ports share <see cref="AutoOrgServerOptions.BindHost"/>.
    /// </summary>
    public bool LoopbackListenersOnly { get; private set; }

    public void UseListenerBind(string? bindHost) => LoopbackListenersOnly = IsLoopbackHost(bindHost);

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
    public IResult? UnsignedApprovalFailure(HttpContext ctx)
    {
        var auth = AuthorizeUnsignedApproval(ctx, null);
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
        app.MapGet("/ui/login", (HttpContext ctx) =>
            AuthorizeRead(ctx)
                ? Results.Redirect("/ui")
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
            return Results.Redirect("/ui");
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
        <form method="post" action="/ui/login">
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

    public bool VerifyRawWrite(HttpContext ctx, string rawBody)
    {
        if (string.IsNullOrWhiteSpace(_ingressSecret)) return true;
        if (_jwtEnabled && ctx.User.Identity?.IsAuthenticated == true) return true;
        var sig = ctx.Request.Headers["X-AutoOrg-Signature"].FirstOrDefault();
        return SignedApprovalVerifier.VerifyWebhookSignature(_ingressSecret, Encoding.UTF8.GetBytes(rawBody), sig);
    }

    public bool VerifyIngress(
        HttpContext ctx,
        string rawBody,
        string sender,
        string? envelopeId,
        out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(_ingressSecret)) return true;

        var sigHeader = ctx.Request.Headers["X-AutoOrg-Signature"].FirstOrDefault();
        var tsHeader = ctx.Request.Headers["X-AutoOrg-Timestamp"].FirstOrDefault();
        var rawBytes = Encoding.UTF8.GetBytes(rawBody);

        if (_ingressRequireTimestamp || !string.IsNullOrWhiteSpace(tsHeader))
        {
            if (string.IsNullOrWhiteSpace(tsHeader))
            {
                error = "Missing required X-AutoOrg-Timestamp header.";
                return false;
            }
            var idemHeader = ctx.Request.Headers["X-Idempotency-Key"].FirstOrDefault()
                ?? ctx.Request.Headers["Idempotency-Key"].FirstOrDefault()
                ?? envelopeId;
            var ok = SignedApprovalVerifier.VerifyIngressSignature(
                _ingressSecret,
                ctx.Request.Method,
                ctx.Request.Path.Value ?? "/",
                sender,
                idemHeader,
                tsHeader,
                rawBytes,
                sigHeader,
                _ingressMaxSkewSeconds);
            if (!ok)
                error = "Invalid or expired timestamped X-AutoOrg-Signature.";
            return ok;
        }

        if (!SignedApprovalVerifier.VerifyWebhookSignature(_ingressSecret, rawBytes, sigHeader))
        {
            error = "Invalid or missing X-AutoOrg-Signature.";
            return false;
        }
        return true;
    }

    public bool TryAuthorizeJwtApproval(HttpContext ctx, string roleName, out string principalId, out string error)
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

        var jwtRoles = ctx.User.FindAll("roles")
            .Concat(ctx.User.FindAll(ClaimTypes.Role))
            .Concat(ctx.User.FindAll("role"))
            .Select(c => c.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (jwtRoles.Contains(roleName))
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
