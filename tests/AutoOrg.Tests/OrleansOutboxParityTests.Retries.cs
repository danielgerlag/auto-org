using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Orleans.Serialization;
using Orleans.Storage;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>`[delivery] failure_*` on grains. <see cref="OutboxRetryTests"/> has the same rules for the other hosts.</summary>
public sealed partial class OrleansOutboxParityTests
{
    private sealed class Clock : TimeProvider
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        private long _elapsed;
        public int Reads;
        public TimeSpan Elapsed { get => TimeSpan.FromTicks(Interlocked.Read(ref _elapsed)); set => Interlocked.Exchange(ref _elapsed, value.Ticks); }
        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Increment(ref Reads);
            return _start + Elapsed;
        }
        public void MoveTo(DateTimeOffset time) => Elapsed = time - _start;
    }

    /// <summary>Copies the state as real storage does, so that a new activation can't see what was never written.</summary>
    private sealed class CopyingStorage : IGrainStorage
    {
        private readonly ConcurrentDictionary<string, string> _states = new();
        public Func<Task>? NextWrite { get; set; }
        public Exception? WriteError { get; set; }

        public void Seed(GrainId grainId, OrleansActorRecord state) => _states[$"orgActor/{grainId}"] = JsonSerializer.Serialize(state);

        public Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
        {
            if (_states.TryGetValue($"{stateName}/{grainId}", out var stored)) (grainState.State, grainState.RecordExists) = (JsonSerializer.Deserialize<T>(stored)!, true);
            return Task.CompletedTask;
        }

        public Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
        {
            if (NextWrite is { } write) { NextWrite = null; return write(); }
            if (WriteError is { } error) return Task.FromException(error);
            _states[$"{stateName}/{grainId}"] = JsonSerializer.Serialize(grainState.State);
            grainState.RecordExists = true;
            return Task.CompletedTask;
        }

        public Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
        {
            _states.TryRemove($"{stateName}/{grainId}", out _);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A silo that can be replaced while its grains' state and the time go on. The grains read the time from
    /// <see cref="Clock"/>, but their timers don't, so the tests flush after they move it.
    /// </summary>
    private sealed class RetryRig : IAsyncDisposable
    {
        public Clock Clock { get; } = new();
        public CopyingStorage Storage { get; } = new();
        public FlowSilo Silo { get; private set; } = null!;
        public IOrgActorGrain Desk => Silo.Grain("Desk", "K");

        public static async Task<RetryRig> StartAsync()
        {
            var rig = new RetryRig();
            rig.Silo = await FlowSilo.StartAsync(null, rig.Storage, rig.Clock);
            return rig;
        }

        public async Task RestartAsync()
        {
            await Silo.DisposeAsync();
            Silo = await FlowSilo.StartAsync(null, Storage, Clock);
        }

        public Task TellAsync(string type, string? id = null) => Silo.TellAsync("Desk", "K", type, id);

        /// <summary>Delivers what is due. Failures are visible in the grain's state.</summary>
        public async Task FlushAsync()
        {
            try { await Desk.FlushPendingOutboxAsync(); }
            catch { }
        }

        public async Task<PendingOutboxItemDto?> FindWaitingAsync() => (await Desk.InspectStateAsync()).PendingOutbox.Find(item => item.NextAttemptAtUtc is not null);

        public async Task DrainAsync()
        {
            await FlushAsync();
            var state = await Desk.InspectStateAsync();
            Assert.Empty(state.PendingOutbox);
            Assert.Empty(state.DeadOutbox);
        }

        /// <summary>Goes from one attempt to the next, and checks that there is none in between.</summary>
        public async Task RunUntilAsync(TimeSpan until, Func<int> attempts)
        {
            while (await FindWaitingAsync() is { NextAttemptAtUtc: { } next })
            {
                var before = attempts();
                Clock.MoveTo(next - TimeSpan.FromMilliseconds(1));
                if (Clock.Elapsed >= until) return;
                await FlushAsync();
                Assert.Equal(before, attempts());
                Clock.MoveTo(next);
                await FlushAsync();
                Assert.Equal(before + 1, attempts());
            }
        }

        public ValueTask DisposeAsync() => Silo.DisposeAsync();
    }

    private static HttpRequestException Http(HttpStatusCode status) => new($"returned {(int)status}", null, status);

    [Fact]
    public async Task ACallSurvivesATenHourOutageAndALostSilo()
    {
        await using var rig = await RetryRig.StartAsync();
        var attempts = new List<TimeSpan>();
        Task Bank(string call)
        {
            if (call != "K first") return Task.CompletedTask;
            attempts.Add(rig.Clock.Elapsed);
            return rig.Clock.Elapsed < TimeSpan.FromHours(10) ? throw Http(HttpStatusCode.ServiceUnavailable) : Task.CompletedTask;
        }
        rig.Silo.Ledger.During = Bank;
        await rig.TellAsync("Work");
        await rig.FlushAsync();
        await rig.RunUntilAsync(TimeSpan.FromHours(1), () => attempts.Count);

        var waits = attempts.Zip(attempts.Skip(1), (a, b) => b - a).ToList();
        Assert.InRange(waits[0].TotalSeconds, 0.7, 1.1);
        Assert.All(waits.Zip(waits.Skip(1)).Take(8), pair => Assert.True(pair.Second > pair.First, string.Join(", ", waits)));
        Assert.All(waits.Skip(9), wait => Assert.InRange(wait.TotalMinutes, 4, 5));
        var keys = rig.Silo.Ledger.Keys.ToHashSet();

        // Another silo activates the grain. It keeps the wait, the age and the number of attempts.
        var (count, before) = (attempts.Count, (await rig.FindWaitingAsync())!);
        await rig.RestartAsync();
        rig.Silo.Ledger.During = Bank;
        var after = (await rig.FindWaitingAsync())!;
        await rig.FlushAsync();
        Assert.Equal(count, attempts.Count);
        Assert.Equal((before.Attempts, before.FirstFailedAtUtc, before.NextAttemptAtUtc), (after.Attempts, after.FirstFailedAtUtc, after.NextAttemptAtUtc));

        await rig.RunUntilAsync(TimeSpan.FromHours(11), () => attempts.Count);
        await rig.DrainAsync();
        Assert.Single(attempts, at => at >= TimeSpan.FromHours(10));
        keys.UnionWith(rig.Silo.Ledger.Keys);
        // One key for the first call of the turn, and one for the second.
        Assert.Equal(2, keys.Count);
        Assert.Equal("Done", Assert.Single(rig.Silo.Engine.GetExternalOutputs()).MsgType);
    }

    /// <summary>A grain's timer is lost when it is deactivated. Its reminder is not.</summary>
    [Fact]
    public async Task AWaitingGrainKeepsItsReminderUntilTheCallIsDelivered()
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = _ => throw new TimeoutException("no answer");
        await rig.TellAsync("Work");
        await rig.FlushAsync();
        async Task<bool> HasReminderAsync()
            => await rig.Silo.Host.Services.GetRequiredService<IReminderTable>().ReadRow(rig.Desk.GetGrainId(), "aorg-outbox") is not null;
        Assert.NotNull(await rig.FindWaitingAsync());
        await rig.Desk.TriggerReminderForTestAsync("aorg-outbox");
        await rig.FlushAsync();
        Assert.True(await HasReminderAsync());

        rig.Silo.Ledger.During = _ => Task.CompletedTask;
        rig.Clock.Elapsed += TimeSpan.FromMinutes(1);
        await rig.Desk.TriggerReminderForTestAsync("aorg-outbox");
        await UntilAsync(async () => (await rig.Desk.InspectStateAsync()).PendingOutbox.Count == 0, "the reminder's delivery");
        await UntilAsync(async () => !await HasReminderAsync(), "the reminder to go");
    }

    [Theory]
    [InlineData(400, 1)]
    [InlineData(404, 8)]
    public async Task ACallThatIsRefusedStopsEarly(int status, int attempts)
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = _ => throw Http((HttpStatusCode)status);
        await rig.TellAsync("Work");
        await rig.FlushAsync();
        await rig.RunUntilAsync(TimeSpan.FromHours(1), () => rig.Silo.Ledger.Calls.Count);
        Assert.Equal(attempts, rig.Silo.Ledger.Calls.Count);
        var state = await rig.Desk.InspectStateAsync();
        Assert.Empty(state.PendingOutbox);
        Assert.Equal([attempts, 0, 0, 0], state.DeadOutbox.Select(item => item.Attempts));
        Assert.Single(rig.Silo.Engine.FlightLog, f => f.EventKind == "OUTBOX_BATCH_DEAD");
    }

    [Fact]
    public async Task TemporaryFailuresDoNotUseUpTheLimit()
    {
        await using var rig = await RetryRig.StartAsync();
        var attempts = 0;
        rig.Silo.Ledger.During = call => call != "K first" ? Task.CompletedTask : ++attempts switch
        {
            < 20 => throw Http(HttpStatusCode.BadGateway),
            < 23 => throw Http(HttpStatusCode.NotFound),
            _ => Task.CompletedTask
        };
        await rig.TellAsync("Work");
        await rig.FlushAsync();
        await rig.RunUntilAsync(TimeSpan.FromHours(3), () => attempts);
        await rig.DrainAsync();
        Assert.Equal(23, attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterTheWindowOnlyAPersonCanSendTheCallAgain(bool siloWasDown)
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = _ => throw new TimeoutException("no answer");
        await rig.TellAsync("Work");
        await rig.FlushAsync();
        if (siloWasDown)
        {
            await rig.RestartAsync();
            rig.Clock.Elapsed = TimeSpan.FromDays(3);
            await rig.FlushAsync();
            Assert.Empty(rig.Silo.Ledger.Calls);
        }
        else
        {
            await rig.RunUntilAsync(TimeSpan.FromHours(24), () => rig.Silo.Ledger.Calls.Count);
            Assert.InRange(rig.Silo.Ledger.Calls.Count, 270, 360);
            rig.Clock.Elapsed = TimeSpan.FromHours(24);
        }

        var dead = (await rig.Desk.InspectStateAsync()).DeadOutbox;
        Assert.Equal(4, dead.Count);
        if (siloWasDown) Assert.Contains("may have forgotten its idempotency key", dead[0].LastError);

        rig.Silo.Ledger.During = _ => Task.CompletedTask;
        var calls = rig.Silo.Ledger.Calls.Count;
        // Whichever effect of the turn is named, the call that may have happened needs the confirmation.
        Assert.Equal(new OutboxItemResult(OutboxItemChange.NeedsConfirmation), await rig.Desk.RequeueDeadOutboxAsync(dead[3].ItemId));
        await rig.FlushAsync();
        Assert.Equal(calls, rig.Silo.Ledger.Calls.Count);
        Assert.Equal(new OutboxItemResult(OutboxItemChange.Done, 4), await rig.Desk.RequeueDeadOutboxAsync(dead[3].ItemId, confirmed: true));
        await rig.DrainAsync();
        Assert.Equal(calls + 2, rig.Silo.Ledger.Calls.Count);
    }

    private sealed class Broker : IMessagingProviderFactory, IMessagingProvider
    {
        public bool IsDown { get; set; } = true;
        public Action? DuringSend { get; set; }
        public Func<BrokerMessage, CancellationToken, Task>? Sending { get; set; }
        public ConcurrentQueue<string> Ids { get; } = new();
        public ConcurrentQueue<string> Keys { get; } = new();
        public string Provider => "fixture";
        public IMessagingProvider Create(MessagingConnection connection) => this;
        public Task RunAsync(MessagingInput input, Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit, CancellationToken cancellationToken) => Task.CompletedTask;
        public async Task SendAsync(MessagingOutput output, BrokerMessage message, CancellationToken cancellationToken)
        {
            Ids.Enqueue(message.Id);
            Keys.Enqueue(message.Key ?? "");
            DuringSend?.Invoke();
            if (Sending is not null) await Sending(message, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // Not an error that the shared rules know as temporary by itself.
            if (IsDown) throw new InvalidOperationException("no confirmation");
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task BrokerOutputFailureHoldsLaterOutputsAndRequeuesTheHeadInOrder()
    {
        await using var rig = await RetryRig.StartAsync();
        var (broker, engine) = (new Broker { IsDown = false }, rig.Silo.Engine);
        var bindings = OrgRuntimeConfig.FromParsed(OrgBindingsLoader.Parse("""
            [messaging.bus]
            provider = "fixture"
            [outputs.done]
            connection = "bus"
            message = "Done"
            key = "envelope.correlation_id"
            """), engine.ActiveBundle.Spec, null).Messaging!;
        await using var messaging = await MessagingHost.OpenAsync(engine.ActiveBundle.Spec, bindings,
            new Dictionary<string, IMessagingProviderFactory> { ["fixture"] = broker });
        engine.DeliverExternalOutput += messaging.DeliverAsync;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<string>();
        var attempts = 0;
        broker.Sending = async (message, ct) =>
        {
            if (message.Key == "first")
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                if (Interlocked.Increment(ref attempts) == 1) throw new IOException("unconfirmed");
            }
            seen.Enqueue(message.Key!);
        };
        Task Commit(string id) => rig.Desk.CommitEnvelopeAsync(new OrleansEnvelopeDto
        {
            EnvelopeId = id, CorrelationId = id, Sender = "Client", Target = "Desk", MsgType = "Done",
            PayloadJson = new() { ["id"] = "\"K\"" }
        });
        await Commit("first");
        var flush = rig.Desk.FlushPendingOutboxAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Commit("second");
            await Commit("third");
            Assert.Equal(["first"], broker.Keys.ToArray());
        }
        finally { release.TrySetResult(); }
        var failure = await Record.ExceptionAsync(() => flush);
        Assert.IsAssignableFrom<ITemporaryFailure>(failure);
        await rig.FlushAsync();
        Assert.Empty(seen);
        var head = (await rig.Desk.InspectStateAsync()).PendingOutbox[0];
        Assert.Equal("first", head.CorrelationId);
        Assert.Equal(OutboxItemChange.Done, (await rig.Desk.StopRetryingOutboxItemAsync(head.ItemId)).Change);
        Assert.Equal(head.ItemId, (await rig.Desk.InspectStateAsync()).HeldExternalItemId);
        await rig.FlushAsync();
        Assert.Empty(seen);
        Assert.Equal(OutboxItemChange.Done, (await rig.Desk.RequeueDeadOutboxAsync(head.ItemId)).Change);
        await rig.DrainAsync();
        Assert.Equal(["first", "second", "third"], seen.ToArray());
        Assert.Equal(["first", "first", "second", "third"], broker.Keys.ToArray());
        Assert.Equal(broker.Ids.ElementAt(0), broker.Ids.ElementAt(1));
    }

    [Fact]
    public async Task ADeadExternalOutputDoesNotPollAnOverdueFollower()
    {
        var clock = new Clock();
        var storage = new CopyingStorage();
        await using var silo = await FlowSilo.StartAsync(null, storage, clock);
        var grain = silo.Grain("Desk", "K");
        var held = Guid.NewGuid();
        PendingOutboxItemDto Item(string id, Guid itemId) => new()
        {
            Kind = "emit", TargetOrTool = "External", OpOrMsgType = "Done", ArgsJson = new() { ["id"] = "\"K\"" },
            TurnEnvelopeId = id, CorrelationId = id, ItemId = itemId
        };
        var follower = Item("follower", Guid.NewGuid());
        follower.NextAttemptAtUtc = clock.GetUtcNow().AddMinutes(-1);
        storage.Seed(grain.GetGrainId(), new OrleansActorRecord
        {
            Initialized = true, FieldsJson = new() { ["sent"] = "0", ["expired"] = "false" },
            HeldExternalItemId = held, DeadOutbox = [Item("head", held)], PendingOutbox = [follower]
        });
        await Assert.ThrowsAsync<OutboxWaitingException>(() => grain.FlushPendingOutboxAsync());
        var reads = Volatile.Read(ref clock.Reads);
        await Task.Delay(350);
        Assert.InRange(Volatile.Read(ref clock.Reads) - reads, 0, 2);
        Assert.Equal(follower.ItemId, Assert.Single((await grain.InspectStateAsync()).PendingOutbox).ItemId);
        Assert.Equal(OutboxItemChange.Done, (await grain.ReleaseDeadToolHoldAsync(held)).Change);
        await grain.FlushPendingOutboxAsync();
        Assert.Single(silo.Engine.GetExternalOutputs());
    }

    [Fact]
    public async Task RequeuedToolTurnCannotMoveItsOutputAheadOfAnEarlierRetryingOutput()
    {
        await using var rig = await RetryRig.StartAsync();
        var seen = new ConcurrentQueue<string>();
        var failOutput = true;
        rig.Silo.Engine.DeliverExternalOutput += (output, _) =>
        {
            if (output.CorrelationId == "A" && failOutput) throw new IOException("output not confirmed");
            seen.Enqueue(output.CorrelationId);
            return Task.CompletedTask;
        };
        Task Commit(string type, string id) => rig.Desk.CommitEnvelopeAsync(new OrleansEnvelopeDto
        {
            EnvelopeId = id, CorrelationId = id, Sender = "Client", Target = "Desk", MsgType = type,
            PayloadJson = new() { ["id"] = "\"K\"" }
        });
        await Commit("Done", "A");
        await rig.FlushAsync();
        var a = (await rig.Desk.InspectStateAsync()).PendingOutbox.Single();
        Assert.Equal(1, a.ExternalOutputOrder);
        rig.Silo.Ledger.During = _ => throw Http(HttpStatusCode.BadRequest);
        await Commit("Work", "B");
        await rig.FlushAsync();
        var parked = await rig.Desk.InspectStateAsync();
        var b = parked.DeadOutbox.Single(i => i.Kind == "emit");
        Assert.Equal(2, b.ExternalOutputOrder);
        Assert.NotNull(parked.HeldToolItemId);
        rig.Silo.Ledger.During = _ => Task.CompletedTask;
        Assert.Equal(OutboxItemChange.Done, (await rig.Desk.RequeueDeadOutboxAsync(parked.HeldToolItemId!.Value)).Change);
        await rig.FlushAsync();
        Assert.Empty(seen);
        Assert.Equal(["K first", "K first", "K second"], rig.Silo.Ledger.Calls);
        failOutput = false;
        rig.Clock.MoveTo(a.NextAttemptAtUtc!.Value);
        await rig.DrainAsync();
        Assert.Equal(["A", "B"], seen.ToArray());
    }

    [Fact]
    public async Task LegacyExternalItemsKeepTheirOrderWhenAToolTurnIsRequeued()
    {
        var clock = new Clock();
        var storage = new CopyingStorage();
        await using var silo = await FlowSilo.StartAsync(null, storage, clock);
        var grain = silo.Grain("Desk", "K");
        var a = new PendingOutboxItemDto
        {
            Kind = "emit", TargetOrTool = "External", OpOrMsgType = "Done", IdempotencyKey = "a-output",
            ArgsJson = new() { ["id"] = "\"K\"" }, TurnEnvelopeId = "A", CorrelationId = "A", ItemId = Guid.NewGuid(),
            FirstFailedAtUtc = clock.GetUtcNow(), Attempts = 1, NextAttemptAtUtc = clock.GetUtcNow().AddHours(1)
        };
        var tool = new PendingOutboxItemDto
        {
            Kind = "irreversible_tool", TargetOrTool = "Ledger", OpOrMsgType = "charge", IdempotencyKey = "b-tool",
            ArgsJson = new() { ["id"] = "\"K\"", ["step"] = "\"first\"" }, TurnEnvelopeId = "B", CorrelationId = "B",
            ItemId = Guid.NewGuid(), TurnCallsTool = true, FirstFailedAtUtc = clock.GetUtcNow(), Attempts = 1
        };
        var b = new PendingOutboxItemDto
        {
            Kind = "emit", TargetOrTool = "External", OpOrMsgType = "Done", IdempotencyKey = "b-output",
            ArgsJson = new() { ["id"] = "\"K\"" }, TurnEnvelopeId = "B", CorrelationId = "B", ItemId = Guid.NewGuid(), TurnCallsTool = true
        };
        storage.Seed(grain.GetGrainId(), new OrleansActorRecord
        {
            Initialized = true, FieldsJson = new() { ["sent"] = "0", ["expired"] = "false" },
            PendingOutbox = [a], DeadOutbox = [tool, b], HeldToolItemId = tool.ItemId
        });
        var state = await grain.InspectStateAsync();
        Assert.Equal(1, state.DeadOutbox[1].ExternalOutputOrder);
        Assert.Equal(2, state.PendingOutbox[0].ExternalOutputOrder);
        Assert.Equal(OutboxItemChange.Done, (await grain.RequeueDeadOutboxAsync(tool.ItemId)).Change);
        await Assert.ThrowsAsync<OutboxWaitingException>(() => grain.FlushPendingOutboxAsync());
        Assert.Equal(["B"], silo.Engine.GetExternalOutputs().Select(o => o.CorrelationId));
        clock.MoveTo(a.NextAttemptAtUtc!.Value);
        await grain.FlushPendingOutboxAsync();
        Assert.Equal(["B", "A"], silo.Engine.GetExternalOutputs().Select(o => o.CorrelationId));
    }

    [Fact]
    public async Task LegacyHeldToolOutputPrecedesPendingWhileReleasedDeadOutputsStayAtTail()
    {
        var clock = new Clock();
        var storage = new CopyingStorage();
        await using var silo = await FlowSilo.StartAsync(null, storage, clock);
        var grain = silo.Grain("Desk", "K");
        PendingOutboxItemDto Emit(string turn) => new()
        {
            Kind = "emit", TargetOrTool = "External", OpOrMsgType = "Done", TurnEnvelopeId = turn, CorrelationId = turn,
            ItemId = Guid.NewGuid(), ArgsJson = new() { ["id"] = "\"K\"" }
        };
        var older = Emit("older"); var pending = Emit("pending"); var released = Emit("released");
        var tool = new PendingOutboxItemDto
        {
            Kind = "irreversible_tool", TargetOrTool = "Ledger", OpOrMsgType = "charge", TurnEnvelopeId = "older",
            ItemId = Guid.NewGuid(), ArgsJson = new() { ["id"] = "\"K\"", ["step"] = "\"first\"" }, TurnCallsTool = true
        };
        storage.Seed(grain.GetGrainId(), new OrleansActorRecord
        {
            Initialized = true, FieldsJson = new() { ["sent"] = "0", ["expired"] = "false" },
            PendingOutbox = [pending], DeadOutbox = [released, tool, older], HeldToolItemId = tool.ItemId
        });
        var state = await grain.InspectStateAsync();
        Assert.Equal(1, state.DeadOutbox.Single(i => i.ItemId == older.ItemId).ExternalOutputOrder);
        Assert.Equal(2, state.PendingOutbox.Single().ExternalOutputOrder);
        Assert.Equal(3, state.DeadOutbox.Single(i => i.ItemId == released.ItemId).ExternalOutputOrder);
    }

    [Fact]
    public async Task AnExternalHoldCannotOvertakeAConflictingReminderCancellation()
    {
        var clock = new Clock();
        var storage = new CopyingStorage();
        await using var silo = await FlowSilo.StartAsync(null, storage, clock);
        var grain = silo.Grain("Desk", "K");
        var output = new PendingOutboxItemDto
        {
            Kind = "emit", TargetOrTool = "External", OpOrMsgType = "Done", TurnEnvelopeId = "output",
            CorrelationId = "output", ItemId = Guid.NewGuid(), ExternalOutputOrder = 1,
            FirstFailedAtUtc = clock.GetUtcNow(), Attempts = 1
        };
        var register = new PendingOutboxItemDto
        {
            Kind = "schedule_reminder", TargetOrTool = "alarm", OpOrMsgType = "1h", TurnEnvelopeId = "output",
            CorrelationId = "output", ItemId = Guid.NewGuid()
        };
        var cancel = new PendingOutboxItemDto
        {
            Kind = "cancel_reminder", TargetOrTool = "alarm", TurnEnvelopeId = "cancel", CorrelationId = "cancel",
            ItemId = Guid.NewGuid(), FirstFailedAtUtc = clock.GetUtcNow(), Attempts = 1, NextAttemptAtUtc = clock.GetUtcNow().AddHours(1)
        };
        storage.Seed(grain.GetGrainId(), new OrleansActorRecord
        {
            Initialized = true, FieldsJson = new() { ["sent"] = "0", ["expired"] = "false" },
            PendingOutbox = [cancel], DeadOutbox = [output, register], ExternalOutputOrder = 1
        });
        Assert.Equal(OutboxItemChange.Done, (await grain.RequeueDeadOutboxAsync(output.ItemId)).Change);
        Assert.Equal(OutboxItemChange.WrongStatus, (await grain.StopRetryingOutboxItemAsync(output.ItemId)).Change);
        var state = await grain.InspectStateAsync();
        Assert.Equal([cancel.ItemId, output.ItemId, register.ItemId], state.PendingOutbox.Select(i => i.ItemId));
        Assert.Null(state.HeldExternalItemId);
    }

    [Fact]
    public async Task ARetryingToolHoldsAnEarlierOutputAheadOfALaterPureOutput()
    {
        await using var rig = await RetryRig.StartAsync();
        var seen = new ConcurrentQueue<string>();
        rig.Silo.Engine.DeliverExternalOutput += (output, _) =>
        {
            seen.Enqueue(output.CorrelationId);
            return Task.CompletedTask;
        };
        rig.Silo.Ledger.During = _ => throw new TimeoutException("tool unavailable");
        Task Commit(string type, string id) => rig.Desk.CommitEnvelopeAsync(new OrleansEnvelopeDto
        {
            EnvelopeId = id, CorrelationId = id, Sender = "Client", Target = "Desk", MsgType = type,
            PayloadJson = new() { ["id"] = "\"K\"" }
        });
        await Commit("Work", "A");
        await rig.FlushAsync();
        await Commit("Done", "B");
        await rig.FlushAsync();
        Assert.Empty(seen);
        rig.Silo.Ledger.During = _ => Task.CompletedTask;
        rig.Clock.MoveTo((await rig.Desk.InspectStateAsync()).PendingOutbox[0].NextAttemptAtUtc!.Value);
        await rig.DrainAsync();
        Assert.Equal(["A", "B"], seen.ToArray());
    }

    [Fact]
    public async Task HeldExternalTurnFencesOnlyItsConflictingReminderNames()
    {
        var clock = new Clock();
        var storage = new CopyingStorage();
        await using var silo = await FlowSilo.StartAsync(null, storage, clock);
        var grain = silo.Grain("Desk", "K");
        PendingOutboxItemDto Emit(string turn, string kind, string target, string op = "") => new()
        {
            Kind = kind, TargetOrTool = target, OpOrMsgType = op, TurnEnvelopeId = turn, CorrelationId = turn,
            ItemId = Guid.NewGuid(), ArgsJson = new() { ["id"] = "\"K\"" }
        };
        var held = Emit("A", "emit", "External", "Done");
        held.ExternalOutputOrder = 1;
        var register = Emit("A", "schedule_reminder", "alarm", "1h");
        var cancel = Emit("B", "cancel_reminder", "alarm");
        var unrelated = Emit("C", "schedule_reminder", "other", "1h");
        storage.Seed(grain.GetGrainId(), new OrleansActorRecord
        {
            Initialized = true, FieldsJson = new() { ["sent"] = "0", ["expired"] = "false" },
            PendingOutbox = [cancel, unrelated], DeadOutbox = [held, register], HeldExternalItemId = held.ItemId, ExternalOutputOrder = 1
        });
        await Assert.ThrowsAsync<OutboxWaitingException>(() => grain.FlushPendingOutboxAsync());
        var state = await grain.InspectStateAsync();
        Assert.Equal(cancel.ItemId, Assert.Single(state.PendingOutbox).ItemId);
        Assert.NotNull(await silo.Host.Services.GetRequiredService<IReminderTable>().ReadRow(grain.GetGrainId(), "aorg1:other"));
        Assert.Null(await silo.Host.Services.GetRequiredService<IReminderTable>().ReadRow(grain.GetGrainId(), "aorg1:alarm"));
        Assert.Equal(OutboxItemChange.Done, (await grain.RequeueDeadOutboxAsync(held.ItemId)).Change);
        await grain.FlushPendingOutboxAsync();
        Assert.Null(await silo.Host.Services.GetRequiredService<IReminderTable>().ReadRow(grain.GetGrainId(), "aorg1:alarm"));
    }

    [Fact]
    public async Task ReleasedExternalRequeueGetsATailOrderAndDoesNotDeadlockWithLaterReminder()
    {
        var clock = new Clock();
        var storage = new CopyingStorage();
        await using var silo = await FlowSilo.StartAsync(null, storage, clock);
        var grain = silo.Grain("Desk", "K");
        PendingOutboxItemDto Item(string turn, string kind, string target, string op = "") => new()
        {
            Kind = kind, TargetOrTool = target, OpOrMsgType = op, TurnEnvelopeId = turn, CorrelationId = turn,
            ItemId = Guid.NewGuid(), ArgsJson = new() { ["id"] = "\"K\"" }
        };
        var a = Item("A", "emit", "External", "Done"); a.ExternalOutputOrder = 1;
        var register = Item("A", "schedule_reminder", "alarm", "1h");
        var b = Item("B", "emit", "External", "Done"); b.ExternalOutputOrder = 2;
        b.FirstFailedAtUtc = clock.GetUtcNow(); b.Attempts = 1; b.NextAttemptAtUtc = clock.GetUtcNow().AddHours(1);
        var cancel = Item("B", "cancel_reminder", "alarm");
        storage.Seed(grain.GetGrainId(), new OrleansActorRecord
        {
            Initialized = true, FieldsJson = new() { ["sent"] = "0", ["expired"] = "false" },
            PendingOutbox = [b, cancel], DeadOutbox = [a, register], ExternalOutputOrder = 2
        });
        Assert.Equal(OutboxItemChange.Done, (await grain.RequeueDeadOutboxAsync(a.ItemId)).Change);
        var state = await grain.InspectStateAsync();
        Assert.Equal(3, state.PendingOutbox.Single(i => i.ItemId == a.ItemId).ExternalOutputOrder);
        await Assert.ThrowsAsync<OutboxWaitingException>(() => grain.FlushPendingOutboxAsync());
        Assert.Empty(silo.Engine.GetExternalOutputs());
        clock.MoveTo(b.NextAttemptAtUtc!.Value);
        await grain.FlushPendingOutboxAsync();
        Assert.Equal(["B", "A"], silo.Engine.GetExternalOutputs().Select(o => o.CorrelationId));
        Assert.NotNull(await silo.Host.Services.GetRequiredService<IReminderTable>().ReadRow(grain.GetGrainId(), "aorg1:alarm"));
    }

    [Fact]
    public async Task FailedTailRequeueDoesNotMutateTheDeadExternalOrder()
    {
        var clock = new Clock();
        var storage = new CopyingStorage();
        await using var silo = await FlowSilo.StartAsync(null, storage, clock);
        var grain = silo.Grain("Desk", "K");
        var held = new PendingOutboxItemDto
        {
            Kind = "emit", TargetOrTool = "External", OpOrMsgType = "Done", TurnEnvelopeId = "A", CorrelationId = "A",
            ItemId = Guid.NewGuid(), ArgsJson = new() { ["id"] = "\"K\"" }, ExternalOutputOrder = 1
        };
        storage.Seed(grain.GetGrainId(), new OrleansActorRecord
        {
            Initialized = true, FieldsJson = new() { ["sent"] = "0", ["expired"] = "false" },
            DeadOutbox = [held], HeldExternalItemId = held.ItemId, ExternalOutputOrder = 1
        });
        storage.NextWrite = () => Task.FromException(new IOException("cannot persist requeue"));
        var failure = await Record.ExceptionAsync(() => grain.RequeueDeadOutboxAsync(held.ItemId));
        Assert.IsType<IOException>(failure?.InnerException);
        var failed = await grain.InspectStateAsync();
        Assert.Equal(1, failed.ExternalOutputOrder);
        Assert.Equal(1, Assert.Single(failed.DeadOutbox).ExternalOutputOrder);
        Assert.Equal(held.ItemId, failed.HeldExternalItemId);
        Assert.Empty(failed.PendingOutbox);
        Assert.Equal(OutboxItemChange.Done, (await grain.RequeueDeadOutboxAsync(held.ItemId)).Change);
        var requeued = await grain.InspectStateAsync();
        Assert.Equal(2, requeued.ExternalOutputOrder);
        Assert.Empty(requeued.DeadOutbox);
        Assert.True(requeued.PendingOutbox.Count == 0 || requeued.PendingOutbox.Single().ExternalOutputOrder == 2);
    }

    /// <summary>Receivers of outputs must recognize repeated messages anyway, so no one has to confirm a late one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrokerShutdownDefersAndOutageGetsTheWholeWindow(bool shutdown)
    {
        await using var rig = await RetryRig.StartAsync();
        var (broker, engine) = (new Broker(), rig.Silo.Engine);
        var bindings = OrgRuntimeConfig.FromParsed(OrgBindingsLoader.Parse("""
            [messaging.bus]
            provider = "fixture"
            [outputs.done]
            connection = "bus"
            message = "Done"
            """), engine.ActiveBundle.Spec, null).Messaging!;
        await using var messaging = await MessagingHost.OpenAsync(engine.ActiveBundle.Spec, bindings, new Dictionary<string, IMessagingProviderFactory> { ["fixture"] = broker });
        engine.DeliverExternalOutput += messaging.DeliverAsync;
        using var stopping = new CancellationTokenSource();
        if (shutdown)
        {
            messaging.ApplicationStopping = stopping.Token;
            broker.DuringSend = stopping.Cancel;
        }
        await rig.TellAsync("Done");
        await rig.FlushAsync();
        if (shutdown)
        {
            var pending = Assert.Single((await rig.Desk.InspectStateAsync()).PendingOutbox);
            Assert.Equal(0, pending.Attempts);
            Assert.Null(pending.FirstFailedAtUtc);
            var original = Assert.Single(broker.Ids);
            broker.IsDown = false;
            broker.DuringSend = null;
            messaging.ApplicationStopping = default;
            await rig.DrainAsync();
            Assert.Equal([original, original], broker.Ids.ToArray());
            return;
        }
        await rig.RunUntilAsync(TimeSpan.FromHours(24), () => broker.Ids.Count);
        Assert.InRange(broker.Ids.Count, 270, 360);
        Assert.Empty(engine.GetExternalOutputs());

        var dead = Assert.Single((await rig.Desk.InspectStateAsync()).DeadOutbox);
        Assert.Equal(0, dead.LimitedAttempts);
        Assert.DoesNotContain("no confirmation", dead.LastError);
        Assert.Contains("InvalidOperationException", dead.LastError);
        rig.Clock.Elapsed = TimeSpan.FromHours(24);
        broker.IsDown = false;
        Assert.Equal(OutboxItemChange.Done, (await rig.Desk.RequeueDeadOutboxAsync(dead.ItemId)).Change);
        await rig.DrainAsync();
        Assert.Single(broker.Ids.Distinct());
        Assert.Single(engine.GetExternalOutputs());
    }

    [Fact]
    public async Task ARequeueKeepsTheAgeOfTheCall()
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = _ => throw Http(HttpStatusCode.BadRequest);
        await rig.TellAsync("Work");
        await rig.FlushAsync();
        var first = (await rig.Desk.InspectStateAsync()).DeadOutbox[0];
        rig.Clock.Elapsed = TimeSpan.FromHours(22);
        rig.Silo.Ledger.During = _ => throw new TimeoutException("no answer");
        Assert.Equal(OutboxItemChange.Done, (await rig.Desk.RequeueDeadOutboxAsync(first.ItemId)).Change);
        await rig.FlushAsync();
        var again = (await rig.FindWaitingAsync())!;
        Assert.Equal((1, first.FirstFailedAtUtc), (again.Attempts, again.FirstFailedAtUtc));
        rig.Clock.Elapsed = TimeSpan.FromHours(23);
        await rig.FlushAsync();
        Assert.Equal(2, rig.Silo.Ledger.Calls.Count);
        Assert.Equal(OutboxItemChange.NeedsConfirmation, (await rig.Desk.RequeueDeadOutboxAsync(first.ItemId)).Change);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeadToolTurnResumesInPlaceOrIsExplicitlyReleased(bool release)
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = _ => throw Http(HttpStatusCode.BadRequest);
        await rig.TellAsync("Work", "one");
        await rig.FlushAsync();
        var parked = await rig.Desk.InspectStateAsync();
        var first = parked.DeadOutbox.First();
        Assert.Equal(first.ItemId, parked.HeldToolItemId);

        rig.Silo.Ledger.During = _ => Task.CompletedTask;
        await rig.TellAsync("Settle", "two");
        await rig.TellAsync("Done");
        await rig.FlushAsync();
        Assert.Contains(rig.Silo.Engine.GetExternalOutputs(), o => o.MsgType == "Done");
        Assert.Equal(["K first"], rig.Silo.Ledger.Calls);
        await rig.RestartAsync();
        await rig.FlushAsync();
        Assert.Empty(rig.Silo.Ledger.Calls);
        Assert.Equal(first.ItemId, (await rig.Desk.InspectStateAsync()).HeldToolItemId);
        var lastId = parked.DeadOutbox.Last().ItemId;
        Assert.Equal(OutboxItemChange.WrongStatus, (await rig.Desk.ReleaseDeadToolHoldAsync(lastId)).Change);
        if (release)
        {
            Assert.Equal(OutboxItemChange.Done, (await rig.Desk.ReleaseDeadToolHoldAsync(first.ItemId)).Change);
            await rig.FlushAsync();
            Assert.Equal(["K settle"], rig.Silo.Ledger.Calls);
            Assert.Equal(parked.DeadOutbox.Count, (await rig.Desk.InspectStateAsync()).DeadOutbox.Count);
        }
        else
        {
            Assert.Equal(OutboxItemChange.Done, (await rig.Desk.RequeueDeadOutboxAsync(lastId)).Change);
            await rig.DrainAsync();
            Assert.Equal(["K first", "K second", "K settle"], rig.Silo.Ledger.Calls);
        }
        Assert.Null((await rig.Desk.InspectStateAsync()).HeldToolItemId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeadToolHoldOnlyBlocksConflictingReminderNames(bool alarmInDeadTurn)
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = _ => throw Http(HttpStatusCode.BadRequest);
        await rig.TellAsync(alarmInDeadTurn ? "HoldAlarm" : "Work");
        await rig.FlushAsync();
        rig.Silo.Ledger.During = _ => Task.CompletedTask;
        if (!alarmInDeadTurn) await rig.TellAsync("HoldAlarm");
        await rig.TellAsync("CancelAlarm");
        await rig.TellAsync("OtherAlarm");
        await rig.FlushAsync();

        var table = rig.Silo.Host.Services.GetRequiredService<IReminderTable>();
        var state = await rig.Desk.InspectStateAsync();
        Assert.NotNull(await table.ReadRow(rig.Desk.GetGrainId(), "aorg1:other"));
        Assert.Null(await table.ReadRow(rig.Desk.GetGrainId(), "aorg1:alarm"));
        string[] expected = alarmInDeadTurn ? ["cancel_reminder"] : ["irreversible_tool", "schedule_reminder", "cancel_reminder"];
        Assert.Equal(expected, state.PendingOutbox.Select(i => i.Kind));

        Assert.Equal(OutboxItemChange.Done, (await rig.Desk.RequeueDeadOutboxAsync(state.DeadOutbox.First().ItemId)).Change);
        await rig.DrainAsync();
        Assert.Null(await table.ReadRow(rig.Desk.GetGrainId(), "aorg1:alarm"));
        Assert.NotNull(await table.ReadRow(rig.Desk.GetGrainId(), "aorg1:other"));
    }

    [Fact]
    public async Task StoppingARequeuedToolCannotOvertakeAnEarlierCancellation()
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = _ => throw Http(HttpStatusCode.BadRequest);
        await rig.TellAsync("HoldAlarm");
        await rig.FlushAsync();
        var id = (await rig.Desk.InspectStateAsync()).DeadOutbox.First().ItemId;
        Assert.Equal(OutboxItemChange.Done, (await rig.Desk.ReleaseDeadToolHoldAsync(id)).Change);
        rig.Silo.Ledger.During = _ => Task.CompletedTask;
        rig.Silo.Lookup.During = _ => throw Http(HttpStatusCode.ServiceUnavailable);
        await rig.TellAsync("CancelAfterSend");
        await rig.FlushAsync();
        Assert.NotNull(await rig.FindWaitingAsync());
        Assert.Equal(OutboxItemChange.Done, (await rig.Desk.RequeueDeadOutboxAsync(id)).Change);
        Assert.Equal(OutboxItemChange.WrongStatus, (await rig.Desk.ReleaseDeadToolHoldAsync(id)).Change);
        Assert.Equal(OutboxItemChange.NotFound, (await rig.Desk.ReleaseDeadToolHoldAsync(Guid.NewGuid())).Change);
        Assert.Equal(OutboxItemChange.WrongStatus, (await rig.Desk.StopRetryingOutboxItemAsync(id)).Change);
        Assert.Null((await rig.Desk.InspectStateAsync()).HeldToolItemId);

        rig.Silo.Lookup.During = _ => Task.CompletedTask;
        rig.Clock.Elapsed += TimeSpan.FromSeconds(2);
        await rig.DrainAsync();
        var table = rig.Silo.Host.Services.GetRequiredService<IReminderTable>();
        Assert.NotNull(await table.ReadRow(rig.Desk.GetGrainId(), "aorg1:alarm"));
    }

    [Fact]
    public async Task AWaitingCallHoldsBackLaterCallsButNotOtherTurns()
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = _ => throw new TimeoutException("no answer");
        await rig.TellAsync("Work", "one");
        await rig.FlushAsync();
        await rig.TellAsync("Work", "two");
        await rig.TellAsync("Done");
        await rig.FlushAsync();
        await rig.FlushAsync();
        // Neither the memory write that follows the first call, nor the calls of the second turn.
        Assert.Single(rig.Silo.Ledger.Calls);
        Assert.Empty(rig.Silo.Engine.Memory.PeekCanonical("Trail"));
        // The unrelated turn can commit, but its external emit now waits behind the earlier retrying output.
        Assert.Empty(rig.Silo.Engine.GetExternalOutputs());

        rig.Silo.Ledger.During = _ => Task.CompletedTask;
        rig.Clock.Elapsed += TimeSpan.FromSeconds(2);
        await rig.DrainAsync();
        Assert.Equal(["K first", "K first", "K second", "K first", "K second"], rig.Silo.Ledger.Calls);
        Assert.Equal(["Done", "Done", "Done"], rig.Silo.Engine.GetExternalOutputs().Select(o => o.MsgType));
    }

    /// <summary>The first turn's own call is through, but the turn isn't.</summary>
    [Fact]
    public async Task ALaterCallWaitsForAllOfAnEarlierTurnWithOne()
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Lookup.During = _ => throw Http(HttpStatusCode.ServiceUnavailable);
        await rig.TellAsync("Settle");
        await rig.FlushAsync();
        await rig.TellAsync("Work");
        await rig.FlushAsync();
        Assert.Equal(["K settle"], rig.Silo.Ledger.Calls);
        rig.Silo.Lookup.During = _ => Task.CompletedTask;
        rig.Clock.Elapsed += TimeSpan.FromSeconds(1);
        await rig.DrainAsync();
        Assert.Equal(["K settle", "K first", "K second"], rig.Silo.Ledger.Calls);
    }

    /// <summary>An agent's emit reaches a stateless actor through the engine, which doesn't run its turn.</summary>
    [Fact]
    public async Task AForwardedMessageKeepsTheAgeOfItsDelivery()
    {
        await using var rig = await RetryRig.StartAsync();
        var engine = rig.Silo.Engine;
        engine.ClusterActorForwarder = DeclarativeOrleansEffectHost.ForwardTo(rig.Silo.Host.Services.GetRequiredService<IGrainFactory>(), engine.ActiveBundle.Spec);
        engine.ForwardStatelessActors = true;
        var failedAt = rig.Clock.GetUtcNow();
        rig.Clock.Elapsed = TimeSpan.FromHours(22);
        rig.Silo.Ledger.During = _ =>
        {
            rig.Clock.Elapsed = TimeSpan.FromHours(24);
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<OutboxRetryWindowException>(() => engine.DispatchInternalOutboxEmitAsync(
            "K", "Desk", "Relay", "Ask", new Dictionary<string, object?> { ["id"] = "K" }, "ask", firstFailedAtUtc: failedAt));
        Assert.Equal(["K relay"], rig.Silo.Ledger.Calls);
    }

    [Fact]
    public async Task AWarningComesEarlyAndThenAboutEveryHour()
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = _ => throw new SocketException((int)SocketError.ConnectionRefused);
        await rig.TellAsync("Work");
        await rig.FlushAsync();
        string[] Warnings() => rig.Silo.Engine.FlightLog.Where(f => f.EventKind == "OUTBOX_BATCH_RETRYING").Select(f => f.Detail).ToArray();
        await rig.RunUntilAsync(TimeSpan.FromSeconds(7), () => rig.Silo.Ledger.Calls.Count);
        Assert.Empty(Warnings());
        await rig.RunUntilAsync(TimeSpan.FromSeconds(16), () => rig.Silo.Ledger.Calls.Count);
        Assert.Contains("attempts=5", Assert.Single(Warnings()));
        await rig.RunUntilAsync(TimeSpan.FromHours(3), () => rig.Silo.Ledger.Calls.Count);
        Assert.InRange(Warnings().Length, 3, 5);
    }

    /// <summary>The grain still counts that attempt, so the next warning would come an hour later.</summary>
    [Fact]
    public async Task TheEarlyWarningComesAlsoWhenItsAttemptCannotBeStored()
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = _ =>
        {
            if (rig.Silo.Ledger.Calls.Count == 5) rig.Storage.WriteError = new IOException("storage is down");
            throw new TimeoutException("no answer");
        };
        await rig.TellAsync("Work");
        await rig.FlushAsync();
        await rig.RunUntilAsync(TimeSpan.FromSeconds(16), () => rig.Silo.Ledger.Calls.Count);
        Assert.Equal(5, rig.Silo.Ledger.Calls.Count);
        Assert.Contains("attempts=5", Assert.Single(rig.Silo.Engine.FlightLog, f => f.EventKind == "OUTBOX_BATCH_RETRYING").Detail);
        rig.Storage.WriteError = null;
    }

    /// <summary>The grain's own timer makes these attempts. A failure of its storage still warns.</summary>
    [Fact]
    public async Task ABackgroundFlushDoesNotWarnAboutEveryFailedAttempt()
    {
        var storage = new CopyingStorage();
        await using var silo = await FlowSilo.StartAsync(new DeliveryBindingEntry(FailureBackoffMinSeconds: 0.001, FailureBackoffMaxSeconds: 0.001), storage);
        var log = new OrleansProofPolicyTests.LogCapture();
        silo.Host.Services.GetRequiredService<ILoggerFactory>().AddProvider(log);
        silo.Ledger.During = _ => throw new TimeoutException("no answer");
        await silo.TellAsync("Desk", "K", "Work");
        await UntilAsync(() => Task.FromResult(silo.Ledger.Calls.Count >= 12), "twelve attempts");
        string[] Warnings() => log.Warnings.Where(message => message.Contains("utbox")).ToArray();
        Assert.Contains("is not delivered yet", Assert.Single(Warnings()));

        storage.WriteError = new InvalidOperationException("storage is broken");
        await UntilAsync(() => Task.FromResult(Warnings().Any(message => message.Contains("Background outbox flush failed"))), "the storage failure");
    }

    [Fact]
    public async Task AnOperatorCanRetryNowOrStop()
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = _ => throw new TimeoutException("no answer");
        await rig.TellAsync("Work");
        await rig.FlushAsync();
        var pending = (await rig.Desk.InspectStateAsync()).PendingOutbox;
        var id = pending[0].ItemId;
        Assert.Equal(OutboxItemChange.WrongStatus, (await rig.Desk.RetryOutboxItemNowAsync(pending[1].ItemId)).Change);
        Assert.Equal(OutboxItemChange.WrongStatus, (await rig.Desk.RequeueDeadOutboxAsync(id)).Change);
        Assert.Equal(OutboxItemChange.NotFound, (await rig.Desk.StopRetryingOutboxItemAsync(Guid.NewGuid())).Change);

        // It is tried without a flush from outside.
        Assert.Equal(OutboxItemChange.Done, (await rig.Desk.RetryOutboxItemNowAsync(id)).Change);
        await UntilAsync(async () => await rig.FindWaitingAsync() is { Attempts: 1 }, "the attempt");
        Assert.Equal(2, rig.Silo.Ledger.Calls.Count);

        // A running attempt may succeed, so it is left alone.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Silo.Ledger.During = async _ => { await release.Task; throw new TimeoutException("still no answer"); };
        rig.Clock.Elapsed += TimeSpan.FromSeconds(5);
        var running = rig.FlushAsync();
        await UntilAsync(() => Task.FromResult(rig.Silo.Ledger.Calls.Count == 3), "the running attempt");
        Assert.Equal(OutboxItemChange.Delivering, (await rig.Desk.RetryOutboxItemNowAsync(id)).Change);
        Assert.Equal(OutboxItemChange.Delivering, (await rig.Desk.StopRetryingOutboxItemAsync(id)).Change);
        var joined = rig.Desk.FlushPendingOutboxAsync();
        release.SetResult();
        await running;
        // Whoever waits for a delivery that somebody else started learns what failed, too.
        Assert.Equal("still no answer", (await Assert.ThrowsAsync<TimeoutException>(() => joined)).Message);

        Assert.Equal(new OutboxItemResult(OutboxItemChange.Done, 4), await rig.Desk.StopRetryingOutboxItemAsync(id));
        Assert.Equal("Stopped by an operator. Last error: still no answer", (await rig.Desk.InspectStateAsync()).DeadOutbox[0].LastError);
        rig.Clock.Elapsed += TimeSpan.FromHours(1);
        await rig.FlushAsync();
        Assert.Equal(3, rig.Silo.Ledger.Calls.Count);
    }

    [Theory]
    [InlineData("Pass")]
    [InlineData("Ask")]
    public async Task AReceiverWithoutStateIsNotAskedAgainAfterTheWindow(string message)
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = _ => throw new TimeoutException("no answer");
        rig.Silo.Model.Error = new TimeoutException("no answer");
        int Attempts() => message == "Pass" ? rig.Silo.Ledger.Calls.Count : rig.Silo.Model.Calls;
        await rig.TellAsync(message);
        await rig.FlushAsync();
        var before = Attempts();
        Assert.True(before > 0);
        rig.Clock.Elapsed = TimeSpan.FromHours(23);
        await rig.FlushAsync();
        Assert.Equal(before, Attempts());
        var dead = Assert.Single((await rig.Desk.InspectStateAsync()).DeadOutbox);
        Assert.Equal(OutboxItemChange.NeedsConfirmation, (await rig.Desk.RequeueDeadOutboxAsync(dead.ItemId)).Change);
        if (message == "Ask") Assert.Contains(rig.Silo.Engine.FlightLog, f => f.EventKind == "AGENT_ERROR_ESCALATE");
    }

    /// <summary>The receiver repeats its whole turn. Its first call is still safe, but the agent's turn comes after the window.</summary>
    [Fact]
    public async Task TheWindowCanEndWhileAStatelessActorRepeatsItsTurn()
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = call => call == "K relay end" ? throw new TimeoutException("no answer") : Task.CompletedTask;
        await rig.TellAsync("Pass");
        await rig.FlushAsync();
        Assert.Equal(1, rig.Silo.Model.Calls);
        rig.Clock.Elapsed = TimeSpan.FromHours(22);
        rig.Silo.Ledger.During = _ =>
        {
            rig.Clock.Elapsed = TimeSpan.FromHours(24);
            return Task.CompletedTask;
        };
        await rig.FlushAsync();
        Assert.Equal(["K relay", "K relay end", "K relay"], rig.Silo.Ledger.Calls);
        Assert.Equal(1, rig.Silo.Model.Calls);
        Assert.Contains("may have forgotten", Assert.Single((await rig.Desk.InspectStateAsync()).DeadOutbox).LastError);
    }

    [Fact]
    public async Task AFailureThatCannotBeStoredStillWaits()
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = _ =>
        {
            rig.Storage.WriteError = new IOException("storage is down");
            throw new TimeoutException("no answer");
        };
        await rig.TellAsync("Work");
        for (var i = 0; i < 5; i++) await rig.FlushAsync();
        await Task.Delay(300);
        Assert.Single(rig.Silo.Ledger.Calls);
        rig.Storage.WriteError = null;
        rig.Silo.Ledger.During = _ => Task.CompletedTask;
        rig.Clock.Elapsed += TimeSpan.FromSeconds(1);
        await rig.DrainAsync();
        Assert.Equal(["K first", "K first", "K second"], rig.Silo.Ledger.Calls);
    }

    [Fact]
    public async Task ACallThatWasGivenUpIsNotRepeatedWhenThatCannotBeStored()
    {
        await using var rig = await RetryRig.StartAsync();
        rig.Silo.Ledger.During = _ =>
        {
            rig.Storage.WriteError = new IOException("storage is down");
            throw Http(HttpStatusCode.BadRequest);
        };
        await rig.TellAsync("Work");
        for (var i = 0; i < 5; i++) await rig.FlushAsync();
        Assert.Single((await rig.Desk.InspectStateAsync()).PendingOutbox, item => item.Attempts == 1);
        rig.Storage.WriteError = null;
        await rig.FlushAsync();
        Assert.Single(rig.Silo.Ledger.Calls);
        Assert.Equal(4, (await rig.Desk.InspectStateAsync()).DeadOutbox.Count);
    }

    public static TheoryData<Exception, DeliveryFailureKind> ErrorsFromOtherSilos => new()
    {
        { new OrgSecurityViolationException("no"), DeliveryFailureKind.Limited },
        { Http(HttpStatusCode.BadRequest), DeliveryFailureKind.Permanent },
        { new OrgConfigurationException("no adapter"), DeliveryFailureKind.Limited },
        { Http(HttpStatusCode.ServiceUnavailable), DeliveryFailureKind.Temporary },
        { new SiloUnavailableException("gone"), DeliveryFailureKind.Temporary },
        { new StackExchange.Redis.RedisConnectionException(StackExchange.Redis.ConnectionFailureType.SocketFailure, "down"), DeliveryFailureKind.Temporary },
        { new Azure.RequestFailedException(503, "busy"), DeliveryFailureKind.Temporary }
    };

    /// <summary>By default Orleans replaces the exceptions of other libraries with a serialization error.</summary>
    [Theory]
    [MemberData(nameof(ErrorsFromOtherSilos))]
    public async Task AnErrorKeepsItsMeaningBetweenSilos(Exception error, DeliveryFailureKind kind)
    {
        // A server registers its stores, which tells the runtime about their SDK's errors.
        AutoOrg.Persistence.AzureStorage.AzureStoragePersistence.Register();
        await using var silo = await FlowSilo.StartAsync(null);
        var host = silo.Host.Services.GetRequiredService<IOrleansEffectHost>();
        DeliveryFailures.MarkKind(error, host.KindOf(error));
        var serializer = silo.Host.Services.GetRequiredService<Serializer>();
        var received = serializer.Deserialize<Exception>(serializer.SerializeToArray(error))!;
        Assert.Equal((error.GetType(), error.Message, kind), (received.GetType(), received.Message, host.KindOf(received)));
    }

    [Fact]
    public async Task AFailureOnAnotherSiloKeepsTheWholeWindow()
    {
        var (clock, storage, port) = (new Clock(), new CopyingStorage(), GetFreePort());
        await using var one = await FlowSilo.StartAsync(null, storage, clock, new(port, null));
        await using var two = await FlowSilo.StartAsync(null, storage, clock, new(GetFreePort(), new IPEndPoint(IPAddress.Loopback, port)));
        FlowSilo[] silos = [one, two];
        foreach (var silo in silos) silo.Lookup.During = _ => throw Http(HttpStatusCode.ServiceUnavailable);

        var grains = one.Host.Services.GetRequiredService<IGrainFactory>();
        async Task<bool> ActivateOnAsync(FlowSilo silo, IOrgActorGrain target)
        {
            var address = silo.Host.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress;
            RequestContext.Set(IPlacementDirector.PlacementHintKey, address);
            try { await target.InspectStateAsync(); }
            finally { RequestContext.Clear(); }
            return address.Equals(await grains.GetGrain<IManagementGrain>(0).GetActivationAddress(target));
        }
        // The hint is ignored until the first silo knows that the second one has joined.
        var (key, n) = ("", 0);
        await UntilAsync(async () =>
        {
            key = $"K{n++}";
            return await ActivateOnAsync(one, one.Grain("Desk", key)) & await ActivateOnAsync(two, one.Grain("Busy", key));
        }, "a sender and its receiver on different silos");
        await one.TellAsync("Desk", key, "Send");
        var grain = one.Grain("Desk", key);
        async Task FlushAsync()
        {
            try { await grain.FlushPendingOutboxAsync(); }
            catch { }
        }

        await FlushAsync();
        for (var attempt = 2; attempt <= 10; attempt++)
        {
            clock.Elapsed += TimeSpan.FromMinutes(5);
            await FlushAsync();
        }
        Assert.Equal((0, 10), (one.Lookup.Calls.Count, two.Lookup.Calls.Count));
        var waiting = Assert.Single((await grain.InspectStateAsync()).PendingOutbox);
        Assert.Equal(("returned 503", 10, 0), (waiting.LastError, waiting.Attempts, waiting.LimitedAttempts));
        foreach (var silo in silos) silo.Lookup.During = _ => Task.CompletedTask;
        clock.Elapsed += TimeSpan.FromMinutes(5);
        await FlushAsync();
        Assert.Empty((await grain.InspectStateAsync()).PendingOutbox);
        Assert.Equal("1", (await one.Grain("Busy", key).InspectStateAsync()).FieldsJson["hits"]);
    }
}
