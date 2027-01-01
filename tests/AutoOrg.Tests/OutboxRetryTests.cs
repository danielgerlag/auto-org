using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Tests;

/// <summary>How long a failed outbox delivery is repeated, and what an operator can do meanwhile. `[delivery] failure_*`.</summary>
public sealed class OutboxRetryTests
{
    private const string Source = """
        org Payments version "1.0"
        msg Pay(id: Id, n: Int)
        msg Split(id: Id, n: Int)
        msg Three(id: Id, n: Int)
        msg Announce(id: Id, n: Int)
        msg Announced(id: Id)
        msg Forward(id: Id, n: Int)
        msg Forwarded(id: Id, n: Int)
        msg Check(id: Id, n: Int)
        msg Checked(id: Id, n: Int)
        role Owner sla 1h timeout expire
        irreversible tool Bank {
          transfer(n: Int) -> Str
        }
        actor Desk[id: Id] {
          state { last = 0 }
          on p: Pay from Client {
            last = p.n
            call Bank.transfer(p.n)
          }
          on a: Announce from Client {
            last = a.n
            emit Announced(a.id) -> External
            call Bank.transfer(a.n)
          }
          on s: Split from Client {
            last = s.n
            call Bank.transfer(1)
            call Bank.transfer(2)
          }
          on t: Three from Client {
            last = t.n
            call Bank.transfer(1)
            call Bank.transfer(2)
            call Bank.transfer(3)
          }
          on f: Forward from Client {
            last = f.n
            emit Forwarded(f.id, f.n) -> Payer
          }
          on c: Check from Client {
            last = c.n
            emit Checked(c.id, c.n) -> Payer
          }
        }
        stateless actor Payer {
          on f: Forwarded from Desk { call Bank.transfer(f.n) }
          on c: Checked from Desk {
            call Bank.transfer(c.n)
            escalate Owner reason "checked"
          }
        }
        """;

    /// <summary>For tests that count attempts and don't measure waits.</summary>
    internal static OutboxRetryPolicy WithoutWaiting(int maxAttempts)
        => new() { MaxAttempts = maxAttempts, BackoffMin = TimeSpan.Zero, BackoffMax = TimeSpan.Zero };

    private sealed class Clock : TimeProvider
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        public TimeSpan Elapsed { get; set; }
        public override DateTimeOffset GetUtcNow() => _start + Elapsed;
    }

    private sealed class Bank : IOrgToolAdapter
    {
        public string ToolName => "Bank";
        public Func<Exception?> Answer { get; set; } = () => null;
        public List<(int Transfer, string Key)> Calls { get; } = [];
        /// <summary>A transfer whose call doesn't return before <see cref="Release"/>, whatever its caller cancels.</summary>
        public int? Hangs { get; set; }
        public TaskCompletionSource<object?> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            var transfer = Convert.ToInt32(args["n"]);
            lock (Calls) Calls.Add((transfer, ctx.IdempotencyKey!));
            if (transfer == Hangs) return Release.Task;
            return Answer() is { } error ? Task.FromException<object?>(error) : Task.FromResult<object?>("ok");
        }
    }

    private sealed class Desk : IAsyncDisposable
    {
        private readonly OrgBundle _bundle = OrgBundle.Build(AorgParser.Parse(Source), Source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        public Store Store { get; } = new();
        private OrgFabricEngine? _engine;
        public Clock Clock { get; } = new();
        public Bank Bank { get; } = new();
        public List<string> Log { get; } = [];
        public OrgFabricEngine Engine => _engine ??= new OrgFabricEngine(_bundle, ProofPolicy.DevBfs,
            new(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()), [Bank],
            new AutoRespondRoleTaskHandler(), actorStateStore: Store, timeProvider: Clock) { OnErrorLog = Log.Add };

        public async Task PayAsync(int n, string msg = "Pay", string id = "A")
        {
            try
            {
                await Engine.SubmitExternalAsync($"c{n}", "Client", "Desk", msg, new() { ["id"] = id, ["n"] = n }, $"e{n}");
            }
            catch (Exception ex) when (ex is not Xunit.Sdk.XunitException) { }
        }

        /// <summary>Recovers every second until <paramref name="until"/>, as a server does.</summary>
        public async Task RunUntilAsync(TimeSpan until, TimeSpan? step = null)
        {
            while (Clock.Elapsed < until)
            {
                Clock.Elapsed += step ?? TimeSpan.FromSeconds(1);
                await Engine.RecoverPendingOutboxesAsync(isolateFailures: true);
            }
        }

        public async Task RestartAsync()
        {
            await Engine.DisposeAsync();
            _engine = null;
        }

        public ValueTask DisposeAsync() => Engine.DisposeAsync();
    }

    private static Exception Cosmos(HttpStatusCode status) => new Microsoft.Azure.Cosmos.CosmosException("cosmos", status, 0, "", 0);

    private static HttpRequestException Http(HttpStatusCode status) => new($"returned {(int)status}", null, status);

    [Fact]
    public async Task ACallSurvivesATenHourOutageAndARestart()
    {
        await using var desk = new Desk();
        var attempts = new List<TimeSpan>();
        desk.Bank.Answer = () =>
        {
            attempts.Add(desk.Clock.Elapsed);
            return desk.Clock.Elapsed < TimeSpan.FromHours(10) ? Http(HttpStatusCode.ServiceUnavailable) : null;
        };
        await desk.PayAsync(1);
        await desk.PayAsync(2);
        await desk.RunUntilAsync(TimeSpan.FromHours(1));

        // It used to give up after about 15 seconds.
        var waits = attempts.Zip(attempts.Skip(1), (a, b) => b - a).ToList();
        Assert.InRange(waits[0].TotalSeconds, 0.8, 2);
        Assert.All(waits.Zip(waits.Skip(1)).Take(8), pair => Assert.True(pair.Second > pair.First, string.Join(", ", waits)));
        Assert.All(waits.Skip(9), wait => Assert.InRange(wait.TotalMinutes, 4, 5.1));
        var retrying = Assert.Single(await desk.Engine.ListRetryingOutboxBatchesAsync());
        Assert.Equal("c1", retrying.Batch.CorrelationId);
        Assert.Equal(desk.Engine.OutboxRetry.Window, retrying.GivesUpAtUtc - retrying.Batch.FirstFailedAtUtc);

        // A restart recovers everything at once, except what waits for its next attempt.
        await desk.RestartAsync();
        var before = attempts.Count;
        await desk.Engine.RecoverPendingOutboxesAsync();
        Assert.Equal(before, attempts.Count);

        await desk.RunUntilAsync(TimeSpan.FromHours(10) + TimeSpan.FromMinutes(6));
        Assert.Single(desk.Bank.Calls.Where(call => call.Transfer == 1).Select(call => call.Key).Distinct());
        Assert.Equal([1, 2], desk.Bank.Calls.Select(call => call.Transfer).Distinct());
        Assert.Equal(2, attempts.Count(at => at >= TimeSpan.FromHours(10)));
        Assert.Empty(await desk.Engine.ListRetryingOutboxBatchesAsync());
        Assert.Empty(await desk.Engine.ListDeadOutboxBatchesAsync());
    }

    /// <summary>A custom tool can ignore its cancellation token. That must not stop the retries of every other actor.</summary>
    [Fact]
    public async Task ACallThatHangsDoesNotStopOtherRetries()
    {
        await using var desk = new Desk();
        desk.Engine.RecoveryWait = TimeSpan.FromMilliseconds(200);
        desk.Engine.OutboxRetry = WithoutWaiting(100);
        desk.Engine.OutboxLeaseDuration = TimeSpan.FromSeconds(1);
        desk.Bank.Answer = () => new TimeoutException("no answer");
        await desk.PayAsync(1);
        await desk.PayAsync(2, id: "B");
        desk.Bank.Hangs = 1;
        for (var sweep = 0; sweep < 3; sweep++)
            await desk.Engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero).WaitAsync(TimeSpan.FromSeconds(10));
        lock (desk.Bank.Calls)
        {
            // The hung call keeps the claim on its batch, so it isn't sent again next to itself.
            Assert.Equal(2, desk.Bank.Calls.Count(call => call.Transfer == 1));
            Assert.Equal(4, desk.Bank.Calls.Count(call => call.Transfer == 2));
        }
        // Nor does it keep the host from stopping.
        await desk.RestartAsync().WaitAsync(TimeSpan.FromSeconds(15));
        // And the next host gets the batch, although the call still hangs in this process.
        desk.Bank.Hangs = null;
        desk.Bank.Answer = () => null;
        for (var deadline = DateTime.UtcNow.AddSeconds(15); (await desk.Store.LoadStalePendingOutboxesAsync(new Dictionary<string, ActorDecl> { ["Desk"] = desk.Engine.ActiveBundle.Spec.Actors[0] }, TimeSpan.Zero)).Count > 0;)
        {
            Assert.True(DateTime.UtcNow < deadline, "The lease of the hung call was never given up.");
            await Task.Delay(100);
            await desk.Engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero);
        }
        lock (desk.Bank.Calls) Assert.Equal(3, desk.Bank.Calls.Count(call => call.Transfer == 1));
    }

    /// <summary>The next host runs the stateless turn again, so what is left of it must not happen here too.</summary>
    [Fact]
    public async Task ACallThatReturnsAfterTheHostStoppedDoesNotContinueItsTurn()
    {
        await using var desk = new Desk();
        desk.Bank.Hangs = 1;
        var engine = desk.Engine;
        var paying = desk.PayAsync(1, "Check");
        for (var i = 0; i < 500 && desk.Bank.Calls.Count == 0; i++) await Task.Delay(10);
        Assert.Single(desk.Bank.Calls);
        await desk.RestartAsync().WaitAsync(TimeSpan.FromSeconds(15));
        desk.Bank.Release.SetResult("ok");
        await paying.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain(engine.FlightLog, f => f.EventKind == "ESCALATED");
    }

    [Fact]
    public async Task AWarningComesEarlyAndThenAboutEveryHour()
    {
        await using var desk = new Desk();
        desk.Bank.Answer = () => new SocketException((int)SocketError.ConnectionRefused);
        await desk.PayAsync(1);
        await desk.RunUntilAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(desk.Log);
        await desk.RunUntilAsync(TimeSpan.FromSeconds(20));
        Assert.Contains("is not delivered yet: failing since", Assert.Single(desk.Log));
        await desk.RunUntilAsync(TimeSpan.FromHours(3));
        Assert.InRange(desk.Log.Count, 3, 5);
        Assert.Equal(desk.Log.Count, desk.Engine.FlightLog.Count(f => f.EventKind == "OUTBOX_BATCH_RETRYING"));
    }

    [Theory]
    [InlineData(400, 1)]
    [InlineData(404, 8)]
    public async Task ACallThatIsRefusedStopsEarly(int status, int attempts)
    {
        await using var desk = new Desk();
        desk.Bank.Answer = () => Http((HttpStatusCode)status);
        await desk.PayAsync(1);
        await desk.RunUntilAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(attempts, desk.Bank.Calls.Count);
        Assert.Equal(attempts, Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync()).Batch.Attempts);
    }

    /// <summary>A gateway that is restarting may answer 404 for a moment. After an outage, one such answer must not end the retries.</summary>
    [Fact]
    public async Task TemporaryFailuresDoNotUseUpTheLimit()
    {
        await using var desk = new Desk();
        desk.Bank.Answer = () => desk.Bank.Calls.Count switch { < 20 => Http(HttpStatusCode.BadGateway), < 23 => Http(HttpStatusCode.NotFound), _ => null };
        await desk.PayAsync(1);
        await desk.RunUntilAsync(TimeSpan.FromHours(3));
        Assert.Equal(23, desk.Bank.Calls.Count);
        Assert.Empty(await desk.Engine.ListDeadOutboxBatchesAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterTheWindowOnlyAPersonCanSendTheCallAgain(bool hostWasDown)
    {
        await using var desk = new Desk();
        desk.Bank.Answer = () => new TimeoutException("no answer");
        await desk.PayAsync(1);
        if (hostWasDown)
        {
            await desk.RestartAsync();
            desk.Clock.Elapsed = TimeSpan.FromDays(3);
            await desk.Engine.RecoverPendingOutboxesAsync();
            Assert.Single(desk.Bank.Calls);
        }
        else
        {
            await desk.RunUntilAsync(TimeSpan.FromHours(24), TimeSpan.FromSeconds(30));
            Assert.InRange(desk.Bank.Calls.Count, 270, 360);
        }

        var dead = Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync());
        Assert.True(dead.NeedsConfirmation);
        if (hostWasDown) Assert.Contains("may have forgotten its idempotency key", dead.Batch.LastError);

        desk.Bank.Answer = () => null;
        var calls = desk.Bank.Calls.Count;
        var id = dead.Batch.BatchId;
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.NeedsConfirmation, (await desk.Engine.RequeueDeadOutboxBatchAsync(id)).Change);
        await desk.Engine.RecoverPendingOutboxesAsync();
        Assert.Equal(calls, desk.Bank.Calls.Count);
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await desk.Engine.RequeueDeadOutboxBatchAsync(id, confirmed: true)).Change);
        await desk.Engine.RecoverPendingOutboxesAsync();
        Assert.Equal(calls + 1, desk.Bank.Calls.Count);
        Assert.Empty(await desk.Engine.ListDeadOutboxBatchesAsync());
    }

    /// <summary>The stored cursor then still points at the emit, although it was the transfer that got no answer.</summary>
    [Fact]
    public async Task ALostCheckpointDoesNotHideACallThatMayHaveHappened()
    {
        await using var desk = new Desk();
        desk.Store.LosesCheckpoints = true;
        desk.Bank.Answer = () => new TimeoutException("no answer");
        await desk.PayAsync(1, "Announce");
        desk.Clock.Elapsed = TimeSpan.FromDays(3);
        await desk.Engine.RecoverPendingOutboxesAsync();
        Assert.Single(desk.Bank.Calls);
        var dead = Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync());
        Assert.Equal((0, true), (dead.Batch.DeliveredThrough, dead.NeedsConfirmation));
    }

    /// <summary>Otherwise the window would start again, and the bank could have forgotten the transfer's key by its end.</summary>
    [Fact]
    public async Task ProgressStoredLateDoesNotRestartTheWindowOfTheCallThatFailed()
    {
        await using var desk = new Desk();
        desk.Store.LosesCheckpoints = true;
        desk.Bank.Answer = () => new TimeoutException("no answer");
        await desk.PayAsync(1, "Announce");
        await desk.RunUntilAsync(TimeSpan.FromHours(20), TimeSpan.FromHours(1));
        desk.Store.LosesCheckpoints = false;
        await desk.RunUntilAsync(TimeSpan.FromHours(22), TimeSpan.FromHours(1));
        Assert.Equal(1, Assert.Single(await desk.Engine.ListRetryingOutboxBatchesAsync()).Batch.DeliveredThrough);
        await desk.RunUntilAsync(TimeSpan.FromHours(24), TimeSpan.FromHours(1));
        Assert.True(Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync()).NeedsConfirmation);
    }

    [Fact]
    public async Task TheWindowCanEndWhileEarlierEffectsAreRepeated()
    {
        await using var desk = new Desk();
        desk.Store.LosesCheckpoints = true;
        desk.Bank.Answer = () => desk.Bank.Calls[^1].Transfer == 1 ? null : new TimeoutException("no answer");
        await desk.PayAsync(1, "Split");

        desk.Clock.Elapsed = TimeSpan.FromHours(22);
        desk.Bank.Answer = () => { desk.Clock.Elapsed += TimeSpan.FromHours(2); return null; };
        await desk.Engine.RecoverPendingOutboxesAsync(isolateFailures: true);
        Assert.Equal([1, 2, 1], desk.Bank.Calls.Select(c => c.Transfer));
        Assert.True(Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync()).NeedsConfirmation);
    }

    /// <summary>A stateless receiver keeps nothing that shows whether it already paid.</summary>
    [Fact]
    public async Task TheWindowCanEndWhileAMessageWaitsForItsReceiver()
    {
        await using var desk = new Desk();
        desk.Bank.Answer = () => new TimeoutException("no answer");
        await desk.PayAsync(1, "Forward");
        Assert.Single(desk.Bank.Calls);

        desk.Clock.Elapsed = TimeSpan.FromHours(22);
        desk.Engine.OnActorTurnExecuted = (_, _, _, _, _) => desk.Clock.Elapsed = TimeSpan.FromHours(30);
        await desk.Engine.RecoverPendingOutboxesAsync(isolateFailures: true);
        Assert.Single(desk.Bank.Calls);
        Assert.True(Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync()).NeedsConfirmation);
    }

    /// <summary>A requeue inside the window needs no check, but it can't stretch the automatic retries past the end of the window.</summary>
    [Fact]
    public async Task ARequeueKeepsTheAgeOfTheCall()
    {
        await using var desk = new Desk();
        desk.Bank.Answer = () => Http(HttpStatusCode.BadRequest);
        await desk.PayAsync(1);
        desk.Clock.Elapsed = TimeSpan.FromHours(20);
        desk.Bank.Answer = () => Http(HttpStatusCode.ServiceUnavailable);
        var id = Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync()).Batch.BatchId;
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await desk.Engine.RequeueDeadOutboxBatchAsync(id)).Change);
        await desk.RunUntilAsync(TimeSpan.FromHours(22), TimeSpan.FromSeconds(30));
        Assert.Single(await desk.Engine.ListRetryingOutboxBatchesAsync());
        await desk.RunUntilAsync(TimeSpan.FromHours(23), TimeSpan.FromSeconds(30));
        Assert.True(Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync()).NeedsConfirmation);
    }

    /// <summary>The next effect gets a new count once the store knows that the first one is done. Until then the waits keep growing.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 4)]
    public async Task ProgressStartsANewCountOnlyWhenItIsStored(bool lost, int attempts)
    {
        await using var desk = new Desk();
        desk.Bank.Answer = () => Http(HttpStatusCode.ServiceUnavailable);
        await desk.PayAsync(1, "Split");
        await desk.RunUntilAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(3, desk.Bank.Calls.Count);

        desk.Store.LosesCheckpoints = lost;
        desk.Bank.Answer = () => desk.Bank.Calls[^1].Transfer == 1 ? null : Http(HttpStatusCode.ServiceUnavailable);
        while (desk.Bank.Calls[^1].Transfer == 1) await desk.RunUntilAsync(desk.Clock.Elapsed + TimeSpan.FromSeconds(1));
        var batch = Assert.Single(await desk.Engine.ListRetryingOutboxBatchesAsync()).Batch;
        Assert.Equal(attempts, batch.Attempts);
        Assert.InRange((batch.NextAttemptAtUtc!.Value - desk.Clock.GetUtcNow()).TotalSeconds, attempts == 1 ? 0.8 : 6.4, attempts == 1 ? 1 : 8);
    }

    [Fact]
    public async Task AnOperatorCanRetryNowOrStop()
    {
        await using var desk = new Desk();
        desk.Bank.Answer = () => Http(HttpStatusCode.ServiceUnavailable);
        await desk.PayAsync(1);
        await desk.PayAsync(2);
        await desk.RunUntilAsync(TimeSpan.FromMinutes(30));
        var id = Assert.Single(await desk.Engine.ListRetryingOutboxBatchesAsync()).Batch.BatchId;

        var calls = desk.Bank.Calls.Count;
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await desk.Engine.RetryOutboxBatchNowAsync(id)).Change);
        await desk.Engine.RecoverPendingOutboxesAsync(isolateFailures: true);
        Assert.Equal(calls + 1, desk.Bank.Calls.Count);

        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await desk.Engine.StopRetryingOutboxBatchAsync(id)).Change);
        Assert.StartsWith("Stopped by an operator. Last error: returned 503", Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync()).Batch.LastError);
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.WrongStatus, (await desk.Engine.StopRetryingOutboxBatchAsync(id)).Change);
        desk.Bank.Answer = () => null;
        await desk.Engine.DiscardDeadOutboxBatchAsync(id);
        await desk.Engine.RecoverPendingOutboxesAsync();
        Assert.Equal(2, desk.Bank.Calls[^1].Transfer);
    }

    /// <summary>The first call of the batch gets through between the operator's look at it and the lease, and the second fails.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARequestForOneEffectDoesNotChangeTheNext(bool stop)
    {
        await using var desk = new Desk();
        desk.Bank.Answer = () => Http(HttpStatusCode.ServiceUnavailable);
        await desk.PayAsync(1, "Split");
        var seen = Assert.Single(await desk.Engine.ListRetryingOutboxBatchesAsync()).Batch;
        await desk.RunUntilAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(seen.Version, Assert.Single(await desk.Engine.ListRetryingOutboxBatchesAsync()).Batch.Version);

        desk.Bank.Answer = () => desk.Bank.Calls[^1].Transfer == 1 ? null : Http(HttpStatusCode.ServiceUnavailable);
        while (desk.Bank.Calls[^1].Transfer == 1) await desk.RunUntilAsync(desk.Clock.Elapsed + TimeSpan.FromSeconds(1));
        var result = await (stop ? desk.Engine.StopRetryingOutboxBatchAsync(seen.BatchId, seen.Version) : desk.Engine.RetryOutboxBatchNowAsync(seen.BatchId, seen.Version));
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Changed, result.Change);
        var now = Assert.Single(await desk.Engine.ListRetryingOutboxBatchesAsync()).Batch;
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await desk.Engine.StopRetryingOutboxBatchAsync(seen.BatchId, now.Version)).Change);
    }

    [Fact]
    public async Task ARequestForOneFailureDoesNotSendTheNextAgain()
    {
        await using var desk = new Desk();
        desk.Bank.Answer = () => Http(HttpStatusCode.BadRequest);
        await desk.PayAsync(1);
        var seen = Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync()).Batch;
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await desk.Engine.RequeueDeadOutboxBatchAsync(seen.BatchId, version: seen.Version)).Change);
        desk.Bank.Answer = () => Http(HttpStatusCode.UnprocessableEntity);
        await desk.Engine.RecoverPendingOutboxesAsync(isolateFailures: true);

        var now = Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync()).Batch;
        Assert.Equal((seen.Attempts, seen.FirstFailedAtUtc), (now.Attempts, now.FirstFailedAtUtc));
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Changed, (await desk.Engine.RequeueDeadOutboxBatchAsync(seen.BatchId, version: seen.Version)).Change);
    }

    /// <summary>
    /// Discarding the batch instead would lose the third transfer without a word. With a lost checkpoint, the stored cursor is
    /// still at the first transfer, although that got through and it was the second that failed.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACallThatWentThroughCountsAsDoneAndTheRestGoesOn(bool lostCheckpoint)
    {
        await using var desk = new Desk();
        desk.Store.LosesCheckpoints = lostCheckpoint;
        desk.Bank.Answer = () => desk.Bank.Calls[^1].Transfer == 1 ? null : Http(HttpStatusCode.ServiceUnavailable);
        await desk.PayAsync(1, "Three");
        await desk.PayAsync(4);
        var retrying = Assert.Single(await desk.Engine.ListRetryingOutboxBatchesAsync()).Batch;
        Assert.Equal(lostCheckpoint ? 0 : 1, retrying.DeliveredThrough);
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.WrongStatus, (await desk.Engine.ConfirmDeadOutboxCallAsync(retrying.BatchId)).Change);
        await desk.Engine.StopRetryingOutboxBatchAsync(retrying.BatchId);
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Changed, (await desk.Engine.ConfirmDeadOutboxCallAsync(retrying.BatchId, retrying.Version)).Change);

        // The window of the call that failed is over. That of the third transfer hasn't begun.
        desk.Clock.Elapsed = TimeSpan.FromDays(3);
        desk.Store.LosesCheckpoints = false;
        desk.Bank.Answer = () => null;
        var dead = Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync());
        Assert.True(dead.NeedsConfirmation);
        Assert.EndsWith(":2", dead.Batch.FailedCall!.IdempotencyKey);
        Assert.Equal(3, Assert.IsType<InvokeIrreversibleToolOutbox>(Assert.Single(dead.Batch.EffectsAfterCurrent)).NamedArgs["n"]);
        var calls = desk.Bank.Calls.Count;

        desk.Store.LosesRequeues = true;
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Delivering, (await desk.Engine.ConfirmDeadOutboxCallAsync(dead.Batch.BatchId)).Change);
        Assert.Equal(dead.Batch.Version, Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync()).Batch.Version);
        Assert.DoesNotContain(desk.Engine.FlightLog, f => f.EventKind == "OUTBOX_CALL_CONFIRMED");
        desk.Store.LosesRequeues = false;

        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await desk.Engine.ConfirmDeadOutboxCallAsync(dead.Batch.BatchId, dead.Batch.Version, "owner")).Change);
        await desk.RunUntilAsync(desk.Clock.Elapsed + TimeSpan.FromSeconds(3));
        Assert.Equal([3, 4], desk.Bank.Calls.Skip(calls).Select(c => c.Transfer));
        Assert.Empty(await desk.Engine.ListFailedOutboxBatchesAsync());
        Assert.Contains($"by=owner call=Bank.transfer idem={dead.Batch.FailedCall.IdempotencyKey}",
            Assert.Single(desk.Engine.FlightLog, f => f.EventKind == "OUTBOX_CALL_CONFIRMED").Detail);
    }

    /// <summary>A call can be sent, and be refused before it goes out on the next try.</summary>
    [Fact]
    public void OneTryThatWasSentIsEnough()
    {
        var now = DateTimeOffset.UtcNow;
        ActorDeliveryEffect Call(int n) => new($"{n}", new InvokeIrreversibleToolOutbox($"k{n}", "Bank", "transfer", new Dictionary<string, object?>()));
        var batch = new ActorDeliveryBatch("b", "e", "c", now, "law", [], new Dictionary<string, object?>(), [Call(1), Call(2)],
            [new OrgEnvelope("r", "c", "Client", "Desk", "Pay", new Dictionary<string, object?>())]);
        BatchFailure Failure(bool sent, int effect = 0) => new("no", now, NextAttemptAtUtc: null, Effect: effect, NotSent: !sent);

        Assert.Null(batch.Failed(Failure(sent: false)).FailedCall);
        Assert.Null(batch.Failed(Failure(sent: false)).Failed(Failure(sent: false)).FailedCall);
        Assert.Equal("k1", batch.Failed(Failure(sent: true)).Failed(Failure(sent: false)).FailedCall?.IdempotencyKey);
        Assert.Equal("k1", batch.Failed(Failure(sent: false)).Failed(Failure(sent: true)).FailedCall?.IdempotencyKey);
        // After a lost checkpoint, the first call is repeated. What happens to it says nothing about the second.
        Assert.Null(batch.Failed(Failure(sent: true)).Failed(Failure(sent: false, effect: 1)).FailedCall);
        Assert.Null(batch.Failed(Failure(sent: false, effect: 1)).Failed(Failure(sent: true)).FailedCall);
        Assert.Equal("k2", batch.Failed(Failure(sent: true, effect: 1)).Failed(Failure(sent: false)).FailedCall?.IdempotencyKey);
        Assert.Equal(("replay Pay", 0), (batch.Advanced(2).CurrentName, batch.Advanced(2).ReplaysAfterCurrent.Count()));
    }

    [Fact]
    public async Task OnlyAToolCallCanBeConfirmed()
    {
        await using var desk = new Desk();
        desk.Engine.DeliverExternalOutput += (_, _) => throw Http(HttpStatusCode.BadRequest);
        await desk.PayAsync(1, "Announce");
        var dead = Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync()).Batch;
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.NoFailedCall, (await desk.Engine.ConfirmDeadOutboxCallAsync(dead.BatchId)).Change);
        Assert.Empty(desk.Bank.Calls);
    }

    /// <summary>A request that stalls past its lease must not remove what someone else has decided about since.</summary>
    [Fact]
    public async Task ADropThatLostItsLeaseRemovesNothing()
    {
        await using var desk = new Desk();
        desk.Bank.Answer = () => Http(HttpStatusCode.BadRequest);
        await desk.PayAsync(1, "Split");
        var id = Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync()).Batch.BatchId;
        desk.Store.BeforeAcknowledge = owner => desk.Store.ReleaseBatchClaimAsync("Desk", "A", id, owner);
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Delivering, (await desk.Engine.DiscardDeadOutboxBatchAsync(id)).Change);
        Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync());
        Assert.DoesNotContain(desk.Engine.FlightLog, f => f.EventKind == "OUTBOX_BATCH_DISCARDED");
    }

    [Fact]
    public async Task DroppingABatchSaysWhatIsLost()
    {
        await using var desk = new Desk();
        desk.Bank.Answer = () => Http(HttpStatusCode.BadRequest);
        await desk.PayAsync(1, "Split");
        var dead = Assert.Single(await desk.Engine.ListDeadOutboxBatchesAsync()).Batch;
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Changed, (await desk.Engine.DiscardDeadOutboxBatchAsync(dead.BatchId, "0..dead")).Change);
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await desk.Engine.DiscardDeadOutboxBatchAsync(dead.BatchId, dead.Version, "owner")).Change);
        desk.Bank.Answer = () => null;
        await desk.RunUntilAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, Assert.Single(desk.Bank.Calls).Transfer);
        Assert.EndsWith("by=owner dropped=Bank.transfer, Bank.transfer", Assert.Single(desk.Engine.FlightLog, f => f.EventKind == "OUTBOX_BATCH_DISCARDED").Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunningAttemptIsLeftAlone(bool stop)
    {
        await using var desk = new Desk();
        desk.Bank.Answer = () => Http(HttpStatusCode.ServiceUnavailable);
        await desk.PayAsync(1);
        var id = Assert.Single(await desk.Engine.ListRetryingOutboxBatchesAsync()).Batch.BatchId;
        OrgFabricEngine.OutboxBatchResult? changed = null;
        desk.Bank.Answer = () =>
        {
            changed = (stop ? desk.Engine.StopRetryingOutboxBatchAsync(id) : desk.Engine.RetryOutboxBatchNowAsync(id)).GetAwaiter().GetResult();
            return null;
        };
        await desk.RunUntilAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.Delivering, changed?.Change);
        Assert.Empty(await desk.Engine.ListDeadOutboxBatchesAsync());
    }

    /// <summary>The batch can be delivered after the operator's request found it and before the request gets its lease.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABatchDeliveredMeanwhileIsNotReportedAsChanged(bool stop)
    {
        await using var desk = new Desk();
        desk.Bank.Answer = () => Http(HttpStatusCode.ServiceUnavailable);
        await desk.PayAsync(1);
        var id = Assert.Single(await desk.Engine.ListRetryingOutboxBatchesAsync()).Batch.BatchId;
        desk.Store.BeforeOperatorClaim = () => desk.Store.AcknowledgeAsync("Desk", "A", id);
        var result = await (stop ? desk.Engine.StopRetryingOutboxBatchAsync(id) : desk.Engine.RetryOutboxBatchNowAsync(id));
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.NotFound, result.Change);
    }

    private sealed class Store() : ForwardingActorStateStore(new InMemoryActorStateStore())
    {
        public Func<Task>? BeforeOperatorClaim { get; set; }
        public bool LosesCheckpoints { get; set; }
        public bool LosesRequeues { get; set; }
        public Func<string, Task>? BeforeAcknowledge { get; set; }
        public override Task<bool> RequeueClaimedBatchAsync(string actorName, string key, string batchId, string owner, bool dead, bool restartWindow, int deliveredThrough, CancellationToken ct = default)
            => LosesRequeues ? Task.FromResult(false) : base.RequeueClaimedBatchAsync(actorName, key, batchId, owner, dead, restartWindow, deliveredThrough, ct);
        public override async Task<bool> TryAcknowledgeBatchAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        {
            if (BeforeAcknowledge is { } before) await before(owner);
            return await base.TryAcknowledgeBatchAsync(actorName, key, batchId, owner, ct);
        }
        public override Task<bool> TryCheckpointBatchAsync(string actorName, string key, string batchId, string owner, int deliveredThrough, CancellationToken ct = default)
            => LosesCheckpoints ? throw new IOException("store down") : base.TryCheckpointBatchAsync(actorName, key, batchId, owner, deliveredThrough, ct);
        public override async Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default)
        {
            if (owner.StartsWith("operator:", StringComparison.Ordinal) && BeforeOperatorClaim is { } before) await before();
            return await base.TryClaimBatchAsync(actorName, key, batchId, owner, lease, ct);
        }
    }

    public static TheoryData<Exception, DeliveryFailureKind> Failures => new()
    {
        { new HttpRequestException(HttpRequestError.NameResolutionError), DeliveryFailureKind.Temporary },
        { new InvalidOperationException("wrapped", new IOException("reset")), DeliveryFailureKind.Temporary },
        { new TaskCanceledException("HttpClient.Timeout"), DeliveryFailureKind.Temporary },
        { Http(HttpStatusCode.TooManyRequests), DeliveryFailureKind.Temporary },
        { Http(HttpStatusCode.InternalServerError), DeliveryFailureKind.Temporary },
        // A repeated call can meet its own first attempt.
        { Http(HttpStatusCode.Conflict), DeliveryFailureKind.Limited },
        { Http(HttpStatusCode.Redirect), DeliveryFailureKind.Limited },
        { Http(HttpStatusCode.NotImplemented), DeliveryFailureKind.Permanent },
        { Http(HttpStatusCode.UnprocessableEntity), DeliveryFailureKind.Permanent },
        { Http(HttpStatusCode.PreconditionFailed), DeliveryFailureKind.Permanent },
        { new Azure.RequestFailedException(503, "busy"), DeliveryFailureKind.Temporary },
        { new Azure.RequestFailedException(404, "no table"), DeliveryFailureKind.Limited },
        { Cosmos(HttpStatusCode.TooManyRequests), DeliveryFailureKind.Temporary },
        { Cosmos(HttpStatusCode.Forbidden), DeliveryFailureKind.Limited },
        { new HttpRequestException("no status and no cause"), DeliveryFailureKind.Limited },
        { new FileNotFoundException(), DeliveryFailureKind.Limited },
        { new InvalidOperationException("bug"), DeliveryFailureKind.Limited }
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void FailuresAreSortedByWhetherTheyCanPass(Exception error, DeliveryFailureKind expected)
    {
        // Using a store loads its package, which tells the runtime about its SDK's errors.
        RuntimeHelpers.RunModuleConstructor(typeof(AutoOrg.Persistence.AzureStorage.AzureStoragePersistence).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(AutoOrg.Persistence.Cosmos.CosmosPersistence).Module.ModuleHandle);
        Assert.Equal(expected, DeliveryFailures.KindOf(error));
    }

    [Fact]
    public async Task AnHttpToolReportsItsStatus()
    {
        using var http = new HttpClient(new Refusal(HttpStatusCode.UnprocessableEntity));
        using var tool = new HttpToolAdapter("Bank", new ToolBindingEntry("http", Url: "http://bank.test"), http);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => tool.InvokeAsync("transfer", new OrgCallContext("c", "Desk"), new Dictionary<string, object?>()));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, error.StatusCode);
    }

    /// <summary>A peer answers 503 when its failure can pass, and 500 when it can't tell.</summary>
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, DeliveryFailureKind.Temporary)]
    [InlineData(HttpStatusCode.InternalServerError, DeliveryFailureKind.Limited)]
    public async Task AForwardedDeliveryKeepsThePeersAnswer(HttpStatusCode answer, DeliveryFailureKind expected)
    {
        using var http = new HttpClient(new Refusal(answer));
        var router = new OrgClusterRouter("self", "http://self.test",
            staticPeers: [new ClusterPeer("self", "http://self.test"), new ClusterPeer("peer", "http://peer.test")], httpClient: http);
        var key = Enumerable.Range(0, 100).Select(n => $"k{n}").First(k => !router.ResolveOwnerAsync("Desk", k).GetAwaiter().GetResult().IsLocal);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => router.RouteOrForwardAsync("Desk", key,
            new OrgEnvelope("e", "c", "Client", "Desk", "Pay", new Dictionary<string, object?>()), "self"));
        Assert.Equal(expected, DeliveryFailures.KindOf(error));
    }

    [Theory]
    [InlineData(502, HttpStatusCode.ServiceUnavailable)]
    [InlineData(422, HttpStatusCode.InternalServerError)]
    public async Task APeerTellsTheSenderWhetherItsFailureCanPass(int toolStatus, HttpStatusCode expected)
    {
        var bankPort = GetFreePort();
        await using var bank = WebApplication.CreateSlimBuilder().Build();
        bank.Run(ctx => { ctx.Response.StatusCode = toolStatus; return Task.CompletedTask; });
        bank.Urls.Add($"http://127.0.0.1:{bankPort}");
        await bank.StartAsync();
        var dir = Directory.CreateTempSubdirectory("aorg-peer-").FullName;
        try
        {
            var (spec, bindings, port) = (Path.Combine(dir, "org.aorg"), Path.Combine(dir, "aorg.toml"), GetFreePort());
            await File.WriteAllTextAsync(spec, """
                org Payments version "1.0"
                  msg Pay(id: Id, n: Int)
                  irreversible tool Bank { transfer(n: Int) -> Str }
                  stateless actor Desk {
                    on p: Pay from Client { call Bank.transfer(p.n) }
                  }
                """);
            await File.WriteAllTextAsync(bindings, $"[tools.Bank]\nbackend = \"http\"\nurl = \"http://127.0.0.1:{bankPort}\"\n");
            await using var peer = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = spec, BindingsPath = bindings, ClusterMode = "rendezvous", ClusterSecret = "secret", BindHost = "127.0.0.1", Port = port,
                PodIp = "127.0.0.1", StaticPeers = [new ClusterPeer("127.0.0.1", $"http://127.0.0.1:{port}")]
            });
            await peer.App.StartAsync();
            using var http = new HttpClient();
            http.DefaultRequestHeaders.Add("X-AutoOrg-Cluster-Secret", "secret");
            using var answer = await http.PostAsJsonAsync($"http://127.0.0.1:{port}/internal/deliver", new
            {
                envelopeId = "e1", correlationId = "c1", sender = "Client", target = "Desk", msgType = "Pay", payload = new { id = "A", n = 1 }
            });
            Assert.Equal(expected, answer.StatusCode);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private sealed class Refusal(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(status));
    }
}
