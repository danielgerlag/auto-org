using System.Globalization;
using System.Text.Json;
using AutoOrg.Runtime.OpenRouter;

namespace AutoOrg.Server;

/// <summary>USD per million tokens. Some models charge more for the whole call once its input passes <see cref="LongInputTokens"/>.</summary>
internal sealed record ModelPrice(decimal Input, decimal Output, decimal PerRequest = 0, bool Known = true,
    long LongInputTokens = long.MaxValue, decimal LongInput = 0, decimal LongOutput = 0)
{
    public decimal Cost(long inputTokens, long outputTokens, int requests)
    {
        var (input, output) = inputTokens >= LongInputTokens ? (Math.Max(Input, LongInput), Math.Max(Output, LongOutput)) : (Input, Output);
        // A service reports these numbers itself; none of them can earn money back.
        (inputTokens, outputTokens) = (Math.Max(0, inputTokens), Math.Max(0, outputTokens));
        return (inputTokens * input + outputTokens * output) / 1_000_000m + PerRequest * requests;
    }
}

/// <summary>
/// What a model costs, from OpenRouter's public price list. A price written in an organization's bindings can raise that but
/// not lower it: an AI app writes those. Models without a published price are counted at <see cref="Assumed"/>.
/// </summary>
internal sealed class ModelPrices(Func<ModelConnection?> connection, string listUrl)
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
        var listedThere = endpoint is null || (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Host == new Uri(OpenRouterProviders.DefaultEndpoint).Host);
        if (ownProvider is null && connection() is { InputUsdPer1M: { } input, OutputUsdPer1M: { } output } own && own.Uses(provider, model)) price = new(input, output);
        else if (listedThere && OpenRouterProviders.IsOpenRouter(provider) && (await ListAsync(ct).ConfigureAwait(false)).TryGetValue(model, out var listed)) price = listed;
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
                _list = Parse(await reply.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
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

    internal static IReadOnlyDictionary<string, ModelPrice> Parse(string json)
    {
        var prices = new Dictionary<string, ModelPrice>(StringComparer.Ordinal);
        using var document = JsonDocument.Parse(json);
        foreach (var model in document.RootElement.GetProperty("data").EnumerateArray())
        {
            if (!model.TryGetProperty("id", out var id) || !model.TryGetProperty("pricing", out var pricing)
                || PerMillion(pricing, "prompt") is not { } input || PerMillion(pricing, "completion") is not { } output) continue;
            var price = new ModelPrice(Math.Max(input, PerMillion(pricing, "input_cache_write") ?? 0), output, (PerMillion(pricing, "request") ?? 0) / 1_000_000m);
            if (pricing.TryGetProperty("overrides", out var overrides) && overrides.ValueKind == JsonValueKind.Array)
                foreach (var tier in overrides.EnumerateArray())
                    if (tier.TryGetProperty("min_prompt_tokens", out var from) && from.TryGetInt64(out var tokens))
                        price = price with
                        {
                            LongInputTokens = Math.Min(price.LongInputTokens, tokens),
                            LongInput = Math.Max(price.LongInput, Math.Max(PerMillion(tier, "prompt") ?? 0, PerMillion(tier, "input_cache_write") ?? 0)),
                            LongOutput = Math.Max(price.LongOutput, PerMillion(tier, "completion") ?? 0)
                        };
            prices[id.GetString()!] = price;
        }
        return prices;
    }

    /// <summary>Prices are listed per token, as text. A negative one means it depends on where the call is routed.</summary>
    private static decimal? PerMillion(JsonElement prices, string name)
        => prices.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var usd) && usd >= 0 ? usd * 1_000_000m : null;
}
