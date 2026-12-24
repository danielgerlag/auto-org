using System.Net;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Visualizer;

/// <summary>
/// Default access policy for visualizer, Mission Control and sandbox routes when the host supplies no
/// authorization callback. Anonymous access is allowed only for a direct loopback request: the peer address is
/// loopback, the <c>Host</c> header names a loopback host (blocking DNS rebinding), and no proxy forwarding header
/// is present. Any other request is denied, so exposing the routes beyond loopback fails closed.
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

    /// <summary>Returns <paramref name="authorize"/>, or the loopback-only default when it is null.</summary>
    public static Func<HttpContext, bool> OrLoopbackOnly(Func<HttpContext, bool>? authorize) =>
        authorize ?? IsDirectLoopbackRequest;
}
