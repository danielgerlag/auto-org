# Control-plane storage plugins

A storage package can provide a shared organization registry, deferred role tasks,
signature tracking, distributed actor turns, hosted accounts or an Orleans
ADO.NET driver. PostgreSQL implements all of these. A registry-only provider
can opt in to just the registry.

## Select storage

In API mode the server looks for a `storage:<name>` export matching the host's
`[actors].backend`. If it advertises `SharedRegistry`, the server passes the actor
binding options to `Registry(options)`. If it declares distributed turns without
a shared registry, you must choose a registry explicitly. For other backends
without a shared registry the default is in memory.
A deployed organization's bindings cannot change the server registry.

To use a separate registry, supply both `--registry-provider <name>` and
`--registry-connection <connection>`, or set `AORG_REGISTRY_PROVIDER` and
`AORG_REGISTRY_CONNECTION`. Inject the connection through the deployment's
secret manager. This choice calls `Registry(connection)` and takes precedence
over the actor binding. Use a single registry configuration on every replica.
The existing `--registry-dir` and `--registry-postgres` options remain available.
An embedded host's `RegistryStoreOverride` takes precedence over these settings.

In the hosted profile, set `AORG_HOSTED_STORAGE` to the storage export's name
without the `storage:` prefix and `AORG_HOSTED_STORAGE_CONNECTION_FILE` to a
mounted file containing the database connection string. The provider receives
`connection_string` in its settings. The inline alternative is
`AORG_HOSTED_STORAGE_CONNECTION`. PostgreSQL is the default, and it still
accepts `AORG_POSTGRES` when the generic connection is absent. Selecting
another provider leaves that fallback unused.

For Orleans membership, grain state and reminders, use
`--orleans-provider ado:<name>` and `ORLEANS_STORAGE_CONN` with a provider that
supports the Orleans ADO.NET schema. The existing `postgres` selection still
works. These settings are independent of the API registry.

## Declare capabilities

Implement `IControlPlaneStorage` and `IStorageCapabilities` in the `AutoOrg.Server`
namespace from `AutoOrg.Plugin.Abstractions`. Call `RegisterStorage(this)` in
[plugin registration](/sdk/server-plugins) and declare `storage:<name>` in
the manifest. A provider implementing only the shared registry would declare
the following property.

```csharp
public StorageCapabilities Capabilities { get; } = new(SharedRegistry: true);
```

Keep this declaration stable. All flags default to false. Existing implementations
of `IControlPlaneStorage` can still classify database errors without claiming
additional operations. The server recognizes the previous built-in PostgreSQL
implementation for compatibility. Unsupported methods can throw
`NotSupportedException`.

| Capability | Provider responsibility |
| --- | --- |
| `SharedRegistry` | Both registry overloads return an `ISharedOrgRegistryStore`. Keep deployment records and generations consistent across replicas. |
| `DeferredTasks` | `Tasks` returns a shared store with atomic response claims and recovery. |
| `SignatureLedger` | `Ledger` consumes signatures once across replicas within the supplied scope. |
| `DistributedTurns` | The matching actor store is durable, reports `IsDistributed`, and serializes every turn against all writers. `ActorStoreId` returns a stable nonempty identity for the physical store, including the backend identity. |
| `OrderedInbox` | `OrderedInbox` returns an `IFencedInboxStore` advertising `durable`, `multi-writer` and `ordered-outputs`. Readers must never miss an output behind an issued cursor. |
| `AdoNet` | `RegisterAdoNetDriver` registers the driver and returns its provider invariant name. |
| `Hosted` | `ValidateHosted` checks configuration and `OpenHosted` supplies account, history and organization stores. Declare both hosted memory names. |

When the actor backend declares distributed turns or a shared registry,
deferred mode requires shared task storage,
and signed role tasks require a shared signature ledger. Conservation additionally
requires conditional retirement by generation and incarnation, atomic registry
save checks, and a fenced inbox when a shared registry uses an inbox. A
rendezvous deployment needs a shared registry. Test these guarantees against
your database with multiple writers before deploying.

## Hosted accounts

Set `Hosted` to `new HostedStorageDefaults("example_kv", "example_log")`
and enable every flag above except the optional `AdoNet`. The same package
must export the actor, inbox, reminder and thread providers under the storage
name, plus both named memory providers. The server validates the package
during registration. Use `StorageCapabilities.RequireHosted(name, exports)`
to check the declaration in provider tests.

The host binds private memory and unconfigured memory to the declared defaults.
Only these memory exports receive the database options. The allowlist
`AORG_HOSTED_PLUGIN_EXPORTS` controls tenant choices separately. Preserve the
host's scope and store names, use the supplied sealer for protected values
and keep owners and deployment incarnations separate. The account store's
registry must implement `ISharedOrgRegistryStore`. Its task store must refer
to the same pending decisions as `Tasks`.
