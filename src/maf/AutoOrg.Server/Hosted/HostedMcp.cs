using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Server;

namespace AutoOrg.Server;

/// <summary>
/// The tools at `/mcp`, over Streamable HTTP. No request depends on an earlier one, so any replica can answer any of them.
/// </summary>
internal static class HostedMcp
{
    /// <summary>The server calls itself for the person whose token came with the request.</summary>
    private sealed class HostedLink(HostedAccess access, IHttpContextAccessor http) : IHostLink
    {
        public bool IsLocal => false;

        public string Person => Caller.Owner.Key;
        private Caller Caller => OwnerGate.CallerOf(http.HttpContext ?? throw new InvalidOperationException("There is no request to answer."));

        public Task<HttpClient> ConnectAsync(CancellationToken ct, bool start = true) => Task.FromResult(access.ClientFor(Caller));
    }

    public static void AddTo(IServiceCollection services, HostedServer hosted)
    {
        var http = new HttpContextAccessor();
        services.AddSingleton<IHttpContextAccessor>(http);
        var link = new HostedLink(hosted.Access, http);
        // One for all requests: it counts what each person has open.
        services.AddSingleton(provider => new EventsServer(link, provider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
        services.AddOptions<McpServerOptions>().Configure<EventsServer>((options, events) =>
            McpStdioServer.Configure(options, new DesktopTools(link), events, MapApp.Load(), "the user's own aorg server"));
        services.AddMcpServer().WithHttpTransport(transport => transport.Stateless = true);
    }

    public static void Map(WebApplication app) => app.MapMcp("/mcp");
}
