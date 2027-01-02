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
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Server;

/// <summary>The AI service every organization here uses unless its own bindings say otherwise. The key itself is a secret, not part of this.</summary>
internal sealed record ModelConnection(string Kind, string Endpoint, string AgentModel, string? JudgeModel, DateTimeOffset ConnectedAt,
    decimal? InputUsdPer1M = null, decimal? OutputUsdPer1M = null, string? ProviderLabel = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? Settings = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ModelKeyHeader KeyHeader = ModelKeyHeader.Bearer)
{
    /// <summary>The model driver behind it. The OpenRouter driver also speaks to any other OpenAI-compatible service.</summary>
    [JsonIgnore]
    public string Driver => Kind switch
    {
        ModelConnections.Copilot => "github_copilot",
        ModelConnections.ApiKey => "openrouter",
        _ => Kind
    };

    [JsonIgnore]
    public string Label => Kind switch
    {
        ModelConnections.OpenRouter => "OpenRouter",
        ModelConnections.Copilot => "GitHub Copilot",
        _ => ProviderLabel ?? new Uri(Endpoint).Host
    };

    public bool Uses(string provider, string model)
        => string.Equals(provider, Driver, StringComparison.OrdinalIgnoreCase) && (model == AgentModel || model == JudgeModel);
}

internal sealed record ModelConnectionRequest(string? Provider, string? Key, string? Endpoint, string? AgentModel, string? JudgeModel,
    decimal? InputUsdPer1M, decimal? OutputUsdPer1M, IReadOnlyDictionary<string, string>? Settings = null);

/// <summary>Connects an AI service: OpenRouter's sign-in, a GitHub token for Copilot, or a key for any OpenAI-compatible service.</summary>
internal sealed class ModelConnections
{
    public const string OpenRouter = "openrouter", Copilot = "copilot", ApiKey = "api_key";
    public const string CallbackPath = "/owner/model/callback";
    public const string SecretName = "model.key";

    // OpenRouter's "latest" names follow a model family, so a default doesn't stop working when a version is retired.
    // Judges read one digit and its probability: that takes a model that answers without reasoning first.
    private const string AgentModelDefault = "~anthropic/claude-sonnet-latest", JudgeModelDefault = "openai/gpt-4o-mini";
    private static readonly TimeSpan SignInLifetime = TimeSpan.FromMinutes(10);

    private const string Document = "model", ProblemDocument = "model-problem";

    private sealed record SignIn(string Verifier, string AgentModel, string JudgeModel, bool Approved);
    private sealed record Rejection(string Text);

    private readonly IHostStore _store;
    private readonly SecretVault _secrets;
    private readonly string _origin;
    private readonly string? _openRouter;
    private string RouterOrigin => _openRouter ?? throw new InvalidOperationException("OpenRouter is unavailable.");
    private readonly Dictionary<string, IModelKeyConnectionProvider> _keyProviders = new(StringComparer.Ordinal);
    private readonly string? _testCopilot;
    public bool OffersOpenRouter => _openRouter is not null && _policy?.Models.Contains(OpenRouter) != false;
    public IEnumerable<object> KeyForms => _keyProviders.Select(pair => new
    {
        provider = pair.Key,
        form = pair.Value.KeyForm,
        settings = (pair.Value as IModelConfiguredConnectionProvider)?.Settings ?? [],
        keyHeader = Header(pair.Value).ToString()
    });
    private readonly OutboundHttp _outbound;
    private readonly HttpClient _http;
    private readonly AutoOrg.Plugin.Abstractions.ServerProviders? _plugins;
    private readonly HostedPluginPolicy? _policy;

    public ModelConnections(IHostStore store, SecretVault secrets, string origin, OutboundHttp outbound, bool testing,
        AutoOrg.Plugin.Abstractions.ServerProviders? plugins = null, HostedPluginPolicy? policy = null)
    {
        _plugins = plugins;
        _policy = policy;
        _store = store;
        _secrets = secrets;
        _origin = origin;
        _outbound = outbound;
        _http = outbound.Create(TimeSpan.FromSeconds(30));
        // Only when testing: a stray variable must not send a real key elsewhere.
        string? TestEndpoint(string variable) => testing && Environment.GetEnvironmentVariable(variable) is { Length: > 0 } url ? url.TrimEnd('/') : null;
        var models = (plugins ?? ServerPlugins.ControlPlane).Models;
        var router = models.OfType<IModelConnectionProvider>().FirstOrDefault(p => p.Name == OpenRouter);
        if (router is not null)
            _openRouter = TestEndpoint("AORG_OPENROUTER_URL") ?? new Uri(router.DefaultEndpoint).GetLeftPart(UriPartial.Authority);
        _testCopilot = TestEndpoint("AORG_COPILOT_URL");
        foreach (var factory in models.OfType<IModelKeyConnectionProvider>())
        {
            if (policy?.Models.Contains(factory.Name) == false) continue;
            // Keep the original wire name and stored documents for existing Copilot connections.
            if (factory.Name is OpenRouter or ApiKey or Copilot)
                throw new InvalidOperationException($"Reserved model connection name '{factory.Name}'.");
            if (factory is IModelConfiguredConnectionProvider configured)
                ValidateDescriptor(configured);
            _keyProviders.Add(factory.Name == "github_copilot" ? Copilot : factory.Name, factory);
        }
        Prices = new ModelPrices(() => Current, (router as IModelCatalogProvider)?.CatalogUrl(RouterOrigin), _plugins);
    }

    public ModelPrices Prices { get; }
    public ModelConnection? Current => _store.Read<ModelConnection>(Document);
    /// <summary>Why the connection doesn't work any more, when the service said so.</summary>
    public string? Problem => _store.Read<Rejection>(ProblemDocument)?.Text;

    private static ModelKeyHeader Header(IModelKeyConnectionProvider? factory)
        => (factory as IModelConfiguredConnectionProvider)?.KeyHeader ?? ModelKeyHeader.Bearer;

    private static void ValidateDescriptor(IModelConfiguredConnectionProvider provider)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "endpoint", "base_url", "api_key" };
        if (!Enum.IsDefined(provider.KeyHeader) || provider.Settings is null || provider.Settings.Any(field =>
                field is null || string.IsNullOrWhiteSpace(field.Name)
                || !System.Text.RegularExpressions.Regex.IsMatch(field.Name, @"\A[a-z][a-z0-9_]*\z")
                || !names.Add(field.Name) || string.IsNullOrWhiteSpace(field.Label)
                || field.Choices is not { Count: > 0 } || field.Choices.Distinct(StringComparer.Ordinal).Count() != field.Choices.Count
                || field.Choices.Any(value => string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Any(char.IsControl))))
            throw new InvalidOperationException($"Invalid model connection descriptor for '{provider.Name}'.");
    }

    private static bool Matches(IModelKeyConnectionProvider? factory, IReadOnlyDictionary<string, string>? settings)
    {
        var fields = (factory as IModelConfiguredConnectionProvider)?.Settings ?? [];
        return (settings?.Count ?? 0) == fields.Count && fields.All(field =>
            settings!.TryGetValue(field.Name, out var value) && field.Choices.Contains(value, StringComparer.Ordinal));
    }

    // ---------------------------------------------------------------- connecting

    /// <summary>Starts OpenRouter's sign-in and returns the page to open. PKCE: the code it sends back is useless without the verifier kept here.</summary>
    /// <param name="approved">The owner signed for changing live organizations, so finishing may reach them.</param>
    public string BeginOpenRouter(ModelConnectionRequest request, bool approved)
    {
        _policy?.RequireProvider("Sign-in", OpenRouter);
        if (request.Settings is { Count: > 0 }) throw new ArgumentException("OpenRouter sign-in does not accept settings.");
        var state = Random();
        var verifier = Random();
        _store.Keep($"model-sign-in/{state}", new SignIn(verifier, Model(request.AgentModel, AgentModelDefault), Model(request.JudgeModel, JudgeModelDefault), approved), SignInLifetime);
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return ServerPlugins.Model<IModelSignInProvider>(OpenRouter, _plugins).AuthorizationUrl(RouterOrigin, _origin + CallbackPath, challenge, state);
    }

    /// <summary>Finishes the sign-in. Returns `connected`, or why nothing was stored: `declined`, `expired` or `failed`.</summary>
    public async Task<string> CompleteOpenRouterAsync(string? code, string? state, string? error, Func<bool, Action, Task> change, CancellationToken ct)
    {
        // One use, whatever happens next. OpenRouter doesn't send the state back when the person declines.
        _policy?.RequireProvider("Sign-in", OpenRouter);
        var known = string.IsNullOrEmpty(state) ? null : _store.Take<SignIn>($"model-sign-in/{state}");
        if (!string.IsNullOrEmpty(error)) return "declined";
        if (known is null) return "expired";
        if (string.IsNullOrEmpty(code)) return "declined";
        try
        {
            if (await ServerPlugins.Model<IModelSignInProvider>(OpenRouter, _plugins).ExchangeAsync(_http, RouterOrigin, code, known.Verifier, ct).ConfigureAwait(false) is not { Length: >= SecretVault.MinLength } key)
                return "failed";
            var next = new ModelConnection(OpenRouter, $"{RouterOrigin}/api/v1", known.AgentModel, known.JudgeModel, DateTimeOffset.UtcNow);
            await change(known.Approved, () => Save(next, key)).ConfigureAwait(false);
            return "connected";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException) { return "failed"; }
    }

    /// <summary>Connects with a key the owner typed. A key the service rejects is not stored.</summary>
    public async Task ConnectAsync(ModelConnectionRequest request, Func<Action, Task> change, CancellationToken ct)
    {
        _keyProviders.TryGetValue(request.Provider ?? "", out var factory);
        var driver = request.Provider == ApiKey ? OpenRouter : factory?.Name ?? request.Provider;
        _policy?.RequireProvider("Model connection", driver ?? "");
        if (factory is null && (request.Provider != ApiKey || !OffersOpenRouter)) throw new ArgumentException("Choose an available model connection.");
        var settings = (request.Settings?.ToDictionary(StringComparer.Ordinal) ?? new Dictionary<string, string>()).AsReadOnly();
        if (!Matches(factory, settings)) throw new ArgumentException("Choose one listed value for each model setting.");
        var key = request.Key?.Trim() ?? "";
        SecretVault.Validate("key", key);
        if (key.Any(char.IsWhiteSpace) || key.Any(char.IsControl)) throw new ArgumentException("That doesn't look like a key: it contains spaces.");
        ModelConnection next;
        if (factory is not null)
        {
            var form = factory.KeyForm;
            var endpoint = request.Provider == Copilot && _testCopilot is not null ? _testCopilot : factory.DefaultEndpoint;
            _outbound.Check(new Uri(endpoint));
            next = new(request.Provider!, endpoint, Model(request.AgentModel, form.AgentModel),
                form.JudgeModel is null ? null : Model(request.JudgeModel, form.JudgeModel), DateTimeOffset.UtcNow,
                ProviderLabel: form.Label, Settings: settings.Count == 0 ? null : settings, KeyHeader: Header(factory));
        }
        else
        {
            var endpoint = string.IsNullOrWhiteSpace(request.Endpoint) ? $"{RouterOrigin}/api/v1" : request.Endpoint.Trim().TrimEnd('/');
            _outbound.Check(Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ? uri : throw new ArgumentException("Give the service's full web address, starting with https://."));
            var own = !IsOpenRouter(endpoint);
            if (own && string.IsNullOrWhiteSpace(request.AgentModel)) throw new ArgumentException("Name the model agents should use on that service.");
            if (request.InputUsdPer1M is < 0 or > 10_000 || request.OutputUsdPer1M is < 0 or > 10_000 || request.InputUsdPer1M is null != request.OutputUsdPer1M is null)
                throw new ArgumentException("Give both prices in US dollars per million tokens, or neither.");
            next = new(ApiKey, endpoint, Model(request.AgentModel, AgentModelDefault),
                string.IsNullOrWhiteSpace(request.JudgeModel) ? own ? request.AgentModel!.Trim() : JudgeModelDefault : request.JudgeModel.Trim(),
                DateTimeOffset.UtcNow, request.InputUsdPer1M, request.OutputUsdPer1M);
        }

        using var probe = factory is IModelConfiguredConnectionProvider configured
            ? configured.Probe(next.Endpoint, settings)
            : ServerPlugins.Model<IModelConnectionProvider>(next.Driver, _plugins).Probe(next.Endpoint, factory is not null || IsOpenRouter(next.Endpoint));
        if (factory is IModelConfiguredConnectionProvider && (probe.RequestUri is not { IsAbsoluteUri: true } probeUri
            || probeUri.GetLeftPart(UriPartial.Authority) != new Uri(next.Endpoint).GetLeftPart(UriPartial.Authority)))
            throw new InvalidOperationException("The model connection probe must use its registered service address.");
        switch (next.KeyHeader)
        {
            case ModelKeyHeader.Bearer: probe.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key); break;
            case ModelKeyHeader.ApiKey: probe.Headers.Add("api-key", key); break;
            case ModelKeyHeader.XApiKey: probe.Headers.Add("x-api-key", key); break;
            case ModelKeyHeader.SubscriptionKey: probe.Headers.Add("Ocp-Apim-Subscription-Key", key); break;
            default: throw new InvalidOperationException("Unknown model key header.");
        }
        try
        {
            using var reply = await _http.SendAsync(probe, ct).ConfigureAwait(false);
            if (reply.StatusCode == HttpStatusCode.Unauthorized || (factory is not null && !reply.IsSuccessStatusCode)) throw new ArgumentException($"{next.Label} didn't accept that key. Nothing was stored.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
        {
            throw new ArgumentException($"{next.Label} can't be reached, so the key wasn't checked or stored.");
        }
        await change(() => Save(next, key)).ConfigureAwait(false);
    }

    private bool IsOpenRouter(string endpoint) => new Uri(endpoint).GetLeftPart(UriPartial.Authority) == new Uri(RouterOrigin).GetLeftPart(UriPartial.Authority);

    public void Disconnect()
    {
        _store.Delete(Document);
        _store.Delete(ProblemDocument);
        _secrets.Remove(SecretName);
    }

    private void Save(ModelConnection connection, string key)
    {
        _secrets.Set(SecretName, key);
        _store.Update<ModelConnection>(Document, _ => connection);
        _store.Delete(ProblemDocument);
    }

    /// <summary>Remembers when the service rejects the connection's key, so the owner hears "connect again" instead of a stream of failures.</summary>
    public void Report(string provider, Exception? failure)
    {
        if (Current is not { } current || !string.Equals(provider, current.Driver, StringComparison.OrdinalIgnoreCase)) return;
        var problem = Status(failure) switch
        {
            401 => $"{current.Label} no longer accepts the stored key. Connect it again.",
            402 => $"{current.Label} says the account is out of credit.",
            _ => null
        };
        if (problem is not null) _store.Update<Rejection>(ProblemDocument, known => known?.Text == problem ? null : new(problem));
        else if (failure is null && Problem is not null) _store.Delete(ProblemDocument);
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
        var current = Current;
        var available = current?.Kind is OpenRouter or ApiKey ? OffersOpenRouter
            : current is not null && _keyProviders.TryGetValue(current.Kind, out var factory)
                && Header(factory) == current.KeyHeader && Matches(factory, current.Settings);
        var key = available ? _secrets.Find(SecretName) : null;
        var models = new Dictionary<string, ModelTierEntry>(config.ModelTiers, StringComparer.Ordinal);
        var judges = new Dictionary<string, DecisionTierEntry>(config.DecisionTiers, StringComparer.Ordinal);
        if (!HasFallback(models, "default-llm"))
            models["*"] = key is null ? new("none", Provider: UnconnectedModelDriver.Provider) : new(current!.AgentModel, Provider: current.Driver);
        if (!HasFallback(judges, "default-judge"))
            judges["*"] = key is null || current!.JudgeModel is null ? new("none", Provider: UnconnectedModelDriver.Provider) : new(current.JudgeModel, Provider: current.Driver);
        var providers = new Dictionary<string, IReadOnlyDictionary<string, string>>(config.Providers, StringComparer.OrdinalIgnoreCase);
        if (key is not null && !providers.ContainsKey(current!.Driver))
        {
            var section = new Dictionary<string, string>(StringComparer.Ordinal) { ["api_key"] = key, ["endpoint"] = current.Endpoint };
            if (current.Kind is not (OpenRouter or ApiKey) && current.Settings is { } settings)
                foreach (var pair in settings) section.Add(pair.Key, pair.Value);
            providers[current.Driver] = section;
        }
        return config with { ModelTiers = models, DecisionTiers = judges, Providers = providers };
    }

    /// <summary>Whether an organization's AI depends on this connection, given its own bindings.</summary>
    public bool ServesOrg(OrgSpec spec, OrgBindingsConfig? own)
    {
        if (spec.Agents.Count + spec.Judges.Count == 0) return false;
        // Approval also covers switching to any other available provider.
        bool Mine(string? provider) => provider is null
            || (string.Equals(provider.Trim(), OpenRouter, StringComparison.OrdinalIgnoreCase)
                || _keyProviders.Values.Any(p => string.Equals(p.Name, provider.Trim(), StringComparison.OrdinalIgnoreCase)))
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
        var current = Current;
        if (current is not null && agents.Count == 0 && judges.Count > 0) return JudgeMessage(string.Join(", ", judges));
        if (agents.Count + judges.Count > 0) return $"It uses AI ({string.Join(", ", agents.Concat(judges))}) and no AI model is connected.";
        var used = spec.Agents.Select(a => config.TryResolveModelTier(a.ModelTier, out var tier) ? tier.Provider : null)
            .Concat(spec.Judges.Select(j => config.TryResolveDecisionTier(j.DecisionTier, out var tier) ? tier.Provider : null)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (used.Contains("copilot_sdk")) return Unlimitable("copilot_sdk");
        var plugins = _plugins ?? ServerPlugins.ControlPlane;
        config = config with { Plugins = plugins };
        foreach (var factory in plugins.Models.Where(f => used.Contains(f.Name)))
        {
            try
            {
                _policy?.RequireProvider("Model validation", factory.Name);
                var driver = _policy is null ? factory.Create(config)
                    : ServerPlugins.Model<IModelConnectionProvider>(factory.Name, plugins).Create(config, _http);
                try { driver.Validate(config); }
                finally { driver.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            }
            catch (Exception ex) when (ex is OrgBindingsValidationException or InvalidOperationException) { return ex.Message; }
        }
        return used.Contains(current?.Driver) ? Problem : null;
    }

    public UnconnectedModelDriver Unconnected(string link) => new(
        $"No AI model is connected, so this agent can't run. The owner can connect one at {link}",
        Current is null ? $"No AI model is connected, so this judge can't run. The owner can connect one at {link}" : JudgeMessage("This judge"));

    private string JudgeMessage(string who) => $"{who} can't run on {Current?.Label}, which doesn't support judges. Connect OpenRouter or another service with a key instead.";

    private static string Model(string? chosen, string fallback)
    {
        if (string.IsNullOrWhiteSpace(chosen)) return fallback;
        var name = chosen.Trim();
        return name.Length <= 200 && !name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ? name : throw new ArgumentException("A model's name can't contain spaces.");
    }

    private static string Random() => Base64Url(RandomNumberGenerator.GetBytes(32));
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
