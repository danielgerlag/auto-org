using AutoOrg.Server;

namespace AutoOrg.Tests;

public class OrleansPortOptionsTests
{
    [Fact]
    public void OrleansPorts_DefaultAndAcceptFlags()
    {
        var defaults = AutoOrgServerOptions.ParseArgs([]);
        Assert.Equal(11111, defaults.OrleansSiloPort);
        Assert.Equal(30000, defaults.OrleansGatewayPort);

        var custom = AutoOrgServerOptions.ParseArgs(["--orleans-silo-port", "12111", "--orleans-gateway-port", "31000"]);
        Assert.Equal(12111, custom.OrleansSiloPort);
        Assert.Equal(31000, custom.OrleansGatewayPort);

        Assert.Throws<ArgumentOutOfRangeException>(() => AutoOrgServerOptions.ParseArgs(["--orleans-silo-port", "0"]));
        Assert.Throws<ArgumentOutOfRangeException>(() => AutoOrgServerOptions.ParseArgs(["--orleans-gateway-port", "70000"]));
    }

    [Fact]
    public void OrleansPorts_ReadEnvironmentVariables()
    {
        var silo = Environment.GetEnvironmentVariable("ORLEANS_SILO_PORT");
        var gateway = Environment.GetEnvironmentVariable("ORLEANS_GATEWAY_PORT");
        try
        {
            Environment.SetEnvironmentVariable("ORLEANS_SILO_PORT", "12111");
            Environment.SetEnvironmentVariable("ORLEANS_GATEWAY_PORT", "31000");
            var options = AutoOrgServerOptions.ParseArgs([]);
            Assert.Equal(12111, options.OrleansSiloPort);
            Assert.Equal(31000, options.OrleansGatewayPort);

            Assert.Equal(13111, AutoOrgServerOptions.ParseArgs(["--orleans-silo-port", "13111"]).OrleansSiloPort);

            Environment.SetEnvironmentVariable("ORLEANS_SILO_PORT", "nope");
            Assert.Throws<ArgumentOutOfRangeException>(() => AutoOrgServerOptions.ParseArgs([]));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORLEANS_SILO_PORT", silo);
            Environment.SetEnvironmentVariable("ORLEANS_GATEWAY_PORT", gateway);
        }
    }
}
