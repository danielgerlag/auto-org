using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AutoOrg.Cli;

public static partial class KubernetesDeploy
{
    public const string DefaultRelease = "auto-org";
    public const string DefaultNamespace = "auto-org";
    public const string DefaultTimeout = "10m";
    public const string ChartResourcePrefix = "k8s-chart/";
    public const string ManagedByLabel = "app.kubernetes.io/managed-by";
    public const string ManagedByValue = "aorg-cli";
    public const string ReleaseLabel = "auto-org.io/release";

    public const string Usage =
        """
        aorg deploy kubernetes [spec.aorg|bundle.orgir.json] [options]
          Install or upgrade the auto-org Helm chart (infra/kubernetes/helm/auto-org) on the cluster in the
          current kubeconfig context, then check the server through a port-forward. Works on any cluster:
          one replica with file or PostgreSQL state, or an Orleans silo mesh on PostgreSQL or Redis.

        aorg deploy kubernetes --destroy [options]
        aorg undeploy kubernetes [options]
          Uninstall the release, delete its persistent volume claims, and delete the namespace when
          aorg deploy kubernetes created it.

        Options:
          --release <name>                Helm release name (default auto-org)
          -n, --namespace <name>          Namespace (default auto-org). Created and labeled when missing
          --context <name>                kubeconfig context. Default is the current context
          --kubeconfig <path>             kubeconfig file. Default is KUBECONFIG or ~/.kube/config
          --image <ref>                   aorg-server image: repo, repo:tag, or either with @sha256:<digest>
                                          (default ghcr.io/danielgerlag/aorg-server:latest)
          --replicas <n>                  Server pods, 1 to 20. Orleans defaults to 2 on install
          --state-store <name>            file (default), postgres, or memory
          --orleans-provider <name>       none, postgres, or redis. Selects cluster.mode=orleans
          --postgres <bundled|external>   PostgreSQL in the release, or the server in postgresql.external.*
                                          from --values or --set. Default bundled when the release needs it
          --redis <bundled|external>      Redis in the release, or redis.external.* from --values or --set
          --server-mode <name>            appliance (default) or api
          --model-provider <name>         none or foundry (default none)
          --model-id <id>                 Foundry deployment
          --foundry-endpoint <url>        Else FOUNDRY_ENDPOINT
          --azure-tenant-id <id>          Else AZURE_TENANT_ID
          --azure-client-id <id>          Else AZURE_CLIENT_ID
          --azure-client-secret <secret>  Else AZURE_CLIENT_SECRET. Passed in a private values file, printed as ***
          --vertex-api-key <key>          Vertex AI API key, stored in the chart Secret as VERTEX_API_KEY
          --bedrock-api-key <key>         Amazon Bedrock API key, stored in the chart Secret as AWS_BEARER_TOKEN_BEDROCK.
                                          Model keys are passed in a private values file, printed as ***, and never
                                          read from your environment. Pass them on every deploy that should keep them,
                                          or reference your own Secret with secrets.envFromSecrets
          --service-type <type>           ClusterIP (default), NodePort, or LoadBalancer
          --allowed-cidr <cidr>           Client range for a LoadBalancer service. Repeatable. Required with LoadBalancer
          --ingress-host <host>           Create an Ingress for this host
          --ingress-class <name>          ingressClassName for the Ingress
          --tls-secret <name>             TLS Secret for the Ingress host
          -f, --values <file>             Helm values file. Repeatable
          --set key=value                 Helm value. Repeatable
          --chart <dir>                   Chart directory. Default is the chart embedded in this CLI
          --helm <path>                   Helm 3.15 or later (default helm on PATH)
          --kubectl <path>                kubectl (default kubectl on PATH)
          --timeout <duration>            Wait for the rollout this long (default 10m)
          --no-verify                     Skip the health check after the rollout
          --keep-volumes                  On destroy, keep the persistent volume claims and the bundled PostgreSQL
                                          password, so a reinstall of the same release can open the retained data
          --dry-run                       Render with helm --dry-run and print the manifests with Secrets hidden
          --destroy                       Uninstall the release

        A .aorg path is verified with aorg build and deployed as a .orgir.json bundle. With no path, the
        release runs the sample Level 01 expense checker. Helm keeps the values of the last deploy, so an
        update only needs the flags that change. The chart generates the admin API key into a Secret and
        keeps it across upgrades. admin_api_key does not authenticate POST /v1/ingress, so the service is
        ClusterIP unless you choose to expose it.
        """;

    private static readonly HashSet<string> ServiceTypes = new(StringComparer.Ordinal) { "ClusterIP", "NodePort", "LoadBalancer" };

    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$")]
    private static partial Regex DnsLabel();

    [GeneratedRegex(@"^\d+(\.\d+)?(ms|s|m|h)(\d+(\.\d+)?(ms|s|m|h))*$")]
    private static partial Regex Duration();

    public static bool IsDnsLabel(string value, int max) => value.Length <= max && DnsLabel().IsMatch(value);

    /// <summary>
    /// The longest base resource name. Derived names add up to 15 characters (such as "-orleans-schema"), so a
    /// base of 48 keeps every name and label value within the 63 characters Kubernetes allows.
    /// </summary>
    public const int MaxFullNameLength = 48;

    /// <summary>The longest release name the CLI accepts: it plus "-auto-org" still fits in <see cref="MaxFullNameLength"/>.</summary>
    public const int MaxReleaseLength = MaxFullNameLength - 9;

    /// <summary>The resource name the chart gives the release, matching the chart's aorg.fullname helper.</summary>
    public static string FullName(string release) => CapFullName(release.Contains("auto-org", StringComparison.Ordinal) ? release : $"{release}-auto-org");

    public static string CapFullName(string name) => name.Length > MaxFullNameLength ? name[..MaxFullNameLength].TrimEnd('-') : name;

    public static bool IsTarget(string value) =>
        value.Equals("kubernetes", StringComparison.OrdinalIgnoreCase) || value.Equals("k8s", StringComparison.OrdinalIgnoreCase);

    private static bool IsStandardInput(string valuesFile)
    {
        var path = valuesFile.Trim().Trim('"').Trim();
        if (path is "" or "-") return path == "-";
        if (!OperatingSystem.IsWindows()) path = Path.GetFullPath(path);
        return path is "/dev/stdin" or "/dev/fd/0" or "/proc/self/fd/0";
    }

    public static KubernetesDeployParseResult Parse(IReadOnlyList<string> args, bool forceDestroy)
    {
        if (args.Count == 0 || args[0] is "-h" or "--help" or "help")
            return new KubernetesDeployParseResult.Help();
        if (!IsTarget(args[0]))
            return new KubernetesDeployParseResult.Error("The deploy target must be kubernetes. Run `aorg deploy kubernetes --help`.");

        var destroy = forceDestroy;
        bool dryRun = false, noVerify = false, keepVolumes = false;
        string release = DefaultRelease, ns = DefaultNamespace, timeout = DefaultTimeout;
        string? context = null, kubeconfig = null, image = null, stateStore = null, orleansProvider = null, postgres = null, redis = null;
        string? serverMode = null, modelProvider = null, modelId = null, foundryEndpoint = null, azureTenantId = null, azureClientId = null, azureClientSecret = null;
        string? vertexApiKey = null, bedrockApiKey = null;
        string? serviceType = null, ingressHost = null, ingressClass = null, tlsSecret = null, chart = null, helm = null, kubectl = null, orgPath = null;
        int? replicas = null;
        var allowedCidrs = new List<string>();
        var valuesFiles = new List<string>();
        var sets = new List<string>();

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
                    case "--no-verify": noVerify = true; break;
                    case "--keep-volumes": keepVolumes = true; break;
                    case "--release": release = Next(arg); break;
                    case "-n":
                    case "--namespace": ns = Next(arg); break;
                    case "--context": context = Next(arg); break;
                    case "--kubeconfig": kubeconfig = Next(arg); break;
                    case "--image": image = Next(arg); break;
                    case "--state-store": stateStore = Next(arg).ToLowerInvariant(); break;
                    case "--orleans-provider": orleansProvider = Next(arg).ToLowerInvariant(); break;
                    case "--postgres": postgres = Next(arg).ToLowerInvariant(); break;
                    case "--redis": redis = Next(arg).ToLowerInvariant(); break;
                    case "--server-mode": serverMode = Next(arg).ToLowerInvariant(); break;
                    case "--model-provider": modelProvider = Next(arg).ToLowerInvariant(); break;
                    case "--model-id": modelId = Next(arg); break;
                    case "--foundry-endpoint": foundryEndpoint = Next(arg); break;
                    case "--azure-tenant-id": azureTenantId = Next(arg); break;
                    case "--azure-client-id": azureClientId = Next(arg); break;
                    case "--azure-client-secret": azureClientSecret = Next(arg); break;
                    case "--vertex-api-key": vertexApiKey = Next(arg); break;
                    case "--bedrock-api-key": bedrockApiKey = Next(arg); break;
                    case "--service-type": serviceType = Next(arg); break;
                    case "--allowed-cidr": allowedCidrs.Add(Next(arg)); break;
                    case "--ingress-host": ingressHost = Next(arg); break;
                    case "--ingress-class": ingressClass = Next(arg); break;
                    case "--tls-secret": tlsSecret = Next(arg); break;
                    case "-f":
                    case "--values": valuesFiles.Add(Next(arg)); break;
                    case "--set":
                        var pair = Next(arg);
                        if (pair.IndexOf('=') <= 0)
                            return new KubernetesDeployParseResult.Error($"--set expects key=value, got '{pair}'.");
                        sets.Add(pair);
                        break;
                    case "--chart": chart = Next(arg); break;
                    case "--helm": helm = Next(arg); break;
                    case "--kubectl": kubectl = Next(arg); break;
                    case "--timeout": timeout = Next(arg); break;
                    case "--replicas":
                        var raw = Next(arg);
                        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count < 1 || count > 20)
                            return new KubernetesDeployParseResult.Error($"--replicas must be an integer from 1 to 20, got '{raw}'.");
                        replicas = count;
                        break;
                    case "-h":
                    case "--help":
                        return new KubernetesDeployParseResult.Help();
                    default:
                        if (arg.StartsWith('-'))
                            return new KubernetesDeployParseResult.Error($"Unknown option '{arg}'. Run `aorg deploy kubernetes --help`.");
                        if (orgPath is not null)
                            return new KubernetesDeployParseResult.Error("Pass one spec or bundle path.");
                        orgPath = arg;
                        break;
                }
            }
        }
        catch (ArgumentException ex)
        {
            return new KubernetesDeployParseResult.Error(ex.Message);
        }

        // Helm reads it once. The second values file from it would be empty, without an error. One argument can list several files, also quoted.
        if (valuesFiles.SelectMany(f => f.Split(',')).Any(IsStandardInput))
            return new KubernetesDeployParseResult.Error("--values can't read standard input, because the deploy passes its own values to helm there. Pass a file.");
        if (!IsDnsLabel(release, MaxReleaseLength))
            return new KubernetesDeployParseResult.Error($"Release name '{release}' must be a DNS label of at most {MaxReleaseLength} characters: lowercase letters, digits, and hyphens. The chart derives other resource names from it.");
        if (image is not null && !IsImageReference(image))
            return new KubernetesDeployParseResult.Error($"--image must be repo, repo:tag, or either followed by @sha256:<64 hex characters>, got '{image}'.");
        if (!IsDnsLabel(ns, 63))
            return new KubernetesDeployParseResult.Error($"Namespace '{ns}' must be a DNS label: lowercase letters, digits, and hyphens.");
        if (stateStore is not (null or "file" or "postgres" or "memory"))
            return new KubernetesDeployParseResult.Error("--state-store must be file, postgres, or memory.");
        if (orleansProvider is not (null or "none" or "postgres" or "redis"))
            return new KubernetesDeployParseResult.Error("--orleans-provider must be none, postgres, or redis.");
        if (orleansProvider is "postgres" or "redis" && stateStore == "file")
            return new KubernetesDeployParseResult.Error("Orleans keeps grain state in its own store. Use --state-store memory or postgres with --orleans-provider.");
        if (orleansProvider is "postgres" or "redis" && serverMode == "api")
            return new KubernetesDeployParseResult.Error("--server-mode api does not run Orleans.");
        if (postgres is not (null or "bundled" or "external"))
            return new KubernetesDeployParseResult.Error("--postgres must be bundled or external.");
        if (redis is not (null or "bundled" or "external"))
            return new KubernetesDeployParseResult.Error("--redis must be bundled or external.");
        if (serverMode is not (null or "appliance" or "api"))
            return new KubernetesDeployParseResult.Error("--server-mode must be appliance or api.");
        if (modelProvider is not (null or "none" or "foundry"))
            return new KubernetesDeployParseResult.Error("--model-provider must be none or foundry. For other providers, pass bindings.content and secrets.env in a values file.");
        if (serviceType is not null && !ServiceTypes.Contains(serviceType))
            return new KubernetesDeployParseResult.Error("--service-type must be ClusterIP, NodePort, or LoadBalancer.");
        foreach (var cidr in allowedCidrs)
        {
            if (!AwsDeploy.IsIpv4Cidr(cidr))
                return new KubernetesDeployParseResult.Error($"--allowed-cidr must be an IPv4 CIDR, got '{cidr}'.");
        }
        if (allowedCidrs.Count > 0 && serviceType is not (null or "LoadBalancer"))
            return new KubernetesDeployParseResult.Error("--allowed-cidr applies to --service-type LoadBalancer.");
        if (serviceType == "LoadBalancer" && allowedCidrs.Count == 0)
            return new KubernetesDeployParseResult.Error("--service-type LoadBalancer needs --allowed-cidr, because admin_api_key does not authenticate POST /v1/ingress. Pass 0.0.0.0/0 to accept every client.");
        if ((ingressClass is not null || tlsSecret is not null) && ingressHost is null)
            return new KubernetesDeployParseResult.Error("--ingress-class and --tls-secret need --ingress-host.");
        if (ingressHost is not null && Uri.CheckHostName(ingressHost) != UriHostNameType.Dns)
            return new KubernetesDeployParseResult.Error($"--ingress-host must be a DNS name, got '{ingressHost}'.");
        if (!Duration().IsMatch(timeout))
            return new KubernetesDeployParseResult.Error($"--timeout must be a duration such as 10m or 90s, got '{timeout}'.");
        if (destroy && orgPath is not null)
            return new KubernetesDeployParseResult.Error("Destroy does not take a spec or bundle path.");
        if (orgPath is not null
            && !orgPath.EndsWith(".aorg", StringComparison.OrdinalIgnoreCase)
            && !orgPath.EndsWith(".orgir.json", StringComparison.OrdinalIgnoreCase))
            return new KubernetesDeployParseResult.Error("The org path must be a .aorg file or a .orgir.json bundle.");
        if (orgPath is not null && serverMode == "api")
            return new KubernetesDeployParseResult.Error("--server-mode api runs the control plane without an org. Deploy orgs through its API.");

        return new KubernetesDeployParseResult.Ok(new KubernetesDeployOptions(
            Destroy: destroy, DryRun: dryRun, Release: release, Namespace: ns, Context: context, Kubeconfig: kubeconfig,
            Image: image, Replicas: replicas, StateStore: stateStore, OrleansProvider: orleansProvider, Postgres: postgres, Redis: redis,
            ServerMode: serverMode, ModelProvider: modelProvider, ModelId: modelId, FoundryEndpoint: foundryEndpoint,
            AzureTenantId: azureTenantId, AzureClientId: azureClientId, AzureClientSecret: azureClientSecret,
            ServiceType: serviceType, AllowedCidrs: allowedCidrs, IngressHost: ingressHost, IngressClass: ingressClass, TlsSecret: tlsSecret,
            ValuesFiles: valuesFiles, Sets: sets, ChartDir: chart, HelmPath: helm, KubectlPath: kubectl, Timeout: timeout,
            NoVerify: noVerify, KeepVolumes: keepVolumes, OrgPath: orgPath)
        {
            VertexApiKey = string.IsNullOrWhiteSpace(vertexApiKey) ? null : vertexApiKey.Trim(),
            BedrockApiKey = string.IsNullOrWhiteSpace(bedrockApiKey) ? null : bedrockApiKey.Trim()
        });
    }

    [GeneratedRegex(@"^[^\s@]+(@sha256:[a-f0-9]{64})?$")]
    private static partial Regex ImageReference();

    public static bool IsImageReference(string image) => ImageReference().IsMatch(image) && !image.StartsWith('@');

    /// <summary>
    /// Parses "repo[:tag][@sha256:digest]" into its parts. A colon inside the registry host (a port) is not a tag separator.
    /// </summary>
    public static (string Repository, string? Tag, string? Digest) SplitImage(string image)
    {
        string? digest = null;
        var at = image.IndexOf('@');
        if (at >= 0)
        {
            digest = image[(at + 1)..];
            image = image[..at];
        }
        var slash = image.LastIndexOf('/');
        var colon = image.LastIndexOf(':');
        return colon > slash ? (image[..colon], image[(colon + 1)..], digest) : (image, null, digest);
    }
}

public abstract record KubernetesDeployParseResult
{
    public sealed record Ok(KubernetesDeployOptions Options) : KubernetesDeployParseResult;
    public sealed record Help : KubernetesDeployParseResult;
    public sealed record Error(string Message) : KubernetesDeployParseResult;
}

public sealed record KubernetesDeployOptions(
    bool Destroy,
    bool DryRun,
    string Release,
    string Namespace,
    string? Context,
    string? Kubeconfig,
    string? Image,
    int? Replicas,
    string? StateStore,
    string? OrleansProvider,
    string? Postgres,
    string? Redis,
    string? ServerMode,
    string? ModelProvider,
    string? ModelId,
    string? FoundryEndpoint,
    string? AzureTenantId,
    string? AzureClientId,
    string? AzureClientSecret,
    string? ServiceType,
    IReadOnlyList<string> AllowedCidrs,
    string? IngressHost,
    string? IngressClass,
    string? TlsSecret,
    IReadOnlyList<string> ValuesFiles,
    IReadOnlyList<string> Sets,
    string? ChartDir,
    string? HelmPath,
    string? KubectlPath,
    string Timeout,
    bool NoVerify,
    bool KeepVolumes,
    string? OrgPath)
{
    /// <summary>Vertex AI API key, set as VERTEX_API_KEY through the chart Secret.</summary>
    public string? VertexApiKey { get; init; }

    /// <summary>Amazon Bedrock API key, set as AWS_BEARER_TOKEN_BEDROCK through the chart Secret.</summary>
    public string? BedrockApiKey { get; init; }

    /// <summary>Keeps secrets out of logs and diagnostics.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Release = ").Append(Release).Append(", Namespace = ").Append(Namespace)
            .Append(", AzureClientSecret = ").Append(AzureClientSecret is null ? "" : "***")
            .Append(", VertexApiKey = ").Append(VertexApiKey is null ? "" : "***")
            .Append(", BedrockApiKey = ").Append(BedrockApiKey is null ? "" : "***");
        return true;
    }
}

/// <summary>Values the CLI passes to the chart: install-time defaults in a file, and the flags of this run, which can hold keys, on helm's standard input.</summary>
public sealed record KubernetesValuesPlan(JsonObject Defaults, JsonObject Flags);

public static class KubernetesDeployPlanner
{
    /// <summary>
    /// Builds the values for a deploy. Defaults apply only when the release is new, before any --values file, so
    /// a values file can override them. Flags apply on every run, after --values files, so they win.
    /// The org always reflects this run: no path runs the chart's sample org.
    /// </summary>
    public static KubernetesValuesPlan Build(KubernetesDeployOptions options, bool releaseExists, string? orgContent, string? orgFileName)
    {
        var defaults = new JsonObject();
        var flags = new JsonObject();

        static void Set(JsonObject root, string path, JsonNode? value)
        {
            var parts = path.Split('.');
            var node = root;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (node[parts[i]] is not JsonObject child)
                {
                    child = new JsonObject();
                    node[parts[i]] = child;
                }
                node = child;
            }
            node[parts[^1]] = value;
        }

        var orleans = options.OrleansProvider is "postgres" or "redis";
        if (options.OrleansProvider is not null)
        {
            Set(flags, "cluster.mode", orleans ? "orleans" : "none");
            if (orleans)
                Set(flags, "cluster.orleans.provider", options.OrleansProvider);
            if (orleans && options.StateStore is null && !releaseExists)
                Set(defaults, "state.store", "memory");
        }
        if (options.StateStore is not null)
            Set(flags, "state.store", options.StateStore);
        if (options.Replicas is int replicas)
            Set(flags, "replicaCount", replicas);
        else if (orleans && !releaseExists)
            Set(defaults, "replicaCount", 2);
        if (options.ServerMode is not null)
        {
            Set(flags, "server.mode", options.ServerMode);
            if (options.ServerMode == "api" && options.StateStore is null && !releaseExists)
                Set(defaults, "state.store", "postgres");
        }

        var store = options.StateStore ?? (string?)defaults["state"]?["store"];
        var needPostgres = store == "postgres" || options.OrleansProvider == "postgres" || options.ServerMode == "api";
        if (options.Postgres is not null)
            Set(flags, "postgresql.bundled", options.Postgres == "bundled");
        else if (needPostgres && !releaseExists)
            Set(defaults, "postgresql.bundled", true);
        if (options.Redis is not null)
            Set(flags, "redis.bundled", options.Redis == "bundled");
        else if (options.OrleansProvider == "redis" && !releaseExists)
            Set(defaults, "redis.bundled", true);

        if (options.Image is not null)
        {
            var (repository, tag, digest) = KubernetesDeploy.SplitImage(options.Image);
            Set(flags, "image.repository", repository);
            Set(flags, "image.tag", tag ?? (digest is null ? "latest" : ""));
            Set(flags, "image.digest", digest ?? "");
        }

        if (options.ModelProvider is not null)
            Set(flags, "models.provider", options.ModelProvider);
        if (options.ModelId is not null)
            Set(flags, "models.modelId", options.ModelId);
        if (options.FoundryEndpoint is not null)
            Set(flags, "models.foundry.endpoint", options.FoundryEndpoint);
        if (options.AzureTenantId is not null)
            Set(flags, "models.foundry.tenantId", options.AzureTenantId);
        if (options.AzureClientId is not null)
            Set(flags, "models.foundry.clientId", options.AzureClientId);
        if (!string.IsNullOrEmpty(options.AzureClientSecret))
            Set(flags, "models.foundry.clientSecret", options.AzureClientSecret);
        if (options.VertexApiKey is not null)
            Set(flags, "secrets.env.VERTEX_API_KEY", options.VertexApiKey);
        if (options.BedrockApiKey is not null)
            Set(flags, "secrets.env.AWS_BEARER_TOKEN_BEDROCK", options.BedrockApiKey);

        if (options.ServiceType is not null)
            Set(flags, "service.type", options.ServiceType);
        if (options.AllowedCidrs.Count > 0)
            Set(flags, "service.loadBalancerSourceRanges", new JsonArray(options.AllowedCidrs.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()));

        if (options.IngressHost is not null)
        {
            Set(flags, "ingress.enabled", true);
            Set(flags, "ingress.hosts", new JsonArray(new JsonObject
            {
                ["host"] = options.IngressHost,
                ["paths"] = new JsonArray(new JsonObject { ["path"] = "/", ["pathType"] = "Prefix" })
            }));
            if (options.IngressClass is not null)
                Set(flags, "ingress.className", options.IngressClass);
            Set(flags, "ingress.tls", options.TlsSecret is null
                ? new JsonArray()
                : new JsonArray(new JsonObject { ["secretName"] = options.TlsSecret, ["hosts"] = new JsonArray(options.IngressHost) }));
        }

        if (options.ServerMode != "api")
        {
            Set(flags, "org.content", orgContent ?? "");
            Set(flags, "org.fileName", orgFileName ?? "org.aorg");
        }

        return new KubernetesValuesPlan(defaults, flags);
    }

    /// <summary>The helm upgrade --install arguments. The flags of this run, with any keys in them, are read from standard input.</summary>
    public static List<string> UpgradeArgs(
        KubernetesDeployOptions options,
        string chartDir,
        string? defaultsFile,
        bool releaseExists,
        bool namespaceExists)
    {
        var args = new List<string> { "upgrade", "--install", options.Release, chartDir, "--namespace", options.Namespace };
        AddHelmConnection(args, options);
        if (defaultsFile is not null)
            args.AddRange(["--values", defaultsFile]);
        foreach (var file in options.ValuesFiles)
            args.AddRange(["--values", file]);
        args.AddRange(["--values", "-"]);
        foreach (var set in options.Sets)
            args.AddRange(["--set", set]);
        if (releaseExists)
            args.Add("--reset-then-reuse-values");
        if (options.DryRun)
        {
            args.Add(namespaceExists ? "--dry-run=server" : "--dry-run=client");
            args.Add("--hide-secret");
        }
        else
        {
            args.AddRange(["--wait", "--timeout", options.Timeout]);
        }
        return args;
    }

    public static void AddHelmConnection(List<string> args, KubernetesDeployOptions options)
    {
        if (options.Context is not null)
            args.AddRange(["--kube-context", options.Context]);
        if (options.Kubeconfig is not null)
            args.AddRange(["--kubeconfig", options.Kubeconfig]);
    }

    public static List<string> Helm(KubernetesDeployOptions options, params string[] args)
    {
        var list = new List<string>(args);
        AddHelmConnection(list, options);
        return list;
    }

    public static List<string> Kubectl(KubernetesDeployOptions options, params string[] args)
    {
        var list = new List<string>();
        if (options.Context is not null)
            list.AddRange(["--context", options.Context]);
        if (options.Kubeconfig is not null)
            list.AddRange(["--kubeconfig", options.Kubeconfig]);
        list.AddRange(args);
        return list;
    }

    public static string Format(KubernetesDeployOptions options, string context, bool releaseExists, string chartLabel, KubernetesValuesPlan plan)
    {
        var sb = new StringBuilder();
        sb.Append("context: ").AppendLine(context);
        sb.Append("namespace: ").AppendLine(options.Namespace);
        sb.Append("release: ").Append(options.Release).AppendLine(releaseExists ? " (upgrade; values from the last deploy are kept)" : " (install)");
        sb.Append("chart: ").AppendLine(chartLabel);
        if (plan.Defaults.Count > 0)
        {
            sb.AppendLine("install defaults:");
            foreach (var line in Flatten(plan.Defaults, ""))
                sb.Append("  ").AppendLine(line);
        }
        sb.AppendLine("values:");
        foreach (var line in Flatten(plan.Flags, ""))
            sb.Append("  ").AppendLine(line);
        foreach (var file in options.ValuesFiles)
            sb.Append("  --values ").AppendLine(file);
        foreach (var set in options.Sets)
            sb.Append("  --set ").AppendLine(RedactSet(set));
        return sb.ToString();
    }

    /// <summary>True for value paths that hold a secret, such as models.foundry.clientSecret or postgresql.external.password.</summary>
    public static bool IsSecretKey(string key)
    {
        var lower = key.ToLowerInvariant();
        if (lower.StartsWith("secrets.env.", StringComparison.Ordinal))
            return true;
        var leaf = lower[(lower.LastIndexOf('.') + 1)..];
        if (leaf is "secretname" or "adminapikeykey" or "clustersecretkey" || leaf.StartsWith("existingsecret", StringComparison.Ordinal))
            return false;
        return leaf.Contains("secret", StringComparison.Ordinal)
            || leaf.Contains("password", StringComparison.Ordinal)
            || leaf.Contains("connectionstring", StringComparison.Ordinal)
            || leaf.Contains("apikey", StringComparison.Ordinal)
            || leaf.Contains("api_key", StringComparison.Ordinal)
            || leaf.Contains("token", StringComparison.Ordinal);
    }

    /// <summary>
    /// Redacts a --set argument. Helm accepts several comma-separated assignments in one argument, so each one is
    /// checked by its own key. A fragment with no key is masked, because it may continue a value.
    /// </summary>
    public static string RedactSet(string arg)
    {
        var pieces = new List<string>();
        foreach (var assignment in SplitAssignments(arg))
        {
            var eq = assignment.IndexOf('=');
            pieces.Add(eq <= 0 ? "***" : IsSecretKey(assignment[..eq]) ? $"{assignment[..eq]}=***" : assignment);
        }
        return string.Join(',', pieces);
    }

    /// <summary>Splits on commas that are not escaped with a backslash and are not inside a {list} value.</summary>
    private static IEnumerable<string> SplitAssignments(string arg)
    {
        var start = 0;
        var depth = 0;
        for (var i = 0; i < arg.Length; i++)
        {
            switch (arg[i])
            {
                case '\\':
                    i++;
                    break;
                case '{':
                    depth++;
                    break;
                case '}':
                    if (depth > 0) depth--;
                    break;
                case ',' when depth == 0:
                    yield return arg[start..i];
                    start = i + 1;
                    break;
            }
        }
        yield return arg[start..];
    }

    private static IEnumerable<string> Flatten(JsonObject node, string prefix)
    {
        foreach (var (key, value) in node.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var path = prefix.Length == 0 ? key : $"{prefix}.{key}";
            if (value is JsonObject child)
            {
                foreach (var line in Flatten(child, path))
                    yield return line;
            }
            else if (path == "org.content")
            {
                var content = (string?)value ?? "";
                yield return content.Length == 0 ? "org.content=(chart sample: Level 01)" : $"org.content=({Encoding.UTF8.GetByteCount(content)} bytes)";
            }
            else if (IsSecretKey(path))
            {
                yield return $"{path}=***";
            }
            else
            {
                yield return value switch
                {
                    null => $"{path}=",
                    JsonValue v when v.TryGetValue<string>(out var s) => $"{path}={s}",
                    _ => $"{path}={value.ToJsonString()}"
                };
            }
        }
    }
}
