using System.Diagnostics;
using System.Text.Json.Nodes;
using AutoOrg.Cli;

namespace AutoOrg.Tests;

public class GcpDeployCommandTests
{
    [Fact]
    public void Parse_ReadsFlags()
    {
        var parsed = GcpDeploy.Parse(
            ["gcp", "org.aorg", "--dry-run", "--project", "p1", "--region", "us-west1", "--stack", "orders", "--platform", "Compute",
             "--instance-count", "3", "--orleans-provider", "Redis", "--domain", "aorg.example.com", "--allowed-cidr", "203.0.113.4/32"],
            forceDestroy: false);

        var ok = Assert.IsType<GcpDeployParseResult.Ok>(parsed).Options;
        Assert.True(ok.DryRun);
        Assert.False(ok.Destroy);
        Assert.Equal("p1", ok.Project);
        Assert.Equal("us-west1", ok.Region);
        Assert.Equal("orders", ok.StackName);
        Assert.Equal("compute", ok.Platform);
        Assert.Equal(3, ok.InstanceCount);
        Assert.Equal("redis", ok.OrleansProvider);
        Assert.Equal("aorg.example.com", ok.Domain);
        Assert.Equal("203.0.113.4/32", ok.AllowedCidr);
        Assert.Equal("org.aorg", ok.OrgPath);
        Assert.Equal("auto-org", ok.Labels["project"]);
        Assert.False(ok.LabelsSet);
    }

    [Fact]
    public void Parse_OrleansSelectsComputeAndRejectsCloudRun()
    {
        var implied = Assert.IsType<GcpDeployParseResult.Ok>(GcpDeploy.Parse(["gcp", "--orleans-provider", "postgres"], forceDestroy: false));
        Assert.Equal("compute", implied.Options.Platform);

        var rejected = Assert.IsType<GcpDeployParseResult.Error>(
            GcpDeploy.Parse(["gcp", "--orleans-provider", "postgres", "--platform", "cloudrun"], forceDestroy: false));
        Assert.Contains("--platform compute", rejected.Message);
    }

    [Theory]
    [InlineData("Auto-org")]
    [InlineData("1org")]
    [InlineData("org-")]
    [InlineData("a")]
    [InlineData("a-very-long-stack-name-x")]
    [InlineData("org_name")]
    public void Parse_RejectsStackNamesThatAreNotResourceNames(string stack)
    {
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--stack", stack], forceDestroy: false));
    }

    [Fact]
    public void Parse_RejectsBadValues()
    {
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--allowed-cidr", "203.0.113.4"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--model-provider", "bedrock"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--platform", "gke"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--instance-count", "0"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--var", "noequals"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--var", "instance_count=two"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--var", "azure_client_secret=x"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "org.yaml"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["aws"], forceDestroy: false));
    }

    [Fact]
    public void Parse_DestroyAndUndeploy_DoNotTakeAnOrgPath()
    {
        Assert.True(Assert.IsType<GcpDeployParseResult.Ok>(GcpDeploy.Parse(["gcp", "--destroy"], forceDestroy: false)).Options.Destroy);
        Assert.True(Assert.IsType<GcpDeployParseResult.Ok>(GcpDeploy.Parse(["gcp"], forceDestroy: true)).Options.Destroy);
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--destroy", "org.aorg"], forceDestroy: false));
    }

    [Fact]
    public void Parse_ParityFlags_VertexMockToolsCloudRunSizingAndDbPool()
    {
        var parsed = GcpDeploy.Parse(
            ["gcp", "--model-provider", "Vertex", "--model-id", "gemini-3.5-flash", "--vertex-location", "us-central1",
             "--mock-tools", "--cpu", "2", "--memory", "4Gi", "--concurrency", "250", "--db-max-pool-size", "100",
             "--allowed-cidr", "203.0.113.4/32"],
            forceDestroy: false);

        var ok = Assert.IsType<GcpDeployParseResult.Ok>(parsed).Options;
        Assert.Equal("vertex", ok.ModelProvider);
        Assert.Equal("gemini-3.5-flash", ok.ModelId);
        Assert.Equal("us-central1", ok.VertexLocation);
        Assert.True(ok.MockTools);
        Assert.Equal("2", ok.CloudRunCpu);
        Assert.Equal("4Gi", ok.CloudRunMemory);
        Assert.Equal(250, ok.CloudRunConcurrency);
        Assert.Equal(100, ok.DbMaxPoolSize);

        var disabled = Assert.IsType<GcpDeployParseResult.Ok>(GcpDeploy.Parse(["gcp", "--no-mock-tools", "--db-max-pool-size", "0"], forceDestroy: false)).Options;
        Assert.False(disabled.MockTools);
        Assert.Equal(0, disabled.DbMaxPoolSize);
    }

    [Fact]
    public void Parse_RejectsInvalidParityFlagValues()
    {
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--cpu", "3"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--cpu", "0.5"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--memory", "1GB"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--memory", "0Mi"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--memory", "big"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--concurrency", "0"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--concurrency", "1001"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--db-max-pool-size", "3"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--db-max-pool-size", "201"], forceDestroy: false));
    }

    [Fact]
    public void Parse_VarValuesAreTyped()
    {
        var ok = Assert.IsType<GcpDeployParseResult.Ok>(GcpDeploy.Parse(
            ["gcp", "--var", "lb_timeout_sec=600", "--var", "load_balancer=false", "--var", "mock_tools=true",
             "--var", "cloudrun_concurrency=250", "--var", "db_tier=db-g1-small", "--var", "db_max_pool_size=16",
             "--var", "zones=us-central1-a, us-central1-b"],
            forceDestroy: false)).Options;
        Assert.Equal(600, ok.ExtraVariables["lb_timeout_sec"].GetValue<long>());
        Assert.False(ok.ExtraVariables["load_balancer"].GetValue<bool>());
        Assert.True(ok.ExtraVariables["mock_tools"].GetValue<bool>());
        Assert.Equal(250, ok.ExtraVariables["cloudrun_concurrency"].GetValue<long>());
        Assert.Equal("db-g1-small", ok.ExtraVariables["db_tier"].GetValue<string>());
        Assert.Equal(16, ok.ExtraVariables["db_max_pool_size"].GetValue<long>());
        Assert.Equal(2, ok.ExtraVariables["zones"].AsArray().Count);

        var badPool = Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(
            ["gcp", "--var", "db_max_pool_size=sixteen"], forceDestroy: false));
        Assert.Contains("db_max_pool_size", badPool.Message);
    }

    [Fact]
    public void ResolveProjectAndRegion_PreferFlagsThenEnvironment()
    {
        Assert.Equal("flag", GcpDeploy.ResolveProject("flag", "env", "sdk", "sa"));
        Assert.Equal("env", GcpDeploy.ResolveProject(" ", "env", "sdk", "sa"));
        Assert.Equal("sdk", GcpDeploy.ResolveProject(null, null, "sdk", "sa"));
        Assert.Equal("sa", GcpDeploy.ResolveProject(null, null, null, "sa"));
        Assert.Null(GcpDeploy.ResolveProject(null, null, null, null));
        Assert.Equal("europe-west1", GcpDeploy.ResolveRegion("europe-west1", "us-west1", "us-east1"));
        Assert.Equal("us-west1", GcpDeploy.ResolveRegion(null, "us-west1", "us-east1"));
        Assert.Equal("us-central1", GcpDeploy.ResolveRegion(null, null, null));
    }

    [Fact]
    public void DefaultStateBucket_IsLowercaseAndFitsTheNameLimit()
    {
        Assert.Equal("my-project-aorg-tfstate", GcpDeploy.DefaultStateBucket("My-Project"));
        var name = GcpDeploy.DefaultStateBucket(new string('p', 60));
        Assert.True(name.Length <= 63);
        Assert.False(name.EndsWith('-'));
    }

    [Fact]
    public void Planner_CreateNeedsAllowedCidr()
    {
        var options = Options();
        Assert.Throws<InvalidOperationException>(() => GcpDeployPlanner.Build(options, "p1", "us-central1", previous: null, orgFile: null));

        var vars = GcpDeployPlanner.Build(options with { AllowedCidr = "203.0.113.4/32" }, "p1", "us-central1", previous: null, orgFile: "/tmp/org.orgir.json");
        Assert.Equal("p1", (string?)vars["project_id"]);
        Assert.Equal("auto-org", (string?)vars["name"]);
        Assert.Equal("203.0.113.4/32", (string?)vars["allowed_cidr"]);
        Assert.Equal("/tmp/org.orgir.json", (string?)vars["org_file"]);
        Assert.Equal("auto-org", (string?)vars["project_label"]);
        Assert.Empty(vars["labels"]!.AsObject());
        Assert.Null(vars["platform"]);
    }

    [Fact]
    public void Planner_UpdateKeepsPreviousValuesAndResetsTheOrg()
    {
        var previous = new JsonObject
        {
            ["project_id"] = "p1",
            ["allowed_cidr"] = "198.51.100.0/24",
            ["platform"] = "compute",
            ["orleans_provider"] = "none",
            ["instance_count"] = 2,
            ["org_file"] = "/old/org.orgir.json",
            ["project_label"] = "orders",
            ["labels"] = new JsonObject { ["env"] = "prod" },
            ["azure_client_secret"] = "leaked"
        };
        var vars = GcpDeployPlanner.Build(Options() with { InstanceCount = 3 }, "p1", "us-central1", previous, orgFile: null);

        Assert.Equal("198.51.100.0/24", (string?)vars["allowed_cidr"]);
        Assert.Equal("compute", (string?)vars["platform"]);
        Assert.Equal("none", (string?)vars["orleans_provider"]);
        Assert.Equal(3, (int)vars["instance_count"]!);
        Assert.Equal("", (string?)vars["org_file"]);
        Assert.Equal("orders", (string?)vars["project_label"]);
        Assert.Equal("prod", (string?)vars["labels"]!["env"]);
        Assert.Null(vars["azure_client_secret"]);
        Assert.Equal("/old/org.orgir.json", (string?)previous["org_file"]);
    }

    [Fact]
    public void Planner_LabelsReplaceTheSavedLabelsOnlyWhenPassed()
    {
        var previous = new JsonObject { ["project_id"] = "p1", ["allowed_cidr"] = "198.51.100.0/24", ["project_label"] = "orders", ["labels"] = new JsonObject { ["env"] = "prod" } };
        var parsed = Assert.IsType<GcpDeployParseResult.Ok>(GcpDeploy.Parse(["gcp", "--label", "project=auto-org-gcp-test", "--label", "team=core"], forceDestroy: false)).Options;
        var vars = GcpDeployPlanner.Build(parsed, "p1", "us-central1", previous, orgFile: null);
        Assert.Equal("auto-org-gcp-test", (string?)vars["project_label"]);
        Assert.Equal("core", (string?)vars["labels"]!["team"]);
        Assert.Null(vars["labels"]!["env"]);
    }

    [Fact]
    public void Planner_ProjectCannotChangeThroughVar()
    {
        var options = Options() with
        {
            AllowedCidr = "203.0.113.4/32",
            ExtraVariables = new Dictionary<string, JsonNode> { ["project_id"] = JsonValue.Create("other")! }
        };
        Assert.Throws<InvalidOperationException>(() => GcpDeployPlanner.Build(options, "p1", "us-central1", null, null));
    }

    [Fact]
    public void Format_RedactsSecrets()
    {
        var vars = new JsonObject { ["allowed_cidr"] = "203.0.113.4/32", ["db_password"] = "hunter2", ["instance_count"] = 2 };
        var text = GcpDeployPlanner.Format("auto-org", "p1", "us-central1", "gs://b/auto-org", "embedded", vars, secretSet: true);
        Assert.Contains("allowed_cidr=203.0.113.4/32", text);
        Assert.Contains("instance_count=2", text);
        Assert.Contains("db_password=***", text);
        Assert.Contains("azure_client_secret=***", text);
        Assert.DoesNotContain("hunter2", text);
    }

    [Fact]
    public void EmbeddedModule_HasPinnedProvidersAndEveryVariableTheCliSets()
    {
        var files = GcpDeployRunner.EmbeddedModuleFiles().ToDictionary(f => f.RelativePath, f => f.Content);
        Assert.Contains("templates/start.sh", files.Keys);
        Assert.Contains("templates/aorg.toml.tftpl", files.Keys);
        Assert.Contains(".terraform.lock.hcl", files.Keys);
        Assert.Matches("version\\s*=\\s*\"\\d+\\.\\d+\\.\\d+\"", files["versions.tf"]);
        Assert.DoesNotContain("backend \"", files["versions.tf"]);

        // Cloud Run must not run two revisions against one json_dir bucket, secret rotation must roll the servers,
        // and api mode cannot join an Orleans mesh.
        Assert.Contains("replace_triggered_by", files["cloudrun.tf"]);
        Assert.Contains("var.cloudrun_cpu", files["cloudrun.tf"]);
        Assert.Contains("var.cloudrun_memory", files["cloudrun.tf"]);
        Assert.Contains("var.cloudrun_concurrency", files["cloudrun.tf"]);
        Assert.Contains("google_project_iam_member.runtime_vertex", files["cloudrun.tf"]);
        Assert.Contains("google_project_iam_member.runtime_vertex", files["compute.tf"]);
        Assert.Contains("secret_versions", files["compute.tf"]);
        Assert.Contains("azure_client_secret[*].name", files["compute.tf"]);
        Assert.Contains("!local.api_mode || !local.use_orleans", files["main.tf"]);
        Assert.Contains("roles/aiplatform.user", files["main.tf"]);
        Assert.Contains("aiplatform.googleapis.com", files["main.tf"]);
        Assert.Contains("GOOGLE_CLOUD_PROJECT", files["main.tf"]);
        Assert.Contains("GOOGLE_CLOUD_LOCATION", files["main.tf"]);
        Assert.Contains("AORG_MOCK_TOOLS", files["main.tf"]);
        Assert.Contains("AORG_PG_MAX_POOL_SIZE", files["main.tf"]);
        Assert.Contains("cloudrun_memory_bounds", files["main.tf"]);
        Assert.Contains("cloudrun_memory_mib", files["main.tf"]);
        Assert.Contains("[vertex]", files["templates/aorg.toml.tftpl"]);
        Assert.Contains("provider = \"vertex\"", files["templates/aorg.toml.tftpl"]);
        Assert.Contains("protocol = \"generate_content\"", files["templates/aorg.toml.tftpl"]);
        Assert.Contains("mode = \"constrained_token\"", files["templates/aorg.toml.tftpl"]);
        Assert.Contains("max_pool_size = \"$${AORG_PG_MAX_POOL_SIZE}\"", files["templates/aorg.toml.tftpl"]);
        Assert.DoesNotContain("01-hello-actor.aorg", files["variables.tf"]);

        var declared = System.Text.RegularExpressions.Regex.Matches(files["variables.tf"], "variable \"([a-z_0-9]+)\"")
            .Select(m => m.Groups[1].Value)
            .ToHashSet();
        var options = Options() with
        {
            AllowedCidr = "203.0.113.4/32",
            Platform = "compute",
            Image = "img",
            ServerMode = "api",
            OrleansProvider = "none",
            ModelProvider = "vertex",
            ModelId = "gemini-3.5-flash",
            VertexLocation = "us-central1",
            MockTools = true,
            CloudRunCpu = "2",
            CloudRunMemory = "4Gi",
            CloudRunConcurrency = 250,
            DbMaxPoolSize = 100,
            FoundryEndpoint = "https://f",
            AzureTenantId = "t",
            AzureClientId = "c",
            Domain = "d.example.com",
            InstanceCount = 2
        };
        foreach (var (key, _) in GcpDeployPlanner.Build(options, "p1", "us-central1", null, "/tmp/o"))
            Assert.Contains(key, declared);
        Assert.Contains("azure_client_secret", declared);
        Assert.Contains("db_max_pool_size", declared);
    }

    [Fact]
    public void EmbeddedModule_SizesDefaultDbTierAndPostgresPoolSafely()
    {
        var files = GcpDeployRunner.EmbeddedModuleFiles().ToDictionary(f => f.RelativePath, f => f.Content);

        // Default tier must exceed the default pool's connection count (db-f1-micro only allows 25).
        Assert.Matches(@"variable ""db_tier""\s*\{[^}]*default\s*=\s*""db-g1-small""", files["variables.tf"]);
        Assert.Matches(@"variable ""db_max_pool_size""\s*\{[^}]*default\s*=\s*0", files["variables.tf"]);

        // Pool auto-sizing keeps db-f1-micro and db-g1-small below their usable Cloud SQL max_connections.
        Assert.Contains("var.db_tier == \"db-f1-micro\" ? 12", files["main.tf"]);
        Assert.Contains("var.db_tier == \"db-g1-small\" ? 20", files["main.tf"]);
        Assert.Contains("AORG_PG_MAX_POOL_SIZE = tostring(local.db_max_pool_size)", files["main.tf"]);

        // Bindings template and Orleans Postgres connection string both enforce the pool budget.
        Assert.Contains("max_pool_size = \"$${AORG_PG_MAX_POOL_SIZE}\"", files["templates/aorg.toml.tftpl"]);
        Assert.Contains("Maximum Pool Size=${local.db_max_pool_size};Timeout=5", files["secrets.tf"]);
    }

    [Fact]
    public void Planner_ParitySettings_WriteAndUpdateVariables()
    {
        var created = GcpDeployPlanner.Build(
            Options() with
            {
                AllowedCidr = "203.0.113.4/32",
                ModelProvider = "vertex",
                ModelId = "gemini-3.5-flash",
                VertexLocation = "us-central1",
                MockTools = true,
                CloudRunCpu = "2",
                CloudRunMemory = "4Gi",
                CloudRunConcurrency = 250,
                DbMaxPoolSize = 100
            },
            "p1", "us-central1", previous: null, orgFile: null);

        Assert.Equal("vertex", (string?)created["model_provider"]);
        Assert.Equal("gemini-3.5-flash", (string?)created["model_id"]);
        Assert.Equal("us-central1", (string?)created["vertex_location"]);
        Assert.True((bool?)created["mock_tools"]);
        Assert.Equal("2", (string?)created["cloudrun_cpu"]);
        Assert.Equal("4Gi", (string?)created["cloudrun_memory"]);
        Assert.Equal(250, (int?)created["cloudrun_concurrency"]);
        Assert.Equal(100, (int?)created["db_max_pool_size"]);

        // Updating without flags preserves saved values; --no-mock-tools disables mock_tools.
        var updated = GcpDeployPlanner.Build(
            Options() with { MockTools = false },
            "p1", "us-central1", previous: created, orgFile: null);

        Assert.Equal("vertex", (string?)updated["model_provider"]);
        Assert.Equal("2", (string?)updated["cloudrun_cpu"]);
        Assert.Equal("4Gi", (string?)updated["cloudrun_memory"]);
        Assert.Equal(250, (int?)updated["cloudrun_concurrency"]);
        Assert.Equal(100, (int?)updated["db_max_pool_size"]);
        Assert.False((bool?)updated["mock_tools"]);
    }

    [Theory]
    [InlineData("4", null)]        // default 1Gi is below 2Gi min for 4 vCPU
    [InlineData(null, "8Gi")]      // default 1 vCPU is below 2 vCPU min for 8Gi
    [InlineData("1", "256Mi")]     // below 512Mi Gen2 minimum
    [InlineData("8", "2Gi")]       // below 4Gi min for 8 vCPU
    [InlineData("2", "16Gi")]      // above 8Gi max for 2 vCPU
    public void Planner_RejectsInvalidCloudRunCpuMemoryPairs(string? cpu, string? memory)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => GcpDeployPlanner.Build(
            Options() with { AllowedCidr = "203.0.113.4/32", CloudRunCpu = cpu, CloudRunMemory = memory },
            "p1", "us-central1", previous: null, orgFile: null));
        Assert.Contains("cloudrun_memory", ex.Message);
    }

    [Fact]
    public void Planner_CloudRunCpuMemoryCheck_HandlesSavedStateAndSkipsCompute()
    {
        var previous = new JsonObject
        {
            ["project_id"] = "p1",
            ["allowed_cidr"] = "203.0.113.4/32",
            ["cloudrun_cpu"] = "4",
            ["cloudrun_memory"] = "4Gi"
        };
        // Updating memory to 1Gi while saved CPU is 4 must fail on cloudrun
        Assert.Throws<InvalidOperationException>(() => GcpDeployPlanner.Build(
            Options() with { CloudRunMemory = "1Gi" },
            "p1", "us-central1", previous: previous, orgFile: null));

        // Valid pair succeeds
        var valid = GcpDeployPlanner.Build(
            Options() with { CloudRunMemory = "2Gi" },
            "p1", "us-central1", previous: previous, orgFile: null);
        Assert.Equal("2Gi", (string?)valid["cloudrun_memory"]);

        // Compute platform ignores Cloud Run CPU/memory limits
        var compute = GcpDeployPlanner.Build(
            Options() with { AllowedCidr = "203.0.113.4/32", Platform = "compute", CloudRunCpu = "4", CloudRunMemory = "1Gi" },
            "p1", "us-central1", previous: null, orgFile: null);
        Assert.Equal("compute", (string?)compute["platform"]);
    }

    [Fact]
    public void EmbeddedModule_PlatformSwitch_OrdersBackendReplacementBeforeBackendDestruction()
    {
        var files = GcpDeployRunner.EmbeddedModuleFiles().ToDictionary(f => f.RelativePath, f => f.Content);

        static string ResourceBlock(string hcl, string type, string name)
        {
            var header = $"resource \"{type}\" \"{name}\" {{";
            var start = hcl.IndexOf(header, StringComparison.Ordinal);
            Assert.True(start >= 0, $"Missing {header}");
            var depth = 0;
            for (var i = start; i < hcl.Length; i++)
            {
                if (hcl[i] == '{') depth++;
                else if (hcl[i] == '}' && --depth == 0)
                    return string.Join('\n', hcl[start..(i + 1)].Split('\n').Where(line => !line.TrimStart().StartsWith('#')));
            }
            throw new InvalidOperationException($"Unterminated block {header}");
        }

        var neg = ResourceBlock(files["lb.tf"], "google_compute_region_network_endpoint_group", "run");
        Assert.Contains("create_before_destroy = true", neg);
        Assert.Contains("service = var.name", neg);
        // Must not depend on google_cloud_run_v2_service.server so create_before_destroy does not propagate to it
        // and break single-writer destroy-before-create replacement for state_store = "gcs".
        Assert.DoesNotContain("google_cloud_run_v2_service.server", neg);

        var backend = ResourceBlock(files["lb.tf"], "google_compute_backend_service", "server");
        Assert.Contains("name                  = \"${var.name}-backend-${var.platform}\"", backend);
        Assert.Contains("create_before_destroy = true", backend);

        var urlMap = ResourceBlock(files["lb.tf"], "google_compute_url_map", "server");
        Assert.Contains("depends_on = [google_cloud_run_v2_service.server]", urlMap);
        Assert.DoesNotContain("create_before_destroy", urlMap);

        var healthCheck = ResourceBlock(files["compute.tf"], "google_compute_health_check", "server");
        Assert.Contains("create_before_destroy = true", healthCheck);

        var mig = ResourceBlock(files["compute.tf"], "google_compute_region_instance_group_manager", "server");
        Assert.Contains("create_before_destroy = true", mig);
        Assert.Contains("sha1(jsonencode(sort(var.zones)))", mig);
    }

    [Fact]
    public async Task Execute_Create_ResolvesCallerCidrSavesVariablesAndApplies()
    {
        var cloud = new FakeCloud();
        var terraform = new FakeTerraform();
        var stdout = new StringWriter();
        var calls = 0;
        var options = Options() with { AzureClientSecret = "s3cret", ModelProvider = "foundry" };

        var code = await GcpDeployRunner.ExecuteAsync(options, "p1", "us-central1", cloud, terraform, stdout, new StringWriter(), CancellationToken.None,
            _ => { calls++; return Task.FromResult("198.51.100.7/32"); });

        Assert.Equal(0, code);
        Assert.Equal(1, calls);
        Assert.Contains("p1-aorg-tfstate", cloud.Buckets);
        Assert.Equal(["init", "plan", "apply"], terraform.Commands);
        Assert.True(terraform.SawBackend);
        Assert.Contains("-backend-config=prefix=auto-org", terraform.InitArgs);
        Assert.Equal("s3cret", terraform.Env["TF_VAR_azure_client_secret"]);
        Assert.DoesNotContain("s3cret", terraform.TfVars);
        Assert.DoesNotContain("s3cret", stdout.ToString());
        var saved = JsonNode.Parse(cloud.Objects["p1-aorg-tfstate/auto-org/aorg.tfvars.json"])!;
        Assert.Equal("198.51.100.7/32", (string?)saved["allowed_cidr"]);
        Assert.Equal("", (string?)saved["org_file"]);
        Assert.Null(saved["azure_client_secret"]);
        Assert.Contains("App URL: http://203.0.113.10", stdout.ToString());
        Assert.Contains("Secret Manager auto-org-admin-api-key", stdout.ToString());
    }

    [Fact]
    public async Task Execute_AutomaticAorgProofPolicy_IsNotPersistedToSavedVars_WhileExplicitOverrideIs()
    {
        var specPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples/learning-curve/01-hello-actor.aorg"));
        var cloud = new FakeCloud();
        var tf1 = new FakeTerraform();
        var code1 = await GcpDeployRunner.ExecuteAsync(
            Options() with { OrgPath = specPath, AllowedCidr = "203.0.113.4/32" },
            "p1", "us-central1", cloud, tf1, new StringWriter(), new StringWriter(), CancellationToken.None);
        Assert.Equal(0, code1);
        Assert.Contains("\"proof_policy\": \"dev\"", tf1.TfVars);
        var saved1 = JsonNode.Parse(cloud.Objects["p1-aorg-tfstate/auto-org/aorg.tfvars.json"])!;
        Assert.Null(saved1["proof_policy"]);

        // Explicit --var proof_policy=dev IS persisted across deploys
        var tf2 = new FakeTerraform();
        var code2 = await GcpDeployRunner.ExecuteAsync(
            Options() with { ExtraVariables = new Dictionary<string, JsonNode> { ["proof_policy"] = JsonValue.Create("dev")! } },
            "p1", "us-central1", cloud, tf2, new StringWriter(), new StringWriter(), CancellationToken.None);
        Assert.Equal(0, code2);
        var saved2 = JsonNode.Parse(cloud.Objects["p1-aorg-tfstate/auto-org/aorg.tfvars.json"])!;
        Assert.Equal("dev", (string?)saved2["proof_policy"]);
    }

    [Fact]
    public void EmbeddedModule_KeysOrgObjectAndConfigHashOnStableIrHash()
    {
        var files = GcpDeployRunner.EmbeddedModuleFiles().ToDictionary(f => f.RelativePath, f => f.Content);
        var main = files["main.tf"];
        var config = files["config.tf"];
        var compute = files["compute.tf"];
        var variables = files["variables.tf"];

        Assert.Contains("variable \"org_hash\"", variables);
        Assert.Contains("var.org_hash != \"\" ? var.org_hash : sha256(local.org_content)", main);
        Assert.Contains("org-${local.org_hash}.orgir.json", main);
        Assert.Contains("org-${local.org_hash}.aorg", main);
        Assert.Contains("AORG_BUNDLE = \"/config/${local.org_object}\"", main);
        Assert.Contains("AORG_SPEC = \"/config/${local.org_object}\"", main);

        Assert.Contains("create_before_destroy = true", config);
        Assert.Contains("ignore_changes        = [content]", config);

        Assert.Contains("config_hash = sha256(join(\"\\n\", [local.bindings, local.org_hash, local.secret_versions]))", compute);
        Assert.DoesNotContain("sha256(local.org_content)", compute);
    }

    [Fact]
    public void OrgContentSha256_HashesActualIrPreservingNumericTypes_AndIgnoresStaleCertificateIrSha()
    {
        var staleCertA = System.Text.Encoding.UTF8.GetBytes("""
            {
              "bundleVersion": "1.0",
              "attestation": { "certificate": { "irSha256": "0000000000000000000000000000000000000000000000000000000000000000", "issuedAt": "2026-12-16T00:00:01Z" } },
              "ir": { "name": "Demo", "value": 0 }
            }
            """);
        var staleCertSameIr = System.Text.Encoding.UTF8.GetBytes("""
            {
              "bundleVersion": "1.0",
              "attestation": { "certificate": { "irSha256": "0000000000000000000000000000000000000000000000000000000000000000", "issuedAt": "2026-12-16T00:00:09Z" } },
              "ir": { "value": 0, "name": "Demo" }
            }
            """);
        var staleCertFloatIr = System.Text.Encoding.UTF8.GetBytes("""
            {
              "bundleVersion": "1.0",
              "attestation": { "certificate": { "irSha256": "0000000000000000000000000000000000000000000000000000000000000000", "issuedAt": "2026-12-16T00:00:09Z" } },
              "ir": { "name": "Demo", "value": 0.0 }
            }
            """);
        var signedSameIr = System.Text.Encoding.UTF8.GetBytes("""
            {
              "bundleVersion": "1.0",
              "attestation": {
                "certificate": { "issuedAt": "2026-12-16T00:00:09Z" },
                "envelope": { "payloadType": "application/vnd.in-toto+json", "payload": "abc", "signatures": [] }
              },
              "ir": { "name": "Demo", "value": 0 }
            }
            """);

        Assert.Equal(GcpDeploy.OrgContentSha256(staleCertA), GcpDeploy.OrgContentSha256(staleCertSameIr));
        Assert.NotEqual(new string('0', 64), GcpDeploy.OrgContentSha256(staleCertA));
        Assert.NotEqual(GcpDeploy.OrgContentSha256(staleCertA), GcpDeploy.OrgContentSha256(staleCertFloatIr));
        Assert.NotEqual(GcpDeploy.OrgContentSha256(staleCertA), GcpDeploy.OrgContentSha256(signedSameIr));
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("gcs")]
    public async Task Execute_RedeployingUnchangedAorgSpec_KeepsStableBundleHashAndTerraformVars(string stateStore)
    {
        var specPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples/learning-curve/01-hello-actor.aorg"));
        var cloud = new FakeCloud();
        var extra = new Dictionary<string, JsonNode> { ["state_store"] = JsonValue.Create(stateStore)! };

        var tf1 = new FakeTerraform();
        var code1 = await GcpDeployRunner.ExecuteAsync(
            Options() with { OrgPath = specPath, AllowedCidr = "203.0.113.4/32", ExtraVariables = extra },
            "p1", "us-central1", cloud, tf1, new StringWriter(), new StringWriter(), CancellationToken.None);
        Assert.Equal(0, code1);
        Assert.NotNull(tf1.OrgBundleBytes);

        await Task.Delay(25);

        var tf2 = new FakeTerraform();
        var code2 = await GcpDeployRunner.ExecuteAsync(
            Options() with { OrgPath = specPath, DryRun = true, AllowedCidr = "203.0.113.4/32", ExtraVariables = extra },
            "p1", "us-central1", cloud, tf2, new StringWriter(), new StringWriter(), CancellationToken.None);
        Assert.Equal(0, code2);
        Assert.NotNull(tf2.OrgBundleBytes);

        // Two builds of the same .aorg spec differ only in attestation.certificate.issuedAt.
        Assert.NotEqual(tf1.OrgBundleBytes, tf2.OrgBundleBytes);

        using var doc1 = System.Text.Json.JsonDocument.Parse(tf1.OrgBundleBytes!);
        using var doc2 = System.Text.Json.JsonDocument.Parse(tf2.OrgBundleBytes!);
        var cert1 = doc1.RootElement.GetProperty("attestation").GetProperty("certificate");
        var cert2 = doc2.RootElement.GetProperty("attestation").GetProperty("certificate");
        Assert.NotEqual(cert1.GetProperty("issuedAt").GetString(), cert2.GetProperty("issuedAt").GetString());
        Assert.Equal(cert1.GetProperty("irSha256").GetString(), cert2.GetProperty("irSha256").GetString());
        Assert.Equal(GcpDeploy.OrgContentSha256(tf1.OrgBundleBytes!), GcpDeploy.OrgContentSha256(tf2.OrgBundleBytes!));
        Assert.Equal(cert1.GetProperty("irSha256").GetString(), GcpDeploy.OrgContentSha256(tf1.OrgBundleBytes!));

        // All Terraform variables other than the temp org_file path (including org_hash) stay identical across redeploys.
        var vars1 = JsonNode.Parse(tf1.TfVars)!.AsObject()
            .Where(kv => kv.Key != "org_file")
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value?.ToJsonString());
        var vars2 = JsonNode.Parse(tf2.TfVars)!.AsObject()
            .Where(kv => kv.Key != "org_file")
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value?.ToJsonString());
        Assert.Equal(vars1, vars2);
        Assert.Equal($"\"{cert1.GetProperty("irSha256").GetString()}\"", vars1["org_hash"]);
        var saved = JsonNode.Parse(cloud.Objects["p1-aorg-tfstate/auto-org/aorg.tfvars.json"])!;
        Assert.Equal("", (string?)saved["org_hash"]);
    }

    [Fact]
    public async Task Execute_DamagedOrgIrBundle_FailsBeforeTerraform()
    {
        var specPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples/learning-curve/01-hello-actor.aorg"));
        var bundlePath = Path.Combine(Path.GetTempPath(), $"aorg-gcp-damaged-{Guid.NewGuid():N}.orgir.json");
        try
        {
            var (buildCode, validBytes) = await AwsDeployRunner.PrepareOrgAsync(
                specPath, new StringWriter(), new StringWriter(), CancellationToken.None);
            Assert.Equal(0, buildCode);

            var node = JsonNode.Parse(validBytes!)!.AsObject();
            node["contractSha256"] = new string('0', 64);
            await File.WriteAllTextAsync(bundlePath, node.ToJsonString());

            var terraform = new FakeTerraform();
            var stderr = new StringWriter();
            var code = await GcpDeployRunner.ExecuteAsync(
                Options() with { OrgPath = bundlePath, AllowedCidr = "203.0.113.4/32" },
                "p1", "us-central1", new FakeCloud(), terraform, new StringWriter(), stderr, CancellationToken.None);

            Assert.Equal(1, code);
            Assert.Contains("contract_sha256 mismatch", stderr.ToString());
            Assert.Empty(terraform.Commands);
        }
        finally
        {
            if (File.Exists(bundlePath)) File.Delete(bundlePath);
        }
    }

    [Fact]
    public void Parse_RejectsApiModeWithAnOrleansProvider()
    {
        var error = Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--server-mode", "api", "--orleans-provider", "postgres"], forceDestroy: false));
        Assert.Contains("api", error.Message);
        Assert.IsType<GcpDeployParseResult.Ok>(GcpDeploy.Parse(["gcp", "--server-mode", "api"], forceDestroy: false));
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("redis")]
    public void Planner_RejectsApiModeWithAnOrleansProviderFromSavedOrExtraVariables(string provider)
    {
        var previous = new JsonObject { ["project_id"] = "p1", ["allowed_cidr"] = "198.51.100.0/24", ["platform"] = "compute", ["orleans_provider"] = provider };
        var apiOnUpdate = Options() with { ServerMode = "api" };
        Assert.Throws<InvalidOperationException>(() => GcpDeployPlanner.Build(apiOnUpdate, "p1", "us-central1", previous, orgFile: null));

        var savedApi = new JsonObject { ["project_id"] = "p1", ["allowed_cidr"] = "198.51.100.0/24", ["server_mode"] = "api" };
        var viaVar = Options() with { ExtraVariables = new Dictionary<string, JsonNode> { ["orleans_provider"] = provider } };
        Assert.Throws<InvalidOperationException>(() => GcpDeployPlanner.Build(viaVar, "p1", "us-central1", savedApi, orgFile: null));
    }

    [Fact]
    public async Task Execute_ApiModeWithOrleansInSavedVariables_StopsBeforeTerraform()
    {
        var cloud = new FakeCloud();
        cloud.Buckets.Add("p1-aorg-tfstate");
        cloud.Objects["p1-aorg-tfstate/auto-org/aorg.tfvars.json"] = """{"project_id":"p1","allowed_cidr":"198.51.100.0/24","platform":"compute","orleans_provider":"redis"}""";
        var terraform = new FakeTerraform();

        await Assert.ThrowsAsync<InvalidOperationException>(() => GcpDeployRunner.ExecuteAsync(
            Options() with { ServerMode = "api" }, "p1", null, cloud, terraform, new StringWriter(), new StringWriter(), CancellationToken.None));

        Assert.Empty(terraform.Commands);
        Assert.Contains("\"orleans_provider\":\"redis\"", cloud.Objects["p1-aorg-tfstate/auto-org/aorg.tfvars.json"]);
    }

    [Fact]
    public async Task Execute_UpdateWithoutRegion_KeepsTheSavedRegion()
    {
        var cloud = new FakeCloud();
        cloud.Buckets.Add("p1-aorg-tfstate");
        cloud.Objects["p1-aorg-tfstate/auto-org/aorg.tfvars.json"] = """{"project_id":"p1","region":"europe-west1","allowed_cidr":"198.51.100.0/24"}""";
        var terraform = new FakeTerraform();

        var code = await GcpDeployRunner.ExecuteAsync(Options() with { InstanceCount = 3 }, "p1", null, cloud, terraform, new StringWriter(), new StringWriter(), CancellationToken.None,
            defaultRegion: "us-west1");

        Assert.Equal(0, code);
        Assert.Contains("\"region\": \"europe-west1\"", terraform.TfVars);
        Assert.Contains("\"region\": \"europe-west1\"", cloud.Objects["p1-aorg-tfstate/auto-org/aorg.tfvars.json"]);
    }

    [Fact]
    public async Task Execute_Region_ExplicitWinsAndCreateFallsBackToTheDefault()
    {
        var saved = new FakeCloud();
        saved.Buckets.Add("p1-aorg-tfstate");
        saved.Objects["p1-aorg-tfstate/auto-org/aorg.tfvars.json"] = """{"project_id":"p1","region":"europe-west1","allowed_cidr":"198.51.100.0/24"}""";
        var explicitRun = new FakeTerraform();
        await GcpDeployRunner.ExecuteAsync(Options(), "p1", "asia-east1", saved, explicitRun, new StringWriter(), new StringWriter(), CancellationToken.None);
        Assert.Contains("\"region\": \"asia-east1\"", explicitRun.TfVars);

        var created = new FakeTerraform();
        await GcpDeployRunner.ExecuteAsync(Options() with { AllowedCidr = "203.0.113.4/32" }, "p1", null, new FakeCloud(), created, new StringWriter(), new StringWriter(), CancellationToken.None,
            defaultRegion: "us-west1");
        Assert.Contains("\"region\": \"us-west1\"", created.TfVars);

        var fallback = new FakeTerraform();
        await GcpDeployRunner.ExecuteAsync(Options() with { AllowedCidr = "203.0.113.4/32" }, "p1", null, new FakeCloud(), fallback, new StringWriter(), new StringWriter(), CancellationToken.None);
        Assert.Contains("\"region\": \"us-central1\"", fallback.TfVars);
    }

    [Fact]
    public async Task Execute_ExplicitAllowedCidrVariable_SkipsTheCallerLookup()
    {
        var terraform = new FakeTerraform();
        var options = Options() with { ExtraVariables = new Dictionary<string, JsonNode> { ["allowed_cidr"] = JsonValue.Create("203.0.113.0/24")! } };

        var code = await GcpDeployRunner.ExecuteAsync(options, "p1", null, new FakeCloud(), terraform, new StringWriter(), new StringWriter(), CancellationToken.None,
            _ => throw new InvalidOperationException("caller CIDR should not be checked"));

        Assert.Equal(0, code);
        Assert.Contains("\"allowed_cidr\": \"203.0.113.0/24\"", terraform.TfVars);
    }

    [Fact]
    public async Task Execute_RejectedPlan_LeavesTheSavedVariablesAlone()
    {
        var cloud = new FakeCloud();
        cloud.Buckets.Add("p1-aorg-tfstate");
        const string saved = """{"project_id":"p1","allowed_cidr":"198.51.100.0/24","platform":"cloudrun"}""";
        cloud.Objects["p1-aorg-tfstate/auto-org/aorg.tfvars.json"] = saved;
        var terraform = new FakeTerraform { FailCommand = "plan" };
        var options = Options() with { ExtraVariables = new Dictionary<string, JsonNode> { ["platform"] = JsonValue.Create("gke")! } };

        var code = await GcpDeployRunner.ExecuteAsync(options, "p1", null, cloud, terraform, new StringWriter(), new StringWriter(), CancellationToken.None);

        Assert.NotEqual(0, code);
        Assert.Equal(["init", "plan"], terraform.Commands);
        Assert.Equal(saved, cloud.Objects["p1-aorg-tfstate/auto-org/aorg.tfvars.json"]);
    }

    [Fact]
    public async Task Execute_SavesTheVariablesAfterThePlanAndBeforeApplyingIt()
    {
        var cloud = new FakeCloud();
        var terraform = new FakeTerraform { FailCommand = "apply" };
        string? savedAtPlan = null, savedAtApply = null;
        terraform.Before = args =>
        {
            var key = "p1-aorg-tfstate/auto-org/aorg.tfvars.json";
            if (args[0] == "plan")
                savedAtPlan = cloud.Objects.GetValueOrDefault(key);
            if (args[0] == "apply")
            {
                savedAtApply = cloud.Objects.GetValueOrDefault(key);
                Assert.Contains("aorg.tfplan", args);
                Assert.Contains("-out=aorg.tfplan", terraform.PlanArgs);
            }
        };

        var code = await GcpDeployRunner.ExecuteAsync(Options() with { AllowedCidr = "203.0.113.4/32" }, "p1", null, cloud, terraform, new StringWriter(), new StringWriter(), CancellationToken.None);

        Assert.NotEqual(0, code);
        Assert.Null(savedAtPlan);
        Assert.Contains("203.0.113.4/32", savedAtApply);
        Assert.Contains("203.0.113.4/32", cloud.Objects["p1-aorg-tfstate/auto-org/aorg.tfvars.json"]);
    }

    [Fact]
    public async Task Execute_Cancellation_KeepsTheWorkingDirectoryUntilTerraformReturns()
    {
        var terraform = new FakeTerraform();
        string? workDir = null;
        using var cts = new CancellationTokenSource();
        terraform.Before = args =>
        {
            if (args[0] != "apply")
                return;
            workDir = terraform.LastWorkDir;
            cts.Cancel();
        };
        terraform.AfterCancel = () => Assert.True(Directory.Exists(workDir));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GcpDeployRunner.ExecuteAsync(
            Options() with { AllowedCidr = "203.0.113.4/32" }, "p1", null, new FakeCloud(), terraform, new StringWriter(), new StringWriter(), cts.Token));
        Assert.False(Directory.Exists(workDir));
    }

    /// <summary>A folder as a killed deploy leaves it: the plan holds keys in plain text.</summary>
    private static string KilledDeploy(string? name = null, string? terraform = null, bool lockFile = true, TimeSpan? age = null)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), name ?? $"aorg-gcp-{Guid.NewGuid():N}")).FullName;
        File.WriteAllText(Path.Combine(dir, "aorg.tfplan"), "a key");
        if (lockFile) File.WriteAllText(Path.Combine(dir, ".aorg-lock"), "");
        if (terraform is not null) File.WriteAllText(Path.Combine(dir, ".aorg-terraform"), terraform);
        if (age is { } old) Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow - old);
        return dir;
    }

    private static bool HasPlan(string dir) => File.Exists(Path.Combine(dir, "aorg.tfplan"));

    [Fact]
    public async Task Run_FirstRemovesWhatKilledDeploysLeftAndNothingInUse()
    {
        using var self = Process.GetCurrentProcess();
        var day = TimeSpan.FromHours(25);
        string Since(TimeSpan offset) => $"{self.Id} {(self.StartTime.ToUniversalTime() + offset).Ticks}";
        string[] gone =
        [
            KilledDeploy(), KilledDeploy(terraform: $"{int.MaxValue} 1"), KilledDeploy(terraform: Since(-day), age: day),
            KilledDeploy(terraform: "starting", age: day), KilledDeploy(lockFile: false, age: day)
        ];
        var running = KilledDeploy();
        var unsaved = KilledDeploy();
        File.WriteAllText(Path.Combine(unsaved, "errored.tfstate"), "{}");
        string[] kept =
        [
            running,
            // aorg was killed and Terraform still runs, or was about to.
            KilledDeploy(terraform: Since(default)), KilledDeploy(terraform: Since(default), age: day), KilledDeploy(terraform: "starting"),
            // The number went to another program, or the clock was set.
            KilledDeploy(terraform: Since(-day)),
            // From a version without a lock, which can still be running, or only just created.
            KilledDeploy(lockFile: false),
            // Somebody else's.
            KilledDeploy("aorg-gcp-notes", age: day), KilledDeploy($"aorg-gcp-{Guid.NewGuid():N}-mine", age: day), KilledDeploy($"my-aorg-gcp-{Guid.NewGuid():N}", age: day)
        ];
        try
        {
            var stderr = new StringWriter();
            using (new FileStream(Path.Combine(running, ".aorg-lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                // Stops at the first request, whether or not there are credentials here.
                await Record.ExceptionAsync(() => GcpDeployRunner.RunAsync(["gcp", "--project", "p1", "--dry-run"], false, new StringWriter(), stderr, new CancellationToken(canceled: true)));
            Assert.DoesNotContain(gone, Directory.Exists);
            Assert.All(kept, dir => Assert.True(HasPlan(dir), dir));
            // What Terraform created and could not record is only written down here.
            Assert.False(HasPlan(unsaved));
            Assert.True(File.Exists(Path.Combine(unsaved, "errored.tfstate")));
            Assert.Contains(unsaved, stderr.ToString());
        }
        finally
        {
            foreach (var dir in gone.Concat(kept).Append(unsaved).Where(Directory.Exists)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Execute_KeepsTheFolderPrivateAndLockedWhileItRuns()
    {
        var checkedAt = new List<string>();
        var terraform = new FakeTerraform();
        terraform.Before = args =>
        {
            checkedAt.Add(args[0]);
            var dir = terraform.LastWorkDir!;
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));
            Assert.True(File.Exists(Path.Combine(dir, ".aorg-lock")));
            Assert.ThrowsAny<IOException>(() => new FileStream(Path.Combine(dir, ".aorg-lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
        };
        Assert.Equal(0, await GcpDeployRunner.ExecuteAsync(Options() with { AllowedCidr = "203.0.113.4/32" }, "p1", null, new FakeCloud(), terraform,
            new StringWriter(), new StringWriter(), CancellationToken.None));
        Assert.Equal(["init", "plan", "apply"], checkedAt);
        Assert.False(Directory.Exists(terraform.LastWorkDir));
    }

    [Fact]
    public async Task ProcessTerraform_RecordsWhichProcessUsesTheFolder()
    {
        var dir = Directory.CreateTempSubdirectory("aorg-tf-").FullName;
        try
        {
            var record = Path.Combine(dir, ".aorg-terraform");
            string? during = null;
            var stdout = new CallbackWriter(() => during = File.ReadAllText(record));
            var (shell, args) = OperatingSystem.IsWindows() ? ("cmd", new[] { "/c", "ping -n 2 127.0.0.1 >nul & echo x & ping -n 2 127.0.0.1 >nul" }) : ("/bin/sh", ["-c", "sleep 1; echo x; sleep 1"]);
            Assert.Equal(0, await new ProcessTerraform(shell).RunAsync(dir, args, new Dictionary<string, string>(), stdout, new StringWriter(), CancellationToken.None));
            Assert.Matches(@"^\d+ \d+$", during);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task ATerraformStartedByAScriptKeepsItsFolder()
    {
        if (OperatingSystem.IsWindows())
            return; // exec exists only on Unix
        var dir = KilledDeploy();
        try
        {
            using var process = GcpDeployFolder.StartTerraform(dir, () => Process.Start(new ProcessStartInfo("/bin/sh", ["-c", "sleep 1; exec sleep 60"]))!);
            try
            {
                for (var i = 0; i < 100 && Process.GetProcessById(process.Id).ProcessName != "sleep"; i++) await Task.Delay(100);
                Assert.Equal("sleep", Process.GetProcessById(process.Id).ProcessName);
                GcpDeployFolder.RemoveAbandoned(new StringWriter());
                Assert.True(HasPlan(dir));
            }
            finally
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
            GcpDeployFolder.RemoveAbandoned(new StringWriter());
            Assert.False(Directory.Exists(dir));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
    }

    private sealed class CallbackWriter(Action onLine) : StringWriter
    {
        public override void WriteLine(string? value) => onLine();
    }

    [Fact]
    public async Task ProcessTerraform_Cancellation_InterruptsAndWaitsForTheProcessToExit()
    {
        if (OperatingSystem.IsWindows())
            return;
        var dir = Directory.CreateTempSubdirectory("aorg-tf-").FullName;
        try
        {
            var marker = Path.Combine(dir, "interrupted");
            var script = WriteScript(dir, $"""
                trap 'sleep 1; echo done > "{marker}"; exit 130' INT
                if [ -z "$(trap)" ]; then echo ignored; exit 0; fi
                echo started
                while true; do sleep 0.1; done
                """);
            using var cts = new CancellationTokenSource();
            var stdout = new SignallingWriter("started", cts);
            var terraform = new ProcessTerraform(script, TimeSpan.FromSeconds(30), interruptOnCancel: true);

            try
            {
                await terraform.RunAsync(dir, ["apply"], new Dictionary<string, string>(), stdout, new StringWriter(), cts.Token);
                Assert.Contains("ignored", stdout.ToString()); // the test runner started with SIGINT ignored, so it cannot be trapped
                return;
            }
            catch (OperationCanceledException)
            {
            }

            Assert.True(File.Exists(marker), "terraform must have finished its shutdown before the call returned");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessTerraform_Cancellation_KillsAProcessThatIgnoresTheInterruptAfterTheTimeout()
    {
        if (OperatingSystem.IsWindows())
            return;
        var dir = Directory.CreateTempSubdirectory("aorg-tf-").FullName;
        try
        {
            var script = WriteScript(dir, """
                trap '' INT
                echo started
                while true; do sleep 0.1; done
                """);
            using var cts = new CancellationTokenSource();
            var stdout = new SignallingWriter("started", cts);
            var terraform = new ProcessTerraform(script, TimeSpan.FromMilliseconds(500), interruptOnCancel: true);
            var watch = System.Diagnostics.Stopwatch.StartNew();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                terraform.RunAsync(dir, ["apply"], new Dictionary<string, string>(), stdout, new StringWriter(), cts.Token));

            Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(20));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessTerraform_OmittedProviderKeyFlags_OverrideKeysInheritedFromTheCallersEnvironment()
    {
        if (OperatingSystem.IsWindows())
            return;
        var dir = Directory.CreateTempSubdirectory("aorg-tf-").FullName;
        var saved = new[] { "TF_VAR_vertex_api_key", "TF_VAR_bedrock_api_key" }
            .ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("TF_VAR_vertex_api_key", "inherited-vertex");
            Environment.SetEnvironmentVariable("TF_VAR_bedrock_api_key", "inherited-bedrock");
            var script = WriteScript(dir, "echo \"vertex=[$TF_VAR_vertex_api_key] bedrock=[$TF_VAR_bedrock_api_key]\"");
            var stdout = new StringWriter();
            var env = GcpDeployRunner.TerraformEnvironment("p1", null, new Dictionary<string, string>());

            await new ProcessTerraform(script).RunAsync(dir, ["apply"], env, stdout, new StringWriter(), CancellationToken.None);

            Assert.Contains("vertex=[] bedrock=[]", stdout.ToString());

            var supplied = GcpDeployRunner.TerraformEnvironment("p1", null, new Dictionary<string, string> { ["vertex_api_key"] = "from-flag" });
            stdout = new StringWriter();
            await new ProcessTerraform(script).RunAsync(dir, ["apply"], supplied, stdout, new StringWriter(), CancellationToken.None);
            Assert.Contains("vertex=[from-flag] bedrock=[]", stdout.ToString());
        }
        finally
        {
            foreach (var (name, value) in saved)
                Environment.SetEnvironmentVariable(name, value);
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string WriteScript(string dir, string body)
    {
        var path = Path.Combine(dir, "terraform.sh");
        File.WriteAllText(path, "#!/bin/sh\n" + body.Replace("\r\n", "\n") + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private sealed class SignallingWriter(string trigger, CancellationTokenSource cts) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value == trigger)
                cts.Cancel();
        }
    }

    [Fact]
    public async Task Execute_Update_KeepsTheSavedCidrWithoutCheckingTheCaller()
    {
        var cloud = new FakeCloud();
        cloud.Buckets.Add("p1-aorg-tfstate");
        cloud.Objects["p1-aorg-tfstate/auto-org/aorg.tfvars.json"] = """{"project_id":"p1","allowed_cidr":"198.51.100.0/24","platform":"compute"}""";
        var terraform = new FakeTerraform();

        var code = await GcpDeployRunner.ExecuteAsync(Options(), "p1", "us-central1", cloud, terraform, new StringWriter(), new StringWriter(), CancellationToken.None,
            _ => throw new InvalidOperationException("caller CIDR should not be checked on update"));

        Assert.Equal(0, code);
        Assert.Contains("\"allowed_cidr\": \"198.51.100.0/24\"", terraform.TfVars);
        Assert.Contains("\"platform\": \"compute\"", terraform.TfVars);
    }

    [Fact]
    public async Task Execute_DryRunWithoutStateBucket_PlansLocallyAndCreatesNothing()
    {
        var cloud = new FakeCloud();
        var terraform = new FakeTerraform();
        var stdout = new StringWriter();

        var code = await GcpDeployRunner.ExecuteAsync(Options() with { DryRun = true, AllowedCidr = "203.0.113.4/32" }, "p1", "us-central1", cloud, terraform, stdout, new StringWriter(), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Empty(cloud.Buckets);
        Assert.Empty(cloud.Objects);
        Assert.Equal(["init", "plan"], terraform.Commands);
        Assert.False(terraform.SawBackend);
        Assert.Contains("dry-run: plan was not applied.", stdout.ToString());
    }

    [Fact]
    public async Task Execute_CallerCidrCheckFailure_StopsBeforeTerraform()
    {
        var terraform = new FakeTerraform();
        await Assert.ThrowsAsync<InvalidOperationException>(() => GcpDeployRunner.ExecuteAsync(
            Options(), "p1", "us-central1", new FakeCloud(), terraform, new StringWriter(), new StringWriter(), CancellationToken.None,
            _ => Task.FromResult(AwsDeploy.CidrFromCheckIpBodies(["198.51.100.7", "198.51.100.8", "198.51.100.7", "198.51.100.7"]))));
        Assert.Empty(terraform.Commands);
    }

    [Fact]
    public async Task Execute_Destroy_UsesSavedVariablesAndDeletesThem()
    {
        var cloud = new FakeCloud();
        cloud.Buckets.Add("p1-aorg-tfstate");
        cloud.Objects["p1-aorg-tfstate/auto-org/aorg.tfvars.json"] = """{"project_id":"p1","allowed_cidr":"198.51.100.0/24"}""";
        var terraform = new FakeTerraform();

        var code = await GcpDeployRunner.ExecuteAsync(Options() with { Destroy = true }, "p1", "us-central1", cloud, terraform, new StringWriter(), new StringWriter(), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Equal(["init", "destroy"], terraform.Commands);
        Assert.Empty(cloud.Objects);
    }

    [Fact]
    public async Task Execute_DestroyWithoutSavedStack_Fails()
    {
        var stderr = new StringWriter();
        var terraform = new FakeTerraform();
        var code = await GcpDeployRunner.ExecuteAsync(Options() with { Destroy = true }, "p1", "us-central1", new FakeCloud(), terraform, new StringWriter(), stderr, CancellationToken.None);
        Assert.Equal(1, code);
        Assert.Contains("No saved stack", stderr.ToString());
        Assert.Empty(terraform.Commands);
    }

    [Fact]
    public void ParseAndPlan_SandboxAndFilesFlags_ValidatesAndRedactsSecret()
    {
        var parsed = Assert.IsType<GcpDeployParseResult.Ok>(GcpDeploy.Parse(
            [
                "gcp",
                "--allowed-cidr", "198.51.100.1/32",
                "--files-bucket", "aorg-prod-files",
                "--sandbox-backend", "k8s_agent_sandbox",
                "--sandbox-api-url", "https://k8s.example.internal:6443",
                "--sandbox-api-key", "super-secret-token",
                "--sandbox-workspace-archive", "filestore",
                "--sandbox-k8s-namespace", "aorg-sandboxes",
                "--sandbox-k8s-template", "dotnet-default"
            ],
            forceDestroy: false)).Options;

        Assert.DoesNotContain("super-secret-token", parsed.ToString(), StringComparison.Ordinal);
        Assert.Equal("super-secret-token", parsed.SecretKeys()["sandbox_api_key"]);

        var vars = GcpDeployPlanner.Build(parsed, "p1", "us-central1", previous: null, orgFile: null);
        Assert.Equal("aorg-prod-files", (string?)vars["files_bucket_name"]);
        Assert.Equal("k8s_agent_sandbox", (string?)vars["sandbox_backend"]);
        Assert.Equal("https://k8s.example.internal:6443", (string?)vars["sandbox_api_url"]);
        Assert.Equal("filestore", (string?)vars["sandbox_workspace_archive"]);
        Assert.Equal("aorg-sandboxes", (string?)vars["sandbox_k8s_namespace"]);
        Assert.Equal("dotnet-default", (string?)vars["sandbox_k8s_template"]);
        Assert.Null(vars["sandbox_api_key"]);

        var formatted = GcpDeployPlanner.Format("auto-org", "p1", "us-central1", "gs://state/auto-org", "embedded", vars, secretSet: false, parsed.SecretKeys().Keys);
        Assert.Contains("sandbox_api_key=***", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-token", formatted, StringComparison.Ordinal);
        Assert.Equal("***", GcpDeployPlanner.Redact("sandbox_api_key", System.Text.Json.Nodes.JsonValue.Create("super-secret-token")));

        var env = GcpDeployRunner.TerraformEnvironment("p1", null, parsed.SecretKeys());
        Assert.Equal("super-secret-token", env["TF_VAR_sandbox_api_key"]);

        var envWithoutKey = GcpDeployRunner.TerraformEnvironment("p1", null, new Dictionary<string, string>());
        Assert.Equal("", envWithoutKey["TF_VAR_sandbox_api_key"]);
    }

    [Fact]
    public void ParseAndPlan_SandboxAndFilesValidation_RejectsInvalidConfigs()
    {
        var varSecret = Assert.IsType<GcpDeployParseResult.Error>(
            GcpDeploy.Parse(["gcp", "--var", "sandbox_api_key=leak"], forceDestroy: false));
        Assert.Contains("--sandbox-api-key", varSecret.Message);

        var dockerBackend = Assert.IsType<GcpDeployParseResult.Error>(
            GcpDeploy.Parse(["gcp", "--sandbox-backend", "docker"], forceDestroy: false));
        Assert.Contains("--sandbox-backend", dockerBackend.Message);

        var badArchive = Assert.IsType<GcpDeployParseResult.Error>(
            GcpDeploy.Parse(["gcp", "--sandbox-workspace-archive", "invalid"], forceDestroy: false));
        Assert.Contains("--sandbox-workspace-archive", badArchive.Message);

        var archiveWithoutBucket = Assert.IsType<GcpDeployParseResult.Ok>(GcpDeploy.Parse(
            ["gcp", "--allowed-cidr", "198.51.100.1/32", "--sandbox-backend", "e2b", "--sandbox-workspace-archive", "filestore"],
            forceDestroy: false)).Options;
        var ex = Assert.Throws<InvalidOperationException>(() =>
            GcpDeployPlanner.Build(archiveWithoutBucket, "p1", "us-central1", previous: null, orgFile: null));
        Assert.Contains("files_bucket_name", ex.Message);
    }

    [Fact]
    public void EmbeddedTerraformModule_ExposesGcsFilesAndSandboxParameters()
    {
        var workDir = Path.Combine(Path.GetTempPath(), $"aorg-gcp-mod-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            GcpDeployRunner.WriteModule(moduleDir: null, workDir);
            var variables = File.ReadAllText(Path.Combine(workDir, "variables.tf"));
            var main = File.ReadAllText(Path.Combine(workDir, "main.tf"));
            var config = File.ReadAllText(Path.Combine(workDir, "config.tf"));
            var secrets = File.ReadAllText(Path.Combine(workDir, "secrets.tf"));
            var template = File.ReadAllText(Path.Combine(workDir, "templates", "aorg.toml.tftpl"));

            foreach (var name in new[]
            {
                "files_bucket_name",
                "sandbox_backend",
                "sandbox_api_url",
                "sandbox_api_key",
                "sandbox_workspace_archive",
                "sandbox_k8s_namespace",
                "sandbox_k8s_template"
            })
            {
                Assert.Contains($"variable \"{name}\"", variables, StringComparison.Ordinal);
            }

            Assert.Contains("SANDBOX_API_KEY", main, StringComparison.Ordinal);
            Assert.Contains("sandbox_workspace_archive=filestore requires files_bucket_name", main, StringComparison.Ordinal);
            Assert.Contains("google_storage_bucket_iam_member\" \"files_writer\"", config, StringComparison.Ordinal);
            Assert.Contains("google_secret_manager_secret\" \"sandbox_api_key\"", secrets, StringComparison.Ordinal);
            Assert.Contains("backend = \"gcs\"", template, StringComparison.Ordinal);
            Assert.Contains("[files]", template, StringComparison.Ordinal);
            Assert.Contains("[threads]", template, StringComparison.Ordinal);
            Assert.Contains("[sandboxes]", template, StringComparison.Ordinal);
            Assert.Contains("k8s_agent_sandbox", template, StringComparison.Ordinal);
            Assert.Contains("api_token = \"$${SANDBOX_API_KEY}\"", template, StringComparison.Ordinal);
            Assert.Contains("daytona", template, StringComparison.Ordinal);
            Assert.Contains("e2b", template, StringComparison.Ordinal);
            Assert.DoesNotContain("/var/run/docker.sock", File.ReadAllText(Path.Combine(workDir, "templates", "start.sh")), StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private static GcpDeployOptions Options() =>
        Assert.IsType<GcpDeployParseResult.Ok>(GcpDeploy.Parse(["gcp"], forceDestroy: false)).Options;

    private sealed class FakeCloud : IGcpCloud
    {
        public HashSet<string> Buckets { get; } = [];
        public Dictionary<string, string> Objects { get; } = [];

        public Task<bool> BucketExistsAsync(string bucket, CancellationToken ct) => Task.FromResult(Buckets.Contains(bucket));

        public Task EnsureBucketAsync(string bucket, string location, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            Buckets.Add(bucket);
            return Task.CompletedTask;
        }

        public Task<string?> ReadObjectAsync(string bucket, string key, CancellationToken ct) =>
            Task.FromResult(Objects.TryGetValue($"{bucket}/{key}", out var body) ? body : null);

        public Task WriteObjectAsync(string bucket, string key, string body, CancellationToken ct)
        {
            Objects[$"{bucket}/{key}"] = body;
            return Task.CompletedTask;
        }

        public Task DeleteObjectAsync(string bucket, string key, CancellationToken ct)
        {
            Objects.Remove($"{bucket}/{key}");
            return Task.CompletedTask;
        }
    }

    private sealed class FakeTerraform : ITerraform
    {
        public List<string> Commands { get; } = [];
        public List<string> InitArgs { get; } = [];
        public bool SawBackend { get; private set; }
        public string TfVars { get; private set; } = "";
        public byte[]? OrgBundleBytes { get; private set; }
        public IReadOnlyDictionary<string, string> Env { get; private set; } = new Dictionary<string, string>();
        public string? FailCommand { get; init; }
        public Action<IReadOnlyList<string>>? Before { get; set; }
        public Action? AfterCancel { get; set; }
        public List<string> PlanArgs { get; } = [];
        public string? LastWorkDir { get; private set; }

        public async Task<int> RunAsync(string workDir, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, TextWriter stdout, TextWriter stderr, CancellationToken ct)
        {
            Commands.Add(args[0]);
            LastWorkDir = workDir;
            if (args[0] == "init")
                InitArgs.AddRange(args);
            if (args[0] == "plan")
                PlanArgs.AddRange(args);
            Before?.Invoke(args);
            SawBackend = File.Exists(Path.Combine(workDir, "aorg_backend.tf"));
            Assert.True(File.Exists(Path.Combine(workDir, "main.tf")));
            TfVars = File.ReadAllText(Path.Combine(workDir, "terraform.tfvars.json"));
            var orgBundlePath = Path.Combine(workDir, "org.orgir.json");
            if (File.Exists(orgBundlePath))
                OrgBundleBytes = File.ReadAllBytes(orgBundlePath);
            Env = env;
            if (ct.IsCancellationRequested)
            {
                // Like ProcessTerraform: the call returns only after the process has stopped, then reports the cancellation.
                await Task.Delay(50);
                AfterCancel?.Invoke();
                throw new OperationCanceledException(ct);
            }
            return args[0] == FailCommand ? 1 : 0;
        }

        public Task<string> OutputJsonAsync(string workDir, IReadOnlyDictionary<string, string> env, CancellationToken ct) =>
            Task.FromResult("""{"app_url":{"value":"http://203.0.113.10"},"admin_api_key_secret":{"value":"auto-org-admin-api-key"}}""");
    }
}
