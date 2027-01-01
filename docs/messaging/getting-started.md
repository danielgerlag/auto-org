# Process orders with Kafka

Send two orders to a local Kafka topic. `aorg-server` confirms the positive order
and rejects the zero amount. Both results carry the original trace ID. You don't
need a model, cloud credentials, or a published plugin.

Run these commands from the root of an [AutoOrg checkout](https://github.com/danielgerlag/auto-org).
Use Python 3.12, the .NET 10 SDK, and Docker with Compose v2 or later. Leave ports
9092 and 18100 free. The first run downloads dependencies and the Kafka image.

## Preview the mapping without Kafka

```sh
python3.12 -m venv .venv
source .venv/bin/activate
python examples/EventDrivenOrders/run.py kafka offline
```

The script builds the CLI, verifies `orders.aorg`, and passes two fixtures through
`aorg bindings test`. Look for these lines:

```text
Actor receives: {'order_id': 'ord-1', 'amount': 42, 'trace': 'trace-1'}
Broker receives: {'order': {'id': 'ord-1'}, 'status': 'confirmed'} {'trace-id': 'trace-1'}
```

The input contains `"amount": "42"`. The [input map](/messaging) converts that
string to an integer before the actor sees it. Only `trace-id` becomes a message
field. The other header stays outside the organization.

<<< ../../examples/EventDrivenOrders/bindings/kafka.toml

## Run the server and inspect the results

```sh
python -m pip install 'confluent-kafka>=2.8,<3'
python examples/EventDrivenOrders/run.py kafka
```

The Python client sends the orders and reads the results. The server runs the
actor. The script builds and installs the Kafka plugin from this checkout, starts
Kafka, creates the topics, and runs the server with a temporary inbox.

Look for `Verified 2 orders` and a record for each destination. IDs change on each
run. The results can arrive in either order.

```text
{"destination":"confirmed","body":{"order":{"id":"ord-1"},"status":"confirmed"},"headers":{"trace-id":"trace-1"}}
{"destination":"rejected","body":{"order":{"id":"ord-2"},"status":"rejected"},"headers":{"trace-id":"trace-2"}}
```

The decision lives in the actor, not in Kafka. Zero is a valid integer, so the
actor receives the order and emits `OrderRejected`. An invalid integer would fail
the mapping before admission.

<<< ../../examples/EventDrivenOrders/orders.aorg

The script stops the server and removes its Compose project and temporary state.
To publish your own messages, follow the
[manual walkthrough](https://github.com/danielgerlag/auto-org/tree/main/examples/EventDrivenOrders#send-your-own-order).

## Switch hosts or brokers

Install the embedded Python host and provider packages from the same checkout:

```sh
python -m pip install -e src/python/autoorg-core -e src/langgraph -e src/python/autoorg-messaging-kafka
python examples/EventDrivenOrders/run.py kafka all
```

`all` runs the server, MAF, and LangGraph in sequence. Each host uses the same
compiled bundle and its own state directory. For a different broker, replace
`kafka` in both the package name and command with `amqp`, `aws`, or `azure-storage`.
See [provider options](/messaging/overview#choose-a-transport) or
[run three replicas](/messaging/scaling).
