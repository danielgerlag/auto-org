# Azure Storage Queues

`azure-storage` reads and writes Azure Queue Storage messages. The default format is
plain JSON. An optional envelope preserves the publisher's logical ID, headers, and key.

## Prerequisites

- The input, poison, and output queues must already exist. The example uses local
  Azurite. Keep production connection strings outside source control.
- Embedded .NET hosts reference `src/messaging/AutoOrg.Messaging.AzureStorage` and register
  `AzureStorageFactory` from `AutoOrg.Messaging.AzureStorage`. The appliance needs the
  [trusted `azure-storage` plugin](/server#distributing-trusted-messaging-plugins).
- Python hosts discover `azure-storage` through `autoorg.messaging`. From the repository root:

```sh
python -m pip install -e src/python/autoorg-core -e src/python/autoorg-messaging-azure-storage
```

## Bindings

The connection requires `connection_string`. Each route requires `queue`.
This example reads plain JSON and publishes an envelope.

```toml
[messaging.bus]
provider = "azure-storage"
connection_string = "UseDevelopmentStorage=true"

[inputs.orders]
connection = "bus"
queue = "orders"
target = "OrderManager"
sender = "Client"
message = "OrderReceived"
visibility_timeout_seconds = 30
max_dequeue_count = 5
poison_queue = "orders-poison"

[outputs.confirmed]
connection = "bus"
queue = "confirmed"
message = "OrderConfirmed"
envelope = true
key = "envelope.correlation_id"
```

| Optional setting | Route | Default | Allowed values |
| --- | --- | --- | --- |
| `envelope` | Input or output | `false` | `true` or `false` |
| `visibility_timeout_seconds` | Input | `30` | 1 to 604800 |
| `max_dequeue_count` | Input | `5` | 1 to 2147483647 |
| `poison_queue` | Input | `<queue>-poison` | A distinct queue name of at most 63 characters |

## Wire format and delivery

Plain messages carry UTF-8 JSON text without Base64. Azure assigns the ID, which stays
the same across redeliveries but changes on a new send. Plain outputs reject headers and keys.

With `envelope = true` on the producer and consumer of the same queue, `body` is a JSON
string containing the original JSON text. The entire encoded message must fit in 64 KiB.

```json
{"id":"confirmation-42","body":"{\"order_id\":\"ord-1\",\"trace\":\"trace-1\"}","headers":{},"key":"batch-7"}
```

The envelope's `id` sets `metadata.id`. The key carries data, not an ordering guarantee.
Both formats expose `metadata.queue`, `metadata.message_id` for the Azure ID, and
`metadata.dequeue_count`. The count changes on redelivery.

The provider receives one message at a time and does not renew visibility. `Accept`
deletes the message. `Retry` or an admission exception leaves it invisible until timeout
unless the dequeue limit has been reached.

`Reject`, invalid JSON, invalid envelopes, and exhausted retries send the original text
to the poison queue. Sends require an Azure message ID. A failed poison send leaves the
original intact. Copy and delete are separate operations, so duplicate copies are possible.

[Mapping reference](/messaging) · [Local example](/messaging/getting-started) · [Scaling and reliability](/messaging/scaling)
