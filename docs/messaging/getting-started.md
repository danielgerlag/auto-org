# Process orders with Kafka

Send two orders to `aorg-server` and read the replies from Kafka. An order
for `42` goes to `confirmed`. An order for `0` goes to `rejected`.

Run the commands from the root of an [AutoOrg checkout](https://github.com/danielgerlag/auto-org)
with Python 3.12 and the .NET 10 SDK. You don't need a model or a cloud account.

## Preview the mapping without Kafka

In this sample record, `amount` is a string and `trace-id` is a header.

<<< ../../examples/EventDrivenOrders/fixtures/order-received.json

```sh
python3.12 -m venv .venv
source .venv/bin/activate
python examples/EventDrivenOrders/run.py kafka offline
```

The script builds the CLI, verifies the actor, and previews two fixtures with
[`aorg bindings test`](/cli#test-a-messaging-binding-offline). Look for:

```text
Actor receives: {'order_id': 'ord-1', 'amount': 42, 'trace': 'trace-1'}
Broker receives: {'order': {'id': 'ord-1'}, 'status': 'confirmed'} {'trace-id': 'trace-1'}
```

The first line shows what the actor would receive. The second shows how a
sample `OrderConfirmed` would look on Kafka. The [mapping](/messaging) copies
`trace-id` but leaves out `private`. No actor ran and nothing was published.

## Run the server and inspect the results

Start Docker with Compose v2 or later. Make sure ports 9092 and 18100 are free.
In the same shell, run:

```sh
python -m pip install 'confluent-kafka>=2.8,<3'
python examples/EventDrivenOrders/run.py kafka
```

The script starts Kafka, creates the topics, and runs `aorg-server` with a
plugin built from your checkout. Python sends the orders and checks the replies.
Look for `Verified 2 orders`. The replies can arrive in either order.

| Amount sent | Actor emits | Kafka topic |
| --- | --- | --- |
| `"42"` | `OrderConfirmed` | `confirmed` |
| `"0"` | `OrderRejected` | `rejected` |

The actor rejects `"0"` because it converts to zero. A value like `"free"`
would fail conversion before the actor saw it.

<<< ../../examples/EventDrivenOrders/orders.aorg

The script stops the server and removes the containers and temporary state.
To leave Kafka running and [send your own order](https://github.com/danielgerlag/auto-org/tree/main/examples/EventDrivenOrders#send-your-own-order),
use the manual steps in the example.

## Switch hosts or brokers

To run the same bundle on `aorg-server`, .NET MAF, and Python LangGraph in
sequence, install the local Python packages and add `all`:

```sh
python -m pip install -e src/python/autoorg-core -e src/langgraph -e src/python/autoorg-messaging-kafka
python examples/EventDrivenOrders/run.py kafka all
```

Each host gets its own inbox. To try another broker, replace `kafka` in both
commands with `amqp`, `aws`, or `azure-storage`. The script selects a different
[bindings file](https://github.com/danielgerlag/auto-org/tree/main/examples/EventDrivenOrders/bindings).
The actor stays the same.
