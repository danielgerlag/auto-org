namespace AutoOrg.Plugin.Sdk;

/// <summary>Optional on a registered lifecycle resource. Return a cached status without network calls or blocking.</summary>
public interface IPluginHealth
{
    PluginHealth Health { get; }
}

public enum PluginHealth { Unknown, Healthy, Degraded, Unhealthy }
