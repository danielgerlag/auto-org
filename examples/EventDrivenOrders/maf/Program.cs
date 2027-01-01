using System.Runtime.InteropServices;
using AutoOrg.Core;
using AutoOrg.Messaging.Amqp;
using AutoOrg.Messaging.Aws;
using AutoOrg.Messaging.AzureStorage;
using AutoOrg.Messaging.Kafka;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

if (args.Length != 2 || !args.All(Path.IsPathFullyQualified))
{
    Console.Error.WriteLine("Usage: EventDrivenOrders /path/orders.orgir.json /path/bindings.toml");
    return 2;
}

using var stop = new CancellationTokenSource();
void Shutdown(PosixSignalContext signal)
{
    signal.Cancel = true;
    stop.Cancel();
}
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Shutdown);
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Shutdown);

var bundle = OrgBundle.FromManifestJson(await File.ReadAllTextAsync(args[0]), ProofPolicy.DevBfs);
var config = OrgRuntimeConfig.FromBindingsFile(args[1], bundle.Spec);
if (config.Messaging is not { Inputs.Count: > 0 } bindings ||
    !InboxStoreFactory.IsEnabled(config.IngressBinding ?? IngressBindingEntry.Default, config.ActorBinding))
    throw new InvalidDataException("Orders require a messaging input and a durable ingress inbox.");

var factories = MessagingProviders.Discover([
    typeof(AmqpProviderFactory).Assembly, typeof(AwsMessagingProviderFactory).Assembly,
    typeof(AzureStorageFactory).Assembly, typeof(KafkaProviderFactory).Assembly
]);
await using var host = await MessagingHost.OpenAsync(bundle.Spec, bindings, factories);
await using var engine = new OrgFabricEngine(host, bundle, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler());
var store = InboxStoreFactory.Create(config.ActorBinding, config.BaseDirectory);
await using var inbox = new IngressInbox(engine, store, config.IngressBinding, ownsStore: true, recoverOutboxes: true);
inbox.Start();
Console.WriteLine($"Starting {bundle.Spec.Name} consumers");
await host.RunAsync(inbox, stop.Token);
return 0;
