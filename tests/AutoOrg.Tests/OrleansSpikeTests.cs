using System.Collections.Concurrent;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Verify;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Hosting;

namespace AutoOrg.Tests;

public class OrleansSpikeTests
{
    private sealed class FaultInjectingEffectHost : IOrleansEffectHost
    {
        public bool FailNextIrreversibleCall { get; set; }
        public ConcurrentBag<(string Tool, string Op, string IdemKey)> DispatchedIrreversible { get; } = [];
        public ConcurrentBag<(string Role, string Outcome)> SlaTimeouts { get; } = [];

        public Task<object?> ExecutePreCommitAsync(string correlationId, string actorName, PreCommitEffect effect, CancellationToken ct = default)
            => Task.FromResult<object?>(new Dictionary<string, object?> { ["status"] = "Ok", ["prompt_injection"] = 0.01 });

        public Task DispatchOutboxItemAsync(string correlationId, string actorName, string entityKey, PendingOutboxItemDto item, CancellationToken ct = default)
        {
            if (item.Kind == "irreversible_tool")
            {
                if (FailNextIrreversibleCall)
                {
                    FailNextIrreversibleCall = false;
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

        var effectHost = new FaultInjectingEffectHost { FailNextIrreversibleCall = true };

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

            // First call commits actor state durably, then CRASHES mid-outbox before PaymentApi runs!
            await Assert.ThrowsAsync<IOException>(() => grain1.ReceiveEnvelopeAsync(envPay40));
            Assert.Empty(effectHost.DispatchedIrreversible);

            // Inspect persisted grain state: `paid` is already committed AND `PendingOutbox` survived!
            var afterCrash = await grain1.InspectStateAsync();
            Assert.Equal("true", afterCrash.FieldsJson["paid"]);
            Assert.Contains("env-crash-1", afterCrash.ProcessedEnvelopeIds);
            Assert.NotEmpty(afterCrash.PendingOutbox);

            // Redelivering the SAME envelope deduplicates state mutation AND flushes the survived Outbox exactly once!
            var redeliveryStatus = await grain1.ReceiveEnvelopeAsync(envPay40);
            Assert.Equal("DuplicateIgnored", redeliveryStatus);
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

            // Fire the registered Orleans Reminder (simulating 4h SLA expiry with unresponsive human Manager!)
            await grain2.TriggerReminderForTestAsync("sla:Manager:T-SLA:T-SLA");
            var slaEvent = Assert.Single(effectHost.SlaTimeouts);
            Assert.Equal(("Manager", "sla_default_reject"), slaEvent);

            // Duplicate reminder tick after timeout must be idempotent (no second escalation)
            await grain2.TriggerReminderForTestAsync("sla:Manager:T-SLA:T-SLA");
            Assert.Single(effectHost.SlaTimeouts);

            // Late human ApprovalGranted after SLA timeout MUST be rejected (mutual exclusion!)
            var lateApproval = new OrleansEnvelopeDto
            {
                EnvelopeId = "env-late-appr",
                CorrelationId = "T-SLA",
                Sender = "Manager",
                Target = "RefundGateActor",
                MsgType = "ApprovalGranted",
                PayloadJson = new Dictionary<string, string>
                {
                    ["ticket_id"] = JsonSerializer.Serialize("T-SLA"),
                    ["role"] = JsonSerializer.Serialize("Manager"),
                    ["payload_hash"] = JsonSerializer.Serialize("T-SLA")
                }
            };
            Assert.Equal("ApprovalGateExpired", await grain2.ReceiveEnvelopeAsync(lateApproval));

            // Conversely: if ApprovalGranted commits FIRST and silo crashes before UnregisterReminder,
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
            var onTimeApproval = new OrleansEnvelopeDto
            {
                EnvelopeId = "env-ontime-appr",
                CorrelationId = "T-APPR",
                Sender = "Manager",
                Target = "RefundGateActor",
                MsgType = "ApprovalGranted",
                PayloadJson = new Dictionary<string, string>
                {
                    ["ticket_id"] = JsonSerializer.Serialize("T-APPR"),
                    ["role"] = JsonSerializer.Serialize("Manager"),
                    ["payload_hash"] = JsonSerializer.Serialize("T-APPR")
                }
            };
            Assert.Equal("Committed", await grain3.ReceiveEnvelopeAsync(onTimeApproval));
            await grain3.TriggerReminderForTestAsync("sla:Manager:T-APPR:T-APPR");
            Assert.Single(effectHost.SlaTimeouts); // still only T-SLA, NOT T-APPR!

            var slaState = await grain2.InspectStateAsync();
            Assert.Contains("Manager:sla_default_reject", slaState.Escalations);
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
}
