using AutoOrg.Server;
using PulseMetrics;

var options = AutoOrgServerOptions.ParseArgs(args) with
{
    ConfigurePlugins = plugins =>
    {
        plugins.RegisterModel(new DemoDriverFactory("rehearsal"));
        plugins.RegisterModel(new DemoDriverFactory("copilot_screen"));
    },
    Mode = "appliance", ClusterMode = "none", BindHost = "127.0.0.1", AdminPort = null,
    BundlePath = null, RoleTaskModeOverride = "deferred", IngressInboxOverride = "off"
};
await using var server = await ApplianceHostBuilder.BuildAsync(options);
var memory = server.Engine!.Memory;
memory.SeedKeyValue("ProductKnowledge", "PulseMetrics", "Product analytics for software teams. Use Helpdesk for current case details.");
memory.SeedCanonical("BrandGuidelines", "Write developer-first launch notes. No promises about uptime, revenue or compliance.");
await server.App.RunAsync();
