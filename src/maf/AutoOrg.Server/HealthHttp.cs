using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>Whether the host is up and how much it has queued, which needs no credential, and which nodes form the cluster.</summary>
internal static class HealthHttp
{
    /// <param name="hasOutboxStats">Orleans keeps outboxes in its grains, so the engine can't count them.</param>
    public static void MapOrg(WebApplication app, AutoOrgServerOptions options, string cluster, ServedOrg org, bool hasOutboxStats = true, MessagingHost? messaging = null)
        => app.MapGet("/healthz", () =>
        {
            var bundle = org.Engine.ActiveBundle;
            return Results.Json(new
            {
                ok = true,
                unavailableInputs = messaging?.UnavailableInputs ?? 0,
                mode = options.Mode,
                cluster,
                org = bundle.Spec.Name,
                version = bundle.Spec.Version,
                contractSha256 = bundle.ContractSha256,
                lawSha256 = bundle.LawSha256,
                podIp = options.PodIp,
                podName = options.PodName,
                ingress = ServerJsonHelpers.IngressHealth(org.Engine.IngressAdmission, org.Inbox),
                delivery = hasOutboxStats
                    ? ServerJsonHelpers.DeliveryHealth(org.Engine)
                    : new { pendingBatches = (long?)null, oldestPendingAgeSec = (double?)null, waiters = org.Engine.DeliveryWaiters }
            });
        });

    /// <summary>API mode. Limits apply per org, but what is queued is summed, so the open route names no org.</summary>
    public static void MapControlPlane(WebApplication app, AutoOrgServerOptions options, OrgMounts mounts, IOrgRegistryStore registry, IngressBindingEntry? limits)
        => app.MapGet("/healthz", () => options.Desktop?.Hosted is not null ? Results.Json(new { ok = true }) : Results.Json(new
        {
            ok = true,
            mode = "api",
            cluster = options.ClusterMode,
            registry = registry.BackendDescription.Split(' ', 2)[0],
            mountedOrgs = mounts.All.Count,
            podIp = options.PodIp,
            podName = options.PodName,
            ingress = new
            {
                inflight = mounts.All.Sum(o => o.Engine.IngressAdmission.Inflight),
                maxInflight = limits?.MaxInflight ?? 0,
                maxWaitersPerKey = limits?.MaxWaitersPerKey ?? 0,
                inbox = mounts.InboxEnabled
                    ? (object)new
                    {
                        enabled = true,
                        depth = mounts.All.Sum(o => o.Inbox?.CachedStats.Depth ?? 0),
                        dead = mounts.All.Sum(o => o.Inbox?.CachedStats.Dead ?? 0),
                        oldestAgeSec = mounts.All.Select(o => o.Inbox?.CachedStats.OldestAgeSeconds ?? 0).DefaultIfEmpty(0).Max(),
                        dispatchersRunning = mounts.All.Count(o => o.Inbox?.Dispatcher.Running == true),
                        dispatchersPaused = mounts.All.Count(o => o.Inbox?.Dispatcher.Paused == true)
                    }
                    : new { enabled = false }
            },
            delivery = new
            {
                pendingBatches = mounts.All.Sum(o => o.Engine.CachedOutboxStats.PendingBatches),
                oldestPendingAgeSec = Math.Round(mounts.All.Select(o => o.Engine.CachedOutboxStats.OldestPendingAgeSeconds).DefaultIfEmpty(0).Max(), 3),
                waiters = mounts.All.Sum(o => o.Engine.DeliveryWaiters)
            }
        }));

    /// <param name="peers">The nodes that are up, by address.</param>
    /// <param name="mode">Named in the answer where the host isn't an appliance.</param>
    public static void MapRing(WebApplication app, ServerSecurityPolicy security, AutoOrgServerOptions options, string cluster,
        Func<CancellationToken, Task<string[]>> peers, string? mode = null)
        => app.MapRead(security, "/ring", async ctx =>
        {
            var body = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (mode is not null) body["mode"] = mode;
            body["cluster"] = cluster;
            body["self"] = options.PodIp;
            body["podName"] = options.PodName;
            body["peers"] = await peers(ctx.RequestAborted);
            return Results.Json(body);
        });

    /// <summary>The peers a rendezvous router sees, or only this node when there is no cluster.</summary>
    public static Func<CancellationToken, Task<string[]>> PeersOf(OrgClusterRouter? router, string self) => async ct => router is null
        ? [self]
        : [.. (await router.GetLivePeersAsync(forceRefresh: true, ct)).Select(p => p.PeerId)];
}
