# AutoOrg.Messaging.Kafka

Reference `AutoOrg.Messaging.Kafka` and register `new KafkaProviderFactory()` from
`AutoOrg.Messaging.Kafka` (provider `kafka`). For the server, publish the project
with `dotnet publish src/messaging/AutoOrg.Messaging.Kafka -c Release -f net10.0`
and deploy the complete portable publish directory, including `runtimes/`, not just the DLL.

The TOML below requires a messaging-aware AutoOrg.Core bindings loader and a host
that runs those bindings. Installing the package alone does not start consumers.
For direct use, create the provider with `new KafkaProviderFactory().Create(connection)`
and call `RunAsync` and `SendAsync` with the parsed input and output.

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

Each input subscribes independently. Use distinct groups for independent subscriptions.
New groups start at the earliest retained offset. The ID is `kafka:topic:partition:offset`;
`topic`, `partition` and `offset` are string metadata. Bodies are bytes. Keys and header
values are UTF-8 (last duplicate wins, null headers become empty strings). Sends replace
`autoorg-id` with the outbound ID and wait for all in-sync replicas. Map that header
explicitly if trusted; it never controls the inbound ID. Delivery is at least once:
application retries after an uncertain send may produce another offset.

Only durable Accept commits. Retry and admission exceptions rewind the partition
and back off. Reject, tombstones and invalid UTF-8 stop the input without committing.
Fix the mapping or consumer and restart; for irreparable data, stop the group,
archive the record, and explicitly reset the affected partition to the next offset
before restarting. Keep admission within Kafka's poll interval. Cancel and await
the input task before disposing the provider.

## Local integration test

Use a disposable broker with topic auto-creation enabled. From the repository root:

```sh
docker run --rm -d --name autoorg-kafka -p 127.0.0.1:9092:9092 apache/kafka:3.9.1
# Wait for "Kafka Server started" in docker logs autoorg-kafka
AUTOORG_KAFKA_BOOTSTRAP_SERVERS=localhost:9092 dotnet test tests/AutoOrg.Messaging.Kafka.Tests
docker stop autoorg-kafka
```

Without that variable the broker test is skipped.
