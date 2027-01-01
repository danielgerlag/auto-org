# Event-driven orders

Run [one actor](orders.aorg) on a local broker. An amount above zero produces
`OrderConfirmed`. A zero or negative amount produces `OrderRejected`. No model
or cloud account is required.

```aorg
on order: OrderReceived from Client {
  amount = order.amount
  confirmed = amount > 0
  if confirmed {
    emit OrderConfirmed(order_id, order.trace) -> External
  } else {
    emit OrderRejected(order_id, order.trace) -> External
  }
}
```

## Run from the repository root

Use the .NET 10 SDK, Python 3.12, and Docker Compose v2 or later. These commands
use a POSIX shell. The offline preview needs no Docker or Python packages.

```sh
python3.12 -m venv .venv
source .venv/bin/activate
python examples/EventDrivenOrders/run.py kafka offline
python -m pip install 'confluent-kafka>=2.8,<3'
python examples/EventDrivenOrders/run.py kafka
```

The default host is `aorg-server`. The script builds a verified bundle and a
trusted local plugin, starts Kafka, sends two orders, and checks the replies.
Look for `Verified 2 orders`. It removes its containers and temporary state on exit.

The [input mapping](bindings/kafka.toml) converts `"42"` to an integer and
copies `trace-id` into `trace`. The output mapping nests the order ID, adds
a status, and writes the trace back to a header. The check fails if another
input header leaks into the output.

| Profile | Local service | Loopback port |
| --- | --- | --- |
| [kafka](bindings/kafka.toml) | Kafka | 9092 |
| [amqp](bindings/amqp.toml) | Artemis, AMQP 1.0 | 15672 |
| [aws](bindings/aws.toml) | Moto, SNS raw subscription to SQS | 5019 |
| [azure-storage](bindings/azure-storage.toml) | Azurite, JSON envelope for headers | 10001 |

The server listens on port 18100. Run one example at a time. Use only the
disposable local services with these development settings. The AWS run sets
dummy credentials and a loopback endpoint for its child processes.

## Compare the hosts

Install all four client libraries and the local SDKs. Building the Proton client
may require a C compiler and Python development headers.

```sh
python -m pip install -r examples/EventDrivenOrders/requirements.txt \
  -e src/python/autoorg-core -e src/langgraph \
  -e src/python/autoorg-messaging-kafka -e src/python/autoorg-messaging-amqp \
  -e src/python/autoorg-messaging-aws -e src/python/autoorg-messaging-azure-storage
python examples/EventDrivenOrders/run.py kafka all
python examples/EventDrivenOrders/run.py amqp all
python examples/EventDrivenOrders/run.py aws all
python examples/EventDrivenOrders/run.py azure-storage all
```

`all` runs the server, [.NET MAF](maf/Program.cs), then [Python LangGraph](langgraph/app.py)
on the same bundle. Each host has its own inbox and actor state. Pass `maf` or
`langgraph` instead to run one embedded host.

## Send your own order

For a manual session use a matching `aorg` and `aorg-server` on `PATH` and
[install the Kafka plugin](https://auto-org.io/server#distributing-trusted-messaging-plugins).
Set `AORG_PLUGIN_DIR` to the installation root. Start in the repository root
with the Python environment above active.

```sh
cd examples/EventDrivenOrders
docker compose --profile kafka up -d
python broker.py kafka setup
aorg-server --spec orders.aorg --bindings bindings/kafka.toml
```

In a second terminal with the same environment, run:

```sh
cd examples/EventDrivenOrders
python broker.py kafka send --order-id ord-1 --amount 42 --trace trace-1
python broker.py kafka receive
```

```json
{"destination":"confirmed","body":{"order":{"id":"ord-1"},"status":"confirmed"},"headers":{"trace-id":"trace-1"}}
```

Try another ID with `--amount 0` and run `receive` again. Stop the server
with Ctrl+C, then run `docker compose --profile kafka down -v`. This removes
Kafka data but retains `bindings/state/`. Use fresh state if you recreate
the topics because their offsets start over.

## Test recovery

From the repository root run `python examples/EventDrivenOrders/run.py kafka scale`.
The [scale-out walkthrough](https://auto-org.io/messaging/scaling) uses three
servers, four Kafka partitions, and shared PostgreSQL. It kills one server,
checks 30 results, then replays the same offsets with another consumer group.
The inbox must still contain 30 entries.
