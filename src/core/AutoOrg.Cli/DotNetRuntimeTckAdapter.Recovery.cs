using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

public partial class DotNetRuntimeTckAdapter
{
    private sealed class RecoveryClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(200);
    }

    private sealed class RecoveryBank(List<string?> calls) : IOrgToolAdapter
    {
        public string ToolName => "Bank";
        public Task<object?> InvokeAsync(string opName, OrgCallContext context,
            IReadOnlyDictionary<string, object?> args, CancellationToken ct)
        {
            calls.Add(context.IdempotencyKey);
            return Task.FromResult<object?>("ok");
        }
    }

    private static async Task<TckResponse> RecoveryAsync(JsonObject p, CancellationToken ct)
    {
        var mode = p["mode"]!.GetValue<string>();
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        var dir = Directory.CreateTempSubdirectory("aorg-recovery-");
        try
        {
            IActorStateStore store = new JsonDirActorStateStore(dir.FullName);
            var effects = Enumerable.Range(1, 3).Select(n => new ActorDeliveryEffect($"e{n}",
                new InvokeIrreversibleToolOutbox($"k{n}", "Bank", "pay", new Dictionary<string, object?> { ["n"] = n }))).ToArray();
            var batch = new ActorDeliveryBatch("b", "input", "C", DateTimeOffset.UnixEpoch, bundle.LawSha256,
                [], new Dictionary<string, object?> { ["count"] = 1 }, effects, []);
            await store.CommitAsync("Desk", "A", new(new() { ["count"] = 1 }, ["input"]), batch, ct);
            async Task Fail(int at, int index, bool unsent, bool dead)
            {
                var time = DateTimeOffset.FromUnixTimeSeconds(at);
                await store.RecordBatchFailureAsync("Desk", "A", "b",
                    new("failure", time, dead ? null : time.AddSeconds(1), Effect: index, NotSent: unsent), ct);
            }
            async Task Checkpoint()
            {
                if (!await store.TryClaimBatchAsync("Desk", "A", "b", "old", TimeSpan.FromMinutes(1), ct)
                    || !await store.TryCheckpointBatchAsync("Desk", "A", "b", "old", 1, ct))
                    throw new InvalidOperationException("Checkpoint failed");
                await store.ReleaseBatchClaimAsync("Desk", "A", "b", "old", ct);
            }
            if (mode == "late")
            {
                await Fail(100, 1, false, false);
                await Fail(110, 0, true, false);
                await Checkpoint();
                await Fail(120, 1, true, true);
            }
            else
            {
                await Fail(90, 0, true, mode == "unsent");
                if (mode != "unsent")
                {
                    await Checkpoint();
                    await Fail(100, 1, false, true);
                }
            }

            store = new JsonDirActorStateStore(dir.FullName);
            var keys = new List<string?>();
            await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs,
                new(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()),
                [new RecoveryBank(keys)], new AutoRespondRoleTaskHandler(), actorStateStore: store, timeProvider: new RecoveryClock());
            var info = (await engine.ListDeadOutboxBatchesAsync(ct)).Single();
            var current = info.Batch;
            var eligible = current.FailedCall != null;
            static string Change(OrgFabricEngine.OutboxBatchResult result) => result.Change.ToString().ToLowerInvariant();
            static TckResponse Row(object data) => new(true, JsonSerializer.SerializeToNode(data)!.AsObject());
            async Task<int> Pending() => (await store.LoadOneAsync("Desk", "A", bundle.Spec.Actors.Single(), ct))!.PendingBatches.Count;
            if (mode == "late")
                return Row(new { first = current.FirstFailedAtUtc?.ToUnixTimeSeconds(), cutoff = info.GivesUpAtUtc?.ToUnixTimeSeconds(),
                    cursor = current.DeliveredThrough, key = current.FailedCall?.IdempotencyKey, attempts = current.Attempts });
            if (mode == "fence")
            {
                if (!await store.TryClaimBatchAsync("Desk", "A", "b", "peer", TimeSpan.FromMinutes(1), ct))
                    throw new InvalidOperationException("Peer did not acquire the lease");
                var checkpoint = await store.TryCheckpointBatchAsync("Desk", "A", "b", "old", 2, ct);
                var acknowledged = await store.TryAcknowledgeBatchAsync("Desk", "A", "b", "old", ct);
                var competing = Change(await engine.ConfirmDeadOutboxCallAsync("b", ct: ct));
                await store.ReleaseBatchClaimAsync("Desk", "A", "b", "peer", ct);
                var confirm = Change(await engine.ConfirmDeadOutboxCallAsync("b", "stale", ct: ct));
                var discard = Change(await engine.DiscardDeadOutboxBatchAsync("b", "stale", ct: ct));
                var unchanged = (await engine.ListDeadOutboxBatchesAsync(ct)).Single().Batch.Version == current.Version;
                return Row(new { checkpoint, acknowledged, competing, confirm, discard, unchanged });
            }
            var change = Change(mode switch
            {
                "retry" => await engine.RequeueDeadOutboxBatchAsync("b", true, current.Version, ct),
                "discard" => await engine.DiscardDeadOutboxBatchAsync("b", current.Version, ct: ct),
                "unsent" or "confirm" => await engine.ConfirmDeadOutboxCallAsync("b", current.Version, ct: ct),
                _ => throw new ArgumentException("Unknown recovery mode")
            });
            if (mode == "unsent") return Row(new { eligible, change, pending = await Pending() });
            await engine.RecoverPendingOutboxesAsync(ct);
            await engine.RecoverPendingOutboxesAsync(ct);
            var audit = engine.FlightLog.Select(f => f.EventKind).Where(k =>
                k is "OUTBOX_CALL_CONFIRMED" or "OUTBOX_BATCH_DISCARDED" or "OUTBOX_BATCH_REQUEUED");
            return Row(new { eligible, change, keys, pending = await Pending(), audit });
        }
        finally { dir.Delete(true); }
    }
}
