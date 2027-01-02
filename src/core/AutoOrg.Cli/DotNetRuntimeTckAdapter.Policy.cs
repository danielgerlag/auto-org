using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

public partial class DotNetRuntimeTckAdapter
{
    private static async Task RunBudgetModelAsync(string[] actions, JsonArray events, CancellationToken ct)
    {
        var probe = new PolicyProbe();
        var config = PolicyProbe.Prices(new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()));
        await using var engine = new OrgFabricEngine(ModelBundle(ActorPolicySources.BudgetModel),
            ProofPolicy.UnsafeUnverified, config, [probe], new AutoRespondRoleTaskHandler()) { OnErrorLog = _ => { } };
        Task Charge(string key, string correlation) => engine.SubmitExternalAsync(
            correlation, "Client", "Desk", "Charge", new() { ["id"] = key }, key, ct);
        async Task<bool> Dead() => (await engine.ListDeadOutboxBatchesAsync(ct))
            .Any(b => b.Key == "second" && b.Batch.InputEnvelopeId == "second");
        foreach (var item in await probe.RunAsync(actions, engine, Charge, Dead, ct)) events.Add(item);
    }

    private static async Task RunRoleModelAsync(string[] actions, JsonArray events, CancellationToken ct)
    {
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(ModelBundle(ActorPolicySources.RoleModel),
            ProofPolicy.UnsafeUnverified, config, [], new AutoRespondRoleTaskHandler());
        foreach (var action in actions)
        {
            var envelope = new OrgEnvelope(action, action, "Client", "Desk", "Start",
                new Dictionary<string, object?> { ["id"] = action, ["n"] = PolicyProbe.Input(action) });
            var handoff = await engine.SubmitExternalWithHandoffAsync(envelope, ct);
            var roles = handoff.Pending.Single().Batch.Effects.Select(item => ((RoleTaskOutbox)item.Effect).RoleName);
            var fields = engine.GetActorState("Desk", action)!;
            foreach (var item in PolicyProbe.Observe((double)fields["score"]!, (bool)fields["ready"]!, roles))
                events.Add(item);
        }
    }
}
