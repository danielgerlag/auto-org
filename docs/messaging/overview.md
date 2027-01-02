# Broker messaging

An **input** turns a record from a topic or queue into a message for your
organization. An **output** publishes a message the organization sends to
`External`. You configure both in TOML.

For example, the [orders walkthrough](/messaging/getting-started) reads from
`orders` and sends each decision to `confirmed` or `rejected`. The actor knows
the order amount. It doesn't know which broker delivered it.

```mermaid
flowchart LR
    orders[orders] -->|OrderReceived| actor[OrderManager]
    actor -->|OrderConfirmed| confirmed[confirmed]
    actor -->|OrderRejected| rejected[rejected]
```

## Choose a transport

| Provider | Read from | Publish to | Try locally with |
| --- | --- | --- | --- |
| [Kafka](/messaging/kafka) | A topic, as part of a consumer group | A topic | Apache Kafka |
| [AMQP 1.0](/messaging/amqp) | A receiver address | A sender address | ActiveMQ Artemis |
| [AWS](/messaging/aws) | An SQS queue, optionally subscribed to SNS | An SQS queue or SNS topic | Moto |
| [Azure Storage Queues](/messaging/azure-storage) | A queue | A queue | Azurite |

If the broker is supported but your JSON looks different, [map the fields](/messaging).
For a different protocol, [build a provider](/messaging/providers).

## Install the provider

For `aorg-server`, [install the transport package](/server#distributing-trusted-messaging-plugins) on every replica. Broker bindings require persistent storage and work in appliance mode, API mode and live desktop organizations. Hosted tenants cannot configure broker connections.

If you host the organization yourself, use the package for your language.
In .NET, [register the factory](https://github.com/danielgerlag/auto-org/blob/main/examples/EventDrivenOrders/maf/Program.cs).
In Python, install the package in the LangGraph environment.

| TOML `provider` and plugin ID | .NET package and factory | Python package |
| --- | --- | --- |
| `kafka` | `AutoOrg.Messaging.Kafka` · `KafkaProviderFactory` | `autoorg-messaging-kafka` |
| `amqp` | `AutoOrg.Messaging.Amqp` · `AmqpProviderFactory` | `autoorg-messaging-amqp` |
| `aws` | `AutoOrg.Messaging.Aws` · `AwsMessagingProviderFactory` | `autoorg-messaging-aws` |
| `azure-storage` | `AutoOrg.Messaging.AzureStorage` · `AzureStorageFactory` | `autoorg-messaging-azure-storage` |

For a [source build](/messaging/getting-started#switch-hosts-or-brokers), the .NET
projects are in `src/messaging/` and the Python packages are in `src/python/`.

## What a confirmation means

The host acknowledges a matching input once the durable inbox records it or
recognizes a duplicate. The actor may not have run yet. Filtered records
are acknowledged without reaching the inbox.

On output, a stateful actor saves its decision and pending sends together.
If the broker accepts a send but the server misses the confirmation, the server
can send it again. See [how to handle duplicates](/messaging/scaling#understand-redelivery).
