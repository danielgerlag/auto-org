using System.Collections.Concurrent;
using System.Net;

namespace AutoOrg.Runtime;

/// <summary>
/// Reuses connections only to servers that keep them open. A server that answers in HTTP/1.0 without
/// <c>Connection: keep-alive</c> closes the connection after each response, but <see cref="SocketsHttpHandler"/> keeps it for
/// the next request, which then often fails with "The response ended prematurely". .NET doesn't repeat a request with a body.
/// </summary>
/// <remarks>
/// Until a server has shown that it keeps connections open, each request to it gets a connection of its own. Asking for that
/// with <c>Connection: close</c> isn't enough: .NET closes the connection only if the response has that header too.
/// </remarks>
public sealed class PersistentConnectionsHandler : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, bool> _keepsOpen = new(StringComparer.OrdinalIgnoreCase);
    private readonly HttpMessageInvoker _reused, _single;

    /// <param name="create">Creates a handler with the wanted settings. It is called twice, for the two ways to connect.</param>
    public PersistentConnectionsHandler(Func<SocketsHttpHandler> create)
    {
        SocketsHttpHandler reused = create(), single = create();
        single.PooledConnectionLifetime = TimeSpan.Zero;
        // A cookie from the first response, such as a session, has to be there for the requests after it.
        single.CookieContainer = reused.CookieContainer;
        _reused = new HttpMessageInvoker(reused);
        _single = new HttpMessageInvoker(single);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var server = ServerOf(request);
        return Learn(server, await InvokerFor(server).SendAsync(request, cancellationToken).ConfigureAwait(false));
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var server = ServerOf(request);
        return Learn(server, InvokerFor(server).Send(request, cancellationToken));
    }

    private static string ServerOf(HttpRequestMessage request) => request.RequestUri!.GetLeftPart(UriPartial.Authority);

    private HttpMessageInvoker InvokerFor(string server) => _keepsOpen.GetValueOrDefault(server) ? _reused : _single;

    private HttpResponseMessage Learn(string server, HttpResponseMessage response)
    {
        _keepsOpen[server] = response.Version >= HttpVersion.Version11
            || response.Headers.Connection.Contains("keep-alive", StringComparer.OrdinalIgnoreCase);
        return response;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _reused.Dispose();
            _single.Dispose();
        }
        base.Dispose(disposing);
    }
}