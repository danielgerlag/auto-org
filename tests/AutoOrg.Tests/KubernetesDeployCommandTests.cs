using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using AutoOrg.Cli;

namespace AutoOrg.Tests;

public class KubernetesDeployCommandTests
{
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    private static string ChartDir => Path.Combine(RepoRoot, "infra", "kubernetes", "helm", "auto-org");

    private static KubernetesDeployOptions Parse(params string[] args) =>
        Assert.IsType<KubernetesDeployParseResult.Ok>(KubernetesDeploy.Parse(args, forceDestroy: false)).Options;

    [Fact]
    public void Parse_ReadsFlags()
    {
        var o = Parse("kubernetes", "org.aorg", "--release", "orders", "-n", "team-a", "--context", "kind-dev", "--kubeconfig", "/tmp/kc",
            "--image", "registry.local:5000/aorg-server:v1", "--replicas", "3", "--orleans-provider", "Redis", "--state-store", "memory",
            "--redis", "external", "--ingress-host", "aorg.example.com", "--ingress-class", "nginx", "--tls-secret", "aorg-tls",
            "--values", "prod.yaml", "--set", "resources.limits.memory=2Gi", "--timeout", "15m", "--no-verify", "--dry-run");

        Assert.Equal("orders", o.Release);
        Assert.Equal("team-a", o.Namespace);
        Assert.Equal("kind-dev", o.Context);
        Assert.Equal("/tmp/kc", o.Kubeconfig);
        Assert.Equal(3, o.Replicas);
        Assert.Equal("redis", o.OrleansProvider);
        Assert.Equal("memory", o.StateStore);
        Assert.Equal("external", o.Redis);
        Assert.Equal("aorg.example.com", o.IngressHost);
        Assert.Equal(["prod.yaml"], o.ValuesFiles);
        Assert.Equal(["resources.limits.memory=2Gi"], o.Sets);
        Assert.Equal("15m", o.Timeout);
        Assert.True(o.NoVerify);
        Assert.True(o.DryRun);
        Assert.Equal("org.aorg", o.OrgPath);
        Assert.Equal(KubernetesDeploy.DefaultRelease, Parse("k8s").Release);
        Assert.Equal(KubernetesDeploy.DefaultNamespace, Parse("k8s").Namespace);
    }

    [Fact]
    public void Parse_UndeployForcesDestroy()
    {
        var parsed = Assert.IsType<KubernetesDeployParseResult.Ok>(KubernetesDeploy.Parse(["kubernetes", "--keep-volumes"], forceDestroy: true));
        Assert.True(parsed.Options.Destroy);
        Assert.True(parsed.Options.KeepVolumes);
        Assert.IsType<KubernetesDeployParseResult.Help>(KubernetesDeploy.Parse(["kubernetes", "--help"], forceDestroy: false));
    }

    [Theory]
    [InlineData("--release", "Orders")]
    [InlineData("--release", "orders-")]
    [InlineData("--namespace", "team_a")]
    [InlineData("--replicas", "0")]
    [InlineData("--replicas", "21")]
    [InlineData("--state-store", "s3")]
    [InlineData("--orleans-provider", "azure")]
    [InlineData("--postgres", "managed")]
    [InlineData("--model-provider", "bedrock")]
    [InlineData("--service-type", "loadbalancer")]
    [InlineData("--allowed-cidr", "203.0.113.4")]
    [InlineData("--timeout", "ten")]
    [InlineData("--ingress-host", "https://aorg.example.com")]
    [InlineData("--set", "noequals")]
    [InlineData("--bogus", "x")]
    public void Parse_RejectsBadValues(string flag, string value)
    {
        Assert.IsType<KubernetesDeployParseResult.Error>(KubernetesDeploy.Parse(["kubernetes", flag, value], forceDestroy: false));
    }

    [Fact]
    public void Parse_RejectsCombinationsTheChartCannotRun()
    {
        static string Error(params string[] args) => Assert.IsType<KubernetesDeployParseResult.Error>(KubernetesDeploy.Parse(args, forceDestroy: false)).Message;

        Assert.Contains("--allowed-cidr", Error("kubernetes", "--service-type", "LoadBalancer"));
        Assert.Contains("LoadBalancer", Error("kubernetes", "--service-type", "NodePort", "--allowed-cidr", "203.0.113.0/24"));
        Assert.Contains("memory or postgres", Error("kubernetes", "--orleans-provider", "postgres", "--state-store", "file"));
        Assert.Contains("--ingress-host", Error("kubernetes", "--tls-secret", "aorg-tls"));
        Assert.Contains("Destroy", Error("kubernetes", "--destroy", "org.aorg"));
        Assert.Contains(".aorg", Error("kubernetes", "org.yaml"));
        Assert.Contains("api", Error("kubernetes", "org.aorg", "--server-mode", "api"));
        Assert.Contains("kubernetes", Error("gke"));
        var lb = Parse("kubernetes", "--service-type", "LoadBalancer", "--allowed-cidr", "203.0.113.0/24", "--allowed-cidr", "198.51.100.7/32");
        Assert.Equal(2, lb.AllowedCidrs.Count);
    }

    [Theory]
    [InlineData("ghcr.io/danielgerlag/aorg-server", "ghcr.io/danielgerlag/aorg-server", null)]
    [InlineData("ghcr.io/danielgerlag/aorg-server:v2", "ghcr.io/danielgerlag/aorg-server", "v2")]
    [InlineData("registry.local:5000/aorg-server", "registry.local:5000/aorg-server", null)]
    [InlineData("registry.local:5000/aorg-server:dev", "registry.local:5000/aorg-server", "dev")]
    public void SplitImage_KeepsRegistryPorts(string image, string repository, string? tag)
    {
        Assert.Equal((repository, tag), KubernetesDeploy.SplitImage(image));
    }

    [Fact]
    public void Build_OrleansInstallDefaultsBundledStoreAndTwoReplicas()
    {
        var plan = KubernetesDeployPlanner.Build(Parse("kubernetes", "--orleans-provider", "postgres"), releaseExists: false, null, null);

        Assert.Equal(2, (int?)plan.Defaults["replicaCount"]);
        Assert.Equal("memory", (string?)plan.Defaults["state"]?["store"]);
        Assert.True((bool?)plan.Defaults["postgresql"]?["bundled"]);
        Assert.Null(plan.Defaults["redis"]);
        Assert.Equal("orleans", (string?)plan.Flags["cluster"]?["mode"]);
        Assert.Equal("postgres", (string?)plan.Flags["cluster"]?["orleans"]?["provider"]);
        Assert.Equal("", (string?)plan.Flags["org"]?["content"]);
        Assert.Equal("org.aorg", (string?)plan.Flags["org"]?["fileName"]);
    }

    [Fact]
    public void Build_UpgradeAppliesOnlyFlags()
    {
        var plan = KubernetesDeployPlanner.Build(Parse("kubernetes", "--replicas", "3"), releaseExists: true, "{\"bundle\":1}", "org.orgir.json");

        Assert.Empty(plan.Defaults);
        Assert.Equal(3, (int?)plan.Flags["replicaCount"]);
        Assert.Null(plan.Flags["cluster"]);
        Assert.Equal("org.orgir.json", (string?)plan.Flags["org"]?["fileName"]);
    }

    [Fact]
    public void Build_ExplicitExternalStoreIsNotOverriddenByDefaults()
    {
        var plan = KubernetesDeployPlanner.Build(Parse("kubernetes", "--orleans-provider", "redis", "--redis", "external", "--state-store", "postgres", "--postgres", "external"), releaseExists: false, null, null);

        Assert.Null(plan.Defaults["redis"]);
        Assert.Null(plan.Defaults["postgresql"]);
        Assert.False((bool?)plan.Flags["redis"]?["bundled"]);
        Assert.False((bool?)plan.Flags["postgresql"]?["bundled"]);
        Assert.Equal("postgres", (string?)plan.Flags["state"]?["store"]);
    }

    [Fact]
    public void Build_ApiModeHasNoOrgAndUsesPostgres()
    {
        var plan = KubernetesDeployPlanner.Build(Parse("kubernetes", "--server-mode", "api"), releaseExists: false, null, null);

        Assert.Null(plan.Flags["org"]);
        Assert.Equal("postgres", (string?)plan.Defaults["state"]?["store"]);
        Assert.True((bool?)plan.Defaults["postgresql"]?["bundled"]);
    }

    [Fact]
    public void Build_IngressAndServiceValues()
    {
        var plan = KubernetesDeployPlanner.Build(
            Parse("kubernetes", "--ingress-host", "aorg.example.com", "--ingress-class", "nginx", "--tls-secret", "aorg-tls",
                "--service-type", "LoadBalancer", "--allowed-cidr", "203.0.113.0/24"),
            releaseExists: false, null, null);

        var ingress = plan.Flags["ingress"]!;
        Assert.True((bool?)ingress["enabled"]);
        Assert.Equal("nginx", (string?)ingress["className"]);
        Assert.Equal("aorg.example.com", (string?)ingress["hosts"]?[0]?["host"]);
        Assert.Equal("aorg-tls", (string?)ingress["tls"]?[0]?["secretName"]);
        Assert.Equal("LoadBalancer", (string?)plan.Flags["service"]?["type"]);
        Assert.Equal("203.0.113.0/24", (string?)plan.Flags["service"]?["loadBalancerSourceRanges"]?[0]);
    }

    [Fact]
    public void Format_RedactsSecrets()
    {
        var options = Parse("kubernetes", "--model-provider", "foundry", "--azure-client-secret", "s3cr3t-value", "--set", "postgresql.external.password=pw-value",
            "--set", "secrets.env.OPENROUTER_API_KEY=or-value", "--set", "secrets.existingSecret=aorg-keys", "--set", "replicaCount=1");
        var plan = KubernetesDeployPlanner.Build(options, releaseExists: false, "x".PadRight(40, 'x'), "org.orgir.json");

        var text = KubernetesDeployPlanner.Format(options, "kind-dev", releaseExists: false, "embedded", plan);

        Assert.DoesNotContain("s3cr3t-value", text);
        Assert.DoesNotContain("pw-value", text);
        Assert.DoesNotContain("or-value", text);
        Assert.Contains("models.foundry.clientSecret=***", text);
        Assert.Contains("--set secrets.existingSecret=aorg-keys", text);
        Assert.Contains("--set replicaCount=1", text);
        Assert.Contains("org.content=(40 bytes)", text);
    }

    [Fact]
    public void UpgradeArgs_OrdersValuesSoFlagsWin()
    {
        var options = Parse("kubernetes", "--context", "kind-dev", "--values", "a.yaml", "--values", "b.yaml", "--set", "x=1", "--timeout", "5m");

        var args = KubernetesDeployPlanner.UpgradeArgs(options, "/chart", "/d.json", "/f.json", releaseExists: true, namespaceExists: true);

        Assert.Equal(
            ["upgrade", "--install", "auto-org", "/chart", "--namespace", "auto-org", "--kube-context", "kind-dev",
             "--values", "/d.json", "--values", "a.yaml", "--values", "b.yaml", "--values", "/f.json", "--set", "x=1",
             "--reset-then-reuse-values", "--wait", "--timeout", "5m"],
            args);
    }

    [Fact]
    public void UpgradeArgs_DryRunHidesSecrets()
    {
        var server = KubernetesDeployPlanner.UpgradeArgs(Parse("kubernetes", "--dry-run"), "/chart", null, "/f.json", releaseExists: false, namespaceExists: true);
        var client = KubernetesDeployPlanner.UpgradeArgs(Parse("kubernetes", "--dry-run"), "/chart", null, "/f.json", releaseExists: false, namespaceExists: false);

        Assert.Contains("--dry-run=server", server);
        Assert.Contains("--dry-run=client", client);
        Assert.Contains("--hide-secret", server);
        Assert.DoesNotContain("--wait", server);
        Assert.DoesNotContain("--reset-then-reuse-values", server);
    }

    [Theory]
    [InlineData("v3.22.1+gd6c1a0e", true)]
    [InlineData("v3.14.0", true)]
    [InlineData("v4.0.1", true)]
    [InlineData("v3.13.3", false)]
    [InlineData("garbage", false)]
    public void HelmVersionGate(string output, bool supported)
    {
        Assert.Equal(supported, KubernetesDeployRunner.IsSupportedHelm(output));
    }

    [Fact]
    public void FullName_MatchesChartHelper()
    {
        Assert.Equal("auto-org", KubernetesDeployRunner.FullName("auto-org", new JsonObject()));
        Assert.Equal("orders-auto-org", KubernetesDeployRunner.FullName("orders", new JsonObject()));
        Assert.Equal("custom", KubernetesDeployRunner.FullName("orders", new JsonObject { ["fullnameOverride"] = "custom" }));
        Assert.Equal("orders-aorg", KubernetesDeployRunner.FullName("orders", new JsonObject { ["nameOverride"] = "aorg" }));
    }

    [Fact]
    public async Task Execute_InstallCreatesLabeledNamespaceAndVerifiesWithoutPrintingTheKey()
    {
        var process = new FakeKube();
        process.On("kubectl get namespace", 1, stderr: "Error from server (NotFound): namespaces \"auto-org\" not found");
        process.On("helm get values", 0, """{"replicaCount":2,"cluster":{"mode":"orleans"},"service":{"port":80},"secrets":{"existingSecret":"","adminApiKeyKey":"admin-api-key"}}""");
        process.On("kubectl get secret", 0, Convert.ToBase64String(Encoding.UTF8.GetBytes("the-admin-key")));
        var verifier = new FakeVerifier(true);
        var stdout = new StringWriter();

        var code = await KubernetesDeployRunner.ExecuteAsync(Parse("kubernetes", "--orleans-provider", "redis"), process, verifier, stdout, new StringWriter(), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains(process.Calls, c => c.StartsWith("kubectl config current-context", StringComparison.Ordinal));
        Assert.Contains("kubectl create namespace auto-org", process.Calls);
        Assert.Contains($"kubectl label namespace auto-org {KubernetesDeploy.ManagedByLabel}={KubernetesDeploy.ManagedByValue} {KubernetesDeploy.ReleaseLabel}=auto-org", process.Calls);
        var upgrade = Assert.Single(process.Calls, c => c.StartsWith("helm upgrade --install", StringComparison.Ordinal));
        Assert.DoesNotContain("--reset-then-reuse-values", upgrade);
        Assert.Equal(new KubeVerifyTarget("auto-org", "auto-org", 80, "the-admin-key", 2), verifier.Target);
        Assert.DoesNotContain("the-admin-key", stdout.ToString());
        Assert.Contains("kubectl get secret auto-org -n auto-org", stdout.ToString());
        Assert.Contains("redis.bundled=true", stdout.ToString());
    }

    [Fact]
    public async Task Execute_DryRunCreatesNothing()
    {
        var process = new FakeKube();
        process.On("kubectl get namespace", 1, stderr: "NotFound");
        var verifier = new FakeVerifier(true);

        var code = await KubernetesDeployRunner.ExecuteAsync(Parse("kubernetes", "--dry-run"), process, verifier, new StringWriter(), new StringWriter(), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.DoesNotContain(process.Calls, c => c.Contains("create namespace", StringComparison.Ordinal));
        Assert.Contains(process.Calls, c => c.Contains("--dry-run=client", StringComparison.Ordinal) && c.Contains("--hide-secret", StringComparison.Ordinal));
        Assert.Null(verifier.Target);
    }

    [Fact]
    public async Task Execute_RejectsOldHelm()
    {
        var process = new FakeKube();
        process.On("helm version", 0, "v3.12.0+gabc");
        var stderr = new StringWriter();

        var code = await KubernetesDeployRunner.ExecuteAsync(Parse("kubernetes"), process, new FakeVerifier(true), new StringWriter(), stderr, CancellationToken.None);

        Assert.Equal(1, code);
        Assert.Contains("Helm 3.14", stderr.ToString());
        Assert.DoesNotContain(process.Calls, c => c.StartsWith("helm upgrade", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Execute_FailedVerificationFailsTheCommand()
    {
        var process = new FakeKube();
        process.On("helm get values", 0, "{}");
        process.On("kubectl get secret", 0, Convert.ToBase64String("k"u8.ToArray()));

        var code = await KubernetesDeployRunner.ExecuteAsync(Parse("kubernetes"), process, new FakeVerifier(false), new StringWriter(), new StringWriter(), CancellationToken.None);

        Assert.Equal(1, code);
    }

    [Fact]
    public async Task Destroy_DeletesVolumesAndTheNamespaceItCreated()
    {
        var process = new FakeKube();
        process.On("kubectl get namespace", 0, OwnedNamespace("auto-org"));
        process.On("kubectl get pvc", 0, "persistentvolumeclaim/state-auto-org-0\n");
        process.On("helm list", 0, "");

        var code = await KubernetesDeployRunner.ExecuteAsync(Parse("kubernetes", "--destroy"), process, new FakeVerifier(true), new StringWriter(), new StringWriter(), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains(process.Calls, c => c.StartsWith("helm uninstall auto-org --namespace auto-org --wait", StringComparison.Ordinal));
        Assert.Contains("kubectl delete pvc --namespace auto-org -l app.kubernetes.io/instance=auto-org --wait=true", process.Calls);
        Assert.Contains(process.Calls, c => c.StartsWith("kubectl delete namespace auto-org", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Destroy_LeavesNamespacesItDidNotCreate()
    {
        var process = new FakeKube();
        process.On("kubectl get namespace", 0, """{"metadata":{"labels":{"team":"a"}}}""");
        process.On("kubectl get pvc", 0, "");

        var code = await KubernetesDeployRunner.ExecuteAsync(Parse("kubernetes", "--destroy", "-n", "shared"), process, new FakeVerifier(true), new StringWriter(), new StringWriter(), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains(process.Calls, c => c.StartsWith("helm uninstall auto-org --namespace shared", StringComparison.Ordinal));
        Assert.DoesNotContain(process.Calls, c => c.Contains("delete namespace", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Destroy_KeepVolumesKeepsClaimsAndNamespace()
    {
        var process = new FakeKube();
        process.On("kubectl get namespace", 0, OwnedNamespace("auto-org"));
        process.On("kubectl get pvc", 0, "persistentvolumeclaim/state-auto-org-0\n");

        var code = await KubernetesDeployRunner.ExecuteAsync(Parse("kubernetes", "--destroy", "--keep-volumes"), process, new FakeVerifier(true), new StringWriter(), new StringWriter(), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.DoesNotContain(process.Calls, c => c.Contains("delete pvc", StringComparison.Ordinal) || c.Contains("delete namespace", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Destroy_WithoutAReleaseFails()
    {
        var process = new FakeKube();
        process.On("kubectl get namespace", 1, stderr: "NotFound");
        var stderr = new StringWriter();

        var code = await KubernetesDeployRunner.ExecuteAsync(Parse("kubernetes", "--destroy"), process, new FakeVerifier(true), new StringWriter(), stderr, CancellationToken.None);

        Assert.Equal(1, code);
        Assert.Contains("No release", stderr.ToString());
    }

    [Fact]
    public void EmbeddedChart_MatchesTheRepositoryChart()
    {
        var embedded = KubernetesDeployRunner.EmbeddedChartFiles().ToDictionary(f => f.RelativePath, f => f.Content);

        var onDisk = Directory.EnumerateFiles(ChartDir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(ChartDir, f).Replace('\\', '/'))
            .Where(f => !f.StartsWith("ci/", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(onDisk.Order(StringComparer.Ordinal), embedded.Keys.Order(StringComparer.Ordinal));
        Assert.Contains("templates/statefulset.yaml", embedded.Keys);
        Assert.Contains("files/orleans/PostgreSQL-Clustering.sql", embedded.Keys);
        foreach (var file in onDisk)
            Assert.Equal(File.ReadAllBytes(Path.Combine(ChartDir, file)), embedded[file]);
    }

    [Fact]
    public void ChartSample_IsTheLevel01Example()
    {
        Assert.Equal(
            File.ReadAllText(Path.Combine(RepoRoot, "examples", "learning-curve", "01-hello-actor.aorg")),
            File.ReadAllText(Path.Combine(ChartDir, "files", "sample.aorg")));
    }

    [Fact]
    public async Task Chart_RendersEveryCiValuesFileWithHelm()
    {
        if (!HelmAvailable())
            return;
        foreach (var values in Directory.EnumerateFiles(Path.Combine(ChartDir, "ci"), "*.yaml"))
        {
            var (code, output) = await RunHelmAsync("template", "t", ChartDir, "--values", values);
            Assert.True(code == 0, $"{Path.GetFileName(values)}: {output}");
            Assert.Contains("kind: StatefulSet", output);
        }

        var (badCode, badOutput) = await RunHelmAsync("template", "t", ChartDir, "--set", "replicaCount=2");
        Assert.NotEqual(0, badCode);
        Assert.Contains("state.store=file allows one writer", badOutput);
    }

    private static string OwnedNamespace(string release) =>
        new JsonObject
        {
            ["metadata"] = new JsonObject
            {
                ["labels"] = new JsonObject { [KubernetesDeploy.ManagedByLabel] = KubernetesDeploy.ManagedByValue, [KubernetesDeploy.ReleaseLabel] = release }
            }
        }.ToJsonString();

    private static bool HelmAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("helm", "version --short") { RedirectStandardOutput = true, RedirectStandardError = true });
            p!.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static async Task<(int Code, string Output)> RunHelmAsync(params string[] args)
    {
        var info = new ProcessStartInfo("helm") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        using var p = Process.Start(info)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await stdout + await stderr);
    }

    private sealed class FakeKube : IKubeProcess
    {
        private readonly List<(string Prefix, KubeProcessResult Result)> _responses = [];
        public List<string> Calls { get; } = [];

        public void On(string prefix, int code, string stdout = "", string stderr = "") => _responses.Add((prefix, new KubeProcessResult(code, stdout, stderr)));

        public Task<KubeProcessResult> RunAsync(string executable, IReadOnlyList<string> args, TextWriter? stdout, TextWriter? stderr, CancellationToken ct)
        {
            var line = $"{executable} {string.Join(' ', args)}";
            Calls.Add(line);
            foreach (var (prefix, result) in _responses)
            {
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                    return Task.FromResult(result);
            }
            if (line.StartsWith("helm version", StringComparison.Ordinal))
                return Task.FromResult(new KubeProcessResult(0, "v3.22.1+gd6c1a0e", ""));
            if (line.StartsWith("kubectl config current-context", StringComparison.Ordinal))
                return Task.FromResult(new KubeProcessResult(0, "kind-test\n", ""));
            if (line.StartsWith("helm status", StringComparison.Ordinal))
                return Task.FromResult(new KubeProcessResult(0, "", ""));
            return Task.FromResult(new KubeProcessResult(0, "", ""));
        }
    }

    private sealed class FakeVerifier(bool result) : IKubeVerifier
    {
        public KubeVerifyTarget? Target { get; private set; }

        public Task<bool> VerifyAsync(KubernetesDeployOptions options, string kubectl, KubeVerifyTarget target, TextWriter stdout, TextWriter stderr, CancellationToken ct)
        {
            Target = target;
            return Task.FromResult(result);
        }
    }
}
