using System.Diagnostics;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

/// <summary>Runs the judges, read-only tools and externs an actor turn waits for before it commits, and records them.</summary>
internal sealed class PreCommitEffects(
    OrgRuntimeConfig config,
    ModelDriverSet drivers,
    IReadOnlyDictionary<string, IOrgToolAdapter> tools,
    IOrgExternDispatcher? externs,
    BudgetGate budget,
    CorrelationFiles files,
    OrgEventLog events)
{
    /// <param name="callerKey">The actor key, or null when the actor declares none.</param>
    public Task<object?> ExecuteAsync(
        BundleVersion version, string correlationId, string actorName, string? callerKey, PreCommitEffect effect, CancellationToken ct)
        => effect switch
        {
            EvalJudgeEffect judge => EvaluateJudgeAsync(version, correlationId, actorName, judge, ct),
            InvokePreCommitToolEffect call => InvokeToolAsync(version, correlationId, actorName, callerKey, call, ct),
            InvokeExternFnEffect call => InvokeExternAsync(correlationId, actorName, call, ct),
            _ => throw new NotSupportedException($"Unknown pre-commit effect: {effect}")
        };

    private async Task<object?> EvaluateJudgeAsync(
        BundleVersion version, string corrId, string actorName, EvalJudgeEffect effect, CancellationToken ct)
    {
        var judge = effect.JudgeDecl ?? version.Judges.GetValueOrDefault(effect.JudgeName)
            ?? throw new OrgConfigurationException($"Unknown judge '{effect.JudgeName}'.");
        using var activity = OrgTelemetry.Source.StartActivity("org.judge");
        activity?.SetTag("org.name", version.Spec.Name);
        activity?.SetTag("org.correlation_id", corrId);
        activity?.SetTag("org.actor", actorName);
        activity?.SetTag("org.judge", judge.Name);
        events.EmitPacket(corrId, actorName, judge.Name, "judge", "judge");
        if (!config.TryResolveDecisionTier(judge.DecisionTier, out var tier))
            throw new OrgConfigurationException($"Missing DecisionTier binding for '{judge.DecisionTier}' (required by judge '{judge.Name}').");
        var driver = drivers.FindJudge(tier);
        activity?.SetTag("org.provider", driver.Name);
        activity?.SetTag("org.model", tier.Deployment);
        events.EmitNodeStatus(corrId, judge.Name, "active", $"evaluating {driver.Name}...");
        var result = await driver.EvaluateJudgeAsync(judge, effect.Evidence, ct).ConfigureAwait(false);
        var costUsd = budget.ComputeModelCostUsd(judge.DecisionTier, result.InputTokens, result.OutputTokens, isJudge: true);
        budget.Tracker.RecordModelUsage(corrId, judge.DecisionTier, result.InputTokens, result.OutputTokens, explicitUsd: costUsd ?? 0.0);
        activity?.SetTag("org.latency_ms", result.LatencyMs);
        activity?.SetTag("org.summary", result.RawTelemetrySummary);
        events.EmitPacket(corrId, judge.Name, actorName, $"{result.LatencyMs}ms", "judge");
        events.EmitNodeStatus(corrId, judge.Name, "success", result.RawTelemetrySummary);
        events.RecordFlight(corrId, $"Judge:{judge.Name}", "JUDGE_EVAL",
            result.RawTelemetrySummary, result.LatencyMs, result.InputTokens, result.OutputTokens, costUsd);
        return result.JudgmentValue;
    }

    private async Task<object?> InvokeToolAsync(
        BundleVersion version, string corrId, string actorName, string? callerKey, InvokePreCommitToolEffect call, CancellationToken ct)
    {
        if (!tools.TryGetValue(call.ToolName, out var tool))
            throw new OrgConfigurationException($"Missing Plane 3 tool adapter for '{call.ToolName}'.");

        events.EmitPacket(corrId, actorName, call.ToolName, call.OpName, "tool");
        events.EmitNodeStatus(corrId, call.ToolName, "active", call.OpName);
        var clock = Stopwatch.StartNew();
        var (result, costUsd) = await budget.InvokeToolAsync(
            tool, call.OpName, new OrgCallContext(corrId, actorName, CallerKey: callerKey), call.NamedArgs, ct).ConfigureAwait(false);
        clock.Stop();
        if (version.Spec.Tools.FirstOrDefault(t => t.Name == call.ToolName)?.OpDecls.FirstOrDefault(o => o.Name == call.OpName) is { } op)
        {
            if (OrgFile.ContainsFileType(op.ReturnType))
                files.RegisterReturned(corrId, op.ReturnType, result);
            else if (tool.ReturnsText)
                result = OrgValueTypes.DecodeTextResult(op.ReturnType, result);
        }

        var failed = result?.ToString()?.StartsWith("Failed", StringComparison.OrdinalIgnoreCase) == true;
        events.EmitPacket(corrId, call.ToolName, actorName, failed ? "Failed" : "OK", "tool");
        events.EmitNodeStatus(corrId, call.ToolName, failed ? "error" : "success", failed ? "Failed" : $"{call.OpName} ({clock.ElapsedMilliseconds}ms)");
        events.RecordFlight(corrId, $"Tool:{call.ToolName}.{call.OpName}", "ACTOR_TOOL_CALL",
            $"caller={actorName} => {result}", clock.ElapsedMilliseconds, costUsd: costUsd);
        return result;
    }

    private async Task<object?> InvokeExternAsync(string corrId, string actorName, InvokeExternFnEffect call, CancellationToken ct)
    {
        var name = call.ExternDecl.Name;
        if (externs is null)
            throw new OrgConfigurationException($"Actor '{actorName}' invoked extern fn '{name}' but no Plane 3 extern dispatcher was registered.");

        var clock = Stopwatch.StartNew();
        var result = await externs.InvokeAsync(name, new OrgCallContext(corrId, actorName), call.NamedArgs, ct).ConfigureAwait(false);
        clock.Stop();
        if (OrgFile.ContainsFileType(call.ExternDecl.ReturnType))
            files.RegisterReturned(corrId, call.ExternDecl.ReturnType, result);
        events.RecordFlight(corrId, $"Extern:{name}", "EXTERN_FN_CALL", $"=> {result}", clock.ElapsedMilliseconds);
        return result;
    }
}
