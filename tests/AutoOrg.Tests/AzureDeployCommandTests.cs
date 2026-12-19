using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Cli;

namespace AutoOrg.Tests;

public class AzureDeployCommandTests
{
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void AzureArmTemplates_AreValidJson_RequireAllowedCidr_And_MatchServerImage()
    {
        var embedded = AzureDeploy.ReadEmbeddedTemplate();
        Assert.False(string.IsNullOrWhiteSpace(embedded));

        foreach (var rel in new[] { "infra/azure/aca/azuredeploy.json", "infra/azure/vm/azuredeploy.json" })
        {
            var raw = File.ReadAllText(Path.Combine(RepoRoot, rel));
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            Assert.Contains("deploymentTemplate.json", root.GetProperty("$schema").GetString());

            var parameters = root.GetProperty("parameters");
            Assert.Equal(AzureDeploy.DefaultImage, parameters.GetProperty("imageUri").GetProperty("defaultValue").GetString());

            // No hardcoded repo examples, redundant kind/mode selectors, or split-brain replica knobs
            Assert.False(parameters.TryGetProperty("exampleOrg", out _), $"{rel}: must not hardcode exampleOrg");
            Assert.False(parameters.TryGetProperty("orgKind", out _), $"{rel}: must infer org kind from orgSourceUrl");
            Assert.False(parameters.TryGetProperty("serverMode", out _), $"{rel}: must derive mode from orgSourceUrl");
            Assert.False(parameters.TryGetProperty("minReplicas", out _), $"{rel}: must not expose non-clustered minReplicas");
            Assert.False(parameters.TryGetProperty("maxReplicas", out _), $"{rel}: must not expose non-clustered maxReplicas");

            // Safe defaults: api mode (empty orgSourceUrl), mockTools=false, proofPolicy=""
            Assert.Equal("", parameters.GetProperty("orgSourceUrl").GetProperty("defaultValue").GetString());
            Assert.False(parameters.GetProperty("mockTools").GetProperty("defaultValue").GetBoolean());
            Assert.Equal("", parameters.GetProperty("proofPolicy").GetProperty("defaultValue").GetString());

            // Security invariant: allowedCidr MUST NOT default to 0.0.0.0/0
            var cidrParam = parameters.GetProperty("allowedCidr");
            Assert.False(cidrParam.TryGetProperty("defaultValue", out _), $"{rel}: allowedCidr must be required with no defaultValue");

            var outputs = root.GetProperty("outputs");
            Assert.True(outputs.TryGetProperty("appUrl", out _), $"{rel}: missing appUrl output");
            Assert.True(outputs.TryGetProperty("uiUrl", out _), $"{rel}: missing uiUrl output");
            Assert.True(outputs.TryGetProperty("docsUrl", out _), $"{rel}: missing docsUrl output");
            Assert.True(outputs.TryGetProperty("managedIdentityPrincipalId", out _), $"{rel}: missing managedIdentityPrincipalId output");
        }
    }

    [Fact]
    public void AzureDeploy_Parse_ValidatesFlagsCidrsModesAndSubscriptionResolution()
    {
        Assert.IsType<AzureDeployParseResult.Help>(AzureDeploy.Parse(["azure", "--help"], forceDestroy: false));
        Assert.IsType<AzureDeployParseResult.Error>(AzureDeploy.Parse(["azure", "--allowed-cidr", "not-a-cidr"], forceDestroy: false));
        Assert.IsType<AzureDeployParseResult.Error>(AzureDeploy.Parse(["azure", "--mode", "bogus"], forceDestroy: false));
        Assert.IsType<AzureDeployParseResult.Error>(AzureDeploy.Parse(["azure", "--model-provider", "bedrock"], forceDestroy: false));
        Assert.IsType<AzureDeployParseResult.Error>(AzureDeploy.Parse(["azure", "desk.aorg", "--mode", "api"], forceDestroy: false));
        Assert.IsType<AzureDeployParseResult.Error>(AzureDeploy.Parse(["azure", "--mode", "appliance"], forceDestroy: false));
        Assert.IsType<AzureDeployParseResult.Error>(AzureDeploy.Parse(["azure", "--proof-policy", "bogus"], forceDestroy: false));

        var apiDefault = Assert.IsType<AzureDeployParseResult.Ok>(AzureDeploy.Parse(["azure", "--location", "westus"], forceDestroy: false));
        Assert.Equal("api", apiDefault.Options.ServerMode);
        Assert.Null(apiDefault.Options.OrgPath);
        Assert.False(apiDefault.Options.MockTools);

        var ok = Assert.IsType<AzureDeployParseResult.Ok>(AzureDeploy.Parse([
            "azure", "desk.aorg",
            "-g", "my-rg",
            "--name", "desk-app",
            "-l", "eastus2",
            "--proof-policy", "strict-formal",
            "--mock-tools",
            "--model-provider", "foundry",
            "--model-id", "gpt-5.4-mini",
            "--judge-model-id", "Decision-1.1",
            "--judge-mode", "native_decisions",
            "--foundry-endpoint", "https://f.cognitiveservices.azure.com",
            "--allowed-cidr", "203.0.113.10/32",
            "--tag", "env=prod",
            "--dry-run"
        ], forceDestroy: false));

        Assert.Equal("desk.aorg", ok.Options.OrgPath);
        Assert.Equal("my-rg", ok.Options.ResourceGroup);
        Assert.Equal("desk-app", ok.Options.AppName);
        Assert.Equal("eastus2", ok.Options.Location);
        Assert.Equal("appliance", ok.Options.ServerMode);
        Assert.Equal("strict_formal", ok.Options.ProofPolicy);
        Assert.True(ok.Options.MockTools);
        Assert.Equal("foundry", ok.Options.ModelProvider);
        Assert.Equal("Decision-1.1", ok.Options.JudgeModelId);
        Assert.Equal("native_decisions", ok.Options.JudgeMode);
        Assert.Equal("203.0.113.10/32", ok.Options.AllowedCidr);
        Assert.Equal("prod", ok.Options.Tags["env"]);
        Assert.True(ok.Options.DryRun);

        // Subscription resolution from az profile file
        var tmpProfile = Path.Combine(Path.GetTempPath(), $"az-prof-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tmpProfile, """{"subscriptions":[{"id":"sub-1","isDefault":false},{"id":"sub-default","isDefault":true}]}""");
            Assert.Equal("sub-default", AzureDeploy.ResolveSubscriptionId(null, null, tmpProfile));
            Assert.Equal("sub-env", AzureDeploy.ResolveSubscriptionId(null, "sub-env", tmpProfile));
            Assert.Equal("sub-flag", AzureDeploy.ResolveSubscriptionId("sub-flag", "sub-env", tmpProfile));
        }
        finally
        {
            try { File.Delete(tmpProfile); } catch { }
        }
    }

    private sealed class FakeAzureCloud : IAzureCloud
    {
        public string SubscriptionId => "00000000-0000-0000-0000-000000000001";
        public int EnsureRgCalls { get; private set; }
        public int UploadCalls { get; private set; }
        public int WhatIfCalls { get; private set; }
        public int DeployCalls { get; private set; }
        public int DeleteCalls { get; private set; }
        public (string FoundryId, string PrincipalId)? AssignedRole { get; private set; }
        public IReadOnlyDictionary<string, object>? LastParameters { get; private set; }

        public Task EnsureResourceGroupAsync(string resourceGroup, string location, IReadOnlyDictionary<string, string> tags, CancellationToken ct)
        {
            EnsureRgCalls++;
            return Task.CompletedTask;
        }

        public Task<string> UploadOrgBundleAsync(string resourceGroup, string location, string storageAccount, string blobName, byte[] body, CancellationToken ct)
        {
            UploadCalls++;
            return Task.FromResult($"https://{storageAccount}.blob.core.windows.net/orgs/{blobName}?sv=test");
        }

        public Task<IReadOnlyList<string>> WhatIfAsync(string resourceGroup, string deploymentName, JsonObject template, IReadOnlyDictionary<string, object> parameters, CancellationToken ct)
        {
            WhatIfCalls++;
            LastParameters = parameters;
            return Task.FromResult<IReadOnlyList<string>>(["[Create] /subscriptions/.../containerApps/auto-org"]);
        }

        public Task<IReadOnlyDictionary<string, string>> DeployAsync(string resourceGroup, string deploymentName, JsonObject template, IReadOnlyDictionary<string, object> parameters, TextWriter progress, CancellationToken ct)
        {
            DeployCalls++;
            LastParameters = parameters;
            return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>
            {
                ["appUrl"] = "https://auto-org.westus.azurecontainerapps.io",
                ["uiUrl"] = "https://auto-org.westus.azurecontainerapps.io/ui",
                ["docsUrl"] = "https://auto-org.westus.azurecontainerapps.io/docs",
                ["managedIdentityPrincipalId"] = "principal-guid-123"
            });
        }

        public Task AssignFoundryRoleAsync(string foundryResourceId, string principalId, CancellationToken ct)
        {
            AssignedRole = (foundryResourceId, principalId);
            return Task.CompletedTask;
        }

        public Task DeleteResourceGroupAsync(string resourceGroup, TextWriter progress, CancellationToken ct)
        {
            DeleteCalls++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task AzureDeployRunner_DryRun_MasksSecrets_And_RealDeploy_UploadsBundleAndAssignsFoundryRbac()
    {
        var specPath = Path.Combine(RepoRoot, "examples/learning-curve/01-hello-actor.aorg");
        const string secretPg = "SuperSecretPgPass1234";
        const string secretAdmin = "SuperSecretAdminKey123456";
        const string secretOr = "sk-or-secret-value-999";

        // 1. Dry-run calls WhatIf, never uploads or deploys, and NEVER prints secret values
        var dryCloud = new FakeAzureCloud();
        var dryOut = new StringWriter();
        var dryErr = new StringWriter();
        var dryOpts = Assert.IsType<AzureDeployParseResult.Ok>(AzureDeploy.Parse([
            "azure", specPath,
            "--location", "westus",
            "--allowed-cidr", "198.51.100.5/32",
            "--model-provider", "openrouter",
            "--openrouter-api-key", secretOr,
            "--postgres-password", secretPg,
            "--admin-api-key", secretAdmin,
            "--dry-run"
        ], forceDestroy: false)).Options;

        int dryRc = await AzureDeployRunner.ExecuteAsync(dryOpts, dryCloud, dryOut, dryErr, CancellationToken.None);
        Assert.Equal(0, dryRc);
        Assert.Equal(1, dryCloud.WhatIfCalls);
        Assert.Equal(0, dryCloud.UploadCalls);
        Assert.Equal(0, dryCloud.DeployCalls);
        var dryText = dryOut.ToString();
        Assert.DoesNotContain(secretPg, dryText);
        Assert.DoesNotContain(secretAdmin, dryText);
        Assert.DoesNotContain(secretOr, dryText);
        Assert.Contains("adminApiKey = ***", dryText);
        Assert.Contains("postgresAdminPassword = ***", dryText);
        Assert.Contains("openRouterApiKey = ***", dryText);

        // 2. Real deploy verifies .aorg -> uploads .orgir.json -> deploys -> assigns Foundry Managed Identity RBAC
        var realCloud = new FakeAzureCloud();
        var realOut = new StringWriter();
        var realErr = new StringWriter();
        var foundryArmId = "/subscriptions/sub1/resourceGroups/rg1/providers/Microsoft.CognitiveServices/accounts/my-foundry";
        var realOpts = Assert.IsType<AzureDeployParseResult.Ok>(AzureDeploy.Parse([
            "azure", specPath,
            "--location", "westus",
            "--model-provider", "foundry",
            "--foundry-endpoint", "https://my-foundry.cognitiveservices.azure.com",
            "--foundry-resource-id", foundryArmId,
            "--model-id", "gpt-5.4-mini",
            "--judge-model-id", "Decision-1.1",
            "--judge-mode", "native_decisions"
        ], forceDestroy: false)).Options;

        int realRc = await AzureDeployRunner.ExecuteAsync(
            realOpts, realCloud, realOut, realErr, CancellationToken.None,
            callerCidr: _ => Task.FromResult("203.0.113.7/32"));
        Assert.Equal(0, realRc);
        Assert.Equal(1, realCloud.UploadCalls);
        Assert.Equal(1, realCloud.DeployCalls);
        Assert.Equal((foundryArmId, "principal-guid-123"), realCloud.AssignedRole);
        Assert.False(realCloud.LastParameters!.ContainsKey("exampleOrg"));
        Assert.False(realCloud.LastParameters!.ContainsKey("orgKind"));
        Assert.False(realCloud.LastParameters!.ContainsKey("serverMode"));
        Assert.Contains(".orgir.json?sv=test", realCloud.LastParameters!["orgSourceUrl"].ToString());
        Assert.Equal("dev", realCloud.LastParameters!["proofPolicy"]);
        Assert.Contains("https://auto-org.westus.azurecontainerapps.io", realOut.ToString());
        Assert.Contains("/docs", realOut.ToString());

        // 2b. Default api-mode deploy (no org path) omits orgSourceUrl and proofPolicy
        var apiCloud = new FakeAzureCloud();
        var apiOpts = Assert.IsType<AzureDeployParseResult.Ok>(AzureDeploy.Parse([
            "azure", "--location", "westus", "--allowed-cidr", "203.0.113.7/32"
        ], forceDestroy: false)).Options;
        Assert.Equal(0, await AzureDeployRunner.ExecuteAsync(apiOpts, apiCloud, new StringWriter(), new StringWriter(), CancellationToken.None));
        Assert.Equal(0, apiCloud.UploadCalls);
        Assert.False(apiCloud.LastParameters!.ContainsKey("orgSourceUrl"));
        Assert.False(apiCloud.LastParameters!.ContainsKey("proofPolicy"));

        // 3. Destroy / undeploy deletes the resource group
        var delCloud = new FakeAzureCloud();
        var delOpts = Assert.IsType<AzureDeployParseResult.Ok>(AzureDeploy.Parse(["azure", "-g", "auto-org-rg"], forceDestroy: true)).Options;
        int delRc = await AzureDeployRunner.ExecuteAsync(delOpts, delCloud, new StringWriter(), new StringWriter(), CancellationToken.None);
        Assert.Equal(0, delRc);
        Assert.Equal(1, delCloud.DeleteCalls);

        // 4. CLI routing for `aorg deploy azure --help` and `aorg deploy --help`
        var swOut = new StringWriter();
        var swErr = new StringWriter();
        Assert.Equal(0, await AorgCliRunner.RunAsync(["deploy", "azure", "--help"], swOut, swErr));
        Assert.Contains("aorg deploy azure", swOut.ToString());
        var swBoth = new StringWriter();
        Assert.Equal(0, await AorgCliRunner.RunAsync(["deploy", "--help"], swBoth, swErr));
        Assert.Contains("aws|azure", swBoth.ToString());
    }

    [Fact]
    public void AzureArmTemplates_EmitWildcardModelAndDecisionTiers_ForCustomSpecTiers()
    {
        var embedded = AzureDeploy.ReadEmbeddedTemplate();
        var acaFile = File.ReadAllText(Path.Combine(RepoRoot, "infra/azure/aca/azuredeploy.json"));
        Assert.Equal(acaFile, embedded);

        foreach (var rel in new[] { "infra/azure/aca/azuredeploy.json", "infra/azure/vm/azuredeploy.json" })
        {
            var raw = File.ReadAllText(Path.Combine(RepoRoot, rel));
            using var doc = JsonDocument.Parse(raw);
            var vars = doc.RootElement.GetProperty("variables");
            var script = vars.TryGetProperty("initScript", out var initEl)
                ? initEl.GetString()!
                : vars.GetProperty("cloudInit").GetString()!;

            Assert.Contains("[models.tiers.\"*\"]", script, StringComparison.Ordinal);
            Assert.Contains("[judges.decision_tiers.\"*\"]", script, StringComparison.Ordinal);
            Assert.DoesNotContain("[models.tiers.\"fast-llm\"]", script, StringComparison.Ordinal);
            Assert.DoesNotContain("[models.tiers.\"support-llm\"]", script, StringComparison.Ordinal);
            Assert.DoesNotContain("[judges.decision_tiers.\"fast-judge\"]", script, StringComparison.Ordinal);
        }

        // Verify the emitted wildcard TOML shape parses and resolves arbitrary custom tiers (e.g., chat-llm, org-llm, fast-judge)
        var parsed = AutoOrg.Core.OrgBindingsLoader.Parse("""
            [foundry]
            endpoint = "https://example.cognitiveservices.azure.com"

            [models.tiers."*"]
            provider = "foundry"
            deployment = "gpt-5.4-mini"

            [judges.decision_tiers."*"]
            provider = "foundry"
            deployment = "Decision-1.1"
            mode = "native_decisions"
            """);
        var spec = AutoOrg.Core.AorgParser.Parse("""
            org CustomTiers version "0.1.0" {
              msg Req(id: Id, body: Str)
              msg Out(id: Id, body: Str)
              judge Screen(body: Str) {
                model: decision_tier("custom-judge")
                questions { ok: noul("ok") }
              }
              agent ChatAgent {
                harness { model: tier("chat-llm"), max_turns: 2 }
                receives: [Req]
                emits: [Out -> Gate]
                directive: "reply"
              }
              actor Gate keyed_by(id: Id) {
                state { done: Bool = false }
                on r: Req from Customer {
                  let j = judge Screen(r.body)
                  emit Req(id, r.body) -> ChatAgent
                }
                on o: Out from ChatAgent { done = true }
              }
            }
            """);
        var cfg = AutoOrg.Runtime.OrgRuntimeConfig.FromParsed(parsed, spec, baseDirectory: null);

        Assert.True(cfg.TryResolveModelTier("chat-llm", out var chatTier));
        Assert.Equal("gpt-5.4-mini", chatTier.Deployment);
        Assert.True(cfg.TryResolveModelTier("org-llm", out var orgTier));
        Assert.Equal("gpt-5.4-mini", orgTier.Deployment);
        Assert.True(cfg.TryResolveDecisionTier("custom-judge", out var judgeTier));
        Assert.Equal("Decision-1.1", judgeTier.Deployment);

        // Judge startup validation passes via wildcard decision tier
        AutoOrg.Server.ApplianceHostBuilder.ValidateJudgeBindings(spec, cfg);
    }
}
