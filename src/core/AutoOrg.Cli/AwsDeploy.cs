using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Cli;

public static class AwsDeploy
{
    public const string DefaultImage = "ghcr.io/danielgerlag/aorg-server:latest";
    public const string DefaultStack = "auto-org";
    public const string PublishedEcsTemplateUrl =
        "https://auto-org-templates.s3.us-west-2.amazonaws.com/aws/ecs/latest/aorg-ecs.yaml";
    public const string PublishedEc2TemplateUrl =
        "https://auto-org-templates.s3.us-west-2.amazonaws.com/aws/ec2/latest/aorg-ec2.yaml";
    public const int TemplateBodyLimit = 51200;

    public static readonly string[] SecretSuffixes = ["db", "admin-api-key", "cluster-secret", "azure-client-secret", "bedrock-api-key", "orleans-conn", "redis-auth"];

    public const string Usage =
        """
        aorg deploy aws [spec.aorg|bundle.orgir.json] [options]
          Create or update the ECS Fargate stack (infra/aws/ecs/aorg-ecs.yaml) or, with --target ec2,
          the single-instance stack (infra/aws/ec2/aorg-ec2.yaml), and print the app URL.

        aorg deploy aws --destroy [options]
        aorg undeploy aws [options]
          Delete that stack and force-delete its Secrets Manager secrets.

        Options:
          --target <ecs|ec2>             ecs: Fargate, ALB, and RDS (default). ec2: one instance with Docker Compose
          --stack <name>                 Stack name (default auto-org)
          --region <region>              AWS region. Else AWS_REGION, AWS_DEFAULT_REGION, or the profile region
          --profile <name>               Shared config profile. Else the standard credential chain
          --template <path|url>          Template file or URL. Default is the template embedded in this CLI
          --image <uri>                  aorg-server image (default ghcr.io/danielgerlag/aorg-server:latest)
          --model-provider <name>        none, bedrock, or foundry (default none)
          --model-id <id>                Bedrock model id or Foundry deployment
          --foundry-endpoint <url>       Foundry endpoint. Else FOUNDRY_ENDPOINT
          --azure-tenant-id <id>         Else AZURE_TENANT_ID
          --azure-client-id <id>         Else AZURE_CLIENT_ID
          --azure-client-secret <secret> Else AZURE_CLIENT_SECRET. Printed as ***
          --bedrock-api-key <key>        Amazon Bedrock API key, stored in Secrets Manager and set as
                                         AWS_BEARER_TOKEN_BEDROCK. Bedrock then uses it instead of the task
                                         or instance role. Never read from your environment. Printed as ***.
                                         On update, omit it to keep the previous key
          --bucket <name>                Bucket for the compiled bundle. Default auto-org-deploy-<account>-<region>
          --allowed-cidr <cidr>          Client IPv4 CIDR for the ALB or EC2 port. Required in the template.
                                         On create, the default is this machine's public IPv4 /32 when four checks agree.
                                         On update, omit it to keep the previous value.
          --desired-count <n>            ECS desired count (ecs only)
          --parameter Key=Value          Extra CloudFormation parameter. Repeatable
          --tag key=value                Stack tag. Repeatable. Default is project=auto-org
          --dry-run                      Print parameters and the change set. Does not execute it or upload the bundle
          --destroy                      Delete the stack

        A .aorg path is verified and uploaded as a .orgir.json bundle (appliance mode). With no path,
        the stack runs the multi-org control plane (api mode). admin_api_key does not authenticate
        POST /v1/ingress, so the template requires AllowedCidr and does not default it to 0.0.0.0/0.
        Credentials are the AWS SDK default chain, not the aws CLI.
        """;

    public static IReadOnlyList<string> SecretIds(string stack) =>
        SecretSuffixes.Select(suffix => $"{stack}/{suffix}").ToArray();

    public static string DefaultBucket(string accountId, string region)
    {
        var name = $"auto-org-deploy-{accountId}-{region}".ToLowerInvariant();
        if (name.Length > 63)
            name = name[..63].TrimEnd('-', '.');
        return name;
    }

    public static string OrgObjectKey(string stack, byte[] body) =>
        $"{stack}/org-{OrgContentSha256(body)}.orgir.json";

    internal static string OrgContentSha256(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (TryGetPropertyIgnoreCase(doc.RootElement, "ir", out var ir) && ir.ValueKind == JsonValueKind.Object)
                    return CanonicalJson.Sha256(ir);

                if (TryGetPropertyIgnoreCase(doc.RootElement, "attestation", out var attestation)
                    && attestation.ValueKind == JsonValueKind.Object
                    && TryGetPropertyIgnoreCase(attestation, "certificate", out var certificate)
                    && certificate.ValueKind == JsonValueKind.Object
                    && TryGetPropertyIgnoreCase(certificate, "irSha256", out var irSha256)
                    && irSha256.ValueKind == JsonValueKind.String
                    && irSha256.GetString() is { Length: 64 } hex
                    && hex.All(Uri.IsHexDigit))
                {
                    return hex.ToLowerInvariant();
                }

                if (TryGetPropertyIgnoreCase(doc.RootElement, "contractSha256", out var contract)
                    && contract.ValueKind == JsonValueKind.String
                    && TryGetPropertyIgnoreCase(doc.RootElement, "lawSha256", out var law)
                    && law.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(contract.GetString())
                    && !string.IsNullOrWhiteSpace(law.GetString()))
                {
                    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{contract.GetString()}:{law.GetString()}"))).ToLowerInvariant();
                }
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

    public static string RegionProfileName(string? profileFlag, string? awsProfile)
    {
        if (!string.IsNullOrWhiteSpace(profileFlag))
            return profileFlag.Trim();
        if (!string.IsNullOrWhiteSpace(awsProfile))
            return awsProfile.Trim();
        return "default";
    }

    public static string TemplateObjectKey(string stack, string target = "ecs") => $"{stack}/{TemplateFileName(target)}";

    public static string TemplateFileName(string target) =>
        string.Equals(target, "ec2", StringComparison.OrdinalIgnoreCase) ? "aorg-ec2.yaml" : "aorg-ecs.yaml";

    public static string? ResolveRegion(string? flag, string? awsRegion, string? awsDefaultRegion, string? profileRegion)
    {
        foreach (var candidate in new[] { flag, awsRegion, awsDefaultRegion, profileRegion })
        {
            if (!string.IsNullOrWhiteSpace(candidate))
                return candidate.Trim();
        }
        return null;
    }

    public static string ReadEmbeddedTemplate(string target = "ecs")
    {
        var name = TemplateFileName(target);
        var asm = typeof(AwsDeploy).Assembly;
        using var stream = asm.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded template {name} was not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static IReadOnlyList<string> ReadParameterNames(string yaml)
    {
        var names = new List<string>();
        var inParameters = false;
        foreach (var raw in yaml.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!inParameters)
            {
                if (line == "Parameters:")
                    inParameters = true;
                continue;
            }

            if (line.Length > 0 && line[0] != ' ' && line[0] != '\t' && !line.StartsWith('#'))
                break;

            if (line.StartsWith("  ", StringComparison.Ordinal)
                && !line.StartsWith("   ", StringComparison.Ordinal)
                && !line.TrimStart().StartsWith('#')
                && line.TrimEnd().EndsWith(':'))
            {
                var name = line.Trim();
                name = name[..^1];
                if (name.Length > 0 && !name.Contains(' '))
                    names.Add(name);
            }
        }
        return names;
    }

    public static bool NeedsTemplateUpload(string templateBody) =>
        Encoding.UTF8.GetByteCount(templateBody) > TemplateBodyLimit;

    public static bool IsIpv4Cidr(string value)
    {
        var slash = value.IndexOf('/');
        if (slash <= 0 || slash == value.Length - 1)
            return false;
        if (!int.TryParse(value[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)
            || prefix < 0 || prefix > 32)
            return false;
        var ip = value[..slash];
        if (!System.Net.IPAddress.TryParse(ip, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;
        return address.ToString() == ip;
    }

    public static string CidrFromCheckIpBody(string body)
    {
        var ip = body.Trim();
        if (!System.Net.IPAddress.TryParse(ip, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new InvalidOperationException($"checkip.amazonaws.com returned '{ip}', expected an IPv4 address.");
        return address + "/32";
    }

    public static string CidrFromCheckIpBodies(IReadOnlyList<string> bodies)
    {
        var cidrs = bodies.Select(CidrFromCheckIpBody).Distinct(StringComparer.Ordinal).ToArray();
        if (cidrs.Length == 0)
            throw new InvalidOperationException("checkip.amazonaws.com returned no address.");
        if (cidrs.Length > 1)
            throw new InvalidOperationException(
                $"This machine reaches the internet from more than one address ({string.Join(", ", cidrs)}), so a single /32 would block some connections to the load balancer. Pass --allowed-cidr with a prefix that covers your egress.");
        return cidrs[0];
    }

    public static string PublicObjectUrl(string bucket, string region, string key)
    {
        var host = string.Equals(region, "us-east-1", StringComparison.OrdinalIgnoreCase)
            ? $"{bucket}.s3.amazonaws.com"
            : $"{bucket}.s3.{region}.amazonaws.com";
        return $"https://{host}/{key}";
    }

    public static AwsDeployParseResult Parse(IReadOnlyList<string> args, bool forceDestroy)
    {
        if (args.Count == 0 || args[0] is "-h" or "--help" or "help")
            return new AwsDeployParseResult.Help();
        if (!args[0].Equals("aws", StringComparison.OrdinalIgnoreCase))
            return new AwsDeployParseResult.Error("The only deploy target is aws. Run `aorg deploy aws --help`.");

        var destroy = forceDestroy;
        var dryRun = false;
        var target = "ecs";
        var stack = DefaultStack;
        string? region = null;
        string? profile = null;
        string? template = null;
        string? image = null;
        var modelProvider = "none";
        string? modelId = null;
        string? foundryEndpoint = null;
        string? azureTenantId = null;
        string? azureClientId = null;
        string? azureClientSecret = null;
        string? bedrockApiKey = null;
        string? bucket = null;
        string? allowedCidr = null;
        int? desiredCount = null;
        string? orgPath = null;
        var extra = new Dictionary<string, string>(StringComparer.Ordinal);
        var tags = new Dictionary<string, string>(StringComparer.Ordinal) { ["project"] = "auto-org" };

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
                    case "--destroy":
                        destroy = true;
                        break;
                    case "--dry-run":
                        dryRun = true;
                        break;
                    case "--target":
                        target = Next(arg).ToLowerInvariant();
                        break;
                    case "--stack":
                        stack = Next(arg);
                        break;
                    case "--region":
                        region = Next(arg);
                        break;
                    case "--profile":
                        profile = Next(arg);
                        break;
                    case "--template":
                        template = Next(arg);
                        break;
                    case "--image":
                        image = Next(arg);
                        break;
                    case "--model-provider":
                        modelProvider = Next(arg).ToLowerInvariant();
                        break;
                    case "--model-id":
                        modelId = Next(arg);
                        break;
                    case "--foundry-endpoint":
                        foundryEndpoint = Next(arg);
                        break;
                    case "--azure-tenant-id":
                        azureTenantId = Next(arg);
                        break;
                    case "--azure-client-id":
                        azureClientId = Next(arg);
                        break;
                    case "--azure-client-secret":
                        azureClientSecret = Next(arg);
                        break;
                    case "--bedrock-api-key":
                        bedrockApiKey = Next(arg);
                        break;
                    case "--bucket":
                        bucket = Next(arg);
                        break;
                    case "--allowed-cidr":
                        allowedCidr = Next(arg);
                        break;
                    case "--desired-count":
                        var rawCount = Next(arg);
                        if (!int.TryParse(rawCount, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count < 1)
                            return new AwsDeployParseResult.Error($"--desired-count must be a positive integer, got '{rawCount}'.");
                        desiredCount = count;
                        break;
                    case "--parameter":
                        var pair = Next(arg);
                        var eq = pair.IndexOf('=');
                        if (eq <= 0)
                            return new AwsDeployParseResult.Error($"--parameter expects Key=Value, got '{pair}'.");
                        extra[pair[..eq]] = pair[(eq + 1)..];
                        break;
                    case "--tag":
                        var tag = Next(arg);
                        var tagEq = tag.IndexOf('=');
                        if (tagEq <= 0)
                            return new AwsDeployParseResult.Error($"--tag expects key=value, got '{tag}'.");
                        tags[tag[..tagEq]] = tag[(tagEq + 1)..];
                        break;
                    case "-h":
                    case "--help":
                        return new AwsDeployParseResult.Help();
                    default:
                        if (arg.StartsWith('-'))
                            return new AwsDeployParseResult.Error($"Unknown option '{arg}'. Run `aorg deploy aws --help`.");
                        if (orgPath is not null)
                            return new AwsDeployParseResult.Error("Pass one spec or bundle path.");
                        orgPath = arg;
                        break;
                }
            }
        }
        catch (ArgumentException ex)
        {
            return new AwsDeployParseResult.Error(ex.Message);
        }

        if (target is not ("ecs" or "ec2"))
            return new AwsDeployParseResult.Error("--target must be ecs or ec2.");
        if (target == "ec2" && desiredCount is not null)
            return new AwsDeployParseResult.Error("--desired-count applies to --target ecs only. The ec2 target runs one instance.");
        if (modelProvider is not ("none" or "bedrock" or "foundry"))
            return new AwsDeployParseResult.Error("--model-provider must be none, bedrock, or foundry.");
        if (string.IsNullOrWhiteSpace(stack) || stack.Length > 128
            || !char.IsLetter(stack[0])
            || stack.Any(ch => !char.IsLetterOrDigit(ch) && ch != '-'))
            return new AwsDeployParseResult.Error($"Stack name '{stack}' must start with a letter and contain only letters, digits, and hyphens.");
        if (destroy && orgPath is not null)
            return new AwsDeployParseResult.Error("Destroy does not take a spec or bundle path.");
        if (orgPath is not null
            && !orgPath.EndsWith(".aorg", StringComparison.OrdinalIgnoreCase)
            && !orgPath.EndsWith(".orgir.json", StringComparison.OrdinalIgnoreCase))
            return new AwsDeployParseResult.Error("The org path must be a .aorg file or a .orgir.json bundle.");
        if (allowedCidr is not null && !IsIpv4Cidr(allowedCidr))
            return new AwsDeployParseResult.Error($"--allowed-cidr must be an IPv4 CIDR, got '{allowedCidr}'.");

        return new AwsDeployParseResult.Ok(new AwsDeployOptions(
            Destroy: destroy,
            DryRun: dryRun,
            StackName: stack,
            Region: region,
            Profile: profile,
            Template: template,
            Image: image,
            ModelProvider: modelProvider,
            ModelId: modelId,
            FoundryEndpoint: foundryEndpoint,
            AzureTenantId: azureTenantId,
            AzureClientId: azureClientId,
            AzureClientSecret: azureClientSecret,
            Bucket: bucket,
            AllowedCidr: allowedCidr,
            DesiredCount: desiredCount,
            OrgPath: orgPath,
            ExtraParameters: extra,
            Tags: tags.Select(kv => new AwsTag(kv.Key, kv.Value)).ToArray())
        {
            Target = target,
            BedrockApiKey = string.IsNullOrWhiteSpace(bedrockApiKey) ? null : bedrockApiKey.Trim()
        });
    }
}

public abstract record AwsDeployParseResult
{
    public sealed record Ok(AwsDeployOptions Options) : AwsDeployParseResult;
    public sealed record Help : AwsDeployParseResult;
    public sealed record Error(string Message) : AwsDeployParseResult;
}

public sealed record AwsDeployOptions(
    bool Destroy,
    bool DryRun,
    string StackName,
    string? Region,
    string? Profile,
    string? Template,
    string? Image,
    string ModelProvider,
    string? ModelId,
    string? FoundryEndpoint,
    string? AzureTenantId,
    string? AzureClientId,
    string? AzureClientSecret,
    string? Bucket,
    string? AllowedCidr,
    int? DesiredCount,
    string? OrgPath,
    IReadOnlyDictionary<string, string> ExtraParameters,
    IReadOnlyList<AwsTag> Tags)
{
    /// <summary>ecs (Fargate, ALB, RDS) or ec2 (one instance with Docker Compose).</summary>
    public string Target { get; init; } = "ecs";

    /// <summary>Amazon Bedrock API key for the BedrockApiKey parameter. Null keeps the previous value on update.</summary>
    public string? BedrockApiKey { get; init; }

    /// <summary>Keeps secrets out of logs and diagnostics.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("StackName = ").Append(StackName).Append(", Target = ").Append(Target)
            .Append(", AzureClientSecret = ").Append(AzureClientSecret is null ? "" : "***")
            .Append(", BedrockApiKey = ").Append(BedrockApiKey is null ? "" : "***");
        return true;
    }
}

public sealed record AwsTag(string Key, string Value);

public sealed record AwsParameter(string Key, string? Value, bool UsePreviousValue);

public sealed record AwsChange(string Action, string ResourceType, string LogicalId);

public sealed record AwsDeployPlan(
    string StackName,
    string Region,
    string? Profile,
    string TemplateLabel,
    string? TemplateUrl,
    string? TemplateBody,
    IReadOnlyList<AwsParameter> Parameters)
{
    public bool StackExists { get; init; }
}

public static class AwsDeployPlanner
{
    private static readonly string[] ManagedKeys =
    [
        "ImageUri",
        "OrgSource",
        "OrgSourceUrl",
        "OrgBucketName",
        "ModelProvider",
        "ModelId",
        "FoundryEndpoint",
        "AzureTenantId",
        "AzureClientId",
        "AzureClientSecret",
        "BedrockApiKeyRevision",
        "DesiredCount",
        "AllowedCidr"
    ];

    /// <summary>A short non-secret token that changes when the key changes, so a rotation restarts the workload.</summary>
    internal static string KeyRevision(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();

    public static AwsDeployPlan Build(
        AwsDeployOptions options,
        string region,
        string templateYaml,
        string templateLabel,
        bool stackExists,
        string? orgUrl,
        string? orgBucket,
        string? templateUrl,
        string? templateBody,
        IReadOnlySet<string>? existingParameterKeys = null)
    {
        var names = AwsDeploy.ReadParameterNames(templateYaml);
        if (names.Count == 0)
            throw new InvalidOperationException("The template has no Parameters section.");

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ImageUri"] = options.Image ?? AwsDeploy.DefaultImage,
            ["OrgSource"] = "url",
            ["OrgSourceUrl"] = orgUrl ?? "",
            ["OrgBucketName"] = orgBucket ?? "",
            ["ModelProvider"] = options.ModelProvider,
            ["ModelId"] = options.ModelId ?? "",
            ["FoundryEndpoint"] = options.FoundryEndpoint ?? "",
            ["AzureTenantId"] = options.AzureTenantId ?? "",
            ["AzureClientId"] = options.AzureClientId ?? "",
            ["AzureClientSecret"] = options.AzureClientSecret ?? ""
        };
        if (names.Contains("OrgKind", StringComparer.Ordinal))
            values["OrgKind"] = orgUrl is not null && orgUrl.Split('?')[0].EndsWith(".orgir.json", StringComparison.OrdinalIgnoreCase) ? "orgir" : "aorg";
        if (names.Contains("ProofPolicy", StringComparer.Ordinal))
        {
            values["ProofPolicy"] = options.OrgPath is not null
                && options.OrgPath.EndsWith(".aorg", StringComparison.OrdinalIgnoreCase)
                ? "dev"
                : "";
        }
        if (options.BedrockApiKey is { } bedrockApiKey)
        {
            if (!names.Contains("BedrockApiKey", StringComparer.Ordinal))
                throw new InvalidOperationException("This template has no BedrockApiKey parameter, so --bedrock-api-key cannot be used with it.");
            values["BedrockApiKey"] = bedrockApiKey;
            if (names.Contains("BedrockApiKeyRevision", StringComparer.Ordinal))
                values["BedrockApiKeyRevision"] = KeyRevision(bedrockApiKey);
        }
        if (options.DesiredCount is int count)
            values["DesiredCount"] = count.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(options.AllowedCidr))
            values["AllowedCidr"] = options.AllowedCidr;
        else if (!stackExists)
            throw new InvalidOperationException("AllowedCidr is required when creating a stack.");

        foreach (var (key, value) in options.ExtraParameters)
        {
            if (!names.Contains(key, StringComparer.Ordinal))
                throw new InvalidOperationException($"Template has no parameter '{key}'.");
            values[key] = value;
        }

        var parameters = new List<AwsParameter>();
        foreach (var name in names)
        {
            if (values.TryGetValue(name, out var value))
                parameters.Add(new AwsParameter(name, value, UsePreviousValue: false));
            else if (stackExists && (existingParameterKeys is null || existingParameterKeys.Contains(name)))
                parameters.Add(new AwsParameter(name, null, UsePreviousValue: true));
        }

        foreach (var key in values.Keys)
        {
            if (!names.Contains(key, StringComparer.Ordinal) && ManagedKeys.Contains(key, StringComparer.Ordinal))
                throw new InvalidOperationException($"Embedded template is missing parameter '{key}'.");
        }

        return new AwsDeployPlan(
            options.StackName,
            region,
            options.Profile,
            templateLabel,
            templateUrl,
            templateBody,
            parameters)
        {
            StackExists = stackExists
        };
    }

    public static string Format(AwsDeployPlan plan)
    {
        var sb = new StringBuilder();
        sb.Append("stack: ").AppendLine(plan.StackName);
        sb.Append("region: ").AppendLine(plan.Region);
        sb.Append("profile: ").AppendLine(string.IsNullOrWhiteSpace(plan.Profile) ? "(default credential chain)" : plan.Profile);
        sb.Append("template: ").AppendLine(plan.TemplateLabel);
        sb.AppendLine("parameters:");
        foreach (var parameter in plan.Parameters)
        {
            sb.Append("  ").Append(parameter.Key).Append('=');
            if (parameter.UsePreviousValue)
                sb.AppendLine("(previous value)");
            else
                sb.AppendLine(Redact(parameter.Key, parameter.Value));
        }
        return sb.ToString();
    }

    public static string FormatChanges(IReadOnlyList<AwsChange> changes, string? note)
    {
        var sb = new StringBuilder();
        sb.AppendLine("changeset:");
        if (!string.IsNullOrWhiteSpace(note))
            sb.Append("  ").AppendLine(note);
        if (changes.Count == 0 && string.IsNullOrWhiteSpace(note))
            sb.AppendLine("  (empty)");
        foreach (var change in changes)
            sb.Append("  ").Append(change.Action).Append(' ').Append(change.ResourceType).Append(' ').AppendLine(change.LogicalId);
        return sb.ToString();
    }

    public static string Redact(string key, string? value)
    {
        if (IsSecretParameter(key))
            return "***";
        return value ?? "";
    }

    public static bool IsSecretParameter(string key) =>
        !key.EndsWith("Revision", StringComparison.Ordinal)
        && (key.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || key.Contains("password", StringComparison.OrdinalIgnoreCase)
        || key.Contains("apikey", StringComparison.OrdinalIgnoreCase)
        || key.Contains("api-key", StringComparison.OrdinalIgnoreCase));
}
