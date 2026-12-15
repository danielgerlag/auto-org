using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AutoOrg.Tests;

public sealed class ServerLoggingAndHotPathTests
{
    private const string PingSpec = """
        org PingOrg version "1.0.0" {
          msg Ping(id: Id, seq: Int)
          msg Pong(id: Id, count: Int)

          actor Pinger keyed_by(id: Id) {
            state {
              count: Int = 0
            }
            on p: Ping from External {
              count = count + 1
              emit Pong(p.id, count) -> External
            }
          }
        }
        """;

    private static int GetFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "infra", "aws", "ecs", "aorg-ecs.yaml")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Could not locate repository root.");
    }

    [Fact]
    public void LoggingDefaults_SetAspNetCoreToWarning_AndAllowDefaultInformation()
    {
        var builder = WebApplication.CreateBuilder();
        ServerSecurityPolicy.ConfigureLogging(builder, new AutoOrgServerOptions { LogLevel = null });
        using var app = builder.Build();
        var factory = app.Services.GetRequiredService<ILoggerFactory>();

        var aspNet = factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics");
        Assert.False(aspNet.IsEnabled(LogLevel.Information));
        Assert.True(aspNet.IsEnabled(LogLevel.Warning));

        var routing = factory.CreateLogger("Microsoft.AspNetCore.Routing.EndpointMiddleware");
        Assert.False(routing.IsEnabled(LogLevel.Information));
        Assert.True(routing.IsEnabled(LogLevel.Warning));

        var appLogger = factory.CreateLogger("AutoOrg.Server");
        Assert.True(appLogger.IsEnabled(LogLevel.Information));
    }

    [Fact]
    public void LoggingOverride_AorgLogLevel_AndCliFlag_ControlDefaultAndAspNetCore()
    {
        var parsed = AutoOrgServerOptions.ParseArgs(["--log-level", "Debug"]);
        Assert.Equal("Debug", parsed.LogLevel);

        Assert.Throws<ArgumentException>(() => AutoOrgServerOptions.ParseArgs(["--log-level", "Verbose"]));
        Assert.Throws<ArgumentException>(() => AutoOrgServerOptions.ParseArgs(["--log-level", "2"]));

        var debugBuilder = WebApplication.CreateBuilder();
        ServerSecurityPolicy.ConfigureLogging(debugBuilder, new AutoOrgServerOptions { LogLevel = "Debug" });
        using (var app = debugBuilder.Build())
        {
            var factory = app.Services.GetRequiredService<ILoggerFactory>();
            Assert.True(factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics").IsEnabled(LogLevel.Debug));
            Assert.True(factory.CreateLogger("AutoOrg.Server").IsEnabled(LogLevel.Debug));
        }

        var errorBuilder = WebApplication.CreateBuilder();
        ServerSecurityPolicy.ConfigureLogging(errorBuilder, new AutoOrgServerOptions { LogLevel = "Error" });
        using (var app = errorBuilder.Build())
        {
            var factory = app.Services.GetRequiredService<ILoggerFactory>();
            Assert.False(factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics").IsEnabled(LogLevel.Warning));
            Assert.True(factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics").IsEnabled(LogLevel.Error));
            Assert.False(factory.CreateLogger("AutoOrg.Server").IsEnabled(LogLevel.Warning));
            Assert.True(factory.CreateLogger("AutoOrg.Server").IsEnabled(LogLevel.Error));
        }
    }

    [Fact]
    public void LoggingOverride_ExplicitAspNetCoreConfig_IsRespected()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Information"
        });
        ServerSecurityPolicy.ConfigureLogging(builder, new AutoOrgServerOptions { LogLevel = "Error" });
        using var app = builder.Build();
        var factory = app.Services.GetRequiredService<ILoggerFactory>();

        Assert.True(factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics").IsEnabled(LogLevel.Information));
        Assert.False(factory.CreateLogger("AutoOrg.Server").IsEnabled(LogLevel.Warning));
    }

    [Fact]
    public void AwsTemplates_ExposeTaskCpuMemoryAndLogLevelParameters()
    {
        var root = RepoRoot();
        var ecsYaml = File.ReadAllText(Path.Combine(root, "infra", "aws", "ecs", "aorg-ecs.yaml"));
        Assert.Contains("TaskCpu:", ecsYaml, StringComparison.Ordinal);
        Assert.Contains("TaskMemory:", ecsYaml, StringComparison.Ordinal);
        Assert.Contains("LogLevel:", ecsYaml, StringComparison.Ordinal);
        Assert.Contains("Cpu: !Ref TaskCpu", ecsYaml, StringComparison.Ordinal);
        Assert.Contains("Memory: !Ref TaskMemory", ecsYaml, StringComparison.Ordinal);
        Assert.Contains("- Name: AORG_LOG_LEVEL", ecsYaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Cpu: '512'", ecsYaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Memory: '1024'", ecsYaml, StringComparison.Ordinal);

        var ec2Yaml = File.ReadAllText(Path.Combine(root, "infra", "aws", "ec2", "aorg-ec2.yaml"));
        Assert.Contains("LogLevel:", ec2Yaml, StringComparison.Ordinal);
        Assert.Contains("AORG_LOG_LEVEL: \"${LogLevel}\"", ec2Yaml, StringComparison.Ordinal);
        Assert.Contains("AORG_LOG_LEVEL: %s", ec2Yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ActorStateCodec_MaterializeDetachesMutations_AndDeserializeBatchRoundTrips()
    {
        var spec = AorgParser.Parse(PingSpec);
        var actor = spec.Actors.Single();
        var state = ActorInstanceState.CreateInitial(actor);
        state.Fields["count"] = 7;
        state.ProcessedEnvelopeIds.Add("env-0");
        var emitPayload = new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = "k1", ["count"] = 7 };
        var input = new OrgEnvelope("env-1", "corr-1", "External", "Pinger", "Ping", new Dictionary<string, object?> { ["id"] = "k1", ["seq"] = 1 }, "env-1");

        var batch = ActorStateCodec.Materialize(
            spec.Name, actor, "k1", input, "law-hash", [], state,
            [new EmitMessageOutbox("External", "Pong", emitPayload)], []);

        // Mutating caller dictionaries after Materialize must not affect the materialized batch
        emitPayload["count"] = 999;
        state.Fields["count"] = 999;

        Assert.Equal(7, batch.ApprovalFields["count"]);
        var emitEffect = Assert.IsType<EmitMessageOutbox>(Assert.Single(batch.Effects).Effect);
        Assert.Equal(7, emitEffect.Payload["count"]);
        Assert.Equal(7, Assert.Single(batch.Effects).Envelope!.Payload["count"]);

        // SerializeEntry + DeserializeBatch round-trip
        var entryJson = ActorStateCodec.SerializeEntry(new ActorPersistedEntry(actor.Name, "k1", state, [batch]));
        using var doc = JsonDocument.Parse(entryJson);
        var batchJson = doc.RootElement.GetProperty("pending_batches")[0].GetRawText();
        var roundTripped = ActorStateCodec.DeserializeBatch(batchJson);
        Assert.Equal(batch.BatchId, roundTripped.BatchId);
        Assert.Equal(batch.CorrelationId, roundTripped.CorrelationId);
        Assert.Equal(7, Assert.Single(roundTripped.Effects).Envelope!.Payload["count"]);
    }

    private sealed class CountingInboxStore(IInboxStore inner) : IInboxStore
    {
        public int RenewHandoffCalls;
        public string Capabilities => inner.Capabilities;
        public TimeSpan SafetyReconcileInterval => inner.SafetyReconcileInterval;
        public Task<InboxAdmitResult> TryAdmitAsync(InboxEntry entry, InboxLimits limits, CancellationToken ct = default) => inner.TryAdmitAsync(entry, limits, ct);
        public Task<IReadOnlyList<InboxClaim>> ClaimLaneHeadsAsync(string scope, string owner, int max, TimeSpan lease, IReadOnlyCollection<string>? excludedTargets = null, CancellationToken ct = default) => inner.ClaimLaneHeadsAsync(scope, owner, max, lease, excludedTargets, ct);
        public Task<InboxClaim?> TryClaimLaneAsync(string scope, string laneKey, string owner, TimeSpan lease, CancellationToken ct = default) => inner.TryClaimLaneAsync(scope, laneKey, owner, lease, ct);
        public Task<bool> RenewAsync(InboxClaim claim, TimeSpan lease, CancellationToken ct = default) => inner.RenewAsync(claim, lease, ct);
        public Task<bool> TransitionAsync(InboxClaim claim, InboxTransition transition, CancellationToken ct = default) => inner.TransitionAsync(claim, transition, ct);
        public Task ReleaseAsync(InboxClaim claim, CancellationToken ct = default) => inner.ReleaseAsync(claim, ct);
        public Task<bool> CompleteAsync(string scope, string envelopeId, bool outputsComplete, TimeSpan retention, CancellationToken ct = default) => inner.CompleteAsync(scope, envelopeId, outputsComplete, retention, ct);
        public Task<bool> RenewHandoffAsync(string scope, string envelopeId, TimeSpan lease, CancellationToken ct = default)
        {
            Interlocked.Increment(ref RenewHandoffCalls);
            return inner.RenewHandoffAsync(scope, envelopeId, lease, ct);
        }
        public Task<InboxEntry?> GetAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.GetAsync(scope, envelopeId, ct);
        public Task<InboxEntry?> FindByReceiptAsync(string scope, string receiptIdSha256, CancellationToken ct = default) => inner.FindByReceiptAsync(scope, receiptIdSha256, ct);
        public Task<long?> LanePositionAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.LanePositionAsync(scope, envelopeId, ct);
        public Task<InboxStats> StatsAsync(string scope, int topLanes = 10, CancellationToken ct = default) => inner.StatsAsync(scope, topLanes, ct);
        public Task<InboxPage> ListAsync(string scope, string? status, string? cursor, int limit, CancellationToken ct = default) => inner.ListAsync(scope, status, cursor, limit, ct);
        public Task<bool> RequeueAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.RequeueAsync(scope, envelopeId, ct);
        public Task<bool> CancelAsync(string scope, string envelopeId, TimeSpan retention, CancellationToken ct = default) => inner.CancelAsync(scope, envelopeId, retention, ct);
        public Task<bool> DeleteAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.DeleteAsync(scope, envelopeId, ct);
        public Task AppendOutputAsync(string scope, InboxOutput output, CancellationToken ct = default) => inner.AppendOutputAsync(scope, output, ct);
        public Task<IReadOnlyList<InboxOutput>> ListOutputsAsync(string scope, string correlationId, DateTimeOffset since, CancellationToken ct = default) => inner.ListOutputsAsync(scope, correlationId, since, ct);
        public Task<int> SweepHandedOffAsync(string scope, TimeSpan olderThan, TimeSpan retention, CancellationToken ct = default) => inner.SweepHandedOffAsync(scope, olderThan, retention, ct);
        public Task<int> PurgeExpiredAsync(TimeSpan outputRetention, int max, CancellationToken ct = default) => inner.PurgeExpiredAsync(outputRetention, max, ct);
        public Task<int> DeleteScopeAsync(string scope, CancellationToken ct = default) => inner.DeleteScopeAsync(scope, ct);
        public Task<byte[]> GetScopeSecretAsync(string scope, CancellationToken ct = default) => inner.GetScopeSecretAsync(scope, ct);
        public Task StartWakeupListenerAsync(Action<string> onReady, CancellationToken ct = default) => inner.StartWakeupListenerAsync(onReady, ct);
    }

    [Fact]
    public async Task SingleHopKeyedTurn_SkipsImmediateHandoffRenewal_AndReturnsExpectedOutput()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-hotpath-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var specPath = Path.Combine(tmp, "ping.aorg");
            await File.WriteAllTextAsync(specPath, PingSpec);
            var countingStore = new CountingInboxStore(new InMemoryInboxStore());
            var port = GetFreePort();
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath,
                Port = port,
                EnableUi = true,
                IngressInboxOverride = "on",
                InboxStoreOverride = countingStore,
                ApprovalModeOverride = "deferred"
            });
            await server.App.StartAsync();
            try
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
                for (int i = 1; i <= 5; i++)
                {
                    using var resp = await http.PostAsync("/v1/ingress/Pinger/Ping",
                        new StringContent($"{{\"payload\":{{\"id\":\"k1\",\"seq\":{i}}}}}", Encoding.UTF8, "application/json"));
                    resp.EnsureSuccessStatusCode();
                    using var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                    Assert.True(body.RootElement.GetProperty("ok").GetBoolean());
                    var outputs = body.RootElement.GetProperty("externalOutputs");
                    Assert.Equal(1, outputs.GetArrayLength());
                    Assert.Equal(i, outputs[0].GetProperty("payload").GetProperty("count").GetInt32());
                }

                // Fast turns should never trigger an immediate RenewHandoffAsync round-trip.
                Assert.Equal(0, Volatile.Read(ref countingStore.RenewHandoffCalls));
            }
            finally
            {
                await server.App.StopAsync();
            }
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }
}
