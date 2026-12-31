using System.Diagnostics;
using System.Net;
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

    private const string Digest = "sha256:a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";

    [Theory]
    [InlineData("ghcr.io/danielgerlag/aorg-server", "ghcr.io/danielgerlag/aorg-server", null, null)]
    [InlineData("ghcr.io/danielgerlag/aorg-server:v2", "ghcr.io/danielgerlag/aorg-server", "v2", null)]
    [InlineData("registry.local:5000/aorg-server", "registry.local:5000/aorg-server", null, null)]
    [InlineData("registry.local:5000/aorg-server:dev", "registry.local:5000/aorg-server", "dev", null)]
    [InlineData("registry.local:5000/aorg-server@" + Digest, "registry.local:5000/aorg-server", null, Digest)]
    [InlineData("ghcr.io/danielgerlag/aorg-server:v2@" + Digest, "ghcr.io/danielgerlag/aorg-server", "v2", Digest)]
    public void SplitImage_ParsesTagAndDigest(string image, string repository, string? tag, string? digest)
    {
        Assert.Equal((repository, tag, digest), KubernetesDeploy.SplitImage(image));
    }

    [Theory]
    [InlineData("--image", "ghcr.io/x/aorg-server@sha256:abc")]
    [InlineData("--image", "ghcr.io/x/aorg-server@md5:0123")]
    [InlineData("--image", "@" + Digest)]
    [InlineData("--image", "has space")]
    public void Parse_RejectsMalformedImages(string flag, string value)
    {
        Assert.IsType<KubernetesDeployParseResult.Error>(KubernetesDeploy.Parse(["kubernetes", flag, value], forceDestroy: false));
    }

    [Fact]
    public void Build_ImageDigestIsPassedToTheChart()
    {
        var pinned = KubernetesDeployPlanner.Build(Parse("kubernetes", "--image", "registry.local:5000/aorg-server@" + Digest), releaseExists: true, null, null);
        Assert.Equal("registry.local:5000/aorg-server", (string?)pinned.Flags["image"]?["repository"]);
        Assert.Equal("", (string?)pinned.Flags["image"]?["tag"]);
        Assert.Equal(Digest, (string?)pinned.Flags["image"]?["digest"]);

        var tagged = KubernetesDeployPlanner.Build(Parse("kubernetes", "--image", "registry.local:5000/aorg-server:v3"), releaseExists: true, null, null);
        Assert.Equal("v3", (string?)tagged.Flags["image"]?["tag"]);
        Assert.Equal("", (string?)tagged.Flags["image"]?["digest"]);
    }

    [Theory]
    [InlineData("replicaCount=1,postgresql.external.password=private", "replicaCount=1,postgresql.external.password=***")]
    [InlineData("a=1,secrets.env.KEY=v,b=2", "a=1,secrets.env.KEY=***,b=2")]
    [InlineData("postgresql.external.password=a\\,b,replicaCount=2", "postgresql.external.password=***,replicaCount=2")]
    [InlineData("list={x,y},models.foundry.clientSecret=s", "list={x,y},models.foundry.clientSecret=***")]
    [InlineData("replicaCount=2,orphan", "replicaCount=2,***")]
    [InlineData("resources.limits.memory=2Gi", "resources.limits.memory=2Gi")]
    [InlineData("secrets.existingSecret=aorg-keys", "secrets.existingSecret=aorg-keys")]
    public void RedactSet_RedactsEveryAssignment(string input, string expected)
    {
        Assert.Equal(expected, KubernetesDeployPlanner.RedactSet(input));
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

        var args = KubernetesDeployPlanner.UpgradeArgs(options, "/chart", "/d.json", releaseExists: true, namespaceExists: true);

        Assert.Equal(
            ["upgrade", "--install", "auto-org", "/chart", "--namespace", "auto-org", "--kube-context", "kind-dev",
             "--values", "/d.json", "--values", "a.yaml", "--values", "b.yaml", "--values", "-", "--set", "x=1",
             "--reset-then-reuse-values", "--wait", "--timeout", "5m"],
            args);
    }

    [Fact]
    public void UpgradeArgs_DryRunHidesSecrets()
    {
        var server = KubernetesDeployPlanner.UpgradeArgs(Parse("kubernetes", "--dry-run"), "/chart", null, releaseExists: false, namespaceExists: true);
        var client = KubernetesDeployPlanner.UpgradeArgs(Parse("kubernetes", "--dry-run"), "/chart", null, releaseExists: false, namespaceExists: false);

        Assert.Contains("--dry-run=server", server);
        Assert.Contains("--dry-run=client", client);
        Assert.Contains("--hide-secret", server);
        Assert.DoesNotContain("--wait", server);
        Assert.DoesNotContain("--reset-then-reuse-values", server);
    }

    [Theory]
    [InlineData("v3.22.1+gd6c1a0e", true)]
    [InlineData("v3.15.0", true)]
    [InlineData("v3.14.4", false)]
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
    public void FullName_KeepsRoomForDerivedNames()
    {
        var longest = new string('a', KubernetesDeploy.MaxReleaseLength);
        var name = KubernetesDeploy.FullName(longest);
        Assert.Equal(KubernetesDeploy.MaxFullNameLength, name.Length);
        Assert.Equal(name, KubernetesDeployRunner.FullName(longest, new JsonObject()));
        Assert.True((name + "-orleans-schema").Length <= 63);
        Assert.Equal(KubernetesDeploy.MaxFullNameLength, KubernetesDeployRunner.FullName("x", new JsonObject { ["fullnameOverride"] = new string('b', 60) }).Length);
        Assert.IsType<KubernetesDeployParseResult.Ok>(KubernetesDeploy.Parse(["kubernetes", "--release", longest], forceDestroy: false));
        Assert.IsType<KubernetesDeployParseResult.Error>(KubernetesDeploy.Parse(["kubernetes", "--release", longest + "a"], forceDestroy: false));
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
    public async Task Execute_KeepsKeysOffTheDiskAndOutOfTheArguments()
    {
        string[] keys = ["vertex-key-1", "bedrock-key-1", "client-secret-1"];
        var process = new FakeKube();
        process.On("helm get values", 0, "{}");
        var stdout = new StringWriter();
        var onDisk = new List<string>();
        process.OnUpgrade = args =>
        {
            // The chart, and everything else the deploy wrote for helm.
            var workDir = Path.GetDirectoryName(args[3])!;
            Assert.StartsWith("aorg-k8s-", Path.GetFileName(workDir));
            onDisk.AddRange(Directory.EnumerateFiles(workDir, "*", SearchOption.AllDirectories).Where(f => keys.Any(File.ReadAllText(f).Contains)));
        };

        var code = await KubernetesDeployRunner.ExecuteAsync(
            Parse("kubernetes", "--vertex-api-key", keys[0], "--bedrock-api-key", keys[1], "--azure-client-secret", keys[2], "--no-verify"),
            process, new FakeVerifier(true), stdout, new StringWriter(), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Empty(onDisk);
        Assert.DoesNotContain(process.Calls.Append(stdout.ToString()), text => keys.Any(text.Contains));
        Assert.All(keys, key => Assert.Contains(key, process.UpgradeInput));
    }

    [Fact]
    public async Task Process_ReadsItsInputUnchangedAndMayStopBeforeTheEnd()
    {
        var run = new SystemKubeProcess();
        var large = $"käy {new string('x', 200_000)}";
        var (reader, args) = OperatingSystem.IsWindows() ? ("powershell", new[] { "-NoProfile", "-Command", "$s=[Console]::OpenStandardInput();$b=New-Object IO.MemoryStream;$s.CopyTo($b);$h=[Security.Cryptography.SHA256]::Create().ComputeHash($b.ToArray());[BitConverter]::ToString($h).Replace('-','').ToLower()" })
            : ("/bin/sh", ["-c", "if command -v sha256sum >/dev/null; then sha256sum; else shasum -a 256; fi"]);
        var read = await run.RunAsync(reader, args, null, null, CancellationToken.None, large);
        Assert.StartsWith(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(large))), read.Stdout);

        var (quitter, quit) = OperatingSystem.IsWindows() ? ("cmd", new[] { "/c", "echo bad flag 1>&2 & exit 3" }) : ("/bin/sh", ["-c", "echo bad flag >&2; exit 3"]);
        var stopped = await run.RunAsync(quitter, quit, null, null, CancellationToken.None, new string('x', 2_000_000));
        Assert.Equal(3, stopped.ExitCode);
        Assert.Contains("bad flag", stopped.Stderr);
    }

    [Fact]
    public async Task Helm_ReadsTheFlagsFromStandardInputAfterEveryFile()
    {
        if (!HelmAvailable())
            return;
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """{"secrets":{"env":{"FROM_FILE":"file-value","BOTH":"file-value"}}}""");
            var rendered = await new SystemKubeProcess().RunAsync("helm", ["template", "t", ChartDir, "--values", file, "--values", "-"], null, null, CancellationToken.None,
                """{"secrets":{"env":{"BOTH":"flag-value"}}}""");
            Assert.True(rendered.ExitCode == 0, rendered.Stderr);
            Assert.Contains($"env-FROM_FILE: \"{Convert.ToBase64String("file-value"u8)}\"", rendered.Stdout);
            Assert.Contains($"env-BOTH: \"{Convert.ToBase64String("flag-value"u8)}\"", rendered.Stdout);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("-")]
    [InlineData(" - ")]
    [InlineData("-,prod.yaml")]
    [InlineData("prod.yaml, -")]
    [InlineData("prod.yaml,\"-\"")]
    [InlineData("/dev/stdin")]
    [InlineData("/dev/./stdin")]
    [InlineData("/dev//fd/../fd/0")]
    [InlineData("/dev/fd/0")]
    [InlineData("/proc/self/fd/0")]
    public void Parse_RefusesValuesFromStdin(string file)
    {
        if (OperatingSystem.IsWindows() && (file.Contains("/./") || file.Contains("//"))) return; // only Unix has these files
        var error = Assert.IsType<KubernetesDeployParseResult.Error>(KubernetesDeploy.Parse(["kubernetes", "--values", file], forceDestroy: false));
        Assert.Contains("standard input", error.Message);
        Assert.Equal(["a-b.yaml,./-"], Parse("kubernetes", "--values", "a-b.yaml,./-").ValuesFiles);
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
    public async Task Execute_VerifiesTheAdminPortWhenTheServerHasOne()
    {
        var process = new FakeKube();
        process.On("helm get values", 0, """{"replicaCount":1,"service":{"port":8080},"server":{"adminPort":{"enabled":true,"port":9090}}}""");
        process.On("kubectl get secret", 0, Convert.ToBase64String("k"u8.ToArray()));
        var verifier = new FakeVerifier(true);

        var code = await KubernetesDeployRunner.ExecuteAsync(Parse("kubernetes"), process, verifier, new StringWriter(), new StringWriter(), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Equal(new KubeVerifyTarget("auto-org", "auto-org", 8080, "k", null, 9090), verifier.Target);
    }

    [Fact]
    public async Task Execute_RejectsOldHelm()
    {
        var process = new FakeKube();
        process.On("helm version", 0, "v3.12.0+gabc");
        var stderr = new StringWriter();

        var code = await KubernetesDeployRunner.ExecuteAsync(Parse("kubernetes"), process, new FakeVerifier(true), new StringWriter(), stderr, CancellationToken.None);

        Assert.Equal(1, code);
        Assert.Contains("Helm 3.15", stderr.ToString());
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
    public async Task Destroy_KeepVolumesKeepsThePasswordOfTheRetainedDatabase()
    {
        var process = new FakeKube();
        process.On("kubectl get namespace", 0, OwnedNamespace("auto-org"));
        process.On("kubectl get pvc", 0, "persistentvolumeclaim/data-auto-org-postgresql-0\n");

        var stdout = new StringWriter();

        var code = await KubernetesDeployRunner.ExecuteAsync(Parse("kubernetes", "--destroy", "--keep-volumes"), process, new FakeVerifier(true), stdout, new StringWriter(), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains(process.Calls, c => c.StartsWith("helm uninstall", StringComparison.Ordinal));
        Assert.DoesNotContain(process.Calls, c => c.Contains("delete secret", StringComparison.Ordinal) || c.Contains("delete pvc", StringComparison.Ordinal));
        Assert.Contains("keep the bundled PostgreSQL password", stdout.ToString());
    }

    [Fact]
    public async Task Destroy_WithoutKeepVolumesDeletesLeftoverSecrets()
    {
        var process = new FakeKube();
        process.On("kubectl get namespace", 0, """{"metadata":{"labels":{"team":"a"}}}""");
        process.On("kubectl get pvc", 0, "persistentvolumeclaim/state-auto-org-0\n");

        var code = await KubernetesDeployRunner.ExecuteAsync(Parse("kubernetes", "--destroy", "-n", "shared"), process, new FakeVerifier(true), new StringWriter(), new StringWriter(), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("kubectl delete secret --namespace shared -l app.kubernetes.io/instance=auto-org --ignore-not-found", process.Calls);
    }

    [Fact]
    public async Task Verify_ChecksAProtectedRouteThatExistsInEveryServerMode()
    {
        var target = new KubeVerifyTarget("auto-org", "auto-org", 80, "key", null);
        var server = new StubServer(adminKey: "key");
        using var http = server.Client();
        var stdout = new StringWriter();

        var ok = await PortForwardVerifier.CheckAsync(http, null, target, stdout, new StringWriter(), CancellationToken.None);

        Assert.True(ok);
        Assert.Contains("/healthz", server.Requests[0]);
        Assert.Contains(server.Requests, r => r == "GET /openapi.json (anonymous)");
        Assert.Contains(server.Requests, r => r == "GET /openapi.json (key)");
        Assert.DoesNotContain(server.Requests, r => r.Contains("/v1/state", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Verify_RequiresTheAuthenticatedRequestToSucceed()
    {
        var target = new KubeVerifyTarget("auto-org", "auto-org", 80, "key", null);
        var server = new StubServer(adminKey: "key") { AuthorizedStatus = HttpStatusCode.NotFound };
        using var http = server.Client();
        var stderr = new StringWriter();

        var ok = await PortForwardVerifier.CheckAsync(http, null, target, new StringWriter(), stderr, CancellationToken.None);

        Assert.False(ok);
        Assert.Contains("expected 200", stderr.ToString());
    }

    [Fact]
    public async Task Verify_RunsAdminRoutesOnTheAdminListener()
    {
        var target = new KubeVerifyTarget("auto-org", "auto-org", 80, "key", 2, 8081);
        var publicServer = new StubServer(adminKey: "key") { ServesAdminRoutes = false };
        var adminServer = new StubServer(adminKey: "key") { Peers = 2 };
        using var publicHttp = publicServer.Client();
        using var adminHttp = adminServer.Client();

        var ok = await PortForwardVerifier.CheckAsync(publicHttp, adminHttp, target, new StringWriter(), new StringWriter(), CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(["GET /healthz"], publicServer.Requests);
        Assert.Contains("GET /ring (key)", adminServer.Requests);
        Assert.Contains("GET /openapi.json (key)", adminServer.Requests);
    }

    [Fact]
    public async Task Verify_FailsWhenAdminRoutesAreOnlyOnAnUnreachablePublicPort()
    {
        var target = new KubeVerifyTarget("auto-org", "auto-org", 80, "key", null);
        var server = new StubServer(adminKey: "key") { ServesAdminRoutes = false };
        using var http = server.Client();
        var stderr = new StringWriter();

        Assert.False(await PortForwardVerifier.CheckAsync(http, null, target, new StringWriter(), stderr, CancellationToken.None));
        Assert.Contains("expected 401", stderr.ToString());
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

    private static async Task<string> RenderAsync(string release, params string[] args)
    {
        var (code, output) = await RunHelmAsync(["template", release, ChartDir, .. args]);
        Assert.True(code == 0, output);
        return output;
    }

    private static string Section(string text, string from, string to)
    {
        var start = text.IndexOf(from, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{from}' not found");
        var end = text.IndexOf(to, start, StringComparison.Ordinal);
        Assert.True(end > start, $"'{to}' not found after '{from}'");
        return text[start..end];
    }

    private static string SchemaInit(string rendered) => Section(rendered, "initContainers:", "      containers:");

    [Fact]
    public async Task Chart_SchemaInitUsesTheDatabaseTheSilosConnectTo()
    {
        if (!HelmAvailable())
            return;
        var custom = SchemaInit(await RenderAsync("t", "--values", Path.Combine(ChartDir, "ci", "orleans-custom-values.yaml")));
        Assert.Contains("name: ORLEANS_STORAGE_CONN", custom);
        Assert.Contains("key: orleans-connection-string", custom);
        Assert.DoesNotContain("PGHOST", custom);

        var existing = SchemaInit(await RenderAsync("t", "--values", Path.Combine(ChartDir, "ci", "orleans-postgres-values.yaml"),
            "--set", "cluster.orleans.existingSecret=orleans-conn", "--set", "cluster.orleans.existingSecretKey=conn"));
        Assert.Contains("name: orleans-conn", existing);
        Assert.Contains("key: conn", existing);
        Assert.DoesNotContain("PGHOST", existing);

        var parts = SchemaInit(await RenderAsync("t", "--values", Path.Combine(ChartDir, "ci", "orleans-postgres-values.yaml")));
        Assert.Contains("name: PGHOST", parts);
        Assert.DoesNotContain("ORLEANS_STORAGE_CONN", parts);
    }

    [Fact]
    public async Task Chart_SchemaInitPassesTheConfiguredSslModeUnchanged()
    {
        if (!HelmAvailable())
            return;
        var rendered = SchemaInit(await RenderAsync("t", "--set", "replicaCount=2", "--set", "state.store=memory", "--set", "cluster.mode=orleans",
            "--set", "postgresql.external.host=db.example.internal", "--set", "postgresql.external.password=pw", "--set", "postgresql.external.sslMode=VerifyFull"));
        Assert.Contains("name: PGSSLMODE", rendered);
        Assert.Contains("value: \"VerifyFull\"", rendered);
    }

    [Theory]
    [InlineData("VerifyFull", "verify-full")]
    [InlineData("VerifyCA", "verify-ca")]
    [InlineData("Require", "require")]
    [InlineData("Disable", "disable")]
    [InlineData("prefer", "prefer")]
    public async Task SchemaScript_MapsNpgsqlSslModesToLibpq(string npgsql, string libpq)
    {
        if (OperatingSystem.IsWindows())
            return;
        var env = await RunSchemaScriptAsync(new() { ["PGHOST"] = "db", ["PGSSLMODE"] = npgsql });
        Assert.Equal("0", env["exit"]);
        Assert.Equal(libpq, env["PGSSLMODE"]);
        Assert.Equal("db", env["PGHOST"]);
    }

    [Fact]
    public async Task SchemaScript_ReadsTheNpgsqlConnectionString()
    {
        if (OperatingSystem.IsWindows())
            return;
        var env = await RunSchemaScriptAsync(new()
        {
            ["ORLEANS_STORAGE_CONN"] = "Host=db.example.internal;Port=5433;Database=orleans;Username=aorg;Password=p@ss=w0rd;SSL Mode=VerifyCA;Trust Server Certificate=true"
        });
        Assert.Equal("0", env["exit"]);
        Assert.Equal("db.example.internal", env["PGHOST"]);
        Assert.Equal("5433", env["PGPORT"]);
        Assert.Equal("orleans", env["PGDATABASE"]);
        Assert.Equal("aorg", env["PGUSER"]);
        Assert.Equal("p@ss=w0rd", env["PGPASSWORD"]);
        Assert.Equal("verify-ca", env["PGSSLMODE"]);

        var quoted = await RunSchemaScriptAsync(new() { ["ORLEANS_STORAGE_CONN"] = "Server=h;User Id=u;Password=\"two words\";Database=d" });
        Assert.Equal("h", quoted["PGHOST"]);
        Assert.Equal("u", quoted["PGUSER"]);
        Assert.Equal("two words", quoted["PGPASSWORD"]);
        Assert.False(quoted.ContainsKey("PGSSLMODE"));
    }

    [Fact]
    public async Task SchemaScript_RejectsAnUnknownSslMode()
    {
        if (OperatingSystem.IsWindows())
            return;
        var env = await RunSchemaScriptAsync(new() { ["PGHOST"] = "db", ["PGSSLMODE"] = "Sometimes" });
        Assert.NotEqual("0", env["exit"]);
    }

    /// <summary>Runs the chart's schema script with stub pg_isready and psql, and returns the PG* variables psql saw.</summary>
    private static async Task<Dictionary<string, string>> RunSchemaScriptAsync(Dictionary<string, string> environment)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-schema-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var capture = Path.Combine(dir, "psql-env.txt");
            await File.WriteAllTextAsync(Path.Combine(dir, "pg_isready"), "#!/bin/sh\nexit 0\n");
            await File.WriteAllTextAsync(Path.Combine(dir, "psql"), $"#!/bin/sh\ncat > /dev/null\nenv | grep '^PG' | sort > '{capture}'\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(Path.Combine(dir, "pg_isready"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.SetUnixFileMode(Path.Combine(dir, "psql"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var info = new ProcessStartInfo("sh") { RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add(Path.Combine(ChartDir, "files", "orleans-postgres-schema.sh"));
            foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("PG", StringComparison.Ordinal) || k == "ORLEANS_STORAGE_CONN").ToList())
                info.Environment.Remove(name);
            info.Environment["PATH"] = dir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            info.Environment["SCHEMA_DIR"] = dir;
            foreach (var (key, value) in environment)
                info.Environment[key] = value;
            using var p = Process.Start(info)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);

            var result = new Dictionary<string, string> { ["exit"] = p.ExitCode.ToString() };
            if (File.Exists(capture))
            {
                foreach (var line in await File.ReadAllLinesAsync(capture))
                {
                    var eq = line.IndexOf('=');
                    result[line[..eq]] = line[(eq + 1)..];
                }
            }
            return result;
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Chart_KeepsTheBundledDatabasePasswordWithItsVolume()
    {
        if (!HelmAvailable())
            return;
        var rendered = await RenderAsync("t", "--values", Path.Combine(ChartDir, "ci", "single-postgres-values.yaml"));
        var secret = Section(rendered, "name: t-auto-org-db-auth", "type: Opaque");
        Assert.Contains("helm.sh/resource-policy: keep", secret);
        Assert.Contains("name: t-auto-org-db-auth\n                  key: postgres-password", rendered);

        var ephemeral = await RenderAsync("t", "--values", Path.Combine(ChartDir, "ci", "single-postgres-values.yaml"), "--set", "postgresql.persistence.enabled=false");
        Assert.DoesNotContain("helm.sh/resource-policy", ephemeral);
    }

    [Fact]
    public async Task Chart_PassesOrleansPortsToTheServer()
    {
        if (!HelmAvailable())
            return;
        var rendered = await RenderAsync("t", "--values", Path.Combine(ChartDir, "ci", "orleans-custom-values.yaml"));
        var env = Section(rendered, "- name: ORLEANS_PROVIDER", "- name: ORLEANS_STORAGE_CONN");
        Assert.Contains("name: ORLEANS_SILO_PORT\n              value: \"12111\"", env);
        Assert.Contains("name: ORLEANS_GATEWAY_PORT\n              value: \"31000\"", env);
        Assert.Contains("containerPort: 12111", rendered);
        Assert.Contains("containerPort: 31000", rendered);

        var defaults = await RenderAsync("t", "--values", Path.Combine(ChartDir, "ci", "orleans-postgres-values.yaml"));
        Assert.Contains("name: ORLEANS_SILO_PORT\n              value: \"11111\"", defaults);
    }

    [Fact]
    public async Task Chart_PinsTheImageByDigest()
    {
        if (!HelmAvailable())
            return;
        var pinned = await RenderAsync("t", "--set", "image.tag=", "--set", $"image.digest={Digest}");
        Assert.Contains($"image: \"ghcr.io/danielgerlag/aorg-server@{Digest}\"", pinned);
        Assert.Contains("imagePullPolicy: IfNotPresent", pinned);

        var both = await RenderAsync("t", "--set", "image.tag=v2", "--set", $"image.digest={Digest}");
        Assert.Contains($"image: \"ghcr.io/danielgerlag/aorg-server:v2@{Digest}\"", both);
        Assert.Contains("app.kubernetes.io/version: \"v2\"", both);

        var tagOnly = await RenderAsync("t", "--set", "image.tag=v2");
        Assert.Contains("image: \"ghcr.io/danielgerlag/aorg-server:v2\"", tagOnly);

        var (code, output) = await RunHelmAsync("template", "t", ChartDir, "--set", "image.digest=sha256:abc");
        Assert.NotEqual(0, code);
        Assert.Contains("image.digest must look like", output);
    }

    [Fact]
    public async Task Chart_DerivedResourceNamesStayWithin63Characters()
    {
        if (!HelmAvailable())
            return;
        var release = new string('r', KubernetesDeploy.MaxReleaseLength);
        foreach (var values in new[] { "orleans-postgres-values.yaml", "orleans-redis-values.yaml", "single-postgres-values.yaml" })
        {
            var rendered = await RenderAsync(release, "--values", Path.Combine(ChartDir, "ci", values));
            var names = rendered.Split('\n')
                .Where(l => l.StartsWith("  name: ", StringComparison.Ordinal) || l.StartsWith("  serviceName: ", StringComparison.Ordinal))
                .Select(l => l[(l.IndexOf(": ", StringComparison.Ordinal) + 2)..].Trim().Trim('"'))
                .ToList();
            Assert.NotEmpty(names);
            Assert.All(names, n => Assert.True(n.Length <= 63, $"{values}: '{n}' is {n.Length} characters."));
            Assert.Contains(names, n => n == KubernetesDeploy.FullName(release));
        }

        var longest = new string('r', 53);
        var capped = await RenderAsync(longest, "--values", Path.Combine(ChartDir, "ci", "orleans-postgres-values.yaml"));
        var fullName = longest[..KubernetesDeploy.MaxFullNameLength];
        Assert.Contains($"name: {fullName}-generated\n", capped);
        Assert.Contains($"name: {fullName}\n", capped);
        Assert.Contains($"serviceName: {fullName}-headless", capped);
    }

    [Fact]
    public async Task Chart_AgentSandbox_AlignsWarmPoolAndServiceAccountWiring()
    {
        if (!HelmAvailable())
            return;

        var disabled = await RenderAsync("t") + "\n---";
        Assert.DoesNotContain("kind: SandboxWarmPool", disabled);
        Assert.Contains("automountServiceAccountToken: false", Section(disabled, "kind: ServiceAccount", "---"));
        Assert.Contains("automountServiceAccountToken: false", Section(disabled, "kind: StatefulSet", "containers:"));

        var enabled = await RenderAsync("t", "--set", "sandboxes.enabled=true") + "\n---";
        var warmPool = Section(enabled, "kind: SandboxWarmPool", "---");
        Assert.Contains("name: aorg-agent-sandbox\n", warmPool);
        Assert.DoesNotContain("name: aorg-agent-sandbox-pool", warmPool);
        Assert.Contains("sandboxTemplateRef:\n    name: aorg-agent-sandbox", warmPool);

        var roleBinding = Section(enabled, "kind: RoleBinding", "roleRef:");
        Assert.Contains("name: t-auto-org\n", roleBinding);
        Assert.DoesNotContain("name: default\n", roleBinding);

        Assert.Contains("automountServiceAccountToken: true", Section(enabled, "kind: ServiceAccount", "---"));
        Assert.Contains("automountServiceAccountToken: true", Section(enabled, "kind: StatefulSet", "containers:"));

        var overridden = await RenderAsync(
            "t",
            "--set", "sandboxes.enabled=true",
            "--set", "sandboxes.warmPoolName=custom-pool",
            "--set", "sandboxes.serviceAccountName=custom-sa") + "\n---";
        Assert.Contains("name: custom-pool\n", Section(overridden, "kind: SandboxWarmPool", "---"));
        Assert.Contains("name: custom-sa\n", Section(overridden, "kind: RoleBinding", "roleRef:"));

        // Zero standby replicas must still render the required v1beta1 SandboxWarmPool object.
        var zeroReplicas = await RenderAsync(
            "t",
            "--set", "sandboxes.enabled=true",
            "--set", "sandboxes.warmPoolReplicas=0") + "\n---";
        var zeroPool = Section(zeroReplicas, "kind: SandboxWarmPool", "---");
        Assert.Contains("name: aorg-agent-sandbox\n", zeroPool);
        Assert.Contains("replicas: 0\n", zeroPool);
        Assert.Contains("sandboxTemplateRef:\n    name: aorg-agent-sandbox", zeroPool);

        // Negative warmPoolReplicas fails with an actionable template error.
        var (negCode, negOutput) = await RunHelmAsync(
            "template", "t", ChartDir,
            "--set", "sandboxes.enabled=true",
            "--set", "sandboxes.warmPoolReplicas=-1");
        Assert.NotEqual(0, negCode);
        Assert.Contains("warmPoolReplicas must be >= 0", negOutput, StringComparison.Ordinal);

        // Example standalone manifest includes both SandboxTemplate and matching v1beta1 SandboxWarmPool.
        var exampleManifest = File.ReadAllText(Path.Combine(RepoRoot, "examples", "GitHubSoftwareFactory", "k8s", "sandbox-template.yaml")).Replace("\r\n", "\n");
        Assert.Contains("kind: SandboxTemplate", exampleManifest);
        Assert.Contains("kind: SandboxWarmPool", exampleManifest);
        Assert.Contains("sandboxTemplateRef:\n    name: gh-builder-sandbox", exampleManifest);
    }

    [Fact]
    public async Task Chart_AgentSandbox_SetsUnmanagedNetworkPolicyAndClusterFirstDns()
    {
        var templateText = File.ReadAllText(Path.Combine(ChartDir, "templates", "agent-sandbox.yaml"));
        Assert.Contains("networkPolicyManagement: Unmanaged", templateText);
        Assert.Contains("dnsPolicy: ClusterFirst", templateText);
        Assert.DoesNotContain("gt (int .Values.sandboxes.warmPoolReplicas) 0", templateText);
        Assert.Contains("sandboxes.warmPoolReplicas must be >= 0", templateText);

        var exampleManifest = File.ReadAllText(Path.Combine(RepoRoot, "examples", "GitHubSoftwareFactory", "k8s", "sandbox-template.yaml"));
        Assert.Contains("kind: SandboxTemplate", exampleManifest);
        Assert.Contains("kind: SandboxWarmPool", exampleManifest);
        Assert.Contains("sandboxTemplateRef:\n    name: gh-builder-sandbox", exampleManifest.Replace("\r\n", "\n"));

        if (!HelmAvailable())
            return;

        var defaultNetPol = await RenderAsync("t", "--set", "sandboxes.enabled=true") + "\n---";
        var defaultTemplate = Section(defaultNetPol, "kind: SandboxTemplate", "---");
        Assert.Contains("networkPolicyManagement: Unmanaged", defaultTemplate);
        Assert.Contains("dnsPolicy: ClusterFirst", defaultTemplate);
        Assert.Contains("name: sandbox-proxy\n              containerPort: 18080", defaultNetPol);

        var disabledNetPol = await RenderAsync(
            "t",
            "--set", "sandboxes.enabled=true",
            "--set", "sandboxes.networkPolicy.enabled=false") + "\n---";
        var disabledTemplate = Section(disabledNetPol, "kind: SandboxTemplate", "---");
        Assert.DoesNotContain("networkPolicyManagement: Unmanaged", disabledTemplate);
        Assert.Contains("dnsPolicy: ClusterFirst", disabledTemplate);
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

    /// <summary>A server that answers /healthz, and the admin routes with 401 or the configured status.</summary>
    private sealed class StubServer(string adminKey) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public bool ServesAdminRoutes { get; init; } = true;
        public HttpStatusCode AuthorizedStatus { get; init; } = HttpStatusCode.OK;
        public int Peers { get; init; } = 1;

        public HttpClient Client() => new(this) { BaseAddress = new Uri("http://stub") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var keyed = request.Headers.TryGetValues("X-AutoOrg-Api-Key", out var values) && values.Contains(adminKey);
            Requests.Add(path == "/healthz" ? "GET /healthz" : $"GET {path} ({(keyed ? "key" : "anonymous")})");
            HttpResponseMessage Reply(HttpStatusCode code, string body = "{}") => new(code) { Content = new StringContent(body) };
            if (path == "/healthz")
                return Task.FromResult(Reply(HttpStatusCode.OK, """{"mode":"appliance","cluster":"none","org":"x","podName":"p"}"""));
            if (!ServesAdminRoutes)
                return Task.FromResult(Reply(HttpStatusCode.NotFound));
            if (!keyed)
                return Task.FromResult(Reply(HttpStatusCode.Unauthorized));
            if (path == "/ring")
                return Task.FromResult(Reply(HttpStatusCode.OK, $$"""{"peers":[{{string.Join(',', Enumerable.Range(1, Peers).Select(i => $"\"10.0.0.{i}\""))}}]}"""));
            return Task.FromResult(Reply(AuthorizedStatus));
        }
    }

    private sealed class FakeKube : IKubeProcess
    {
        private readonly List<(string Prefix, KubeProcessResult Result)> _responses = [];
        public List<string> Calls { get; } = [];
        public Action<IReadOnlyList<string>>? OnUpgrade { get; set; }
        public string? UpgradeInput { get; private set; }

        public void On(string prefix, int code, string stdout = "", string stderr = "") => _responses.Add((prefix, new KubeProcessResult(code, stdout, stderr)));

        public Task<KubeProcessResult> RunAsync(string executable, IReadOnlyList<string> args, TextWriter? stdout, TextWriter? stderr, CancellationToken ct, string? input = null)
        {
            if (args[0] == "upgrade") UpgradeInput = input;
            var line = $"{executable} {string.Join(' ', args)}";
            Calls.Add(line);
            if (args[0] == "upgrade") OnUpgrade?.Invoke(args);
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
