using System.Net;
using System.Net.Sockets;

namespace AutoOrg.Server;

/// <summary>
/// HTTP to addresses an AI app or an outside server chose. Encrypted unless it stays on this computer, no redirects, and
/// never to the link-local addresses where clouds hand out credentials. A server that several people use only reaches the
/// public internet: its own network belongs to whoever runs it. The address is checked when connecting, so a name can't
/// pass the check and then resolve to something else.
/// </summary>
/// <param name="publicOnly">Refuse this computer and every private network.</param>
/// <param name="exceptions">Exact `host:port` pairs that are let through anyway, for tests.</param>
internal sealed class OutboundHttp(bool publicOnly, IReadOnlySet<string>? exceptions = null, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
{
    public static readonly OutboundHttp ForDesktop = new(publicOnly: false);

    private static readonly IPAddress[] Metadata =
        [IPAddress.Parse("100.100.100.200"), IPAddress.Parse("168.63.129.16"), IPAddress.Parse("fd00:ec2::254"), IPAddress.Parse("fd20:ce::254")];

    public HttpClient Create(TimeSpan timeout, DelegatingHandler? outer = null)
    {
        HttpMessageHandler handler = new Checked(this, new SocketsHttpHandler { UseProxy = !publicOnly, AllowAutoRedirect = false, UseCookies = false, ConnectCallback = ConnectAsync });
        if (outer is not null)
        {
            outer.InnerHandler = handler;
            handler = outer;
        }
        var client = new HttpClient(handler) { Timeout = timeout };
        // One person's service mustn't be able to fill a memory that others share.
        if (publicOnly) client.MaxResponseContentBufferSize = 10 * 1024 * 1024;
        return client;
    }

    private bool IsException(string host, int port) => exceptions?.Contains($"{host}:{port}") == true;

    public void Check(Uri uri)
    {
        if (uri.IsAbsoluteUri && IsException(uri.DnsSafeHost, uri.Port)) return;
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback && !publicOnly))
            throw new InvalidOperationException($"{uri} isn't allowed: the address must start with https://.{(publicOnly ? "" : " Only addresses on this computer can use http://.")}");
        if (uri.UserInfo.Length > 0)
            throw new InvalidOperationException("Don't put a user name or password in the address. Store it as a secret and send it as a header.");
        if (IPAddress.TryParse(uri.DnsSafeHost, out var ip) && Refuses(ip)) throw Blocked(uri.Host);
    }

    private bool Refuses(IPAddress ip) => publicOnly ? !IsPublic(ip) : IsBlocked(ip);

    /// <summary>Whether an address belongs to the public internet, seeing through the forms that carry an IPv4 address inside an IPv6 one.</summary>
    internal static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (Metadata.Contains(ip)) return false;
        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
            return bytes is not ([0 or 10 or 127, ..] or [100, >= 64 and < 128, ..] or [169, 254, ..] or [172, >= 16 and < 32, ..] or [192, 168, ..]
                or [192, 0, 0 or 2, _] or [192, 88, 99, _] or [198, 18 or 19, ..] or [198, 51, 100, _] or [203, 0, 113, _] or [>= 224, ..]);
        if (bytes is [0, 0x64, 0xff, 0x9b, 0, 0, 0, 0, 0, 0, 0, 0, ..]) return IsPublic(new IPAddress(bytes.AsSpan(12)));
        if (bytes is [0x20, 0x02, ..]) return IsPublic(new IPAddress(bytes.AsSpan(2, 4)));
        // Only 2000::/3 is routed, less Teredo, ORCHID and documentation.
        return bytes is [>= 0x20 and < 0x40, ..] and not ([0x20, 0x01, 0, ..] or [0x20, 0x01, 0x0d, 0xb8, ..] or [0x3f, 0xff, < 0x10, ..]);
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

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal]
            : await (resolve ?? Dns.GetHostAddressesAsync)(host, ct).ConfigureAwait(false);
        var plain = context.InitialRequestMessage.RequestUri?.Scheme == Uri.UriSchemeHttp;
        if (!IsException(host, context.DnsEndPoint.Port) && addresses.Any(a => Refuses(a) || (plain && !IPAddress.IsLoopback(a)))) throw Blocked(host);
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

    private sealed class Checked(OutboundHttp owner, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            owner.Check(request.RequestUri!);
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
