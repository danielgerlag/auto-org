using AutoOrg.Runtime.Maf;
using AutoOrg.Visualizer;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>Shared memory: what it holds, and promoting or discarding what waits for a curator.</summary>
internal static class MemoryHttp
{
    /// <param name="allowSession">Lets a browser that signed in with the admin key curate, which the appliance's pages do.</param>
    public static void MapEndpoints(OrgRoutes routes, bool allowSession)
    {
        routes.MapRead("/memories/{storeName}", (ctx, org) =>
            Missing(ctx, org, out var store) ?? Results.Json(OrgFabricEngine.MemorySnapshot(org.Engine.Memory, store, org.OrgId)));

        routes.App.MapAdmin(routes.Security, "POST", routes.Prefix + "/memories/{storeName}/curate", async ctx =>
        {
            var rawBody = await ctx.ReadBodyAsync();
            return await routes.WithOrgAsync(ctx, org => Task.FromResult(Curate(ctx, org, rawBody)));
        }, allowSession);
    }

    private static IResult Curate(HttpContext ctx, ServedOrg org, string rawBody)
    {
        if (Missing(ctx, org, out var store) is { } missing) return missing;
        if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var body, out var parseError))
            return GuardedRoutes.Refused(StatusCodes.Status400BadRequest, parseError);

        var action = (body!["action"]?.GetValue<string>() ?? "promote").ToLowerInvariant();
        if (MemoryCuration.Apply(org.Engine.Memory, store, "ServerCurator", body, action, out var promoted) is { } error)
            return error;
        org.Engine.BroadcastMemorySnapshot(store, "curator");
        return Results.Json(org.Body(("ok", true), ("storeName", store), ("action", action), ("promoted", promoted)));
    }

    private static IResult? Missing(HttpContext ctx, ServedOrg org, out string store)
    {
        var name = store = ctx.RouteValue("storeName");
        return org.Spec.Memories.Any(m => m.Name == name) ? null : Results.NotFound(new { error = $"Unknown memory store '{name}'." });
    }
}
