# Server plugin SDK

A trusted .NET plugin registers factories when the server loads its package. The server compares the resulting exports with the manifest before using the factories. Anyone who can install a plugin can execute code with the server's permissions. Keep installation under operator control.

## Start with a memory plugin

Use .NET 10. From the Auto-Org checkout, generate a project using the release that matches your server. The template includes a volatile key-value store and a small executable test project.

```bash
version=$(aorg-server --version | awk '{print $2}')
dotnet new install "AutoOrg.Plugin.Templates@$version"
dotnet new autoorg-plugin -n Board --runtime-version "$version" -o Board
dotnet run --project Board/Conformance
```

The tests check declared exports, invalid configuration, writes and isolation between two hosts. Adapt them to your backend's durability and ownership rules. For a provider that owns resources, also exercise startup failure and shutdown.

Build and test an archive in an isolated plugin directory. Change the package ID, export and entry type together when renaming the example.

```bash
python3 scripts/package_server_plugin.py Board/Board.csproj \
  --id board --version 1.0.0 --entry-type Board.Plugin --export memory:sample_kv
archive=dist-release/aorg-plugin-board-1.0.0.zip
root=$(mktemp -d)
aorg-server plugin install "$archive" --sha256 "$(sha256sum "$archive" | cut -d' ' -f1)" --plugin-dir "$root"
aorg-server plugin verify --all --plugin-dir "$root"
```

The local checksum here is for your own build. When installing anyone else's package, obtain a trusted digest independently. Verification executes registration and checks the declared exports. Test a live binding separately to check connectivity, authorization and persistence.

## Choose a registration interface

| Entry type | NuGet package | Use for |
| --- | --- | --- |
| `IPlugin<IRuntimeRegistrar>` | `AutoOrg.Runtime` | Memory, files, sandbox, actor, thread, inbox and reminder stores |
| `IPlugin<IServerRegistrar>` | `AutoOrg.Plugin.Abstractions` | Runtime capabilities plus model, messaging and control-plane storage |
| `IOrgModelDriverFactory` | `AutoOrg.Runtime.Maf` | A model-only package |

Both registrar interfaces include `RegisterLifecycle`. Register factories synchronously, and acquire shared resources during `IPluginLifecycle.StartAsync`. Release them in `StopAsync`, including resources from partially completed startup. Keep per-organization state in the factory results. See [server deployment and lifecycle](../server#distributing-trusted-messaging-plugins).

Existing `IRuntimePlugin`, `IAutoOrgPlugin` and messaging discovery entry points continue to work. For new plugins, choose one entry point. A runtime-only project can avoid all model framework dependencies.

## Compatibility

`AutoOrg.Plugin.Sdk` supplies `IPlugin<TRegistrar>`, `IPluginRegistrar` and `IPluginLifecycle` transitively. It has its own package version and no AutoOrg dependencies. SDK 1.x keeps assembly version 1.0.0.0. Changes to this package need a new SDK package version. CI checks the registration signatures and builds a plugin using only the packed NuGet artifacts.

The registrar interfaces reference domain types from the runtime and server packages. Match those package versions to the server and test the resulting archive with each supported release. Manifest contract version 1 describes package loading. It cannot guarantee compatibility of every domain type.
