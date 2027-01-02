namespace AutoOrg.Plugin.Sdk;

/// <summary>Optional shared resources for one server host. Register during plugin registration.</summary>
public interface IPluginLifecycle
{
    /// <summary>Acquire host resources. Registration and metadata validation must work without them.</summary>
    ValueTask StartAsync(CancellationToken cancellationToken);

    /// <summary>Release resources, including those acquired by a partially completed StartAsync.</summary>
    ValueTask StopAsync(CancellationToken cancellationToken);
}
