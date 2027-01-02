using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

public partial class DotNetRuntimeTckAdapter
{
    private static async Task RunTemporalAsync(string path, string model, string[] actions, JsonArray events, CancellationToken ct)
    {
        var reminder = model == "reminder";
        var bundle = ModelBundle(reminder ? ActorTemporalSources.ReminderModel : ActorTemporalSources.StashModel);
        var actor = bundle.Spec.Actors.Single();
        var clock = new AdjustableTime();
        OrgFabricEngine Open() => new(bundle, ProofPolicy.UnsafeUnverified,
            new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()),
            [], new AutoRespondRoleTaskHandler(), actorStateStore: new JsonDirActorStateStore(Path.Combine(path, "actors")),
            reminderStore: new JsonDirReminderStore(Path.Combine(path, "reminders"), clock), timeProvider: clock);

        var engine = Open();
        try
        {
            foreach (var action in actions)
            {
                ct.ThrowIfCancellationRequested();
                switch (action)
                {
                    case "arm" or "replace" or "cancel" when reminder:
                        await engine.SubmitExternalAsync(action == "replace" ? "second" : "first", "Client", "Desk",
                            action == "cancel" ? "Disarm" : "Arm", new() { ["id"] = "K" }, action, ct);
                        break;
                    case "tick" when reminder:
                        // Keep automatic and manual dispatch from racing over the same due row.
                        await engine.ReminderDispatcher!.DisposeAsync();
                        clock.Advance(3601);
                        await engine.PollDueRemindersAsync(ct);
                        foreach (var output in engine.GetExternalOutputs()) events.Add(output.CorrelationId);
                        break;
                    case "stash" or "replay" when !reminder:
                        await engine.SubmitExternalAsync("work", "Client", "Desk", "Work", new() { ["id"] = "K" }, "work", ct);
                        break;
                    case "open" when !reminder:
                        // Drop the handoff before delivery. Recovery has only the durable batch.
                        await engine.SubmitExternalWithHandoffAsync(new OrgEnvelope("open", "open", "Client", "Desk",
                            "Open", new Dictionary<string, object?> { ["id"] = "K" }), ct);
                        break;
                    case "restart":
                    case "recover" when !reminder:
                        await engine.DisposeAsync();
                        engine = Open();
                        if (action == "recover") await engine.RecoverPendingOutboxesAsync(ct);
                        break;
                    default: throw new InvalidDataException($"Unknown {model} action '{action}'.");
                }

                var entry = await engine.ActorStore.LoadOneAsync("Desk", "K", actor, ct)
                    ?? throw new InvalidDataException("Missing durable Desk state.");
                var state = entry.State;
                if (reminder)
                {
                    events.Add((await engine.Reminders.ListActiveAsync(ct: ct)).Count == 0 ? "idle" : "active");
                    if (action == "tick") events.Add($"ticks={state.Fields["ticks"]}");
                }
                else
                {
                    var queued = entry.PendingBatches.SelectMany(b => b.ReplayEnvelopes).Count(e => e.EnvelopeId == "work");
                    var processed = state.ProcessedEnvelopeIds.Count(id => id == "work");
                    events.Add($"stash={state.StashedEnvelopes.Count}:{queued}:{state.Fields["hits"]}:{processed}");
                }
            }
        }
        finally { await engine.DisposeAsync(); }
    }
}
