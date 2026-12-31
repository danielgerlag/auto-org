using System.Net;
using System.Net.Sockets;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Server;

namespace AutoOrg.Tests;

/// <summary>A request must not go out on a connection that the server closes after its response.</summary>
public sealed class PersistentConnectionTests
{
    [Fact]
    public async Task McpTool_CallsAServerThatClosesAfterEachResponse()
    {
        await using var server = new RawServer("HTTP/1.0", keepsOpen: false);
        using var tool = new McpToolAdapter("Bank", new ToolBindingEntry("mcp", "http", Url: server.Url));
        for (var i = 0; i < 2; i++)
            Assert.Equal("paid", await tool.InvokeAsync("pay", new OrgCallContext("corr-1", "Desk", $"idem-{i}"), new Dictionary<string, object?>()));
        // initialize, its notification and both calls.
        Assert.Equal([1, 1, 1, 1], server.RequestsPerConnection);
    }

    [Theory]
    [InlineData("HTTP/1.0", false, new[] { 1, 1, 1, 1 })]
    [InlineData("HTTP/1.0", true, new[] { 1, 3 })]
    [InlineData("HTTP/1.1", true, new[] { 1, 3 })]
    public async Task Clients_ReuseConnectionsOnlyToServersThatKeepThemOpen(string version, bool keepsOpen, int[] expected)
    {
        foreach (var create in new Func<HttpClient>[] { () => NoRedirectHttp.CreateClient(), () => OutboundHttp.ForDesktop.Create(TimeSpan.FromSeconds(30)) })
        {
            await using var server = new RawServer(version, keepsOpen);
            using var http = create();
            for (var i = 0; i < 4; i++)
            {
                using var response = await http.PostAsync(server.Url, new StringContent("{}"));
                await response.Content.ReadAsStringAsync();
            }
            Assert.Equal(expected, server.RequestsPerConnection);
        }
    }

    [Theory]
    [InlineData("HTTP/1.0", false, new[] { 1, 1, 1 })]
    [InlineData("HTTP/1.1", true, new[] { 1, 2 })]
    public async Task SynchronousRequests_FollowTheSameRule(string version, bool keepsOpen, int[] expected)
    {
        await using var server = new RawServer(version, keepsOpen);
        using var http = NoRedirectHttp.CreateClient();
        for (var i = 0; i < 3; i++)
            http.Send(new HttpRequestMessage(HttpMethod.Post, server.Url) { Content = new StringContent("{}") }).Dispose();
        Assert.Equal(expected, server.RequestsPerConnection);
    }

    [Fact]
    public async Task CookiesOfTheFirstResponse_AreSentOnReusedConnections()
    {
        await using var server = new RawServer("HTTP/1.1", keepsOpen: true);
        using var http = NoRedirectHttp.CreateClient();
        for (var i = 0; i < 3; i++) (await http.GetAsync(server.Url)).Dispose();
        Assert.Equal([1, 2], server.RequestsPerConnection);
        Assert.Equal(["session=1", "session=1"], server.Cookies);
    }

    /// <summary>
    /// Speaks HTTP over a socket. One that doesn't keep connections open leaves them open until the client sends more, and then
    /// closes them without an answer, which is what a client meets that was a moment too early.
    /// </summary>
    private sealed class RawServer : IAsyncDisposable
    {
        private const string Body = """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"paid"}]}}""";
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string _head;
        private readonly bool _keepsOpen;
        private readonly List<int> _requests = [];
        private readonly List<string> _cookies = [];
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public RawServer(string version, bool keepsOpen)
        {
            _head = $"{version} 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Body.Length}\r\nSet-Cookie: session=1\r\n"
                + (keepsOpen && version == "HTTP/1.0" ? "Connection: keep-alive\r\n\r\n" : "\r\n");
            _keepsOpen = keepsOpen;
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/mcp";
            _loop = AcceptAsync();
        }

        public string Url { get; }
        public int[] RequestsPerConnection { get { lock (_requests) return [.. _requests]; } }
        public string[] Cookies { get { lock (_requests) return [.. _cookies]; } }

        private async Task AcceptAsync()
        {
            try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token)); }
            catch (OperationCanceledException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            int index;
            lock (_requests) { index = _requests.Count; _requests.Add(0); }
            try
            {
                using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
                while (await reader.ReadLineAsync() is not null)
                {
                    lock (_requests) _requests[index]++;
                    if (!_keepsOpen && _requests[index] > 1) return;
                    var length = 0;
                    while (await reader.ReadLineAsync() is { Length: > 0 } header)
                    {
                        if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(header["Content-Length:".Length..]);
                        if (header.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) lock (_requests) _cookies.Add(header["Cookie:".Length..].Trim());
                    }
                    if (length > 0) await reader.ReadBlockAsync(new char[length]);
                    await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(_head + Body));
                }
            }
            catch (IOException) { }
        }

        public async ValueTask DisposeAsync()
        {
            // The loop ends first: accepting on a stopped listener is an error.
            _stop.Cancel();
            await _loop;
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
