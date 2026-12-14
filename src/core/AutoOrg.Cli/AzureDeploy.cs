using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace AutoOrg.Cli;

public static class AzureDeploy
{
    public const string DefaultImage = "ghcr.io/danielgerlag/aorg-server:latest";
    public const string DefaultResourceGroup = "auto-org-rg";
    public const string DefaultAppName = "auto-org";
    public const string DefaultLocation = "westus";
    public const string PublishedAcaTemplateUrl =
        "https://raw.githubusercontent.com/danielgerlag/auto-org/main/infra/azure/aca/azuredeploy.json";
    public const string PublishedVmTemplateUrl =
        "https://raw.githubusercontent.com/danielgerlag/auto-org/main/infra/azure/vm/azuredeploy.json";
    public const string CognitiveServicesUserRoleId = "a97b65f3-24c7-4388-baec-2e87135dc908";

    private static readonly HashSet<string> SecretParameterNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "postgresAdminPassword",
        "adminApiKey",
        "openRouterApiKey"
    };

    public const string Usage =
        """
        aorg deploy azure [spec.aorg|bundle.orgir.json] [options]
          Create or update the Azure Container Apps + PostgreSQL 16 stack from infra/azure/aca/azuredeploy.json
          and print the HTTPS app, UI, and OpenAPI docs URLs.

        aorg deploy azure --destroy [options]
        aorg undeploy azure [options]
          Delete the resource group created by `aorg deploy azure`.

        Options:
          -g, --resource-group <name>    Azure resource group (default auto-org-rg)
          --name <name>                  App / deployment base name (default auto-org)
          -l, --location <region>        Azure region (default AZURE_LOCATION or westus)
          --subscription <id>            Azure subscription ID (else AZURE_SUBSCRIPTION_ID or az login default)
          --template <path|url>          ARM template JSON file or URL (default embedded ACA template)
          --image <uri>                  aorg-server image (default ghcr.io/danielgerlag/aorg-server:latest)
          --mode <api|appliance>         Server mode: api control plane (default when no spec/bundle) or appliance
          --proof-policy <policy>        Optional AORG_PROOF_POLICY override: dev or strict_formal
          --mock-tools                   Enable AORG_MOCK_TOOLS=true (default false)
          --model-provider <name>        none, foundry, or openrouter (default none)
          --model-id <id>                Foundry deployment name or OpenRouter model slug
          --judge-model-id <id>          Optional separate judge model/deployment (e.g. Decision-1.1)
          --judge-mode <mode>            calibrated_logprobs, native_decisions, or constrained_token
          --foundry-endpoint <url>       Microsoft Foundry endpoint (else FOUNDRY_ENDPOINT)
          --foundry-resource-id <id>     Optional Foundry ARM resource ID to grant Managed Identity RBAC automatically
          --openrouter-api-key <key>     Else OPENROUTER_API_KEY. Printed as ***
          --storage-account <name>       Storage account for uploaded bundles (default auto-generated per RG)
          --allowed-cidr <cidr>          Required client IPv4 CIDR for ACA ingress (default: caller public IPv4 /32)
          --admin-api-key <key>          Admin API key (auto-generated if omitted). Printed as ***
          --postgres-password <pass>     PostgreSQL password (auto-generated if omitted). Printed as ***
          --parameter key=value          Extra ARM template parameter. Repeatable
          --tag key=value                Resource group tag. Repeatable (default project=auto-org)
          --dry-run                      Run ARM What-If preview without uploading bundles or modifying resources
          --destroy                      Delete the resource group

        Credentials use Azure.Identity DefaultAzureCredential (az login, Managed Identity, or service principal env vars).
        """;

    public static bool IsSecretParameter(string name) => SecretParameterNames.Contains(name);

    public static string ReadEmbeddedTemplate()
    {
        var asm = typeof(AzureDeploy).Assembly;
        using var stream = asm.GetManifestResourceStream("azuredeploy.json")
            ?? throw new InvalidOperationException("Embedded Azure template azuredeploy.json was not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static string DefaultStorageAccountName(string subscriptionId, string resourceGroup)
    {
        var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{subscriptionId}:{resourceGroup}")))
            .ToLowerInvariant();
        return $"aorgdep{hash[..16]}";
    }

    public static string OrgBlobName(string appName, byte[] body)
    {
        var hash = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        return $"{appName}/org-{hash}.orgir.json";
    }

    public static string GenerateAlphanumericSecret(int length)
    {
        const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        var bytes = RandomNumberGenerator.GetBytes(length);
        var result = new char[length];
        for (int i = 0; i < length; i++)
            result[i] = chars[bytes[i] % chars.Length];
        return new string(result);
    }

    public static bool IsValidIpv4Cidr(string? cidr)
    {
        if (string.IsNullOrWhiteSpace(cidr)) return false;
        var parts = cidr.Trim().Split('/');
        if (parts.Length != 2) return false;
        if (!IPAddress.TryParse(parts[0], out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;
        return int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)
               && prefix >= 0 && prefix <= 32;
    }

    public static string? ResolveSubscriptionId(string? flag, string? envSub, string? azureProfilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(flag)) return flag.Trim();
        if (!string.IsNullOrWhiteSpace(envSub)) return envSub.Trim();

        var profile = azureProfilePath
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".azure", "azureProfile.json");
        if (!File.Exists(profile)) return null;
        try
        {
            var raw = File.ReadAllText(profile).TrimStart('\uFEFF');
            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("subscriptions", out var subs) || subs.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var sub in subs.EnumerateArray())
            {
                if (sub.TryGetProperty("isDefault", out var def) && def.ValueKind == JsonValueKind.True
                    && sub.TryGetProperty("id", out var idEl))
                {
                    return idEl.GetString()?.Trim();
                }
            }
        }
        catch { /* ignore unreadable az profile */ }
        return null;
    }

    public static AzureDeployParseResult Parse(string[] args, bool forceDestroy)
    {
        int start = 0;
        if (args.Length > 0 && args[0].Equals("azure", StringComparison.OrdinalIgnoreCase))
            start = 1;

        string? orgPath = null;
        string resourceGroup = DefaultResourceGroup;
        string appName = DefaultAppName;
        string? location = null;
        string? subscription = null;
        string? template = null;
        string image = DefaultImage;
        string? serverMode = null;
        string? proofPolicy = null;
        bool mockTools = false;
        string modelProvider = "none";
        string? modelId = null;
        string? judgeModelId = null;
        string? judgeMode = null;
        string? foundryEndpoint = null;
        string? foundryResourceId = null;
        string? openRouterApiKey = null;
        string? storageAccount = null;
        string? allowedCidr = null;
        string? adminApiKey = null;
        string? postgresPassword = null;
        bool dryRun = false;
        bool destroy = forceDestroy;
        var extraParams = new Dictionary<string, string>(StringComparer.Ordinal);
        var tags = new Dictionary<string, string>(StringComparer.Ordinal) { ["project"] = "auto-org" };

        for (int i = start; i < args.Length; i++)
        {
            var a = args[i];
            if (a is "-h" or "--help")
                return new AzureDeployParseResult.Help();

            string? NextVal(string flag) => i + 1 < args.Length ? args[++i] : null;

            switch (a)
            {
                case "-g":
                case "--resource-group":
                    resourceGroup = NextVal(a) ?? "";
                    if (string.IsNullOrWhiteSpace(resourceGroup)) return new AzureDeployParseResult.Error($"Missing value for '{a}'.");
                    break;
                case "--name":
                    appName = NextVal(a) ?? "";
                    if (string.IsNullOrWhiteSpace(appName)) return new AzureDeployParseResult.Error("Missing value for '--name'.");
                    break;
                case "-l":
                case "--location":
                    location = NextVal(a);
                    if (string.IsNullOrWhiteSpace(location)) return new AzureDeployParseResult.Error($"Missing value for '{a}'.");
                    break;
                case "--subscription":
                    subscription = NextVal(a);
                    if (string.IsNullOrWhiteSpace(subscription)) return new AzureDeployParseResult.Error("Missing value for '--subscription'.");
                    break;
                case "--template":
                    template = NextVal(a);
                    if (string.IsNullOrWhiteSpace(template)) return new AzureDeployParseResult.Error("Missing value for '--template'.");
                    break;
                case "--image":
                    image = NextVal(a) ?? "";
                    if (string.IsNullOrWhiteSpace(image)) return new AzureDeployParseResult.Error("Missing value for '--image'.");
                    break;
                case "--mode":
                    serverMode = (NextVal(a) ?? "").ToLowerInvariant();
                    if (serverMode is not ("appliance" or "api"))
                        return new AzureDeployParseResult.Error($"Invalid --mode '{serverMode}'. Expected 'appliance' or 'api'.");
                    break;
                case "--proof-policy":
                    var rawPolicy = (NextVal(a) ?? "").ToLowerInvariant().Replace('-', '_');
                    if (rawPolicy is not ("dev" or "strict_formal"))
                        return new AzureDeployParseResult.Error($"Invalid --proof-policy '{rawPolicy}'. Expected 'dev' or 'strict_formal'.");
                    proofPolicy = rawPolicy;
                    break;
                case "--mock-tools":
                    mockTools = true;
                    break;
                case "--model-provider":
                    modelProvider = (NextVal(a) ?? "").ToLowerInvariant();
                    if (modelProvider is not ("none" or "foundry" or "openrouter"))
                        return new AzureDeployParseResult.Error($"Invalid --model-provider '{modelProvider}'. Expected 'none', 'foundry', or 'openrouter'.");
                    break;
                case "--model-id":
                    modelId = NextVal(a);
                    if (string.IsNullOrWhiteSpace(modelId)) return new AzureDeployParseResult.Error("Missing value for '--model-id'.");
                    break;
                case "--judge-model-id":
                    judgeModelId = NextVal(a);
                    if (string.IsNullOrWhiteSpace(judgeModelId)) return new AzureDeployParseResult.Error("Missing value for '--judge-model-id'.");
                    break;
                case "--judge-mode":
                    judgeMode = (NextVal(a) ?? "").ToLowerInvariant();
                    if (judgeMode is not ("calibrated_logprobs" or "native_decisions" or "constrained_token"))
                        return new AzureDeployParseResult.Error($"Invalid --judge-mode '{judgeMode}'.");
                    break;
                case "--foundry-endpoint":
                    foundryEndpoint = NextVal(a);
                    if (string.IsNullOrWhiteSpace(foundryEndpoint)) return new AzureDeployParseResult.Error("Missing value for '--foundry-endpoint'.");
                    break;
                case "--foundry-resource-id":
                    foundryResourceId = NextVal(a);
                    if (string.IsNullOrWhiteSpace(foundryResourceId)) return new AzureDeployParseResult.Error("Missing value for '--foundry-resource-id'.");
                    break;
                case "--openrouter-api-key":
                    openRouterApiKey = NextVal(a);
                    if (string.IsNullOrWhiteSpace(openRouterApiKey)) return new AzureDeployParseResult.Error("Missing value for '--openrouter-api-key'.");
                    break;
                case "--storage-account":
                    storageAccount = NextVal(a);
                    if (string.IsNullOrWhiteSpace(storageAccount)) return new AzureDeployParseResult.Error("Missing value for '--storage-account'.");
                    break;
                case "--allowed-cidr":
                    allowedCidr = NextVal(a);
                    if (!IsValidIpv4Cidr(allowedCidr))
                        return new AzureDeployParseResult.Error($"Invalid --allowed-cidr '{allowedCidr}'. Expected an IPv4 CIDR like 203.0.113.10/32.");
                    break;
                case "--admin-api-key":
                    adminApiKey = NextVal(a);
                    if (string.IsNullOrWhiteSpace(adminApiKey) || adminApiKey.Length < 16)
                        return new AzureDeployParseResult.Error("--admin-api-key must be at least 16 characters.");
                    break;
                case "--postgres-password":
                    postgresPassword = NextVal(a);
                    if (string.IsNullOrWhiteSpace(postgresPassword) || postgresPassword.Length < 12)
                        return new AzureDeployParseResult.Error("--postgres-password must be at least 12 characters.");
                    break;
                case "--parameter":
                    var pv = NextVal(a);
                    if (string.IsNullOrWhiteSpace(pv) || !pv.Contains('='))
                        return new AzureDeployParseResult.Error("Expected --parameter Key=Value.");
                    var eq = pv.IndexOf('=');
                    extraParams[pv[..eq].Trim()] = pv[(eq + 1)..];
                    break;
                case "--tag":
                    var tv = NextVal(a);
                    if (string.IsNullOrWhiteSpace(tv) || !tv.Contains('='))
                        return new AzureDeployParseResult.Error("Expected --tag key=value.");
                    var teq = tv.IndexOf('=');
                    tags[tv[..teq].Trim()] = tv[(teq + 1)..];
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--destroy":
                    destroy = true;
                    break;
                default:
                    if (a.StartsWith('-'))
                        return new AzureDeployParseResult.Error($"Unknown option '{a}'. Run `aorg deploy azure --help` for usage.");
                    if (orgPath is not null)
                        return new AzureDeployParseResult.Error($"Unexpected extra argument '{a}'.");
                    orgPath = a;
                    break;
            }
        }

        bool hasOrgUrlParam = extraParams.TryGetValue("orgSourceUrl", out var urlParam) && !string.IsNullOrWhiteSpace(urlParam);
        if (serverMode == "api" && (orgPath is not null || hasOrgUrlParam))
            return new AzureDeployParseResult.Error("Cannot combine --mode api with a spec/bundle path or orgSourceUrl.");
        if (serverMode == "appliance" && orgPath is null && !hasOrgUrlParam)
            return new AzureDeployParseResult.Error("--mode appliance requires a .aorg/.orgir.json path or --parameter orgSourceUrl=<url>.");

        var effectiveMode = serverMode ?? (orgPath is not null || hasOrgUrlParam ? "appliance" : "api");

        return new AzureDeployParseResult.Ok(new AzureDeployOptions(
            OrgPath: orgPath,
            ResourceGroup: resourceGroup,
            AppName: appName,
            Location: location,
            SubscriptionId: subscription,
            Template: template,
            ImageUri: image,
            ServerMode: effectiveMode,
            ProofPolicy: proofPolicy,
            MockTools: mockTools,
            ModelProvider: modelProvider,
            ModelId: modelId,
            JudgeModelId: judgeModelId,
            JudgeMode: judgeMode,
            FoundryEndpoint: foundryEndpoint,
            FoundryResourceId: foundryResourceId,
            OpenRouterApiKey: openRouterApiKey,
            StorageAccount: storageAccount,
            AllowedCidr: allowedCidr,
            AdminApiKey: adminApiKey,
            PostgresPassword: postgresPassword,
            DryRun: dryRun,
            Destroy: destroy,
            ExtraParameters: extraParams,
            Tags: tags));
    }
}

public sealed record AzureDeployOptions(
    string? OrgPath,
    string ResourceGroup,
    string AppName,
    string? Location,
    string? SubscriptionId,
    string? Template,
    string ImageUri,
    string ServerMode,
    string? ProofPolicy,
    bool MockTools,
    string ModelProvider,
    string? ModelId,
    string? JudgeModelId,
    string? JudgeMode,
    string? FoundryEndpoint,
    string? FoundryResourceId,
    string? OpenRouterApiKey,
    string? StorageAccount,
    string? AllowedCidr,
    string? AdminApiKey,
    string? PostgresPassword,
    bool DryRun,
    bool Destroy,
    IReadOnlyDictionary<string, string> ExtraParameters,
    IReadOnlyDictionary<string, string> Tags);

public abstract record AzureDeployParseResult
{
    public sealed record Help : AzureDeployParseResult;
    public sealed record Error(string Message) : AzureDeployParseResult;
    public sealed record Ok(AzureDeployOptions Options) : AzureDeployParseResult;
}
