# Azure Storage Queues for AutoOrg

Install `AutoOrg.Messaging.AzureStorage` alongside a compatible AutoOrg.Core.
The package supplies a provider, not a server loader. A .NET host can use
`AutoOrg.Messaging.AzureStorage.AzureStorageFactory` directly or pass its
assembly to `MessagingProviders.Discover`. Call `Create` with a `MessagingConnection`
whose options include `connection_string`. Use `SendAsync(output, message, token)`
for each `MessagingOutput` and `RunAsync(input, admit, token)` for each
`MessagingInput`, setting `queue` in the route options. Return
`AdmissionDisposition.Accept` only after the host has durably admitted the message.

With Azurite running and `requests` already created, send directly:

```csharp
using AutoOrg.Core;
using AutoOrg.Messaging.AzureStorage;

var factory = new AzureStorageFactory();
await using var provider = factory.Create(new MessagingConnection("storage", factory.Provider,
    new Dictionary<string, string> { ["connection_string"] = "UseDevelopmentStorage=true" }));
var output = new MessagingOutput("out", "storage", "Request",
    new Dictionary<string, string> { ["queue"] = "requests" });
var message = new BrokerMessage("request-1", """{"amount":42}"""u8.ToArray(),
    new Dictionary<string, string>(), new Dictionary<string, string>());
await provider.SendAsync(output, message, CancellationToken.None);
```

To build portable plugin files, run
`dotnet publish src/messaging/AutoOrg.Messaging.AzureStorage -c Release -f net10.0 --no-self-contained`.
Publishing does not load the assembly or start consumers.

Pre-create the source, poison and destination queues. Use a private connection
string in production, not a checked-in secret. The illustrative TOML below
requires the [bindings parser and mapper](https://github.com/danielgerlag/auto-org/pull/373)
and a compatible [messaging host](https://github.com/danielgerlag/auto-org/pull/375).
`OrgBindingsLoader.Parse` reads the routes; the server must also load the trusted
plugin and start the consumers. Adapt the message names and target to your org.

```toml
[messaging.storage]
provider = "azure-storage"
connection_string = "UseDevelopmentStorage=true"

[inputs.requests]
connection = "storage"
queue = "requests"
message = "Request"
target = "Worker"
visibility_timeout_seconds = 30
max_dequeue_count = 5
poison_queue = "requests-poison"

[outputs.results]
connection = "storage"
queue = "results"
message = "Result"
envelope = true
key = "envelope.correlation_id"
```

Raw mode (default) sends UTF-8 JSON text without Base64. Azure assigns the
message ID, stable across redelivery, not across repeated sends. Headers and
keys require `envelope = true` on both ends. The envelope is JSON with a JSON
**string** body to preserve the original payload, e.g.
`{"id":"logical","body":"{\"amount\":42}","headers":{"kind":"request"},"key":"group"}`.
The key is data, not a partition or ordering guarantee. Input metadata includes
`queue`, `message_id` (Azure ID) and `dequeue_count`. The encoded message must
fit Azure's 64 KiB limit. Send returns only after Azure supplies a receipt.

One message is fetched at a time. Set visibility (1-604800 seconds, default 30)
longer than admission; there is no lease renewal. Accept deletes using the
current pop receipt. Retry or admission failure leaves the message invisible
until timeout. Reject, malformed JSON and exhausted retries (default 5 attempts)
copy the original text to `<queue>-poison` or `poison_queue` before deletion.
Provision a shorter distinct poison name if necessary (63 characters maximum).
Poison send failures propagate without deletion. Copy and delete are not atomic:
expect duplicates and handle them idempotently. Cancel the run token and await
the loop before disposing; interrupted deliveries can return after timeout.

Run `dotnet test tests/AutoOrg.Messaging.AzureStorage.Tests` from the repository
root. To include local redelivery tests, start
`npx -y -p azurite@3.38.0 azurite-queue --inMemoryPersistence --skipApiVersionCheck`
on the default port (10001), then prefix the test command with `AUTOORG_AZURITE=1`.
