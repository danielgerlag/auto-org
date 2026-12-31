using System.Net;
using System.Net.Sockets;
using AutoOrg.Runtime;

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
        HttpMessageHandler handler = new Checked(this, new PersistentConnectionsHandler(() => new SocketsHttpHandler { UseProxy = !publicOnly, AllowAutoRedirect = false, UseCookies = false, ConnectCallback = ConnectAsync }));
        if (outer is not null)
        {
            outer.InnerHandler = handler;
            handler = outer;
        }
        var client = new HttpClient(handler) { Timeout = timeout };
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
            // One person's service mustn't be able to fill a memory that others share. Counted here, because streams and
            // clients that read by themselves don't look at the limit of an HttpClient.
            if (owner.IsPublicOnly) response.Content = await Limited.CreateAsync(response.Content, response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/event-stream" && IsLasting(request), Broken.Value, cancellationToken).ConfigureAwait(false);
            return response;
        }
    }

    /// <summary>An answer that is meant to stay open for days. Each message in it is limited, and not all of them together.</summary>
    private static bool IsLasting(HttpRequestMessage request) => request.Headers.TryGetValues("Mcp-Method", out var method) && method.FirstOrDefault() is "events/stream" or "subscriptions/listen"
        || request.Method == HttpMethod.Get && request.Headers.Accept.Any(a => a.MediaType == "text/event-stream");

    /// <summary>Which limit an answer broke. Whoever reads it for us only says that the connection was lost.</summary>
    internal sealed class BrokenLimit { public string? Reason { get; set; } }
    internal static readonly AsyncLocal<BrokenLimit?> Broken = new();

    internal bool IsPublicOnly => publicOnly;

    internal static class Limited
    {
        public const long MaxBytes = 10 * 1024 * 1024;
        /// <summary>Several can wait to be handled, so each has to be much smaller than an answer that is asked for.</summary>
        public const long MaxEventBytes = 256 * 1024;
        /// <summary>For everything in a lasting answer, also what isn't meant for anybody.</summary>
        public const long MaxBytesInTenSeconds = 20 * 1024 * 1024, MaxEventsInTenSeconds = 5_000;

        public static async Task<HttpContent> CreateAsync(HttpContent content, bool lasting, BrokenLimit? broken, CancellationToken ct)
        {
            var limited = new StreamContent(new Counted(lasting, broken, await content.ReadAsStreamAsync(ct).ConfigureAwait(false)));
            foreach (var (name, values) in content.Headers) limited.Headers.TryAddWithoutValidation(name, values);
            return limited;
        }
    }

    internal sealed class Counted(bool lasting, BrokenLimit? broken, Stream inner) : Stream
    {
        private long _read, _since = Environment.TickCount64, _lately, _events;
        private bool _lineEnded, _afterReturn;

        private int Count(ReadOnlySpan<byte> buffer, int read)
        {
            if (!lasting) return (_read += read) <= Limited.MaxBytes ? read : throw Refused($"The service sent more than {Limited.MaxBytes / 1024 / 1024} MB.");
            if (Environment.TickCount64 - _since > 10_000) (_since, _lately, _events) = (Environment.TickCount64, 0, 0);
            _lately += read;
            var (from, longest) = (0, 0L);
            // An empty line ends a message. A line ends with \r, \n or both, and one message can begin and end in what was read at once.
            for (var i = 0; i < read; i++)
            {
                var restOfEnd = _afterReturn && buffer[i] == '\n';
                _afterReturn = buffer[i] == '\r';
                if (restOfEnd) continue;
                var ends = buffer[i] is (byte)'\r' or (byte)'\n';
                if (ends && _lineEnded) (longest, _read, from, _events) = (Math.Max(longest, _read + i - from), 0, i + 1, _events + 1);
                _lineEnded = ends;
            }
            _read += read - from;
            return Math.Max(longest, _read) > Limited.MaxEventBytes ? throw Refused($"The service sent an event of more than {Limited.MaxEventBytes / 1024} KB.")
                : _lately > Limited.MaxBytesInTenSeconds || _events > Limited.MaxEventsInTenSeconds ? throw Refused("The service sends too much at once.") : read;
        }

        private HttpRequestException Refused(string reason)
        {
            if (broken is not null) broken.Reason = reason;
            return new(reason);
        }

        public override int Read(byte[] buffer, int offset, int count) => Count(buffer.AsSpan(offset), inner.Read(buffer, offset, count));
        public override int Read(Span<byte> buffer) => Count(buffer, inner.Read(buffer));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            return Count(buffer.Span, read);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override void Flush() { }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
