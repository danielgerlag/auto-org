using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;
using Fido2NetLib;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

internal sealed record DesktopOrg(OrgDeploymentRecord Record, OrgFabricEngine Engine, DeferredRoleTaskInbox? RoleTasks, IngressInbox? Inbox);

/// <summary>
/// Stands in front of the desktop control plane and separates the agent from the owner. The agent's token can read, verify,
/// build drafts and send work. Anything consequential becomes a <see cref="ChangeProposal"/> (or, for a role task, a
/// refusal) that only runs after the owner signs a digest of that exact request with their passkey. A signed request is
/// re-dispatched through the normal routes with a single-use grant, so there is one implementation of every action.
/// Routes that aren't classified are refused. On a server for several people, <see cref="HostedAccess"/> decides first who
/// is asking and confines the request to what is theirs.
/// </summary>
internal sealed class OwnerGate
{
    private enum Access { Open, Agent, NewOrChanged, OwnerUnlessDraft, Owner, RoleTask, Delivery, Connection, Refused }

    private sealed record Grant(Caller Caller, string Method, string PathAndQuery, string BodySha256, long? Generation, string? Incarnation, string? Connections);
    private sealed record Ceremony(string Method, string PathAndQuery, string Body, long? Generation, string? Incarnation, string? Connections,
        string? ProposalId, string Digest);

    private const string GrantHeader = "X-Aorg-Owner-Grant";
    private const string ToolModeItem = "aorg.toolMode";
    private const string ApprovedItem = "aorg.approved";
    private const string CallerItem = "aorg.caller";
    private const string RecordItem = "aorg.record";
    private const string ChangePasskeyPath = "/owner/api/setup/change";
    private const int MaxOrganizations = 100;
    private const int MaxBodyBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan TicketLifetime = TimeSpan.FromHours(12), CeremonyLifetime = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly DesktopProfile _profile;
    private readonly IOrgRegistryStore _registry;
    private readonly WebApplication _app;
    private readonly ServerSecurityPolicy _security;
    private readonly HostedAccess? _hosted;
    // In memory although a server can have several replicas: a grant is used right away, by the process that made it.
    private readonly ConcurrentDictionary<string, Grant> _grants = new(StringComparer.Ordinal);
    private readonly HttpClient _self;
    private OutgoingMoves? _outgoing;
    private string? _setupCode;
    private Func<string, CancellationToken, Task<DesktopOrg?>> _resolve = (_, _) => Task.FromResult<DesktopOrg?>(null);

    public OwnerGate(DesktopProfile profile, IOrgRegistryStore registry, WebApplication app)
    {
        _profile = profile;
        _registry = profile.Registry = registry;
        _app = app;
        _security = new ServerSecurityPolicy(profile.HostBindings.Server);
        _hosted = profile.Hosted?.Access;
        _self = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        {
            BaseAddress = _hosted?.SelfAddress ?? new Uri($"http://127.0.0.1:{profile.Port}"),
            Timeout = TimeSpan.FromMinutes(5)
        };
        _self.DefaultRequestHeaders.Authorization = new("Bearer", profile.AgentToken);
    }

    /// <summary>Whom a request that got past the gate is for.</summary>
    public static Caller CallerOf(HttpContext ctx) => ctx.Items[CallerItem] as Caller ?? throw new InvalidOperationException("This request belongs to nobody.");
    /// <summary>Whether this host has an owner, who decided this. Other hosts have operators with a credential.</summary>
    public static bool IsForOwner(HttpContext ctx) => ctx.Items.ContainsKey(CallerItem);
    private static HostOwner OwnerOf(HttpContext ctx) => CallerOf(ctx).Owner;

    public string? ToolModeFor(HttpContext ctx) => ctx.Items[ToolModeItem] as string ?? OrgDeploymentRecord.DraftMode;

    // ---------------------------------------------------------------- enforcement

    private static Access Classify(string method, string[] segs)
    {
        // Exact, although routing ignores case: everything after this decides by the same spelling, and any other one is refused.
        bool Is(int i, string value) => i < segs.Length && segs[i] == value;
        var read = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
        // The first parts are always fixed names, so an unusual spelling of one is never an honest mistake.
        if (segs.Take(2).Any(s => s.Any(char.IsAsciiLetterUpper))) return Access.Refused;
        // Pages for developers, which run a script from another site.
        if (Is(0, "internal") || Is(0, "ui") || Is(0, "docs") || (segs.Length == 4 && Is(0, "v1") && segs[3].Equals("docs", StringComparison.OrdinalIgnoreCase))) return Access.Refused;
        if ((Is(0, "healthz") || segs is ["desktop", "identity"]) && read) return Access.Open;
        if (Is(0, "owner"))
        {
            // Pages carry no data. Setup is authorized by its own single-use code, a sign-in's return by its state.
            var open = segs switch
            {
                [_, "approvals" or "connections" or "delayed" or "setup" or "history" or "open" or "app.js" or "app.css" or "connections.js" or "delayed.js"] => read,
                [_, "proposals", _] or [_, "tasks", _, _] or [_, "model" or "tools", "callback"] => read,
                [_, "logout"] => !read,
                [_, "api", "setup", not ("start" or "change")] => !read,
                _ => false
            };
            return open ? Access.Open : segs is [_, "api", "setup", "change"] ? Access.Connection : Is(1, "api") ? Access.Agent : Access.Refused;
        }
        if (read) return Access.Agent;
        if (Is(0, "desktop") && Is(1, "moves")) return Is(3, "accept") ? Access.Connection : Access.Agent;
        if (HttpMethods.IsPost(method) && Is(0, "desktop") && (segs.Length == 2 && Is(1, "shutdown") || segs.Length == 4 && Is(1, "orgs") && Is(3, "work")))
            return Access.Agent;
        // Listening less never needs anyone. Starting again can.
        if (HttpMethods.IsPost(method) && segs.Length == 6 && Is(0, "desktop") && Is(1, "orgs") && Is(3, "events"))
            return Is(5, "pause") || Is(5, "check") ? Access.Agent : Is(5, "resume") ? Access.Connection : Access.Refused;
        if (Is(0, "desktop"))
        {
            var known = segs.Length switch
            {
                2 => Is(1, "model") && (HttpMethods.IsPost(method) || HttpMethods.IsDelete(method)),
                3 => (Is(1, "secrets") && (HttpMethods.IsPut(method) || HttpMethods.IsDelete(method)))
                    || (Is(1, "tools") && (HttpMethods.IsDelete(method) || (HttpMethods.IsPost(method) && Is(2, "inspect")))),
                4 => (Is(1, "orgs") && Is(3, "spend") && HttpMethods.IsPut(method)) || (Is(1, "tools") && Is(3, "sign-in") && HttpMethods.IsPost(method)),
                _ => false
            };
            return known ? Access.Connection : Access.Refused;
        }
        if (!Is(0, "v1")) return Access.Refused;
        if (HttpMethods.IsPost(method) && segs.Length == 2 && Is(1, "verify")) return Access.Agent;
        if (!Is(1, "orgs") || segs.Length < 3) return Access.Refused;
        if (HttpMethods.IsDelete(method) && segs.Length == 3) return Access.OwnerUnlessDraft;
        if (segs.Length == 4 && Is(3, "move") && (HttpMethods.IsPost(method) || HttpMethods.IsDelete(method))) return Access.Owner;

        if (HttpMethods.IsPost(method))
        {
            if (segs.Length == 4)
            {
                if (Is(3, "diff") || Is(3, "pause") || Is(3, "files")) return Access.Agent;
                if (Is(3, "deploy") || Is(3, "upgrade")) return Access.NewOrChanged;
                if (Is(3, "resume")) return Access.OwnerUnlessDraft;
                if (Is(3, "mode")) return Access.Owner;
            }
            if (segs.Length == 6 && Is(3, "ingress")) return Access.Agent;
            if (segs.Length == 6 && Is(3, "role-tasks") && Is(5, "respond")) return Access.RoleTask;
            if (segs.Length == 6 && Is(3, "memories") && Is(5, "curate")) return Access.Owner;
            if (segs.Length == 6 && Is(3, "inbox") && (Is(5, "requeue") || Is(5, "cancel"))) return Access.Owner;
        }
        if (HttpMethods.IsDelete(method) && segs.Length == 5 && Is(3, "inbox")) return Access.Owner;
        if (HttpMethods.IsPost(method) && segs is [_, _, _, "outbox", "retrying", _, "retry" or "stop"] or [_, _, _, "outbox", "dead", _, "requeue" or "confirm-call"]
            || HttpMethods.IsDelete(method) && segs is [_, _, _, "outbox", "dead", _])
            return Access.Delivery;
        return Access.Refused;
    }

    public void UseMiddleware()
    {
        if (_hosted is null)
        {
            _profile.Owner.Connections.Redactor.UseOn(_app);
            _app.Use(EnforceOnDesktopAsync);
            return;
        }
        _app.Use(EnforceHostedAsync);
        // After the gate, which changes the path that decides the route.
        _app.UseRouting();
    }

    private async Task EnforceHostedAsync(HttpContext ctx, RequestDelegate next)
    {
        if (!await IsPlainPathAsync(ctx)) return;
        var segs = Segments(ctx);
        // An approved request is this server calling itself. It was put together inside, so its ids already are.
        var approved = ctx.Request.Headers[GrantHeader].ToString() is { Length: > 0 } id ? _grants.GetValueOrDefault(id)?.Caller : null;
        var (admitted, caller) = approved is not null ? (true, approved) : await _hosted!.AdmitAsync(ctx, segs);
        if (!admitted) return;
        if (caller is null)
        {
            await next(ctx);
            return;
        }
        ctx.Items[CallerItem] = caller;
        if (segs is ["mcp"])
        {
            await next(ctx);
            return;
        }
        await _hosted!.RunInsideAsync(ctx, caller, isInsideAlready: approved is not null, async () =>
        {
            segs = Segments(ctx);
            await EnforceAsync(ctx, segs, Classify(ctx.Request.Method, segs), next);
            if (caller.IsAgent && !HttpMethods.IsGet(ctx.Request.Method) && segs is ["v1" or "desktop", ..] and not [.., "diff"])
                Audit(ctx, HttpMethods.IsDelete(ctx.Request.Method) ? "delete" : segs[^1], new
                {
                    org = segs is [_, "orgs", var org, ..] ? caller.Owner.Outside(org) : null,
                    result = ctx.Response.StatusCode switch { 202 => "waits for approval", < 300 => "done", var status => $"refused ({status})" }
                });
        });
    }

    /// <summary>Sends the bare address to the approvals, and refuses a path that others could read as something else.</summary>
    private static async Task<bool> IsPlainPathAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "";
        if (path is "" or "/")
        {
            ctx.Response.Redirect("/owner/approvals");
            return false;
        }
        // Two slashes in front make the next part a host name to anything that resolves it.
        if (path.Contains("//", StringComparison.Ordinal) || path.Contains('\\'))
        {
            await Refuse(ctx, 400, "invalid_path", "This address isn't valid.");
            return false;
        }
        if (path == "/mission" || path.StartsWith("/mission/", StringComparison.Ordinal))
            ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        return true;
    }

    private static string[] Segments(HttpContext ctx) => (ctx.Request.Path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);

    private async Task EnforceOnDesktopAsync(HttpContext ctx, RequestDelegate next)
    {
        // A page on another site must not reach the host by rebinding its own name to loopback.
        if (ctx.Request.Host is not { Host: "localhost" or "127.0.0.1" } host || host.Port != _profile.Port)
        {
            await Refuse(ctx, 421, "wrong_host", "Unexpected host name.");
            return;
        }
        if (!await IsPlainPathAsync(ctx)) return;
        var segs = Segments(ctx);
        var access = Classify(ctx.Request.Method, segs);
        if (access != Access.Open && !Authenticate(ctx))
        {
            await Refuse(ctx, 401, "unauthorized", "Unauthorized. Open this from your AI app, or run `aorg-server open`.");
            return;
        }
        ctx.Items[CallerItem] = new Caller(_profile.Owner, "");
        await EnforceAsync(ctx, segs, access, next);
    }

    private async Task EnforceAsync(HttpContext ctx, string[] segs, Access access, RequestDelegate next)
    {
        if (access == Access.Open)
        {
            await next(ctx);
            return;
        }
        // Authenticated here, by token or by the owner's browser session. The routes behind this only know the token.
        ctx.Request.Headers.Authorization = $"Bearer {_profile.AgentToken}";
        switch (access)
        {
            case Access.Agent when segs is ["v1", "orgs", _, "pause"]:
                await WithOrgLock(segs[2], ctx, async () =>
                {
                    if (await _registry.GetAsync(segs[2], ctx.RequestAborted) is { IsStopped: true } away) await RefuseStoppedAsync(ctx, away);
                    else await next(ctx);
                });
                return;
            case Access.Agent:
                await next(ctx);
                return;
            case Access.Connection:
                await GateConnectionAsync(ctx, segs, next);
                return;
            case Access.Refused:
                await Refuse(ctx, 403, "not_available", "This action is not available here.");
                return;
        }

        var orgId = segs[2];
        if (!OrgIdValidator.IsValid(orgId))
        {
            await Refuse(ctx, 400, "invalid_org_id", $"Invalid orgId '{orgId}'.");
            return;
        }
        if (await ReadBodyAsync(ctx) is not { } body)
        {
            await Refuse(ctx, 413, "too_large", "Request body is too large.");
            return;
        }
        if (access == Access.RoleTask)
        {
            // Nothing in a draft is real, so an agent may play the people there to test the rest of the work. The mode is read
            // under the lock that going live takes, so an answer can't slip across.
            if (!ctx.Request.Headers.ContainsKey(GrantHeader))
            {
                var answered = false;
                // It ends when everything the answer sets off has, which can include slow services.
                using var place = await OwnerOf(ctx).SlowLocks.EnterAsync(ctx.RequestAborted);
                await WithOrgLock(orgId, ctx, async () =>
                {
                    if (await _registry.GetAsync(orgId, ctx.RequestAborted) is not { ToolMode: OrgDeploymentRecord.DraftMode }) return;
                    answered = true;
                    await next(ctx);
                });
                if (answered) return;
            }
            if (await ConsumeGrantAsync(ctx, body) is null) await next(ctx);
            else
                await Results.Json(new
                {
                    resolved = false, code = "owner_required",
                    error = "Only the owner can answer this. Ask them to open the approval page.",
                    consentUrl = Link($"/owner/tasks/{Uri.EscapeDataString(orgId)}/{Uri.EscapeDataString(segs[4])}")
                }, statusCode: 403).ExecuteAsync(ctx);
            return;
        }

        // Never a proposal: the owner has to see what failed, and that sending it again can repeat it.
        if (access == Access.Delivery && !ctx.Request.Headers.ContainsKey(GrantHeader))
        {
            await Results.Json(new
            {
                ok = false, code = "owner_required", error = "Only the owner can decide what happens with this. Ask them to open the page for delayed work.",
                consentUrl = Link(DelayedWork.Page)
            }, statusCode: 403).ExecuteAsync(ctx);
            return;
        }

        await WithOrgLock(orgId, ctx, async () =>
        {
            var record = await _registry.GetAsync(orgId, ctx.RequestAborted);
            ctx.Items[ToolModeItem] = record?.ToolMode ?? OrgDeploymentRecord.DraftMode;
            ctx.Items[RecordItem] = record;
            // A move is only undone by cancelling it, and what was moved can only be cleared away.
            if (record is { IsMoving: true } && !(record.Status == OrgDeploymentRecord.Moving && segs is [_, _, _, "move"] && HttpMethods.IsDelete(ctx.Request.Method)) && !(record.Status == OrgDeploymentRecord.Moved && segs.Length == 3 && _outgoing?.IsFinished(orgId) == true))
            {
                await RefuseStoppedAsync(ctx, record);
                return;
            }
            if (ctx.Request.Headers.ContainsKey(GrantHeader))
            {
                // Connections stay as they are from this check until the organization is live and claims them.
                await OwnerOf(ctx).Connections.WhileUnchangedAsync(async () =>
                {
                    if (await ConsumeGrantAsync(ctx, body, record) is { } refusal) await refusal.ExecuteAsync(ctx);
                    else if (segs is [_, _, _, "outbox", _, var batch, "stop" or "requeue" or "confirm-call"]) await ChooseAsync(OwnerChoices.NameOf(orgId, batch), segs[6] == "stop", ctx, next);
                    else await next(ctx);
                }, ctx.RequestAborted);
                return;
            }
            var draft = record is null or { ToolMode: not OrgDeploymentRecord.LiveMode };
            if (record is null && _hosted is not null && access == Access.NewOrChanged && (await OwnerOf(ctx).OrgsAsync(ctx.RequestAborted)).Count >= MaxOrganizations)
            {
                await Refuse(ctx, 409, "too_many", $"You already have {MaxOrganizations} organizations here. Delete one first.");
                return;
            }
            // Back in draft, an organization keeps what it stored while it was live.
            if (draft && record is not null && HttpMethods.IsDelete(ctx.Request.Method)
                && await WasLiveAsync(orgId, ctx.RequestAborted)) draft = false;
            if (access != Access.Owner && draft)
            {
                await next(ctx);
                return;
            }
            if (record is null)
            {
                await Results.NotFound(new { ok = false, error = $"Org '{orgId}' not found." }).ExecuteAsync(ctx);
                return;
            }
            var passes = false;
            try
            {
                OrgBundle? candidate = null;
                string? bindings = null;
                passes = access == Access.NewOrChanged && !NeedsOwner(record, segs[3], body, out candidate, out bindings);
                if (!passes) await ProposeAsync(ctx, record, segs, body, candidate, bindings);
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException or OrgBundleIntegrityException
                or OrgBindingsValidationException or ArgumentException or UnauthorizedAccessException or JsonException)
            {
                await Results.Json(new { ok = false, error = ex.Message }, statusCode: 422).ExecuteAsync(ctx);
            }
            if (passes) await next(ctx);
        });
    }

    /// <summary>Call under the organization's lock.</summary>
    private static async Task ChooseAsync(string delivery, bool stop, HttpContext ctx, RequestDelegate next)
    {
        var store = OwnerOf(ctx).Store;
        var before = OwnerChoices.In(store).Find(delivery) ?? new OwnerChoice(delivery, Stopped: false, SentAgain: 0);
        // Written down first: if the host stops in between, saying too little is better than calling the owner's own stop a failure.
        OwnerChoices.Write(store, stop ? before with { Stopped = true } : before with { Stopped = false, SentAgain = before.SentAgain + 1 });
        await next(ctx);
        if (ctx.Response.StatusCode >= 300) OwnerChoices.Write(store, before);
    }

    /// <summary>One that arrived live was never taken live here, but going back to draft is written down too.</summary>
    private async Task<bool> WasLiveAsync(string orgId, CancellationToken ct)
        => (await _registry.GetHistoryAsync(orgId, ct)).Any(h => h.Action.StartsWith("mode:", StringComparison.Ordinal) || h.Action.EndsWith("owner_reset", StringComparison.Ordinal));

    private Task RefuseStoppedAsync(HttpContext ctx, OrgDeploymentRecord record)
        => Refuse(ctx, 409, "moved", _outgoing?.Describe(record) ?? $"{record.OrgName} isn't running here. {(record.Status == OrgDeploymentRecord.NeedsSetup ? "Connect what it needs, then resume it." : "It is being moved.")}");

    /// <summary>
    /// Changes to connections pass on their own unless they reach a live organization. Running a program to see what it
    /// offers always waits for the owner.
    /// </summary>
    private async Task GateConnectionAsync(HttpContext ctx, string[] segs, RequestDelegate next)
    {
        if (await ReadBodyAsync(ctx) is not { } body)
        {
            await Refuse(ctx, 413, "too_large", "Request body is too large.");
            return;
        }
        if (ctx.Request.Headers.ContainsKey(GrantHeader))
        {
            if (await ConsumeGrantAsync(ctx, body) is { } refusal)
            {
                await refusal.ExecuteAsync(ctx);
                return;
            }
            ctx.Items[ApprovedItem] = true;
        }
        else if (segs is ["desktop", "tools", "inspect"])
        {
            try
            {
                var mine = OwnerOf(ctx).Connections;
                if ((mine.IsInspected(body) ? mine.LookConsent(body) : mine.FirstConsent(body)) is var (title, points))
                {
                    await ProposeAsync(ctx, new ChangeProposal(ChangeProposalStore.NewId(), "", $"connect:{title}", title, points,
                        ctx.Request.Method, ctx.Request.Path.ToUriComponent(), body, 0, null, DateTimeOffset.UtcNow));
                    return;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                await Results.Json(new { ok = false, code = "invalid", error = ex.Message, connectionsUrl = Link(DesktopConnections.Page) }, statusCode: 422).ExecuteAsync(ctx);
                return;
            }
        }
        else if (await OwnerOf(ctx).Connections.NeedsOwnerAsync(ctx.Request.Method, segs, body, ctx.RequestAborted) is { } reason)
        {
            await Results.Json(new { ok = false, code = "owner_required", error = reason, connectionsUrl = Link(DesktopConnections.Page) }, statusCode: 403).ExecuteAsync(ctx);
            return;
        }
        await next(ctx);
    }

    private bool Authenticate(HttpContext ctx)
    {
        var bearer = ctx.Request.Headers.Authorization.FirstOrDefault();
        var token = bearer?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true
            ? bearer["Bearer ".Length..].Trim()
            : ctx.Request.Headers["X-AutoOrg-Api-Key"].FirstOrDefault();
        if (token is not null) return FixedTimeEquals(token, _profile.AgentToken);
        if (!ctx.Request.Cookies.TryGetValue(ServerSecurityPolicy.SessionCookieName, out var cookie) || !_security.SessionCookieAuthorizes(cookie))
            return false;
        // Cookies ride along on cross-site requests; only this host's own pages may write with one.
        return HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)
            || string.Equals(ctx.Request.Headers.Origin.FirstOrDefault(), _profile.Origin, StringComparison.Ordinal);
    }

    private async Task WithOrgLock(string orgId, HttpContext ctx, Func<Task> action)
    {
        await using var turn = await OwnerOf(ctx).Store.LockAsync($"org/{orgId}", ctx.RequestAborted);
        await action();
    }

    private static async Task<string?> ReadBodyAsync(HttpContext ctx)
    {
        var (tooLarge, body) = await ServerSecurityPolicy.TryReadBoundedBodyAsync(ctx, ctx.RequestAborted, MaxBodyBytes);
        if (tooLarge) return null;
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return body;
    }

    /// <summary>Returns null when the request carries a valid grant, else why not.</summary>
    private Task<IResult?> ConsumeGrantAsync(HttpContext ctx, string body, OrgDeploymentRecord? record = null)
    {
        var id = ctx.Request.Headers[GrantHeader].FirstOrDefault();
        if (string.IsNullOrEmpty(id) || !_grants.TryRemove(id, out var grant)
            || grant.Method != ctx.Request.Method
            || grant.PathAndQuery != ctx.Request.Path.ToUriComponent() + ctx.Request.QueryString.ToUriComponent()
            || grant.BodySha256 != Sha256(body))
            return Task.FromResult<IResult?>(Results.Json(new { ok = false, code = "owner_required", error = "This action needs the owner's approval." }, statusCode: 403));
        if (grant.Generation is { } generation && (record is null || record.Generation != generation || record.Incarnation != grant.Incarnation))
            return Task.FromResult<IResult?>(Stale());
        if (grant.Generation is not null && grant.Connections != ConnectionsAfter(record!, body)) return Task.FromResult<IResult?>(Stale());
        return Task.FromResult<IResult?>(null);
    }

    /// <summary>
    /// A change to a live org passes without the owner only when it provably changes nothing: same contract, same law, same
    /// bindings. Even a tightened limit is a decision about how the org behaves.
    /// </summary>
    private bool NeedsOwner(OrgDeploymentRecord record, string action, string body, out OrgBundle? candidate, out string? bindings)
    {
        var obj = ParseObject(body);
        if (obj["bundleJson"] is not null) throw new ArgumentException("Send 'aorgSource'; sealed bundles are not accepted here.");
        (candidate, _) = DeploymentRequests.ParseBundle(obj, ProofPolicy.DevBfs, ProofTrustOptions.None);
        bindings = obj.Text("bindingsToml");
        if (action.Equals("upgrade", StringComparison.OrdinalIgnoreCase)) bindings ??= record.BindingsToml;
        if (!string.IsNullOrWhiteSpace(bindings)) _profile.ParseDeployedBindings(bindings);
        // A deployment also reactivates, so on a paused organization it is a resume.
        if (record.Status != "active" && !action.Equals("upgrade", StringComparison.OrdinalIgnoreCase)) return true;
        return candidate.LawSha256 != record.LawSha256 || candidate.ContractSha256 != record.ContractSha256
            || (bindings ?? "") != (record.BindingsToml ?? "");
    }

    // ---------------------------------------------------------------- proposals

    private async Task ProposeAsync(HttpContext ctx, OrgDeploymentRecord record, string[] segs, string body, OrgBundle? candidate, string? bindings)
    {
        // Read before the page is written and compared after: a model or tool that changes in between would not be the one shown.
        var connections = ConnectionsAfter(record, body);
        var kind = HttpMethods.IsDelete(ctx.Request.Method) && segs.Length == 3 ? "delete" : segs[3].ToLowerInvariant();
        string title;
        List<ProposalPoint> points = [];
        var spec = AorgParser.ParseSelfContained(record.RawAorgSource);
        switch (kind)
        {
            case "deploy" or "upgrade":
                kind = "change";
                title = $"Change how {record.OrgName} works";
                points = ConsentSummary.ForChange(spec, candidate!.Spec, record.BindingsToml, bindings, ctx.RequestAborted);
                if (record.Status != "active" && segs[3].Equals("deploy", StringComparison.OrdinalIgnoreCase))
                    points.Add(new("warning", "Resumes this paused organization."));
                if ((record.BindingsToml ?? "") != (bindings ?? "")) points.AddRange(OwnerOf(ctx).Connections.EventPoints(bindings, candidate.Spec));
                points.Add(new("info", "Every changed line", ConsentSummary.LineChanges(record.RawAorgSource, candidate.RawSource), Long: true));
                if (ConsentSummary.Unconnected(candidate.Spec, ParseOrNull(bindings)) is { Count: > 0 } missing)
                    throw new InvalidOperationException($"Connect {string.Join(", ", missing)} before changing this live organization.");
                if (OwnerOf(ctx).Connections.LiveProblem(record with { BindingsToml = bindings }, candidate.Spec) is { } unready)
                    throw new InvalidOperationException($"This change can't be made while {record.OrgName} is live: {unready}");
                break;
            case "mode":
                var target = ParseObject(body).Text("mode");
                if (target is not (OrgDeploymentRecord.LiveMode or OrgDeploymentRecord.DraftMode)) throw new ArgumentException("'mode' must be 'live' or 'draft'.");
                if (target == record.ToolMode) throw new ArgumentException($"{record.OrgName} is already {target}.");
                kind = target == OrgDeploymentRecord.LiveMode ? "go_live" : "go_draft";
                title = target == OrgDeploymentRecord.LiveMode ? $"Take {record.OrgName} live" : $"Return {record.OrgName} to draft";
                if (target == OrgDeploymentRecord.LiveMode)
                {
                    ValidateLive(record, spec);
                    points = ConsentSummary.ForGoLive(spec, _profile.ParseDeployedBindings(record.BindingsToml ?? ""), record.BindingsToml);
                    points.Add(new("info", "The whole organization, as written", record.RawAorgSource, Long: true));
                    if (!string.IsNullOrWhiteSpace(record.BindingsToml)) points.Add(new("info", "All its connections", record.BindingsToml, Long: true));
                    points.AddRange(OwnerOf(ctx).Connections.LivePoints(record, spec));
                }
                else points.Add(new("warning", "Its tools become simulated. Live work in progress stays stored and waits until it goes live again."));
                break;
            case "delete":
                title = $"Delete {record.OrgName}";
                points.Add(new("danger", "Stops this live organization and removes its queued work. This can't be undone."));
                break;
            case "move" when HttpMethods.IsDelete(ctx.Request.Method):
                kind = "cancel_move";
                if (!record.IsMoving) throw new InvalidOperationException($"{record.OrgName} isn't being moved.");
                title = $"Keep {record.OrgName} here";
                points.Add(new("info", "Cancels the move. It runs here again, as before."));
                break;
            case "move":
                var (server, name) = MoveTarget(record, body);
                await _outgoing!.CheckAsync(record, server, name, ctx.RequestAborted);
                title = $"Move {record.OrgName} to {server}";
                points.Add(new("danger", "It stops here for good, and continues there once you accept it there. Until then you can cancel."));
                points.Add(new("info", $"Its source, connections, records, waiting decisions, reminders and history go to {server}, as '{name}'."));
                points.Add(new("warning", "Stored secrets, passkeys, spending limits and receipts of earlier work stay here."));
                if (record.IsDraft && await WasLiveAsync(record.OrgId, ctx.RequestAborted)) points.Add(new("danger", "It is a draft now. What it stored while it was live stays here, and is not used again."));
                if (DesktopProfile.SecretNames(record.BindingsToml) is { Count: > 0 } needed) points.Add(new("warning", $"Store these there too, or it waits: {string.Join(", ", needed)}."));
                break;
            case "resume":
                title = $"Resume {record.OrgName}";
                if (record.Status == OrgDeploymentRecord.NeedsSetup && record.ToolMode == OrgDeploymentRecord.LiveMode) ValidateLive(record, spec);
                points.Add(new("info", "It starts accepting work again."));
                break;
            default:
                title = $"{kind} {segs[^1]} in {record.OrgName}";
                points.Add(new("warning", $"{ctx.Request.Method} {ctx.Request.Path}", body.Length > 0 ? body : null));
                break;
        }

        if (connections != ConnectionsAfter(record, body))
            throw new InvalidOperationException("A connection changed while this was prepared. Try again.");
        await ProposeAsync(ctx, new ChangeProposal(
            ChangeProposalStore.NewId(), record.OrgId, kind, title, points, ctx.Request.Method,
            ctx.Request.Path.ToUriComponent() + ctx.Request.QueryString.ToUriComponent(), body,
            record.Generation, record.Incarnation, DateTimeOffset.UtcNow) { Connections = connections });
    }

    /// <summary>The model, tools and secrets the organization would use once the request is carried out.</summary>
    private string ConnectionsAfter(OrgDeploymentRecord record, string body)
    {
        var next = ServerJsonHelpers.TryParseJsonObject(body, out var obj, out _) && obj?.Text("bindingsToml") is { } bindings
            ? record with { BindingsToml = bindings } : record;
        var source = obj?.Text("aorgSource") ?? record.RawAorgSource;
        return _profile.OwnerOf(record.OrgId).Connections.ApprovalStamp(next, AorgParser.ParseSelfContained(source));
    }

    private static IResult Stale() => Results.Json(new
    {
        ok = false, code = "stale", error = "The organization, or something it connects to, changed after this was proposed. Ask for a new proposal."
    }, statusCode: 409);

    private async Task ProposeAsync(HttpContext ctx, ChangeProposal proposal)
    {
        OwnerOf(ctx).Proposals.Add(proposal);
        await Results.Json(new
        {
            ok = false, status = "consent_required", code = "owner_required", proposalId = proposal.Id, proposal.Title, proposal.Points,
            error = "The owner must approve this. Nothing has changed yet.",
            consentUrl = Link($"/owner/proposals/{proposal.Id}")
        }, Json, statusCode: 202).ExecuteAsync(ctx);
    }

    private static (string Server, string Name) MoveTarget(OrgDeploymentRecord record, string body)
    {
        var obj = ParseObject(body);
        var server = Uri.TryCreate(obj.Text("to"), UriKind.Absolute, out var uri) && uri is { AbsolutePath: "/", Query: "", UserInfo: "" } ? uri.GetLeftPart(UriPartial.Authority)
            : throw new ArgumentException("'to' must be the address of a hosted aorg server, such as https://host, with nothing after it.");
        return (server, obj.Text("as") is { Length: > 0 } name ? name : record.OrgId);
    }

    private OrgBindingsConfig? ParseOrNull(string? toml) => string.IsNullOrWhiteSpace(toml) ? null : _profile.ParseDeployedBindings(toml);

    private void ValidateLive(OrgDeploymentRecord record, OrgSpec spec)
    {
        if (ConsentSummary.NotForLive(spec, ParseOrNull(record.BindingsToml)) is { } refused)
            throw new InvalidOperationException($"{record.OrgName} can't go live yet: {refused}");
        // Resolves secrets, so a missing one is reported now instead of at the first call.
        var live = _profile.EffectiveBindings(record with { ToolMode = OrgDeploymentRecord.LiveMode }, spec);
        if (live.Messaging.Connections.Count > 0)
            MessagingHost.Validate(spec, live.Messaging, _profile.Plugins.Messaging);
        if (_profile.OwnerOf(record.OrgId).Connections.LiveProblem(record, spec) is { } problem)
            throw new InvalidOperationException($"{record.OrgName} can't go live yet: {problem}");
    }

    // ---------------------------------------------------------------- endpoints

    public void MapEndpoints(Func<string, CancellationToken, Task<DesktopOrg?>> resolve)
    {
        _resolve = resolve;
        _profile.Events = new EventListener(_profile, _registry, resolve, _app);
        _profile.Events.Map(OwnerOf, ctx => ctx.Items.ContainsKey(ApprovedItem), Audit);
        _profile.Events.Start(_app.Lifetime.ApplicationStopping);
        _app.Lifetime.ApplicationStopped.Register(_profile.Events.Finish);
        DesktopApi.Map(_app, _profile, resolve, Link, org => _outgoing?.Describe(org) ?? $"{org.OrgName} waits here because it can't work yet. Connect what it needs, then resume it.");
        if (_hosted is null) HostIdentity.Map(_app, _profile);
        if (_hosted is null) DesktopNotifier.Start(_profile.DataDirectory, _registry, _profile.Owner.Proposals, _profile.Events, resolve, Link, () => OwnerChoices.In(_profile.Owner.Store),
            (orgId, token) => _profile.Owner.Store.LockAsync($"org/{orgId}", token), _app.Lifetime.ApplicationStopping);
        else MapHostedEndpoints(_hosted);
        if (_hosted is null)
        {
            _outgoing = new OutgoingMoves(_profile, _registry, resolve);
            _outgoing.Start(_app.Lifetime.ApplicationStopping);
            MapMoveEndpoints(_outgoing);
        }
        else new IncomingMoves(_profile, _registry, resolve).Map(_app, OwnerOf, Link);
        DesktopConnections.Map(_app, OwnerOf, resolve, Link, ctx => ctx.Items.ContainsKey(ApprovedItem), (ctx, action, name) => Audit(ctx, action, new { name }));

        _app.MapPost("/v1/orgs/{orgId}/mode", async (string orgId, HttpContext ctx, CancellationToken ct) =>
        {
            // The one that was approved, not the newest: saving it fails when another process changed it in between.
            if (ctx.Items[RecordItem] is not OrgDeploymentRecord record) return Results.NotFound(new { ok = false, error = $"Org '{orgId}' not found." });
            var mode = (await ReadObjectAsync(ctx, ct)).Text("mode");
            if (mode == OrgDeploymentRecord.LiveMode) ValidateLive(record, AorgParser.ParseSelfContained(record.RawAorgSource));
            var saved = await _registry.SaveAsync(record with { ToolMode = mode, Status = "active" }, $"mode:{mode}", ct);
            await _resolve(orgId, ct);
            return Results.Json(new { ok = true, saved.OrgId, saved.Generation, saved.Status, saved.ToolMode });
        });

        _app.MapPost("/desktop/shutdown", () =>
        {
            _app.Lifetime.StopApplication();
            return Results.Json(new { ok = true });
        });

        foreach (var page in new[] { "/owner/approvals", DesktopConnections.Page, DelayedWork.Page, "/owner/proposals/{id}", "/owner/tasks/{orgId}/{taskId}", "/owner/setup", "/owner/history" })
            _app.MapGet(page, (HttpContext ctx) => Asset(ctx, "owner.html", "text/html"));
        _app.MapGet("/owner/app.js", (HttpContext ctx) => Asset(ctx, "owner.js", "text/javascript"));
        _app.MapGet("/owner/connections.js", (HttpContext ctx) => Asset(ctx, "connections.js", "text/javascript"));
        _app.MapGet("/owner/delayed.js", (HttpContext ctx) => Asset(ctx, "delayed.js", "text/javascript"));
        _app.MapGet("/owner/app.css", (HttpContext ctx) => Asset(ctx, "owner.css", "text/css"));

        if (_hosted is null)
            _app.MapGet("/owner/open", (HttpContext ctx) =>
            {
                var next = ctx.Request.Query["next"].ToString();
                // "/x" only: "//host" and "/\host" leave this origin.
                if (next.Length == 0 || next[0] != '/' || (next.Length > 1 && next[1] is '/' or '\\')) next = "/owner/approvals";
                if (TicketValid(ctx.Request.Query["ticket"].ToString()))
                    ctx.Response.Cookies.Append(ServerSecurityPolicy.SessionCookieName, _security.CreateSessionCookie(_profile.AgentToken)!, new CookieOptions
                    {
                        HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = TicketLifetime, IsEssential = true
                    });
                return Results.LocalRedirect(next);
            });

        _app.MapGet("/owner/api/items", async (HttpContext ctx, CancellationToken ct) =>
        {
            var (owner, tasks) = (OwnerOf(ctx), new List<object>());
            foreach (var record in await owner.OrgsAsync(ct))
                if (await _resolve(record.OrgId, ct) is { RoleTasks: { } inbox } org)
                    foreach (var task in await inbox.ListAsync(ct))
                        if (!task.Resolving) tasks.Add(DescribeTask(org.Record, task));
            var passkey = owner.Passkey.Current;
            return Results.Json(new
            {
                owner = new { enrolled = passkey is not null, name = passkey?.OwnerName, signedInAs = _hosted is null || CallerOf(ctx).IsAgent ? null : CallerOf(ctx).Name },
                proposals = owner.Proposals.List().Where(p => p.Status == ChangeProposal.Pending).Select(DescribeProposal),
                tasks
            }, Json);
        });

        _app.MapGet("/owner/api/delayed", (HttpContext ctx, CancellationToken ct) =>
            DelayedWork.ListAsync(OwnerOf(ctx), _resolve, int.TryParse(ctx.Request.Query["from"], out var from) ? Math.Max(0, from) : 0, ct));

        _app.MapGet("/owner/api/proposals/{id}", (string id, HttpContext ctx) => OwnerOf(ctx).Proposals.Find(id) is { } p
            ? Results.Json(DescribeProposal(p), Json)
            : Results.NotFound(new { error = "This proposal doesn't exist." }));

        _app.MapPost("/owner/api/ticket", async (HttpContext ctx, CancellationToken ct) =>
            Results.Json(new { url = Link((await ReadObjectAsync(ctx, ct)).Text("next") ?? "/owner/approvals") }));

        _app.MapPost("/owner/api/decline", async (HttpContext ctx, CancellationToken ct) =>
        {
            var id = (await ReadObjectAsync(ctx, ct)).Text("proposalId") ?? "";
            if (OwnerOf(ctx).Proposals.Close(id, ChangeProposal.Declined) is not { } declined) return Results.Json(new { ok = false, error = "This proposal is no longer waiting." }, statusCode: 409);
            if (_hosted is not null) Audit(ctx, "declined", new { what = declined.Title, org = OwnerOf(ctx).Outside(declined.OrgId) });
            return Results.Json(new { ok = true });
        });

        _app.MapPost("/owner/api/setup/start", (HttpContext ctx) =>
        {
            if (OwnerOf(ctx).Passkey.Current is not null) return Results.Json(new { ok = false, error = "A passkey is already set up." }, statusCode: 409);
            if (_hosted is not null) return Results.Json(new { ok = true, url = HostedAccess.FreshSignIn("/owner/setup") });
            // The code goes to the browser this host opens, never back to the caller, so an agent can't enroll itself.
            _setupCode = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var opened = BrowserLauncher.TryOpen($"{_profile.Origin}/owner/setup#{_setupCode}");
            return Results.Json(new { ok = opened, error = opened ? null : "Could not open a browser. Run `aorg-server open` on this computer." });
        });

        _app.MapPost("/owner/api/setup/options", async (HttpContext ctx, CancellationToken ct) =>
        {
            if (!MayEnroll(ctx, await ReadObjectAsync(ctx, ct))) return SetupExpired();
            var options = OwnerOf(ctx).Passkey.BeginEnrollment(_hosted is null ? Environment.UserName : CallerOf(ctx).Name);
            return Results.Text($$"""{"publicKey":{{options.ToJson()}}}""", "application/json");
        });

        _app.MapPost("/owner/api/setup/complete", async (HttpContext ctx, CancellationToken ct) =>
        {
            var obj = await ReadObjectAsync(ctx, ct);
            if (!MayEnroll(ctx, obj)) return SetupExpired();
            OwnerPasskey.Credential added;
            try
            {
                added = await OwnerOf(ctx).Passkey.CompleteEnrollmentAsync(obj["credential"].Deserialize<AuthenticatorAttestationRawResponse>()!, ct);
            }
            catch (Exception ex) when (ex is Fido2VerificationException or InvalidOperationException or JsonException)
            {
                return Results.Json(new { ok = false, error = ex.Message }, statusCode: 400);
            }
            _setupCode = null;
            Audit(ctx, "passkey_enrolled", new { credential = added.Id });
            return Results.Json(new { ok = true });
        });

        _app.MapPost("/owner/api/challenge", BeginApprovalAsync);
        _app.MapPost("/owner/api/complete", CompleteApprovalAsync);
    }

    private void MapMoveEndpoints(OutgoingMoves moves)
    {
        async Task<IResult> TryAsync(HttpContext ctx, Func<OrgDeploymentRecord, Task> work)
        {
            if (ctx.Items[RecordItem] is not OrgDeploymentRecord record) return Results.NotFound(new { ok = false, error = "There is no such organization." });
            try { await work(record); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or HttpRequestException or TimeoutException)
            {
                return Results.Json(new { ok = false, code = "not_moved", error = ex.Message }, statusCode: 422);
            }
            return Results.Json(new { ok = true });
        }
        // With a second parameter, because a handler that takes only the context has its result thrown away.
        _app.MapPost("/v1/orgs/{orgId}/move", (HttpContext ctx, CancellationToken _) => TryAsync(ctx, async record =>
        {
            var (server, name) = MoveTarget(record, (await ReadObjectAsync(ctx, CancellationToken.None)).ToJsonString());
            await moves.StartAsync(record, server, name, CancellationToken.None);
        }));
        _app.MapDelete("/v1/orgs/{orgId}/move", (HttpContext ctx, CancellationToken _) => TryAsync(ctx, record => moves.CancelAsync(record, CancellationToken.None)));
    }

    private void MapHostedEndpoints(HostedAccess hosted)
    {
        hosted.MapEndpoints(_app);
        _app.MapPost(ChangePasskeyPath, async (HttpContext ctx, CancellationToken ct) =>
        {
            var kind = (await ReadObjectAsync(ctx, ct)).Text("kind");
            if (kind is not (OwnerPasskey.Add or OwnerPasskey.Replace)) return Results.Json(new { ok = false, error = "Choose add or replace." }, statusCode: 400);
            OwnerOf(ctx).Passkey.AllowChange(kind);
            return Results.Json(new { ok = true });
        });
        _app.MapGet("/owner/api/history", (HttpContext ctx) =>
        {
            var entries = OwnerOf(ctx).ReadAudit(200).OfType<JsonObject>().Reverse().ToList();
            // An app can be the first to come, and its token doesn't say what the person is called.
            if (_hosted is not null)
                foreach (var entry in entries)
                    if (entry.Text("name") is { } name && entry.Text("user")?.EndsWith($" {name}", StringComparison.Ordinal) == true) entry["name"] = CallerOf(ctx).Name;
            return Results.Json(new { entries }, Json);
        });
    }

    private async Task<IResult> BeginApprovalAsync(HttpContext ctx, CancellationToken ct)
    {
        var owner = OwnerOf(ctx);
        if (owner.Passkey.Current is not { } passkey) return Results.Json(new { ok = false, code = "setup_required", error = "Set up your passkey first." }, statusCode: 409);
        var obj = await ReadObjectAsync(ctx, ct);
        Ceremony ceremony;
        if (obj.Text("proposalId") is { } proposalId)
        {
            if (owner.Proposals.Find(proposalId) is not { Status: ChangeProposal.Pending } p)
                return Results.Json(new { ok = false, error = "This proposal is no longer waiting." }, statusCode: 409);
            // A proposal about this computer, such as running a program, has no organization to go out of date.
            var forOrg = p.OrgId.Length > 0;
            var current = forOrg ? await _registry.GetAsync(p.OrgId, ct) : null;
            if (forOrg && (current is null || current.Generation != p.Generation || current.Incarnation != p.Incarnation || p.Connections is null))
            {
                owner.Proposals.Close(p.Id, ChangeProposal.Stale);
                return Stale();
            }
            ceremony = new(p.Method, p.PathAndQuery, p.Body, forOrg ? p.Generation : null, p.Incarnation, p.Connections, p.Id, "");
        }
        else if (obj["action"] is JsonObject action)
        {
            // Kept only where nobody can read it, because it can contain a secret the owner just typed.
            var (method, path) = (action["method"]?.GetValue<string>() ?? "", action["path"]?.GetValue<string>() ?? "");
            if (path != ChangePasskeyPath && !path.StartsWith("/desktop/", StringComparison.Ordinal) || path.Contains("//", StringComparison.Ordinal) || path.Contains('\\') || path.Contains("..", StringComparison.Ordinal))
                return Results.Json(new { ok = false, error = "That can't be approved here." }, statusCode: 400);
            if (_hosted is not null) path = HostedAccess.Inside(owner, path);
            if (Classify(method, path.Split('/', StringSplitOptions.RemoveEmptyEntries)) != Access.Connection || path.EndsWith("/inspect", StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { ok = false, error = "That can't be approved here." }, statusCode: 400);
            ceremony = new(method, path, action["body"]?.ToJsonString() ?? "", null, null, null, null, "");
        }
        else if (obj["delivery"] is JsonObject choice)
        {
            var orgId = owner.Inside(choice.Text("orgId") ?? "");
            if (!OrgIdValidator.IsValid(orgId) || await _resolve(orgId, ct) is not { } org) return Results.NotFound(new { ok = false, code = "gone", error = "This organization isn't running here any more." });
            var (method, request, refusal) = await DelayedWork.RequestForAsync(org, choice, ct);
            if (request is null) return refusal!;
            // Tied to the organization as it is, because a new version could send the same work somewhere else.
            ceremony = new(method, request, "", org.Record.Generation, org.Record.Incarnation, ConnectionsAfter(org.Record, ""), null, "");
        }
        else
        {
            var orgId = owner.Inside(obj.Text("orgId") ?? "");
            var taskId = obj.Text("taskId") ?? "";
            if (obj["response"] is not JsonObject response) return Results.Json(new { ok = false, error = "Missing 'response'." }, statusCode: 400);
            var org = OrgIdValidator.IsValid(orgId) ? await _resolve(orgId, ct) : null;
            var task = org?.RoleTasks is { } inbox ? (await inbox.ListAsync(ct)).FirstOrDefault(t => t.TaskId == taskId) : null;
            if (task is null) return Results.NotFound(new { ok = false, error = "This request was already answered or expired." });
            var body = new JsonObject
            {
                ["response"] = response.DeepClone(),
                ["principal"] = _hosted is null ? passkey.OwnerName : CallerOf(ctx).Name,
                ["reason"] = obj["reason"]?.DeepClone(),
                ["boundHash"] = task.BoundHash
            }.ToJsonString();
            ceremony = new("POST", $"/v1/orgs/{Uri.EscapeDataString(orgId)}/role-tasks/{Uri.EscapeDataString(taskId)}/respond", body,
                null, org!.Record.Incarnation, null, null, "");
        }

        // What gets signed is a digest of the exact request, so a signature can't be moved to a different one.
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var statement = JsonSerializer.Serialize(new
        {
            v = 1, id, ceremony.Method, path = ceremony.PathAndQuery, bodySha256 = Sha256(ceremony.Body), ceremony.Generation, ceremony.Incarnation, ceremony.Connections
        }, Json);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(statement));
        owner.Store.Keep($"ceremony/{id}", ceremony with { Digest = Convert.ToHexStringLower(digest) }, CeremonyLifetime);
        var options = owner.Passkey.BeginAssertion(id, digest);
        return Results.Text($$"""{"ceremonyId":"{{id}}","publicKey":{{options.ToJson()}}}""", "application/json");
    }

    private async Task<IResult> CompleteApprovalAsync(HttpContext ctx, CancellationToken ct)
    {
        var obj = await ReadObjectAsync(ctx, ct);
        var owner = OwnerOf(ctx);
        var id = obj.Text("ceremonyId") ?? "";
        if (owner.Store.Take<Ceremony>($"ceremony/{id}") is not { } ceremony)
            return Results.Json(new { ok = false, error = "This approval request expired or was already used." }, statusCode: 409);
        OwnerPasskey.Credential signer;
        try
        {
            var response = obj["credential"].Deserialize<AuthenticatorAssertionRawResponse>()
                ?? throw new JsonException("Missing 'credential'.");
            signer = await owner.Passkey.VerifyAssertionAsync(id, response, ct);
        }
        catch (Exception ex) when (ex is Fido2VerificationException or InvalidOperationException or JsonException)
        {
            return Results.Json(new { ok = false, code = "not_verified", error = $"Your passkey could not be verified: {ex.Message}" }, statusCode: 403);
        }
        // One approval carries a proposal out, wherever else it was approved at the same time.
        var proposal = ceremony.ProposalId is null ? null : owner.Proposals.Find(ceremony.ProposalId);
        if (ceremony.ProposalId is not null && (proposal is null || !owner.Proposals.TryApply(ceremony.ProposalId)))
            return Results.Json(new { ok = false, error = "This proposal is no longer waiting." }, statusCode: 409);
        Audit(ctx, "approved", new
        {
            what = _hosted is null ? null : proposal?.Title, ceremony.Method, path = owner.Prefix.Length == 0 ? ceremony.PathAndQuery : ceremony.PathAndQuery.Replace(owner.Prefix, "", StringComparison.Ordinal),
            ceremony.ProposalId, digest = ceremony.Digest, credential = signer.Id, assertion = obj["credential"]
        });

        var grant = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _grants[grant] = new(CallerOf(ctx), ceremony.Method, ceremony.PathAndQuery, Sha256(ceremony.Body), ceremony.Generation, ceremony.Incarnation, ceremony.Connections);
        int status;
        string answer;
        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(ceremony.Method), $"{_self.BaseAddress!.GetLeftPart(UriPartial.Authority)}{ceremony.PathAndQuery}");
            request.Headers.Add(GrantHeader, grant);
            if (ceremony.Body.Length > 0) request.Content = new StringContent(ceremony.Body, Encoding.UTF8, "application/json");
            // Not tied to the browser: an approved action finishes even if the page closes.
            using var reply = await _self.SendAsync(request, CancellationToken.None);
            status = (int)reply.StatusCode;
            answer = await reply.Content.ReadAsStringAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            (status, answer) = (502, """{"error":"The server didn't answer itself. Check whether this happened before you ask again."}""");
        }
        finally { _grants.TryRemove(grant, out _); }

        var ok = status is >= 200 and < 300;
        if (ceremony.ProposalId is { } proposalId)
            owner.Proposals.Finish(proposalId, ok ? ChangeProposal.Applied : status == 409 ? ChangeProposal.Stale : ChangeProposal.Failed, ok ? null : answer);
        if (_hosted is not null) Audit(ctx, "carried_out", new { what = proposal?.Title, ceremony.ProposalId, digest = ceremony.Digest, result = ok ? "done" : $"failed ({status})" });
        JsonNode? result = null;
        try { result = JsonNode.Parse(answer); } catch (JsonException) { }
        return Results.Json(new { ok, result, code = ok ? null : (result as JsonObject)?.Text("code"), error = ok ? null : (result as JsonObject)?.Text("error") ?? $"The action failed (HTTP {status})." },
            Json, statusCode: ok ? 200 : status);
    }

    private static object DescribeProposal(ChangeProposal p) => new
    {
        p.Id, p.OrgId, p.Kind, p.Title, p.Points, p.CreatedAt, p.Status, p.Outcome, url = $"/owner/proposals/{p.Id}"
    };

    private static object DescribeTask(OrgDeploymentRecord org, DeferredRoleTaskRecord t) => new
    {
        org.OrgId, org.OrgName, draft = org.ToolMode != OrgDeploymentRecord.LiveMode, t.TaskId, t.RoleName, t.TaskName, t.Schema, t.ContextArgs,
        t.ActorName, t.ActorKey, t.RequestedAt, t.ExpiresAt, t.CorrelationId,
        url = $"/owner/tasks/{Uri.EscapeDataString(org.OrgId)}/{Uri.EscapeDataString(t.TaskId)}"
    };

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// A link the user can click from a chat app. On their own computer it signs their browser in for reading, then opens the
    /// page. From a server it is only an address: an AI app must not be able to hand out a session.
    /// </summary>
    public string Link(string next)
    {
        if (_hosted is not null) return _profile.Origin + HostedAccess.LocalPath(next);
        var expires = DateTimeOffset.UtcNow.Add(TicketLifetime).ToUnixTimeSeconds();
        return $"{_profile.Origin}/owner/open?ticket={expires}.{TicketMac(expires)}&next={Uri.EscapeDataString(next)}";
    }

    private string TicketMac(long expires) => Convert.ToHexStringLower(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(_profile.AgentToken), Encoding.UTF8.GetBytes($"aorg-ticket|{expires}")));

    private bool TicketValid(string ticket)
        => ticket.Split('.') is [var exp, var mac] && long.TryParse(exp, out var expires)
            && expires >= DateTimeOffset.UtcNow.ToUnixTimeSeconds() && FixedTimeEquals(mac, TicketMac(expires));

    /// <summary>
    /// The first passkey decides who can approve, so it takes more than being signed in: the code from the page this host
    /// opened, or having signed in with the provider just now. Any further one was already allowed with an existing passkey.
    /// </summary>
    private bool MayEnroll(HttpContext ctx, JsonObject obj) => _hosted is not null
        ? CallerOf(ctx) is { IsAgent: false } person && (person.JustSignedIn || person.Owner.Passkey.Current is not null)
        : _setupCode is { } expected && obj.Text("code") is { } code && FixedTimeEquals(code, expected);

    private IResult SetupExpired()
        => _hosted is not null ? Results.Json(new { ok = false, code = "sign_in", error = "Sign in again to set up your passkey.", signIn = HostedAccess.FreshSignIn("/owner/setup") }, statusCode: 403)
            : Results.Json(new { ok = false, error = "This setup page expired. Open an approval again to restart setup." }, statusCode: 403);

    /// <summary>Only this host's own code runs on a page where somebody decides, and no other site can frame it.</summary>
    internal static void ProtectPage(HttpContext ctx)
    {
        ctx.Response.Headers.ContentSecurityPolicy =
            "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        ctx.Response.Headers.CacheControl = "no-store";
    }

    private static IResult Asset(HttpContext ctx, string name, string contentType)
    {
        ProtectPage(ctx);
        return Results.Stream(typeof(OwnerGate).Assembly.GetManifestResourceStream($"Desktop.{name}")!, $"{contentType}; charset=utf-8");
    }

    private void Audit(HttpContext ctx, string action, object details)
    {
        var caller = CallerOf(ctx);
        var entry = new JsonObject { ["at"] = DateTimeOffset.UtcNow, ["action"] = action };
        if (_hosted is not null) (entry["user"], entry["name"], entry["through"]) = (caller.Identity, caller.Name, caller.Client is { } client ? $"client {client}" : "browser");
        foreach (var (key, value) in JsonSerializer.SerializeToNode(details, Json)!.AsObject())
            if (value is not null || _hosted is null) entry[key] = value?.DeepClone();
        caller.Owner.Audit(entry);
    }

    private static async Task<JsonObject> ReadObjectAsync(HttpContext ctx, CancellationToken ct)
    {
        try { return await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct) as JsonObject ?? []; }
        catch (JsonException) { return []; }
    }

    private static JsonObject ParseObject(string body)
        => ServerJsonHelpers.TryParseJsonObject(body, out var obj, out var error) ? obj! : throw new ArgumentException(error);

    private static Task Refuse(HttpContext ctx, int status, string code, string error)
        => Results.Json(new { ok = false, code, error }, statusCode: status).ExecuteAsync(ctx);

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static bool FixedTimeEquals(string a, string b)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
