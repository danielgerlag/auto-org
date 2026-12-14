using System.Text.Json.Nodes;
using AutoOrg.Cli;

namespace AutoOrg.Tests;

/// <summary>Model provider API keys passed to aorg deploy: where they go and that they never show in plan output.</summary>
public class DeployProviderApiKeyTests
{
    private const string BedrockKey = "bedrock-key-should-not-print";
    private const string VertexKey = "vertex-key-should-not-print";

    [Theory]
    [InlineData("ecs")]
    [InlineData("ec2")]
    public void Aws_BedrockApiKey_IsASecretParameter_AndPreviousValueIsKeptWhenOmitted(string target)
    {
        var template = AwsDeploy.ReadEmbeddedTemplate(target);
        Assert.False(AwsDeploy.NeedsTemplateUpload(template));
        Assert.Contains("BedrockApiKey", AwsDeploy.ReadParameterNames(template));

        var options = Assert.IsType<AwsDeployParseResult.Ok>(AwsDeploy.Parse(
            ["aws", "--target", target, "--bedrock-api-key", BedrockKey, "--allowed-cidr", "203.0.113.4/32"], forceDestroy: false)).Options;
        Assert.DoesNotContain(BedrockKey, options.ToString());
        var plan = AwsDeployPlanner.Build(options, "us-west-2", template, "embedded", stackExists: true, null, null, null, template);
        Assert.Equal(BedrockKey, plan.Parameters.Single(p => p.Key == "BedrockApiKey").Value);
        var text = AwsDeployPlanner.Format(plan);
        Assert.DoesNotContain(BedrockKey, text);
        Assert.Contains("BedrockApiKey=***", text);

        var update = AwsDeployPlanner.Build(options with { BedrockApiKey = null }, "us-west-2", template, "embedded", stackExists: true, null, null, null, template);
        Assert.True(update.Parameters.Single(p => p.Key == "BedrockApiKey").UsePreviousValue);
        Assert.Contains("bedrock-api-key", AwsDeploy.SecretSuffixes);
    }

    [Fact]
    public void Aws_BedrockApiKey_RequiresATemplateThatDeclaresIt()
    {
        const string template = """
            Parameters:
              ImageUri:
                Type: String
            """;
        var options = Assert.IsType<AwsDeployParseResult.Ok>(AwsDeploy.Parse(
            ["aws", "--bedrock-api-key", BedrockKey, "--allowed-cidr", "203.0.113.4/32"], forceDestroy: false)).Options;
        var ex = Assert.Throws<InvalidOperationException>(() =>
            AwsDeployPlanner.Build(options, "us-west-2", template, "custom", stackExists: false, null, null, null, template));
        Assert.Contains("BedrockApiKey", ex.Message);
        Assert.DoesNotContain(BedrockKey, ex.Message);
    }

    [Fact]
    public void Gcp_ApiKeys_GoToTerraformThroughTheEnvironmentOnly()
    {
        var options = Assert.IsType<GcpDeployParseResult.Ok>(GcpDeploy.Parse(
            ["gcp", "--vertex-api-key", VertexKey, "--bedrock-api-key", BedrockKey, "--allowed-cidr", "203.0.113.4/32"], forceDestroy: false)).Options;
        Assert.DoesNotContain(VertexKey, options.ToString());
        Assert.DoesNotContain(BedrockKey, options.ToString());

        var previous = new JsonObject { ["vertex_api_key"] = "stale", ["bedrock_api_key"] = "stale" };
        var vars = GcpDeployPlanner.Build(options, "p1", "us-central1", previous, orgFile: null);
        Assert.False(vars.ContainsKey("vertex_api_key"));
        Assert.False(vars.ContainsKey("bedrock_api_key"));

        var env = GcpDeployRunner.TerraformEnvironment("p1", null, options.ProviderApiKeys());
        Assert.Equal(VertexKey, env["TF_VAR_vertex_api_key"]);
        Assert.Equal(BedrockKey, env["TF_VAR_bedrock_api_key"]);

        var text = GcpDeployPlanner.Format("auto-org", "p1", "us-central1", "state", "module", vars, secretSet: false, options.ProviderApiKeys().Keys);
        Assert.DoesNotContain(VertexKey, text);
        Assert.DoesNotContain(BedrockKey, text);
        Assert.Contains("vertex_api_key=***", text);
        Assert.Contains("bedrock_api_key=***", text);

        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--var", "vertex_api_key=x"], forceDestroy: false));
        Assert.IsType<GcpDeployParseResult.Error>(GcpDeploy.Parse(["gcp", "--var", "bedrock_api_key=x"], forceDestroy: false));
    }

    [Fact]
    public void Kubernetes_ApiKeys_GoToTheChartSecret_AndAreRedacted()
    {
        var options = Assert.IsType<KubernetesDeployParseResult.Ok>(KubernetesDeploy.Parse(
            ["kubernetes", "--vertex-api-key", VertexKey, "--bedrock-api-key", BedrockKey], forceDestroy: false)).Options;
        Assert.DoesNotContain(VertexKey, options.ToString());

        var plan = KubernetesDeployPlanner.Build(options, releaseExists: false, null, null);
        Assert.Equal(VertexKey, (string?)plan.Flags["secrets"]?["env"]?["VERTEX_API_KEY"]);
        Assert.Equal(BedrockKey, (string?)plan.Flags["secrets"]?["env"]?["AWS_BEARER_TOKEN_BEDROCK"]);

        var text = KubernetesDeployPlanner.Format(options, "kind-dev", releaseExists: false, "embedded", plan);
        Assert.DoesNotContain(VertexKey, text);
        Assert.DoesNotContain(BedrockKey, text);
        Assert.Contains("secrets.env.VERTEX_API_KEY=***", text);
    }
}
