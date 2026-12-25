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
    {
        try { return DesktopHost.CreateClient(await DesktopHost.EnsureAsync(home, ct).ConfigureAwait(false)); }
        // The SDK passes on the message of this kind only.
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { throw new ModelContextProtocol.McpException(ex.Message, ex); }
    }
}
