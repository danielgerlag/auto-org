# Broker messaging

An organization receives typed messages and emits results to `External`. A binding
connects those messages to a broker. You can change the wire format or move to a
different queue without changing the actor.

In [Event-driven orders](/messaging/getting-started), a producer sends a nested
JSON order with a `trace-id` header. The actor receives an ID, an integer amount,
and a trace string. A second mapping turns its decision into a JSON result and
puts the trace back in a header.

```mermaid
flowchart LR
    Input[Topic or queue] --> Map[Input mapping]
    Map --> Inbox[Durable inbox]
    Inbox --> Actor[OrderManager]
    Actor --> Outbox[Actor outbox]
    Outbox --> Output[Output mapping]
    Output --> Broker[Result topic or queue]
```

## Choose a transport

| Provider | Receive | Publish | Local example |
| --- | --- | --- | --- |
| [Kafka](/messaging/kafka) | Topic and consumer group | Topic | Apache Kafka |
| [AMQP 1.0](/messaging/amqp) | Receiver address | Sender address | ActiveMQ Artemis |
| [AWS](/messaging/aws) | SQS queue, including raw SNS subscriptions | SQS queue or SNS topic | Moto |
| [Azure Storage Queues](/messaging/azure-storage) | Queue | Queue | Azurite |

`aorg-server` loads [trusted plugins](/server#distributing-trusted-messaging-plugins)
in appliance mode. Embedded .NET hosts register provider factories. Python hosts
discover installed packages through `autoorg.messaging`. A TOML file does not
install code. To connect another broker, [build a provider](/messaging/providers).

## What a confirmation means

For matching inputs, a broker acknowledgment means the durable inbox accepted the
message or recognized a duplicate. It does not mean the actor finished. On output,
the actor commits its state and pending sends together. The broker can receive
duplicates if a confirmation is lost.

Verification covers the organization under its declared assumptions. It does not
prove the [mapping rules](/messaging), broker configuration, or network delivery.
Use [offline previews](/cli#test-a-messaging-binding-offline) to check the shapes
and [the recovery exercise](/messaging/scaling) to see how replicas handle retries.
