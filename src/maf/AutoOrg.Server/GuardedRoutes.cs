using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>The checks, refusals and body reading that routes share. The credential is always checked before anything else.</summary>
internal static class GuardedRoutes
{
    /// <summary>A route for callers with the read credential.</summary>
    public static void MapRead(this WebApplication app, ServerSecurityPolicy security, string route, Func<HttpContext, Task<IResult>> handler, string method = "GET")
        => app.MapMethods(route, [method], async (HttpContext ctx) => security.AuthorizeRead(ctx) ? await handler(ctx) : Unauthorized());

    /// <summary>A route for callers with the admin credential.</summary>
    /// <param name="allowSession">Also accepts the cookie of a browser that signed in with the admin key.</param>
    public static void MapAdmin(this WebApplication app, ServerSecurityPolicy security, string method, string route,
        Func<HttpContext, Task<IResult>> handler, bool allowSession = false)
        => app.MapMethods(route, [method], async (HttpContext ctx) => security.AuthorizeAdmin(ctx, allowSession)
            ? await handler(ctx)
            : Refused(StatusCodes.Status401Unauthorized, ServerSecurityPolicy.AdminUnauthorizedError));

    /// <summary>A page for browsers. One that is not signed in is sent to the login page, if there is one.</summary>
    public static void MapPage(this WebApplication app, ServerSecurityPolicy security, string route, Func<IResult> page)
        => app.MapGet(route, (HttpContext ctx) =>
        {
            if (security.AuthorizeRead(ctx)) return page();
            return security.HasAdminApiKey && ctx.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase)
                ? Results.Redirect("/ui/login")
                : Unauthorized();
        });

    public static IResult Refused(int status, string error) => Results.Json(new { ok = false, error }, statusCode: status);

    private static IResult Unauthorized() => Refused(StatusCodes.Status401Unauthorized, "Unauthorized.");

    public static string RouteValue(this HttpContext ctx, string name) => ctx.Request.RouteValues[name] as string ?? "";

    public static async Task<string> ReadBodyAsync(this HttpContext ctx)
    {
        using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
        return await reader.ReadToEndAsync(ctx.RequestAborted);
    }
}
