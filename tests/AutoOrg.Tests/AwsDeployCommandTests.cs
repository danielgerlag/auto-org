using AutoOrg.Cli;

namespace AutoOrg.Tests;

public class AwsDeployCommandTests
{
    private const string TinyTemplate = """
        AWSTemplateFormatVersion: '2010-09-09'
        Parameters:
          ImageUri:
            Type: String
          OrgSource:
            Type: String
          OrgSourceUrl:
            Type: String
          OrgKind:
            Type: String
          ProofPolicy:
            Type: String
          OrgBucketName:
            Type: String
          ModelProvider:
            Type: String
          ModelId:
            Type: String
          FoundryEndpoint:
            Type: String
          AzureTenantId:
            Type: String
          AzureClientId:
            Type: String
          AzureClientSecret:
            Type: String
          AllowedCidr:
            Type: String
          DesiredCount:
            Type: Number
          DbInstanceClass:
            Type: String
            Default: db.t4g.micro
        Conditions:
          UseImageOrg: !Equals [!Ref OrgSource, image]
        Resources:
          Placeholder:
            Type: AWS::CloudFormation::WaitConditionHandle
        """;

    [Fact]
    public void Parse_DryRun_ReadsFlags()
    {
        var parsed = AwsDeploy.Parse(
            ["aws", "org.aorg", "--dry-run", "--region", "us-west-2", "--profile", "dev", "--stack", "auto-org", "--model-provider", "Bedrock", "--desired-count", "2"],
            forceDestroy: false);

        var ok = Assert.IsType<AwsDeployParseResult.Ok>(parsed);
        Assert.True(ok.Options.DryRun);
        Assert.False(ok.Options.Destroy);
        Assert.Equal("us-west-2", ok.Options.Region);
        Assert.Equal("dev", ok.Options.Profile);
        Assert.Equal("bedrock", ok.Options.ModelProvider);
        Assert.Equal(2, ok.Options.DesiredCount);
        Assert.Null(ok.Options.AllowedCidr);
        Assert.Equal("org.aorg", ok.Options.OrgPath);
        Assert.Equal("auto-org", Assert.Single(ok.Options.Tags).Value);
    }

    [Fact]
    public void Parse_Tags_OverrideTheProjectDefault()
    {
        var parsed = AwsDeploy.Parse(
            ["aws", "--tag", "env=prod", "--tag", "project=orders"],
            forceDestroy: false);
        var tags = Assert.IsType<AwsDeployParseResult.Ok>(parsed).Options.Tags;
        Assert.Contains(tags, tag => tag.Key == "env" && tag.Value == "prod");
        Assert.Contains(tags, tag => tag.Key == "project" && tag.Value == "orders");
        Assert.Single(tags, tag => tag.Key == "project");

        var bad = AwsDeploy.Parse(["aws", "--tag", "notag"], forceDestroy: false);
        Assert.IsType<AwsDeployParseResult.Error>(bad);
    }

    [Fact]
    public void Parse_DestroyAndUndeploy_DoNotTakeAnOrgPath()
    {
        var deploy = AwsDeploy.Parse(["aws", "--destroy", "--stack", "auto-org"], forceDestroy: false);
        Assert.True(Assert.IsType<AwsDeployParseResult.Ok>(deploy).Options.Destroy);

        var undeploy = AwsDeploy.Parse(["aws", "--region", "eu-west-1"], forceDestroy: true);
        var ok = Assert.IsType<AwsDeployParseResult.Ok>(undeploy);
        Assert.True(ok.Options.Destroy);
        Assert.Equal("eu-west-1", ok.Options.Region);

        var rejected = AwsDeploy.Parse(["aws", "--destroy", "org.aorg"], forceDestroy: false);
        Assert.IsType<AwsDeployParseResult.Error>(rejected);
    }

    [Fact]
    public void Parse_RejectsUnknownProvider()
    {
        var parsed = AwsDeploy.Parse(["aws", "--model-provider", "openai"], forceDestroy: false);
        var error = Assert.IsType<AwsDeployParseResult.Error>(parsed);
        Assert.Contains("model-provider", error.Message);
    }

    [Fact]
    public void Parse_AllowedCidr_RejectsAHostWithoutAPrefix()
    {
        var parsed = AwsDeploy.Parse(["aws", "--allowed-cidr", "203.0.113.4"], forceDestroy: false);
        Assert.IsType<AwsDeployParseResult.Error>(parsed);
        Assert.Equal("203.0.113.4/32", Assert.IsType<AwsDeployParseResult.Ok>(
            AwsDeploy.Parse(["aws", "--allowed-cidr", "203.0.113.4/32"], forceDestroy: false)).Options.AllowedCidr);
        Assert.Equal("198.51.100.20/32", AwsDeploy.CidrFromCheckIpBody("198.51.100.20\n"));
    }

    [Fact]
    public void ResolveRegion_PrefersFlagThenEnvironmentThenProfile()
    {
        Assert.Equal("us-west-2", AwsDeploy.ResolveRegion("us-west-2", "eu-west-1", "ap-southeast-2", "us-east-1"));
        Assert.Equal("eu-west-1", AwsDeploy.ResolveRegion(null, "eu-west-1", "ap-southeast-2", "us-east-1"));
        Assert.Equal("ap-southeast-2", AwsDeploy.ResolveRegion("  ", null, "ap-southeast-2", "us-east-1"));
        Assert.Equal("us-east-1", AwsDeploy.ResolveRegion(null, null, null, "us-east-1"));
        Assert.Null(AwsDeploy.ResolveRegion(null, null, null, null));
    }

    [Fact]
    public void Planner_RedactsSecretsAndKeepsPreviousParameters()
    {
        var options = SampleOptions() with
        {
            AzureClientSecret = "super-secret",
            ModelProvider = "foundry",
            ExtraParameters = new Dictionary<string, string> { ["ImageUri"] = "example.com/aorg:1" }
        };
        var plan = AwsDeployPlanner.Build(
            options,
            "us-west-2",
            TinyTemplate,
            "embedded",
            stackExists: true,
            orgUrl: "s3://auto-org-deploy-123/auto-org/org.orgir.json",
            orgBucket: "auto-org-deploy-123",
            templateUrl: null,
            templateBody: TinyTemplate);

        var secret = Assert.Single(plan.Parameters, parameter => parameter.Key == "AzureClientSecret");
        Assert.Equal("***", AwsDeployPlanner.Redact(secret.Key, secret.Value));
        Assert.Equal("example.com/aorg:1", plan.Parameters.Single(parameter => parameter.Key == "ImageUri").Value);
        Assert.Equal("orgir", plan.Parameters.Single(parameter => parameter.Key == "OrgKind").Value);
        Assert.True(plan.Parameters.Single(parameter => parameter.Key == "DbInstanceClass").UsePreviousValue);

        var text = AwsDeployPlanner.Format(plan);
        Assert.DoesNotContain("super-secret", text);
        Assert.Contains("AzureClientSecret=***", text);
        Assert.Contains("DbInstanceClass=(previous value)", text);
        Assert.Equal("***", AwsDeployPlanner.Redact("AzureClientSecret", ""));
        Assert.Equal("***", AwsDeployPlanner.Redact("AzureClientSecret", null));
        Assert.DoesNotContain(plan.Parameters, parameter => parameter.Key == "ExampleOrg");
    }

    [Fact]
    public void Planner_NoOrgPath_DefaultsToApiMode()
    {
        var plan = AwsDeployPlanner.Build(
            SampleOptions(),
            "us-west-2",
            TinyTemplate,
            "embedded",
            stackExists: false,
            orgUrl: null,
            orgBucket: null,
            templateUrl: null,
            templateBody: TinyTemplate);

        Assert.Equal("", plan.Parameters.Single(parameter => parameter.Key == "OrgSourceUrl").Value);
        Assert.Equal("aorg", plan.Parameters.Single(parameter => parameter.Key == "OrgKind").Value);
        Assert.Equal(AwsDeploy.DefaultImage, plan.Parameters.Single(parameter => parameter.Key == "ImageUri").Value);
        Assert.Equal("203.0.113.4/32", plan.Parameters.Single(parameter => parameter.Key == "AllowedCidr").Value);
        Assert.DoesNotContain(plan.Parameters, parameter => parameter.UsePreviousValue);

        var update = AwsDeployPlanner.Build(
            SampleOptions() with { AllowedCidr = null },
            "us-west-2",
            TinyTemplate,
            "embedded",
            stackExists: true,
            orgUrl: null,
            orgBucket: null,
            templateUrl: null,
            templateBody: TinyTemplate);
        Assert.True(update.Parameters.Single(parameter => parameter.Key == "AllowedCidr").UsePreviousValue);
    }

    [Fact]
    public void Names_BucketKeyAndTemplateLimit()
    {
        Assert.Equal("auto-org-deploy-123456789012-us-west-2", AwsDeploy.DefaultBucket("123456789012", "us-west-2"));
        Assert.Equal("auto-org/org-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([1, 2, 3])).ToLowerInvariant() + ".orgir.json", AwsDeploy.OrgObjectKey("auto-org", [1, 2, 3]));
        Assert.NotEqual(AwsDeploy.OrgObjectKey("auto-org", [1]), AwsDeploy.OrgObjectKey("auto-org", [2]));
        Assert.Equal("prod", AwsDeploy.RegionProfileName(null, "prod"));
        Assert.Equal("dev", AwsDeploy.RegionProfileName("dev", "prod"));
        Assert.Equal("default", AwsDeploy.RegionProfileName(null, " "));
        Assert.Equal(
            ["auto-org/db", "auto-org/admin-api-key", "auto-org/cluster-secret", "auto-org/azure-client-secret", "auto-org/bedrock-api-key", "auto-org/sandbox-api-key", "auto-org/orleans-conn", "auto-org/redis-auth"],
            AwsDeploy.SecretIds("auto-org"));
        Assert.False(AwsDeploy.NeedsTemplateUpload(new string('a', 100)));
        Assert.True(AwsDeploy.NeedsTemplateUpload(new string('a', AwsDeploy.TemplateBodyLimit + 1)));
        Assert.Equal(
            "https://bucket.s3.us-west-2.amazonaws.com/auto-org/aorg-ecs.yaml",
            AwsDeploy.PublicObjectUrl("bucket", "us-west-2", "auto-org/aorg-ecs.yaml"));
    }

    [Fact]
    public void Ec2Target_ParsesAndRejectsDesiredCount()
    {
        var parsed = Assert.IsType<AwsDeployParseResult.Ok>(
            AwsDeploy.Parse(["aws", "--target", "ec2", "--allowed-cidr", "203.0.113.4/32"], forceDestroy: false));
        Assert.Equal("ec2", parsed.Options.Target);
        Assert.Equal("ecs", Assert.IsType<AwsDeployParseResult.Ok>(AwsDeploy.Parse(["aws"], forceDestroy: false)).Options.Target);
        Assert.IsType<AwsDeployParseResult.Error>(AwsDeploy.Parse(["aws", "--target", "ec2", "--desired-count", "2"], forceDestroy: false));
        Assert.IsType<AwsDeployParseResult.Error>(AwsDeploy.Parse(["aws", "--target", "lambda"], forceDestroy: false));
        Assert.Equal("auto-org/aorg-ec2.yaml", AwsDeploy.TemplateObjectKey("auto-org", "ec2"));
    }

    [Fact]
    public void Ec2Target_EmbedsTheEc2TemplateAndPlansItsParameters()
    {
        var embedded = AwsDeploy.ReadEmbeddedTemplate("ec2");
        Assert.Equal(File.ReadAllText(RepoFile("infra/aws/ec2/aorg-ec2.yaml")), embedded);
        var options = SampleOptions() with { ModelProvider = "bedrock", ModelId = "us.amazon.nova-lite-v1:0", AllowedCidr = "203.0.113.4/32" };
        var plan = AwsDeployPlanner.Build(
            options with { Target = "ec2" },
            "us-west-2",
            embedded,
            "embedded",
            stackExists: false,
            orgUrl: "s3://auto-org-deploy-123/auto-org/org.orgir.json",
            orgBucket: "auto-org-deploy-123",
            templateUrl: null,
            templateBody: embedded);
        Assert.Equal("bedrock", plan.Parameters.Single(parameter => parameter.Key == "ModelProvider").Value);
        Assert.Equal("auto-org-deploy-123", plan.Parameters.Single(parameter => parameter.Key == "OrgBucketName").Value);
        Assert.DoesNotContain(plan.Parameters, parameter => parameter.Key == "DesiredCount");
    }

    [Fact]
    public void CallerCidr_RejectsRotatingEgress()
    {
        Assert.Equal("203.0.113.4/32", AwsDeploy.CidrFromCheckIpBodies(["203.0.113.4\n", "203.0.113.4"]));
        var ex = Assert.Throws<InvalidOperationException>(() => AwsDeploy.CidrFromCheckIpBodies(["203.0.113.4", "198.51.100.7"]));
        Assert.Contains("--allowed-cidr", ex.Message);
        Assert.Contains("198.51.100.7/32", ex.Message);
    }

    [Fact]
    public void EmbeddedTemplate_MatchesTheRepoFileAndConsoleDefaults()
    {
        var embedded = AwsDeploy.ReadEmbeddedTemplate();
        var file = File.ReadAllText(RepoFile("infra/aws/ecs/aorg-ecs.yaml"));
        Assert.Equal(file, embedded);
        Assert.False(AwsDeploy.NeedsTemplateUpload(embedded));
        Assert.Contains("ghcr.io/danielgerlag/aorg-server:latest", embedded);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(embedded, "- Name: AORG_HOST").Count);
        Assert.Contains("Value: 0.0.0.0", embedded);
        Assert.Contains("Default: 3600", embedded);
        Assert.Contains("HealthCheckPath: /healthz", embedded);
        Assert.Contains("ExcludePunctuation: true", embedded);
        Assert.Contains("CpuArchitecture", embedded);
        Assert.Contains("X86_64", embedded);
        Assert.DoesNotContain("AWS::RDS::DBProxy", embedded);
        Assert.Contains("AppUrl:", embedded);
        Assert.DoesNotContain("ExampleOrg:", embedded);
        Assert.DoesNotContain("01-hello-actor.aorg", embedded);
        Assert.DoesNotContain("03-add-an-agent.aorg", embedded);
        Assert.Contains("OrleansNotInApiMode:", embedded);
        Assert.Contains("AORG_REGISTRY_DIR", embedded);
        Assert.Contains("/state/registry", embedded);

        var ec2 = AwsDeploy.ReadEmbeddedTemplate("ec2");
        Assert.DoesNotContain("ExampleOrg:", ec2);
        Assert.DoesNotContain("OrgKind:", ec2);
        Assert.DoesNotContain("01-hello-actor.aorg", ec2);
        Assert.DoesNotContain("03-add-an-agent.aorg", ec2);
    }

    [Theory]
    [InlineData("ecs")]
    [InlineData("ec2")]
    public void AwsTemplates_ExposeS3FilesAndSandboxParameters_WithoutEc2DockerSocket(string target)
    {
        var yaml = AwsDeploy.ReadEmbeddedTemplate(target);
        var paramNames = AwsDeploy.ReadParameterNames(yaml);
        foreach (var name in new[]
        {
            "FilesBucketName",
            "SandboxBackend",
            "SandboxApiUrl",
            "SandboxApiKey",
            "SandboxWorkspaceArchive",
            "SandboxK8sNamespace",
            "SandboxK8sTemplate"
        })
        {
            Assert.Contains(name, paramNames);
        }

        Assert.Contains("backend = \"s3\"", yaml);
        Assert.Contains("k8s_agent_sandbox", yaml);
        Assert.Contains("daytona", yaml);
        Assert.Contains("e2b", yaml);
        Assert.Contains("SANDBOX_API_KEY", yaml);
        Assert.Contains("SandboxArchiveNeedsFilesBucket:", yaml);
        Assert.DoesNotContain("/var/run/docker.sock", yaml);

        var options = SampleOptions() with
        {
            Target = target,
            ExtraParameters = new Dictionary<string, string>
            {
                ["FilesBucketName"] = "my-aorg-files",
                ["SandboxBackend"] = "e2b",
                ["SandboxApiKey"] = "e2b-secret-token",
                ["SandboxWorkspaceArchive"] = "filestore"
            }
        };
        var plan = AwsDeployPlanner.Build(options, "us-west-2", yaml, "embedded", stackExists: false, null, null, null, yaml);
        var formatted = AwsDeployPlanner.Format(plan);
        Assert.Contains("FilesBucketName=my-aorg-files", formatted);
        Assert.Contains("SandboxBackend=e2b", formatted);
        Assert.Contains("SandboxWorkspaceArchive=filestore", formatted);
        Assert.Contains("SandboxApiKey=***", formatted);
        Assert.DoesNotContain("e2b-secret-token", formatted);
    }

    [Fact]
    public void Planner_RecomputesProofPolicy_AndOmitsUsePreviousValueForNewTemplateParameters()
    {
        var aorgPlan = AwsDeployPlanner.Build(
            SampleOptions() with { OrgPath = "desk.aorg" },
            "us-west-2",
            TinyTemplate,
            "embedded",
            stackExists: true,
            orgUrl: "s3://b/org.orgir.json",
            orgBucket: "b",
            templateUrl: null,
            templateBody: TinyTemplate);
        var aorgPolicy = aorgPlan.Parameters.Single(p => p.Key == "ProofPolicy");
        Assert.False(aorgPolicy.UsePreviousValue);
        Assert.Equal("dev", aorgPolicy.Value);

        // Deploying a pre-sealed .orgir.json after a .aorg clears ProofPolicy back to "" instead of UsePreviousValue=true
        var bundlePlan = AwsDeployPlanner.Build(
            SampleOptions() with { OrgPath = "desk.orgir.json" },
            "us-west-2",
            TinyTemplate,
            "embedded",
            stackExists: true,
            orgUrl: "s3://b/org.orgir.json",
            orgBucket: "b",
            templateUrl: null,
            templateBody: TinyTemplate,
            existingParameterKeys: new HashSet<string>(StringComparer.Ordinal) { "ImageUri", "AllowedCidr" });
        var bundlePolicy = bundlePlan.Parameters.Single(p => p.Key == "ProofPolicy");
        Assert.False(bundlePolicy.UsePreviousValue);
        Assert.Equal("", bundlePolicy.Value);
        // DbInstanceClass is absent from existingParameterKeys, so it must NOT be sent with UsePreviousValue=true
        Assert.DoesNotContain(bundlePlan.Parameters, p => p.Key == "DbInstanceClass");
    }

    [Fact]
    public async Task Execute_DryRun_PrintsParametersAndChangeSetWithoutUploading()
    {
        var cloud = new FakeCloud();
        var stdout = new StringWriter();
        var code = await AwsDeployRunner.ExecuteAsync(
            SampleOptions() with { DryRun = true, AzureClientSecret = "super-secret", ModelProvider = "bedrock" },
            "us-west-2",
            cloud,
            stdout,
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(0, code);
        var text = stdout.ToString();
        Assert.Contains("template: embedded aorg-ecs.yaml", text);
        Assert.Contains("ImageUri=" + AwsDeploy.DefaultImage, text);
        Assert.Contains("AzureClientSecret=***", text);
        Assert.DoesNotContain("super-secret", text);
        Assert.Contains("change set ready", text);

        var empty = new StringWriter();
        var emptyCode = await AwsDeployRunner.ExecuteAsync(
            SampleOptions() with { DryRun = true },
            "us-west-2",
            new FakeCloud(),
            empty,
            new StringWriter(),
            CancellationToken.None);
        Assert.Equal(0, emptyCode);
        Assert.Contains("AzureClientSecret=***", empty.ToString());
        Assert.DoesNotContain("AzureClientSecret=\n", empty.ToString().Replace("\r\n", "\n"));
        Assert.Contains("Add AWS::EC2::VPC Vpc", text);
        Assert.Contains("dry-run: change set was not executed.", text);
        Assert.Empty(cloud.Uploads);
        Assert.False(cloud.Executed);
        Assert.False(cloud.Deleted);
    }

    [Fact]
    public async Task Execute_CompilesAorgAndUploadsTheBundle()
    {
        var cloud = new FakeCloud();
        var stdout = new StringWriter();
        var code = await AwsDeployRunner.ExecuteAsync(
            SampleOptions() with { OrgPath = RepoFile("examples/learning-curve/01-hello-actor.aorg") },
            "us-west-2",
            cloud,
            stdout,
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(0, code);
        var upload = Assert.Single(cloud.Uploads);
        Assert.Equal(AwsDeploy.OrgObjectKey("auto-org", upload.Body), upload.Key);
        var json = System.Text.Encoding.UTF8.GetString(upload.Body);
        Assert.Contains("Level01ExpenseCheck", json);
        Assert.True(cloud.Executed);
        Assert.Contains("OrgKind=orgir", stdout.ToString());
        Assert.Contains("App URL: http://example", stdout.ToString());
    }

    [Fact]
    public void OrgObjectKey_IgnoresCertificateIssuedAt_AndChangesWhenIrChanges()
    {
        var bundleA = System.Text.Encoding.UTF8.GetBytes("""
            {
              "bundleVersion": "1.0",
              "contractSha256": "aaaa",
              "lawSha256": "bbbb",
              "attestation": {
                "certificate": {
                  "issuedAt": "2026-12-15T18:40:32.129Z"
                }
              },
              "ir": { "name": "DemoOrg", "version": "1.0" }
            }
            """);
        var bundleB = System.Text.Encoding.UTF8.GetBytes("""
            {
              "bundleVersion": "1.0",
              "contractSha256": "aaaa",
              "lawSha256": "bbbb",
              "attestation": {
                "certificate": {
                  "issuedAt": "2026-12-15T18:40:34.453Z"
                }
              },
              "ir": { "version": "1.0", "name": "DemoOrg" }
            }
            """);
        var bundleChanged = System.Text.Encoding.UTF8.GetBytes("""
            {
              "bundleVersion": "1.0",
              "contractSha256": "aaaa",
              "lawSha256": "cccc",
              "attestation": {
                "certificate": {
                  "issuedAt": "2026-12-15T18:40:34.453Z"
                }
              },
              "ir": { "name": "DemoOrg", "version": "1.1" }
            }
            """);

        Assert.Equal(AwsDeploy.OrgObjectKey("auto-org", bundleA), AwsDeploy.OrgObjectKey("auto-org", bundleB));
        Assert.NotEqual(AwsDeploy.OrgObjectKey("auto-org", bundleA), AwsDeploy.OrgObjectKey("auto-org", bundleChanged));
    }

    [Fact]
    public void OrgObjectKey_LegacyManifestWithoutIr_FallsBackToRawByteHash()
    {
        var legacy1h = System.Text.Encoding.UTF8.GetBytes("""
            {
              "bundleVersion": "1.0",
              "contractSha256": "aaaa",
              "lawSha256": "bbbb",
              "rawSource": "role Approver { sla: 1h }"
            }
            """);
        var legacy2h = System.Text.Encoding.UTF8.GetBytes("""
            {
              "bundleVersion": "1.0",
              "contractSha256": "aaaa",
              "lawSha256": "bbbb",
              "rawSource": "role Approver { sla: 2h }"
            }
            """);

        Assert.NotEqual(AwsDeploy.OrgObjectKey("auto-org", legacy1h), AwsDeploy.OrgObjectKey("auto-org", legacy2h));
    }

    [Fact]
    public async Task Execute_DamagedOrgIrBundle_FailsBeforeUploadingToS3()
    {
        var templatePath = Path.Combine(Path.GetTempPath(), $"aorg-tiny-{Guid.NewGuid():N}.yaml");
        var bundlePath = Path.Combine(Path.GetTempPath(), $"aorg-damaged-{Guid.NewGuid():N}.orgir.json");
        await File.WriteAllTextAsync(templatePath, TinyTemplate);
        try
        {
            var specPath = RepoFile("examples/learning-curve/01-hello-actor.aorg");
            var (buildCode, validBytes) = await AwsDeployRunner.PrepareOrgAsync(
                specPath, new StringWriter(), new StringWriter(), CancellationToken.None);
            Assert.Equal(0, buildCode);

            var node = System.Text.Json.Nodes.JsonNode.Parse(validBytes!)!.AsObject();
            node["contractSha256"] = new string('0', 64);
            await File.WriteAllTextAsync(bundlePath, node.ToJsonString());

            var cloud = new FakeCloud();
            var stderr = new StringWriter();
            var code = await AwsDeployRunner.ExecuteAsync(
                SampleOptions() with { Template = templatePath, OrgPath = bundlePath },
                "us-west-2",
                cloud,
                new StringWriter(),
                stderr,
                CancellationToken.None);

            Assert.Equal(1, code);
            Assert.Contains("contract_sha256 mismatch", stderr.ToString());
            Assert.Empty(cloud.Uploads);
            Assert.Equal(0, cloud.ApplyCalls);
        }
        finally
        {
            File.Delete(templatePath);
            if (File.Exists(bundlePath)) File.Delete(bundlePath);
        }
    }

    [Fact]
    public async Task Execute_RedeployingUnchangedAorgSpec_KeepsOrgSourceUrlAndS3KeyStable()
    {
        var templatePath = Path.Combine(Path.GetTempPath(), $"aorg-tiny-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(templatePath, TinyTemplate);
        try
        {
            var specPath = RepoFile("examples/learning-curve/01-hello-actor.aorg");
            var cloud1 = new FakeCloud();
            var code1 = await AwsDeployRunner.ExecuteAsync(
                SampleOptions() with { Template = templatePath, OrgPath = specPath, AllowedCidr = "203.0.113.4/32" },
                "us-west-2",
                cloud1,
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(0, code1);

            await Task.Delay(25);

            var cloud2 = new FakeCloud();
            var code2 = await AwsDeployRunner.ExecuteAsync(
                SampleOptions() with { Template = templatePath, OrgPath = specPath, AllowedCidr = "198.51.100.8/32" },
                "us-west-2",
                cloud2,
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(0, code2);

            var upload1 = Assert.Single(cloud1.Uploads);
            var upload2 = Assert.Single(cloud2.Uploads);
            Assert.NotEqual(upload1.Body, upload2.Body); // issuedAt differs between builds
            Assert.Equal(upload1.Key, upload2.Key);

            var orgUrl1 = cloud1.LastRequest!.Parameters.Single(p => p.Key == "OrgSourceUrl").Value;
            var orgUrl2 = cloud2.LastRequest!.Parameters.Single(p => p.Key == "OrgSourceUrl").Value;
            Assert.Equal(orgUrl1, orgUrl2);

            var certIrSha = System.Text.Json.JsonDocument.Parse(upload1.Body).RootElement
                .GetProperty("attestation").GetProperty("certificate").GetProperty("irSha256").GetString();
            Assert.Equal($"auto-org/org-{certIrSha}.orgir.json", upload1.Key);
        }
        finally
        {
            File.Delete(templatePath);
        }
    }

    [Fact]
    public async Task Execute_Destroy_DeletesTheStackAndSecrets()
    {
        var cloud = new FakeCloud();
        var stdout = new StringWriter();
        var code = await AwsDeployRunner.ExecuteAsync(
            SampleOptions() with { Destroy = true },
            "us-west-2",
            cloud,
            stdout,
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(0, code);
        Assert.True(cloud.Deleted);
        Assert.Equal(AwsDeploy.SecretIds("auto-org"), cloud.DeletedSecrets);
        Assert.False(cloud.Executed);
    }

    [Fact]
    public async Task Execute_DestroyDryRun_DoesNotDelete()
    {
        var cloud = new FakeCloud();
        var stdout = new StringWriter();
        var code = await AwsDeployRunner.ExecuteAsync(
            SampleOptions() with { Destroy = true, DryRun = true },
            "us-west-2",
            cloud,
            stdout,
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(0, code);
        Assert.False(cloud.Deleted);
        Assert.Contains("auto-org/db", stdout.ToString());
        Assert.Contains("dry-run: stack was not deleted.", stdout.ToString());
    }

    [Fact]
    public async Task Execute_DryRun_RejectsAnOversizedTemplateBeforeAnyChangeSet()
    {
        var path = Path.Combine(Path.GetTempPath(), $"aorg-big-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(path, new string('a', AwsDeploy.TemplateBodyLimit + 1));
        try
        {
            var cloud = new FakeCloud();
            var stderr = new StringWriter();
            var code = await AwsDeployRunner.ExecuteAsync(
                SampleOptions() with { DryRun = true, Template = path },
                "us-west-2",
                cloud,
                new StringWriter(),
                stderr,
                CancellationToken.None);

            Assert.Equal(1, code);
            Assert.Contains("51200", stderr.ToString());
            Assert.Equal(0, cloud.ApplyCalls);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static AwsDeployOptions SampleOptions() => new(
        Destroy: false,
        DryRun: false,
        StackName: "auto-org",
        Region: "us-west-2",
        Profile: null,
        Template: null,
        Image: null,
        ModelProvider: "none",
        ModelId: null,
        FoundryEndpoint: null,
        AzureTenantId: null,
        AzureClientId: null,
        AzureClientSecret: null,
        Bucket: "auto-org-deploy-123",
        AllowedCidr: "203.0.113.4/32",
        DesiredCount: null,
        OrgPath: null,
        ExtraParameters: new Dictionary<string, string>(),
        Tags: [new AwsTag("project", "auto-org")]);

    private static string RepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException(relative);
    }

    private sealed class FakeCloud : IAwsCloud
    {
        public List<(string Bucket, string Key, byte[] Body)> Uploads { get; } = [];
        public AwsStackRequest? LastRequest { get; private set; }
        public int ApplyCalls { get; private set; }
        public bool Executed { get; private set; }
        public bool Deleted { get; private set; }
        public IReadOnlyList<string> DeletedSecrets { get; private set; } = [];
        public string Region => "us-west-2";

        public Task<string> GetAccountIdAsync(CancellationToken ct) => Task.FromResult("123456789012");
        public Task<bool> StackExistsAsync(string stackName, CancellationToken ct) => Task.FromResult(false);
        public Task EnsureBucketAsync(string bucket, CancellationToken ct) => Task.CompletedTask;

        public Task UploadAsync(string bucket, string key, byte[] body, string contentType, CancellationToken ct)
        {
            Uploads.Add((bucket, key, body));
            return Task.CompletedTask;
        }

        public Task<AwsPreview> ApplyAsync(AwsStackRequest request, bool execute, TextWriter progress, CancellationToken ct)
        {
            LastRequest = request;
            ApplyCalls++;
            Executed = execute;
            progress.WriteLine("change set ready");
            return Task.FromResult(new AwsPreview([new AwsChange("Add", "AWS::EC2::VPC", "Vpc")], null));
        }

        public Task<string?> FindOutputAsync(string stackName, IReadOnlyList<string> keys, CancellationToken ct) =>
            Task.FromResult<string?>("http://example");

        public Task DeleteAsync(string stackName, IReadOnlyList<string> secretIds, string? bucket, TextWriter progress, CancellationToken ct)
        {
            Deleted = true;
            DeletedSecrets = secretIds;
            return Task.CompletedTask;
        }
    }
}
