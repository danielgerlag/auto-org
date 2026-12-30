using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans.Hosting;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Memory access after a hot swap or an upgrade: the active bundle decides, also for work that began before it.</summary>
public sealed class MemoryGrantUpgradeTests
{
    private const string Source = """
        org MemoryGrants version "1.0.0"
          msg Ask(id: Id)
          msg Note(id: Id, text: Str)
          role Lead sla 1h timeout expire
          memory Board : kv Internal
          memory Trail : log Internal
          group Writers { Board: read | write }
          group Clerks { Board: read | curate Trail: append }
          agent Scribe {
            model "m" turns 3
            memory Writers
            private_memory { diary : kv }
            receives Ask
            escalates Lead
            "Keep notes."
          }
          actor Clerk[id: Id] {
            memory Clerks
            state { notes: Int = 0 }
            on n: Note from Client {
              notes = notes + 1
              append Trail(n.text)
              curate Board(n.text)
            }
          }
        """;

    private static readonly string BoardReadOnly = Source.Replace("Writers { Board: read | write }", "Writers { Board: read }");
    private static readonly string BoardRevoked = Source
        .Replace("memory Trail", "memory Spare : kv Internal\n  memory Trail")
        .Replace("Writers { Board: read | write }", "Writers { Spare: read }");
    private static readonly string LeftGroup = Source.Replace("    memory Writers\n", "").Replace("    memory Writers\r\n", "");
    private static readonly string IdeasAdded = Source
        .Replace("memory Trail", "memory Ideas : kv Internal\n  memory Trail")
        .Replace("Writers { Board: read | write }", "Writers { Board: read | write Ideas: read | write }");
    private static readonly string BoardRemoved = Source
        .Replace("memory Board : kv Internal", "")
        .Replace("group Writers { Board: read | write }", "group Writers { Trail: read }")
        .Replace("Board: read | curate ", "")
        .Replace("curate Board(n.text)", "");
    private static readonly string AppendRevoked = Source.Replace("Trail: append", "Trail: read");
    private static readonly string CurateRevoked = Source.Replace("Board: read | curate", "Board: read").Replace("curate Board(n.text)", "");

    public static TheoryData<string> Swaps => ["hot_swap", "migrate_in_place", "drain_in_flight"];

    [Theory, MemberData(nameof(Swaps))]
    public async Task AnAgentTurn_GetsTheToolsAndThePromptOfTheActiveGrants(string swap)
    {
        await using var desk = new Desk();
        desk.Engine.Memory.SeedKeyValue("Board", "color", "blue");
        var original = await desk.AskAsync();
        Assert.Contains("write_memory_Board", original.Tools.Keys);
        Assert.Contains("color: blue", original.Prompt);

        await desk.SwapAsync(swap, BoardReadOnly);
        var narrowed = await desk.AskAsync();
        Assert.DoesNotContain("write_memory_Board", narrowed.Tools.Keys);
        Assert.Contains("color: blue", narrowed.Prompt);

        foreach (var revoked in new[] { BoardRevoked, LeftGroup, BoardRemoved })
        {
            await desk.SwapAsync(swap, revoked);
            var turn = await desk.AskAsync();
            Assert.DoesNotContain("write_memory_Board", turn.Tools.Keys);
            Assert.DoesNotContain("color: blue", turn.Prompt);
        }
        Assert.Throws<UnknownMemoryStoreException>(() => desk.Engine.Memory.GetSharedBackend("Board"));

        await desk.SwapAsync(swap, IdeasAdded);
        var added = await desk.AskAsync();
        await Write(added, "write_memory_Ideas", "plan", "ship");
        Assert.Equal(["plan: ship"], desk.Engine.Memory.PeekCanonical("Ideas"));
    }

    [Theory, MemberData(nameof(Swaps))]
    public async Task ATurnInProgress_LosesWhatTheUpgradeRevoked_AndKeepsTheRest(string swap)
    {
        await using var desk = new Desk();
        var turn = await desk.AskAsync();
        await Write(turn, "write_memory_Board", "a", "1");
        await Write(turn, "private_write_diary", "a", "1");

        foreach (var revoked in new[] { BoardReadOnly, BoardRevoked, LeftGroup })
        {
            await desk.SwapAsync(swap, revoked);
            Assert.StartsWith("ERROR: tool call 'write_memory_Board' failed: OrgFabric Memory ACL Deny", await Write(turn, "write_memory_Board", "b", "2"));
            await Write(turn, "private_write_diary", "b", "2");
        }
        Assert.Equal(["a: 1"], desk.Engine.Memory.PeekCanonical("Board"));

        await desk.SwapAsync(swap, Source.Replace("private_memory { diary : kv }", ""));
        Assert.StartsWith("ERROR: tool call 'private_write_diary' failed", await Write(turn, "private_write_diary", "c", "3"));
        await Write(turn, "write_memory_Board", "c", "3");
        await desk.SwapAsync(swap, BoardRemoved);
        Assert.StartsWith("ERROR: tool call 'write_memory_Board' failed: OrgFabric Memory ACL Deny", await Write(turn, "write_memory_Board", "d", "4"));
        Assert.Equal(5, desk.Engine.FlightLog.Count(f => f.EventKind == "AGENT_TOOL_ERROR"));
    }

    [Theory, MemberData(nameof(Swaps))]
    public async Task AnActorsAppend_FollowsTheActiveGrants_AlsoWhenPinned(string swap)
    {
        await using var desk = new Desk();
        await desk.NoteAsync("K1", "before");
        await desk.SwapAsync(swap, AppendRevoked);

        // K1 is pinned to the old bundle by a drain, K2 is new.
        foreach (var key in new[] { "K1", "K2" })
        {
            await Assert.ThrowsAsync<MemoryAccessDeniedException>(() => desk.NoteAsync(key, "after"));
            var dead = Assert.Single(await desk.PendingAsync(key));
            Assert.True(dead.Dead);
            Assert.Equal(1, dead.Attempts);
        }
        Assert.Equal(["before"], desk.Engine.Memory.PeekCanonical("Trail"));

        await desk.SwapAsync(swap, Source);
        await desk.NoteAsync("K3", "restored");
        Assert.Equal(["before", "restored"], desk.Engine.Memory.PeekCanonical("Trail"));
    }

    [Fact]
    public async Task APinnedActorsCurate_IsDenied_AfterItsDeliveredAppend()
    {
        await using var desk = new Desk();
        await desk.NoteAsync("K1", "before");
        await desk.SwapAsync("drain_in_flight", CurateRevoked);

        await Assert.ThrowsAsync<MemoryAccessDeniedException>(() => desk.NoteAsync("K1", "after"));
        Assert.Equal(["before"], desk.Engine.Memory.PeekCanonical("Board"));
        Assert.Equal(["before", "after"], desk.Engine.Memory.PeekCanonical("Trail"));
        Assert.Equal(1, Assert.Single(await desk.PendingAsync("K1")).DeliveredThrough);
    }

    [Theory, MemberData(nameof(Swaps))]
    public async Task AStoreThatCannotOpen_LeavesTheOldBundleActive(string swap)
    {
        var opened = new List<ClosableBackend>();
        MemoryBackendFactory.Register("grant_upgrade_closable", (name, kind, _, _, _) =>
        {
            var backend = new ClosableBackend(name, kind);
            opened.Add(backend);
            return backend;
        });
        MemoryBackendFactory.Register("grant_upgrade_broken", (_, _, _, _, _) => throw new IOException("store is down"));
        await using var desk = new Desk(new Dictionary<string, MemoryBindingEntry>
        {
            ["Extra"] = new("grant_upgrade_closable"), ["Broken"] = new("grant_upgrade_broken")
        });
        await desk.NoteAsync("K1", "before");
        var law = desk.Engine.ActiveBundle.LawSha256;

        await Assert.ThrowsAsync<IOException>(() => desk.SwapAsync(swap, AppendRevoked.Replace(
            "memory Trail", "memory Extra : kv Internal\n  memory Broken : kv Internal\n  memory Trail")));

        Assert.True(Assert.Single(opened).Closed);
        Assert.Equal(law, desk.Engine.ActiveBundle.LawSha256);
        await desk.NoteAsync("K1", "after");
        Assert.Equal(["before", "after"], desk.Engine.Memory.PeekCanonical("Trail"));
        await Write(await desk.AskAsync(), "write_memory_Board", "a", "1");

        // No pin is left behind either: the next upgrade reaches K1.
        await desk.SwapAsync(swap, Source.Replace("notes + 1", "notes + 10"));
        await desk.NoteAsync("K1", "later");
        Assert.Equal(swap == "drain_in_flight" ? 3 : 12, desk.Engine.GetActorState("Clerk", "K1")!["notes"]);
    }

    [Theory, MemberData(nameof(Swaps))]
    public async Task ABundleTheTunableOverridesDoNotFit_LeavesTheOldBundleActive(string swap)
    {
        var opened = 0;
        MemoryBackendFactory.Register("grant_upgrade_counted", (name, kind, _, _, _) =>
        {
            opened++;
            return new InMemoryStoreBackend(name, kind);
        });
        static string Tuned(string source, string threshold)
            => source.Replace("  role Lead", $"  decision Loud(x: Float) -> Bool first {{ x >= {threshold} => true else => false }}\n  role Lead");
        await using var desk = new Desk(new Dictionary<string, MemoryBindingEntry> { ["Extra"] = new("grant_upgrade_counted") },
            Tuned(Source, "tunable(0.5, 0.1..0.9)"), new Dictionary<string, double> { ["Loud#0"] = 0.2 });
        await desk.NoteAsync("K1", "before");
        var law = desk.Engine.ActiveBundle.LawSha256;

        var next = AppendRevoked.Replace("memory Trail", "memory Extra : kv Internal\n  memory Trail").Replace("notes: Int = 0", "notes: Int = 0 extra: Int = 7");
        foreach (var threshold in new[] { "tunable(0.5, 0.3..0.9)", "0.5" })
            await Assert.ThrowsAsync<OrgBindingsValidationException>(() => desk.SwapAsync(swap, Tuned(next, threshold)));

        Assert.Equal(0, opened);
        Assert.Equal(law, desk.Engine.ActiveBundle.LawSha256);
        Assert.False(desk.Engine.GetActorState("Clerk", "K1")!.ContainsKey("extra"));
        await desk.NoteAsync("K1", "after");
        Assert.Equal(["before", "after"], desk.Engine.Memory.PeekCanonical("Trail"));

        // No pin is left behind either: the next upgrade reaches K1.
        await desk.SwapAsync(swap, Tuned(Source, "tunable(0.6, 0.1..0.9)").Replace("notes + 1", "notes + 10"));
        await desk.NoteAsync("K1", "later");
        Assert.Equal(swap == "drain_in_flight" ? 3 : 12, desk.Engine.GetActorState("Clerk", "K1")!["notes"]);
    }

    [Fact]
    public async Task ARemovedStore_ClosesAfterTheOperationInProgress_AndOthersKeepTheirBackend()
    {
        ClosableBackend? board = null;
        MemoryBackendFactory.Register("grant_upgrade_blocking", (name, kind, _, _, _) => board = new ClosableBackend(name, kind));
        var broker = new ScopedMemoryBroker(Bundle(Source).Spec, new Dictionary<string, MemoryBindingEntry> { ["Board"] = new("grant_upgrade_blocking") });
        var trail = broker.GetSharedBackend("Trail");
        void SwapTo(string source)
        {
            using var upgrade = broker.PrepareUpgrade(Bundle(source).Spec);
            upgrade.Activate();
        }

        SwapTo(BoardReadOnly);
        Assert.Same(board, broker.GetSharedBackend("Board"));

        board!.Hold();
        var read = Task.Run(() => broker.PeekCanonical("Board"));
        await board.Reading.WaitAsync(TimeSpan.FromSeconds(10));
        SwapTo(BoardRemoved);
        Assert.False(board.Closed);
        Assert.Throws<UnknownMemoryStoreException>(() => broker.PeekCanonical("Board"));
        board.Release();
        Assert.Empty(await read.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(board.Closed);
        Assert.Same(trail, broker.GetSharedBackend("Trail"));
    }

    [Theory, MemberData(nameof(Swaps))]
    public async Task ABatchCommittedBeforeTheUpgrade_IsCheckedWhenItIsDelivered(string swap)
    {
        await using var desk = new Desk();
        await desk.CommitUndeliveredAsync("K1", "late");
        await desk.SwapAsync(swap, AppendRevoked);

        Assert.Equal(0, await desk.Engine.RecoverPendingOutboxesAsync());
        Assert.Empty(desk.Engine.Memory.PeekCanonical("Trail"));
        var dead = Assert.Single(await desk.PendingAsync("K1"));
        Assert.True(dead.Dead);
        Assert.Contains("lacks 'append' permission on memory 'Trail'", dead.LastError);

        // An operator can deliver it after all, once a bundle grants the access again.
        await desk.SwapAsync(swap, Source);
        await desk.Engine.RequeueDeadOutboxBatchAsync(dead.BatchId);
        Assert.True(await desk.Engine.RecoverPendingOutboxesAsync() > 0);
        Assert.Equal(["late"], desk.Engine.Memory.PeekCanonical("Trail"));
    }

    [Fact]
    public async Task StoresWithOneBackendInstance_CloseItAfterTheLastOperationThroughEither()
    {
        var shared = new ClosableBackend("shared", MemoryKind.Kv);
        MemoryBackendFactory.Register("grant_upgrade_shared", (_, _, _, _, _) => shared);
        var binding = new MemoryBindingEntry("grant_upgrade_shared");
        var spec = Bundle(Source).Spec;
        var broker = new ScopedMemoryBroker(spec, new Dictionary<string, MemoryBindingEntry> { ["Board"] = binding, ["Trail"] = binding });
        void Keep(params string[] names)
        {
            using var upgrade = broker.PrepareUpgrade(spec with { Memories = spec.Memories.Where(m => names.Contains(m.Name)).ToList() });
            upgrade.Activate();
        }

        shared.Hold();
        var read = Task.Run(() => broker.PeekCanonical("Trail"));
        await shared.Reading.WaitAsync(TimeSpan.FromSeconds(10));
        Keep("Trail");
        Assert.False(shared.Closed);
        Keep();
        Assert.False(shared.Closed);
        Keep("Trail");
        shared.Release();
        await read.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(shared.Closed);
        Keep();
        Assert.True(shared.Closed);
    }

    [Theory]
    [InlineData("Board: read | write", "Spare: read")]
    [InlineData("Board: write", "Board: read | write")]
    public async Task AMessageWaitingForItsConversation_ReadsOnlyWhatBothBundlesGrant(string before, string after)
    {
        string Threaded(string grants) => Source.Replace("agent Scribe", "agent Scribe[id]")
            .Replace("memory Trail", "memory Spare : kv Internal\n  memory Trail").Replace("Writers { Board: read | write }", $"Writers {{ {grants} }}");
        await using var desk = new Desk(source: Threaded(before));
        desk.Engine.Memory.SeedKeyValue("Board", "color", "blue");
        var (running, finish) = (new TaskCompletionSource(), new TaskCompletionSource());
        desk.Model.During = () =>
        {
            running.TrySetResult();
            return finish.Task;
        };
        var first = Task.Run(desk.AskAsync);
        await running.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = Task.Run(desk.AskAsync);
        for (var i = 0; i < 200 && desk.Engine.DeliveryWaiters == 0; i++) await Task.Delay(25);
        Assert.Equal(1, desk.Engine.DeliveryWaiters);

        await desk.SwapAsync("hot_swap", Threaded(after));
        finish.SetResult();
        await first;
        Assert.DoesNotContain("color: blue", (await second).Prompt);
    }

    [Fact]
    public async Task AnOrleansGrain_FollowsItsBundleAndTheSilos()
    {
        await using var desk = new Desk();
        using var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo => silo.UseLocalhostClustering(siloPort: FreePort(), gatewayPort: FreePort())
                .AddMemoryGrainStorage("AutoOrgStore").UseInMemoryReminderService())
            .ConfigureServices(services => services.AddSingleton(OrleansTestSettings.For(Bundle(Source))).AddSingleton<IOrleansEffectHost>(
                sp => new DeclarativeOrleansEffectHost(desk.Engine, sp.GetRequiredService<IGrainFactory>())))
            .Build();
        await host.StartAsync();
        var grain = host.Services.GetRequiredService<IGrainFactory>().GetGrain<IOrgActorGrain>("Clerk::K1");
        async Task NoteAsync(string text, bool denied = false)
        {
            await grain.ReceiveEnvelopeAsync(new OrleansEnvelopeDto
            {
                EnvelopeId = text, CorrelationId = "K1", Sender = "Client", Target = "Clerk", MsgType = "Note",
                PayloadJson = new() { ["id"] = "\"K1\"", ["text"] = $"\"{text}\"" }
            });
            try { await grain.FlushPendingOutboxAsync(); }
            catch (MemoryAccessDeniedException) when (denied) { }
        }

        await NoteAsync("before");
        Assert.True(await grain.MigrateStateAsync(Bundle(AppendRevoked).ToManifestJson()));
        await NoteAsync("after", denied: true);

        Assert.Equal(["before"], desk.Engine.Memory.PeekCanonical("Trail"));
        var state = await grain.InspectStateAsync();
        Assert.Empty(state.PendingOutbox);
        Assert.Equal([("append_memory", 1), ("curate_memory", 0)], state.DeadOutbox.Select(item => (item.Kind, item.Attempts)));

        // Once both have a bundle that grants the access through another group, it works again.
        var regrouped = Bundle(Source.Replace("group Clerks", "group Archivists").Replace("memory Clerks", "memory Archivists"));
        await desk.Engine.UpgradeBundleAsync(regrouped);
        Assert.True(await grain.MigrateStateAsync(regrouped.ToManifestJson()));
        await NoteAsync("regrouped");
        Assert.Equal(["before", "regrouped"], desk.Engine.Memory.PeekCanonical("Trail"));
        await host.StopAsync();

        static int FreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
    }

    private static async Task<string> Write(AgentTurn turn, string tool, string key, string value)
        => (await turn.Tools[tool].InvokeAsync(new AIFunctionArguments { ["key"] = key, ["value"] = value }))!.ToString()!;

    private sealed record AgentTurn(string Prompt, IReadOnlyDictionary<string, AIFunction> Tools);

    private sealed class Desk : IAsyncDisposable
    {
        private readonly InMemoryActorStateStore _store = new();
        private readonly ConcurrentDictionary<string, AgentTurn> _turns = [];
        private int _sent;

        public Desk(IReadOnlyDictionary<string, MemoryBindingEntry>? memories = null, string source = Source, IReadOnlyDictionary<string, double>? tunables = null)
        {
            var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding> { ["m"] = new("fake") },
                new Dictionary<string, DecisionTierBinding>(), MemoryBindings: memories, TunableOverrides: tunables);
            Engine = new OrgFabricEngine(Bundle(source), ProofPolicy.UnsafeUnverified, config, [], new AutoRespondRoleTaskHandler(), actorStateStore: _store);
            Engine.RegisterExternalAgent("Scribe", shell =>
            {
                _turns[shell.CorrelationId] = new AgentTurn(shell.CompiledInstructions, shell.BoundTools.OfType<AIFunction>().ToDictionary(t => t.Name));
                return new ChatClientAgent(Model, instructions: shell.CompiledInstructions, name: shell.AgentName);
            });
        }

        public OrgFabricEngine Engine { get; }
        public SilentModel Model { get; } = new();

        public async Task<AgentTurn> AskAsync()
        {
            var id = $"ask-{Interlocked.Increment(ref _sent)}";
            await Engine.SubmitExternalAsync(id, "Client", "Scribe", "Ask", new() { ["id"] = "A" }, id);
            return _turns[id];
        }

        public Task NoteAsync(string key, string text)
            => Engine.SubmitExternalAsync(key, "Client", "Clerk", "Note", new() { ["id"] = key, ["text"] = text }, $"note-{++_sent}");

        public async Task SwapAsync(string swap, string source)
        {
            if (swap == "hot_swap") Engine.HotSwapBundle(Bundle(source));
            else await Engine.UpgradeBundleAsync(Bundle(source), swap == "drain_in_flight" ? UpgradePolicy.DrainInFlight : UpgradePolicy.MigrateInPlace);
        }

        public async Task CommitUndeliveredAsync(string key, string text)
        {
            var bundle = Engine.ActiveBundle;
            var clerk = bundle.Spec.Actors.Single();
            var state = new ActorInstanceState(new() { ["notes"] = 1 });
            await _store.CommitAsync("Clerk", key, state, ActorStateCodec.Materialize(bundle.Spec.Name, clerk, key,
                new OrgEnvelope("undelivered", key, "Client", "Clerk", "Note", new Dictionary<string, object?> { ["id"] = key, ["text"] = text }),
                bundle.LawSha256, clerk.MemoryGroups, state, [new AppendMemoryOutbox("Trail", text)], []));
        }

        public async Task<IReadOnlyList<ActorDeliveryBatch>> PendingAsync(string key)
            => (await _store.LoadOneAsync("Clerk", key, Engine.ActiveBundle.Spec.Actors.Single()))?.PendingBatches ?? [];

        public ValueTask DisposeAsync() => Engine.DisposeAsync();
    }

    private sealed class ClosableBackend(string name, MemoryKind kind) : IMemoryStoreBackend, IDisposable
    {
        private readonly InMemoryStoreBackend _inner = new(name, kind);
        private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _open = new(true);

        public bool Closed { get; private set; }
        public Task Reading => _reading.Task;
        public void Hold() => _open.Reset();
        public void Release() => _open.Set();
        public void Dispose() => Closed = true;

        public IReadOnlyList<string> ReadAll()
        {
            if (!_open.IsSet) _reading.TrySetResult();
            _open.Wait(TimeSpan.FromSeconds(10));
            return _inner.ReadAll();
        }

        public string StoreName => name;
        public MemoryKind Kind => kind;
        public string BackendDescription => "test";
        public IReadOnlyList<string> Query(string queryText, int topK = 5) => _inner.Query(queryText, topK);
        public void WriteOrAppend(string? key, string content, string author) => _inner.WriteOrAppend(key, content, author);
        public void Propose(string content, string author) => _inner.Propose(content, author);
        public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged() => _inner.PeekStaged();
        public int CurateStaged(Func<string, bool>? filter = null) => _inner.CurateStaged(filter);
        public void ClearStaged() => _inner.ClearStaged();
    }

    private static OrgBundle Bundle(string source) => OrgBundle.Build(AorgParser.Parse(source), source);

    private sealed class SilentModel : IChatClient
    {
        public Func<Task>? During { get; set; }

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (During is { } during) await during();
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
