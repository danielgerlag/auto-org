namespace AutoOrg.Plugin.Sdk;

/// <summary>Implement once for the smallest registrar that can supply all the plugin's exports.</summary>
public interface IPlugin<in TRegistrar> where TRegistrar : IPluginRegistrar
{
    /// <summary>Declare factories only. Defer resource acquisition to the host lifecycle.</summary>
    void Register(TRegistrar registrar);
}

/// <summary>Common host registration surface, independent of runtime and model frameworks.</summary>
public interface IPluginRegistrar
{
    void RegisterLifecycle(IPluginLifecycle lifecycle);
}
