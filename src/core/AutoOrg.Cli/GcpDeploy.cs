using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoOrg.Core;

namespace AutoOrg.Cli;

public static class GcpDeploy
{
    public const string DefaultStack = "auto-org";
    public const string DefaultRegion = "us-central1";
    public const string ModuleResourcePrefix = "gcp-terraform/";
    public const string VarsFileName = "aorg.tfvars.json";

    public const string Usage =
        """
        aorg deploy gcp [spec.aorg|bundle.orgir.json] [options]
          Create or update the Google Cloud stack (infra/gcp/terraform) with Terraform and print the app URL.
          Cloud Run (default) or a managed instance group of VMs, Cloud SQL for PostgreSQL 16 on a private
          IP, Secret Manager, and a global external Application Load Balancer with a Cloud Armor allowlist.

        aorg deploy gcp --destroy [options]
        aorg undeploy gcp [options]
          Run terraform destroy for that stack and delete its saved variables.

        Options:
          --stack <name>                 Stack name: the resource name prefix and the state prefix (default auto-org)
          --project <id>                 Project. Else GOOGLE_CLOUD_PROJECT, CLOUDSDK_CORE_PROJECT, or the
                                         service account project in the application default credentials
          --region <region>              Else GOOGLE_CLOUD_REGION, CLOUDSDK_COMPUTE_REGION, or us-central1
          --platform <cloudrun|compute>  cloudrun: one Cloud Run service (default). compute: Container-Optimized OS VMs
          --image <uri>                  aorg-server image (default ghcr.io/danielgerlag/aorg-server:latest)
          --instance-count <n>           Cloud Run minimum instances, or the VM count
          --cpu <vcpu>                   Cloud Run container vCPU limit: 1, 2, 4, 6, or 8 (default 1, cloudrun only)
          --memory <size>                Cloud Run container memory limit, e.g. 512Mi, 1Gi, 4Gi (default 1Gi, cloudrun only)
          --concurrency <n>              Cloud Run max concurrent requests per instance, 1-1000 (default 250, cloudrun only)
          --db-max-pool-size <n>         Max PostgreSQL pool size per instance: 0 (auto) or 4-200 (default 0)
          --mock-tools                   Enable AORG_MOCK_TOOLS=true (default false; use --no-mock-tools to disable)
          --orleans-provider <name>      none, postgres, or redis. postgres and redis need --platform compute
          --server-mode <name>           api (default when no spec/bundle) or appliance
          --model-provider <name>        none, foundry, or vertex (default none)
          --model-id <id>                Foundry deployment or Vertex AI model id
          --vertex-location <location>   Vertex AI location when --model-provider is vertex (default global)
          --foundry-endpoint <url>       Foundry endpoint. Else FOUNDRY_ENDPOINT
          --azure-tenant-id <id>         Else AZURE_TENANT_ID
          --azure-client-id <id>         Else AZURE_CLIENT_ID
          --azure-client-secret <secret> Else AZURE_CLIENT_SECRET. Passed to Terraform in the environment, printed as ***
          --vertex-api-key <key>         Vertex AI API key, stored in Secret Manager and set as VERTEX_API_KEY
          --bedrock-api-key <key>        Amazon Bedrock API key, stored in Secret Manager and set as
                                         AWS_BEARER_TOKEN_BEDROCK. Model keys are never read from your environment
                                         or saved with the stack variables, so pass them on every deploy that
                                         should keep them. Printed as ***
          --files-bucket <name>          Optional Cloud Storage bucket for [files] (backend = "gcs"), e.g. cross-node
                                         sandbox workspace archives. Grants the runtime service account object access
          --sandbox-backend <name>       Optional sandbox backend: none, e2b, daytona, k8s_agent_sandbox, or local_dir
          --sandbox-api-url <url>        Optional sandbox API endpoint (api_url or api_endpoint)
          --sandbox-api-key <key>        Optional sandbox API key or Kubernetes bearer token. Passed via Terraform
                                         environment only (never saved), stored in Secret Manager as <name>-sandbox-api-key,
                                         and printed as ***
          --sandbox-workspace-archive <mode>  Workspace archive mode: none or filestore (requires --files-bucket)
          --sandbox-k8s-namespace <ns>   Optional Kubernetes namespace for k8s_agent_sandbox
          --sandbox-k8s-template <name>  Optional SandboxTemplate name for k8s_agent_sandbox
          --allowed-cidr <cidr>          Client IPv4 CIDR that Cloud Armor admits. Required by the stack.
                                         On create, the default is this machine's public IPv4 /32 when four checks agree.
                                         On update, omit it to keep the previous value.
          --domain <name>                DNS name for a Google-managed certificate and HTTPS on 443
          --state-bucket <name>          Bucket for Terraform state and saved variables. Default <project>-aorg-tfstate
          --module <dir>                 Terraform module directory. Default is the module embedded in this CLI
          --terraform <path>             Terraform binary (default terraform on PATH)
          --var key=value                Extra Terraform variable. Repeatable. Values are strings, numbers, or true/false
          --label key=value              Resource label. Repeatable. Default is project=auto-org
          --dry-run                      Run terraform plan. Nothing is created except the state bucket
          --destroy                      Destroy the stack

        A .aorg path is verified with aorg build and deployed as a .orgir.json bundle (appliance mode).
        With no path, the stack runs the multi-org control plane (api mode). Variables from the last deploy
        are saved next to the state and reused, so an update only needs the flags that change. admin_api_key
        does not authenticate POST /v1/ingress, so the stack requires allowed_cidr and does not default it
        to 0.0.0.0/0. Credentials are the application default credentials that Terraform also uses.
        """;

    internal const string OrleansApiMessage = "--server-mode api does not support an Orleans provider. Use --orleans-provider none; the control plane scales across instances through PostgreSQL.";

    private static readonly HashSet<string> NumberVars = new(StringComparer.Ordinal)
    {
        "instance_count", "max_instance_count", "cloudrun_concurrency", "db_max_pool_size", "redis_memory_size_gb", "lb_timeout_sec"
    };

    private static readonly HashSet<string> BoolVars = new(StringComparer.Ordinal)
    {
        "load_balancer", "db_deletion_protection", "enable_admin_port", "mock_tools"
    };

    private static readonly HashSet<string> AllowedCloudRunCpus = new(StringComparer.Ordinal)
    {
        "1", "2", "4", "6", "8"
    };

    public static string DefaultStateBucket(string project)
    {
        var name = $"{project}-aorg-tfstate".ToLowerInvariant();
        if (name.Length > 63)
            name = name[..63].TrimEnd('-', '.', '_');
        return name;
    }

    public static string VarsObjectKey(string stack) => $"{stack}/{VarsFileName}";

    /// <summary>
    /// Computes a stable, type-preserving content hash for an org bundle, independent of certificate
    /// <c>issuedAt</c>. Hashes the actual <c>ir</c> element via <see cref="CanonicalJson"/> (preserving numeric
    /// types such as <c>0</c> vs <c>0.0</c> and never trusting an unverified <c>certificate.irSha256</c>),
    /// incorporates <c>attestation.envelope</c> when DSSE-signed, and falls back to raw byte SHA-256.
    /// </summary>
    internal static string OrgContentSha256(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && TryGetPropertyIgnoreCase(doc.RootElement, "ir", out var ir)
                && ir.ValueKind == JsonValueKind.Object)
            {
                var irHash = CanonicalJson.Sha256(ir);
                if (TryGetPropertyIgnoreCase(doc.RootElement, "attestation", out var attestation)
                    && attestation.ValueKind == JsonValueKind.Object
                    && TryGetPropertyIgnoreCase(attestation, "envelope", out var envelope)
                    && envelope.ValueKind != JsonValueKind.Null
                    && envelope.ValueKind != JsonValueKind.Undefined)
                {
                    var envHash = CanonicalJson.Sha256(envelope);
                    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{irHash}\n{envHash}"))).ToLowerInvariant();
                }
                return irHash;
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
        }

        return Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
            return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    public static string? ResolveProject(string? flag, string? googleCloudProject, string? cloudSdkProject, string? credentialProject)
    {
        foreach (var candidate in new[] { flag, googleCloudProject, cloudSdkProject, credentialProject })
        {
            if (!string.IsNullOrWhiteSpace(candidate))
                return candidate.Trim();
        }
        return null;
    }

    public static string ResolveRegion(string? flag, string? googleCloudRegion, string? cloudSdkRegion)
    {
        foreach (var candidate in new[] { flag, googleCloudRegion, cloudSdkRegion })
        {
            if (!string.IsNullOrWhiteSpace(candidate))
                return candidate.Trim();
        }
        return DefaultRegion;
    }

    /// <summary>Terraform variable values parsed from a --var flag: numbers and booleans for the numeric and boolean variables, strings otherwise.</summary>
    public static JsonNode TypedValue(string key, string raw)
    {
        if (NumberVars.Contains(key))
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                throw new ArgumentException($"--var {key} expects a number, got '{raw}'.");
            return number % 1 == 0 ? JsonValue.Create((long)number) : JsonValue.Create(number);
        }
        if (BoolVars.Contains(key))
        {
            if (!bool.TryParse(raw, out var flag))
                throw new ArgumentException($"--var {key} expects true or false, got '{raw}'.");
            return JsonValue.Create(flag);
        }
        if (key is "zones")
            return new JsonArray(raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(z => (JsonNode?)JsonValue.Create(z)).ToArray());
        return JsonValue.Create(raw);
    }

    public static GcpDeployParseResult Parse(IReadOnlyList<string> args, bool forceDestroy)
    {
        if (args.Count == 0 || args[0] is "-h" or "--help" or "help")
            return new GcpDeployParseResult.Help();
        if (!args[0].Equals("gcp", StringComparison.OrdinalIgnoreCase))
            return new GcpDeployParseResult.Error("The deploy target must be gcp. Run `aorg deploy gcp --help`.");

        var destroy = forceDestroy;
        var dryRun = false;
        var stack = DefaultStack;
        string? project = null, region = null, platform = null, image = null, orleansProvider = null, serverMode = null;
        string? modelProvider = null, modelId = null, vertexLocation = null, foundryEndpoint = null, azureTenantId = null, azureClientId = null, azureClientSecret = null;
        string? vertexApiKey = null, bedrockApiKey = null;
        string? filesBucketName = null, sandboxBackend = null, sandboxApiUrl = null, sandboxApiKey = null, sandboxWorkspaceArchive = null, sandboxK8sNamespace = null, sandboxK8sTemplate = null;
        string? cloudRunCpu = null, cloudRunMemory = null;
        string? allowedCidr = null, domain = null, stateBucket = null, module = null, terraform = null, orgPath = null;
        int? instanceCount = null, cloudRunConcurrency = null, dbMaxPoolSize = null;
        bool? mockTools = null;
        var extra = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        var labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["project"] = "auto-org" };
        var labelsSet = false;

        try
        {
            for (var i = 1; i < args.Count; i++)
            {
                var arg = args[i];
                string Next(string flag)
                {
                    if (i + 1 >= args.Count)
                        throw new ArgumentException($"Missing value for {flag}.");
                    return args[++i];
                }

                switch (arg)
                {
                    case "--destroy": destroy = true; break;
                    case "--dry-run": dryRun = true; break;
                    case "--stack": stack = Next(arg); break;
                    case "--project": project = Next(arg); break;
                    case "--region": region = Next(arg); break;
                    case "--platform": platform = Next(arg).ToLowerInvariant(); break;
                    case "--image": image = Next(arg); break;
                    case "--orleans-provider": orleansProvider = Next(arg).ToLowerInvariant(); break;
                    case "--server-mode": serverMode = Next(arg).ToLowerInvariant(); break;
                    case "--model-provider": modelProvider = Next(arg).ToLowerInvariant(); break;
                    case "--model-id": modelId = Next(arg); break;
                    case "--vertex-location": vertexLocation = Next(arg); break;
                    case "--mock-tools": mockTools = true; break;
                    case "--no-mock-tools": mockTools = false; break;
                    case "--cpu":
                        cloudRunCpu = Next(arg);
                        if (!AllowedCloudRunCpus.Contains(cloudRunCpu))
                            return new GcpDeployParseResult.Error($"--cpu must be 1, 2, 4, 6, or 8, got '{cloudRunCpu}'.");
                        break;
                    case "--memory":
                        cloudRunMemory = Next(arg);
                        if (!Regex.IsMatch(cloudRunMemory, "^[1-9][0-9]*(Mi|Gi)$"))
                            return new GcpDeployParseResult.Error($"--memory must be a positive Cloud Run memory size such as 512Mi, 1Gi, or 4Gi, got '{cloudRunMemory}'.");
                        break;
                    case "--concurrency":
                        var rawConcurrency = Next(arg);
                        if (!int.TryParse(rawConcurrency, NumberStyles.None, CultureInfo.InvariantCulture, out var concurrency) || concurrency < 1 || concurrency > 1000)
                            return new GcpDeployParseResult.Error($"--concurrency must be an integer from 1 to 1000, got '{rawConcurrency}'.");
                        cloudRunConcurrency = concurrency;
                        break;
                    case "--db-max-pool-size":
                        var rawPool = Next(arg);
                        if (!int.TryParse(rawPool, NumberStyles.None, CultureInfo.InvariantCulture, out var poolSize) || (poolSize != 0 && (poolSize < 4 || poolSize > 200)))
                            return new GcpDeployParseResult.Error($"--db-max-pool-size must be 0 (auto) or an integer from 4 to 200, got '{rawPool}'.");
                        dbMaxPoolSize = poolSize;
                        break;
                    case "--foundry-endpoint": foundryEndpoint = Next(arg); break;
                    case "--azure-tenant-id": azureTenantId = Next(arg); break;
                    case "--azure-client-id": azureClientId = Next(arg); break;
                    case "--azure-client-secret": azureClientSecret = Next(arg); break;
                    case "--vertex-api-key": vertexApiKey = Next(arg); break;
                    case "--bedrock-api-key": bedrockApiKey = Next(arg); break;
                    case "--files-bucket": filesBucketName = Next(arg); break;
                    case "--sandbox-backend": sandboxBackend = Next(arg).ToLowerInvariant(); break;
                    case "--sandbox-api-url": sandboxApiUrl = Next(arg); break;
                    case "--sandbox-api-key": sandboxApiKey = Next(arg); break;
                    case "--sandbox-workspace-archive": sandboxWorkspaceArchive = Next(arg).ToLowerInvariant(); break;
                    case "--sandbox-k8s-namespace": sandboxK8sNamespace = Next(arg); break;
                    case "--sandbox-k8s-template": sandboxK8sTemplate = Next(arg); break;
                    case "--allowed-cidr": allowedCidr = Next(arg); break;
                    case "--domain": domain = Next(arg); break;
                    case "--state-bucket": stateBucket = Next(arg); break;
                    case "--module": module = Next(arg); break;
                    case "--terraform": terraform = Next(arg); break;
                    case "--instance-count":
                        var rawCount = Next(arg);
                        if (!int.TryParse(rawCount, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count < 1 || count > 20)
                            return new GcpDeployParseResult.Error($"--instance-count must be an integer from 1 to 20, got '{rawCount}'.");
                        instanceCount = count;
                        break;
                    case "--var":
                        var pair = Next(arg);
                        var eq = pair.IndexOf('=');
                        if (eq <= 0)
                            return new GcpDeployParseResult.Error($"--var expects key=value, got '{pair}'.");
                        var key = pair[..eq];
                        if (key is "azure_client_secret")
                            return new GcpDeployParseResult.Error("Pass the client secret with --azure-client-secret or AZURE_CLIENT_SECRET, not --var.");
                        if (key is "vertex_api_key" or "bedrock_api_key" or "sandbox_api_key")
                            return new GcpDeployParseResult.Error($"Pass {key} with --{key.Replace('_', '-')}, not --var.");
                        extra[key] = TypedValue(key, pair[(eq + 1)..]);
                        break;
                    case "--label":
                        var label = Next(arg);
                        var labelEq = label.IndexOf('=');
                        if (labelEq <= 0)
                            return new GcpDeployParseResult.Error($"--label expects key=value, got '{label}'.");
                        labels[label[..labelEq]] = label[(labelEq + 1)..];
                        labelsSet = true;
                        break;
                    case "-h":
                    case "--help":
                        return new GcpDeployParseResult.Help();
                    default:
                        if (arg.StartsWith('-'))
                            return new GcpDeployParseResult.Error($"Unknown option '{arg}'. Run `aorg deploy gcp --help`.");
                        if (orgPath is not null)
                            return new GcpDeployParseResult.Error("Pass one spec or bundle path.");
                        orgPath = arg;
                        break;
                }
            }
        }
        catch (ArgumentException ex)
        {
            return new GcpDeployParseResult.Error(ex.Message);
        }

        if (platform is not (null or "cloudrun" or "compute"))
            return new GcpDeployParseResult.Error("--platform must be cloudrun or compute.");
        if (orleansProvider is not (null or "none" or "postgres" or "redis"))
            return new GcpDeployParseResult.Error("--orleans-provider must be none, postgres, or redis.");
        if (orleansProvider is "postgres" or "redis" && platform == "cloudrun")
            return new GcpDeployParseResult.Error("--orleans-provider needs --platform compute. Cloud Run instances cannot reach each other, so silos cannot form a mesh.");
        if (serverMode is not (null or "appliance" or "api"))
            return new GcpDeployParseResult.Error("--server-mode must be appliance or api.");
        if (serverMode == "api" && orleansProvider is "postgres" or "redis")
            return new GcpDeployParseResult.Error(OrleansApiMessage);
        if (modelProvider is not (null or "none" or "foundry" or "vertex"))
            return new GcpDeployParseResult.Error("--model-provider must be none, foundry, or vertex.");
        if (sandboxBackend is not (null or "none" or "e2b" or "daytona" or "k8s_agent_sandbox" or "local_dir"))
            return new GcpDeployParseResult.Error("--sandbox-backend must be none, e2b, daytona, k8s_agent_sandbox, or local_dir.");
        if (sandboxWorkspaceArchive is not (null or "none" or "filestore"))
            return new GcpDeployParseResult.Error("--sandbox-workspace-archive must be none or filestore.");
        if (string.IsNullOrWhiteSpace(stack) || stack.Length < 2 || stack.Length > 20
            || !char.IsAsciiLetterLower(stack[0]) || stack[^1] == '-'
            || stack.Any(ch => !char.IsAsciiLetterLower(ch) && !char.IsAsciiDigit(ch) && ch != '-'))
            return new GcpDeployParseResult.Error($"Stack name '{stack}' must be 2 to 20 characters: a lowercase letter first, then lowercase letters, digits, or hyphens, with no trailing hyphen.");
        if (destroy && orgPath is not null)
            return new GcpDeployParseResult.Error("Destroy does not take a spec or bundle path.");
        if (orgPath is not null
            && !orgPath.EndsWith(".aorg", StringComparison.OrdinalIgnoreCase)
            && !orgPath.EndsWith(".orgir.json", StringComparison.OrdinalIgnoreCase))
            return new GcpDeployParseResult.Error("The org path must be a .aorg file or a .orgir.json bundle.");
        if (allowedCidr is not null && !AwsDeploy.IsIpv4Cidr(allowedCidr))
            return new GcpDeployParseResult.Error($"--allowed-cidr must be an IPv4 CIDR, got '{allowedCidr}'.");

        // Orleans needs the VM platform, so pick it when only the provider is given.
        if (platform is null && orleansProvider is "postgres" or "redis")
            platform = "compute";

        return new GcpDeployParseResult.Ok(new GcpDeployOptions(
            Destroy: destroy,
            DryRun: dryRun,
            StackName: stack,
            Project: project,
            Region: region,
            Platform: platform,
            Image: image,
            InstanceCount: instanceCount,
            OrleansProvider: orleansProvider,
            ServerMode: serverMode,
            ModelProvider: modelProvider,
            ModelId: modelId,
            FoundryEndpoint: foundryEndpoint,
            AzureTenantId: azureTenantId,
            AzureClientId: azureClientId,
            AzureClientSecret: azureClientSecret,
            AllowedCidr: allowedCidr,
            Domain: domain,
            StateBucket: stateBucket,
            ModuleDir: module,
            TerraformPath: terraform,
            OrgPath: orgPath,
            ExtraVariables: extra,
            Labels: labels)
        {
            LabelsSet = labelsSet,
            VertexApiKey = vertexApiKey,
            BedrockApiKey = bedrockApiKey,
            VertexLocation = vertexLocation,
            MockTools = mockTools,
            CloudRunCpu = cloudRunCpu,
            CloudRunMemory = cloudRunMemory,
            CloudRunConcurrency = cloudRunConcurrency,
            DbMaxPoolSize = dbMaxPoolSize,
            FilesBucketName = filesBucketName,
            SandboxBackend = sandboxBackend,
            SandboxApiUrl = sandboxApiUrl,
            SandboxApiKey = sandboxApiKey,
            SandboxWorkspaceArchive = sandboxWorkspaceArchive,
            SandboxK8sNamespace = sandboxK8sNamespace,
            SandboxK8sTemplate = sandboxK8sTemplate
        });
    }
}

public abstract record GcpDeployParseResult
{
    public sealed record Ok(GcpDeployOptions Options) : GcpDeployParseResult;
    public sealed record Help : GcpDeployParseResult;
    public sealed record Error(string Message) : GcpDeployParseResult;
}

public sealed record GcpDeployOptions(
    bool Destroy,
    bool DryRun,
    string StackName,
    string? Project,
    string? Region,
    string? Platform,
    string? Image,
    int? InstanceCount,
    string? OrleansProvider,
    string? ServerMode,
    string? ModelProvider,
    string? ModelId,
    string? FoundryEndpoint,
    string? AzureTenantId,
    string? AzureClientId,
    string? AzureClientSecret,
    string? AllowedCidr,
    string? Domain,
    string? StateBucket,
    string? ModuleDir,
    string? TerraformPath,
    string? OrgPath,
    IReadOnlyDictionary<string, JsonNode> ExtraVariables,
    IReadOnlyDictionary<string, string> Labels)
{
    /// <summary>True when --label was passed, so the saved labels are replaced instead of kept.</summary>
    public bool LabelsSet { get; init; }

    /// <summary>Vertex AI API key for the vertex_api_key variable. Passed to Terraform in the environment only.</summary>
    public string? VertexApiKey { get; init; }

    /// <summary>Amazon Bedrock API key for the bedrock_api_key variable. Passed to Terraform in the environment only.</summary>
    public string? BedrockApiKey { get; init; }

    /// <summary>Vertex AI location for the vertex_location variable.</summary>
    public string? VertexLocation { get; init; }

    /// <summary>Optional override for the mock_tools variable (AORG_MOCK_TOOLS).</summary>
    public bool? MockTools { get; init; }

    /// <summary>Cloud Run container vCPU limit (cloudrun_cpu).</summary>
    public string? CloudRunCpu { get; init; }

    /// <summary>Cloud Run container memory limit (cloudrun_memory).</summary>
    public string? CloudRunMemory { get; init; }

    /// <summary>Cloud Run max concurrent requests per instance (cloudrun_concurrency).</summary>
    public int? CloudRunConcurrency { get; init; }

    /// <summary>Maximum PostgreSQL connection pool size per instance (db_max_pool_size).</summary>
    public int? DbMaxPoolSize { get; init; }

    /// <summary>Optional Cloud Storage bucket for [files] (files_bucket_name).</summary>
    public string? FilesBucketName { get; init; }

    /// <summary>Optional sandbox backend (sandbox_backend).</summary>
    public string? SandboxBackend { get; init; }

    /// <summary>Optional sandbox API URL (sandbox_api_url).</summary>
    public string? SandboxApiUrl { get; init; }

    /// <summary>Optional sandbox API key or Kubernetes bearer token (sandbox_api_key). Passed via Terraform env only.</summary>
    public string? SandboxApiKey { get; init; }

    /// <summary>Optional sandbox workspace archive mode (sandbox_workspace_archive).</summary>
    public string? SandboxWorkspaceArchive { get; init; }

    /// <summary>Optional Kubernetes namespace for k8s_agent_sandbox (sandbox_k8s_namespace).</summary>
    public string? SandboxK8sNamespace { get; init; }

    /// <summary>Optional SandboxTemplate name for k8s_agent_sandbox (sandbox_k8s_template).</summary>
    public string? SandboxK8sTemplate { get; init; }

    /// <summary>Terraform variables that carry model provider API keys. Only the flags may set them.</summary>
    public static readonly string[] ProviderApiKeyVariables = ["vertex_api_key", "bedrock_api_key"];

    /// <summary>All Terraform secret key variables passed via TF_VAR_* and never persisted in tfvars.</summary>
    public static readonly string[] SecretKeyVariables = ["vertex_api_key", "bedrock_api_key", "sandbox_api_key"];

    /// <summary>Terraform variable name => value for the model provider API keys that are set.</summary>
    public IReadOnlyDictionary<string, string> ProviderApiKeys()
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(VertexApiKey)) keys["vertex_api_key"] = VertexApiKey.Trim();
        if (!string.IsNullOrWhiteSpace(BedrockApiKey)) keys["bedrock_api_key"] = BedrockApiKey.Trim();
        return keys;
    }

    /// <summary>Terraform variable name => value for all secret key variables (model provider + sandbox) that are set.</summary>
    public IReadOnlyDictionary<string, string> SecretKeys()
    {
        var keys = new Dictionary<string, string>(ProviderApiKeys(), StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(SandboxApiKey)) keys["sandbox_api_key"] = SandboxApiKey.Trim();
        return keys;
    }

    /// <summary>Keeps secrets out of logs and diagnostics.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("StackName = ").Append(StackName)
            .Append(", AzureClientSecret = ").Append(AzureClientSecret is null ? "" : "***")
            .Append(", VertexApiKey = ").Append(VertexApiKey is null ? "" : "***")
            .Append(", BedrockApiKey = ").Append(BedrockApiKey is null ? "" : "***")
            .Append(", SandboxApiKey = ").Append(SandboxApiKey is null ? "" : "***");
        return true;
    }
}

public static class GcpDeployPlanner
{
    /// <summary>
    /// Builds the Terraform variables for a deploy. Saved variables from the previous deploy are the base,
    /// flags override them, and org_file always reflects this run, so a deploy without a path runs the sample org.
    /// </summary>
    public static JsonObject Build(GcpDeployOptions options, string project, string region, JsonObject? previous, string? orgFile, string? orgHash = null)
    {
        var vars = previous is null ? new JsonObject() : (JsonObject)previous.DeepClone();
        vars.Remove("azure_client_secret");
        vars.Remove("vertex_api_key");
        vars.Remove("bedrock_api_key");
        vars.Remove("sandbox_api_key");

        void Set(string key, JsonNode? value)
        {
            if (value is not null)
                vars[key] = value;
        }

        Set("project_id", project);
        Set("region", region);
        Set("name", options.StackName);
        Set("platform", options.Platform);
        Set("image", options.Image);
        Set("server_mode", options.ServerMode);
        Set("orleans_provider", options.OrleansProvider);
        Set("model_provider", options.ModelProvider);
        Set("model_id", options.ModelId);
        Set("vertex_location", options.VertexLocation);
        Set("foundry_endpoint", options.FoundryEndpoint);
        Set("azure_tenant_id", options.AzureTenantId);
        Set("azure_client_id", options.AzureClientId);
        Set("allowed_cidr", options.AllowedCidr);
        Set("domain", options.Domain);
        if (options.InstanceCount is int count)
            vars["instance_count"] = count;
        if (options.MockTools is bool mockTools)
            vars["mock_tools"] = mockTools;
        Set("cloudrun_cpu", options.CloudRunCpu);
        Set("cloudrun_memory", options.CloudRunMemory);
        if (options.CloudRunConcurrency is int concurrency)
            vars["cloudrun_concurrency"] = concurrency;
        if (options.DbMaxPoolSize is int dbMaxPoolSize)
            vars["db_max_pool_size"] = dbMaxPoolSize;
        Set("files_bucket_name", options.FilesBucketName);
        Set("sandbox_backend", options.SandboxBackend);
        Set("sandbox_api_url", options.SandboxApiUrl);
        Set("sandbox_workspace_archive", options.SandboxWorkspaceArchive);
        Set("sandbox_k8s_namespace", options.SandboxK8sNamespace);
        Set("sandbox_k8s_template", options.SandboxK8sTemplate);
        vars["org_file"] = orgFile ?? "";
        vars["org_hash"] = orgHash ?? "";
        if (vars["proof_policy"] is null
            && options.OrgPath is not null
            && options.OrgPath.EndsWith(".aorg", StringComparison.OrdinalIgnoreCase))
        {
            vars["proof_policy"] = "dev";
        }

        if (previous is null || options.LabelsSet)
        {
            var labels = new Dictionary<string, string>(options.Labels, StringComparer.Ordinal);
            vars["project_label"] = labels.TryGetValue("project", out var projectLabel) ? projectLabel : "auto-org";
            labels.Remove("project");
            var map = new JsonObject();
            foreach (var (key, value) in labels.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                map[key] = value;
            vars["labels"] = map;
        }

        foreach (var (key, value) in options.ExtraVariables)
            vars[key] = value.DeepClone();

        if (vars["allowed_cidr"] is null)
            throw new InvalidOperationException("allowed_cidr is required when creating a stack.");
        if (!string.Equals((string?)vars["project_id"], project, StringComparison.Ordinal))
            throw new InvalidOperationException("project_id cannot be changed with --var.");
        var orleans = (string?)vars["orleans_provider"] ?? "none";
        var explicitMode = (string?)vars["server_mode"];
        var hasOrg = !string.IsNullOrWhiteSpace((string?)vars["org_file"]) || !string.IsNullOrWhiteSpace((string?)vars["org_url"]);
        var mode = !string.IsNullOrWhiteSpace(explicitMode) ? explicitMode : (hasOrg ? "appliance" : "api");
        if (mode == "api" && orleans is "postgres" or "redis")
            throw new InvalidOperationException(GcpDeploy.OrleansApiMessage.Replace("--server-mode", "server_mode").Replace("--orleans-provider", "orleans_provider"));
        var effectivePlatform = (string?)vars["platform"] ?? "cloudrun";
        if (effectivePlatform == "cloudrun")
        {
            var effectiveCpu = (string?)vars["cloudrun_cpu"] ?? "1";
            var effectiveMemory = (string?)vars["cloudrun_memory"] ?? "1Gi";
            ValidateCloudRunResources(effectiveCpu, effectiveMemory);
        }
        var archiveMode = (string?)vars["sandbox_workspace_archive"] ?? "none";
        var filesBucket = (string?)vars["files_bucket_name"];
        if (string.Equals(archiveMode, "filestore", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(filesBucket))
        {
            throw new InvalidOperationException("sandbox_workspace_archive=filestore requires files_bucket_name.");
        }
        return vars;
    }

    private static void ValidateCloudRunResources(string cpu, string memory)
    {
        var bounds = cpu switch
        {
            "1" => (Min: 512L, Max: 4096L),
            "2" => (Min: 512L, Max: 8192L),
            "4" => (Min: 2048L, Max: 16384L),
            "6" => (Min: 4096L, Max: 24576L),
            "8" => (Min: 4096L, Max: 32768L),
            _ => throw new InvalidOperationException($"cloudrun_cpu must be 1, 2, 4, 6, or 8, got '{cpu}'.")
        };
        if (!Regex.IsMatch(memory, "^[1-9][0-9]*(Mi|Gi)$"))
            throw new InvalidOperationException($"cloudrun_memory must be a positive Kubernetes quantity such as 512Mi, 1Gi, or 4Gi, got '{memory}'.");
        var isGi = memory.EndsWith("Gi", StringComparison.Ordinal);
        var amount = long.Parse(memory[..^2], CultureInfo.InvariantCulture);
        var mib = isGi ? amount * 1024L : amount;
        if (mib < bounds.Min || mib > bounds.Max)
            throw new InvalidOperationException(
                $"cloudrun_memory ({memory}) is out of range for cloudrun_cpu={cpu} on Cloud Run Gen2 (allowed: {bounds.Min}Mi to {bounds.Max / 1024}Gi).");
    }

    public static string Format(string stack, string project, string region, string stateLabel, string moduleLabel, JsonObject vars, bool secretSet, IEnumerable<string>? secretVariables = null)
    {
        var sb = new StringBuilder();
        sb.Append("stack: ").AppendLine(stack);
        sb.Append("project: ").AppendLine(project);
        sb.Append("region: ").AppendLine(region);
        sb.Append("state: ").AppendLine(stateLabel);
        sb.Append("module: ").AppendLine(moduleLabel);
        sb.AppendLine("variables:");
        foreach (var (key, value) in vars.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            sb.Append("  ").Append(key).Append('=').AppendLine(Redact(key, value));
        if (secretSet)
            sb.AppendLine("  azure_client_secret=***");
        foreach (var name in (secretVariables ?? []).Order(StringComparer.Ordinal))
            sb.Append("  ").Append(name).AppendLine("=***");
        return sb.ToString();
    }

    public static string Redact(string key, JsonNode? value)
    {
        if (AwsDeployPlanner.IsSecretParameter(key))
            return "***";
        return value switch
        {
            null => "",
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => value.ToJsonString()
        };
    }
}
