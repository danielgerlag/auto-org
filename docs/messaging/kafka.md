# Apache Kafka

## Prerequisites

The [Kafka provider](/messaging/overview#install-the-provider) supports
plaintext connections only. Neither SDK exposes TLS or SASL settings.
Create the topics and make sure the host can reach the addresses Kafka
advertises. For a local broker, [run the orders example](/messaging/getting-started).

## Bindings

This input reads `orders` as part of the `order-managers` group. The output
uses the order ID as the Kafka key so confirmations for one order go to
the same partition.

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
key = "payload.order_id"
```

Separate multiple bootstrap addresses with commas. This snippet expects a
body that already matches `OrderReceived`. The [full bindings](https://github.com/danielgerlag/auto-org/blob/main/examples/EventDrivenOrders/bindings/kafka.toml)
also map nested JSON and headers.

Use the **same `group_id`** for replicas that share work. A new group starts
at the earliest retained record, as does a partition without a valid committed
offset. Changing the group alone doesn't clear the [AutoOrg inbox](/messaging/scaling).

## Records and delivery

The value is UTF-8 JSON. Keys and headers are UTF-8 strings. For repeated
header names, the last value wins. A null header value becomes an empty string.

| Mapping path | Kafka value |
| --- | --- |
| `metadata.id` | `kafka:<topic>:<partition>:<offset>` |
| `metadata.topic`, `metadata.partition`, `metadata.offset` | The individual parts of that ID |
| `metadata.key` | Record key, if present |
| `headers.autoorg-id` | The producer's output ID, if present. It never overrides `metadata.id`. |

The producer sets `autoorg-id` and waits for all in-sync replicas. Even with
Kafka producer idempotence, an outbox retry can write a second record at a
new offset. Use `autoorg-id` to recognize repeats of the same AutoOrg output.

### Replacing a topic

A replacement topic can reuse offsets from the original. For a literal topic,
the .NET consumer checks its Kafka topic ID before admitting the first record
after assignment or a reported topic loss, and during idle probes. It stops
on a changed ID. To keep
the check across restarts, set `topic_id` in the input binding to the 22-character
`TopicId` from `kafka-topics.sh --describe` for the original topic. Existing
records keep the same inbox IDs. Without a pin, each process learns the ID
on first use. A pin adds a metadata request before each admission so the
consumer can detect replacements even without a rebalance. Regex subscriptions
cannot pin an individual topic.

For a deliberate replacement, stop the old consumers and give the replacement
a **new input binding name and group ID**. Set the new topic ID before starting
the consumers. The input name gives the new records a separate inbox namespace.

### When a partition stops advancing

The consumer commits after the inbox accepts the record or the filter skips
it. On a temporary failure it seeks back to the same offset and waits 250 ms.
If the broker or group coordinator becomes unavailable during a commit,
the consumer rejoins the group at the last committed offset. The durable
inbox deduplicates replayed records. Keep inbox writes within Kafka's poll interval.

A permanent rejection, tombstone, or invalid UTF-8 key or header stops the
input **without committing**. Restarting reads the same record again. Fix
the mapping if you can. If you must skip the record, stop the group and
archive it before moving that partition's offset past it.

### Diagnosing an idle input in aorg-server

At startup the server checks for `bootstrap_servers` on the connection,
`topic` on every input and output, and `group_id` on every input.

If the broker becomes unreachable or a subscribed topic disappears, the
consumer logs a warning with the topic and Kafka error. It keeps polling
and checks the topic metadata after 15 seconds without a record. Regex
subscriptions beginning with `^` rely on Kafka's own error reports. Repeated
warnings are limited to one per input every 10 seconds. Check the broker's
advertised addresses and confirm the topic exists.

Concurrent sends share a producer and can await confirmation in parallel.
During shutdown the server cancels pending sends. The provider allows
one second to flush queued records, then warns if any remain unconfirmed.
A cancelled send may still have reached Kafka. Use `autoorg-id` to recognize
duplicates when the outbox retries.
