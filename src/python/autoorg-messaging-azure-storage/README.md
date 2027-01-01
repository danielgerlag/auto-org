# Azure Storage Queues for AutoOrg (Python)

Install `autoorg-messaging-azure-storage` alongside a compatible `autoorg-core`.
The `autoorg.messaging` entry point supplies a factory, not a running consumer.
With Azurite running and `requests` already created, send directly:

```python
from autoorg_core.messaging import BrokerMessage, MessagingConnection, MessagingOutput, discover_provider

factory = discover_provider("azure-storage")
connection = MessagingConnection("storage", factory.provider, {"connection_string": "UseDevelopmentStorage=true"})
provider = factory.create(connection)
try:
    output = MessagingOutput("out", "storage", "Request", {"queue": "requests"})
    provider.send(output, BrokerMessage("request-1", b'{"amount":42}', {}, {}))
finally:
    provider.close()
```

For input, create a `MessagingInput` with `queue` in its options and call
`provider.run(input, admit, stop)` before closing. Pass a `threading.Event`
for `stop`; `admit(message)` must return `AdmissionDisposition.ACCEPT` only
after durable admission.

Pre-create the source, poison and destination queues. Use a private connection
string in production, not a checked-in secret. The illustrative TOML below
requires the [bindings parser and mapper](https://github.com/danielgerlag/auto-org/pull/373)
and a compatible [messaging host](https://github.com/danielgerlag/auto-org/pull/375).
`parse_bindings` reads the routes; the LangGraph host must also discover the
installed provider and start the consumers. Adapt the message names and target to your org.

```toml
[messaging.storage]
provider = "azure-storage"
connection_string = "UseDevelopmentStorage=true"

[inputs.requests]
connection = "storage"
queue = "requests"
message = "Request"
target = "Worker"
visibility_timeout_seconds = 30
max_dequeue_count = 5
poison_queue = "requests-poison"

[outputs.results]
connection = "storage"
queue = "results"
message = "Result"
envelope = true
key = "envelope.correlation_id"
```

Raw mode (default) sends UTF-8 JSON text without Base64. Azure assigns the
message ID, stable across redelivery, not across repeated sends. Headers and
keys require `envelope = true` on both ends. The envelope is JSON with a JSON
**string** body to preserve the original payload, e.g.
`{"id":"logical","body":"{\"amount\":42}","headers":{"kind":"request"},"key":"group"}`.
The key is data, not a partition or ordering guarantee. Input metadata includes
`queue`, `message_id` (Azure ID) and `dequeue_count`. The encoded message must
fit Azure's 64 KiB limit. Send returns only after Azure supplies a receipt.

One message is fetched at a time. Set visibility (1-604800 seconds, default 30)
longer than admission; there is no lease renewal. Accept deletes using the
current pop receipt. Retry or admission failure leaves the message invisible
until timeout. Reject, malformed JSON and exhausted retries (default 5 attempts)
copy the original text to `<queue>-poison` or `poison_queue` before deletion.
Provision a shorter distinct poison name if necessary (63 characters maximum).
Poison send failures propagate without deletion. Copy and delete are not atomic:
expect duplicates and handle them idempotently. Set the stop event or call
`close()` and join the consumer thread; in-flight SDK calls may take time to finish.

From the repository root in a virtual environment:

```sh
pip install -e src/python/autoorg-core -e src/python/autoorg-messaging-azure-storage pytest
pytest src/python/autoorg-messaging-azure-storage
```

To include local redelivery tests, start
`npx -y -p azurite@3.38.0 azurite-queue --inMemoryPersistence --skipApiVersionCheck`
on the default port (10001), then prefix the pytest command with `AUTOORG_AZURITE=1`.
