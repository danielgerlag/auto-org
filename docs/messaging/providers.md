# Build a messaging provider

The host handles [mapping](/messaging), the inbox, and outbox retries.
Your provider receives and acknowledges messages and publishes results.
For a working implementation, see the Kafka provider in
[.NET](https://github.com/danielgerlag/auto-org/blob/main/src/messaging/AutoOrg.Messaging.Kafka/KafkaProvider.cs)
or [Python](https://github.com/danielgerlag/auto-org/blob/main/src/python/autoorg-messaging-kafka/autoorg_messaging_kafka/__init__.py).

## Define the connection and route options

This example names the provider `parcel`. Each connection has an `endpoint`
and each input has a `queue`:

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
```

The host passes `endpoint` to the factory and `queue` to the receive loop.
Read them as strings from `Options` in .NET or `options` in Python. Validate
each before use. Leave `target`, `sender`, and `message` to the host.

The host creates one provider per connection. Two inputs can share `bus`,
so don't store the current receipt or offset on the provider instance.

## Register a factory

Choose the language of the host. Both examples assume you've written a
`ParcelProvider` that takes a connection. The name `parcel` must match the
TOML value exactly.

### .NET

Implement `IMessagingProvider` from [AutoOrg.Core](https://github.com/danielgerlag/auto-org/blob/main/src/core/AutoOrg.Core/Messaging.cs).
Expose a public factory with a parameterless constructor:

```csharp
using AutoOrg.Core;

public sealed class ParcelFactory : IMessagingProviderFactory
{
    public string Provider => "parcel";

    public IMessagingProvider Create(MessagingConnection connection)
        => new ParcelProvider(connection);
}
```

For an embedded host, pass `MessagingProviders.Discover([typeof(ParcelFactory).Assembly])`
to `MessagingHost.OpenAsync`. For `aorg-server`, [package the plugin](#package-a-server-plugin).

### Python

Implement `MessagingProvider` from [autoorg_core.messaging](https://github.com/danielgerlag/auto-org/blob/main/src/python/autoorg-core/autoorg_core/messaging.py).
The host constructs the factory without arguments:

```python
class ParcelFactory:
    provider = "parcel"

    def create(self, connection):
        return ParcelProvider(connection)
```

If the factory lives in `parcel_transport`, register it in `pyproject.toml`:

```toml
[project.entry-points."autoorg.messaging"]
parcel = "parcel_transport:ParcelFactory"
```

From your package directory, run these commands in the LangGraph environment:

```sh
python -m pip install -e .
python -c 'from autoorg_core.messaging import discover_provider; print(discover_provider("parcel").provider)'
```

The command should print `parcel`. If discovery fails, check that exactly one
installed entry point has that name and that the factory returns the same name.

## Receive and settle deliveries

In `RunAsync` (.NET) or `run` (Python), receive without acknowledging.
Keep the receipt or offset for the broker. Build a `BrokerMessage` with
the UTF-8 JSON bytes, string headers, string metadata, and an optional key.
Use a stable ID, not a receipt handle that changes on redelivery.

Call `await admit(message, cancellationToken)` in .NET or `admit(message)` in
Python. Wait for the result before deciding what to do with the receipt.

| .NET | Python | What to do |
| --- | --- | --- |
| `Accept` | `ACCEPT` | Acknowledge. The host recorded the message, recognized a duplicate, or filtered it out. |
| `Retry` | `RETRY` | Release the message or rewind to its offset. Do the same if admission throws. |
| `Reject` | `REJECT` | Reject permanently or send to a dead-letter queue. Confirm the copy before deleting the original. |

Never commit past a record waiting for retry. If the broker can't reject or
dead-letter a record, stop the input with an error rather than skip it.
Otherwise keep receiving until cancellation.

## Confirm sends and handle shutdown

`SendAsync` or `send` receives the mapped body, headers, and key. Include the
output ID if the broker supports it. Return only when the broker confirms the
send. If the connection drops before confirmation, raise an error even if
the broker might have accepted the message. The host retries with the same ID.

Bound network waits. Respect the .NET cancellation token or Python stop
event. Release clients in `DisposeAsync()` or `close()`. In Python, `close()`
can run while a send is still waiting for confirmation.

## Verify redelivery

Return `Retry` once, then `Accept`. Both attempts must have the same ID.
Return `Reject` for another message and check the dead-letter queue.
Drop a send confirmation and check that the downstream consumer handles
the repeated output safely.

## Package a server plugin

Target `net10.0`. From the AutoOrg repository root, run the packager with
Python 3.9+ and the .NET 10 SDK. Replace `Parcel/Parcel.csproj` with your
project path:

```sh
python3 scripts/package_server_plugin.py Parcel/Parcel.csproj --id parcel --export messaging:parcel --version 1.0.0 --output dist-release
```

The script creates `dist-release/aorg-plugin-parcel-1.0.0.zip` and prints
its SHA-256. [Install the ZIP](/server#distributing-trusted-messaging-plugins)
on the server. Copying the DLL alone leaves out the manifest and dependencies.

::: details Package format and compatibility
The ZIP contains `plugin.json` at its root. For an assembly named `Parcel`:

```json
{"schemaVersion":2,"exports":["messaging:parcel"],"contractVersion":1,"id":"parcel","version":"1.0.0","entryAssembly":"Parcel.dll"}
```

Use 1 to 64 lowercase letters, digits, or hyphens for the ID. Start with a
letter or digit. The server accepts manifest schemas 1 and 2 with contract 1.
Each plugin has a separate .NET load context but shares the host's `AutoOrg.Core`.

Keep the portable publish output together: the entry DLL, its `.deps.json`,
dependencies, and any `runtimes/<rid>/native/` files. Check that the native
libraries support your target platform. The ZIP may contain up to 4,096
regular files and must fit within 512 MiB both compressed and expanded.
:::
