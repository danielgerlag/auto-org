using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoOrg.Runtime;
using AutoOrg.Server;
using Microsoft.AspNetCore.Routing;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>
/// Who may call each route the server maps. A route that is not listed fails, and every listed one is called with
/// credentials that must be refused and with ones that must not. The desktop and hosted profiles have their own gate and tests.
/// </summary>
public sealed partial class ServerRouteAuthorizationTests : IDisposable
{
    private enum Access
    {
        /// <summary>Needs no credential.</summary>
        Open,
        /// <summary>The admin key, a browser session or any verified JWT.</summary>
        Read,
        /// <summary>The admin key or a JWT with the admin role.</summary>
        Admin,
        /// <summary>As <see cref="Admin"/>, or a browser session.</summary>
        AdminOrSession,
        /// <summary>A verified JWT when an issuer is configured; its role is compared with the task later.</summary>
        RoleTask,
        /// <summary>Only a signature over a waiting task, which has its own tests. Nothing else gets a success here.</summary>
        TaskSignature,
        IngressSignature,
        McpToken,
        ClusterSecret
    }

    private static readonly Dictionary<string, Access> Routes = new(StringComparer.Ordinal)
    {
        ["GET /healthz"] = Access.Open,
        ["GET /ring"] = Access.Read,
        ["GET /"] = Access.Read,
        ["GET /ui"] = Access.Read,
        ["GET /ui/login"] = Access.Open,
        ["POST /ui/login"] = Access.Open,
        ["GET /mission/{file?}"] = Access.Read,
        ["GET /mission/discovery"] = Access.Read,
        ["GET /openapi.json"] = Access.Read,
        ["GET /docs"] = Access.Read,

        ["POST /mcp"] = Access.McpToken,
        ["GET /mcp"] = Access.Open,
        ["PUT /mcp"] = Access.Open,
        ["PATCH /mcp"] = Access.Open,
        ["DELETE /mcp"] = Access.Open,

        ["POST /ingress/{target}/{msgType}"] = Access.IngressSignature,
        ["POST /v1/ingress/{target}/{msgType}"] = Access.IngressSignature,
        ["POST /v1/files"] = Access.Read,
        ["GET /v1/files/{fileId}"] = Access.Read,
        ["GET /v1/inbox/{receiptId}"] = Access.Read,
        ["GET /v1/inbox"] = Access.Admin,
        ["GET /v1/inbox/stats"] = Access.Admin,
        ["POST /v1/inbox/{envelopeId}/requeue"] = Access.Admin,
        ["POST /v1/inbox/{envelopeId}/cancel"] = Access.Admin,
        ["DELETE /v1/inbox/{envelopeId}"] = Access.Admin,
        ["GET /v1/outbox/dead"] = Access.Admin,
        ["GET /v1/outbox/retrying"] = Access.Admin,
        ["POST /v1/outbox/retrying/{batchId}/retry"] = Access.Admin,
        ["POST /v1/outbox/retrying/{batchId}/stop"] = Access.Admin,
        ["POST /v1/outbox/dead/{batchId}/requeue"] = Access.Admin,
        ["POST /v1/outbox/dead/{batchId}/confirm-call"] = Access.Admin,
        ["DELETE /v1/outbox/dead/{batchId}"] = Access.Admin,
        ["GET /v1/state"] = Access.Read,
        ["GET /v1/state/{actor}/keys"] = Access.Read,
        ["GET /v1/state/{actor}/{key}"] = Access.Read,
        ["POST /v1/state/{actor}/{key}/outbox/dead/{itemId}/requeue"] = Access.Admin,
        ["POST /v1/state/{actor}/{key}/outbox/dead/{itemId}/release"] = Access.Admin,
        ["POST /v1/state/{actor}/{key}/outbox/retrying/{itemId}/retry"] = Access.Admin,
        ["POST /v1/state/{actor}/{key}/outbox/retrying/{itemId}/stop"] = Access.Admin,
        ["GET /v1/memories/{storeName}"] = Access.Read,
        ["POST /v1/memories/{storeName}/curate"] = Access.AdminOrSession,
        ["GET /v1/role-tasks/pending"] = Access.Read,
        ["POST /v1/role-tasks/{taskId}/respond"] = Access.RoleTask,
        ["POST /v1/role-tasks/callback"] = Access.TaskSignature,
        ["GET /v1/flights"] = Access.Read,
        ["GET /v1/correlations"] = Access.Read,
        ["GET /v1/telemetry"] = Access.Read,
        ["GET /v1/sandboxes"] = Access.Read,
        ["GET /v1/sandboxes/lease"] = Access.Read,
        ["GET /v1/sandboxes/lease/files"] = Access.Read,
        ["GET /v1/sandboxes/lease/events"] = Access.Read,
        ["POST /v1/sandboxes/lease/snapshot"] = Access.Admin,
        ["POST /v1/sandboxes/lease/revoke-identity"] = Access.Admin,
        ["DELETE /v1/sandboxes/lease"] = Access.Admin,
        ["GET /v1/sandboxes/{agent}/{threadKey}"] = Access.Read,
        ["GET /v1/sandboxes/{agent}/{threadKey}/files"] = Access.Read,
        ["GET /v1/sandboxes/{agent}/{threadKey}/events"] = Access.Read,
        ["POST /v1/sandboxes/{agent}/{threadKey}/snapshot"] = Access.Admin,
        ["POST /v1/sandboxes/{agent}/{threadKey}/revoke-identity"] = Access.Admin,
        ["DELETE /v1/sandboxes/{agent}/{threadKey}"] = Access.Admin,

        ["GET /api/stream"] = Access.Read,
        ["GET /api/bootstrap"] = Access.Read,
        ["GET /api/counterfactual"] = Access.Read,
        ["POST /api/counterfactual"] = Access.Read,
        ["POST /api/dispatch"] = Access.AdminOrSession,
        ["POST /api/role-tasks/{taskId}/respond"] = Access.AdminOrSession,
        ["POST /api/role-tasks/mode"] = Access.AdminOrSession,
        ["POST /api/memory/{storeName}/curate"] = Access.AdminOrSession,
        ["GET /api/orgs/{orgId}/topology"] = Access.Read,

        ["GET /v1/orgs"] = Access.Read,
        ["GET /v1/orgs/{orgId}"] = Access.Read,
        ["POST /v1/orgs/{orgId}/deploy"] = Access.Admin,
        ["POST /v1/orgs/{orgId}/diff"] = Access.Read,
        ["POST /v1/orgs/{orgId}/upgrade"] = Access.Admin,
        ["POST /v1/orgs/{orgId}/pause"] = Access.Admin,
        ["POST /v1/orgs/{orgId}/resume"] = Access.Admin,
        ["DELETE /v1/orgs/{orgId}"] = Access.Admin,
        ["POST /v1/verify"] = Access.Read,
        ["GET /v1/orgs/{orgId}/openapi.json"] = Access.Read,
        ["GET /v1/orgs/{orgId}/docs"] = Access.Read,

        ["POST /v1/orgs/{orgId}/ingress/{target}/{msgType}"] = Access.IngressSignature,
        ["POST /v1/orgs/{orgId}/files"] = Access.Read,
        ["GET /v1/orgs/{orgId}/files/{fileId}"] = Access.Read,
        ["GET /v1/orgs/{orgId}/inbox/{receiptId}"] = Access.Read,
        ["GET /v1/orgs/{orgId}/inbox"] = Access.Admin,
        ["GET /v1/orgs/{orgId}/inbox/stats"] = Access.Admin,
        ["POST /v1/orgs/{orgId}/inbox/{envelopeId}/requeue"] = Access.Admin,
        ["POST /v1/orgs/{orgId}/inbox/{envelopeId}/cancel"] = Access.Admin,
        ["DELETE /v1/orgs/{orgId}/inbox/{envelopeId}"] = Access.Admin,
        ["GET /v1/orgs/{orgId}/outbox/dead"] = Access.Admin,
        ["GET /v1/orgs/{orgId}/outbox/retrying"] = Access.Admin,
        ["POST /v1/orgs/{orgId}/outbox/retrying/{batchId}/retry"] = Access.Admin,
        ["POST /v1/orgs/{orgId}/outbox/retrying/{batchId}/stop"] = Access.Admin,
        ["POST /v1/orgs/{orgId}/outbox/dead/{batchId}/requeue"] = Access.Admin,
        ["POST /v1/orgs/{orgId}/outbox/dead/{batchId}/confirm-call"] = Access.Admin,
        ["DELETE /v1/orgs/{orgId}/outbox/dead/{batchId}"] = Access.Admin,
        ["GET /v1/orgs/{orgId}/state"] = Access.Read,
        ["GET /v1/orgs/{orgId}/state/{actor}/keys"] = Access.Read,
        ["GET /v1/orgs/{orgId}/state/{actor}/{key}"] = Access.Read,
        ["GET /v1/orgs/{orgId}/memories/{storeName}"] = Access.Read,
        ["POST /v1/orgs/{orgId}/memories/{storeName}/curate"] = Access.Admin,
        ["GET /v1/orgs/{orgId}/role-tasks/pending"] = Access.Read,
        ["POST /v1/orgs/{orgId}/role-tasks/{taskId}/respond"] = Access.RoleTask,
        ["POST /v1/orgs/{orgId}/role-tasks/callback"] = Access.TaskSignature,
        ["GET /v1/orgs/{orgId}/flights"] = Access.Read,
        ["GET /v1/orgs/{orgId}/correlations"] = Access.Read,
        ["GET /v1/orgs/{orgId}/telemetry"] = Access.Read,
        ["GET /v1/orgs/{orgId}/sandboxes"] = Access.Read,
        ["GET /v1/orgs/{orgId}/sandboxes/lease"] = Access.Read,
        ["GET /v1/orgs/{orgId}/sandboxes/lease/files"] = Access.Read,
        ["GET /v1/orgs/{orgId}/sandboxes/lease/events"] = Access.Read,
        ["POST /v1/orgs/{orgId}/sandboxes/lease/snapshot"] = Access.Admin,
        ["POST /v1/orgs/{orgId}/sandboxes/lease/revoke-identity"] = Access.Admin,
        ["DELETE /v1/orgs/{orgId}/sandboxes/lease"] = Access.Admin,
        ["GET /v1/orgs/{orgId}/sandboxes/{agent}/{threadKey}"] = Access.Read,
        ["GET /v1/orgs/{orgId}/sandboxes/{agent}/{threadKey}/files"] = Access.Read,
        ["GET /v1/orgs/{orgId}/sandboxes/{agent}/{threadKey}/events"] = Access.Read,
        ["POST /v1/orgs/{orgId}/sandboxes/{agent}/{threadKey}/snapshot"] = Access.Admin,
        ["POST /v1/orgs/{orgId}/sandboxes/{agent}/{threadKey}/revoke-identity"] = Access.Admin,
        ["DELETE /v1/orgs/{orgId}/sandboxes/{agent}/{threadKey}"] = Access.Admin,

        ["POST /internal/deliver"] = Access.ClusterSecret,
        ["POST /internal/orgs/{orgId}/deliver"] = Access.ClusterSecret,
    };

    private const string Spec = """
        org RouteOrg version "1.0.0"
          msg Ping(id: Id)
          memory Notes: log Public
          actor Echo[id: Id] {
            state { hits: Int = 0 }
            on p: Ping from Client { hits = hits + 1 }
          }
          verify P {
            bounds { Id: {"1"} max_mailboxes: 2 max_agent_steps: 0 }
            input Client: Ping -> Echo
            invariant NonNeg: forall e in Echo: e.hits >= 0
          }
        """;

    private const string AdminKey = "route-admin-key", IngressSecret = "route-ingress-secret", ClusterSecret = "route-cluster-secret",
        McpToken = "route-mcp-token-0123456789", JwtSecret = "route-jwt-signing-secret-0123456789abcdef";

    private const string ServerBindings = $"""
        [server]
        admin_api_key = "{AdminKey}"
        ingress_hmac_secret = "{IngressSecret}"
        jwt_hmac_secret = "{JwtSecret}"

        """;

    private const string McpBindings = $"""
        [mcp_server]
        token = "{McpToken}"

        [mcp_server.tools.ping]
        target = "Echo"
        message = "Ping"
        sender = "Client"
        """;

    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"aorg-routes-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("fabric")]
    [InlineData("orleans")]
    [InlineData("api")]
    public async Task EveryMappedRoute_HasADecision_AndKeepsToIt(string host)
    {
        var port = GetFreePort();
        await using var server = await ApplianceHostBuilder.BuildAsync(Options(host, port));
        await server.App.StartAsync();
        var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        using var _ = http;
        if (host == "api")
        {
            using var deploy = Request("POST", "/v1/orgs/acme/deploy", "admin key", new { aorgSource = Spec });
            (await http.SendAsync(deploy)).EnsureSuccessStatusCode();
        }

        var mapped = ((IEndpointRouteBuilder)server.App).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(e => e.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods.Select(m => $"{m} /{e.RoutePattern.RawText!.Trim('/')}"))
            .Distinct().ToList();
        Assert.Empty(mapped.Where(r => !Routes.ContainsKey(r)));

        var wrong = new List<string>();
        foreach (var route in mapped)
        {
            var (refused, admitted) = Callers(Routes[route]);
            foreach (var caller in refused.Concat(admitted))
            {
                var isRefused = refused.Contains(caller);
                using var request = RequestFor(route, caller, isRefused);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                var answer = $"{route} as {caller}: {(int)response.StatusCode}";
                if (Routes[route] == Access.TaskSignature ? response.IsSuccessStatusCode
                    : isRefused != response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    wrong.Add(answer);
            }
        }
        Assert.Empty(wrong);
        await server.App.StopAsync();
    }

    private static (string[] Refused, string[] Admitted) Callers(Access access) => access switch
    {
        Access.Open => ([], ["nobody"]),
        Access.Read => (["nobody", "wrong key"], ["viewer", "session", "admin key"]),
        Access.Admin => (["nobody", "wrong key", "viewer", "session"], ["admin key", "admin"]),
        Access.AdminOrSession => (["nobody", "wrong key", "viewer"], ["session", "admin key", "admin"]),
        Access.RoleTask => (["nobody", "wrong key", "session", "admin key"], ["viewer"]),
        Access.TaskSignature => (["nobody", "admin key"], []),
        Access.IngressSignature => (["nobody", "admin key"], []),
        Access.McpToken => (["nobody", "admin key"], ["mcp"]),
        Access.ClusterSecret => (["nobody", "admin key"], ["peer"]),
        _ => throw new ArgumentOutOfRangeException(nameof(access))
    };

    [GeneratedRegex(@"\{(\w+)\??\}")]
    private static partial Regex Parameter();

    private static HttpRequestMessage RequestFor(string route, string caller, bool refused)
    {
        var (method, pattern) = (route.Split(' ')[0], route.Split(' ')[1]);
        var path = Parameter().Replace(pattern, m => m.Groups[1].Value switch
        {
            // Some checks come after the org is found. A caller who gets through a mutation must not change the org for the next one.
            "orgId" => refused || method == "GET" ? "acme" : "nope",
            "target" => "Echo",
            "msgType" => "Ping",
            "storeName" => "Notes",
            "file" => "index.html",
            "receiptId" => "rcpt_unknown",
            _ => "x"
        });
        var request = Request(method, path, caller, new { });
        if (route == "POST /ui/login") request.Content = new FormUrlEncodedContent([new("key", "wrong")]);
        return request;
    }

    private static HttpRequestMessage Request(string method, string path, string caller, object body)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method is "POST" or "PUT" or "PATCH") request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        switch (caller)
        {
            case "nobody": break;
            case "wrong key": request.Headers.Add("X-AutoOrg-Api-Key", "not-the-key"); break;
            case "admin key": request.Headers.Add("X-AutoOrg-Api-Key", AdminKey); break;
            case "viewer": request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Jwt("Viewer")); break;
            case "admin": request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Jwt(ServerSecurityPolicy.DefaultAdminRole)); break;
            case "mcp": request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", McpToken); break;
            case "peer": request.Headers.Add("X-AutoOrg-Cluster-Secret", ClusterSecret); break;
            case "session":
                var cookie = new ServerSecurityPolicy(new(AdminApiKey: AdminKey)).CreateSessionCookie(AdminKey);
                request.Headers.Add("Cookie", $"{ServerSecurityPolicy.SessionCookieName}={cookie}");
                break;
            default: throw new ArgumentOutOfRangeException(nameof(caller), caller, null);
        }
        return request;
    }

    private static string Jwt(string role) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        claims: [new Claim("sub", role), new Claim("roles", role)], expires: DateTime.UtcNow.AddMinutes(10),
        signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSecret)), SecurityAlgorithms.HmacSha256)));

    private AutoOrgServerOptions Options(string host, int port)
    {
        string File(string name, string content)
        {
            var path = Path.Combine(_dir, name);
            System.IO.File.WriteAllText(path, content);
            return path;
        }

        return host switch
        {
            "api" => new AutoOrgServerOptions
            {
                Mode = "api", BindingsPath = File("server.toml", ServerBindings), BindHost = "127.0.0.1", Port = port, EnableUi = true,
                ClusterMode = "rendezvous", ClusterSecret = ClusterSecret, PodIp = "127.0.0.1", StaticPeers = [new ClusterPeer("127.0.0.1", $"http://127.0.0.1:{port}")]
            },
            "orleans" => new AutoOrgServerOptions
            {
                SpecPath = File("org.aorg", Spec), BindingsPath = File("aorg.toml", ServerBindings + McpBindings), BindHost = "127.0.0.1", Port = port, EnableUi = true,
                ClusterMode = "orleans", OrleansUseLocalhost = true, OrleansSiloPort = GetFreePort(), OrleansGatewayPort = GetFreePort(), PodIp = "127.0.0.1"
            },
            _ => new AutoOrgServerOptions
            {
                SpecPath = File("org.aorg", Spec), BindingsPath = File("aorg.toml", ServerBindings + McpBindings), BindHost = "127.0.0.1", Port = port, EnableUi = true,
                ClusterMode = "rendezvous", ClusterSecret = ClusterSecret, PodIp = "127.0.0.1", StaticPeers = [new ClusterPeer("127.0.0.1", $"http://127.0.0.1:{port}")]
            }
        };
    }
}
