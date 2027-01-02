using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>
/// What organizations on this computer can reach: an AI model, outside tools, and the secrets both need. Everything here is
/// typed or signed in to by the owner on the connections page; an AI app only gets links, names and states.
/// </summary>
internal sealed class DesktopConnections
{
    public const string Page = "/owner/connections";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly DesktopProfile _profile;
    private readonly HostOwner _owner;

    public DesktopConnections(DesktopProfile profile, HostOwner owner, ISecretStore secrets)
    {
        _profile = profile;
        _owner = owner;
        var testing = profile.Hosted?.Options.IsLocal ?? DesktopFiles.IsCustomHome;
        Secrets = new SecretVault(secrets, owner.Store, Redactor);
        Model = new ModelConnections(owner.Store, Secrets, profile.Origin, profile.Outbound, testing, profile.Plugins, profile.Hosted?.Options.Policy);
        Tools = new ToolConnections(owner.Store, Secrets, Redactor, profile.Origin, profile.Outbound) { ProgramsAllowed = profile.Hosted is null, SlowLocks = owner.SlowLocks };
        Spend = new SpendMeter(owner.Store, TimeProvider.System);
        Spend.RequireReadable();
    }

    public SecretRedactor Redactor { get; } = new();
    public SecretVault Secrets { get; }
    public ModelConnections Model { get; }
    public ToolConnections Tools { get; }
    public SpendMeter Spend { get; }

    // ---------------------------------------------------------------- what a mounted organization gets

    /// <summary>
    /// Changes when something an organization was mounted with is replaced, so it is mounted again with the new one. It says
    /// what is connected and not only since when: two changes can happen at the same moment.
    /// </summary>
    public string Stamp(OrgDeploymentRecord org, OrgSpec spec)
    {
        var parts = new List<string>();
        if (spec.Agents.Count + spec.Judges.Count > 0) parts.Add($"model {(Model.Current is { } model ? $"{model.ConnectedAt:O} {JsonSerializer.Serialize(model, Json)}" : "")}");
        if (!org.IsDraft) parts.AddRange(Secrets.UpdatedAt(DesktopProfile.SecretNames(org.BindingsToml)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key} {s.Value:O}"));
        return string.Join('\n', parts);
    }

    /// <summary>Masks the secrets this organization works with. None of them can change under a live organization without the owner.</summary>
    public SecretRedactor RedactorFor(OrgDeploymentRecord org) => Redactor.For(DesktopProfile.SecretNames(org.BindingsToml)
        .Concat(UsesModel(org) ? [ModelConnections.SecretName] : [])
        .Concat((OwnBindings(org)?.Services ?? []).Where(b => b.Url is not null).Select(b => ToolConnections.GrantName(b.Url!))).ToHashSet(StringComparer.Ordinal));

    /// <summary>The stamp, and who the organization is signed in as. A sign-in is looked up at each call, so replacing it needs no new mount.</summary>
    public string ApprovalStamp(OrgDeploymentRecord org, OrgSpec spec)
    {
        var own = OwnBindings(org);
        return string.Join('\n', Tools.List().Where(t => ToolConnections.IsUsedBy(t, own)).Select(t => $"{t.Name} {t.Target.DescribeFully()} {t.SignIn} {t.UpdatedAt:O}")
            .Prepend(Stamp(org with { ToolMode = OrgDeploymentRecord.LiveMode }, spec)));
    }

    /// <summary>Runs with every connection held as it is, on every replica.</summary>
    public async Task WhileUnchangedAsync(Func<Task> action, CancellationToken ct)
    {
        await using var turn = await _owner.Store.LockAsync("connections", ct).ConfigureAwait(false);
        await action().ConfigureAwait(false);
    }

    /// <summary>
    /// Makes a change that was allowed earlier. Signing in or checking a key takes time, and an organization that uses the
    /// connection can go live meanwhile; then the change needs the owner after all.
    /// </summary>
    private Task ChangeAsync(string kind, string name, bool approved, Action change) => WhileUnchangedAsync(async () =>
    {
        if (!approved && await UsersAsync(kind, name, CancellationToken.None).ConfigureAwait(false) is { Count: > 0 } users)
            throw new InvalidOperationException($"{string.Join(", ", users)} went live and uses this, so changing it needs your passkey. Start again.");
        change();
    }, CancellationToken.None);

    public List<IOrgToolAdapter> LiveTools(OrgDeploymentRecord org, IEnumerable<IOrgToolAdapter> tools, OrgRuntimeConfig config) => tools.Select(tool =>
    {
        var binding = config.ToolBindings?.GetValueOrDefault(tool.ToolName);
        // One client for MCP servers at a web address, whether or not they need signing in, so connecting and using agree.
        if (binding is { UsesSandbox: false, Url.Length: > 0 } && binding.Backend.Equals("mcp", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(binding.Transport, "stdio", StringComparison.OrdinalIgnoreCase))
        {
            (tool as IDisposable)?.Dispose();
            tool = Tools.Adapter(tool.ToolName, binding);
        }
        return (IOrgToolAdapter)new RedactedTool(tool, RedactorFor(org));
    }).ToList();

    public IOrgExternDispatcher? LiveExterns(OrgDeploymentRecord org, IOrgExternDispatcher? externs) => externs is null ? null : new RedactedExterns(externs, RedactorFor(org));

    /// <summary>The services on a hosted server that connect only to the public internet, with a key that somebody gave.</summary>
    private IEnumerable<IOrgModelDriver> AvailableDrivers(OrgRuntimeConfig config)
    {
        if (_profile.Hosted is null) return OrgModelDriverRegistry.CreateAll(config);
        var http = _profile.Outbound.Create(TimeSpan.FromMinutes(10));
        return _profile.Hosted.Options.Policy.Models.Select(name => ServerPlugins.Model<IModelConnectionProvider>(name, _profile.Plugins).Create(config, http));
    }

    public IReadOnlyList<IOrgModelDriver> Drivers(OrgDeploymentRecord org, OrgRuntimeConfig config) =>
    [
        Model.Unconnected(_profile.Origin + Page),
        .. AvailableDrivers(config).Select(d => new MeteredModelDriver(d, Spend, Model, RedactorFor(org), org.OrgId, org.InboxScope, org.IsDraft, config, OwnBindings(org)?.Providers))
    ];

    // ---------------------------------------------------------------- facts for people

    private OrgBindingsConfig? OwnBindings(OrgDeploymentRecord org) => string.IsNullOrWhiteSpace(org.BindingsToml) ? null : _profile.ParseDeployedBindings(org.BindingsToml);

    private string? ModelProblem(OrgDeploymentRecord org, OrgSpec spec, bool live)
        => Model.ProblemFor(spec, OrgRuntimeConfig.FromParsed(_profile.EffectiveBindings(org with { ToolMode = live ? OrgDeploymentRecord.LiveMode : org.ToolMode }, spec), spec, null));

    private IEnumerable<ToolConnection> NeedingSignIn(OrgBindingsConfig? own)
        => Tools.List().Where(t => t.Status != ToolConnection.Connected && ToolConnections.IsUsedBy(t, own));

    /// <summary>Why an organization's connections aren't ready for real work, or null when they are.</summary>
    public string? LiveProblem(OrgDeploymentRecord org, OrgSpec spec)
        => NeedingSignIn(OwnBindings(org)).Select(t => t.Name).ToList() is { Count: > 0 } waiting
            ? $"sign in to {string.Join(", ", waiting)} first, on the connections page"
            : EventSubscriptions.LiveProblem(OwnBindings(org), Tools) ?? ModelProblem(org, spec, live: true);

    /// <summary>What it listens to, for the owner to read before it starts.</summary>
    public IEnumerable<ProposalPoint> EventPoints(string? bindingsToml, OrgSpec spec)
        => EventSubscriptions.Points(spec, string.IsNullOrWhiteSpace(bindingsToml) ? null : _profile.ParseDeployedBindings(bindingsToml), Tools);

    public IEnumerable<ProposalPoint> LivePoints(OrgDeploymentRecord org, OrgSpec spec)
    {
        var own = OwnBindings(org);
        foreach (var point in EventPoints(org.BindingsToml, spec)) yield return point;
        if (Tools.List().Where(t => t.SignIn && ToolConnections.IsUsedBy(t, own)).Select(t => t.Name).ToList() is { Count: > 0 } signedIn)
            yield return new("warning", $"It acts as you in: {string.Join(", ", signedIn)}.");
        if (spec.Agents.Count + spec.Judges.Count == 0) yield break;
        var model = Model.ServesOrg(spec, own) && Model.Current is { } current ? $" with {current.Label} ({current.AgentModel})" : "";
        yield return new("info", $"It can spend up to {SpendMeter.Money(Spend.LimitFor(org.OrgId, org.InboxScope))} a day on AI{model}.");
    }

    /// <summary>The state of an organization's AI and tools, for `show_org`.</summary>
    public async Task<object> DescribeAsync(OrgDeploymentRecord org, OrgSpec spec, CancellationToken ct)
    {
        var spend = spec.Agents.Count + spec.Judges.Count == 0 ? null : Spend.For(org.OrgId, org.InboxScope, org.IsDraft);
        return new
        {
            modelProblem = ModelProblem(org, spec, live: !org.IsDraft),
            spend = spend is null ? null : new { spend.TodayUsd, spend.DailyUsd, spend.Reached, spend.ResetsAt, note = await PriceNoteAsync(org, spec, ct) },
            reconnect = NeedingSignIn(OwnBindings(org)).Select(t => t.Name)
        };
    }

    private async Task<string?> PriceNoteAsync(OrgDeploymentRecord org, OrgSpec spec, CancellationToken ct)
    {
        var config = OrgRuntimeConfig.FromParsed(_profile.EffectiveBindings(org, spec), spec, null);
        var used = spec.Agents.Select(a => config.TryResolveModelTier(a.ModelTier, out var tier) ? (tier.Provider, tier.Deployment) : default)
            .Concat(spec.Judges.Select(j => config.TryResolveDecisionTier(j.DecisionTier, out var tier) ? (tier.Provider, tier.Deployment) : default))
            .Where(t => t.Provider is not null && t.Provider != UnconnectedModelDriver.Provider).Distinct();
        var unknown = new List<string>();
        foreach (var (provider, model) in used)
            if (!(await Model.Prices.ForAsync(provider, model, 0, 0, ct, OwnBindings(org)?.Providers.GetValueOrDefault(provider))).Known) unknown.Add(model);
        return unknown.Count == 0 ? null
            : $"The price of {string.Join(", ", unknown)} isn't known, so it is counted at ${ModelPrices.Assumed.Input} per million tokens read and ${ModelPrices.Assumed.Output} per million written. The real cost is probably lower.";
    }

    // ---------------------------------------------------------------- who may change what

    private async Task<List<OrgDeploymentRecord>> LiveOrgsAsync(CancellationToken ct) => (await _owner.OrgsAsync(ct)).Where(o => !o.IsDraft).ToList();

    private static List<string> Users(IEnumerable<OrgDeploymentRecord> orgs, Func<OrgDeploymentRecord, bool> uses) => orgs.Where(uses).Select(o => o.OrgName).ToList();

    private bool UsesModel(OrgDeploymentRecord org) => Model.ServesOrg(AorgParser.Parse(org.RawAorgSource), OwnBindings(org));

    private async Task<List<string>> UsersAsync(string kind, string name, CancellationToken ct)
    {
        var live = await LiveOrgsAsync(ct);
        return kind switch
        {
            "secrets" => Users(live, o => DesktopProfile.SecretNames(o.BindingsToml).Contains(name)),
            "model" => Users(live, UsesModel),
            _ => Tools.Find(name) is { } tool ? Users(live, o => ToolConnections.IsUsedBy(tool, OwnBindings(o))) : []
        };
    }

    /// <summary>
    /// Why a change needs the owner's passkey, or null when it doesn't: it reaches a live organization, or lets one spend
    /// more. Drafts call real models too, so raising a limit always asks.
    /// </summary>
    public async Task<string?> NeedsOwnerAsync(string method, string[] segs, string body, CancellationToken ct)
    {
        switch (segs)
        {
            case ["desktop", "orgs", var orgId, "spend"]:
                if ((await _owner.OrgsAsync(ct)).FirstOrDefault(o => o.OrgId == orgId) is not { } org || ReadLimit(body) is not { } next) return null;
                return next > Spend.LimitFor(orgId, org.InboxScope) ? "Raising a spending limit needs your passkey." : null;
            // Decided where the state changes, because it can reach its limit at any moment.
            case ["desktop", "orgs", _, "events", _, "resume"]:
                return null;
            case ["desktop", var kind, .. var rest]:
                // Removing something in use is refused outright, so it never needs a signature.
                if (HttpMethods.IsDelete(method)) return null;
                return await UsersAsync(kind, rest.FirstOrDefault() ?? "", ct) is { Count: > 0 } users ? $"This changes {string.Join(", ", users)}, which is live." : null;
            default:
                return "This needs your passkey.";
        }
    }

    /// <summary>The owner's approval an inspection needs: running a program, or sending a stored secret somewhere. Null when it needs none.</summary>
    public (string Title, List<ProposalPoint> Points)? InspectionConsent(string body)
    {
        var target = Tools.Validate(Read<ToolTarget>(body));
        Tools.RequireFree(target);
        var secrets = target.Secrets();
        if (target.Url is not null && secrets.Count == 0) return null;
        if (secrets.Where(s => Secrets.UpdatedAt(s) is null).ToList() is { Count: > 0 } missing)
            throw new ArgumentException($"The owner has to store {string.Join(", ", missing)} on the connections page first.");
        var points = new List<ProposalPoint>();
        if (target.Url is null)
        {
            points.Add(new("danger", "Runs this program on your computer, to ask what it can do. Approve it only if you know where it comes from.", target.DescribeFully()));
            points.Add(new("warning", "It runs as you: it can read your files and use your network."));
        }
        if (secrets.Count > 0) points.Add(new("danger", $"Gives it these stored secrets: {string.Join(", ", secrets)}.", target.Url is null ? null : target.DescribeFully()));
        return ($"Connect the tool {target.Name}", points);
    }

    /// <summary>The approval for connecting something, including what is read right after it.</summary>
    public (string Title, List<ProposalPoint> Points)? FirstConsent(string body)
    {
        if (InspectionConsent(body) is not var (title, points)) return null;
        var asked = Read<JsonObject>(body);
        if (asked.Text("listenTo") is { } wanted)
            points.Add(new("danger", $"Then reads {wanted} once, to learn what its results look like. Whether it only reads isn't known yet. Your AI app is told the names in them, not the values.",
                (asked["listenWith"] as JsonObject)?.ToJsonString()));
        return (title, points);
    }

    /// <summary>What an AI app asked about an event. All of it was published by the service, so nothing is read and nobody is asked.</summary>
    private object? LookAtEvent(string body)
    {
        var asked = Read<JsonObject>(body);
        if (asked.Text("listenTo") is not { } wanted || Tools.Find(asked.Text("name") ?? "")?.Events.FirstOrDefault(e => e.Name == wanted) is not { } told) return null;
        var accepts = told.InputSchema is { } schema ? JsonSerializer.Serialize(schema) : "{}";
        return new { reads = told.Name, told = true, description = told.Description, byItself = told.Pushes || told.Polls, shape = McpEvents.Shape(told), accepts = accepts.Length <= ToolConnections.MaxSchemaLength ? accepts : accepts[..ToolConnections.MaxSchemaLength] + "…" };
    }

    /// <summary>What an AI app asked to look at, to listen to it: one of the connected tool's operations, or a resource.</summary>
    private sealed record Look(ToolConnection Connection, string? Tool, string? Resource, JsonObject? With)
    {
        public string Key => ToolConnections.ShapeKey(Tool ?? Resource!, With);
    }

    private Look? LookAt(string body)
    {
        var asked = Read<JsonObject>(body);
        if (asked.Text("listenTo") is not { } wanted || Tools.Find(asked.Text("name") ?? "") is not { Status: ToolConnection.Connected, Catalog: { } catalog } connection) return null;
        if (connection.Events.Any(e => e.Name == wanted)) return null;
        var tool = catalog.Tools.Any(t => t.Name == wanted) ? wanted : null;
        if (tool is null && !wanted.Contains(':'))
            throw new ArgumentException($"{connection.Name} has no operation '{wanted}'. It has: {string.Join(", ", connection.Events.Select(e => e.Name).Concat(catalog.Tools.Select(t => t.Name)).Concat(connection.Resources.Select(r => r.Uri)))}.");
        return new(connection, tool, tool is null ? wanted : null, tool is null ? null : asked["listenWith"] as JsonObject);
    }

    /// <summary>
    /// The approval that reading something once needs, or null: it is known already, or it can't do anything but read as far as
    /// the service says. Starting a program or sending a stored secret again always asks.
    /// </summary>
    public (string Title, List<ProposalPoint> Points)? LookConsent(string body)
    {
        if (LookAt(body) is not { } look || look.Connection.Shapes.ContainsKey(look.Key)) return null;
        var labelled = look.Tool is null || look.Connection.Catalog!.Tools.First(t => t.Name == look.Tool).Annotations?.ReadOnlyHint == true;
        if (labelled && InspectionConsent(body) is null) return null;
        var points = InspectionConsent(body)?.Points ?? [];
        points.Insert(0, new(labelled ? "warning" : "danger", $"Reads {look.Tool ?? look.Resource} once, to learn what its results look like. Your AI app is told the names in them, not the values."
            + (labelled ? "" : $" The service doesn't say that {look.Tool} only reads."), look.With?.ToJsonString()));
        return ($"Look at {look.Tool ?? look.Resource} of {look.Connection.Name}", points);
    }

    private async Task<object?> LookAsync(string body, bool approved, CancellationToken ct)
    {
        if (LookAtEvent(body) is { } told) return told;
        if (LookAt(body) is not { } look) return null;
        if (look.Connection.Shapes.TryGetValue(look.Key, out var known)) return new { reads = look.Tool ?? look.Resource, resource = look.Tool is null, shape = known };
        if (!approved && LookConsent(body) is not null) return new { reads = look.Tool ?? look.Resource, resource = look.Tool is null, askAgain = true };
        return new { reads = look.Tool ?? look.Resource, resource = look.Tool is null, shape = await Tools.LearnShapeAsync(look.Connection, look.Tool, look.Resource, look.With, ct) };
    }

    /// <summary>True when the owner already approved this exact tool and it answered.</summary>
    public bool IsInspected(string body) => Read<ToolTarget>(body) is var asked && Tools.Find(asked.Name) is { Status: ToolConnection.Connected, Catalog: not null } known
        && known.Target.SameAs(Tools.Validate(asked));

    // ---------------------------------------------------------------- endpoints

    private async Task RemountAsync(Func<string, CancellationToken, Task<DesktopOrg?>> resolve)
    {
        var orgs = await _owner.OrgsAsync(CancellationToken.None);
        // Other replicas run them too. Until they notice, their work would go on with what was connected before.
        try { await _profile.Registry.AnnounceAsync(orgs.Select(o => o.OrgId).ToList(), CancellationToken.None); }
        catch (Exception ex) { Console.Error.WriteLine($"[aorg-server] could not tell the other replicas: {ex.Message}"); }
        foreach (var org in orgs)
            try { await resolve(org.OrgId, CancellationToken.None); }
            catch (Exception ex) { Console.Error.WriteLine($"[aorg-server] could not restart {org.OrgId} with its new connection: {Redactor.Redact(ex.Message)}"); }
    }

    /// <param name="of">Whose connections a request is about.</param>
    public static void Map(WebApplication app, Func<HttpContext, HostOwner> of, Func<string, CancellationToken, Task<DesktopOrg?>> resolve, Func<string, string> link,
        Func<HttpContext, bool> approved, Action<HttpContext, string, string?> audit)
    {
        string PageLink() => link(Page);

        async Task<IResult> TryAsync(HttpContext ctx, Func<DesktopConnections, Task<IResult>> work)
        {
            var mine = of(ctx).Connections;
            try { return await work(mine); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException or OrgBindingsValidationException or IOException or TimeoutException)
            {
                return Results.Json(new { ok = false, code = ex is ReconnectException ? "reconnect" : "invalid", error = mine.Redactor.Redact(ex.Message), connectionsUrl = PageLink() }, statusCode: 422);
            }
        }

        IResult InUse(IReadOnlyList<string> users) => Results.Json(new
        {
            ok = false, code = "in_use", error = $"{string.Join(", ", users)} is live and uses this. Return it to draft or connect something else first."
        }, statusCode: 409);

        app.MapGet("/desktop/connections", async (HttpContext ctx, CancellationToken ct) =>
        {
            var mine = of(ctx).Connections;
            var known = (await of(ctx).OrgsAsync(ct)).Select(o => (Org: o, Spec: AorgParser.Parse(o.RawAorgSource), Own: mine.OwnBindings(o))).ToList();
            var spending = new List<object>();
            foreach (var (org, spec, _) in known.Where(k => k.Spec.Agents.Count + k.Spec.Judges.Count > 0))
                spending.Add(new { org.OrgId, org.OrgName, live = !org.IsDraft, status = mine.Spend.For(org.OrgId, org.InboxScope, org.IsDraft), note = await mine.PriceNoteAsync(org, spec, ct) });
            return Results.Json(new
            {
                keyForms = mine.Model.KeyForms, mine.Model.OffersOpenRouter,
                model = mine.Model.Current is { } m ? new { m.Kind, m.Label, m.AgentModel, m.JudgeModel, m.ConnectedAt, problem = mine.Model.Problem } : null,
                store = new { mine.Secrets.Store.Description, mine.Secrets.Store.Warning },
                secrets = mine.Secrets.List().Select(s => new { s.Name, s.UpdatedAt, usedBy = known.Where(k => DesktopProfile.SecretNames(k.Org.BindingsToml).Contains(s.Name)).Select(k => k.Org.OrgName) }),
                tools = mine.Tools.List().Select(t => new
                {
                    t.Name, target = t.Target.Describe(), remote = t.Target.Url is not null, t.Status, t.SignIn, t.Problem, t.UpdatedAt,
                    operations = t.Catalog?.Tools.Select(o => new { o.Name, readOnly = o.Annotations?.ReadOnlyHint == true }),
                    usedBy = known.Where(k => ToolConnections.IsUsedBy(t, k.Own)).Select(k => k.Org.OrgName)
                }),
                spending,
                events = known.Select(k => new { k.Org.OrgId, k.Org.OrgName, events = mine._profile.Events?.Describe(k.Org) ?? [] }).Where(o => o.events.Count > 0)
            }, Json);
        });

        app.MapPut("/desktop/secrets/{name}", (string name, HttpContext ctx, CancellationToken ct) => TryAsync(ctx, async mine =>
        {
            var value = (await ReadAsync<JsonObject>(ctx, ct))["value"]?.GetValue<string>() ?? "";
            SecretVault.Validate(name, value);
            var replaced = mine.Secrets.UpdatedAt(name) is not null;
            await mine.ChangeAsync("secrets", name, approved(ctx), () => mine.Secrets.Set(name, value));
            audit(ctx, replaced ? "secret_replaced" : "secret_added", name);
            await mine.RemountAsync(resolve);
            return Results.Json(new { ok = true, warning = mine.Secrets.Store.Warning });
        }));

        app.MapDelete("/desktop/secrets/{name}", (string name, HttpContext ctx, CancellationToken ct) => TryAsync(ctx, async mine =>
        {
            SecretVault.Validate(name, null);
            if (await mine.UsersAsync("secrets", name, ct) is { Count: > 0 } users) return InUse(users);
            await mine.ChangeAsync("secrets", name, false, () => { if (mine.Secrets.Remove(name)) audit(ctx, "secret_removed", name); });
            return Results.Json(new { ok = true });
        }));

        app.MapPost("/desktop/model", (HttpContext ctx, CancellationToken ct) => TryAsync(ctx, async mine =>
        {
            var request = await ReadAsync<ModelConnectionRequest>(ctx, ct);
            if (request.Provider == ModelConnections.OpenRouter) return Results.Json(new { ok = true, url = mine.Model.BeginOpenRouter(request, approved(ctx)) });
            await mine.Model.ConnectAsync(request, save => mine.ChangeAsync("model", "", approved(ctx), save), ct);
            audit(ctx, "model_connected", mine.Model.Current!.Label);
            await mine.RemountAsync(resolve);
            return Results.Json(new { ok = true });
        }));

        app.MapDelete("/desktop/model", (HttpContext ctx, CancellationToken ct) => TryAsync(ctx, async mine =>
        {
            if (await mine.UsersAsync("model", "", ct) is { Count: > 0 } users) return InUse(users);
            await mine.ChangeAsync("model", "", false, mine.Model.Disconnect);
            audit(ctx, "model_disconnected", null);
            await mine.RemountAsync(resolve);
            return Results.Json(new { ok = true });
        }));

        app.MapPut("/desktop/orgs/{orgId}/spend", (string orgId, HttpContext ctx, CancellationToken ct) => TryAsync(ctx, async mine =>
        {
            if ((await of(ctx).OrgsAsync(ct)).FirstOrDefault(o => o.OrgId == orgId) is not { } org) throw new ArgumentException($"There is no organization '{orgId}'.");
            using var reader = new StreamReader(ctx.Request.Body);
            if (ReadLimit(await reader.ReadToEndAsync(ct)) is not { } limit) throw new ArgumentException($"Give an amount in US dollars from 0 to {SpendMeter.MaxDailyUsd:0}.");
            mine.Spend.SetLimit(orgId, org.InboxScope, limit);
            audit(ctx, "spend_limit_set", $"{orgId} {limit}");
            return Results.Json(new { ok = true, status = mine.Spend.For(orgId, org.InboxScope, org.IsDraft) }, Json);
        }));

        app.MapPost("/desktop/tools/inspect", (HttpContext ctx, CancellationToken ct) => TryAsync(ctx, async mine =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync(ct);
            var target = mine.Tools.Validate(Read<ToolTarget>(body));
            // Only an approved request may run a program again; anyone may read what it answered last time.
            var again = mine.InspectionConsent(body) is null || approved(ctx);
            var tool = again ? await mine.Tools.InspectAsync(target, ct) : mine.Tools.Find(target.Name)!;
            if (again) audit(ctx, "tool_connected", target.Name);
            if (tool.Catalog is not { } catalog)
                return Results.Json(new { ok = true, tool.Status, tool.Name, connectionsUrl = link($"{Page}?tool={Uri.EscapeDataString(tool.Name)}") });
            var listen = await mine.LookAsync(body, approved(ctx), ct);
            if (catalog.Tools.Count == 0)
                return Results.Json(new { ok = true, tool.Status, tool.Name, offered = 0, operations = Array.Empty<object>(), tool.Resources, events = tool.Events.Select(e => e.Name), listen, connectionsUrl = PageLink() }, Json);
            var include = Read<JsonObject>(body)["operations"]?.Deserialize<List<string>>(Json);
            var made = McpAorgGenerator.Generate(catalog, target.ToBinding(), new McpImportOptions(target.Name, Snippet: true,
                DefaultEffect: EffectKind.ExternalIrreversible, Include: include));
            return Results.Json(new
            {
                ok = true, tool.Status, tool.Name, aorg = made.AorgSource, bindings = made.BindingsToml, offered = made.TotalServerTools,
                operations = made.Tools.SelectMany(t => t.Ops.Select(o => new { tool = t.Name, name = o.AorgName, effect = McpAorgGenerator.FormatEffect(t.Effect) })),
                tool.Resources, events = tool.Events.Select(e => e.Name), listen, connectionsUrl = PageLink()
            }, Json);
        }));

        app.MapPost("/desktop/tools/{name}/sign-in", (string name, HttpContext ctx, CancellationToken ct) => TryAsync(ctx, async mine =>
        {
            var body = await ReadAsync<JsonObject>(ctx, ct);
            return Results.Json(new { ok = true, url = await mine.Tools.BeginSignInAsync(name, body["clientId"]?.GetValue<string>(), body["clientSecret"]?.GetValue<string>(), approved(ctx), (signedIn, save) => mine.ChangeAsync("tools", name, signedIn, save), ct) });
        }));

        app.MapDelete("/desktop/tools/{name}", (string name, HttpContext ctx, CancellationToken ct) => TryAsync(ctx, async mine =>
        {
            IResult? answer = null;
            await mine.WhileUnchangedAsync(async () =>
            {
                if (await mine.UsersAsync("tools", name, ct) is { Count: > 0 } users) answer = InUse(users);
                else await mine.Tools.RemoveAsync(name);
            }, ct);
            if (answer is null) audit(ctx, "tool_removed", name);
            return answer ?? Results.Json(new { ok = true });
        }));

        // Where sign-in pages send the browser back to. They answer only to a random, single-use state started here.
        app.MapGet(ModelConnections.CallbackPath, async (string? code, string? state, string? error, HttpContext ctx, CancellationToken ct) =>
        {
            var mine = of(ctx).Connections;
            var outcome = await mine.Model.CompleteOpenRouterAsync(code, state, error, (signedIn, save) => mine.ChangeAsync("model", "", signedIn, save), ct);
            if (outcome == "connected")
            {
                audit(ctx, "model_connected", mine.Model.Current!.Label);
                await mine.RemountAsync(resolve);
            }
            return Results.LocalRedirect($"{Page}#model-{outcome}");
        });
        app.MapGet(ToolConnections.CallbackPath, async (string? code, string? state, string? iss, string? error, HttpContext ctx, CancellationToken ct) =>
        {
            var mine = of(ctx).Connections;
            var outcome = await mine.Tools.CompleteSignInAsync(code, state, iss, error, async name => (await mine.UsersAsync("tools", name, ct)).Count > 0, ct);
            if (outcome == "connected") audit(ctx, "tool_signed_in", null);
            return Results.LocalRedirect($"{Page}#tool-{outcome}");
        });
    }

    private static decimal? ReadLimit(string body)
    {
        try
        {
            return JsonNode.Parse(body)?["dailyUsd"] is JsonValue value && value.TryGetValue<decimal>(out var usd) && usd is >= 0 and <= SpendMeter.MaxDailyUsd ? usd : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    private static T Read<T>(string body) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(body, Json) ?? throw new ArgumentException("Send a JSON object."); }
        catch (JsonException) { throw new ArgumentException("The request isn't valid."); }
    }

    private static async Task<T> ReadAsync<T>(HttpContext ctx, CancellationToken ct) where T : class
    {
        using var reader = new StreamReader(ctx.Request.Body);
        return Read<T>(await reader.ReadToEndAsync(ct));
    }
}
