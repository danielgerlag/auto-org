# Message mappings

Use a mapping when a broker record doesn't match your `.aorg` message.
The [orders example](/messaging/getting-started) reads this JSON with a
`trace-id: trace-1` header:

```json
{"order":{"id":"ord-1","amount":"42"}}
```

The actor expects `OrderReceived(order_id: Id, amount: Int, trace: Str)`.
The snippets below use the `orders` input and `confirmed` output from
the [Kafka bindings](https://github.com/danielgerlag/auto-org/blob/main/examples/EventDrivenOrders/bindings/kafka.toml).

## Map an input

```toml
[inputs.orders.map]
order_id = "body.order.id"
amount = { path = "body.order.amount", convert = "int" }
trace = "headers.trace-id"
```

Each line names an actor field and where to find its value. The actor receives:

```json
{"order_id":"ord-1","amount":42,"trace":"trace-1"}
```

If you omit `.map`, the JSON body must already be an object with the message
fields. If you supply `.map`, include every required field. The host rejects
unknown fields, invalid types, and routes that don't allow the sender.
`sender` defaults to `External`. The correlation ID defaults to the broker
message ID.

## Map an output

When the actor emits `OrderConfirmed` to `External`, the `confirmed` route
puts the ID back inside `order` and the trace back in a header:

```toml
[outputs.confirmed.body]
"order.id" = "payload.order_id"
status = { literal = "confirmed" }

[outputs.confirmed.headers]
trace-id = "payload.trace"
```

The result is `{"order":{"id":"ord-1"},"status":"confirmed"}` with
`trace-id: trace-1`. The output can't read the original headers. It can send
the trace ID because the actor included `trace` in `OrderConfirmed`.

Omit `.body` to send the whole payload. An empty `.body` sends `{}`.
Quote dotted destination names. `"order.id"` creates a nested object in
the body, but `"trace.id"` names a single header. Don't assign both `order`
and `"order.id"` in the same body. Headers and the optional output `key`
must resolve to scalar values.

## Rules

| Where to read | Path | Meaning |
| --- | --- | --- |
| Input | `body`, `body.items.0.id` | The JSON body or a nested value. Arrays start at zero. |
| Input | `headers.trace-id`, `metadata.topic` | A case-sensitive string. Everything after the first dot is the name. |
| Input | `metadata.id`, `metadata.key` | The stable broker message ID and optional key. |
| Output | `payload`, `payload.order_id` | The emitted message or one of its fields. |
| Output | `envelope.id`, `envelope.correlation_id`, `envelope.root_envelope_id` | The emitted message's identifiers. |
| Output | `envelope.sender`, `envelope.target`, `envelope.message` | Sender, destination, and message type. |

Use one assignment per line. Names are case-sensitive. Use letters, digits,
underscores, or hyphens for connection and route names.

### Constants, defaults, and conversions

`"payload.status"` reads a field. `{ literal = "confirmed" }` writes a fixed
value. A mapping doesn't execute expressions.

For example, replace the `amount` rule with this line to treat a missing
or `null` amount as zero:

```toml
amount = { path = "body.order.amount", convert = "int", default = 0 }
```

The default applies before conversion. It won't rescue `"free"`. Without
a default, a missing or null lookup fails.

| `convert` | Result |
| --- | --- |
| `int` | Signed 32-bit integer |
| `float` | Finite double |
| `bool` | `true` or `false` |
| `string` | Text from a scalar value |

For `Int64`, map the JSON integer directly. It must fit in 64 signed bits.
Converting larger integers to `float` or `string` can lose digits. Send IDs
as JSON strings when every digit matters. `Role` and `Set<Role>` accept
only roles declared in the organization.

### Filter before mapping

If the topic carries several event types, select one by its `kind` header.
Add this line to `[inputs.orders]`, before `[inputs.orders.map]`:

```toml
filter = { path = "headers.kind", equals = "order.created" }
```

The host acknowledges and skips records with a missing or different `kind`.
The sample fixture has no `kind` header, so this rule filters it out.

Output filters work the same way on `payload` or `envelope`. Filters compare
values without converting them, so `"42"` and `42` differ.

## Test a mapping

From the repository root, preview both directions without a broker:

```sh
cd examples/EventDrivenOrders
aorg bindings test orders.aorg --input orders --bindings bindings/kafka.toml --fixture fixtures/order-received.json
aorg bindings test orders.aorg --output confirmed --bindings bindings/kafka.toml --fixture fixtures/order-confirmed.json
```

`filtered: true` means the route didn't match. A mapping error instead exits
with code 1. See [fixture formats](/cli#test-a-messaging-binding-offline).

## SDK calls {#sdk-and-provider-boundary}

Validate bindings before opening connections. In Python, import the validator
from `autoorg_core.bindings` and the mappers from `autoorg_core.messaging`.

| Operation | .NET | Python |
| --- | --- | --- |
| Validate | `OrgBindingsLoader.ValidateAgainstSpec(config, spec)` | `validate_against_bundle(config, bundle)` |
| Input | `MessagingMapper.MapInput(spec, input, message)` | `map_input(ir, input, message)` |
| Output | `MessagingMapper.MapOutput(output, envelope)` | `map_output(output, envelope)` |
| No match | `null` | `None` |
| Invalid input data | `FormatException` | `ValueError` |

Verification checks the organization under its declared assumptions. It
doesn't check the broker or the mappings. Test [retries and duplicate delivery](/messaging/scaling)
separately.
