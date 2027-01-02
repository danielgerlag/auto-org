using AutoOrg.Core;
using AutoOrg.Plugin.Sdk;

namespace AutoOrg.Runtime;

/// <summary>Framework-independent registration operations. Registries and lookups remain host-owned.</summary>
public interface IRuntimeRegistrar : IPluginRegistrar
{
    void RegisterMemory(string name, Func<string, MemoryKind, MemoryBindingEntry, string, Func<string, string, float[]?>?, IMemoryStoreBackend> factory);
    void RegisterActor(string name, Func<ActorStoreBindingEntry, string?, IActorStateStore> factory);
    void RegisterReminder(string name, Func<ActorStoreBindingEntry, string?, TimeProvider?, IReminderStore> factory);
    void RegisterInbox(string name, Func<ActorStoreBindingEntry, string?, TimeProvider?, IInboxStore> factory);
    void RegisterThread(string name, Func<ThreadStoreBindingEntry, string?, IAgentThreadStore> factory);
    void RegisterFile(string name, FileStoreFactory.FactoryFunc factory);
    void RegisterSandbox(string name, Func<SandboxProviderContext, IAgentSandboxProvider> factory);
}
