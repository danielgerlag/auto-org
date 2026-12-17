using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AutoOrg.Cli;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Tests;

public class UiCommandTests
{
    [Theory]
    [InlineData("http://example.org")]
    [InlineData("https://user:password@example.org")]
    [InlineData("http://localhost:8080/other")]
    [InlineData("https://example.org/a/..")]
    [InlineData("https://example.org?token=password")]
    [InlineData("http://localhost#fragment")]
    [InlineData("file:///etc")]
    public async Task RejectsInvalidOriginsBeforeListening(string url)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var errors = new StringWriter();
        Assert.Equal(1, await AorgCliRunner.RunAsync(["ui", "--connect", url], TextWriter.Null, errors, timeout.Token));
        Assert.Contains("origin", errors.ToString());
        Assert.DoesNotContain("password", errors.ToString());
    }

    [Fact]
    public async Task FleetServesEmbeddedUiAndOnlyReadsConfiguredSourcesAnonymously()
    {
        await using var upstream = WebApplication.Create();
        int reads = 0;
        upstream.MapGet("/mission/discovery", (HttpContext context) =>
        {
            Interlocked.Increment(ref reads);
            context.Response.Cookies.Append("session", "local");
            return Results.Json(new
            {
                anonymous = !context.Request.Headers.ContainsKey("Authorization")
                    && !context.Request.Headers.ContainsKey("Cookie")
                    && !context.Request.Headers.ContainsKey("X-Api-Key")
            });
        });
        upstream.MapGet("/v1/orgs", () => Results.Redirect("/mission/discovery"));
        upstream.MapGet("/healthz", () => Results.Json(new { ok = true }));
        upstream.MapGet("/ring", () => Results.Json(new string('x', 1024 * 1024)));
        upstream.Urls.Add("http://127.0.0.1:0");
        await upstream.StartAsync();
        var origin = upstream.Urls.Single();
        var config = $"fleet-{Guid.NewGuid():N}.json";
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new { sources = new[] { new { name = "Local", url = origin } } }));

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ready = new ReadyWriter();
        var errors = new StringWriter();
        var gateway = AorgCliRunner.RunAsync(["ui", "--port", "0", "--config", config,
            "--connect", "https://one.invalid", "--connect", "https://two.invalid"], ready, errors, stop.Token);
        try
        {
            await Task.WhenAny(ready.Address.Task, gateway).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(gateway.IsCompleted, errors.ToString());
            var address = await ready.Address.Task;
            Assert.StartsWith("http://127.0.0.1:", address);
            Assert.EndsWith("/mission#fleet", address);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(address)
            };
            Assert.Equal("/mission#fleet", (await http.GetAsync("/")).Headers.Location?.OriginalString);
            Assert.Equal("text/html", (await http.GetAsync("/mission")).Content.Headers.ContentType?.MediaType);
            var discovery = await http.GetFromJsonAsync<JsonElement>("/mission/discovery");
            Assert.Equal("fleet", discovery.GetProperty("mode").GetString());
            Assert.Equal("AutoOrg", discovery.GetProperty("runtime").GetString());
            Assert.Equal("Fleet", discovery.GetProperty("cluster").GetString());
            Assert.Equal("fleet", Assert.Single(discovery.GetProperty("capabilities").EnumerateArray()).GetString());
            var sources = (await http.GetFromJsonAsync<JsonElement>("/mission/fleet")).GetProperty("sources");
            Assert.Equal(3, sources.GetArrayLength());
            Assert.Equal("Local", sources[0].GetProperty("name").GetString());
            Assert.Equal(origin, sources[0].GetProperty("url").GetString());
            Assert.Equal(0, reads);
            var prefix = "/sources/" + sources[0].GetProperty("id").GetString();

            http.DefaultRequestHeaders.Add("Authorization", "Bearer browser");
            http.DefaultRequestHeaders.Add("Cookie", "session=browser");
            http.DefaultRequestHeaders.Add("X-Api-Key", "browser");
            for (int i = 0; i < 2; i++)
            {
                using var response = await http.GetAsync(prefix + "/mission/discovery");
                Assert.False(response.Headers.Contains("Set-Cookie"));
                Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("anonymous").GetBoolean());
            }
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(prefix + "/healthz")).StatusCode);
            Assert.Equal(HttpStatusCode.BadGateway, (await http.GetAsync(prefix + "/ring")).StatusCode);
            Assert.Equal(HttpStatusCode.BadGateway, (await http.GetAsync(prefix + "/v1/orgs")).StatusCode);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await http.PostAsync(prefix + "/mission/discovery", null)).StatusCode);
            foreach (var path in new[] { "/v1/orgs", "/sources/unknown/healthz", prefix + "/v1/orgs/private",
                prefix + "/mission/discovery?url=other" })
                Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(path)).StatusCode);
            http.DefaultRequestHeaders.Host = "other.invalid";
            Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(prefix + "/mission/discovery")).StatusCode);
            Assert.Equal(2, reads);
        }
        finally
        {
            stop.Cancel();
            File.Delete(config);
            await gateway.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(0, await gateway);
    }

    private sealed class ReadyWriter : StringWriter
    {
        public TaskCompletionSource<string> Address { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void WriteLine(string? value)
        {
            if (value is not null) Address.TrySetResult(value);
        }
    }
}
