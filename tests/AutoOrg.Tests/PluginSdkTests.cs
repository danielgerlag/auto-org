using AutoOrg.Core;
using AutoOrg.Plugin.Abstractions;
using AutoOrg.Plugin.Sdk;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Server;
using Xunit;

namespace AutoOrg.Tests;

public sealed class PluginSdkTests
{
    [Fact]
    public void SdkV1RemainsIndependentAndContravariant()
    {
        var sdk = typeof(IPlugin<>).Assembly;
        Assert.Equal(new Version(1, 0, 0, 0), sdk.GetName().Version);
        Assert.DoesNotContain(sdk.GetReferencedAssemblies(), a => a.Name!.StartsWith("AutoOrg.", StringComparison.Ordinal));
        Assert.True(typeof(IPlugin<IServerRegistrar>).IsAssignableFrom(typeof(IPlugin<IRuntimeRegistrar>)));
        Assert.True(typeof(IServerRegistrar).IsAssignableFrom(typeof(ServerProviders)));
        Assert.True(typeof(IRuntimeRegistrar).IsAssignableFrom(typeof(RuntimeProviders)));
    }

    // Lock the binary signatures used by compiled plugins, including the return types and
    // parameter order. A new mandatory interface member would break existing implementations.
    [Fact]
    public void V1RegistrationSignaturesRemainCompatible()
    {
        static void Check<T>(params (string Name, Type Result, Type[] Args)[] expected)
        {
            var contract = typeof(T);
            Assert.True(contract.IsInterface);
            Assert.Equal(expected.Length, contract.GetMethods().Count(method => method.IsAbstract));
            foreach (var (name, result, args) in expected)
                Assert.Equal(result, contract.GetMethod(name, args)?.ReturnType);
        }

        Check<IPlugin<IRuntimeRegistrar>>(("Register", typeof(void), [typeof(IRuntimeRegistrar)]));
        Check<IPluginLifecycle>(
            ("StartAsync", typeof(ValueTask), [typeof(CancellationToken)]),
            ("StopAsync", typeof(ValueTask), [typeof(CancellationToken)]));
        Check<IPluginRegistrar>(("RegisterLifecycle", typeof(void), [typeof(IPluginLifecycle)]));
        Check<IRuntimeRegistrar>(
            ("RegisterMemory", typeof(void), [typeof(string), typeof(Func<string, MemoryKind, MemoryBindingEntry, string, Func<string, string, float[]>, IMemoryStoreBackend>)]),
            ("RegisterActor", typeof(void), [typeof(string), typeof(Func<ActorStoreBindingEntry, string, IActorStateStore>)]),
            ("RegisterReminder", typeof(void), [typeof(string), typeof(Func<ActorStoreBindingEntry, string, TimeProvider, IReminderStore>)]),
            ("RegisterInbox", typeof(void), [typeof(string), typeof(Func<ActorStoreBindingEntry, string, TimeProvider, IInboxStore>)]),
            ("RegisterThread", typeof(void), [typeof(string), typeof(Func<ThreadStoreBindingEntry, string, IAgentThreadStore>)]),
            ("RegisterFile", typeof(void), [typeof(string), typeof(FileStoreFactory.FactoryFunc)]),
            ("RegisterSandbox", typeof(void), [typeof(string), typeof(Func<SandboxProviderContext, IAgentSandboxProvider>)]));
        Check<IServerRegistrar>(
            ("RegisterStorage", typeof(void), [typeof(IControlPlaneStorage)]),
            ("RegisterModel", typeof(void), [typeof(IOrgModelDriverFactory)]),
            ("RegisterMessaging", typeof(void), [typeof(IMessagingProviderFactory)]));
    }
}
