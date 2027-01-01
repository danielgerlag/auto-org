# AutoOrg.Messaging.Aws

Install `AutoOrg.Messaging.Aws` alongside the matching AutoOrg SDK. Pass
`typeof(AwsMessagingProviderFactory).Assembly` from `AutoOrg.Messaging.Aws`
to `MessagingProviders.Discover` in the trusted assembly list. For the server,
stage the **whole** portable plugin directory, not just the provider DLL:

```sh
dotnet publish src/messaging/AutoOrg.Messaging.Aws -c Release -f net10.0 --self-contained false -o .scratch/aws
```

Use the standard AWS credential chain (prefer a workload role). Create the
queues and topic first. Use same-account SQS **names**, not URLs. To receive
SNS notifications, subscribe the input queue with **RawMessageDelivery=true**
and allow the topic to send to that queue. Wrapped SNS notifications are not
unwrapped. Configure an SQS dead-letter queue and redrive policy on every input.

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

Grant `sqs:GetQueueUrl` plus `sqs:GetQueueAttributes`, `sqs:ReceiveMessage`,
`sqs:ChangeMessageVisibility` and `sqs:DeleteMessage` for inputs, and
`sqs:GetQueueUrl` and `sqs:SendMessage` or `sns:Publish` for outputs.
Each output selects one destination. Bodies are UTF-8 JSON. Set `key` on
FIFO outputs for the group ID; the logical ID is the deduplication ID.
The SDK must return a message ID to confirm publication, not subscriber delivery.

String and number attributes become headers; binary attributes use base64.
SQS system attributes and `MessageId` appear in `metadata`. Only allow trusted
publishers: reserved `autoorg-id` and `autoorg-key` carry logical identity and
key, falling back to SQS `MessageId` and `MessageGroupId`. These count toward
the ten-attribute limit. Receipt handles never identify messages.

One delivery per poll. Set visibility longer than worst-case durable admission;
there is no lease renewal. Only `Accept` deletes. `Retry` and admission exceptions
wait for visibility expiry. `Reject` releases immediately for redrive, so the
same message can be seen again until `maxReceiveCount` is exhausted. Cancel
and await consumers before disposing the provider. Expect at-least-once delivery.

Run `dotnet test tests/AutoOrg.Messaging.Aws.Tests` from the repository root.
For the opt-in SNS to SQS retry and deletion test, install `moto[server]>=5.1,<6`
in a virtual environment, run `moto_server -H 127.0.0.1 -p 5019`, then run
`AUTOORG_TEST_MOTO=1 dotnet test tests/AutoOrg.Messaging.Aws.Tests`. Tests use
dummy credentials and a fixed loopback endpoint.
