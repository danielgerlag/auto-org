using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.GitHubCopilot;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.OpenRouter;

namespace AutoOrg.Server;

/// <summary>The AI service every organization here uses unless its own bindings say otherwise. The key itself is a secret, not part of this.</summary>
internal sealed record ModelConnection(string Kind, string Endpoint, string AgentModel, string? JudgeModel, DateTimeOffset ConnectedAt,
    decimal? InputUsdPer1M = null, decimal? OutputUsdPer1M = null)
{
    /// <summary>The model driver behind it. The OpenRouter driver also speaks to any other OpenAI-compatible service.</summary>
    [JsonIgnore]
    public string Driver => Kind == ModelConnections.Copilot ? GitHubCopilotProviders.Name : OpenRouterProviders.Name;

    [JsonIgnore]
    public string Label => Kind switch
    {
        ModelConnections.OpenRouter => "OpenRouter",
        ModelConnections.Copilot => "GitHub Copilot",
        _ => new Uri(Endpoint).Host
    };

    public bool Uses(string provider, string model)
        => string.Equals(provider, Driver, StringComparison.OrdinalIgnoreCase) && (model == AgentModel || model == JudgeModel);
}

internal sealed record ModelConnectionRequest(string? Provider, string? Key, string? Endpoint, string? AgentModel, string? JudgeModel,
    decimal? InputUsdPer1M, decimal? OutputUsdPer1M);

/// <summary>Connects an AI service: OpenRouter's sign-in, a GitHub token for Copilot, or a key for any OpenAI-compatible service.</summary>
internal sealed class ModelConnections
{
    public const string OpenRouter = "openrouter", Copilot = "copilot", ApiKey = "api_key";
    public const string CallbackPath = "/owner/model/callback";
    public const string SecretName = "model.key";

    // OpenRouter's "latest" names follow a model family, so a default doesn't stop working when a version is retired.
    // Judges read one digit and its probability: that takes a model that answers without reasoning first.
    private const string AgentModelDefault = "~anthropic/claude-sonnet-latest", JudgeModelDefault = "openai/gpt-4o-mini";
    private const string CopilotModelDefault = "claude-haiku-5.5";
    private static readonly TimeSpan SignInLifetime = TimeSpan.FromMinutes(10);

    private sealed record SignIn(string Verifier, string AgentModel, string JudgeModel, DateTimeOffset ExpiresAt, bool Approved);

    private readonly string _path;
    private readonly SecretVault _secrets;
    private readonly string _origin;
    private readonly string _openRouter;
    private readonly string _copilot;
    private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    private readonly ConcurrentDictionary<string, SignIn> _signIns = new(StringComparer.Ordinal);
    private volatile ModelConnection? _current;
    private volatile string? _problem;

    public ModelConnections(string directory, SecretVault secrets, string origin)
    {
        _path = Path.Combine(directory, "model.json");
        _secrets = secrets;
        _origin = origin;
        _openRouter = TestEndpoint("AORG_OPENROUTER_URL") ?? new Uri(OpenRouterProviders.DefaultEndpoint).GetLeftPart(UriPartial.Authority);
        _copilot = TestEndpoint("AORG_COPILOT_URL") ?? GitHubCopilotProviders.DefaultEndpoint;
        _current = DesktopFiles.ReadJson<ModelConnection>(_path);
        Prices = new ModelPrices(() => _current, $"{_openRouter}/api/v1/models");
    }

    public ModelPrices Prices { get; }
    public ModelConnection? Current => _current;
    /// <summary>Why the connection doesn't work any more, when the service said so.</summary>
    public string? Problem => _problem;

    /// <summary>Only with a separate data directory: a stray variable must not send a real key elsewhere.</summary>
    private static string? TestEndpoint(string variable)
        => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DesktopFiles.HomeVariable))
            && Environment.GetEnvironmentVariable(variable) is { Length: > 0 } url ? url.TrimEnd('/') : null;

    // ---------------------------------------------------------------- connecting

    /// <summary>Starts OpenRouter's sign-in and returns the page to open. PKCE: the code it sends back is useless without the verifier kept here.</summary>
    /// <param name="approved">The owner signed for changing live organizations, so finishing may reach them.</param>
    public string BeginOpenRouter(ModelConnectionRequest request, bool approved)
    {
        foreach (var (key, old) in _signIns)
            if (old.ExpiresAt < DateTimeOffset.UtcNow) _signIns.TryRemove(key, out _);
        var state = Random();
        var verifier = Random();
        _signIns[state] = new(verifier, Model(request.AgentModel, AgentModelDefault), Model(request.JudgeModel, JudgeModelDefault), DateTimeOffset.UtcNow + SignInLifetime, approved);
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return $"{_openRouter}/auth?callback_url={Uri.EscapeDataString(_origin + CallbackPath)}&code_challenge={challenge}&code_challenge_method=S256&state={state}&key_label=aorg";
    }

    /// <summary>Finishes the sign-in. Returns `connected`, or why nothing was stored: `declined`, `expired` or `failed`.</summary>
    public async Task<string> CompleteOpenRouterAsync(string? code, string? state, string? error, Func<bool, Action, Task> change, CancellationToken ct)
    {
        // One use, whatever happens next. OpenRouter doesn't send the state back when the person declines.
        var known = !string.IsNullOrEmpty(state) && _signIns.TryRemove(state, out var signIn) ? signIn : null;
        if (!string.IsNullOrEmpty(error)) return "declined";
        if (known is null || known.ExpiresAt < DateTimeOffset.UtcNow) return "expired";
        if (string.IsNullOrEmpty(code)) return "declined";
        try
        {
            using var reply = await _http.PostAsJsonAsync($"{_openRouter}/api/v1/auth/keys", new { code, code_verifier = known.Verifier, code_challenge_method = "S256" }, ct).ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode || (await reply.Content.ReadFromJsonAsync<JsonObject>(ct).ConfigureAwait(false))?["key"]?.GetValue<string>() is not { Length: >= SecretVault.MinLength } key)
                return "failed";
            var next = new ModelConnection(OpenRouter, $"{_openRouter}/api/v1", known.AgentModel, known.JudgeModel, DateTimeOffset.UtcNow);
            await change(known.Approved, () => Save(next, key)).ConfigureAwait(false);
            return "connected";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException) { return "failed"; }
    }

    /// <summary>Connects with a key the owner typed. A key the service rejects is not stored.</summary>
    public async Task ConnectAsync(ModelConnectionRequest request, Func<Action, Task> change, CancellationToken ct)
    {
        var key = request.Key?.Trim() ?? "";
        SecretVault.Validate("key", key);
        if (key.Any(char.IsWhiteSpace) || key.Any(char.IsControl)) throw new ArgumentException("That doesn't look like a key: it contains spaces.");
        ModelConnection next;
        if (request.Provider == Copilot)
            next = new(Copilot, _copilot, Model(request.AgentModel, CopilotModelDefault), null, DateTimeOffset.UtcNow);
        else if (request.Provider == ApiKey)
        {
            var endpoint = string.IsNullOrWhiteSpace(request.Endpoint) ? $"{_openRouter}/api/v1" : request.Endpoint.Trim().TrimEnd('/');
            OutboundHttp.Check(Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ? uri : throw new ArgumentException("Give the service's full web address, starting with https://."));
            var own = !IsOpenRouter(endpoint);
            if (own && string.IsNullOrWhiteSpace(request.AgentModel)) throw new ArgumentException("Name the model agents should use on that service.");
            if (request.InputUsdPer1M is < 0 or > 10_000 || request.OutputUsdPer1M is < 0 or > 10_000 || request.InputUsdPer1M is null != request.OutputUsdPer1M is null)
                throw new ArgumentException("Give both prices in US dollars per million tokens, or neither.");
            next = new(ApiKey, endpoint, Model(request.AgentModel, AgentModelDefault),
                string.IsNullOrWhiteSpace(request.JudgeModel) ? own ? request.AgentModel!.Trim() : JudgeModelDefault : request.JudgeModel.Trim(),
                DateTimeOffset.UtcNow, request.InputUsdPer1M, request.OutputUsdPer1M);
        }
        else throw new ArgumentException("Choose openrouter, copilot or api_key.");

        using var probe = new HttpRequestMessage(HttpMethod.Get, $"{next.Endpoint}/{(IsOpenRouter(next.Endpoint) ? "key" : "models")}");
        probe.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (next.Kind == Copilot) probe.Headers.Add("Copilot-Integration-Id", GitHubCopilotProviders.DefaultIntegrationId);
        try
        {
            using var reply = await _http.SendAsync(probe, ct).ConfigureAwait(false);
            if (reply.StatusCode == HttpStatusCode.Unauthorized) throw new ArgumentException($"{next.Label} didn't accept that key. Nothing was stored.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
        {
            throw new ArgumentException($"{next.Label} can't be reached, so the key wasn't checked or stored.");
        }
        await change(() => Save(next, key)).ConfigureAwait(false);
    }

    private bool IsOpenRouter(string endpoint) => new Uri(endpoint).GetLeftPart(UriPartial.Authority) == new Uri(_openRouter).GetLeftPart(UriPartial.Authority);

    public void Disconnect()
    {
        File.Delete(_path);
        _current = null;
        _problem = null;
        _secrets.Remove(SecretName);
    }

    private void Save(ModelConnection connection, string key)
    {
        _secrets.Set(SecretName, key);
        DesktopFiles.WritePrivateJson(_path, connection);
        _problem = null;
        _current = connection;
    }

    /// <summary>Remembers when the service rejects the connection's key, so the owner hears "connect again" instead of a stream of failures.</summary>
    public void Report(string provider, Exception? failure)
    {
        if (_current is not { } current || !string.Equals(provider, current.Driver, StringComparison.OrdinalIgnoreCase)) return;
        if (failure is null) _problem = null;
        else if (Status(failure) is 401) _problem = $"{current.Label} no longer accepts the stored key. Connect it again.";
        else if (Status(failure) is 402) _problem = $"{current.Label} says the account is out of credit.";
    }

    private static int? Status(Exception? ex) => ex switch
    {
        null => null,
        HttpRequestException { StatusCode: { } status } => (int)status,
        System.ClientModel.ClientResultException { Status: > 0 } result => result.Status,
        _ => Status(ex.InnerException)
    };

    // ---------------------------------------------------------------- using it

    public static string Unlimitable(string provider) => $"The model provider '{provider}' can't be used here, because its spending can't be limited.";

    private static bool HasFallback<T>(IReadOnlyDictionary<string, T> tiers, string last) => tiers.ContainsKey("*") || tiers.ContainsKey("default") || tiers.ContainsKey(last);

    /// <summary>
    /// Points every model tier the organization's bindings don't define at the connection. A provider section is taken whole
    /// from one side: mixing them could send this connection's key to an address from the bindings.
    /// </summary>
    public OrgBindingsConfig ApplyTo(OrgBindingsConfig config, OrgSpec spec)
    {
        if (spec.Agents.Count + spec.Judges.Count == 0) return config;
        var current = _current;
        var key = current is null ? null : _secrets.Find(SecretName);
        var models = new Dictionary<string, ModelTierEntry>(config.ModelTiers, StringComparer.Ordinal);
        var judges = new Dictionary<string, DecisionTierEntry>(config.DecisionTiers, StringComparer.Ordinal);
        if (!HasFallback(models, "default-llm"))
            models["*"] = key is null ? new("none", Provider: UnconnectedModelDriver.Provider) : new(current!.AgentModel, Provider: current.Driver);
        if (!HasFallback(judges, "default-judge"))
            judges["*"] = key is null || current!.JudgeModel is null ? new("none", Provider: UnconnectedModelDriver.Provider) : new(current.JudgeModel, Provider: current.Driver);
        var providers = new Dictionary<string, IReadOnlyDictionary<string, string>>(config.Providers, StringComparer.OrdinalIgnoreCase);
        if (key is not null && !providers.ContainsKey(current!.Driver))
            providers[current.Driver] = new Dictionary<string, string>(StringComparer.Ordinal) { ["api_key"] = key, ["endpoint"] = current.Endpoint };
        return config with { ModelTiers = models, DecisionTiers = judges, Providers = providers };
    }

    /// <summary>Whether an organization's AI depends on this connection, given its own bindings.</summary>
    public bool ServesOrg(OrgSpec spec, OrgBindingsConfig? own)
    {
        if (spec.Agents.Count + spec.Judges.Count == 0) return false;
        // Not only the service connected now: the next one can be of the other kind.
        bool Mine(string? provider) => provider is null
            || (OpenRouterProviders.IsOpenRouter(provider) || string.Equals(provider, GitHubCopilotProviders.Name, StringComparison.OrdinalIgnoreCase))
                && own?.Providers.ContainsKey(provider) != true;
        var summarizers = (own?.AgentCompactions?.Values ?? []).Append(own?.ThreadCompaction).Select(c => c?.SummarizerTier).Where(t => !string.IsNullOrWhiteSpace(t));
        return spec.Agents.Select(a => a.ModelTier).Concat(summarizers).Any(t => Mine(Resolve(own?.ModelTiers, t, "default-llm")?.Provider))
            || spec.Judges.Any(j => Mine(Resolve(own?.DecisionTiers, j.DecisionTier, "default-judge")?.Provider));
    }

    private static T? Resolve<T>(IReadOnlyDictionary<string, T>? tiers, string? name, string last) where T : class
        => tiers is null ? null
            : name is not null && tiers.TryGetValue(name, out var own) ? own
            : tiers.GetValueOrDefault("*") ?? tiers.GetValueOrDefault("default") ?? tiers.GetValueOrDefault(last);

    /// <summary>Why the organization's AI parts can't run as configured, or null when they can.</summary>
    public string? ProblemFor(OrgSpec spec, OrgRuntimeConfig config)
    {
        if (spec.Agents.Count == 0 && spec.Judges.Count == 0) return null;
        var agents = spec.Agents.Where(a => !config.TryResolveModelTier(a.ModelTier, out var tier) || tier.Provider == UnconnectedModelDriver.Provider).Select(a => a.Name).ToList();
        var judges = spec.Judges.Where(j => !config.TryResolveDecisionTier(j.DecisionTier, out var tier) || tier.Provider == UnconnectedModelDriver.Provider).Select(j => j.Name).ToList();
        if (_current is not null && agents.Count == 0 && judges.Count > 0) return JudgeMessage(string.Join(", ", judges));
        if (agents.Count + judges.Count > 0) return $"It uses AI ({string.Join(", ", agents.Concat(judges))}) and no AI model is connected.";
        var used = spec.Agents.Select(a => config.TryResolveModelTier(a.ModelTier, out var tier) ? tier.Provider : null)
            .Concat(spec.Judges.Select(j => config.TryResolveDecisionTier(j.DecisionTier, out var tier) ? tier.Provider : null)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (used.Contains("copilot_sdk")) return Unlimitable("copilot_sdk");
        foreach (var driver in OrgModelDriverRegistry.CreateAll(config).Where(d => used.Contains(d.Name)))
            try { driver.Validate(config); }
            catch (Exception ex) when (ex is OrgBindingsValidationException or InvalidOperationException) { return ex.Message; }
        return used.Contains(_current?.Driver) ? _problem : null;
    }

    public UnconnectedModelDriver Unconnected(string link) => new(
        $"No AI model is connected, so this agent can't run. The owner can connect one at {link}",
        _current is null ? $"No AI model is connected, so this judge can't run. The owner can connect one at {link}" : JudgeMessage("This judge"));

    private string JudgeMessage(string who) => $"{who} can't run on {_current?.Label}, which doesn't support judges. Connect OpenRouter or another service with a key instead.";

    private static string Model(string? chosen, string fallback)
    {
        if (string.IsNullOrWhiteSpace(chosen)) return fallback;
        var name = chosen.Trim();
        return name.Length <= 200 && !name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ? name : throw new ArgumentException("A model's name can't contain spaces.");
    }

    private static string Random() => Base64Url(RandomNumberGenerator.GetBytes(32));
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
