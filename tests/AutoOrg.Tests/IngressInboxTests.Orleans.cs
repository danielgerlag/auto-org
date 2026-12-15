using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Storage;
using Orleans.Timers;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Durable ingress inbox on Orleans grains (`--cluster orleans`): lane, receipt, scope, and output grains.</summary>
public sealed partial class IngressInboxTests
{
    private sealed class ScriptedLaneExecutor : IIngressLaneExecutor
    {
        private int _running;
        public ConcurrentQueue<string> Started { get; } = new();
        public ConcurrentDictionary<string, TaskCompletionSource> Gates { get; } = new(StringComparer.Ordinal);
        public Func<InboxEntry, IngressExecution>? Result { get; set; }
        public int MaxRunning;

        public async Task<IngressExecution> ExecuteAsync(InboxEntry entry, CancellationToken ct)
        {
            Started.Enqueue(entry.EnvelopeId);
            var now = Interlocked.Increment(ref _running);
            int seen;
            while ((seen = Volatile.Read(ref MaxRunning)) < now && Interlocked.CompareExchange(ref MaxRunning, now, seen) != seen) { }
            try
            {
                if (Gates.TryGetValue(entry.EnvelopeId, out var gate)) await gate.Task.WaitAsync(TimeSpan.FromSeconds(30));
                return Result?.Invoke(entry) ?? IngressExecution.Completed(InboxOutcome.Committed, "silo-1");
            }
            finally { Interlocked.Decrement(ref _running); }
        }
    }

    /// <summary>
    /// Wraps the memory grain storage: <see cref="FailWrite"/> can fail a write once; clears are counted per state name,
    /// and the largest lane state written is kept (in serialized bytes).
    /// </summary>
    private sealed class FaultyGrainStorage(IGrainStorage inner) : IGrainStorage
    {
        public Func<string, object?, bool>? FailWrite { get; set; }
        public ConcurrentDictionary<string, int> Clears { get; } = new(StringComparer.Ordinal);
        public int Failures;
        public int MaxLaneStateBytes;

        public Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState) => inner.ReadStateAsync(stateName, grainId, grainState);

        public Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
        {
            if (FailWrite is { } fail && fail(stateName, grainState.State))
            {
                FailWrite = null;
                Interlocked.Increment(ref Failures);
                throw new InvalidOperationException("injected storage fault");
            }
            if (grainState.State is IngressLaneState lane)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(lane).Length;
                int seen;
                while ((seen = Volatile.Read(ref MaxLaneStateBytes)) < bytes && Interlocked.CompareExchange(ref MaxLaneStateBytes, bytes, seen) != seen) { }
            }
            return inner.WriteStateAsync(stateName, grainId, grainState);
        }

        public Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
        {
            Clears.AddOrUpdate(stateName, 1, (_, n) => n + 1);
            return inner.ClearStateAsync(stateName, grainId, grainState);
        }
    }

    /// <summary>Wraps the silo's reminder table: <see cref="FailUpsert"/> can fail one reminder registration.</summary>
    private sealed class FlakyReminderTable(IReminderTable inner) : IReminderTable
    {
        public Func<ReminderEntry, bool>? FailUpsert { get; set; }
        public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);
        public Task StopAsync(CancellationToken cancellationToken = default) => inner.StopAsync(cancellationToken);
        public Task<ReminderTableData> ReadRows(GrainId grainId) => inner.ReadRows(grainId);
        public Task<ReminderTableData> ReadRows(uint begin, uint end) => inner.ReadRows(begin, end);
        public Task<ReminderEntry?> ReadRow(GrainId grainId, string reminderName) => inner.ReadRow(grainId, reminderName);
        public Task<bool> RemoveRow(GrainId grainId, string reminderName, string eTag) => inner.RemoveRow(grainId, reminderName, eTag);
        public Task TestOnlyClearTable() => inner.TestOnlyClearTable();

        public Task<string?> UpsertRow(ReminderEntry entry)
        {
            if (FailUpsert is { } fail && fail(entry))
            {
                FailUpsert = null;
                throw new InvalidOperationException("injected reminder fault");
            }
            return inner.UpsertRow(entry);
        }
    }

    private sealed class Silo : IAsyncDisposable
    {
        public required IHost Host { get; init; }
        public required OrleansInboxStore Store { get; init; }
        public required FaultyGrainStorage Storage { get; init; }
        public FlakyReminderTable Reminders => (FlakyReminderTable)Host.Services.GetRequiredService<IReminderTable>();
        public IngressLaneCapacity Capacity => Host.Services.GetRequiredService<IngressLaneCapacity>();
        public IGrainFactory Grains => Host.Services.GetRequiredService<IGrainFactory>();

        public async ValueTask DisposeAsync()
        {
            try { await Host.StopAsync(); } catch { }
            Host.Dispose();
        }
    }

    private static async Task<Silo> StartSilo(IIngressLaneExecutor executor, IngressBindingEntry binding, TimeSpan? callTimeout = null)
    {
        var settings = new OrleansInboxSettings(IngressInboxOptions.From(binding), callTimeout ?? TimeSpan.FromSeconds(30), "silo-1");
        var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo => silo
                .UseLocalhostClustering(siloPort: GetFreePort(), gatewayPort: GetFreePort())
                .AddMemoryGrainStorage("AutoOrgStoreInner")
                .UseInMemoryReminderService())
            .ConfigureServices(services =>
            {
                services.AddSingleton(settings);
                services.AddSingleton(executor);
                services.AddSingleton<IngressLaneCapacity>();
                services.AddKeyedSingleton<IGrainStorage>("AutoOrgStore",
                    (sp, _) => new FaultyGrainStorage(sp.GetRequiredKeyedService<IGrainStorage>("AutoOrgStoreInner")));
                var table = services.Last(d => d.ServiceType == typeof(IReminderTable));
                services.AddSingleton<IReminderTable>(sp => new FlakyReminderTable((IReminderTable)(table.ImplementationInstance
                    ?? table.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, table.ImplementationType!))));
            })
            .Build();
        await host.StartAsync();
        return new Silo
        {
            Host = host,
            Store = new OrleansInboxStore(host.Services.GetRequiredService<IGrainFactory>(), settings),
            Storage = (FaultyGrainStorage)host.Services.GetRequiredKeyedService<IGrainStorage>("AutoOrgStore")
        };
    }

    private static InboxEntry OrleansEntry(string envelopeId, string key, string body = "b", string scope = "OrlOrg", string target = "Front",
        string? text = null) => new(
        scope,
        new OrgEnvelope(envelopeId, $"c-{envelopeId}", "Client", target, "Kick",
            text is null ? new Dictionary<string, object?> { ["id"] = key } : new Dictionary<string, object?> { ["id"] = key, ["text"] = text }),
        IngressLane.EncodeLengthPrefixed(IngressLane.ActorKind, target, key),
        0,
        new InboxAdmissionInfo(InboxEntryCodec.Truncate(DateTimeOffset.UtcNow), "silo-1", InboxEntryCodec.Sha256Hex(body)),
        InboxEntryCodec.Sha256Hex($"receipt:{envelopeId}"));

    private static readonly InboxLimits OrleansLimits = new(MaxLaneDepth: 3, MaxDepth: 100);

    private static async Task<InboxEntry> TerminalAsync(OrleansInboxStore store, string envelopeId, string scope = "OrlOrg")
    {
        InboxEntry? entry = null;
        await EventuallyAsync(async () => (entry = await store.GetAsync(scope, envelopeId)) is { } e && InboxStatus.IsTerminal(e.Status),
            $"{envelopeId} to finish");
        return entry!;
    }

    [Fact]
    public async Task Orleans_LanesAreFifoPerKey_ParallelAcrossKeys_AndAdmissionDedupes()
    {
        var executor = new ScriptedLaneExecutor();
        executor.Gates["A1"] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var silo = await StartSilo(executor, new IngressBindingEntry(Inbox: "on"));
        var store = silo.Store;

        foreach (var id in new[] { "A1", "A2", "A3" })
            Assert.Equal(InboxAdmitDecision.Admitted, (await store.TryAdmitAsync(OrleansEntry(id, "A"), OrleansLimits)).Decision);
        var b1 = await store.TryAdmitAsync(OrleansEntry("B1", "B"), OrleansLimits);
        Assert.Equal((InboxAdmitDecision.Admitted, 0L), (b1.Decision, b1.LanePosition));

        // B drains while A's head is held: lanes are independent, one entry in flight per lane.
        Assert.Equal(InboxStatus.Completed, (await TerminalAsync(store, "B1")).Status);
        Assert.Equal(InboxStatus.Leased, (await store.GetAsync("OrlOrg", "A1"))!.Status);
        Assert.Equal(2L, await store.LanePositionAsync("OrlOrg", "A3"));
        Assert.Equal(InboxAdmitDecision.LaneFull, (await store.TryAdmitAsync(OrleansEntry("A4", "A"), OrleansLimits)).Decision);

        var duplicate = await store.TryAdmitAsync(OrleansEntry("A2", "A"), OrleansLimits);
        Assert.Equal((InboxAdmitDecision.Duplicate, 1L), (duplicate.Decision, duplicate.LanePosition));
        Assert.Equal(InboxAdmitDecision.Conflict, (await store.TryAdmitAsync(OrleansEntry("A2", "A", body: "other"), OrleansLimits)).Decision);
        Assert.Equal("A2", (await store.FindByReceiptAsync("OrlOrg", InboxEntryCodec.Sha256Hex("receipt:A2")))!.EnvelopeId);
        Assert.Null(await store.FindByReceiptAsync("OrlOrg", InboxEntryCodec.Sha256Hex("receipt:nope")));
        var stats = await store.StatsAsync("OrlOrg");
        Assert.Equal(3, stats.Depth);
        Assert.Equal(IngressLane.EncodeLengthPrefixed(IngressLane.ActorKind, "Front", "A"), Assert.Single(stats.TopLanes).LaneKey);

        executor.Gates["A1"].SetResult();
        foreach (var id in new[] { "A1", "A2", "A3" })
        {
            var done = await TerminalAsync(store, id);
            Assert.Equal((InboxStatus.Completed, InboxOutcome.Committed, "silo-1"), (done.Status, done.Outcome, done.ExecutedPod));
            Assert.NotNull(done.ExpiresAtUtc);
        }
        Assert.Equal(["A1", "A2", "A3"], executor.Started.Where(id => id.StartsWith('A')));
        Assert.Equal(2, executor.MaxRunning);
        Assert.Equal(InboxAdmitDecision.Duplicate, (await store.TryAdmitAsync(OrleansEntry("A1", "A"), OrleansLimits)).Decision);
        Assert.Null(await store.LanePositionAsync("OrlOrg", "A1"));

        var output = new InboxOutput("emit:A1:0:External:Done", "c-A1", "Front", "Done", new Dictionary<string, object?> { ["n"] = 1 }, DateTimeOffset.UtcNow);
        await store.AppendOutputAsync("OrlOrg", output);
        await store.AppendOutputAsync("OrlOrg", output with { Payload = new Dictionary<string, object?> { ["n"] = 2 } });
        var outputs = await store.ListOutputsAsync("OrlOrg", "c-A1", DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Equal(1, Assert.Single(outputs).Payload["n"]);
        Assert.Empty(await store.ListOutputsAsync("OrlOrg", "c-A1", DateTimeOffset.UtcNow.AddMinutes(1)));
    }

    [Fact]
    public async Task Orleans_RetriesFailuresDeadLettersAndRequeues_WithBlockLane()
    {
        var executor = new ScriptedLaneExecutor();
        var attempts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var poisoned = true;
        executor.Result = e => (e.EnvelopeId, attempts.AddOrUpdate(e.EnvelopeId, 1, (_, n) => n + 1)) switch
        {
            ("F1", _) => IngressExecution.Fail(InboxOutcome.AclDenied, "ACL Deny"),
            ("R1", 1) => throw new TimeoutException("transient"),
            ("P1", _) when poisoned => throw new InvalidOperationException("poison"),
            _ => IngressExecution.Completed(InboxOutcome.Committed)
        };
        await using var silo = await StartSilo(executor, new IngressBindingEntry(Inbox: "on", MaxAttempts: 2,
            RetryBackoffMinSeconds: 0.05, RetryBackoffMaxSeconds: 0.1, OnPoison: "block_lane"));
        var store = silo.Store;

        foreach (var (id, key) in new[] { ("F1", "F"), ("R1", "R"), ("P1", "P"), ("P2", "P") })
            await store.TryAdmitAsync(OrleansEntry(id, key), OrleansLimits);

        var failed = await TerminalAsync(store, "F1");
        Assert.Equal((InboxStatus.Failed, InboxOutcome.AclDenied, 1), (failed.Status, failed.Outcome, failed.Attempts));
        var retried = await TerminalAsync(store, "R1");
        Assert.Equal((InboxStatus.Completed, 2), (retried.Status, retried.Attempts));

        var dead = await TerminalAsync(store, "P1");
        Assert.Equal((InboxStatus.Dead, 2, "poison"), (dead.Status, dead.Attempts, dead.LastError));
        await Task.Delay(300);
        Assert.Equal(InboxStatus.Queued, (await store.GetAsync("OrlOrg", "P2"))!.Status);
        Assert.Equal(["P1"], (await store.ListAsync("OrlOrg", InboxStatus.Dead, null, 10)).Entries.Select(e => e.EnvelopeId));
        Assert.Equal(["P2"], (await store.ListAsync("OrlOrg", InboxStatus.Queued, null, 10)).Entries.Select(e => e.EnvelopeId));
        Assert.False(await store.CancelAsync("OrlOrg", "P1", TimeSpan.FromHours(1)));

        poisoned = false;
        Assert.True(await store.RequeueAsync("OrlOrg", "P1"));
        Assert.Equal(InboxStatus.Completed, (await TerminalAsync(store, "P1")).Status);
        Assert.Equal(InboxStatus.Completed, (await TerminalAsync(store, "P2")).Status);
        Assert.Equal(["P1", "P1", "P1", "P2"], executor.Started.Where(id => id.StartsWith('P')));
        Assert.Empty((await store.ListAsync("OrlOrg", InboxStatus.Dead, null, 10)).Entries);
        Assert.True(await store.DeleteAsync("OrlOrg", "P2"));
        Assert.Null(await store.GetAsync("OrlOrg", "P2"));
        Assert.Null(await store.FindByReceiptAsync("OrlOrg", InboxEntryCodec.Sha256Hex("receipt:P2")));
    }

    [Fact]
    public async Task Orleans_LaneDrainResumesAfterTheLaneGrainIsDeactivated()
    {
        var executor = new ScriptedLaneExecutor();
        executor.Gates["D1"] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var silo = await StartSilo(executor, new IngressBindingEntry(Inbox: "on"));
        var store = silo.Store;
        await store.TryAdmitAsync(OrleansEntry("D1", "D"), OrleansLimits);
        await store.TryAdmitAsync(OrleansEntry("D2", "D"), OrleansLimits);
        await Eventually(() => executor.Started.Contains("D1"), "the head to start");

        var mgmt = silo.Grains.GetGrain<IManagementGrain>(0);
        async Task<int> LaneActivations() => (await mgmt.GetSimpleGrainStatistics())
            .Where(s => s.GrainType.Contains(nameof(IngressLaneGrain), StringComparison.Ordinal)).Sum(s => s.ActivationCount);
        await mgmt.ForceActivationCollection(TimeSpan.Zero);
        await EventuallyAsync(async () => await LaneActivations() == 0, "the lane grain to deactivate");
        executor.Gates["D1"].SetResult();
        await Task.Delay(300);

        // The persisted head is still leased; the next activation (here: a position read) resumes the drain.
        Assert.NotNull(await silo.Grains.GetGrain<IIngressLaneGrain>(OrleansInboxKeys.Join("OrlOrg", IngressLane.EncodeLengthPrefixed(IngressLane.ActorKind, "Front", "D"))).ListAsync());
        Assert.Equal(InboxStatus.Completed, (await TerminalAsync(store, "D1")).Status);
        Assert.Equal(InboxStatus.Completed, (await TerminalAsync(store, "D2")).Status);
        var order = executor.Started.Where(id => id.StartsWith('D')).ToList();
        Assert.Equal("D2", order[^1]);
        Assert.Equal("D1", order[0]);
    }

    /// <summary>
    /// The terminal receipt write fails once. The lane must keep the finished head until its receipt durably records
    /// it; otherwise the persisted receipt stays `leased` forever (sync waiters time out, retries dedupe to it, no expiry).
    /// </summary>
    [Fact]
    public async Task Orleans_AFailedTerminalReceiptWrite_IsRetriedBeforeTheLaneDropsTheHead()
    {
        var executor = new ScriptedLaneExecutor();
        await using var silo = await StartSilo(executor, new IngressBindingEntry(Inbox: "on"));
        silo.Storage.FailWrite = (name, state) => name == "ingressReceipt"
            && state is IngressReceiptState { EntryJson: { } json } && InboxEntryCodec.Parse(json).Status == InboxStatus.Completed;
        await silo.Store.TryAdmitAsync(OrleansEntry("W1", "W"), OrleansLimits);
        await Eventually(() => silo.Storage.Failures == 1, "the completed receipt write to fail");
        var lane = silo.Grains.GetGrain<IIngressLaneGrain>(OrleansInboxKeys.Join("OrlOrg", IngressLane.EncodeLengthPrefixed(IngressLane.ActorKind, "Front", "W")));
        await EventuallyAsync(async () => (await lane.ListAsync()).Count == 0, "the lane to drop the finished head");

        // Only persisted state counts: fresh activations read the receipt back from storage.
        await silo.Grains.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero);
        var done = await TerminalAsync(silo.Store, "W1");
        Assert.Equal((InboxStatus.Completed, InboxOutcome.Committed), (done.Status, done.Outcome));
        Assert.NotNull(done.ExpiresAtUtc);
        Assert.Equal(["W1"], executor.Started);
    }

    [Fact]
    public async Task Orleans_OutputLogs_ArePrunedByTheirRetentionReminder_AndClearedWhenEmpty()
    {
        await using var silo = await StartSilo(new ScriptedLaneExecutor(), new IngressBindingEntry(Inbox: "on"));
        var retention = IngressInboxOptions.From(new IngressBindingEntry(Inbox: "on")).DedupRetention;
        var expired = DateTimeOffset.UtcNow - retention - TimeSpan.FromMinutes(5);
        InboxOutput Output(string envelopeId, string correlationId, DateTimeOffset at)
            => new($"emit:{envelopeId}:0:External:Done", correlationId, "Front", "Done", new Dictionary<string, object?> { ["n"] = 1 }, at);
        await silo.Store.AppendOutputAsync("OrlOrg", Output("X1", "c-X", expired));
        await silo.Store.AppendOutputAsync("OrlOrg", Output("Y2", "c-Y", DateTimeOffset.UtcNow));
        // Appended last, so the append's own pruning keeps it: only the reminder removes it.
        await silo.Store.AppendOutputAsync("OrlOrg", Output("Y1", "c-Y", expired));

        var reminders = silo.Host.Services.GetRequiredService<IReminderTable>();
        var tick = new TickStatus(DateTime.UtcNow, TimeSpan.FromMinutes(1), DateTime.UtcNow);
        foreach (var correlationId in new[] { "c-X", "c-Y" })
        {
            var grain = silo.Grains.GetGrain<IIngressOutputGrain>(OrleansInboxKeys.Join("OrlOrg", correlationId));
            Assert.NotNull(await reminders.ReadRow(grain.GetGrainId(), IngressOutputGrain.ExpireReminder));
            await grain.AsReference<IRemindable>().ReceiveReminder(IngressOutputGrain.ExpireReminder, tick);
        }

        Assert.Empty(await silo.Store.ListOutputsAsync("OrlOrg", "c-X", DateTimeOffset.MinValue));
        var kept = Assert.Single(await silo.Store.ListOutputsAsync("OrlOrg", "c-Y", DateTimeOffset.MinValue));
        Assert.Equal("emit:Y2:0:External:Done", kept.EnvelopeId);
        Assert.Equal(1, silo.Storage.Clears.GetValueOrDefault("ingressOutputs"));
        Assert.Null(await reminders.ReadRow(silo.Grains.GetGrain<IIngressOutputGrain>(OrleansInboxKeys.Join("OrlOrg", "c-X")).GetGrainId(), IngressOutputGrain.ExpireReminder));
        Assert.NotNull(await reminders.ReadRow(silo.Grains.GetGrain<IIngressOutputGrain>(OrleansInboxKeys.Join("OrlOrg", "c-Y")).GetGrainId(), IngressOutputGrain.ExpireReminder));
    }

    private static IIngressLaneGrain LaneOf(Silo silo, string key, string target = "Front")
        => silo.Grains.GetGrain<IIngressLaneGrain>(OrleansInboxKeys.Join("OrlOrg", IngressLane.EncodeLengthPrefixed(IngressLane.ActorKind, target, key)));

    /// <summary>
    /// The lane's write fails once while admitting. The lane must restore what storage holds, so the client's retry
    /// persists the entry, arms the reminder, and drains it (instead of finding it in memory and returning early).
    /// </summary>
    [Fact]
    public async Task Orleans_AFailedLaneWrite_RestoresTheLane_SoTheRetriedAdmissionPersistsAndDrains()
    {
        var executor = new ScriptedLaneExecutor();
        await using var silo = await StartSilo(executor, new IngressBindingEntry(Inbox: "on"));
        silo.Storage.FailWrite = (name, state) => name == "ingressLane" && state is IngressLaneState { Entries.Count: > 0 };
        await Assert.ThrowsAnyAsync<Exception>(() => silo.Store.TryAdmitAsync(OrleansEntry("L1", "L"), OrleansLimits));
        Assert.Empty(await LaneOf(silo, "L").ListAsync());

        Assert.Equal(InboxAdmitDecision.Duplicate, (await silo.Store.TryAdmitAsync(OrleansEntry("L1", "L"), OrleansLimits)).Decision);
        Assert.Equal(InboxStatus.Completed, (await TerminalAsync(silo.Store, "L1")).Status);
        Assert.Equal(["L1"], executor.Started);
    }

    /// <summary>The drain reminder fails to register after the lane write succeeded: the retried admission re-arms it and kicks the drain.</summary>
    [Fact]
    public async Task Orleans_AFailedDrainReminderRegistration_IsReestablishedByTheRetriedAdmission()
    {
        var executor = new ScriptedLaneExecutor();
        executor.Gates["M1"] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var silo = await StartSilo(executor, new IngressBindingEntry(Inbox: "on"));
        silo.Reminders.FailUpsert = entry => entry.ReminderName == IngressLaneGrain.DrainReminder;
        await Assert.ThrowsAnyAsync<Exception>(() => silo.Store.TryAdmitAsync(OrleansEntry("M1", "M"), OrleansLimits));
        await Task.Delay(200);
        Assert.Empty(executor.Started);

        Assert.Equal(InboxAdmitDecision.Duplicate, (await silo.Store.TryAdmitAsync(OrleansEntry("M1", "M"), OrleansLimits)).Decision);
        await Eventually(() => executor.Started.Contains("M1"), "the retried admission to kick the drain");
        Assert.NotNull(await silo.Host.Services.GetRequiredService<IReminderTable>().ReadRow(LaneOf(silo, "M").GetGrainId(), IngressLaneGrain.DrainReminder));
        executor.Gates["M1"].SetResult();
        Assert.Equal(InboxStatus.Completed, (await TerminalAsync(silo.Store, "M1")).Status);
    }

    /// <summary>Neither a scope secret nor an output whose write failed is served from memory afterwards.</summary>
    [Fact]
    public async Task Orleans_AFailedSecretOrOutputWrite_IsNotServedFromMemory()
    {
        await using var silo = await StartSilo(new ScriptedLaneExecutor(), new IngressBindingEntry(Inbox: "on"));
        var scope = silo.Grains.GetGrain<IIngressScopeGrain>("OrlOrg");
        silo.Storage.FailWrite = (name, _) => name == "ingressScope";
        await Assert.ThrowsAnyAsync<Exception>(() => scope.GetSecretAsync());
        var secret = await scope.GetSecretAsync();

        var output = new InboxOutput("emit:O1:0:External:Done", "c-O1", "Front", "Done", new Dictionary<string, object?> { ["n"] = 1 }, DateTimeOffset.UtcNow);
        silo.Storage.FailWrite = (name, _) => name == "ingressOutputs";
        await Assert.ThrowsAnyAsync<Exception>(() => silo.Store.AppendOutputAsync("OrlOrg", output));
        await silo.Store.AppendOutputAsync("OrlOrg", output);

        await silo.Grains.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero);
        Assert.Equal(secret, await scope.GetSecretAsync());
        Assert.Single(await silo.Store.ListOutputsAsync("OrlOrg", "c-O1", DateTimeOffset.MinValue));
    }

    private const string BudgetAgentSource = """
        org BudgetAgentOrg version "1.0.0" {
          msg Ask(topic: Str)
          role Ops { sla: 1h on_timeout -> default_reject }
          budget Cap {
            max_tokens_per_correlation: 10
            on_exceeded: halt
          }
          agent Helper thread_by(topic) {
            harness { model: tier("m"), max_turns: 2 }
            memory_groups: []
            tools: []
            decisions: []
            receives: [Ask]
            emits: []
            escalates_to: Ops
            directive: "answer"
          }
        }
        """;

    [Fact]
    public async Task Orleans_AnAgentHeadTheBudgetRefused_Fails()
    {
        await using var engine = new OrgFabricEngine(Bundle(BudgetAgentSource), ProofPolicy.DevBfs, Config(), [], new AutoApproveHumanHandler());
        engine.Budgets.RecordUsage("c-over", 1_000, 0);
        var executor = new OrleansIngressExecutor(null!, engine, "silo-1");
        var entry = new InboxEntry("BudgetAgentOrg",
            new OrgEnvelope("over", "c-over", "Client", "Helper", "Ask", new Dictionary<string, object?> { ["topic"] = "T" }),
            "4:free;4:over", 0, new InboxAdmissionInfo(DateTimeOffset.UtcNow, "silo-1", "b"), "r");
        var result = await executor.ExecuteAsync(entry, CancellationToken.None);
        Assert.Equal((true, InboxOutcome.BudgetExceeded), (result.Failed, result.Outcome));
        Assert.Equal("Budget exceeded for correlation 'c-over' at 'Helper'.", result.Error);
    }

    /// <summary>Several large payloads queued in one lane: the lane state holds them without payloads, and each head still runs with its payload.</summary>
    [Fact]
    public async Task Orleans_LaneStateSize_DoesNotDependOnPayloadSize()
    {
        var executor = new ScriptedLaneExecutor();
        executor.Gates["P1"] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var lengths = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        executor.Result = e =>
        {
            lengths[e.EnvelopeId] = ((string)e.Envelope.Payload["text"]!).Length;
            return IngressExecution.Completed(InboxOutcome.Committed, "silo-1");
        };
        await using var silo = await StartSilo(executor, new IngressBindingEntry(Inbox: "on"));
        var text = new string('x', 512 * 1024);
        foreach (var id in new[] { "P1", "P2", "P3" })
            Assert.Equal(InboxAdmitDecision.Admitted, (await silo.Store.TryAdmitAsync(OrleansEntry(id, "P", text: text), OrleansLimits)).Decision);
        Assert.Equal(3, (await LaneOf(silo, "P").ListAsync()).Count);
        Assert.Equal(text, (await silo.Store.ListAsync("OrlOrg", InboxStatus.Queued, null, 10)).Entries.Single(e => e.EnvelopeId == "P3").Envelope.Payload["text"]);

        executor.Gates["P1"].SetResult();
        foreach (var id in new[] { "P1", "P2", "P3" })
            Assert.Equal(text, (await TerminalAsync(silo.Store, id)).Envelope.Payload["text"]);
        Assert.All(new[] { "P1", "P2", "P3" }, id => Assert.Equal(text.Length, lengths[id]));
        Assert.InRange(silo.Storage.MaxLaneStateBytes, 1, 16 * 1024);
    }

    /// <summary>A burst across many keys stays within `dispatch_concurrency` and each target's `max_concurrency`.</summary>
    [Fact]
    public async Task Orleans_ABurstAcrossManyKeys_StaysWithinTheDispatchAndTargetLimits()
    {
        var running = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var peak = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var executor = new ScriptedLaneExecutor
        {
            Result = e =>
            {
                var now = running.AddOrUpdate(e.Envelope.Target, 1, (_, n) => n + 1);
                peak.AddOrUpdate(e.Envelope.Target, now, (_, n) => Math.Max(n, now));
                running.AddOrUpdate(e.Envelope.Target, 0, (_, n) => n - 1);
                return IngressExecution.Completed(InboxOutcome.Committed, "silo-1");
            }
        };
        var binding = new IngressBindingEntry(Inbox: "on", DispatchConcurrency: 3,
            Targets: new Dictionary<string, IngressTargetEntry> { ["Front"] = new(MaxConcurrency: 1) });
        await using var silo = await StartSilo(executor, binding);
        var ids = new List<string>();
        for (var k = 0; k < 8; k++)
            foreach (var target in new[] { "Front", "Back" })
                ids.Add($"{target}-{k}");
        // Hold every execution open so the burst saturates the dispatch limit regardless of runner speed.
        foreach (var id in ids) executor.Gates[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var id in ids)
            await silo.Store.TryAdmitAsync(OrleansEntry(id, $"k{id.Split('-')[1]}", target: id.Split('-')[0]), OrleansLimits);

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (executor.Started.Count < 3 && DateTime.UtcNow < deadline) await Task.Delay(20);
        await Task.Delay(200);
        Assert.Equal(3, executor.Started.Count);
        Assert.Single(executor.Started, id => id.StartsWith("Front-", StringComparison.Ordinal));

        foreach (var gate in executor.Gates.Values) gate.TrySetResult();
        foreach (var id in ids) Assert.Equal(InboxStatus.Completed, (await TerminalAsync(silo.Store, id)).Status);
        Assert.Equal(3, executor.MaxRunning);
        Assert.Equal(3, silo.Capacity.Usage.MaxRunning);
        Assert.Equal(1, peak["Front"]);
        Assert.Equal(0, silo.Capacity.Usage.Running);
    }

    /// <summary>An execution slower than the call timeout is not retried or overtaken while it still runs: it runs once, and its lane stays in order.</summary>
    [Fact]
    public async Task Orleans_AHeadSlowerThanTheCallTimeout_RunsOnce_AndKeepsTheLaneInOrder()
    {
        var executor = new ScriptedLaneExecutor();
        executor.Gates["S1"] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var silo = await StartSilo(executor, new IngressBindingEntry(Inbox: "on", RetryBackoffMinSeconds: 0.01, RetryBackoffMaxSeconds: 0.02),
            callTimeout: TimeSpan.FromMilliseconds(200));
        await silo.Store.TryAdmitAsync(OrleansEntry("S1", "S"), OrleansLimits);
        await silo.Store.TryAdmitAsync(OrleansEntry("S2", "S"), OrleansLimits);
        await Eventually(() => executor.Started.Contains("S1"), "the slow head to start");
        await Task.Delay(1200);
        Assert.Equal(["S1"], executor.Started);
        Assert.Equal(InboxStatus.Leased, (await silo.Store.GetAsync("OrlOrg", "S1"))!.Status);

        executor.Gates["S1"].SetResult();
        var s1 = await TerminalAsync(silo.Store, "S1");
        Assert.Equal((InboxStatus.Completed, 1), (s1.Status, s1.Attempts));
        Assert.Equal(InboxStatus.Completed, (await TerminalAsync(silo.Store, "S2")).Status);
        Assert.Equal(["S1", "S2"], executor.Started);
    }

    /// <summary>The cancelled receipt write fails: the lane keeps its cancellation marker and records it on the receipt itself.</summary>
    [Fact]
    public async Task Orleans_ACancellationWhoseReceiptWriteFailed_IsCompletedByTheLane()
    {
        var executor = new ScriptedLaneExecutor();
        executor.Gates["C1"] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var silo = await StartSilo(executor, new IngressBindingEntry(Inbox: "on"));
        await silo.Store.TryAdmitAsync(OrleansEntry("C1", "C"), OrleansLimits);
        await silo.Store.TryAdmitAsync(OrleansEntry("C2", "C"), OrleansLimits);
        await Eventually(() => executor.Started.Contains("C1"), "the head to start");

        silo.Storage.FailWrite = (name, state) => name == "ingressReceipt"
            && state is IngressReceiptState { EntryJson: { } json } && InboxEntryCodec.Parse(json).Status == InboxStatus.Cancelled;
        await Assert.ThrowsAnyAsync<Exception>(() => silo.Store.CancelAsync("OrlOrg", "C2", TimeSpan.FromHours(1)));
        var cancelled = await TerminalAsync(silo.Store, "C2");
        Assert.Equal(InboxStatus.Cancelled, cancelled.Status);
        Assert.NotNull(cancelled.ExpiresAtUtc);
        Assert.Equal(["C1"], (await LaneOf(silo, "C").ListAsync()).Select(j => InboxEntryCodec.Parse(j).EnvelopeId));

        executor.Gates["C1"].SetResult();
        Assert.Equal(InboxStatus.Completed, (await TerminalAsync(silo.Store, "C1")).Status);
        await EventuallyAsync(async () => (await LaneOf(silo, "C").ListAsync()).Count == 0, "the lane to empty");
        Assert.Equal(["C1"], executor.Started);
    }

    /// <summary>The scope grain's lane index survives its deactivation: stats, the admin list, and `max_depth` still see every lane.</summary>
    [Fact]
    public async Task Orleans_TheScopeLaneIndex_SurvivesDeactivation()
    {
        var executor = new ScriptedLaneExecutor();
        foreach (var id in new[] { "I1", "J1" }) executor.Gates[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var silo = await StartSilo(executor, new IngressBindingEntry(Inbox: "on"));
        foreach (var (id, key) in new[] { ("I1", "I"), ("I2", "I"), ("J1", "J") })
            await silo.Store.TryAdmitAsync(OrleansEntry(id, key), OrleansLimits);
        await Eventually(() => executor.Started.Contains("I1") && executor.Started.Contains("J1"), "both heads to start");

        var mgmt = silo.Grains.GetGrain<IManagementGrain>(0);
        async Task<int> ScopeActivations() => (await mgmt.GetSimpleGrainStatistics())
            .Where(s => s.GrainType.Contains(nameof(IngressScopeGrain), StringComparison.Ordinal)).Sum(s => s.ActivationCount);
        await mgmt.ForceActivationCollection(TimeSpan.Zero);
        await EventuallyAsync(async () => await ScopeActivations() == 0, "the scope grain to deactivate");

        await EventuallyAsync(async () => (await silo.Store.StatsAsync("OrlOrg")) is { Depth: 3, Lanes: 2 }, "the stats to cover both lanes again");
        Assert.Equal(["I1", "I2", "J1"], (await silo.Store.ListAsync("OrlOrg", null, null, 10)).Entries.Select(e => e.EnvelopeId));
        Assert.Equal(InboxAdmitDecision.ScopeFull, (await silo.Store.TryAdmitAsync(OrleansEntry("K1", "K"), new InboxLimits(3, 3))).Decision);
        foreach (var gate in executor.Gates.Values) gate.TrySetResult();
    }

    private const string OrleansInboxSource = """
        org OrlInboxOrg version "1.0.0" {
          msg Kick(id: Id, n: Int)
          msg Done(id: Id, n: Int)
          actor Front keyed_by(id: Id) {
            state {
              last: Int = 0
              ordered: Int = 0
            }
            on k: Kick from Client {
              if k.n == last + 1 {
                ordered = ordered + 1
              }
              last = k.n
              emit Done(k.id, k.n) -> External
            }
          }
        }
        """;

    [Fact]
    public async Task Orleans_Appliance_UsesTheInboxHttpContract_AndLogsExternalEmitsFromGrains()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-inbox-orleans-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var specPath = Path.Combine(dir, "org.aorg");
            await File.WriteAllTextAsync(specPath, OrleansInboxSource);
            var tomlPath = Path.Combine(dir, "aorg.toml");
            await File.WriteAllTextAsync(tomlPath, "[server]\norleans_response_timeout_sec = 20\n\n[ingress]\ninbox = \"on\"\n");
            var port = GetFreePort();
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = tomlPath, ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
                ClusterMode = "orleans", OrleansUseLocalhost = true, Port = port, BindHost = "127.0.0.1", PodIp = "127.0.0.1",
                OrleansSiloPort = GetFreePort(), OrleansGatewayPort = GetFreePort()
            });
            Assert.NotNull(server.Inbox);
            await server.App.StartAsync();
            try
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(60) };
                HttpRequestMessage KickReq(string envelopeId, string key, int n, string? prefer = null)
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/Front/Kick")
                    {
                        Content = Json(new { sender = "Client", correlationId = $"c-{envelopeId}", envelopeId, payload = new { id = key, n } })
                    };
                    if (prefer is not null) req.Headers.Add("Prefer", prefer);
                    return req;
                }

                var sync = await http.SendAsync(KickReq("o-1", "K", 1));
                Assert.Equal(HttpStatusCode.OK, sync.StatusCode);
                var syncBody = await Body(sync);
                Assert.Equal(("completed", "committed"), (syncBody.GetProperty("status").GetString(), syncBody.GetProperty("outcome").GetString()));
                var syncReceiptId = syncBody.GetProperty("receiptId").GetString()!;
                JsonElement output = default;
                await EventuallyAsync(async () =>
                {
                    var r = await Body(await http.GetAsync($"/v1/inbox/{syncReceiptId}"));
                    Assert.True(r.GetProperty("outputsComplete").GetBoolean());
                    var outs = r.GetProperty("externalOutputs").EnumerateArray().ToList();
                    if (outs.Count != 1) return false;
                    output = outs[0].Clone();
                    return true;
                }, "sync root external output to flush asynchronously");
                Assert.Equal(("Front", "Done", 1), (output.GetProperty("sender").GetString(), output.GetProperty("msgType").GetString(),
                    output.GetProperty("payload").GetProperty("n").GetInt32()));

                var receipts = new List<string>();
                for (var n = 2; n <= 4; n++)
                {
                    var accepted = await http.SendAsync(KickReq($"o-{n}", "K", n, prefer: "respond-async"));
                    Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
                    var receiptId = (await Body(accepted)).GetProperty("receiptId").GetString()!;
                    Assert.Equal($"/v1/inbox/{receiptId}", accepted.Headers.Location!.OriginalString);
                    receipts.Add(receiptId);
                }
                foreach (var receiptId in receipts)
                {
                    var poll = new HttpRequestMessage(HttpMethod.Get, $"/v1/inbox/{receiptId}");
                    poll.Headers.Add("Prefer", "wait=20");
                    var receipt = await Body(await http.SendAsync(poll));
                    Assert.Equal("completed", receipt.GetProperty("status").GetString());
                    Assert.True(receipt.GetProperty("outputsComplete").GetBoolean());
                    await EventuallyAsync(async () =>
                    {
                        var r = await Body(await http.GetAsync($"/v1/inbox/{receiptId}"));
                        return r.GetProperty("externalOutputs").GetArrayLength() == 1;
                    }, $"receipt {receiptId} external output to flush");
                }
                var fields = (await Body(await http.GetAsync("/v1/state/Front/K"))).GetProperty("fields");
                Assert.Equal((4, 4), (fields.GetProperty("last").GetInt32(), fields.GetProperty("ordered").GetInt32()));

                var replay = await http.SendAsync(KickReq("o-1", "K", 1));
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                Assert.Equal("true", replay.Headers.GetValues("X-AutoOrg-Idempotent-Replay").Single());
                Assert.Equal(syncBody.GetProperty("receiptId").GetString(), (await Body(replay)).GetProperty("receiptId").GetString());
                var conflict = await http.SendAsync(KickReq("o-1", "K", 9));
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/External/Kick")
                {
                    Content = Json(new { sender = "Client", payload = new { id = "K", n = 1 } })
                })).StatusCode);

                var stats = await Body(await http.GetAsync("/v1/inbox/stats"));
                Assert.Contains("self-drain", stats.GetProperty("capabilities").GetString());
                var health = (await Body(await http.GetAsync("/healthz"))).GetProperty("ingress").GetProperty("inbox");
                Assert.True(health.GetProperty("enabled").GetBoolean());
            }
            finally { await server.App.StopAsync(); }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task OrleansInbox_ReleasesLaneAtCommit_WhileOutboxFlushesAsynchronously()
    {
        var flushStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new ScriptedLaneExecutor();
        executor.Result = entry =>
        {
            if (entry.EnvelopeId == "commit-1")
                return IngressExecution.HandedOff(InboxOutcome.Committed, "silo-1", async _ =>
                {
                    flushStarted.TrySetResult();
                    await releaseFlush.Task.WaitAsync(TimeSpan.FromSeconds(10));
                });
            secondCommitted.TrySetResult();
            return IngressExecution.Completed(InboxOutcome.Committed, "silo-1");
        };

        await using var silo = await StartSilo(executor, new IngressBindingEntry(Inbox: "on", LaneRelease: "handoff"));
        await silo.Store.TryAdmitAsync(OrleansEntry("commit-1", "K"), new InboxLimits(10, 100));
        await silo.Store.TryAdmitAsync(OrleansEntry("commit-2", "K"), new InboxLimits(10, 100));

        // commit-1's deferred flush is blocked, yet commit-2 on the SAME lane must run right after commit-1's handoff!
        await flushStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await secondCommitted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var mid = await silo.Store.GetAsync("OrlOrg", "commit-1");
        Assert.Equal(InboxStatus.HandedOff, mid!.Status);

        releaseFlush.TrySetResult();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        InboxEntry? done = null;
        while (DateTime.UtcNow < deadline)
        {
            done = await silo.Store.GetAsync("OrlOrg", "commit-1");
            if (done is { Status: InboxStatus.Completed, OutputsComplete: true }) break;
            await Task.Delay(25);
        }
        Assert.True(done is { Status: InboxStatus.Completed, OutputsComplete: true },
            $"Expected commit-1 to complete after flush, got status={done?.Status}, outputsComplete={done?.OutputsComplete}");
    }

    /// <summary>
    /// If registering the drain reminder fails during admission, the lane must NOT persist the entry without a
    /// reminder; and after a silo/activation interruption mid-drain, the drain reminder resumes the lane and clears
    /// its depth back to zero in the scope grain.
    /// </summary>
    [Fact]
    public async Task Orleans_LaneReminder_NeverPersistsWithoutReminder_AndResumesInterruptedDrain()
    {
        var executor = new ScriptedLaneExecutor();
        executor.Gates["R-fail-1"] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var silo = await StartSilo(executor, new IngressBindingEntry(Inbox: "on"));

        // Reminder failure during admission must not leave an un-reminded entry persisted in the lane.
        silo.Reminders.FailUpsert = entry => entry.ReminderName == IngressLaneGrain.DrainReminder;
        await Assert.ThrowsAnyAsync<Exception>(() => silo.Store.TryAdmitAsync(OrleansEntry("R-fail-1", "RKey"), OrleansLimits));
        Assert.Empty(await LaneOf(silo, "RKey").ListAsync());

        // Retried admission registers the reminder before persisting, and starts draining.
        Assert.Equal(InboxAdmitDecision.Duplicate, (await silo.Store.TryAdmitAsync(OrleansEntry("R-fail-1", "RKey"), OrleansLimits)).Decision);
        await Eventually(() => executor.Started.Contains("R-fail-1"), "the head to start");
        var lane = LaneOf(silo, "RKey");
        Assert.NotNull(await silo.Host.Services.GetRequiredService<IReminderTable>().ReadRow(lane.GetGrainId(), IngressLaneGrain.DrainReminder));

        // Simulate silo/activation loss while the entry is leased in flight.
        var mgmt = silo.Grains.GetGrain<IManagementGrain>(0);
        await mgmt.ForceActivationCollection(TimeSpan.Zero);
        await EventuallyAsync(async () => (await mgmt.GetSimpleGrainStatistics())
            .Where(s => s.GrainType.Contains(nameof(IngressLaneGrain), StringComparison.Ordinal)).Sum(s => s.ActivationCount) == 0,
            "the lane activation to be collected");
        executor.Gates["R-fail-1"].SetResult();

        // The durable DrainReminder tick wakes the lane, finishes draining, and clears scope stats to depth=0.
        var tick = new TickStatus(DateTime.UtcNow, TimeSpan.FromMinutes(1), DateTime.UtcNow);
        await lane.AsReference<IRemindable>().ReceiveReminder(IngressLaneGrain.DrainReminder, tick);

        Assert.Equal(InboxStatus.Completed, (await TerminalAsync(silo.Store, "R-fail-1")).Status);
        await EventuallyAsync(async () => (await silo.Store.StatsAsync("OrlOrg")).Depth == 0,
            "scope stats depth to return to 0 after reminder recovery");
    }

    /// <summary>
    /// If a one-way depth=0 report is lost during silo failover, the scope grain's stale-lane reconciliation probes
    /// the lane via RefreshAsync and clears the ghost depth=1 entry from /v1/inbox/stats.
    /// </summary>
    [Fact]
    public async Task Orleans_ScopeReconciliation_HealsStaleLaneDepthAfterLostReport()
    {
        var executor = new ScriptedLaneExecutor();
        await using var silo = await StartSilo(executor, new IngressBindingEntry(Inbox: "on"));
        var laneKey = IngressLane.EncodeLengthPrefixed(IngressLane.ActorKind, "Front", "GhostKey");
        var scope = silo.Grains.GetGrain<IIngressScopeGrain>("OrlOrg");

        // Simulate a stale depth=1 report left in IngressScopeGrain after a dropped one-way depth=0 report.
        await scope.ReportLaneAsync(laneKey, depth: 1, oldestAdmittedUtcTicks: DateTimeOffset.UtcNow.AddMinutes(-37).UtcTicks, blocked: false);
        await EventuallyAsync(async () => (await silo.Store.StatsAsync("OrlOrg")).Depth == 1,
            "one-way stale report to register in scope grain");

        // Stale-lane reconciliation asks the lane to refresh; the empty lane reports depth=0 and heals stats.
        var probed = await scope.ReconcileStaleLanesAsync(TimeSpan.Zero);
        Assert.Equal(1, probed);
        await EventuallyAsync(async () => (await silo.Store.StatsAsync("OrlOrg")).Depth == 0,
            "stale ghost lane to be cleared by reconciliation");
    }

    private const string OrleansJudgeSpecSource = """
        org OrleansJudgeOrg {
            msg Ticket(run_id: Id, text: Str)
            msg Triaged(run_id: Id, urgent: Bool)

            judge ScreenTicket(text: Str) {
                model: decision_tier("fast-judge")
                questions {
                    urgency: choice {
                        Low: "Routine"
                        High: "Outage or security"
                    }
                }
            }

            actor TriageDesk keyed_by(run_id: Id) {
                state {
                    routed: Bool = false
                    urgent: Bool = false
                }
                on t: Ticket from Client {
                    require !routed
                    routed = true
                    let j = judge ScreenTicket(t.text)
                    urgent = j.urgency.value == "High"
                    emit Triaged(t.run_id, urgent) -> External
                }
            }
        }
        """;

    private sealed class TestOrleansJudgeDriverFactory(string providerName) : IOrgModelDriverFactory
    {
        public string Name => providerName;
        public IOrgModelDriver Create(OrgRuntimeConfig config) => new TestOrleansJudgeDriver(providerName);
    }

    private sealed class TestOrleansJudgeDriver(string providerName) : IOrgModelDriver
    {
        public string Name => providerName;
        public void Validate(OrgRuntimeConfig config) { }
        public IChatClient? TryCreateChatClient(ModelTierBinding tier) => null;
        public bool HandlesJudge(DecisionTierBinding tier)
            => string.Equals(tier.Provider, providerName, StringComparison.OrdinalIgnoreCase);

        public Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken)
        {
            var text = evidence.FirstOrDefault()?.ToString() ?? "";
            var isHigh = text.Contains("down", StringComparison.OrdinalIgnoreCase);
            var val = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var q in judge.Questions)
            {
                var options = q is ChoiceQuestion cq ? cq.Options.Keys.ToList() : [];
                var answer = options.Count > 0
                    ? (isHigh ? options[^1] : options[0])
                    : (isHigh ? "High" : "Low");
                val[q.Name] = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["value"] = answer,
                    ["confidence"] = 0.99
                };
            }
            return Task.FromResult(new JudgeExecutionResult(val, 12, 4, 1, $"{judge.Name}:{string.Join(",", val.Keys)}"));
        }

        public Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request)
            => throw new NotSupportedException("Test judge driver does not prepare agents.");

        public Func<string, string, float[]?>? TryCreateEmbedder() => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Orleans_Appliance_ExecutesJudge_ThroughDecisionTier_AndCommitsState()
    {
        const string providerName = "orleans_test_judge";
        OrgModelDriverRegistry.Register(new TestOrleansJudgeDriverFactory(providerName));

        var dir = Path.Combine(Path.GetTempPath(), $"aorg-orleans-judge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var specPath = Path.Combine(dir, "org.aorg");
            await File.WriteAllTextAsync(specPath, OrleansJudgeSpecSource);
            var tomlPath = Path.Combine(dir, "aorg.toml");
            await File.WriteAllTextAsync(tomlPath,
                "[server]\norleans_response_timeout_sec = 20\n\n" +
                "[ingress]\ninbox = \"on\"\n\n" +
                $"[judges.decision_tiers.\"fast-judge\"]\nprovider = \"{providerName}\"\ndeployment = \"test-judge-v1\"\n");

            var port = GetFreePort();
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = tomlPath, ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
                ClusterMode = "orleans", OrleansUseLocalhost = true, Port = port, BindHost = "127.0.0.1", PodIp = "127.0.0.1",
                OrleansSiloPort = GetFreePort(), OrleansGatewayPort = GetFreePort()
            });
            await server.App.StartAsync();
            try
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(30) };

                var urgentResp = await http.PostAsync("/v1/ingress/TriageDesk/Ticket",
                    Json(new { sender = "Client", envelopeId = "judge-1", payload = new { run_id = "run-1", text = "db down" } }));
                Assert.Equal(HttpStatusCode.OK, urgentResp.StatusCode);
                var urgentBody = await Body(urgentResp);
                Assert.Equal(("completed", "committed"), (urgentBody.GetProperty("status").GetString(), urgentBody.GetProperty("outcome").GetString()));
                var urgentReceiptId = urgentBody.GetProperty("receiptId").GetString()!;

                await EventuallyAsync(async () =>
                {
                    var r = await Body(await http.GetAsync($"/v1/inbox/{urgentReceiptId}"));
                    var outs = r.GetProperty("externalOutputs").EnumerateArray().ToList();
                    return outs.Count == 1 && outs[0].GetProperty("payload").GetProperty("urgent").GetBoolean();
                }, "urgent Triaged external output to flush");

                var urgentState = (await Body(await http.GetAsync("/v1/state/TriageDesk/run-1"))).GetProperty("fields");
                Assert.True(urgentState.GetProperty("routed").GetBoolean());
                Assert.True(urgentState.GetProperty("urgent").GetBoolean());

                var routineResp = await http.PostAsync("/v1/ingress/TriageDesk/Ticket",
                    Json(new { sender = "Client", envelopeId = "judge-2", payload = new { run_id = "run-2", text = "routine check" } }));
                Assert.Equal(HttpStatusCode.OK, routineResp.StatusCode);
                var routineState = (await Body(await http.GetAsync("/v1/state/TriageDesk/run-2"))).GetProperty("fields");
                Assert.True(routineState.GetProperty("routed").GetBoolean());
                Assert.False(routineState.GetProperty("urgent").GetBoolean());

                var stats = await Body(await http.GetAsync("/v1/inbox/stats"));
                Assert.Equal(0, stats.GetProperty("dead").GetInt64());
            }
            finally { await server.App.StopAsync(); }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Orleans_Appliance_FailsFastAtStartup_WhenJudgeDecisionTierOrDriverIsMissing()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-orleans-judge-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var specPath = Path.Combine(dir, "org.aorg");
            await File.WriteAllTextAsync(specPath, OrleansJudgeSpecSource);

            // Missing [judges.decision_tiers."fast-judge"] altogether
            var missingTierToml = Path.Combine(dir, "missing-tier.toml");
            await File.WriteAllTextAsync(missingTierToml, "[ingress]\ninbox = \"on\"\n");
            var missingTierEx = await Assert.ThrowsAsync<OrgConfigurationException>(() => ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = missingTierToml, ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
                ClusterMode = "orleans", OrleansUseLocalhost = true, Port = GetFreePort(), BindHost = "127.0.0.1", PodIp = "127.0.0.1",
                OrleansSiloPort = GetFreePort(), OrleansGatewayPort = GetFreePort()
            }));
            Assert.Contains("fast-judge", missingTierEx.Message, StringComparison.Ordinal);

            // Decision tier bound to an unregistered provider with no judge driver
            var unsupportedProviderToml = Path.Combine(dir, "unsupported-provider.toml");
            await File.WriteAllTextAsync(unsupportedProviderToml,
                "[judges.decision_tiers.\"fast-judge\"]\nprovider = \"unregistered_judge_provider\"\ndeployment = \"custom-judge-v1\"\n");
            var unsupportedEx = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = unsupportedProviderToml, ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
                ClusterMode = "orleans", OrleansUseLocalhost = true, Port = GetFreePort(), BindHost = "127.0.0.1", PodIp = "127.0.0.1",
                OrleansSiloPort = GetFreePort(), OrleansGatewayPort = GetFreePort()
            }));
            Assert.Contains("fast-judge", unsupportedEx.Message, StringComparison.Ordinal);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Orleans_Appliance_MigratedGrain_EvaluatesUpdatedJudgeFromActiveBundle()
    {
        const string providerName = "orleans_test_judge";
        OrgModelDriverRegistry.Register(new TestOrleansJudgeDriverFactory(providerName));

        const string v2Source = """
            org OrleansJudgeOrg {
                msg Ticket(run_id: Id, text: Str)
                msg Triaged(run_id: Id, urgent: Bool)

                judge ScreenTicketV2(text: Str) {
                    model: decision_tier("fast-judge")
                    questions {
                        severity: choice {
                            Normal: "Routine"
                            Critical: "Outage or security"
                        }
                    }
                }

                actor TriageDesk keyed_by(run_id: Id) {
                    state {
                        routed: Bool = false
                        urgent: Bool = false
                    }
                    on t: Ticket from Client {
                        routed = true
                        let j = judge ScreenTicketV2(t.text)
                        urgent = j.severity.value == "Critical"
                        emit Triaged(t.run_id, urgent) -> External
                    }
                }
            }
            """;

        var dir = Path.Combine(Path.GetTempPath(), $"aorg-orleans-judge-mig-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var specPath = Path.Combine(dir, "org.aorg");
            await File.WriteAllTextAsync(specPath, OrleansJudgeSpecSource);
            var tomlPath = Path.Combine(dir, "aorg.toml");
            await File.WriteAllTextAsync(tomlPath,
                "[server]\norleans_response_timeout_sec = 20\n\n" +
                "[ingress]\ninbox = \"on\"\n\n" +
                $"[judges.decision_tiers.\"fast-judge\"]\nprovider = \"{providerName}\"\ndeployment = \"test-judge-v1\"\n");

            var port = GetFreePort();
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = tomlPath, ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
                ClusterMode = "orleans", OrleansUseLocalhost = true, Port = port, BindHost = "127.0.0.1", PodIp = "127.0.0.1",
                OrleansSiloPort = GetFreePort(), OrleansGatewayPort = GetFreePort()
            });
            await server.App.StartAsync();
            try
            {
                var grains = server.App.Services.GetRequiredService<IGrainFactory>();
                var v2Spec = AorgParser.Parse(v2Source);
                var v2Bundle = OrgBundle.Build(v2Spec, v2Source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
                var grain = grains.GetGrain<IOrgActorGrain>("TriageDesk::run-mig");
                Assert.True(await grain.MigrateStateAsync(v2Bundle.ToManifestJson(), ProofPolicy.DevBfs));

                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(30) };
                var resp = await http.PostAsync("/v1/ingress/TriageDesk/Ticket",
                    Json(new { sender = "Client", envelopeId = "judge-mig-1", payload = new { run_id = "run-mig", text = "db down" } }));
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

                var state = (await Body(await http.GetAsync("/v1/state/TriageDesk/run-mig"))).GetProperty("fields");
                Assert.True(state.GetProperty("routed").GetBoolean());
                Assert.True(state.GetProperty("urgent").GetBoolean());
            }
            finally { await server.App.StopAsync(); }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task OrleansInbox_PermanentConfigurationError_FailsImmediatelyWithoutRetriesOrBlockingLane()
    {
        var executor = new ScriptedLaneExecutor
        {
            Result = entry => entry.EnvelopeId switch
            {
                "cfg-err" => throw new OrgConfigurationException("Missing DecisionTier binding for 'fast-judge'."),
                "cfg-inner" => throw new OrgConfigurationException("Wrapped config error.", new InvalidOperationException("inner cause")),
                "not-sup" => throw new NotSupportedException("Pre-commit effect 'EvalJudgeEffect' is not configured."),
                _ => IngressExecution.Completed(InboxOutcome.Committed, "silo-1")
            }
        };

        await using var silo = await StartSilo(executor, new IngressBindingEntry(Inbox: "on", MaxAttempts: 8, OnPoison: "block_lane"));
        await silo.Store.TryAdmitAsync(OrleansEntry("cfg-err", "K"), new InboxLimits(10, 100));
        await silo.Store.TryAdmitAsync(OrleansEntry("cfg-inner", "K"), new InboxLimits(10, 100));
        await silo.Store.TryAdmitAsync(OrleansEntry("not-sup", "K"), new InboxLimits(10, 100));
        await silo.Store.TryAdmitAsync(OrleansEntry("ok-next", "K"), new InboxLimits(10, 100));

        InboxEntry? cfg = null, cfgInner = null, notSup = null, ok = null;
        await EventuallyAsync(async () =>
        {
            cfg = await silo.Store.GetAsync("OrlOrg", "cfg-err");
            cfgInner = await silo.Store.GetAsync("OrlOrg", "cfg-inner");
            notSup = await silo.Store.GetAsync("OrlOrg", "not-sup");
            ok = await silo.Store.GetAsync("OrlOrg", "ok-next");
            return cfg is { Status: InboxStatus.Failed }
                && cfgInner is { Status: InboxStatus.Failed }
                && notSup is { Status: InboxStatus.Failed }
                && ok is { Status: InboxStatus.Completed };
        }, "permanent configuration errors to fail immediately and unblock subsequent lane entries");

        Assert.Equal((InboxStatus.Failed, InboxOutcome.InternalError, 1), (cfg!.Status, cfg.Outcome, cfg.Attempts));
        Assert.Equal((InboxStatus.Failed, InboxOutcome.InternalError, 1), (cfgInner!.Status, cfgInner.Outcome, cfgInner.Attempts));
        Assert.Equal((InboxStatus.Failed, InboxOutcome.InternalError, 1), (notSup!.Status, notSup.Outcome, notSup.Attempts));
        Assert.Equal((InboxStatus.Completed, InboxOutcome.Committed, 1), (ok!.Status, ok.Outcome, ok.Attempts));
    }
}
