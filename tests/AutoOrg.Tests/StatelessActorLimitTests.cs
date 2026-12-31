using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>`[delivery]` limits on the turns of stateless actors, which run inside another turn's delivery.</summary>
public sealed class StatelessActorLimitTests
{
    private const string Source = """
        org StatelessLimits version "1.0.0"
          msg Start(id: Id)
          msg Probe(id: Id)
          msg Work(id: Id)
          msg Loop(id: Id)
          msg Bounce(id: Id)
          msg Done(id: Id, law: Str)
          readonly tool Lookup { peek(id: Id) -> Str }
          irreversible tool Ledger { charge(id: Id) -> Str }
          actor Source[id: Id] {
            state { n: Int = 0 }
            on s: Start from Client { n = n + 1 emit Work(s.id) -> Relay }
            on p: Probe from Client {
              let seen = call Lookup.peek(p.id)
              n = n + 1
            }
            on l: Loop from Client | Relay { n = n + 1 emit Loop(l.id) -> Relay }
          }
          stateless actor Relay {
            on w: Work from Client | Source {
              let seen = call Lookup.peek(w.id)
              call Ledger.charge(w.id)
              emit Done(w.id, "old") -> External
            }
            on l: Loop from Source {
              let seen = call Lookup.peek(l.id)
              emit Loop(l.id) -> Source
            }
            on b: Bounce from Client | Echo {
              let seen = call Lookup.peek(b.id)
              emit Bounce(b.id) -> Echo
            }
          }
          stateless actor Echo { on b: Bounce from Relay { emit Bounce(b.id) -> Relay } }
        """;

    private static readonly OrgBundle Bundle = OrgBundle.Build(AorgParser.Parse(Source), Source);

    private static OrgBundle NextBundle(Func<string, string>? change = null)
    {
        var source = Source.Replace("version \"1.0.0\"", "version \"2.0.0\"").Replace("\"old\"", "\"new\"");
        if (change is not null) source = change(source);
        return OrgBundle.Build(AorgParser.Parse(source), source);
    }

    private sealed class Tool(string name) : IOrgToolAdapter
    {
        private int _running;
        private int _mostAtOnce;
        private int _calls;
        public string ToolName => name;
        public int Calls => Volatile.Read(ref _calls);
        public int MostAtOnce => Volatile.Read(ref _mostAtOnce);
        public Func<string, Task> During { get; set; } = _ => Task.CompletedTask;

        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            var now = Interlocked.Increment(ref _running);
            for (var seen = MostAtOnce; now > seen; seen = MostAtOnce) Interlocked.CompareExchange(ref _mostAtOnce, now, seen);
            try { await During((string)args.Values.Single()!); }
            finally { Interlocked.Decrement(ref _running); }
            return "ok";
        }
    }

    private readonly Tool _lookup = new("Lookup");
    private readonly Tool _ledger = new("Ledger");

    private OrgFabricEngine Engine(DeliveryBindingEntry delivery) => new(
        Bundle, ProofPolicy.UnsafeUnverified,
        new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(), DeliveryBinding: delivery),
        [_lookup, _ledger], new AutoRespondRoleTaskHandler());

    private static Dictionary<string, DeliveryTargetEntry> OneAtATime(params string[] targets)
        => targets.ToDictionary(target => target, _ => new DeliveryTargetEntry(MaxConcurrency: 1));

    private static Task SubmitAsync(OrgFabricEngine engine, string target, string msgType, string id, string key = "k")
        => engine.SubmitExternalAsync(id, "Client", target, msgType, new() { ["id"] = key }, id);

    private static async Task AssertDrainedAsync(OrgFabricEngine engine)
        => Assert.All(await engine.ActorStore.LoadAllAsync(Bundle.Spec.Actors.ToDictionary(a => a.Name)), e => Assert.Empty(e.PendingBatches));

    [Fact]
    public async Task ATargetLimitCapsTheTurnsOfAStatelessActor()
    {
        await using var engine = Engine(new DeliveryBindingEntry(Targets: new Dictionary<string, DeliveryTargetEntry> { ["Relay"] = new(MaxConcurrency: 2) }));
        _lookup.During = _ => Task.Delay(50);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(n => SubmitAsync(engine, "Relay", "Work", $"e{n}"))).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal((8, 2), (_lookup.Calls, _lookup.MostAtOnce));
        Assert.Equal(8, engine.GetExternalOutputs().Count);
    }

    [Fact]
    public async Task ABusyStatelessActorDefersAStoredMessageBeforeItsTurn()
    {
        await using var engine = Engine(new DeliveryBindingEntry(ReceiverWaitMs: 1, RetryBackoffMinMs: 1, RetryBackoffMaxMs: 5, Targets: OneAtATime("Relay")));
        using (await engine.InternalDelivery.AcquireTargetPermitOrDeferAsync("Relay", isInternal: false, isRetry: false, default))
        {
            await SubmitAsync(engine, "Source", "Start", "e").WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains(engine.FlightLog, f => f.EventKind == "OUTBOX_DEFERRED" && f.Detail.Contains("target_concurrency:Relay"));
            Assert.Equal((0, 0), (_lookup.Calls, _ledger.Calls));
        }
        await engine.InternalDelivery.WaitForDeferredDeliveriesAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((1, 1), (_lookup.Calls, _ledger.Calls));
        await AssertDrainedAsync(engine);
    }

    [Theory]
    [InlineData("Source", "Loop", "Relay")]
    [InlineData("Relay", "Bounce", "Echo")]
    public async Task AContendedCycleThroughAStatelessActorFinishesWithTheSmallestLimits(string first, string msgType, string second)
    {
        await using var engine = Engine(new DeliveryBindingEntry(
            ReceiverWaitMs: 1, MaxWaitersPerKey: 1, MaxHops: 6, InternalConcurrency: 1, RetryConcurrency: 1,
            RetryBackoffMinMs: 1, RetryBackoffMaxMs: 5, Targets: OneAtATime("Source", "Relay", "Echo")));
        _lookup.During = _ => Task.Delay(2);
        var turns = new ConcurrentQueue<string>();
        engine.OnActorTurnExecuted = (_, actor, _, _, _) => turns.Enqueue(actor);
        const int runs = 12;

        await Task.WhenAll(Enumerable.Range(0, runs).Select(n => SubmitAsync(engine, first, msgType, $"e{n}"))).WaitAsync(TimeSpan.FromSeconds(60));
        await engine.InternalDelivery.WaitForDeferredDeliveriesAsync(TimeSpan.FromSeconds(60));

        // Hops 0, 2, 4 and 6 reach the first actor, and 1, 3 and 5 the second. No turn is lost or repeated.
        Assert.Equal((4 * runs, 3 * runs), (turns.Count(t => t == first), turns.Count(t => t == second)));
        Assert.Equal(1, _lookup.MostAtOnce);
        await AssertDrainedAsync(engine);
    }

    [Fact]
    public async Task ATurnThatWaitedThroughAnUpgradeRunsUnderTheNewLaw()
    {
        await using var engine = Engine(new DeliveryBindingEntry(Targets: OneAtATime("Relay")));
        Task submitted;
        using (await engine.InternalDelivery.AcquireTargetPermitOrDeferAsync("Relay", isInternal: false, isRetry: false, default))
        {
            submitted = SubmitAsync(engine, "Relay", "Work", "e");
            await engine.UpgradeBundleAsync(NextBundle()).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(submitted.IsCompleted);
        }
        await submitted.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("new", Assert.Single(engine.GetExternalOutputs()).Payload["law"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMessageThatWaitedWhileItsActorChangedKindIsRoutedAgain(bool becomesStateful)
    {
        await using var engine = Engine(new DeliveryBindingEntry(Targets: OneAtATime("Relay")));
        var next = NextBundle(source => becomesStateful
            ? source.Replace("stateless actor Relay {", "actor Relay[id: Id] {")
            : source.Replace("stateless actor Relay {", "stateless actor Renamed {").Replace("-> Relay", "-> Renamed").Replace("| Relay", "| Renamed").Replace("from Relay", "from Renamed"));
        Task submitted;
        using (await engine.InternalDelivery.AcquireTargetPermitOrDeferAsync("Relay", isInternal: false, isRetry: false, default))
        {
            submitted = SubmitAsync(engine, "Relay", "Work", "e");
            await engine.UpgradeBundleAsync(next).WaitAsync(TimeSpan.FromSeconds(10));
        }

        if (becomesStateful)
        {
            await submitted.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("new", Assert.Single(engine.GetExternalOutputs()).Payload["law"]);
            Assert.NotNull(engine.GetActorState("Relay", "k"));
        }
        else
        {
            await Assert.ThrowsAsync<UnknownEmitTargetException>(() => submitted.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal((0, 0), (_lookup.Calls, _ledger.Calls));
        }
    }

    [Fact]
    public async Task ATurnCanCallAStatelessActorWhileAnUpgradeWaitsForIt()
    {
        await using var engine = Engine(new DeliveryBindingEntry(Targets: OneAtATime("Relay")));
        Task<int>? upgrade = null;
        _lookup.During = async key =>
        {
            if (key != "outer") return;
            upgrade = engine.UpgradeBundleAsync(NextBundle());
            Assert.False(upgrade.IsCompleted);
            await SubmitAsync(engine, "Relay", "Work", "nested", "inner");
        };

        await SubmitAsync(engine, "Source", "Probe", "e", "outer").WaitAsync(TimeSpan.FromSeconds(10));
        await upgrade!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("old", Assert.Single(engine.GetExternalOutputs()).Payload["law"]);
    }
}
