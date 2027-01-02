using System.Net;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using ModelContextProtocol;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AutoOrg.Server;

/// <summary>The owner has to sign in to an outside tool again. Nothing was done.</summary>
internal sealed class ReconnectException(string message) : InvalidOperationException(message)
{
    public static ReconnectException? In(Exception? ex) => ex switch
    {
        null => null,
        ReconnectException found => found,
        AggregateException all => all.InnerExceptions.Select(In).FirstOrDefault(e => e is not null),
        _ => In(ex.InnerException)
    };
}

/// <summary>What a connected server offers.</summary>
internal sealed record ServerOffer(McpServerCatalog Tools, IReadOnlyList<ConnectedResource> Resources, IReadOnlyList<ConnectedEvent> Events, bool TellsUpdates);

/// <summary>One MCP server at a web address, connected on first use and shared by its callers.</summary>
internal sealed class RemoteMcpServer(string url, IReadOnlyDictionary<string, string>? headers, SecretRedactor redactor, OutboundHttp outbound,
    Func<ClientOAuthOptions?> signIn, TimeSpan patience, Func<ReconnectException>? lapsed = null,
    Func<HttpRequestMessage, Func<Task<HttpResponseMessage>>, CancellationToken, Task<HttpResponseMessage>>? askForTokens = null, bool hearsUpdates = false) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private McpLink? _link;
    private HttpClient? _http;

    /// <summary>Headers for one request that the SDK doesn't add by itself.</summary>
    internal static readonly AsyncLocal<IReadOnlyDictionary<string, string>?> ExtraHeaders = new();

    /// <summary>The shared connection. It ends when the sign-in is replaced.</summary>
    public async Task<McpLink> LinkAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_link is { Client.Completion.IsCompleted: false } ready) return ready;
            await CloseAsync().ConfigureAwait(false);
            // Every call has its own time limit; this only ends one that hangs without one.
            _http = outbound.Create(TimeSpan.FromMinutes(5), new CallHeaders(askForTokens));
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(url), TransportMode = HttpTransportMode.StreamableHttp, EnableStandaloneGetStream = hearsUpdates,
                ConnectionTimeout = patience, AdditionalHeaders = headers?.ToDictionary(), OAuth = signIn()
            }, _http);
            var ordered = new OrderedTransport(transport);
            return _link = new(await McpClient.CreateAsync(ordered, new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "aorg", Version = AutoOrgServerOptions.ServerVersion }, InitializationTimeout = patience
            }, cancellationToken: ct).ConfigureAwait(false), ordered);
        }
        finally { _gate.Release(); }
    }

    /// <summary>What a server can do, what it has to read and what it tells about. Many have only one of these.</summary>
    public async Task<ServerOffer> OfferAsync(CancellationToken ct)
    {
        var link = await LinkAsync(ct).ConfigureAwait(false);
        var client = link.Client;
        var tools = client.ServerCapabilities.Tools is null && (client.ServerCapabilities.Resources is not null || McpEvents.AreOffered(link)) ? [] : await client.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false);
        return new(new McpServerCatalog(client.ServerInfo?.Name, client.ServerInfo?.Version, tools.Select(t => new McpToolDescriptor(
            t.ProtocolTool.Name, t.ProtocolTool.Description, t.ProtocolTool.InputSchema,
            t.ProtocolTool.Annotations is { } a ? new McpToolAnnotations(a.ReadOnlyHint, a.DestructiveHint, a.IdempotentHint, a.OpenWorldHint) : null)).ToList()),
            await ResourcesAsync(client, ct).ConfigureAwait(false), await McpEvents.ListAsync(link, overHttp: true, ct).ConfigureAwait(false), client.ServerCapabilities.Resources?.Subscribe == true);
    }

    public static async Task<IReadOnlyList<ConnectedResource>> ResourcesAsync(McpClient client, CancellationToken ct)
        => client.ServerCapabilities.Resources is null ? [] : (await client.ListResourcesAsync(cancellationToken: ct).ConfigureAwait(false)).Take(100).Select(r => new ConnectedResource(r.Uri, r.Name)).ToList();

    public Task<CallToolResult> CallAsync(string tool, IReadOnlyDictionary<string, object?> args, OrgCallContext call, TimeSpan timeout, CancellationToken ct)
        => AskAsync((client, limit) => client.CallToolAsync(new CallToolRequestParams
        {
            Name = tool, Arguments = args.Where(a => a.Value is not null).ToDictionary(a => a.Key, a => JsonSerializer.SerializeToElement(a.Value))
        }, limit), call, timeout, ct);

    public Task<ReadResourceResult> ReadResourceAsync(string uri, TimeSpan timeout, CancellationToken ct)
        => AskAsync((client, limit) => client.ReadResourceAsync(new ReadResourceRequestParams { Uri = uri }, limit), new OrgCallContext("", ""), timeout, ct);

    private async Task<T> AskAsync<T>(Func<McpClient, CancellationToken, ValueTask<T>> ask, OrgCallContext call, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        CallHeaders.Current.Value = call;
        try
        {
            var client = (await LinkAsync(limit.Token).ConfigureAwait(false)).Client;
            return await ask(client, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"{url} did not answer within {timeout.TotalSeconds:0} seconds."); }
        catch (Exception ex) when (ReconnectException.In(ex) is not null) { throw ReconnectException.In(ex)!; }
        catch (Exception ex) when (lapsed is not null && IsUnauthorized(ex)) { throw lapsed(); }
    }

    internal static bool IsUnauthorized(Exception? ex) => ex switch
    {
        null => false,
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => true,
        AggregateException all => all.InnerExceptions.Any(IsUnauthorized),
        _ => IsUnauthorized(ex.InnerException)
    };

    private async Task CloseAsync()
    {
        if (_link?.Client is { } client)
            try { await client.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is McpException or HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
            {
                Console.Error.WriteLine($"[aorg-server] closing {url}: {redactor.Redact(ex.Message)}");
            }
        _link = null;
        _http?.Dispose();
        _http = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await CloseAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    /// <summary>Says which piece of work a call belongs to, so a server can recognise one it already did.</summary>
    private sealed class CallHeaders(
        Func<HttpRequestMessage, Func<Task<HttpResponseMessage>>, CancellationToken, Task<HttpResponseMessage>>? askForTokens) : DelegatingHandler
    {
        public static readonly AsyncLocal<OrgCallContext?> Current = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Current.Value is { } call && request.Method == HttpMethod.Post && request.Content is not FormUrlEncodedContent)
            {
                // A retry after signing in copies the first attempt's headers.
                request.Headers.Remove("Idempotency-Key");
                request.Headers.Remove("X-AutoOrg-Correlation-Id");
                request.Headers.TryAddWithoutValidation("X-AutoOrg-Correlation-Id", call.CorrelationId);
                if (!string.IsNullOrWhiteSpace(call.IdempotencyKey)) request.Headers.TryAddWithoutValidation("Idempotency-Key", call.IdempotencyKey);
            }
            if (ExtraHeaders.Value is { } extra && request.Method == HttpMethod.Post && request.Content is not FormUrlEncodedContent)
                foreach (var (name, value) in extra)
                {
                    request.Headers.Remove(name);
                    request.Headers.TryAddWithoutValidation(name, value);
                }
            return request.Content is FormUrlEncodedContent && askForTokens is not null
                ? askForTokens(request, () => base.SendAsync(request, cancellationToken), cancellationToken)
                : base.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary>A live MCP tool at a web address. Only the operations its declaration names can be called.</summary>
internal sealed class RemoteMcpTool(string toolName, ToolBindingEntry binding, Func<RemoteMcpServer> server) : IOrgToolAdapter
{
    public string ToolName => toolName;
    public bool ReturnsText => true;

    public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
    {
        var remote = binding.OpMap?.GetValueOrDefault(opName) ?? opName;
        var result = await server().CallAsync(remote, args, ctx, TimeSpan.FromSeconds(Math.Max(5, binding.TimeoutSeconds)), ct).ConfigureAwait(false);
        var text = string.Join('\n', result.Content.Select(c => c is TextContentBlock t ? t.Text : JsonSerializer.Serialize(c, McpJsonUtilities.DefaultOptions)));
        if (text.Length == 0 && result.StructuredContent is { } structured) text = structured.GetRawText();
        return result.IsError == true ? throw new InvalidOperationException($"MCP tool '{toolName}.{remote}' returned error: {text}") : text;
    }
}
