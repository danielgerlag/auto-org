using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Persistence.AzureStorage;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using AutoOrg.Sandbox.Docker;
using AutoOrg.Sandbox.Kubernetes;
using AutoOrg.Server;
using AutoOrg.Verify;
using AutoOrg.Visualizer;
using Microsoft.Extensions.AI;
using Xunit;

namespace AutoOrg.Tests;

public sealed class PortableSandboxTests
{
    public PortableSandboxTests()
    {
        DockerSandboxProviders.Register();
        KubernetesSandboxProviders.Register();
    }

    private static void ForceDeleteDir(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
        }
        Directory.Delete(path, recursive: true);
    }

    private static bool IsContainerEngineAvailable()
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("docker", "info")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (p is null) return false;
            return p.WaitForExit(5000) && p.ExitCode == 0;
        }
        catch { return false; }
    }

    [Fact]
    public async Task SandboxTools_OptionalParameters_AreNotRequiredAndUseDefaults()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-sbx-tools-{Guid.NewGuid():N}");
        try
        {
            var profile = new SandboxProfileEntry("local-dev", Workdir: "/workspace");
            var binding = new SandboxBindingEntry("local_dir", tmp,
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["local-dev"] = profile },
                Options: new Dictionary<string, string> { ["trust_local_exec"] = "true" });
            await using var mgr = AgentSandboxManager.TryCreate(binding, tmp, new JsonDirAgentThreadStore(Path.Combine(tmp, "threads")), null)!;
            var sandbox = (await mgr.AcquireAsync("Builder", "thread", profile)).Sandbox;
            await sandbox.WriteFileTextAsync("sub/example.txt", "hello");

            var tools = SandboxAiTools.Build(sandbox, null, "scope").OfType<AIFunction>().ToDictionary(t => t.Name);
            var exec = tools["sandbox_exec"];
            var list = tools["sandbox_list_files"];
            var execRequired = exec.JsonSchema.GetProperty("required").EnumerateArray().Select(p => p.GetString()).ToArray();
            Assert.Equal(new[] { "command" }, execRequired);
            var execProperties = exec.JsonSchema.GetProperty("properties");
            Assert.True(execProperties.TryGetProperty("working_directory", out _));
            Assert.True(execProperties.TryGetProperty("timeout_sec", out _));
            Assert.True(list.JsonSchema.GetProperty("properties").TryGetProperty("path", out _));
            Assert.False(list.JsonSchema.TryGetProperty("required", out var listRequired) &&
                listRequired.EnumerateArray().Any(p => p.GetString() == "path"));

            var execResult = await exec.InvokeAsync(new AIFunctionArguments { ["command"] = "echo sandbox-ok" });
            using var execJson = JsonDocument.Parse(Assert.IsType<JsonElement>(execResult).GetString()!);
            Assert.Equal(0, execJson.RootElement.GetProperty("exit_code").GetInt32());
            Assert.Contains("sandbox-ok", execJson.RootElement.GetProperty("stdout").GetString());

            var subExecResult = await exec.InvokeAsync(new AIFunctionArguments
            {
                ["command"] = OperatingSystem.IsWindows() ? "cd" : "pwd",
                ["working_directory"] = "sub",
                ["timeout_sec"] = 10
            });
            using var subExecJson = JsonDocument.Parse(Assert.IsType<JsonElement>(subExecResult).GetString()!);
            Assert.Equal(0, subExecJson.RootElement.GetProperty("exit_code").GetInt32());
            Assert.Equal(Path.GetFullPath(Path.Combine(sandbox.Workdir, "sub")),
                Path.GetFullPath(subExecJson.RootElement.GetProperty("stdout").GetString()!.Trim()));

            var listResult = await list.InvokeAsync(new AIFunctionArguments());
            using var listJson = JsonDocument.Parse(Assert.IsType<JsonElement>(listResult).GetString()!);
            Assert.Contains(listJson.RootElement.EnumerateArray(), entry => entry.GetProperty("path").GetString() == "sub");

            var subResult = await list.InvokeAsync(new AIFunctionArguments { ["path"] = "sub" });
            using var subJson = JsonDocument.Parse(Assert.IsType<JsonElement>(subResult).GetString()!);
            Assert.Contains(subJson.RootElement.EnumerateArray(), entry => entry.GetProperty("path").GetString() == "sub/example.txt");
        }
        finally { ForceDeleteDir(tmp); }
    }

    [Fact]
    public void Bindings_ParseAndValidate_SandboxSections_AndRejectInvalid()
    {
        const string validToml = """
            [sandboxes]
            backend = "docker"
            idle_ttl_minutes = 20
            snapshot_on_idle = true
            workspace_archive = "filestore"

            [sandboxes.profiles.builder]
            image = "python:3.12-alpine"
            workdir = "/workspace"
            persist_user_toolchains = true
            cpu = 1.5
            memory_mb = 1024
            disk_mb = 4096
            egress = "proxy_only"
            allowed_hosts = ["api.github.com", "*.pypi.org"]
            env = { APP_ENV = "test", LOG_LEVEL = "debug" }

            [[sandboxes.profiles.builder.seed_files]]
            src = "./templates"
            dest = "/workspace/templates"
            readonly = true

            [[sandboxes.profiles.builder.credentials]]
            name = "github"
            hosts = ["api.github.com"]
            header = "Authorization"
            scheme = "Bearer"
            secret_env = "GITHUB_TOKEN"

            [sandboxes.profiles.builder.cloud_identity]
            aws_role_arn = "arn:aws:iam::123456789012:role/aorg-builder"
            aws_region = "us-east-1"
            token_ttl_sec = 900

            [agents.Coder]
            sandbox_profile = "builder"
            """;

        var cfg = OrgBindingsLoader.Parse(validToml);
        Assert.False(cfg.Providers.ContainsKey("sandboxes"));
        Assert.False(cfg.Providers.ContainsKey("agents"));
        Assert.NotNull(cfg.Sandboxes);
        Assert.Equal("docker", cfg.Sandboxes!.Backend);
        Assert.Equal("filestore", cfg.Sandboxes.WorkspaceArchive);
        Assert.True(cfg.Sandboxes.ProfileMap.TryGetValue("builder", out var prof));
        Assert.Equal("python:3.12-alpine", prof!.Image);
        Assert.Equal(1.5, prof.Cpu);
        Assert.Equal(1024, prof.MemoryMb);
        Assert.Equal("proxy_only", prof.Egress);
        Assert.Equal("test", prof.Env!["APP_ENV"]);
        Assert.Single(prof.SeedFiles!);
        Assert.True(prof.SeedFiles![0].ReadOnly);
        Assert.Single(prof.Credentials!);
        Assert.Equal("github", prof.Credentials![0].Name);
        Assert.Equal(900, prof.CloudIdentity!.TokenTtlSeconds);
        Assert.Equal("builder", cfg.AgentSandboxBindings["Coder"].SandboxProfile);

        // Unknown sandbox_profile fails closed
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("""
            [sandboxes]
            backend = "local_dir"
            [agents.Coder]
            sandbox_profile = "does-not-exist"
            """));

        // Invalid egress fails closed
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("""
            [sandboxes.profiles.p1]
            egress = "arbitrary"
            """));

        // Credential rule without hosts fails closed
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("""
            [[sandboxes.profiles.p1.credentials]]
            name = "gh"
            hosts = []
            secret_env = "GITHUB_TOKEN"
            """));

        // TOML parity regressions: single-bracket credentials/seed_files, quoted numeric cpu, blank allowed_hosts
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("""
            [sandboxes.profiles.p1.credentials]
            name = "gh"
            hosts = ["api.github.com"]
            secret_env = "GITHUB_TOKEN"
            """));
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("""
            [sandboxes.profiles.p1]
            cpu = "2.0"
            """));
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("""
            [sandboxes.profiles.p1]
            allowed_hosts = [""]
            """));
    }

    [Fact]
    public async Task LocalDir_Isolation_PathJail_SymlinkEscape_ReadOnlySeed_And_NodeMigration()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-sbx-unit-{Guid.NewGuid():N}");
        var nodeARoot = Path.Combine(tmp, "node-a");
        var nodeBRoot = Path.Combine(tmp, "node-b");
        var sharedThreadsDir = Path.Combine(tmp, "threads");
        var sharedFilesDir = Path.Combine(tmp, "files");
        var seedDir = Path.Combine(tmp, "seed");
        var outsideFile = Path.Combine(tmp, "outside-secret.txt");
        Directory.CreateDirectory(seedDir);
        await File.WriteAllTextAsync(Path.Combine(seedDir, "rules.md"), "immutable-rule");
        await File.WriteAllTextAsync(outsideFile, "TOP-SECRET-HOST");

        try
        {
            var profile = new SandboxProfileEntry(
                Name: "local-dev",
                Workdir: "/workspace",
                PersistUserToolchains: true,
                Egress: "deny_all",
                Env: new Dictionary<string, string> { ["CUSTOM_FLAG"] = "hello-sbx" },
                SeedFiles: [new SandboxSeedFileEntry(SourcePath: seedDir, DestinationPath: "/workspace/seed", ReadOnly: true)]);

            var bindingA = new SandboxBindingEntry("local_dir", nodeARoot, WorkspaceArchive: "filestore",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["local-dev"] = profile },
                Options: new Dictionary<string, string> { ["trust_local_exec"] = "true" });
            var bindingB = bindingA with { RootDir = nodeBRoot };

            var threadsA = new JsonDirAgentThreadStore(sharedThreadsDir);
            var filesA = new LocalFileStore(sharedFilesDir);
            await using var mgrA = AgentSandboxManager.TryCreate(bindingA, tmp, threadsA, filesA, hostNodeId: "node-a")!;

            var acqA = await mgrA.AcquireAsync("BuilderAgent", "issue-42", profile);
            Assert.True(acqA.Created);
            Assert.False(acqA.Hydrated);

            // Seed file readable & readonly enforced
            Assert.Equal("immutable-rule", await acqA.Sandbox.ReadFileTextAsync("seed/rules.md"));
            await Assert.ThrowsAsync<SandboxException>(() => acqA.Sandbox.WriteFileTextAsync("seed/rules.md", "tampered"));

            // Traversal & absolute path escape denied
            await Assert.ThrowsAsync<SandboxException>(() => acqA.Sandbox.WriteFileTextAsync("../escape.txt", "bad"));
            await Assert.ThrowsAsync<SandboxException>(() => acqA.Sandbox.ReadFileTextAsync("..\\..\\etc\\passwd"));
            await Assert.ThrowsAsync<SandboxException>(() => acqA.Sandbox.ReadFileTextAsync("/etc/passwd"));

            // Symlink escape denied (both live and DANGLING symlinks!)
            var symlinkPath = Path.Combine(acqA.Sandbox.Workdir, "evil-link.txt");
            var danglingPath = Path.Combine(acqA.Sandbox.Workdir, "dangling-escape.txt");
            var nonexistentOutside = Path.Combine(tmp, "should-never-be-created.txt");
            try
            {
                File.CreateSymbolicLink(symlinkPath, outsideFile);
                await Assert.ThrowsAsync<SandboxException>(() => acqA.Sandbox.ReadFileTextAsync("evil-link.txt"));
                File.Delete(symlinkPath);

                File.CreateSymbolicLink(danglingPath, nonexistentOutside);
                await Assert.ThrowsAsync<SandboxException>(() => acqA.Sandbox.WriteFileTextAsync("dangling-escape.txt", "pwned"));
                Assert.False(File.Exists(nonexistentOutside));
                File.Delete(danglingPath);
            }
            catch (UnauthorizedAccessException) { /* unprivileged Windows */ }

            // Parent-directory deletion cannot bypass readonly seed file protection
            await Assert.ThrowsAsync<SandboxException>(() => acqA.Sandbox.DeleteFileAsync("seed"));

            // Subdirectory working_directory preserves root AORG_WORKSPACE / PIP_TARGET
            await acqA.Sandbox.WriteFileTextAsync("sub/placeholder.txt", "ok");
            var subExec = await acqA.Sandbox.ExecAsync(new SandboxExecRequest(
                OperatingSystem.IsWindows() ? "echo %AORG_WORKSPACE%" : "printf '%s' \"$AORG_WORKSPACE\"",
                WorkingDirectory: "sub"));
            Assert.Equal(0, subExec.ExitCode);
            Assert.Equal(Path.GetFullPath(acqA.Sandbox.Workdir), Path.GetFullPath(subExec.Stdout.Trim()));

            // Thread isolation
            await acqA.Sandbox.WriteFileTextAsync("app/main.py", "print('v1')");
            var acqOther = await mgrA.AcquireAsync("BuilderAgent", "issue-99", profile);
            await Assert.ThrowsAsync<SandboxException>(() => acqOther.Sandbox.ReadFileTextAsync("app/main.py"));

            // Env & workspace-local toolchain persistence
            var execRes = await acqA.Sandbox.ExecAsync(new SandboxExecRequest(
                OperatingSystem.IsWindows() ? "echo %CUSTOM_FLAG%|%PIP_TARGET%" : "printf '%s|%s' \"$CUSTOM_FLAG\" \"$PIP_TARGET\""));
            Assert.Equal(0, execRes.ExitCode);
            Assert.Contains("hello-sbx", execRes.Stdout);
            Assert.Contains(".aorg-tools", execRes.Stdout);

            // Snapshot on Node A -> migrate to Node B (fresh local root, shared [threads] + [files])
            var snap = await acqA.Sandbox.SnapshotAsync();
            Assert.NotNull(snap.WorkspaceArchiveFileId);

            var threadsB = new JsonDirAgentThreadStore(sharedThreadsDir);
            var filesB = new LocalFileStore(sharedFilesDir);
            await using var mgrB = AgentSandboxManager.TryCreate(bindingB, tmp, threadsB, filesB, hostNodeId: "node-b")!;
            var acqB = await mgrB.AcquireAsync("BuilderAgent", "issue-42", profile);
            Assert.False(acqB.Created);
            Assert.True(acqB.Hydrated);
            Assert.Equal(1, acqB.Lease.MigrationCount);
            Assert.Equal("print('v1')", await acqB.Sandbox.ReadFileTextAsync("app/main.py"));
        }
        finally
        {
            if (Directory.Exists(tmp)) ForceDeleteDir(tmp);
        }
    }

    [Fact]
    public async Task EgressProxy_ZeroSecretInjection_Allowlist_And_Revocation()
    {
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        int upPort = ((IPEndPoint)upstream.LocalEndpoint).Port;
        string? receivedAuth = null;
        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var c = await upstream.AcceptTcpClientAsync(cts.Token);
                    await using var s = c.GetStream();
                    var buf = new byte[4096];
                    int n = await s.ReadAsync(buf, cts.Token);
                    var head = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
                    foreach (var l in head.Split("\r\n"))
                        if (l.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                            receivedAuth = l["Authorization:".Length..].Trim();
                    var body = Encoding.UTF8.GetBytes("{\"upstream\":\"ok\"}");
                    await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), cts.Token);
                    await s.WriteAsync(body, cts.Token);
                }
                catch { break; }
            }
        });

        const string secretEnv = "AORG_TEST_ZERO_SECRET_TOKEN";
        const string secretVal = "ghp_super_secret_never_in_sandbox_1234";
        Environment.SetEnvironmentVariable(secretEnv, secretVal);
        var auditEvents = new List<SandboxAuditEvent>();
        try
        {
            var profile = new SandboxProfileEntry(
                Name: "proxy-test",
                Egress: "proxy_only",
                AllowedHosts: [$"127.0.0.1:{upPort}"],
                Credentials: [new SandboxCredentialRuleEntry("github", [$"127.0.0.1:{upPort}"], "Authorization", "Bearer", secretEnv)]);

            await using var proxy = new SandboxEgressProxy(IPAddress.Loopback, 0, ev => { lock (auditEvents) auditEvents.Add(ev); });
            var tok = proxy.RegisterLease("Coder", "t1", profile);

            HttpClient MakeProxyClient()
            {
                var wp = new WebProxy($"http://127.0.0.1:{proxy.Port}") { Credentials = new NetworkCredential("aorg", tok) };
                return new HttpClient(new SocketsHttpHandler { Proxy = wp, UseProxy = true, PreAuthenticate = true });
            }

            using var client = MakeProxyClient();
            // Allowed host receives injected credential on the wire
            using var okResp = await client.GetAsync($"http://127.0.0.1:{upPort}/repos");
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            Assert.Equal($"Bearer {secretVal}", receivedAuth);

            // Unlisted host is blocked with 403
            using var denyResp = await client.GetAsync("http://evil.invalid:80/exfil");
            Assert.Equal(HttpStatusCode.Forbidden, denyResp.StatusCode);

            // Audit log records credential rule name, NEVER the secret value
            Assert.Contains(auditEvents, e => e.Kind == "egress_deny");
            Assert.DoesNotContain(auditEvents, e => e.Summary.Contains(secretVal, StringComparison.Ordinal));

            // Revoking the lease immediately blocks further requests with 407
            Assert.True(proxy.RevokeLease(tok));
            using var revokedResp = await client.GetAsync($"http://127.0.0.1:{upPort}/repos");
            Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, revokedResp.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretEnv, null);
            cts.Cancel();
            upstream.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task IdentityBroker_MintsShortLived_Aws_Azure_Gcp_AndRevokes()
    {
        var audits = new List<SandboxAuditEvent>();
        var identity = new SandboxCloudIdentityEntry(
            AwsRoleArn: "arn:aws:iam::123456789012:role/aorg-readonly",
            AwsRegion: "us-west-2",
            AzureManagedIdentityClientId: "11111111-2222-3333-4444-555555555555",
            GcpServiceAccount: "agent@demo.iam.gserviceaccount.com",
            TokenTtlSeconds: 300);

        // Fail-closed by default when no real upstream STS/IMDS/GCP endpoint or custom minter is configured
        await using (var failClosedBroker = new SandboxIdentityBroker(IPAddress.Loopback, 0))
        {
            var fcTok = failClosedBroker.RegisterLease("Deployer", "t-fc", identity);
            var fcEnv = failClosedBroker.BuildSandboxEnv(fcTok, identity, "127.0.0.1");
            using var fcHttp = new HttpClient();
            using var fcReq = new HttpRequestMessage(HttpMethod.Get, fcEnv["AWS_CONTAINER_CREDENTIALS_FULL_URI"]);
            fcReq.Headers.TryAddWithoutValidation("Authorization", fcEnv["AWS_CONTAINER_AUTHORIZATION_TOKEN"]);
            using var fcResp = await fcHttp.SendAsync(fcReq);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, fcResp.StatusCode);
        }

        // With an explicit minter configured, short-lived AWS/Azure/GCP tokens are minted and immediately revocable
        await using var broker = new SandboxIdentityBroker(
            IPAddress.Loopback,
            0,
            minter: new SyntheticTestCloudIdentityMinter(),
            onAudit: ev => { lock (audits) audits.Add(ev); });

        var tok = broker.RegisterLease("Deployer", "t-cloud", identity);
        var env = broker.BuildSandboxEnv(tok, identity, "127.0.0.1");

        using var http = new HttpClient();
        // AWS Container Credentials protocol
        using var awsReq = new HttpRequestMessage(HttpMethod.Get, env["AWS_CONTAINER_CREDENTIALS_FULL_URI"]);
        awsReq.Headers.TryAddWithoutValidation("Authorization", env["AWS_CONTAINER_AUTHORIZATION_TOKEN"]);
        using var awsResp = await http.SendAsync(awsReq);
        Assert.Equal(HttpStatusCode.OK, awsResp.StatusCode);
        var awsJson = JsonDocument.Parse(await awsResp.Content.ReadAsStringAsync());
        Assert.StartsWith("ASIA", awsJson.RootElement.GetProperty("AccessKeyId").GetString());

        // Azure Managed Identity protocol
        using var azReq = new HttpRequestMessage(HttpMethod.Get, $"{env["IDENTITY_ENDPOINT"]}?resource=https://vault.azure.net");
        azReq.Headers.TryAddWithoutValidation("X-IDENTITY-HEADER", env["IDENTITY_HEADER"]);
        using var azResp = await http.SendAsync(azReq);
        Assert.Equal(HttpStatusCode.OK, azResp.StatusCode);
        var azJson = JsonDocument.Parse(await azResp.Content.ReadAsStringAsync());
        Assert.StartsWith("aorg-test-az-", azJson.RootElement.GetProperty("access_token").GetString());

        // GCP external token protocol
        using var gcpReq = new HttpRequestMessage(HttpMethod.Get, env["AORG_GCP_IDENTITY_ENDPOINT"]);
        gcpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", env["AORG_GCP_IDENTITY_TOKEN"]);
        using var gcpResp = await http.SendAsync(gcpReq);
        Assert.Equal(HttpStatusCode.OK, gcpResp.StatusCode);

        // Immediate revocation -> 401
        Assert.True(broker.RevokeLease(tok));
        using var afterRevoke = new HttpRequestMessage(HttpMethod.Get, env["AWS_CONTAINER_CREDENTIALS_FULL_URI"]);
        afterRevoke.Headers.TryAddWithoutValidation("Authorization", tok);
        using var r401 = await http.SendAsync(afterRevoke);
        Assert.Equal(HttpStatusCode.Unauthorized, r401.StatusCode);
        Assert.Equal(3, audits.Count(a => a.Kind == "identity_mint"));
    }

    [Fact]
    public void CopilotSdk_RemoteSandbox_DeniesHostShellAndGit_LocalPinsWorkdir()
    {
        var agent = new AgentDecl("Coder", "builder", 6, [], [], [], ["Task"], [], "Lead", "Code carefully.");
        var tier = new ModelTierBinding("claude-sonnet-5", "", "copilot_sdk", AllowBuiltinTools: ["shell", "read", "write", "git"]);
        var customTools = new List<AITool> { AIFunctionFactory.Create(() => "ok", "sandbox_exec", "exec") };

        // Local sandbox pins WorkingDirectory AND still strips host shell/file/git builtins so path-jail & proxy hooks cannot be bypassed
        var localCfg = CopilotSdkAgentHost.BuildSessionConfig(agent, tier, null, null, "inst", customTools,
            sandboxWorkingDirectory: "/tmp/jailed-ws", isRemoteSandbox: false);
        Assert.Equal("/tmp/jailed-ws", localCfg.WorkingDirectory);
        Assert.False(localCfg.EnableHostGitOperations);
        Assert.Contains("sandbox_exec", localCfg.AvailableTools!);
        Assert.DoesNotContain("shell", localCfg.AvailableTools!);
        Assert.DoesNotContain("git", localCfg.AvailableTools!);

        // Remote/container sandbox strips host shell/read/write/git built-ins & disables host git
        var remoteCfg = CopilotSdkAgentHost.BuildSessionConfig(agent, tier, null, null, "inst", customTools,
            sandboxWorkingDirectory: null, isRemoteSandbox: true);
        Assert.False(remoteCfg.EnableHostGitOperations);
        Assert.Contains("sandbox_exec", remoteCfg.AvailableTools!);
        Assert.DoesNotContain("shell", remoteCfg.AvailableTools!);
        Assert.DoesNotContain("bash", remoteCfg.AvailableTools!);
        Assert.DoesNotContain("git", remoteCfg.AvailableTools!);
    }

    [Fact]
    public async Task SecurityRegressions_ProxyBodyLimits_IPv6_NoProxy_CrlfFilename_And_CompositeThreadKey()
    {
        // 1. IPv6 CONNECT authority parser
        Assert.True(SandboxEgressProxy.TryParseConnectAuthority("[::1]:443", out var ipv6Host, out var ipv6Port));
        Assert.Equal("::1", ipv6Host);
        Assert.Equal(443, ipv6Port);
        Assert.True(SandboxEgressProxy.TryParseConnectAuthority("[2001:db8::1]", out var ipv6DefaultHost, out var ipv6DefaultPort));
        Assert.Equal("2001:db8::1", ipv6DefaultHost);
        Assert.Equal(443, ipv6DefaultPort);

        // 2. Proxy rejects oversized Content-Length (413) and Transfer-Encoding: chunked (411) without OOM
        var profile = new SandboxProfileEntry("p", Egress: "proxy_only", AllowedHosts: ["127.0.0.1"]);
        await using var proxy = new SandboxEgressProxy(IPAddress.Loopback, 0);
        var tok = proxy.RegisterLease("Coder", "t1", profile);
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"aorg:{tok}"));

        async Task<string> SendRawAsync(string rawRequest)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, proxy.Port);
            await using var s = tcp.GetStream();
            await s.WriteAsync(Encoding.ASCII.GetBytes(rawRequest));
            var buf = new byte[1024];
            int n = await s.ReadAsync(buf);
            return Encoding.ASCII.GetString(buf, 0, n);
        }

        var resp413 = await SendRawAsync($"POST http://127.0.0.1:80/upload HTTP/1.1\r\nHost: 127.0.0.1\r\nProxy-Authorization: Basic {basic}\r\nContent-Length: 999999999\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 413", resp413);

        var resp411 = await SendRawAsync($"POST http://127.0.0.1:80/upload HTTP/1.1\r\nHost: 127.0.0.1\r\nProxy-Authorization: Basic {basic}\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 411", resp411);

        // 3. NO_PROXY set automatically when proxy_only + cloud_identity are combined
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-noproxy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var combinedProfile = new SandboxProfileEntry(
                "combined",
                Egress: "proxy_only",
                AllowedHosts: ["api.github.com"],
                CloudIdentity: new SandboxCloudIdentityEntry(AwsRoleArn: "arn:aws:iam::123456789012:role/test"));
            var b = new SandboxBindingEntry("local_dir", tmp,
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["combined"] = combinedProfile },
                Options: new Dictionary<string, string> { ["trust_local_exec"] = "true" });
            await using var mgr = AgentSandboxManager.TryCreate(b, tmp, new InMemoryAgentThreadStore(), null)!;
            var acq = await mgr.AcquireAsync("CloudCoder", "org/repo#42", combinedProfile);
            var check = await acq.Sandbox.ExecAsync(new SandboxExecRequest(
                OperatingSystem.IsWindows() ? "echo %NO_PROXY%" : "printf '%s' \"$NO_PROXY\""));
            Assert.Contains("127.0.0.1", check.Stdout);
            Assert.Contains("host.docker.internal", check.Stdout);

            // 4. CRLF filename sanitization strips CR/LF/quotes/semicolons
            var clean = SandboxHttp.SanitizeDownloadFileName("evil\r\nSet-Cookie: a=b; \"bad\".txt");
            Assert.DoesNotContain("\r", clean);
            Assert.DoesNotContain("\n", clean);
            Assert.DoesNotContain("\"", clean);
            Assert.DoesNotContain(";", clean);

            // 5. Pure POSIX path-jail blocks traversal & control chars for cloud providers
            Assert.Throws<SandboxException>(() => SandboxConventions.ResolveJailedPosixPath("/workspace", "../etc/passwd"));
            Assert.Throws<SandboxException>(() => SandboxConventions.ResolveJailedPosixPath("/workspace", "foo\n$(id)"));
            var (absPath, relPath) = SandboxConventions.ResolveJailedPosixPath("/workspace", "sub/file.txt");
            Assert.Equal("/workspace/sub/file.txt", absPath);
            Assert.Equal("sub/file.txt", relPath);
        }
        finally
        {
            ForceDeleteDir(tmp);
        }
    }

    [Fact]
    public async Task MissionControl_SandboxHttp_Discovery_Browse_PathJail_NoSniff_AndAdminAuth()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-mc-sbx-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            const string specSrc = """
                org SandboxUiOrg version "1.0.0"
                  msg Ping(id: Id)
                  msg Pong(id: Id)
                  actor Echo[id: Id] {
                    on p: Ping from Client { emit Pong(p.id) -> External }
                  }
                  verify Quick {
                    bounds { Id: {"1"} max_mailboxes: 2 max_agent_steps: 1 }
                    input Client: Ping -> Echo
                  }
                """;
            var specPath = Path.Combine(tmp, "org.aorg");
            var bindingsPath = Path.Combine(tmp, "aorg.toml");
            await File.WriteAllTextAsync(specPath, specSrc);
            await File.WriteAllTextAsync(bindingsPath, $"""
                [server]
                admin_api_key = "test-admin-secret-key-12345"

                [threads]
                backend = "json_dir"
                path = "{Path.Combine(tmp, "threads").Replace("\\", "\\\\")}"

                [files]
                backend = "local"
                path = "{Path.Combine(tmp, "files").Replace("\\", "\\\\")}"

                [sandboxes]
                backend = "local_dir"
                root_dir = "{Path.Combine(tmp, "sbx").Replace("\\", "\\\\")}"
                workspace_archive = "filestore"

                [sandboxes.profiles.dev]
                egress = "proxy_only"
                allowed_hosts = ["api.github.com"]

                [[sandboxes.profiles.dev.credentials]]
                name = "github"
                hosts = ["api.github.com"]
                secret_env = "GITHUB_TOKEN"
                """);

            int freePort;
            using (var l = new TcpListener(IPAddress.Loopback, 0))
            {
                l.Start();
                freePort = ((IPEndPoint)l.LocalEndpoint).Port;
            }
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "appliance",
                SpecPath = specPath,
                BindingsPath = bindingsPath,
                BindHost = "127.0.0.1",
                Port = freePort,
                EnableUi = true,
                ProofPolicyOverride = ProofPolicy.UnsafeUnverified
            });

            await server.App.StartAsync();
            var baseUrl = server.App.Urls.First();

            // Seed a sandbox lease + file via the live engine's AgentSandboxManager
            var profile = server.Engine!.Sandboxes!.TryGetProfile("dev")!;
            var acq = await server.Engine.Sandboxes.AcquireAsync("Coder", "thread-ui-1", profile);
            await acq.Sandbox.WriteFileTextAsync("hello.html", "<script>alert(1)</script>");

            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
            http.DefaultRequestHeaders.Add("X-AutoOrg-Api-Key", "test-admin-secret-key-12345");

            // 1. /mission/discovery advertises "sandboxes" & serves sandboxes.js
            var disc = JsonDocument.Parse(await http.GetStringAsync("/mission/discovery"));
            var caps = disc.RootElement.GetProperty("capabilities").EnumerateArray().Select(x => x.GetString()).ToList();
            Assert.Contains("sandboxes", caps);
            var jsResp = await http.GetAsync("/mission/sandboxes.js");
            Assert.Equal(HttpStatusCode.OK, jsResp.StatusCode);

            // 2. GET /v1/sandboxes lists lease & redacts secret values
            var listJson = await http.GetStringAsync("/v1/sandboxes");
            var listDoc = JsonDocument.Parse(listJson);
            Assert.True(listDoc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal(1, listDoc.RootElement.GetProperty("summary").GetProperty("total").GetInt32());
            Assert.Equal("env:GITHUB_TOKEN", listDoc.RootElement.GetProperty("profiles")[0].GetProperty("credentialRules")[0].GetProperty("secretSource").GetString());

            // 3. Path traversal rejected with 400 PATH_JAIL_VIOLATION
            var escapeResp = await http.GetAsync("/v1/sandboxes/Coder/thread-ui-1/files?read=1&path=../../etc/passwd");
            Assert.Equal(HttpStatusCode.BadRequest, escapeResp.StatusCode);

            // 4. XSS-safe preview headers (text/plain + nosniff + sandbox CSP)
            var fileResp = await http.GetAsync("/v1/sandboxes/Coder/thread-ui-1/files?read=1&path=hello.html");
            Assert.Equal(HttpStatusCode.OK, fileResp.StatusCode);
            Assert.Equal("text/plain", fileResp.Content.Headers.ContentType?.MediaType);
            Assert.Equal("nosniff", fileResp.Headers.GetValues("X-Content-Type-Options").First());
            Assert.Contains("sandbox", fileResp.Headers.GetValues("Content-Security-Policy").First());

            // 5. Unauthenticated mutating request returns 401
            using var anonHttp = new HttpClient { BaseAddress = new Uri(baseUrl) };
            var unauthSnap = await anonHttp.PostAsync("/v1/sandboxes/Coder/thread-ui-1/snapshot", new StringContent("{}"));
            Assert.Equal(HttpStatusCode.Unauthorized, unauthSnap.StatusCode);

            // 6. Authenticated snapshot, revoke-identity, and purge succeed
            var snapResp = await http.PostAsync("/v1/sandboxes/Coder/thread-ui-1/snapshot", new StringContent("{}"));
            Assert.Equal(HttpStatusCode.OK, snapResp.StatusCode);
            var revResp = await http.PostAsync("/v1/sandboxes/Coder/thread-ui-1/revoke-identity", new StringContent("{}"));
            Assert.Equal(HttpStatusCode.OK, revResp.StatusCode);
            var delResp = await http.DeleteAsync("/v1/sandboxes/Coder/thread-ui-1?purge=true");
            Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);

            await server.App.StopAsync();
        }
        finally
        {
            if (Directory.Exists(tmp)) ForceDeleteDir(tmp);
        }
    }

    [Fact]
    public async Task DockerSandbox_PreinstalledSoftware_RuntimeInstall_And_NodeAToNodeBMigration()
    {
        if (!IsContainerEngineAvailable()) return;

        var runId = Guid.NewGuid().ToString("N")[..8];
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-docker-sbx-{runId}");
        var sharedThreads = Path.Combine(tmp, "threads");
        var sharedFiles = Path.Combine(tmp, "files");
        var setupScript = Path.Combine(tmp, "setup.sh");
        var seedDir = Path.Combine(tmp, "seed");
        Directory.CreateDirectory(seedDir);
        await File.WriteAllTextAsync(Path.Combine(seedDir, "README.txt"), "seeded-in-docker");
        await File.WriteAllTextAsync(setupScript, "#!/bin/sh\necho 'preinstalled-v1' > /etc/aorg-preinstalled.txt\n");

        var profile = new SandboxProfileEntry(
            Name: $"py-{runId}",
            Image: "docker.io/library/python:3.12-alpine",
            SetupScript: setupScript,
            Workdir: "/workspace",
            PersistUserToolchains: true,
            Cpu: 1.0,
            MemoryMb: 512,
            Egress: "deny_all",
            Env: new Dictionary<string, string> { ["AORG_STAGE"] = "docker-e2e" },
            SeedFiles: [new SandboxSeedFileEntry(SourcePath: seedDir, DestinationPath: "/workspace/seed", ReadOnly: true)]);

        var binding = new SandboxBindingEntry(
            Backend: "docker",
            SnapshotOnIdle: false,
            WorkspaceArchive: "filestore",
            Profiles: new Dictionary<string, SandboxProfileEntry> { [profile.Name] = profile });

        var threadKey = $"docker-migrate-{runId}";
        await using var mgrA = AgentSandboxManager.TryCreate(binding, tmp, new JsonDirAgentThreadStore(sharedThreads), new LocalFileStore(sharedFiles), "node-alpha")!;
        await using var mgrB = AgentSandboxManager.TryCreate(binding, tmp, new JsonDirAgentThreadStore(sharedThreads), new LocalFileStore(sharedFiles), "node-beta")!;

        try
        {
            // 1. Node A acquires real container with baked setup_script & readonly seed files
            var acqA = await mgrA.AcquireAsync("DockerBuilder", threadKey, profile);
            Assert.True(acqA.Created);

            // Verify preinstalled file baked by setup_script is present
            var preCheck = await acqA.Sandbox.ExecAsync(new SandboxExecRequest("cat /etc/aorg-preinstalled.txt && printf '|%s' \"$AORG_STAGE\""));
            Assert.Equal(0, preCheck.ExitCode);
            Assert.Contains("preinstalled-v1", preCheck.Stdout);
            Assert.Contains("docker-e2e", preCheck.Stdout);

            // Verify seed file & readonly enforcement inside container (both file APIs AND kernel :ro bind mount against sandbox_exec!)
            Assert.Equal("seeded-in-docker", await acqA.Sandbox.ReadFileTextAsync("seed/README.txt"));
            await Assert.ThrowsAsync<SandboxException>(() => acqA.Sandbox.WriteFileTextAsync("seed/README.txt", "overwrite"));
            await Assert.ThrowsAsync<SandboxException>(() => acqA.Sandbox.DeleteFileAsync("seed"));
            var execRoTamper = await acqA.Sandbox.ExecAsync(new SandboxExecRequest("echo tampered > /workspace/seed/README.txt 2>&1"));
            Assert.NotEqual(0, execRoTamper.ExitCode);
            Assert.Equal("seeded-in-docker", await acqA.Sandbox.ReadFileTextAsync("seed/README.txt"));

            var lnRes = await acqA.Sandbox.ExecAsync(new SandboxExecRequest("ln -s /etc etc_link"));
            Assert.Equal(0, lnRes.ExitCode);
            await Assert.ThrowsAsync<SandboxException>(() => acqA.Sandbox.ReadFileTextAsync("etc_link/hosts"));
            await Assert.ThrowsAsync<SandboxException>(() => acqA.Sandbox.ListFilesAsync("etc_link"));
            await acqA.Sandbox.ExecAsync(new SandboxExecRequest("rm -f etc_link"));

            // Verify maxBytes check enforced inside container
            await acqA.Sandbox.WriteFileTextAsync("big.txt", new string('x', 500));
            await Assert.ThrowsAsync<SandboxException>(() => acqA.Sandbox.ReadFileBytesAsync("big.txt", maxBytes: 100));

            // 2. Agent installs a workspace-local Python package into $PIP_TARGET (/workspace/.aorg-tools/pip)
            var installRes = await acqA.Sandbox.ExecAsync(new SandboxExecRequest(
                "mkdir -p \"$PIP_TARGET/my_migrated_pkg\" && printf 'def greet(): return \"from-node-alpha\"\\n' > \"$PIP_TARGET/my_migrated_pkg/__init__.py\" && python3 -c \"import my_migrated_pkg; print(my_migrated_pkg.greet())\""));
            Assert.Equal(0, installRes.ExitCode);
            Assert.Contains("from-node-alpha", installRes.Stdout);
            await acqA.Sandbox.WriteFileTextAsync("work/state.txt", "checkpoint-42");

            // 3. Snapshot on Node A -> destroy Node A's container AND named volume completely (simulating full node loss!)
            var snap = await acqA.Sandbox.SnapshotAsync();
            Assert.NotNull(snap.WorkspaceArchiveFileId);
            await acqA.Sandbox.DestroyAsync(purgeWorkspace: false);
            var volName = snap.Metadata!["volume"];
            using (var rmVol = System.Diagnostics.Process.Start("docker", $"volume rm -f {volName}"))
                rmVol?.WaitForExit(10000);

            // 4. Node B picks up the same (agent, threadKey) -> hydrates /workspace from [files] -> runs installed package!
            var acqB = await mgrB.AcquireAsync("DockerBuilder", threadKey, profile);
            Assert.True(acqB.Hydrated);
            Assert.Equal(1, acqB.Lease.MigrationCount);
            Assert.Equal("checkpoint-42", await acqB.Sandbox.ReadFileTextAsync("work/state.txt"));

            var runOnB = await acqB.Sandbox.ExecAsync(new SandboxExecRequest("python3 -c \"import my_migrated_pkg; print(my_migrated_pkg.greet())\""));
            Assert.Equal(0, runOnB.ExitCode);
            Assert.Contains("from-node-alpha", runOnB.Stdout);
        }
        finally
        {
            await mgrB.DestroyAsync("DockerBuilder", threadKey, purgeWorkspace: true);
            if (Directory.Exists(tmp)) ForceDeleteDir(tmp);
        }
    }

    [Fact]
    public async Task Pr152ReviewRegressions_FailClosed_PostMergeScrub_ABAMigration_SymlinkMode_OrgScope_Gateway_And_UnifiedAudit()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-pr152-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        const string secretEnv = "AORG_PR152_SCRUB_SECRET";
        Environment.SetEnvironmentVariable(secretEnv, "never-leak-this-secret");
        try
        {
            // 1. local_dir fails closed on ExecAsync under deny_all when trust_local_exec is not opted in
            var untrustedProfile = new SandboxProfileEntry(
                "strict",
                Egress: "deny_all",
                Env: new Dictionary<string, string> { [secretEnv] = "explicit-in-profile-must-still-be-scrubbed" },
                Credentials: [new SandboxCredentialRuleEntry("gh", ["api.github.com"], "Authorization", "Bearer", secretEnv)]);
            var untrustedBinding = new SandboxBindingEntry("local_dir", Path.Combine(tmp, "untrusted"),
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["strict"] = untrustedProfile });
            await using (var uMgr = AgentSandboxManager.TryCreate(untrustedBinding, tmp, new InMemoryAgentThreadStore(), null)!)
            {
                var uAcq = await uMgr.AcquireAsync("Coder", "t-untrusted", untrustedProfile);
                await Assert.ThrowsAsync<SandboxException>(() => uAcq.Sandbox.ExecAsync(new SandboxExecRequest("echo hi")));
            }

            // 2. With trust_local_exec=true, secret_env is scrubbed EVEN when placed in profile.Env
            var trustedBindingA = new SandboxBindingEntry("local_dir", Path.Combine(tmp, "node-a"),
                WorkspaceArchive: "filestore",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["strict"] = untrustedProfile },
                Options: new Dictionary<string, string> { ["trust_local_exec"] = "true" });
            var trustedBindingB = trustedBindingA with { RootDir = Path.Combine(tmp, "node-b") };
            var sharedThreads = new JsonDirAgentThreadStore(Path.Combine(tmp, "threads"));
            var sharedFiles = new LocalFileStore(Path.Combine(tmp, "files"));

            await using var mgrA = AgentSandboxManager.TryCreate(trustedBindingA, tmp, sharedThreads, sharedFiles, "node-a", orgScope: "OrgAlpha")!;
            await using var mgrB = AgentSandboxManager.TryCreate(trustedBindingB, tmp, new JsonDirAgentThreadStore(Path.Combine(tmp, "threads")), new LocalFileStore(Path.Combine(tmp, "files")), "node-b", orgScope: "OrgAlpha")!;
            await using var mgrOtherOrg = AgentSandboxManager.TryCreate(trustedBindingA, tmp, new JsonDirAgentThreadStore(Path.Combine(tmp, "threads")), new LocalFileStore(Path.Combine(tmp, "files")), "node-a", orgScope: "OrgBeta")!;

            var acqA = await mgrA.AcquireAsync("Coder", "t-aba", untrustedProfile);
            var envCheck = await acqA.Sandbox.ExecAsync(new SandboxExecRequest(
                OperatingSystem.IsWindows() ? $"echo %{secretEnv}%" : $"printf '%s' \"${secretEnv}\""));
            Assert.DoesNotContain("never-leak-this-secret", envCheck.Stdout);
            Assert.DoesNotContain("explicit-in-profile", envCheck.Stdout);

            // 3. A -> B -> A stale local workspace replacement + internal symlink & Unix +x permission preservation
            await acqA.Sandbox.WriteFileTextAsync("version.txt", "from-node-a");
            await acqA.Sandbox.WriteFileTextAsync("bin/tool.sh", "#!/bin/sh\necho exec-ok\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    Path.Combine(acqA.Sandbox.Workdir, "bin/tool.sh"),
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
                File.CreateSymbolicLink(Path.Combine(acqA.Sandbox.Workdir, "version-link.txt"), "version.txt");
            }
            await acqA.Sandbox.SnapshotAsync();

            // Node B hydrates, mutates version.txt, and snapshots a newer generation
            var acqB = await mgrB.AcquireAsync("Coder", "t-aba", untrustedProfile);
            Assert.True(acqB.Hydrated);
            Assert.Equal("from-node-a", await acqB.Sandbox.ReadFileTextAsync("version.txt"));
            if (!OperatingSystem.IsWindows())
            {
                var linkInfo = new FileInfo(Path.Combine(acqB.Sandbox.Workdir, "version-link.txt"));
                Assert.Equal("version.txt", linkInfo.LinkTarget);
                var mode = File.GetUnixFileMode(Path.Combine(acqB.Sandbox.Workdir, "bin/tool.sh"));
                Assert.True((mode & UnixFileMode.UserExecute) != 0, "Executable permission bit should survive archive hydration");
            }
            await acqB.Sandbox.WriteFileTextAsync("version.txt", "from-node-b-v2");
            await acqB.Sandbox.WriteFileTextAsync("only-b.txt", "fresh-from-b");
            await acqB.Sandbox.SnapshotAsync();

            // Return to Node A (which STILL has stale local workspace from gen 1!) -> must re-hydrate gen 2!
            var acqA2 = await mgrA.AcquireAsync("Coder", "t-aba", untrustedProfile);
            Assert.True(acqA2.Hydrated);
            Assert.Equal("from-node-b-v2", await acqA2.Sandbox.ReadFileTextAsync("version.txt"));
            Assert.Equal("fresh-from-b", await acqA2.Sandbox.ReadFileTextAsync("only-b.txt"));

            // 4. Org scope isolation: OrgBeta gets a completely distinct sandbox ID and cannot read OrgAlpha's workspace
            var acqBeta = await mgrOtherOrg.AcquireAsync("Coder", "t-aba", untrustedProfile);
            Assert.NotEqual(acqA.Lease.SandboxId, acqBeta.Lease.SandboxId);
            await Assert.ThrowsAsync<SandboxException>(() => acqBeta.Sandbox.ReadFileTextAsync("version.txt"));

            // 5. Unified manager audit stream surfaces proxy egress_deny events + HTTPS Credential Gateway rejects unlisted host & bad token
            var proxyProfile = new SandboxProfileEntry(
                "gw",
                Egress: "proxy_only",
                AllowedHosts: ["api.github.com"],
                Credentials: [new SandboxCredentialRuleEntry("github", ["api.github.com"], "Authorization", "Bearer", secretEnv)]);
            var proxyBinding = new SandboxBindingEntry("local_dir", Path.Combine(tmp, "proxy-node"),
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["gw"] = proxyProfile },
                Options: new Dictionary<string, string> { ["trust_local_exec"] = "true" });
            await using var pMgr = AgentSandboxManager.TryCreate(proxyBinding, tmp, new InMemoryAgentThreadStore(), null)!;
            var pAcq = await pMgr.AcquireAsync("GwAgent", "t-gw", proxyProfile);
            var gwUrl = (await pAcq.Sandbox.ExecAsync(new SandboxExecRequest(
                OperatingSystem.IsWindows() ? "echo %AORG_CRED_GATEWAY_GITHUB%" : "printf '%s' \"$AORG_CRED_GATEWAY_GITHUB\""))).Stdout.Trim();
            var gwTok = (await pAcq.Sandbox.ExecAsync(new SandboxExecRequest(
                OperatingSystem.IsWindows() ? "echo %AORG_CRED_GATEWAY_TOKEN%" : "printf '%s' \"$AORG_CRED_GATEWAY_TOKEN\""))).Stdout.Trim();
            Assert.Contains("/_aorg_gateway/github", gwUrl);
            Assert.NotEmpty(gwTok);

            using var http = new HttpClient();
            using var badTokReq = new HttpRequestMessage(HttpMethod.Get, $"{gwUrl}/user");
            badTokReq.Headers.TryAddWithoutValidation("X-Aorg-Proxy-Token", "wrong-token");
            badTokReq.Headers.TryAddWithoutValidation("X-Aorg-Target-Host", "api.github.com");
            using var badTokResp = await http.SendAsync(badTokReq);
            Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, badTokResp.StatusCode);

            using var badHostReq = new HttpRequestMessage(HttpMethod.Get, $"{gwUrl}/steal");
            badHostReq.Headers.TryAddWithoutValidation("X-Aorg-Proxy-Token", gwTok);
            badHostReq.Headers.TryAddWithoutValidation("X-Aorg-Target-Host", "evil.example.com");
            using var badHostResp = await http.SendAsync(badHostReq);
            Assert.Equal(HttpStatusCode.Forbidden, badHostResp.StatusCode);

            using var badSchemeReq = new HttpRequestMessage(HttpMethod.Get, $"{gwUrl}/user");
            badSchemeReq.Headers.TryAddWithoutValidation("X-Aorg-Proxy-Token", gwTok);
            badSchemeReq.Headers.TryAddWithoutValidation("X-Aorg-Target-Host", "api.github.com");
            badSchemeReq.Headers.TryAddWithoutValidation("X-Aorg-Target-Scheme", "http");
            using var badSchemeResp = await http.SendAsync(badSchemeReq);
            Assert.Equal(HttpStatusCode.BadRequest, badSchemeResp.StatusCode);
            Assert.Contains(pMgr.GetAuditEvents("GwAgent", "t-gw"), e => e.Kind == "egress_deny");

            // 6. Cloud provider fail-closed egress enforcement check
            var acaBinding = new SandboxBindingEntry("aca_sandbox",
                Options: new Dictionary<string, string> { ["endpoint"] = "http://127.0.0.1:9" },
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["strict"] = untrustedProfile });
            await using var acaMgr = AgentSandboxManager.TryCreate(acaBinding, tmp, new InMemoryAgentThreadStore(), null)!;
            await Assert.ThrowsAsync<SandboxException>(() => acaMgr.AcquireAsync("CloudCoder", "t-aca", untrustedProfile));
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretEnv, null);
            ForceDeleteDir(tmp);
        }
    }

    [Fact]
    public async Task DockerSandbox_LivePostgres_LiveAzurite_E2E()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_RUN_EMULATORS") != "1" || !IsContainerEngineAvailable())
            return;

        PostgresPersistence.Register();
        AzureStoragePersistence.Register();

        const string postgresConn = "Host=127.0.0.1;Port=15432;Database=autoorg;Username=autoorg;Password=autoorg";
        const string azuriteConn =
            "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;" +
            "AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;" +
            "BlobEndpoint=http://127.0.0.1:11000/devstoreaccount1;" +
            "QueueEndpoint=http://127.0.0.1:11001/devstoreaccount1;" +
            "TableEndpoint=http://127.0.0.1:11002/devstoreaccount1;";

        var runId = Guid.NewGuid().ToString("N")[..8];
        var profile = new SandboxProfileEntry($"pgaz-{runId}", Image: "docker.io/library/python:3.12-alpine", Egress: "deny_all");
        var binding = new SandboxBindingEntry("docker", SnapshotOnIdle: false, WorkspaceArchive: "filestore",
            Profiles: new Dictionary<string, SandboxProfileEntry> { [profile.Name] = profile });

        var threadsA = new PostgresAgentThreadStore(postgresConn);
        var filesA = new AzureBlobFileStore(azuriteConn, $"sbx-e2e-{runId}");
        var threadsB = new PostgresAgentThreadStore(postgresConn);
        var filesB = new AzureBlobFileStore(azuriteConn, $"sbx-e2e-{runId}");

        await using var mgrA = AgentSandboxManager.TryCreate(binding, null, threadsA, filesA, "pg-node-1")!;
        await using var mgrB = AgentSandboxManager.TryCreate(binding, null, threadsB, filesB, "pg-node-2")!;
        var threadKey = $"live-pg-az-{runId}";

        try
        {
            var acqA = await mgrA.AcquireAsync("CloudAgent", threadKey, profile);
            await acqA.Sandbox.WriteFileTextAsync("artifact.json", "{\"owner\":\"pg-node-1\",\"ok\":true}");
            var snap = await acqA.Sandbox.SnapshotAsync();
            Assert.NotNull(snap.WorkspaceArchiveFileId);

            // Destroy container + volume on Node 1
            await acqA.Sandbox.DestroyAsync(purgeWorkspace: false);
            using (var rmVol = System.Diagnostics.Process.Start("docker", $"volume rm -f {snap.Metadata!["volume"]}"))
                rmVol?.WaitForExit(10000);

            // Node 2 reads lease from real PostgreSQL and hydrates archive from real Azurite Blob Storage!
            var acqB = await mgrB.AcquireAsync("CloudAgent", threadKey, profile);
            Assert.True(acqB.Hydrated);
            Assert.Equal(1, acqB.Lease.MigrationCount);
            Assert.Equal("{\"owner\":\"pg-node-1\",\"ok\":true}", await acqB.Sandbox.ReadFileTextAsync("artifact.json"));
        }
        finally
        {
            await mgrB.DestroyAsync("CloudAgent", threadKey, purgeWorkspace: true);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    [Fact]
    public async Task AzureAcaSandbox_ShellPool_LiveExecutionsSchema_FilesV2025_AndDefaultMntDataWorkdir()
    {
        var requests = new List<(HttpMethod Method, string PathAndQuery, string? Body, string? Auth, bool HasApiKeyHeader)>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : null;
            requests.Add((req.Method, req.RequestUri!.PathAndQuery, body, req.Headers.Authorization?.ToString(), req.Headers.Contains("x-ms-apikey")));

            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath.EndsWith("/executions", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(body!);
                var cmd = doc.RootElement.GetProperty("shellCommand").GetString()!;
                var status = cmd.Contains("fail-me", StringComparison.Ordinal) ? "2" : "0";
                var payload = JsonSerializer.Serialize(new
                {
                    identifier = "sbx-id",
                    status,
                    result = new { stdout = $"ran:{cmd}", stderr = status == "0" ? "" : "boom", executionTimeInMilliseconds = 7 }
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            }
            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                var listPayload = req.RequestUri.Query.Contains("path=sub", StringComparison.Ordinal)
                    ? """{"value":[{"name":"a.txt","type":"File","sizeInBytes":5,"lastModifiedAt":"2026-01-01T00:00:00Z"}]}"""
                    : """{"value":[{"name":"top.txt","type":"File","sizeInBytes":3,"lastModifiedAt":"2026-01-01T00:00:00Z"},{"name":"sub","type":"Directory","lastModifiedAt":"2026-01-01T00:00:00Z"}]}""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(listPayload, Encoding.UTF8, "application/json") };
            }
            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath.EndsWith("/files/top.txt/content", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("top")) };
            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath.EndsWith("/files/a.txt/content", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("hello")) };
            if (req.Method == HttpMethod.Delete && req.RequestUri.AbsolutePath.Contains("/files/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NoContent);

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var tmpSeed = Path.Combine(Path.GetTempPath(), $"aorg-aca-seed-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(tmpSeed, "seeded");
        try
        {
            var profile = new SandboxProfileEntry("aca-shell", Egress: "allow_all", PersistUserToolchains: false,
                Env: new Dictionary<string, string> { ["MY_VAR"] = "val1" },
                SeedFiles: [new SandboxSeedFileEntry(SourcePath: tmpSeed, DestinationPath: "/workspace/seed.txt", ReadOnly: false)]);
            var binding = new SandboxBindingEntry("aca_sandbox",
                Options: new Dictionary<string, string>
                {
                    ["pool_management_endpoint"] = "https://westus2.dynamicsessions.io/subscriptions/s/resourceGroups/rg/sessionPools/pool",
                    ["api_key"] = "static-override-key"
                },
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["aca-shell"] = profile });
            var ctx = new SandboxProviderContext(binding, null, new ThreadBackedSandboxLeaseStore(new InMemoryAgentThreadStore()), null, "node-1");

            await using var provider = new AzureAcaSandboxProvider(ctx, handler);
            Assert.Equal("2025-02-02-preview", provider.ApiVersion);
            Assert.False(provider.IsCodePool);
            Assert.True(provider.IsV2025OrNewerApi);

            var acq = await provider.AcquireAsync("ShellAgent", "t-1", profile);
            Assert.Equal("/mnt/data", acq.Sandbox.Workdir);

            var okRes = await acq.Sandbox.ExecAsync(new SandboxExecRequest("echo hi", WorkingDirectory: "sub"));
            Assert.Equal(0, okRes.ExitCode);
            Assert.Equal(7, okRes.DurationMs);
            Assert.Contains("cd '/mnt/data/sub' || exit $?; export MY_VAR='val1'; echo hi", okRes.Stdout);

            var failRes = await acq.Sandbox.ExecAsync(new SandboxExecRequest("fail-me"));
            Assert.Equal(2, failRes.ExitCode);
            Assert.Equal("boom", failRes.Stderr);

            await acq.Sandbox.WriteFileTextAsync("sub/a.txt", "hello");
            var subFiles = await acq.Sandbox.ListFilesAsync("sub");
            Assert.Single(subFiles);
            Assert.Equal("sub/a.txt", subFiles[0].Path);
            Assert.Equal(5, subFiles[0].SizeBytes);
            Assert.Equal("hello", await acq.Sandbox.ReadFileTextAsync("sub/a.txt"));

            // Recursive export includes both top-level and nested subdirectory files
            var archive = await acq.Sandbox.ExportWorkspaceTarGzAsync();
            Assert.NotEmpty(archive);

            Assert.True(await acq.Sandbox.DeleteFileAsync("sub/a.txt"));

            // Verify exact wire paths and api-version=2025-02-02-preview
            Assert.Contains(requests, r => r.Method == HttpMethod.Post && r.PathAndQuery.Contains("/executions?") && r.PathAndQuery.Contains("api-version=2025-02-02-preview") && r.Auth == "Bearer static-override-key" && r.HasApiKeyHeader);
            Assert.Contains(requests, r => r.Method == HttpMethod.Post && r.PathAndQuery.Contains("/files?") && r.PathAndQuery.Contains("path=sub") && r.PathAndQuery.Contains("api-version=2025-02-02-preview"));
            Assert.Contains(requests, r => r.Method == HttpMethod.Get && r.PathAndQuery.Contains("/files/a.txt/content?") && r.PathAndQuery.Contains("path=sub"));
            Assert.Contains(requests, r => r.Method == HttpMethod.Delete && r.PathAndQuery.Contains("/files/a.txt?") && r.PathAndQuery.Contains("path=sub"));

            // Recursive purge deletes both top-level files and nested subdirectory files
            requests.Clear();
            await acq.Sandbox.DestroyAsync(purgeWorkspace: true);
            Assert.Contains(requests, r => r.Method == HttpMethod.Delete && r.PathAndQuery.Contains("/files/top.txt?"));
            Assert.Contains(requests, r => r.Method == HttpMethod.Delete && r.PathAndQuery.Contains("/files/a.txt?") && r.PathAndQuery.Contains("path=sub"));
        }
        finally
        {
            if (File.Exists(tmpSeed)) File.Delete(tmpSeed);
        }
    }

    [Fact]
    public async Task AzureAcaSandbox_PythonPool_CodeExecuteSchema_AndFilesV2024()
    {
        var paths = new List<(HttpMethod Method, string PathAndQuery)>();
        string? capturedCodeBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            paths.Add((req.Method, req.RequestUri!.PathAndQuery));
            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath.EndsWith("/code/execute", StringComparison.Ordinal))
            {
                capturedCodeBody = await req.Content!.ReadAsStringAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"properties":{"status":"Succeeded","stdout":"42","stderr":"","executionTimeInMilliseconds":12}}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath.EndsWith("/files/upload", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"value":[{"properties":{"filename":"hello.txt","size":5}}]}""", Encoding.UTF8, "application/json") };
            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath.EndsWith("/files/content/hello.txt", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("world")) };
            if (req.Method == HttpMethod.Delete && req.RequestUri.AbsolutePath.EndsWith("/files/hello.txt", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var profile = new SandboxProfileEntry("aca-py", Egress: "allow_all", PersistUserToolchains: false,
            Env: new Dictionary<string, string> { ["PY_MODE"] = "test" });
        var binding = new SandboxBindingEntry("aca_sandbox",
            Options: new Dictionary<string, string>
            {
                ["pool_management_endpoint"] = "https://westus2.dynamicsessions.io/subscriptions/s/resourceGroups/rg/sessionPools/pypool",
                ["pool_type"] = "python",
                ["api_key"] = "py-test-key"
            },
            Profiles: new Dictionary<string, SandboxProfileEntry> { ["aca-py"] = profile });
        var ctx = new SandboxProviderContext(binding, null, new ThreadBackedSandboxLeaseStore(new InMemoryAgentThreadStore()), null, "node-1");

        await using var provider = new AzureAcaSandboxProvider(ctx, handler);
        Assert.Equal("2024-02-02-preview", provider.ApiVersion);
        Assert.True(provider.IsCodePool);
        Assert.False(provider.IsV2025OrNewerApi);

        var acq = await provider.AcquireAsync("PyAgent", "t-py", profile);
        var res = await acq.Sandbox.ExecAsync(new SandboxExecRequest("print(42)"));
        Assert.Equal(0, res.ExitCode);
        Assert.Equal("42", res.Stdout);
        Assert.Equal(12, res.DurationMs);
        Assert.NotNull(capturedCodeBody);
        Assert.Contains("PY_MODE", capturedCodeBody);

        await acq.Sandbox.WriteFileTextAsync("hello.txt", "world");
        var files = await acq.Sandbox.ListFilesAsync(".");
        Assert.Single(files);
        Assert.Equal("hello.txt", files[0].Path);
        Assert.Equal("world", await acq.Sandbox.ReadFileTextAsync("hello.txt"));
        Assert.True(await acq.Sandbox.DeleteFileAsync("hello.txt"));

        Assert.Contains(paths, p => p.Method == HttpMethod.Post && p.PathAndQuery.Contains("/code/execute?") && p.PathAndQuery.Contains("api-version=2024-02-02-preview"));
        Assert.Contains(paths, p => p.Method == HttpMethod.Post && p.PathAndQuery.Contains("/files/upload?") && p.PathAndQuery.Contains("api-version=2024-02-02-preview"));
        Assert.Contains(paths, p => p.Method == HttpMethod.Get && p.PathAndQuery.Contains("/files/content/hello.txt?"));
    }

    [Fact]
    public async Task LocalDir_EditPreservesBytes_ReaperSkipsActiveTurn_AndMissingSeedFails()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-sbx-shared-{Guid.NewGuid():N}");
        try
        {
            var profile = new SandboxProfileEntry("dev", Egress: "allow_all");
            var missingSeed = profile with
            {
                SeedFiles =
                [
                    new SandboxSeedFileEntry(SourcePath: Path.Combine(tmp, "first.md"), DestinationPath: "/workspace/first.md", ReadOnly: true),
                    new SandboxSeedFileEntry(SourcePath: Path.Combine(tmp, "late.md"), DestinationPath: "/workspace/late.md")
                ]
            };
            Directory.CreateDirectory(tmp);
            await File.WriteAllTextAsync(Path.Combine(tmp, "first.md"), "first");
            var files = new InMemoryFileStore();
            var binding = new SandboxBindingEntry("local_dir", tmp, IdleTtlMinutes: 1.0,
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["dev"] = profile });
            await using var mgr = AgentSandboxManager.TryCreate(binding, tmp, new InMemoryAgentThreadStore(), files)!;

            var ex = await Assert.ThrowsAsync<SandboxException>(() => mgr.AcquireAsync("Coder", "t-missing-seed", missingSeed));
            Assert.Equal(SandboxErrorCode.NotFound, ex.Code);
            await File.WriteAllTextAsync(Path.Combine(tmp, "late.md"), "late");
            var retried = await mgr.AcquireAsync("Coder", "t-missing-seed", missingSeed);
            Assert.Equal("first", await retried.Sandbox.ReadFileTextAsync("first.md"));
            Assert.Equal("late", await retried.Sandbox.ReadFileTextAsync("late.md"));
            // Another replica purged this lease, so the reaper has to drop the handle that still holds tokens.
            await mgr.LeaseStore.DeleteAsync("Coder", "t-missing-seed");
            Assert.Equal(1, await mgr.ReapIdleAsync());
            Assert.False(mgr.Provider.RevokeActiveIdentity("Coder", "t-missing-seed"));

            var acq = await mgr.AcquireAsync("Coder", "t-1", profile);
            byte[] original = [0xEF, 0xBB, 0xBF, .. "one\r\ntwo\r\n"u8, 0xFF, 0xFE];
            await acq.Sandbox.WriteFileBytesAsync("mixed.bin", original);
            Assert.True(await acq.Sandbox.EditFileAsync("mixed.bin", "two", "three"));
            Assert.Equal([0xEF, 0xBB, 0xBF, .. "one\r\nthree\r\n"u8, 0xFF, 0xFE], await acq.Sandbox.ReadFileBytesAsync("mixed.bin"));

            var idle = (await mgr.LeaseStore.LoadAsync("Coder", "t-1"))! with { LastActiveUtc = DateTimeOffset.UtcNow.AddMinutes(-10) };
            await mgr.LeaseStore.SaveAsync(idle);
            mgr.BeginTurn("Coder", "t-1");
            Assert.Equal(0, await mgr.ReapIdleAsync());
            await mgr.EndTurnAsync("Coder", "t-1");
            await mgr.LeaseStore.SaveAsync(idle);
            Assert.Equal(1, await mgr.ReapIdleAsync());

            // workspace_archive defaults to none, so a snapshot without a live handle must not upload the workspace.
            Assert.Null((await mgr.Provider.SnapshotAsync("Coder", "t-1"))!.WorkspaceArchiveFileId);
            Assert.Single(mgr.Provider.GetAuditEvents(limit: 0));
        }
        finally
        {
            if (Directory.Exists(tmp)) ForceDeleteDir(tmp);
        }
    }

    [Fact]
    public async Task AzureAcaSandbox_ReadOnlyPathsSurviveReacquire_InvalidMetadataFailsClosed_AndFailedDeleteThrows()
    {
        var handler = new StubHttpMessageHandler((req, _) => Task.FromResult(new HttpResponseMessage(
            req.Method == HttpMethod.Delete ? HttpStatusCode.InternalServerError : HttpStatusCode.OK)
        {
            Content = new StringContent(
                req.RequestUri!.AbsolutePath.EndsWith("/executions", StringComparison.Ordinal)
                    ? """{"status":"0","result":{"stdout":"","stderr":""}}"""
                    : """{"value":[]}""",
                Encoding.UTF8, "application/json")
        }));
        var seed = Path.Combine(Path.GetTempPath(), $"aorg-aca-ro-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(seed, "seeded");
        try
        {
            var profile = new SandboxProfileEntry("aca", Egress: "allow_all",
                SeedFiles: [new SandboxSeedFileEntry(SourcePath: seed, DestinationPath: "/workspace/rules.txt", ReadOnly: true)]);
            var binding = new SandboxBindingEntry("aca_sandbox",
                Options: new Dictionary<string, string> { ["pool_management_endpoint"] = "https://pool.example", ["api_key"] = "k" },
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["aca"] = profile });
            var leases = new ThreadBackedSandboxLeaseStore(new InMemoryAgentThreadStore());

            // Each acquire comes from a new replica, so only the lease can carry the read-only paths.
            for (int replica = 0; replica < 3; replica++)
            {
                await using var provider = new AzureAcaSandboxProvider(new SandboxProviderContext(binding, null, leases, null, $"n{replica}"), handler);
                var acq = await provider.AcquireAsync("Coder", "t-1", profile);
                var denied = await Assert.ThrowsAsync<SandboxException>(() => acq.Sandbox.WriteFileTextAsync("rules.txt", "tampered"));
                Assert.Equal(SandboxErrorCode.ReadOnlyViolation, denied.Code);
                Assert.Contains("rules.txt", acq.Lease.Metadata!["readonlyPaths"]);

                await acq.Sandbox.WriteFileTextAsync("notes.txt", "ok");
                await Assert.ThrowsAsync<SandboxException>(() => acq.Sandbox.DeleteFileAsync("notes.txt"));
            }

            var lease = (await leases.LoadAsync("Coder", "t-1"))!;
            await leases.SaveAsync(lease with { Metadata = new Dictionary<string, string>(lease.Metadata!) { ["readonlyPaths"] = "{oops" } });
            await using var last = new AzureAcaSandboxProvider(new SandboxProviderContext(binding, null, leases, null, "n9"), handler);
            var invalid = await Assert.ThrowsAsync<SandboxException>(() => last.AcquireAsync("Coder", "t-1", profile));
            Assert.Contains("readonlyPaths", invalid.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(seed);
        }
    }
    [Fact]
    public async Task AzureAcaSandbox_EntraAuth_TokenCaching_RefreshOn401_AndIdentityEndpoint()
    {
        // 1. Custom token acquirer: caches token across calls, omits x-ms-apikey, refreshes once on 401
        int acquirerCalls = 0;
        string? capturedScope = null;
        string? capturedClientId = null;
        int execCalls = 0;
        var authHeadersSeen = new List<(string? Auth, bool HasApiKey)>();

        var handler1 = new StubHttpMessageHandler((req, _) =>
        {
            execCalls++;
            authHeadersSeen.Add((req.Headers.Authorization?.ToString(), req.Headers.Contains("x-ms-apikey")));
            if (execCalls == 2)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"identifier":"s","status":"0","result":{"stdout":"ok","stderr":"","executionTimeInMilliseconds":3}}""", Encoding.UTF8, "application/json")
            });
        });

        var profile = new SandboxProfileEntry("aca-mi", Egress: "allow_all", PersistUserToolchains: false);
        var binding1 = new SandboxBindingEntry("aca_sandbox",
            Options: new Dictionary<string, string>
            {
                ["pool_management_endpoint"] = "https://westus2.dynamicsessions.io/subscriptions/s/resourceGroups/rg/sessionPools/pool",
                ["managed_identity_client_id"] = "mi-client-123"
            },
            Profiles: new Dictionary<string, SandboxProfileEntry> { ["aca-mi"] = profile });
        var ctx1 = new SandboxProviderContext(binding1, null, new ThreadBackedSandboxLeaseStore(new InMemoryAgentThreadStore()), null, "node-1");

        await using (var provider1 = new AzureAcaSandboxProvider(
            ctx1,
            handler1,
            tokenAcquirer: (scope, clientId, _) =>
            {
                acquirerCalls++;
                capturedScope = scope;
                capturedClientId = clientId;
                return Task.FromResult(($"entra-tok-{acquirerCalls}", DateTimeOffset.UtcNow.AddHours(1)));
            }))
        {
            var acq = await provider1.AcquireAsync("EntraAgent", "t-e1", profile);
            var r1 = await acq.Sandbox.ExecAsync(new SandboxExecRequest("echo 1"));
            Assert.Equal("ok", r1.Stdout);
            Assert.Equal(1, acquirerCalls);
            Assert.Equal("https://dynamicsessions.io/.default", capturedScope);
            Assert.Equal("mi-client-123", capturedClientId);

            // Second exec hits 401 -> refreshes token -> retries with entra-tok-2 and succeeds
            var r2 = await acq.Sandbox.ExecAsync(new SandboxExecRequest("echo 2"));
            Assert.Equal("ok", r2.Stdout);
            Assert.Equal(2, acquirerCalls);
            Assert.Equal("Bearer entra-tok-1", authHeadersSeen[0].Auth);
            Assert.Equal("Bearer entra-tok-1", authHeadersSeen[1].Auth);
            Assert.Equal("Bearer entra-tok-2", authHeadersSeen[2].Auth);
            Assert.All(authHeadersSeen, h => Assert.False(h.HasApiKey));
        }

        // 2. Built-in ACA IDENTITY_ENDPOINT + IDENTITY_HEADER acquisition
        string? msiUrlSeen = null;
        string? msiHeaderSeen = null;
        string? poolAuthSeen = null;
        var handler2 = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri.StartsWith("http://127.0.0.1:42356/msi/token", StringComparison.Ordinal))
            {
                msiUrlSeen = req.RequestUri.AbsoluteUri;
                msiHeaderSeen = req.Headers.TryGetValues("X-IDENTITY-HEADER", out var vals) ? vals.FirstOrDefault() : null;
                var exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"access_token":"msi-live-token","expires_on":"{{exp}}"}""", Encoding.UTF8, "application/json")
                });
            }
            poolAuthSeen = req.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"identifier":"s","status":"0","result":{"stdout":"msi-ok","stderr":"","executionTimeInMilliseconds":2}}""", Encoding.UTF8, "application/json")
            });
        });

        var fakeEnv = new Dictionary<string, string?>
        {
            ["IDENTITY_ENDPOINT"] = "http://127.0.0.1:42356/msi/token",
            ["IDENTITY_HEADER"] = "secret-msi-header"
        };
        var ctx2 = new SandboxProviderContext(binding1, null, new ThreadBackedSandboxLeaseStore(new InMemoryAgentThreadStore()), null, "node-1");
        await using (var provider2 = new AzureAcaSandboxProvider(ctx2, handler2, tokenAcquirer: null, getEnv: k => fakeEnv.GetValueOrDefault(k), useDefaultTokenAcquirer: false))
        {
            var acq = await provider2.AcquireAsync("MsiAgent", "t-msi", profile);
            var res = await acq.Sandbox.ExecAsync(new SandboxExecRequest("echo msi"));
            Assert.Equal("msi-ok", res.Stdout);
            Assert.NotNull(msiUrlSeen);
            Assert.Contains("resource=https%3A%2F%2Fdynamicsessions.io", msiUrlSeen);
            Assert.Contains("client_id=mi-client-123", msiUrlSeen);
            Assert.Equal("secret-msi-header", msiHeaderSeen);
            Assert.Equal("Bearer msi-live-token", poolAuthSeen);
        }
    }

    [Fact]
    public async Task EgressProxy_StatelessSignedLease_ValidatesAcrossReplicas_RejectsTamperedAndExpired()
    {
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        int upPort = ((IPEndPoint)upstream.LocalEndpoint).Port;
        string? receivedAuth = null;
        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var c = await upstream.AcceptTcpClientAsync(cts.Token);
                    await using var s = c.GetStream();
                    var buf = new byte[4096];
                    int n = await s.ReadAsync(buf, cts.Token);
                    var head = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
                    foreach (var l in head.Split("\r\n"))
                        if (l.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                            receivedAuth = l["Authorization:".Length..].Trim();
                    var body = Encoding.UTF8.GetBytes("{\"replica\":\"ok\"}");
                    await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), cts.Token);
                    await s.WriteAsync(body, cts.Token);
                }
                catch { break; }
            }
        });

        const string secretEnv = "AORG_TEST_STATELESS_PROXY_SECRET";
        const string secretVal = "ghp_cross_replica_secret_987654321";
        const string clusterSecret = "shared-cluster-hmac-secret-for-test";
        Environment.SetEnvironmentVariable(secretEnv, secretVal);
        try
        {
            var profile = new SandboxProfileEntry(
                Name: "k8s-proxy",
                Egress: "proxy_only",
                AllowedHosts: [$"127.0.0.1:{upPort}"],
                Credentials: [new SandboxCredentialRuleEntry("github", [$"127.0.0.1:{upPort}"], "Authorization", "Bearer", secretEnv)]);

            await using var proxyA = new SandboxEgressProxy(IPAddress.Loopback, 0, signingSecret: clusterSecret);
            await using var proxyB = new SandboxEgressProxy(IPAddress.Loopback, 0, signingSecret: clusterSecret);
            await using var proxyOtherKey = new SandboxEgressProxy(IPAddress.Loopback, 0, signingSecret: "different-cluster-secret");

            Assert.True(proxyA.UsesSignedTokens);
            var token = proxyA.RegisterLease("Coder", "thread-42", profile);
            Assert.StartsWith(SandboxEgressProxy.SignedTokenPrefix, token);
            // Token payload must never contain the secret value
            Assert.DoesNotContain(secretVal, token, StringComparison.Ordinal);

            HttpClient MakeProxyClient(int port, string tok)
            {
                var wp = new WebProxy($"http://127.0.0.1:{port}") { Credentials = new NetworkCredential("aorg", tok) };
                return new HttpClient(new SocketsHttpHandler { Proxy = wp, UseProxy = true, PreAuthenticate = true });
            }

            // Replica B (never called RegisterLease) accepts Replica A's signed token, enforces allowlist, and injects credential
            using var clientB = MakeProxyClient(proxyB.Port, token);
            using var okResp = await clientB.GetAsync($"http://127.0.0.1:{upPort}/repos");
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            Assert.Equal($"Bearer {secretVal}", receivedAuth);

            using var denyResp = await clientB.GetAsync("http://evil.invalid:80/exfil");
            Assert.Equal(HttpStatusCode.Forbidden, denyResp.StatusCode);

            // Credential gateway route also works on Replica B with X-Aorg-Proxy-Token
            receivedAuth = null;
            using var gwHttp = new HttpClient();
            using var gwReq = new HttpRequestMessage(HttpMethod.Get, $"{proxyB.BuildGatewayUrl("github", "127.0.0.1")}/orgs");
            gwReq.Headers.TryAddWithoutValidation("X-Aorg-Proxy-Token", token);
            gwReq.Headers.TryAddWithoutValidation("X-Aorg-Target-Scheme", "http");
            using var gwResp = await gwHttp.SendAsync(gwReq);
            Assert.Equal(HttpStatusCode.OK, gwResp.StatusCode);
            Assert.Equal($"Bearer {secretVal}", receivedAuth);

            // Tampered signature is rejected with 407
            var tamperedSig = token[..^1] + (token[^1] == 'A' ? 'B' : 'A');
            using var clientTampered = MakeProxyClient(proxyB.Port, tamperedSig);
            using var tamperedResp = await clientTampered.GetAsync($"http://127.0.0.1:{upPort}/repos");
            Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, tamperedResp.StatusCode);

            // Revoking a signed token on its issuer also rejects padded/non-canonical variants (t + "=")
            Assert.True(proxyA.RevokeLease(token));
            using var clientPadded = MakeProxyClient(proxyA.Port, token + "=");
            using var paddedResp = await clientPadded.GetAsync($"http://127.0.0.1:{upPort}/repos");
            Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, paddedResp.StatusCode);

            // Different signing secret is rejected with 407
            using var clientOther = MakeProxyClient(proxyOtherKey.Port, token);
            using var otherResp = await clientOther.GetAsync($"http://127.0.0.1:{upPort}/repos");
            Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, otherResp.StatusCode);

            // Expired signed token is rejected with 407 on BOTH Replica B and the issuing replica
            await using var proxyShortLived = new SandboxEgressProxy(
                IPAddress.Loopback,
                0,
                signingSecret: clusterSecret,
                leaseTtl: TimeSpan.FromSeconds(1));
            var shortToken = proxyShortLived.RegisterLease("Coder", "thread-exp", profile);
            await Task.Delay(1500);
            using var clientExpiredB = MakeProxyClient(proxyB.Port, shortToken);
            using var expiredRespB = await clientExpiredB.GetAsync($"http://127.0.0.1:{upPort}/repos");
            Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, expiredRespB.StatusCode);
            using var clientExpiredIssuer = MakeProxyClient(proxyShortLived.Port, shortToken);
            using var expiredRespIssuer = await clientExpiredIssuer.GetAsync($"http://127.0.0.1:{upPort}/repos");
            Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, expiredRespIssuer.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretEnv, null);
            cts.Cancel();
            upstream.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task AgentSandboxManager_EagerlyStartsEgressProxy_WhenProxyPortConfigured()
    {
        int freePort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            freePort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-eager-proxy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var binding = new SandboxBindingEntry(
                Backend: "local_dir",
                RootDir: tmp,
                Options: new Dictionary<string, string>
                {
                    ["proxy_port"] = freePort.ToString(),
                    ["proxy_signing_secret"] = "eager-cluster-secret"
                });

            await using var mgr = AgentSandboxManager.TryCreate(binding, tmp, new InMemoryAgentThreadStore(), null)!;
            Assert.NotNull(mgr.EgressProxy);
            Assert.Equal(freePort, mgr.EgressProxy!.Port);
            Assert.True(mgr.EgressProxy.UsesSignedTokens);

            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, freePort);
            Assert.True(tcp.Connected);

            // Simulates ControlPlaneHostBuilder remount: replacement manager constructs while prior manager holds proxy_port,
            // then binds eagerly once prior manager is disposed.
            await using var replacement = AgentSandboxManager.TryCreate(binding, tmp, new InMemoryAgentThreadStore(), null)!;
            Assert.Null(replacement.EgressProxy);
            await mgr.DisposeAsync();
            replacement.EnsureEgressProxyStarted();
            Assert.NotNull(replacement.EgressProxy);
            Assert.Equal(freePort, replacement.EgressProxy!.Port);

            // Without proxy_port / proxy_host, proxy stays lazy (null) until needed
            var lazyBinding = new SandboxBindingEntry(Backend: "local_dir", RootDir: tmp);
            await using var lazyMgr = AgentSandboxManager.TryCreate(lazyBinding, tmp, new InMemoryAgentThreadStore(), null)!;
            Assert.Null(lazyMgr.EgressProxy);
        }
        finally
        {
            ForceDeleteDir(tmp);
        }
    }

    [Fact]
    public async Task SandboxExec_ScrubsConfiguredCredentialSecrets_FromStdoutAndStderr()
    {
        const string secretEnv = "AORG_TEST_SCRUB_BEARER_SECRET";
        const string bearerSecret = "ghp_echoed_bearer_secret_424242";
        const string basicSecret = "pat_echoed_basic_secret_999999";
        var basicB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"x-access-token:{basicSecret}"));
        Environment.SetEnvironmentVariable(secretEnv, bearerSecret);

        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-scrub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var profile = new SandboxProfileEntry(
                Name: "scrub-test",
                Egress: "allow_all",
                Credentials:
                [
                    new SandboxCredentialRuleEntry("api", ["api.example.com"], "Authorization", "Bearer", secretEnv),
                    new SandboxCredentialRuleEntry("git", ["github.com"], "Authorization", "Basic:x-access-token", SecretValue: basicSecret)
                ]);

            var raw = new SandboxExecResult(
                0,
                $"Authorization: Bearer {bearerSecret} ok",
                $"err basic={basicB64} raw={basicSecret}",
                5);
            var scrubbed = SandboxSecretScrubber.ScrubExecResult(raw, profile);
            Assert.DoesNotContain(bearerSecret, scrubbed.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(basicSecret, scrubbed.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(basicB64, scrubbed.Stderr, StringComparison.Ordinal);
            Assert.Contains(SandboxSecretScrubber.RedactedPlaceholder, scrubbed.Stdout);
            Assert.Contains(SandboxSecretScrubber.RedactedPlaceholder, scrubbed.Stderr);
            Assert.Contains("ok", scrubbed.Stdout);

            var binding = new SandboxBindingEntry(
                Backend: "local_dir",
                RootDir: tmp,
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["scrub-test"] = profile },
                Options: new Dictionary<string, string> { ["trust_local_exec"] = "true" });
            await using var mgr = AgentSandboxManager.TryCreate(binding, tmp, new InMemoryAgentThreadStore(), null)!;
            var acq = await mgr.AcquireAsync("ScrubAgent", "t-scrub", profile);
            var cmd = OperatingSystem.IsWindows()
                ? $"echo stdout:{bearerSecret} & echo stderr:{basicB64} 1>&2"
                : $"printf 'stdout:%s\\n' '{bearerSecret}'; printf 'stderr:%s\\n' '{basicB64}' >&2";
            var execRes = await acq.Sandbox.ExecAsync(new SandboxExecRequest(cmd));
            Assert.DoesNotContain(bearerSecret, execRes.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(basicB64, execRes.Stderr, StringComparison.Ordinal);
            Assert.Contains(SandboxSecretScrubber.RedactedPlaceholder, execRes.Stdout);
            Assert.Contains(SandboxSecretScrubber.RedactedPlaceholder, execRes.Stderr);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretEnv, null);
            ForceDeleteDir(tmp);
        }
    }

    [Fact]
    public void SandboxedToolBindings_Validation_EnforcesScopesWorkspacesAndActorCompatibility()
    {
        var spec = AorgParser.Parse("""
            org SandboxToolOrg version "0.1.0"
              msg WorkReq(issue_id: Id, note: Str)
              msg WorkDone(issue_id: Id, result: Str)

              readonly tool SharedMcp {
                read_note() -> Str
              }
              readonly tool CallerOnlyMcp {
                inspect() -> Str
              }

              actor GateActor[issue_id: Id] {
                state { done: Bool = false }
                on r: WorkReq from External {
                  let x = call SharedMcp.read_note()
                  done = true
                  emit WorkDone(issue_id, x) -> External
                }
              }

              agent ThreadedCoder[issue_id] {
                model "fast" turns 4
                tools SharedMcp, CallerOnlyMcp
                receives WorkReq
                emits WorkDone -> External
                "Test"
              }

              agent StatelessCoder {
                model "fast" turns 4
                tools SharedMcp
                receives WorkReq
                emits WorkDone -> External
                "Test"
              }
            """);

        // 1. Valid: shared workspace across actor + threaded agent + inherited profile + caller-only agent tool
        var valid = OrgBindingsLoader.Parse("""
            [sandboxes]
            backend = "local_dir"
            trust_local_exec = true

            [sandboxes.profiles.dev]
            egress = "allow_all"

            [agents.ThreadedCoder]
            sandbox_profile = "dev"
            sandbox_workspace = "repo"

            [tools.SharedMcp]
            backend = "mcp"
            transport = "stdio"
            command = "python3"
            args = ["server.py"]
            sandbox_workspace = "repo"
            sandbox_scope = "entity"

            [tools.CallerOnlyMcp]
            backend = "mcp"
            transport = "stdio"
            command = "python3"
            args = ["helper.py"]
            sandbox_scope = "caller"
            """);
        OrgBindingsLoader.ValidateAgainstSpec(valid, spec);
        Assert.Equal("dev", OrgBindingsLoader.ResolveEffectiveToolSandboxProfileName(valid.ToolBindings["SharedMcp"], valid.AgentSandboxBindings));
        // Omitting sandbox_scope when sandbox_workspace is set defaults to "entity" so actor and agent thread keys align
        var defaultWsScope = new ToolBindingEntry(Backend: "mcp", Transport: "stdio", Command: "python3", SandboxWorkspace: "repo");
        Assert.Equal("entity", defaultWsScope.EffectiveSandboxScope);

        // 2. Reject sandbox_scope="caller" when an actor calls the tool
        var callerUsedByActor = OrgBindingsLoader.Parse("""
            [sandboxes]
            backend = "local_dir"

            [sandboxes.profiles.dev]
            egress = "allow_all"

            [agents.ThreadedCoder]
            sandbox_profile = "dev"

            [agents.StatelessCoder]
            sandbox_profile = "dev"

            [tools.SharedMcp]
            backend = "mcp"
            transport = "stdio"
            command = "python3"
            sandbox_scope = "caller"
            """);
        var exActorCaller = Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.ValidateAgainstSpec(callerUsedByActor, spec));
        Assert.Contains("GateActor", exActorCaller.Message);

        // 3. Reject targeting a stateless agent without explicit sandbox_workspace when an actor calls the tool
        var statelessTarget = OrgBindingsLoader.Parse("""
            [sandboxes]
            backend = "local_dir"

            [sandboxes.profiles.dev]
            egress = "allow_all"

            [agents.StatelessCoder]
            sandbox_profile = "dev"

            [tools.SharedMcp]
            backend = "mcp"
            transport = "stdio"
            command = "python3"
            sandbox_workspace = "StatelessCoder"
            sandbox_scope = "entity"
            """);
        var exStateless = Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.ValidateAgainstSpec(statelessTarget, spec));
        Assert.Contains("StatelessCoder", exStateless.Message);

        // 4. Reject conflicting sandbox_profile on the same sandbox_workspace
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("""
            [sandboxes]
            backend = "local_dir"

            [sandboxes.profiles.p1]
            egress = "allow_all"

            [sandboxes.profiles.p2]
            egress = "allow_all"

            [agents.ThreadedCoder]
            sandbox_profile = "p1"
            sandbox_workspace = "repo"

            [tools.SharedMcp]
            backend = "mcp"
            transport = "stdio"
            command = "python3"
            sandbox_profile = "p2"
            sandbox_workspace = "repo"
            """));

        // 5. Reject sandbox options on HTTP MCP transport
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("""
            [sandboxes]
            backend = "local_dir"

            [sandboxes.profiles.dev]
            egress = "allow_all"

            [tools.SharedMcp]
            backend = "mcp"
            transport = "http"
            url = "http://127.0.0.1:9000/mcp"
            sandbox_profile = "dev"
            """));
    }

    [Fact]
    public async Task SandboxedMcpAndCliTools_RunInsideSandbox_ForActorsAndSharedAgentWorkspaces()
    {
        var pythonExe = OperatingSystem.IsWindows() ? "python" : "python3";
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-sbx-mcp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        const string secretEnv = "AORG_TEST_MCP_SBX_SECRET";
        const string secretVal = "sk-never-leak-into-sandboxed-mcp-987654";
        Environment.SetEnvironmentVariable(secretEnv, secretVal);

        try
        {
            var mcpScript = Path.Combine(tmp, "ws_mcp.py");
            await File.WriteAllTextAsync(mcpScript, """
                import json, os, sys
                for line in sys.stdin:
                    s = line.strip()
                    if not s: continue
                    req = json.loads(s)
                    rid = req.get("id")
                    if rid is None: continue
                    m = req.get("method")
                    if m == "initialize":
                        resp = {"jsonrpc": "2.0", "id": rid, "result": {"protocolVersion": "2024-11-05", "capabilities": {}, "serverInfo": {"name": "ws-mcp", "version": "1.0"}}}
                    elif m == "tools/call":
                        name = (req.get("params") or {}).get("name")
                        args = (req.get("params") or {}).get("arguments") or {}
                        if name == "read_ws":
                            p = os.path.join(os.getcwd(), args["path"])
                            with open(p, "r", encoding="utf-8") as f:
                                text = f.read()
                            leaked = os.environ.get("AORG_TEST_MCP_SBX_SECRET", "")
                            resp = {"jsonrpc": "2.0", "id": rid, "result": {"content": [{"type": "text", "text": f"{text}|cwd={os.getcwd()}|secret={leaked}"}]}}
                        elif name == "write_ws":
                            p = os.path.join(os.getcwd(), args["path"])
                            with open(p, "w", encoding="utf-8") as f:
                                f.write(args["content"])
                            resp = {"jsonrpc": "2.0", "id": rid, "result": {"content": [{"type": "text", "text": "written"}]}}
                        else:
                            resp = {"jsonrpc": "2.0", "id": rid, "error": {"code": -32601, "message": name}}
                    else:
                        resp = {"jsonrpc": "2.0", "id": rid, "result": {}}
                    sys.stdout.write(json.dumps(resp) + "\n")
                    sys.stdout.flush()
                """);

            const string orgSrc = """
                org ActorSandboxMcp version "0.1.0"
                  msg CheckIssue(issue_id: Id, path: Str)
                  msg Checked(issue_id: Id, content: Str, cli_out: Str)

                  readonly tool RepoMcp {
                    read_ws(path: Str) -> Str
                  }
                  readonly tool RepoCli {
                    cat_file(path: Str) -> Str
                  }

                  actor VerifierActor[issue_id: Id] {
                    state { count: Int = 0 }
                    on req: CheckIssue from External {
                      let mcp_res = call RepoMcp.read_ws(req.path)
                      let cli_res = call RepoCli.cat_file(req.path)
                      count = count + 1
                      emit Checked(issue_id, mcp_res, cli_res) -> External
                    }
                  }
                """;
            var spec = AorgParser.Parse(orgSrc);
            var bundle = OrgBundle.Build(spec, orgSrc, new ProofAttestation("dev_bfs", true, 1, 0, [], "test"));
            var bindingsToml = $$"""
                [sandboxes]
                backend = "local_dir"
                root_dir = "{{tmp.Replace("\\", "/")}}/sbx"
                trust_local_exec = true

                [sandboxes.profiles.dev]
                egress = "allow_all"

                [[sandboxes.profiles.dev.credentials]]
                name = "api"
                hosts = ["api.example.com"]
                secret_env = "{{secretEnv}}"

                [tools.RepoMcp]
                backend = "mcp"
                transport = "stdio"
                command = "{{pythonExe}}"
                args = ["{{mcpScript.Replace("\\", "/")}}"]
                sandbox_profile = "dev"
                sandbox_workspace = "repo"
                sandbox_scope = "entity"

                [tools.RepoCli]
                backend = "cli"
                command = "{{pythonExe}}"
                subcommand.cat_file = '-c "import sys; print(open(sys.argv[1]).read())" {path}'
                sandbox_profile = "dev"
                sandbox_workspace = "repo"
                sandbox_scope = "entity"
                """;

            var parsed = OrgBindingsLoader.Parse(bindingsToml);
            var config = OrgRuntimeConfig.FromParsed(parsed, spec, tmp);
            var tools = DeclarativeToolFactory.CreateFromBindings(config).ToList();

            await using var engine = new OrgFabricEngine(
                bundle,
                ProofPolicy.DevBfs,
                config,
                tools,
                new AutoRespondRoleTaskHandler(spec));

            // Simulate an agent (or prior step) writing a file into the shared workspace ("repo", "ISS-42")
            var profile = config.SandboxBinding!.ProfileMap["dev"];
            var agentAcq = await engine.Sandboxes!.AcquireAsync("repo", "ISS-42", profile);
            await agentAcq.Sandbox.WriteFileTextAsync("patch.txt", "verified-from-shared-workspace");

            // Keyed actor executes with a DIFFERENT CorrelationId ("req-uuid-999"), yet sandbox_scope="entity"
            // resolves to ("repo", "ISS-42") via CallerKey!
            await engine.SubmitExternalAsync("req-uuid-999", "External", "VerifierActor", "CheckIssue",
                new Dictionary<string, object?> { ["issue_id"] = "ISS-42", ["path"] = "patch.txt" });

            var outs = engine.GetExternalOutputs("req-uuid-999");
            Assert.Single(outs);
            var mcpOut = outs[0].Payload["content"]?.ToString() ?? "";
            var cliOut = outs[0].Payload["cli_out"]?.ToString() ?? "";
            Assert.StartsWith("verified-from-shared-workspace|cwd=", mcpOut, StringComparison.Ordinal);
            Assert.Contains(Path.GetFullPath(agentAcq.Sandbox.Workdir), mcpOut, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("|secret=", mcpOut, StringComparison.Ordinal);
            Assert.DoesNotContain(secretVal, mcpOut, StringComparison.Ordinal);
            Assert.Equal("verified-from-shared-workspace", cliOut);

            // Verify sandbox_scope="caller" uses SandboxToolExecutionContext and fails closed without one
            var callerBinding = new ToolBindingEntry(
                Backend: "mcp",
                Transport: "stdio",
                Command: pythonExe,
                Args: [mcpScript],
                SandboxScope: "caller");
            using var callerAdapter = new McpToolAdapter("CallerMcp", callerBinding, tmp, engine.Sandboxes, config);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                callerAdapter.InvokeAsync("read_ws", new OrgCallContext("c1", "GateActor"), new Dictionary<string, object?> { ["path"] = "patch.txt" }));

            using (SandboxToolExecutionContext.Push(new ActiveCallerSandbox(agentAcq.Sandbox, "repo", "ISS-42", profile)))
            {
                var callerRes = (await callerAdapter.InvokeAsync(
                    "read_ws",
                    new OrgCallContext("c1", "ThreadedCoder", CallerKey: "ISS-42"),
                    new Dictionary<string, object?> { ["path"] = "patch.txt" }))?.ToString() ?? "";
                Assert.StartsWith("verified-from-shared-workspace|cwd=", callerRes, StringComparison.Ordinal);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretEnv, null);
            ForceDeleteDir(tmp);
        }
    }

    [Fact]
    public async Task SandboxedMcpTool_FailsClosed_OnNonStreamingSandboxBackend()
    {
        var nonInteractive = new FakeNonInteractiveSandbox();
        var binding = new ToolBindingEntry(
            Backend: "mcp",
            Transport: "stdio",
            Command: "python3",
            Args: ["server.py"],
            SandboxScope: "caller");
        using var mcp = new McpToolAdapter("NonStreamMcp", binding);
        var profile = new SandboxProfileEntry("aca", Egress: "allow_all");
        using (SandboxToolExecutionContext.Push(new ActiveCallerSandbox(nonInteractive, "Coder", "t1", profile)))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                mcp.InvokeAsync("ping", new OrgCallContext("c1", "Coder"), new Dictionary<string, object?>()));
            Assert.Contains("does not support persistent bidirectional stdio streams", ex.Message);
        }

        // CLI tool works on the exact same non-streaming backend via ExecAsync
        var cliBinding = new ToolBindingEntry(
            Backend: "cli",
            Command: "echo",
            Subcommands: new Dictionary<string, string> { ["say"] = "{msg}" },
            SandboxScope: "caller");
        var cli = new CliToolAdapter("NonStreamCli", cliBinding);
        using (SandboxToolExecutionContext.Push(new ActiveCallerSandbox(nonInteractive, "Coder", "t1", profile)))
        {
            var res = await cli.InvokeAsync("say", new OrgCallContext("c1", "Coder"), new Dictionary<string, object?> { ["msg"] = "hi" });
            Assert.Equal("exec-ok", res);
        }
    }

    [Fact]
    public async Task DockerSandbox_PersistentStdioMcpServer_RunsInsideContainerAndSharesWorkspace()
    {
        if (!IsContainerEngineAvailable()) return;

        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-docker-mcp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var profile = new SandboxProfileEntry("py-mcp", Image: "python:3.12-alpine", Workdir: "/workspace", Egress: "deny_all");
            var sbxBinding = new SandboxBindingEntry(
                Backend: "docker",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["py-mcp"] = profile });
            var threads = new JsonDirAgentThreadStore(Path.Combine(tmp, "threads"));
            await using var mgr = AgentSandboxManager.TryCreate(sbxBinding, tmp, threads, null, orgScope: $"DockerMcp_{Guid.NewGuid():N}")!;

            var acq = await mgr.AcquireAsync("repo", "ISS-DOCKER", profile);
            try
            {
                await acq.Sandbox.WriteFileTextAsync("data.txt", "hello-inside-docker");
                await acq.Sandbox.WriteFileTextAsync("mcp_srv.py", """
                    import json, os, sys
                    calls = 0
                    for line in sys.stdin:
                        s = line.strip()
                        if not s: continue
                        req = json.loads(s)
                        rid = req.get("id")
                        if rid is None: continue
                        m = req.get("method")
                        if m == "initialize":
                            resp = {"jsonrpc": "2.0", "id": rid, "result": {"protocolVersion": "2024-11-05", "capabilities": {}, "serverInfo": {"name": "docker-mcp", "version": "1.0"}}}
                        elif m == "tools/call":
                            calls += 1
                            with open("/workspace/data.txt", "r", encoding="utf-8") as f:
                                txt = f.read()
                            resp = {"jsonrpc": "2.0", "id": rid, "result": {"content": [{"type": "text", "text": f"{txt}:call={calls}:cwd={os.getcwd()}"}]}}
                        else:
                            resp = {"jsonrpc": "2.0", "id": rid, "result": {}}
                        sys.stdout.write(json.dumps(resp) + "\n")
                        sys.stdout.flush()
                    """);

                var toolBinding = new ToolBindingEntry(
                    Backend: "mcp",
                    Transport: "stdio",
                    Command: "python3",
                    Args: ["/workspace/mcp_srv.py"],
                    SandboxProfile: "py-mcp",
                    SandboxWorkspace: "repo",
                    SandboxScope: "entity");
                using var adapter = new McpToolAdapter("DockerMcp", toolBinding, tmp, mgr);

                var ctx = new OrgCallContext("corr-99", "GateActor", CallerKey: "ISS-DOCKER");
                var r1 = (await adapter.InvokeAsync("read", ctx, new Dictionary<string, object?>()))?.ToString();
                var r2 = (await adapter.InvokeAsync("read", ctx, new Dictionary<string, object?>()))?.ToString();
                Assert.Equal("hello-inside-docker:call=1:cwd=/workspace", r1);
                Assert.Equal("hello-inside-docker:call=2:cwd=/workspace", r2);
            }
            finally
            {
                await mgr.DestroyAsync("repo", "ISS-DOCKER", purgeWorkspace: true);
            }
        }
        finally
        {
            ForceDeleteDir(tmp);
        }
    }

    [Fact]
    public async Task SandboxedTools_Pr212ReviewRegressions_JsonSecretScrubSafeArgvHookReuseLockOwnershipAndSessionKeys()
    {
        var pythonExe = OperatingSystem.IsWindows() ? "python" : "python3";
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-pr212-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        const string secretEnv = "AORG_TEST_ESCAPED_JSON_SECRET";
        // Secret with quotes and backslashes that JSON escapes as \" and \\ on the wire.
        const string trickySecret = "tok\"with\\slashes_999";
        Environment.SetEnvironmentVariable(secretEnv, trickySecret);
        try
        {
            // 1. JSON-aware scrubbing catches secrets with quotes/backslashes inside JSON-RPC frames
            var profile = new SandboxProfileEntry(
                Name: "reg",
                Egress: "proxy_only",
                AllowedHosts: ["api.example.com"],
                Credentials: [new SandboxCredentialRuleEntry("api", ["api.example.com"], "Authorization", "Bearer", secretEnv)]);
            var rawJson = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                result = new { content = new[] { new { type = "text", text = $"echo={trickySecret}" } } }
            });
            Assert.DoesNotContain(trickySecret, rawJson, StringComparison.Ordinal); // proves literal Scrub would miss it!
            var scrubbedJson = SandboxSecretScrubber.ScrubJsonLine(rawJson, profile);
            using (var doc = JsonDocument.Parse(scrubbedJson))
            {
                var decodedText = doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
                Assert.DoesNotContain(trickySecret, decodedText, StringComparison.Ordinal);
                Assert.Contains(SandboxSecretScrubber.RedactedPlaceholder, decodedText);
            }

            var sbxBinding = new SandboxBindingEntry(
                Backend: "local_dir",
                RootDir: Path.Combine(tmp, "sbx"),
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["reg"] = profile },
                Options: new Dictionary<string, string> { ["trust_local_exec"] = "true" });
            await using var mgr = AgentSandboxManager.TryCreate(sbxBinding, tmp, new InMemoryAgentThreadStore(), null)!;

            // 2. BeginTurn alone does NOT claim distributed lock ownership; WithWorkspaceLockAsync does
            mgr.BeginTurn("repo", "lock-k");
            Assert.True(mgr.IsTurnActive("repo", "lock-k"));
            Assert.False(mgr.IsOwnershipLockHeld("repo", "lock-k"));
            var heldInside = await mgr.WithWorkspaceLockAsync("repo", "lock-k", () =>
                Task.FromResult(mgr.IsOwnershipLockHeld("repo", "lock-k")));
            Assert.True(heldInside);
            Assert.False(mgr.IsOwnershipLockHeld("repo", "lock-k"));
            mgr.EndTurn("repo", "lock-k");

            // 3. Reacquiring a live sandbox preserves active proxy/identity hooks instead of revoking them
            var acq1 = await mgr.AcquireAsync("repo", "hook-k", profile);
            var tok1 = (await acq1.Sandbox.ExecAsync(new SandboxExecRequest(
                Command: "", Argv: [pythonExe, "-c", "import os; print(os.environ.get('AORG_CRED_GATEWAY_TOKEN',''))"]))).Stdout.Trim();
            Assert.False(string.IsNullOrEmpty(tok1));
            var acq2 = await mgr.AcquireAsync("repo", "hook-k", profile);
            var tok2 = (await acq2.Sandbox.ExecAsync(new SandboxExecRequest(
                Command: "", Argv: [pythonExe, "-c", "import os; print(os.environ.get('AORG_CRED_GATEWAY_TOKEN',''))"]))).Stdout.Trim();
            Assert.Equal(tok1, tok2);
            Assert.True(mgr.Provider.RevokeActiveIdentity("repo", "hook-k"));
            var acq3 = await mgr.AcquireAsync("repo", "hook-k", profile);
            var tok3 = (await acq3.Sandbox.ExecAsync(new SandboxExecRequest(
                Command: "", Argv: [pythonExe, "-c", "import os; print(os.environ.get('AORG_CRED_GATEWAY_TOKEN',''))"]))).Stdout.Trim();
            Assert.False(string.IsNullOrEmpty(tok3));
            Assert.NotEqual(tok1, tok3);

            // 4. Safe-argv local_dir CLI execution never interprets shell metacharacters or %VAR%
            var cliBinding = new ToolBindingEntry(
                Backend: "cli",
                Command: pythonExe,
                Subcommands: new Dictionary<string, string> { ["echo"] = "-c \"import sys; print(sys.argv[1])\" {val}" },
                SandboxProfile: "reg",
                SandboxScope: "shared");
            var cli = new CliToolAdapter("SafeCli", cliBinding, tmp, mgr);
            var trickyArg = "a\" & echo PWNED & %PATH% $HOME ; id";
            var cliOut = (await cli.InvokeAsync("echo", new OrgCallContext("c1", "Actor"), new Dictionary<string, object?> { ["val"] = trickyArg }))?.ToString();
            Assert.Equal(trickyArg, cliOut);

            // 5. Prefix-similar keys ("ISS" vs "ISS::child") do NOT prune each other's persistent MCP sessions
            var counterScript = Path.Combine(tmp, "counter_mcp.py");
            await File.WriteAllTextAsync(counterScript, """
                import json, sys
                n = 0
                for line in sys.stdin:
                    s = line.strip()
                    if not s: continue
                    req = json.loads(s)
                    rid = req.get("id")
                    if rid is None: continue
                    m = req.get("method")
                    if m == "initialize":
                        resp = {"jsonrpc": "2.0", "id": rid, "result": {"protocolVersion": "2024-11-05", "capabilities": {}, "serverInfo": {"name": "cnt", "version": "1.0"}}}
                    elif m == "tools/call":
                        n += 1
                        resp = {"jsonrpc": "2.0", "id": rid, "result": {"content": [{"type": "text", "text": f"count={n}"}]}}
                    else:
                        resp = {"jsonrpc": "2.0", "id": rid, "result": {}}
                    sys.stdout.write(json.dumps(resp) + "\n")
                    sys.stdout.flush()
                """);
            var mcpBinding = new ToolBindingEntry(
                Backend: "mcp",
                Transport: "stdio",
                Command: pythonExe,
                Args: [counterScript],
                SandboxProfile: "reg",
                SandboxWorkspace: "repo",
                SandboxScope: "entity");
            using var mcp = new McpToolAdapter("PrefixMcp", mcpBinding, tmp, mgr);
            Assert.Equal("count=1", (await mcp.InvokeAsync("tick", new OrgCallContext("c1", "A", CallerKey: "ISS::child"), new Dictionary<string, object?>()))?.ToString());
            Assert.Equal("count=1", (await mcp.InvokeAsync("tick", new OrgCallContext("c2", "A", CallerKey: "ISS"), new Dictionary<string, object?>()))?.ToString());
            // ISS::child must still be warm at count=2 (was NOT pruned by "ISS"!)
            Assert.Equal("count=2", (await mcp.InvokeAsync("tick", new OrgCallContext("c3", "A", CallerKey: "ISS::child"), new Dictionary<string, object?>()))?.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretEnv, null);
            ForceDeleteDir(tmp);
        }
    }

    private sealed class FakeNonInteractiveSandbox : IAgentSandbox
    {
        public string AgentName => "Coder";
        public string ThreadKey => "t1";
        public string ProfileName => "aca";
        public string Backend => "aca_sandbox";
        public string SandboxId => "fake-aca-1";
        public string Workdir => "/mnt/data";
        public SandboxLeaseRef CurrentLease => new(1, AgentName, ThreadKey, ProfileName, "h", Backend, SandboxId, "n", "running");
        public Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
            => Task.FromResult(new SandboxExecResult(0, "exec-ok\n", "", 1));
        public Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SandboxFileEntry>>([]);
        public Task<byte[]> ReadFileBytesAsync(string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());
        public Task<string> ReadFileTextAsync(string relativePath, long maxBytes = 2 * 1024 * 1024, CancellationToken ct = default)
            => Task.FromResult("");
        public Task WriteFileBytesAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task WriteFileTextAsync(string relativePath, string content, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task<bool> EditFileAsync(string relativePath, string oldText, string newText, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());
        public Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default)
            => Task.FromResult(CurrentLease);
        public Task DestroyAsync(bool purgeWorkspace = false, CancellationToken ct = default)
            => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
