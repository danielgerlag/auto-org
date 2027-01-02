using AutoOrg.Runtime.Maf;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

internal static class CrashProbe
{
    internal static async Task<JsonObject> RunAsync(string? builtin, string? command, JsonObject request,
        TimeSpan timeout, CancellationToken ct)
    {
        var actions = request["actions"]!.AsArray().Select(a => a!.GetValue<string>()).ToArray();
        if (actions is not ["precommit" or "postcommit" or "postapply", "restart", "redeliver", "duplicate"])
            throw new InvalidDataException("Unexpected crash schedule.");

        StdioRuntimeTckAdapter Open() => builtin switch
        {
            "dotnet" => CertificationWorker.Start(timeout),
            "orleans" => AorgCliRunner.OrleansAdapter(timeout),
            _ => new StdioRuntimeTckAdapter(command!, timeout: timeout)
        };
        var directory = Directory.CreateTempSubdirectory("aorg-crash-");
        try
        {
            var parameters = request.DeepClone().AsObject();
            parameters["session"] = directory.Name;
            parameters["point"] = actions[0];
            if (command != null)
                parameters["bundle"] = new ComparisonCase(CrashSession.Source, "", new JsonObject()).Manifest();
            await using (var first = Open())
                await new CrashSession(parameters).KillAtBarrierAsync(first, parameters.DeepClone().AsObject(), ct);

            parameters["point"] = "restart";
            await using var second = Open();
            var response = await second.InvokeAsync("run_model", parameters, ct);
            if (!response.Ok) throw new InvalidOperationException(response.Describe());
            return response.Result!;
        }
        finally { directory.Delete(recursive: true); }
    }
}

public partial class DotNetRuntimeTckAdapter
{
    private sealed class CrashTool(string name, CrashSession session) : IOrgToolAdapter
    {
        public string ToolName => name;
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args,
            CancellationToken ct = default) => session.InvokeAsync(name, ctx.IdempotencyKey, ct);
    }

    private static async Task<TckResponse> RunCrashAsync(JsonObject request, CancellationToken ct)
    {
        var session = new CrashSession(request);
        var bundle = ModelBundle(CrashSession.Source);
        var store = new JsonDirActorStateStore(Path.Combine(session.DirectoryPath, "actors"));
        async Task Snapshot(bool afterRecovery = false)
        {
            var entry = await store.LoadOneAsync("Desk", "K", bundle.Spec.Actors.Single(), ct);
            session.Snapshot(entry?.State.Fields["hits"], entry?.State.ProcessedEnvelopeIds.Count(id => id == "A") ?? 0,
                entry?.PendingBatches.Count ?? 0, afterRecovery);
        }
        if (session.Point == "restart") await Snapshot();
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified,
            new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()),
            [new CrashTool("Gate", session), new CrashTool("Log", session)], new AutoRespondRoleTaskHandler(),
            actorStateStore: store);
        var envelope = new OrgEnvelope("A", "corr", "Client", "Desk", "Work", new Dictionary<string, object?> { ["id"] = "K" });
        if (session.Point != "restart")
        {
            var handoff = await engine.SubmitExternalWithHandoffAsync(envelope, ct);
            await session.PauseAsync("postcommit", ct);
            await engine.DeliverPendingAsync(handoff, ct);
            throw new InvalidOperationException("Missed crash barrier.");
        }
        await engine.RecoverPendingOutboxesAsync(ct);
        await Snapshot(afterRecovery: true);
        for (var n = 0; n < 2; n++)
        {
            var handoff = await engine.SubmitExternalWithHandoffAsync(envelope, ct);
            await engine.DeliverPendingAsync(handoff, ct);
            await Snapshot();
        }
        return new TckResponse(true, session.Result());
    }
}
