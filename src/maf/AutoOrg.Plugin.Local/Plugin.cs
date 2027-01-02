using AutoOrg.Runtime;

namespace AutoOrg.Plugin.Local;

public sealed class Plugin : IRuntimePlugin
{
    public void Register(RuntimeProviders providers)
    {
        MemoryBackendFactory.RegisterDefaults(providers);
        providers.RegisterSandbox("local_dir", context => new LocalDirSandboxProvider(context));
        providers.RegisterActor("json_dir", ActorStateStoreFactory.Create);
        providers.RegisterThread("json_dir", AgentThreadStoreFactory.Create);
        providers.RegisterReminder("json_dir", (binding, directory, clock) => ReminderStoreFactory.Create(binding, directory, clock));
        providers.RegisterInbox("json_dir", (binding, directory, clock) => InboxStoreFactory.Create(binding, directory, clock));
        foreach (var backend in new[] { "local", "file", "filesystem" })
            providers.RegisterFile(backend, FileStoreFactory.Create);
    }
}
