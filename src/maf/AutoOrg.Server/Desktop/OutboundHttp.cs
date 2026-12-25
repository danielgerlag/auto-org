using System.Net;
using System.Net.Sockets;

namespace AutoOrg.Server;

/// <summary>
/// HTTP to addresses an AI app or an outside server chose. Encrypted unless it stays on this computer, no redirects, and
/// never to the link-local addresses where clouds hand out credentials. The address is checked when connecting, so a name
/// can't pass the check and then resolve to something else.
/// </summary>
internal static class OutboundHttp
{
    private static readonly IPAddress[] Metadata =
        [IPAddress.Parse("100.100.100.200"), IPAddress.Parse("168.63.129.16"), IPAddress.Parse("fd00:ec2::254"), IPAddress.Parse("fd20:ce::254")];

    public static HttpClient Create(TimeSpan timeout, DelegatingHandler? outer = null)
    {
        HttpMessageHandler handler = new Checked(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectCallback = ConnectAsync });
        if (outer is not null)
        {
            outer.InnerHandler = handler;
            handler = outer;
        }
        return new HttpClient(handler) { Timeout = timeout };
    }

    public static void Check(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            throw new InvalidOperationException($"{uri} isn't allowed: the address must start with https://. Only addresses on this computer can use http://.");
        if (uri.UserInfo.Length > 0)
            throw new InvalidOperationException("Don't put a user name or password in the address. Store it as a secret and send it as a header.");
        if (IPAddress.TryParse(uri.DnsSafeHost, out var ip) && IsBlocked(ip)) throw Blocked(uri.Host);
    }

    internal static bool IsBlocked(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (Metadata.Contains(ip)) return true;
        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork) return bytes is [0, ..] or [169, 254, ..] or [>= 224, ..];
        // NAT64 carries an IPv4 address in its last four bytes.
        if (bytes is [0, 0x64, 0xff, 0x9b, 0, 0, 0, 0, 0, 0, 0, 0, ..]) return IsBlocked(new IPAddress(bytes.AsSpan(12)));
        return ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.Equals(IPAddress.IPv6Any);
    }

    private static InvalidOperationException Blocked(string host) => new($"{host} isn't allowed: it is an internal network address, not a service.");

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        var plain = context.InitialRequestMessage.RequestUri?.Scheme == Uri.UriSchemeHttp;
        if (addresses.Any(a => IsBlocked(a) || (plain && !IPAddress.IsLoopback(a)))) throw Blocked(host);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private sealed class Checked(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Check(request.RequestUri!);
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            // A sign-in server that is briefly down is not a withdrawn permission: fail this call so it is tried again.
            if (request.Content is FormUrlEncodedContent && response.StatusCode is >= HttpStatusCode.InternalServerError or HttpStatusCode.TooManyRequests)
            {
                var status = response.StatusCode;
                response.Dispose();
                throw new HttpRequestException($"{request.RequestUri!.Host} answered HTTP {(int)status}.", null, status);
            }
            return response;
        }
    }
}
