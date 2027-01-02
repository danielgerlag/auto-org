using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using AutoOrg.Verify;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Hosting;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public sealed class ActorFeaturesTests
{
    private const string FullActorFeaturesSpec = """
        org ActorFeaturesOrg version "1.0.0"
          msg PriceReq(req_id: Id, raw_usd: Int)
          msg PriceNormalized(req_id: Id, final_usd: Int)
          msg OpenTicket(ticket_id: Id)
          msg CloseTicket(ticket_id: Id)
          msg NudgeSent(ticket_id: Id, kind: Str)
          msg CheckWork(work_id: Id, tag: Str)
          msg WorkDone(work_id: Id, tag: Str)

          readonly tool SlowApi {
            inspect(tag: Str) -> Str
          }

          stateless actor PriceNormalizer {
            on p: PriceReq from Gateway {
              let adjusted = p.raw_usd + 5
              emit PriceNormalized(p.req_id, adjusted) -> External
            }
          }

          actor EscalationWatch[ticket_id: Id] {
            state {
              closed: Bool = false
              timer_hits: Int = 0
              reminder_hits: Int = 0
            }

            on o: OpenTicket from Gateway {
              timer soft_ping after 80ms
              reminder sla_breach after 120ms
            }

            on timer soft_ping {
              require !closed
              timer_hits = timer_hits + 1
              emit NudgeSent(ticket_id, "timer") -> External
            }

            on reminder sla_breach {
              require !closed
              reminder_hits = reminder_hits + 1
              emit NudgeSent(ticket_id, "reminder") -> External
            }

            on c: CloseTicket from Gateway {
              closed = true
              cancel timer soft_ping
              cancel reminder sla_breach
            }
          }

          reentrant actor ConcurrentInspector[work_id: Id] {
            state {
              completed: Int = 0
            }

            on w: CheckWork from Gateway {
              let res = call SlowApi.inspect(w.tag)
              completed = completed + 1
              emit WorkDone(w.work_id, w.tag) -> External
            }
          }

          verify SafetyCheck {
            bounds { Id: {"T1"} raw_usd: {100} tag: {"a"} inspect: {"OK"} max_mailboxes: 6 max_agent_steps: 0 }
            input Gateway: OpenTicket -> EscalationWatch
            invariant NonNegHits: forall e in EscalationWatch: e.reminder_hits >= 0 && e.timer_hits >= 0
            temporal ReminderEventuallyFires: eventually forall e in EscalationWatch: e.reminder_hits >= 1 || e.closed
          }
        """;

    [Fact]
    public void ParserAndStaticAnalyzer_AcceptValidFeatures_And_RejectAorg026To029Violations()
    {
        var spec = AorgParser.Parse(FullActorFeaturesSpec);
        var diags = StaticAnalyzer.Analyze(spec).Where(d => d.Severity == "ERROR").ToList();
        Assert.Empty(diags);

        var stateless = spec.Actors.First(a => a.Name == "PriceNormalizer");
        Assert.True(stateless.IsStateless);
        Assert.False(stateless.IsReentrant);

        var reentrant = spec.Actors.First(a => a.Name == "ConcurrentInspector");
        Assert.True(reentrant.IsReentrant);
        Assert.All(reentrant.Handlers, h => Assert.True(h.IsReentrant));

        // AORG026: stateless actor cannot have state, an actor key, stash_until, timers, or reminders
        const string badStateless = """
            org BadStateless version "1.0.0"
              msg Go(id: Id)
              stateless actor Bad[id: Id] {
                state { x: Int = 0 }
                on g: Go from Gateway {
                  stash_until x > 0
                  timer t1 after 10s
                  reminder r1 after 10s
                }
                on timer t1 { x = 1 }
                on reminder r1 { x = 1 }
              }
            """;
        var badStatelessDiags = StaticAnalyzer.Analyze(AorgParser.Parse(badStateless));
        Assert.Contains(badStatelessDiags, d => d.Code == "AORG026" && d.Message.Contains("state"));
        Assert.Contains(badStatelessDiags, d => d.Code == "AORG026" && d.Message.Contains("actor key"));
        Assert.Contains(badStatelessDiags, d => d.Code == "AORG026" && d.Message.Contains("stash_until"));
        Assert.Contains(badStatelessDiags, d => d.Code == "AORG026" && d.Message.Contains("timer"));
        Assert.Contains(badStatelessDiags, d => d.Code == "AORG026" && d.Message.Contains("reminder"));

        // AORG027 & AORG028 & AORG029: unknown timer/reminder + stash_until inside tick handler
        const string badTicks = """
            org BadTicks version "1.0.0"
              msg Go(id: Id)
              actor A[id: Id] {
                state { ready: Bool = false }
                on g: Go from Gateway {
                  timer missing_timer after 5s
                  reminder missing_rem after 5s
                }
                on timer existing_timer {
                  stash_until ready
                }
              }
            """;
        var tickDiags = StaticAnalyzer.Analyze(AorgParser.Parse(badTicks));
        Assert.Contains(tickDiags, d => d.Code == "AORG027");
        Assert.Contains(tickDiags, d => d.Code == "AORG028");
        Assert.Contains(tickDiags, d => d.Code == "AORG029");
    }

    [Fact]
    public void ModelChecker_DistinguishesEphemeralTimerVsDurableReminder_And_CatchesReentrantToctouRace()
    {
        // 1. Ephemeral timer CANNOT guarantee liveness (BFS explores timer loss on crash/deactivation -> FAILS!)
        const string timerLivenessSpec = """
            org TimerLiveness version "1.0.0"
              msg Start(id: Id)
              actor Watch[id: Id] {
                state { done: Bool = false }
                on s: Start from Gateway { timer t1 after 5s }
                on timer t1 { done = true }
              }
              verify CheckTimer {
                bounds { Id: {"K1"} max_mailboxes: 4 max_agent_steps: 0 }
                input Gateway: Start -> Watch
                temporal MustFinish: eventually forall w in Watch: w.done
              }
            """;
        var timerSpec = AorgParser.Parse(timerLivenessSpec);
        var timerRep = OrgModelChecker.Verify(timerSpec, timerSpec.Verifications[0]);
        Assert.False(timerRep.Passed);
        Assert.Equal("TemporalLiveness", timerRep.FailureKind);

        // 2. Durable reminder DOES guarantee liveness (survives crash -> PASSES!)
        const string reminderLivenessSpec = """
            org ReminderLiveness version "1.0.0"
              msg Start(id: Id)
              actor Watch[id: Id] {
                state { done: Bool = false }
                on s: Start from Gateway { reminder r1 after 5s }
                on reminder r1 { done = true }
              }
              verify CheckReminder {
                bounds { Id: {"K1"} max_mailboxes: 4 max_agent_steps: 0 }
                input Gateway: Start -> Watch
                temporal MustFinish: eventually forall w in Watch: w.done
              }
            """;
        var remSpec = AorgParser.Parse(reminderLivenessSpec);
        var remRep = OrgModelChecker.Verify(remSpec, remSpec.Verifications[0]);
        Assert.True(remRep.Passed);
        var tla = TlaEmitter.EmitTlaModule(remSpec, remSpec.Verifications[0]);
        Assert.Contains("__reminder__:r1", tla);
        Assert.DoesNotContain("___reminder__:r1_Step", tla); // Valid TLA+ identifier (no ':' in operator name!)
        Assert.Contains("Actor_Watch_H1___reminder___r1_Step ==", tla);

        // 3. Reentrancy TOCTOU check: non-reentrant Wallet PASSES, reentrant Wallet FAILS balance >= 0!
        const string walletTemplate = """
            org WalletOrg version "1.0.0"
              msg Withdraw(acct: Id, amount: Int)
              readonly tool FraudApi {
                check(amount: Int) -> Str
              }
              {MOD}actor Wallet[acct: Id] {
                state { balance: Int = 100 }
                on w: Withdraw from Client {
                  require balance >= w.amount
                  let ok = call FraudApi.check(w.amount)
                  balance = balance - w.amount
                }
              }
              verify WalletSafety {
                bounds { Id: {"A1"} amount: {60, 70} check: {"OK"} max_mailboxes: 6 max_agent_steps: 0 }
                input Client: Withdraw -> Wallet
                invariant NonNegativeBalance: forall w in Wallet: w.balance >= 0
              }
            """;

        var safeSpec = AorgParser.Parse(walletTemplate.Replace("{MOD}", ""));
        Assert.True(OrgModelChecker.Verify(safeSpec, safeSpec.Verifications[0]).Passed);

        var reentrantSpec = AorgParser.Parse(walletTemplate.Replace("{MOD}", "reentrant "));
        var reentrantRep = OrgModelChecker.Verify(reentrantSpec, reentrantSpec.Verifications[0]);
        Assert.False(reentrantRep.Passed);
        Assert.Equal("SafetyInvariant", reentrantRep.FailureKind);
        Assert.Equal("NonNegativeBalance", reentrantRep.ViolatedProperty);
    }

    private sealed class SpyActorStateStore() : ForwardingActorStateStore(new InMemoryActorStateStore())
    {
        public ConcurrentBag<string> SavedActors { get; } = [];
        public ConcurrentBag<string> AcknowledgedActors { get; } = [];
        public override Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
        {
            SavedActors.Add(actorName);
            return base.CommitAsync(actorName, key, state, batch, ct);
        }
        public override Task<bool> TryAcknowledgeBatchAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        {
            AcknowledgedActors.Add(actorName);
            return base.TryAcknowledgeBatchAsync(actorName, key, batchId, owner, ct);
        }
    }

    private sealed class BarrierToolAdapter : IOrgToolAdapter
    {
        public string ToolName => "SlowApi";
        public TaskCompletionSource SlowStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSlow { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> CompletionOrder { get; } = new();

        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            var tag = args["tag"]?.ToString() ?? "";
            if (tag == "slow")
            {
                SlowStarted.TrySetResult();
                await ReleaseSlow.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            CompletionOrder.Enqueue(tag);
            return "OK";
        }
    }

    [Fact]
    public async Task FoundryEngine_ExecutesStatelessZeroPersist_ReentrantInterleaving_LiveTimers_And_LiveReminders()
    {
        var spec = AorgParser.Parse(FullActorFeaturesSpec);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed);
        var bundle = OrgBundle.Build(spec, FullActorFeaturesSpec, new ProofAttestation("dev_bfs", true, rep.ExploredStates, rep.TransitionsExplored, ["NonNegHits"], "test"));

        var spyStore = new SpyActorStateStore();
        var barrierTool = new BarrierToolAdapter();
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [barrierTool], new AutoRespondRoleTaskHandler(), actorStateStore: spyStore);

        // 1. Stateless actor: computes result without actor-store mutations.
        await engine.SubmitExternalAsync("P1", "Gateway", "PriceNormalizer", "PriceReq",
            new Dictionary<string, object?> { ["req_id"] = "P1", ["raw_usd"] = 40 }, "e-p1");
        Assert.DoesNotContain("PriceNormalizer", spyStore.SavedActors);
        Assert.DoesNotContain("PriceNormalizer", spyStore.AcknowledgedActors);
        var pOut = Assert.Single(engine.GetExternalOutputs("P1"));
        Assert.Equal(45, Convert.ToInt32(pOut.Payload["final_usd"]));

        // 2. Reentrant actor: "fast" completes WHILE "slow" is blocked inside SlowApi.inspect on the SAME key W1!
        var slowTask = engine.SubmitExternalAsync("W1-slow", "Gateway", "ConcurrentInspector", "CheckWork",
            new Dictionary<string, object?> { ["work_id"] = "W1", ["tag"] = "slow" }, "e-w-slow");
        await barrierTool.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await engine.SubmitExternalAsync("W1-fast", "Gateway", "ConcurrentInspector", "CheckWork",
            new Dictionary<string, object?> { ["work_id"] = "W1", ["tag"] = "fast" }, "e-w-fast");

        barrierTool.ReleaseSlow.TrySetResult();
        await slowTask;

        var order = barrierTool.CompletionOrder.ToArray();
        Assert.Equal(["fast", "slow"], order); // Proves genuine reentrant interleaving!
        // Rebase check: Turn A ("slow") must NOT clobber Turn B ("fast")'s increment or ProcessedEnvelopeIds!
        var w1State = engine.GetActorState("ConcurrentInspector", "W1")!;
        Assert.Equal(2, Convert.ToInt32(w1State["completed"]));
        // Re-sending e-w-fast must STILL be deduplicated (ProcessedEnvelopeIds was preserved across rebase!)
        await engine.SubmitExternalAsync("W1-fast", "Gateway", "ConcurrentInspector", "CheckWork",
            new Dictionary<string, object?> { ["work_id"] = "W1", ["tag"] = "fast" }, "e-w-fast");
        Assert.Equal(2, Convert.ToInt32(engine.GetActorState("ConcurrentInspector", "W1")!["completed"]));

        // 3. Live Timer (80ms) + Live Durable Reminder (120ms) fire automatically on EscalationWatch::TK1
        await engine.SubmitExternalAsync("TK1", "Gateway", "EscalationWatch", "OpenTicket",
            new Dictionary<string, object?> { ["ticket_id"] = "TK1" }, "e-tk1");

        // Also open TK2 and immediately cancel both timer and reminder before they fire!
        await engine.SubmitExternalAsync("TK2", "Gateway", "EscalationWatch", "OpenTicket",
            new Dictionary<string, object?> { ["ticket_id"] = "TK2" }, "e-tk2-open");
        await engine.SubmitExternalAsync("TK2", "Gateway", "EscalationWatch", "CloseTicket",
            new Dictionary<string, object?> { ["ticket_id"] = "TK2" }, "e-tk2-close");

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var st = engine.GetActorState("EscalationWatch", "TK1");
            if (st is not null && Convert.ToInt32(st["timer_hits"]) >= 1 && Convert.ToInt32(st["reminder_hits"]) >= 1)
                break;
            await Task.Delay(50);
        }

        var tk1 = engine.GetActorState("EscalationWatch", "TK1")!;
        Assert.Equal(1, Convert.ToInt32(tk1["timer_hits"]));
        Assert.Equal(1, Convert.ToInt32(tk1["reminder_hits"]));

        // TK2 was cancelled immediately -> 0 timer hits and 0 reminder hits!
        var tk2 = engine.GetActorState("EscalationWatch", "TK2")!;
        Assert.Equal(0, Convert.ToInt32(tk2["timer_hits"]));
        Assert.Equal(0, Convert.ToInt32(tk2["reminder_hits"]));

        // 4. Re-scheduling a one-shot reminder on TK1 must NOT be dropped as a duplicate!
        await engine.SubmitExternalAsync("TK1-reopen", "Gateway", "EscalationWatch", "OpenTicket",
            new Dictionary<string, object?> { ["ticket_id"] = "TK1" }, "e-tk1-reopen");
        var deadline2 = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline2)
        {
            var st = engine.GetActorState("EscalationWatch", "TK1")!;
            if (Convert.ToInt32(st["reminder_hits"]) >= 2) break;
            await Task.Delay(50);
        }
        Assert.Equal(2, Convert.ToInt32(engine.GetActorState("EscalationWatch", "TK1")!["reminder_hits"]));
    }

    private sealed class RecordingOrleansHost(BarrierToolAdapter? tool = null) : IOrleansEffectHost
    {
        public ConcurrentBag<string> ReminderCorrelations { get; } = [];

        public void OnTurnStarted(OrgEnvelope envelope, string actorName)
        {
            if (envelope.Sender == OrgStepKernel.ReminderSender)
                ReminderCorrelations.Add(envelope.CorrelationId);
        }

        public ConcurrentBag<(string Target, string MsgType, Dictionary<string, string> Args)> Emits { get; } = [];

        public Task<object?> ExecutePreCommitAsync(string correlationId, string actorName, string entityKey, PreCommitEffect effect, CancellationToken ct = default)
        {
            if (tool is not null && effect is InvokePreCommitToolEffect te)
                return tool.InvokeAsync(te.OpName, new OrgCallContext(correlationId, actorName), te.NamedArgs, ct);
            return Task.FromResult<object?>("OK");
        }

        public Task DispatchOutboxItemAsync(string correlationId, string actorName, string entityKey, PendingOutboxItemDto item, CancellationToken ct = default)
        {
            if (item.Kind == "emit") Emits.Add((item.TargetOrTool, item.OpOrMsgType, item.ArgsJson));
            return Task.CompletedTask;
        }

        public Task RecordSlaEscalationAsync(string correlationId, string actorName, string entityKey, string roleName, string outcome, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "OrleansCertification")]
    public async Task OrleansMigrationWaitsForSuspendedTurnBeforeRenamingState(bool handlerOnly)
    {
        OrgBundle Load(string name)
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "AutoOrg.slnx")))
                root = root.Parent;
            var source = File.ReadAllText(Path.Combine(root!.FullName, "tests", "fixtures", "migration", name + ".aorg"));
            if (handlerOnly)
                source = source.Replace("reentrant actor", "actor").Replace("on w:", "reentrant on w:");
            return OrgBundle.Build(AorgParser.Parse(source), source);
        }

        var before = Load("before");
        var after = Load("after").ToManifestJson();
        var tool = new BarrierToolAdapter();
        using var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo => silo.UseLocalhostClustering(siloPort: 11139, gatewayPort: 30039)
                .AddMemoryGrainStorage("AutoOrgStore")
                .UseInMemoryReminderService())
            .ConfigureServices(services =>
            {
                services.AddOrgActorGrains(OrleansTestSettings.For(before));
                services.AddSingleton<IOrleansEffectHost>(new RecordingOrleansHost(tool));
            }).Build();

        await host.StartAsync();
        try
        {
            var grains = host.Services.GetRequiredService<IGrainFactory>();
            var actor = before.Spec.Actors.Single();
            var grain = OrleansOrgRouter.GetStatefulActor(grains, actor, "A");
            Task<string> Submit(string msg, string? id = null) => OrleansOrgRouter.DeliverAsync(grains, actor, "A", new OrleansEnvelopeDto
            {
                EnvelopeId = id ?? msg, CorrelationId = "corr", Sender = "Client", Target = "Desk", MsgType = msg,
                PayloadJson = new() { ["id"] = "\"A\"" }
            });

            Assert.Equal("Committed", await Submit("Init"));
            var work = Submit("Work");
            await tool.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var migration = grain.MigrateStateAsync(after);
            try
            {
                await Assert.ThrowsAsync<TimeoutException>(() => migration.WaitAsync(TimeSpan.FromMilliseconds(250)));
                // The suspended tool may require this delivery before returning.
                Assert.Equal("Committed", await Submit("Init", "nested").WaitAsync(TimeSpan.FromSeconds(3)));
            }
            finally { tool.ReleaseSlow.TrySetResult(); }

            Assert.Equal("Committed", await work.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(await migration.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("DuplicateIgnored", await Submit("Work"));
            var snapshot = await grain.InspectStateAsync();
            Assert.Equal("12", snapshot.FieldsJson["total"]);
            Assert.DoesNotContain("amount", snapshot.FieldsJson.Keys);
            Assert.Contains("Work", snapshot.ProcessedEnvelopeIds);
        }
        finally { await host.StopAsync(); }
    }

    [Theory]
    [InlineData(false, "Gateway")]
    [InlineData(true, "Gateway")]
    [InlineData(true, "Other")]
    [Trait("Category", "OrleansCertification")]
    public async Task OrleansRuntime_RoutesStatelessWorker_ReentrantGrain_GrainTimer_And_DurableReminder(bool handlerOnly, string firstSender)
    {
        var source = handlerOnly
            ? FullActorFeaturesSpec.Replace("reentrant actor ConcurrentInspector", "actor ConcurrentInspector")
                .Replace("on w: CheckWork from Gateway", """
                    on f: CheckWork from Other {
                      let res = call SlowApi.inspect(f.tag)
                      completed = completed + 1
                    }
                    reentrant on w: CheckWork from Gateway
                    """)
            : FullActorFeaturesSpec;
        var spec = AorgParser.Parse(source);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        var bundle = OrgBundle.Build(spec, source, new ProofAttestation("dev_bfs", true, rep.ExploredStates, rep.TransitionsExplored, ["NonNegHits"], "test"));

        var barrierTool = new BarrierToolAdapter();
        var effectHost = new RecordingOrleansHost(barrierTool);

        using var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo =>
            {
                silo.UseLocalhostClustering(siloPort: 11129, gatewayPort: 30029)
                    .AddMemoryGrainStorage("AutoOrgStore")
                    .UseInMemoryReminderService();
            })
            .ConfigureServices(services =>
            {
                services.AddOrgActorGrains(OrleansTestSettings.For(bundle));
                services.AddSingleton<IOrleansEffectHost>(effectHost);
            })
            .Build();

        await host.StartAsync();
        try
        {
            var grains = host.Services.GetRequiredService<IGrainFactory>();

            // 1. [StatelessWorker] grain routing via OrleansOrgRouter
            var statelessActor = spec.Actors.First(a => a.Name == "PriceNormalizer");
            var res1 = await OrleansOrgRouter.DeliverAsync(grains, statelessActor, "__singleton__", new OrleansEnvelopeDto
            {
                EnvelopeId = "o-p1", CorrelationId = "OP1", Sender = "Gateway", Target = "PriceNormalizer", MsgType = "PriceReq",
                PayloadJson = new Dictionary<string, string> { ["req_id"] = "\"OP1\"", ["raw_usd"] = "50" }
            });
            Assert.Equal("Committed", res1);
            Assert.Contains(effectHost.Emits, e => e.MsgType == "PriceNormalized" && e.Args["final_usd"] == "55");

            // 2. Only a reentrant first handler lets another delivery finish during the tool call.
            var reentrantActor = spec.Actors.First(a => a.Name == "ConcurrentInspector");
            var slowTask = OrleansOrgRouter.DeliverAsync(grains, reentrantActor, "OW1", new OrleansEnvelopeDto
            {
                EnvelopeId = "o-w-slow", CorrelationId = "OW1", Sender = firstSender, Target = "ConcurrentInspector", MsgType = "CheckWork",
                PayloadJson = new Dictionary<string, string> { ["work_id"] = "\"OW1\"", ["tag"] = "\"slow\"" }
            });
            await barrierTool.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            bool shouldInterleave = firstSender == "Gateway";
            var fastTask = OrleansOrgRouter.CommitAsync(grains, reentrantActor, "OW1", new OrleansEnvelopeDto
            {
                EnvelopeId = "o-w-fast", CorrelationId = "OW1", Sender = handlerOnly && shouldInterleave ? "Other" : "Gateway", Target = "ConcurrentInspector", MsgType = "CheckWork",
                PayloadJson = new Dictionary<string, string> { ["work_id"] = "\"OW1\"", ["tag"] = "\"fast\"" }
            });
            try
            {
                if (shouldInterleave)
                    await fastTask.WaitAsync(TimeSpan.FromSeconds(4));
                else
                    await Assert.ThrowsAsync<TimeoutException>(() => fastTask.WaitAsync(TimeSpan.FromMilliseconds(250)));
            }
            finally
            {
                barrierTool.ReleaseSlow.TrySetResult();
            }
            Assert.Equal("Committed", (await fastTask).Outcome);
            Assert.Equal("Committed", await slowTask);
            Assert.Equal(shouldInterleave ? ["fast", "slow"] : new[] { "slow", "fast" }, barrierTool.CompletionOrder.ToArray());
            // Reentrant grain rebase check: completed == 2 and both envelope IDs preserved!
            IOrgActorGrain grain = handlerOnly
                ? grains.GetGrain<IOrgActorGrain>("ConcurrentInspector::OW1")
                : grains.GetGrain<IOrgReentrantActorGrain>("ConcurrentInspector::OW1");
            var ow1Snap = await grain.InspectStateAsync();
            Assert.Equal("2", ow1Snap.FieldsJson["completed"]);
            Assert.Contains("o-w-fast", ow1Snap.ProcessedEnvelopeIds);
            Assert.Contains("o-w-slow", ow1Snap.ProcessedEnvelopeIds);

            // 3. Orleans RegisterGrainTimer (80ms) + IRemindable durable reminder (correlation-independent!) on EscalationWatch::OT1
            var watchActor = spec.Actors.First(a => a.Name == "EscalationWatch");
            await OrleansOrgRouter.DeliverAsync(grains, watchActor, "OT1", new OrleansEnvelopeDto
            {
                EnvelopeId = "o-ot1", CorrelationId = "case:42", Sender = "Gateway", Target = "EscalationWatch", MsgType = "OpenTicket",
                PayloadJson = new Dictionary<string, string> { ["ticket_id"] = "\"OT1\"" }
            });

            var watchGrain = grains.GetGrain<IOrgActorGrain>("EscalationWatch::OT1");
            // Wait for 80ms RegisterGrainTimer to fire natively in Orleans!
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var snap = await watchGrain.InspectStateAsync();
                if (snap.FieldsJson.TryGetValue("timer_hits", out var th) && th == "1")
                    break;
                await Task.Delay(50);
            }
            await watchGrain.FlushPendingOutboxAsync();
            // The registration name is stable even when the correlation differs from the key.
            await watchGrain.TriggerReminderForTestAsync("aorg1:sla_breach");
            Assert.Equal("case:42", Assert.Single(effectHost.ReminderCorrelations));
            var finalSnap = await watchGrain.InspectStateAsync();
            Assert.Equal("1", finalSnap.FieldsJson["timer_hits"]);
            Assert.Equal("1", finalSnap.FieldsJson["reminder_hits"]);

            // Rescheduling the same key must update the correlation and avoid a dedup collision.
            await watchGrain.CommitEnvelopeAsync(new OrleansEnvelopeDto
            {
                EnvelopeId = "reopen", CorrelationId = "case:43", Sender = "Gateway", Target = "EscalationWatch", MsgType = "OpenTicket",
                PayloadJson = new Dictionary<string, string> { ["ticket_id"] = "\"OT1\"" }
            });
            await watchGrain.FlushPendingOutboxAsync();
            await watchGrain.TriggerReminderForTestAsync("aorg1:sla_breach");
            Assert.Contains("case:43", effectHost.ReminderCorrelations);
            var finalSnap2 = await watchGrain.InspectStateAsync();
            Assert.Equal("2", finalSnap2.FieldsJson["reminder_hits"]);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task ApplianceServer_BlocksExternalSpoofingOfTimerAndReminderEnvelopes_And_TlcVerifiesReminderSpec()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-spoof-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var specPath = Path.Combine(tmpDir, "features.aorg");
            await File.WriteAllTextAsync(specPath, FullActorFeaturesSpec);

            var port = GetFreePort();

            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindHost = "127.0.0.1", Port = port, MockTools = true
            });
            await srv.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // Spoofing __reminder__ sender or __reminder__:sla_breach msgType on external ingress MUST return 403!
            var spoof1 = await http.PostAsync("/v1/ingress/EscalationWatch/__reminder__:sla_breach", new StringContent(
                JsonSerializer.Serialize(new { correlationId = "S1", sender = "__reminder__", envelopeId = "es1", payload = new { ticket_id = "S1" } }),
                Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, spoof1.StatusCode);

            var spoof2 = await http.PostAsync("/v1/ingress/EscalationWatch/__timer__:soft_ping", new StringContent(
                JsonSerializer.Serialize(new { correlationId = "S2", sender = "__timer__", envelopeId = "es2", payload = new { ticket_id = "S2" } }),
                Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, spoof2.StatusCode);

            await srv.App.StopAsync();

            // Also prove TlaEmitter output for a timer/reminder spec parses & passes real TLC if available!
            var remSpec = AorgParser.Parse("""
                org TlcRemOrg version "1.0.0"
                  msg Start(id: Id)
                  actor Watch[id: Id] {
                    state { done: Bool = false }
                    on s: Start from Gateway { reminder r1 after 5s }
                    on reminder r1 { done = true }
                  }
                  verify CheckRem {
                    bounds { Id: {"K1"} max_mailboxes: 4 max_agent_steps: 0 }
                    input Gateway: Start -> Watch
                    invariant Ok: forall w in Watch: w.done || !w.done
                  }
                """);
            var tlaText = TlaEmitter.EmitTlaModule(remSpec, remSpec.Verifications[0]);
            var cfgText = TlaEmitter.EmitTlcConfig(remSpec, remSpec.Verifications[0]);
            var tlaPath = Path.Combine(tmpDir, "TlcRemOrg_CheckRem.tla");
            var cfgPath = Path.Combine(tmpDir, "TlcRemOrg_CheckRem.cfg");
            await File.WriteAllTextAsync(tlaPath, tlaText);
            await File.WriteAllTextAsync(cfgPath, cfgText);

            var jarPath = TlcRunner.FindTla2ToolsJar();
            var javaExe = TlcRunner.FindJavaBinary();
            if (jarPath is not null && javaExe is not null)
            {
                var psi = new System.Diagnostics.ProcessStartInfo(javaExe, $"-cp \"{jarPath}\" tlc2.TLC -workers 1 -cleanup -deadlock -config \"{cfgPath}\" \"{tlaPath}\"")
                {
                    RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = tmpDir
                };
                using var proc = System.Diagnostics.Process.Start(psi)!;
                var stdout = await proc.StandardOutput.ReadToEndAsync();
                var stderr = await proc.StandardError.ReadToEndAsync();
                await proc.WaitForExitAsync();
                Assert.True(proc.ExitCode == 0, $"TLC failed on emitted reminder TLA+:\n{stdout}\n{stderr}");
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private sealed class ManualTimer : ITimer
        {
            private readonly ManualTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            public long? FireAtTicks;
            public long? PeriodTicks;
            public bool Disposed;

            public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                Change(dueTime, period);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._lock)
                {
                    if (Disposed) return false;
                    FireAtTicks = dueTime == Timeout.InfiniteTimeSpan ? null : _owner._utcNow.UtcTicks + Math.Max(0, dueTime.Ticks);
                    PeriodTicks = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? null : period.Ticks;
                    return true;
                }
            }

            public void Fire() => _callback(_state);
            public void Dispose() { lock (_owner._lock) { Disposed = true; FireAtTicks = null; } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }

        private readonly object _lock = new();
        private DateTimeOffset _utcNow = new(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);
        private readonly List<ManualTimer> _timers = [];

        public override DateTimeOffset GetUtcNow() { lock (_lock) return _utcNow; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var t = new ManualTimer(this, callback, state, dueTime, period);
            lock (_lock) _timers.Add(t);
            return t;
        }

        public void Advance(TimeSpan delta)
        {
            List<ManualTimer> ready = [];
            lock (_lock)
            {
                _utcNow += delta;
                long now = _utcNow.UtcTicks;
                foreach (var t in _timers)
                {
                    if (!t.Disposed && t.FireAtTicks is { } due && due <= now)
                    {
                        ready.Add(t);
                        t.FireAtTicks = t.PeriodTicks is { } p ? now + p : null;
                    }
                }
            }
            foreach (var t in ready) t.Fire();
        }
    }

    [Fact]
    public async Task JsonReminderSchedulerOnlyRescansForEarlierDeadlines()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var clock = new ManualTimeProvider();
            var start = clock.GetUtcNow();
            var store = new JsonDirReminderStore(dir.FullName, clock);
            Task Schedule(string name, int hours) => store.ScheduleAsync("A", "k", name, "c", TimeSpan.FromHours(hours));
            await Schedule("original", 2);
            var delivered = new ConcurrentQueue<string>();
            await using var scheduler = new ReminderScheduler(store, (tick, _) =>
            {
                delivered.Enqueue(tick.ReminderName);
                return Task.CompletedTask;
            }, clock);
            void WaitForAlarm(int hours) => Assert.True(SpinWait.SpinUntil(
                () => scheduler.IsArmedFor(start.AddHours(hours)), TimeSpan.FromSeconds(10)));

            WaitForAlarm(2);
            await Schedule("later", 3);
            await Schedule("equal", 2);
            Assert.True(scheduler.IsArmedFor(start.AddHours(2)));
            Assert.Equal(1, scheduler.CycleCount);
            await Schedule("earlier", 1);
            WaitForAlarm(1);
            Assert.Equal(2, scheduler.CycleCount);
            clock.Advance(TimeSpan.FromHours(1));
            WaitForAlarm(2);
            Assert.Equal("earlier", Assert.Single(delivered));
            clock.Advance(TimeSpan.FromHours(1));
            WaitForAlarm(3);
            Assert.Equal(new[] { "earlier", "equal", "original" }, delivered.Order(StringComparer.Ordinal));
            clock.Advance(TimeSpan.FromHours(1));
            Assert.True(SpinWait.SpinUntil(() => delivered.Count == 4, TimeSpan.FromSeconds(10)));
            Assert.Equal("later", delivered.Last());
            Assert.Equal(5, scheduler.CycleCount);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task MinHeapTimers_And_ZeroPollReminderScheduler_WorkWithVirtualTime_And_SurviveJsonDirRestart()
    {
        // 1. Virtual TimeProvider test: 24h reminder + 4h repeating timer advance instantaneously with ZERO busy polling!
        const string longHorizonSpec = """
            org LongHorizonOrg version "1.0.0"
              msg Arm(id: Id)
              msg ArmEarly(id: Id)
              msg Disarm(id: Id)
              actor Watch[id: Id] {
                state {
                  pings: Int = 0
                  breaches: Int = 0
                }
                on a: Arm from Gateway {
                  timer heartbeat after 4h every 4h
                  reminder sla_24h after 24h
                }
                on ae: ArmEarly from Gateway {
                  reminder sla_24h after 1h
                }
                on timer heartbeat {
                  pings = pings + 1
                }
                on reminder sla_24h {
                  breaches = breaches + 1
                }
                on d: Disarm from Gateway {
                  cancel timer heartbeat
                  cancel reminder sla_24h
                }
              }
              verify V {
                bounds { Id: {"H1"} max_mailboxes: 4 max_agent_steps: 0 }
                input Gateway: Arm -> Watch
                invariant NonNeg: forall w in Watch: w.pings >= 0 && w.breaches >= 0
              }
            """;

        var spec = AorgParser.Parse(longHorizonSpec);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed);
        var bundle = OrgBundle.Build(spec, longHorizonSpec, new ProofAttestation("dev_bfs", true, rep.ExploredStates, rep.TransitionsExplored, ["NonNeg"], "test"));

        var fakeTime = new ManualTimeProvider();
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using (var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [], new AutoRespondRoleTaskHandler(), timeProvider: fakeTime))
        {
            await engine.SubmitExternalAsync("H1", "Gateway", "Watch", "Arm", new Dictionary<string, object?> { ["id"] = "H1" }, "e-arm");
            Assert.Equal(1, engine.Timers.ActiveCount);

            // Advance 4h -> heartbeat fires once; 24h reminder has NOT fired yet
            await Task.Delay(30); // let ReminderScheduler sleep on 24h timer
            fakeTime.Advance(TimeSpan.FromHours(4));
            await WaitUntilAsync(() => Convert.ToInt32(engine.GetActorState("Watch", "H1")!["pings"]) == 1);
            Assert.Equal(0, Convert.ToInt32(engine.GetActorState("Watch", "H1")!["breaches"]));

            // Advance another 4h -> heartbeat fires twice (drift-free repeating!)
            fakeTime.Advance(TimeSpan.FromHours(4));
            await WaitUntilAsync(() => Convert.ToInt32(engine.GetActorState("Watch", "H1")!["pings"]) == 2);

            // Schedule an earlier 1h reminder on H2 while scheduler is sleeping for remaining 16h -> wakeup re-arms!
            await engine.SubmitExternalAsync("H2", "Gateway", "Watch", "ArmEarly", new Dictionary<string, object?> { ["id"] = "H2" }, "e-arm2");
            await Task.Delay(30);
            fakeTime.Advance(TimeSpan.FromHours(1));
            await WaitUntilAsync(() => Convert.ToInt32(engine.GetActorState("Watch", "H2")!["breaches"]) == 1);

            // Advance remaining 15h -> H1's 24h reminder fires!
            fakeTime.Advance(TimeSpan.FromHours(15));
            await WaitUntilAsync(() => Convert.ToInt32(engine.GetActorState("Watch", "H1")!["breaches"]) == 1);

            // Proves ZERO fixed-interval busy polling: fewer than 10 total wake cycles across 24 virtual hours!
            Assert.True(engine.ReminderDispatcher!.CycleCount <= 10, $"Expected <= 10 reminder cycles, got {engine.ReminderDispatcher.CycleCount}");

            // Cancel timer -> ActiveCount drops to 0 cleanly
            await engine.SubmitExternalAsync("H1", "Gateway", "Watch", "Disarm", new Dictionary<string, object?> { ["id"] = "H1" }, "e-disarm");
            Assert.Equal(0, engine.Timers.ActiveCount);
        }

        // 2. JsonDirReminderStore E2E crash/restart durability: schedule on engine #1, dispose BEFORE due, boot engine #2 -> auto-fires!
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-jdir-rem-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            const string shortRemSpec = """
                org RestartRemOrg version "1.0.0"
                  msg Start(id: Id)
                  actor Watch[id: Id] {
                    state { fired: Int = 0 }
                    on s: Start from Gateway { reminder wake after 3s }
                    on reminder wake { fired = fired + 1 }
                  }
                  verify V {
                    bounds { Id: {"R1"} max_mailboxes: 3 max_agent_steps: 0 }
                    input Gateway: Start -> Watch
                    invariant NonNeg: forall w in Watch: w.fired >= 0
                  }
                """;
            var s2 = AorgParser.Parse(shortRemSpec);
            var r2 = OrgModelChecker.Verify(s2, s2.Verifications[0]);
            var b2 = OrgBundle.Build(s2, shortRemSpec, new ProofAttestation("dev_bfs", true, r2.ExploredStates, r2.TransitionsExplored, ["NonNeg"], "test"));
            var dirCfg = new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(),
                BaseDirectory: tmpDir,
                ActorBinding: new ActorStoreBindingEntry("json_dir", "actors"));

            // Engine #1 schedules reminder and shuts down before the 3s deadline.
            await using (var eng1 = new OrgFabricEngine(b2, ProofPolicy.DevBfs, dirCfg, [], new AutoRespondRoleTaskHandler()))
            {
                await eng1.SubmitExternalAsync("R1", "Gateway", "Watch", "Start", new Dictionary<string, object?> { ["id"] = "R1" }, "e-r1");
                Assert.Single(await eng1.Reminders.ListActiveAsync());
            }

            // Engine #2 boots fresh from disk — must pick up the persisted JsonDirReminderStore row and auto-fire!
            await using (var eng2 = new OrgFabricEngine(b2, ProofPolicy.DevBfs, dirCfg, [], new AutoRespondRoleTaskHandler()))
            {
                await WaitUntilAsync(() =>
                {
                    var st = eng2.GetActorState("Watch", "R1");
                    return st is not null && Convert.ToInt32(st["fired"]) == 1;
                }, timeoutMs: 8000);
                // The scheduler removes a reminder only after its turn has run, so a crash in between redelivers it.
                for (var end = DateTime.UtcNow.AddSeconds(5); (await eng2.Reminders.ListActiveAsync()).Count > 0 && DateTime.UtcNow < end;)
                    await Task.Delay(25);
                Assert.Empty(await eng2.Reminders.ListActiveAsync());
            }

            // 3. JsonDirReminderStore filename collision regression: org-a::Watch/K:1 vs org-a__Watch/K_1 stay isolated!
            var jStore = new JsonDirReminderStore(Path.Combine(tmpDir, "coll-rem"));
            await jStore.ScheduleAsync("org-a::Watch", "K:1", "r1", "C1", TimeSpan.FromMinutes(1));
            await jStore.ScheduleAsync("org-a__Watch", "K_1", "r1", "C2", TimeSpan.FromMinutes(1));
            Assert.Equal(2, (await jStore.ListActiveAsync()).Count);

            // 4. Clock-skew guard regression: PeekNextDueAsync < UtcNow while ClaimDueAsync returns 0 must NOT tight-spin!
            var skewedStore = new SkewedReminderStore();
            await using (var sched = new ReminderScheduler(skewedStore, (_, _) => Task.CompletedTask))
            {
                await Task.Delay(120);
                // With 25ms backoff, 120ms yields <= 10 cycles (without the guard it would spin >10,000 cycles!)
                Assert.True(sched.CycleCount <= 15, $"Clock-skew spin detected: {sched.CycleCount} cycles in 120ms!");
            }

            // 5. JsonDirReminderStore cross-runtime schema parity: reads snake_case + numeric epoch files written by older/Python tools
            var interopDir = Path.Combine(tmpDir, "interop-rem");
            Directory.CreateDirectory(interopDir);
            var pastEpoch = DateTimeOffset.UtcNow.AddSeconds(-2).ToUnixTimeMilliseconds() / 1000.0;
            File.WriteAllText(Path.Combine(interopDir, "legacy.reminder.json"),
                $$"""{"actor_name":"Watch","key":"K9","reminder_name":"r_py","correlation_id":"C9","schedule_id":"ab12","next_due_at":{{pastEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"period_sec":null,"tick_seq":0}""");
            var interopStore = new JsonDirReminderStore(interopDir);
            var claimed = await interopStore.ClaimDueAsync();
            var tick = Assert.Single(claimed);
            Assert.Equal("Watch", tick.ActorName);
            Assert.Equal("K9", tick.Key);
            Assert.Equal("ab12", tick.ScheduleId);
            await interopStore.CompleteAsync(tick);
            Assert.Empty(await interopStore.ListActiveAsync());

            // 6. Graceful shutdown drain regression: DisposeAsync must finish dispatching all already-claimed ticks!
            var drainStore = new InMemoryReminderStore();
            await drainStore.ScheduleAsync("Watch", "D1", "r1", "C1", TimeSpan.Zero);
            await drainStore.ScheduleAsync("Watch", "D2", "r1", "C2", TimeSpan.Zero);
            await drainStore.ScheduleAsync("Watch", "D3", "r1", "C3", TimeSpan.Zero);
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int dispatched = 0;
            var drainSched = new ReminderScheduler(drainStore, async (_, _) =>
            {
                firstStarted.TrySetResult();
                await Task.Delay(30);
                Interlocked.Increment(ref dispatched);
            });
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await drainSched.DisposeAsync();
            Assert.Equal(3, dispatched);

            // 7. Postgres URI normalization regression: postgresql:// URI accepted alongside Host=...
            var normalized = AutoOrg.Persistence.Postgres.PostgresPersistence.NormalizeConnectionString("postgresql://aorg:secret@127.0.0.1:5439/aorgdb");
            Assert.Contains("Host=127.0.0.1", normalized, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Port=5439", normalized, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Database=aorgdb", normalized, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private sealed class SkewedReminderStore : IReminderStore
    {
        public TimeSpan SafetyReconcileInterval => Timeout.InfiniteTimeSpan;
        public Task ScheduleAsync(string a, string k, string r, string c, TimeSpan after, TimeSpan? every = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task CancelAsync(string a, string k, string r, CancellationToken ct = default) => Task.CompletedTask;
        public Task<DateTimeOffset?> PeekNextDueAsync(string? actorPrefix = null, CancellationToken ct = default) => Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow.AddSeconds(-1));
        public Task<IReadOnlyList<DueReminderTick>> ClaimDueAsync(string? actorPrefix = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DueReminderTick>>([]);
        public Task<IReadOnlyList<ScheduledReminderInfo>> ListActiveAsync(string? actorPrefix = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ScheduledReminderInfo>>([]);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(25);
        }
        Assert.True(predicate(), $"Condition was not met within {timeoutMs}ms.");
    }
}
