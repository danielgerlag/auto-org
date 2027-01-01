# Build a custom messaging provider

Use a provider to connect a broker that AutoOrg doesn't support. If only the JSON
shape differs, use [message mappings](/messaging) instead. The host handles mapping,
inbox admission, and outbox recovery. The provider handles transport and settlement.

## Define the connection and route options

Choose a unique, case-sensitive provider name. For example, a provider named `parcel`
can require an `endpoint` per connection and a `queue` per route. These are options
you implement, not settings for the built-in providers.

```toml
[messaging.bus]
provider = "parcel"
endpoint = "localhost:7000"

[inputs.orders]
connection = "bus"
queue = "orders"
target = "OrderManager"
sender = "Client"
message = "OrderReceived"

[outputs.confirmed]
connection = "bus"
queue = "confirmed"
message = "OrderConfirmed"
```

Read scalar options as strings from `Options` in .NET or `options` in Python.
Validate the connection in the factory and each route before using it. The host creates
one provider per connection. Multiple input loops and sends can share that instance,
so keep delivery handles local to each loop.

## Register a factory

Implement the factory in the language of your host. Both examples assume you supply
a `ParcelProvider` that accepts the parsed connection.

### .NET

Reference the host's `AutoOrg.Core` contract. Export a public, parameterless factory
and implement `IMessagingProvider` on `ParcelProvider`.

```csharp
using AutoOrg.Core;

public sealed class ParcelFactory : IMessagingProviderFactory
{
	public string Provider => "parcel";

	public IMessagingProvider Create(MessagingConnection connection)
		=> new ParcelProvider(connection);
}
```

In an embedded host, pass `MessagingProviders.Discover([typeof(ParcelFactory).Assembly])`
to `MessagingHost.OpenAsync` as the factory dictionary. For the appliance, target
`net10.0` and package the project from the repository root. This example uses a local
version and a project named `Parcel.csproj`:

```sh
python3 scripts/package_server_plugin.py Parcel/Parcel.csproj --id parcel --version 1.0.0 --output dist-release
```

The script needs Python 3.9+ and the .NET 10 SDK. Choose an ID of 1 to 64
lowercase letters, digits, or hyphens, starting with a letter or digit.
It creates `dist-release/aorg-plugin-parcel-1.0.0.zip` with this `plugin.json`
at the root:

```json
{"schemaVersion":1,"contractVersion":1,"id":"parcel","version":"1.0.0","entryAssembly":"Parcel.dll"}
```

The server accepts manifest schema 1 and messaging contract 1. It loads each
plugin in a separate .NET load context but shares the host's `AutoOrg.Core`.
Keep the portable .NET 10 publish output together, including the entry DLL,
its `.deps.json`, dependencies, and any `runtimes/<rid>/native/` files.
Check that native libraries support the target platform. The ZIP may contain
up to 4,096 regular files and must fit within 512 MiB both compressed and expanded.

Follow [trusted plugin installation](/server#distributing-trusted-messaging-plugins)
to verify and install the archive. Start the appliance with `--plugin-dir` pointing
at the installation root. A DLL alone is not an installed plugin.

### Python

Implement the `MessagingProvider` protocol from `autoorg_core.messaging`.
Expose a factory that takes no constructor arguments:

```python
class ParcelFactory:
	provider = "parcel"

	def create(self, connection):
		return ParcelProvider(connection)
```

For a module named `parcel_transport`, add this entry to `pyproject.toml`:

```toml
[project.entry-points."autoorg.messaging"]
parcel = "parcel_transport:ParcelFactory"
```

Install your project in the LangGraph host's environment with `python -m pip install -e .`.
Check discovery before starting the host:

```sh
python -c 'from autoorg_core.messaging import discover_provider; print(discover_provider("parcel").provider)'
```

Expect `parcel`. Discovery requires exactly one matching entry point and a matching
`provider` value.

## Receive and settle deliveries

Implement `RunAsync(input, admit, cancellationToken)` in .NET or `run(input, admit, stop)`
in Python. Keep the loop running until cancellation or a fatal transport error.

1. Receive without acknowledging. Keep the receipt or offset for settlement.
2. Build a `BrokerMessage` with a stable, nonempty logical ID, UTF-8 JSON bytes,
   string headers, string metadata, and an optional string key. Never use a receipt
   that changes on redelivery as the ID.
3. Call `await admit(message, cancellationToken)` in .NET or `admit(message)` in Python.
   Settle according to the returned `AdmissionDisposition`:

| .NET | Python | Provider action |
| --- | --- | --- |
| `Accept` | `ACCEPT` | Acknowledge after durable admission, a matching duplicate, or a filter miss. |
| `Retry` | `RETRY` | Release or rewind for redelivery. Treat admission exceptions the same way. |
| `Reject` | `REJECT` | Reject permanently or dead-letter. If copying to another queue, confirm the copy before deleting the original. |

Never commit an offset past a pending retry. If the broker cannot reject or dead-letter
a record, stop the input with an error rather than silently skipping it.

## Confirm sends and handle shutdown

Implement `SendAsync(output, message, cancellationToken)` or `send(output, message)`.
Publish the mapped bytes, headers, and key. Preserve the logical ID where the transport
allows it. Return only after broker confirmation. Throw or raise on failure, timeout,
or uncertain delivery so the host can retry the same logical message.

Use bounded network waits. Honor the .NET cancellation token or Python `threading.Event`.
Release clients in `DisposeAsync()` or `close()`. The Python host can call `close()`
while a send is still pending after its shutdown grace period.

## Verify redelivery

Adapt the [local example](/messaging/getting-started) to your routes. Force one admission
to return `Retry`, then accept the redelivery. Check that the ID stays the same and that
the broker settles only after acceptance. Repeat with a rejected payload and a lost send
confirmation. Check the dead-letter destination and verify that a repeated output does
not repeat the business effect. See [scaling and reliability](/messaging/scaling).
