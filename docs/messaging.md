# Broker message mappings

Try these rules with the [runnable orders example](/messaging/getting-started) or
[preview a fixture offline](/cli#test-a-messaging-binding-offline).

Use a bindings file to reshape broker JSON without changing the organization's message declarations.
The .NET and Python SDKs parse and validate the same rules. Loading the file does **not** install a
broker driver, start a listener, or publish a message. A host and a matching provider are required.
See [Running broker bindings](/server#running-broker-bindings) for appliance and SDK setup,
durable storage requirements and retry behavior.

Suppose `Meter` accepts `Reading(id: Id, count: Int)` from `Client` and emits `Reading` to `External`.
This configuration reads `{"measurements":[{"value":"42"}]}` with headers `kind=reading`,
`device=m1` and metadata `key=batch-7`. It delivers `{"id":"m1","count":42}` with correlation ID
`batch-7`. For a corresponding output it sends `{"data":{"total":42},"type":"summary"}` keyed by
`m1`, with just the `trace.id` header. The provider name and transport options here are illustrative.

```toml
[messaging.bus]
provider = "kafka"
bootstrap_servers = "${BROKERS}"

[inputs.read]
connection = "bus"
topic = "readings"
target = "Meter"
message = "Reading"
sender = "Client"
filter = { path = "headers.kind", equals = "reading" }
correlation_id = "metadata.key"

[inputs.read.map]
id = "headers.device"
count = { path = "body.measurements.0.value", convert = "int", default = 0 }

[outputs.write]
connection = "bus"
topic = "summaries"
message = "Reading"
key = "payload.id"

[outputs.write.body]
"data.total" = "payload.count"
type = { literal = "summary" }

[outputs.write.headers]
"trace.id" = "envelope.correlation_id"
```

## Rules

Use named tables and one assignment per line. Put scalar provider-specific options directly in the
connection or route table. The provider receives these options as strings. Names are case-sensitive.
Use bare names with letters, digits, underscores or hyphens; quote dotted destination keys.

| Source | Meaning |
| --- | --- |
| `body`, `body.a.0.b` | Incoming JSON root or nested field. Array indices start at zero. |
| `headers.x`, `metadata.x` | Flat, case-sensitive broker strings. The entire suffix is the key, including any dots. `metadata.id` is the stable message ID; a broker key is available as `metadata.key`. |
| `payload`, `payload.a` | Outgoing message payload or a field in it. |
| `envelope.id`, `envelope.correlation_id`, `envelope.root_envelope_id`, `envelope.sender`, `envelope.target`, `envelope.message` | Outgoing envelope fields. |

A string is a source path, not a constant. Use `{ literal = "text" }` for a scalar constant or
`{ path = "body.n", default = 0, convert = "int" }` for a lookup. A missing or null lookup uses
the scalar default **before** conversion, or fails without one. Invalid values never use the default.
Conversions are `int` (signed 32-bit), `float` (finite), `bool` (`true` or `false`) and `string`
(scalar text). Use a direct path for `Int64`: integer tokens must fit the signed 64-bit range.
For explicit `float` or `string` conversion, larger integers use finite double precision and may
lose digits. Quote identifiers on the wire if every digit matters. `Role` and `Set<Role>` fields
accept only declared role names. No expressions or code run. A `filter` on either route compares a path to a scalar
`equals` value without conversion. A missing path or mismatch skips the message before field mapping.

An omitted input map takes the JSON object as the payload. An explicit map must cover all required
fields. Unknown fields, incompatible types, invalid routes and attempts to impersonate internal senders
fail validation. The sender defaults to `External`; correlation defaults to the broker message ID.
Use a stable, nonempty broker ID, not a transient receipt handle. The mapper preserves it; the host
must scope it to the input before admission if different inputs can reuse IDs.

Only external outputs of the selected message type match. Without `.body`, the entire payload is sent;
an empty `.body` sends `{}`. Dotted body destinations create nested objects. A destination cannot also
be another destination's parent. Header names stay flat. **No headers or metadata are forwarded
implicitly.** Header values and the optional key must resolve to scalars.

## SDK and provider boundary

In .NET call `OrgBindingsLoader.ValidateAgainstSpec(config, spec)` before opening connections.
`MessagingMapper.MapInput(spec, config.Messaging.Inputs["read"], brokerMessage)` returns an
`OrgEnvelope` or `null` for a filter miss. `MessagingMapper.MapOutput(config.Messaging.Outputs["write"], envelope)`
returns a `BrokerMessage` or `null` for a nonmatch. Invalid inbound data raises `FormatException`.
In Python use `validate_against_bundle(config, bundle)`, then `autoorg_core.messaging.map_input(ir, input, message)`
and `map_output(output, envelope)`. The equivalents are `None` and `ValueError`.

* .NET providers expose a public parameterless `IMessagingProviderFactory` in a trusted plugin assembly.
  `MessagingProviders.Discover(assemblies)` indexes factories by `Provider`. Call `Create(connection)`,
  cancel `RunAsync` on shutdown, await the runners, then dispose the provider asynchronously.
* Python providers register a factory class under their provider name in the `autoorg.messaging`
  entry-point group. `discover_provider(name).create(connection)` returns the provider. Signal the
  `threading.Event` passed to `run`, wait for the runners to finish, then call `close()`.

The provider owns broker settlement. The host returns `Accept` only after durable admission, confirmed
duplicate, or deliberate filtering; `Retry` for transient failures; `Reject` for permanent failures
(reject or dead-letter according to broker policy). Exceptions must not acknowledge a delivery.
Do not advance a partition offset past a pending retry. Sends must wait for broker confirmation and
raise on failure or uncertainty. Reuse the same logical ID on retry; this is not an exactly-once guarantee.

A send that isn't confirmed is repeated [like any failed delivery](/persistence#failed-deliveries), by default for
23 hours, with the same ID. Unlike a tool call, an output can also be sent after that without anyone's confirmation:
when an operator requeues it, or when the host was down for longer. Consumers should recognize repeated IDs
for as long as they can arrive, which can be longer than a broker's own deduplication window.
