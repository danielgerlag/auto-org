using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    public void LoggingOverride_InheritedDefaultAndParentCategory_AreRespectedWhenAorgLogLevelUnset()
    {
        var defaultDebugBuilder = WebApplication.CreateBuilder();
        defaultDebugBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Debug"
        });
        ServerSecurityPolicy.ConfigureLogging(defaultDebugBuilder, new AutoOrgServerOptions { LogLevel = null });
        using (var app = defaultDebugBuilder.Build())
        {
            var factory = app.Services.GetRequiredService<ILoggerFactory>();
            Assert.True(factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics").IsEnabled(LogLevel.Debug));
            Assert.True(factory.CreateLogger("AutoOrg.Server").IsEnabled(LogLevel.Debug));
        }

        var parentInfoBuilder = WebApplication.CreateBuilder();
        parentInfoBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Microsoft"] = "Information"
        });
        ServerSecurityPolicy.ConfigureLogging(parentInfoBuilder, new AutoOrgServerOptions { LogLevel = null });
        using (var app = parentInfoBuilder.Build())
        {
            var factory = app.Services.GetRequiredService<ILoggerFactory>();
            Assert.True(factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics").IsEnabled(LogLevel.Information));
        }

        var parentErrorBuilder = WebApplication.CreateBuilder();
        parentErrorBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Microsoft"] = "Error",
            ["Logging:EventLog:LogLevel:Microsoft"] = "Error"
        });
        ServerSecurityPolicy.ConfigureLogging(parentErrorBuilder, new AutoOrgServerOptions { LogLevel = null });
        using (var app = parentErrorBuilder.Build())
        {
            var factory = app.Services.GetRequiredService<ILoggerFactory>();
            Assert.False(factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics").IsEnabled(LogLevel.Warning));
            Assert.True(factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics").IsEnabled(LogLevel.Error));
            Assert.True(factory.CreateLogger("AutoOrg.Server").IsEnabled(LogLevel.Information));
        }
    }

    [Fact]
    public async Task InMemoryActorStateStore_RejectsNonFiniteNumbersInStateAndBatches()
    {
        var spec = AorgParser.Parse("""
            org FloatOrg version "1.0.0" {
              msg Add(id: Id, delta: Float)
              actor Acc keyed_by(id: Id) {
                state {
                  total: Float = 0.0
                }
                on a: Add from External {
                  total = total + a.delta
                }
              }
            }
            """);
        var actor = spec.Actors.Single();
        var store = new InMemoryActorStateStore();

        var overflowState = ActorInstanceState.CreateInitial(actor);
        overflowState.Fields["total"] = 1.7e308 + 1.7e308; // +Infinity
        overflowState.ProcessedEnvelopeIds.Add("env-overflow");

        await Assert.ThrowsAsync<ArgumentException>(() => store.CommitAsync("Acc", "k1", overflowState));
        Assert.Null(await store.LoadOneAsync("Acc", "k1", actor));

        // Nested non-finite value in batch payload is also rejected without persisting state
        var okState = ActorInstanceState.CreateInitial(actor);
        okState.Fields["total"] = 1.0;
        var badBatch = new ActorDeliveryBatch(
            "batch-1", "env-2", "corr-2", DateTimeOffset.UtcNow, "law", [],
            new Dictionary<string, object?> { ["nested"] = new Dictionary<string, object?> { ["x"] = double.NaN } },
            [new ActorDeliveryEffect("eff-1", new EmitMessageOutbox("External", "Add",
                new Dictionary<string, object?> { ["vals"] = new double[] { 1.0, double.NegativeInfinity } }))],
            []);

        await Assert.ThrowsAsync<ArgumentException>(() => store.CommitAsync("Acc", "k2", okState, badBatch));
        Assert.Null(await store.LoadOneAsync("Acc", "k2", actor));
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

    [Fact]
    public void ActorStateCodec_MaterializeAndSerializeEntry_DeepCloneAndPreserveObjectShape()
    {
        var spec = AorgParser.Parse(PingSpec);
        var actor = spec.Actors.Single();
        var state = ActorInstanceState.CreateInitial(actor);
        var intArr = new[] { 1, 2, 3 };
        var intList = new List<int> { 10, 20 };
        var strDict = new Dictionary<string, string>(StringComparer.Ordinal) { ["k"] = "v1" };
        var jsonObj = new JsonObject { ["nested"] = "orig" };
        var emitPayload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["arr"] = intArr,
            ["list"] = intList,
            ["dict"] = strDict,
            ["node"] = jsonObj
        };
        var input = new OrgEnvelope("env-1", "corr-1", "External", "Pinger", "Ping", new Dictionary<string, object?> { ["id"] = "k1" }, "env-1");

        var batch = ActorStateCodec.Materialize(
            spec.Name, actor, "k1", input, "law-hash", [], state,
            [new EmitMessageOutbox("External", "Pong", emitPayload)], []);

        // Mutate caller-owned values after Materialize
        intArr[0] = 99;
        intList[0] = 99;
        strDict["k"] = "mutated";
        jsonObj["nested"] = "mutated";

        var envPayload = Assert.Single(batch.Effects).Envelope!.Payload;
        Assert.Equal(1, Assert.IsType<int[]>(envPayload["arr"])[0]);
        Assert.Equal(10, Assert.IsType<List<object?>>(envPayload["list"])[0]);
        Assert.Equal("v1", Assert.IsType<Dictionary<string, object?>>(envPayload["dict"])["k"]);
        Assert.Equal("orig", Assert.IsType<JsonObject>(envPayload["node"])["nested"]!.GetValue<string>());

        // SerializeEntry must preserve object shape for Dictionary<string, string> and JsonObject
        var rawState = new ActorInstanceState(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["count"] = 1,
            ["str_dict"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "b" },
            ["json_obj"] = new JsonObject { ["x"] = 42 }
        });
        var serialized = ActorStateCodec.SerializeEntry(new ActorPersistedEntry(actor.Name, "k1", rawState, [batch]));
        using var doc = JsonDocument.Parse(serialized);
        var fields = doc.RootElement.GetProperty("state").GetProperty("fields");
        Assert.Equal(JsonValueKind.Object, fields.GetProperty("str_dict").ValueKind);
        Assert.Equal("b", fields.GetProperty("str_dict").GetProperty("a").GetString());
        Assert.Equal(JsonValueKind.Object, fields.GetProperty("json_obj").ValueKind);
        Assert.Equal(42, fields.GetProperty("json_obj").GetProperty("x").GetInt32());

        var batchEnvPayload = doc.RootElement.GetProperty("pending_batches")[0]
            .GetProperty("effects")[0].GetProperty("envelope").GetProperty("payload");
        Assert.Equal(JsonValueKind.Object, batchEnvPayload.GetProperty("dict").ValueKind);
        Assert.Equal("v1", batchEnvPayload.GetProperty("dict").GetProperty("k").GetString());
        Assert.Equal(JsonValueKind.Object, batchEnvPayload.GetProperty("node").ValueKind);
        Assert.Equal("orig", batchEnvPayload.GetProperty("node").GetProperty("nested").GetString());
    }

    [Fact]
    public async Task InMemoryActorStateStore_DetachesStateStashedEnvelopesAndBatchesAcrossBoundaries()
    {
        var spec = AorgParser.Parse(PingSpec);
        var actor = spec.Actors.Single();
        var store = new InMemoryActorStateStore();

        var nestedList = new List<object?> { "init" };
        var stashedPayload = new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = "k1", ["tag"] = "orig" };
        var state = new ActorInstanceState(
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["count"] = 1, ["items"] = nestedList },
            new HashSet<string>(StringComparer.Ordinal) { "env-0" },
            [new OrgEnvelope("stash-1", "corr-1", "External", "Pinger", "Ping", stashedPayload)]);

        var emitPayload = new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = "k1", ["count"] = 1 };
        var input = new OrgEnvelope("env-1", "corr-1", "External", "Pinger", "Ping", new Dictionary<string, object?> { ["id"] = "k1" }, "env-1");
        var batch = ActorStateCodec.Materialize(
            spec.Name, actor, "k1", input, "law-hash", [], state,
            [new EmitMessageOutbox("External", "Pong", emitPayload)], []);

        await store.CommitAsync(actor.Name, "k1", state, batch);

        // Mutate caller references after CommitAsync
        nestedList[0] = "caller-mutated";
        stashedPayload["tag"] = "caller-mutated";
        ((Dictionary<string, object?>)batch.Effects[0].Envelope!.Payload)["count"] = 999;

        // LoadOneAsync returns detached copies
        var loaded1 = await store.LoadOneAsync(actor.Name, "k1", actor);
        Assert.NotNull(loaded1);
        Assert.Equal("init", Assert.IsType<List<object?>>(loaded1!.State.Fields["items"])[0]);
        Assert.Equal("orig", loaded1.State.StashedEnvelopes[0].Payload["tag"]);
        Assert.Equal(1, loaded1.PendingBatches[0].Effects[0].Envelope!.Payload["count"]);

        // Mutating loaded objects must not affect subsequent reads
        ((List<object?>)loaded1.State.Fields["items"]!)[0] = "loaded-mutated";
        ((Dictionary<string, object?>)loaded1.State.StashedEnvelopes[0].Payload)["tag"] = "loaded-mutated";
        ((Dictionary<string, object?>)loaded1.PendingBatches[0].Effects[0].Envelope!.Payload)["count"] = 888;

        var pending = await store.LoadPendingBatchAsync(actor.Name, "k1", actor, batch.BatchId);
        Assert.NotNull(pending);
        Assert.Equal(1, pending!.Effects[0].Envelope!.Payload["count"]);
        ((Dictionary<string, object?>)pending.Effects[0].Envelope!.Payload)["count"] = 777;

        var failed = await store.RecordBatchFailureAsync(actor.Name, "k1", batch.BatchId, "boom", maxAttempts: 3);
        Assert.NotNull(failed);
        Assert.Equal(1, failed!.Effects[0].Envelope!.Payload["count"]);
        ((Dictionary<string, object?>)failed.Effects[0].Envelope!.Payload)["count"] = 666;

        var loaded2 = await store.LoadOneAsync(actor.Name, "k1", actor);
        Assert.NotNull(loaded2);
        Assert.Equal("init", Assert.IsType<List<object?>>(loaded2!.State.Fields["items"])[0]);
        Assert.Equal("orig", loaded2.State.StashedEnvelopes[0].Payload["tag"]);
        Assert.Equal(1, loaded2.PendingBatches[0].Effects[0].Envelope!.Payload["count"]);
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
