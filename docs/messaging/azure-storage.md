# Azure Storage Queues

Use plain JSON if you only need the body. If you need headers, a key, or
the producer's message ID, set `envelope = true` on **both ends of that queue**.
Plain outputs reject headers and keys.

## Prerequisites

[Install `azure-storage`](/messaging/overview#install-the-provider) and create
the input, output, and poison queues. The poison queue holds messages the
consumer can't process. For an input named `orders`, the default queue is
`orders-poison`.

## Bindings

This example reads plain JSON from `orders` and sends an envelope to
`confirmed`. It uses Azurite. For a storage account, supply the connection
string outside source control.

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

[outputs.confirmed]
connection = "bus"
queue = "confirmed"
message = "OrderConfirmed"
envelope = true
key = "payload.order_id"
```

The [orders walkthrough](https://github.com/danielgerlag/auto-org/blob/main/examples/EventDrivenOrders/bindings/azure-storage.toml)
also enables envelopes on input because it reads `trace-id` from a header.

| Setting | Where | Default | Allowed values |
| --- | --- | --- | --- |
| `envelope` | Input or output | `false` | `true` or `false` |
| `visibility_timeout_seconds` | Input | `30` | 1 to 604800 |
| `max_dequeue_count` | Input | `5` | 1 to 2147483647 |
| `poison_queue` | Input | `<queue>-poison` | A different queue name, up to 63 characters |

Queue names must be 3 to 63 characters long. Use lowercase ASCII letters and
digits, with single hyphens between groups. If the default poison queue name
would exceed 63 characters, set a shorter `poison_queue`.

The .NET server validates these options at startup. Unknown options produce
an error naming the binding and option. After Azure confirms a poison copy,
the server logs the message ID, both queues, and the reason for the move.

## Wire format and delivery

Send UTF-8 JSON text without Base64. In an envelope, `body` is a **string**
containing JSON, not a nested object. The whole message must fit in 64 KiB.

```json
{
  "id": "confirmation-42",
  "body": "{\"order_id\":\"ord-1\",\"trace\":\"trace-1\"}",
  "headers": {},
  "key": "ord-1"
}
```

`metadata.id` is the envelope ID if enabled, otherwise the Azure message ID.
Azure keeps its ID across redeliveries but assigns a new one on each send.
Both formats expose `metadata.message_id`, `metadata.queue`, and
`metadata.dequeue_count`. The key doesn't control delivery order.

The consumer receives one message at a time and doesn't renew visibility.
It deletes an accepted message. A temporary failure makes the message
eligible for another attempt after the timeout. With the default limit,
a fifth failed attempt sends the original text to `orders-poison`.

Invalid JSON, malformed envelopes, and permanent rejections go straight to
the poison queue. The provider waits for Azure to return a message ID before
deleting the original. A crash between those operations can leave two copies.
