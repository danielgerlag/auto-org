using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Verify;
using Orleans;

namespace AutoOrg.Server;

internal partial class OrleansCertificationAdapter
{
    private Task<object> RunModelAsync(JsonObject parameters, CancellationToken ct)
    {
        var actions = parameters["actions"]!.AsArray().Select(a => a!.GetValue<string>()).ToArray();
        return parameters["model"]!.GetValue<string>() switch
        {
            "distributed-budget" => BudgetModelAsync(actions, ct),
            "role-decisions" => RoleModelAsync(actions, ct),
            "reminder" or "stash-replay" => TemporalAsync(parameters["model"]!.GetValue<string>(), actions, ct),
            "crash-recovery" => RunCrashAsync(parameters, ct),
            "concurrent-turns" => ScheduleAsync(actions, ct),
            "ordered-tool-delivery" => OrderedDeliveryAsync(actions, ct),
            "reentrant-upgrade" => ReentrantUpgradeAsync(actions, ct),
            var name => throw new ArgumentException($"Unknown Orleans model: {name}")
        };
    }

    // Only the destination is scripted. Capture every invocation, even a duplicate with a known key.
    private sealed class ModelLedger : IOrgToolAdapter
    {
        public string ToolName => "Log";
        public ConcurrentQueue<string> Events { get; } = new();
        public ConcurrentQueue<string> Ids { get; } = new();
        private readonly ConcurrentDictionary<string, string> _applied = new(StringComparer.Ordinal);
        public string? Failure;

        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            var key = ctx.IdempotencyKey ?? throw new InvalidOperationException("Missing ledger operation ID.");
            var value = (string)args["label"]!;
            Events.Enqueue(value);
            Ids.Enqueue(key);
            var failure = Interlocked.Exchange(ref Failure, null);
            if (failure == "park") throw new HttpRequestException("Rejected", null, HttpStatusCode.BadRequest);
            if (_applied.GetOrAdd(key, value) != value) throw new InvalidOperationException("Operation ID reused across entries.");
            if (failure == "lose") throw new InvalidOperationException("Applied but acknowledgement lost");
            return Task.FromResult<object?>("ok");
        }
    }

    private async Task<object> OrderedDeliveryAsync(string[] actions, CancellationToken ct)
    {
        static OrleansEnvelopeDto Changed(string label)
        {
            var dto = Input("Changed", label, correlation: "corr");
            dto.PayloadJson["label"] = JsonSerializer.Serialize(label);
            return dto;
        }

        var ledger = new ModelLedger();
        var config = Defaults with { DeliveryBinding = new DeliveryBindingEntry(FailureMaxAttempts: 1) };
        await using var silo = await StartAsync(Build(ActorModelSources.OrderedModel), ct, config, tools: [ledger]);
        var grain = silo.Grain();
        foreach (var action in actions)
        {
            ct.ThrowIfCancellationRequested();
            switch (action)
            {
                case "park" or "lose":
                    ledger.Failure = action;
                    await grain.CommitEnvelopeAsync(Changed("A"));
                    break;
                case "queue":
                    await grain.CommitEnvelopeAsync(Changed("B"));
                    break;
                case "recover":
                    await silo.DeactivateAsync();
                    break;
                case "retry" or "release":
                    var state = await grain.InspectStateAsync();
                    var id = state.DeadOutbox.Single(i => i.TurnEnvelopeId == "A").ItemId;
                    var result = action == "retry" ? await grain.RequeueDeadOutboxAsync(id) : await grain.ReleaseDeadToolHoldAsync(id);
                    if (result.Change != OutboxItemChange.Done) throw new InvalidOperationException($"{action}: {result.Change}");
                    break;
                default: throw new ArgumentException($"Unknown delivery action: {action}");
            }

            try { await grain.FlushPendingOutboxAsync(); }
            catch (OutboxWaitingException) { }
            var snapshot = await grain.InspectStateAsync();
            var held = snapshot.DeadOutbox.Any(i => i.TurnEnvelopeId == "A" && i.ItemId == snapshot.HeldToolItemId);
            ledger.Events.Enqueue(held ? "held" : "clear");
        }
        return new { events = ledger.Events.ToArray(), ids = ledger.Ids.ToArray() };
    }

    // Observe the server-side invocation after Orleans dispatches it, before the client resumes the tool.
    private sealed class MigrationBarrier : IIncomingGrainCallFilter
    {
        public readonly TaskCompletionSource<bool> CompletedOnEntry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Armed;

        public Task Invoke(IIncomingGrainCallContext context)
        {
            var observe = Armed && context.InterfaceMethod.Name == nameof(IOrgActorGrain.MigrateStateAsync);
            var invocation = context.Invoke();
            if (observe) CompletedOnEntry.TrySetResult(invocation.IsCompleted);
            return invocation;
        }
    }

    private async Task<object> ReentrantUpgradeAsync(string[] actions, CancellationToken ct)
    {
        var bundle = Build(ActorModelSources.BeforeModel);
        var next = Build(ActorModelSources.AfterModel).ToManifestJson();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = new Tool("SlowApi", _ =>
        {
            started.TrySetResult();
            return release.Task.WaitAsync(TimeSpan.FromSeconds(8), ct);
        });
        var barrier = new MigrationBarrier();
        await using var silo = await StartAsync(bundle, ct, tools: [tool], filter: barrier);
        // Warm the silo's admission cache so the first await in migration is the live turn drain,
        // rather than the asynchronous bundle verifier.
        var warmup = OrleansOrgRouter.GetStatefulActor(silo.Grains, bundle.Spec.Actors.Single(), "warmup");
        if (!await warmup.MigrateStateAsync(next)) throw new InvalidOperationException("Migration refused.");
        barrier.Armed = true;
        var grain = OrleansOrgRouter.GetStatefulActor(silo.Grains, bundle.Spec.Actors.Single(), "K");
        var events = new List<string>();
        Task<string>? work = null;
        Task<bool>? migration = null;
        try
        {
            foreach (var action in actions)
            {
                ct.ThrowIfCancellationRequested();
                switch (action)
                {
                    case "init":
                        await grain.ReceiveEnvelopeAsync(Input("Init", "Init", correlation: "corr"));
                        break;
                    case "suspend":
                        work = grain.ReceiveEnvelopeAsync(Input("Work", "Work", correlation: "corr"));
                        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                        events.Add("suspended");
                        continue;
                    case "migrate":
                        migration = grain.MigrateStateAsync(next);
                        if (work is not null)
                        {
                            var completed = await barrier.CompletedOnEntry.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                            var snapshot = await grain.InspectStateAsync();
                            events.Add(completed || migration.IsCompleted || snapshot.FieldsJson.ContainsKey("total") ? "early" : "pending");
                            continue;
                        }
                        if (!await migration) throw new InvalidOperationException("Migration refused.");
                        break;
                    case "resume":
                        release.TrySetResult();
                        await (work ?? throw new ArgumentException("No suspended turn."));
                        work = null;
                        if (migration is not null && !await migration) throw new InvalidOperationException("Migration refused.");
                        break;
                    case "replay":
                        var calls = tool.Calls.Count;
                        var outcome = await grain.ReceiveEnvelopeAsync(Input("Work", "Work", correlation: "corr"));
                        if (tool.Calls.Count != calls) events.Add("duplicate-tool");
                        if (outcome != "DuplicateIgnored") events.Add(outcome);
                        break;
                    default: throw new ArgumentException($"Unknown upgrade action: {action}");
                }
                var state = await grain.InspectStateAsync();
                var field = state.FieldsJson.Single();
                var count = state.ProcessedEnvelopeIds.Count(id => id == "Work");
                events.Add($"{field.Key}={field.Value}" + (action == "init" ? "" : $":{count}"));
            }
            return new { events, ids = Array.Empty<string>() };
        }
        finally { release.TrySetResult(); }
    }
}
