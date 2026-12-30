using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Maf;

/// <summary>Builds what the model reads: the agent's instructions and the inbound message with its files.</summary>
internal sealed class PromptBuilder(OrgRuntimeConfig config, ScopedMemoryBroker memory, CorrelationFiles files, OrgEventLog events)
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>The directive, attached skills, harness rules and the memory this agent may read.</summary>
    public string BuildInstructions(AgentActivation activation)
    {
        var agent = activation.Agent;
        var sharedMemory = ReadSharedMemory(activation);
        var privateMemory = ReadPrivateMemory(agent);
        var skills = ReadSkills(activation);
        return
            $"{agent.Directive}\n\n" +
            (skills.Count > 0 ? "ATTACHED AGENT SKILLS (follow these procedures carefully):\n" + string.Join("\n\n", skills) + "\n\n" : "") +
            "HARNESS RULES:\n" +
            $"- You are organizational agent '{agent.Name}'. Correlation ID: '{activation.CorrelationId}'.\n" +
            $"- You have a hard turn/tool call budget of {agent.MaxTurns}.\n" +
            "- When your work is ready, you MUST call one of your `emit_*` tools to pass a typed message to the next actor/agent.\n" +
            (privateMemory.Count > 0 ? "\nYOUR PRIVATE MEMORY (invisible to all other agents):\n" + string.Join("\n\n", privateMemory) : "") +
            (sharedMemory.Count > 0 ? "\nSHARED ORGANIZATIONAL MEMORY:\n" + string.Join("\n\n", sharedMemory) : "");
    }

    /// <summary>Instructions to append once the turn's sandbox is bound.</summary>
    public static string SandboxInstructions(ActiveCallerSandbox bound)
        => $"\n\nPORTABLE SANDBOX WORKSPACE:\n- Profile: {bound.Profile.Name} (backend={bound.Sandbox.Backend}, id={bound.Sandbox.SandboxId}, workdir={bound.Sandbox.Workdir})\n- Use your `sandbox_*` tools to read, write, edit, list files, and run commands inside your persistent workspace.";

    /// <summary>The inbound message as text.</summary>
    public static string BuildUserPrompt(AgentActivation activation)
        => $"Inbound Message `{activation.MsgType}` from `{activation.Sender}`:\n{JsonSerializer.Serialize(activation.Payload, Indented)}";

    /// <summary>The inbound message with its attached files inlined, up to the file store's model size limit.</summary>
    public async Task<ChatMessage> BuildUserMessageAsync(AgentActivation activation, string userPrompt, CancellationToken ct)
    {
        var contents = new List<AIContent> { new TextContent(userPrompt) };
        if (!activation.Messages.TryGetValue(activation.MsgType, out var decl) || !OrgFile.HasFileFields(decl))
            return new ChatMessage(ChatRole.User, contents);

        var attached = OrgFile.ExtractFiles(activation.Payload, decl.Fields);
        if (attached.Count == 0)
            return new ChatMessage(ChatRole.User, contents);

        files.Register(activation.CorrelationId, attached.Select(f => f.File));
        foreach (var (fieldName, file) in attached)
            contents.Add(await BuildFileContentAsync(fieldName, file, ct).ConfigureAwait(false));
        return new ChatMessage(ChatRole.User, contents);
    }

    private async Task<AIContent> BuildFileContentAsync(string fieldName, OrgFile file, CancellationToken ct)
    {
        var label = string.IsNullOrEmpty(file.Filename) ? file.Id : file.Filename;
        var maxBytes = files.Store.MaxModelBytes;
        if (file.SizeBytes > maxBytes)
            return new TextContent(
                $"[File '{label}' (field={fieldName}, id={file.Id}, media_type={file.MediaType}, size_bytes={file.SizeBytes}) " +
                $"exceeds max_model_bytes ({maxBytes}); bytes were not inlined.]");
        try
        {
            var loaded = await files.Store.ReadBytesAsync(files.Scope, file.Id, maxBytes, ct).ConfigureAwait(false);
            if (loaded is null)
                return new TextContent(
                    $"[File '{label}' (field={fieldName}, id={file.Id}, media_type={file.MediaType}) was not found in the file store.]");
            if (!OrgFile.IsTextMediaType(file.MediaType))
                return new DataContent(loaded.Value.Bytes, file.MediaType) { Name = label };
            var text = System.Text.Encoding.UTF8.GetString(loaded.Value.Bytes);
            return new TextContent(
                $"--- Attached File '{label}' (field={fieldName}, id={file.Id}, media_type={file.MediaType}) ---\n{text}\n--- End File '{label}' ---");
        }
        catch (FileStoreException ex)
        {
            return new TextContent($"[File '{label}' (field={fieldName}, id={file.Id}) could not be attached: {ex.Message}]");
        }
    }

    private List<string> ReadSharedMemory(AgentActivation activation)
    {
        var agent = activation.Agent;
        var sections = new List<string>();
        foreach (var binding in agent.MemoryGroups)
        {
            var group = activation.Spec.MemoryGroups.First(g => g.Name == binding.GroupName);
            foreach (var (storeName, modes) in group.Grants)
            {
                // The broker checks the active grants. An upgrade since this message was routed must not add to its own.
                if (!modes.Contains("read") || binding.AttenuatedPerms?.Contains("read") == false) continue;
                try
                {
                    var items = memory.ReadCanonical(agent.Name, [binding], storeName);
                    if (items.Count == 0) continue;
                    events.EmitPacket(activation.CorrelationId, storeName, agent.Name, $"read ({items.Count})", "memory");
                    sections.Add($"[Memory:{storeName}]\n- " + string.Join("\n- ", items));
                }
                catch (MemoryAccessDeniedException) { /* revoked since this message was routed */ }
            }
        }
        return sections;
    }

    private List<string> ReadPrivateMemory(AgentDecl agent)
    {
        var sections = new List<string>();
        foreach (var declared in agent.PrivateMemoryDecls)
        {
            try
            {
                var items = memory.ReadPrivate(agent.Name, agent.Name, declared.Name);
                if (items.Count > 0)
                    sections.Add($"[PrivateMemory:{declared.Name}]\n- " + string.Join("\n- ", items));
            }
            catch (MemoryAccessDeniedException) { /* removed by an upgrade since this message was routed */ }
        }
        return sections;
    }

    private List<string> ReadSkills(AgentActivation activation)
    {
        var sections = new List<string>();
        foreach (var name in activation.Agent.SkillNames)
        {
            string? body = null;
            if (config.SkillBindings is not null && config.SkillBindings.TryGetValue(name, out var bound))
            {
                var path = Path.IsPathRooted(bound.SourcePath)
                    ? bound.SourcePath
                    : Path.GetFullPath(Path.Combine(config.BaseDirectory ?? Directory.GetCurrentDirectory(), bound.SourcePath));
                if (File.Exists(path)) body = File.ReadAllText(path);
            }
            body ??= activation.Spec.SkillDecls.FirstOrDefault(s => s.Name == name)?.ResolvedContent;
            if (!string.IsNullOrWhiteSpace(body))
                sections.Add($"### SKILL: {name}\n{body.Trim()}");
        }
        return sections;
    }
}
