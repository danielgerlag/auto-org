# autoorg-messaging-kafka

Install `autoorg-messaging-kafka` to expose the `kafka` factory through the
`autoorg.messaging` entry point. The TOML below requires a messaging-aware
`autoorg-core` bindings loader and a host that runs those bindings. Installation
alone does not start consumers. For direct use, call
`discover_provider("kafka").create(connection)` from `autoorg_core.messaging`
with the parsed connection.

Example bindings for a plaintext broker (adapt message and actor names to your spec):

```toml
[messaging.bus]
provider = "kafka"
bootstrap_servers = "localhost:9092"

[inputs.incoming]
connection = "bus"
topic = "incoming"
group_id = "workers"
message = "Event"
target = "Worker"

[outputs.outgoing]
connection = "bus"
topic = "outgoing"
message = "Result"
key = "envelope.correlation_id"
```

Run `provider.run(source, admit, stop)` with a `threading.Event`; set it and join
the runner before `provider.close()`. Use separate groups for independent inputs.
New groups start at the earliest retained offset. Only durable `ACCEPT` commits.
`RETRY` and admission exceptions rewind and back off. Keep admission within Kafka's
poll interval. `REJECT`, tombstones and invalid UTF-8 stop the input uncommitted.
Fix the mapping or consumer and restart. For irreparable records stop the group,
archive the record and explicitly reset that partition to the next offset.

The ID is `kafka:topic:partition:offset`; `topic`, `partition` and `offset` are
string metadata. Bodies are bytes. Keys and header values are UTF-8 (last duplicate
wins, null headers become empty strings). `provider.send(sink, message)` replaces
`autoorg-id` with the outbound ID and waits for all in-sync replicas. Map that header
explicitly if trusted; it never controls the inbound ID. Delivery is at least once:
application retries after an uncertain send may produce another offset.

## Local integration test

From the repository root in a virtual environment, use a disposable broker with
topic auto-creation enabled. Without the variable the broker test is skipped.

```sh
pip install -e src/python/autoorg-core -e 'src/python/autoorg-messaging-kafka[dev]'
docker run --rm -d --name autoorg-kafka -p 127.0.0.1:9092:9092 apache/kafka:3.9.1
# Wait for "Kafka Server started" in docker logs autoorg-kafka
AUTOORG_KAFKA_BOOTSTRAP_SERVERS=localhost:9092 python -m pytest src/python/autoorg-messaging-kafka/tests
docker stop autoorg-kafka
```
