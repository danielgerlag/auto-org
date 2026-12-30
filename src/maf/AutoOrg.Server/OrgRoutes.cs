using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>A running org, with what the endpoint groups need to serve it.</summary>
internal class ServedOrg
{
    /// <summary>What an API-mode caller addresses the org by. Hosts that serve a single org have none.</summary>
    public string? OrgId { get; init; }
    public required OrgFabricEngine Engine { get; init; }
    /// <summary>Verifies what callers sign for this org. Reads and changes are authorized by the host's own policy.</summary>
    public required ServerSecurityPolicy Security { get; init; }
    /// <summary>The durable ingress inbox, when `[ingress] inbox` is enabled.</summary>
    public IngressInbox? Inbox { get; init; }
    public RoleTaskChannels RoleTasks { get; init; } = new();
    /// <summary>Another replica may have changed the org since this one last looked.</summary>
    public bool HasReplicas { get; init; }

    /// <summary>The spec in force right now. Read it after the request body: an upgrade can finish during a slow upload.</summary>
    public OrgSpec Spec => Engine.ActiveBundle.Spec;

    /// <summary>Loads what other replicas wrote, before a page shows it.</summary>
    public Task RefreshAsync(CancellationToken ct) => HasReplicas ? Engine.RefreshActorStatesAsync(ct) : Task.CompletedTask;

    /// <summary>A response body, which starts with the org's id where the caller used one.</summary>
    public Dictionary<string, object?> Body(params (string Name, object? Value)[] fields)
    {
        var body = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (OrgId is not null) body["orgId"] = OrgId;
        foreach (var (name, value) in fields) body[name] = value;
        return body;
    }
}

/// <summary>Why a request addresses no org.</summary>
internal sealed record OrgRefusal(int Status, string Error)
{
    public IResult ToResult() => GuardedRoutes.Refused(Status, Error);
}

/// <summary>Finds the org that a request addresses, or says why there is none.</summary>
internal delegate ValueTask<(ServedOrg? Org, OrgRefusal? Refusal)> FindOrg(HttpContext ctx);

/// <summary>
/// Where one feature's routes go, whether the host serves a single org (`/v1/…`) or many (`/v1/orgs/{orgId}/…`).
/// Endpoint groups map through it, so each feature is written once.
/// </summary>
internal sealed record OrgRoutes(WebApplication App, ServerSecurityPolicy Security, string Prefix, FindOrg FindAsync)
{
    public const string SingleOrg = "/v1";
    public const string PerOrg = "/v1/orgs/{orgId}";

    public static OrgRoutes ForOne(WebApplication app, ServerSecurityPolicy security, ServedOrg org)
        => new(app, security, SingleOrg, _ => new((org, null)));

    public void MapRead(string route, Func<HttpContext, ServedOrg, Task<IResult>> handler, string method = "GET")
        => App.MapRead(Security, Prefix + route, ctx => WithOrgAsync(ctx, org => handler(ctx, org)), method);

    public void MapRead(string route, Func<HttpContext, ServedOrg, IResult> handler)
        => MapRead(route, (ctx, org) => Task.FromResult(handler(ctx, org)));

    public void MapAdmin(string method, string route, Func<HttpContext, ServedOrg, Task<IResult>> handler)
        => App.MapAdmin(Security, method, Prefix + route, ctx => WithOrgAsync(ctx, org => handler(ctx, org)));

    public async Task<IResult> WithOrgAsync(HttpContext ctx, Func<ServedOrg, Task<IResult>> handler)
    {
        var (org, refusal) = await FindAsync(ctx);
        return org is null ? refusal!.ToResult() : await handler(org);
    }
}
