using System.Net;
using System.Text.Json;
using AutoOrg.Visualizer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoOrg.Cli;

internal static class UiCommand
{
    internal const string Usage = """
        aorg ui [--connect <url>]... [--port N] [--config path.json]
          Serve the read-only Mission Control fleet on 127.0.0.1 (default port 5180).
          Add trusted HTTPS or loopback HTTP origins; default http://127.0.0.1:8080.
          Config: {"sources":[{"name":"Development","url":"http://localhost:8080"}]}
          No credentials are forwarded. Open each source directly for operations.
        """;

    private sealed record Config(SourceConfig?[]? Sources);
    private sealed record SourceConfig(string? Name, string? Url);
    private sealed record Source(string Id, string Name, string Url);

    internal static async Task<int> RunAsync(string[] args, TextWriter stdout, CancellationToken ct)
    {
        var (port, sources) = Parse(args);
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
        builder.Services.AddRouting();
        await using var app = builder.Build();
        using var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ActivityHeadersPropagator = null
        })
        {
            Timeout = TimeSpan.FromSeconds(5),
            MaxResponseContentBufferSize = 1024 * 1024
        };

        app.Use(async (context, next) =>
        {
            var host = context.Request.Host.Host;
            if (host != "127.0.0.1" && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            await next(context);
        });

        app.MapGet("/", () => Results.Redirect("/mission#fleet"));
        MissionHost.Map(app, "fleet", "Fleet", null, ["fleet"],
            VisualizerAuthorization.AnonymousLoopbackPolicy, null, "AutoOrg");
        app.MapGet("/mission/fleet", () => Results.Json(new { sources = sources.Values }));
        foreach (var path in new[] { "/mission/discovery", "/v1/orgs", "/healthz", "/ring" })
        {
            app.MapGet("/sources/{id}" + path, (string id, HttpContext context) =>
            {
                if (context.Request.QueryString.HasValue || !sources.TryGetValue(id, out var source))
                    return Task.FromResult(Results.NotFound());
                return ReadAsync(client, source.Url + path, context.RequestAborted);
            });
        }

        await app.StartAsync(ct);
        stdout.WriteLine($"{app.Urls.Single()}/mission#fleet");
        await app.WaitForShutdownAsync(ct);
        return 0;
    }

    private static async Task<IResult> ReadAsync(HttpClient client, string url, CancellationToken ct)
    {
        try
        {
            using var response = await client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
                return Results.StatusCode((int)response.StatusCode >= 400 ? (int)response.StatusCode : 502);

            var payload = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(ct));
            return Results.Json(payload);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            return Results.StatusCode(StatusCodes.Status502BadGateway);
        }
    }

    private static (int Port, Dictionary<string, Source> Sources) Parse(string[] args)
    {
        int port = 5180;
        var sources = new Dictionary<string, Source>();
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 == args.Length)
                throw new ArgumentException(Usage);
            string value = args[i + 1];
            switch (args[i])
            {
                case "--connect":
                    Add(null, value);
                    break;
                case "--config":
                    using (var file = File.OpenRead(value))
                    {
                        var config = JsonSerializer.Deserialize<Config>(file, JsonSerializerOptions.Web);
                        if (config?.Sources is not { Length: > 0 })
                            throw new ArgumentException("Fleet config requires a non-empty sources array.");
                        foreach (var source in config.Sources)
                            Add(source?.Name, source?.Url);
                    }
                    break;
                case "--port" when int.TryParse(value, out port) && port is >= 0 and <= 65535:
                    break;
                default:
                    throw new ArgumentException(Usage);
            }
        }
        if (sources.Count == 0)
            Add(null, "http://127.0.0.1:8080");
        return (port, sources);

        void Add(string? name, string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https") || !uri.IsWellFormedOriginalString() || uri.Port == 0
                || url.IndexOfAny(['@', '?', '#', '%', '\\']) >= 0
                || url.TrimEnd('/').IndexOf('/', uri.Scheme.Length + 3) >= 0
                || uri.Scheme == "http" && uri.Host != "localhost" &&
                    !(IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip)))
                throw new ArgumentException("Expected a trusted HTTPS or loopback HTTP origin without credentials, path, query or fragment.");

            var id = $"s{sources.Count + 1}";
            sources.Add(id, new Source(id, string.IsNullOrWhiteSpace(name) ? uri.Authority : name,
                uri.GetLeftPart(UriPartial.Authority)));
        }
    }
}
