using System.Net;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Visualizer;

/// <summary>
/// Access policy helpers for visualizer, Mission Control and sandbox routes. A missing authorization callback denies
/// every request. Local-development hosts may opt in to <see cref="IsDirectLoopbackRequest"/>: the peer address is
/// loopback, the <c>Host</c> header names a loopback host (blocking DNS rebinding), and no proxy forwarding header
/// is present.
/// </summary>
public static class VisualizerAccess
{
    private static readonly string[] ForwardingHeaders = ["Forwarded", "X-Forwarded-For", "X-Forwarded-Host", "X-Real-IP"];

    public static bool IsDirectLoopbackRequest(HttpContext ctx)
    {
        var remote = ctx.Connection.RemoteIpAddress;
        if (remote is null)
            return false;
        if (remote.IsIPv4MappedToIPv6)
            remote = remote.MapToIPv4();
        if (!IPAddress.IsLoopback(remote))
            return false;
        foreach (var header in ForwardingHeaders)
            if (ctx.Request.Headers.ContainsKey(header))
                return false;
        return IsLoopbackHostName(ctx.Request.Host.Host);
    }

    public static bool IsLoopbackHostName(string? host)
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
    /// True when a browser's <c>Sec-Fetch-Site</c> or <c>Origin</c> header shows the request came from another site.
    /// Requests without either header (curl, SDK clients) are not browser cross-origin requests.
    /// </summary>
    public static bool IsCrossOriginBrowserRequest(HttpRequest request)
    {
        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        if (fetchSite.Length > 0
            && !fetchSite.Equals("same-origin", StringComparison.OrdinalIgnoreCase)
            && !fetchSite.Equals("none", StringComparison.OrdinalIgnoreCase))
            return true;
        var origin = request.Headers.Origin.ToString();
        return origin.Length > 0 && !IsSameOrigin(origin, request);
    }

    private static bool IsSameOrigin(string origin, HttpRequest request)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri) || originUri.Scheme is not ("http" or "https"))
            return false;
        // Compare against the effective request origin (scheme, host and port). A proxy's X-Forwarded-Host is paired
        // with its X-Forwarded-Proto; a browser cannot set either header on a cross-site request without a preflight.
        var forwardedHost = request.Headers["X-Forwarded-Host"].ToString().Split(',')[0].Trim();
        var forwardedProto = request.Headers["X-Forwarded-Proto"].ToString().Split(',')[0].Trim();
        foreach (var (scheme, host) in new[] { (request.Scheme, request.Host.Value), (forwardedProto.Length > 0 ? forwardedProto : request.Scheme, forwardedHost) })
        {
            if (string.IsNullOrEmpty(host)
                || !string.Equals(scheme, originUri.Scheme, StringComparison.OrdinalIgnoreCase)
                || !Uri.TryCreate($"{originUri.Scheme}://{host}", UriKind.Absolute, out var hostUri))
                continue;
            if (string.Equals(hostUri.Host, originUri.Host, StringComparison.OrdinalIgnoreCase) && hostUri.Port == originUri.Port)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns <paramref name="authorize"/>, or a policy that denies every request when it is null. Local-development
    /// hosts opt in to anonymous access explicitly by passing <see cref="IsDirectLoopbackRequest"/>.
    /// </summary>
    public static Func<HttpContext, bool> OrDeny(Func<HttpContext, bool>? authorize) =>
        authorize ?? (_ => false);
}
