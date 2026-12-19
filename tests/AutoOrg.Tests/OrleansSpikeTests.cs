using System.Collections.Concurrent;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using AutoOrg.Verify;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Hosting;

namespace AutoOrg.Tests;

[Trait("Category", "OrleansCertification")]
public class OrleansSpikeTests
{
    private sealed class FaultInjectingEffectHost : IOrleansEffectHost
    {
        public bool FailIrreversibleCalls { get; set; }
        public int FailedIrreversibleAttempts => Volatile.Read(ref _failedIrreversibleAttempts);
        private int _failedIrreversibleAttempts;
        public ConcurrentBag<(string Tool, string Op, string IdemKey)> DispatchedIrreversible { get; } = [];
        public ConcurrentBag<(string Role, string Outcome)> SlaTimeouts { get; } = [];
        public ConcurrentDictionary<string, string> ApprovalHashes { get; } = new();

        public Task<object?> ExecutePreCommitAsync(string correlationId, string actorName, PreCommitEffect effect, CancellationToken ct = default)
            => Task.FromResult<object?>(new Dictionary<string, object?> { ["status"] = "Ok", ["prompt_injection"] = 0.01 });

        public Task DispatchOutboxItemAsync(string correlationId, string actorName, string entityKey, PendingOutboxItemDto item, CancellationToken ct = default)
        {
            if (item.Kind == "assign_role_task") ApprovalHashes[entityKey] = item.OpOrMsgType.Split('|', 2) is [_, var bh] ? bh : item.OpOrMsgType;
            if (item.Kind == "irreversible_tool")
            {
                if (FailIrreversibleCalls)
                {
                    Interlocked.Increment(ref _failedIrreversibleAttempts);
                    throw new IOException("SIMULATED_CRASH_BETWEEN_COMMIT_AND_OUTBOX");
                }
                DispatchedIrreversible.Add((item.TargetOrTool, item.OpOrMsgType, item.IdempotencyKey));
            }
            return Task.CompletedTask;
        }

        public Task RecordSlaEscalationAsync(string correlationId, string actorName, string entityKey, string roleName, string outcome, CancellationToken ct = default)
        {
            SlaTimeouts.Add((roleName, outcome));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task GenericOrgActorGrain_SurvivesCrashBetweenCommitAndOutbox_AndExecutesSlaReminder()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var deskSrc = File.ReadAllText(Path.Combine(repoRoot, "examples", "SimpleSupportDesk", "desk.aorg"));
        var spec = AorgParser.Parse(deskSrc);
        var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        var bundle = OrgBundle.Build(spec, deskSrc, new ProofAttestation("dev_bfs", proof.Passed, proof.ExploredStates, proof.TransitionsExplored, ["HighRefundRequiresManager"], "test"));

        var effectHost = new FaultInjectingEffectHost { FailIrreversibleCalls = true };

        using var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo =>
            {
                silo.UseLocalhostClustering(siloPort: 11121, gatewayPort: 30021)
                    .AddMemoryGrainStorage("AutoOrgStore")
                    .UseInMemoryReminderService();
            })
            .ConfigureServices(services =>
            {
                services.AddSingleton(bundle);
                services.AddSingleton<IOrleansEffectHost>(effectHost);
            })
            .Build();

        await host.StartAsync();
        try
        {
            var grainFactory = host.Services.GetRequiredService<IGrainFactory>();

            // 1. CRASH-BETWEEN-COMMIT-AND-OUTBOX TEST on `RefundGateActor::T-CRASH`
            var grain1 = grainFactory.GetGrain<IOrgActorGrain>("RefundGateActor::T-CRASH");
            var envPay40 = new OrleansEnvelopeDto
            {
                EnvelopeId = "env-crash-1",
                CorrelationId = "T-CRASH",
                Sender = "SupportAgent",
                Target = "RefundGateActor",
                MsgType = "DraftResolution",
                PayloadJson = new Dictionary<string, string>
                {
                    ["ticket_id"] = JsonSerializer.Serialize("T-CRASH"),
                    ["reply"] = JsonSerializer.Serialize("Refunding $40"),
                    ["refund_usd"] = JsonSerializer.Serialize(40)
                }
            };

            // First call commits actor state durably, then the background outbox flush crashes before PaymentApi runs!
            effectHost.FailIrreversibleCalls = true;
            var firstStatus = await grain1.ReceiveEnvelopeAsync(envPay40);
            Assert.Equal("Committed", firstStatus);
            await EventuallyAsync(() => Task.FromResult(effectHost.FailedIrreversibleAttempts >= 1), "first outbox flush to fail");
            Assert.Empty(effectHost.DispatchedIrreversible);

            // Inspect persisted grain state: `paid` is already committed AND `PendingOutbox` survived!
            var afterCrash = await grain1.InspectStateAsync();
            Assert.Equal("true", afterCrash.FieldsJson["paid"]);
            Assert.Contains("env-crash-1", afterCrash.ProcessedEnvelopeIds);
            Assert.NotEmpty(afterCrash.PendingOutbox);

            // Downstream recovers; redelivering the SAME envelope deduplicates state mutation AND flushes the survived Outbox exactly once!
            effectHost.FailIrreversibleCalls = false;
            var redeliveryStatus = await grain1.ReceiveEnvelopeAsync(envPay40);
            Assert.Equal("DuplicateIgnored", redeliveryStatus);
            await EventuallyAsync(async () =>
            {
                var st = await grain1.InspectStateAsync();
                return st.PendingOutbox.Count == 0 && effectHost.DispatchedIrreversible.Count == 1;
            }, "survived outbox to drain exactly once");
            var payout = Assert.Single(effectHost.DispatchedIrreversible);
            Assert.Equal("PaymentApi", payout.Tool);
            Assert.Equal("SimpleSupportDesk:RefundGateActor:T-CRASH:env-crash-1:1", payout.IdemKey);

            // PendingOutbox is now completely drained
            var afterRecovery = await grain1.InspectStateAsync();
            Assert.Empty(afterRecovery.PendingOutbox);

            // 2. REAL ORLEANS REMINDER SLA `on_timeout` TEST on `RefundGateActor::T-SLA` ($250 -> Manager)
            var grain2 = grainFactory.GetGrain<IOrgActorGrain>("RefundGateActor::T-SLA");
            var envPay250 = new OrleansEnvelopeDto
            {
                EnvelopeId = "env-sla-1",
                CorrelationId = "T-SLA",
                Sender = "SupportAgent",
                Target = "RefundGateActor",
                MsgType = "DraftResolution",
                PayloadJson = new Dictionary<string, string>
                {
                    ["ticket_id"] = JsonSerializer.Serialize("T-SLA"),
                    ["reply"] = JsonSerializer.Serialize("Needs Manager"),
                    ["refund_usd"] = JsonSerializer.Serialize(250)
                }
            };

            var status2 = await grain2.ReceiveEnvelopeAsync(envPay250);
            Assert.Equal("Committed", status2);
            await EventuallyAsync(() => Task.FromResult(effectHost.ApprovalHashes.ContainsKey("T-SLA")), "the SLA approval request");
            var expiredHash = effectHost.ApprovalHashes["T-SLA"];

            // Fire the registered Orleans Reminder (simulating 4h SLA expiry with unresponsive Manager!)
            await grain2.TriggerReminderForTestAsync($"sla:Manager:ApproveRefund:T-SLA:{expiredHash}");
            var slaEvent = Assert.Single(effectHost.SlaTimeouts);
            Assert.Equal(("Manager", "sla_expired"), slaEvent);

            // Duplicate reminder tick after timeout must be idempotent (no second escalation)
            await grain2.TriggerReminderForTestAsync($"sla:Manager:ApproveRefund:T-SLA:{expiredHash}");
            Assert.Single(effectHost.SlaTimeouts);

            // Late Manager response after SLA timeout MUST be rejected (mutual exclusion!)
            var lateApproval = new OrleansEnvelopeDto
            {
                EnvelopeId = "env-late-appr",
                CorrelationId = "T-SLA",
                Sender = "Manager",
                Target = "RefundGateActor",
                MsgType = "ApproveRefund",
                PayloadJson = new Dictionary<string, string>
                {
                    ["ticket_id"] = JsonSerializer.Serialize("T-SLA"),
                    ["role"] = JsonSerializer.Serialize("Manager"),
                    ["principal"] = JsonSerializer.Serialize("role:Manager"),
                    ["hash"] = JsonSerializer.Serialize(expiredHash),
                    ["approved"] = JsonSerializer.Serialize(true),
                    ["reason"] = JsonSerializer.Serialize("")
                }
            };
            Assert.Equal("RoleTaskGateExpired", await grain2.ReceiveEnvelopeAsync(lateApproval));

            // Conversely: if ApproveRefund commits FIRST and silo crashes before UnregisterReminder,
            // a subsequent reminder tick MUST NOT fire SLA timeout escalation!
            var grain3 = grainFactory.GetGrain<IOrgActorGrain>("RefundGateActor::T-APPR");
            var envPayAppr = new OrleansEnvelopeDto
            {
                EnvelopeId = "env-appr-req",
                CorrelationId = "T-APPR",
                Sender = "SupportAgent",
                Target = "RefundGateActor",
                MsgType = "DraftResolution",
                PayloadJson = new Dictionary<string, string>
                {
                    ["ticket_id"] = JsonSerializer.Serialize("T-APPR"),
                    ["reply"] = JsonSerializer.Serialize("Needs Manager"),
                    ["refund_usd"] = JsonSerializer.Serialize(250)
                }
            };
            Assert.Equal("Committed", await grain3.ReceiveEnvelopeAsync(envPayAppr));
            await EventuallyAsync(() => Task.FromResult(effectHost.ApprovalHashes.ContainsKey("T-APPR")), "the on-time approval request");
            var onTimeHash = effectHost.ApprovalHashes["T-APPR"];
            var onTimeApproval = new OrleansEnvelopeDto
            {
                EnvelopeId = "env-ontime-appr",
                CorrelationId = "T-APPR",
                Sender = "Manager",
                Target = "RefundGateActor",
                MsgType = "ApproveRefund",
                PayloadJson = new Dictionary<string, string>
                {
                    ["ticket_id"] = JsonSerializer.Serialize("T-APPR"),
                    ["role"] = JsonSerializer.Serialize("Manager"),
                    ["principal"] = JsonSerializer.Serialize("role:Manager"),
                    ["hash"] = JsonSerializer.Serialize(onTimeHash),
                    ["approved"] = JsonSerializer.Serialize(true),
                    ["reason"] = JsonSerializer.Serialize("")
                }
            };
            Assert.Equal("Committed", await grain3.ReceiveEnvelopeAsync(onTimeApproval));
            await grain3.TriggerReminderForTestAsync($"sla:Manager:ApproveRefund:T-APPR:{onTimeHash}");
            Assert.Single(effectHost.SlaTimeouts); // still only T-SLA, NOT T-APPR!

            var slaState = await grain2.InspectStateAsync();
            Assert.Contains("Manager:sla_expired", slaState.Escalations);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task Issue1_OrgActorGrain_MigrateStateAsync_ParsesManifestJson_And_PersistsActiveBundle()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var v1Path = Path.Combine(repoRoot, "examples", "EnterpriseOrderFlow", "order-flow.aorg");
        var v2Path = Path.Combine(repoRoot, "examples", "EnterpriseOrderFlow", "order-flow-v2.aorg");

        var s1 = AorgParser.ParseFile(v1Path);
        var s2 = AorgParser.ParseFile(v2Path);
        var b1 = OrgBundle.Build(s1, await File.ReadAllTextAsync(v1Path), new ProofAttestation("dev_bfs", true, 10, 10, ["NonNegativeShipped"], "test"));
        var b2 = OrgBundle.Build(s2, await File.ReadAllTextAsync(v2Path), new ProofAttestation("dev_bfs", true, 10, 10, ["NonNegativeShipped"], "test"));

        var effectHost = new FaultInjectingEffectHost();
        using var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo =>
            {
                silo.UseLocalhostClustering(siloPort: 11122, gatewayPort: 30022)
                    .AddMemoryGrainStorage("AutoOrgStore")
                    .UseInMemoryReminderService();
            })
            .ConfigureServices(services =>
            {
                services.AddSingleton(b1);
                services.AddSingleton<IOrleansEffectHost>(effectHost);
            })
            .Build();

        await host.StartAsync();
        try
        {
            var grainFactory = host.Services.GetRequiredService<IGrainFactory>();
            var grain = grainFactory.GetGrain<IOrgActorGrain>("IntakeActor::ORD-ORL-1");

            var env = new OrleansEnvelopeDto
            {
                EnvelopeId = "env-orl-1",
                CorrelationId = "ORD-ORL-1",
                Sender = "Customer",
                Target = "IntakeActor",
                MsgType = "OrderSubmitted",
                PayloadJson = new Dictionary<string, string>
                {
                    ["order_id"] = JsonSerializer.Serialize("ORD-ORL-1"),
                    ["amount"] = JsonSerializer.Serialize(1500),
                    ["risk"] = JsonSerializer.Serialize(0.20)
                }
            };
            var outcome = await grain.ReceiveEnvelopeAsync(env);
            Assert.Equal("Committed", outcome);

            // Migrate using standard `ToManifestJson()` (previously threw NullReferenceException!)
            bool migrated = await grain.MigrateStateAsync(b2.ToManifestJson(), ProofPolicy.DevBfs);
            Assert.True(migrated);

            var inspected = await grain.InspectStateAsync();
            Assert.Equal("1500", inspected.FieldsJson["settled_amount"]);
            Assert.Equal("\"Express\"", inspected.FieldsJson["fulfillment_tier"]);
            Assert.False(inspected.FieldsJson.ContainsKey("legacy_checked"));
            Assert.False(string.IsNullOrWhiteSpace(inspected.ActiveBundleJson));
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private sealed class RoutingEffectHost(OrgBundle bundle, IGrainFactory grains) : IOrleansEffectHost
    {
        private readonly Dictionary<string, ActorDecl> _actors = bundle.Spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        public bool FailAllOutbox { get; set; }
        public bool FailIrreversibleTools { get; set; }
        public ConcurrentBag<(string Kind, string Target, string Op)> Dispatched { get; } = [];

        public Task<object?> ExecutePreCommitAsync(string correlationId, string actorName, PreCommitEffect effect, CancellationToken ct = default)
            => Task.FromResult<object?>(null);

        public async Task DispatchOutboxItemAsync(string correlationId, string actorName, string entityKey, PendingOutboxItemDto item, CancellationToken ct = default)
        {
            if (FailAllOutbox || (FailIrreversibleTools && item.Kind == "irreversible_tool"))
                throw new IOException("SIMULATED_OUTBOX_FAILURE");

            if (item.Kind == "emit" && _actors.TryGetValue(item.TargetOrTool, out var targetActor))
            {
                var targetKey = targetActor.KeyBy is not null && item.ArgsJson.TryGetValue(targetActor.KeyBy.Name, out var kj)
                    ? OrgValueTypes.FromJson(kj, null)?.ToString() ?? "__singleton__"
                    : "__singleton__";
                await OrleansOrgRouter.DeliverAsync(grains, targetActor, targetKey, new OrleansEnvelopeDto
                {
                    EnvelopeId = string.IsNullOrWhiteSpace(item.IdempotencyKey) ? $"em_{Guid.NewGuid():N}"[..16] : item.IdempotencyKey,
                    CorrelationId = correlationId,
                    Sender = actorName,
                    Target = item.TargetOrTool,
                    MsgType = item.OpOrMsgType,
                    PayloadJson = new Dictionary<string, string>(item.ArgsJson, StringComparer.Ordinal),
                    InboxRootEnvelopeId = item.InboxRootEnvelopeId
                });
            }
            Dispatched.Add((item.Kind, item.TargetOrTool, item.OpOrMsgType));
        }

        public Task RecordSlaEscalationAsync(string correlationId, string actorName, string entityKey, string roleName, string outcome, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private static int GetFreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task EventuallyAsync(Func<Task<bool>> predicate, string what, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await predicate()) return;
            await Task.Delay(30);
        }
        Assert.True(await predicate(), $"Timed out waiting for {what}.");
    }

    [Fact]
    public async Task Issue48_G4_ActorSelfEmitAndMutualCycle_CompleteWellWithinResponseTimeout()
    {
        const string cycleSrc = """
            org CycleOrg version "1.0.0" {
              msg SelfKick(id: Id)
              msg SelfNext(id: Id)
              msg CycleStart(id: Id)
              msg Ping(id: Id)
              msg Pong(id: Id)

              actor LoopA keyed_by(id: Id) {
                state {
                  self_count: Int = 0
                  cycle_count: Int = 0
                }
                on s: SelfKick from Client {
                  self_count = self_count + 1
                  emit SelfNext(s.id) -> LoopA
                }
                on n: SelfNext from LoopA {
                  self_count = self_count + 1
                }
                on c: CycleStart from Client {
                  cycle_count = cycle_count + 1
                  emit Ping(c.id) -> LoopB
                }
                on p: Pong from LoopB {
                  cycle_count = cycle_count + 1
                }
              }

              actor LoopB keyed_by(id: Id) {
                state {
                  ping_count: Int = 0
                }
                on p: Ping from LoopA {
                  ping_count = ping_count + 1
                  emit Pong(p.id) -> LoopA
                }
              }
            }
            """;

        var spec = AorgParser.Parse(cycleSrc);
        var bundle = OrgBundle.Build(spec, cycleSrc, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        RoutingEffectHost? effectHost = null;

        using var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo =>
            {
                silo.UseLocalhostClustering(siloPort: GetFreePort(), gatewayPort: GetFreePort())
                    .AddMemoryGrainStorage("AutoOrgStore")
                    .UseInMemoryReminderService()
                    .Configure<Orleans.Configuration.SiloMessagingOptions>(o => o.ResponseTimeout = TimeSpan.FromSeconds(3))
                    .Configure<Orleans.Configuration.ClientMessagingOptions>(o => o.ResponseTimeout = TimeSpan.FromSeconds(3));
            })
            .ConfigureServices(services =>
            {
                services.AddSingleton(bundle);
                services.AddSingleton<IOrleansEffectHost>(sp => effectHost = new RoutingEffectHost(bundle, sp.GetRequiredService<IGrainFactory>()));
            })
            .Build();

        await host.StartAsync();
        try
        {
            var grains = host.Services.GetRequiredService<IGrainFactory>();
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // 1. A -> A self-emit
            var loopA1 = grains.GetGrain<IOrgActorGrain>("LoopA::S1");
            var selfOutcome = await loopA1.ReceiveEnvelopeAsync(new OrleansEnvelopeDto
            {
                EnvelopeId = "self-1",
                CorrelationId = "S1",
                Sender = "Client",
                Target = "LoopA",
                MsgType = "SelfKick",
                PayloadJson = new Dictionary<string, string> { ["id"] = JsonSerializer.Serialize("S1") }
            });
            Assert.Equal("Committed", selfOutcome);

            await EventuallyAsync(async () =>
            {
                var st = await loopA1.InspectStateAsync();
                return st.FieldsJson.TryGetValue("self_count", out var c) && c == "2" && st.PendingOutbox.Count == 0;
            }, "A->A self-emit to complete", timeoutMs: 2500);

            // 2. A -> B -> A mutual cycle
            var loopA2 = grains.GetGrain<IOrgActorGrain>("LoopA::C1");
            var loopB2 = grains.GetGrain<IOrgActorGrain>("LoopB::C1");
            var cycleOutcome = await loopA2.ReceiveEnvelopeAsync(new OrleansEnvelopeDto
            {
                EnvelopeId = "cycle-1",
                CorrelationId = "C1",
                Sender = "Client",
                Target = "LoopA",
                MsgType = "CycleStart",
                PayloadJson = new Dictionary<string, string> { ["id"] = JsonSerializer.Serialize("C1") }
            });
            Assert.Equal("Committed", cycleOutcome);

            await EventuallyAsync(async () =>
            {
                var stA = await loopA2.InspectStateAsync();
                var stB = await loopB2.InspectStateAsync();
                return stA.FieldsJson.TryGetValue("cycle_count", out var ca) && ca == "2"
                    && stB.FieldsJson.TryGetValue("ping_count", out var cb) && cb == "1"
                    && stA.PendingOutbox.Count == 0
                    && stB.PendingOutbox.Count == 0;
            }, "A->B->A cycle to complete", timeoutMs: 2500);

            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2.5), $"Cycles took {sw.Elapsed}, expected well within 3s ResponseTimeout.");
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task Issue48_G5_StrandedOutbox_IsDeliveredAfterCrashAndDeactivation_WithoutNewMessage()
    {
        const string outboxSrc = """
            org OutboxOrg version "1.0.0" {
              msg Kick(id: Id)
              msg Done(id: Id)

              actor Emitter keyed_by(id: Id) {
                state { kicked: Bool = false }
                on k: Kick from Client {
                  kicked = true
                  emit Done(k.id) -> External
                }
              }
            }
            """;

        var spec = AorgParser.Parse(outboxSrc);
        var bundle = OrgBundle.Build(spec, outboxSrc, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        RoutingEffectHost? effectHost = null;

        using var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo =>
            {
                silo.UseLocalhostClustering(siloPort: GetFreePort(), gatewayPort: GetFreePort())
                    .AddMemoryGrainStorage("AutoOrgStore")
                    .UseInMemoryReminderService();
            })
            .ConfigureServices(services =>
            {
                services.AddSingleton(bundle);
                services.AddSingleton<IOrleansEffectHost>(sp =>
                {
                    effectHost = new RoutingEffectHost(bundle, sp.GetRequiredService<IGrainFactory>()) { FailAllOutbox = true };
                    return effectHost;
                });
            })
            .Build();

        await host.StartAsync();
        try
        {
            var grains = host.Services.GetRequiredService<IGrainFactory>();
            var reminders = host.Services.GetRequiredService<Orleans.IReminderTable>();
            var mgmt = grains.GetGrain<Orleans.Runtime.IManagementGrain>(0);
            var grain = grains.GetGrain<IOrgActorGrain>("Emitter::G5");

            try
            {
                await grain.ReceiveEnvelopeAsync(new OrleansEnvelopeDto
                {
                    EnvelopeId = "g5-1",
                    CorrelationId = "G5",
                    Sender = "Client",
                    Target = "Emitter",
                    MsgType = "Kick",
                    PayloadJson = new Dictionary<string, string> { ["id"] = JsonSerializer.Serialize("G5") }
                });
            }
            catch (IOException)
            {
                // Pre-fix code throws synchronously during ReceiveEnvelopeAsync.
            }

            // Durable outbox item and its reminder must be persisted while outbox is failing.
            var beforeDeactivate = await grain.InspectStateAsync();
            Assert.Single(beforeDeactivate.PendingOutbox);
            var remRow = await reminders.ReadRow(grain.GetGrainId(), "aorg-outbox");
            Assert.NotNull(remRow);

            // Force deactivation of the grain (simulating idle eviction / silo crash).
            await EventuallyAsync(async () =>
            {
                await mgmt.ForceActivationCollection(TimeSpan.Zero);
                var stats = await mgmt.GetSimpleGrainStatistics();
                return stats.Where(s => s.GrainType.Contains(nameof(OrgActorGrain), StringComparison.Ordinal)).Sum(s => s.ActivationCount) == 0;
            }, "OrgActorGrain to deactivate");

            // Downstream recovers; wake the deactivated grain via its durable outbox reminder (no new message!).
            effectHost!.FailAllOutbox = false;
            await grain.AsReference<Orleans.IRemindable>().ReceiveReminder("aorg-outbox",
                new Orleans.Runtime.TickStatus(DateTime.UtcNow, TimeSpan.FromMinutes(1), DateTime.UtcNow));

            await EventuallyAsync(async () =>
            {
                var st = await grain.InspectStateAsync();
                return st.PendingOutbox.Count == 0 && effectHost.Dispatched.Any(d => d.Op == "Done");
            }, "stranded outbox to drain after deactivation without any new message");

            // Reminder must be unregistered once drained.
            await EventuallyAsync(async () => await reminders.ReadRow(grain.GetGrainId(), OrgActorGrainBase.OutboxPendingReminder) is null,
                "outbox pending reminder to unregister after drain");

            // Also verify OnActivateAsync flushes directly on activation (without a reminder tick or new message).
            effectHost.FailAllOutbox = true;
            var grain2 = grains.GetGrain<IOrgActorGrain>("Emitter::G5-ACT");
            Assert.Equal("Committed", await grain2.ReceiveEnvelopeAsync(new OrleansEnvelopeDto
            {
                EnvelopeId = "g5-2",
                CorrelationId = "G5-ACT",
                Sender = "Client",
                Target = "Emitter",
                MsgType = "Kick",
                PayloadJson = new Dictionary<string, string> { ["id"] = JsonSerializer.Serialize("G5-ACT") }
            }));
            Assert.Single((await grain2.InspectStateAsync()).PendingOutbox);

            await EventuallyAsync(async () =>
            {
                // A background retry can be active during the first collection request.
                await mgmt.ForceActivationCollection(TimeSpan.Zero);
                var stats = await mgmt.GetSimpleGrainStatistics();
                return stats.Where(s => s.GrainType.Contains(nameof(OrgActorGrain), StringComparison.Ordinal)).Sum(s => s.ActivationCount) == 0;
            }, "second OrgActorGrain to deactivate");

            effectHost.FailAllOutbox = false;
            _ = await grain2.InspectStateAsync(); // activates grain only; no new envelope!
            await EventuallyAsync(async () => (await grain2.InspectStateAsync()).PendingOutbox.Count == 0,
                "OnActivateAsync to drain pending outbox without any new message");
            await EventuallyAsync(async () => await reminders.ReadRow(grain2.GetGrainId(), OrgActorGrainBase.OutboxPendingReminder) is null,
                "second outbox pending reminder to unregister after OnActivateAsync drain");
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private static async Task WithRecoveryGrainAsync(
        Func<IOrgActorGrain, IGrainFactory, OrgFabricEngine, Task> test,
        Func<ExternalOutputEvent, CancellationToken, Task>? outputLog = null,
        Action<OrleansActorRecord>? beforeWrite = null)
    {
        const string source = """
            org Recovery version "1.0.0" {
              msg Work(id: Id)
              msg Unlock(id: Id)
              msg Lock(id: Id)
              msg Arm(id: Id)
              msg Forward(id: Id, destination: Id)
              msg Increment(id: Id, amount: Int)
              msg Charge(id: Id)
              msg Notify(id: Id)
              msg Publish(id: Id)
              msg Done(id: Id)
              role Owner { sla: 1h on_timeout -> expire }
              tool Ledger {
                effect: external_irreversible
                op charge(id: Id) -> Str
              }
              actor Producer keyed_by(id: Id) {
                on f: Forward from Client { emit Work(f.destination) -> Gate }
              }
              actor Gate keyed_by(id: Id) {
                state {
                  ready: Bool = false
                  hits: Int = 0
                }
                on w: Work from Client | Producer {
                  stash_until ready
                  hits = hits + 1
                }
                on u: Unlock from Client { ready = true }
                on c: Charge from Client {
                  ready = true
                  call Ledger.charge(c.id)
                  emit Done(c.id) -> External
                }
                on n: Notify from Client { escalate Owner reason "review" }
                on p: Publish from Client { emit Done(p.id) -> External }
                on l: Lock from Client { ready = false }
                on i: Increment from Client {
                  ready = true
                  hits = i.amount + 1
                }
                on a: Arm from Client { schedule_timer pulse after 80ms }
                on timer pulse { hits = hits + 1 }
              }
            }
            """;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source);
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified,
            new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()),
            [], new AutoRespondRoleTaskHandler());
        using var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo => silo.UseLocalhostClustering(siloPort: GetFreePort(), gatewayPort: GetFreePort())
                .AddMemoryGrainStorage("RecoveryStore")
                .UseInMemoryReminderService())
            .ConfigureServices(services =>
            {
                services.AddSingleton(bundle);
                services.AddKeyedSingleton<Orleans.Storage.IGrainStorage>("AutoOrgStore", (sp, _) =>
                    new InterceptingGrainStorage(sp.GetRequiredKeyedService<Orleans.Storage.IGrainStorage>("RecoveryStore"))
                    {
                        OnBeforeWrite = (_, _, state) =>
                        {
                            if (state is OrleansActorRecord actor) beforeWrite?.Invoke(actor);
                            return Task.CompletedTask;
                        }
                    });
                services.AddSingleton<IOrleansEffectHost>(sp => new DeclarativeOrleansEffectHost(
                    bundle, sp.GetRequiredService<IGrainFactory>(), [], null, new ScopedMemoryBroker(bundle.Spec),
                    agentEngine: engine, outputLog: outputLog));
            })
            .Build();
        await host.StartAsync();
        try
        {
            var grains = host.Services.GetRequiredService<IGrainFactory>();
            await test(grains.GetGrain<IOrgActorGrain>("Gate::k"), grains, engine);
        }
        finally { await host.StopAsync(); }
    }

    private static OrleansEnvelopeDto Input(string type, string id) => new()
    {
        EnvelopeId = id, CorrelationId = id, InboxRootEnvelopeId = id, Sender = "Client",
        Target = "Gate", MsgType = type, PayloadJson = new() { ["id"] = "\"k\"" }
    };

    private static Task DeactivateAsync(IGrainFactory grains)
    {
        var mgmt = grains.GetGrain<Orleans.Runtime.IManagementGrain>(0);
        return EventuallyAsync(async () =>
        {
            await mgmt.ForceActivationCollection(TimeSpan.Zero);
            return !(await mgmt.GetSimpleGrainStatistics()).Any(s =>
                s.GrainType.Contains(nameof(OrgActorGrain), StringComparison.Ordinal) && s.ActivationCount > 0);
        }, "grain deactivation");
    }

    [Fact]
    public Task Replay_InvalidStoredIntDoesNotBlockUnlock() => WithRecoveryGrainAsync(async (grain, _, _) =>
    {
        Assert.Equal("Stashed", await grain.ReceiveEnvelopeAsync(Input("Work", "work")));
        await grain.CommitEnvelopeAsync(Input("Unlock", "unlock"));
        var state = await grain.InspectStateAsync();
        Assert.Equal("true", state.FieldsJson["ready"]);
        Assert.Contains("unlock", state.ProcessedEnvelopeIds);
        Assert.Equal("work", Assert.Single(state.PendingOutbox).ReplayEnvelope?.EnvelopeId);
        await Assert.ThrowsAsync<OrgValueTypeException>(() => grain.FlushAndReplayAsync([]));
        state = await grain.InspectStateAsync();
        Assert.DoesNotContain("work", state.ProcessedEnvelopeIds);
        Assert.Contains("32-bit", Assert.Single(state.PendingOutbox.Concat(state.DeadOutbox)).LastError);
    }, beforeWrite: state =>
    {
        foreach (var envelope in state.StashedEnvelopes)
        {
            envelope.MsgType = "Increment";
            envelope.PayloadJson["amount"] = "3000000000";
        }
    });

    [Fact]
    public Task Replay_SurvivesLostHandoffAndReactivation() => WithRecoveryGrainAsync(async (grain, grains, _) =>
    {
        Assert.Equal("Stashed", await grain.ReceiveEnvelopeAsync(Input("Work", "work")));
        var handoff = await grain.CommitEnvelopeAsync(Input("Unlock", "unlock"));
        var committed = await grain.InspectStateAsync();
        Assert.Empty(committed.StashedEnvelopes);
        Assert.Equal("work", Assert.Single(committed.PendingOutbox).ReplayEnvelope?.InboxRootEnvelopeId);
        await DeactivateAsync(grains);
        await EventuallyAsync(async () =>
        {
            var state = await grain.InspectStateAsync();
            return state.ProcessedEnvelopeIds.Contains("work") && state.PendingOutbox.Count == 0;
        }, "replay recovered on activation without resubmission");
        await grain.FlushAndReplayAsync(handoff.UnstashedToReplay);
        Assert.Equal("1", (await grain.InspectStateAsync()).FieldsJson["hits"]);
    });

    [Fact]
    public Task Replay_RestashesOnceWhenHandoffIsRetried() => WithRecoveryGrainAsync(async (grain, _, _) =>
    {
        await grain.ReceiveEnvelopeAsync(Input("Work", "work"));
        var handoff = await grain.CommitEnvelopeAsync(Input("Lock", "lock"));
        await grain.FlushAndReplayAsync(handoff.UnstashedToReplay);
        await grain.FlushAndReplayAsync(handoff.UnstashedToReplay);
        var state = await grain.InspectStateAsync();
        Assert.Empty(state.PendingOutbox);
        Assert.Equal("work", Assert.Single(state.StashedEnvelopes).EnvelopeId);
    });

    [Fact]
    public Task Timer_RescheduledAfterReactivation_IsNotADuplicate() => WithRecoveryGrainAsync(async (grain, grains, _) =>
    {
        await grain.ReceiveEnvelopeAsync(Input("Arm", "arm-1"));
        await EventuallyAsync(async () => (await grain.InspectStateAsync()).FieldsJson["hits"] == "1", "first timer tick");
        await DeactivateAsync(grains);
        await grain.ReceiveEnvelopeAsync(Input("Arm", "arm-2"));
        await EventuallyAsync(async () => (await grain.InspectStateAsync()).FieldsJson["hits"] == "2", "fresh timer tick after reactivation");
    });

    [Fact]
    public Task InvalidIntAndOverflow_RejectBeforeCommit() => WithRecoveryGrainAsync(async (grain, _, _) =>
    {
        await grain.ReceiveEnvelopeAsync(Input("Lock", "lock"));
        var input = Input("Increment", "increment");
        foreach (long amount in new[] { (long)int.MinValue - 1, (long)int.MaxValue + 1 })
        {
            input.PayloadJson["amount"] = JsonSerializer.Serialize(amount);
            await Assert.ThrowsAsync<OrgValueTypeException>(() => grain.ReceiveEnvelopeAsync(input));
        }
        input.PayloadJson["amount"] = JsonSerializer.Serialize(int.MaxValue);
        var failure = await Assert.ThrowsAsync<OrgSecurityViolationException>(() => grain.ReceiveEnvelopeAsync(input));
        Assert.Contains("EVAL_ERROR", failure.Message);
        var state = await grain.InspectStateAsync();
        Assert.Equal("false", state.FieldsJson["ready"]);
        Assert.DoesNotContain("increment", state.ProcessedEnvelopeIds);
        Assert.Empty(state.PendingOutbox);
    });

    [Fact]
    public Task FanIn_DistinguishesSourceKeysWithTheSameLocalInputId() => WithRecoveryGrainAsync(async (grain, grains, _) =>
    {
        await grain.ReceiveEnvelopeAsync(Input("Unlock", "unlock"));
        foreach (var key in new[] { "a", "b" })
        {
            var producer = grains.GetGrain<IOrgActorGrain>($"Producer::{key}");
            var forward = Input("Forward", "first");
            forward.Target = "Producer";
            forward.PayloadJson = new() { ["id"] = JsonSerializer.Serialize(key), ["destination"] = "\"k\"" };
            await producer.ReceiveEnvelopeAsync(forward);
            await producer.FlushPendingOutboxAsync();
        }
        Assert.Equal("2", (await grain.InspectStateAsync()).FieldsJson["hits"]);
    });

    private static Task DrainFailingOutboxAsync<TException>(IOrgActorGrain grain) where TException : Exception
        => EventuallyAsync(async () =>
        {
            // Background retries count toward the same limit as these foreground flushes.
            try { await grain.FlushPendingOutboxAsync(); }
            catch (TException) { return false; }
            return (await grain.InspectStateAsync()).PendingOutbox.Count == 0;
        }, "failed outbox to reach the dead-letter threshold");

    [Fact]
    public Task Replay_DeadLettersWithFailedReleasingTurn() => WithRecoveryGrainAsync(async (grain, _, _) =>
    {
        Assert.Equal("Stashed", await grain.ReceiveEnvelopeAsync(Input("Work", "work")));
        await grain.CommitEnvelopeAsync(Input("Charge", "charge"));
        // No Ledger binding: the production effect host fails every attempt.
        await DrainFailingOutboxAsync<OrgConfigurationException>(grain);
        var state = await grain.InspectStateAsync();
        Assert.Equal("0", state.FieldsJson["hits"]);
        Assert.DoesNotContain("work", state.ProcessedEnvelopeIds);
        Assert.Empty(state.PendingOutbox);
        var failed = Assert.Single(state.DeadOutbox, item => item.Kind == "irreversible_tool");
        Assert.Equal(8, failed.Attempts);
        Assert.Contains("Ledger", failed.LastError);
        var replay = Assert.Single(state.DeadOutbox, item => item.Kind == "stash_replay");
        Assert.Equal("charge", replay.TurnEnvelopeId);
        Assert.Equal("work", replay.InboxRootEnvelopeId);
        Assert.Equal("work", replay.ReplayEnvelope?.EnvelopeId);
    });

    [Fact]
    public Task ExplicitEscalation_IsRecordedBeforeAcknowledgement() => WithRecoveryGrainAsync(async (grain, _, engine) =>
    {
        await grain.CommitEnvelopeAsync(Input("Notify", "notify"));
        await grain.FlushPendingOutboxAsync();
        Assert.Contains("Owner:k:review", engine.Escalations);
        Assert.Contains(engine.FlightLog, e => e.CorrelationId == "notify" && e.EventKind == "ESCALATED" && e.Detail == "review");
        var state = await grain.InspectStateAsync();
        Assert.Contains("Owner:k:review", state.Escalations);
        Assert.Empty(state.PendingOutbox);
    });

    [Fact]
    public async Task IngressAndRecovery_ShareOneDrainWithoutBlockingCommits()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int deliveries = 0;
        await WithRecoveryGrainAsync(async (grain, grains, engine) =>
        {
            var executor = new OrleansIngressExecutor(grains, engine, "silo");
            var entry = new InboxEntry(engine.ActiveBundle.Spec.Name,
                new OrgEnvelope("publish", "corr", "Client", "Gate", "Publish", new Dictionary<string, object?> { ["id"] = "k" }),
                "gate-k", 0, new InboxAdmissionInfo(DateTimeOffset.UtcNow, "silo", "body"), "receipt");
            var handoff = await executor.ExecuteAsync(entry, CancellationToken.None);
            var flush = handoff.DeferredFlush!(CancellationToken.None);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var recovery = grain.FlushPendingOutboxAsync();
            try
            {
                var later = await grain.CommitEnvelopeAsync(Input("Lock", "lock")).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("Committed", later.Outcome);
                Assert.False(later.HasPendingWork);
            }
            finally { release.TrySetResult(); }
            await Task.WhenAll(flush, recovery).WaitAsync(TimeSpan.FromSeconds(5));
            await handoff.DeferredFlush(CancellationToken.None);
            Assert.Equal(1, Volatile.Read(ref deliveries));
            Assert.Empty((await grain.InspectStateAsync()).PendingOutbox);
        }, async (_, ct) =>
        {
            Interlocked.Increment(ref deliveries);
            started.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        });
    }

    private sealed class InterceptingGrainStorage(Orleans.Storage.IGrainStorage inner) : Orleans.Storage.IGrainStorage
    {
        public Func<string, Orleans.Runtime.GrainId, object?, Task>? OnBeforeWrite { get; set; }

        public Task ReadStateAsync<T>(string stateName, Orleans.Runtime.GrainId grainId, Orleans.IGrainState<T> grainState)
            => inner.ReadStateAsync(stateName, grainId, grainState);

        public async Task WriteStateAsync<T>(string stateName, Orleans.Runtime.GrainId grainId, Orleans.IGrainState<T> grainState)
        {
            if (OnBeforeWrite is { } hook)
                await hook(stateName, grainId, grainState.State);
            await inner.WriteStateAsync(stateName, grainId, grainState);
        }

        public Task ClearStateAsync<T>(string stateName, Orleans.Runtime.GrainId grainId, Orleans.IGrainState<T> grainState)
            => inner.ClearStateAsync(stateName, grainId, grainState);
    }

    [Fact]
    public async Task Issue48_ReentrantConcurrentReceives_WithDelayedStorage_DoNotOverwriteStateOrProcessedIds()
    {
        const string src = """
            org ReentrantWriteOrg version "1.0.0" {
              msg Inc(id: Id)
              reentrant actor Counter keyed_by(id: Id) {
                state { count: Int = 0 }
                on m: Inc from Client {
                  count = count + 1
                }
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        InterceptingGrainStorage? storage = null;

        using var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo =>
            {
                silo.UseLocalhostClustering(siloPort: GetFreePort(), gatewayPort: GetFreePort())
                    .AddMemoryGrainStorage("AutoOrgStoreInner")
                    .UseInMemoryReminderService();
            })
            .ConfigureServices(services =>
            {
                services.AddSingleton(bundle);
                services.AddSingleton<IOrleansEffectHost>(new FaultInjectingEffectHost());
                services.AddKeyedSingleton<Orleans.Storage.IGrainStorage>("AutoOrgStore", (sp, _) =>
                {
                    storage = new InterceptingGrainStorage(sp.GetRequiredKeyedService<Orleans.Storage.IGrainStorage>("AutoOrgStoreInner"))
                    {
                        OnBeforeWrite = async (_, _, _) => await Task.Delay(60)
                    };
                    return storage;
                });
            })
            .Build();

        await host.StartAsync();
        try
        {
            var grains = host.Services.GetRequiredService<IGrainFactory>();
            var grain = grains.GetGrain<IOrgReentrantActorGrain>("Counter::R1");

            var tasks = Enumerable.Range(1, 3).Select(i => grain.ReceiveEnvelopeAsync(new OrleansEnvelopeDto
            {
                EnvelopeId = $"r-env-{i}",
                CorrelationId = "R1",
                Sender = "Client",
                Target = "Counter",
                MsgType = "Inc",
                PayloadJson = new Dictionary<string, string> { ["id"] = JsonSerializer.Serialize("R1") }
            })).ToArray();

            var outcomes = await Task.WhenAll(tasks);
            Assert.All(outcomes, o => Assert.Equal("Committed", o));

            var state = await grain.InspectStateAsync();
            Assert.Equal("3", state.FieldsJson["count"]);
            Assert.Contains("r-env-1", state.ProcessedEnvelopeIds);
            Assert.Contains("r-env-2", state.ProcessedEnvelopeIds);
            Assert.Contains("r-env-3", state.ProcessedEnvelopeIds);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task Issue48_ReminderRegisteredBeforeWrite_AndFailedWriteDoesNotDispatchOutbox()
    {
        const string src = """
            org CrashBoundaryOrg version "1.0.0" {
              msg Kick(id: Id)
              msg Done(id: Id)
              actor Emitter keyed_by(id: Id) {
                state { count: Int = 0 }
                on k: Kick from Client {
                  count = count + 1
                  emit Done(k.id) -> External
                }
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        RoutingEffectHost? effectHost = null;
        InterceptingGrainStorage? storage = null;

        using var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo =>
            {
                silo.UseLocalhostClustering(siloPort: GetFreePort(), gatewayPort: GetFreePort())
                    .AddMemoryGrainStorage("AutoOrgStoreInner")
                    .UseInMemoryReminderService();
            })
            .ConfigureServices(services =>
            {
                services.AddSingleton(bundle);
                services.AddSingleton<IOrleansEffectHost>(sp => effectHost = new RoutingEffectHost(bundle, sp.GetRequiredService<IGrainFactory>()));
                services.AddKeyedSingleton<Orleans.Storage.IGrainStorage>("AutoOrgStore", (sp, _) =>
                {
                    storage = new InterceptingGrainStorage(sp.GetRequiredKeyedService<Orleans.Storage.IGrainStorage>("AutoOrgStoreInner"));
                    return storage;
                });
            })
            .Build();

        await host.StartAsync();
        try
        {
            var grains = host.Services.GetRequiredService<IGrainFactory>();
            var reminders = host.Services.GetRequiredService<Orleans.IReminderTable>();
            var interceptingStorage = (InterceptingGrainStorage)host.Services.GetRequiredKeyedService<Orleans.Storage.IGrainStorage>("AutoOrgStore");
            var grain = grains.GetGrain<IOrgActorGrain>("Emitter::CB1");

            var reminderPresentBeforeFirstWrite = false;
            var failOnce = true;
            interceptingStorage.OnBeforeWrite = async (stateName, grainId, stateObj) =>
            {
                if (stateName == "orgActor" && stateObj is OrleansActorRecord { PendingOutbox.Count: > 0 })
                {
                    var row = await reminders.ReadRow(grainId, OrgActorGrainBase.OutboxPendingReminder);
                    reminderPresentBeforeFirstWrite = row is not null;
                    if (failOnce)
                    {
                        failOnce = false;
                        throw new IOException("SIMULATED_STORAGE_WRITE_FAILURE");
                    }
                }
            };

            var dto = new OrleansEnvelopeDto
            {
                EnvelopeId = "cb-1",
                CorrelationId = "CB1",
                Sender = "Client",
                Target = "Emitter",
                MsgType = "Kick",
                PayloadJson = new Dictionary<string, string> { ["id"] = JsonSerializer.Serialize("CB1") }
            };

            await Assert.ThrowsAnyAsync<Exception>(() => grain.ReceiveEnvelopeAsync(dto));
            // Reminder was already durably registered BEFORE WriteStateAsync was attempted.
            Assert.True(reminderPresentBeforeFirstWrite);

            // Failed write must NOT leave uncommitted outbox items in memory or dispatch them.
            Assert.Equal(0, await grain.FlushPendingOutboxAsync());
            Assert.Empty(effectHost!.Dispatched);
            var afterFail = await grain.InspectStateAsync();
            Assert.Empty(afterFail.PendingOutbox);
            Assert.DoesNotContain("cb-1", afterFail.ProcessedEnvelopeIds);

            // Retrying the same envelope now succeeds, dispatches once, and unregisters the reminder.
            Assert.Equal("Committed", await grain.ReceiveEnvelopeAsync(dto));
            await EventuallyAsync(async () =>
            {
                var st = await grain.InspectStateAsync();
                return st.PendingOutbox.Count == 0 && effectHost.Dispatched.Count == 1;
            }, "retried envelope outbox to drain");
            await EventuallyAsync(async () => await reminders.ReadRow(grain.GetGrainId(), OrgActorGrainBase.OutboxPendingReminder) is null,
                "outbox reminder to unregister after drain");
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task OrleansOutbox_TransientFailuresAreRetriedThenDeadLetteredForInspection()
    {
        const string src = """
            org OutboxDeadLetterOrg version "1.0.0" {
              msg Kick(id: Id)
              msg Unrelated(id: Id)
              msg Done(id: Id)
              msg UnrelatedDone(id: Id)
              tool Ledger {
                effect: external_irreversible
                op charge(id: Id) -> Str
              }
              actor Emitter keyed_by(id: Id) {
                state { kicked: Bool = false }
                on k: Kick from Client {
                  kicked = true
                  call Ledger.charge(k.id)
                  emit Done(k.id) -> External
                }
                on u: Unrelated from Client {
                  emit UnrelatedDone(u.id) -> External
                }
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        RoutingEffectHost? effectHost = null;

        using var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo => silo
                .UseLocalhostClustering(siloPort: GetFreePort(), gatewayPort: GetFreePort())
                .AddMemoryGrainStorage("AutoOrgStore")
                .UseInMemoryReminderService())
            .ConfigureServices(services =>
            {
                services.AddSingleton(bundle);
                services.AddSingleton<IOrleansEffectHost>(sp =>
                    effectHost = new RoutingEffectHost(bundle, sp.GetRequiredService<IGrainFactory>()) { FailIrreversibleTools = true });
            })
            .Build();

        await host.StartAsync();
        try
        {
            var grains = host.Services.GetRequiredService<IGrainFactory>();
            var grain = grains.GetGrain<IOrgActorGrain>("Emitter::DLQ");
            await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs,
                new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()),
                [], new AutoRespondRoleTaskHandler());
            var executor = new OrleansIngressExecutor(grains, engine, "silo-1");
            var entry = new InboxEntry(spec.Name,
                new OrgEnvelope("outbox-dead-1", "DLQ", "Client", "Emitter", "Kick",
                    new Dictionary<string, object?> { ["id"] = "DLQ" }),
                "emitter-dlq", 0, new InboxAdmissionInfo(DateTimeOffset.UtcNow, "silo-1", "b"), "r");
            var handoff = await executor.ExecuteAsync(entry, CancellationToken.None);
            Assert.Equal(InboxOutcome.Committed, handoff.Outcome);
            Assert.False(handoff.OutputsComplete);
            await Assert.ThrowsAsync<IOException>(() => handoff.DeferredFlush!(CancellationToken.None));

            var snapshot = await grain.InspectStateAsync();
            var failed = Assert.Single(snapshot.PendingOutbox.Concat(snapshot.DeadOutbox), item => item.Kind == "irreversible_tool");
            Assert.InRange(failed.Attempts, 1, 8);
            Assert.Equal("SIMULATED_OUTBOX_FAILURE", failed.LastError);

            var unrelated = await grain.CommitEnvelopeAsync(new OrleansEnvelopeDto
            {
                EnvelopeId = "outbox-unrelated-1",
                CorrelationId = "DLQ",
                Sender = "Client",
                Target = "Emitter",
                MsgType = "Unrelated",
                PayloadJson = new Dictionary<string, string> { ["id"] = JsonSerializer.Serialize("DLQ") }
            });
            Assert.Equal("Committed", unrelated.Outcome);

            await DrainFailingOutboxAsync<IOException>(grain);

            var state = await grain.InspectStateAsync();
            Assert.Empty(state.PendingOutbox);
            Assert.Collection(state.DeadOutbox,
                dead => Assert.Equal(("irreversible_tool", 8, "SIMULATED_OUTBOX_FAILURE"), (dead.Kind, dead.Attempts, dead.LastError)),
                skipped =>
                {
                    Assert.Equal(("emit", "Done", 0), (skipped.Kind, skipped.OpOrMsgType, skipped.Attempts));
                    Assert.Contains("Not dispatched", skipped.LastError);
                });
            Assert.Equal(("emit", "External", "UnrelatedDone"), Assert.Single(effectHost!.Dispatched));
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public void Issue48_OrleansIngressExecutor_CanReachStatefulActor_CoversTransitiveCascades()
    {
        const string src = """
            org ReachOrg version "1.0.0" {
              msg Kick(id: Id)
              msg Step(id: Id)
              msg Done(id: Id)
              role Ops { sla: 1h on_timeout -> expire }

              stateless actor StatelessToStateful {
                on k: Kick from Client { emit Step(k.id) -> StatefulSink }
              }

              stateless actor StatelessOnly {
                on k: Kick from Client { emit Done(k.id) -> External }
              }

              actor StatefulSink keyed_by(id: Id) {
                state { count: Int = 0 }
                on s: Step from StatelessToStateful {
                  count = count + 1
                  emit Done(s.id) -> External
                }
                on s: Step from AgentToStateful {
                  count = count + 1
                  emit Done(s.id) -> External
                }
              }

              agent AgentToStateful {
                harness { model: tier("m"), max_turns: 2 }
                tools: []
                decisions: []
                receives: [Kick]
                emits: [Step -> StatefulSink]
                escalates_to: Ops
                directive: "forward"
              }

              agent AgentToStatelessOnly {
                harness { model: tier("m"), max_turns: 2 }
                tools: []
                decisions: []
                receives: [Kick]
                emits: [Kick -> StatelessOnly]
                escalates_to: Ops
                directive: "forward"
              }
            }
            """;
        var spec = AorgParser.Parse(src);

        Assert.True(AutoOrg.Server.OrleansIngressExecutor.CanReachStatefulActor(spec, "StatefulSink"));
        Assert.True(AutoOrg.Server.OrleansIngressExecutor.CanReachStatefulActor(spec, "StatelessToStateful"));
        Assert.True(AutoOrg.Server.OrleansIngressExecutor.CanReachStatefulActor(spec, "AgentToStateful"));
        Assert.False(AutoOrg.Server.OrleansIngressExecutor.CanReachStatefulActor(spec, "StatelessOnly"));
        Assert.False(AutoOrg.Server.OrleansIngressExecutor.CanReachStatefulActor(spec, "AgentToStatelessOnly"));
    }
}
