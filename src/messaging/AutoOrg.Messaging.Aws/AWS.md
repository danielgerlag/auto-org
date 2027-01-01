# AutoOrg.Messaging.Aws

For a local install, pack both projects from the same checkout and use the
resulting folder as a NuGet source (replace the sample project path):

```sh
dotnet pack src/core/AutoOrg.Core -o .scratch/nuget
dotnet pack src/messaging/AutoOrg.Messaging.Aws -o .scratch/nuget
dotnet add path/to/App.csproj package AutoOrg.Messaging.Aws --version "$(dotnet msbuild src/messaging/AutoOrg.Messaging.Aws -getProperty:Version)" --no-restore
dotnet restore path/to/App.csproj -p:RestoreAdditionalProjectSources="$PWD/.scratch/nuget"
```

Pass `typeof(AwsMessagingProviderFactory).Assembly` from `AutoOrg.Messaging.Aws`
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

Grant `sqs:GetQueueUrl`, `sqs:GetQueueAttributes`, `sqs:ReceiveMessage` and
`sqs:DeleteMessage` on inputs, `sqs:GetQueueUrl` and `sqs:SendMessage` on
their configured dead-letter queues, and
`sqs:GetQueueUrl` and `sqs:SendMessage` or `sns:Publish` for outputs.
Each output selects one destination. Bodies are UTF-8 JSON. Set `key` on
FIFO outputs for the group ID (1 to 128 printable ASCII characters excluding
spaces). The deduplication ID is lowercase SHA-256
hex of the UTF-8 logical ID.
The SDK must return a message ID to confirm publication, not subscriber delivery.

String and number attributes become headers; binary attributes use base64.
SQS system attributes and `MessageId` appear in `metadata`. Only allow trusted
publishers: reserved `autoorg-id` and `autoorg-key` carry logical identity and
key, falling back to SQS `MessageId` and `MessageGroupId`. These count toward
the ten-attribute limit. Configure up to nine custom headers, or eight with a
key. Use 1 to 256 ASCII letters, digits, hyphens, underscores or periods
per name. Leading, trailing and consecutive periods are invalid, as are the
case-insensitive prefixes `AWS.` and `Amazon.`. Empty string headers are
omitted on send. The provider caches SQS output
URLs per queue until SQS reports the queue no longer exists. Receipt handles
never identify messages.

Inputs poll one message by default. Set `max_messages` on an input to
change the limit (1 to 10 for standard queues, 1 for FIFO). SQS counts
every message in the batch as received when the poll returns. Choose a
redrive `maxReceiveCount` that allows for retries if shutdown interrupts a
batch before all messages have been admitted.
Messages are admitted and settled sequentially. Set visibility longer than
the worst-case time to process a whole batch. There is no lease renewal.
`Accept` deletes after durable admission. `Retry`
and admission exceptions wait for visibility expiry. `Reject` copies the body
and attributes to the policy's dead-letter queue and deletes the source only
after SQS confirms that transfer. If no logical ID exists and an attribute slot
is free, the copy carries the original SQS ID as `autoorg-id`. Failed transfers
leave the source for native redrive. Transfer and delete are not atomic: a crash,
expired receipt or lost response can cause redelivery and duplicate copies.
Transient poll errors back off for two seconds. Stale receipts are logged;
other deletion errors propagate. Cancel
and await consumers before disposing the provider. Expect at-least-once delivery.

Run `dotnet test tests/AutoOrg.Messaging.Aws.Tests` from the repository root.
For the opt-in SNS to SQS retry and deletion test, install `moto[server]>=5.1,<6`
in a virtual environment, run `moto_server -H 127.0.0.1 -p 5019`, then run
`AUTOORG_TEST_MOTO=1 dotnet test tests/AutoOrg.Messaging.Aws.Tests`. Tests use
dummy credentials and a fixed loopback endpoint.
