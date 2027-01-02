using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Maf;

/// <summary>Typed <c>emit_&lt;Msg&gt;_to_&lt;Target&gt;</c> tools for the routes an agent declares.</summary>
internal sealed class EmitTools(OrgRuntimeConfig config, BudgetGate budget, CorrelationFiles files, OrgEventLog events)
{
    public void AddTo(List<AITool> tools, AgentToolContext turn)
    {
        var (activation, use, delivery) = turn;
        var agent = activation.Agent;
        var corrId = activation.CorrelationId;
        int emitOrdinal = 0;

        foreach (var route in agent.Emits)
        {
            var mdecl = activation.Messages[route.MsgType];
            foreach (var target in route.Targets)
            {
                var props = mdecl.Fields.ToDictionary(
                    f => f.Name,
                    f => ToolArguments.EmitFieldSchema(activation.Spec, f.TypeName, f.Name));

                var schema = JsonSerializer.SerializeToElement(new
                {
                    type = "object",
                    properties = props,
                    required = mdecl.Fields.Where(f => !OrgFile.IsOptionalType(f.TypeName)).Select(f => f.Name).ToArray(),
                    additionalProperties = false
                });

                tools.Add(new OrgDynamicAIFunction(
                    name: $"emit_{route.MsgType}_to_{target}",
                    description: $"Emit typed message '{route.MsgType}' to '{target}'.",
                    schema: schema,
                    handler: (args, _) =>
                    {
                        var outMap = new Dictionary<string, object?>(StringComparer.Ordinal);
                        foreach (var f in mdecl.Fields)
                        {
                            var rawVal = ToolArguments.ExtractEmitted(activation.Spec, args, f.Name, f.TypeName);
                            if (OrgFile.ContainsFileType(f.TypeName))
                            {
                                var (resolved, fileErr) = files.ResolveArgument(corrId, f.Name, f.TypeName, rawVal);
                                if (fileErr is not null)
                                {
                                    events.RecordFlight(corrId, $"Agent:{agent.Name}", "AGENT_EMIT_REJECTED", $"{route.MsgType} -> {target}: {fileErr}");
                                    return ValueTask.FromResult<object?>(fileErr);
                                }
                                outMap[f.Name] = resolved;
                            }
                            else
                            {
                                outMap[f.Name] = rawVal;
                            }
                        }
                        if (config.PinAgentCorrelationKeys
                            && PinCorrelationKeys(mdecl, activation.Payload, outMap) is { } rejection)
                        {
                            events.RecordFlight(corrId, $"Agent:{agent.Name}", "AGENT_EMIT_REJECTED", $"{route.MsgType} -> {target}: {rejection}");
                            return ValueTask.FromResult<object?>(rejection);
                        }
                        try
                        {
                            OrgValueTypes.ValidateEmittedPayload(activation.Spec, mdecl, outMap);
                            outMap = OrgValueTypes.CoercePayload(outMap, mdecl);
                        }
                        catch (OrgValueTypeException ex)
                        {
                            var msg = $"Rejected: {ex.Message}";
                            events.RecordFlight(corrId, $"Agent:{agent.Name}", "AGENT_EMIT_REJECTED", $"{route.MsgType} -> {target}: {msg}");
                            return ValueTask.FromResult<object?>(msg);
                        }
                        if (Volatile.Read(ref emitOrdinal) > 0 && !budget.Authorize(corrId).Allowed)
                        {
                            use.BudgetBreachRecorded = true;
                            return ValueTask.FromResult<object?>("BUDGET_EXCEEDED: correlation budget reached before continuation emit");
                        }
                        if (!budget.TryReserveAgentStep(corrId))
                        {
                            use.CapReason ??= $"MaxAgentSteps={budget.MaxAgentStepsPerCorrelation}";
                            return ValueTask.FromResult<object?>($"MAX_AGENT_STEPS: correlation '{corrId}' reached MaxAgentSteps={budget.MaxAgentStepsPerCorrelation}");
                        }
                        // A redelivered activation re-emits the same ids, so receiving actors dedup the replay.
                        var ordinal = Interlocked.Increment(ref emitOrdinal);
                        var emittedEnv = new OrgEnvelope(
                            EnvelopeId: EnvelopeId(agent.Name, activation.EnvelopeId, ordinal),
                            CorrelationId: corrId,
                            Sender: agent.Name,
                            Target: target,
                            MsgType: route.MsgType,
                            Payload: outMap);
                        use.RecordEmit(emittedEnv);
                        events.RecordFlight(corrId, $"Agent:{agent.Name}", "AGENT_EMIT", $"{route.MsgType}({OrgEventLog.FormatPayload(outMap)}) -> {target}");
                        if (delivery.Emit(emittedEnv)) events.EmitPacket(corrId, agent.Name, target, route.MsgType, "message");
                        return ValueTask.FromResult<object?>($"Queued {route.MsgType} -> {target}");
                    }));
            }
        }
    }

    internal static string EnvelopeId(string agentName, string inboundEnvelopeId, int ordinal)
        => "agt_" + ActorStateCodec.Digest("autoorg.agent_emit.v1", agentName, inboundEnvelopeId,
            ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture))[..32];

    /// <summary>
    /// Pins each outbound <c>Id</c> field to the same-named, non-empty inbound field: fills omitted
    /// values in place and returns a rejection message when the model chose a different key.
    /// </summary>
    internal static string? PinCorrelationKeys(
        MsgDecl outbound,
        IReadOnlyDictionary<string, object?>? inboundPayload,
        IDictionary<string, object?> outMap)
    {
        if (inboundPayload is null) return null;
        foreach (var f in outbound.Fields)
        {
            if (!string.Equals(f.TypeName, "Id", StringComparison.Ordinal)) continue;
            if (!inboundPayload.TryGetValue(f.Name, out var pinnedRaw)) continue;
            var pinned = pinnedRaw?.ToString();
            if (string.IsNullOrEmpty(pinned)) continue;
            outMap.TryGetValue(f.Name, out var givenRaw);
            var given = givenRaw?.ToString();
            if (string.IsNullOrEmpty(given))
                outMap[f.Name] = pinned;
            else if (!string.Equals(given, pinned, StringComparison.Ordinal))
                return $"Rejected: field '{f.Name}' is pinned to the inbound correlation key '{pinned}' (got '{given}'). Re-emit with {f.Name}='{pinned}'.";
        }
        return null;
    }
}
