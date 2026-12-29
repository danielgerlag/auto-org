using ModelContextProtocol;

namespace AutoOrg.Server;

/// <summary>How the tools reach the host, as the person they work for.</summary>
internal interface IHostLink
{
    /// <summary>The host runs on the user's own computer, so a tool may run programs there.</summary>
    bool IsLocal { get; }
    Task<HttpClient> ConnectAsync(CancellationToken ct);
}

/// <summary>Finds or starts the user's own host.</summary>
internal sealed class DesktopLink(string home) : IHostLink
{
    public bool IsLocal => true;

    public async Task<HttpClient> ConnectAsync(CancellationToken ct)
        => DesktopHost.CreateClient(await FindAsync(ct).ConfigureAwait(false), inner => new FollowHost(FindAsync, inner));

    private async Task<DesktopEndpoint> FindAsync(CancellationToken ct)
    {
        try { return await DesktopHost.EnsureAsync(home, ct).ConfigureAwait(false); }
        // The SDK passes on the message of this kind only.
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { throw new McpException(ex.Message, ex); }
    }
}

/// <summary>
/// A newer version can replace the host after a tool has found it. What didn't arrive goes to the next host. What may have
/// arrived is repeated only if it changes nothing.
/// </summary>
internal sealed class FollowHost(Func<CancellationToken, Task<DesktopEndpoint>> find, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private const int Attempts = 4;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await base.SendAsync(request, ct).ConfigureAwait(false); }
            catch (HttpRequestException ex)
            {
                if (ex.HttpRequestError != HttpRequestError.ConnectionError && request.Method != HttpMethod.Get)
                    throw new McpException("The aorg host stopped before it answered, so this may or may not have happened. Check with show_org before trying again.", ex);
                if (attempt == Attempts) throw new McpException("The aorg host keeps stopping. Try again in a moment.", ex);
            }
            var next = await find(ct).ConfigureAwait(false);
            request.RequestUri = new Uri(new Uri(next.ApiBase), request.RequestUri!.PathAndQuery);
            request.Headers.Authorization = new("Bearer", next.Token);
        }
    }
}
