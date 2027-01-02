using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

public interface IModelAuthenticationProvider
{
    void ValidateAuthentication(OrgRuntimeConfig config);
}

public interface ISandboxCredentialProvider
{
    void RegisterSandboxAuthentication();
}

public interface IModelConnectionProvider : IOrgModelDriverFactory
{
    string DefaultEndpoint { get; }
    IOrgModelDriver Create(OrgRuntimeConfig config, HttpClient outbound);
    HttpRequestMessage Probe(string endpoint, bool defaultService);
}

public interface IModelSignInProvider
{
    string AuthorizationUrl(string origin, string callback, string challenge, string state);
    Task<string?> ExchangeAsync(HttpClient http, string origin, string code, string verifier, CancellationToken ct);
}

public interface IModelCatalogProvider
{
    string CatalogUrl(string origin);
}

public interface IModelPricingProvider
{
    IReadOnlyDictionary<string, ModelPrice> ParsePrices(string json);
}

/// <summary>USD per million tokens. Some models charge more for the whole call once its input passes <see cref="LongInputTokens"/>.</summary>
public sealed record ModelPrice(decimal Input, decimal Output, decimal PerRequest = 0, bool Known = true,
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

/// <summary>Opt in a metered, plain-chat driver without built-in tools to the owner's bearer-key form and draft use. The host owns the key, approval and outbound HTTP policy.
/// The driver must accept api_key and endpoint settings. A null judge default disables judges.</summary>
public interface IModelKeyConnectionProvider : IModelConnectionProvider
{
    ModelKeyForm KeyForm { get; }
}

public sealed record ModelKeyForm(string Label, string AgentModel, string? JudgeModel = null,
    string KeyLabel = "API key", string? Description = null, string? Button = null);
