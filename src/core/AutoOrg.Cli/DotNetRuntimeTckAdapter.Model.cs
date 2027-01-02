using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

public partial class DotNetRuntimeTckAdapter
{
    private static async Task<TckResponse> RunModelAsync(JsonObject request, CancellationToken ct)
    {
        if (request["protocol"]?.GetValue<string>() != RuntimeCertificationHarness.ProtocolVersion)
            throw new InvalidDataException("Invalid model protocol.");
        if (request["model"]?.GetValue<string>() == "crash-recovery") return await RunCrashAsync(request, ct);
        var actions = request["actions"]!.AsArray().Select(a => a!.GetValue<string>()).ToArray();
        var events = new JsonArray();
        var ids = new JsonArray();
        var directory = Directory.CreateTempSubdirectory("aorg-model-");
        try
        {
            switch (request["model"]?.GetValue<string>())
            {
                case "distributed-budget":
                    await RunBudgetModelAsync(actions, events, ct);
                    break;
                case "role-decisions":
                    await RunRoleModelAsync(actions, events, ct);
                    break;
                case "reminder" or "stash-replay":
                    await RunTemporalAsync(directory.FullName, request["model"]!.GetValue<string>(), actions, events, ct);
                    break;
                case "concurrent-turns":
                    await RunScheduleAsync(directory.FullName, actions, events, ct);
                    break;
                case "ordered-tool-delivery":
                    await RunOrderedAsync(directory.FullName, actions, events, ids, ct);
                    break;
                case "reentrant-upgrade":
                    await RunUpgradeAsync(directory.FullName, actions, events, ct);
                    break;
                default:
                    throw new InvalidDataException("Unknown runtime model.");
            }
        }
        finally { directory.Delete(recursive: true); }
        return new TckResponse(true, new JsonObject { ["events"] = events, ["ids"] = ids });
    }

    private static OrgBundle ModelBundle(string source) => OrgBundle.Build(AorgParser.Parse(source), source);

    private static OrgFabricEngine ModelEngine(OrgBundle bundle, IOrgToolAdapter tool, IActorStateStore store)
        => new(bundle, ProofPolicy.UnsafeUnverified,
            new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(),
                DeliveryBinding: new DeliveryBindingEntry(FailureMaxAttempts: 1)),
            [tool], new AutoRespondRoleTaskHandler(), actorStateStore: store) { OnErrorLog = _ => { } };

    private sealed class ModelFailure(string message) : Exception(message);

    private sealed class ModelLog(JsonArray events, JsonArray ids) : IOrgToolAdapter
    {
        public string ToolName => "Log";
        public string? Failure { get; set; }
        private readonly Dictionary<string, string> _applied = new();

        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args,
            CancellationToken ct = default)
        {
            var id = ctx.IdempotencyKey ?? throw new InvalidDataException("Missing operation ID.");
            var label = (string)args["label"]!;
            events.Add(label);
            ids.Add(id);
            var failure = Failure;
            Failure = null;
            if (failure == "park") throw new ModelFailure("Write rejected.");
            if (!_applied.TryAdd(id, label) && _applied[id] != label)
                throw new InvalidDataException("Two writes shared an operation ID.");
            if (failure == "lose") throw new ModelFailure("Acknowledgement lost.");
            return Task.FromResult<object?>("ok");
        }
    }

    private static async Task RunOrderedAsync(string path, string[] actions, JsonArray events, JsonArray ids, CancellationToken ct)
    {
        var bundle = ModelBundle(ActorModelSources.OrderedModel);
        var tool = new ModelLog(events, ids);
        OrgFabricEngine Open() => ModelEngine(bundle, tool, new JsonDirActorStateStore(path));
        OrgFabricEngine? engine = null;
        try
        {
            engine = Open();
            foreach (var action in actions)
            {
                if (action is "park" or "lose" or "queue")
                {
                    var label = action == "queue" ? "B" : "A";
                    if (label == "A") tool.Failure = action;
                    var envelope = new OrgEnvelope(label, "corr", "Client", "Desk", "Changed",
                        new Dictionary<string, object?> { ["id"] = "K", ["label"] = label });
                    var handoff = await engine.SubmitExternalWithHandoffAsync(envelope, ct);
                    try { await engine.DeliverPendingAsync(handoff, ct); }
                    catch (ModelFailure) when (label == "A") { }
                }
                else
                {
                    if (action == "recover")
                    {
                        await engine.DisposeAsync();
                        engine = null;
                        engine = Open();
                    }
                    else if (action is "retry" or "release")
                    {
                        var head = (await engine.ListDeadOutboxBatchesAsync(ct)).Single(b => b.Batch.InputEnvelopeId == "A");
                        var result = action == "retry"
                            ? await engine.RequeueDeadOutboxBatchAsync(head.Batch.BatchId, ct: ct)
                            : await engine.DiscardDeadOutboxBatchAsync(head.Batch.BatchId, ct: ct);
                        if (result.Change != OrgFabricEngine.OutboxBatchChange.Done)
                            throw new InvalidOperationException($"Model {action} failed: {result.Change}");
                    }
                    else throw new InvalidDataException($"Unknown delivery action '{action}'.");
                    await engine.RecoverPendingOutboxesAsync(ct);
                }
                var dead = await engine.ListDeadOutboxBatchesAsync(ct);
                events.Add(dead.Any(b => b.Batch.InputEnvelopeId == "A") ? "held" : "clear");
            }
        }
        finally
        {
            if (engine is not null) await engine.DisposeAsync();
        }
    }

    private static async Task RunUpgradeAsync(string path, string[] actions, JsonArray events, CancellationToken ct)
    {
        var before = ModelBundle(ActorModelSources.BeforeModel);
        var after = ModelBundle(ActorModelSources.AfterModel);
        var barrier = new ReentrantBarrierToolAdapter(before.Spec.Tools.Single());
        await using var engine = ModelEngine(before, barrier, new JsonDirActorStateStore(path));
        int commits = 0;
        engine.OnActorCommitted = (envelope, _) =>
        {
            if (envelope.EnvelopeId == "Work") Interlocked.Increment(ref commits);
        };
        Task Submit(string message) => engine.SubmitExternalAsync("corr", "Client", "Desk", message,
            new() { ["id"] = "K" }, message, ct);
        Task? work = null;
        Task? upgrade = null;
        try
        {
            foreach (var action in actions)
            {
                ct.ThrowIfCancellationRequested();
                switch (action)
                {
                    case "init":
                        await Submit("Init");
                        break;
                    case "suspend":
                        work = Submit("Work");
                        await barrier.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                        events.Add("suspended");
                        continue;
                    case "migrate":
                        upgrade = engine.UpgradeBundleAsync(after, ct: ct);
                        if (!barrier.ReleaseSlow.Task.IsCompleted)
                        {
                            events.Add(upgrade.IsCompleted ? "early" : "pending");
                            continue;
                        }
                        await upgrade;
                        break;
                    case "resume":
                        barrier.ReleaseSlow.TrySetResult();
                        await (work ?? throw new InvalidDataException("No suspended Work turn."));
                        if (upgrade is not null) await upgrade;
                        break;
                    case "replay":
                        await Submit("Work");
                        break;
                    default:
                        throw new InvalidDataException($"Unknown upgrade action '{action}'.");
                }
                var declaration = (upgrade is null ? before : after).Spec.Actors.Single();
                var entry = await engine.ActorStore.LoadOneAsync("Desk", "K", declaration, ct);
                var state = entry!.State;
                var field = declaration.StateFields.Single().Name;
                var count = state.ProcessedEnvelopeIds.Count(id => id == "Work");
                // A processed-ID set alone cannot reveal duplicate calls or commits.
                if (commits != count) events.Add($"commits={commits}");
                if (barrier.CompletionOrder.Count != count) events.Add($"calls={barrier.CompletionOrder.Count}");
                events.Add($"{field}={state.Fields[field]}" + (action == "init" ? "" : $":{count}"));
            }
        }
        finally
        {
            barrier.ReleaseSlow.TrySetResult();
            await Task.WhenAll(work ?? Task.CompletedTask, upgrade ?? Task.CompletedTask);
        }
    }
}
