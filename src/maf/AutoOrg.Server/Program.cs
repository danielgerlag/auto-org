using AutoOrg.Runtime;
using AutoOrg.Server;

AutoOrgSelfUpdater.CleanupStaleBackup();

if (args is ["certify-orleans"])
    return await OrleansCertificationAdapter.ServeAsync();

if (args is ["plugin", .. var pluginArgs])
    return PluginCommands.Run(pluginArgs, Console.Out, Console.Error);

if (args.Length > 0 && args[0] is "upgrade" or "update" or "--upgrade")
{
    var rest = args[1..];
    if (!AutoOrgSelfUpdater.ParseUpgradeArgs(rest, out var checkOnly, out var targetVersion, out var includePre, out var showHelp, out var err))
    {
        Console.Error.WriteLine($"error: {err}");
        return 1;
    }
    if (showHelp)
    {
        Console.WriteLine("aorg-server upgrade [--check] [--version <tag>] [--prerelease | --stable]");
        Console.WriteLine("  Check for or install a newer `aorg-server` release (verifies SHA256SUMS.txt for standalone binaries or runs `dotnet tool update` for global tools).");
        return 0;
    }
    var updateRes = await AutoOrgSelfUpdater.RunAsync(
        new SelfUpdateOptions(
            ToolName: "aorg-server",
            NuGetPackageId: "AutoOrg.Server",
            CurrentVersion: AutoOrgServerOptions.ServerVersion,
            TargetVersion: targetVersion,
            IncludePrerelease: includePre,
            CheckOnly: checkOnly),
        Console.Out,
        Console.Error);
    return updateRes.ExitCode;
}

if (await DesktopCommands.TryRunAsync(args) is { } desktopExit)
    return desktopExit;

try
{
    var starting = true;
    var options = AutoOrgServerOptions.ParseArgs(args) with { ReportingStartupErrors = () => Volatile.Read(ref starting) };
    if (options.Healthcheck)
        return await ServerHealthcheck.RunAsync(options);

    if (options.ShowVersion)
    {
        Console.WriteLine($"aorg-server {AutoOrgServerOptions.ServerVersion}");
        return 0;
    }

    bool isApiMode = string.Equals(options.Mode, "api", StringComparison.OrdinalIgnoreCase);
    if (options.ShowHelp || (!isApiMode && string.IsNullOrWhiteSpace(options.SpecPath) && string.IsNullOrWhiteSpace(options.BundlePath)))
    {
        Console.WriteLine(AutoOrgServerOptions.UsageText);
        return options.ShowHelp ? 0 : 1;
    }

    if (options.PodIpOrigin is null)
    {
        var resolved = await AdvertisedAddressResolver.ResolveAsync(
            explicitAddress: null,
            podIp: null,
            ecsMetadataUri: Environment.GetEnvironmentVariable("ECS_CONTAINER_METADATA_URI_V4"));
        options = options with { PodIp = resolved.Address, PodIpOrigin = resolved.Source };
    }

    bool color = !Console.IsOutputRedirected
        && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"))
        && !string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase);
    string C(string code, string s) => color ? $"\x1b[{code}m{s}\x1b[0m" : s;

    Console.WriteLine($"[aorg-server] advertised address {options.PodIp} ({options.PodIpOrigin})");

    var startupBudget = StartupRetry.BudgetFromEnvironment(Environment.GetEnvironmentVariable("AORG_STARTUP_RETRY_SEC"));
    // Each attempt builds a fresh registry. Keep its classifiers until retry handling completes.
    AutoOrg.Plugin.Abstractions.ServerProviders? providers = null;
    var server = await StartupRetry.RunWithPluginsAsync(ct =>
    {
        providers = null;
        return ApplianceHostBuilder.BuildAsync(options with
        {
            ConfigurePlugins = plugins =>
            {
                providers = plugins;
                options.ConfigurePlugins?.Invoke(plugins);
            }
        }, ct);
    }, startupBudget, Console.Error, () => providers);
    await using (server)
    {
        server.App.Lifetime.ApplicationStarted.Register(() => Volatile.Write(ref starting, false));
        var displayHost = options.BindHost == "0.0.0.0" ? "127.0.0.1" : options.BindHost;
        var adminOrPort = options.AdminPort ?? options.Port;
        Console.WriteLine(
            $"{C("1;36", "aorg-server")} {C("2", $"v{AutoOrgServerOptions.ServerVersion}")} " +
            $"({C("1", options.Mode)}, cluster={options.ClusterMode}) " +
            $"listening on {C("1;32", $"http://{options.BindHost}:{options.Port}")}" +
            (options.AdminPort is { } ap && ap != options.Port ? $"  {C("33", $"admin: http://{displayHost}:{ap}")}" : "") +
            $"  {C("36", $"Docs: http://{displayHost}:{adminOrPort}/docs")}" +
            (options.EnableUi ? $"  {C("36", $"UI: http://{displayHost}:{adminOrPort}/ui  Mission: http://{displayHost}:{adminOrPort}/mission")}" : ""));
        try
        {
            return await server.RunUntilShutdownAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }
}
catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidOperationException
    or InvalidDataException or IOException or UnauthorizedAccessException or AutoOrg.Core.OrgBindingsValidationException)
{
    var message = ex.Message;
    if (ex is ArgumentException { ParamName: { } parameter })
    {
        var suffix = $" (Parameter '{parameter}')";
        if (message.EndsWith(suffix, StringComparison.Ordinal))
            message = message[..^suffix.Length];
    }
    Console.Error.WriteLine($"error: {message}");
    return 1;
}
