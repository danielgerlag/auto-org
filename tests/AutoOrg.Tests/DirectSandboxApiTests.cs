using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Sandbox.Daytona;
using AutoOrg.Sandbox.Docker;
using AutoOrg.Sandbox.Kubernetes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Xunit;

namespace AutoOrg.Tests;

public sealed class DirectSandboxApiTests
{
    public DirectSandboxApiTests()
    {
        DaytonaSandboxProviders.Register();
        DockerSandboxProviders.Register();
        KubernetesSandboxProviders.Register();
    }

    private static byte[] EncodeDockerFrame(byte streamType, byte[] payload)
    {
        var frame = new byte[8 + payload.Length];
        frame[0] = streamType;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4, 4), (uint)payload.Length);
        Buffer.BlockCopy(payload, 0, frame, 8, payload.Length);
        return frame;
    }

    [Fact]
    public async Task DockerEngineClient_UnixSocket_FullLifecycle_AutoPull_HijackExec_Stdin_And_Commit()
    {
        if (OperatingSystem.IsWindows()) return;

        var sockPath = Path.Combine(Path.GetTempPath(), $"aorg-d-{Guid.NewGuid().ToString("N")[..8]}.sock");
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-dapi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        var setupScript = Path.Combine(tmp, "setup.sh");
        await File.WriteAllTextAsync(setupScript, "echo bake-ok\n");

        var pulledImages = new ConcurrentBag<string>();
        var committedTags = new ConcurrentBag<string>();
        var capturedStdin = new ConcurrentBag<byte[]>();
        var createdNetworks = new ConcurrentBag<string>();
        var containerCreatePayloads = new ConcurrentBag<JsonElement>();
        var deletedContainers = new ConcurrentBag<string>();
        var deletedVolumes = new ConcurrentBag<string>();
        var images = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var containers = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var containerLabels = new ConcurrentDictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var containerCreated = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        var volumes = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var networks = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var execCmds = new ConcurrentDictionary<string, (List<string> Cmd, bool AttachStdin)>(StringComparer.Ordinal);
        var execExitCodes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        int execCounter = 0;
        var acquiringId = SandboxConventions.ComputeSandboxId("docker", "ApiCoder", "acquiring");
        var acquisitionInspect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeAcquisition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var serverCts = new CancellationTokenSource();
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        if (File.Exists(sockPath)) File.Delete(sockPath);
        listener.Bind(new UnixDomainSocketEndPoint(sockPath));
        listener.Listen(32);

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                Socket client;
                try { client = await listener.AcceptAsync(serverCts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var ns = new NetworkStream(client, ownsSocket: false))
                    {
                        try
                        {
                            var (method, target, headers, body, leftover) = await ReadRawHttpRequestAsync(ns, serverCts.Token);
                            var qIdx = target.IndexOf('?');
                            var path = qIdx >= 0 ? target[..qIdx] : target;
                            if (path.Length > 3 && path.StartsWith("/v", StringComparison.Ordinal) && char.IsDigit(path[2]))
                            {
                                var nextSlash = path.IndexOf('/', 2);
                                if (nextSlash > 0) path = path[nextSlash..];
                            }
                            var query = qIdx >= 0 ? target[(qIdx + 1)..] : "";

                            async Task WriteJsonAsync(int status, string json)
                            {
                                var b = Encoding.UTF8.GetBytes(json);
                                var h = $"HTTP/1.1 {status} OK\r\nContent-Type: application/json\r\nContent-Length: {b.Length}\r\nConnection: close\r\n\r\n";
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(h));
                                await ns.WriteAsync(b);
                                await ns.FlushAsync();
                            }

                            async Task WriteEmptyAsync(int status)
                            {
                                var h = $"HTTP/1.1 {status} No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(h));
                                await ns.FlushAsync();
                            }

                            if (method == "GET" && path == "/containers/json")
                            {
                                var listed = containers.Select(kv => new
                                {
                                    Id = kv.Key,
                                    Names = new[] { $"/{kv.Key}" },
                                    State = kv.Value ? "running" : "exited",
                                    Created = containerCreated.GetValueOrDefault(kv.Key, DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                                    Labels = containerLabels.GetValueOrDefault(kv.Key) ?? new Dictionary<string, string>()
                                });
                                await WriteJsonAsync(200, JsonSerializer.Serialize(listed));
                            }
                            else if (method == "GET" && path.StartsWith("/images/") && path.EndsWith("/json"))
                            {
                                var img = Uri.UnescapeDataString(path["/images/".Length..^"/json".Length]);
                                if (images.ContainsKey(img)) await WriteJsonAsync(200, """{"Id":"sha256:abc"}""");
                                else await WriteJsonAsync(404, """{"message":"No such image"}""");
                            }
                            else if (method == "POST" && path == "/images/create")
                            {
                                var qs = ParseQuery(query);
                                var full = qs.TryGetValue("tag", out var t) ? $"{qs["fromImage"]}:{t}" : qs["fromImage"];
                                pulledImages.Add(full);
                                images[full] = true;
                                await WriteJsonAsync(200, "{\"status\":\"Pull complete\"}\n");
                            }
                            else if (method == "GET" && path.StartsWith("/containers/") && path.EndsWith("/json"))
                            {
                                var name = Uri.UnescapeDataString(path["/containers/".Length..^"/json".Length]);
                                if (name == acquiringId)
                                {
                                    acquisitionInspect.TrySetResult();
                                    await resumeAcquisition.Task.WaitAsync(serverCts.Token);
                                }
                                if (containers.TryGetValue(name, out var running))
                                    await WriteJsonAsync(200, $"{{\"Id\":\"{name}\",\"State\":{{\"Running\":{(running ? "true" : "false")}}}}}");
                                else
                                    await WriteJsonAsync(404, """{"message":"No such container"}""");
                            }
                            else if (method == "POST" && path == "/containers/create")
                            {
                                var qs = ParseQuery(query);
                                var name = qs.GetValueOrDefault("name", "c1");
                                using var doc = JsonDocument.Parse(body);
                                containerCreatePayloads.Add(doc.RootElement.Clone());
                                var img = doc.RootElement.GetProperty("Image").GetString()!;
                                if (!images.ContainsKey(img))
                                {
                                    await WriteJsonAsync(404, """{"message":"No such image"}""");
                                    return;
                                }
                                containers[name] = false;
                                await WriteJsonAsync(201, $"{{\"Id\":\"{name}\"}}");
                            }
                            else if (method == "POST" && path.StartsWith("/containers/") && path.EndsWith("/start"))
                            {
                                var name = Uri.UnescapeDataString(path["/containers/".Length..^"/start".Length]);
                                containers[name] = true;
                                await WriteEmptyAsync(204);
                            }
                            else if (method == "POST" && path.StartsWith("/containers/") && path.EndsWith("/wait"))
                            {
                                await WriteJsonAsync(200, """{"StatusCode":0}""");
                            }
                            else if (method == "POST" && path.StartsWith("/containers/") && path.EndsWith("/stop"))
                            {
                                var name = Uri.UnescapeDataString(path["/containers/".Length..^"/stop".Length]);
                                containers[name] = false;
                                await WriteEmptyAsync(204);
                            }
                            else if (method == "DELETE" && path.StartsWith("/containers/"))
                            {
                                var name = Uri.UnescapeDataString(path["/containers/".Length..]);
                                containers.TryRemove(name, out _);
                                containerLabels.TryRemove(name, out _);
                                deletedContainers.Add(name);
                                await WriteEmptyAsync(204);
                            }
                            else if (method == "GET" && path.StartsWith("/volumes/"))
                            {
                                var vol = Uri.UnescapeDataString(path["/volumes/".Length..]);
                                if (volumes.ContainsKey(vol)) await WriteJsonAsync(200, $"{{\"Name\":\"{vol}\"}}");
                                else await WriteJsonAsync(404, """{"message":"No such volume"}""");
                            }
                            else if (method == "POST" && path == "/volumes/create")
                            {
                                using var doc = JsonDocument.Parse(body);
                                var vol = doc.RootElement.GetProperty("Name").GetString()!;
                                volumes[vol] = true;
                                await WriteJsonAsync(201, $"{{\"Name\":\"{vol}\"}}");
                            }
                            else if (method == "DELETE" && path.StartsWith("/volumes/"))
                            {
                                var vol = Uri.UnescapeDataString(path["/volumes/".Length..]);
                                volumes.TryRemove(vol, out _);
                                deletedVolumes.Add(vol);
                                await WriteEmptyAsync(204);
                            }
                            else if (method == "GET" && path.StartsWith("/networks/"))
                            {
                                var net = Uri.UnescapeDataString(path["/networks/".Length..]);
                                if (networks.ContainsKey(net))
                                    await WriteJsonAsync(200, JsonSerializer.Serialize(new
                                    {
                                        Name = net,
                                        Internal = true,
                                        IPAM = new { Config = new[] { new { Gateway = "172.30.0.1" } } }
                                    }));
                                else await WriteJsonAsync(404, """{"message":"No such network"}""");
                            }
                            else if (method == "POST" && path == "/networks/create")
                            {
                                using var doc = JsonDocument.Parse(body);
                                var net = doc.RootElement.GetProperty("Name").GetString()!;
                                Assert.True(doc.RootElement.GetProperty("Internal").GetBoolean());
                                networks[net] = true;
                                createdNetworks.Add(net);
                                await WriteJsonAsync(201, """{"Id":"net-1"}""");
                            }
                            else if (method == "POST" && path == "/commit")
                            {
                                var qs = ParseQuery(query);
                                var tag = $"{qs["repo"]}:{qs["tag"]}";
                                images[tag] = true;
                                committedTags.Add(tag);
                                await WriteJsonAsync(201, """{"Id":"sha256:committed"}""");
                            }
                            else if (method == "POST" && path.StartsWith("/containers/") && path.EndsWith("/exec"))
                            {
                                var execId = $"exec-{Interlocked.Increment(ref execCounter)}";
                                using var doc = JsonDocument.Parse(body);
                                var cmd = doc.RootElement.GetProperty("Cmd").EnumerateArray().Select(x => x.GetString()!).ToList();
                                bool attachStdin = doc.RootElement.TryGetProperty("AttachStdin", out var asi) && asi.GetBoolean();
                                execCmds[execId] = (cmd, attachStdin);
                                await WriteJsonAsync(201, $"{{\"Id\":\"{execId}\"}}");
                            }
                            else if (method == "POST" && path.StartsWith("/exec/") && path.EndsWith("/start"))
                            {
                                var execId = Uri.UnescapeDataString(path["/exec/".Length..^"/start".Length]);
                                var (cmd, attachStdin) = execCmds[execId];
                                var upgradeResp = headers.ContainsKey("Upgrade")
                                    ? "HTTP/1.1 101 UPGRADED\r\nContent-Type: application/vnd.docker.raw-stream\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"
                                    : "HTTP/1.1 200 OK\r\nContent-Type: application/vnd.docker.raw-stream\r\n\r\n";
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(upgradeResp));
                                await ns.FlushAsync();

                                if (attachStdin)
                                {
                                    using var inBuf = new MemoryStream();
                                    if (leftover.Length > 0) inBuf.Write(leftover);
                                    var tmpBuf = new byte[4096];
                                    int n;
                                    while ((n = await ns.ReadAsync(tmpBuf)) > 0)
                                        inBuf.Write(tmpBuf, 0, n);
                                    capturedStdin.Add(inBuf.ToArray());
                                    execExitCodes[execId] = 0;
                                }
                                else if (cmd.Count >= 3 && cmd[2].Contains("echo hello", StringComparison.Ordinal))
                                {
                                    await ns.WriteAsync(EncodeDockerFrame(1, Encoding.UTF8.GetBytes("hello-from-api\n")));
                                    await ns.WriteAsync(EncodeDockerFrame(2, Encoding.UTF8.GetBytes("warn-stream\n")));
                                    execExitCodes[execId] = 0;
                                }
                                else if (cmd.Count >= 3 && cmd[2].Contains("fail-cmd", StringComparison.Ordinal))
                                {
                                    await ns.WriteAsync(EncodeDockerFrame(2, Encoding.UTF8.GetBytes("boom\n")));
                                    execExitCodes[execId] = 7;
                                }
                                else
                                {
                                    execExitCodes[execId] = 0;
                                }
                                await ns.FlushAsync();
                            }
                            else if (method == "GET" && path.StartsWith("/exec/") && path.EndsWith("/json"))
                            {
                                var execId = Uri.UnescapeDataString(path["/exec/".Length..^"/json".Length]);
                                var ec = execExitCodes.GetValueOrDefault(execId, 0);
                                await WriteJsonAsync(200, $"{{\"Running\":false,\"ExitCode\":{ec}}}");
                            }
                            else
                            {
                                await WriteJsonAsync(404, $"{{\"message\":\"unhandled {method} {path}\"}}");
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Console.Error.WriteLine($"[MockDocker] error: {ex}");
                        }
                    }
                });
            }
        });

        try
        {
            var profile = new SandboxProfileEntry(
                Name: "api-test",
                Image: "python:3.12-alpine",
                SetupScript: setupScript,
                Egress: "proxy_only",
                AllowedHosts: ["pypi.org"]);
            var binding = new SandboxBindingEntry(
                Backend: "docker",
                SnapshotOnIdle: true,
                WorkspaceArchive: "none",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["api-test"] = profile },
                Options: new Dictionary<string, string> { ["docker_host"] = $"unix://{sockPath}" });

            var threads = new InMemoryAgentThreadStore();
            await using var mgr = AgentSandboxManager.TryCreate(binding, tmp, threads, null, "node-api")!;
            Assert.Contains(sockPath, mgr.Provider.BackendDescription);

            var acq = await mgr.AcquireAsync("ApiCoder", "thread-1", profile);
            Assert.True(acq.Created);
            Assert.Contains("python:3.12-alpine", pulledImages);
            Assert.Contains(committedTags, t => t.StartsWith("aorg-sbx-profile:", StringComparison.Ordinal));
            Assert.Contains("aorg-sbx-internal", createdNetworks);
            var sandboxConfig = Assert.Single(containerCreatePayloads, payload =>
                payload.TryGetProperty("HostConfig", out var hostConfig)
                && hostConfig.TryGetProperty("NetworkMode", out var mode)
                && mode.GetString() == "aorg-sbx-internal");
            var extraHost = sandboxConfig.GetProperty("HostConfig").GetProperty("ExtraHosts")[0].GetString();
            Assert.Equal(
                OperatingSystem.IsLinux()
                    ? "host.docker.internal:172.30.0.1"
                    : "host.docker.internal:host-gateway",
                extraHost);

            // Exec stdout + stderr demuxing & exit codes over hijacked Unix socket
            var okRes = await acq.Sandbox.ExecAsync(new SandboxExecRequest("echo hello"));
            Assert.Equal(0, okRes.ExitCode);
            Assert.Equal("hello-from-api\n", okRes.Stdout);
            Assert.Equal("warn-stream\n", okRes.Stderr);

            var failRes = await acq.Sandbox.ExecAsync(new SandboxExecRequest("fail-cmd"));
            Assert.Equal(7, failRes.ExitCode);
            Assert.Equal("boom\n", failRes.Stderr);

            // Stdin streaming + half-close on WriteFileBytesAsync
            var payload = Encoding.UTF8.GetBytes("written-over-unix-socket-hijack");
            await acq.Sandbox.WriteFileBytesAsync("note.txt", payload);
            Assert.Contains(capturedStdin, b => b.SequenceEqual(payload));

            // Snapshot commits container image
            var snap = await acq.Sandbox.SnapshotAsync();
            Assert.NotNull(snap.SnapshotId);
            Assert.StartsWith("aorg-sbx-snap:", snap.SnapshotId);

            // Destroy + purge removes container and volume
            await mgr.DestroyAsync("ApiCoder", "thread-1", purgeWorkspace: true);
            Assert.Contains(acq.Lease.SandboxId, deletedContainers);
            Assert.Contains(acq.Lease.Metadata!["volume"], deletedVolumes);

            // A failed seed leaves no container or volume behind, because the retry would treat them as already seeded.
            var missingSeed = profile with { SeedFiles = [new SandboxSeedFileEntry(SourcePath: Path.Combine(tmp, "nope.txt"), DestinationPath: "/workspace/a.txt")] };
            var failedId = SandboxConventions.ComputeSandboxId("docker", "ApiCoder", "failed-seed");
            await Assert.ThrowsAsync<SandboxException>(() => mgr.AcquireAsync("ApiCoder", "failed-seed", missingSeed));
            Assert.Contains(failedId, deletedContainers);
            Assert.Contains($"aorg-ws-{failedId["aorg-sbx-".Length..]}", deletedVolumes);

            var migratedLease = acq.Lease with
            {
                HostNode = "node-b",
                WorkspaceArchiveFileId = "archive-current"
            };
            await mgr.LeaseStore.SaveAsync(migratedLease);
            containers[migratedLease.SandboxId] = true;
            containerLabels[migratedLease.SandboxId] = new Dictionary<string, string>
            {
                ["autoorg.sandbox"] = "true",
                ["autoorg.agent"] = migratedLease.AgentName,
                ["autoorg.thread"] = migratedLease.ThreadKey
            };
            volumes[migratedLease.Metadata!["volume"]] = true;

            Assert.Equal(1, await mgr.ReapIdleAsync());
            Assert.False(containers.ContainsKey(migratedLease.SandboxId));
            Assert.False(volumes.ContainsKey(migratedLease.Metadata["volume"]));

            var idleSandboxId = SandboxConventions.ComputeSandboxId("docker", "ApiCoder", "idle-thread");
            var idleLease = migratedLease with
            {
                ThreadKey = "idle-thread",
                SandboxId = idleSandboxId,
                HostNode = "node-api",
                LastActiveUtc = DateTimeOffset.UtcNow - TimeSpan.FromHours(2),
                WorkspaceArchiveFileId = null,
                Metadata = new Dictionary<string, string>
                {
                    ["container"] = idleSandboxId,
                    ["volume"] = $"aorg-ws-{idleSandboxId["aorg-sbx-".Length..]}"
                }
            };
            await mgr.LeaseStore.SaveAsync(idleLease);
            containers[idleSandboxId] = true;
            volumes[idleLease.Metadata["volume"]] = true;
            containerLabels[idleSandboxId] = new Dictionary<string, string>
            {
                ["autoorg.sandbox"] = "true",
                ["autoorg.agent"] = idleLease.AgentName,
                ["autoorg.thread"] = idleLease.ThreadKey
            };

            mgr.BeginTurn(idleLease.AgentName, idleLease.ThreadKey);
            try
            {
                Assert.Equal(0, await mgr.ReapIdleAsync());
                Assert.True(containers[idleSandboxId]);
            }
            finally
            {
                mgr.EndTurn(idleLease.AgentName, idleLease.ThreadKey);
            }

            Assert.Equal(1, await mgr.ReapIdleAsync());
            Assert.False(containers[idleSandboxId]);
            Assert.True(volumes.ContainsKey(idleLease.Metadata["volume"]));

            var unindexedId = SeedContainer("Unindexed", "removed-profile");
            var unindexedLease = idleLease with
            {
                AgentName = "Unindexed",
                ThreadKey = "removed-profile",
                SandboxId = unindexedId,
                ProfileName = "removed-profile",
                Metadata = null
            };
            await threads.SaveAsync(SandboxConventions.LeaseAgentPrefix + unindexedLease.AgentName,
                unindexedLease.ThreadKey, JsonSerializer.SerializeToElement(new[] { unindexedLease }, SandboxConventions.JsonOptions));
            Assert.DoesNotContain(await mgr.Provider.ListLeasesAsync(), lease => lease.SandboxId == unindexedId);

            var orphanId = SeedContainer("ApiCoder", "unleased");
            containerCreated[orphanId] = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();
            var recentId = SeedContainer("ApiCoder", "recent");
            Assert.Equal(2, await mgr.ReapIdleAsync());
            Assert.False(containers[unindexedId]);
            Assert.False(containers[orphanId]);
            Assert.True(volumes.ContainsKey($"aorg-ws-{orphanId["aorg-sbx-".Length..]}"));
            Assert.True(containers[recentId]);
            Assert.Equal(0, await mgr.ReapIdleAsync());

            SeedContainer("ApiCoder", "acquiring");
            containerCreated[acquiringId] = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var acquisition = mgr.AcquireAsync("ApiCoder", "acquiring", profile, timeout.Token);
            try
            {
                await acquisitionInspect.Task.WaitAsync(timeout.Token);
                Assert.Equal(0, await mgr.ReapIdleAsync(timeout.Token));
                Assert.True(containers[acquiringId]);
            }
            finally
            {
                resumeAcquisition.TrySetResult();
                await acquisition;
            }

            string SeedContainer(string agent, string thread)
            {
                var id = SandboxConventions.ComputeSandboxId("docker", agent, thread);
                containerLabels[id] = new Dictionary<string, string>
                {
                    ["autoorg.sandbox"] = "true",
                    ["autoorg.agent"] = agent,
                    ["autoorg.thread"] = thread
                };
                containers[id] = true;
                volumes[$"aorg-ws-{id["aorg-sbx-".Length..]}"] = true;
                return id;
            }
        }
        finally
        {
            serverCts.Cancel();
            listener.Dispose();
            try { await serverTask; } catch { }
            if (File.Exists(sockPath)) File.Delete(sockPath);
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void DockerSandboxProvider_RegistryAuth_And_MtlsCertificateLoading()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-dauth-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var ghcrB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("octocat:ghp_test_token"));
            var hubB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("hubuser:hubpass"));
            File.WriteAllText(Path.Combine(tmp, "config.json"), $$"""
                {
                  "auths": {
                    "ghcr.io": { "auth": "{{ghcrB64}}" },
                    "https://index.docker.io/v1/": { "auth": "{{hubB64}}" }
                  }
                }
                """);

            var ghcrAuth = DockerSandboxProvider.ResolveRegistryAuthConfig("ghcr.io/org/private-image:v1", tmp);
            Assert.NotNull(ghcrAuth);
            Assert.Equal("octocat", ghcrAuth!.Username);
            Assert.Equal("ghp_test_token", ghcrAuth.Password);

            var hubAuth = DockerSandboxProvider.ResolveRegistryAuthConfig("python:3.12-alpine", tmp);
            Assert.NotNull(hubAuth);
            Assert.Equal("hubuser", hubAuth!.Username);
            Assert.Equal("hubpass", hubAuth.Password);

            // Generate self-signed test CA + client cert/key PEMs and verify mTLS credentials load cleanly
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var req = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                "CN=docker-client", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var certPem = cert.ExportCertificatePem();
            var keyPem = rsa.ExportPkcs8PrivateKeyPem();
            File.WriteAllText(Path.Combine(tmp, "cert.pem"), certPem);
            File.WriteAllText(Path.Combine(tmp, "key.pem"), keyPem);
            File.WriteAllText(Path.Combine(tmp, "ca.pem"), certPem);

            var owned = new List<IDisposable>();
            try
            {
                var creds = DockerSandboxProvider.BuildTlsCredentials(
                    new Uri("https://docker.internal:2376"),
                    new Dictionary<string, string> { ["docker_cert_path"] = tmp },
                    owned);
                Assert.NotNull(creds);
                Assert.True(creds!.IsTlsCredentials());
            }
            finally
            {
                foreach (var d in owned) d.Dispose();
            }
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public async Task KubernetesAgentSandboxProvider_DirectApi_ClaimApply_ReadyPoll_PodResolve_WebSocketExec_And_Delete()
    {
        var claims = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var observedWarmPools = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var patchCalls = 0;
        var deleteCalls = 0;
        string? observedAuth = null;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.UseWebSockets();

        app.MapGet("/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims/{name}", (string name, HttpContext ctx) =>
        {
            observedAuth = ctx.Request.Headers.Authorization.ToString();
            if (!claims.TryGetValue(name, out var polls))
                return Results.NotFound(new { message = "not found" });
            polls = claims.AddOrUpdate(name, 1, (_, v) => v + 1);
            // First poll returns Ready=False, second poll returns Ready=True with assigned warm sandbox name.
            bool ready = polls >= 2;
            return Results.Json(new
            {
                apiVersion = "extensions.agents.x-k8s.io/v1beta1",
                kind = "SandboxClaim",
                metadata = new { name, @namespace = "sbx-ns" },
                status = new
                {
                    sandbox = ready ? new { name = "warm-sbx-7" } : null,
                    conditions = new[]
                    {
                        new { type = "Ready", status = ready ? "True" : "False", reason = ready ? "Bound" : "Provisioning" }
                    }
                }
            });
        });

        app.MapPost("/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims", async (HttpContext ctx) =>
        {
            observedAuth = ctx.Request.Headers.Authorization.ToString();
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var name = doc.RootElement.GetProperty("metadata").GetProperty("name").GetString()!;
            if (doc.RootElement.TryGetProperty("spec", out var spec)
                && spec.TryGetProperty("warmPoolRef", out var wpr)
                && wpr.TryGetProperty("name", out var wpName)
                && wpName.GetString() is { } wp)
            {
                observedWarmPools[name] = wp;
            }
            claims[name] = 0;
            return Results.Json(new { metadata = new { name } }, statusCode: 201);
        });

        app.MapPatch("/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims/{name}", (string name) =>
        {
            Interlocked.Increment(ref patchCalls);
            return Results.Json(new { metadata = new { name } });
        });

        app.MapDelete("/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims/{name}", (string name) =>
        {
            Interlocked.Increment(ref deleteCalls);
            claims.TryRemove(name, out _);
            return Results.Json(new { status = "Success" });
        });

        app.MapGet("/api/v1/namespaces/sbx-ns/pods", (HttpContext ctx) =>
        {
            var sel = ctx.Request.Query["labelSelector"].ToString();
            Assert.Equal("agents.x-k8s.io/sandbox-name=warm-sbx-7", sel);
            return Results.Json(new
            {
                items = new[]
                {
                    new { metadata = new { name = "warm-pod-7" }, status = new { phase = "Running" } }
                }
            });
        });

        app.Map("/api/v1/namespaces/sbx-ns/pods/{podName}/exec", async (string podName, HttpContext ctx) =>
        {
            Assert.Equal("warm-pod-7", podName);
            Assert.Equal("Bearer k8s-test-token-123", ctx.Request.Headers.Authorization.ToString());
            Assert.True(ctx.WebSockets.IsWebSocketRequest);
            var requestedProto = ctx.WebSockets.WebSocketRequestedProtocols.FirstOrDefault();
            Assert.Equal("v4.channel.k8s.io", requestedProto);

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync("v4.channel.k8s.io");
            var cmds = ctx.Request.Query["command"].ToArray();
            var fullCmd = cmds.Length > 0 ? cmds[^1] ?? "" : "";

            async Task SendChannelAsync(byte channel, string text)
            {
                var payload = Encoding.UTF8.GetBytes(text);
                var frame = new byte[1 + payload.Length];
                frame[0] = channel;
                Buffer.BlockCopy(payload, 0, frame, 1, payload.Length);
                await ws.SendAsync(frame, WebSocketMessageType.Binary, true, ctx.RequestAborted);
            }

            if (fullCmd.Contains("exit42", StringComparison.Ordinal))
            {
                await SendChannelAsync(2, "err-from-pod\n");
                await SendChannelAsync(3, """{"status":"Failure","reason":"NonZeroExitCode","details":{"causes":[{"reason":"ExitCode","message":"42"}]}}""");
            }
            else
            {
                await SendChannelAsync(1, "hello-from-k8s-ws\n");
                await SendChannelAsync(3, """{"status":"Success"}""");
            }
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", ctx.RequestAborted);
        });

        await app.StartAsync();
        var serverUrl = app.Urls.First();
        try
        {
            var profile = new SandboxProfileEntry("k8s-dev", Egress: "allow_all");
            var binding = new SandboxBindingEntry(
                Backend: "k8s_agent_sandbox",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["k8s-dev"] = profile },
                Options: new Dictionary<string, string>
                {
                    ["namespace"] = "sbx-ns",
                    ["template"] = "warm-tpl",
                    ["kube_api_server"] = serverUrl,
                    ["kube_token"] = "k8s-test-token-123"
                });

            await using var mgr = AgentSandboxManager.TryCreate(binding, null, new InMemoryAgentThreadStore(), null, "node-k8s")!;
            var acq = await mgr.AcquireAsync("K8sCoder", "t-k8s", profile);
            Assert.True(acq.Created);
            Assert.Equal("Bearer k8s-test-token-123", observedAuth);
            Assert.Equal("warm-tpl", observedWarmPools[acq.Lease.Metadata!["claimName"]]);
            Assert.Equal("warm-sbx-7", acq.Lease.Metadata!["sandboxName"]);
            Assert.Equal("warm-pod-7", acq.Lease.Metadata!["podName"]);

            // Explicit warm_pool and per-profile k8s_warm_pool overrides, plus blank warm_pool fallback
            var defaultBinding = new SandboxBindingEntry(
                Backend: "k8s_agent_sandbox",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["k8s-dev"] = profile },
                Options: new Dictionary<string, string>
                {
                    ["namespace"] = "sbx-ns",
                    ["warm_pool"] = "   ",
                    ["kube_api_server"] = serverUrl,
                    ["kube_token"] = "k8s-test-token-123"
                });
            await using (var defaultMgr = AgentSandboxManager.TryCreate(defaultBinding, null, new InMemoryAgentThreadStore(), null, "node-k8s")!)
            {
                var defAcq = await defaultMgr.AcquireAsync("K8sCoder", "t-default", profile);
                Assert.Equal("aorg-agent-sandbox", observedWarmPools[defAcq.Lease.Metadata!["claimName"]]);
            }

            var profileWithOverride = new SandboxProfileEntry(
                "k8s-override",
                Egress: "allow_all",
                Options: new Dictionary<string, string> { ["k8s_warm_pool"] = "profile-pool" });
            var explicitPoolBinding = new SandboxBindingEntry(
                Backend: "k8s_agent_sandbox",
                Profiles: new Dictionary<string, SandboxProfileEntry>
                {
                    ["k8s-dev"] = profile,
                    ["k8s-override"] = profileWithOverride
                },
                Options: new Dictionary<string, string>
                {
                    ["namespace"] = "sbx-ns",
                    ["template"] = "warm-tpl",
                    ["warm_pool"] = "explicit-pool",
                    ["kube_api_server"] = serverUrl,
                    ["kube_token"] = "k8s-test-token-123"
                });
            await using (var poolMgr = AgentSandboxManager.TryCreate(explicitPoolBinding, null, new InMemoryAgentThreadStore(), null, "node-k8s")!)
            {
                var explicitAcq = await poolMgr.AcquireAsync("K8sCoder", "t-explicit", profile);
                Assert.Equal("explicit-pool", observedWarmPools[explicitAcq.Lease.Metadata!["claimName"]]);

                var profileAcq = await poolMgr.AcquireAsync("K8sCoder", "t-profile", profileWithOverride);
                Assert.Equal("profile-pool", observedWarmPools[profileAcq.Lease.Metadata!["claimName"]]);
            }

            var ok = await acq.Sandbox.ExecAsync(new SandboxExecRequest("echo hi"));
            Assert.Equal(0, ok.ExitCode);
            Assert.Equal("hello-from-k8s-ws\n", ok.Stdout);

            var fail = await acq.Sandbox.ExecAsync(new SandboxExecRequest("exit42"));
            Assert.Equal(42, fail.ExitCode);
            Assert.Equal("err-from-pod\n", fail.Stderr);

            // Second acquire patches existing claim idempotently
            var acq2 = await mgr.AcquireAsync("K8sCoder", "t-k8s", profile);
            Assert.False(acq2.Created);
            Assert.True(patchCalls >= 1);

            await mgr.DestroyAsync("K8sCoder", "t-k8s", purgeWorkspace: true);
            Assert.Equal(1, deleteCalls);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task KubernetesAgentSandboxProvider_Timeout_ReadOnlyCrossReplica_And_IdleReaping()
    {
        var claims = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var claimSpecs = new ConcurrentDictionary<string, JsonElement>(StringComparer.Ordinal);
        var deletedClaims = new ConcurrentBag<string>();
        var observedExecCommands = new ConcurrentBag<string>();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.UseWebSockets();

        app.MapGet("/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims/{name}", (string name) =>
        {
            if (!claims.ContainsKey(name))
                return Results.NotFound(new { message = "not found" });
            return Results.Json(new
            {
                apiVersion = "extensions.agents.x-k8s.io/v1beta1",
                kind = "SandboxClaim",
                metadata = new { name, @namespace = "sbx-ns" },
                status = new
                {
                    sandbox = new { name = $"sbx-{name}" },
                    conditions = new[] { new { type = "Ready", status = "True", reason = "Bound" } }
                }
            });
        });

        app.MapPost("/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims", async (HttpContext ctx) =>
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var name = doc.RootElement.GetProperty("metadata").GetProperty("name").GetString()!;
            if (doc.RootElement.TryGetProperty("spec", out var spec))
                claimSpecs[name] = spec.Clone();
            claims[name] = 1;
            return Results.Json(new { metadata = new { name } }, statusCode: 201);
        });

        app.MapPatch("/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims/{name}", async (string name, HttpContext ctx) =>
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            if (doc.RootElement.TryGetProperty("spec", out var spec))
                claimSpecs[name] = spec.Clone();
            return Results.Json(new { metadata = new { name } });
        });

        app.MapDelete("/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims/{name}", (string name) =>
        {
            claims.TryRemove(name, out _);
            deletedClaims.Add(name);
            return Results.Json(new { status = "Success" });
        });

        app.MapGet("/api/v1/namespaces/sbx-ns/pods", (HttpContext ctx) =>
        {
            var sel = ctx.Request.Query["labelSelector"].ToString();
            var sbName = sel.StartsWith("agents.x-k8s.io/sandbox-name=", StringComparison.Ordinal)
                ? sel["agents.x-k8s.io/sandbox-name=".Length..]
                : "warm-sbx";
            return Results.Json(new
            {
                items = new[]
                {
                    new { metadata = new { name = $"pod-{sbName}" }, status = new { phase = "Running" } }
                }
            });
        });

        app.Map("/api/v1/namespaces/sbx-ns/pods/{podName}/exec", async (string podName, HttpContext ctx) =>
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync("v4.channel.k8s.io");
            var cmds = ctx.Request.Query["command"].ToArray();
            var fullCmd = cmds.Length > 0 ? cmds[^1] ?? "" : "";
            observedExecCommands.Add(fullCmd);

            async Task SendChannelAsync(byte channel, string text)
            {
                var payload = Encoding.UTF8.GetBytes(text);
                var frame = new byte[1 + payload.Length];
                frame[0] = channel;
                Buffer.BlockCopy(payload, 0, frame, 1, payload.Length);
                await ws.SendAsync(frame, WebSocketMessageType.Binary, true, ctx.RequestAborted);
            }

            if (fullCmd.Contains("hang-forever", StringComparison.Ordinal))
            {
                // Keep socket open past client timeout so WebSocket.Abort() + StreamDemuxer EOF path is exercised.
                try { await Task.Delay(TimeSpan.FromSeconds(15), ctx.RequestAborted); } catch (OperationCanceledException) { }
                return;
            }

            if (fullCmd.Contains("in-pod-watchdog-timeout", StringComparison.Ordinal))
            {
                // Simulate in-pod watchdog firing before client timer by extracting the per-exec sentinel.
                var markerIdx = fullCmd.IndexOf("__aorg_k8s_timeout_", StringComparison.Ordinal);
                var markerEnd = fullCmd.IndexOf("__", markerIdx + "__aorg_k8s_timeout_".Length, StringComparison.Ordinal);
                var sentinel = fullCmd[markerIdx..(markerEnd + 2)];
                await SendChannelAsync(2, sentinel + "\n");
                await SendChannelAsync(3, """{"status":"Failure","reason":"NonZeroExitCode","details":{"causes":[{"reason":"ExitCode","message":"124"}]}}""");
            }
            else if (fullCmd.Contains("user-exit-124", StringComparison.Ordinal))
            {
                await SendChannelAsync(3, """{"status":"Failure","reason":"NonZeroExitCode","details":{"causes":[{"reason":"ExitCode","message":"124"}]}}""");
            }
            else if (fullCmd.Contains("tar -czf", StringComparison.Ordinal))
            {
                await SendChannelAsync(1, Convert.ToBase64String(Encoding.UTF8.GetBytes("fake-tar-gz")) + "\n");
                await SendChannelAsync(3, """{"status":"Success"}""");
            }
            else
            {
                await SendChannelAsync(1, "ok\n");
                await SendChannelAsync(3, """{"status":"Success"}""");
            }
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", ctx.RequestAborted);
        });

        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-k8s-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        await app.StartAsync();
        var serverUrl = app.Urls.First();
        try
        {
            var seedSrc = Path.Combine(tmp, "readonly.txt");
            await File.WriteAllTextAsync(seedSrc, "immutable-seed");

            var profile = new SandboxProfileEntry(
                "k8s-dev",
                Egress: "allow_all",
                SeedFiles: [new SandboxSeedFileEntry(SourcePath: seedSrc, DestinationPath: "/workspace/seed/readonly.txt", ReadOnly: true)]);
            var binding = new SandboxBindingEntry(
                Backend: "k8s_agent_sandbox",
                IdleTtlMinutes: 1.0,
                SnapshotOnIdle: true,
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["k8s-dev"] = profile },
                Options: new Dictionary<string, string>
                {
                    ["namespace"] = "sbx-ns",
                    ["template"] = "warm-tpl",
                    ["kube_api_server"] = serverUrl,
                    ["kube_token"] = "k8s-test-token"
                });

            var sharedThreads = new InMemoryAgentThreadStore();
            await using var replica1 = AgentSandboxManager.TryCreate(binding, tmp, sharedThreads, null, "replica-1")!;
            await using var replica2 = AgentSandboxManager.TryCreate(binding, tmp, sharedThreads, null, "replica-2")!;
            await using var replica3 = AgentSandboxManager.TryCreate(binding, tmp, sharedThreads, null, "replica-3")!;

            // 1. Acquire on replica 1: SandboxClaim delegates idle deletion to the idle-aware reaper (no un-renewed lifecycle.shutdownTime)
            var acq1 = await replica1.AcquireAsync("K8sCoder", "t-ro", profile);
            Assert.True(acq1.Created);
            var claimName = acq1.Lease.Metadata!["claimName"];
            Assert.True(claimSpecs.TryGetValue(claimName, out var spec));
            Assert.False(spec.TryGetProperty("lifecycle", out _));

            // 2. Read-only seed file protection survives cross-replica reattachment across multiple turns
            var ex1 = await Assert.ThrowsAsync<SandboxException>(() => acq1.Sandbox.WriteFileTextAsync("seed/readonly.txt", "tamper-1"));
            Assert.Equal(SandboxErrorCode.ReadOnlyViolation, ex1.Code);

            var acq2 = await replica2.AcquireAsync("K8sCoder", "t-ro", profile);
            Assert.False(acq2.Created);
            Assert.Contains("seed/readonly.txt", acq2.Lease.Metadata!["readonlyPaths"], StringComparison.Ordinal);
            var ex2 = await Assert.ThrowsAsync<SandboxException>(() => acq2.Sandbox.WriteFileTextAsync("seed/readonly.txt", "tamper-2"));
            Assert.Equal(SandboxErrorCode.ReadOnlyViolation, ex2.Code);

            var acq3 = await replica3.AcquireAsync("K8sCoder", "t-ro", profile);
            Assert.False(acq3.Created);
            Assert.Contains("seed/readonly.txt", acq3.Lease.Metadata!["readonlyPaths"], StringComparison.Ordinal);
            var ex3 = await Assert.ThrowsAsync<SandboxException>(() => acq3.Sandbox.WriteFileTextAsync("seed/readonly.txt", "tamper-3"));
            Assert.Equal(SandboxErrorCode.ReadOnlyViolation, ex3.Code);

            // 3. Client-side WebSocket timeout returns exit_code=-1, timed_out=true, stderr message, and wraps command with process-group kill
            var timedOutRes = await acq1.Sandbox.ExecAsync(new SandboxExecRequest("hang-forever", TimeoutSeconds: 1));
            Assert.True(timedOutRes.TimedOut);
            Assert.Equal(-1, timedOutRes.ExitCode);
            Assert.Contains("timed out", timedOutRes.Stderr, StringComparison.OrdinalIgnoreCase);
            var hangCmd = observedExecCommands.First(c => c.Contains("hang-forever", StringComparison.Ordinal));
            Assert.Contains("setsid", hangCmd, StringComparison.Ordinal);
            Assert.Contains("trap '' TERM INT", hangCmd, StringComparison.Ordinal);
            Assert.Contains("kill -0 -$_pid", hangCmd, StringComparison.Ordinal);
            Assert.Contains("kill -TERM -$_pid", hangCmd, StringComparison.Ordinal);
            Assert.Contains("kill -KILL -$_pid", hangCmd, StringComparison.Ordinal);

            // In-pod watchdog timeout sentinel path
            var watchdogRes = await acq1.Sandbox.ExecAsync(new SandboxExecRequest("in-pod-watchdog-timeout", TimeoutSeconds: 2));
            Assert.True(watchdogRes.TimedOut);
            Assert.Equal(-1, watchdogRes.ExitCode);
            Assert.Contains("timed out", watchdogRes.Stderr, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("__aorg_k8s_timeout_", watchdogRes.Stderr, StringComparison.Ordinal);

            // Regular user command returning exit 124 must not be misclassified as a timeout
            var user124Res = await acq1.Sandbox.ExecAsync(new SandboxExecRequest("user-exit-124", TimeoutSeconds: 2));
            Assert.False(user124Res.TimedOut);
            Assert.Equal(124, user124Res.ExitCode);

            // 4. ReapIdleAsync deletes expired SandboxClaims, skips active turns, and handles null FileStore cleanly
            var idleAcq = await replica1.AcquireAsync("K8sCoder", "t-idle", profile);
            var activeAcq = await replica1.AcquireAsync("K8sCoder", "t-active", profile);
            var oldTime = DateTimeOffset.UtcNow.AddMinutes(-10);
            await replica1.LeaseStore.SaveAsync(idleAcq.Lease with { LastActiveUtc = oldTime });
            await replica1.LeaseStore.SaveAsync(activeAcq.Lease with { LastActiveUtc = oldTime });
            replica1.BeginTurn("K8sCoder", "t-active");

            var reaped1 = await replica1.ReapIdleAsync();
            Assert.Equal(1, reaped1);
            Assert.Contains(idleAcq.Lease.Metadata!["claimName"], deletedClaims);
            Assert.DoesNotContain(activeAcq.Lease.Metadata!["claimName"], deletedClaims);
            Assert.Equal("terminated", (await replica1.LeaseStore.LoadAsync("K8sCoder", "t-idle"))!.State);
            Assert.Equal("running", (await replica1.LeaseStore.LoadAsync("K8sCoder", "t-active"))!.State);

            // Already reaped claim is not re-reaped
            Assert.Equal(0, await replica1.ReapIdleAsync());

            // Once active turn finishes, it is reaped on the next pass
            replica1.EndTurn("K8sCoder", "t-active");
            Assert.Equal(1, await replica1.ReapIdleAsync());
            Assert.Contains(activeAcq.Lease.Metadata!["claimName"], deletedClaims);

            // 5. With FileStore + snapshot_on_idle: a surviving/replacement replica without a local handle snapshots -> archives -> deletes claim, and next acquire hydrates
            var fileStore = new InMemoryFileStore();
            var snapThreads = new InMemoryAgentThreadStore();
            await using var snapReplica1 = AgentSandboxManager.TryCreate(binding, tmp, snapThreads, fileStore, "snap-1")!;
            await using var snapReplica2 = AgentSandboxManager.TryCreate(binding, tmp, snapThreads, fileStore, "snap-2")!;
            var snapAcq = await snapReplica1.AcquireAsync("K8sCoder", "t-snap", profile);
            await snapReplica1.LeaseStore.SaveAsync(snapAcq.Lease with { LastActiveUtc = oldTime });

            // Replica 2 has no local sandbox handle (simulating snap-1 crash/replacement): it snapshots via pod exec, deletes claim, and marks state archived
            Assert.Equal(1, await snapReplica2.ReapIdleAsync());
            Assert.Contains(snapAcq.Lease.Metadata!["claimName"], deletedClaims);
            var archivedLease = await snapReplica2.LeaseStore.LoadAsync("K8sCoder", "t-snap");
            Assert.NotNull(archivedLease);
            Assert.Equal("archived", archivedLease!.State);
            Assert.False(string.IsNullOrWhiteSpace(archivedLease.WorkspaceArchiveFileId));

            // Re-acquiring after archive recreates claim, hydrates workspace from FileStore, and preserves readonly seed protection
            var rehydrated = await snapReplica2.AcquireAsync("K8sCoder", "t-snap", profile);
            Assert.True(rehydrated.Hydrated);
            Assert.Contains(observedExecCommands, c => c.Contains("tar -xzf", StringComparison.Ordinal));
            var exHydrated = await Assert.ThrowsAsync<SandboxException>(() => rehydrated.Sandbox.WriteFileTextAsync("seed/readonly.txt", "tamper-after-hydrate"));
            Assert.Equal(SandboxErrorCode.ReadOnlyViolation, exHydrated.Code);

            // Live checkpointed ("snapshotted") claim remains eligible for idle reaping
            var snapLease = await rehydrated.Sandbox.SnapshotAsync();
            Assert.Equal("snapshotted", snapLease.State);
            await snapReplica2.LeaseStore.SaveAsync(snapLease with { LastActiveUtc = oldTime });
            Assert.Equal(1, await snapReplica2.ReapIdleAsync());
            Assert.Equal("archived", (await snapReplica2.LeaseStore.LoadAsync("K8sCoder", "t-snap"))!.State);

            // If an orphaned lease's SandboxClaim is already gone (404), a replacement replica marks it terminated instead of deferring forever
            var orphanAcq = await snapReplica1.AcquireAsync("K8sCoder", "t-orphan", profile);
            claims.TryRemove(orphanAcq.Lease.Metadata!["claimName"], out _);
            await snapReplica1.LeaseStore.SaveAsync(orphanAcq.Lease with { LastActiveUtc = oldTime, Metadata = new Dictionary<string, string>(orphanAcq.Lease.Metadata) { ["podName"] = "" } });
            Assert.Equal(1, await snapReplica2.ReapIdleAsync());
            Assert.Equal("terminated", (await snapReplica2.LeaseStore.LoadAsync("K8sCoder", "t-orphan"))!.State);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public async Task KubernetesAgentSandboxProvider_FailedOrCancelledAcquisition_CleansUpOnlyNewlyCreatedClaims()
    {
        var claims = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var deletedClaims = new ConcurrentBag<string>();
        var firstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelClaim = SandboxConventions.ComputeSandboxId("k8s_agent_sandbox", "K8sCoder", "t-cancel").ToLowerInvariant();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        app.MapGet("/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims/{name}", (string name) =>
        {
            if (!claims.ContainsKey(name))
                return Results.NotFound(new { message = "not found" });
            if (string.Equals(name, cancelClaim, StringComparison.Ordinal))
                firstPoll.TrySetResult();
            return Results.Json(new
            {
                apiVersion = "extensions.agents.x-k8s.io/v1beta1",
                kind = "SandboxClaim",
                metadata = new { name, @namespace = "sbx-ns" },
                status = new
                {
                    conditions = new[] { new { type = "Ready", status = "False", reason = "DependenciesNotReady", message = "Too many pods" } }
                }
            });
        });

        app.MapPost("/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims", async (HttpContext ctx) =>
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var name = doc.RootElement.GetProperty("metadata").GetProperty("name").GetString()!;
            claims[name] = true;
            return Results.Json(new { metadata = new { name } }, statusCode: 201);
        });

        app.MapPatch("/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims/{name}", (string name) =>
            Results.Json(new { metadata = new { name } }));

        app.MapDelete("/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims/{name}", (string name) =>
        {
            claims.TryRemove(name, out _);
            deletedClaims.Add(name);
            return Results.Json(new { status = "Success" });
        });

        await app.StartAsync();
        var serverUrl = app.Urls.First();
        try
        {
            var profile = new SandboxProfileEntry("k8s-dev", Egress: "allow_all");
            var binding = new SandboxBindingEntry(
                Backend: "k8s_agent_sandbox",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["k8s-dev"] = profile },
                Options: new Dictionary<string, string>
                {
                    ["namespace"] = "sbx-ns",
                    ["template"] = "warm-tpl",
                    ["wait_timeout_sec"] = "1",
                    ["kube_api_server"] = serverUrl,
                    ["kube_token"] = "k8s-test-token"
                });

            await using var mgr = AgentSandboxManager.TryCreate(binding, null, new InMemoryAgentThreadStore(), null, "k8s-cleanup")!;

            // 1. Timed-out newly created claim is cleaned up automatically and leaves no untracked claim or lease
            var timeoutClaim = SandboxConventions.ComputeSandboxId("k8s_agent_sandbox", "K8sCoder", "t-timeout").ToLowerInvariant();
            var timeoutEx = await Assert.ThrowsAsync<SandboxException>(() => mgr.AcquireAsync("K8sCoder", "t-timeout", profile));
            Assert.Contains("DependenciesNotReady", timeoutEx.Message, StringComparison.Ordinal);
            Assert.Contains(timeoutClaim, deletedClaims);
            Assert.False(claims.ContainsKey(timeoutClaim));
            Assert.Null(await mgr.LeaseStore.LoadAsync("K8sCoder", "t-timeout"));

            // 2. Cancelled newly created claim is cleaned up using a fresh cleanup token
            using var cts = new CancellationTokenSource();
            var cancelTask = mgr.AcquireAsync("K8sCoder", "t-cancel", profile, cts.Token);
            await firstPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelTask);
            Assert.Contains(cancelClaim, deletedClaims);
            Assert.False(claims.ContainsKey(cancelClaim));

            // 3. Pre-existing / adopted claim is NOT deleted when readiness polling times out
            var adoptedClaim = SandboxConventions.ComputeSandboxId("k8s_agent_sandbox", "K8sCoder", "t-adopted").ToLowerInvariant();
            claims[adoptedClaim] = true;
            await Assert.ThrowsAsync<SandboxException>(() => mgr.AcquireAsync("K8sCoder", "t-adopted", profile));
            Assert.DoesNotContain(adoptedClaim, deletedClaims);
            Assert.True(claims.ContainsKey(adoptedClaim));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task KubernetesAgentSandboxProvider_RouterExplicitCreation_Exec404Verification_And_StaleHandleReap()
    {
        var claimPods = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var deletedClaims = new ConcurrentBag<string>();
        var execedPods = new ConcurrentBag<string>();
        int routerPostStatus = 200;
        bool? routerExplicitCreated = false;
        int claimGetStatus = 200;
        bool execTimedOut = false;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        app.MapPost("/sandboxes/claims", async (HttpContext ctx) =>
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var claimName = doc.RootElement.GetProperty("claimName").GetString()!;
            var podName = claimPods.AddOrUpdate(claimName, _ => $"pod-{claimName}-1", (_, prev) => prev.EndsWith("-1", StringComparison.Ordinal) ? $"pod-{claimName}-2" : prev);
            object payload = routerExplicitCreated is { } createdVal
                ? new { sandboxName = claimName, podName, created = createdVal }
                : new { sandboxName = claimName, podName };
            return Results.Json(payload, statusCode: routerPostStatus);
        });

        app.MapGet("/sandboxes/claims/{claimName}", (string claimName) =>
        {
            if (claimGetStatus == 500)
                return Results.StatusCode(500);
            if (!claimPods.TryGetValue(claimName, out var podName))
                return Results.NotFound(new { message = "claim not found" });
            return Results.Json(new { claimName, podName });
        });

        app.MapDelete("/sandboxes/claims/{claimName}", (string claimName) =>
        {
            if (!claimPods.TryRemove(claimName, out _)) return Results.NotFound(new { message = "claim not found" });
            deletedClaims.Add(claimName);
            return Results.Json(new { status = "Success" });
        });

        app.MapPost("/sandboxes/{podName}/exec", (string podName) =>
        {
            execedPods.Add(podName);
            if (!claimPods.Values.Contains(podName, StringComparer.Ordinal))
                return Results.NotFound(new { message = "pod not found" });
            return Results.Json(new { exitCode = 0, stdout = execTimedOut ? "" : Convert.ToBase64String(Encoding.UTF8.GetBytes("fake-tar")), stderr = "", timedOut = execTimedOut });
        });

        await app.StartAsync();
        var routerUrl = app.Urls.First();
        try
        {
            var missingSeedProfile = new SandboxProfileEntry(
                "k8s-fail",
                Egress: "allow_all",
                SeedFiles: [new SandboxSeedFileEntry(SourcePath: "nonexistent-seed-file.txt", DestinationPath: "/workspace/missing.txt")]);
            var okProfile = new SandboxProfileEntry("k8s-ok", Egress: "allow_all");
            var binding = new SandboxBindingEntry(
                Backend: "k8s_agent_sandbox",
                IdleTtlMinutes: 1.0,
                SnapshotOnIdle: true,
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["k8s-fail"] = missingSeedProfile, ["k8s-ok"] = okProfile },
                Options: new Dictionary<string, string>
                {
                    ["namespace"] = "sbx-ns",
                    ["template"] = "warm-tpl",
                    ["api_endpoint"] = routerUrl,
                    ["api_token"] = "router-tok"
                });

            var sharedThreads = new InMemoryAgentThreadStore();
            var sharedFiles = new InMemoryFileStore();
            await using var r1 = AgentSandboxManager.TryCreate(binding, Path.GetTempPath(), sharedThreads, sharedFiles, "r1")!;
            await using var r2 = AgentSandboxManager.TryCreate(binding, Path.GetTempPath(), sharedThreads, sharedFiles, "r2")!;

            // 1. Router adopts an existing claim (created: false, 200) -> later setup failure must NOT delete the claim
            routerPostStatus = 200;
            routerExplicitCreated = false;
            var adoptedId = SandboxConventions.ComputeSandboxId("k8s_agent_sandbox", "K8sCoder", "t-router-adopted").ToLowerInvariant();
            await Assert.ThrowsAsync<SandboxException>(() => r1.AcquireAsync("K8sCoder", "t-router-adopted", missingSeedProfile));
            Assert.DoesNotContain(adoptedId, deletedClaims);

            // 2. Router explicitly creates a claim (201, created: true) even when a stale running lease exists -> setup failure MUST delete it
            routerPostStatus = 201;
            routerExplicitCreated = true;
            var createdId = SandboxConventions.ComputeSandboxId("k8s_agent_sandbox", "K8sCoder", "t-router-created").ToLowerInvariant();
            await r1.LeaseStore.SaveAsync(new SandboxLeaseRef(1, "K8sCoder", "t-router-created", "k8s-fail", "h", "k8s_agent_sandbox", createdId, "old-pod", "running", null, null, null, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            await Assert.ThrowsAsync<SandboxException>(() => r1.AcquireAsync("K8sCoder", "t-router-created", missingSeedProfile));
            Assert.Contains(createdId, deletedClaims);

            // 3. Stale local handle on r1 after r2 reaps and recreates on a new pod -> r1 evicts stale handle and snapshots the replacement pod
            routerPostStatus = 201;
            routerExplicitCreated = true;
            var oldTime = DateTimeOffset.UtcNow.AddMinutes(-10);
            var acq1 = await r1.AcquireAsync("K8sCoder", "t-stale-handle", okProfile);
            var staleClaim = acq1.Lease.Metadata!["claimName"];
            await r1.LeaseStore.SaveAsync(acq1.Lease with { LastActiveUtc = oldTime });
            Assert.Equal(1, await r2.ReapIdleAsync());
            // r2 recreates on a new pod (-2) while r1 still holds stale handle to (-1)
            claimPods[staleClaim] = $"pod-{staleClaim}-1";
            var acq2 = await r2.AcquireAsync("K8sCoder", "t-stale-handle", okProfile);
            Assert.Equal($"pod-{staleClaim}-2", acq2.Lease.Metadata!["podName"]);
            await r2.LeaseStore.SaveAsync(acq2.Lease with { LastActiveUtc = oldTime });
            Assert.Equal(1, await r1.ReapIdleAsync());
            Assert.Contains($"pod-{staleClaim}-2", execedPods);
            Assert.Equal("archived", (await r1.LeaseStore.LoadAsync("K8sCoder", "t-stale-handle"))!.State);

            // 4. Router exec 404 on cached pod: GET claim returns replacement pod -> retries exec and archives; unconfirmed GET error retains claim
            var acqReplace = await r1.AcquireAsync("K8sCoder", "t-pod-replaced", okProfile);
            var replaceClaim = acqReplace.Lease.Metadata!["claimName"];
            claimPods[replaceClaim] = $"pod-{replaceClaim}-replaced";
            await r1.LeaseStore.SaveAsync(acqReplace.Lease with { LastActiveUtc = oldTime });
            claimGetStatus = 500;
            Assert.Equal(0, await r2.ReapIdleAsync());
            Assert.True(claimPods.ContainsKey(replaceClaim));
            claimGetStatus = 200;
            Assert.Equal(1, await r2.ReapIdleAsync());
            Assert.Contains($"pod-{replaceClaim}-replaced", execedPods);
            Assert.Equal("archived", (await r2.LeaseStore.LoadAsync("K8sCoder", "t-pod-replaced"))!.State);

            // 5. Export command creates temp archive and checks tar exit status before base64|tr (never pipes tar directly into tr)
            var exportCmd = CloudSandboxHelpers.BuildExportTarGzCmd("/workspace");
            Assert.Contains("tar -czf \"$_tmp\"", exportCmd, StringComparison.Ordinal);
            Assert.Contains("&& base64 \"$_tmp\" | tr -d '\\n'", exportCmd, StringComparison.Ordinal);
            Assert.DoesNotContain("tar -czf -", exportCmd, StringComparison.Ordinal);

            // 6. With workspace_archive="none", ExecAsync and EndTurnAsync persist LastActiveUtc so a second replica honors idle TTL
            var acqExec = await r1.AcquireAsync("K8sCoder", "t-exec-activity", okProfile);
            await r1.LeaseStore.SaveAsync(acqExec.Lease with { LastActiveUtc = oldTime });
            await acqExec.Sandbox.ExecAsync(new SandboxExecRequest("echo hi"));
            Assert.Equal(0, await r2.ReapIdleAsync());
            Assert.True(claimPods.ContainsKey(acqExec.Lease.Metadata!["claimName"]));

            await r1.LeaseStore.SaveAsync((await r1.LeaseStore.LoadAsync("K8sCoder", "t-exec-activity"))! with { LastActiveUtc = oldTime });
            r1.BeginTurn("K8sCoder", "t-exec-activity");
            await r1.EndTurnAsync("K8sCoder", "t-exec-activity");
            Assert.Equal(0, await r2.ReapIdleAsync());
            Assert.True(claimPods.ContainsKey(acqExec.Lease.Metadata!["claimName"]));

            // 7. Persisted workdir is used even if profile changed/removed; legacy lease without workdir & mismatched ProfileHash retains claim
            var customProfile = new SandboxProfileEntry("k8s-custom", Workdir: "/custom/work", Egress: "allow_all");
            var acqCustom = await r1.AcquireAsync("K8sCoder", "t-workdir", customProfile);
            Assert.Equal("/custom/work", acqCustom.Lease.Metadata!["workdir"]);
            await r1.LeaseStore.SaveAsync(acqCustom.Lease with { LastActiveUtc = oldTime });
            // r2 does not have "k8s-custom" in its binding.Profiles, yet persisted workdir lets r2 snapshot & archive safely
            Assert.Equal(1, await r2.ReapIdleAsync());
            Assert.Equal("archived", (await r2.LeaseStore.LoadAsync("K8sCoder", "t-workdir"))!.State);

            var acqLegacy = await r1.AcquireAsync("K8sCoder", "t-legacy-mismatch", okProfile);
            var legacyMeta = new Dictionary<string, string>(acqLegacy.Lease.Metadata!);
            legacyMeta.Remove("workdir");
            await r1.LeaseStore.SaveAsync(acqLegacy.Lease with { LastActiveUtc = oldTime, ProfileHash = "stale-hash", Metadata = legacyMeta });
            Assert.Equal(0, await r2.ReapIdleAsync());
            Assert.True(claimPods.ContainsKey(acqLegacy.Lease.Metadata!["claimName"]));

            // 8. Direct ExecAsync completing after another replica archived the lease must NOT overwrite "archived" or drop WorkspaceArchiveFileId
            var acqRace = await r1.AcquireAsync("K8sCoder", "t-exec-archived-race", okProfile);
            await r2.LeaseStore.SaveAsync(acqRace.Lease with { State = "archived", WorkspaceArchiveFileId = "arch-123" });
            await acqRace.Sandbox.ExecAsync(new SandboxExecRequest("echo late-exec"));
            var afterRace = await r2.LeaseStore.LoadAsync("K8sCoder", "t-exec-archived-race");
            Assert.NotNull(afterRace);
            Assert.Equal("archived", afterRace!.State);
            Assert.Equal("arch-123", afterRace.WorkspaceArchiveFileId);

            // 9. Local-handle idle reap with snapshot_on_idle must NOT deadlock on a non-reentrant distributed thread lock
            var nonReentrantThreads = new NonReentrantLockThreadStore();
            await using var lockedMgr = AgentSandboxManager.TryCreate(binding, Path.GetTempPath(), nonReentrantThreads, sharedFiles, "r-locked")!;
            var localAcq = await lockedMgr.AcquireAsync("K8sCoder", "t-local-nonreentrant", okProfile);
            await lockedMgr.LeaseStore.SaveAsync(localAcq.Lease with { LastActiveUtc = oldTime });
            using var reapTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Assert.Equal(1, await lockedMgr.ReapIdleAsync(reapTimeout.Token));
            Assert.Equal("archived", (await lockedMgr.LeaseStore.LoadAsync("K8sCoder", "t-local-nonreentrant"))!.State);

            // 10. Router snapshot export reporting timedOut=true with exitCode=0 retains claim instead of archiving partial/empty output
            var acqTimedOut = await r1.AcquireAsync("K8sCoder", "t-router-export-timeout", okProfile);
            var timedOutClaim = acqTimedOut.Lease.Metadata!["claimName"];
            await r1.LeaseStore.SaveAsync(acqTimedOut.Lease with { LastActiveUtc = oldTime });
            execTimedOut = true;
            try
            {
                Assert.Equal(0, await r2.ReapIdleAsync());
                Assert.True(claimPods.ContainsKey(timedOutClaim));
                Assert.Equal("running", (await r2.LeaseStore.LoadAsync("K8sCoder", "t-router-export-timeout"))!.State);
            }
            finally
            {
                execTimedOut = false;
            }
            Assert.Equal(1, await r2.ReapIdleAsync());

            // 11. ExecAsync after SnapshotAsync transitions "snapshotted" lease back to "running" and refreshes LastActiveUtc
            var acqSnapExec = await r1.AcquireAsync("K8sCoder", "t-snap-then-exec", okProfile);
            var snappedLease = await acqSnapExec.Sandbox.SnapshotAsync();
            Assert.Equal("snapshotted", snappedLease.State);
            await r1.LeaseStore.SaveAsync(snappedLease with { LastActiveUtc = oldTime });
            await acqSnapExec.Sandbox.ExecAsync(new SandboxExecRequest("echo mutate-after-snap"));
            var afterSnapExec = await r1.LeaseStore.LoadAsync("K8sCoder", "t-snap-then-exec");
            Assert.NotNull(afterSnapExec);
            Assert.Equal("running", afterSnapExec!.State);
            Assert.True(afterSnapExec.LastActiveUtc > oldTime);
            Assert.Equal(0, await r2.ReapIdleAsync());
            Assert.True(claimPods.ContainsKey(acqSnapExec.Lease.Metadata!["claimName"]));

            // 12. Destroying without a purge deletes the claim and leaves a terminated lease, even if the claim is already gone
            Assert.True(await r1.Provider.DestroyAsync("K8sCoder", "t-snap-then-exec"));
            Assert.Contains(acqSnapExec.Lease.Metadata!["claimName"], deletedClaims);
            Assert.Equal("terminated", (await r2.LeaseStore.LoadAsync("K8sCoder", "t-snap-then-exec"))!.State);
            Assert.True(await r2.Provider.DestroyAsync("K8sCoder", "t-snap-then-exec"));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Destroy_WaitsForOwnershipLock_UnlessThisProcessRunsTheTurn()
    {
        var root = Directory.CreateTempSubdirectory("aorg-destroy-").FullName;
        try
        {
            var profile = new SandboxProfileEntry("dev", Egress: "allow_all");
            var binding = new SandboxBindingEntry("local_dir", root, Profiles: new Dictionary<string, SandboxProfileEntry> { ["dev"] = profile });
            var threads = new NonReentrantLockThreadStore();
            await using var mgr = AgentSandboxManager.TryCreate(binding, root, threads, null)!;
            var sandbox = (await mgr.AcquireAsync("Coder", "t-1", profile)).Sandbox;

            foreach (var destroy in new Func<Task>[] { () => mgr.DestroyAsync("Coder", "t-1"), () => sandbox.DestroyAsync() })
            {
                await mgr.AcquireAsync("Coder", "t-1", profile);
                var otherReplica = await threads.AcquireDistributedLockAsync("Coder", "t-1");
                var pending = destroy();
                await Task.Delay(100);
                Assert.False(pending.IsCompleted);
                Assert.Equal("running", (await mgr.LeaseStore.LoadAsync("Coder", "t-1"))!.State);
                await otherReplica.DisposeAsync();
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("terminated", (await mgr.LeaseStore.LoadAsync("Coder", "t-1"))!.State);
            }

            await mgr.AcquireAsync("Coder", "t-1", profile);
            await using var turnLock = await threads.AcquireDistributedLockAsync("Coder", "t-1");
            mgr.BeginTurn("Coder", "t-1");
            Assert.True(await mgr.DestroyAsync("Coder", "t-1").WaitAsync(TimeSpan.FromSeconds(5)));
            mgr.EndTurn("Coder", "t-1");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class NonReentrantLockThreadStore : IAgentThreadStore
    {
        private readonly InMemoryAgentThreadStore _inner = new();
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
        public string BackendDescription => "non_reentrant_in_memory";
        public Task<JsonElement?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default) => _inner.LoadAsync(agentName, threadKey, ct);
        public Task SaveAsync(string agentName, string threadKey, JsonElement serializedSession, CancellationToken ct = default) => _inner.SaveAsync(agentName, threadKey, serializedSession, ct);
        public Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default) => _inner.DeleteAsync(agentName, threadKey, ct);
        public IReadOnlyList<string> ListThreadKeys(string agentName) => _inner.ListThreadKeys(agentName);
        public async Task<IAsyncDisposable> AcquireDistributedLockAsync(string agentName, string threadKey, CancellationToken ct = default)
        {
            var sem = _locks.GetOrAdd($"{agentName}::{threadKey}", _ => new SemaphoreSlim(1, 1));
            await sem.WaitAsync(ct).ConfigureAwait(false);
            return new SemRelease(sem);
        }
        private sealed class SemRelease(SemaphoreSlim sem) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() { sem.Release(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class HostShellProvider(SandboxProviderContext ctx) : SandboxProviderBase(ctx)
    {
        public override string BackendName => "host_shell";
        public override string BackendDescription => "host_shell";
        private protected override async Task<SandboxAcquireResult> AcquireUnderGateAsync(
            string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct)
        {
            var lease = BuildLease(agentName, threadKey, profile, "h", "host", null, 0, new Dictionary<string, string>());
            await Context.LeaseStore.SaveAsync(lease, ct);
            var sandbox = new HostShellSandbox(this, profile, lease);
            Activate(sandbox);
            return new SandboxAcquireResult(sandbox, lease, true, false);
        }
        internal override Task DestroyBackendAsync(SandboxLeaseRef lease, bool purgeWorkspace, CancellationToken ct) => Task.CompletedTask;
        public override Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class HostShellSandbox(HostShellProvider provider, SandboxProfileEntry profile, SandboxLeaseRef lease)
        : ShellSandbox(provider, profile, [], lease, null)
    {
        public override async Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh", ["-c", request.Command])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            var stderr = proc.StandardError.ReadToEndAsync(ct);
            var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return new SandboxExecResult(proc.ExitCode, stdout, await stderr, 0);
        }
        public override Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default) => Task.FromResult(CurrentLease);
    }

    [Fact]
    public async Task ShellSandbox_FileCommands_RunOnRealPosixShell()
    {
        if (OperatingSystem.IsWindows()) return;

        var root = Directory.CreateTempSubdirectory("aorg-sh ell'-").FullName;
        var workdir = Path.Combine(root, "work");
        Directory.CreateDirectory(workdir);
        await File.WriteAllTextAsync(Path.Combine(root, "secret.txt"), "TOP_SECRET");
        try
        {
            var profile = new SandboxProfileEntry("dev", Workdir: workdir);
            var ctx = new SandboxProviderContext(new SandboxBindingEntry("host_shell"), null,
                new ThreadBackedSandboxLeaseStore(new InMemoryAgentThreadStore()), null, "n1");
            await using var provider = new HostShellProvider(ctx);
            var sandbox = (await provider.AcquireAsync("Coder", "t-1", profile)).Sandbox;

            byte[] mixed = [.. "a\r\n"u8, 0xFF, .. "b"u8];
            await sandbox.WriteFileBytesAsync("sub dir/it's.bin", mixed);
            Assert.True(await sandbox.EditFileAsync("sub dir/it's.bin", "b", "c"));
            Assert.Equal([.. "a\r\n"u8, 0xFF, .. "c"u8], await sandbox.ReadFileBytesAsync("sub dir/it's.bin"));
            Assert.Equal(["sub dir"], (await sandbox.ListFilesAsync()).Select(f => f.Path));
            var listed = Assert.Single(await sandbox.ListFilesAsync("sub dir"));
            Assert.Equal(("sub dir/it's.bin", 5L), (listed.Path, listed.SizeBytes));

            var tooLarge = await Assert.ThrowsAsync<SandboxException>(() => sandbox.ReadFileBytesAsync("sub dir/it's.bin", maxBytes: 4));
            Assert.Contains("exceeds max 4", tooLarge.Message, StringComparison.Ordinal);
            await AssertCodeAsync(SandboxErrorCode.NotFound, () => sandbox.ReadFileBytesAsync("missing"));

            File.CreateSymbolicLink(Path.Combine(workdir, "file-link"), Path.Combine(root, "secret.txt"));
            File.CreateSymbolicLink(Path.Combine(workdir, "dir-link"), root);
            await AssertCodeAsync(SandboxErrorCode.PathJailViolation, () => sandbox.ReadFileBytesAsync("file-link"));
            await AssertCodeAsync(SandboxErrorCode.PathJailViolation, () => sandbox.WriteFileTextAsync("file-link", "x"));
            await AssertCodeAsync(SandboxErrorCode.PathJailViolation, () => sandbox.ReadFileBytesAsync("dir-link/secret.txt"));
            await AssertCodeAsync(SandboxErrorCode.PathJailViolation, () => sandbox.WriteFileTextAsync("dir-link/new.txt", "x"));
            await AssertCodeAsync(SandboxErrorCode.PathJailViolation, () => sandbox.DeleteFileAsync("dir-link/secret.txt"));
            await AssertCodeAsync(SandboxErrorCode.PathJailViolation, () => sandbox.ListFilesAsync("dir-link"));
            Assert.True(await sandbox.DeleteFileAsync("file-link"));
            Assert.True(await sandbox.DeleteFileAsync("dir-link"));
            Assert.Equal("TOP_SECRET", await File.ReadAllTextAsync(Path.Combine(root, "secret.txt")));

            var archive = await sandbox.ExportWorkspaceTarGzAsync();
            Assert.True(await sandbox.DeleteFileAsync("sub dir"));
            Assert.False(await sandbox.DeleteFileAsync("sub dir"));
            await sandbox.ImportWorkspaceTarGzAsync(archive);
            Assert.Equal(5, (await sandbox.ReadFileBytesAsync("sub dir/it's.bin")).Length);
            await AssertCodeAsync(SandboxErrorCode.ProviderError, () => sandbox.ImportWorkspaceTarGzAsync("not a tar"u8.ToArray()));

            Directory.Delete(workdir, recursive: true);
            await AssertCodeAsync(SandboxErrorCode.ProviderError, () => sandbox.ExportWorkspaceTarGzAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        static async Task AssertCodeAsync(SandboxErrorCode code, Func<Task> action)
            => Assert.Equal(code, (await Assert.ThrowsAsync<SandboxException>(action)).Code);
    }

    [Fact]
    public async Task ShellSandbox_Import_LeavesWorkspaceRootMetadataAlone()
    {
        if (OperatingSystem.IsWindows()) return;

        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const UnixFileMode shared = ownerOnly | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        var root = Directory.CreateTempSubdirectory("aorg-import-").FullName;
        try
        {
            var ctx = new SandboxProviderContext(new SandboxBindingEntry("host_shell"), null,
                new ThreadBackedSandboxLeaseStore(new InMemoryAgentThreadStore()), null, "n1");
            await using var provider = new HostShellProvider(ctx);
            async Task<(string Dir, IAgentSandbox Sandbox)> CreateAsync(string name, UnixFileMode mode)
            {
                var dir = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
                File.SetUnixFileMode(dir, mode);
                return (dir, (await provider.AcquireAsync("Coder", name, new SandboxProfileEntry("dev", Workdir: dir))).Sandbox);
            }

            var (source, exporter) = await CreateAsync("source", ownerOnly);
            var emptyArchive = await exporter.ExportWorkspaceTarGzAsync();
            Directory.CreateDirectory(Path.Combine(source, "sub"));
            var script = Path.Combine(source, "sub", "run.sh");
            await File.WriteAllTextAsync(script, "idle-k");
            File.SetUnixFileMode(script, ownerOnly | UnixFileMode.GroupRead);
            var mtime = new DateTime(2020, 9, 13, 12, 26, 40, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(script, mtime);
            var archive = await exporter.ExportWorkspaceTarGzAsync();

            // A root owned by another user, like a Kubernetes emptyDir, rejects any change to its mode or mtime.
            var (target, importer) = await CreateAsync("target", shared);
            await importer.ImportWorkspaceTarGzAsync(emptyArchive);
            Assert.Equal(shared, File.GetUnixFileMode(target));
            await importer.ImportWorkspaceTarGzAsync(archive);
            Assert.Equal(shared, File.GetUnixFileMode(target));
            var restored = Path.Combine(target, "sub", "run.sh");
            Assert.Equal("idle-k", await File.ReadAllTextAsync(restored));
            Assert.Equal(ownerOnly | UnixFileMode.GroupRead, File.GetUnixFileMode(restored));
            Assert.Equal(mtime, File.GetLastWriteTimeUtc(restored));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(TarEntryFormat.Gnu)]
    [InlineData(TarEntryFormat.Ustar)]
    [InlineData(TarEntryFormat.Pax)]
    public void SandboxArchive_WithoutRootEntry_KeepsEveryOtherEntry(TarEntryFormat format)
    {
        byte[] Build(params string[] names)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Fastest))
            using (var writer = new TarWriter(gzip, format))
            {
                if (format == TarEntryFormat.Pax)
                    writer.WriteEntry(new PaxGlobalExtendedAttributesTarEntry([new("comment", "kept")]));
                foreach (var name in names)
                {
                    var type = name.EndsWith('/') ? TarEntryType.Directory : TarEntryType.RegularFile;
                    TarEntry entry = format switch
                    {
                        TarEntryFormat.Gnu => new GnuTarEntry(type, name),
                        TarEntryFormat.Ustar => new UstarTarEntry(type, name),
                        _ => new PaxTarEntry(type, name)
                    };
                    entry.ModificationTime = DateTimeOffset.FromUnixTimeMilliseconds(1_600_000_000_500);
                    if (type == TarEntryType.RegularFile) entry.DataStream = new MemoryStream("abc"u8.ToArray());
                    writer.WriteEntry(entry);
                }
            }
            return output.ToArray();
        }

        static List<string> Members(ReadOnlyMemory<byte> tarGz)
        {
            using var gzip = new GZipStream(new MemoryStream(tarGz.ToArray()), CompressionMode.Decompress);
            using var reader = new TarReader(gzip);
            var members = new List<string>();
            while (reader.GetNextEntry() is { } entry)
            {
                var content = entry.DataStream is null ? "" : new StreamReader(entry.DataStream).ReadToEnd();
                members.Add($"{entry.EntryType}|{entry.Name}|{entry.ModificationTime:O}|{content}");
            }
            return members;
        }

        var archive = Build("./", "./sub/", "./sub/a.txt");
        var expected = Members(archive);
        Assert.Equal(1, expected.RemoveAll(m => m.StartsWith("Directory|./|", StringComparison.Ordinal)));
        var stripped = SandboxArchive.WithoutRootEntry(archive);
        Assert.Equal(expected, Members(stripped));

        byte[] notTar;
        using (var output = new MemoryStream())
        {
            using (var gzip = new GZipStream(output, CompressionLevel.Fastest)) gzip.Write(Enumerable.Repeat((byte)'x', 1024).ToArray());
            notTar = output.ToArray();
        }
        foreach (var untouched in new[] { stripped.ToArray(), Build("sub/", "sub/a.txt"), Build("..data/"), archive[..^12], notTar, "not a tar"u8.ToArray() })
            Assert.Equal(untouched, SandboxArchive.WithoutRootEntry(untouched).ToArray());
    }

    [Fact]
    public async Task KubernetesAgentSandboxProvider_ConfigResolution_Kubeconfig_YamlAndExplicitServer()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-k8s-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            // 1. YAML kubeconfig loaded via official KubernetesClientConfiguration (with context override)
            var yamlPath = Path.Combine(tmp, "kubeconfig.yaml");
            File.WriteAllText(yamlPath, """
                apiVersion: v1
                kind: Config
                current-context: dev-ctx
                clusters:
                - cluster:
                    server: https://dev.k8s.local:6443
                    insecure-skip-tls-verify: true
                  name: dev-cluster
                - name: prod-cluster
                  cluster:
                    server: https://prod.k8s.local:6443
                contexts:
                - context:
                    cluster: dev-cluster
                    user: dev-user
                    namespace: dev-ns
                  name: dev-ctx
                - name: prod-ctx
                  context:
                    cluster: prod-cluster
                    user: prod-user
                    namespace: prod-ns
                users:
                - user:
                    token: yaml-dev-token
                  name: dev-user
                - name: prod-user
                  user:
                    token: yaml-prod-token
                """);

            var devCfg = KubernetesAgentSandboxProvider.BuildClientConfiguration(new Dictionary<string, string>
            {
                ["kubeconfig"] = yamlPath
            });
            Assert.Equal("https://dev.k8s.local:6443", devCfg.Host.TrimEnd('/'));
            Assert.Equal("dev-ns", devCfg.Namespace);
            Assert.True(devCfg.SkipTlsVerify);
            Assert.Equal("yaml-dev-token", devCfg.AccessToken);

            var prodCfg = KubernetesAgentSandboxProvider.BuildClientConfiguration(new Dictionary<string, string>
            {
                ["kubeconfig"] = yamlPath,
                ["kube_context"] = "prod-ctx"
            });
            Assert.Equal("https://prod.k8s.local:6443", prodCfg.Host.TrimEnd('/'));
            Assert.Equal("prod-ns", prodCfg.Namespace);
            Assert.Equal("yaml-prod-token", prodCfg.AccessToken);

            // 2. Explicit kube_api_server + kube_token_file (uses TokenFileAuth for dynamic token rotation)
            var tokFile = Path.Combine(tmp, "sa-token");
            File.WriteAllText(tokFile, "file-token-xyz\n");
            var explicitCfg = KubernetesAgentSandboxProvider.BuildClientConfiguration(new Dictionary<string, string>
            {
                ["kube_api_server"] = "https://custom.k8s.local:6443",
                ["kube_token_file"] = tokFile,
                ["namespace"] = "custom-ns"
            });
            Assert.Equal("https://custom.k8s.local:6443", explicitCfg.Host.TrimEnd('/'));
            Assert.Equal("custom-ns", explicitCfg.Namespace);
            Assert.NotNull(explicitCfg.TokenProvider);
            var authHeader = await explicitCfg.TokenProvider!.GetAuthenticationHeaderAsync(CancellationToken.None);
            Assert.Equal("file-token-xyz", authHeader.Parameter);
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public async Task LocalDir_MissingPosixShell_ReturnsExplicitProviderError_WhileFileToolsStillWork()
    {
        if (OperatingSystem.IsWindows()) return;

        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-nosh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var profile = new SandboxProfileEntry("dev", Egress: "allow_all");
            var binding = new SandboxBindingEntry("local_dir", tmp,
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["dev"] = profile });
            await using var mgr = AgentSandboxManager.TryCreate(binding, tmp, new InMemoryAgentThreadStore(), null)!;
            var localProvider = Assert.IsType<LocalDirSandboxProvider>(mgr.Provider);
            localProvider.PosixShellPath = "/nonexistent/chiseled/bin/sh";

            var acq = await mgr.AcquireAsync("Coder", "t-chiseled", profile);

            // File operations continue working without any shell.
            await acq.Sandbox.WriteFileTextAsync("hello.txt", "world");
            Assert.Equal("world", await acq.Sandbox.ReadFileTextAsync("hello.txt"));
            var files = await acq.Sandbox.ListFilesAsync(".");
            Assert.Contains(files, f => f.Path == "hello.txt");
            Assert.True(await acq.Sandbox.EditFileAsync("hello.txt", "world", "chiseled"));
            Assert.Equal("chiseled", await acq.Sandbox.ReadFileTextAsync("hello.txt"));

            // sandbox_exec fails cleanly with an explicit SandboxException(ProviderError) explaining local-dev only.
            var ex = await Assert.ThrowsAsync<SandboxException>(() => acq.Sandbox.ExecAsync(new SandboxExecRequest("echo hi")));
            Assert.Equal(SandboxErrorCode.ProviderError, ex.Code);
            Assert.Contains("/nonexistent/chiseled/bin/sh", ex.Message);
            Assert.Contains("local development only", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("docker", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("k8s_agent_sandbox", ex.Message, StringComparison.OrdinalIgnoreCase);

            // SandboxAiTools surfaces the clean ERROR (ProviderError) string instead of an uncaught Win32Exception.
            var tools = SandboxAiTools.Build(acq.Sandbox, null, "scope");
            var execTool = Assert.IsAssignableFrom<AIFunction>(tools.First(t => t.Name == "sandbox_exec"));
            var toolResult = await execTool.InvokeAsync(new AIFunctionArguments
            {
                ["command"] = "echo hi",
                ["working_directory"] = null,
                ["timeout_sec"] = null
            });
            Assert.Contains("ERROR (ProviderError):", toolResult?.ToString() ?? "");
            Assert.Contains("local development only", toolResult?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public async Task DockerEngineClient_RemoteTcpHost_And_MtlsHttps_FullLifecycle_And_RemoteReadOnlySeeds()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-dremote-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        var roSeedDir = Path.Combine(tmp, "templates");
        Directory.CreateDirectory(roSeedDir);
        await File.WriteAllTextAsync(Path.Combine(roSeedDir, "policy.txt"), "immutable-policy\n");

        // Build self-signed test CA + server cert (SAN=IP:127.0.0.1) + client cert signed by CA.
        var certDir = Path.Combine(tmp, "certs");
        Directory.CreateDirectory(certDir);
        using var caKey = System.Security.Cryptography.RSA.Create(2048);
        var caReq = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=aorg-test-ca", caKey, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        caReq.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
        caReq.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
            System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyCertSign | System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.CrlSign, true));
        using var caCert = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        using var serverKey = System.Security.Cryptography.RSA.Create(2048);
        var serverReq = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=127.0.0.1", serverKey, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        var san = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        serverReq.CertificateExtensions.Add(san.Build());
        using var serverCertPublic = serverReq.Create(caCert, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), [1, 2, 3, 4]);
        using var serverCert = System.Security.Cryptography.X509Certificates.RSACertificateExtensions.CopyWithPrivateKey(serverCertPublic, serverKey);

        using var clientKey = System.Security.Cryptography.RSA.Create(2048);
        var clientReq = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=aorg-docker-client", clientKey, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var clientCertPublic = clientReq.Create(caCert, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), [5, 6, 7, 8]);
        using var clientCert = System.Security.Cryptography.X509Certificates.RSACertificateExtensions.CopyWithPrivateKey(clientCertPublic, clientKey);

        await File.WriteAllTextAsync(Path.Combine(certDir, "ca.pem"), caCert.ExportCertificatePem());
        await File.WriteAllTextAsync(Path.Combine(certDir, "cert.pem"), clientCert.ExportCertificatePem());
        await File.WriteAllTextAsync(Path.Combine(certDir, "key.pem"), clientKey.ExportPkcs8PrivateKeyPem());

        // Helper to start a mock remote Docker Engine over plain TCP or TLS/mTLS.
        async Task<(TcpListener Listener, Task ServerTask, CancellationTokenSource Cts, int Port,
            ConcurrentBag<JsonDocument> CreatePayloads, ConcurrentBag<List<string>> ExecCmdHistory,
            ConcurrentBag<byte[]> StdinPayloads, ConcurrentBag<bool> ClientCertSeen)> StartMockRemoteDockerAsync(
            System.Security.Cryptography.X509Certificates.X509Certificate2? tlsServerCert, bool requireClientCert)
        {
            var createPayloads = new ConcurrentBag<JsonDocument>();
            var execCmdHistory = new ConcurrentBag<List<string>>();
            var stdinPayloads = new ConcurrentBag<byte[]>();
            var clientCertSeen = new ConcurrentBag<bool>();
            var images = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal) { ["python:3.12-alpine"] = true };
            var containers = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
            var volumes = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
            var deletedVolumes = new ConcurrentBag<string>();
            var networks = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal) { ["custom-remote-net"] = true, ["bridge"] = false };
            var execCmds = new ConcurrentDictionary<string, (List<string> Cmd, bool AttachStdin)>(StringComparer.Ordinal);
            var execExitCodes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
            int execCounter = 0;

            var cts = new CancellationTokenSource();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var task = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    TcpClient tcp;
                    try { tcp = await listener.AcceptTcpClientAsync(cts.Token); }
                    catch { break; }

                    _ = Task.Run(async () =>
                    {
                        using (tcp)
                        await using (var rawStream = tcp.GetStream())
                        {
                            Stream io = rawStream;
                            System.Net.Security.SslStream? ssl = null;
                            try
                            {
                                if (tlsServerCert is not null)
                                {
                                    ssl = new System.Net.Security.SslStream(rawStream, leaveInnerStreamOpen: false,
                                        userCertificateValidationCallback: (_, cert, _, _) => !requireClientCert || cert is not null);
                                    await ssl.AuthenticateAsServerAsync(new System.Net.Security.SslServerAuthenticationOptions
                                    {
                                        ServerCertificate = tlsServerCert,
                                        ClientCertificateRequired = requireClientCert,
                                        CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck
                                    }, cts.Token);
                                    clientCertSeen.Add(ssl.RemoteCertificate is not null);
                                    io = ssl;
                                }

                                var (method, target, headers, body, leftover) = await ReadRawHttpRequestAsync(io, cts.Token);
                                var qIdx = target.IndexOf('?');
                                var path = qIdx >= 0 ? target[..qIdx] : target;
                                if (path.Length > 3 && path.StartsWith("/v", StringComparison.Ordinal) && char.IsDigit(path[2]))
                                {
                                    var nextSlash = path.IndexOf('/', 2);
                                    if (nextSlash > 0) path = path[nextSlash..];
                                }
                                var query = qIdx >= 0 ? target[(qIdx + 1)..] : "";

                                async Task WriteJsonAsync(int status, string json)
                                {
                                    var b = Encoding.UTF8.GetBytes(json);
                                    var h = $"HTTP/1.1 {status} OK\r\nContent-Type: application/json\r\nContent-Length: {b.Length}\r\nConnection: close\r\n\r\n";
                                    await io.WriteAsync(Encoding.ASCII.GetBytes(h));
                                    await io.WriteAsync(b);
                                    await io.FlushAsync();
                                }

                                async Task WriteEmptyAsync(int status)
                                {
                                    var h = $"HTTP/1.1 {status} No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                                    await io.WriteAsync(Encoding.ASCII.GetBytes(h));
                                    await io.FlushAsync();
                                }

                                if (method == "GET" && path.StartsWith("/images/") && path.EndsWith("/json"))
                                {
                                    var img = Uri.UnescapeDataString(path["/images/".Length..^"/json".Length]);
                                    if (images.ContainsKey(img)) await WriteJsonAsync(200, """{"Id":"sha256:remote"}""");
                                    else await WriteJsonAsync(404, """{"message":"No such image"}""");
                                }
                                else if (method == "GET" && path.StartsWith("/containers/") && path.EndsWith("/json"))
                                {
                                    var name = Uri.UnescapeDataString(path["/containers/".Length..^"/json".Length]);
                                    if (containers.TryGetValue(name, out var running))
                                        await WriteJsonAsync(200, $"{{\"Id\":\"{name}\",\"State\":{{\"Running\":{(running ? "true" : "false")}}}}}");
                                    else
                                        await WriteJsonAsync(404, """{"message":"No such container"}""");
                                }
                                else if (method == "POST" && path == "/containers/create")
                                {
                                    var qs = ParseQuery(query);
                                    var name = qs.GetValueOrDefault("name", "c1");
                                    createPayloads.Add(JsonDocument.Parse(body));
                                    containers[name] = false;
                                    await WriteJsonAsync(201, $"{{\"Id\":\"{name}\"}}");
                                }
                                else if (method == "POST" && path.StartsWith("/containers/") && path.EndsWith("/start"))
                                {
                                    var name = Uri.UnescapeDataString(path["/containers/".Length..^"/start".Length]);
                                    containers[name] = true;
                                    await WriteEmptyAsync(204);
                                }
                                else if (method == "DELETE" && path.StartsWith("/containers/"))
                                {
                                    var name = Uri.UnescapeDataString(path["/containers/".Length..]);
                                    containers.TryRemove(name, out _);
                                    await WriteEmptyAsync(204);
                                }
                                else if (method == "GET" && path.StartsWith("/volumes/"))
                                {
                                    var vol = Uri.UnescapeDataString(path["/volumes/".Length..]);
                                    if (volumes.ContainsKey(vol)) await WriteJsonAsync(200, $"{{\"Name\":\"{vol}\"}}");
                                    else await WriteJsonAsync(404, """{"message":"No such volume"}""");
                                }
                                else if (method == "POST" && path == "/volumes/create")
                                {
                                    using var doc = JsonDocument.Parse(body);
                                    var vol = doc.RootElement.GetProperty("Name").GetString()!;
                                    volumes[vol] = true;
                                    await WriteJsonAsync(201, $"{{\"Name\":\"{vol}\"}}");
                                }
                                else if (method == "DELETE" && path.StartsWith("/volumes/"))
                                {
                                    var vol = Uri.UnescapeDataString(path["/volumes/".Length..]);
                                    volumes.TryRemove(vol, out _);
                                    deletedVolumes.Add(vol);
                                    await WriteEmptyAsync(204);
                                }
                                else if (method == "GET" && path.StartsWith("/networks/"))
                                {
                                    var net = Uri.UnescapeDataString(path["/networks/".Length..]);
                                    if (networks.TryGetValue(net, out var isInternal))
                                        await WriteJsonAsync(200, $"{{\"Name\":\"{net}\",\"Internal\":{(isInternal ? "true" : "false")}}}");
                                    else await WriteJsonAsync(404, """{"message":"No such network"}""");
                                }
                                else if (method == "POST" && path.StartsWith("/containers/") && path.EndsWith("/exec"))
                                {
                                    var execId = $"rexec-{Interlocked.Increment(ref execCounter)}";
                                    using var doc = JsonDocument.Parse(body);
                                    var cmd = doc.RootElement.GetProperty("Cmd").EnumerateArray().Select(x => x.GetString()!).ToList();
                                    bool attachStdin = doc.RootElement.TryGetProperty("AttachStdin", out var asi) && asi.GetBoolean();
                                    execCmds[execId] = (cmd, attachStdin);
                                    execCmdHistory.Add(cmd);
                                    await WriteJsonAsync(201, $"{{\"Id\":\"{execId}\"}}");
                                }
                                else if (method == "POST" && path.StartsWith("/exec/") && path.EndsWith("/start"))
                                {
                                    var execId = Uri.UnescapeDataString(path["/exec/".Length..^"/start".Length]);
                                    var (cmd, attachStdin) = execCmds[execId];
                                    var upgradeResp = headers.ContainsKey("Upgrade")
                                        ? "HTTP/1.1 101 UPGRADED\r\nContent-Type: application/vnd.docker.raw-stream\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"
                                        : "HTTP/1.1 200 OK\r\nContent-Type: application/vnd.docker.raw-stream\r\n\r\n";
                                    await io.WriteAsync(Encoding.ASCII.GetBytes(upgradeResp));
                                    await io.FlushAsync();

                                    if (attachStdin)
                                    {
                                        using var inBuf = new MemoryStream();
                                        if (leftover.Length > 0) inBuf.Write(leftover);
                                        var tmpBuf = new byte[4096];
                                        int n;
                                        while ((n = await io.ReadAsync(tmpBuf)) > 0)
                                            inBuf.Write(tmpBuf, 0, n);
                                        stdinPayloads.Add(inBuf.ToArray());
                                        execExitCodes[execId] = 0;
                                    }
                                    else if (cmd.Count >= 3 && cmd[2].Contains("echo remote-ok", StringComparison.Ordinal))
                                    {
                                        await io.WriteAsync(EncodeDockerFrame(1, Encoding.UTF8.GetBytes("remote-ok\n")));
                                        execExitCodes[execId] = 0;
                                    }
                                    else
                                    {
                                        execExitCodes[execId] = 0;
                                    }
                                    await io.FlushAsync();
                                }
                                else if (method == "GET" && path.StartsWith("/exec/") && path.EndsWith("/json"))
                                {
                                    var execId = Uri.UnescapeDataString(path["/exec/".Length..^"/json".Length]);
                                    await WriteJsonAsync(200, $"{{\"Running\":false,\"ExitCode\":{execExitCodes.GetValueOrDefault(execId, 0)}}}");
                                }
                                else
                                {
                                    await WriteJsonAsync(404, $"{{\"message\":\"unhandled {method} {path}\"}}");
                                }
                            }
                            catch { }
                            finally
                            {
                                if (ssl is not null) await ssl.DisposeAsync();
                            }
                        }
                    });
                }
            });
            await Task.CompletedTask;
            return (listener, task, cts, port, createPayloads, execCmdHistory, stdinPayloads, clientCertSeen);
        }

        // 1. Plain remote TCP host: verify no host :ro bind mounts, tar-streamed readonly seed + chmod a-w, docker_network, proxy_host
        var tcpSrv = await StartMockRemoteDockerAsync(tlsServerCert: null, requireClientCert: false);
        try
        {
            var profile = new SandboxProfileEntry(
                Name: "remote-tcp",
                Image: "python:3.12-alpine",
                Egress: "proxy_only",
                AllowedHosts: ["pypi.org"],
                SeedFiles: [new SandboxSeedFileEntry(SourcePath: roSeedDir, DestinationPath: "/workspace/templates", ReadOnly: true)]);
            var binding = new SandboxBindingEntry(
                Backend: "docker",
                SnapshotOnIdle: false,
                WorkspaceArchive: "none",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["remote-tcp"] = profile },
                Options: new Dictionary<string, string>
                {
                    ["docker_host"] = $"tcp://127.0.0.1:{tcpSrv.Port}",
                    ["docker_network"] = "custom-remote-net",
                    ["proxy_host"] = "10.9.8.7",
                });

            await using var mgr = AgentSandboxManager.TryCreate(binding, tmp, new InMemoryAgentThreadStore(), null, "node-remote-tcp")!;
            Assert.Contains($"http://127.0.0.1:{tcpSrv.Port}", mgr.Provider.BackendDescription);

            var acq = await mgr.AcquireAsync("RemoteCoder", "t-tcp", profile);
            // Sandbox container payload (excluding the ephemeral ro-seed helper container)
            var sandboxCreateDoc = Assert.Single(tcpSrv.CreatePayloads, d => d.RootElement.GetProperty("HostConfig").GetProperty("Binds").EnumerateArray().Any(b => b.GetString()!.Contains(":/workspace", StringComparison.Ordinal)));
            var hostCfg = sandboxCreateDoc.RootElement.GetProperty("HostConfig");
            var binds = hostCfg.GetProperty("Binds").EnumerateArray().Select(e => e.GetString()!).ToList();
            // Workspace volume + daemon-side ':ro' named volume for readonly seed dir; NO host path bind mount!
            Assert.Equal(2, binds.Count);
            Assert.DoesNotContain(binds, b => b.Contains(roSeedDir, StringComparison.Ordinal));
            Assert.Contains(binds, b => b.StartsWith("aorg-ro-", StringComparison.Ordinal) && b.EndsWith(":/workspace/templates:ro", StringComparison.Ordinal));
            Assert.Equal("custom-remote-net", hostCfg.GetProperty("NetworkMode").GetString());
            // Explicit proxy_host omits ExtraHosts (host-gateway) and injects proxy_host into HTTP_PROXY
            Assert.True(!hostCfg.TryGetProperty("ExtraHosts", out var eh) || eh.ValueKind == JsonValueKind.Null);
            var envEntries = sandboxCreateDoc.RootElement.GetProperty("Env").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Contains(envEntries, e => e.StartsWith("HTTP_PROXY=", StringComparison.Ordinal) && e.Contains("@10.9.8.7:", StringComparison.Ordinal));

            // Readonly seed volume was populated via tar into helper container
            Assert.Contains(tcpSrv.ExecCmdHistory, c => c.Count >= 2 && c[0] == "tar" && c[1] == "-xzf");
            Assert.NotEmpty(tcpSrv.StdinPayloads);

            // And readonly enforcement blocks writes on the seeded path
            var roEx = await Assert.ThrowsAsync<SandboxException>(() => acq.Sandbox.WriteFileTextAsync("templates/policy.txt", "overwrite"));
            Assert.Equal(SandboxErrorCode.ReadOnlyViolation, roEx.Code);

            var res = await acq.Sandbox.ExecAsync(new SandboxExecRequest("echo remote-ok"));
            Assert.Equal(0, res.ExitCode);
            Assert.Equal("remote-ok\n", res.Stdout);

            await mgr.DestroyAsync("RemoteCoder", "t-tcp", purgeWorkspace: true);

            // Non-internal docker_network ("bridge") under proxy_only without egress_enforced must fail closed!
            var bridgeBinding = new SandboxBindingEntry(
                Backend: "docker",
                SnapshotOnIdle: false,
                WorkspaceArchive: "none",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["remote-tcp"] = new("remote-tcp", Image: "python:3.12-alpine", Egress: "proxy_only") },
                Options: new Dictionary<string, string>
                {
                    ["docker_host"] = $"tcp://127.0.0.1:{tcpSrv.Port}",
                    ["docker_network"] = "bridge",
                });
            await using var bridgeMgr = AgentSandboxManager.TryCreate(bridgeBinding, tmp, new InMemoryAgentThreadStore(), null, "node-bridge")!;
            var bridgeEx = await Assert.ThrowsAsync<SandboxException>(() => bridgeMgr.AcquireAsync("BridgeCoder", "t-br", bridgeBinding.Profiles!["remote-tcp"]));
            Assert.Equal(SandboxErrorCode.ProviderError, bridgeEx.Code);
            Assert.Contains("--internal", bridgeEx.Message);

            // Single-file readonly seed on remote Docker host must fail closed (named volumes require directories)
            var singleFileProfile = new SandboxProfileEntry(
                Name: "ro-file",
                Image: "python:3.12-alpine",
                Egress: "deny_all",
                SeedFiles: [new SandboxSeedFileEntry(SourcePath: Path.Combine(roSeedDir, "policy.txt"), DestinationPath: "/workspace/policy.txt", ReadOnly: true)]);
            var roFileEx = await Assert.ThrowsAsync<SandboxException>(() => mgr.AcquireAsync("RoFileCoder", "t-rofile", singleFileProfile));
            Assert.Equal(SandboxErrorCode.ProviderError, roFileEx.Code);
            Assert.Contains("directory", roFileEx.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            tcpSrv.Cts.Cancel();
            tcpSrv.Listener.Stop();
            try { await tcpSrv.ServerTask; } catch { }
            foreach (var d in tcpSrv.CreatePayloads) d.Dispose();
        }

        // 2. Remote HTTPS + mTLS host (tcp:// + docker_tls_verify=true + docker_cert_path)
        var mtlsSrv = await StartMockRemoteDockerAsync(tlsServerCert: serverCert, requireClientCert: true);
        try
        {
            var profile = new SandboxProfileEntry(Name: "remote-mtls", Image: "python:3.12-alpine", Egress: "deny_all");
            var binding = new SandboxBindingEntry(
                Backend: "docker",
                SnapshotOnIdle: false,
                WorkspaceArchive: "none",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["remote-mtls"] = profile },
                Options: new Dictionary<string, string>
                {
                    ["docker_host"] = $"tcp://127.0.0.1:{mtlsSrv.Port}",
                    ["docker_tls_verify"] = "true",
                    ["docker_cert_path"] = certDir,
                });

            await using var mgr = AgentSandboxManager.TryCreate(binding, tmp, new InMemoryAgentThreadStore(), null, "node-remote-mtls")!;
            Assert.Contains($"https://127.0.0.1:{mtlsSrv.Port}", mgr.Provider.BackendDescription);

            var acq = await mgr.AcquireAsync("MtlsCoder", "t-mtls", profile);
            var res = await acq.Sandbox.ExecAsync(new SandboxExecRequest("echo remote-ok"));
            Assert.Equal(0, res.ExitCode);
            Assert.Equal("remote-ok\n", res.Stdout);
            await acq.Sandbox.WriteFileBytesAsync("tls.txt", Encoding.UTF8.GetBytes("tls-stdin"));
            Assert.Contains(mtlsSrv.StdinPayloads, b => Encoding.UTF8.GetString(b) == "tls-stdin");
            Assert.All(mtlsSrv.ClientCertSeen, seen => Assert.True(seen));
            await mgr.DestroyAsync("MtlsCoder", "t-mtls", purgeWorkspace: true);
        }
        finally
        {
            mtlsSrv.Cts.Cancel();
            mtlsSrv.Listener.Stop();
            try { await mtlsSrv.ServerTask; } catch { }
            foreach (var d in mtlsSrv.CreatePayloads) d.Dispose();
        }

        // 3. One-way TLS (CA-only without client cert) and insecure TLS (docker_tls_verify=false)
        var oneWaySrv = await StartMockRemoteDockerAsync(tlsServerCert: serverCert, requireClientCert: false);
        try
        {
            var profile = new SandboxProfileEntry(Name: "remote-oneway", Image: "python:3.12-alpine", Egress: "deny_all");
            var caOnlyBinding = new SandboxBindingEntry(
                Backend: "docker",
                SnapshotOnIdle: false,
                WorkspaceArchive: "none",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["remote-oneway"] = profile },
                Options: new Dictionary<string, string>
                {
                    ["docker_host"] = $"tcp://127.0.0.1:{oneWaySrv.Port}",
                    ["docker_ca_cert"] = Path.Combine(certDir, "ca.pem"),
                });
            await using (var mgr = AgentSandboxManager.TryCreate(caOnlyBinding, tmp, new InMemoryAgentThreadStore(), null, "node-ca")!)
            {
                var acq = await mgr.AcquireAsync("CaCoder", "t-ca", profile);
                var res = await acq.Sandbox.ExecAsync(new SandboxExecRequest("echo remote-ok"));
                Assert.Equal(0, res.ExitCode);
                await mgr.DestroyAsync("CaCoder", "t-ca", purgeWorkspace: true);
            }

            var noVerifyBinding = new SandboxBindingEntry(
                Backend: "docker",
                SnapshotOnIdle: false,
                WorkspaceArchive: "none",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["remote-oneway"] = profile },
                Options: new Dictionary<string, string>
                {
                    ["docker_host"] = $"https://127.0.0.1:{oneWaySrv.Port}",
                    ["docker_tls_verify"] = "false",
                });
            await using (var mgr = AgentSandboxManager.TryCreate(noVerifyBinding, tmp, new InMemoryAgentThreadStore(), null, "node-noverify")!)
            {
                var acq = await mgr.AcquireAsync("NoVerifyCoder", "t-nv", profile);
                var res = await acq.Sandbox.ExecAsync(new SandboxExecRequest("echo remote-ok"));
                Assert.Equal(0, res.ExitCode);
                await mgr.DestroyAsync("NoVerifyCoder", "t-nv", purgeWorkspace: true);
            }
        }
        finally
        {
            oneWaySrv.Cts.Cancel();
            oneWaySrv.Listener.Stop();
            try { await oneWaySrv.ServerTask; } catch { }
            foreach (var d in oneWaySrv.CreatePayloads) d.Dispose();
        }

        // 4. Fail-fast validation for invalid TLS/SSH config
        var sshEx = Assert.Throws<SandboxException>(() => DockerSandboxProvider.ResolveEndpointUri(
            new Dictionary<string, string> { ["docker_host"] = "ssh://ubuntu@10.0.0.5" }));
        Assert.Equal(SandboxErrorCode.ProviderError, sshEx.Code);
        Assert.Contains("ssh://", sshEx.Message);

        var missingDirEx = Assert.Throws<SandboxException>(() => DockerSandboxProvider.BuildTlsCredentials(
            new Uri("https://docker.internal:2376"),
            new Dictionary<string, string> { ["docker_cert_path"] = Path.Combine(tmp, "does-not-exist") }));
        Assert.Equal(SandboxErrorCode.ProviderError, missingDirEx.Code);

        var unpairedEx = Assert.Throws<SandboxException>(() => DockerSandboxProvider.BuildTlsCredentials(
            new Uri("https://docker.internal:2376"),
            new Dictionary<string, string> { ["docker_client_cert"] = Path.Combine(certDir, "cert.pem") }));
        Assert.Equal(SandboxErrorCode.ProviderError, unpairedEx.Code);

        if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
    }

    [Fact]
    public async Task CloudSandboxEgress_E2B_Daytona_NativeFirewall_ProxyTokens_And_TierErrors()
    {
        var capturedBodies = new ConcurrentQueue<JsonDocument>();
        int nextStatusCode = 200;
        string? nextErrorBody = null;

        var cts = new CancellationTokenSource();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int mockPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var mockUrl = $"http://127.0.0.1:{mockPort}";

        var srvTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient tcp;
                try { tcp = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (tcp)
                    await using (var s = tcp.GetStream())
                    {
                        var (method, target, _, body, _) = await ReadRawHttpRequestAsync(s, cts.Token);
                        if (method == "POST" && target == "/sandbox")
                        {
                            capturedBodies.Enqueue(JsonDocument.Parse(body));
                            var st = Volatile.Read(ref nextStatusCode);
                            var respBody = st >= 400
                                ? (nextErrorBody ?? """{"message":"provider error"}""")
                                : $$"""{"id":"sbx-remote-1","state":"started","toolboxProxyUrl":"{{mockUrl}}/toolbox"}""";
                            var bytes = Encoding.UTF8.GetBytes(respBody);
                            var hdr = $"HTTP/1.1 {st} Status\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                            await s.WriteAsync(Encoding.ASCII.GetBytes(hdr));
                            await s.WriteAsync(bytes);
                        }
                        else if (method == "GET" && target == "/sandbox/sbx-remote-1")
                        {
                            var respBody = $$"""{"id":"sbx-remote-1","state":"started","toolboxProxyUrl":"{{mockUrl}}/toolbox"}""";
                            var bytes = Encoding.UTF8.GetBytes(respBody);
                            var hdr = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                            await s.WriteAsync(Encoding.ASCII.GetBytes(hdr));
                            await s.WriteAsync(bytes);
                        }
                        else if (method == "POST" && target.EndsWith("/process/execute", StringComparison.Ordinal))
                        {
                            var bytes = Encoding.UTF8.GetBytes("""{"exitCode":0,"result":""}""");
                            var hdr = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                            await s.WriteAsync(Encoding.ASCII.GetBytes(hdr));
                            await s.WriteAsync(bytes);
                        }
                        else
                        {
                            var hdr = "HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                            await s.WriteAsync(Encoding.ASCII.GetBytes(hdr));
                        }
                        await s.FlushAsync();
                    }
                });
            }
        });

        try
        {
            // 1. Daytona proxy_only with proxy_host + proxy_port (NO egress_enforced): passes validation, wires networkAllowList + outboundProxyUrl, keeps lease token
            var e2bProxyProfile = new SandboxProfileEntry(
                Name: "e2b-proxy",
                Egress: "proxy_only",
                AllowedHosts: ["example.com"],
                Credentials: [new SandboxCredentialRuleEntry("github", ["api.github.com"], "Authorization", "Bearer", "TEST_E2B_GH_TOKEN")],
                Env: new Dictionary<string, string> { ["TEST_E2B_GH_TOKEN"] = "ghp_secret_should_be_scrubbed" });

            var e2bBinding = new SandboxBindingEntry(
                Backend: "daytona",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["e2b-proxy"] = e2bProxyProfile },
                Options: new Dictionary<string, string>
                {
                    ["api_url"] = mockUrl,
                    ["proxy_host"] = "203.0.113.10",
                    ["proxy_port"] = "0"
                });
            await using (var mgr = AgentSandboxManager.TryCreate(e2bBinding, null, new InMemoryAgentThreadStore(), null, "node-e2b")!)
            {
                await mgr.AcquireAsync("E2bAgent", "t-1", e2bProxyProfile);
                Assert.True(capturedBodies.TryDequeue(out var doc));
                using (doc)
                {
                    Assert.Equal("203.0.113.10/32", doc.RootElement.GetProperty("networkAllowList").GetString());

                    var env = doc.RootElement.GetProperty("env");
                    var httpProxy = env.GetProperty("HTTP_PROXY").GetString()!;
                    Assert.StartsWith("http://aorg:aorg_px_", httpProxy, StringComparison.Ordinal);
                    Assert.Contains("@203.0.113.10:", httpProxy, StringComparison.Ordinal);
                    Assert.Equal(httpProxy, doc.RootElement.GetProperty("outboundProxyUrl").GetString());
                    Assert.StartsWith("http://203.0.113.10:", env.GetProperty("AORG_CRED_GATEWAY_GITHUB").GetString()!, StringComparison.Ordinal);
                    Assert.Contains("203.0.113.10", env.GetProperty("NO_PROXY").GetString()!, StringComparison.Ordinal);
                    Assert.False(env.TryGetProperty("TEST_E2B_GH_TOKEN", out _));
                }
            }

            // 2. TLS proxy_public_url + DNS hostname resolution -> multiple /32 allow list + https:// proxy & gateway URLs with lease token
            var e2bTlsBinding = new SandboxBindingEntry(
                Backend: "daytona",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["e2b-proxy"] = e2bProxyProfile },
                Options: new Dictionary<string, string>
                {
                    ["api_url"] = mockUrl,
                    ["proxy_public_url"] = "https://proxy.example.test"
                });
            await using (var mgr = AgentSandboxManager.TryCreate(e2bTlsBinding, null, new InMemoryAgentThreadStore(), null, "node-e2b-tls")!)
            {
                var remoteProvider = Assert.IsType<DaytonaSandboxProvider>(mgr.Provider);
                remoteProvider.ProxyHostResolver = (_, _) => Task.FromResult(new[]
                {
                    IPAddress.Parse("198.51.100.20"),
                    IPAddress.Parse("198.51.100.10"),
                    IPAddress.Loopback
                });

                await mgr.AcquireAsync("E2bTls", "t-2", e2bProxyProfile);
                Assert.True(capturedBodies.TryDequeue(out var doc));
                using (doc)
                {
                    Assert.Equal("198.51.100.10/32,198.51.100.20/32", doc.RootElement.GetProperty("networkAllowList").GetString());

                    var env = doc.RootElement.GetProperty("env");
                    var httpProxy = env.GetProperty("HTTP_PROXY").GetString()!;
                    Assert.StartsWith("https://aorg:aorg_px_", httpProxy, StringComparison.Ordinal);
                    Assert.EndsWith("@proxy.example.test", httpProxy, StringComparison.Ordinal);
                    Assert.Equal(httpProxy, doc.RootElement.GetProperty("outboundProxyUrl").GetString());
                    Assert.Equal("https://proxy.example.test/_aorg_gateway/github", env.GetProperty("AORG_CRED_GATEWAY_GITHUB").GetString());
                    Assert.Contains("proxy.example.test", env.GetProperty("NO_PROXY").GetString()!, StringComparison.Ordinal);
                }
            }

            // 3. deny_all never injects HTTP_PROXY even when external_proxy_url is set
            var denyProfile = new SandboxProfileEntry(Name: "e2b-deny", Egress: "deny_all");
            var e2bDenyBinding = new SandboxBindingEntry(
                Backend: "daytona",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["e2b-deny"] = denyProfile },
                Options: new Dictionary<string, string>
                {
                    ["api_url"] = mockUrl,
                    ["external_proxy_url"] = "http://203.0.113.99:3128"
                });
            await using (var mgr = AgentSandboxManager.TryCreate(e2bDenyBinding, null, new InMemoryAgentThreadStore(), null, "node-e2b-deny")!)
            {
                await mgr.AcquireAsync("E2bDeny", "t-3", denyProfile);
                Assert.True(capturedBodies.TryDequeue(out var doc));
                using (doc)
                {
                    Assert.True(doc.RootElement.GetProperty("networkBlockAll").GetBoolean());
                    Assert.False(doc.RootElement.GetProperty("env").TryGetProperty("HTTP_PROXY", out _));
                }
            }

            // 4. external_proxy_url paired with proxy_port preserves aorg:<token>@, routes gateway to external_proxy_url, and authenticates against the live SandboxEgressProxy (no 407)
            {
                var freePort = GetFreePort();

                var extBuiltInBinding = new SandboxBindingEntry(
                    Backend: "daytona",
                    Profiles: new Dictionary<string, SandboxProfileEntry> { ["e2b-proxy"] = e2bProxyProfile },
                    Options: new Dictionary<string, string>
                    {
                        ["api_url"] = mockUrl,
                        ["proxy_port"] = freePort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["external_proxy_url"] = $"http://203.0.113.44:{freePort}"
                    });
                await using var mgr = AgentSandboxManager.TryCreate(extBuiltInBinding, null, new InMemoryAgentThreadStore(), null, "node-ext-bi")!;
                await mgr.AcquireAsync("ExtBuiltIn", "t-4", e2bProxyProfile);
                Assert.True(capturedBodies.TryDequeue(out var doc));
                using (doc)
                {
                    var env = doc.RootElement.GetProperty("env");
                    var httpProxy = env.GetProperty("HTTP_PROXY").GetString()!;
                    Assert.StartsWith("http://aorg:aorg_px_", httpProxy, StringComparison.Ordinal);
                    Assert.EndsWith($"@203.0.113.44:{freePort}", httpProxy, StringComparison.Ordinal);
                    Assert.Equal($"http://203.0.113.44:{freePort}/_aorg_gateway/github", env.GetProperty("AORG_CRED_GATEWAY_GITHUB").GetString());

                    // Prove the preserved token authenticates against the live built-in SandboxEgressProxy (403 egress-deny for blocked host, NOT 407 auth failure)
                    var proxyUri = new Uri(httpProxy);
                    using var handler = new SocketsHttpHandler { Proxy = new WebProxy($"http://127.0.0.1:{freePort}") { Credentials = new NetworkCredential("aorg", proxyUri.UserInfo["aorg:".Length..]) }, UseProxy = true };
                    using var proxiedClient = new HttpClient(handler);
                    using var blockedResp = await proxiedClient.GetAsync("http://blocked.invalid/");
                    Assert.Equal(HttpStatusCode.Forbidden, blockedResp.StatusCode);
                }
            }

            // 4b. external_proxy_url with explicit userinfo preserves its own credentials verbatim
            var authExtBinding = new SandboxBindingEntry(
                Backend: "daytona",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["e2b-proxy"] = e2bProxyProfile },
                Options: new Dictionary<string, string>
                {
                    ["api_url"] = mockUrl,
                    ["external_proxy_url"] = "http://corp:secret@203.0.113.66:3128"
                });
            await using (var mgr = AgentSandboxManager.TryCreate(authExtBinding, null, new InMemoryAgentThreadStore(), null, "node-auth-ext")!)
            {
                await mgr.AcquireAsync("AuthExt", "t-4b", e2bProxyProfile);
                Assert.True(capturedBodies.TryDequeue(out var doc));
                using (doc)
                {
                    Assert.Equal("http://corp:secret@203.0.113.66:3128", doc.RootElement.GetProperty("env").GetProperty("HTTP_PROXY").GetString());
                    Assert.Equal("203.0.113.66/32", doc.RootElement.GetProperty("networkAllowList").GetString());
                }
            }

            // 4c. Authenticated external_proxy_url + separate proxy_host with credentials includes both IPs in firewall allow-list
            var dualHostBinding = new SandboxBindingEntry(
                Backend: "daytona",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["e2b-proxy"] = e2bProxyProfile },
                Options: new Dictionary<string, string>
                {
                    ["api_url"] = mockUrl,
                    ["external_proxy_url"] = "http://corp:secret@203.0.113.66:3128",
                    ["proxy_host"] = "198.51.100.88"
                });
            await using (var mgr = AgentSandboxManager.TryCreate(dualHostBinding, null, new InMemoryAgentThreadStore(), null, "node-dual")!)
            {
                await mgr.AcquireAsync("DualHost", "t-4c", e2bProxyProfile);
                Assert.True(capturedBodies.TryDequeue(out var doc));
                using (doc)
                    Assert.Equal("198.51.100.88/32,203.0.113.66/32", doc.RootElement.GetProperty("networkAllowList").GetString());
            }

            // 5. Standalone external_proxy_url (no proxy_host/proxy_port/proxy_public_url) on cloud backend keeps URL verbatim, omits unreachable 127.0.0.1 gateway, scrubs secret
            var standaloneExtBinding = new SandboxBindingEntry(
                Backend: "daytona",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["e2b-proxy"] = e2bProxyProfile },
                Options: new Dictionary<string, string>
                {
                    ["api_url"] = mockUrl,
                    ["external_proxy_url"] = "http://203.0.113.55:3128"
                });
            await using (var mgr = AgentSandboxManager.TryCreate(standaloneExtBinding, null, new InMemoryAgentThreadStore(), null, "node-day-ext")!)
            {
                await mgr.AcquireAsync("DayExt", "t-5", e2bProxyProfile);
                Assert.True(capturedBodies.TryDequeue(out var doc));
                using (doc)
                {
                    var env = doc.RootElement.GetProperty("env");
                    Assert.Equal("http://203.0.113.55:3128", env.GetProperty("HTTP_PROXY").GetString());
                    Assert.False(env.TryGetProperty("AORG_CRED_GATEWAY_GITHUB", out _));
                    Assert.False(env.TryGetProperty("TEST_E2B_GH_TOKEN", out _));
                    Assert.Equal("http://203.0.113.55:3128", doc.RootElement.GetProperty("outboundProxyUrl").GetString());
                    Assert.Equal("203.0.113.55/32", doc.RootElement.GetProperty("networkAllowList").GetString());
                    Assert.False(doc.RootElement.TryGetProperty("networkBlockAll", out _));
                }
            }

            // 6. Daytona deny_all wires networkBlockAll=true; Daytona proxy_only wires outboundProxyUrl (with lease token) + networkAllowList; Tier 1/2 rejection surfaces clear error
            var daytonaDenyBinding = new SandboxBindingEntry(
                Backend: "daytona",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["deny"] = denyProfile },
                Options: new Dictionary<string, string> { ["api_url"] = mockUrl });
            await using (var mgr = AgentSandboxManager.TryCreate(daytonaDenyBinding, null, new InMemoryAgentThreadStore(), null, "node-day-deny")!)
            {
                await mgr.AcquireAsync("DayDeny", "t-6", denyProfile);
                Assert.True(capturedBodies.TryDequeue(out var doc));
                using (doc)
                {
                    Assert.True(doc.RootElement.GetProperty("networkBlockAll").GetBoolean());
                    Assert.False(doc.RootElement.TryGetProperty("networkAllowList", out _));
                    Assert.False(doc.RootElement.TryGetProperty("outboundProxyUrl", out _));
                }
            }

            var daytonaProxyBinding = new SandboxBindingEntry(
                Backend: "daytona",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["e2b-proxy"] = e2bProxyProfile },
                Options: new Dictionary<string, string>
                {
                    ["api_url"] = mockUrl,
                    ["proxy_host"] = "203.0.113.77"
                });
            await using (var mgr = AgentSandboxManager.TryCreate(daytonaProxyBinding, null, new InMemoryAgentThreadStore(), null, "node-day-px")!)
            {
                await mgr.AcquireAsync("DayProxy", "t-7", e2bProxyProfile);
                Assert.True(capturedBodies.TryDequeue(out var doc));
                string? boundOutbound = null;
                using (doc)
                {
                    Assert.Equal("203.0.113.77/32", doc.RootElement.GetProperty("networkAllowList").GetString());
                    boundOutbound = doc.RootElement.GetProperty("outboundProxyUrl").GetString()!;
                    Assert.StartsWith("http://aorg:aorg_px_", boundOutbound, StringComparison.Ordinal);
                    Assert.Contains("@203.0.113.77:", boundOutbound, StringComparison.Ordinal);
                    Assert.False(doc.RootElement.TryGetProperty("networkBlockAll", out _));
                    Assert.False(doc.RootElement.TryGetProperty("domainAllowList", out _));
                }

                // Same-thread reacquisition must keep the existing live lease token active (no 407 revocation)
                var reAcq = await mgr.AcquireAsync("DayProxy", "t-7", e2bProxyProfile);
                Assert.False(reAcq.Created);
                Assert.False(capturedBodies.TryDequeue(out _));
                var boundTok = new Uri(boundOutbound!).UserInfo["aorg:".Length..];
                using (var handler = new SocketsHttpHandler { Proxy = new WebProxy($"http://127.0.0.1:{mgr.EgressProxy!.Port}") { Credentials = new NetworkCredential("aorg", boundTok) }, UseProxy = true })
                using (var proxiedClient = new HttpClient(handler))
                using (var resp = await proxiedClient.GetAsync("http://blocked.invalid/"))
                    Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);

                // Reacquiring with a different profile/network policy or narrower allowed_hosts must fail closed
                var changedProfile = e2bProxyProfile with { Egress = "deny_all" };
                await Assert.ThrowsAsync<SandboxException>(() => mgr.AcquireAsync("DayProxy", "t-7", changedProfile));
                var narrowedProfile = e2bProxyProfile with { AllowedHosts = [] };
                await Assert.ThrowsAsync<SandboxException>(() => mgr.AcquireAsync("DayProxy", "t-7", narrowedProfile));

                // After RevokeActiveIdentity, reacquiring the bound Daytona sandbox must fail closed (not return revoked hooks)
                Assert.True(mgr.Provider.RevokeActiveIdentity("DayProxy", "t-7"));
                await Assert.ThrowsAsync<SandboxException>(() => mgr.AcquireAsync("DayProxy", "t-7", e2bProxyProfile));

                // Simulate Daytona Tier 1/2 rejecting sandbox-level network override
                Volatile.Write(ref nextStatusCode, 403);
                nextErrorBody = """{"message":"Network access is restricted and cannot be overridden at the sandbox level."}""";
                var tierEx = await Assert.ThrowsAsync<SandboxException>(() => mgr.AcquireAsync("DayProxy", "t-7-tier", e2bProxyProfile));
                Assert.Equal(SandboxErrorCode.ProviderError, tierEx.Code);
                Assert.Contains("Network access is restricted and cannot be overridden at the sandbox level.", tierEx.Message);
                Assert.Contains("Tier 3/4", tierEx.Message);
                Assert.DoesNotContain("aorg_px_", tierEx.Message);
                Volatile.Write(ref nextStatusCode, 200);
                nextErrorBody = null;
            }

            // 7. Validation rejects missing or loopback proxy_host for e2b/daytona proxy_only, and keeps aca_sandbox/k8s_agent_sandbox fail-closed
            var noHostE2b = new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_url"] = mockUrl });
            Assert.Throws<SandboxException>(() => CloudSandboxHelpers.ValidateCloudEgressPolicy("e2b", noHostE2b, e2bProxyProfile));

            var loopbackDaytona = new SandboxBindingEntry("daytona", Options: new Dictionary<string, string> { ["proxy_host"] = "127.0.0.1" });
            var lbEx = Assert.Throws<SandboxException>(() => CloudSandboxHelpers.ValidateCloudEgressPolicy("daytona", loopbackDaytona, e2bProxyProfile));
            Assert.Contains("loopback", lbEx.Message, StringComparison.OrdinalIgnoreCase);

            var k8sBinding = new SandboxBindingEntry("k8s_agent_sandbox", Options: new Dictionary<string, string> { ["proxy_host"] = "203.0.113.10" });
            Assert.Throws<SandboxException>(() => CloudSandboxHelpers.ValidateCloudEgressPolicy("k8s_agent_sandbox", k8sBinding, e2bProxyProfile));
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await srvTask; } catch { }
            while (capturedBodies.TryDequeue(out var d)) d.Dispose();
        }
    }

    [Fact]
    public async Task EgressProxy_ProxyHopTls_And_CaTlsIntercept_SniHostValidation_And_SharedCa()
    {
        var auditEvents = new ConcurrentQueue<SandboxAuditEvent>();
        var observedUpstreamHeaders = new ConcurrentQueue<(string Method, string Uri, string? Auth, string Body)>();
        var stubHandler = new StubHttpHandler(async req =>
        {
            var body = req.Content is not null ? await req.Content.ReadAsStringAsync() : "";
            var auth = req.Headers.Authorization?.ToString();
            observedUpstreamHeaders.Enqueue((req.Method.Method, req.RequestUri?.ToString() ?? "", auth, body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"ok:{req.Method}:{req.RequestUri?.AbsolutePath}:{body}", Encoding.UTF8, "text/plain")
            };
        });

        var secretEnv = "AORG_TEST_TLS_MITM_SECRET";
        Environment.SetEnvironmentVariable(secretEnv, "tok_super_secret_tls_42");
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-px-tls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var profile = new SandboxProfileEntry(
                Name: "tls-mitm",
                Egress: "proxy_only",
                AllowedHosts: ["api.upstream.test", "plain.upstream.test"],
                Credentials:
                [
                    new SandboxCredentialRuleEntry("upstream_api", ["api.upstream.test"], "Authorization", "Bearer", secretEnv)
                ]);

            // 1. Proxy-hop TLS + CA-backed CONNECT interception (credentials mode) with nested TLS-in-TLS
            await using var proxy = new SandboxEgressProxy(
                IPAddress.Loopback,
                port: 0,
                onAudit: ev => auditEvents.Enqueue(ev),
                upstreamHandler: stubHandler,
                proxyTls: true,
                tlsIntercept: ProxyTlsInterceptMode.Credentials);

            Assert.True(proxy.ProxyTlsEnabled);
            Assert.Equal(ProxyTlsInterceptMode.Credentials, proxy.TlsInterceptMode);
            Assert.False(string.IsNullOrWhiteSpace(proxy.CaCertificatePem));

            var token = proxy.RegisterLease("TlsAgent", "t-tls", profile);
            Assert.StartsWith("https://aorg:", proxy.BuildProxyUrl(token, "127.0.0.1"), StringComparison.Ordinal);
            Assert.StartsWith("https://127.0.0.1:", proxy.BuildGatewayUrl("upstream_api", "127.0.0.1"), StringComparison.Ordinal);

            using var caCert = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(proxy.CaCertificatePem!);
            bool ValidateWithProxyCa(System.Security.Cryptography.X509Certificates.X509Certificate? cert)
            {
                if (cert is null) return false;
                using var cert2 = new System.Security.Cryptography.X509Certificates.X509Certificate2(cert);
                using var chain = new System.Security.Cryptography.X509Certificates.X509Chain();
                chain.ChainPolicy.TrustMode = System.Security.Cryptography.X509Certificates.X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(caCert);
                chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
                return chain.Build(cert2);
            }

            // 1a. Proxy-hop TLS: HTTPS Credential Gateway request verified strictly against proxy CA
            using (var gwHandler = new SocketsHttpHandler
            {
                SslOptions = { RemoteCertificateValidationCallback = (_, cert, _, _) => ValidateWithProxyCa(cert) }
            })
            using (var gwClient = new HttpClient(gwHandler))
            using (var gwReq = new HttpRequestMessage(HttpMethod.Get, proxy.BuildGatewayUrl("upstream_api", "127.0.0.1") + "/v1/me"))
            {
                gwReq.Headers.TryAddWithoutValidation("X-Aorg-Proxy-Token", token);
                using var gwResp = await gwClient.SendAsync(gwReq);
                Assert.Equal(HttpStatusCode.OK, gwResp.StatusCode);
                Assert.Equal("ok:GET:/v1/me:", await gwResp.Content.ReadAsStringAsync());
                Assert.True(observedUpstreamHeaders.TryDequeue(out var up));
                Assert.Equal("https://api.upstream.test/v1/me", up.Uri);
                Assert.Equal("Bearer tok_super_secret_tls_42", up.Auth);
            }

            // 1b. Nested TLS-in-TLS: HTTPS proxy -> CONNECT api.upstream.test:443 -> inner TLS -> chunked POST -> transparent credential injection
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"aorg:{token}"));
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, proxy.Port);
                await using var outerSsl = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, cert, _, _) => ValidateWithProxyCa(cert));
                await outerSsl.AuthenticateAsClientAsync("127.0.0.1");

                var connectHead = $"CONNECT api.upstream.test:443 HTTP/1.1\r\nHost: api.upstream.test:443\r\nProxy-Authorization: Basic {basic}\r\n\r\n";
                await outerSsl.WriteAsync(Encoding.ASCII.GetBytes(connectHead));
                await outerSsl.FlushAsync();

                var respBuf = new byte[512];
                var readN = await outerSsl.ReadAsync(respBuf);
                Assert.StartsWith("HTTP/1.1 200", Encoding.ASCII.GetString(respBuf, 0, readN));

                await using var innerSsl = new System.Net.Security.SslStream(outerSsl, true, (_, cert, _, _) => ValidateWithProxyCa(cert));
                await innerSsl.AuthenticateAsClientAsync("api.upstream.test");

                var innerReq = "POST /v1/chunked HTTP/1.1\r\nHost: api.upstream.test\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n6\r\n-world\r\n0\r\n\r\n";
                await innerSsl.WriteAsync(Encoding.ASCII.GetBytes(innerReq));
                await innerSsl.FlushAsync();

                using var ms = new MemoryStream();
                await innerSsl.CopyToAsync(ms);
                var rawResp = Encoding.UTF8.GetString(ms.ToArray());
                Assert.StartsWith("HTTP/1.1 200", rawResp);
                Assert.Contains("ok:POST:/v1/chunked:hello-world", rawResp);

                Assert.True(observedUpstreamHeaders.TryDequeue(out var up));
                Assert.Equal("https://api.upstream.test/v1/chunked", up.Uri);
                Assert.Equal("Bearer tok_super_secret_tls_42", up.Auth);
                Assert.Equal("hello-world", up.Body);
                Assert.Contains(auditEvents, e => e.Kind == "egress_allow"
                    && e.Attributes?.GetValueOrDefault("tls_intercept") == "true"
                    && e.Attributes?.GetValueOrDefault("credential") == "upstream_api");
            }

            // 1c. SNI mismatch inside intercepted CONNECT must fail TLS handshake and emit egress_deny
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, proxy.Port);
                await using var outerSsl = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, cert, _, _) => ValidateWithProxyCa(cert));
                await outerSsl.AuthenticateAsClientAsync("127.0.0.1");
                var connectHead = $"CONNECT api.upstream.test:443 HTTP/1.1\r\nHost: api.upstream.test:443\r\nProxy-Authorization: Basic {basic}\r\n\r\n";
                await outerSsl.WriteAsync(Encoding.ASCII.GetBytes(connectHead));
                await outerSsl.FlushAsync();
                var respBuf = new byte[512];
                _ = await outerSsl.ReadAsync(respBuf);

                await using var innerSsl = new System.Net.Security.SslStream(outerSsl, true, (_, _, _, _) => true);
                await Assert.ThrowsAnyAsync<Exception>(() => innerSsl.AuthenticateAsClientAsync("evil.attacker.test"));
                Assert.Contains(auditEvents, e => e.Kind == "egress_deny" && e.Summary.Contains("SNI mismatch", StringComparison.OrdinalIgnoreCase));
            }

            // 1d. Host header mismatch inside intercepted CONNECT must return 403 and emit egress_deny
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, proxy.Port);
                await using var outerSsl = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, cert, _, _) => ValidateWithProxyCa(cert));
                await outerSsl.AuthenticateAsClientAsync("127.0.0.1");
                var connectHead = $"CONNECT api.upstream.test:443 HTTP/1.1\r\nHost: api.upstream.test:443\r\nProxy-Authorization: Basic {basic}\r\n\r\n";
                await outerSsl.WriteAsync(Encoding.ASCII.GetBytes(connectHead));
                await outerSsl.FlushAsync();
                var respBuf = new byte[512];
                _ = await outerSsl.ReadAsync(respBuf);

                await using var innerSsl = new System.Net.Security.SslStream(outerSsl, true, (_, cert, _, _) => ValidateWithProxyCa(cert));
                await innerSsl.AuthenticateAsClientAsync("api.upstream.test");
                await innerSsl.WriteAsync(Encoding.ASCII.GetBytes("GET /steal HTTP/1.1\r\nHost: evil.attacker.test\r\n\r\n"));
                await innerSsl.FlushAsync();
                using var ms = new MemoryStream();
                await innerSsl.CopyToAsync(ms);
                var rawResp = Encoding.UTF8.GetString(ms.ToArray());
                Assert.StartsWith("HTTP/1.1 403", rawResp);
                Assert.Contains(auditEvents, e => e.Kind == "egress_deny" && e.Summary.Contains("Host header mismatch", StringComparison.OrdinalIgnoreCase));
            }

            // 1e. Plaintext http:// downgrade and port mismatch inside intercepted HTTPS CONNECT must return 403
            foreach (var badInnerReq in new[]
            {
                "GET http://api.upstream.test/v1/downgrade HTTP/1.1\r\nHost: api.upstream.test\r\n\r\n",
                "GET https://api.upstream.test:8443/v1/port HTTP/1.1\r\nHost: api.upstream.test\r\n\r\n",
                "GET /v1/hostport HTTP/1.1\r\nHost: api.upstream.test:8443\r\n\r\n"
            })
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, proxy.Port);
                await using var outerSsl = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, cert, _, _) => ValidateWithProxyCa(cert));
                await outerSsl.AuthenticateAsClientAsync("127.0.0.1");
                var connectHead = $"CONNECT api.upstream.test:443 HTTP/1.1\r\nHost: api.upstream.test:443\r\nProxy-Authorization: Basic {basic}\r\n\r\n";
                await outerSsl.WriteAsync(Encoding.ASCII.GetBytes(connectHead));
                await outerSsl.FlushAsync();
                _ = await outerSsl.ReadAsync(new byte[512]);

                await using var innerSsl = new System.Net.Security.SslStream(outerSsl, true, (_, cert, _, _) => ValidateWithProxyCa(cert));
                await innerSsl.AuthenticateAsClientAsync("api.upstream.test");
                await innerSsl.WriteAsync(Encoding.ASCII.GetBytes(badInnerReq));
                await innerSsl.FlushAsync();
                using var ms = new MemoryStream();
                await innerSsl.CopyToAsync(ms);
                Assert.StartsWith("HTTP/1.1 403", Encoding.UTF8.GetString(ms.ToArray()));
            }

            // 1f. SAN/config injection authority rejected at CONNECT parsing, and unauthenticated Expect: 100-continue gets 407 without 100 Continue
            Assert.False(SandboxEgressProxy.TryParseConnectAuthority("a.com,DNS:victim.com:443", out _, out _));
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, proxy.Port);
                await using var outerSsl = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, cert, _, _) => ValidateWithProxyCa(cert));
                await outerSsl.AuthenticateAsClientAsync("127.0.0.1");
                await outerSsl.WriteAsync(Encoding.ASCII.GetBytes("POST http://api.upstream.test/upload HTTP/1.1\r\nHost: api.upstream.test\r\nExpect: 100-continue\r\nContent-Length: 5\r\n\r\n"));
                await outerSsl.FlushAsync();
                using var ms = new MemoryStream();
                await outerSsl.CopyToAsync(ms);
                var rawResp = Encoding.UTF8.GetString(ms.ToArray());
                Assert.StartsWith("HTTP/1.1 407", rawResp);
                Assert.DoesNotContain("100 Continue", rawResp, StringComparison.OrdinalIgnoreCase);
            }

            // 1g. proxy_public_url must not inject unauthenticated HTTP_PROXY into allow_all non-credentialed profiles; aca_sandbox + proxy_tls fails closed
            var allowAllProfile = new SandboxProfileEntry("open", Egress: "allow_all");
            var pubUrlBinding = new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["proxy_public_url"] = "https://proxy.example.test" });
            Assert.Null(CloudSandboxHelpers.ResolveEffectiveExternalProxyUrl(pubUrlBinding, allowAllProfile, hooks: null));

            var acaTlsBinding = new SandboxBindingEntry("aca_sandbox",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["tls-mitm"] = profile },
                Options: new Dictionary<string, string>
                {
                    ["endpoint"] = "http://127.0.0.1:9",
                    ["egress_enforced"] = "true",
                    ["proxy_tls"] = "true"
                });
            await using (var acaTlsMgr = AgentSandboxManager.TryCreate(acaTlsBinding, tmp, new InMemoryAgentThreadStore(), null, "node-aca-tls")!)
            {
                var acaEx = await Assert.ThrowsAsync<SandboxException>(() => acaTlsMgr.AcquireAsync("AcaTls", "t-aca-tls", profile));
                Assert.Equal(SandboxErrorCode.ProviderError, acaEx.Code);
                Assert.Contains("aca_sandbox", acaEx.Message, StringComparison.OrdinalIgnoreCase);
            }

            // 1h. Non-CA cert (missing BasicConstraints) rejected by LoadFromPemFiles
            using (var leafKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256))
            {
                var leafReq = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Not A CA", leafKey, System.Security.Cryptography.HashAlgorithmName.SHA256);
                using var nonCa = leafReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
                var nonCaCertPath = Path.Combine(tmp, "non-ca.pem");
                var nonCaKeyPath = Path.Combine(tmp, "non-ca-key.pem");
                await File.WriteAllTextAsync(nonCaCertPath, nonCa.ExportCertificatePem());
                await File.WriteAllTextAsync(nonCaKeyPath, leafKey.ExportPkcs8PrivateKeyPem());
                Assert.Throws<SandboxException>(() => ProxyCertificateAuthority.LoadFromPemFiles(nonCaCertPath, nonCaKeyPath));
            }

            // 1i. RSA shared CA with NotBefore == UtcNow (not backdated) can still mint ECDSA leaf certs cleanly
            using (var rsaCaKey = System.Security.Cryptography.RSA.Create(2048))
            {
                var rsaCaReq = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                    "CN=RSA Shared Egress CA", rsaCaKey, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
                rsaCaReq.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, true, 0, true));
                rsaCaReq.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
                    System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyCertSign | System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.CrlSign, true));
                var nowUtc = DateTimeOffset.UtcNow;
                using var rsaCaCert = rsaCaReq.CreateSelfSigned(nowUtc, nowUtc.AddDays(5));
                var rsaCertPath = Path.Combine(tmp, "rsa-ca.pem");
                var rsaKeyPath = Path.Combine(tmp, "rsa-ca-key.pem");
                await File.WriteAllTextAsync(rsaCertPath, rsaCaCert.ExportCertificatePem());
                await File.WriteAllTextAsync(rsaKeyPath, rsaCaKey.ExportPkcs8PrivateKeyPem());
                using var rsaCa = ProxyCertificateAuthority.LoadFromPemFiles(rsaCertPath, rsaKeyPath);
                using var leaf = rsaCa.GetOrCreateServerCertificate("api.rsa-test.example");
                Assert.True(leaf.HasPrivateKey);
                Assert.True(leaf.NotBefore.ToUniversalTime() >= rsaCaCert.NotBefore.ToUniversalTime().AddSeconds(-1));
            }

            // 2. Shared pre-provisioned CA loaded via proxy_ca_cert + proxy_ca_key across two AgentSandboxManagers, and unpaired config fails closed
            using var sharedKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var caReq = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                "CN=Shared Org Egress CA", sharedKey, System.Security.Cryptography.HashAlgorithmName.SHA256);
            caReq.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, true, 0, true));
            caReq.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
                System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyCertSign | System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.CrlSign, true));
            using var sharedCaCert = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(5));
            var caCertPath = Path.Combine(tmp, "shared-ca.pem");
            var caKeyPath = Path.Combine(tmp, "shared-ca-key.pem");
            await File.WriteAllTextAsync(caCertPath, sharedCaCert.ExportCertificatePem());
            await File.WriteAllTextAsync(caKeyPath, sharedKey.ExportPkcs8PrivateKeyPem());

            var sharedBinding = new SandboxBindingEntry(
                Backend: "local_dir",
                RootDir: tmp,
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["tls-mitm"] = profile },
                Options: new Dictionary<string, string>
                {
                    ["trust_local_exec"] = "true",
                    ["proxy_tls"] = "true",
                    ["proxy_tls_intercept"] = "credentials",
                    ["proxy_ca_cert"] = caCertPath,
                    ["proxy_ca_key"] = caKeyPath
                });
            await using var mgr1 = AgentSandboxManager.TryCreate(sharedBinding, tmp, new InMemoryAgentThreadStore(), null, "node-1")!;
            await using var mgr2 = AgentSandboxManager.TryCreate(sharedBinding, tmp, new InMemoryAgentThreadStore(), null, "node-2")!;
            await mgr1.AcquireAsync("A", "t1", profile);
            await mgr2.AcquireAsync("A", "t2", profile);
            Assert.NotNull(mgr1.EgressProxy?.CaCertificatePem);
            Assert.Equal(mgr1.EgressProxy!.CaCertificatePem, mgr2.EgressProxy!.CaCertificatePem);

            var unpairedBinding = new SandboxBindingEntry(
                Backend: "local_dir",
                RootDir: tmp,
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["tls-mitm"] = profile },
                Options: new Dictionary<string, string>
                {
                    ["trust_local_exec"] = "true",
                    ["proxy_tls"] = "true",
                    ["proxy_ca_cert"] = caCertPath
                });
            await using var badMgr = AgentSandboxManager.TryCreate(unpairedBinding, tmp, new InMemoryAgentThreadStore(), null, "node-bad")!;
            var badEx = await Assert.ThrowsAsync<SandboxException>(() => badMgr.AcquireAsync("A", "t-bad", profile));
            Assert.Equal(SandboxErrorCode.ProviderError, badEx.Code);
            Assert.Contains("proxy_ca_key", badEx.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretEnv, null);
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }

    private static async Task<(string Method, string Target, Dictionary<string, string> Headers, string Body, byte[] Leftover)> ReadRawHttpRequestAsync(Stream stream, CancellationToken ct)
    {
        var buf = new List<byte>(1024);
        var chunk = new byte[1024];
        int headerEnd = -1;
        int sepLen = 0;
        while (headerEnd < 0)
        {
            int n = await stream.ReadAsync(chunk, ct);
            if (n == 0) throw new EndOfStreamException();
            int prev = buf.Count;
            for (int i = 0; i < n; i++) buf.Add(chunk[i]);
            for (int i = Math.Max(0, prev - 3); i < buf.Count; i++)
            {
                if (i + 3 < buf.Count && buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                {
                    headerEnd = i;
                    sepLen = 4;
                    break;
                }
                if (i + 2 < buf.Count && buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\n')
                {
                    headerEnd = i;
                    sepLen = 3;
                    break;
                }
                if (i + 2 < buf.Count && buf[i] == '\n' && buf[i + 1] == '\r' && buf[i + 2] == '\n')
                {
                    headerEnd = i;
                    sepLen = 3;
                    break;
                }
                if (i + 1 < buf.Count && buf[i] == '\n' && buf[i + 1] == '\n')
                {
                    headerEnd = i;
                    sepLen = 2;
                    break;
                }
            }
        }
        var hdrBytes = new byte[headerEnd];
        buf.CopyTo(0, hdrBytes, 0, headerEnd);
        var lines = Encoding.ASCII.GetString(hdrBytes).Replace("\r\n", "\n").Split('\n');
        var reqLine = lines[0].Split(' ', 3);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            var c = lines[i].IndexOf(':');
            if (c > 0) headers[lines[i][..c].Trim()] = lines[i][(c + 1)..].Trim();
        }
        int bodyStart = headerEnd + sepLen;
        if (headers.TryGetValue("Transfer-Encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            using var decoded = new MemoryStream();
            int pos = bodyStart;
            async Task EnsureBytesAsync(int needed)
            {
                while (buf.Count - pos < needed)
                {
                    int n = await stream.ReadAsync(chunk, ct);
                    if (n == 0) throw new EndOfStreamException();
                    for (int i = 0; i < n; i++) buf.Add(chunk[i]);
                }
            }
            while (true)
            {
                int lf;
                while (true)
                {
                    lf = buf.FindIndex(pos, b => b == (byte)'\n');
                    if (lf >= 0) break;
                    int n = await stream.ReadAsync(chunk, ct);
                    if (n == 0) throw new EndOfStreamException();
                    for (int i = 0; i < n; i++) buf.Add(chunk[i]);
                }
                var lineBytes = new byte[lf - pos];
                buf.CopyTo(pos, lineBytes, 0, lineBytes.Length);
                var sizeHex = Encoding.ASCII.GetString(lineBytes).Trim();
                pos = lf + 1;
                if (sizeHex.Length == 0) continue;
                int sz = int.Parse(sizeHex, System.Globalization.NumberStyles.HexNumber);
                if (sz == 0)
                {
                    // consume trailing CRLF
                    if (pos < buf.Count && buf[pos] == '\r') pos++;
                    if (pos < buf.Count && buf[pos] == '\n') pos++;
                    break;
                }
                await EnsureBytesAsync(sz + 2);
                var data = new byte[sz];
                buf.CopyTo(pos, data, 0, sz);
                decoded.Write(data);
                pos += sz;
                if (pos < buf.Count && buf[pos] == '\r') pos++;
                if (pos < buf.Count && buf[pos] == '\n') pos++;
            }
            int leftoverLenChunked = Math.Max(0, buf.Count - pos);
            var leftoverChunked = new byte[leftoverLenChunked];
            if (leftoverLenChunked > 0) buf.CopyTo(pos, leftoverChunked, 0, leftoverLenChunked);
            return (reqLine[0], reqLine[1], headers, Encoding.UTF8.GetString(decoded.ToArray()), leftoverChunked);
        }

        int contentLen = headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var parsed) ? parsed : 0;
        while (buf.Count - bodyStart < contentLen)
        {
            int n = await stream.ReadAsync(chunk, ct);
            if (n == 0) break;
            for (int i = 0; i < n; i++) buf.Add(chunk[i]);
        }
        var bodyBytes = new byte[contentLen];
        if (contentLen > 0) buf.CopyTo(bodyStart, bodyBytes, 0, contentLen);
        int leftoverStart = bodyStart + contentLen;
        int leftoverLen = Math.Max(0, buf.Count - leftoverStart);
        var leftover = new byte[leftoverLen];
        if (leftoverLen > 0) buf.CopyTo(leftoverStart, leftover, 0, leftoverLen);
        return (reqLine[0], reqLine[1], headers, Encoding.UTF8.GetString(bodyBytes), leftover);
    }

    [Fact]
    public async Task Daytona_NativeApi_CreatePollExecDeleteSnapshot_ZshSafeSh_Workdir_And_ReadOnlySeeds()
    {
        var requests = new ConcurrentQueue<(string Method, string Target, string Body)>();
        var execBodies = new ConcurrentQueue<JsonDocument>();
        int pollCount = 0;
        var cts = new CancellationTokenSource();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var baseUrl = $"http://127.0.0.1:{port}";

        var srvTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient tcp;
                try { tcp = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (tcp)
                    await using (var s = tcp.GetStream())
                    {
                        var (method, target, _, body, _) = await ReadRawHttpRequestAsync(s, cts.Token);
                        requests.Enqueue((method, target, body));
                        string respBody;
                        int status = 200;

                        if (method == "POST" && target == "/sandbox")
                        {
                            respBody = """{"id":"daytona-sbx-42","state":"creating"}""";
                        }
                        else if (method == "GET" && target == "/sandbox/daytona-sbx-42")
                        {
                            int n = Interlocked.Increment(ref pollCount);
                            respBody = n < 2
                                ? """{"id":"daytona-sbx-42","state":"starting"}"""
                                : """{"id":"daytona-sbx-42","state":"started"}""";
                        }
                        else if (method == "GET" && target == "/sandbox/daytona-sbx-42/toolbox-proxy-url")
                        {
                            respBody = $$"""{"url":"{{baseUrl}}/toolbox"}""";
                        }
                        else if (method == "POST" && target == "/toolbox/daytona-sbx-42/process/execute")
                        {
                            var doc = JsonDocument.Parse(body);
                            execBodies.Enqueue(doc);
                            var cmd = doc.RootElement.GetProperty("command").GetString() ?? "";
                            if (cmd.Contains("wc -c", StringComparison.Ordinal) && cmd.Contains("printf", StringComparison.Ordinal))
                                respBody = """{"exitCode":0,"result":"f\t12\treadme.txt\nf\t5\tsecret.ro\n"}""";
                            else if (cmd.Contains("echo hello-daytona", StringComparison.Ordinal))
                                respBody = """{"exitCode":0,"result":"hello-daytona\n"}""";
                            else
                                respBody = """{"exitCode":0,"result":""}""";
                        }
                        else if (method == "POST" && target == "/sandbox/daytona-sbx-42/snapshot")
                        {
                            respBody = """{"snapshotId":"snap-daytona-99"}""";
                        }
                        else if (method == "DELETE" && target == "/sandbox/daytona-sbx-42")
                        {
                            respBody = """{}""";
                        }
                        else
                        {
                            status = 404;
                            respBody = """{"message":"not found"}""";
                        }

                        var bytes = Encoding.UTF8.GetBytes(respBody);
                        var hdr = $"HTTP/1.1 {status} Status\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                        await s.WriteAsync(Encoding.ASCII.GetBytes(hdr));
                        await s.WriteAsync(bytes);
                        await s.FlushAsync();
                    }
                });
            }
        });

        var tempSeedDir = Path.Combine(Path.GetTempPath(), $"aorg-daytona-seed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempSeedDir);
        var roSeedPath = Path.Combine(tempSeedDir, "secret.ro");
        await File.WriteAllTextAsync(roSeedPath, "readonly-data");

        try
        {
            var profile = new SandboxProfileEntry(
                Name: "dev",
                Image: "python:3.12-slim",
                Workdir: "/workspace",
                Egress: "allow_all",
                SeedFiles: [new SandboxSeedFileEntry(SourcePath: roSeedPath, DestinationPath: "secret.ro", ReadOnly: true)]);
            var binding = new SandboxBindingEntry(
                Backend: "daytona",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["dev"] = profile },
                Options: new Dictionary<string, string>
                {
                    ["api_url"] = baseUrl,
                    ["api_key"] = "day-test-key",
                    ["target"] = "us"
                });

            await using var mgr = AgentSandboxManager.TryCreate(binding, tempSeedDir, new InMemoryAgentThreadStore(), null, "node-day-1")!;
            Assert.IsType<DaytonaSandboxProvider>(mgr.Provider);

            var acq = await mgr.AcquireAsync("Worker", "th-1", profile);
            Assert.True(acq.Created);
            Assert.Equal("daytona-sbx-42", acq.Lease.SandboxId);
            Assert.True(pollCount >= 2);

            // Verify native POST /sandbox payload (buildInfo.dockerfileContent, labels, target, env)
            var createReq = requests.First(r => r.Method == "POST" && r.Target == "/sandbox");
            using (var createDoc = JsonDocument.Parse(createReq.Body))
            {
                var root = createDoc.RootElement;
                Assert.Equal("us", root.GetProperty("target").GetString());
                var dockerfile = root.GetProperty("buildInfo").GetProperty("dockerfileContent").GetString()!;
                Assert.Contains("FROM python:3.12-slim", dockerfile, StringComparison.Ordinal);
                Assert.Contains("WORKDIR /workspace", dockerfile, StringComparison.Ordinal);
                Assert.Equal(SandboxConventions.SafeToken("Worker"), root.GetProperty("labels").GetProperty("autoorg.dev/agent").GetString());
            }

            // Verify toolbox-proxy-url was discovered
            Assert.Contains(requests, r => r.Method == "GET" && r.Target == "/sandbox/daytona-sbx-42/toolbox-proxy-url");

            // Execute command & list files
            var execRes = await acq.Sandbox.ExecAsync(new SandboxExecRequest("echo hello-daytona", TimeoutSeconds: 15));
            Assert.Equal(0, execRes.ExitCode);
            Assert.Equal("hello-daytona\n", execRes.Stdout);
            Assert.False(execRes.TimedOut);

            var files = await acq.Sandbox.ListFilesAsync(".");
            Assert.Equal(2, files.Count);
            Assert.Contains(files, f => f.Path == "secret.ro" && f.ReadOnly);

            // Verify all exec commands were wrapped in /bin/sh -c, workdir mkdir ran at cwd="/", and chmod a-w ran on read-only seed
            var allExecs = execBodies.ToList();
            Assert.True(allExecs.Count >= 5);
            Assert.All(allExecs, d => Assert.StartsWith("/bin/sh -c ", d.RootElement.GetProperty("command").GetString()!, StringComparison.Ordinal));
            Assert.Contains(allExecs, d =>
                d.RootElement.GetProperty("cwd").GetString() == "/"
                && d.RootElement.GetProperty("command").GetString()!.Contains("mkdir -p", StringComparison.Ordinal));
            Assert.Contains(allExecs, d =>
                d.RootElement.GetProperty("command").GetString()!.Contains("chmod a-w", StringComparison.Ordinal)
                && d.RootElement.GetProperty("command").GetString()!.Contains("/workspace/secret.ro", StringComparison.Ordinal));

            // Read-only file tool enforcement still blocks writes
            await Assert.ThrowsAsync<SandboxException>(() => acq.Sandbox.WriteFileTextAsync("secret.ro", "mutated"));

            // Snapshot & Destroy use native /sandbox/{id}/snapshot and DELETE /sandbox/{id}
            var snapLease = await mgr.SnapshotAsync("Worker", "th-1");
            Assert.NotNull(snapLease);
            Assert.Equal("snap-daytona-99", snapLease!.SnapshotId);
            Assert.Contains(requests, r => r.Method == "POST" && r.Target == "/sandbox/daytona-sbx-42/snapshot");

            Assert.True(await mgr.DestroyAsync("Worker", "th-1", purgeWorkspace: true));
            Assert.Contains(requests, r => r.Method == "DELETE" && r.Target == "/sandbox/daytona-sbx-42");

            foreach (var d in allExecs) d.Dispose();
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await srvTask; } catch { }
            try { Directory.Delete(tempSeedDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Daytona_StaleLeaseRecovery_ReapIdle_And_TimedOut()
    {
        int daytonaSeq = 0;
        var deletedDaytonaIds = new ConcurrentBag<string>();
        var snapshottedDaytonaIds = new ConcurrentBag<string>();
        var deadDaytonaIds = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        var cts = new CancellationTokenSource();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var baseUrl = $"http://127.0.0.1:{port}";

        var srvTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient tcp;
                try { tcp = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (tcp)
                    await using (var s = tcp.GetStream())
                    {
                        var (method, target, _, body, _) = await ReadRawHttpRequestAsync(s, cts.Token);
                        int status = 200;
                        string respBody = "{}";

                        if (method == "POST" && target == "/sandbox")
                        {
                            var id = $"day-{Interlocked.Increment(ref daytonaSeq)}";
                            respBody = $$"""{"id":"{{id}}","state":"started","toolboxProxyUrl":"{{baseUrl}}/toolbox"}""";
                        }
                        else if (method == "POST" && target.StartsWith("/toolbox/", StringComparison.Ordinal) && target.EndsWith("/process/execute", StringComparison.Ordinal))
                        {
                            var id = target.Split('/')[2];
                            if (deadDaytonaIds.TryGetValue(id, out var deadStatus))
                            {
                                status = deadStatus;
                                respBody = """{"message":"The sandbox was not found"}""";
                            }
                            else
                            {
                                using var doc = JsonDocument.Parse(body);
                                var cmd = doc.RootElement.GetProperty("command").GetString() ?? "";
                                if (cmd.Contains("HANG_CLIENT", StringComparison.Ordinal))
                                {
                                    try { await Task.Delay(TimeSpan.FromSeconds(10), cts.Token); } catch { return; }
                                    respBody = """{"exitCode":0,"result":"late"}""";
                                }
                                else if (cmd.Contains("SERVER_TIMEOUT_JSON", StringComparison.Ordinal))
                                {
                                    respBody = """{"exitCode":124,"result":"command timed out","timedOut":true}""";
                                }
                                else if (cmd.Contains("SERVER_TIMEOUT_504", StringComparison.Ordinal))
                                {
                                    status = 504;
                                    respBody = """{"message":"Gateway Timeout"}""";
                                }
                                else
                                {
                                    respBody = $$"""{"exitCode":0,"result":"ok:{{id}}"}""";
                                }
                            }
                        }
                        else if (method == "POST" && target.StartsWith("/sandbox/", StringComparison.Ordinal) && target.EndsWith("/snapshot", StringComparison.Ordinal))
                        {
                            var id = target.Split('/')[2];
                            snapshottedDaytonaIds.Add(id);
                            respBody = $$"""{"snapshotId":"snap-{{id}}"}""";
                        }
                        else if (method == "DELETE" && target.StartsWith("/sandbox/", StringComparison.Ordinal))
                        {
                            var id = target.Split('/')[2];
                            deletedDaytonaIds.Add(id);
                            respBody = "{}";
                        }

                        var bytes = Encoding.UTF8.GetBytes(respBody);
                        var hdr = $"HTTP/1.1 {status} Status\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                        await s.WriteAsync(Encoding.ASCII.GetBytes(hdr));
                        await s.WriteAsync(bytes);
                        await s.FlushAsync();
                    }
                });
            }
        });

        try
        {
            // 1. Daytona: stale-lease 404 recovery + timed_out propagation + ReapIdleAsync (respecting active turns & snapshot_on_idle)
            var profile = new SandboxProfileEntry(Name: "p", Image: "python:3.12-slim", Egress: "allow_all");
            var dayBinding = new SandboxBindingEntry(
                Backend: "daytona",
                IdleTtlMinutes: 10,
                SnapshotOnIdle: true,
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["p"] = profile },
                Options: new Dictionary<string, string> { ["api_url"] = baseUrl });

            var threads = new InMemoryAgentThreadStore();
            await using (var mgr = AgentSandboxManager.TryCreate(dayBinding, null, threads, null, "node-day-rec")!)
            {
                var acq = await mgr.AcquireAsync("Worker", "th-rec", profile);
                Assert.Equal("day-1", acq.Sandbox.SandboxId);
                var ok1 = await acq.Sandbox.ExecAsync(new SandboxExecRequest("echo hi"));
                Assert.Equal("ok:day-1", ok1.Stdout);

                // Externally kill day-1 -> next ExecAsync hits 404, recovers to day-2, and succeeds
                deadDaytonaIds["day-1"] = 404;
                var ok2 = await acq.Sandbox.ExecAsync(new SandboxExecRequest("echo recovered"));
                Assert.Equal(0, ok2.ExitCode);
                Assert.Equal("ok:day-2", ok2.Stdout);
                Assert.Equal("day-2", acq.Sandbox.SandboxId);
                var updatedLease = await mgr.LeaseStore.LoadAsync("Worker", "th-rec");
                Assert.Equal("day-2", updatedLease?.SandboxId);

                // Timeout propagation: JSON timedOut, HTTP 504, and client-side timeout
                var toJson = await acq.Sandbox.ExecAsync(new SandboxExecRequest("SERVER_TIMEOUT_JSON", TimeoutSeconds: 2));
                Assert.True(toJson.TimedOut);
                Assert.NotEqual(0, toJson.ExitCode);

                var to504 = await acq.Sandbox.ExecAsync(new SandboxExecRequest("SERVER_TIMEOUT_504", TimeoutSeconds: 2));
                Assert.True(to504.TimedOut);
                Assert.NotEqual(0, to504.ExitCode);

                var toClient = await acq.Sandbox.ExecAsync(new SandboxExecRequest("HANG_CLIENT", TimeoutSeconds: 1));
                Assert.True(toClient.TimedOut);
                Assert.NotEqual(0, toClient.ExitCode);

                // ReapIdleAsync respects active turns
                var oldLease = (await mgr.LeaseStore.LoadAsync("Worker", "th-rec"))! with { LastActiveUtc = DateTimeOffset.UtcNow.AddHours(-2) };
                await mgr.LeaseStore.SaveAsync(oldLease);
                // Reset in-memory lastExec via a fresh provider or pass negative idleTtl? Better: test via negative/zero TTL?
                // Let's acquire a second sandbox on th-idle that hasn't exec'd, backdate its lease, and test both active-turn guard and idle reap!
                var acqIdle = await mgr.AcquireAsync("Worker", "th-idle", profile);
                Assert.Equal("day-3", acqIdle.Sandbox.SandboxId);
                var idleLease = (await mgr.LeaseStore.LoadAsync("Worker", "th-idle"))! with { LastActiveUtc = DateTimeOffset.UtcNow.AddHours(-2) };
                await mgr.LeaseStore.SaveAsync(idleLease);

                mgr.BeginTurn("Worker", "th-idle");
                Assert.Equal(0, await mgr.ReapIdleAsync());
                mgr.EndTurn("Worker", "th-idle");

                int reaped = await mgr.ReapIdleAsync();
                Assert.Equal(1, reaped);
                Assert.Contains("day-3", snapshottedDaytonaIds);
                Assert.Contains("day-3", deletedDaytonaIds);
                var archivedLease = await mgr.LeaseStore.LoadAsync("Worker", "th-idle");
                Assert.Equal("archived", archivedLease?.State);
                Assert.Equal("snap-day-3", archivedLease?.SnapshotId);

                // A 502 from the toolbox proxy also means the sandbox is gone.
                deadDaytonaIds["day-2"] = 502;
                Assert.Equal("ok:day-4", (await acq.Sandbox.ExecAsync(new SandboxExecRequest("echo after-502"))).Stdout);

                // A handle kept after an explicit destroy must not bring the sandbox back.
                Assert.True(await mgr.DestroyAsync("Worker", "th-rec"));
                deadDaytonaIds["day-4"] = 404;
                var destroyed = await Assert.ThrowsAsync<SandboxException>(() => acq.Sandbox.ExecAsync(new SandboxExecRequest("echo zombie")));
                Assert.Contains("has been destroyed", destroyed.Message, StringComparison.Ordinal);
                Assert.Equal(4, daytonaSeq);

                // Nor may it replace the sandbox that a later acquire created.
                var acqNew = await mgr.AcquireAsync("Worker", "th-rec", profile);
                Assert.Equal("day-5", acqNew.Sandbox.SandboxId);
                var obsolete = await Assert.ThrowsAsync<SandboxException>(() => acq.Sandbox.ExecAsync(new SandboxExecRequest("echo zombie")));
                Assert.Contains("obsolete", obsolete.Message, StringComparison.Ordinal);
                await Assert.ThrowsAsync<SandboxException>(() => acq.Sandbox.SnapshotAsync());
                await acq.Sandbox.DestroyAsync(purgeWorkspace: true);
                Assert.Equal("ok:day-5", (await acqNew.Sandbox.ExecAsync(new SandboxExecRequest("echo hi"))).Stdout);
                Assert.Equal("day-5", (await mgr.LeaseStore.LoadAsync("Worker", "th-rec"))!.SandboxId);
            }
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await srvTask; } catch { }
        }
    }

    [Fact]
    public async Task Daytona_StoppedSandbox_RestartsOrReplaces_OnAcquireAndExec()
    {
        int seq = 0;
        var states = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var failStartIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var omitToolboxUrlIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var toolboxPrefixes = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var startCalls = new ConcurrentBag<string>();
        var deletedIds = new ConcurrentBag<string>();
        var toolboxFetchCalls = new ConcurrentBag<string>();
        var execTargets = new ConcurrentBag<string>();
        var startingPolls = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var stoppingPolls = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        var cts = new CancellationTokenSource();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var baseUrl = $"http://127.0.0.1:{port}";

        var srvTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient tcp;
                try { tcp = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (tcp)
                    await using (var s = tcp.GetStream())
                    {
                        var (method, target, _, _, _) = await ReadRawHttpRequestAsync(s, cts.Token);
                        int status = 200;
                        string respBody = "{}";

                        if (method == "POST" && target == "/sandbox")
                        {
                            var id = $"day-stop-{Interlocked.Increment(ref seq)}";
                            states[id] = "started";
                            toolboxPrefixes[id] = "/toolbox";
                            respBody = $$"""{"id":"{{id}}","state":"started","toolboxProxyUrl":"{{baseUrl}}/toolbox"}""";
                        }
                        else if (method == "GET" && target.StartsWith("/sandbox/", StringComparison.Ordinal) && target.EndsWith("/toolbox-proxy-url", StringComparison.Ordinal))
                        {
                            var id = target.Split('/')[2];
                            toolboxFetchCalls.Add(id);
                            var prefix = toolboxPrefixes.GetValueOrDefault(id, "/toolbox");
                            respBody = $$"""{"url":"{{baseUrl}}{{prefix}}"}""";
                        }
                        else if (method == "GET" && target.StartsWith("/sandbox/", StringComparison.Ordinal))
                        {
                            var id = target.Split('/')[2];
                            if (!states.TryGetValue(id, out var st))
                            {
                                status = 404;
                                respBody = """{"message":"not found"}""";
                            }
                            else
                            {
                                if (st == "starting")
                                {
                                    var p = startingPolls.AddOrUpdate(id, 1, (_, c) => c + 1);
                                    if (p >= 2)
                                    {
                                        st = "started";
                                        states[id] = st;
                                    }
                                }
                                else if (st == "stopping")
                                {
                                    var p = stoppingPolls.AddOrUpdate(id, 1, (_, c) => c + 1);
                                    if (p >= 2)
                                    {
                                        st = "stopped";
                                        states[id] = st;
                                    }
                                }
                                var prefix = toolboxPrefixes.GetValueOrDefault(id, "/toolbox");
                                respBody = omitToolboxUrlIds.ContainsKey(id)
                                    ? $$"""{"id":"{{id}}","state":"{{st}}"}"""
                                    : $$"""{"id":"{{id}}","state":"{{st}}","toolboxProxyUrl":"{{baseUrl}}{{prefix}}"}""";
                            }
                        }
                        else if (method == "POST" && target.StartsWith("/sandbox/", StringComparison.Ordinal) && target.EndsWith("/start", StringComparison.Ordinal))
                        {
                            var id = target.Split('/')[2];
                            startCalls.Add(id);
                            if (failStartIds.ContainsKey(id))
                            {
                                status = 500;
                                respBody = """{"message":"cannot start stopped sandbox"}""";
                            }
                            else
                            {
                                startingPolls[id] = 0;
                                states[id] = "starting";
                                var prefix = toolboxPrefixes.GetValueOrDefault(id, "/toolbox");
                                respBody = omitToolboxUrlIds.ContainsKey(id)
                                    ? $$"""{"id":"{{id}}","state":"starting"}"""
                                    : $$"""{"id":"{{id}}","state":"starting","toolboxProxyUrl":"{{baseUrl}}{{prefix}}"}""";
                            }
                        }
                        else if (method == "DELETE" && target.StartsWith("/sandbox/", StringComparison.Ordinal))
                        {
                            var id = target.Split('/')[2];
                            deletedIds.Add(id);
                            states.TryRemove(id, out _);
                            respBody = "{}";
                        }
                        else if (method == "POST" && target.EndsWith("/process/execute", StringComparison.Ordinal))
                        {
                            execTargets.Add(target);
                            var id = target.Split('/')[2];
                            if (states.TryGetValue(id, out var st) && st != "started")
                            {
                                status = 400;
                                respBody = """{"message":"bad request: failed to resolve container IP after 3 attempts: no IP address found. Is the Sandbox started?"}""";
                            }
                            else
                            {
                                respBody = $$"""{"exitCode":0,"result":"ok:{{id}}"}""";
                            }
                        }

                        var bytes = Encoding.UTF8.GetBytes(respBody);
                        var hdr = $"HTTP/1.1 {status} Status\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                        await s.WriteAsync(Encoding.ASCII.GetBytes(hdr));
                        await s.WriteAsync(bytes);
                        await s.FlushAsync();
                    }
                });
            }
        });

        try
        {
            var profile = new SandboxProfileEntry(Name: "p", Image: "python:3.12-slim", Egress: "allow_all");
            var denyProfile = new SandboxProfileEntry(Name: "p", Image: "python:3.12-slim", Egress: "deny_all");
            var binding = new SandboxBindingEntry(
                Backend: "daytona",
                Profiles: new Dictionary<string, SandboxProfileEntry> { ["p"] = profile },
                Options: new Dictionary<string, string> { ["api_url"] = baseUrl });

            var threads = new InMemoryAgentThreadStore();
            await using var mgr = AgentSandboxManager.TryCreate(binding, null, threads, null, "node-day-stop")!;

            // 1. Initial acquire creates day-stop-1
            var acq1 = await mgr.AcquireAsync("Worker", "th-stop", profile);
            Assert.True(acq1.Created);
            Assert.Equal("day-stop-1", acq1.Sandbox.SandboxId);
            Assert.Equal("ok:day-stop-1", (await acq1.Sandbox.ExecAsync(new SandboxExecRequest("echo 1"))).Stdout);

            // 2. Policy mismatch on a stopped sandbox rejects BEFORE calling POST /sandbox/{id}/start
            states["day-stop-1"] = "stopped";
            await Assert.ThrowsAsync<SandboxException>(() => mgr.AcquireAsync("Worker", "th-stop", denyProfile));
            Assert.DoesNotContain("day-stop-1", startCalls);
            Assert.Equal("stopped", states["day-stop-1"]);

            // 3. Sandbox stops externally and start/poll omit toolboxProxyUrl -> restarts via POST /sandbox/{id}/start and refreshes URL via /toolbox-proxy-url
            omitToolboxUrlIds["day-stop-1"] = 1;
            toolboxPrefixes["day-stop-1"] = "/toolbox-v2";
            var acq2 = await mgr.AcquireAsync("Worker", "th-stop", profile);
            Assert.False(acq2.Created);
            Assert.Equal("day-stop-1", acq2.Sandbox.SandboxId);
            Assert.Contains("day-stop-1", startCalls);
            Assert.Contains("day-stop-1", toolboxFetchCalls);
            Assert.Equal("started", states["day-stop-1"]);
            Assert.Equal("ok:day-stop-1", (await acq2.Sandbox.ExecAsync(new SandboxExecRequest("echo 2"))).Stdout);
            Assert.Contains("/toolbox-v2/day-stop-1/process/execute", execTargets);

            // 4. Already-starting sandbox whose poll omits toolboxProxyUrl also refreshes via /toolbox-proxy-url
            startingPolls["day-stop-1"] = 0;
            states["day-stop-1"] = "starting";
            toolboxPrefixes["day-stop-1"] = "/toolbox-v3";
            var acqStarting = await mgr.AcquireAsync("Worker", "th-stop", profile);
            Assert.False(acqStarting.Created);
            Assert.Equal("ok:day-stop-1", (await acqStarting.Sandbox.ExecAsync(new SandboxExecRequest("echo 2b"))).Stdout);
            Assert.Contains("/toolbox-v3/day-stop-1/process/execute", execTargets);

            // 5. Sandbox stops and cannot be started -> Acquire replaces with day-stop-2 and deletes old day-stop-1
            states["day-stop-1"] = "stopped";
            failStartIds["day-stop-1"] = 1;
            var acq3 = await mgr.AcquireAsync("Worker", "th-stop", profile);
            Assert.True(acq3.Created);
            Assert.Equal("day-stop-2", acq3.Sandbox.SandboxId);
            Assert.Equal("day-stop-2", (await mgr.LeaseStore.LoadAsync("Worker", "th-stop"))?.SandboxId);
            Assert.Contains("day-stop-1", deletedIds);
            Assert.Equal("ok:day-stop-2", (await acq3.Sandbox.ExecAsync(new SandboxExecRequest("echo 3"))).Stdout);

            // 6. Sandbox stops mid-turn -> Exec hits HTTP 400 "Is the Sandbox started?", restarts day-stop-2, and retries on same sandbox
            states["day-stop-2"] = "stopped";
            var execRestarted = await acq3.Sandbox.ExecAsync(new SandboxExecRequest("echo 4"));
            Assert.Equal(0, execRestarted.ExitCode);
            Assert.Equal("ok:day-stop-2", execRestarted.Stdout);
            Assert.Equal("day-stop-2", acq3.Sandbox.SandboxId);
            Assert.Contains("day-stop-2", startCalls);

            // 7. Sandbox stops mid-turn and start fails -> Exec replaces with day-stop-3, deletes old day-stop-2, and retries
            states["day-stop-2"] = "stopped";
            failStartIds["day-stop-2"] = 1;
            var execReplaced = await acq3.Sandbox.ExecAsync(new SandboxExecRequest("echo 5"));
            Assert.Equal(0, execReplaced.ExitCode);
            Assert.Equal("ok:day-stop-3", execReplaced.Stdout);
            Assert.Equal("day-stop-3", acq3.Sandbox.SandboxId);
            Assert.Equal("day-stop-3", (await mgr.LeaseStore.LoadAsync("Worker", "th-stop"))?.SandboxId);
            Assert.Contains("day-stop-2", deletedIds);

            // 8. Sandbox in transitional "stopping" state during Acquire waits until stopped, then starts day-stop-3
            stoppingPolls["day-stop-3"] = 0;
            states["day-stop-3"] = "stopping";
            var acq4 = await mgr.AcquireAsync("Worker", "th-stop", profile);
            Assert.False(acq4.Created);
            Assert.Equal("day-stop-3", acq4.Sandbox.SandboxId);
            Assert.Equal("started", states["day-stop-3"]);
            Assert.Equal("ok:day-stop-3", (await acq4.Sandbox.ExecAsync(new SandboxExecRequest("echo 6"))).Stdout);

            // 9. A handle kept after a destroy does not restart the sandbox, even while the backend still reports it as stopped
            Assert.True(await mgr.DestroyAsync("Worker", "th-stop"));
            states["day-stop-3"] = "stopped";
            var startsBefore = startCalls.Count;
            await Assert.ThrowsAsync<SandboxException>(() => acq4.Sandbox.ExecAsync(new SandboxExecRequest("echo 7")));
            Assert.Equal(startsBefore, startCalls.Count);
            Assert.Equal("terminated", (await mgr.LeaseStore.LoadAsync("Worker", "th-stop"))?.State);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await srvTask; } catch { }
        }
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0) dict[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return dict;
    }
}
