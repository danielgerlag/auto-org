# Amazon SQS and SNS

`aws` reads from SQS queues and publishes to SQS queues or SNS topics.
For SNS input, subscribe an SQS queue with `RawMessageDelivery=true` and allow the
topic to send to it. The provider does not unwrap SNS notifications.

## Prerequisites

- The queues and topics must already exist. Each input requires an SQS redrive policy
  with a dead-letter queue. The AWS SDK uses its standard credential chain, such as a workload role.
- Embedded .NET hosts reference `src/messaging/AutoOrg.Messaging.Aws` and register
  `AwsMessagingProviderFactory` from `AutoOrg.Messaging.Aws`. The appliance needs the
  [trusted `aws` plugin](/server#distributing-trusted-messaging-plugins).
- Python hosts discover `aws` through `autoorg.messaging`. From the repository root:

```sh
python -m pip install -e src/python/autoorg-core -e src/python/autoorg-messaging-aws
```

| Resource | Required permissions |
| --- | --- |
| Input queue | `sqs:GetQueueUrl`, `sqs:GetQueueAttributes`, `sqs:ReceiveMessage`, `sqs:DeleteMessage` |
| Dead-letter or output queue | `sqs:GetQueueUrl`, `sqs:SendMessage` |
| Output topic | `sns:Publish` |

## Bindings

The connection requires `region`. Each input requires `queue`. An output requires
exactly one of `queue` or `topic_arn`. Queue values are same-account names, not URLs.

```toml
[messaging.bus]
provider = "aws"
region = "us-east-1"

[inputs.orders]
connection = "bus"
queue = "orders"
target = "OrderManager"
sender = "Client"
message = "OrderReceived"

[outputs.confirmed]
connection = "bus"
topic_arn = "arn:aws:sns:us-east-1:123456789012:confirmed"
message = "OrderConfirmed"
```

For an SQS output, replace `topic_arn` with `queue = "confirmed"`. FIFO destinations
ending in `.fifo` require a nonempty `key`, for example `key = "envelope.correlation_id"`.
The key sets `MessageGroupId`. The deduplication ID is the lowercase SHA-256 hex digest
of the UTF-8 logical ID.

## Attributes and delivery

Bodies carry UTF-8 JSON. String and number attributes become string headers.
Binary values use Base64. `metadata` includes SQS system attributes and `MessageId`.

Only trusted publishers should have access. The reserved attributes `autoorg-id` and
`autoorg-key` set `metadata.id` and `metadata.key` instead of appearing as headers.
Their fallbacks are SQS `MessageId` and `MessageGroupId`. Outputs allow ten attributes
including the ID and optional key. AWS confirms publication with a message ID, not subscriber delivery.

Each poll returns at most one message. The queue visibility timeout must exceed the
longest admission because the provider does not renew it. `Accept` deletes the message.
`Retry` or an admission exception leaves it for redelivery after visibility expires.

`Reject` copies the body and attributes to the policy's dead-letter queue before deleting
the source. Without confirmation, the original remains for native redrive. Copy and
delete are separate operations, so a crash can leave duplicate copies.

[Mapping reference](/messaging) · [Local example](/messaging/getting-started) · [Scaling and reliability](/messaging/scaling)
