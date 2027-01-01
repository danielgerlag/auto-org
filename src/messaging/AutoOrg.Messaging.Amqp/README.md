# AutoOrg.Messaging.Amqp

Install `AutoOrg.Messaging.Amqp` alongside the matching AutoOrg.Core release.
Register `new AutoOrg.Messaging.Amqp.AmqpProviderFactory()` or pass its assembly
to `MessagingProviders.Discover`. For the server, publish the same project
with `dotnet publish src/messaging/AutoOrg.Messaging.Amqp -c Release -f net10.0`
and deploy the portable publish directory, including AMQPNetLite.

Use AMQP **1.0**, not AMQP 0-9-1. Provision the queues first. Replace the
loopback URL with a trusted `amqps://` endpoint and supply credentials through
private configuration. Match the message and target names to your spec.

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

Each input admits one delivery at a time. Set `credit = 16` on the input to
prefetch deliveries (default 1). Transient disconnects trigger a warning and
reconnection with exponential backoff from 1 to 30 seconds.
Accept acknowledges a delivery, Retry or
an admission exception releases it, and Reject rejects it (configure broker
dead-letter policy). Cancel and await `RunAsync` on shutdown. Sends reuse a
separate connection, session and sender per address until failure or provider
disposal, and wait for acceptance of a durable message. A timeout
or disconnect can leave delivery uncertain; retry with the same ID.

## Local Artemis integration test

From the repository root, start a disposable broker, wait for startup, then
create a dedicated empty anycast queue. The test skips without the URL.

```sh
docker run -d --rm --name aorg-amqp -p 127.0.0.1:15672:5672 apache/activemq-artemis:2.44.0-alpine
docker exec aorg-amqp /var/lib/artemis-instance/bin/artemis queue create \
  --name autoorg-dotnet --address autoorg-dotnet --anycast --auto-create-address \
  --durable --user artemis --password artemis --silent
AUTOORG_AMQP_URL=amqp://artemis:artemis@127.0.0.1:15672 dotnet test tests/AutoOrg.Messaging.Amqp.Tests
docker stop aorg-amqp
```
