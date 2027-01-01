# Amazon SQS and SNS

**AutoOrg reads from SQS, not directly from SNS.** To receive events from a
topic, subscribe a queue and allow the topic to send to it. Enable
`RawMessageDelivery` on the subscription. Otherwise the actor's input map
sees the SNS notification wrapper instead of your JSON.

## Prerequisites

[Install `aws`](/messaging/overview#install-the-provider). Create the queues
and topics, then configure a dead-letter queue in each input queue's redrive
policy. Without that policy the consumer won't start.

The AWS SDK uses its usual credentials, such as a workload role. Grant the
host these permissions:

| Resource | Permissions |
| --- | --- |
| Input queue | `sqs:GetQueueUrl`, `sqs:GetQueueAttributes`, `sqs:ReceiveMessage`, `sqs:DeleteMessage` |
| Dead-letter or output queue | `sqs:GetQueueUrl`, `sqs:SendMessage` |
| Output topic | `sns:Publish` |

## Bindings

This route reads the `orders` queue and publishes confirmations to SNS.
Use the name of a queue in your account, not its URL. Replace the example
ARN with your topic's ARN.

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

To send to SQS instead, replace `topic_arn` with `queue = "confirmed"`.
The [local Moto example](https://github.com/danielgerlag/auto-org/blob/main/examples/EventDrivenOrders/bindings/aws.toml)
uses SQS for both results.

For a `.fifo` destination, set an output `key` with 1 to 128 printable ASCII
characters, excluding spaces. For example,
`key = "payload.order_id"` groups messages by order. The provider uses the
key as `MessageGroupId` and the lowercase SHA-256 hex digest of the UTF-8
output ID as `MessageDeduplicationId`.

## Attributes and delivery

SQS carries UTF-8 JSON in the body. String and number attributes appear in
`headers` as text, binary attributes as Base64. SQS system attributes and
`MessageId` appear in `metadata`.

Two attributes have special meaning. Only let trusted producers set them.

| Reserved attribute | Mapping path | If absent |
| --- | --- | --- |
| `autoorg-id` | `metadata.id` | SQS `MessageId` |
| `autoorg-key` | `metadata.key` | SQS `MessageGroupId`, if present |

Don't map those names as output headers. Of the ten available attributes,
the provider uses one for the ID and another if you set a key. A successful
publish means AWS returned a message ID, not that a subscriber processed it.

The .NET provider and `aorg-server` check the region, FIFO key mapping,
attribute names and attribute count at startup. Use 1 to 256 ASCII letters,
digits, hyphens, underscores or periods per name. Avoid leading, trailing or
consecutive periods. AWS reserves the prefixes `AWS.` and `Amazon.` regardless
of case.

You can configure up to nine custom headers, or
eight with a key. Empty string headers are omitted when publishing to SQS or
SNS. SQS output queue URLs are cached per connection and queue name. If SQS
reports that a queue no longer exists, the next send looks up its URL again.

### When a message comes back

The consumer fetches one message per poll by default. For standard queues
with the .NET provider or `aorg-server`, set `max_messages` in the input table
to a value from 1 to 10. FIFO queues and the Python provider fetch only one
message at a time.

SQS counts the whole batch as received immediately. A shutdown can leave
some messages unprocessed. With `maxReceiveCount = 1`, SQS can move those
messages straight to the dead-letter queue. Allow enough receive attempts
for retries before increasing the batch size.

Set the queue's visibility timeout long enough to process the entire batch.
The consumer handles messages sequentially without extending visibility.
It deletes each accepted message. A temporary failure leaves that message
on the queue until it becomes visible again.

On permanent rejection, the provider copies the body and attributes to the
dead-letter queue. It deletes the original only after SQS confirms the copy.
If the copy fails, SQS can still redrive the original. A crash between the
copy and deletion can leave duplicates.
