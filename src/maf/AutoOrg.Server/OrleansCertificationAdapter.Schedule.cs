using System.Text.Json;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Verify;

namespace AutoOrg.Server;

internal partial class OrleansCertificationAdapter
{
    private async Task<object> ScheduleAsync(string[] actions, CancellationToken ct)
    {
        var schedule = new TurnSchedule();
        await using var silo = await StartAsync(Build(TurnSchedule.Source), ct, tools: [new Tool("Gate", _ => schedule.WaitAsync())]);
        var grain = silo.Grains.GetGrain<IOrgReentrantActorGrain>("Desk::K");
        async Task Submit(string id, int delta)
        {
            var input = Input("Work", id, correlation: "corr");
            input.PayloadJson["delta"] = JsonSerializer.Serialize(delta);
            await grain.CommitEnvelopeAsync(input);
            await grain.FlushPendingOutboxAsync();
        }
        async Task<(string, int)> Snapshot()
        {
            var state = await grain.InspectStateAsync();
            return (state.FieldsJson["hits"], state.ProcessedEnvelopeIds.Count);
        }
        var events = await schedule.DriveAsync(actions, Submit, () => silo.Engine.GetExternalOutputs().Count, Snapshot, ct);
        return new { events, ids = Array.Empty<string>() };
    }
}
