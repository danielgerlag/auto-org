using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Maf;

/// <summary>Pure local <c>decide_&lt;DecisionName&gt;</c> simulation tools.</summary>
internal sealed class DecisionTools(OrgRuntimeConfig config, OrgEventLog events)
{
    public void AddTo(List<AITool> tools, AgentToolContext turn)
    {
        var activation = turn.Activation;
        var agent = activation.Agent;
        var corrId = activation.CorrelationId;

        foreach (var decName in agent.Decisions)
        {
            var dec = activation.Decisions[decName];
            var props = dec.Params.ToDictionary(
                p => p.Name,
                p => (object)new { type = ToolArguments.JsonType(p.TypeName), description = $"{p.Name} ({p.TypeName})" });
            var schema = JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = props,
                required = dec.Params.Select(p => p.Name).ToArray(),
                additionalProperties = false
            });

            tools.Add(new OrgDynamicAIFunction(
                name: $"decide_{dec.Name}",
                description: $"Evaluate pure organizational decision table '{dec.Name}' without side effects.",
                schema: schema,
                handler: (args, _) =>
                {
                    var dEnv = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var p in dec.Params)
                        dEnv[p.Name] = ToolArguments.Extract(args, p.Name, p.TypeName);
                    var res = ExprEvaluator.EvaluateDecision(dec, dEnv, config.TunableOverrides, activation.Decisions);
                    var formatted = res switch
                    {
                        ISet<object?> => JsonSerializer.Serialize(OrgValueTypes.JsonProjection(res)),
                        IEnumerable<string> s => "[" + string.Join(",", s) + "]",
                        _ => res?.ToString() ?? "null"
                    };
                    events.EmitPacket(corrId, agent.Name, dec.Name, "sim_decide", "decide");
                    events.RecordFlight(corrId, $"Agent:{agent.Name}", "AGENT_DECIDE_SIM", $"{dec.Name} => {formatted}");
                    return ValueTask.FromResult<object?>(formatted);
                }));
        }
    }
}
