using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutoOrg.Server;

/// <summary>
/// `aorg-server mcp`: the MCP server an AI app launches. It holds no organizations; it starts or finds the desktop host and
/// calls it, so closing the app never stops an organization. stdout carries only the protocol.
/// </summary>
internal static class McpStdioServer
{
    public const string UiExtension = "io.modelcontextprotocol/ui";
    public const string AppMimeType = "text/html;profile=mcp-app";

    private static string Instructions(string where) => $"""
        aorg builds and runs small organizations on {where}: people, AI agents and rules that keep working after this chat closes.
        To build one, call list_templates first and offer what fits. Start from a template's source, or call get_authoring_guide and write your own,
        then call verify_org until it passes, then create_org.
        A new organization is a draft: it runs for real but every outside tool is simulated. Show it with show_org and try it with send_work.
        AI agents need a model: connect_model. Real tools: connect_tool. Keys and passwords are typed on the page those link to, never in this chat.
        Only the user can answer approvals, connect real tools (go live) or change a live organization. When a result has a
        consentUrl, approvalsUrl or connectionsUrl, give the user that link and wait. Never try to approve on their behalf.
        If this app can follow MCP events, it can be told when an organization sends a result: the event is named {"{org_id}.{Message}"}.
        """;

    public static async Task<int> RunAsync(string home)
    {
        var stdout = new WatchedStream(Console.OpenStandardOutput());
        // Anything else in this process that prints would corrupt the protocol.
        Console.SetOut(Console.Error);
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

        var app = MapApp.Load();
        var link = new DesktopLink(home);
        using var closed = new CancellationTokenSource();
        closed.Token.Register(() => _ = LeaveWhenStuckAsync(stdout));
        stop.Token.Register(() => _ = LeaveWhenStuckAsync(stdout));
        var options = CreateOptions(new DesktopTools(link), new EventsServer(link, closed.Token), app);
        using var log = LoggerFactory.Create(b => b.AddSimpleConsole(c => c.SingleLine = true).AddFilter(_ => false));
        await using var transport = new StreamServerTransport(new ClosingStream(Console.OpenStandardInput(), closed.Cancel), stdout, options.ServerInfo!.Name, log);
        await using var server = McpServer.Create(transport, options, log);
        try { await server.RunAsync(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        return 0;
    }

    /// <summary>
    /// An app that is gone can leave its end of the pipe open and unread. Writing to it then never ends, nothing can interrupt
    /// that, and the SDK waits for it. A call that is still being worked on isn't cut off.
    /// </summary>
    private static async Task LeaveWhenStuckAsync(WatchedStream stdout)
    {
        while (stdout.WritingFor < TimeSpan.FromSeconds(5)) await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        Environment.Exit(0);
    }

    /// <summary>Knows how long the write that is going on has taken.</summary>
    private sealed class WatchedStream(Stream inner) : Stream
    {
        private long _since;

        public TimeSpan WritingFor => Interlocked.Read(ref _since) is > 0 and var since ? TimeSpan.FromMilliseconds(Environment.TickCount64 - since) : TimeSpan.Zero;

        private async Task DuringAsync(Func<Task> write)
        {
            Interlocked.Exchange(ref _since, Math.Max(1, Environment.TickCount64));
            try { await write().ConfigureAwait(false); }
            finally { Interlocked.Exchange(ref _since, 0); }
        }

        public override void Write(byte[] buffer, int offset, int count) => DuringAsync(() => { inner.Write(buffer, offset, count); return Task.CompletedTask; }).GetAwaiter().GetResult();
        public override void Flush() => DuringAsync(() => { inner.Flush(); return Task.CompletedTask; }).GetAwaiter().GetResult();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => DuringAsync(() => inner.WriteAsync(buffer, offset, count, cancellationToken));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => new(DuringAsync(() => inner.WriteAsync(buffer, cancellationToken).AsTask()));
        public override Task FlushAsync(CancellationToken cancellationToken) => DuringAsync(() => inner.FlushAsync(cancellationToken));
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>Says when the app is gone. The SDK then waits for open requests, and one that follows an event would never end.</summary>
    private sealed class ClosingStream(Stream inner, Action closed) : Stream
    {
        private int Seen(int count)
        {
            if (count == 0) closed();
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Seen(inner.Read(buffer, offset, count));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => Seen(await inner.ReadAsync(buffer, cancellationToken));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static string? ArgumentProblem(Tool tool, IDictionary<string, JsonElement>? given)
    {
        if (!tool.InputSchema.TryGetProperty("properties", out var known)) return null;
        var names = known.EnumerateObject().Select(p => p.Name).ToList();
        var required = tool.InputSchema.TryGetProperty("required", out var r) ? r.EnumerateArray().Select(n => n.GetString()!).ToList() : [];
        var missing = required.Where(n => given?.ContainsKey(n) != true).ToList();
        var unknown = (given?.Keys ?? []).Except(names).ToList();
        if (missing.Count == 0 && unknown.Count == 0) return null;
        return $"{tool.Name}: {(missing.Count > 0 ? $"missing {string.Join(", ", missing)}. " : "")}{(unknown.Count > 0 ? $"unknown {string.Join(", ", unknown)}. " : "")}"
            + $"It takes {string.Join(", ", names.Select(n => required.Contains(n) ? n : $"{n} (optional)"))}.";
    }

    internal static McpServerOptions CreateOptions(DesktopTools tools, EventsServer events, MapApp? app, string where = "this computer")
    {
        var options = new McpServerOptions();
        Configure(options, tools, events, app, where);
        return options;
    }

    internal static void Configure(McpServerOptions options, DesktopTools tools, EventsServer events, MapApp? app, string where)
    {
        options.ServerInfo = new Implementation { Name = "aorg", Title = "aorg organizations", Version = AutoOrgServerOptions.ServerVersion };
        options.ServerInstructions = Instructions(where);
        options.ToolCollection = [];
        options.ResourceCollection = [];
        options.Capabilities = new ServerCapabilities { Tools = new(), Resources = new() };
#pragma warning disable MCPEXP001 // Extension negotiation is the published way to announce MCP Apps.
        if (app is not null) options.Capabilities.Extensions = new Dictionary<string, object> { [UiExtension] = new JsonObject() };
#pragma warning restore MCPEXP001
        events.AddTo(options);
        foreach (var tool in tools.Create(app?.Uri)) options.ToolCollection.Add(tool);
        // The SDK reports a missing argument as "an error occurred", which a model can't act on.
        options.Filters.Request.CallToolFilters.Add(next => async (request, ct) =>
            options.ToolCollection.TryGetPrimitive(request.Params?.Name ?? "", out var tool) && ArgumentProblem(tool.ProtocolTool, request.Params?.Arguments) is { } problem
                ? new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = problem }] }
                : await next(request, ct));
        if (app is not null)
        {
            var html = app.Html;
            options.ResourceCollection.Add(McpServerResource.Create(
                () => new ReadResourceResult
                {
                    Contents = [new TextResourceContents { Uri = app.Uri, MimeType = AppMimeType, Text = html, Meta = MapApp.ResourceMeta() }]
                },
                new McpServerResourceCreateOptions
                {
                    UriTemplate = app.Uri, Name = "aorg-map", Title = "Organization map", MimeType = AppMimeType, Meta = MapApp.ResourceMeta()
                }));
        }
    }
}

/// <summary>The live map as an MCP App: one self-contained page whose address changes with its content.</summary>
internal sealed record MapApp(string Uri, string Html)
{
    public static MapApp? Load()
    {
        using var stream = typeof(MapApp).Assembly.GetManifestResourceStream("Desktop.map-app.html");
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        var html = reader.ReadToEnd();
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(html)))[..16];
        return new MapApp($"ui://aorg/map-{digest}.html", html);
    }

    /// <summary>No origins are allowed: everything the page shows arrives through tool calls.</summary>
    public static JsonObject ResourceMeta() => new() { ["ui"] = new JsonObject { ["csp"] = new JsonObject(), ["prefersBorder"] = false } };

    public static JsonObject ToolMeta(string uri) => new()
    {
        ["ui"] = new JsonObject { ["resourceUri"] = uri },
        ["com.google.antigravity/ui"] = new JsonObject
        {
            ["entrypoints"] = new JsonArray(
                new JsonObject { ["type"] = "aux_pane", ["title"] = "Organizations" },
                new JsonObject { ["type"] = "global", ["title"] = "Organizations" })
        }
    };

    public static JsonObject AppOnlyToolMeta(string uri) => new()
    {
        ["ui"] = new JsonObject { ["resourceUri"] = uri, ["visibility"] = new JsonArray("app") }
    };
}
