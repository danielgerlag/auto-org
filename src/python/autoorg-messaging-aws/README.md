# autoorg-messaging-aws

Install `autoorg-messaging-aws` alongside the matching `autoorg-core` release.
`discover_provider("aws")` loads the factory via the `autoorg.messaging`
entry point. Use the standard boto3 credential chain, preferably a workload role.

```toml
[messaging.cloud]
provider = "aws"
region = "us-east-1"

[inputs.read]
connection = "cloud"
queue = "incoming"
message = "Reading"
target = "Meter"

[outputs.write]
connection = "cloud"
queue = "processed"
message = "Summary"

[outputs.notify]
connection = "cloud"
topic_arn = "arn:aws:sns:us-east-1:123456789012:updates"
message = "Alert"

[outputs.notify.headers]
trace = "envelope.correlation_id"
```

Create resources first. Use same-account queue names, not URLs. For SNS
inputs, subscribe the queue with **RawMessageDelivery=true** and grant the topic
permission to send to the queue. Wrapped notifications are not unwrapped.
Grant `sqs:GetQueueUrl` for queues, `sqs:GetQueueAttributes`, `sqs:ReceiveMessage`,
`sqs:ChangeMessageVisibility` and `sqs:DeleteMessage` for inputs, and
`sqs:SendMessage` or `sns:Publish` for the selected output destination.

Inputs require a dead-letter queue and redrive policy. Set visibility longer
than the longest admission; the provider does not renew it. One delivery is
processed at a time. Only `ACCEPT` deletes. `RETRY` and admission errors wait
for visibility expiry; `REJECT` releases immediately for redrive and may recur
until `maxReceiveCount` is exhausted. Set the stop event and join consumers
before `close()`; idle polls wait two seconds. Delivery is at least once.

Bodies are UTF-8 JSON. String and number attributes map to headers; binary
values use base64. `metadata` includes SQS system attributes and `MessageId`.
Limit queue and topic access to trusted senders: `autoorg-id` and `autoorg-key`
are reserved attributes for logical identity and key (defaults: SQS `MessageId`
and `MessageGroupId`). They count toward the ten-attribute limit. FIFO sends
require `key` for the group and use the logical ID for deduplication. Sends
require an AWS message ID, not acknowledgment from subscribers.

From the repository root in a virtual environment:

```sh
pip install -e src/python/autoorg-core -e 'src/python/autoorg-messaging-aws[dev]' 'moto[server]>=5.1,<6'
pytest src/python/autoorg-messaging-aws
moto_server -H 127.0.0.1 -p 5019
# In another terminal with the same environment:
AUTOORG_TEST_MOTO=1 pytest src/python/autoorg-messaging-aws
```

The opt-in test uses only dummy credentials and loopback Moto for SNS fanout,
SQS redelivery, attribute mapping and deletion.
