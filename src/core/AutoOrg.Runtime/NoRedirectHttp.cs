namespace AutoOrg.Runtime;

/// <summary>
/// Creates the HTTP clients that send configured credentials. They don't follow redirects: .NET drops only
/// <c>Authorization</c> on a redirect, so any other credential header, and the body of a 307 or 308, would go to the server
/// the redirect names. A 302 would also turn a POST into a GET.
/// </summary>
/// <remarks>
/// An adapter that is given an <see cref="HttpClient"/> can't see or change whether it follows redirects. Create that client
/// here, or turn off <see cref="SocketsHttpHandler.AllowAutoRedirect"/> on its handler.
/// </remarks>
public static class NoRedirectHttp
{
    internal const string NotFollowed = "redirects are not followed";

    /// <param name="timeout">The client's <see cref="HttpClient.Timeout"/>, or null for the .NET default.</param>
    public static HttpClient CreateClient(TimeSpan? timeout = null)
    {
        var client = new HttpClient(new HideRedirectTarget { InnerHandler = new PersistentConnectionsHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false }) });
        if (timeout is { } value) client.Timeout = value;
        return client;
    }

    /// <summary>Throws for a redirect without repeating its address or body, which can hold a signed URL.</summary>
    internal static void ThrowIfRedirect(HttpResponseMessage response, string caller)
    {
        if (IsRedirect(response))
            throw new HttpRequestException(
                $"{caller} returned HTTP {(int)response.StatusCode}: {NotFollowed}. Set 'url' to the final address.", null, response.StatusCode);
    }

    private static bool IsRedirect(HttpResponseMessage response) => (int)response.StatusCode is >= 300 and < 400;

    /// <summary>Callers put a failed response's body in their error, and a redirect's body usually repeats its address.</summary>
    private sealed class HideRedirectTarget : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (IsRedirect(response))
            {
                response.Content.Dispose();
                response.Content = new StringContent(NotFollowed);
            }
            return response;
        }
    }
}
