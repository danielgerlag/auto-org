using System.Net;

namespace AutoOrg.Server;

/// <summary>
/// What whoever runs `aorg-server --profile hosted` has to say about their server. All of it comes from the environment;
/// every name also works with `_FILE` appended, for a mounted secret.
/// </summary>
internal sealed record HostedOptions
{
    public const string PublicUrlVariable = "AORG_PUBLIC_URL", PostgresVariable = "AORG_POSTGRES", SecretKeysVariable = "AORG_SECRET_KEYS",
        IssuerVariable = "AORG_OIDC_ISSUER", AudienceVariable = "AORG_OIDC_AUDIENCE", ClientIdVariable = "AORG_OIDC_CLIENT_ID",
        ClientSecretVariable = "AORG_OIDC_CLIENT_SECRET", ScopeVariable = "AORG_OIDC_SCOPE", IntrospectionVariable = "AORG_OIDC_INTROSPECTION_URL",
        MaxTokenMinutesVariable = "AORG_OIDC_MAX_TOKEN_MINUTES", TestOutboundVariable = "AORG_TEST_OUTBOUND";

    public required AutoOrg.Plugin.Abstractions.ServerProviders Plugins { get; init; }
    public required HostedPluginPolicy Policy { get; init; }
    public string? PluginDirectory { get; init; }
    /// <summary>Scheme, host and port that people and AI apps use, without a trailing slash.</summary>
    public required string Origin { get; init; }
    public string StorageName { get; init; } = StorageSelection.Default;
    public required IReadOnlyDictionary<string, string> StorageOptions { get; init; }
    public required SecretSealer Sealer { get; init; }
    public required string Issuer { get; init; }
    /// <summary>What an access token must be made out to. The MCP address, unless the provider needs something else.</summary>
    public required string Audience { get; init; }
    public required string ClientId { get; init; }
    public required string ClientSecret { get; init; }
    public string? Scope { get; init; }
    public string? IntrospectionUrl { get; init; }
    public TimeSpan MaxTokenLifetime { get; init; } = TimeSpan.FromHours(1);
    public string BindHost { get; init; } = AutoOrgServerOptions.DefaultBindHost;
    public int Port { get; init; } = 8080;
    /// <summary>`host:port` pairs that organizations may reach although they aren't public. Only on localhost.</summary>
    public IReadOnlySet<string> TestOutbound { get; init; } = new HashSet<string>();

    public string McpUrl => Origin + "/mcp";
    public bool IsLocal => IsLocalOrigin(new Uri(Origin));

    private static bool IsLocalOrigin(Uri uri) => uri.Scheme == Uri.UriSchemeHttp && uri.Host == "localhost";

    /// <summary>Reads and checks everything, and reports all that is wrong at once.</summary>
    public static HostedOptions Read(Func<string, string?> variable, string? pluginDirectory = null)
    {
        var problems = new List<string>();
        string? Optional(string name)
        {
            if (variable(name) is { Length: > 0 } value) return value.Trim();
            if (variable(name + "_FILE") is not { Length: > 0 } path) return null;
            try { return File.ReadAllText(path).Trim() is { Length: > 0 } text ? text : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{name}_FILE can't be read: {ex.Message}");
                return null;
            }
        }
        string Required(string name, string what)
        {
            if (Optional(name) is { } value) return value;
            problems.Add($"{name} is missing: {what}");
            return "";
        }
        T Checked<T>(Func<T> read, T fallback)
        {
            try { return read(); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
            {
                problems.Add(ex.Message);
                return fallback;
            }
        }
        string Address(string name, string value)
        {
            if (value.Length == 0) return "";
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) return value;
            problems.Add($"{name} must be an https:// address.");
            return "";
        }

        var publicUrl = Required(PublicUrlVariable, "the https address people and AI apps use for this server");
        var origin = "";
        if (publicUrl.Length > 0)
        {
            if (Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || IsLocalOrigin(uri))
                && uri is { AbsolutePath: "/", Query: "", Fragment: "", UserInfo: "" } && !IPAddress.TryParse(uri.DnsSafeHost, out _))
                origin = uri.GetLeftPart(UriPartial.Authority);
            else problems.Add($"{PublicUrlVariable} must be https:// and a host name, with nothing after it. Only http://localhost is allowed without https, for trying it out.");
        }
        pluginDirectory ??= Optional("AORG_PLUGIN_DIR");
        var plugins = ServerPlugins.Load(pluginDirectory);
        var storageName = Optional("AORG_HOSTED_STORAGE") ?? StorageSelection.Default;
        var storage = ServerPlugins.Storage(storageName, plugins);
        var defaults = storage.Features().RequireHosted(storage.Name, plugins.Exports);
        var policy = HostedPluginPolicy.Create(plugins, variable("AORG_HOSTED_PLUGIN_EXPORTS")?.Trim() ?? Optional("AORG_HOSTED_PLUGIN_EXPORTS"),
            Optional("AORG_HOSTED_MEMORY_ROOT"), defaults);
        var connection = Optional("AORG_HOSTED_STORAGE_CONNECTION")
            ?? (storageName.Equals(StorageSelection.Default, StringComparison.OrdinalIgnoreCase) ? Optional(PostgresVariable) : null);
        var settings = connection is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["connection_string"] = connection };
        Checked(() => { storage.ValidateHosted(settings, variable); return true; }, false);

        var port = Optional("AORG_PORT") is { } text ? int.TryParse(text, out var number) && number is > 0 and < 65536 ? number : 0 : 8080;
        if (port == 0) problems.Add("AORG_PORT must be from 1 to 65535.");
        var minutes = Optional(MaxTokenMinutesVariable) is { } limit ? int.TryParse(limit, out var m) && m is > 0 and <= 1440 ? m : 0 : 60;
        if (minutes == 0) problems.Add($"{MaxTokenMinutesVariable} must be from 1 to 1440.");
        var outbound = Optional(TestOutboundVariable);
        if (outbound is not null && (origin.Length == 0 || !IsLocalOrigin(new Uri(origin)))) problems.Add($"{TestOutboundVariable} is only for a server on http://localhost.");

        var keys = Required(SecretKeysVariable, "one or more 32-byte keys in base64, separated by commas; the first one encrypts. Make one with `openssl rand -base64 32`");
        var options = new HostedOptions
        {
            Plugins = plugins,
            Policy = policy,
            PluginDirectory = pluginDirectory,
            Origin = origin,
            StorageName = storage.Name,
            StorageOptions = settings,
            Sealer = keys.Length == 0 ? null! : Checked(() => new SecretSealer(keys.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)), null!),
            Issuer = Address(IssuerVariable, Required(IssuerVariable, "the address of your OpenID provider")),
            Audience = Optional(AudienceVariable) ?? origin + "/mcp",
            ClientId = Required(ClientIdVariable, "the client your provider knows this server's approval pages as"),
            ClientSecret = Required(ClientSecretVariable, "that client's secret"),
            Scope = Optional(ScopeVariable),
            IntrospectionUrl = Optional(IntrospectionVariable) is { } introspection ? Address(IntrospectionVariable, introspection) : null,
            MaxTokenLifetime = TimeSpan.FromMinutes(Math.Max(1, minutes)),
            BindHost = Optional("AORG_HOST") ?? AutoOrgServerOptions.DefaultBindHost,
            Port = port,
            TestOutbound = (outbound ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal)
        };
        return problems.Count == 0 ? options
            : throw new InvalidOperationException("The hosted server isn't configured correctly:\n" + string.Join("\n", problems.Select(p => $"  - {p}")));
    }
}
