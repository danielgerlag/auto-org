using System.Net;
using AutoOrg.Core;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.AspNetCore.Builder;
using Orleans.Configuration;
using Orleans.Runtime;
using StackExchange.Redis;

namespace AutoOrg.Server;

/// <summary>The Orleans silo inside the appliance: how it finds the others, and where grains and reminders are stored.</summary>
internal static class OrleansSilo
{
    public static void AddTo(WebApplicationBuilder builder, AutoOrgServerOptions options, string orgName, ServerBindingEntry? server, AutoOrg.Runtime.RuntimeProviders? plugins = null)
    {
        builder.UseOrleans(silo =>
        {
            silo.Configure<ClusterOptions>(o =>
            {
                o.ClusterId = $"autoorg-{orgName.ToLowerInvariant()}";
                o.ServiceId = $"autoorg-{orgName.ToLowerInvariant()}";
            });
            if (server?.OrleansResponseTimeoutSeconds is { } responseTimeoutSec)
            {
                var responseTimeout = TimeSpan.FromSeconds(responseTimeoutSec);
                silo.Configure<SiloMessagingOptions>(o => o.ResponseTimeout = responseTimeout);
                silo.Configure<ClientMessagingOptions>(o => o.ResponseTimeout = responseTimeout);
            }
            var provider = options.EffectiveOrleansProvider;
            if (provider == "memory")
            {
                silo.UseLocalhostClustering(siloPort: options.OrleansSiloPort, gatewayPort: options.OrleansGatewayPort)
                    .AddMemoryGrainStorage("AutoOrgStore")
                    .UseInMemoryReminderService();
            }
            else
            {
                TableServiceClient CreateTableClient() => !string.IsNullOrWhiteSpace(options.OrleansStorageConn)
                    ? new TableServiceClient(options.OrleansStorageConn)
                    : new TableServiceClient(new Uri(options.OrleansTableUri!), new DefaultAzureCredential());

                silo.Configure<EndpointOptions>(o =>
                {
                    o.AdvertisedIPAddress = IPAddress.Parse(options.PodIp);
                    o.SiloPort = options.OrleansSiloPort;
                    o.GatewayPort = options.OrleansGatewayPort;
                    o.SiloListeningEndpoint = new IPEndPoint(IPAddress.Any, options.OrleansSiloPort);
                    o.GatewayListeningEndpoint = new IPEndPoint(IPAddress.Any, options.OrleansGatewayPort);
                });
                silo.Configure<ClusterMembershipOptions>(o =>
                {
                    o.IAmAliveTablePublishTimeout = TimeSpan.FromSeconds(5);
                    o.ProbeTimeout = TimeSpan.FromSeconds(2);
                    o.NumMissedProbesLimit = 2;
                    o.TableRefreshTimeout = TimeSpan.FromSeconds(3);
                });
                switch (provider)
                {
                    case var _ when options.OrleansStorageProvider is { } name:
                        var storage = ServerPlugins.Storage(name, plugins);
                        if (!storage.Features().AdoNet)
                            throw new InvalidOperationException($"Storage '{name}' lacks an Orleans ADO.NET driver.");
                        var invariant = storage.RegisterAdoNetDriver();
                        silo.UseAdoNetClustering(o => { o.Invariant = invariant; o.ConnectionString = options.OrleansStorageConn; });
                        silo.AddAdoNetGrainStorage("AutoOrgStore", o => { o.Invariant = invariant; o.ConnectionString = options.OrleansStorageConn; });
                        silo.UseAdoNetReminderService(o => { o.Invariant = invariant; o.ConnectionString = options.OrleansStorageConn; });
                        break;
                    case "redis":
                        silo.UseRedisClustering(o => o.ConfigurationOptions = ConfigurationOptions.Parse(options.OrleansStorageConn!));
                        silo.AddRedisGrainStorage("AutoOrgStore", o => o.ConfigurationOptions = ConfigurationOptions.Parse(options.OrleansStorageConn!));
                        silo.UseRedisReminderService(o => o.ConfigurationOptions = ConfigurationOptions.Parse(options.OrleansStorageConn!));
                        break;
                    case "azure":
                        silo.UseAzureStorageClustering(o => { o.TableName = "AutoOrgOrleansMembership"; o.TableServiceClient = CreateTableClient(); });
                        silo.AddAzureTableGrainStorage("AutoOrgStore", o => { o.TableName = "AutoOrgOrleansGrainState"; o.TableServiceClient = CreateTableClient(); });
                        silo.UseAzureTableReminderService(o => { o.TableName = "AutoOrgOrleansReminders"; o.TableServiceClient = CreateTableClient(); });
                        break;
                }
            }
        });
    }

    /// <summary>The addresses of the silos that are up.</summary>
    public static async Task<string[]> PeersAsync(IGrainFactory grains)
    {
        var hosts = await grains.GetGrain<IManagementGrain>(0).GetDetailedHosts(onlyActive: true);
        return [.. hosts.Where(h => h.Status == SiloStatus.Active)
            .Select(h => h.SiloAddress.Endpoint.Address.ToString())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }
}
