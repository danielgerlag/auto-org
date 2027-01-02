using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.IdentityModel.JsonWebTokens;

namespace AutoOrg.Server;

/// <summary>Who a request is from. An agent works for a person; without a client it is the person, at a browser they signed in with.</summary>
internal sealed record Caller(HostOwner Owner, string Name, string Identity = "", string? Client = null, DateTimeOffset? SignedInAt = null)
{
    public bool IsAgent => Client is not null;
    /// <summary>They typed their password (or did whatever their provider asks for) moments ago.</summary>
    public bool JustSignedIn => SignedInAt is { } at && DateTimeOffset.UtcNow - at < TimeSpan.FromMinutes(5);
}

/// <summary>
/// The door of a server for several people. An AI app's token opens `/mcp` and nothing else; a browser session opens the
/// owner's pages and what the map reads. Both only ever lead to one person's own organizations.
/// </summary>
internal sealed class HostedAccess(HostedServer server)
{
    private const string LoginPath = "/owner/login", CallbackPath = "/owner/callback", MetadataPath = "/.well-known/oauth-protected-resource";
    private const string SessionCookie = "__Host-aorg-session", SignInCookie = "__Host-aorg-sign-in";
    private const int MaxBodyBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12), SignInLifetime = TimeSpan.FromMinutes(10);

    private sealed record Session(string Owner, string Issuer, string Subject, string Name, DateTimeOffset SignedInAt, DateTimeOffset ExpiresAt, bool Fresh);
    private sealed record SignIn(string Nonce, string Verifier, string Next, string Browser, bool Fresh, DateTimeOffset StartedAt);

    private readonly HostedOptions _options = server.Options;
    private readonly HostedTokens _tokens = new(server.Options);
    private readonly IHostStore _everyone = server.Database.For(IHostedAccountStore.Everyone);
    private readonly ConcurrentDictionary<string, Caller> _calls = new(StringComparer.Ordinal);
    private readonly SocketsHttpHandler _loopback = new() { UseProxy = false, UseCookies = false, AllowAutoRedirect = false };

    // ---------------------------------------------------------------- the server calling itself for somebody

    /// <summary>Where this process answers. Its own calls don't leave the machine.</summary>
    public Uri SelfAddress { get; } = new($"http://{(IPAddress.TryParse(server.Options.BindHost, out var ip) && !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any)
        ? ip.ToString() : "127.0.0.1")}:{server.Options.Port}");

    /// <summary>A client whose calls count as made by <paramref name="caller"/>. The user's own token is never passed on, not even here.</summary>
    public HttpClient ClientFor(Caller caller) => new(new CallHandler(this, caller)) { BaseAddress = SelfAddress };

    private sealed class CallHandler(HostedAccess access, Caller caller) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var ticket = RandomNumberGenerator.GetHexString(64, lowercase: true);
            access._calls[ticket] = caller;
            request.Headers.Authorization = new("Bearer", ticket);
            using var invoker = new HttpMessageInvoker(access._loopback, disposeHandler: false);
            try { return await invoker.SendAsync(request, cancellationToken).ConfigureAwait(false); }
            finally { access._calls.TryRemove(ticket, out _); }
        }
    }

    // ---------------------------------------------------------------- admission

    private static bool Is(string[] segs, params string?[] pattern)
        => segs.Length == pattern.Length && segs.Zip(pattern).All(p => p.Second is null || p.First == p.Second);

    /// <summary>Needs nobody: health, how to sign in, and the owner pages' code.</summary>
    private static bool IsPublic(string method, string[] segs) => (HttpMethods.IsGet(method) || HttpMethods.IsHead(method))
        && (Is(segs, "healthz") || Is(segs, ".well-known", "oauth-protected-resource") || Is(segs, ".well-known", "oauth-protected-resource", "mcp")
            || Is(segs, "owner", "login") || Is(segs, "owner", "callback") || Is(segs, "owner", "app.js") || Is(segs, "owner", "connections.js") || Is(segs, "owner", "delayed.js") || Is(segs, "owner", "app.css"));

    /// <summary>Reads that the map, the tools and the owner's pages need. Everything not listed here is refused.</summary>
    private static bool IsRead(string[] segs) => segs switch
    {
        ["mission"] or ["mission", _] or ["api", "stream"] => true,
        ["v1", "orgs"] or ["v1", "orgs", _] => true,
        ["v1", "orgs", _, "state" or "flights" or "correlations" or "telemetry"] => true,
        ["v1", "orgs", _, "state", _, _] or ["v1", "orgs", _, "memories", _] or ["v1", "orgs", _, "role-tasks", "pending"] => true,
        ["api", "orgs", _, "topology"] => true,
        ["desktop", "orgs", _] or ["desktop", "orgs", _, "work", _] or ["desktop", "orgs", _, "outputs"] or ["desktop", "outputs"] or ["desktop", "connections"] => true,
        ["owner", "api", "items"] or ["owner", "api", "proposals", _] or ["desktop", "moves", _] => true,
        _ => false
    };

    /// <summary>What an AI app's tools do. Which of it needs the owner is decided afterwards, as on a desktop.</summary>
    private static bool IsAgentAction(string method, string[] segs) => HttpMethods.IsPost(method)
        ? segs is ["v1", "orgs", _, "deploy" or "upgrade" or "diff" or "pause" or "resume" or "mode"] or ["v1", "orgs", _, "role-tasks", _, "respond"]
            or ["desktop", "orgs", _, "work"] or ["desktop", "tools", "inspect"] or ["owner", "api", "ticket"]
            or ["desktop", "moves", "check"] or ["desktop", "moves", _, "activate" or "withdraw"]
        : HttpMethods.IsPut(method) ? segs is ["desktop", "moves", _]
        : HttpMethods.IsDelete(method) && segs is ["v1", "orgs", _];

    /// <summary>What only a person at a browser does.</summary>
    private static bool IsOwnerAction(string method, string[] segs) => HttpMethods.IsPost(method)
            ? segs is ["owner", "logout"] or ["owner", "api", "challenge" or "complete" or "decline"] or ["owner", "api", "setup", _] or ["desktop", "model"] or ["desktop", "tools", _, "sign-in"]
                or ["desktop", "orgs", _, "events", _, "pause" or "resume" or "check"]
        : HttpMethods.IsPut(method) ? segs is ["desktop", "secrets", _] or ["desktop", "orgs", _, "spend"]
        : HttpMethods.IsDelete(method) ? segs is ["desktop", "model"] or ["desktop", "secrets" or "tools", _]
        : IsRead(method) && segs is ["owner", "approvals" or "connections" or "delayed" or "setup" or "history"] or ["owner", "proposals", _] or ["owner", "tasks", _, _] or ["owner", "api", "history" or "delayed"]
            or ["owner", "model" or "tools", "callback"];

    private static bool IsRead(string method) => HttpMethods.IsGet(method) || HttpMethods.IsHead(method);

    /// <summary>Which of a route's callers may use it, for the list that `--routes` prints.</summary>
    public static string Describe(string method, string pattern)
    {
        var segs = pattern.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // The bare address only leads to the approvals page.
        if (segs is [] || IsPublic(method, segs)) return "public";
        if (segs is ["mcp"]) return HttpMethods.IsPost(method) ? "token" : "refused";
        var agent = IsRead(method) && IsRead(segs) || IsAgentAction(method, segs);
        var owner = IsRead(method) && IsRead(segs) || IsOwnerAction(method, segs);
        return agent && owner ? "tools, session" : agent ? "tools" : owner ? "session" : "refused";
    }

    /// <summary>
    /// Finds out who is asking, or answers the request itself. A null caller with nothing answered means the request needs nobody.
    /// </summary>
    public async Task<(bool Admitted, Caller? Caller)> AdmitAsync(HttpContext ctx, string[] segs)
    {
        var method = ctx.Request.Method;
        var bearer = ctx.Request.Headers.Authorization.ToString() is { } header && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
        if (bearer is not null && _calls.TryRemove(bearer, out var self))
        {
            if (IsRead(method) && IsRead(segs) || IsAgentAction(method, segs)) return (true, self);
            await Refuse(ctx, 403, "not_available", "This action is not available on this server.");
            return (false, null);
        }
        // Health checks come from inside the network, by address.
        if (!Is(segs, "healthz") && !await RightHostAsync(ctx)) return (false, null);
        if (IsPublic(method, segs)) return (true, null);

        // Clients look in several places. "Not found" sends them on; "sign in" would make them stop.
        if (segs is [".well-known", ..])
        {
            await Refuse(ctx, 404, "not_found", "There is nothing here.");
            return (false, null);
        }
        if (segs is ["mcp"]) return await AdmitAgentAsync(ctx, bearer) is { } agent ? (true, agent) : (false, null);
        // Said before looking at anything, so it can't be used to find out what exists.
        if (bearer is not null || ctx.Request.Headers.ContainsKey("Authorization"))
        {
            await Refuse(ctx, 403, "agent_not_allowed", $"A token only works at {_options.McpUrl}. This needs a person who signs in with a browser.");
            return (false, null);
        }
        if (ReadSession(ctx) is not { } person)
        {
            var next = LoginPath + "?next=" + Uri.EscapeDataString(ctx.Request.Path + ctx.Request.QueryString);
            if (IsRead(method) && ctx.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase)) ctx.Response.Redirect(next);
            else await Results.Json(new { ok = false, code = "sign_in", error = "Sign in first.", signIn = LoginPath }, statusCode: 401).ExecuteAsync(ctx);
            return (false, null);
        }
        // The cookie comes along whichever site sends the request. Only this server's own pages may change something with it.
        if (!IsRead(method) && ctx.Request.Headers.Origin.ToString() != _options.Origin)
        {
            await Refuse(ctx, 403, "wrong_origin", "This request came from another site.");
            return (false, null);
        }
        if (IsRead(method) && IsRead(segs) || IsOwnerAction(method, segs)) return (true, person);
        await Refuse(ctx, 403, "not_available", "This action is not available on this server.");
        return (false, null);
    }

    private async Task<bool> RightHostAsync(HttpContext ctx)
    {
        var expected = new Uri(_options.Origin);
        if (ctx.Request.Host.Host.Equals(expected.Host, StringComparison.OrdinalIgnoreCase) && (ctx.Request.Host.Port ?? expected.Port) == expected.Port) return true;
        await Refuse(ctx, 421, "wrong_host", "Unexpected host name.");
        return false;
    }

    private static Task Refuse(HttpContext ctx, int status, string code, string error) => Results.Json(new { ok = false, code, error }, statusCode: status).ExecuteAsync(ctx);

    // ---------------------------------------------------------------- AI apps

    private async Task<Caller?> AdmitAgentAsync(HttpContext ctx, string? token)
    {
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = MaxBodyBytes;
        // Nothing behind this gets to see it.
        ctx.Request.Headers.Remove("Authorization");
        try
        {
            if (string.IsNullOrEmpty(token)) throw new TokenRefusedException("Sign in to use this server.");
            var identity = await _tokens.CheckAccessTokenAsync(token, ctx.RequestAborted);
            var person = server.Recognize(identity.Issuer, identity.Subject, null);
            return new Caller(server.Owner(person.Key), person.Name, $"{person.Issuer} {person.Subject}", identity.Client);
        }
        catch (TokenRefusedException ex) when (ex.Unavailable)
        {
            ctx.Response.Headers.RetryAfter = "5";
            await Refuse(ctx, 503, "unavailable", ex.Message);
        }
        catch (TokenRefusedException ex)
        {
            var error = string.IsNullOrEmpty(token) ? "" : $", error=\"invalid_token\", error_description=\"{ex.Message}\"";
            ctx.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{_options.Origin}{MetadataPath}/mcp\"{(_options.Scope is { } scope ? $", scope=\"{scope}\"" : "")}{error}";
            await Refuse(ctx, 401, "invalid_token", ex.Message);
        }
        return null;
    }

    // ---------------------------------------------------------------- one person's part of the server

    /// <summary>
    /// Runs the rest of a request inside the caller's part of the server: ids get the caller's key on the way in and lose it on
    /// the way out. An id of somebody else therefore names something of the caller's own that doesn't exist.
    /// </summary>
    public async Task RunInsideAsync(HttpContext ctx, Caller caller, bool isInsideAlready, Func<Task> next)
    {
        var owner = caller.Owner;
        if (!isInsideAlready)
        {
            if (!await IsCleanAsync(ctx, owner)) return;
            ctx.Request.Path = Inside(owner, ctx.Request.Path.Value ?? "");
            if (ctx.Request.Path == "/api/stream" && ctx.Request.Query["org"].ToString() is { Length: > 0 } org)
                ctx.Request.QueryString = new QueryString(ctx.Request.QueryString.Value!.Replace($"org={Uri.EscapeDataString(org)}", $"org={Uri.EscapeDataString(owner.Inside(org))}", StringComparison.Ordinal));
        }
        ctx.Response.OnStarting(() =>
        {
            ctx.Response.ContentLength = null;
            foreach (var (name, value) in ctx.Response.Headers.ToList())
                if (value.ToString().Contains(owner.Prefix, StringComparison.Ordinal)) ctx.Response.Headers[name] = value.ToString().Replace(owner.Prefix, "", StringComparison.Ordinal);
            ctx.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
        Task Unprefixed() => FilteredStream.ApplyAsync(ctx, inner => new RemovingStream(Encoding.UTF8.GetBytes(owner.Prefix), inner), next);
        // A person deciding has to see what is there. Results for an AI app hide only this person's own secrets.
        if (caller.IsAgent) await FilteredStream.ApplyAsync(ctx, owner.Connections.Redactor.WrapResponse, Unprefixed);
        else await Unprefixed();
    }

    /// <summary>The path in its plain form, with the organization's id as it is inside the server.</summary>
    public static string Inside(HostOwner owner, string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // "/v1/orgs/{id}/…", "/api/orgs/{id}/…" and "/desktop/orgs/{id}/…"
        if (parts.Length > 2 && parts[1].Equals("orgs", StringComparison.OrdinalIgnoreCase)) parts[2] = owner.Inside(parts[2]);
        return "/" + string.Join('/', parts);
    }

    /// <summary>
    /// The caller's key is taken out of every answer. If a request could contain it, whoever wrote the request could decide
    /// which text goes missing from a page that somebody approves.
    /// </summary>
    private static async Task<bool> IsCleanAsync(HttpContext ctx, HostOwner owner)
    {
        var text = ctx.Request.Path.Value + Uri.UnescapeDataString(ctx.Request.QueryString.Value ?? "");
        if (!IsRead(ctx.Request.Method))
        {
            var (tooLarge, body) = await ServerSecurityPolicy.TryReadBoundedBodyAsync(ctx, ctx.RequestAborted, MaxBodyBytes);
            if (tooLarge)
            {
                await Refuse(ctx, 413, "too_large", "Request body is too large.");
                return false;
            }
            ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            text += body;
        }
        if (!text.Contains(owner.Key, StringComparison.OrdinalIgnoreCase)) return true;
        await Refuse(ctx, 400, "invalid", "The request contains text that can't be used here.");
        return false;
    }

    // ---------------------------------------------------------------- people

    private static string SessionName(string id) => "sessions/" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    private Caller? ReadSession(HttpContext ctx)
    {
        if (ctx.Request.Cookies[SessionCookie] is not { Length: > 0 and < 200 } id || _everyone.Read<Session>(SessionName(id)) is not { } session || session.ExpiresAt < DateTimeOffset.UtcNow) return null;
        return new Caller(server.Owner(session.Owner), session.Name, $"{session.Issuer} {session.Subject}", SignedInAt: session.Fresh ? session.SignedInAt : null);
    }

    /// <summary>Signs a person out of every browser.</summary>
    public void EndSessions(string owner) => EndSessions(s => s.Owner == owner);

    private void EndSessions(Func<Session, bool> which)
    {
        foreach (var document in _everyone.List("sessions/"))
            if (JsonSerializer.Deserialize<Session>(document.Json, DesktopFiles.Json) is { } session && which(session)) _everyone.Delete(document.Name);
    }

    /// <summary>A path on this server. "//host" and "/\host" lead elsewhere.</summary>
    public static string LocalPath(string? next) => next is ['/', ..] && next is not ['/', '/' or '\\', ..] && !next.Any(char.IsControl) ? next : "/owner/approvals";

    public static string FreshSignIn(string next) => $"{LoginPath}?fresh=1&next={Uri.EscapeDataString(next)}";

    public void MapEndpoints(WebApplication app)
    {
        var metadata = new Dictionary<string, object>
        {
            ["resource"] = _options.McpUrl, ["resource_name"] = "aorg", ["authorization_servers"] = new[] { _options.Issuer }, ["bearer_methods_supported"] = new[] { "header" }
        };
        if (_options.Scope is { } scope) metadata["scopes_supported"] = new[] { scope };
        foreach (var path in new[] { MetadataPath, MetadataPath + "/mcp" }) app.MapGet(path, () => Results.Json(metadata));
        app.MapGet(LoginPath, BeginSignInAsync);
        app.MapGet(CallbackPath, FinishSignInAsync);
        app.MapPost("/owner/logout", (HttpContext ctx) =>
        {
            if (ctx.Request.Cookies[SessionCookie] is { Length: > 0 } id) _everyone.Delete(SessionName(id));
            ctx.Response.Cookies.Delete(SessionCookie, Cookie(TimeSpan.Zero));
            return Results.Json(new { ok = true });
        });
    }

    // A __Host- cookie can't be set by a neighbouring subdomain, and browsers only take it over https.
    private static CookieOptions Cookie(TimeSpan lifetime) => new() { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = lifetime, IsEssential = true };

    private static string Random() => Base64Url(RandomNumberGenerator.GetBytes(32));
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Hash(string text) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(text)));

    private async Task<IResult> BeginSignInAsync(HttpContext ctx, CancellationToken ct)
    {
        string authorize;
        try { authorize = (await _tokens.ProviderAsync(ct)).AuthorizationEndpoint; }
        catch (TokenRefusedException ex) { return Page(ctx, "Can't sign in right now", ex.Message, 503); }
        var fresh = ctx.Request.Query["fresh"] == "1";
        var (state, nonce, verifier, browser) = (Random(), Random(), Random(), Random());
        // Finishing takes the cookie too, so nobody can be made to finish a sign-in that somebody else started.
        _everyone.Keep($"sign-in/{state}", new SignIn(nonce, verifier, LocalPath(ctx.Request.Query["next"]), Hash(browser), fresh, DateTimeOffset.UtcNow), SignInLifetime);
        ctx.Response.Cookies.Append(SignInCookie, browser, Cookie(SignInLifetime));
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code", ["client_id"] = _options.ClientId, ["redirect_uri"] = _options.Origin + CallbackPath, ["scope"] = "openid profile email",
            ["state"] = state, ["nonce"] = nonce, ["code_challenge"] = Hash(verifier), ["code_challenge_method"] = "S256"
        };
        // Whoever sets up the first passkey becomes able to approve, so being signed in from earlier isn't enough.
        if (fresh) (query["prompt"], query["max_age"]) = ("login", "0");
        return Results.Redirect(authorize + QueryString.Create(query).Value!.Replace("?", authorize.Contains('?') ? "&" : "?", StringComparison.Ordinal));
    }

    private async Task<IResult> FinishSignInAsync(HttpContext ctx, CancellationToken ct)
    {
        var query = ctx.Request.Query;
        var browser = ctx.Request.Cookies[SignInCookie];
        ctx.Response.Cookies.Delete(SignInCookie, Cookie(TimeSpan.Zero));
        IResult Again(string why) => Page(ctx, "You are not signed in", why, 400);
        if (query["state"].ToString() is not { Length: > 0 } state || _everyone.Take<SignIn>($"sign-in/{state}") is not { } started
            || browser is null || !ServerSecurityPolicy.FixedTimeEquals(Hash(browser), started.Browser)) return Again("That sign-in expired or was started in another browser.");
        if (query["iss"].ToString() is { Length: > 0 } issuer && issuer != _options.Issuer) return Again("The answer came from a different sign-in service.");
        if (query["code"].ToString() is not { Length: > 0 } code) return Again("The sign-in was cancelled.");
        JsonWebToken person;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, (await _tokens.ProviderAsync(ct)).TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = _options.Origin + CallbackPath, ["code_verifier"] = started.Verifier
                })
            };
            request.Headers.Authorization = _tokens.ClientCredentials();
            using var reply = await _tokens.Http.SendAsync(request, ct);
            if (!reply.IsSuccessStatusCode || (await reply.Content.ReadFromJsonAsync<JsonObject>(ct))?.Text("id_token") is not { } idToken) return Again("The sign-in service didn't accept the sign-in.");
            person = await _tokens.CheckIdTokenAsync(idToken, started.Nonce, ct);
        }
        catch (TokenRefusedException ex) { return Again(ex.Message); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException) { return Again("The sign-in service can't be reached."); }
        // Not every provider says when it last asked. One that does must have asked just now.
        if (started.Fresh && person.TryGetPayloadValue<long>("auth_time", out var asked) && DateTimeOffset.FromUnixTimeSeconds(asked) < started.StartedAt - TimeSpan.FromMinutes(1))
            return Again("The sign-in service didn't ask you to sign in again, which this needs.");

        string? Claim(string name) => person.TryGetPayloadValue<string>(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;
        var known = server.Recognize(person.Issuer, person.Subject, Claim("name") ?? Claim("preferred_username") ?? Claim("email"));
        var now = DateTimeOffset.UtcNow;
        EndSessions(s => s.ExpiresAt < now);
        if (ctx.Request.Cookies[SessionCookie] is { Length: > 0 } old) _everyone.Delete(SessionName(old));
        var id = Random();
        _everyone.Update<Session>(SessionName(id), _ => new(known.Key, known.Issuer, known.Subject, known.Name, now, now + SessionLifetime, started.Fresh));
        ctx.Response.Cookies.Append(SessionCookie, id, Cookie(SessionLifetime));
        server.Owner(known.Key).Audit(new { at = now, action = "signed_in", user = $"{known.Issuer} {known.Subject}", name = known.Name, through = "browser" });
        return Results.LocalRedirect(started.Next);
    }

    private static IResult Page(HttpContext ctx, string title, string text, int status)
    {
        OwnerGate.ProtectPage(ctx);
        return Results.Content($"""
        <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>{title}</title>
        <link rel="stylesheet" href="/owner/app.css"></head><body><main><h1>{title}</h1><p>{WebUtility.HtmlEncode(text)}</p><p><a href="/owner/login">Sign in</a></p></main></body></html>
        """, "text/html; charset=utf-8", statusCode: status);
    }
}
