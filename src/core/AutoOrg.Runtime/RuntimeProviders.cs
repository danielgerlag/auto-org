using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>Registration entry point for framework-independent provider packages.</summary>
public interface IRuntimePlugin
{
    void Register(RuntimeProviders providers);
}

/// <summary>Per-host providers. Populate before constructing the engine.</summary>
public class RuntimeProviders
{
    /// <summary>Compatibility adapter for embedded hosts using static factories.</summary>
    public static RuntimeProviders Global { get; } = new();

    // Local factories delegate to the runtime's standalone implementations, which are
    // already available in control-plane mode. Don't register them recursively.
    internal void RegisterGlobalBackends()
    {
        foreach (var (name, factory) in Actor.Where(p => p.Key != "json_dir")) Global.RegisterActor(name, factory);
        foreach (var (name, factory) in Thread.Where(p => p.Key != "json_dir")) Global.RegisterThread(name, factory);
        foreach (var (name, factory) in Inbox.Where(p => p.Key != "json_dir")) Global.RegisterInbox(name, (binding, root) => factory(binding, root, null));
        foreach (var (name, factory) in Reminder.Where(p => p.Key != "json_dir")) Global.RegisterReminder(name, (binding, root) => factory(binding, root, null));
        foreach (var (name, factory) in File.Where(p => p.Key is not ("local" or "file" or "filesystem")))
            Global.RegisterFile(name, factory);
        foreach (var (name, factory) in Memory) Global.RegisterMemory(name, factory);
        foreach (var (name, factory) in Sandbox) Global.RegisterSandbox(name, factory);
    }

    private readonly HashSet<string> _exports = new(StringComparer.Ordinal);
    public IEnumerable<string> Exports => _exports.Order(StringComparer.Ordinal);

    protected void Add<T>(Dictionary<string, T> target, string kind, string name, T factory) where T : class
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!target.TryAdd(name, factory))
            throw new InvalidOperationException($"Duplicate {kind} provider '{name}'.");
        _exports.Add($"{kind}:{name}");
    }

    internal Dictionary<string, Func<string, MemoryKind, MemoryBindingEntry, string, Func<string, string, float[]?>?, IMemoryStoreBackend>> Memory { get; } = new(StringComparer.OrdinalIgnoreCase);
    public void RegisterMemory(string name, Func<string, MemoryKind, MemoryBindingEntry, string, Func<string, string, float[]?>?, IMemoryStoreBackend> factory)
    {
        if (this == Global) MemoryBackendFactory.Register(name, factory);
        else Add(Memory, "memory", name, factory);
    }

    internal Dictionary<string, Func<ActorStoreBindingEntry, string?, IActorStateStore>> Actor { get; } = new(StringComparer.OrdinalIgnoreCase);
    public void RegisterActor(string name, Func<ActorStoreBindingEntry, string?, IActorStateStore> factory)
    {
        if (this == Global) ActorStateStoreFactory.Register(name, factory);
        else Add(Actor, "actor", name, factory);
    }

    internal Dictionary<string, Func<ActorStoreBindingEntry, string?, TimeProvider?, IReminderStore>> Reminder { get; } = new(StringComparer.OrdinalIgnoreCase);
    public void RegisterReminder(string name, Func<ActorStoreBindingEntry, string?, IReminderStore> factory)
    {
        if (this == Global) ReminderStoreFactory.Register(name, factory);
        else RegisterReminder(name, (binding, root, _) => factory(binding, root));
    }

    public void RegisterReminder(string name, Func<ActorStoreBindingEntry, string?, TimeProvider?, IReminderStore> factory)
    {
        if (this == Global) throw new InvalidOperationException("Clock-aware stores require a scoped registry.");
        Add(Reminder, "reminder", name, factory);
    }

    internal Dictionary<string, Func<ActorStoreBindingEntry, string?, TimeProvider?, IInboxStore>> Inbox { get; } = new(StringComparer.OrdinalIgnoreCase);
    public void RegisterInbox(string name, Func<ActorStoreBindingEntry, string?, IInboxStore> factory)
    {
        if (this == Global) InboxStoreFactory.Register(name, factory);
        else RegisterInbox(name, (binding, root, _) => factory(binding, root));
    }

    public void RegisterInbox(string name, Func<ActorStoreBindingEntry, string?, TimeProvider?, IInboxStore> factory)
    {
        if (this == Global) throw new InvalidOperationException("Clock-aware stores require a scoped registry.");
        Add(Inbox, "inbox", name, factory);
    }

    internal Dictionary<string, Func<ThreadStoreBindingEntry, string?, IAgentThreadStore>> Thread { get; } = new(StringComparer.OrdinalIgnoreCase);
    public void RegisterThread(string name, Func<ThreadStoreBindingEntry, string?, IAgentThreadStore> factory)
    {
        if (this == Global) AgentThreadStoreFactory.Register(name, factory);
        else Add(Thread, "thread", name, factory);
    }

    internal Dictionary<string, FileStoreFactory.FactoryFunc> File { get; } = new(StringComparer.OrdinalIgnoreCase);
    public void RegisterFile(string name, FileStoreFactory.FactoryFunc factory)
    {
        if (this == Global) FileStoreFactory.Register(name, factory);
        else Add(File, "file", name, factory);
    }

    internal Dictionary<string, Func<SandboxProviderContext, IAgentSandboxProvider>> Sandbox { get; } = new(StringComparer.OrdinalIgnoreCase);
    public void RegisterSandbox(string name, Func<SandboxProviderContext, IAgentSandboxProvider> factory)
    {
        if (this == Global) AgentSandboxFactory.Register(name, factory);
        else Add(Sandbox, "sandbox", name, factory);
    }
}
