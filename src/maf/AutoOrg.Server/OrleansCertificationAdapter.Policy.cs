using System.Text.Json;
using AutoOrg.Verify;

namespace AutoOrg.Server;

internal partial class OrleansCertificationAdapter
{
    private async Task<object> BudgetModelAsync(string[] actions, CancellationToken ct)
    {
        var probe = new PolicyProbe();
        await using var silo = await StartAsync(Build(ActorPolicySources.BudgetModel), ct, PolicyProbe.Prices(Defaults), [probe]);
        async Task Charge(string key, string correlation)
        {
            var grain = silo.Grain(key);
            await grain.CommitEnvelopeAsync(Input("Charge", key, key, correlation: correlation));
            await grain.FlushPendingOutboxAsync();
        }
        async Task<bool> Dead() => (await silo.Grain("second").InspectStateAsync())
            .DeadOutbox.Any(i => i.TurnEnvelopeId == "second");
        return new { events = await probe.RunAsync(actions, silo.Engine, Charge, Dead, ct), ids = Array.Empty<string>() };
    }

    private async Task<object> RoleModelAsync(string[] actions, CancellationToken ct)
    {
        await using var silo = await StartAsync(Build(ActorPolicySources.RoleModel), ct);
        var events = new List<string>();
        foreach (var action in actions)
        {
            ct.ThrowIfCancellationRequested();
            var grain = silo.Grain(action);
            var dto = Input("Start", action, action);
            dto.PayloadJson["n"] = JsonSerializer.Serialize(PolicyProbe.Input(action));
            await grain.CommitEnvelopeAsync(dto);
            var snapshot = await grain.InspectStateAsync();
            events.AddRange(PolicyProbe.Observe(JsonSerializer.Deserialize<double>(snapshot.FieldsJson["score"]),
                JsonSerializer.Deserialize<bool>(snapshot.FieldsJson["ready"]),
                snapshot.PendingOutbox.Select(item => item.TargetOrTool)));
        }
        return new { events, ids = Array.Empty<string>() };
    }
}
