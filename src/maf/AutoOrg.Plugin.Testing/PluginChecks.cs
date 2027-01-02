using AutoOrg.Core;
using AutoOrg.Plugin.Abstractions;
using AutoOrg.Plugin.Sdk;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Server;

namespace AutoOrg.Plugin.Testing;

/// <summary>Run tests against two independent registrations. Compatible with any test framework.</summary>
public static class PluginChecks
{
    public static async Task HostsAsync(Func<IPlugin<IServerRegistrar>> factory, IEnumerable<string> exports,
        Func<ServerProviders, ServerProviders, Task> exercise, CancellationToken ct = default)
    {
        var expected = exports.Order(StringComparer.Ordinal).ToArray();
        var hosts = new Registrar[] { new(), new() };
        foreach (var host in hosts)
        {
            factory().Register(host);
            if (expected.Length == 0 || !host.Providers.Exports.SequenceEqual(expected))
                throw new InvalidOperationException($"Expected [{string.Join(", ", expected)}], got [{string.Join(", ", host.Providers.Exports)}].");
        }
        var resources = hosts.SelectMany(host => host.Resources).ToArray();
        if (resources.Distinct(ReferenceEqualityComparer.Instance).Count() != resources.Length)
            throw new InvalidOperationException("Lifecycle instance shared across registrations.");
        var started = new Stack<IPluginLifecycle>();
        List<Exception> failures = [];
        try
        {
            foreach (var resource in resources)
            {
                ct.ThrowIfCancellationRequested();
                started.Push(resource);
                await resource.StartAsync(ct);
            }
            ct.ThrowIfCancellationRequested();
            await exercise(hosts[0].Providers, hosts[1].Providers);
        }
        catch (Exception error) { failures.Add(error); }
        finally
        {
            while (started.TryPop(out var resource))
            {
                try { await resource.StopAsync(CancellationToken.None); }
                catch (Exception error) { failures.Add(error); }
            }
        }
        if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failures[0]);
        if (failures.Count > 1) throw new AggregateException(failures);
    }

    /// <summary>Pass an action that attempts to open a provider with an invalid binding.</summary>
    public static void Rejects<TException>(Action open) where TException : Exception
    {
        try { open(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected rejection with {typeof(TException).Name}.");
    }

    private sealed class Registrar : IServerRegistrar
    {
        internal ServerProviders Providers { get; } = new();
        internal List<IPluginLifecycle> Resources { get; } = [];
        public void RegisterLifecycle(IPluginLifecycle lifecycle)
        {
            Providers.RegisterLifecycle(lifecycle);
            Resources.Add(lifecycle);
        }
        public void RegisterStorage(IControlPlaneStorage provider) => Providers.RegisterStorage(provider);
        public void RegisterMessaging(IMessagingProviderFactory factory) => Providers.RegisterMessaging(factory);
        public void RegisterModel(IOrgModelDriverFactory factory) => Providers.RegisterModel(factory);
        public void RegisterMemory(string name, Func<string, MemoryKind, MemoryBindingEntry, string, Func<string, string, float[]?>?, IMemoryStoreBackend> factory) => Providers.RegisterMemory(name, factory);
        public void RegisterActor(string name, Func<ActorStoreBindingEntry, string?, IActorStateStore> factory) => Providers.RegisterActor(name, factory);
        public void RegisterReminder(string name, Func<ActorStoreBindingEntry, string?, TimeProvider?, IReminderStore> factory) => Providers.RegisterReminder(name, factory);
        public void RegisterInbox(string name, Func<ActorStoreBindingEntry, string?, TimeProvider?, IInboxStore> factory) => Providers.RegisterInbox(name, factory);
        public void RegisterThread(string name, Func<ThreadStoreBindingEntry, string?, IAgentThreadStore> factory) => Providers.RegisterThread(name, factory);
        public void RegisterFile(string name, FileStoreFactory.FactoryFunc factory) => Providers.RegisterFile(name, factory);
        public void RegisterSandbox(string name, Func<SandboxProviderContext, IAgentSandboxProvider> factory) => Providers.RegisterSandbox(name, factory);
    }
}
