using System.Diagnostics;
using System.Globalization;
using AutoOrg.Runtime.Maf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Visualizer;

public static class MissionHost
{
    public static IResult QueryFlights(HttpContext ctx, OrgFabricEngine engine)
    {
        var q = ctx.Request.Query;
        if (q.Count == 0)
            return Results.Json(engine.FlightLog);
        var corr = q["correlationId"].ToString();
        var actor = q["actor"].ToString();
        var kind = q["kind"].ToString();
        DateTimeOffset? since = DateTimeOffset.TryParse(q["since"].ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts) ? ts : null;
        int limit = int.TryParse(q["limit"].ToString(), CultureInfo.InvariantCulture, out var l) ? l : 200;
        int offset = int.TryParse(q["offset"].ToString(), CultureInfo.InvariantCulture, out var o) ? o : 0;
        var page = engine.QueryFlights(
            string.IsNullOrWhiteSpace(corr) ? null : corr,
            string.IsNullOrWhiteSpace(actor) ? null : actor,
            string.IsNullOrWhiteSpace(kind) ? null : kind,
            since,
            limit,
            offset);
        ctx.Response.Headers["X-Total-Count"] = page.Total.ToString(CultureInfo.InvariantCulture);
        return Results.Json(page.Items);
    }

    public static IResult QueryCorrelations(HttpContext ctx, OrgFabricEngine engine)
    {
        var q = ctx.Request.Query;
        var actor = q["actor"].ToString();
        var status = q["status"].ToString();
        var query = q["q"].ToString();
        var sort = q["sort"].ToString();
        long? minLatencyMs = long.TryParse(q["minLatencyMs"].ToString(), CultureInfo.InvariantCulture, out var m) ? m : null;
        int limit = int.TryParse(q["limit"].ToString(), CultureInfo.InvariantCulture, out var l) ? l : 50;
        int offset = int.TryParse(q["offset"].ToString(), CultureInfo.InvariantCulture, out var o) ? o : 0;
        var page = engine.QueryCorrelations(
            string.IsNullOrWhiteSpace(actor) ? null : actor,
            string.IsNullOrWhiteSpace(status) ? null : status,
            minLatencyMs,
            string.IsNullOrWhiteSpace(query) ? null : query,
            string.IsNullOrWhiteSpace(sort) ? null : sort,
            limit,
            offset);
        return Results.Json(page);
    }

    public static IResult QueryActorKeys(HttpContext ctx, OrgFabricEngine engine, string actor)
    {
        var q = ctx.Request.Query;
        var prefix = q["prefix"].ToString();
        int limit = int.TryParse(q["limit"].ToString(), CultureInfo.InvariantCulture, out var l) ? l : 50;
        int offset = int.TryParse(q["offset"].ToString(), CultureInfo.InvariantCulture, out var o) ? o : 0;
        return Results.Json(engine.QueryActorKeys(actor, string.IsNullOrWhiteSpace(prefix) ? null : prefix, limit, offset));
    }

    public static void Map(WebApplication app, string mode, string cluster, string? nodeId,
        string[] capabilities, Func<HttpContext, bool>? authorizeRead, string? loginPath, string runtime = "dotnet",
        Func<HttpContext, bool>? authorizeMutation = null)
        => MapWithPlugins(app, mode, cluster, nodeId, capabilities, authorizeRead, loginPath, null, runtime, authorizeMutation);

    public static void MapWithPlugins(WebApplication app, string mode, string cluster, string? nodeId,
        string[] capabilities, Func<HttpContext, bool>? authorizeRead, string? loginPath,
        Func<HttpContext, object?>? pluginReport, string runtime = "dotnet", Func<HttpContext, bool>? authorizeMutation = null)
    {
        var canRead = VisualizerAccess.OrDeny(authorizeRead);
        app.MapGet("/mission/discovery", (HttpContext ctx) =>
        {
            if (!canRead(ctx))
                return Unauthorized();

            ctx.Response.Headers.CacheControl = "no-store";
            using var process = Process.GetCurrentProcess();
            return Results.Json(new
            {
                protocolVersion = 1,
                plugins = pluginReport?.Invoke(ctx),
                runtime,
                mode,
                cluster,
                capabilities,
                requiresAdminAuthorization = authorizeMutation is not null && !authorizeMutation(ctx),
                node = nodeId is null ? null : new
                {
                    id = nodeId,
                    workingSetBytes = process.WorkingSet64,
                    uptimeSeconds = (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalSeconds,
                    cpuSeconds = process.TotalProcessorTime.TotalSeconds,
                    processors = Environment.ProcessorCount
                }
            });
        });

        app.MapGet("/mission/{file?}", (HttpContext ctx, string? file) =>
        {
            file ??= "index.html";
            if (!canRead(ctx))
            {
                if (file == "index.html" && loginPath is not null
                    && ctx.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
                    return Results.Redirect(loginPath + "?mission=1");
                return Unauthorized();
            }

            var contentType = file == "index.html" ? "text/html" : Path.GetExtension(file) switch
            {
                ".js" => "text/javascript",
                ".css" => "text/css",
                _ => null
            };
            if (contentType is null) return Results.NotFound();
            var stream = typeof(MissionHost).Assembly.GetManifestResourceStream($"Mission.{file}");
            return stream is null ? Results.NotFound() : Results.Stream(stream, $"{contentType}; charset=utf-8");
        });

        static IResult Unauthorized() => Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
    }
}
