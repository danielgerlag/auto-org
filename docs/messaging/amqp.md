# AMQP 1.0

## Prerequisites

Use an AMQP 1.0 endpoint, not AMQP 0-9-1. The broker must let the
receiver acknowledge each message after the inbox write. If the broker
marks messages as settled before sending them, AutoOrg refuses the link.

[Install `amqp`](/messaging/overview#install-the-provider) and create the
queues. The [local Artemis example](https://github.com/danielgerlag/auto-org/blob/main/examples/EventDrivenOrders/bindings/amqp.toml)
uses port 15672. Building Python's Qpid Proton client from source may
require a C compiler and OpenSSL development headers.

## Bindings

`url` selects the broker. Each `address` selects where to receive or send.
This example uses the standard local port. For production, use `amqps://`
and keep credentials out of source control.

```toml
[messaging.bus]
provider = "amqp"
url = "amqp://localhost:5672"

[inputs.orders]
connection = "bus"
address = "orders"
target = "OrderManager"
sender = "Client"
message = "OrderReceived"

[outputs.confirmed]
connection = "bus"
address = "confirmed"
message = "OrderConfirmed"
key = "payload.order_id"

[outputs.confirmed.headers]
source = "envelope.sender"
```

Here the receiver expects the `OrderReceived` fields in the JSON body.
On the way out, the order ID becomes `group-id` and `source` becomes an
application property.

## Message properties and delivery

| AMQP input | Mapping path |
| --- | --- |
| `message-id` | `metadata.id` |
| Text or binary JSON, including consecutive Data sections | `body` |
| Application property | `headers.<name>` |
| `group-id` | `metadata.key` |
| `subject`, `correlation-id` | `metadata.subject`, `metadata.correlation_id` |
| Source address | `metadata.address` |

Give each message a stable, nonblank `message-id`. Binary IDs become Base64
strings, so IDs must remain unique after conversion. To carry the producer's
correlation ID into AutoOrg, add `correlation_id = "metadata.correlation_id"`
to the input. Every matching message must then supply that property.

The receiver handles one delivery at a time. It accepts the delivery after
admission and releases it for retry on a temporary failure. A missing ID or
unsupported body causes rejection. The broker's policy determines whether
rejected messages go to a dead-letter queue.

On .NET, set `credit = 16` under an input to prefetch up to 16 deliveries.
The default is 1. Admission remains sequential. The consumer logs transient
disconnects and reconnects with exponential backoff from 1 to 30 seconds.
Connection setup times out after 30 seconds. The client requests AMQP
heartbeats and uses a 60-second idle timeout to detect silent peers.
TLS authentication failures, authorization failures and incompatible
settlement modes stop the consumer. Before the first successful connection,
three unexplained handshake cancellations stop the consumer. Check that the
broker port and URL scheme match the broker's TLS settings. After connecting
successfully, the consumer keeps retrying unexplained handshake cancellations
with backoff so it can recover from a broker restart.

The .NET provider reuses a connection, session and sender link per output
address. Each send sets `message-id` to the AutoOrg output ID,
and waits for the broker to accept the durable message. If the connection
drops before confirmation, [a retry can produce a duplicate](/messaging/scaling#understand-redelivery).
