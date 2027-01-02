# Server plugin SDK

A trusted .NET plugin registers factories when the server loads its package. The server compares the resulting exports with the manifest before using the factories. Anyone who can install a plugin can execute code with the server's permissions. Keep installation under operator control.

Use this guide when `aorg-server` loads your package. If your application
constructs the engine itself, see [embedded .NET registration](/sdk/dotnet-extensibility#choose-how-to-register-a-provider).
For installation errors, see [plugin troubleshooting](/server#troubleshoot-a-server-plugin).

Use the [testing and compatibility guide](/sdk/plugin-testing) to declare supported host versions and run provider contracts. See [storage capabilities](/sdk/storage-plugins) and [model connections](/sdk/plugin-model-auth) for host-specific requirements.
For deployment, [pin your packages](/sdk/plugin-lockfiles), [verify the bindings](/server#check-a-deployment-before-startup) and [monitor plugin health](/server#monitor-server-plugins).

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

## Package a model provider

The standard server already bundles GitHub Copilot. To use it, follow the
[Copilot configuration guide](/copilot#configure-credentials-and-a-model).
To see how a model plugin works, build that same provider from source and
load it into a server with no bundled packages. This exercise needs no token.

### Follow the factory

Open [GitHubCopilotDriverFactory](https://github.com/danielgerlag/auto-org/blob/main/src/maf/AutoOrg.Runtime.GitHubCopilot/GitHubCopilotModelDriver.cs).
A model-only package can name this public factory directly as its entry type.
The loader calls `RegisterModel` for it. The factory implements
`IModelKeyConnectionProvider`, which adds an owner connection form to the
basic `IOrgModelDriverFactory` contract.

```csharp
public sealed class GitHubCopilotDriverFactory : IModelKeyConnectionProvider
{
    public ModelKeyForm KeyForm => new("GitHub Copilot", "claude-haiku-5.5", KeyLabel: "GitHub token",
        Description: "Uses your Copilot plan. Needs a GitHub token that is allowed to make Copilot requests. Copilot can’t run judges.",
        Button: "Connect Copilot");
    public string DefaultEndpoint => GitHubCopilotProviders.DefaultEndpoint;
    public IOrgModelDriver Create(OrgRuntimeConfig config, HttpClient outbound) => new GitHubCopilotChatDriver(config, outbound);
    public HttpRequestMessage Probe(string endpoint, bool defaultService)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"{endpoint}/models");
        request.Headers.Add("Copilot-Integration-Id", GitHubCopilotProviders.DefaultIntegrationId);
        return request;
    }

    public string Name => GitHubCopilotProviders.Name;
    public IOrgModelDriver Create(OrgRuntimeConfig config) => new GitHubCopilotChatDriver(config);
}
```

The two `Create` overloads let the same driver run in an embedded app and on a
hosted server. In hosted mode, pass the supplied HTTP client through to
your transport so the host can enforce its outbound policy. The factory's
`KeyForm` supplies the label and default agent model. It omits a judge
model because this driver only runs agents. Its `Probe` builds a request to
`/models` with the integration header. The host adds the bearer token and
checks the response before saving the connection.

### Build and verify the package

Run these commands from the repository root with Bash, the .NET 10 SDK, Python 3
and `sha256sum`. The temporary directory keeps the test server and plugin
separate from your installation.

```bash
set -euo pipefail
work=$(mktemp -d)
dotnet publish src/maf/AutoOrg.Server -c Release -p:BundleServerPlugins=false -o "$work/server"
version=$(dotnet "$work/server/aorg-server.dll" --version | awk '{print $2}')
python3 scripts/package_server_plugin.py \
  src/maf/AutoOrg.Runtime.GitHubCopilot/AutoOrg.Runtime.GitHubCopilot.csproj \
  --id github-copilot --version "$version" --output "$work" \
  --entry-type AutoOrg.Runtime.GitHubCopilot.GitHubCopilotDriverFactory \
  --export model:github_copilot

archive="$work/aorg-plugin-github-copilot-$version.zip"
dotnet "$work/server/aorg-server.dll" plugin install "$archive" \
  --sha256 "$(sha256sum "$archive" | cut -d' ' -f1)" --plugin-dir "$work/plugins"
dotnet "$work/server/aorg-server.dll" plugin verify --all --plugin-dir "$work/plugins"
```

Look for `Verified model:github_copilot (github-copilot)`. The server has
loaded the factory and matched its registration to the manifest. Verification
doesn't contact GitHub or check a token.

| Where you use the name | Value | What it identifies |
| --- | --- | --- |
| `--id` and `plugin remove` | `github-copilot` | The installed package |
| `--export` and hosted allowlist | `model:github_copilot` | The capability the package provides |
| Factory `Name` and tier `provider` | `github_copilot` | The driver selected by a binding |

For your own provider, give the factory a unique name, use it after
`model:` in the export and set `--entry-type` to the factory's fully
qualified class name. Implement `IOrgModelDriver` for your service and
[follow the host's retry and tool rules](/sdk/dotnet-extensibility#writing-a-model-driver).
For an interactive key form, the driver must support metered plain chat
without built-in tools and read `api_key` and `endpoint` from its provider
settings. A hosted administrator must also include the export in
[`AORG_HOSTED_PLUGIN_EXPORTS`](/server#choosing-plugins-for-each-host).

## Compatibility

`AutoOrg.Plugin.Sdk` supplies `IPlugin<TRegistrar>`, `IPluginRegistrar` and `IPluginLifecycle` transitively. It has its own package version and no AutoOrg dependencies. SDK 1.x keeps assembly version 1.0.0.0. Changes to this package need a new SDK package version. CI checks the registration signatures and builds a plugin using only the packed NuGet artifacts.

The registrar interfaces reference domain types from the runtime and server packages. Match those package versions to the server and test the resulting archive with each supported release. Manifest contract version 1 describes package loading. It cannot guarantee compatibility of every domain type.

For version limits, previous-release fixtures and reusable provider tests, see [Testing and compatibility](/sdk/plugin-testing).
