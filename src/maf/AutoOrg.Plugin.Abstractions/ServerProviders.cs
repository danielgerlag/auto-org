using AutoOrg.Core;
using AutoOrg.Server;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Plugin.Abstractions;

public interface IAutoOrgPlugin
{
    void Register(ServerProviders providers);
}

public sealed class ServerProviders : RuntimeProviders, IModelProviderSource
{
    private readonly Dictionary<string, IControlPlaneStorage> _storage = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, IControlPlaneStorage> Storage => _storage;
    public void RegisterStorage(IControlPlaneStorage provider) => Add(_storage, "storage", provider.Name, provider);

    private readonly Dictionary<string, IOrgModelDriverFactory> _models = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IMessagingProviderFactory> _messaging = new(StringComparer.Ordinal);

    public IEnumerable<IOrgModelDriverFactory> Models => _models.Values;
    public IReadOnlyDictionary<string, IMessagingProviderFactory> Messaging => _messaging;

    public void RegisterModel(IOrgModelDriverFactory factory) => Add(_models, "model", factory.Name, factory);
    public void RegisterMessaging(IMessagingProviderFactory factory) => Add(_messaging, "messaging", factory.Provider, factory);
}
