using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// The built-in <c>create_file</c> tool, offered to agents that emit a message with a <c>File</c> or <c>List&lt;File&gt;</c> field.
/// </summary>
internal sealed class FileTools(BudgetGate budget, CorrelationFiles files, OrgEventLog events)
{
    public void AddTo(List<AITool> tools, AgentToolContext turn)
    {
        var (activation, use, _) = turn;
        var agent = activation.Agent;
        var corrId = activation.CorrelationId;

        bool emitsFile = agent.Emits.Any(r => activation.Messages.TryGetValue(r.MsgType, out var md) && OrgFile.HasFileFields(md));
        if (!emitsFile) return;

        var createFileSchema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                filename = new { type = "string", description = "Filename including extension (e.g. 'report.md', 'summary.json', 'data.csv')" },
                media_type = new { type = "string", description = "UTF-8 text MIME type (e.g. 'text/markdown', 'text/plain', 'text/csv', 'application/json')" },
                content = new { type = "string", description = "UTF-8 text content of the file" }
            },
            required = new[] { "filename", "media_type", "content" },
            additionalProperties = false
        });

        tools.Add(new OrgDynamicAIFunction(
            name: "create_file",
            description: "Create a UTF-8 text file in the organization's file store and return its File descriptor (use its 'id' in emit_* calls).",
            schema: createFileSchema,
            handler: async (args, token) =>
            {
                use.CountCall();
                var budAuth = budget.Authorize(corrId);
                if (!budAuth.Allowed)
                    return $"BUDGET_EXCEEDED: {budAuth.Snapshot.BreachReason}";
                var filename = ToolArguments.Extract(args, "filename", "Str")?.ToString() ?? "output.txt";
                var mediaType = ToolArguments.Extract(args, "media_type", "Str")?.ToString() ?? "text/plain";
                var content = ToolArguments.Extract(args, "content", "Str")?.ToString() ?? "";
                if (!OrgFile.IsTextMediaType(mediaType))
                    return $"Rejected: create_file only supports text media types (got '{mediaType}'). Use a declared tool for binary files.";
                try
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(content);
                    var stored = await files.Store.PutBytesAsync(files.Scope, bytes, mediaType, filename, token).ConfigureAwait(false);
                    files.Register(corrId, [stored]);
                    events.RecordFlight(corrId, $"Agent:{agent.Name}", "AGENT_FILE_CREATED",
                        $"id={stored.Id} filename={stored.Filename} media_type={stored.MediaType} size_bytes={stored.SizeBytes}");
                    return JsonSerializer.Serialize(stored.ToDictionary());
                }
                catch (FileStoreException ex)
                {
                    return $"Rejected: {ex.Message}";
                }
            }));
    }
}
