using AutoOrg.Server;

var options = AutoOrgServerOptions.ParseArgs(args);
bool isApiMode = string.Equals(options.Mode, "api", StringComparison.OrdinalIgnoreCase);
if (options.ShowHelp || (!isApiMode && string.IsNullOrWhiteSpace(options.SpecPath) && string.IsNullOrWhiteSpace(options.BundlePath)))
{
    Console.WriteLine(AutoOrgServerOptions.UsageText);
    return options.ShowHelp ? 0 : 1;
}

await using var server = await ApplianceHostBuilder.BuildAsync(options);
Console.WriteLine($"aorg-server ({options.Mode}, cluster={options.ClusterMode}) listening on http://{options.BindHost}:{options.Port}" +
                  (options.AdminPort is { } ap && ap != options.Port ? $" (admin/internal: http://{options.BindHost}:{ap})" : "") +
                  (options.EnableUi ? $" (UI: http://{options.BindHost}:{options.AdminPort ?? options.Port}/ui)" : ""));
await server.App.RunAsync();
return 0;
