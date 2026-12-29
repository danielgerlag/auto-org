using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Visualizer;

public sealed class MissionStream
{
    private sealed record Subscriber(
        ChannelWriter<string?> Writer,
        string? OrgFilter,
        string? CorrelationFilter,
        bool SummaryMode,
        Func<string, bool>? MaySee)
    {
        public readonly ConcurrentDictionary<string, byte> DirtyOrgs = new(StringComparer.Ordinal);
    }

    private readonly ConcurrentDictionary<Guid, Subscriber> _subscribers = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <param name="maySee">Which organizations the caller of a request may hear about; null for all of them.</param>
    public MissionStream(WebApplication app, Func<HttpContext, bool>? authorizeRead, TimeSpan heartbeat, Func<HttpContext, Func<string, bool>>? maySee = null)
    {
        var canRead = VisualizerAccess.OrDeny(authorizeRead);
        app.MapGet("/api/stream", async (HttpContext ctx) =>
        {
            if (!canRead(ctx))
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            var orgFilter = ctx.Request.Query["org"].ToString();
            var corrFilter = ctx.Request.Query["correlation"].ToString();
            var summaryMode = string.Equals(ctx.Request.Query["mode"].ToString(), "summary", StringComparison.OrdinalIgnoreCase);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, app.Lifetime.ApplicationStopping);
            await StreamAsync(
                ctx.Response,
                heartbeat,
                string.IsNullOrWhiteSpace(orgFilter) ? null : orgFilter,
                string.IsNullOrWhiteSpace(corrFilter) ? null : corrFilter,
                summaryMode,
                maySee?.Invoke(ctx),
                linked.Token);
        });
    }

    internal bool HasSubscribers => !_subscribers.IsEmpty;

    public Action Attach(string orgId, OrgFabricEngine engine, InteractiveRoleTaskBroker roleTasks, bool notifyHotSwap = false)
    {
        void Signal(RealtimeOrgSignal sig)
        {
            if (notifyHotSwap && sig.Data is FlightEvent { EventKind: "BUNDLE_HOT_SWAPPED" })
                Publish(orgId, "deployment", new { });
            Publish(orgId, sig.Type, new { correlationId = sig.CorrelationId, data = sig.Data }, sig.CorrelationId);
        }
        void Pending(PendingUiRoleTask pending) => Publish(orgId, "role_task_pending", pending);
        void Resolved(string taskId, RoleTaskResponse response) => Publish(orgId, "role_task_resolved", new { taskId, response });

        engine.OnSignal += Signal;
        roleTasks.OnRoleTaskPending += Pending;
        roleTasks.OnRoleTaskResolved += Resolved;
        return () =>
        {
            engine.OnSignal -= Signal;
            roleTasks.OnRoleTaskPending -= Pending;
            roleTasks.OnRoleTaskResolved -= Resolved;
        };
    }

    public void Publish(string orgId, string eventType, object payload, string? correlationId = null)
    {
        if (!HasSubscribers) return;
        string? frame = null;
        var isHighFreq = eventType is "flight" or "packet" or "actor_state" or "node_status";
        foreach (var (_, sub) in _subscribers)
        {
            if (sub.MaySee?.Invoke(orgId) == false) continue;
            if (sub.OrgFilter is not null && !string.Equals(sub.OrgFilter, orgId, StringComparison.Ordinal))
                continue;
            if (sub.CorrelationFilter is not null && isHighFreq
                && !string.Equals(sub.CorrelationFilter, correlationId, StringComparison.Ordinal))
                continue;
            if (sub.SummaryMode && isHighFreq)
            {
                sub.DirtyOrgs[orgId] = 0;
                continue;
            }
            frame ??= Frame(orgId, eventType, payload);
            sub.Writer.TryWrite(frame);
        }
    }

    private static string Frame(string? orgId, string eventType, object payload)
        => "data: " + JsonSerializer.Serialize(new { eventType, payload, orgId }, JsonOptions) + "\n\n";

    private async Task StreamAsync(
        HttpResponse response,
        TimeSpan heartbeat,
        string? orgFilter,
        string? correlationFilter,
        bool summaryMode,
        Func<string, bool>? maySee,
        CancellationToken ct)
    {
        response.Headers.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers.Connection = "keep-alive";
        response.Headers["X-Accel-Buffering"] = "no";

        var id = Guid.NewGuid();
        var dropped = 0;
        var channel = Channel.CreateBounded<string?>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        }, frame => { if (frame is not null) Interlocked.Increment(ref dropped); });

        async Task WriteAsync(string frame)
        {
            await response.WriteAsync(frame, ct);
            await response.Body.FlushAsync(ct);
        }

        var sub = new Subscriber(channel.Writer, orgFilter, correlationFilter, summaryMode, maySee);
        _subscribers[id] = sub;
        try
        {
            await WriteAsync(Frame(null, "connected", new { subscriberId = id, mode = summaryMode ? "summary" : "full" }));
            // Queue heartbeat comments alongside events so only the reader touches the response.
            using var timer = heartbeat > TimeSpan.Zero
                ? new Timer(_ => channel.Writer.TryWrite(null), null, heartbeat, heartbeat)
                : null;
            using var summaryTimer = summaryMode
                ? new Timer(static state =>
                {
                    var (s, writer) = ((Subscriber, ChannelWriter<string?>))state!;
                    foreach (var dirtyOrg in s.DirtyOrgs.Keys)
                    {
                        if (s.DirtyOrgs.TryRemove(dirtyOrg, out _))
                            writer.TryWrite(Frame(dirtyOrg, "telemetry_tick", new { }));
                    }
                }, (sub, channel.Writer), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1))
                : null;
            await foreach (var frame in channel.Reader.ReadAllAsync(ct))
            {
                var count = Interlocked.Exchange(ref dropped, 0);
                if (count > 0) await WriteAsync(Frame(null, "resync", new { dropped = count }));
                await WriteAsync(frame ?? ": ping\n\n");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            _subscribers.TryRemove(id, out _);
            channel.Writer.TryComplete();
        }
    }
}
