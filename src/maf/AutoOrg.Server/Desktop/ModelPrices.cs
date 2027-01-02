using AutoOrg.Runtime.Maf;
using System.Text.Json;

namespace AutoOrg.Server;

/// <summary>
/// What a model costs, from OpenRouter's public price list. A price written in an organization's bindings can raise that but
/// not lower it: an AI app writes those. Models without a published price are counted at <see cref="Assumed"/>.
/// </summary>
internal sealed class ModelPrices(Func<ModelConnection?> connection, string? listUrl, AutoOrg.Plugin.Abstractions.ServerProviders? plugins = null)
{
    public static readonly ModelPrice Assumed = new(15, 75, Known: false);
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24), RetryAfter = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyDictionary<string, ModelPrice> _list = new Dictionary<string, ModelPrice>();
    private DateTimeOffset _refreshAt;

    public async Task<ModelPrice> ForAsync(string provider, string model, double leastInput, double leastOutput, CancellationToken ct,
        IReadOnlyDictionary<string, string>? ownProvider = null)
    {
        var price = Assumed;
        // An organization with its own account pays that service's prices, whatever is connected for the others.
        var endpoint = ownProvider?.GetValueOrDefault("endpoint") ?? ownProvider?.GetValueOrDefault("base_url");
        var listedThere = listUrl is not null && (endpoint is null || (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Host == new Uri(ServerPlugins.Model<IModelConnectionProvider>("openrouter", plugins).DefaultEndpoint).Host));
        if (ownProvider is null && connection() is { InputUsdPer1M: { } input, OutputUsdPer1M: { } output } own && own.Uses(provider, model)) price = new(input, output);
        else if (listedThere && string.Equals(provider?.Trim(), "openrouter", StringComparison.OrdinalIgnoreCase) && (await ListAsync(ct).ConfigureAwait(false)).TryGetValue(model, out var listed)) price = listed;
        return price with { Input = Math.Max(price.Input, (decimal)leastInput), Output = Math.Max(price.Output, (decimal)leastOutput) };
    }

    private async Task<IReadOnlyDictionary<string, ModelPrice>> ListAsync(CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow < _refreshAt) return _list;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (DateTimeOffset.UtcNow < _refreshAt) return _list;
            try
            {
                using var reply = await _http.GetAsync(listUrl, ct).ConfigureAwait(false);
                reply.EnsureSuccessStatusCode();
                _list = Parse(await reply.Content.ReadAsStringAsync(ct).ConfigureAwait(false), plugins);
                _refreshAt = DateTimeOffset.UtcNow + Lifetime;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
            {
                Console.Error.WriteLine($"[aorg-server] could not read model prices: {ex.Message}");
                _refreshAt = DateTimeOffset.UtcNow + RetryAfter;
            }
            return _list;
        }
        finally { _gate.Release(); }
    }

    internal static IReadOnlyDictionary<string, ModelPrice> Parse(string json, AutoOrg.Plugin.Abstractions.ServerProviders? plugins = null)
        => ServerPlugins.Model<IModelPricingProvider>("openrouter", plugins).ParsePrices(json);
}
