# Azure Storage Queues for AutoOrg (Python)

Install `autoorg-messaging-azure-storage` alongside a compatible `autoorg-core`.
`autoorg_core.messaging.discover_provider("azure-storage")` loads the factory
through the `autoorg.messaging` entry point.

Pre-create the source, poison and destination queues. Use a private connection
string in production, not a checked-in secret. This example uses Azurite:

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
