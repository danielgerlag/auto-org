using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Maf;

/// <summary><c>private_write_&lt;Memory&gt;</c> tools, scoped to the calling agent.</summary>
internal sealed class PrivateMemoryTools(ScopedMemoryBroker memory, OrgEventLog events)
{
    public void AddTo(List<AITool> tools, AgentToolContext turn)
    {
        var (activation, use, _) = turn;
        var agent = activation.Agent;
        var corrId = activation.CorrelationId;

        foreach (var pm in agent.PrivateMemoryDecls)
        {
            var writeSchema = JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new
                {
                    key = new { type = "string", description = "Short key for this private memory entry" },
                    value = new { type = "string", description = "Private note/value invisible to all other agents" }
                },
                required = new[] { "key", "value" },
                additionalProperties = false
            });

            tools.Add(new OrgDynamicAIFunction(
                name: $"private_write_{pm.Name}",
                description: $"Write to your isolated private_memory '{pm.Name}' ({pm.Kind}). Invisible to all sibling agents.",
                schema: writeSchema,
                handler: (args, _) =>
                {
                    use.CountCall();
                    var k = ToolArguments.Extract(args, "key", "Str")?.ToString() ?? corrId;
                    var v = ToolArguments.Extract(args, "value", "Str")?.ToString() ?? "";
                    memory.WritePrivate(agent.Name, agent.Name, pm.Name, k, v);
                    events.RecordFlight(corrId, $"PrivateMem:{agent.Name}.{pm.Name}", "PRIVATE_MEMORY_WRITE", $"{k}={v}");
                    return ValueTask.FromResult<object?>($"Saved to private_memory {pm.Name}[{k}].");
                }));
        }
    }
}

/// <summary>
/// Shared memory tools (query, graph, write, propose), limited to what the store supports and the agent's
/// <c>memory_groups</c> grant.
/// </summary>
internal sealed class SharedMemoryTools(ScopedMemoryBroker memory, OrgEventLog events)
{
    public void AddTo(List<AITool> tools, AgentToolContext turn)
    {
        var activation = turn.Activation;
        foreach (var group in activation.Agent.MemoryGroups)
        {
            var granted = activation.Spec.MemoryGroups.First(g => g.Name == group.GroupName);
            foreach (var (storeName, modes) in granted.Grants)
            {
                bool Can(string mode) => modes.Contains(mode) && (group.AttenuatedPerms is null || group.AttenuatedPerms.Contains(mode));
                bool canRead = Can("read"), canWrite = Can("write");
                // An upgrade may have removed the store since this message was routed.
                if (!memory.TryGetSharedBackend(storeName, out var backend)) continue;
                var store = new SharedStore(group, storeName, activation.Spec.Memories.FirstOrDefault(m => m.Name == storeName)?.Kind, backend);

                if (canRead && store.Kind is MemoryKind.Semantic or MemoryKind.Graph) AddQuery(tools, turn, store);

                // Graph tools need both the grant and a backend that implements the capability.
                if (canRead && backend is IGraphTraversalCapability) AddGraphTraversal(tools, turn, store);
                if (canWrite && backend is IGraphMutationCapability) AddGraphEdges(tools, turn, store);
                if (canWrite && backend is IGraphLineageCapability) AddGraphSupersede(tools, turn, store);
                if (canRead && backend is IGraphLineageCapability) AddGraphReview(tools, turn, store);

                if (canWrite) AddWrite(tools, turn, store);
                if (Can("propose")) AddPropose(tools, turn, store);
            }
        }
    }

    private sealed record SharedStore(MemoryGroupBinding Group, string Name, MemoryKind? Kind, IMemoryStoreBackend Backend);

    private void AddQuery(List<AITool> tools, AgentToolContext turn, SharedStore store)
    {
        var (activation, use, _) = turn;
        var (agent, corrId) = (activation.Agent, activation.CorrelationId);
        var (mgb, storeName, memKind, sharedBackend) = store;
        bool hasGraphTraversal = sharedBackend is IGraphTraversalCapability;
        var qSchema = hasGraphTraversal
            ? JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Search query text (optional when kind or tag is supplied)" },
                    kind = new { type = "string", description = "Optional node kind filter (e.g. claim)" },
                    tag = new { type = "string", description = "Optional tag filter" }
                },
                additionalProperties = false
            })
            : JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new { query = new { type = "string", description = memKind == MemoryKind.Graph ? "Knowledge graph search query" : "Semantic search query" } },
                required = new[] { "query" },
                additionalProperties = false
            });
        tools.Add(new OrgDynamicAIFunction(
            name: $"query_memory_{storeName}",
            description: memKind == MemoryKind.Graph
                ? $"Search knowledge graph shared memory '{storeName}'."
                : $"Run semantic vector similarity search over shared memory '{storeName}'.",
            schema: qSchema,
            handler: (args, _) =>
            {
                use.CountCall();
                var q = ToolArguments.Extract(args, "query", "Str")?.ToString() ?? "";
                IReadOnlyList<string> hits;
                if (hasGraphTraversal)
                {
                    var kFilter = ToolArguments.Extract(args, "kind", "Str")?.ToString();
                    var tFilter = ToolArguments.Extract(args, "tag", "Str")?.ToString();
                    hits = memory.QueryGraphFiltered(agent.Name, [mgb], storeName, q, kFilter, tFilter, topK: 5);
                }
                else
                {
                    hits = memory.QueryCanonical(agent.Name, [mgb], storeName, q, topK: 3);
                }
                events.EmitPacket(corrId, storeName, agent.Name, $"search ({hits.Count})", "memory");
                events.RecordFlight(corrId, $"Memory:{storeName}", "MEMORY_SEARCH", $"q='{q}' -> {hits.Count} hits");
                return ValueTask.FromResult<object?>(string.Join("\n", hits));
            }));
    }

    private void AddGraphTraversal(List<AITool> tools, AgentToolContext turn, SharedStore store)
    {
        var (activation, use, _) = turn;
        var (agent, corrId) = (activation.Agent, activation.CorrelationId);
        var (mgb, storeName, _, _) = store;
        var nbSchema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                node_id = new { type = "string", description = "UUID of the starting node" },
                direction = new { type = "string", description = "Traversal direction: out, in, or both (default both)" },
                edge_label = new { type = "string", description = "Optional exact case-sensitive edge label filter" },
                depth = new { type = "integer", description = "Hop depth (default 1)" }
            },
            required = new[] { "node_id" },
            additionalProperties = false
        });
        tools.Add(new OrgDynamicAIFunction(
            name: $"graph_neighbors_{storeName}",
            description: $"Traverse connected neighbor nodes in graph memory '{storeName}'.",
            schema: nbSchema,
            handler: (args, _) =>
            {
                use.CountCall();
                var nid = ToolArguments.Extract(args, "node_id", "Str")?.ToString() ?? "";
                var dir = ToolArguments.Extract(args, "direction", "Str")?.ToString();
                var elbl = ToolArguments.Extract(args, "edge_label", "Str")?.ToString();
                var depthObj = ToolArguments.Extract(args, "depth", "Int");
                int depth = depthObj is int d && d > 0 ? d : 1;
                var nbs = memory.GetGraphNeighbors(agent.Name, [mgb], storeName, nid, string.IsNullOrWhiteSpace(dir) ? "both" : dir, elbl, depth);
                events.EmitPacket(corrId, storeName, agent.Name, $"neighbors ({nbs.Count})", "memory");
                events.RecordFlight(corrId, $"Memory:{storeName}", "MEMORY_GRAPH_NEIGHBORS", $"node={nid} -> {nbs.Count} neighbor(s)");
                return ValueTask.FromResult<object?>(nbs.Count == 0
                    ? "No connected neighbors found."
                    : string.Join("\n", nbs.Select(n => $"- [{n.Label} | id={n.Id}] {n.Body}")));
            }));
    }

    private void AddGraphEdges(List<AITool> tools, AgentToolContext turn, SharedStore store)
    {
        var (activation, use, _) = turn;
        var (agent, corrId) = (activation.Agent, activation.CorrelationId);
        var (mgb, storeName, _, _) = store;
        var edgeSchema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                from_node_id = new { type = "string", description = "Source node UUID" },
                edge_label = new { type = "string", description = "Directed relationship label" },
                to_node_id = new { type = "string", description = "Target node UUID" }
            },
            required = new[] { "from_node_id", "edge_label", "to_node_id" },
            additionalProperties = false
        });
        tools.Add(new OrgDynamicAIFunction(
            name: $"graph_link_{storeName}",
            description: $"Add a directed labeled edge between two nodes in graph memory '{storeName}'.",
            schema: edgeSchema,
            handler: (args, _) =>
            {
                use.CountCall();
                var f = ToolArguments.Extract(args, "from_node_id", "Str")?.ToString() ?? "";
                var l = ToolArguments.Extract(args, "edge_label", "Str")?.ToString() ?? "";
                var t = ToolArguments.Extract(args, "to_node_id", "Str")?.ToString() ?? "";
                var commit = memory.LinkGraphNodes(agent.Name, [mgb], storeName, f, l, t);
                events.EmitPacket(corrId, agent.Name, storeName, $"link ({l})", "memory");
                events.RecordFlight(corrId, $"Memory:{storeName}", "MEMORY_GRAPH_LINK", $"{f} -[{l}]-> {t} ({commit})");
                return ValueTask.FromResult<object?>($"Linked {f} -[{l}]-> {t} (commit={commit}).");
            }));
        tools.Add(new OrgDynamicAIFunction(
            name: $"graph_unlink_{storeName}",
            description: $"Remove a directed labeled edge between two nodes in graph memory '{storeName}'.",
            schema: edgeSchema,
            handler: (args, _) =>
            {
                use.CountCall();
                var f = ToolArguments.Extract(args, "from_node_id", "Str")?.ToString() ?? "";
                var l = ToolArguments.Extract(args, "edge_label", "Str")?.ToString() ?? "";
                var t = ToolArguments.Extract(args, "to_node_id", "Str")?.ToString() ?? "";
                var commit = memory.UnlinkGraphNodes(agent.Name, [mgb], storeName, f, l, t);
                events.EmitPacket(corrId, agent.Name, storeName, $"unlink ({l})", "memory");
                events.RecordFlight(corrId, $"Memory:{storeName}", "MEMORY_GRAPH_UNLINK", $"{f} -[{l}]-> {t} ({commit})");
                return ValueTask.FromResult<object?>($"Unlinked {f} -[{l}]-> {t} (commit={commit}).");
            }));
    }

    private void AddGraphSupersede(List<AITool> tools, AgentToolContext turn, SharedStore store)
    {
        var (activation, use, _) = turn;
        var (agent, corrId) = (activation.Agent, activation.CorrelationId);
        var (mgb, storeName, _, _) = store;
        var supSchema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                old_node_id = new { type = "string", description = "UUID of the existing node to supersede" },
                label = new { type = "string", description = "Label for the replacement node" },
                body = new { type = "string", description = "Updated body content for the replacement node" },
                source_uri = new { type = "string", description = "Optional citation URL" }
            },
            required = new[] { "old_node_id", "label", "body" },
            additionalProperties = false
        });
        tools.Add(new OrgDynamicAIFunction(
            name: $"graph_supersede_{storeName}",
            description: $"Supersede an outdated claim in graph memory '{storeName}' with a new replacement node preserving lineage.",
            schema: supSchema,
            handler: (args, _) =>
            {
                use.CountCall();
                var oldId = ToolArguments.Extract(args, "old_node_id", "Str")?.ToString() ?? "";
                var lbl = ToolArguments.Extract(args, "label", "Str")?.ToString() ?? "";
                var body = ToolArguments.Extract(args, "body", "Str")?.ToString() ?? "";
                var uri = ToolArguments.Extract(args, "source_uri", "Str")?.ToString();
                var (newId, commit) = memory.SupersedeGraphNode(agent.Name, [mgb], storeName, oldId, lbl, body, uri);
                events.EmitPacket(corrId, agent.Name, storeName, $"supersede ({oldId})", "memory");
                events.RecordFlight(corrId, $"Memory:{storeName}", "MEMORY_GRAPH_SUPERSEDE", $"{oldId} -> {newId} ({commit})");
                return ValueTask.FromResult<object?>($"Superseded {oldId} with {newId} (commit={commit}).");
            }));
    }

    private void AddGraphReview(List<AITool> tools, AgentToolContext turn, SharedStore store)
    {
        var (activation, use, _) = turn;
        var (agent, corrId) = (activation.Agent, activation.CorrelationId);
        var (mgb, storeName, _, _) = store;
        var revSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, additionalProperties = false });
        tools.Add(new OrgDynamicAIFunction(
            name: $"graph_review_{storeName}",
            description: $"List expired, disputed, overdue, or superseded nodes in graph memory '{storeName}'.",
            schema: revSchema,
            handler: (_, _) =>
            {
                use.CountCall();
                var items = memory.ListGraphReviewItems(agent.Name, [mgb], storeName);
                events.EmitPacket(corrId, storeName, agent.Name, $"review ({items.Count})", "memory");
                events.RecordFlight(corrId, $"Memory:{storeName}", "MEMORY_GRAPH_REVIEW", $"{items.Count} item(s)");
                return ValueTask.FromResult<object?>(items.Count == 0 ? "No review items." : string.Join("\n- ", items));
            }));
    }

    private void AddWrite(List<AITool> tools, AgentToolContext turn, SharedStore store)
    {
        var (activation, use, _) = turn;
        var (agent, corrId) = (activation.Agent, activation.CorrelationId);
        var (mgb, storeName, _, _) = store;
        var wSchema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                key = new { type = "string", description = "Record key" },
                value = new { type = "string", description = "Record value" }
            },
            required = new[] { "key", "value" },
            additionalProperties = false
        });
        tools.Add(new OrgDynamicAIFunction(
            name: $"write_memory_{storeName}",
            description: $"Upsert an entry into shared memory '{storeName}'.",
            schema: wSchema,
            handler: (args, _) =>
            {
                use.CountCall();
                var k = ToolArguments.Extract(args, "key", "Str")?.ToString() ?? corrId;
                var v = ToolArguments.Extract(args, "value", "Str")?.ToString() ?? "";
                events.EmitPacket(corrId, agent.Name, storeName, $"write ({k})", "memory");
                memory.WriteCanonical(agent.Name, [mgb], storeName, k, v);
                events.BroadcastMemorySnapshot(memory, storeName, corrId);
                events.RecordFlight(corrId, $"Agent:{agent.Name}", "MEMORY_WRITE", $"{storeName}[{k}]={v}");
                return ValueTask.FromResult<object?>($"Wrote {storeName}[{k}].");
            }));
    }

    private void AddPropose(List<AITool> tools, AgentToolContext turn, SharedStore store)
    {
        var (activation, use, _) = turn;
        var (agent, corrId) = (activation.Agent, activation.CorrelationId);
        var (mgb, storeName, _, _) = store;
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { lesson = new { type = "string", description = "Concise reusable lesson to propose for curation" } },
            required = new[] { "lesson" },
            additionalProperties = false
        });

        tools.Add(new OrgDynamicAIFunction(
            name: $"propose_memory_{storeName}",
            description: $"Propose an entry to shared memory '{storeName}' staging queue (curated before becoming canonical).",
            schema: schema,
            handler: (args, _) =>
            {
                use.CountCall();
                var text = ToolArguments.Extract(args, "lesson", "Str")?.ToString() ?? "";
                events.EmitPacket(corrId, agent.Name, storeName, "propose (quarantine)", "memory");
                memory.Propose(agent.Name, [mgb], storeName, text);
                var view = events.BroadcastMemorySnapshot(memory, storeName, corrId);
                events.EmitNodeStatus(corrId, storeName, "waiting_role", $"Staged ({view?.Staged.Count})");
                events.RecordFlight(corrId, $"Agent:{agent.Name}", "MEMORY_PROPOSE", $"{storeName}: {text}");
                return ValueTask.FromResult<object?>("Staged in quarantine for curation.");
            }));
    }
}
