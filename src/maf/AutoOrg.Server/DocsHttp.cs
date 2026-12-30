using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>The OpenAPI document of an org or of the control plane, and a page to try it.</summary>
internal static class DocsHttp
{
    private const string Json = "application/json; charset=utf-8", Html = "text/html; charset=utf-8";

    /// <param name="prefix">Where the two routes go, which on a host with a single org is the root.</param>
    public static void MapOrg(OrgRoutes routes, string prefix, AutoOrgServerOptions options, bool isOrleans = false)
    {
        routes.App.MapRead(routes.Security, $"{prefix}/openapi.json", ctx => routes.WithOrgAsync(ctx, org => Task.FromResult(Results.Content(
            ServerOpenApi.BuildApplianceJson(org.Spec, org.Engine.ActiveBundle, options, isOrleans, orgIdPrefix: org.OrgId, inboxEnabled: org.Inbox is not null), Json))));

        routes.App.MapRead(routes.Security, $"{prefix}/docs", ctx => routes.WithOrgAsync(ctx, org => Task.FromResult(Results.Content(
            ServerOpenApi.BuildDocsHtml(
                $"aorg-server{(isOrleans ? " (Orleans)" : "")} — {org.Spec.Name}{(org.OrgId is null ? "" : $" ({org.OrgId})")}",
                org.OrgId is null ? "/openapi.json" : $"/v1/orgs/{Uri.EscapeDataString(org.OrgId)}/openapi.json"), Html))));
    }

    public static void MapControlPlane(WebApplication app, ServerSecurityPolicy security, AutoOrgServerOptions options, IOrgRegistryStore registry)
    {
        app.MapRead(security, "/openapi.json", async ctx =>
            Results.Content(ServerOpenApi.BuildControlPlaneJson(options, await registry.ListAsync(ctx.RequestAborted)), Json));
        app.MapRead(security, "/docs", _ => Task.FromResult(
            Results.Content(ServerOpenApi.BuildDocsHtml("aorg-server — Multi-Org Control Plane", "/openapi.json"), Html)));
    }
}
