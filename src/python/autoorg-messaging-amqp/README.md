# autoorg-messaging-amqp

Install `autoorg-messaging-amqp` with the matching `autoorg-core` release.
The `autoorg.messaging` entry point exposes `discover_provider("amqp")`
from `autoorg_core.messaging`. Apache Qpid Proton requires AMQP **1.0**,
not AMQP 0-9-1. Building Proton from source may require a C compiler and
OpenSSL development headers.

Provision the queues first. Replace the loopback URL with a trusted `amqps://`
endpoint and supply credentials through private configuration. Match the
message and target names to your spec.

```toml
[messaging.bus]
provider = "amqp"
url = "amqp://localhost:5672"

[inputs.requests]
connection = "bus"
address = "requests"
message = "Request"
target = "Worker"

[outputs.results]
connection = "bus"
address = "results"
message = "Result"
key = "envelope.correlation_id"

[outputs.results.headers]
source = "envelope.sender"
```

Use a unique stable AMQP `message-id` per logical message. IDs are compared
as text (binary IDs use Base64); don't mix ID types with overlapping text.
Missing or blank IDs and non-text/non-binary bodies are rejected. Send JSON
as UTF-8. Application properties map to string headers, `group-id` to the
key, and `subject` and `correlation-id` to `metadata.subject` and
`metadata.correlation_id`. Inputs also expose `metadata.address`.

Each `run` owns a connection and admits one delivery at a time. ACCEPT
acknowledges it, RETRY or an admission exception releases it, and REJECT
rejects it (configure broker dead-letter policy). Set the stop event or
call `close()` and join the worker on shutdown. Each `send` owns a separate
connection and waits for acceptance of a durable message. A timeout or
disconnect can leave delivery uncertain; retry with the same ID.

## Local Artemis integration test

From the repository root in a virtual environment, start a disposable broker,
wait for startup, then create a dedicated empty anycast queue. The test skips
without the URL.

```sh
pip install -e src/python/autoorg-core -e 'src/python/autoorg-messaging-amqp[dev]'
docker run -d --rm --name aorg-amqp -p 127.0.0.1:15672:5672 apache/activemq-artemis:2.44.0-alpine
docker exec aorg-amqp /var/lib/artemis-instance/bin/artemis queue create \
  --name autoorg-python --address autoorg-python --anycast --auto-create-address \
  --durable --user artemis --password artemis --silent
AUTOORG_AMQP_URL=amqp://artemis:artemis@127.0.0.1:15672 pytest src/python/autoorg-messaging-amqp
docker stop aorg-amqp
```
