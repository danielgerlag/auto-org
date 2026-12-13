using AutoOrg.Server;

var options = AutoOrgServerOptions.ParseArgs(args);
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

await using var server = await ApplianceHostBuilder.BuildAsync(options);
var displayHost = options.BindHost == "0.0.0.0" ? "127.0.0.1" : options.BindHost;
Console.WriteLine(
    $"{C("1;36", "aorg-server")} {C("2", $"v{AutoOrgServerOptions.ServerVersion}")} " +
    $"({C("1", options.Mode)}, cluster={options.ClusterMode}) " +
    $"listening on {C("1;32", $"http://{options.BindHost}:{options.Port}")}" +
    (options.AdminPort is { } ap && ap != options.Port ? $"  {C("33", $"admin: http://{displayHost}:{ap}")}" : "") +
    (options.EnableUi ? $"  {C("36", $"UI: http://{displayHost}:{options.AdminPort ?? options.Port}/ui")}" : ""));
await server.App.RunAsync();
return 0;
