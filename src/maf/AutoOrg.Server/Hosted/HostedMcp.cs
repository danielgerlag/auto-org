using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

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

        public Task<HttpClient> ConnectAsync(CancellationToken ct)
            => Task.FromResult(access.ClientFor(OwnerGate.CallerOf(http.HttpContext ?? throw new InvalidOperationException("There is no request to answer."))));
    }

    public static void AddTo(IServiceCollection services, HostedServer hosted)
    {
        var http = new HttpContextAccessor();
        services.AddSingleton<IHttpContextAccessor>(http);
        services.AddMcpServer(options => McpStdioServer.Configure(options, new DesktopTools(new HostedLink(hosted.Access, http)), MapApp.Load(), "the user's own aorg server"))
            .WithHttpTransport(transport => transport.Stateless = true);
    }

    public static void Map(WebApplication app) => app.MapMcp("/mcp");
}
