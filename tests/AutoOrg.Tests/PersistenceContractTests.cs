using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using Xunit;

namespace AutoOrg.Tests;

public sealed class PersistenceContractTests : IDisposable
{
    private readonly string _directory = Path.Combine(Directory.GetCurrentDirectory(), ".test-output", Guid.NewGuid().ToString("N"));
    private const string Source = """
        org PersistenceContracts version "1.0"
          msg Increment(id: Id)
          actor Counter[id: Id] {
            state { count: Int = 0 }
            on m: Increment from Caller { count = count + 1 }
          }
        """;
    internal static readonly ActorDecl Actor = AorgParser.Parse(Source).Actors[0];

    [Fact]
    public async Task OutputIndexDropsOnlyEvictedEvents()
    {
        var bundle = OrgBundle.Build(AorgParser.Parse(Source), Source, new ProofAttestation("dev_bfs", true, 1, 0, [], "test"));
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler());
        for (int i = 0; i < 10_002; i++)
            engine.RecordExternalOutput(new ExternalOutputEvent(DateTimeOffset.UtcNow, i.ToString(),
                i == 0 ? "old" : i is 1 or 2 ? "partial" : "other", "Counter", "Done", new Dictionary<string, object?>()));
        Assert.Empty(engine.GetExternalOutputs("old"));
        Assert.Equal("2", Assert.Single(engine.GetExternalOutputs("partial")).EnvelopeId);
        Assert.Equal(10_000, engine.GetExternalOutputs().Count);
        Assert.Equal(10_000, engine.FlightLog.Count);
    }

    [Fact]
    public async Task EvictedJsonStateRemainsQueryableAndCanResume()
    {
        var store = new JsonDirActorStateStore(_directory) { CachedActorLimit = 1 };
        var spec = AorgParser.Parse(Source);
        var bundle = OrgBundle.Build(spec, Source, new ProofAttestation("dev_bfs", true, 1, 0, [], "test"));
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler(), actorStateStore: store);
        async Task Increment(string key, string id) =>
            await engine.SubmitExternalAsync(key, "Caller", "Counter", "Increment", new Dictionary<string, object?> { ["id"] = key }, id);

        await Increment("a", "1");
        await Increment("b", "2");
        Assert.Equal(1, Convert.ToInt32(engine.GetActorState("Counter", "a")!["count"]));
        Assert.Equal(2, engine.GetAllActorStates()["Counter"].Count);
        await Increment("a", "3");
        Assert.Equal(2, Convert.ToInt32(engine.GetActorState("Counter", "a")!["count"]));

        var retired = Source[..Source.IndexOf("actor Counter", StringComparison.Ordinal)];
        engine.HotSwapBundle(OrgBundle.Build(AorgParser.Parse(retired), retired, new ProofAttestation("dev_bfs", true, 1, 0, [], "test")));
        Assert.Equal(1, Convert.ToInt32(engine.GetAllActorStates()["Counter"]["b"]["count"]));
    }

    [Fact]
    public async Task InvalidJsonNamesActorFileAndDoesNotBlockHealthyReminders()
    {
        var actors = new JsonDirActorStateStore(_directory);
        var file = Path.Combine(_directory, "bad.actor.json");
        await File.WriteAllTextAsync(file, "{");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            actors.LoadAllAsync(new Dictionary<string, ActorDecl> { [Actor.Name] = Actor }));
        Assert.Contains(file, error.Message);

        var reminders = new JsonDirReminderStore(_directory);
        await File.WriteAllTextAsync(Path.Combine(_directory, "bad.reminder.json"), "{");
        await File.WriteAllTextAsync(Path.Combine(_directory, "good.reminder.json"),
            """{"actor_name":"Counter","key":"k","reminder_name":"tick","correlation_id":"c","next_due_at":1}""");
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1), await reminders.PeekNextDueAsync());
        Assert.Single(await reminders.ClaimDueAsync());
    }

    internal static ActorInstanceState State(int value) => new(new() { ["count"] = value });
    internal static ActorDeliveryBatch Batch(string input, int value = 1)
        => ActorStateCodec.Materialize("PersistenceContracts", Actor, "k",
            new(input, "original-correlation", "Caller", Actor.Name, "Increment", new Dictionary<string, object?> { ["id"] = "k" }),
            "original-law", ["original-group"], State(value),
            [new EmitMessageOutbox("External", "Changed", new() { ["value"] = value })], []);

    internal static async Task AssertActorMutations(IActorStateStore store, string actorName = "Counter")
    {
        var a = Batch("a") with { CreatedAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromHours(2) };
        var b = Batch("b", 2);
        await store.CommitAsync(actorName, "k", State(1), a);
        var loadedBeforeAck = (await store.LoadOneAsync(actorName, "k", Actor))!;
        await store.AcknowledgeAsync(actorName, "k", a.BatchId);
        loadedBeforeAck.State.Fields["count"] = 2;
        await store.CommitAsync(actorName, "k", loadedBeforeAck.State, b);
        var current = (await store.LoadOneAsync(actorName, "k", Actor))!;
        Assert.Equal(b.BatchId, Assert.Single(current.PendingBatches).BatchId);
        Assert.Equal(2, current.State.Fields["count"]);

        await store.CommitAsync(actorName, "k", State(3), a);
        await store.CommitAsync(actorName, "k", State(4));
        current = (await store.LoadOneAsync(actorName, "k", Actor))!;
        Assert.Equal(2, current.PendingBatches.Count);
        Assert.Equal(4, current.State.Fields["count"]);
        Assert.Equal("original-correlation", current.PendingBatches[0].CorrelationId);
        Assert.Equal("original-law", current.PendingBatches[0].LawSha256);
        var stale = await store.LoadStalePendingOutboxesAsync(new Dictionary<string, ActorDecl> { [actorName] = Actor }, TimeSpan.FromHours(1));
        Assert.Equal(a.BatchId, Assert.Single(Assert.Single(stale).PendingBatches).BatchId);

        await store.AcknowledgeAsync(actorName, "k", b.BatchId);
        await store.AcknowledgeAsync(actorName, "k", b.BatchId);
        current = (await store.LoadOneAsync(actorName, "k", Actor))!;
        Assert.Equal(a.BatchId, Assert.Single(current.PendingBatches).BatchId);
        Assert.Equal(4, current.State.Fields["count"]);
        await Task.WhenAll(
            store.AcknowledgeAsync(actorName, "k", a.BatchId),
            store.CommitAsync(actorName, "k", State(5), b));
        current = (await store.LoadOneAsync(actorName, "k", Actor))!;
        Assert.Equal(b.BatchId, Assert.Single(current.PendingBatches).BatchId);
        Assert.Equal(5, current.State.Fields["count"]);
        await store.AcknowledgeAsync(actorName, "k", b.BatchId);

        // Tool order follows durable append order even with reversed timestamps and intervening emits.
        ActorDeliveryBatch Write(string id) => Batch(id) with
        {
            Effects = [new ActorDeliveryEffect(id, new InvokeIrreversibleToolOutbox(id, "Log", "write", new Dictionary<string, object?>()))]
        };
        var first = Write("first");
        var second = Write("second") with { CreatedAtUtc = first.CreatedAtUtc.AddHours(-1) };
        await store.CommitAsync(actorName, "k", State(5), a);
        await store.CommitAsync(actorName, "k", State(5), first);
        await store.CommitAsync(actorName, "k", State(5), second);
        await store.AcknowledgeAsync(actorName, "k", a.BatchId);
        Assert.Equal(first.BatchId, (await store.LoadToolBatchHeadAsync(actorName, "k", Actor, second.BatchId))!.BatchId);
        Assert.True(await store.TryClaimBatchAsync(actorName, "k", first.BatchId, "owner", TimeSpan.FromMinutes(1)));
        Assert.False(await store.TryAcknowledgeBatchAsync(actorName, "k", first.BatchId, "stale"));
        Assert.Null(await store.RecordClaimedBatchFailureAsync(actorName, "k", first.BatchId, "stale", new BatchFailure("stale", DateTimeOffset.UtcNow, null)));
        var failed = await store.RecordClaimedBatchFailureAsync(actorName, "k", first.BatchId, "owner", new BatchFailure("retry", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        Assert.Equal(1, failed!.Attempts);
        Assert.True(await store.TryCheckpointBatchAsync(actorName, "k", first.BatchId, "owner", 1));
        Assert.Equal(first.BatchId, (await store.LoadToolBatchHeadAsync(actorName, "k", Actor, second.BatchId))!.BatchId);
        Assert.True(await store.TryAcknowledgeBatchAsync(actorName, "k", first.BatchId, "owner"));
        Assert.Null(await store.LoadToolBatchHeadAsync(actorName, "k", Actor, first.BatchId));
        Assert.Equal(second.BatchId, (await store.LoadToolBatchHeadAsync(actorName, "k", Actor, second.BatchId))!.BatchId);
        await store.AcknowledgeAsync(actorName, "k", second.BatchId);
        await AssertRetryTimes(store, actorName);
        await AssertExternalOutputHeads(store, actorName);
    }

    private static async Task AssertExternalOutputHeads(IActorStateStore store, string actorName)
    {
        ActorDeliveryBatch Mixed(string id) => Batch(id) with
        {
            Effects = [new ActorDeliveryEffect(id + "-tool", new InvokeIrreversibleToolOutbox(id, "Log", "write", new Dictionary<string, object?>())),
                new ActorDeliveryEffect(id + "-output", new EmitMessageOutbox("External", "Changed", new()),
                    new OrgEnvelope(id + "-env", "c", "Counter", "External", "Changed", new Dictionary<string, object?>()))]
        };
        var (a, b) = (Mixed("output-a"), Mixed("output-b"));
        const string key = "output-order";
        await store.CommitAsync(actorName, key, State(1), a);
        await store.CommitAsync(actorName, key, State(2), b);
        async Task<string?> Head(string id) => (await store.LoadExternalOutputBatchHeadAsync(actorName, key, Actor, id))?.BatchId;
        Assert.Equal(a.BatchId, await Head(a.BatchId));
        Assert.Equal(a.BatchId, await Head(b.BatchId));
        Assert.Null(await Head("missing"));
        await store.RecordBatchFailureAsync(actorName, key, a.BatchId, new BatchFailure("tool failed", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Equal(a.BatchId, await Head(a.BatchId));
        Assert.Equal(b.BatchId, await Head(b.BatchId));
        Assert.True(await store.TryClaimBatchAsync(actorName, key, a.BatchId, "owner", TimeSpan.FromMinutes(1)));
        Assert.True(await store.TryCheckpointBatchAsync(actorName, key, a.BatchId, "owner", 1));
        Assert.Equal(a.BatchId, await Head(b.BatchId));
        await store.ReleaseBatchClaimAsync(actorName, key, a.BatchId, "owner");
        await store.RecordBatchFailureAsync(actorName, key, a.BatchId, new BatchFailure("output failed", DateTimeOffset.UtcNow, null, Effect: 1));
        Assert.Equal(a.BatchId, await Head(b.BatchId));
        Assert.Null(await Head(a.BatchId));
        await store.AcknowledgeAsync(actorName, key, a.BatchId);
        Assert.Equal(b.BatchId, await Head(b.BatchId));
        Assert.True(await store.TryClaimBatchAsync(actorName, key, b.BatchId, "owner", TimeSpan.FromMinutes(1)));
        Assert.True(await store.TryCheckpointBatchAsync(actorName, key, b.BatchId, "owner", 2));
        Assert.Equal(b.BatchId, await Head(b.BatchId));
        await store.AcknowledgeAsync(actorName, key, b.BatchId);
    }

    /// <summary>The next attempt's time is stored with the batch, so recovery on any replica waits for it.</summary>
    private static async Task AssertRetryTimes(IActorStateStore store, string actorName)
    {
        var actors = new Dictionary<string, ActorDecl> { [actorName] = Actor };
        ActorDeliveryBatch Write(string id) => Batch(id) with
        {
            CreatedAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromHours(2),
            Effects = [.. new[] { "1", "2" }.Select(n => new ActorDeliveryEffect(id + n, new InvokeIrreversibleToolOutbox(id + n, "Log", "write", new Dictionary<string, object?>())))]
        };
        async Task<string[]> RecoverableAsync() => [.. (await store.LoadStalePendingOutboxesAsync(actors, TimeSpan.FromHours(1)))
            .Where(e => e.Key == "retry").SelectMany(e => e.PendingBatches).Select(b => b.BatchId)];
        async Task<ActorDeliveryBatch> StoredAsync(string id)
            => (await store.LoadOneAsync(actorName, "retry", Actor))!.PendingBatches.Single(b => b.BatchId == id);

        var (head, behind) = (Write("retry-head"), Write("retry-behind"));
        await store.CommitAsync(actorName, "retry", State(1), head);
        await store.CommitAsync(actorName, "retry", State(1), behind);
        Assert.Equal([head.BatchId, behind.BatchId], await RecoverableAsync());

        var firstFailed = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10);
        var next = DateTimeOffset.UtcNow + TimeSpan.FromHours(1);
        await store.RecordBatchFailureAsync(actorName, "retry", head.BatchId, new BatchFailure("down", firstFailed, next, Limited: true));
        await store.RecordBatchFailureAsync(actorName, "retry", head.BatchId, new BatchFailure("still down", DateTimeOffset.UtcNow, next));
        var waiting = await StoredAsync(head.BatchId);
        Assert.Equal((2, 1, "still down", false), (waiting.Attempts, waiting.LimitedAttempts, waiting.LastError, waiting.Dead));
        Assert.Equal((firstFailed, next), (waiting.FirstFailedAtUtc, waiting.NextAttemptAtUtc));
        Assert.Empty(await RecoverableAsync());

        // Only the holder of a lease can requeue: a running attempt would record its result over the change.
        async Task<bool> RequeueAsync(string id, bool dead, bool restartWindow, string owner = "operator", int deliveredThrough = 0)
        {
            Assert.True(await store.TryClaimBatchAsync(actorName, "retry", id, "operator", TimeSpan.FromMinutes(1)));
            try { return await store.RequeueClaimedBatchAsync(actorName, "retry", id, owner, dead, restartWindow, deliveredThrough); }
            finally { await store.ReleaseBatchClaimAsync(actorName, "retry", id, "operator"); }
        }
        Assert.False(await RequeueAsync(behind.BatchId, dead: false, restartWindow: false));
        Assert.False(await RequeueAsync(head.BatchId, dead: true, restartWindow: false));
        Assert.False(await RequeueAsync(head.BatchId, dead: false, restartWindow: false, owner: "other"));
        Assert.True(await RequeueAsync(head.BatchId, dead: false, restartWindow: false));
        var retried = await StoredAsync(head.BatchId);
        Assert.Equal((0, 0, (DateTimeOffset?)null, firstFailed), (retried.Attempts, retried.LimitedAttempts, retried.NextAttemptAtUtc, retried.FirstFailedAtUtc));
        Assert.Equal([head.BatchId, behind.BatchId], await RecoverableAsync());

        // The failures were the first effect's. Once it is delivered, the second starts without any.
        await store.RecordBatchFailureAsync(actorName, "retry", head.BatchId, new BatchFailure("down", DateTimeOffset.UtcNow, next, Limited: true));
        Assert.True(await store.TryClaimBatchAsync(actorName, "retry", head.BatchId, "owner", TimeSpan.FromMinutes(1)));
        Assert.True(await store.TryCheckpointBatchAsync(actorName, "retry", head.BatchId, "owner", 1));
        await store.ReleaseBatchClaimAsync(actorName, "retry", head.BatchId, "owner");
        var advanced = await StoredAsync(head.BatchId);
        Assert.Equal((1, 0, 0, (string?)null), (advanced.DeliveredThrough, advanced.Attempts, advanced.LimitedAttempts, advanced.LastError));
        Assert.Null(advanced.FirstFailedAtUtc ?? advanced.NextAttemptAtUtc);

        await store.RecordBatchFailureAsync(actorName, "retry", head.BatchId, new BatchFailure("refused", DateTimeOffset.UtcNow, NextAttemptAtUtc: null));
        Assert.True((await StoredAsync(head.BatchId)).Dead);
        Assert.Empty(await RecoverableAsync());
        Assert.False(await RequeueAsync(head.BatchId, dead: false, restartWindow: true));
        Assert.True(await RequeueAsync(head.BatchId, dead: true, restartWindow: true));
        Assert.Null((await StoredAsync(head.BatchId)).FirstFailedAtUtc);

        // The second effect failed, but the progress before it was lost. Storing that later doesn't make the failed call new.
        await store.RecordBatchFailureAsync(actorName, "retry", behind.BatchId, new BatchFailure("no answer", firstFailed, next, Effect: 1));
        Assert.True(await store.TryClaimBatchAsync(actorName, "retry", behind.BatchId, "owner", TimeSpan.FromMinutes(1)));
        Assert.True(await store.TryCheckpointBatchAsync(actorName, "retry", behind.BatchId, "owner", 1));
        Assert.Equal(firstFailed, (await StoredAsync(behind.BatchId)).FirstFailedAtUtc);
        Assert.True(await store.TryCheckpointBatchAsync(actorName, "retry", behind.BatchId, "owner", 2));
        Assert.Null((await StoredAsync(behind.BatchId)).FirstFailedAtUtc);
        await store.ReleaseBatchClaimAsync(actorName, "retry", behind.BatchId, "owner");

        // Someone found that the call a dead batch stopped at went through: the second one, although its progress was lost.
        await store.RecordBatchFailureAsync(actorName, "retry", head.BatchId, new BatchFailure("refused", firstFailed, NextAttemptAtUtc: null, Effect: 1));
        Assert.False(await RequeueAsync(head.BatchId, dead: true, restartWindow: false, owner: "other", deliveredThrough: 2));
        Assert.True(await RequeueAsync(head.BatchId, dead: true, restartWindow: false, deliveredThrough: 2));
        var confirmed = await StoredAsync(head.BatchId);
        Assert.Equal((2, 0, false, (DateTimeOffset?)null), (confirmed.DeliveredThrough, confirmed.FailedEffect, confirmed.Dead, confirmed.FirstFailedAtUtc));

        // Whether a call was ever sent is kept with its failures, and goes with them.
        await store.RecordBatchFailureAsync(actorName, "retry", behind.BatchId, new BatchFailure("over budget", firstFailed, next, Effect: 2, NotSent: true));
        Assert.True((await StoredAsync(behind.BatchId)).NeverSent);
        Assert.True(await store.TryClaimBatchAsync(actorName, "retry", behind.BatchId, "owner", TimeSpan.FromMinutes(1)));
        Assert.True(await store.TryCheckpointBatchAsync(actorName, "retry", behind.BatchId, "owner", 3));
        Assert.False((await StoredAsync(behind.BatchId)).NeverSent);
        await store.ReleaseBatchClaimAsync(actorName, "retry", behind.BatchId, "owner");

        // Giving up a dead batch takes the lease too.
        await store.RecordBatchFailureAsync(actorName, "retry", head.BatchId, new BatchFailure("refused", firstFailed, NextAttemptAtUtc: null, Effect: 2));
        Assert.True(await store.TryClaimBatchAsync(actorName, "retry", head.BatchId, "operator", TimeSpan.FromMinutes(1)));
        Assert.False(await store.TryAcknowledgeBatchAsync(actorName, "retry", head.BatchId, "other"));
        Assert.True((await StoredAsync(head.BatchId)).Dead);
        Assert.True(await store.TryAcknowledgeBatchAsync(actorName, "retry", head.BatchId, "operator"));
        Assert.DoesNotContain((await store.LoadOneAsync(actorName, "retry", Actor))!.PendingBatches, b => b.BatchId == head.BatchId);
        await store.AcknowledgeAsync(actorName, "retry", behind.BatchId);
    }

    /// <summary>
    /// Outbox lease contract for stores shared across processes. <paramref name="first"/> and <paramref name="second"/>
    /// are separate store instances over the same data, standing in for two pods.
    /// </summary>
    internal static async Task AssertCrossProcessBatchLeases(IActorStateStore first, IActorStateStore second, string actorName)
    {
        var actors = new Dictionary<string, ActorDecl> { [actorName] = Actor };
        var batch = Batch("lease-" + Guid.NewGuid().ToString("N")) with { CreatedAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromHours(2) };
        var id = batch.BatchId;
        var lease = TimeSpan.FromSeconds(30);
        await first.CommitAsync(actorName, "k", State(1), batch);

        Assert.True(await first.TryClaimBatchAsync(actorName, "k", id, "pod-a", lease));
        Assert.False(await second.TryClaimBatchAsync(actorName, "k", id, "pod-b", lease));
        Assert.True(await first.TryClaimBatchAsync(actorName, "k", id, "pod-a", lease));
        Assert.Empty(await second.LoadStalePendingOutboxesAsync(actors, TimeSpan.FromHours(1)));

        await second.ReleaseBatchClaimAsync(actorName, "k", id, "pod-b");
        Assert.False(await second.TryClaimBatchAsync(actorName, "k", id, "pod-b", lease));
        await first.ReleaseBatchClaimAsync(actorName, "k", id, "pod-a");
        Assert.Equal(id, Assert.Single(Assert.Single(await second.LoadStalePendingOutboxesAsync(actors, TimeSpan.FromHours(1))).PendingBatches).BatchId);

        Assert.True(await second.TryClaimBatchAsync(actorName, "k", id, "pod-b", TimeSpan.FromSeconds(1)));
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        Assert.True(await first.TryClaimBatchAsync(actorName, "k", id, "pod-a", lease));
        Assert.False(await second.TryClaimBatchAsync(actorName, "k", id, "pod-b", lease));

        Assert.False(await second.TryAcknowledgeBatchAsync(actorName, "k", id, "pod-b"));
        Assert.Null(await second.RecordClaimedBatchFailureAsync(actorName, "k", id, "pod-b", new BatchFailure("lost owner", DateTimeOffset.UtcNow, null)));
        Assert.True(await first.TryAcknowledgeBatchAsync(actorName, "k", id, "pod-a"));
        Assert.Empty((await second.LoadOneAsync(actorName, "k", Actor))!.PendingBatches);
        Assert.True(await second.TryClaimBatchAsync(actorName, "k", id, "pod-b", lease));
        await second.ReleaseBatchClaimAsync(actorName, "k", id, "pod-b");
        Assert.Single(await first.LoadAllAsync(actors), entry => entry.Key == "k");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActorMutationContracts(bool files)
        => await AssertActorMutations(files ? new JsonDirActorStateStore(_directory) : new InMemoryActorStateStore());

    [Fact]
    public async Task FileStoresShareMutationGatesAndDoNotAliasNames()
    {
        IActorStateStore first = new JsonDirActorStateStore(_directory);
        IActorStateStore second = new JsonDirActorStateStore(_directory);
        await first.CommitAsync("a/b", "a/b", State(1), Batch("first"));
        await second.CommitAsync("a_b", "a_b", State(2));
        await second.CommitAsync("a/b", "a_b", State(3));
        var map = new Dictionary<string, ActorDecl> { ["a/b"] = Actor, ["a_b"] = Actor };
        Assert.Equal(3, (await first.LoadAllAsync(map)).Count);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            (i % 2 == 0 ? first : second).CommitAsync("a/b", "a/b", State(4), Batch("concurrent-" + i))));
        Assert.Equal(21, (await second.LoadOneAsync("a/b", "a/b", Actor))!.PendingBatches.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActorStorageDetachesNestedStateAndDelivery(bool files)
    {
        IActorStateStore store = files ? new JsonDirActorStateStore(_directory) : new InMemoryActorStateStore();
        var nested = new Dictionary<string, object?> { ["n"] = new List<object?> { 1, new Dictionary<string, object?> { ["s"] = "original" } } };
        var state = State(1);
        state.Fields["nested"] = nested;
        state.Fields["array"] = new List<object?> { "a" };
        state.Fields["set"] = new HashSet<string> { "a", "b" };
        var envelope = new OrgEnvelope("stash", "original", "Caller", "Counter", "Increment", nested);
        state.StashedEnvelopes.Add(envelope);
        state.ProcessedEnvelopeIds.Add("processed");
        var batch = Batch("batch") with { ReplayEnvelopes = [envelope], ApprovalFields = nested };
        await store.CommitAsync("Counter", "k", state, batch);
        nested["n"] = "changed";
        state.ProcessedEnvelopeIds.Clear();
        var loaded = (await store.LoadOneAsync("Counter", "k", Actor))!;
        Assert.IsType<List<object?>>(Assert.IsType<Dictionary<string, object?>>(loaded.State.Fields["nested"])["n"]);
        Assert.IsType<List<object?>>(loaded.State.Fields["array"]);
        Assert.IsType<HashSet<string>>(loaded.State.Fields["set"]);
        Assert.Contains("processed", loaded.State.ProcessedEnvelopeIds);
        loaded.State.Fields["count"] = 999;
        Assert.Equal(1, (await store.LoadOneAsync("Counter", "k", Actor))!.State.Fields["count"]);
        Assert.IsType<List<object?>>(loaded.PendingBatches[0].ApprovalFields["n"]);
    }

    [Fact]
    public void MaterializedIdentitiesDistinguishEqualEmitsAndRetainOriginalInput()
    {
        var input = new OrgEnvelope("input", "correlation", "Caller", "Counter", "Increment", new Dictionary<string, object?>());
        var effects = new OutboxEffect[] { new EmitMessageOutbox("External", "Event", new()), new EmitMessageOutbox("External", "Event", new()) };
        var a = ActorStateCodec.Materialize("org", Actor, "é:/", input, "law", [], State(1), effects, []);
        var replay = ActorStateCodec.DeserializeEntry(ActorStateCodec.SerializeEntry(new("Counter", "é:/", State(2), [a]))).PendingBatches[0];
        Assert.NotEqual(a.Effects[0].Envelope!.EnvelopeId, a.Effects[1].Envelope!.EnvelopeId);
        Assert.Equal(a.Effects[0].Envelope!.EnvelopeId, replay.Effects[0].Envelope!.EnvelopeId);
        var b = ActorStateCodec.Materialize("org", Actor, "é:/", input with { EnvelopeId = "other" }, "law", [], State(1), effects, []);
        Assert.NotEqual(a.Effects[0].EffectId, b.Effects[0].EffectId);
        Assert.NotEqual(ActorStateCodec.Digest("a:b", "c"), ActorStateCodec.Digest("a", "b:c"));
    }

    [Fact]
    public void CodecRejectsUnknownSchemaAndUnknownPendingWork()
    {
        var wire = ActorStateCodec.SerializeEntry(new("Counter", "k", State(1), [Batch("input")]));
        Assert.Throws<JsonException>(() => ActorStateCodec.DeserializeEntry(wire.Replace("\"schema_version\":1", "\"schema_version\":2", StringComparison.Ordinal)));
        Assert.Throws<JsonException>(() => ActorStateCodec.DeserializeEntry(wire.Replace("\"kind\":\"emit\"", "\"kind\":\"future_effect\"", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("kv")]
    [InlineData("semantic")]
    [InlineData("artifact")]
    public void CurationRetainsFailedAndConcurrentProposals(string kind)
    {
        var backend = CreateMemory(kind);
        backend.Propose("first", "author");
        backend.Propose("second", "author");
        Assert.Throws<IOException>(() => backend.CurateStaged(entry =>
        {
            if (entry == "second") throw new IOException("filter failed");
            backend.Propose("submitted during curation", "other");
            return true;
        }));
        Assert.Single(backend.ReadAll());
        Assert.Equal(["second", "submitted during curation"], backend.PeekStaged().Select(p => p.Entry));
        Assert.Equal(0, backend.CurateStaged(_ => false));
        Assert.Empty(backend.PeekStaged());
    }

    [Theory]
    [InlineData("kv")]
    [InlineData("semantic")]
    [InlineData("artifact")]
    public void FailedFilePromotionRetainsDurableProposal(string kind)
    {
        var backend = CreateMemory(kind);
        backend.Propose("proposal", "author");
        var path = kind == "artifact" ? Path.Combine(_directory, "index.json") : Path.Combine(_directory, "memory.json");
        File.Move(path, path + ".saved");
        Directory.CreateDirectory(path);
        try
        {
            Assert.ThrowsAny<IOException>(() => backend.CurateStaged());
            Assert.Single(backend.PeekStaged());
            Assert.Empty(backend.ReadAll());
        }
        finally { Directory.Delete(path); File.Move(path + ".saved", path); }
        var reopened = CreateMemory(kind);
        Assert.Single(reopened.PeekStaged());
        Assert.Equal(1, reopened.CurateStaged());
        Assert.Single(CreateMemory(kind).ReadAll());
        Assert.Empty(CreateMemory(kind).PeekStaged());
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("kv")]
    [InlineData("semantic")]
    [InlineData("artifact")]
    public void RetrievalRanksBeforeTruncationAndHonorsBounds(string kind)
    {
        var backend = CreateMemory(kind);
        backend.WriteOrAppend(null, "unrelated item", "author");
        backend.WriteOrAppend(null, "wanted_token", "author");
        Assert.Contains("wanted_token", backend.Query("wanted_token", 5)[0]);
        Assert.Single(backend.Query("", 1));
        Assert.Empty(backend.Query("", 0));
        Assert.Empty(backend.Query("wanted_token", -1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KvReplacesExplicitKeysAndPrioritizesExactQuery(bool files)
    {
        var backend = files ? CreateMemory("kv") : CreateMemory("memory");
        backend.WriteOrAppend("key", "old", "author");
        backend.WriteOrAppend("key", "new", "author");
        backend.WriteOrAppend("other", "key key key", "author");
        Assert.Equal(2, backend.ReadAll().Count);
        Assert.Contains("new", Assert.Single(backend.Query("key", 1)));
        Assert.Empty(backend.Query("key", 0));
    }

    [Fact]
    public void LocalMemorySharedWireFormatRetainsQuarantine()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "tests/fixtures/persistence/memory-v1.json"))) root = root.Parent;
        using var wire = JsonDocument.Parse(File.ReadAllText(Path.Combine(root!.FullName, "tests/fixtures/persistence/memory-v1.json")));
        foreach (var kind in new[] { "Kv", "Artifact", "Semantic" })
        {
            var directory = Path.Combine(_directory, kind);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, kind == "Artifact" ? "index.json" : "memory.json");
            File.WriteAllText(path, wire.RootElement.GetProperty(kind).GetRawText());
            IMemoryStoreBackend Open() => kind switch
            {
                "Kv" => new JsonFileKvMemoryBackend("memory", path),
                "Artifact" => new ContentAddressedArtifactBackend("memory", directory),
                _ => new FoundrySemanticMemoryBackend("memory", path)
            };
            var backend = Open();
            Assert.Empty(backend.ReadAll());
            Assert.Equal(["promote", "discard"], backend.PeekStaged().Select(p => p.Entry));
            Assert.Equal(1, backend.CurateStagedAtIndex(0, true));
            backend.Propose("new", "writer");
            if (kind == "Semantic")
            {
                using var saved = JsonDocument.Parse(File.ReadAllText(path));
                Assert.Equal("proposal-2", saved.RootElement.GetProperty("Staged")[0].GetProperty("Id").GetString());
            }
            var reopened = Open();
            Assert.Contains("promote", Assert.Single(reopened.ReadAll()));
            Assert.Equal(["discard", "new"], reopened.PeekStaged().Select(p => p.Entry));
            Assert.Equal(0, reopened.CurateStagedAtIndex(0, false));
            Assert.Equal("new", Assert.Single(Open().PeekStaged()).Entry);
        }
    }

    [Theory]
    [InlineData("kv", """{"auth-gateway":{"Value":"v","UpdatedBy":"a","UpdatedAt":"2026-12-10T00:00:00Z"}}""")]
    [InlineData("kv", "not json")]
    [InlineData("artifact", """[{"Name":"doc_1","Sha256":"abc","Author":"seed","CreatedAt":"2026-12-10T00:00:00Z"}]""")]
    [InlineData("artifact", "not json")]
    [InlineData("semantic", """{"Canonical":{},"Staged":[]}""")]
    [InlineData("semantic", "not json")]
    public void FileMemoryBackendsRejectMalformedOrWrongSchemaWithClearError(string kind, string content)
    {
        var dir = Path.Combine(_directory, $"bad-{kind}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, kind == "artifact" ? "index.json" : "memory.json");
        File.WriteAllText(path, content);

        var ex = Assert.Throws<InvalidDataException>(() =>
        {
            IMemoryStoreBackend _ = kind switch
            {
                "kv" => new JsonFileKvMemoryBackend("BadStore", path),
                "artifact" => new ContentAddressedArtifactBackend("BadStore", dir),
                _ => new FoundrySemanticMemoryBackend("BadStore", path)
            };
        });
        Assert.Contains("BadStore", ex.Message);
        Assert.Contains(path, ex.Message);
    }

    [Fact]
    public void FirstSemanticPersistenceFailureRollsBackAndCanBeRetried()
    {
        Directory.CreateDirectory(_directory);
        foreach (var propose in new[] { false, true })
        {
            var path = Path.Combine(_directory, propose ? "proposal.json" : "canonical.json");
            var backend = new FoundrySemanticMemoryBackend("memory", path);
            void Write()
            {
                if (propose) backend.Propose("entry", "author");
                else backend.WriteOrAppend("key", "entry", "author");
            }
            Directory.CreateDirectory(path);
            try
            {
                Assert.ThrowsAny<IOException>(Write);
                Assert.Empty(backend.ReadAll());
                Assert.Empty(backend.PeekStaged());
            }
            finally { Directory.Delete(path); }
            Write();
            Assert.True(File.Exists(path));
            var reopened = new FoundrySemanticMemoryBackend("memory", path);
            Assert.Equal(propose ? 0 : 1, reopened.ReadAll().Count);
            Assert.Equal(propose ? 1 : 0, reopened.PeekStaged().Count);
        }
    }

    [Fact]
    public void EmbeddingFaultsNeverFallBackOrLoseProposals()
    {
        Directory.CreateDirectory(_directory);
        bool fail = false;
        var backend = new FoundrySemanticMemoryBackend("vectors", Path.Combine(_directory, "memory.json"),
            (_, _) => fail ? throw new IOException("provider unavailable") : [1, 0], "deployment");
        backend.Propose("proposal", "author");
        fail = true;
        Assert.Throws<IOException>(() => backend.CurateStaged());
        Assert.Throws<IOException>(() => backend.Query("query"));
        Assert.Throws<IOException>(() => backend.WriteOrAppend(null, "write", "author"));
        var reopened = new FoundrySemanticMemoryBackend("vectors", Path.Combine(_directory, "memory.json"));
        Assert.Empty(reopened.ReadAll());
        Assert.Single(reopened.PeekStaged());
        foreach (var invalid in new float[]?[] { null, [], [float.NaN], [float.PositiveInfinity], [0, 0] })
        {
            var invalidBackend = new FoundrySemanticMemoryBackend("vectors", Path.Combine(_directory, "invalid.json"), (_, _) => invalid);
            Assert.Throws<InvalidOperationException>(() => invalidBackend.WriteOrAppend(null, "write", "author"));
            Assert.False(File.Exists(Path.Combine(_directory, "invalid.json")));
        }
    }

    [Fact]
    public void DedicatedLogRejectsProposalsAndReturnsLatestChronologically()
    {
        Directory.CreateDirectory(_directory);
        var backend = new HashChainedJsonlLogBackend("log", Path.Combine(_directory, "log.jsonl"));
        backend.WriteOrAppend(null, "first", "author");
        backend.WriteOrAppend(null, "second", "author");
        backend.WriteOrAppend(null, "third", "author");
        Assert.Throws<InvalidOperationException>(() => backend.Propose("not canonical", "author"));
        Assert.Equal(3, backend.ReadAll().Count);
        Assert.EndsWith("second", backend.Query("first", 2)[0]);
        Assert.EndsWith("third", backend.Query("first", 2)[1]);
        Assert.Empty(backend.Query("", -1));
        Assert.True(backend.VerifyHashChain());
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("json")]
    [InlineData("namespaced")]
    public async Task RemindersAreLeasedUntilDispatchCompletes(string kind)
    {
        Directory.CreateDirectory(_directory);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero));
        IReminderStore store = kind switch
        {
            "memory" => new InMemoryReminderStore(clock),
            "json" => new JsonDirReminderStore(Path.Combine(_directory, "rem"), clock),
            "namespaced" => new AutoOrg.Server.NamespacedReminderStore("org-a", new InMemoryReminderStore(clock)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        store.LeaseDuration = TimeSpan.FromSeconds(30);
        await store.ScheduleAsync("Actor", "k", "once", "corr", TimeSpan.FromSeconds(1));
        await store.ScheduleAsync("Actor", "k", "tick", "corr", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));

        clock.Advance(TimeSpan.FromSeconds(2));
        var first = (await store.ClaimDueAsync()).OrderBy(t => t.ReminderName, StringComparer.Ordinal).ToList();
        Assert.Equal([("once", 1L), ("tick", 1L)], first.Select(t => (t.ReminderName, t.TickSeq)).ToList());
        foreach (var t in first)
            Assert.False(await ReminderScheduler.DispatchTickAsync(store, (_, _) => throw new InvalidOperationException("dispatch fault"), t));
        Assert.Empty(await store.ClaimDueAsync());
        Assert.Equal(2, (await store.ListActiveAsync()).Count);

        clock.Advance(TimeSpan.FromSeconds(31));
        var again = (await store.ClaimDueAsync()).OrderBy(t => t.ReminderName, StringComparer.Ordinal).ToList();
        Assert.Equal(
            first.Select(t => (t.ReminderName, t.TickSeq, t.ScheduleId)).ToList(),
            again.Select(t => (t.ReminderName, t.TickSeq, t.ScheduleId)).ToList());
        var seen = new List<DueReminderTick>();
        foreach (var t in again)
            Assert.True(await ReminderScheduler.DispatchTickAsync(store, (tick, _) => { seen.Add(tick); return Task.CompletedTask; }, t));
        Assert.Equal(2, seen.Count);
        Assert.Equal(["tick"], (await store.ListActiveAsync()).Select(r => r.ReminderName).ToList());

        // Stale completion is a fenced no-op.
        await store.CompleteAsync(first[0]);
        await store.CompleteAsync(first[1]);

        clock.Advance(TimeSpan.FromSeconds(10));
        var next = await store.ClaimDueAsync();
        Assert.Equal([("tick", 2L)], next.Select(t => (t.ReminderName, t.TickSeq)).ToList());
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private IMemoryStoreBackend CreateMemory(string kind)
    {
        Directory.CreateDirectory(_directory);
        return kind switch
        {
            "memory" => new InMemoryStoreBackend("memory", MemoryKind.Kv),
            "kv" => new JsonFileKvMemoryBackend("memory", Path.Combine(_directory, "memory.json")),
            "semantic" => new FoundrySemanticMemoryBackend("memory", Path.Combine(_directory, "memory.json")),
            "artifact" => new ContentAddressedArtifactBackend("memory", _directory),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }
    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
