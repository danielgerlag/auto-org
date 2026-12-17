using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

internal static class KubernetesScale
{
    private const string Account = "/var/run/secrets/kubernetes.io/serviceaccount/";
    private const int MaxReplicas = 100;

    public static string[] MapIfConfigured(WebApplication app, ServerSecurityPolicy security)
        => MapIfConfigured(app, security, Environment.GetEnvironmentVariable("AORG_KUBERNETES_DEPLOYMENT"),
            () => InCluster(app));

    internal sealed record Connection(string Namespace, HttpMessageHandler Handler, Func<CancellationToken, Task<string>> ReadToken);

    private static Connection? InCluster(WebApplication app)
    {
        var ns = File.ReadAllText(Account + "namespace").Trim();
        if (!ValidLabel(ns) || string.IsNullOrWhiteSpace(File.ReadAllText(Account + "token"))) return null;
        var roots = new X509Certificate2Collection();
        roots.ImportFromPemFile(Account + "ca.crt");
        if (roots.Count == 0) return null;
        app.Lifetime.ApplicationStopped.Register(() =>
        {
            foreach (var root in roots) root.Dispose();
        });
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            DisableCertificateDownloads = true,
            RevocationMode = X509RevocationMode.NoCheck
        };
        policy.CustomTrustStore.AddRange(roots);
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            SslOptions = { CertificateChainPolicy = policy }
        };
        return new Connection(ns, handler, ct => File.ReadAllTextAsync(Account + "token", ct));
    }

    internal static string[] MapIfConfigured(WebApplication app, ServerSecurityPolicy security,
        string? deployment, Func<Connection?> connect)
    {
        if (string.IsNullOrEmpty(deployment)) return [];
        Connection? connection = null;
        if (security.ReadAuthRequired && deployment.Length <= 253 && deployment.Split('.').All(ValidLabel))
        {
            try { connection = connect(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
            {
                // Missing or invalid service account mount: leave Mission available without scaling.
            }
        }
        if (connection is null)
        {
            app.Logger.LogWarning("Scaling disabled. Check admin authentication, AORG_KUBERNETES_DEPLOYMENT and the service account mount.");
            return [];
        }
        var (ns, handler, readToken) = connection;
        var url = $"https://kubernetes.default.svc/apis/apps/v1/namespaces/{ns}/deployments/{deployment}/scale";
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 65536 };
        app.Lifetime.ApplicationStopped.Register(client.Dispose);

        app.MapGet("/mission/scale", async (HttpContext ctx) =>
        {
            if (!security.AuthorizeRead(ctx)) return Error(401, "Unauthorized.");
            return await Send(ctx, null);
        });
        app.MapPost("/mission/scale", async (HttpContext ctx) =>
        {
            if (!security.AuthorizeControlPlaneMutation(ctx)) return Error(401, ServerSecurityPolicy.AdminUnauthorizedError);
            if (!ctx.Request.HasJsonContentType()) return Error(415, "Expected JSON.");
            var (tooLarge, body) = await ServerSecurityPolicy.TryReadBoundedBodyAsync(ctx, ctx.RequestAborted, 4096);
            if (tooLarge) return Error(413, "Scale request too large.");
            Change? change;
            try { change = JsonSerializer.Deserialize<Change>(body); }
            catch (JsonException) { return Error(400, "Invalid scale request."); }
            if (change?.replicas is not (>= 1 and <= MaxReplicas) || !ValidVersion(change.resourceVersion))
                return Error(400, $"Expected replicas from 1 to {MaxReplicas} and a resourceVersion.");
            return await Send(ctx, change);
        });
        return ["scale"];

        async Task<IResult> Send(HttpContext ctx, Change? change)
        {
            ctx.Response.Headers.CacheControl = "no-store";
            try
            {
                using var request = new HttpRequestMessage(change is null ? HttpMethod.Get : HttpMethod.Put, url);
                var token = (await readToken(ctx.RequestAborted)).Trim();
                if (token.Length == 0) return Error(503, "Scaling unavailable.");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (change is not null)
                    request.Content = JsonContent.Create(new
                    {
                        apiVersion = "autoscaling/v1", kind = "Scale",
                        metadata = new { name = deployment, @namespace = ns, change.resourceVersion },
                        spec = new { change.replicas }
                    });
                using var response = await client.SendAsync(request, ctx.RequestAborted);
                if (response.StatusCode == HttpStatusCode.Conflict)
                    return Error(409, "Scale changed. Refresh before retrying.");
                if (!response.IsSuccessStatusCode) return Error(502, "Kubernetes scale request failed.");
                var scale = await response.Content.ReadFromJsonAsync<Scale>(ctx.RequestAborted);
                if (scale?.spec?.replicas is not int replicas || replicas < 0 || !ValidVersion(scale.metadata?.resourceVersion))
                    return Error(502, "Invalid Kubernetes scale response.");
                // Scale.status.replicas counts observed replicas, not ready replicas.
                return Results.Json(new { deployment, @namespace = ns, replicas, scale.metadata!.resourceVersion });
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                return Error(504, "Kubernetes scale request timed out.");
            }
            catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException
                or JsonException or FormatException or InvalidOperationException)
            {
                return Error(502, "Kubernetes scale request failed.");
            }
        }
    }

    private static bool ValidLabel(string label) => label.Length is > 0 and <= 63
        && Regex.IsMatch(label, @"\A[a-z0-9](?:[-a-z0-9]*[a-z0-9])?\z");

    private static bool ValidVersion(string? value) => value is { Length: > 0 and <= 256 }
        && value.Any(c => c != '0') && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    private static IResult Error(int status, string error) => Results.Json(new { ok = false, error }, statusCode: status);

    private sealed record Change(int replicas, string? resourceVersion);
    private sealed record Scale(Metadata? metadata, Spec? spec);
    private sealed record Metadata(string? resourceVersion);
    private sealed record Spec(int? replicas);
}
