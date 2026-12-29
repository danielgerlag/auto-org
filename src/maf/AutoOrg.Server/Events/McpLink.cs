using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AutoOrg.Server;

/// <summary>A service sent more than is accepted from one, so its connection was ended.</summary>
internal sealed class TooMuchException(string message) : IOException(message);

/// <summary>
/// Hands over the notifications of a long-lived request in the order they arrived. The SDK handles every message on its own
/// thread, so a later event could be stored first, and a crash right then would lose the earlier one.
/// </summary>
internal sealed class OrderedTransport(IClientTransport inner) : IClientTransport
{
    private const string SubscriptionId = "io.modelcontextprotocol/subscriptionId";
    /// <summary>More than this waiting means the service sends faster than its events can be stored. The connection ends, and starts again from the saved place.</summary>
    private const int MaxWaiting = 256, MaxWaitingLength = 4_000_000;
    /// <summary>However small its messages are, a service mustn't keep a processor busy with them.</summary>
    private const int MaxInTenSeconds = 5_000;

    private sealed class Waiting
    {
        public Channel<(JsonRpcNotification Message, int Length)> Arrived { get; } = Channel.CreateBounded<(JsonRpcNotification, int)>(new BoundedChannelOptions(MaxWaiting) { SingleReader = true });
        public int Length;
    }

    private readonly ConcurrentDictionary<string, Waiting> _open = new(StringComparer.Ordinal);

    public string Name => inner.Name;

    public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default) => new Session(await inner.ConnectAsync(cancellationToken).ConfigureAwait(false), this);

    /// <summary>Sends a request that stays open, and returns what arrives for it until the service ends it. Stopping early cancels it.</summary>
    public async IAsyncEnumerable<JsonRpcNotification> StreamAsync(McpClient client, string method, JsonObject parameters, [EnumeratorCancellation] CancellationToken ct)
    {
        var id = $"aorg-{Guid.NewGuid():N}";
        var waiting = _open[id] = new Waiting();
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var request = AskAsync();
        var (since, count) = (Environment.TickCount64, 0);
        try
        {
            await foreach (var (message, length) in waiting.Arrived.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                Interlocked.Add(ref waiting.Length, -length);
                if (Environment.TickCount64 - since > 10_000) (since, count) = (Environment.TickCount64, 0);
                if (++count > MaxInTenSeconds) throw new TooMuchException($"it sent more than {MaxInTenSeconds:N0} messages in ten seconds.");
                yield return message;
            }
        }
        finally
        {
            await ended.CancelAsync().ConfigureAwait(false);
            await request.ConfigureAwait(false);
            _open.TryRemove(id, out _);
        }

        // The answer comes after everything else that was sent for the request, so nothing is cut off.
        async Task AskAsync()
        {
            Exception? problem = null;
            var broken = OutboundHttp.Broken.Value = new();
            try { await client.SendRequestAsync(new JsonRpcRequest { Id = new RequestId(id), Method = method, Params = parameters }, ended.Token).ConfigureAwait(false); }
            catch (Exception ex) { problem = ex; }
            waiting.Arrived.Writer.TryComplete(broken.Reason is { } reason ? new TooMuchException(reason) : problem);
        }
    }

    private bool Take(JsonRpcMessage message)
    {
        if (message is not JsonRpcNotification { Params: JsonObject { } about } notification || (about["_meta"] as JsonObject)?[SubscriptionId] is not JsonValue value
            || !value.TryGetValue<string>(out var id) || !_open.TryGetValue(id, out var waiting)) return false;
        var length = about.ToJsonString().Length;
        // A single one is always taken: nothing else could be done with it later either.
        if (Interlocked.Add(ref waiting.Length, length) is var all && all > MaxWaitingLength && all > length || !waiting.Arrived.Writer.TryWrite((notification, length)))
            waiting.Arrived.Writer.TryComplete(new TooMuchException("it sent more at once than can be kept waiting."));
        return true;
    }

    private sealed class Session : ITransport
    {
        private readonly ITransport _inner;
        private readonly OrderedTransport _owner;
        private readonly Channel<JsonRpcMessage> _rest = Channel.CreateUnbounded<JsonRpcMessage>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        private readonly Task _sorting;

        public Session(ITransport inner, OrderedTransport owner)
        {
            (_inner, _owner) = (inner, owner);
            _sorting = SortAsync();
        }

        public string? SessionId => _inner.SessionId;
        public ChannelReader<JsonRpcMessage> MessageReader => _rest.Reader;
        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default) => _inner.SendMessageAsync(message, cancellationToken);

        private async Task SortAsync()
        {
            Exception? problem = null;
            try
            {
                await foreach (var message in _inner.MessageReader.ReadAllAsync().ConfigureAwait(false))
                {
                    var taken = false;
                    try { taken = _owner.Take(message); }
                    // One message that can't be read, for having a name twice, must not end everything else on this connection.
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }
                    if (!taken) _rest.Writer.TryWrite(message);
                }
            }
            catch (Exception ex) { problem = ex; }
            foreach (var waiting in _owner._open.Values) waiting.Arrived.Writer.TryComplete(problem ?? new IOException("the connection was closed."));
            _rest.Writer.TryComplete(problem);
        }

        public async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            await _sorting.ConfigureAwait(false);
        }
    }
}

/// <summary>An open connection to an MCP server, for requests the SDK has no method for. Closing it also ends a program that was started for it.</summary>
internal sealed class McpLink(McpClient client, OrderedTransport transport, IAsyncDisposable? started = null) : IAsyncDisposable
{
    public McpClient Client => client;
    public OrderedTransport Transport => transport;

    /// <summary>From this version on a client asks for updates with one long-lived request, and no longer subscribes to each resource.</summary>
    public bool HasListen => string.CompareOrdinal(client.NegotiatedProtocolVersion, "2026-07-28") >= 0;

    public async Task<JsonObject> AskAsync(string method, JsonObject parameters, IReadOnlyDictionary<string, string>? headers, TimeSpan patience, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(patience);
        RemoteMcpServer.ExtraHeaders.Value = headers;
        try { return (await client.SendRequestAsync(new JsonRpcRequest { Method = method, Params = parameters }, limit.Token).ConfigureAwait(false)).Result as JsonObject ?? []; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException(); }
    }

    public async IAsyncEnumerable<JsonRpcNotification> StreamAsync(string method, JsonObject parameters, IReadOnlyDictionary<string, string>? headers, [EnumeratorCancellation] CancellationToken ct)
    {
        RemoteMcpServer.ExtraHeaders.Value = headers;
        await foreach (var message in transport.StreamAsync(client, method, parameters, ct).ConfigureAwait(false)) yield return message;
    }

    public ValueTask DisposeAsync() => started?.DisposeAsync() ?? default;
}
