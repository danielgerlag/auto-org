using AutoOrg.Verify;
using Orleans;

namespace AutoOrg.Server;

internal partial class OrleansCertificationAdapter
{
    private async Task<object> TemporalAsync(string model, string[] actions, CancellationToken ct)
    {
        var reminder = model == "reminder";
        var source = reminder ? ActorTemporalSources.ReminderModel : ActorTemporalSources.StashModel;
        await using var silo = await StartAsync(Build(source), ct);
        var grain = silo.Grain();
        const string name = "aorg1:wake";
        var events = new List<string>();
        foreach (var action in actions)
        {
            ct.ThrowIfCancellationRequested();
            switch (action)
            {
                case "arm" or "replace" or "cancel" when reminder:
                    await grain.CommitEnvelopeAsync(Input(action == "cancel" ? "Disarm" : "Arm", action,
                        correlation: action == "replace" ? "second" : "first"));
                    await grain.FlushPendingOutboxAsync();
                    break;
                case "tick" when reminder:
                    var registered = await silo.Reminders.ReadRow(grain.GetGrainId(), name);
                    if (registered is not null)
                    {
                        await grain.AsReference<IRemindable>().ReceiveReminder(name,
                            new Orleans.Runtime.TickStatus(DateTime.UtcNow, registered.Period, DateTime.UtcNow));
                        await grain.FlushPendingOutboxAsync();
                    }
                    events.AddRange(silo.Engine.GetExternalOutputs().Select(o => o.CorrelationId));
                    break;
                case "stash" or "replay" when !reminder:
                    await grain.CommitEnvelopeAsync(Input("Work", "work"));
                    break;
                case "open" when !reminder:
                    // Commit without the usual flush, then collect the activation with replay still pending.
                    await grain.CommitEnvelopeAsync(Input("Open", "open"));
                    break;
                case "restart":
                case "recover" when !reminder:
                    await silo.DeactivateAsync();
                    if (action == "recover") await grain.FlushPendingOutboxAsync();
                    break;
                default: throw new ArgumentException($"Unknown {model} action '{action}'.");
            }

            var state = await grain.InspectStateAsync();
            if (reminder)
            {
                events.Add(await silo.Reminders.ReadRow(grain.GetGrainId(), name) is null ? "idle" : "active");
                if (action == "tick") events.Add($"ticks={state.FieldsJson["ticks"]}");
            }
            else
            {
                var queued = state.PendingOutbox.Count(i => i.ReplayEnvelope?.EnvelopeId == "work");
                var processed = state.ProcessedEnvelopeIds.Count(id => id == "work");
                events.Add($"stash={state.StashedEnvelopes.Count}:{queued}:{state.FieldsJson["hits"]}:{processed}");
            }
        }
        return new { events, ids = Array.Empty<string>() };
    }
}
