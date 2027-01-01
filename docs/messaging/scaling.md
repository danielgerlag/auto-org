# Scaling and reliability

Start three `aorg-server` processes that share Kafka and PostgreSQL. Stop one
without a graceful shutdown, let the others process a batch, then replay the
same Kafka offsets. The replay should not create new inbox entries.

## Run the recovery exercise

Use the [Kafka walkthrough](/messaging/getting-started) environment. Free local
ports 9092, 15432, and 18101 through 18104. From the repository root, run:

```sh
python examples/EventDrivenOrders/run.py kafka scale
```

The script waits until all three replicas have partitions in `order-managers`.
It kills one process and publishes 30 orders. Kafka reassigns its partitions.
The two surviving servers must produce the expected response for every order.
Allow time for Kafka to detect the missing consumer.

Next the script stops both survivors. A fresh group reads the same input from
the beginning. The organization, connection, input name, and PostgreSQL database
stay the same. The script checks that the replay group commits through the end
of each partition and prints:

```text
Replayed the same offsets: still 30 admissions and 30 logged results.
```

The test uses a disposable database. It checks consumer failover and inbox
deduplication, not exactly-once delivery to external systems.

## Configure replicas

Use the same bundle, bindings, and plugins on every replica. Point them at a
shared [multi-writer inbox and actor store](/persistence). A separate local
`json_dir` per process cannot coordinate claims or deduplicate across replicas.

Use one Kafka group or one competing-consumer queue per logical input. For SNS,
subscribe one SQS queue and share it. A separate subscription per replica
delivers a copy to each one. Kafka assigns each partition to at most one active
consumer in a group, so extra consumers can be idle.

The inbox serializes a stateful actor's messages by actor key in **admission
order**. It cannot reconstruct producer order after concurrent receives. Use the
actor key as the Kafka partition key when order matters. Standard SQS and Azure
Storage Queues do not guarantee source order.

## Understand redelivery

| Interruption | What happens next |
| --- | --- |
| Before durable admission | The broker can redeliver the input. |
| After admission, before acknowledgment | Within retention, the inbox recognizes the same identity and mapped envelope. A changed payload under that identity conflicts. |
| After acknowledgment, before processing | Another dispatcher can claim the inbox lane after its lease expires. |
| After a publish, before outbox completion | Recovery can publish again. Consumers need to deduplicate by stable output ID. |

Keep the connection and input names stable. Don't map a delivery-attempt counter
into the payload or correlation ID. It changes between attempts. Set
`dedup_retention_hours` to cover the replay window and drain pending sends before
changing routes. See [server delivery rules](/server#running-broker-bindings).
