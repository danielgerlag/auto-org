using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

public partial class DotNetRuntimeTckAdapter
{
    private sealed class ReadGate(TurnSchedule schedule) : IOrgToolAdapter
    {
        public string ToolName => "Gate";
        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args,
            CancellationToken ct = default)
        {
            await schedule.WaitAsync().WaitAsync(ct);
            return "ok";
        }
    }

    private static async Task RunScheduleAsync(string path, string[] actions, JsonArray events, CancellationToken ct)
    {
        var schedule = new TurnSchedule();
        var bundle = ModelBundle(TurnSchedule.Source);
        await using var engine = ModelEngine(bundle, new ReadGate(schedule), new JsonDirActorStateStore(path));
        Task Submit(string id, int delta) => engine.SubmitExternalAsync("corr", "Client", "Desk", "Work",
            new() { ["id"] = "K", ["delta"] = delta }, id, ct);
        async Task<(string, int)> Snapshot()
        {
            var entry = await engine.ActorStore.LoadOneAsync("Desk", "K", bundle.Spec.Actors.Single(), ct);
            return (entry!.State.Fields["hits"]!.ToString()!, entry.State.ProcessedEnvelopeIds.Count);
        }
        foreach (var observation in await schedule.DriveAsync(actions, Submit, () => engine.GetExternalOutputs().Count, Snapshot, ct))
            events.Add(observation);
    }
}
