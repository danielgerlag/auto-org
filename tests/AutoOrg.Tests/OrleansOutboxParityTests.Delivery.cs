using System.Collections.Concurrent;
using System.Diagnostics;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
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
          msg Done(id: Id)
          msg Review(id: Id)
          task Approve(id: Id) { prompt "Approve?" response { approved: Bool } authorizes when approved }
          readonly tool Lookup { peek(id: Id) -> Str }
          irreversible tool Ledger { charge(id: Id, step: Str) -> Str }
          memory Trail: log Internal
          group Clerks { Trail: append | read }
          actor Desk[id: Id] {
            memory Clerks
            state { sent: Int = 0 expired: Bool = false }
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
        public int MostAtOnce;
        public Func<string, Task> During { get; set; } = _ => Task.CompletedTask;

        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            var call = string.Join(" ", args.Values);
            Calls.Enqueue(call);
            var now = Interlocked.Increment(ref _running);
            lock (Calls) MostAtOnce = Math.Max(MostAtOnce, now);
            try { await During(call); }
            finally { Interlocked.Decrement(ref _running); }
            return "ok";
        }
    }

    /// <summary>One silo whose grains use the given `[delivery]` settings.</summary>
    private sealed class FlowSilo : IAsyncDisposable
    {
        public required OrgFabricEngine Engine { get; init; }
        public required IHost Host { get; init; }
        public GatedTool Lookup { get; } = new("Lookup");
        public GatedTool Ledger { get; } = new("Ledger");

        public static async Task<FlowSilo> StartAsync(DeliveryBindingEntry? delivery)
        {
            var bundle = FlowBundle();
            var config = new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding> { ["m"] = new("stub", "chat_completions") }, new Dictionary<string, DecisionTierBinding>(),
                DeliveryBinding: delivery);
            GatedTool lookup = new("Lookup"), ledger = new("Ledger");
            var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, config, [lookup, ledger], new AutoRespondRoleTaskHandler())
                .RegisterExternalAgent("Helper", shell => new ChatClientAgent(new SilentModel(), name: shell.AgentName));
            var silo = new FlowSilo(lookup, ledger) { Engine = engine, Host = TunableSilo(engine, config) };
            await silo.Host.StartAsync();
            return silo;
        }

        private FlowSilo(GatedTool lookup, GatedTool ledger) => (Lookup, Ledger) = (lookup, ledger);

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
        public Task<Microsoft.Extensions.AI.ChatResponse> GetResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, Microsoft.Extensions.AI.ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new Microsoft.Extensions.AI.ChatResponse(new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.Assistant, "done")));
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
        Assert.Equal(0, await grain.RequeueDeadOutboxAsync(Guid.NewGuid()));
        Assert.Equal(3, await grain.RequeueDeadOutboxAsync(dead[0].ItemId));
        await UntilAsync(async () => (await grain.InspectStateAsync()).DeadOutbox.Count == 3, "the second denial");
        Assert.True(await grain.MigrateStateAsync(FlowBundle("3.0.0").ToManifestJson()));
        Assert.Equal(3, await grain.RequeueDeadOutboxAsync(dead[2].ItemId));
        await UntilAsync(async () => await grain.InspectStateAsync() is { PendingOutbox.Count: 0, DeadOutbox.Count: 0 }, "the requeued turn");
        Assert.Equal(["K first", "K second"], silo.Ledger.Calls);
        Assert.Equal(["K"], silo.Engine.Memory.PeekCanonical("Trail"));
        Assert.Equal(2, silo.Engine.GetExternalOutputs("K").Count);
    }

    [Fact]
    public async Task ARoleTaskThatWasNeverAssignedDoesNotTimeOut()
    {
        await using var silo = await FlowSilo.StartAsync(null);
        var grain = silo.Grain("Desk", "K");
        Assert.True(await grain.MigrateStateAsync(FlowBundle("2.0.0", "read").ToManifestJson()));
        await silo.TellAsync("Desk", "K", "Review");
        await UntilAsync(async () => (await grain.InspectStateAsync()).DeadOutbox.Count == 2, "the denial");

        var assignment = (await grain.InspectStateAsync()).DeadOutbox.Single(item => item.Kind == "assign_role_task");
        var hash = assignment.OpOrMsgType.Split('|')[1];
        await grain.TriggerReminderForTestAsync($"sla:Owner:Approve:K:{hash}");
        var state = await grain.InspectStateAsync();
        Assert.Equal("false", state.FieldsJson["expired"]);
        Assert.Empty(state.ResolvedRoleTaskGates);
    }

    [Fact]
    public async Task ATargetLimitCapsTheTurnsOfAnActorAndABusyReceiverUsesUpNoAttempts()
    {
        await using var silo = await FlowSilo.StartAsync(new DeliveryBindingEntry(ReceiverWaitMs: 20, RetryBackoffMinMs: 5, RetryBackoffMaxMs: 10,
            Targets: new Dictionary<string, DeliveryTargetEntry> { ["Busy"] = new(1) }));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        silo.Lookup.During = _ => release.Task;

        // An external message waits for its turn. An emit gives way and is sent again.
        var external = Task.WhenAll(silo.TellAsync("Busy", "A", "Work"), silo.TellAsync("Busy", "B", "Work"));
        await UntilAsync(() => Task.FromResult(!silo.Lookup.Calls.IsEmpty), "the first turn");
        await silo.TellAsync("Desk", "C", "Send");
        await Task.Delay(1500);
        var waiting = Assert.Single((await silo.Grain("Desk", "C").InspectStateAsync()).PendingOutbox);
        Assert.Equal((0, null), (waiting.Attempts, waiting.LastError));
        Assert.Single(silo.Lookup.Calls);

        release.SetResult();
        await external;
        await UntilAsync(async () => (await silo.Grain("Busy", "C").InspectStateAsync()).Initialized, "the emit");
        Assert.Equal(["A", "B", "C"], silo.Lookup.Calls.Order());
        Assert.Equal(1, silo.Lookup.MostAtOnce);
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
        await using var silo = await FlowSilo.StartAsync(new DeliveryBindingEntry(InternalConcurrency: 1, RetryConcurrency: 1, RetryBackoffMinMs: 1000, RetryBackoffMaxMs: 1000));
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