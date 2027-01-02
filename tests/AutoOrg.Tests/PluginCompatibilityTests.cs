using System.Text.Json;
using AutoOrg.Server;

namespace AutoOrg.Tests;

public sealed class PluginCompatibilityTests
{
    private static PluginManifest Plugin(string? min, string? max) =>
        new(2, 1, "sample", "1.0.0", "Sample.dll", ["messaging:sample"], MinHostVersion: min, MaxHostVersion: max);

    [Theory]
    [InlineData(null, null, "local-custom", true)]
    [InlineData("1.0.0-preview.9", "1.0.0", "1.0.0-preview.10", true)]
    [InlineData("1.0.0", null, "1.0.0+build", true)]
    [InlineData(null, "1.0.0", "1.0.0", false)]
    [InlineData("1.0.0", null, "1.0.0-preview.14", false)]
    [InlineData("1.0.0", "1.0.0+meta", "1.0.0", false)]
    [InlineData("v1.0.0", null, "2.0.0", false)]
    [InlineData("1.0.0-01", null, "2.0.0", false)]
    [InlineData("1.0", null, "2.0.0", false)]
    public void HostRangeUsesSemVer(string? min, string? max, string host, bool valid)
    {
        void Validate() => PluginCompatibility.Validate(Plugin(min, max), host);
        if (valid) Validate();
        else Assert.Contains("sample", Assert.Throws<InvalidDataException>(Validate).Message);
    }

    [Fact]
    public void IncompatibleManifestFailsBeforeOpeningAssembly()
    {
        using var data = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(
            Plugin(null, AutoOrgServerOptions.ServerVersion), JsonSerializerOptions.Web));
        var error = Assert.Throws<InvalidDataException>(() => PluginPackages.Parse(data, "sample"));
        Assert.Contains(AutoOrgServerOptions.ServerVersion, error.Message);
    }
}
