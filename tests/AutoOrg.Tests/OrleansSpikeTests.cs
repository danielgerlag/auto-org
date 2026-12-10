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

            var slaState = await grain2.InspectStateAsync();
            Assert.Contains("Manager:sla_default_reject", slaState.Escalations);
        }
        finally
        {
            await host.StopAsync();
        }
    }
}
