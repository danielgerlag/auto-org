namespace AutoOrg.Server;

public static class ServerHealthcheck
{
    public static Task<int> RunAsync(AutoOrgServerOptions options, CancellationToken ct = default)
    {
        var url = !string.IsNullOrWhiteSpace(options.HealthcheckUrl)
            ? options.HealthcheckUrl!
            : $"http://127.0.0.1:{options.Port}/healthz";
        return ProbeAsync(url, ct);
    }

    public static async Task<int> ProbeAsync(string url, CancellationToken ct = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) return 0;
            Console.Error.WriteLine($"aorg-server --healthcheck: {url} returned {(int)resp.StatusCode}");
            return 1;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            Console.Error.WriteLine($"aorg-server --healthcheck: {url} failed: {ex.Message}");
            return 1;
        }
    }
}
