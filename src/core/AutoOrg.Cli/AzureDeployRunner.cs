using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Identity;

namespace AutoOrg.Cli;

public interface IAzureCloud
{
    string SubscriptionId { get; }
    Task EnsureResourceGroupAsync(string resourceGroup, string location, IReadOnlyDictionary<string, string> tags, CancellationToken ct);
    Task<string> UploadOrgBundleAsync(string resourceGroup, string location, string storageAccount, string blobName, byte[] body, CancellationToken ct);
    Task<IReadOnlyList<string>> WhatIfAsync(string resourceGroup, string deploymentName, JsonObject template, IReadOnlyDictionary<string, object> parameters, CancellationToken ct);
    Task<IReadOnlyDictionary<string, string>> DeployAsync(string resourceGroup, string deploymentName, JsonObject template, IReadOnlyDictionary<string, object> parameters, TextWriter progress, CancellationToken ct);
    Task AssignFoundryRoleAsync(string foundryResourceId, string principalId, CancellationToken ct);
    Task DeleteResourceGroupAsync(string resourceGroup, TextWriter progress, CancellationToken ct);
}

public static class AzureDeployRunner
{
    public static async Task<int> RunAsync(
        string[] args,
        bool forceDestroy,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        switch (AzureDeploy.Parse(args, forceDestroy))
        {
            case AzureDeployParseResult.Help:
                stdout.WriteLine(AzureDeploy.Usage);
                return 0;
            case AzureDeployParseResult.Error err:
                stderr.WriteLine($"error: {err.Message}");
                return 1;
            case AzureDeployParseResult.Ok ok:
                var options = ApplyEnvironment(ok.Options);
                var subId = AzureDeploy.ResolveSubscriptionId(
                    options.SubscriptionId,
                    Environment.GetEnvironmentVariable("AZURE_SUBSCRIPTION_ID"));
                if (string.IsNullOrWhiteSpace(subId))
                {
                    stderr.WriteLine("error: Set --subscription, AZURE_SUBSCRIPTION_ID, or sign in with `az login`.");
                    return 1;
                }
                var location = string.IsNullOrWhiteSpace(options.Location) ? AzureDeploy.DefaultLocation : options.Location;
                try
                {
                    using var cloud = new AzureRestCloud(subId);
                    return await ExecuteAsync(options with { Location = location }, cloud, stdout, stderr, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or CredentialUnavailableException or AuthenticationFailedException)
                {
                    stderr.WriteLine($"error: {ex.Message}");
                    return 1;
                }
            default:
                stderr.WriteLine("error: Could not parse Azure deploy arguments.");
                return 1;
        }
    }

    public static async Task<int> ExecuteAsync(
        AzureDeployOptions options,
        IAzureCloud cloud,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct,
        Func<CancellationToken, Task<string>>? callerCidr = null)
    {
        if (options.Destroy)
        {
            stdout.WriteLine($"Deleting Azure resource group '{options.ResourceGroup}' (subscription {cloud.SubscriptionId})...");
            await cloud.DeleteResourceGroupAsync(options.ResourceGroup, stdout, ct).ConfigureAwait(false);
            stdout.WriteLine($"Deleted resource group '{options.ResourceGroup}'.");
            return 0;
        }

        if (options.ModelProvider == "foundry" && string.IsNullOrWhiteSpace(options.FoundryEndpoint))
        {
            stderr.WriteLine("error: --model-provider foundry requires --foundry-endpoint or FOUNDRY_ENDPOINT.");
            return 1;
        }
        if (options.ModelProvider == "openrouter" && string.IsNullOrWhiteSpace(options.OpenRouterApiKey))
        {
            stderr.WriteLine("error: --model-provider openrouter requires --openrouter-api-key or OPENROUTER_API_KEY.");
            return 1;
        }

        byte[]? orgBytes = null;
        if (options.OrgPath is not null)
        {
            var prepared = await PrepareOrgAsync(options.OrgPath, stdout, stderr, ct).ConfigureAwait(false);
            if (prepared.ExitCode != 0) return prepared.ExitCode;
            orgBytes = prepared.Bytes;
        }

        var location = string.IsNullOrWhiteSpace(options.Location) ? AzureDeploy.DefaultLocation : options.Location;
        var templateJson = await LoadTemplateJsonAsync(options.Template, ct).ConfigureAwait(false);
        var templateObj = JsonNode.Parse(templateJson)?.AsObject()
            ?? throw new InvalidOperationException("ARM template did not parse as a JSON object.");

        var allowedCidr = options.AllowedCidr;
        if (string.IsNullOrWhiteSpace(allowedCidr))
        {
            allowedCidr = await (callerCidr is not null ? callerCidr(ct) : DetectCallerCidrAsync(ct)).ConfigureAwait(false);
            stdout.WriteLine($"Using detected caller CIDR: {allowedCidr} (override with --allowed-cidr)");
        }

        var pgPass = options.PostgresPassword ?? AzureDeploy.GenerateAlphanumericSecret(24);
        var adminKey = options.AdminApiKey ?? AzureDeploy.GenerateAlphanumericSecret(32);

        string? uploadedOrgUrl = null;
        if (!options.DryRun && orgBytes is not null)
        {
            await cloud.EnsureResourceGroupAsync(options.ResourceGroup, location, options.Tags, ct).ConfigureAwait(false);
            var saName = options.StorageAccount ?? AzureDeploy.DefaultStorageAccountName(cloud.SubscriptionId, options.ResourceGroup);
            var blobName = AzureDeploy.OrgBlobName(options.AppName, orgBytes);
            stdout.WriteLine($"Uploading verified bundle to Azure Storage ({saName}/orgs/{blobName})...");
            uploadedOrgUrl = await cloud.UploadOrgBundleAsync(options.ResourceGroup, location, saName, blobName, orgBytes, ct).ConfigureAwait(false);
        }

        var parameters = BuildParameters(options, location, allowedCidr, pgPass, adminKey, uploadedOrgUrl);

        stdout.WriteLine($"Target: subscription={cloud.SubscriptionId}, resourceGroup={options.ResourceGroup}, location={location}, deployment={options.AppName}");
        stdout.WriteLine("Parameters:");
        foreach (var (k, v) in parameters.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var raw = v.ToString() ?? "";
            var display = AzureDeploy.IsSecretParameter(k)
                ? "***"
                : (k.Equals("orgSourceUrl", StringComparison.OrdinalIgnoreCase) && raw.Contains("sig=", StringComparison.OrdinalIgnoreCase))
                    ? raw[..raw.IndexOf('?')] + "?<sas-redacted>"
                    : raw;
            stdout.WriteLine($"  {k} = {display}");
        }

        if (options.DryRun)
        {
            stdout.WriteLine("Running ARM What-If preview (no resources modified)...");
            var changes = await cloud.WhatIfAsync(options.ResourceGroup, options.AppName, templateObj, parameters, ct).ConfigureAwait(false);
            if (changes.Count == 0)
                stdout.WriteLine("  (no resource changes reported)");
            else
                foreach (var ch in changes)
                    stdout.WriteLine($"  {ch}");
            return 0;
        }

        await cloud.EnsureResourceGroupAsync(options.ResourceGroup, location, options.Tags, ct).ConfigureAwait(false);
        var outputs = await cloud.DeployAsync(options.ResourceGroup, options.AppName, templateObj, parameters, stdout, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(options.FoundryResourceId)
            && outputs.TryGetValue("managedIdentityPrincipalId", out var principalId)
            && !string.IsNullOrWhiteSpace(principalId))
        {
            stdout.WriteLine($"Granting 'Cognitive Services User' to Managed Identity {principalId} on Foundry resource...");
            await cloud.AssignFoundryRoleAsync(options.FoundryResourceId, principalId, ct).ConfigureAwait(false);
        }

        stdout.WriteLine();
        stdout.WriteLine("Deployment succeeded:");
        foreach (var key in new[] { "appUrl", "missionUrl", "uiUrl", "docsUrl", "openApiUrl", "postgresFqdn", "managedIdentityPrincipalId" })
        {
            if (outputs.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
                stdout.WriteLine($"  {key}: {val}");
            else if (key == "missionUrl" && outputs.TryGetValue("appUrl", out var app) && !string.IsNullOrWhiteSpace(app))
                stdout.WriteLine($"  missionUrl: {app.TrimEnd('/')}/mission");
        }
        if (options.AdminApiKey is null)
            stdout.WriteLine("  note: An admin API key was generated and stored in the Container App secret 'admin-api-key'. Pass --admin-api-key to supply your own.");

        return 0;
    }

    private static Dictionary<string, object> BuildParameters(
        AzureDeployOptions options,
        string location,
        string allowedCidr,
        string pgPass,
        string adminKey,
        string? uploadedOrgUrl)
    {
        var p = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["appName"] = options.AppName,
            ["location"] = location,
            ["imageUri"] = options.ImageUri,
            ["modelProvider"] = options.ModelProvider,
            ["allowedCidr"] = allowedCidr,
            ["postgresAdminPassword"] = pgPass,
            ["adminApiKey"] = adminKey
        };

        if (uploadedOrgUrl is not null)
        {
            p["orgSourceUrl"] = uploadedOrgUrl;
        }
        else if (options.OrgPath is not null)
        {
            // Dry-run placeholder when local org isn't uploaded
            var fileName = options.OrgPath.EndsWith(".orgir.json", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(options.OrgPath)
                : $"{Path.GetFileNameWithoutExtension(options.OrgPath)}.orgir.json";
            p["orgSourceUrl"] = $"https://dry-run.invalid/{fileName}";
        }

        var effectiveProofPolicy = options.ProofPolicy
            ?? (options.OrgPath is not null && options.OrgPath.EndsWith(".aorg", StringComparison.OrdinalIgnoreCase) ? "dev" : null);
        if (!string.IsNullOrWhiteSpace(effectiveProofPolicy)) p["proofPolicy"] = effectiveProofPolicy;
        if (options.MockTools) p["mockTools"] = true;

        if (!string.IsNullOrWhiteSpace(options.ModelId)) p["modelId"] = options.ModelId;
        if (!string.IsNullOrWhiteSpace(options.JudgeModelId)) p["judgeModelId"] = options.JudgeModelId;
        if (!string.IsNullOrWhiteSpace(options.JudgeMode)) p["judgeMode"] = options.JudgeMode;
        if (!string.IsNullOrWhiteSpace(options.FoundryEndpoint)) p["foundryEndpoint"] = options.FoundryEndpoint;
        if (!string.IsNullOrWhiteSpace(options.OpenRouterApiKey)) p["openRouterApiKey"] = options.OpenRouterApiKey;

        foreach (var (k, v) in options.ExtraParameters)
            p[k] = int.TryParse(v, out var iv) ? iv : v;

        return p;
    }

    private static AzureDeployOptions ApplyEnvironment(AzureDeployOptions opts) => opts with
    {
        Location = opts.Location ?? Environment.GetEnvironmentVariable("AZURE_LOCATION"),
        FoundryEndpoint = opts.FoundryEndpoint ?? Environment.GetEnvironmentVariable("FOUNDRY_ENDPOINT"),
        OpenRouterApiKey = opts.OpenRouterApiKey ?? Environment.GetEnvironmentVariable("OPENROUTER_API_KEY")
    };

    private static async Task<(int ExitCode, byte[]? Bytes)> PrepareOrgAsync(
        string path,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            stderr.WriteLine($"error: File not found: '{path}'.");
            return (1, null);
        }

        if (path.EndsWith(".orgir.json", StringComparison.OrdinalIgnoreCase))
            return (0, await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false));

        if (!path.EndsWith(".aorg", StringComparison.OrdinalIgnoreCase))
        {
            stderr.WriteLine($"error: Expected a .aorg spec or .orgir.json bundle (got '{path}').");
            return (1, null);
        }

        var tmpBundle = Path.Combine(Path.GetTempPath(), $"aorg-azure-{Guid.NewGuid():N}.orgir.json");
        try
        {
            stdout.WriteLine($"Verifying and sealing '{path}'...");
            int rc = await AorgCliRunner.RunAsync(["build", path, "-o", tmpBundle], stdout, stderr, ct).ConfigureAwait(false);
            if (rc != 0) return (rc, null);
            return (0, await File.ReadAllBytesAsync(tmpBundle, ct).ConfigureAwait(false));
        }
        finally
        {
            try { File.Delete(tmpBundle); } catch { }
        }
    }

    private static async Task<string> LoadTemplateJsonAsync(string? templateArg, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(templateArg))
            return AzureDeploy.ReadEmbeddedTemplate();
        if (templateArg.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || templateArg.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            return await http.GetStringAsync(templateArg, ct).ConfigureAwait(false);
        }
        return await File.ReadAllTextAsync(templateArg, ct).ConfigureAwait(false);
    }

    private static async Task<string> DetectCallerCidrAsync(CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var ip = (await http.GetStringAsync("https://api.ipify.org", ct).ConfigureAwait(false)).Trim();
        var cidr = $"{ip}/32";
        if (!AzureDeploy.IsValidIpv4Cidr(cidr))
            throw new InvalidOperationException($"Could not detect a valid public IPv4 address ('{ip}'). Pass --allowed-cidr explicitly.");
        return cidr;
    }
}

internal sealed class AzureRestCloud : IAzureCloud, IDisposable
{
    private const string ArmBase = "https://management.azure.com";
    private readonly TokenCredential _credential;
    private readonly HttpClient _http;
    private AccessToken _cachedToken;

    public string SubscriptionId { get; }

    public AzureRestCloud(string subscriptionId, TokenCredential? credential = null)
    {
        SubscriptionId = subscriptionId;
        _credential = credential ?? new DefaultAzureCredential();
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
    }

    private async Task<string> GetArmTokenAsync(CancellationToken ct)
    {
        if (_cachedToken.ExpiresOn <= DateTimeOffset.UtcNow.AddMinutes(2))
        {
            _cachedToken = await _credential.GetTokenAsync(
                new TokenRequestContext(["https://management.azure.com/.default"]), ct).ConfigureAwait(false);
        }
        return _cachedToken.Token;
    }

    private async Task<HttpResponseMessage> SendArmAsync(HttpMethod method, string relativeOrAbsoluteUrl, string? jsonBody, CancellationToken ct)
    {
        var url = relativeOrAbsoluteUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? relativeOrAbsoluteUrl
            : $"{ArmBase}{relativeOrAbsoluteUrl}";
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetArmTokenAsync(ct).ConfigureAwait(false));
        if (jsonBody is not null)
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        return await _http.SendAsync(req, ct).ConfigureAwait(false);
    }

    public async Task EnsureResourceGroupAsync(string resourceGroup, string location, IReadOnlyDictionary<string, string> tags, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { location, tags });
        using var resp = await SendArmAsync(
            HttpMethod.Put,
            $"/subscriptions/{SubscriptionId}/resourcegroups/{Uri.EscapeDataString(resourceGroup)}?api-version=2022-09-01",
            body, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Failed to ensure resource group '{resourceGroup}' (HTTP {(int)resp.StatusCode}): {await resp.Content.ReadAsStringAsync(ct)}");
    }

    public async Task<string> UploadOrgBundleAsync(
        string resourceGroup,
        string location,
        string storageAccount,
        string blobName,
        byte[] body,
        CancellationToken ct)
    {
        var saPath = $"/subscriptions/{SubscriptionId}/resourceGroups/{Uri.EscapeDataString(resourceGroup)}/providers/Microsoft.Storage/storageAccounts/{storageAccount}?api-version=2023-05-01";
        var saBody = JsonSerializer.Serialize(new
        {
            sku = new { name = "Standard_LRS" },
            kind = "StorageV2",
            location,
            properties = new { allowBlobPublicAccess = false, minimumTlsVersion = "TLS1_2" }
        });
        using (var saResp = await SendArmAsync(HttpMethod.Put, saPath, saBody, ct).ConfigureAwait(false))
        {
            if (!saResp.IsSuccessStatusCode && saResp.StatusCode != HttpStatusCode.Accepted)
                throw new InvalidOperationException($"Failed to create storage account '{storageAccount}' (HTTP {(int)saResp.StatusCode}): {await saResp.Content.ReadAsStringAsync(ct)}");
        }

        // Wait until storage account keys are readable
        string? accountKey = null;
        for (int i = 0; i < 30 && accountKey is null; i++)
        {
            using var kResp = await SendArmAsync(HttpMethod.Post,
                $"/subscriptions/{SubscriptionId}/resourceGroups/{Uri.EscapeDataString(resourceGroup)}/providers/Microsoft.Storage/storageAccounts/{storageAccount}/listKeys?api-version=2023-05-01",
                "{}", ct).ConfigureAwait(false);
            if (kResp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await kResp.Content.ReadAsStringAsync(ct));
                accountKey = doc.RootElement.GetProperty("keys")[0].GetProperty("value").GetString();
                break;
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        if (string.IsNullOrWhiteSpace(accountKey))
            throw new InvalidOperationException($"Timed out waiting for storage account '{storageAccount}' keys.");

        // Ensure container 'orgs'
        var contPath = $"/subscriptions/{SubscriptionId}/resourceGroups/{Uri.EscapeDataString(resourceGroup)}/providers/Microsoft.Storage/storageAccounts/{storageAccount}/blobServices/default/containers/orgs?api-version=2023-05-01";
        using (var cResp = await SendArmAsync(HttpMethod.Put, contPath, JsonSerializer.Serialize(new { properties = new { publicAccess = "None" } }), ct).ConfigureAwait(false))
        {
            if (!cResp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Failed to ensure blob container 'orgs' (HTTP {(int)cResp.StatusCode}).");
        }

        // Upload blob via SharedKey SAS URL (valid 24h for read, 15m for write)
        var writeSas = BuildBlobSas(storageAccount, accountKey, "orgs", blobName, "cw", TimeSpan.FromMinutes(15));
        var blobUrl = $"https://{storageAccount}.blob.core.windows.net/orgs/{blobName}";
        using (var putReq = new HttpRequestMessage(HttpMethod.Put, $"{blobUrl}?{writeSas}"))
        {
            putReq.Headers.Add("x-ms-blob-type", "BlockBlob");
            putReq.Content = new ByteArrayContent(body);
            putReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var putResp = await _http.SendAsync(putReq, ct).ConfigureAwait(false);
            if (!putResp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Failed to upload org bundle to blob storage (HTTP {(int)putResp.StatusCode}): {await putResp.Content.ReadAsStringAsync(ct)}");
        }

        var readSas = BuildBlobSas(storageAccount, accountKey, "orgs", blobName, "r", TimeSpan.FromDays(30));
        return $"{blobUrl}?{readSas}";
    }

    public async Task<IReadOnlyList<string>> WhatIfAsync(
        string resourceGroup,
        string deploymentName,
        JsonObject template,
        IReadOnlyDictionary<string, object> parameters,
        CancellationToken ct)
    {
        var payload = BuildDeploymentPayload(template, parameters);
        var url = $"/subscriptions/{SubscriptionId}/resourcegroups/{Uri.EscapeDataString(resourceGroup)}/providers/Microsoft.Resources/deployments/{Uri.EscapeDataString(deploymentName)}/whatIf?api-version=2024-03-01";
        using var resp = await SendArmAsync(HttpMethod.Post, url, payload, ct).ConfigureAwait(false);
        string finalJson;
        if (resp.StatusCode == HttpStatusCode.Accepted && resp.Headers.Location is { } loc)
        {
            finalJson = await PollAsyncOperationAsync(loc.ToString(), ct).ConfigureAwait(false);
        }
        else if (resp.IsSuccessStatusCode)
        {
            finalJson = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidOperationException($"ARM What-If failed (HTTP {(int)resp.StatusCode}): {await resp.Content.ReadAsStringAsync(ct)}");
        }

        var changes = new List<string>();
        using var doc = JsonDocument.Parse(finalJson);
        if (doc.RootElement.TryGetProperty("properties", out var props)
            && props.TryGetProperty("changes", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var ch in arr.EnumerateArray())
            {
                var kind = ch.TryGetProperty("changeType", out var ctEl) ? ctEl.GetString() : "Change";
                var rid = ch.TryGetProperty("resourceId", out var idEl) ? idEl.GetString() : "";
                changes.Add($"[{kind}] {rid}");
            }
        }
        return changes;
    }

    public async Task<IReadOnlyDictionary<string, string>> DeployAsync(
        string resourceGroup,
        string deploymentName,
        JsonObject template,
        IReadOnlyDictionary<string, object> parameters,
        TextWriter progress,
        CancellationToken ct)
    {
        var payload = BuildDeploymentPayload(template, parameters);
        var depUrl = $"/subscriptions/{SubscriptionId}/resourcegroups/{Uri.EscapeDataString(resourceGroup)}/providers/Microsoft.Resources/deployments/{Uri.EscapeDataString(deploymentName)}?api-version=2024-03-01";
        using (var resp = await SendArmAsync(HttpMethod.Put, depUrl, payload, ct).ConfigureAwait(false))
        {
            if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.Accepted)
                throw new InvalidOperationException($"ARM deployment failed to start (HTTP {(int)resp.StatusCode}): {await resp.Content.ReadAsStringAsync(ct)}");
        }

        progress.WriteLine("Deploying Azure resources (Container Apps Environment + PostgreSQL 16 + Container App)...");
        string lastState = "";
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            using var poll = await SendArmAsync(HttpMethod.Get, depUrl, null, ct).ConfigureAwait(false);
            var text = await poll.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!poll.IsSuccessStatusCode)
                throw new InvalidOperationException($"Failed polling deployment status (HTTP {(int)poll.StatusCode}): {text}");

            using var doc = JsonDocument.Parse(text);
            var props = doc.RootElement.GetProperty("properties");
            var state = props.TryGetProperty("provisioningState", out var ps) ? (ps.GetString() ?? "") : "";
            if (state != lastState)
            {
                progress.WriteLine($"  deployment state: {state}");
                lastState = state;
            }
            if (string.Equals(state, "Succeeded", StringComparison.OrdinalIgnoreCase))
            {
                var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
                if (props.TryGetProperty("outputs", out var outs) && outs.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in outs.EnumerateObject())
                    {
                        if (prop.Value.TryGetProperty("value", out var v))
                            outputs[prop.Name] = v.ToString();
                    }
                }
                return outputs;
            }
            if (state is "Failed" or "Canceled")
            {
                var err = props.TryGetProperty("error", out var e) ? e.ToString() : text;
                throw new InvalidOperationException($"ARM deployment {state}: {err}");
            }
        }
    }

    public async Task AssignFoundryRoleAsync(string foundryResourceId, string principalId, CancellationToken ct)
    {
        var assignmentId = Guid.NewGuid().ToString();
        var cleanScope = foundryResourceId.Trim().TrimStart('/');
        var roleDefId = $"/subscriptions/{SubscriptionId}/providers/Microsoft.Authorization/roleDefinitions/{AzureDeploy.CognitiveServicesUserRoleId}";
        var url = $"/{cleanScope}/providers/Microsoft.Authorization/roleAssignments/{assignmentId}?api-version=2022-04-01";
        var body = JsonSerializer.Serialize(new
        {
            properties = new { roleDefinitionId = roleDefId, principalId, principalType = "ServicePrincipal" }
        });
        using var resp = await SendArmAsync(HttpMethod.Put, url, body, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.Conflict)
            throw new InvalidOperationException($"Failed to assign Foundry RBAC role (HTTP {(int)resp.StatusCode}): {await resp.Content.ReadAsStringAsync(ct)}");
    }

    public async Task DeleteResourceGroupAsync(string resourceGroup, TextWriter progress, CancellationToken ct)
    {
        var rgUrl = $"/subscriptions/{SubscriptionId}/resourcegroups/{Uri.EscapeDataString(resourceGroup)}?api-version=2022-09-01";
        using var resp = await SendArmAsync(HttpMethod.Delete, rgUrl, null, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            progress.WriteLine($"Resource group '{resourceGroup}' does not exist.");
            return;
        }
        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.Accepted)
            throw new InvalidOperationException($"Failed to delete resource group '{resourceGroup}' (HTTP {(int)resp.StatusCode}): {await resp.Content.ReadAsStringAsync(ct)}");

        if (resp.Headers.Location is { } loc)
            await PollAsyncOperationAsync(loc.ToString(), ct).ConfigureAwait(false);
    }

    private async Task<string> PollAsyncOperationAsync(string locationUrl, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            using var resp = await SendArmAsync(HttpMethod.Get, locationUrl, null, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.Accepted) continue;
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Azure async operation failed (HTTP {(int)resp.StatusCode}): {text}");
            return text;
        }
    }

    private static string BuildDeploymentPayload(JsonObject template, IReadOnlyDictionary<string, object> parameters)
    {
        var paramNode = new JsonObject();
        foreach (var (k, v) in parameters)
            paramNode[k] = new JsonObject { ["value"] = JsonValue.Create(v) };
        var body = new JsonObject
        {
            ["properties"] = new JsonObject
            {
                ["mode"] = "Incremental",
                ["template"] = template.DeepClone(),
                ["parameters"] = paramNode
            }
        };
        return body.ToJsonString();
    }

    private static string BuildBlobSas(string account, string keyBase64, string container, string blob, string perms, TimeSpan lifetime)
    {
        const string sv = "2022-11-02";
        var st = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var se = DateTimeOffset.UtcNow.Add(lifetime).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var canonical = $"/blob/{account}/{container}/{blob}";
        var stringToSign = string.Join('\n', [perms, st, se, canonical, "", "", "https", sv, "b", "", "", "", "", "", "", ""]);
        using var hmac = new HMACSHA256(Convert.FromBase64String(keyBase64));
        var sig = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(stringToSign)));
        return $"sp={Uri.EscapeDataString(perms)}&st={Uri.EscapeDataString(st)}&se={Uri.EscapeDataString(se)}&spr=https&sv={sv}&sr=b&sig={Uri.EscapeDataString(sig)}";
    }

    public void Dispose() => _http.Dispose();
}
