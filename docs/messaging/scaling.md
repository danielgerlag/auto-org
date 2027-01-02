# Scaling and reliability

Every replica can receive messages. The broker decides which replica gets a
record. The shared inbox decides which replica can process the next message
for an actor key. They don't have to be the same replica.

## Configure replicas

Run the same bundle, bindings, and plugins on each replica. Use a shared
[inbox and actor store](/persistence) that supports multiple writers, such
as PostgreSQL. A separate `json_dir` on each machine gives each replica a
different history of what it has processed.

| Broker | To divide work across replicas |
| --- | --- |
| Kafka | Use the same `group_id`. Four partitions give at most four consumers work at once. |
| AMQP 1.0 | Have consumers compete for messages on the same queue. |
| AWS SNS and SQS | Subscribe one queue to the topic. All replicas read that queue. One subscription per replica would send each a copy. |
| Azure Storage Queues | Read from the same queue. Set the visibility timeout long enough for the inbox write. |

### Which order counts?

For a stateful actor, the inbox dispatches messages for the same key in the
order it accepted them. If two consumers receive updates for order `ord-1`
at once, the second update can reach the inbox first.

When source order matters, use the actor key as the Kafka partition key and
finish each admission before moving to the next record. Standard SQS and
Azure Storage Queues don't guarantee source order. Different actor keys can
run in parallel.

For .NET broker outputs, a stateful actor's external emits are sent in commit
order per actor key, even when ingress releases the lane at handoff. The next
output waits for the prior output's broker confirmation; retries retain the
same output ID. A dead external output holds later outputs for that key until
it is requeued or explicitly released. Outputs of other actors or keys, and
other batches without external emits, can still proceed. This is not a global order
across keys or destinations.

## Understand redelivery

| When the replica stops | What happens next |
| --- | --- |
| Before the inbox write | The broker can deliver the record again. |
| After the write but before acknowledgment | The inbox recognizes the duplicate while it retains the entry. |
| After acknowledgment but before processing | Another dispatcher can claim the work once any existing lease expires. |
| After publishing but before recording confirmation | The outbox can publish the same result again. |

**Inputs.** The inbox identifies a delivery by organization, connection name,
input name, and broker message ID. Keep those names stable. If the same ID
arrives with a different mapped payload or correlation ID, the inbox rejects
it as a conflict. Don't map a changing delivery counter into either one.
Set `dedup_retention_hours` to cover the period you expect to replay.

**Outputs.** If confirmation is lost, the server [retries the send](/persistence#failed-deliveries)
with the same ID. The default retry window is 23 hours. A long outage or
manual requeue can cause a later send. Keep a record of processed output IDs
for as long as a repeat could affect your application. The broker's own
deduplication window may be shorter.

Drain pending sends before changing routes. A retry uses the current bindings.
If two destinations match and only one confirms, that destination can get
the message again.

## Run the recovery exercise

Use the [Kafka walkthrough](/messaging/getting-started) environment. Free
ports 9092, 15432, and 18101 through 18104. From the repository root, run:

```sh
python examples/EventDrivenOrders/run.py kafka scale
```

The script starts three servers with a shared PostgreSQL database. Once all
three have Kafka partitions, it kills one and sends 30 orders. Kafka can
take a moment to reassign the missing consumer's partitions.

After the two survivors return all 30 results, the script stops them. It
starts a new consumer group to read the same offsets from the beginning,
without changing the input name or database. Look for:

```text
Replayed the same offsets: still 30 admissions and 30 logged results.
```

The new group read the records again, but the inbox didn't create another
30 entries. This checks input deduplication, not exactly-once delivery to
downstream systems.
