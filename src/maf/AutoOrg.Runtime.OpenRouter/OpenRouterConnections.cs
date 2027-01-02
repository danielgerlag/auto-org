using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Runtime.OpenRouter;

public sealed partial class OpenRouterDriverFactory
{
    public string DefaultEndpoint => OpenRouterProviders.DefaultEndpoint;
    public IOrgModelDriver Create(OrgRuntimeConfig config, HttpClient outbound) => new OpenRouterChatDriver(config, outbound, outbound);
    public HttpRequestMessage Probe(string endpoint, bool defaultService)
        => new(HttpMethod.Get, $"{endpoint}/{(defaultService ? "key" : "models")}");
    public string CatalogUrl(string origin) => $"{origin}/api/v1/models";
    public string AuthorizationUrl(string origin, string callback, string challenge, string state)
        => $"{origin}/auth?callback_url={Uri.EscapeDataString(callback)}&code_challenge={challenge}&code_challenge_method=S256&state={state}&key_label=aorg";

    public async Task<string?> ExchangeAsync(HttpClient http, string origin, string code, string verifier, CancellationToken ct)
    {
        using var reply = await http.PostAsJsonAsync($"{origin}/api/v1/auth/keys", new { code, code_verifier = verifier, code_challenge_method = "S256" }, ct).ConfigureAwait(false);
        return reply.IsSuccessStatusCode ? (await reply.Content.ReadFromJsonAsync<JsonObject>(ct).ConfigureAwait(false))?["key"]?.GetValue<string>() : null;
    }

    public IReadOnlyDictionary<string, ModelPrice> ParsePrices(string json)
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
