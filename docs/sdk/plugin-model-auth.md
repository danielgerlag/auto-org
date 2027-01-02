# Model connection settings and authentication

Implement `IModelConfiguredConnectionProvider` in `AutoOrg.Runtime.Maf` when
your provider needs a named API key header or additional public settings.
Existing `IModelKeyConnectionProvider` implementations keep the bearer key
flow. OpenRouter keeps its separate browser sign-in.

## Add a region and deployment selector

Suppose a gateway expects an `x-api-key` header and serves several deployments.
In your [model factory](/sdk/server-plugins#package-a-model-provider), implement
`IModelConfiguredConnectionProvider` and supply these members alongside the
two existing driver creation methods.

```csharp
public string Name => "regional";
public string DefaultEndpoint => "https://gateway.example.com";
public ModelKeyForm KeyForm => new("Regional gateway", "chat-small");
public ModelKeyHeader KeyHeader => ModelKeyHeader.XApiKey;
public IReadOnlyList<ModelConnectionSetting> Settings =>
[
    new("region", "Region", ["east", "west"]),
    new("deployment", "Deployment", ["main", "backup"])
];

public HttpRequestMessage Probe(string endpoint, bool defaultService)
    => new(HttpMethod.Get, $"{endpoint}/models");

public HttpRequestMessage Probe(string endpoint, IReadOnlyDictionary<string, string> settings)
    => new(HttpMethod.Get, $"{endpoint}/{settings["region"]}/{settings["deployment"]}/models");
```

Register the export `model:regional`. In hosted mode the administrator must
also enable it in `AORG_HOSTED_PLUGIN_EXPORTS`. On the connections page, an
owner selecting **west** and **main** and entering their key causes a probe
to `https://gateway.example.com/west/main/models`. The host checks the
origin, applies the selected key header and sends the request with its
outbound policy. The connection is saved only after a successful response
and any required live change approval.

| `ModelKeyHeader` | Probe header |
| --- | --- |
| `Bearer` | `Authorization` with the Bearer scheme |
| `ApiKey` | `api-key` |
| `XApiKey` | `x-api-key` |
| `SubscriptionKey` | `Ocp-Apim-Subscription-Key` |

The settings overload is optional. Its default calls the original
`Probe(endpoint, true)`. Keep probe URLs on the registered origin. Leave
authentication to the host during the probe.

## Use the connection in the driver

For this example the driver receives `region=west`, `deployment=main`, the
registered `endpoint` and the owner's `api_key` in its `regional` provider
section. The driver applies the same key header when making model requests.
Use the host-supplied client in hosted mode. Implement metered plain chat
without built-in tools. An organization's own provider section replaces
the entire connection, so it must supply its own credentials and settings.
Validate that section in your driver as well.

The connections page and `connect_model` expose selector labels and all
choices. Use only **public** values. Keep names unique, starting with a
lowercase ASCII letter and containing only lowercase ASCII letters, digits
and underscores. The names `api_key`, `endpoint` and `base_url` are reserved.
Each setting needs one of its declared choices. Unexpected settings are
rejected. Changes to selected values affect live approval checks. If a
plugin update changes the header or removes a selected choice, reconnect
before using the stored key.

The host stores the key in its secret vault. This contract supports one
owner-supplied key. It does not grant access to the host's cloud identity.
