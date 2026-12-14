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
    public void Parse_VarValuesAreTyped()
    {
        var ok = Assert.IsType<GcpDeployParseResult.Ok>(GcpDeploy.Parse(
            ["gcp", "--var", "lb_timeout_sec=600", "--var", "load_balancer=false", "--var", "db_tier=db-g1-small", "--var", "zones=us-central1-a, us-central1-b"],
            forceDestroy: false)).Options;
        Assert.Equal(600, ok.ExtraVariables["lb_timeout_sec"].GetValue<long>());
        Assert.False(ok.ExtraVariables["load_balancer"].GetValue<bool>());
        Assert.Equal("db-g1-small", ok.ExtraVariables["db_tier"].GetValue<string>());
        Assert.Equal(2, ok.ExtraVariables["zones"].AsArray().Count);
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
            ["orleans_provider"] = "postgres",
            ["instance_count"] = 2,
            ["org_file"] = "/old/org.orgir.json",
            ["project_label"] = "orders",
            ["labels"] = new JsonObject { ["env"] = "prod" },
            ["azure_client_secret"] = "leaked"
        };
        var vars = GcpDeployPlanner.Build(Options() with { InstanceCount = 3 }, "p1", "us-central1", previous, orgFile: null);

        Assert.Equal("198.51.100.0/24", (string?)vars["allowed_cidr"]);
        Assert.Equal("compute", (string?)vars["platform"]);
        Assert.Equal("postgres", (string?)vars["orleans_provider"]);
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

        var declared = System.Text.RegularExpressions.Regex.Matches(files["variables.tf"], "variable \"([a-z_0-9]+)\"")
            .Select(m => m.Groups[1].Value)
            .ToHashSet();
        var options = Options() with
        {
            AllowedCidr = "203.0.113.4/32",
            Platform = "compute",
            Image = "img",
            ServerMode = "api",
            OrleansProvider = "redis",
            ModelProvider = "foundry",
            ModelId = "m",
            FoundryEndpoint = "https://f",
            AzureTenantId = "t",
            AzureClientId = "c",
            Domain = "d.example.com",
            InstanceCount = 2
        };
        foreach (var (key, _) in GcpDeployPlanner.Build(options, "p1", "us-central1", null, "/tmp/o"))
            Assert.Contains(key, declared);
        Assert.Contains("azure_client_secret", declared);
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
        Assert.Equal(["init", "apply"], terraform.Commands);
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
        public IReadOnlyDictionary<string, string> Env { get; private set; } = new Dictionary<string, string>();

        public Task<int> RunAsync(string workDir, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, TextWriter stdout, TextWriter stderr, CancellationToken ct)
        {
            Commands.Add(args[0]);
            if (args[0] == "init")
                InitArgs.AddRange(args);
            SawBackend = File.Exists(Path.Combine(workDir, "aorg_backend.tf"));
            Assert.True(File.Exists(Path.Combine(workDir, "main.tf")));
            TfVars = File.ReadAllText(Path.Combine(workDir, "terraform.tfvars.json"));
            Env = env;
            return Task.FromResult(0);
        }

        public Task<string> OutputJsonAsync(string workDir, IReadOnlyDictionary<string, string> env, CancellationToken ct) =>
            Task.FromResult("""{"app_url":{"value":"http://203.0.113.10"},"admin_api_key_secret":{"value":"auto-org-admin-api-key"}}""");
    }
}
