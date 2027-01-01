# Apache Kafka

`kafka` consumes and publishes records on Kafka topics. Both SDKs expose a plaintext
bootstrap list, not arbitrary Kafka client settings. There are no TLS or SASL bindings.

## Prerequisites

- The broker must expose reachable listeners and the input and output topics.
- Embedded .NET hosts reference `src/messaging/AutoOrg.Messaging.Kafka` and register
  `KafkaProviderFactory` from `AutoOrg.Messaging.Kafka`. The appliance needs the
  [trusted `kafka` plugin](/server#distributing-trusted-messaging-plugins), including native `runtimes/` assets.
- Python hosts discover `kafka` through `autoorg.messaging`. From the repository root:

```sh
python -m pip install -e src/python/autoorg-core -e src/python/autoorg-messaging-kafka
```

## Bindings

`bootstrap_servers` is a required comma-separated list of broker addresses.
Each route requires a `topic`. Each input also requires a consumer `group_id`.

```toml
[messaging.bus]
provider = "kafka"
bootstrap_servers = "localhost:9092"

[inputs.orders]
connection = "bus"
topic = "orders"
group_id = "order-managers"
target = "OrderManager"
sender = "Client"
message = "OrderReceived"

[outputs.confirmed]
connection = "bus"
topic = "confirmed"
message = "OrderConfirmed"
key = "envelope.correlation_id"
```

Replicas in the same group share partitions. Independent subscriptions to the same topic
need different groups. Without a valid committed offset, consumption starts at the earliest retained record.

## Records and delivery

The value carries UTF-8 JSON. `metadata.id` is `kafka:topic:partition:offset`.
The mapper also exposes `metadata.topic`, `metadata.partition`, `metadata.offset`, and
the optional `metadata.key`. Keys and header values use UTF-8. The last duplicate header
wins, and null header values become empty strings.

Only `Accept` commits the offset. `Retry` or an admission exception rewinds to the record
and waits 250 ms. Admission must finish within Kafka's poll interval.

`Reject`, a tombstone, or invalid UTF-8 in a key or header stops the input without committing.
Restarting replays the record. For an irreparable record, stop the group and archive the record
before explicitly resetting that partition to the next offset.

The idempotent producer waits for all in-sync replicas and replaces `autoorg-id` with the
outbound ID. This header never sets the Kafka input ID. Retrying an uncertain send can
produce another offset.

[Mapping reference](/messaging) · [Local example](/messaging/getting-started) · [Scaling and reliability](/messaging/scaling)
