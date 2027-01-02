using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AutoOrg.Server;

/// <summary>Runs `--profile hosted`, and what its operator can do from a shell.</summary>
internal static class HostedHost
{
    /// <summary>What the model drivers fall back to. On a server for several people nobody may use the operator's keys.</summary>
    private static readonly string[] ServerKeys =
        ["OPENROUTER_API_KEY", "OPENROUTER_BASE_URL", "OPENROUTER_SITE_URL", "OPENROUTER_APP_NAME", "GITHUB_COPILOT_TOKEN", "FOUNDRY_API_KEY", "FOUNDRY_ENDPOINT"];

    private static Task<HostedServer> OpenAsync(PluginLifetime lifetime, string? pluginDirectory = null)
        => OpenAsync(lifetime, () => HostedOptions.Read(Environment.GetEnvironmentVariable, pluginDirectory),
            StartupRetry.BudgetFromEnvironment(Environment.GetEnvironmentVariable("AORG_STARTUP_RETRY_SEC")));

    internal static async Task<HostedServer> OpenAsync(PluginLifetime lifetime, Func<HostedOptions> read, TimeSpan budget)
    {
        HostedOptions? options = null;
        try
        {
            // Classify failures while the registry is still active. Roll back before retrying
            // and let the caller's await using own the final attempt, successful or otherwise.
            return await StartupRetry.RunWithPluginsAsync(async ct =>
            {
                options = null;
                options = read();
                await lifetime.StartAsync(options.Plugins, ct).ConfigureAwait(false);
                return new HostedServer(options) { PluginsStarted = true };
            }, budget, Console.Error, () => options?.Plugins, beforeRetry: lifetime.StopAsync).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or TimeoutException)
        {
            throw new InvalidOperationException($"The database can't be used: {ex.Message}", ex);
        }
    }

    public static async Task<int> RunAsync(bool listRoutes, string? pluginDirectory = null)
    {
        await using var lifetime = new PluginLifetime();
        var hosted = await OpenAsync(lifetime, pluginDirectory).ConfigureAwait(false);
        foreach (var name in ServerKeys) Environment.SetEnvironmentVariable(name, null);
        var output = Console.Out;
        Console.SetOut(SecretRedactor.Wrap(listRoutes ? Console.Error : Console.Out, hosted.RedactForLog));
        Console.SetError(SecretRedactor.Wrap(Console.Error, hosted.RedactForLog));
        if (hosted.RenewSecrets() is > 0 and var renewed) Console.WriteLine($"[aorg-server] encrypted {renewed} stored secret(s) with the newest key");
        CrashPoint.Armed = hosted.Options.IsLocal;
        var profile = new DesktopProfile(hosted);
        await using var server = await ApplianceHostBuilder.BuildAsync(profile.ToOptions()).ConfigureAwait(false);
        if (listRoutes)
        {
            foreach (var line in Routes(server.App)) output.WriteLine(line);
            return 0;
        }
        try { await server.App.StartAsync().ConfigureAwait(false); }
        catch (IOException ex) { throw new InvalidOperationException(ex.Message); }
        Console.WriteLine($"[aorg-server] hosted server ready for {profile.Origin}, listening on {hosted.Options.BindHost}:{hosted.Options.Port}");
        await server.App.WaitForShutdownAsync().ConfigureAwait(false);
        return 0;
    }

    /// <summary>Every route the server has, with who may use it, read from the endpoints themselves.</summary>
    private static IEnumerable<string> Routes(WebApplication app)
        => ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"]).Select(m => (Method: m, Path: "/" + e.RoutePattern.RawText!.Trim('/'))))
            .Distinct().OrderBy(r => r.Path, StringComparer.Ordinal).ThenBy(r => r.Method, StringComparer.Ordinal)
            .Select(r => $"{r.Method}\t{r.Path}\t{HostedAccess.Describe(r.Method, r.Path)}");

    public static async Task<int> ListUsersAsync()
    {
        await using var lifetime = new PluginLifetime();
        foreach (var person in (await OpenAsync(lifetime).ConfigureAwait(false)).People()) Console.WriteLine($"{person.Subject}\t{person.Name}\t{person.Issuer}");
        return 0;
    }

    public static async Task<int> ResetAsync(string user, bool confirmed)
    {
        await using var lifetime = new PluginLifetime();
        var hosted = await OpenAsync(lifetime).ConfigureAwait(false);
        var found = hosted.People().Where(p => p.Subject == user).ToList();
        if (found.Count != 1)
        {
            Console.Error.WriteLine($"error: {(found.Count == 0 ? "nobody" : "more than one person")} here has the id '{user}'. `aorg-server hosted users` lists everyone, with the id first.");
            return 1;
        }
        var person = found[0];
        if (!confirmed)
        {
            Console.Error.WriteLine($"This removes the approval passkeys of {person.Name}, signs them out, returns their live organizations to draft, and discards everything waiting for their approval.");
            Console.Error.Write("Type RESET to continue: ");
            if (Console.ReadLine() != "RESET") return 1;
        }
        var profile = new DesktopProfile(hosted) { Registry = hosted.Database.Registry() };
        var owner = hosted.Owner(person.Key);
        hosted.Access.EndSessions(person.Key);
        // Replicas compare their organizations with the database every five seconds, if they miss the notification.
        await OwnerReset.RunAsync(owner, profile.Registry, hosted.Database.Tasks(), TimeSpan.FromSeconds(7)).ConfigureAwait(false);
        owner.Audit(new { at = DateTimeOffset.UtcNow, action = "passkey_reset", name = "whoever runs this server", through = "command line" });
        Console.WriteLine($"The passkeys of {person.Name} are removed. They set up a new one after signing in again.");
        return 0;
    }
}
