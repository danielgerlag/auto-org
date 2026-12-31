using System.Diagnostics;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// The agent's attenuated Plane 3 tools. Schemas come only from the typed <c>ToolOpDecl.Params</c>.
/// </summary>
internal sealed class ExternalTools(
    IReadOnlyDictionary<string, IOrgToolAdapter> adapters,
    OrgRuntimeConfig config,
    BudgetGate budget,
    CorrelationFiles files,
    OrgEventLog events)
{
    public void AddTo(List<AITool> tools, AgentToolContext turn)
    {
        var (activation, use, _) = turn;
        var agent = activation.Agent;
        var corrId = activation.CorrelationId;

        foreach (var tb in agent.Tools)
        {
            var tdecl = activation.Spec.Tools.First(t => t.Name == tb.ToolName);
            bool denied = activation.Spec.Policies.SelectMany(p => p.Rules.OfType<DenyAgentToolRule>()).Any(r => r.ToolName == tb.ToolName);
            if (denied)
                throw new OrgSecurityViolationException($"OrgFabric Policy Firewall blocked binding '{tb.ToolName}' to agent '{agent.Name}'.");

            var allowedOpNames = tb.AllowedOps is not null
                ? new HashSet<string>(tb.AllowedOps, StringComparer.Ordinal)
                : new HashSet<string>(tdecl.Ops, StringComparer.Ordinal);

            foreach (var opDecl in tdecl.OpDecls.Where(o => allowedOpNames.Contains(o.Name)))
            {
                var props = opDecl.Params.ToDictionary(
                    p => p.Name,
                    p => ToolArguments.FieldSchema(p.TypeName, p.Name));

                var schema = JsonSerializer.SerializeToElement(new
                {
                    type = "object",
                    properties = props,
                    required = opDecl.Params.Where(p => !OrgFile.IsOptionalType(p.TypeName)).Select(p => p.Name).ToArray(),
                    additionalProperties = false
                });

                tools.Add(new OrgDynamicAIFunction(
                    name: $"{tb.ToolName.Replace('.', '_')}_{opDecl.Name}",
                    description: $"Invoke '{tb.ToolName}.{opDecl.Name}' -> {opDecl.ReturnType}.",
                    schema: schema,
                    handler: async (args, token) =>
                    {
                        if (!adapters.TryGetValue(tb.ToolName, out var adapter))
                            throw new InvalidOperationException($"Missing Plane 3 tool adapter '{tb.ToolName}'");

                        var namedArgs = new Dictionary<string, object?>(StringComparer.Ordinal);
                        foreach (var p in opDecl.Params)
                        {
                            var rawVal = ToolArguments.Extract(args, p.Name, p.TypeName);
                            if (OrgFile.ContainsFileType(p.TypeName))
                            {
                                var (resolved, fileErr) = files.ResolveArgument(corrId, p.Name, p.TypeName, rawVal);
                                if (fileErr is not null) return fileErr;
                                namedArgs[p.Name] = resolved;
                            }
                            else
                            {
                                namedArgs[p.Name] = rawVal;
                            }
                        }

                        events.EmitPacket(corrId, agent.Name, tb.ToolName, opDecl.Name, "tool");
                        events.EmitNodeStatus(corrId, tb.ToolName, "active", $"{opDecl.Name} ({agent.Name})");
                        var swOp = Stopwatch.StartNew();
                        var ctx = new OrgCallContext(corrId, agent.Name, CallerKey: activation.ThreadKey);
                        var callerSandbox = use.CallerSandbox;
                        using var callerSbxScope = callerSandbox is not null
                            ? SandboxToolExecutionContext.Push(callerSandbox)
                            : null;
                        using var heldLocks = use.MarkLocksHeld?.Invoke();
                        object? res;
                        double? cost;
                        try
                        {
                            (res, cost) = await budget.InvokeToolAsync(adapter, opDecl.Name, ctx, namedArgs, token);
                        }
                        catch (ToolBudgetExceededException ex)
                        {
                            use.BudgetBreachRecorded = true;
                            return $"BUDGET_EXCEEDED: {ex.Message}";
                        }
                        swOp.Stop();
                        if (OrgFile.ContainsFileType(opDecl.ReturnType))
                        {
                            res = OrgValueTypes.CoerceReturnValue($"{tb.ToolName}.{opDecl.Name}", opDecl.ReturnType, res);
                            files.RegisterReturned(corrId, opDecl.ReturnType, res);
                        }
                        events.EmitPacket(corrId, tb.ToolName, agent.Name, $"{opDecl.Name} done", "tool");
                        events.EmitNodeStatus(corrId, tb.ToolName, "idle", $"{opDecl.Name} ({swOp.ElapsedMilliseconds}ms)");
                        events.RecordFlight(corrId, $"Tool:{tb.ToolName}.{opDecl.Name}", "AGENT_TOOL_CALL",
                            $"caller={agent.Name} ({swOp.ElapsedMilliseconds}ms)", swOp.ElapsedMilliseconds, costUsd: cost);
                        if (res is null) return "OK";
                        if (OrgFile.ContainsFileType(opDecl.ReturnType))
                            return JsonSerializer.Serialize(res);
                        var rawText = res.ToString() ?? "OK";
                        var maxToolChars = config.ResolveCompaction(agent.Name)?.MaxToolResultChars;
                        return maxToolChars is > 0
                            ? CompactingChatClient.TruncateToolResult(rawText, maxToolChars.Value)
                            : rawText;
                    }));
            }
        }
    }
}
