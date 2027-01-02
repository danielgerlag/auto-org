# Plugin testing and compatibility

## Binary compatibility policy

A schema 2 archive declares manifest contract 1. Existing archives without host limits keep their original behavior. The SDK's package version follows its public API. SDK 1.x keeps assembly version 1.0.0.0 and preserves its published signatures, including the registration and lifecycle methods. Add optional interfaces for new features. Removing a member or adding a required interface method requires a major contract change.

Provider APIs also use domain types from AutoOrg.Core, AutoOrg.Runtime, AutoOrg.Runtime.Maf and AutoOrg.Plugin.Abstractions. CI compares all five shared assemblies against the [first typed SDK revision](https://github.com/danielgerlag/auto-org/commit/7487731538281c868b1982c06b322708148b06c8) with .NET package validation. It also builds the memory and S3 plugins with their original sources, projects and packaging script from [v0.1.0-preview.14](https://github.com/danielgerlag/auto-org/releases/tag/v0.1.0-preview.14). The current server installs and registers those binaries unchanged. To repeat this check locally with both commits in your Git history, run:

```bash
dotnet build AutoOrg.slnx -c Release
bash scripts/check_plugin_compatibility.sh
```

These checks cover binary signatures and registration. Test your own vendor libraries, configuration, persistent data and behavior on every server version you support. A plugin using a newly added interface needs a server release that includes it.

## Declare compatible server versions

Pass `--min-host-version` and/or `--max-host-version` to `scripts/package_server_plugin.py` when your package needs a particular server range. The following example accepts hosts from 1.2.0-preview.9 inclusive up to 2.0.0 exclusive. SemVer orders 1.2.0-preview.10 after 1.2.0-preview.9 and before 1.2.0. Build metadata has no effect. To exclude all prereleases of 2.0.0, set the upper bound to 2.0.0-0.

```json
{
  "minHostVersion": "1.2.0-preview.9",
  "maxHostVersion": "2.0.0"
}
```

Omit an unbounded side. Use three numeric components in the range 0–2147483647 without a leading v. Installation and catalog parsing reject malformed, empty or incompatible ranges before the loader opens any plugin assemblies. This also applies to unselected installed packages. Remove an incompatible package or switch plugin directories before upgrading. Older servers that enforce strict schema 2 and predate these fields reject archives containing them.

## Run conformance checks

Add `AutoOrg.Plugin.Testing` to a .NET 10 **test project** at the same version as your runtime. Keep the test dependency out of the plugin project. The checks throw on failure and work with any test runner. The following example uses the [SDK template](/sdk/server-plugins) after generating a plugin named Board.

```csharp
using AutoOrg.Core;
using AutoOrg.Plugin.Abstractions;
using AutoOrg.Plugin.Testing;
using AutoOrg.Runtime;

await PluginChecks.HostsAsync(() => new Board.Plugin(), ["memory:sample_kv"], (a, b) =>
{
    static IMemoryStoreBackend Open(ServerProviders host, string? path = null) =>
        MemoryBackendFactory.Create("board", MemoryKind.Kv, new("sample_kv", path), ".", null, host);

    ProviderChecks.KeyValue(Open(a), Open(b));
    PluginChecks.Rejects<OrgBindingsValidationException>(() => Open(a, "unexpected"));
    return Task.CompletedTask;
});
```

`HostsAsync` registers two new typed plugins, checks their exports, rejects shared lifecycle objects, starts each registered resource and stops them in reverse order even after a failure. Provide separate temporary directories, database scopes or test accounts for each host. Direct provider probes work with both typed and legacy registrations.

| ProviderChecks method | Behavior exercised |
| --- | --- |
| KeyValue | Read after write, isolation and overwrite |
| ActorAsync | Turn commit, processed message persistence and key isolation |
| ThreadAsync | Session round trip, agent isolation and deletion |
| FileAsync | Byte round trip, checksum, scope isolation and deletion |
| InboxAsync | Initial admission, duplicate detection and scope isolation |
| ReminderAsync | Schedule, list and cancel |
| SandboxAsync | Lease identity, workspace write/read and destruction |
| ModelAsync | Factory identity, configuration validation and driver disposal |
| MessagingAsync | Binding validation, confirmed send and provider disposal |
| Storage | Hosted export requirements and transient/permanent error classification |

Use disposable fixtures. These checks can write data, send a real broker message or allocate a sandbox. Actor, inbox and KV probes leave test data in the supplied stores. Dispose any instances you supply and reset your test resources after each run. For smoke tests without external services, see the [repository examples](https://github.com/danielgerlag/auto-org/blob/main/tests/AutoOrg.Tests/PluginConformanceTests.cs).
