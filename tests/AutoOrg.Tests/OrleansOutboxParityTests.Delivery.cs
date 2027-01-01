using System.Collections.Concurrent;
using System.Diagnostics;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using AutoOrg.Verify;
using Microsoft.Agents.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Hosting;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>`[delivery]` on grain turns, and what a dead-lettered effect does to the rest of its turn.</summary>
public sealed partial class OrleansOutboxParityTests
{
    private sealed class TempFolder : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("aorg-orleans-");
        public string this[string name] => Path.Combine(_dir.FullName, name);
        public string[] Lines(string name) => File.Exists(this[name]) ? File.ReadAllLines(this[name]) : [];
        public void Dispose() => _dir.Delete(recursive: true);
    }

    private static ActivityListener CollectTurnSpans(string orgName, ConcurrentQueue<string> spans)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == OrgTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = span =>
            {
                if (span.OperationName == "org.turn" && Equals(span.GetTagItem("org.name"), orgName))
                    spans.Enqueue($"{span.Status} {string.Join(" ", span.TagObjects.Select(tag => $"{tag.Key}={tag.Value}"))}");
            }
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private const string FlowSource = """
        org FlowParity version "1.0.0"
          msg Work(id: Id)
          msg Send(id: Id)
          msg Ask(id: Id)
          msg Pass(id: Id)
          msg Settle(id: Id)
          msg HoldAlarm(id: Id)
          msg CancelAlarm(id: Id)
          msg CancelAfterSend(id: Id)
          msg OtherAlarm(id: Id)
          msg Done(id: Id)
          msg ArmWatch(id: Id)
          msg StopWatch(id: Id)
          msg Review(id: Id)
          task Approve(id: Id) { prompt "Approve?" response { approved: Bool } authorizes when approved }
          readonly tool Lookup { peek(id: Id) -> Str }
          irreversible tool Ledger { charge(id: Id, step: Str) -> Str }
          memory Trail: log Internal
          group Clerks { Trail: append | read }
          actor Desk[id: Id] {
            memory Clerks
            state { sent: Int = 0 expired: Bool = false }
            on a: ArmWatch from Client { reminder watch after 1h }
            on a: StopWatch from Client { cancel reminder watch }
            on reminder watch { sent = sent + 1 emit Done(id) -> External }
            on w: Work from Client {
              call Ledger.charge(w.id, "first")
              append Trail(w.id)
              call Ledger.charge(w.id, "second")
              emit Done(w.id) -> External
            }
            on s: Send from Client {
              sent = sent + 1
              emit Work(s.id) -> Busy
            }
            on a: Ask from Client { emit Ask(a.id) -> Helper }
            on h: HoldAlarm from Client {
              call Ledger.charge(h.id, "alarm")
              reminder alarm after 1h
            }
            on c: CancelAfterSend from Client {
              emit Work(c.id) -> Busy
              cancel reminder alarm
            }
            on c: CancelAlarm from Client { cancel reminder alarm }
            on o: OtherAlarm from Client { reminder other after 1h }
            on reminder alarm { expired = true }
            on reminder other { expired = true }
            on t: Settle from Client {
              call Ledger.charge(t.id, "settle")
              emit Work(t.id) -> Busy
            }
            on p: Pass from Client { emit Ask(p.id) -> Relay }
            on d: Done from Client { emit Done(d.id) -> External }
            on r: Review from Client {
              append Trail(r.id)
              assign Approve(r.id) -> {Owner} on_hash r.id
            }
            on timeout Approve { expired = true }
          }
          actor Busy[id: Id] {
            state { hits: Int = 0 }
            on w: Work from Client | Desk {
              let hit = call Lookup.peek(w.id)
              hits = hits + 1
            }
          }
          stateless actor Relay {
            on a: Ask from Client | Desk {
              call Ledger.charge(a.id, "relay")
              emit Ask(a.id) -> Helper
              call Ledger.charge(a.id, "relay end")
            }
          }
          role Owner sla 1h timeout expire
          agent Helper {
            model "m" turns 2
            receives Ask
            escalates Owner
            "Help."
          }
        """;

    private static OrgBundle FlowBundle(string version = "1.0.0", string grant = "append | read")
    {
        var source = FlowSource.Replace("version \"1.0.0\"", $"version \"{version}\"").Replace("Trail: append | read", $"Trail: {grant}");
        return OrgBundle.Build(AorgParser.Parse(source), source);
    }

    /// <summary>A tool whose calls can be held or fail, and that knows how many ran at once.</summary>
    private sealed class GatedTool(string name) : IOrgToolAdapter
    {
        private int _running;
        public string ToolName => name;
        public ConcurrentQueue<string> Calls { get; } = new();
        public ConcurrentQueue<string> Keys { get; } = new();
        public int MostAtOnce;
        public Func<string, Task> During { get; set; } = _ => Task.CompletedTask;

        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            var call = string.Join(" ", args.Values);
            Calls.Enqueue(call);
            Keys.Enqueue(ctx.IdempotencyKey ?? "");
            var now = Interlocked.Increment(ref _running);
            lock (Calls) MostAtOnce = Math.Max(MostAtOnce, now);
            try { await During(call); }
            finally { Interlocked.Decrement(ref _running); }
            return "ok";
        }
    }

    private sealed record SiloPorts(int Silo, System.Net.IPEndPoint? Primary);

    /// <summary>One silo whose grains use the given `[delivery]` settings.</summary>
    [Fact]
    public async Task ReminderWaitsForScheduleAcknowledgementAndUsesLatestCorrelation()
    {
        await using var rig = await RetryRig.StartAsync();
        const string name = "aorg1:watch";
        var table = rig.Silo.Host.Services.GetRequiredService<IReminderTable>();
        Task Commit(string type, string correlation) => rig.Desk.CommitEnvelopeAsync(new OrleansEnvelopeDto
        {
            EnvelopeId = correlation, CorrelationId = correlation, Sender = "Client", Target = "Desk",
            MsgType = type, PayloadJson = new() { ["id"] = "\"K\"" }
        });

        await Commit("ArmWatch", "first");
        await rig.DrainAsync();
        Assert.Equal("first", (await rig.Desk.InspectStateAsync()).ReminderCorrelations!["watch"]);

        await Commit("ArmWatch", "second");
        rig.Storage.WriteError = new IOException("acknowledgement unavailable");
        try { await rig.FlushAsync(); }
        finally { rig.Storage.WriteError = null; }
        Assert.NotNull(await table.ReadRow(rig.Desk.GetGrainId(), name));
        var failed = Assert.Single((await rig.Desk.InspectStateAsync()).PendingOutbox);
        await rig.Desk.TriggerReminderForTestAsync(name);
        Assert.Equal("0", (await rig.Desk.InspectStateAsync()).FieldsJson["sent"]);
        Assert.NotNull(await table.ReadRow(rig.Desk.GetGrainId(), name));

        if (failed.NextAttemptAtUtc is { } next) rig.Clock.MoveTo(next);
        await rig.DrainAsync();
        Assert.Equal("second", (await rig.Desk.InspectStateAsync()).ReminderCorrelations!["watch"]);
        await rig.Desk.TriggerReminderForTestAsync(name);
        Assert.Equal("1", (await rig.Desk.InspectStateAsync()).FieldsJson["sent"]);
        await Commit("ArmWatch", "third");
        await rig.DrainAsync();
        await Commit("StopWatch", "cancel");
        await rig.DrainAsync();
        Assert.DoesNotContain("watch", (await rig.Desk.InspectStateAsync()).ReminderCorrelations!.Keys);
        Assert.Null(await table.ReadRow(rig.Desk.GetGrainId(), name));
    }

    [Fact]
    public async Task ReminderCorrelationAndParkedSuppressionSurviveSiloReplacement()
    {
        await using var rig = await RetryRig.StartAsync();
        Task Arm(string correlation) => rig.Desk.CommitEnvelopeAsync(new OrleansEnvelopeDto
        {
            EnvelopeId = correlation, CorrelationId = correlation, Sender = "Client", Target = "Desk",
            MsgType = "ArmWatch", PayloadJson = new() { ["id"] = "\"K\"" }
        });
        await Arm("persisted");
        await rig.DrainAsync();
        await rig.RestartAsync();
        // The in-memory reminder service is fresh. Deliver the tick against the reloaded record.
        await rig.Desk.TriggerReminderForTestAsync("aorg1:watch");
        await rig.DrainAsync();
        Assert.Equal("persisted", Assert.Single(rig.Silo.Engine.GetExternalOutputs()).CorrelationId);

        await Arm("ambiguous");
        rig.Storage.NextWrite = () => Task.FromException(new InvalidOperationException("acknowledgement failed"));
        await rig.FlushAsync();
        var pending = Assert.Single((await rig.Desk.InspectStateAsync()).PendingOutbox);
        Assert.Equal(OutboxItemChange.Done, (await rig.Desk.StopRetryingOutboxItemAsync(pending.ItemId)).Change);
        await rig.RestartAsync();
        await rig.Desk.TriggerReminderForTestAsync("aorg1:watch");
        Assert.Equal("1", (await rig.Desk.InspectStateAsync()).FieldsJson["sent"]);
        Assert.Empty(rig.Silo.Engine.GetExternalOutputs());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParkedRegistrationSuppressesTicksUntilRescheduled(bool stop)
    {
        var store = new CopyingStorage();
        var clock = new Clock();
        await using var silo = await FlowSilo.StartAsync(new DeliveryBindingEntry(FailureMaxAttempts: stop ? 8 : 1), store, clock);
        var desk = silo.Grain("Desk", "K");
        Task Arm(string id) => desk.CommitEnvelopeAsync(new OrleansEnvelopeDto
        {
            EnvelopeId = id, CorrelationId = id, Sender = "Client", Target = "Desk",
            MsgType = "ArmWatch", PayloadJson = new() { ["id"] = "\"K\"" }
        });
        await Arm("first");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.NextWrite = async () =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            throw new InvalidOperationException("lost acknowledgement");
        };
        var flush = desk.FlushPendingOutboxAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var tick = desk.TriggerReminderForTestAsync("aorg1:watch");
        release.SetResult();
        if (stop) await Assert.ThrowsAnyAsync<Exception>(() => flush);
        else await flush;  // Exhausted retries leave no pending items.
        await tick;
        if (stop)
        {
            var item = Assert.Single((await desk.InspectStateAsync()).PendingOutbox);
            Assert.Equal(OutboxItemChange.Done, (await desk.StopRetryingOutboxItemAsync(item.ItemId)).Change);
        }
        Assert.Single((await desk.InspectStateAsync()).DeadOutbox);
        await desk.TriggerReminderForTestAsync("aorg1:watch");
        Assert.Equal("0", (await desk.InspectStateAsync()).FieldsJson["sent"]);
        await Arm("replacement");
        await desk.FlushPendingOutboxAsync();
        await desk.TriggerReminderForTestAsync("aorg1:watch");
        Assert.Equal("1", (await desk.InspectStateAsync()).FieldsJson["sent"]);
    }

    private sealed class FlowSilo : IAsyncDisposable
    {
        public required OrgFabricEngine Engine { get; init; }
        public required IHost Host { get; init; }
        public GatedTool Lookup { get; } = new("Lookup");
        public GatedTool Ledger { get; } = new("Ledger");
        public SilentModel Model { get; } = new();

        public static async Task<FlowSilo> StartAsync(DeliveryBindingEntry? delivery, Orleans.Storage.IGrainStorage? storage = null, TimeProvider? time = null, SiloPorts? ports = null)
        {
            var bundle = FlowBundle();
            var config = new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding> { ["m"] = new("stub", "chat_completions") }, new Dictionary<string, DecisionTierBinding>(),
                DeliveryBinding: delivery);
            GatedTool lookup = new("Lookup"), ledger = new("Ledger");
            var model = new SilentModel();
            var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, config, [lookup, ledger], new AutoRespondRoleTaskHandler(), timeProvider: time)
                .RegisterExternalAgent("Helper", shell => new ChatClientAgent(model, name: shell.AgentName));
            var silo = new FlowSilo(lookup, ledger, model) { Engine = engine, Host = TunableSilo(engine, config, storage, time, ports) };
            await silo.Host.StartAsync();
            return silo;
        }

        private FlowSilo(GatedTool lookup, GatedTool ledger, SilentModel model) => (Lookup, Ledger, Model) = (lookup, ledger, model);

        public IOrgActorGrain Grain(string actor, string key) => Host.Services.GetRequiredService<IGrainFactory>().GetGrain<IOrgActorGrain>($"{actor}::{key}");

        public Task<string> TellAsync(string actor, string key, string type, string? id = null) => Grain(actor, key).ReceiveEnvelopeAsync(new OrleansEnvelopeDto
        {
            EnvelopeId = id ?? $"{type}-{key}", CorrelationId = key, Sender = "Client", Target = actor, MsgType = type, PayloadJson = new() { ["id"] = $"\"{key}\"" }
        });

        public async ValueTask DisposeAsync()
        {
            await Host.StopAsync();
            Host.Dispose();
            await Engine.DisposeAsync();
        }
    }

    private sealed class SilentModel : Microsoft.Extensions.AI.IChatClient
    {
        public int Calls;
        public Exception? Error { get; set; }
        public Task<Microsoft.Extensions.AI.ChatResponse> GetResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, Microsoft.Extensions.AI.ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Interlocked.Increment(ref Calls) > 0 && Error is { } error ? Task.FromException<Microsoft.Extensions.AI.ChatResponse>(error)
                : Task.FromResult(new Microsoft.Extensions.AI.ChatResponse(new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.Assistant, "done")));
        public IAsyncEnumerable<Microsoft.Extensions.AI.ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, Microsoft.Extensions.AI.ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, string what)
    {
        for (var deadline = Stopwatch.StartNew(); deadline.Elapsed < TimeSpan.FromSeconds(20); await Task.Delay(20))
            if (await condition()) return;
        Assert.Fail($"Timed out waiting for {what}.");
    }

    [Fact]
    public async Task ADeniedMemoryWriteStopsTheRestOfItsTurnOnBothHosts()
    {
        GatedTool lookup = new("Lookup"), ledger = new("Ledger");
        var denied = FlowBundle("2.0.0", "read");
        await using (var fabric = new OrgFabricEngine(denied, ProofPolicy.UnsafeUnverified, TunableConfig(), [lookup, ledger], new AutoRespondRoleTaskHandler())
            .RegisterExternalAgent("Helper", shell => new ChatClientAgent(new SilentModel(), name: shell.AgentName)))
        {
            await Assert.ThrowsAsync<MemoryAccessDeniedException>(() =>
                fabric.SubmitExternalAsync("K", "Client", "Desk", "Work", new Dictionary<string, object?> { ["id"] = "K" }, "Work-K"));
            Assert.Empty(fabric.GetExternalOutputs());
        }

        await using var silo = await FlowSilo.StartAsync(null);
        var grain = silo.Grain("Desk", "K");
        Assert.True(await grain.MigrateStateAsync(denied.ToManifestJson()));
        await silo.TellAsync("Desk", "K", "Work");
        // Another turn's effects still go out.
        await silo.TellAsync("Desk", "K", "Done");
        await UntilAsync(async () => (await grain.InspectStateAsync()).PendingOutbox.Count == 0, "the outbox to drain");

        Assert.Equal(["K first"], ledger.Calls);
        Assert.Equal(ledger.Calls, silo.Ledger.Calls);
        Assert.Equal(["Done-K"], silo.Engine.GetExternalOutputs().Select(o => o.MsgType + "-" + o.CorrelationId));
        var dead = (await grain.InspectStateAsync()).DeadOutbox;
        Assert.Equal([("append_memory", 1), ("irreversible_tool", 0), ("emit", 0)], dead.Select(item => (item.Kind, item.Attempts)));

        // Still denied: the same effects die again. Once granted, the turn goes on where it stopped, whichever of them is named.
        Assert.Equal(new OutboxItemResult(OutboxItemChange.NotFound), await grain.RequeueDeadOutboxAsync(Guid.NewGuid()));
        Assert.Equal(new OutboxItemResult(OutboxItemChange.Done, 3), await grain.RequeueDeadOutboxAsync(dead[0].ItemId));
        await UntilAsync(async () => (await grain.InspectStateAsync()).DeadOutbox.Count == 3, "the second denial");
        Assert.True(await grain.MigrateStateAsync(FlowBundle("3.0.0").ToManifestJson()));
        Assert.Equal(new OutboxItemResult(OutboxItemChange.Done, 3), await grain.RequeueDeadOutboxAsync(dead[2].ItemId));
        await UntilAsync(async () => await grain.InspectStateAsync() is { PendingOutbox.Count: 0, DeadOutbox.Count: 0 }, "the requeued turn");
        Assert.Equal(["K first", "K second"], silo.Ledger.Calls);
        Assert.Equal(["K"], silo.Engine.Memory.PeekCanonical("Trail"));
        Assert.Equal(2, silo.Engine.GetExternalOutputs("K").Count);
    }

    [Fact]
    public async Task AnInboxEntryWhoseTurnWasDeadLetteredHasIncompleteOutputs()
    {
        await using var silo = await FlowSilo.StartAsync(null);
        var grain = silo.Grain("Desk", "K");
        Assert.True(await grain.MigrateStateAsync(FlowBundle("2.0.0", "read").ToManifestJson()));
        var executor = new OrleansIngressExecutor(silo.Host.Services.GetRequiredService<IGrainFactory>(), silo.Engine, "silo");
        Task<IngressExecution> HandOffAsync(string type) => executor.ExecuteAsync(new InboxEntry(silo.Engine.OrgName,
            new OrgEnvelope(type, "K", "Client", "Desk", type, new Dictionary<string, object?> { ["id"] = "K" }), "desk-K", 0,
            new InboxAdmissionInfo(DateTimeOffset.UtcNow, "silo", "body"), "receipt"), default);

        var denied = await HandOffAsync("Work");
        var other = await HandOffAsync("Done");
        // Something else flushes first. The lane marks the outputs complete only when its own flush succeeds.
        await grain.FlushPendingOutboxAsync();
        await other.DeferredFlush!(default);
        Assert.Contains("Trail", (await Assert.ThrowsAsync<InvalidOperationException>(() => denied.DeferredFlush!(default))).Message);
        // A lane that restarts hands the entries over again.
        Assert.False((await HandOffAsync("Work")).OutputsComplete);
        Assert.True((await HandOffAsync("Done")).OutputsComplete);
        Assert.Equal(3, (await grain.InspectStateAsync()).DeadOutbox.Count);
        Assert.Equal("Done", Assert.Single(silo.Engine.GetExternalOutputs()).MsgType);
    }

    [Fact]
    public async Task ARoleTaskHasADeadlineOnlyOnceItIsAssigned()
    {
        await using var silo = await FlowSilo.StartAsync(null);
        var grain = silo.Grain("Desk", "K");
        Assert.True(await grain.MigrateStateAsync(FlowBundle("2.0.0", "read").ToManifestJson()));
        await silo.TellAsync("Desk", "K", "Review");
        await UntilAsync(async () => (await grain.InspectStateAsync()).DeadOutbox.Count == 2, "the denial");
        var dead = (await grain.InspectStateAsync()).DeadOutbox[1];
        var deadline = $"sla:Owner:Approve:K:{dead.OpOrMsgType.Split('|')[1]}";
        async Task<bool> HasDeadlineAsync() => await silo.Host.Services.GetRequiredService<IReminderTable>().ReadRow(grain.GetGrainId(), deadline) is not null;
        Assert.False(await HasDeadlineAsync());

        // Queued behind an effect that hangs, it still has none.
        Assert.True(await grain.MigrateStateAsync(FlowBundle("3.0.0").ToManifestJson()));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        silo.Ledger.During = _ => release.Task;
        await silo.TellAsync("Desk", "K", "Work");
        await UntilAsync(() => Task.FromResult(!silo.Ledger.Calls.IsEmpty), "the slow effect");
        Assert.Equal(new OutboxItemResult(OutboxItemChange.Done, 2), await grain.RequeueDeadOutboxAsync(dead.ItemId));
        Assert.False(await HasDeadlineAsync());
        release.SetResult();
        await UntilAsync(HasDeadlineAsync, "the deadline");

        // A dead assignment of the same task doesn't take the deadline of the live one away.
        Assert.True(await grain.MigrateStateAsync(FlowBundle("4.0.0", "read").ToManifestJson()));
        await silo.TellAsync("Desk", "K", "Review", "again");
        await UntilAsync(async () => (await grain.InspectStateAsync()).DeadOutbox.Count == 2, "the second denial");
        await grain.TriggerReminderForTestAsync(deadline);
        Assert.Equal("true", (await grain.InspectStateAsync()).FieldsJson["expired"]);
    }

    [Fact]
    public async Task AStatelessActorWaitsForABusyAgentInsteadOfRunningAgain()
    {
        await using var silo = await FlowSilo.StartAsync(new DeliveryBindingEntry(ReceiverWaitMs: 1,
            Targets: new Dictionary<string, DeliveryTargetEntry> { ["Helper"] = new(1) }));
        Task<string> relay;
        using (await silo.Engine.InternalDelivery.AcquireTargetPermitOrDeferAsync("Helper", isInternal: false, isRetry: false, default))
        {
            relay = silo.Host.Services.GetRequiredService<IGrainFactory>().GetGrain<IOrgStatelessWorkerGrain>("Relay").ReceiveEnvelopeAsync(new OrleansEnvelopeDto
            {
                EnvelopeId = "ask", CorrelationId = "K", Sender = "Client", Target = "Relay", MsgType = "Ask", PayloadJson = new() { ["id"] = "\"K\"" }
            });
            await UntilAsync(() => Task.FromResult(!silo.Ledger.Calls.IsEmpty), "the first effect");
            await Task.Delay(300);
            Assert.False(relay.IsCompleted);
        }
        Assert.Equal("Committed", await relay);
        Assert.Equal(["K relay", "K relay end"], silo.Ledger.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheShadowSeesWhatInterleavedTurnsChanged(bool orleans)
    {
        const string source = """
            org ShadowRebase version "1.0.0"
              msg Ask(id: Id)
              msg Open(id: Id)
              msg Yes(id: Id)
              msg No(id: Id)
              readonly tool Lookup { peek(id: Id) -> Str }
              reentrant actor Gate[id: Id] {
                state { open: Bool = false }
                on a: Ask from Client {
                  let hit = call Lookup.peek(a.id)
                  if open { emit Yes(a.id) -> External } else { emit No(a.id) -> External }
                }
                on o: Open from Client { open = true }
              }
            """;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source);
        using var files = new TempFolder();
        await File.WriteAllTextAsync(files["same.orgir.json"], bundle.ToManifestJson());
        var config = TunableConfig() with { ShadowBinding = new ShadowBindingEntry(BundlePath: files["same.orgir.json"]) };
        var lookup = new GatedTool("Lookup");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lookup.During = _ => release.Task;
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, config, [lookup], new AutoRespondRoleTaskHandler());
        using var silo = orleans ? TunableSilo(engine, config) : null;
        if (silo is not null) await silo.StartAsync();
        Task TellAsync(string type) => silo is null
            ? engine.SubmitExternalAsync("K", "Client", "Gate", type, new Dictionary<string, object?> { ["id"] = "K" }, type)
            : OrleansOrgRouter.DeliverAsync(silo.Services.GetRequiredService<IGrainFactory>(), bundle.Spec.Actors[0], "K", new OrleansEnvelopeDto
            {
                EnvelopeId = type, CorrelationId = "K", Sender = "Client", Target = "Gate", MsgType = type, PayloadJson = new() { ["id"] = "\"K\"" }
            });

        var asked = Task.Run(() => TellAsync("Ask"));
        await UntilAsync(() => Task.FromResult(!lookup.Calls.IsEmpty), "the lookup");
        await TellAsync("Open");
        release.SetResult();
        await asked;
        await UntilAsync(() => Task.FromResult(engine.GetExternalOutputs().Count == 1), "the answer");
        Assert.Equal("Yes", engine.GetExternalOutputs()[0].MsgType);
        Assert.Equal([false, false], engine.ShadowRunner!.Records.Select(record => record.Diverged));
        if (silo is not null) await silo.StopAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StatelessTurnsAreRecordedAndShadowed(bool orleans)
    {
        const string source = """
            org StatelessRecords version "1.0.0"
              msg Ask(id: Id, risk: Float)
              msg Answer(id: Id, route: Str)
              readonly tool Lookup { peek(id: Id) -> Str }
              decision Route(risk: Float) -> Str first { risk >= tunable(0.80, 0.50..0.90) => "Review" else => "Auto" }
              stateless actor Relay {
                on a: Ask from Client {
                  require a.risk > 0.0
                  let hit = call Lookup.peek(a.id)
                  emit Answer(a.id, Route(a.risk)) -> External
                }
              }
            """;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source);
        using var files = new TempFolder();
        await File.WriteAllTextAsync(files["candidate.toml"], "[tunables]\n\"Route#0\" = 0.6\n");
        var config = TunableConfig() with
        {
            ShadowBinding = new ShadowBindingEntry(TunablesFile: files["candidate.toml"]),
            TelemetryBinding = new TelemetryBindingEntry(ReplayLogPath: files["replay.jsonl"])
        };
        var lookup = new GatedTool("Lookup");
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, config, [lookup], new AutoRespondRoleTaskHandler());
        using var silo = orleans ? TunableSilo(engine, config) : null;
        if (silo is not null) await silo.StartAsync();
        Task TellAsync(string id, string risk) => silo is null
            ? engine.SubmitExternalAsync(id, "Client", "Relay", "Ask", new Dictionary<string, object?> { ["id"] = "K", ["risk"] = double.Parse(risk, System.Globalization.CultureInfo.InvariantCulture) }, id)
            : OrleansOrgRouter.DeliverAsync(silo.Services.GetRequiredService<IGrainFactory>(), bundle.Spec.Actors[0], "K", new OrleansEnvelopeDto
            {
                EnvelopeId = id, CorrelationId = id, Sender = "Client", Target = "Relay", MsgType = "Ask", PayloadJson = new() { ["id"] = "\"K\"", ["risk"] = risk }
            });

        await TellAsync("diverges", "0.7");
        await TellAsync("agrees", "0.2");
        await TellAsync("blocked", "0.0");

        Assert.Equal(["Auto", "Auto"], engine.GetExternalOutputs().Select(o => o.Payload["route"]));
        Assert.Multiple(
            () => Assert.Equal([("diverges", "Relay", 1), ("agrees", "Relay", 1), ("blocked", "Relay", 0)],
                CounterfactualComparer.ParseTrace(string.Join('\n', files.Lines("replay.jsonl"))).Records
                    .Select(r => (r.EnvelopeId, r.Target, r.EffectResults!.Count))),
            () => Assert.Equal([("diverges", "Committed", true), ("agrees", "Committed", false), ("blocked", "GuardBlocked", false)],
                engine.ShadowRunner!.Records.Select(r => (r.EnvelopeId, r.PrimaryOutcome, r.Diverged))),
            () => Assert.Equal("Shadow:Relay[__stateless__]", Assert.Single(engine.FlightLog, f => f.EventKind == "SHADOW_DIVERGED").Principal));
        // The candidate reuses the recorded result instead of calling the tool.
        Assert.Equal(2, lookup.Calls.Count);
        if (silo is not null) await silo.StopAsync();
    }

    [Fact]
    public async Task AnAgentAtItsLimitDefersAGrainsEmitWithoutUsingUpAttempts()
    {
        await using var silo = await FlowSilo.StartAsync(new DeliveryBindingEntry(ReceiverWaitMs: 1, RetryBackoffMinMs: 1, RetryBackoffMaxMs: 5,
            Targets: new Dictionary<string, DeliveryTargetEntry> { ["Helper"] = new(1) }));
        using (await silo.Engine.InternalDelivery.AcquireTargetPermitOrDeferAsync("Helper", isInternal: false, isRetry: false, default))
        {
            await silo.TellAsync("Desk", "K", "Ask");
            await Task.Delay(2000);
            var state = await silo.Grain("Desk", "K").InspectStateAsync();
            Assert.Empty(state.DeadOutbox);
            Assert.Equal(0, Assert.Single(state.PendingOutbox).Attempts);
        }
        await UntilAsync(async () => (await silo.Grain("Desk", "K").InspectStateAsync()).PendingOutbox.Count == 0, "the emit");
        Assert.Contains(silo.Engine.FlightLog, f => f.EventKind == "AGENT_RUN");
    }

    [Fact]
    public async Task InternalConcurrencyCapsTheEffectsASiloDeliversAtOnce()
    {
        await using var silo = await FlowSilo.StartAsync(new DeliveryBindingEntry(InternalConcurrency: 2));
        silo.Ledger.During = _ => Task.Delay(100);
        string[] keys = ["A", "B", "C", "D", "E", "F"];
        await Task.WhenAll(keys.Select(key => silo.TellAsync("Desk", key, "Work")));
        await UntilAsync(() => Task.FromResult(silo.Engine.GetExternalOutputs().Count == keys.Length), "all outputs");
        Assert.Equal(2, silo.Ledger.MostAtOnce);
    }

    [Fact]
    public async Task RetriesFollowTheConfiguredBackoffAndHaveTheirOwnLimit()
    {
        await using var silo = await FlowSilo.StartAsync(new DeliveryBindingEntry(InternalConcurrency: 1, RetryConcurrency: 1, FailureBackoffMinSeconds: 1, FailureBackoffMaxSeconds: 1));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        silo.Ledger.During = call => call != "A first" ? Task.CompletedTask
            : Interlocked.Increment(ref calls) == 1 ? throw new IOException("down") : release.Task;
        var started = Stopwatch.StartNew();
        await silo.TellAsync("Desk", "A", "Work");
        await UntilAsync(() => Task.FromResult(Volatile.Read(ref calls) == 2), "the retry");
        Assert.InRange(started.ElapsedMilliseconds, 500, 5000);

        // The retry hangs, but it holds no slot that first deliveries need.
        await silo.TellAsync("Desk", "B", "Work");
        await UntilAsync(() => Task.FromResult(silo.Engine.GetExternalOutputs("B").Count == 1), "another actor's effects");
        release.SetResult();
        await UntilAsync(() => Task.FromResult(silo.Engine.GetExternalOutputs("A").Count == 1), "the retried turn");
    }
}