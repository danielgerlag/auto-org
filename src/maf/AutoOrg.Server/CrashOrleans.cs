using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Verify;
using Orleans;
using Orleans.Runtime;
using Orleans.Storage;

namespace AutoOrg.Server;

internal partial class OrleansCertificationAdapter
{
    // This probe has one grain. Replace the complete persisted record on every write.
    private sealed class CrashStore(string path) : IGrainStorage
    {
        public OrleansActorRecord? Snapshot() => File.Exists(path)
            ? JsonSerializer.Deserialize<OrleansActorRecord>(File.ReadAllBytes(path)) : null;

        public Task ReadStateAsync<T>(string name, GrainId id, IGrainState<T> state)
        {
            if (File.Exists(path))
                (state.State, state.RecordExists) = (JsonSerializer.Deserialize<T>(File.ReadAllBytes(path))!, true);
            return Task.CompletedTask;
        }

        public Task WriteStateAsync<T>(string name, GrainId id, IGrainState<T> state)
        {
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(state.State));
            File.Move(path + ".tmp", path, overwrite: true);
            state.RecordExists = true;
            return Task.CompletedTask;
        }

        public Task ClearStateAsync<T>(string name, GrainId id, IGrainState<T> state)
        {
            File.Delete(path);
            state.RecordExists = false;
            return Task.CompletedTask;
        }
    }

    private sealed class CrashTool(string name, CrashSession session) : IOrgToolAdapter
    {
        public string ToolName => name;
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args,
            CancellationToken ct = default) => session.InvokeAsync(name, ctx.IdempotencyKey, ct);
    }

    private async Task<object> RunCrashAsync(JsonObject request, CancellationToken ct)
    {
        var session = new CrashSession(request);
        var store = new CrashStore(Path.Combine(session.DirectoryPath, "grain.json"));
        void Snapshot(bool afterRecovery = false)
        {
            var record = store.Snapshot();
            session.Snapshot(record?.FieldsJson["hits"], record?.ProcessedEnvelopeIds.Count(id => id == "A") ?? 0,
                record?.PendingOutbox.Count ?? 0, afterRecovery);
        }
        if (session.Point == "restart") Snapshot();
        await using var silo = await StartAsync(Build(CrashSession.Source), ct, storage: store,
            tools: [new CrashTool("Gate", session), new CrashTool("Log", session)]);
        var grain = silo.Grain();
        var dto = Input("Work", "A", correlation: "corr");
        if (session.Point != "restart")
        {
            await grain.CommitEnvelopeAsync(dto);
            await session.PauseAsync("postcommit", ct);
            await grain.FlushPendingOutboxAsync();
            throw new InvalidOperationException("Missed crash barrier.");
        }
        await grain.FlushPendingOutboxAsync();
        Snapshot(afterRecovery: true);
        for (var n = 0; n < 2; n++)
        {
            await grain.CommitEnvelopeAsync(dto);
            await grain.FlushPendingOutboxAsync();
            Snapshot();
        }
        return session.Result();
    }
}
