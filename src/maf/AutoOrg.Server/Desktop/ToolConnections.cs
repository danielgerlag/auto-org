using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;
using AutoOrg.Core;
using AutoOrg.Runtime;
using ModelContextProtocol;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AutoOrg.Server;

/// <summary>What an AI app asked to connect: an MCP server at a web address, or a program on this computer.</summary>
internal sealed record ToolTarget(string Name, string? Url = null, IReadOnlyDictionary<string, string>? Headers = null,
    string? Command = null, IReadOnlyList<string>? Args = null, IReadOnlyDictionary<string, string>? Env = null)
{
    public string Describe() => Url ?? string.Join(' ', new[] { Command! }.Concat(Args ?? []));

    /// <summary>Everything that decides what happens. A variable can change what a program does, so it is part of what is approved.</summary>
    public string DescribeFully() => string.Join('\n', (Env ?? Headers ?? new Dictionary<string, string>()).Select(v => $"{v.Key} = {v.Value}").Prepend(Describe()));

    public bool SameAs(ToolTarget other) => JsonSerializer.Serialize(this) == JsonSerializer.Serialize(other);

    public IReadOnlyList<string> Secrets()
        => DesktopProfile.SecretNames(string.Join('\n', (Headers?.Values ?? []).Concat(Env?.Values ?? []).Concat(Args ?? []).Append(Command)));

    public ToolBindingEntry ToBinding() => Url is not null
        ? new("mcp", "http", Url: Url, TimeoutSeconds: 60, Headers: Headers)
        : new("mcp", "stdio", Command, Args, TimeoutSeconds: 60, Env: Env);
}

internal sealed record ConnectedResource(string Uri, string? Name);

internal sealed record ToolConnection(ToolTarget Target, string Status, bool SignIn, McpServerCatalog? Catalog, DateTimeOffset UpdatedAt, string? Problem = null)
{
    public IReadOnlyList<ConnectedResource> Resources { get; init; } = [];
    public IReadOnlyList<ConnectedEvent> Events { get; init; } = [];
    /// <summary>The server tells when one of its resources changes.</summary>
    public bool TellsUpdates { get; init; }
    /// <summary>The names and kinds in what was read once, by what was read. Never a value.</summary>
    public IReadOnlyDictionary<string, JsonElement> Shapes { get; init; } = new Dictionary<string, JsonElement>();
    public const string Connected = "connected", SignInRequired = "sign_in_required", Reconnect = "reconnect";
    public string Name => Target.Name;
}

/// <summary>
/// The outside tools connected to this computer. Remote MCP servers are signed in to as the MCP authorization specification
/// describes, by the official SDK client. One <see cref="RemoteMcpServer"/> is shared by everything that uses the same
/// address, so an expired token is renewed once however many calls wait for it. Tokens are kept as secrets.
/// </summary>
internal sealed partial class ToolConnections : IAsyncDisposable
{
    public const string CallbackPath = "/owner/tools/callback";
    private const int MaxConnections = 100;
    private static readonly TimeSpan SignInLifetime = TimeSpan.FromMinutes(10), CallTimeout = TimeSpan.FromSeconds(60);
    /// <summary>Package runners download a program the first time it is used.</summary>
    private static readonly TimeSpan ProgramTimeout = TimeSpan.FromMinutes(3);

    private const string Document = "tools";
    internal const int MaxSchemaLength = 12_000;

    private sealed record SignIn(string Name, bool Approved);
    private sealed record Answer(string? Code, string? Issuer);
    private sealed record Outcome(string? Problem);

    private readonly IHostStore _store;
    private readonly SecretVault _secrets;
    private readonly SecretRedactor _redactor;
    private readonly OutboundHttp _outbound;
    private readonly string _origin;
    private readonly ConcurrentDictionary<string, RemoteMcpServer> _servers = new(StringComparer.Ordinal);

    public ToolConnections(IHostStore store, SecretVault secrets, SecretRedactor redactor, string origin, OutboundHttp outbound)
    {
        _store = store;
        _secrets = secrets;
        _redactor = redactor;
        _outbound = outbound;
        _origin = origin;
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]{0,39}\z")]
    private static partial Regex ValidName();

    public ToolTarget Validate(ToolTarget target)
    {
        if (!ValidName().IsMatch(target.Name)) throw new ArgumentException("Give a short name: 1 to 40 letters, digits, - or _, starting with a letter.");
        if (string.IsNullOrWhiteSpace(target.Url) == string.IsNullOrWhiteSpace(target.Command)) throw new ArgumentException("Give either url or command.");
        if (string.IsNullOrWhiteSpace(target.Url)) return ProgramsAllowed ? target with { Url = null, Headers = null }
            : throw new ArgumentException("This server doesn't run programs for you. Give the url of an MCP server instead.");
        if (target.Url.Contains("${", StringComparison.Ordinal)) throw new ArgumentException("Put secrets in headers, not in the address.");
        if (!Uri.TryCreate(target.Url, UriKind.Absolute, out var uri)) throw new ArgumentException("url must be a full web address, such as https://example.com/mcp.");
        _outbound.Check(uri);
        return target with { Command = null, Args = null, Env = null };
    }

    /// <summary>Whether a tool may be a program that runs next to the host. Never on a server that several people use.</summary>
    public required TurnShare SlowLocks { get; init; }
    public bool ProgramsAllowed { get; init; } = true;

    private List<ToolConnection> All() => _store.Read<List<ToolConnection>>(Document) ?? [];

    public IReadOnlyList<ToolConnection> List() => All().OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public ToolConnection? Find(string name) => All().FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public ToolConnection? ForUrl(string? url) => url is null ? null : All().FirstOrDefault(c => c.Target.Url is { } known && Key(known) == Key(url));

    public static bool IsUsedBy(ToolConnection connection, OrgBindingsConfig? bindings)
        => bindings?.Services.Any(b => connection.Target.Url is { } url
            ? b.Url is not null && Key(b.Url) == Key(url)
            : IsCommand(b.Command, Named(connection.Target.Command)) && (b.Args ?? []).SequenceEqual(Named(connection.Target.Args))) == true;

    /// <summary>With its secrets named the way they are in bindings that were read without them.</summary>
    private static string? Named(string? text) => text is null ? null : DesktopProfile.ResolveSecrets(text, DesktopProfile.UnresolvedSecret);
    private static IEnumerable<string> Named(IReadOnlyList<string>? texts) => (texts ?? []).Select(t => Named(t)!);

    /// <summary>Bindings of a tool keep the doubled backslashes a Windows path is written with.</summary>
    private static bool IsCommand(string? bound, string? command) => command is not null && (bound == command || bound?.Replace(@"\\", @"\", StringComparison.Ordinal) == command);

    /// <summary>The connection a subscription listens through.</summary>
    public ToolConnection? ForSource(ToolBindingEntry source) => source.Url is not null ? ForUrl(source.Url)
        : All().FirstOrDefault(c => c.Target.Command is not null && Named(c.Target.Command) == source.Command && Named(c.Target.Args).SequenceEqual(source.Args ?? []));

    private static string Key(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsoluteUri.TrimEnd('/') : url;

    /// <summary>The name an address's sign-in is stored under.</summary>
    public static string GrantName(string url) => "tool." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key(url))))[..24];

    private void Save(ToolConnection connection) => _store.Update<List<ToolConnection>>(Document, all =>
    {
        all ??= [];
        var at = all.FindIndex(c => c.Name.Equals(connection.Name, StringComparison.OrdinalIgnoreCase));
        if (at < 0 && all.Count >= MaxConnections) throw new InvalidOperationException("Too many tools are connected. Remove one first.");
        if (at < 0) all.Add(connection);
        else all[at] = connection;
        return all;
    });

    // ---------------------------------------------------------------- connecting

    /// <summary>One name means one thing, and one address has one connection.</summary>
    public void RequireFree(ToolTarget target)
    {
        if (Find(target.Name) is { } named && !named.Target.SameAs(target))
            throw new InvalidOperationException($"'{named.Name}' is already connected to {named.Target.Describe()}. Choose another name, or ask the owner to remove it first.");
        if (ForUrl(target.Url) is { } same && !same.Name.Equals(target.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{target.Url} is already connected as '{same.Name}'. Use that name.");
    }

    /// <summary>Asks the server what it can do. A server that needs the owner to sign in is remembered as such.</summary>
    public async Task<ToolConnection> InspectAsync(ToolTarget target, CancellationToken ct)
    {
        RequireFree(target);
        var signedIn = target.Url is not null && _secrets.UpdatedAt(GrantName(target.Url)) is not null;
        ServerOffer offer;
        try
        {
            if (target.Url is null)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(ProgramTimeout);
                offer = await OfferAsync(target.Name, Resolved(target), limit.Token).ConfigureAwait(false);
            }
            else offer = await ServerFor(target.Url, Resolved(target).Headers).OfferAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not ArgumentException)
        {
            if (ReconnectException.In(ex) is { } reconnect) throw reconnect;
            if (target.Url is null || target.Headers is { Count: > 0 } || !RemoteMcpServer.IsUnauthorized(ex))
                throw new InvalidOperationException($"Could not connect to {target.Describe()}: {Explain(ex)}");
            var waiting = new ToolConnection(target, ToolConnection.SignInRequired, true, null, DateTimeOffset.UtcNow);
            Save(waiting);
            return waiting;
        }
        var connected = new ToolConnection(target, ToolConnection.Connected, signedIn, offer.Tools, DateTimeOffset.UtcNow)
        {
            Resources = offer.Resources, Events = offer.Events, TellsUpdates = offer.TellsUpdates, Shapes = Find(target.Name)?.Shapes ?? new Dictionary<string, JsonElement>()
        };
        Save(connected);
        return connected;
    }

    /// <summary>
    /// What a program can do, asked by the same client that runs it for an organization, and what it has to read or tell. That
    /// client accepts programs that follow the protocol less closely, so a problem with the second question doesn't matter.
    /// </summary>
    private static async Task<ServerOffer> OfferAsync(string name, ToolBindingEntry program, CancellationToken ct)
    {
        McpServerCatalog? catalog = null;
        Exception? problem = null;
        using (var tools = new McpToolAdapter(name, program))
            try { catalog = await tools.ListToolsAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { problem = ex; }
        try
        {
            await using var link = await StartAsync(program, ct).ConfigureAwait(false);
            var resources = await RemoteMcpServer.ResourcesAsync(link.Client, ct).ConfigureAwait(false);
            var events = await McpEvents.ListAsync(link, overHttp: false, ct).ConfigureAwait(false);
            if (catalog is not null || resources.Count + events.Count > 0)
                return new(catalog ?? new McpServerCatalog(link.Client.ServerInfo?.Name, link.Client.ServerInfo?.Version, []), resources, events, link.Client.ServerCapabilities.Resources?.Subscribe == true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { problem ??= ex; }
        return catalog is not null ? new(catalog, [], [], false) : throw problem!;
    }

    private ToolBindingEntry Resolved(ToolTarget target) => target.ToBinding() with
    {
        Command = target.Command is { } command ? Resolve(command) : null, Args = target.Args?.Select(Resolve).ToList(),
        Env = target.Env?.ToDictionary(e => e.Key, e => Resolve(e.Value)), Headers = target.Headers?.ToDictionary(h => h.Key, h => Resolve(h.Value))
    };

    public static string ShapeKey(string reads, JsonObject? with) => with is null or { Count: 0 } ? reads : $"{reads} {with.ToJsonString()}";

    /// <summary>Reads something once, and keeps only the names and kinds in it.</summary>
    public async Task<JsonElement> LearnShapeAsync(ToolConnection connection, string? tool, string? resource, JsonObject? with, CancellationToken ct)
    {
        var arguments = with?.ToDictionary(a => a.Key, a => JsonSerializer.SerializeToElement(a.Value), StringComparer.Ordinal) ?? [];
        SourceResult result;
        try { result = await ReadAsync(Resolved(connection.Target), tool, resource, arguments, ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ReconnectException.In(ex) is null)
        {
            if (KnownProblem(ex) is { } known) throw new InvalidOperationException($"Could not read {tool ?? resource}: {known}");
            // What it accepts was published before anything was read, so that can be told.
            var accepts = connection.Catalog?.Tools.FirstOrDefault(t => t.Name == tool)?.InputSchema is { } schema ? JsonSerializer.Serialize(schema) : null;
            throw new InvalidOperationException($"Could not read {tool ?? resource}: it reported an error. Its text isn't shown, because it can contain the user's data."
                + (accepts is null ? "" : $" Check listen_with against what {tool} accepts: {(accepts.Length <= MaxSchemaLength ? accepts : accepts[..MaxSchemaLength] + "…")}"));
        }
        // A service can use what it was sent as a name, and what is kept here isn't a secret store.
        result = result.Redacted(_redactor);
        var shape = JsonSerializer.SerializeToElement(result.Data is null ? "text" : EventMapper.Shape(result.Data));
        var latest = Find(connection.Name) ?? connection;
        Save(latest with { Shapes = latest.Shapes.TakeLast(19).Append(KeyValuePair.Create(ShapeKey(tool ?? resource!, with), shape)).GroupBy(s => s.Key).ToDictionary(g => g.Key, g => g.Last().Value) });
        return shape;
    }

    private string Resolve(string value) => DesktopProfile.ResolveSecrets(value,
        name => _secrets.Find(name) ?? throw new ArgumentException($"Secret '{name}' is not stored yet."));

    internal string Explain(Exception ex)
    {
        if (KnownProblem(ex) is { } known) return known;
        var text = _redactor.Redact(ex.GetBaseException().Message).ReplaceLineEndings(" ");
        return text.Length <= 300 ? text : text[..300] + "…";
    }

    /// <summary>A problem that can be told without repeating anything the service or program wrote.</summary>
    private static string? KnownProblem(Exception ex)
    {
        for (var inner = ex; inner is not null; inner = inner.InnerException)
            if (inner is HttpRequestException { StatusCode: { } status })
                return status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? "it refused the credentials." : $"it answered HTTP {(int)status}.";
            else if (inner is OperationCanceledException or TimeoutException) return "it did not answer in time.";
        return null;
    }

    /// <summary>
    /// Starts signing in and returns the page to open. New tokens replace the old ones only after the server accepted them,
    /// so a declined or failed attempt changes nothing.
    /// </summary>
    public async Task<string> BeginSignInAsync(string name, string? clientId, string? clientSecret, bool approved, Func<bool, Action, Task> change, CancellationToken ct)
    {
        if (Find(name) is not { Target.Url: { } url } connection) throw new ArgumentException($"There is no connected web tool '{name}'.");
        _redactor.Add(clientSecret, GrantName(url));

        var page = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new NewTokens();
        string? started = null;
        async Task<AuthorizationResult?> AskOwnerAsync(AuthorizationCallbackContext context, CancellationToken cancel)
        {
            _outbound.Check(context.AuthorizationUri);
            started = HttpUtility.ParseQueryString(context.AuthorizationUri.Query)["state"]!;
            _store.Keep($"tool-sign-in/{started}", new SignIn(name, approved), SignInLifetime);
            page.TrySetResult(context.AuthorizationUri.AbsoluteUri);
            var answer = await WaitForAsync<Answer>($"tool-answer/{started}", SignInLifetime, cancel).ConfigureAwait(false) ?? throw new TimeoutException();
            return new AuthorizationResult { Code = answer.Code, State = started, Iss = answer.Issuer };
        }
        async Task RunAsync()
        {
            var options = Options(tokens, AskOwnerAsync);
            options.ClientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId.Trim();
            options.ClientSecret = string.IsNullOrWhiteSpace(clientSecret) ? null : clientSecret.Trim();
            await using var server = new RemoteMcpServer(url, null, _redactor, _outbound, () => options, SignInLifetime + CallTimeout);
            var offer = await server.OfferAsync(CancellationToken.None).ConfigureAwait(false);
            await change(approved, () =>
            {
                if (tokens.Current is { } granted) StoreGrant(url, granted);
                Save(connection with { Status = ToolConnection.Connected, SignIn = tokens.Current is not null, Catalog = offer.Tools, Resources = offer.Resources, Events = offer.Events, TellsUpdates = offer.TellsUpdates, UpdatedAt = DateTimeOffset.UtcNow, Problem = null });
            }).ConfigureAwait(false);
            await ForgetServerAsync(url).ConfigureAwait(false);
            page.TrySetResult($"{_origin}/owner/connections#tool-connected");
        }
        // Outlives this request: it waits for the owner to come back from the sign-in page.
        _ = Task.Run(async () =>
        {
            Outcome outcome = new(Problem: null);
            try { await RunAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                outcome = new(Explain(ex));
                page.TrySetException(new InvalidOperationException($"Could not start signing in to {url}: {outcome.Problem}"));
            }
            if (started is not null) _store.Keep($"tool-outcome/{started}", outcome, CallTimeout);
        }, CancellationToken.None);
        return await page.Task.WaitAsync(CallTimeout, ct).ConfigureAwait(false);
    }

    /// <summary>The browser can come back to another process than the one that waits for it, so the two talk through the store.</summary>
    private async Task<T?> WaitForAsync<T>(string id, TimeSpan limit, CancellationToken ct) where T : class
    {
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < limit)
        {
            if (_store.Take<T>(id) is { } found) return found;
            await Task.Delay(waited.Elapsed < TimeSpan.FromSeconds(10) ? 100 : 500, ct).ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>Finishes a sign-in. Returns `connected`, or why nothing was stored: `declined`, `expired` or `failed`.</summary>
    public async Task<string> CompleteSignInAsync(string? code, string? state, string? issuer, string? error,
        Func<string, Task<bool>> reachesLive, CancellationToken ct)
    {
        // The state is random and used once, so a page elsewhere can't finish a sign-in it didn't start.
        if (string.IsNullOrEmpty(state) || _store.Take<SignIn>($"tool-sign-in/{state}") is not { } signIn) return "expired";
        var unapproved = !signIn.Approved && await reachesLive(signIn.Name).ConfigureAwait(false);
        var declined = unapproved || !string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code);
        _redactor.Add(code);
        _store.Keep($"tool-answer/{state}", new Answer(declined ? null : code, issuer), CallTimeout);
        var outcome = await WaitForAsync<Outcome>($"tool-outcome/{state}", CallTimeout, ct).ConfigureAwait(false) ?? new("it did not answer in time.");
        if (outcome.Problem is null) return "connected";
        if (!declined && Find(signIn.Name) is { } connection) Save(connection with { Problem = $"The last sign-in failed: {outcome.Problem}" });
        return unapproved ? "expired" : declined ? "declined" : "failed";
    }

    public async Task RemoveAsync(string name)
    {
        if (Find(name) is not { } connection) return;
        _store.Update<List<ToolConnection>>(Document, all => all?.Where(c => !c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList());
        if (connection.Target.Url is not { } url) return;
        _secrets.Remove(GrantName(url));
        await ForgetServerAsync(url).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- using them

    /// <summary>The adapter for a live MCP tool at a web address.</summary>
    public IOrgToolAdapter Adapter(string toolName, ToolBindingEntry binding) => new RemoteMcpTool(toolName, binding, () => ServerFor(binding.Url!, binding.Headers));

    /// <summary>Calls something on a connected server that isn't part of an organization's work.</summary>
    public Task<CallToolResult> CallAsync(string url, string tool, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
        => ServerFor(url, null).CallAsync(tool, arguments, new OrgCallContext("", ""), CallTimeout, ct);

    /// <summary>Reads what an organization listens to. A program is started for each check, so nothing keeps running in between.</summary>
    public async Task<SourceResult> ReadAsync(ToolBindingEntry source, string? tool, string? resource, IReadOnlyDictionary<string, JsonElement> with, CancellationToken ct)
    {
        var arguments = with.ToDictionary(a => a.Key, a => (object?)a.Value, StringComparer.Ordinal);
        if (source.Url is { } url)
        {
            var server = ServerFor(url, source.Headers);
            return tool is not null ? SourceResult.From(await server.CallAsync(tool, arguments, new OrgCallContext("", ""), CallTimeout, ct).ConfigureAwait(false))
                : SourceResult.From(await server.ReadResourceAsync(resource!, CallTimeout, ct).ConfigureAwait(false));
        }
        if (tool is not null)
        {
            using var tools = new McpToolAdapter(tool, source);
            return SourceResult.From((await tools.CallProgramAsync(tool, arguments, ct).ConfigureAwait(false)).Deserialize<CallToolResult>(McpJsonUtilities.DefaultOptions)
                ?? throw new InvalidOperationException("it returned nothing."));
        }
        await using var program = await StartAsync(source, ct).ConfigureAwait(false);
        return SourceResult.From(await program.Client.ReadResourceAsync(resource!, cancellationToken: ct).ConfigureAwait(false));
    }

    /// <summary>
    /// A connection that stays open, to be told about events or changed resources. A program runs for as long as it is used.
    /// For changed resources it is one of its own: older servers tell over a second request that nothing else needs, and that
    /// has to end with it.
    /// </summary>
    public async Task<McpLink> LinkAsync(ToolBindingEntry source, CancellationToken ct, bool forUpdates = false)
    {
        if (source.Url is not { } url) return await StartAsync(source, ct).ConfigureAwait(false);
        if (!forUpdates) return await ServerFor(url, source.Headers).LinkAsync(ct).ConfigureAwait(false);
        var own = NewServer(url, source.Headers, forUpdates: true);
        try
        {
            var link = await own.LinkAsync(ct).ConfigureAwait(false);
            return new(link.Client, link.Transport, own);
        }
        catch
        {
            await own.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<McpLink> StartAsync(ToolBindingEntry program, CancellationToken ct)
    {
        var transport = new OrderedTransport(new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = program.Command!, Arguments = program.Args?.ToList(), EnvironmentVariables = program.Env?.ToDictionary(e => e.Key, e => (string?)e.Value),
            // Shorter than the host waits when it stops, so one that ignores the end of its input doesn't outlive it.
            ShutdownTimeout = TimeSpan.FromSeconds(2)
        }));
        var client = await McpClient.CreateAsync(transport, new McpClientOptions { ClientInfo = new Implementation { Name = "aorg", Version = AutoOrgServerOptions.ServerVersion } }, cancellationToken: ct).ConfigureAwait(false);
        return new(client, transport, client);
    }

    private RemoteMcpServer ServerFor(string url, IReadOnlyDictionary<string, string>? headers) => _servers.GetOrAdd(ServerKey(url, headers), _ => NewServer(url, headers));

    private RemoteMcpServer NewServer(string url, IReadOnlyDictionary<string, string>? headers, bool forUpdates = false)
        => new(url, headers, _redactor, _outbound,
            () => headers is { Count: > 0 } || _secrets.UpdatedAt(GrantName(url)) is null ? null
                // The SDK asks only when the grant can't be renewed. Nobody is at a browser, so the call fails and the owner is told.
                : Options(new StoredTokens(this, url), (_, _) => throw Lapsed(url)),
            CallTimeout, headers is { Count: > 0 } ? null : () => Lapsed(url), (request, send, ct) => RenewOnceAsync(url, request, send, ct), forUpdates);

    /// <summary>
    /// A refresh token works once: a second process that used it too would make the service withdraw the sign-in. So one
    /// renews and stores the result, and the others are handed what it got.
    /// </summary>
    private async Task<HttpResponseMessage> RenewOnceAsync(string url, HttpRequestMessage request, Func<Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (form["grant_type"] != "refresh_token") return await send().ConfigureAwait(false);
        // The service it asks can be slow.
        using var place = await SlowLocks.EnterAsync(ct).ConfigureAwait(false);
        await using var turn = await _store.LockAsync(GrantName(url), ct).ConfigureAwait(false);
        var stored = Grant(url);
        if (stored is not null && stored.RefreshToken != form["refresh_token"])
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = JsonContent.Create(new
                {
                    access_token = stored.AccessToken, refresh_token = stored.RefreshToken, token_type = "Bearer", scope = stored.Scope,
                    expires_in = stored.ExpiresIn is { } lifetime ? Math.Max(1, lifetime - (int)(DateTimeOffset.UtcNow - stored.ObtainedAt).TotalSeconds) : (int?)null
                })
            };
        var reply = await send().ConfigureAwait(false);
        if (stored is null || !reply.IsSuccessStatusCode) return reply;
        await reply.Content.LoadIntoBufferAsync(ct).ConfigureAwait(false);
        if (JsonNode.Parse(await reply.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) is JsonObject renewed && renewed.Text("access_token") is { } access)
        {
            stored.AccessToken = access;
            stored.RefreshToken = renewed.Text("refresh_token") ?? stored.RefreshToken;
            stored.ExpiresIn = renewed["expires_in"]?.GetValue<int>();
            stored.ObtainedAt = DateTimeOffset.UtcNow;
            TryStoreGrant(url, stored);
        }
        return reply;
    }

    private TokenContainer? Grant(string url) => _secrets.Find(GrantName(url)) is { } json ? JsonSerializer.Deserialize<TokenContainer>(json) : null;

    private async Task ForgetServerAsync(string url)
    {
        if (_servers.TryRemove(ServerKey(url, null), out var server)) await server.DisposeAsync().ConfigureAwait(false);
    }

    private static string ServerKey(string url, IReadOnlyDictionary<string, string>? headers)
        => headers is null or { Count: 0 } ? Key(url)
            : $"{Key(url)}\n{Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(headers.OrderBy(h => h.Key, StringComparer.Ordinal))))}";

    private ClientOAuthOptions Options(ITokenCache tokens, Func<AuthorizationCallbackContext, CancellationToken, Task<AuthorizationResult?>> ask) => new()
    {
        RedirectUri = new Uri(_origin + CallbackPath),
        DynamicClientRegistration = new() { ClientName = "aorg" },
        TokenCache = tokens,
        AuthorizationCallbackHandler = ask
    };

    private ReconnectException Lapsed(string url)
    {
        if (ForUrl(url) is not { } connection) return new($"{url} needs the owner to sign in. Connect it with connect_tool first.");
        if (connection.Status == ToolConnection.Connected) Save(connection with { Status = ToolConnection.Reconnect, SignIn = true, UpdatedAt = DateTimeOffset.UtcNow });
        return new($"{connection.Name} needs the owner to sign in again on the connections page.");
    }

    private void Register(string url, TokenContainer? tokens)
    {
        _redactor.Add(tokens?.AccessToken, GrantName(url));
        _redactor.Add(tokens?.RefreshToken, GrantName(url));
        _redactor.Add(tokens?.ClientSecret, GrantName(url));
    }

    private void StoreGrant(string url, TokenContainer tokens)
    {
        Register(url, tokens);
        _secrets.Set(GrantName(url), JsonSerializer.Serialize(tokens));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers.Values) await server.DisposeAsync().ConfigureAwait(false);
        _servers.Clear();
    }

    private sealed class NewTokens : ITokenCache
    {
        public TokenContainer? Current { get; private set; }
        public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken) => new(Current);
        public ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
        {
            Current = tokens;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>False when it can't be stored. The service may already have retired the old token, so the new one is used anyway.</summary>
    private bool TryStoreGrant(string url, TokenContainer tokens)
    {
        try
        {
            StoreGrant(url, tokens);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[aorg-server] could not store the renewed sign-in for {url}: {ex.Message}");
            return false;
        }
    }

    private sealed class StoredTokens(ToolConnections owner, string url) : ITokenCache
    {
        private TokenContainer? _unstored;

        public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
        {
            // Read every time: another process may have renewed it.
            var latest = _unstored ?? owner.Grant(url);
            owner.Register(url, latest);
            return new(latest);
        }

        public ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
        {
            _unstored = owner.TryStoreGrant(url, tokens) ? null : tokens;
            return ValueTask.CompletedTask;
        }
    }
}
