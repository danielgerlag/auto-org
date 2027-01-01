# AMQP 1.0

`amqp` uses AMQP 1.0, not AMQP 0-9-1. The broker must support unsettled deliveries
so the consumer can acknowledge a message after admission.

## Prerequisites

- The source and destination queues must already exist. The broker's dead-letter policy
  determines what happens to rejected messages.
- Embedded .NET hosts reference `src/messaging/AutoOrg.Messaging.Amqp` and register
  `AmqpProviderFactory` from `AutoOrg.Messaging.Amqp`. The appliance needs the
  [trusted `amqp` plugin](/server#distributing-trusted-messaging-plugins) with AMQPNetLite.
- Python hosts discover `amqp` through `autoorg.messaging`. Building Qpid Proton from
  source may require a C compiler and OpenSSL development headers. From the repository root:

```sh
python -m pip install -e src/python/autoorg-core -e src/python/autoorg-messaging-amqp
```

## Bindings

The connection requires a broker `url` with an `amqp://` or `amqps://` scheme.
The loopback example uses plaintext. For production, use a trusted `amqps://` endpoint
and keep credentials outside source control. Each route requires a link `address`.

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
key = "envelope.correlation_id"

[outputs.confirmed.headers]
source = "envelope.sender"
```

## Message properties and delivery

| AMQP input | Mapping source |
| --- | --- |
| Stable, nonblank `message-id` | `metadata.id` as text, Base64 for binary IDs |
| Text or binary JSON body | `body`, with consecutive Data sections joined |
| Application properties | `headers.<name>` as strings |
| `group-id` | `metadata.key` |
| `subject`, `correlation-id` | `metadata.subject`, `metadata.correlation_id` |
| Source address | `metadata.address` |

IDs must remain unique after conversion to text. Missing or blank IDs and unsupported
body types cause rejection. To use the broker correlation ID instead of the message ID,
set `correlation_id = "metadata.correlation_id"` on inputs where that property is present.

Each input admits one delivery at a time. `Accept` acknowledges it, `Retry` or an
admission exception releases it, and `Reject` rejects it.

Each send opens a separate connection and waits for acceptance of a durable message.
The outbound ID becomes `message-id`, the optional key becomes `group-id`, and mapped
headers become application properties. A timeout or disconnect can leave delivery uncertain.

[Mapping reference](/messaging) · [Local example](/messaging/getting-started) · [Scaling and reliability](/messaging/scaling)
