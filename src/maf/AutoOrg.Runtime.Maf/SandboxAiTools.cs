using System.ComponentModel;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// Builds capability-jailed <see cref="AIFunction"/> tools backed by an <see cref="IAgentSandbox"/>
/// so MAF, Orleans, and GitHub Copilot SDK agents all operate inside the exact same portable workspace.
/// </summary>
public static class SandboxAiTools
{
    public static IList<AITool> Build(
        IAgentSandbox sandbox,
        IFileStore? fileStore,
        string fileScope,
        Action<string, string>? onAudit = null,
        Action<OrgFile>? onFileCreated = null,
        SandboxProfileEntry? profile = null)
    {
        var tools = new List<AITool>();

        var sbxDesc = string.Equals(sandbox.Backend, "local_dir", StringComparison.OrdinalIgnoreCase)
            ? "Run a shell command in the agent's trusted local workspace directory (host process; not OS-isolated)."
            : "Run a shell command inside the agent's portable isolated sandbox workspace.";
        tools.Add(AIFunctionFactory.Create(
            async ([Description("Shell command to execute inside the portable sandbox workspace")] string command,
                   [Description("Optional relative working directory inside /workspace")] string? working_directory = null,
                   [Description("Timeout in seconds (default 60, max 300)")] int? timeout_sec = null,
                   CancellationToken ct = default) =>
            {
                try
                {
                    var res = await sandbox.ExecAsync(
                        new SandboxExecRequest(command, working_directory, Math.Clamp(timeout_sec ?? 60, 1, 300)),
                        ct).ConfigureAwait(false);
                    var scrubbed = SandboxSecretScrubber.ScrubExecResult(res, profile);
                    onAudit?.Invoke("SANDBOX_EXEC", $"exit={scrubbed.ExitCode} ms={scrubbed.DurationMs} cmd={command}");
                    return JsonSerializer.Serialize(new
                    {
                        exit_code = scrubbed.ExitCode,
                        stdout = scrubbed.Stdout,
                        stderr = scrubbed.Stderr,
                        duration_ms = scrubbed.DurationMs,
                        timed_out = scrubbed.TimedOut
                    });
                }
                catch (SandboxException ex)
                {
                    return $"ERROR ({ex.Code}): {ex.Message}";
                }
            },
            name: "sandbox_exec",
            description: sbxDesc));

        tools.Add(AIFunctionFactory.Create(
            async ([Description("Relative path inside /workspace (default '.')")] string? path = null, CancellationToken ct = default) =>
            {
                try
                {
                    var items = await sandbox.ListFilesAsync(string.IsNullOrWhiteSpace(path) ? "." : path, ct).ConfigureAwait(false);
                    return JsonSerializer.Serialize(items.Select(i => new
                    {
                        path = i.Path,
                        is_directory = i.IsDirectory,
                        size_bytes = i.SizeBytes,
                        read_only = i.ReadOnly
                    }));
                }
                catch (SandboxException ex) { return $"ERROR ({ex.Code}): {ex.Message}"; }
            },
            name: "sandbox_list_files",
            description: "List files and directories inside the agent's portable sandbox workspace."));

        tools.Add(AIFunctionFactory.Create(
            async ([Description("Relative path inside /workspace to read")] string path, CancellationToken ct) =>
            {
                try { return await sandbox.ReadFileTextAsync(path, ct: ct).ConfigureAwait(false); }
                catch (SandboxException ex) { return $"ERROR ({ex.Code}): {ex.Message}"; }
            },
            name: "sandbox_read_file",
            description: "Read a UTF-8 text file from the agent's portable sandbox workspace."));

        tools.Add(AIFunctionFactory.Create(
            async ([Description("Relative path inside /workspace to write")] string path,
                   [Description("UTF-8 content to write")] string content,
                   CancellationToken ct) =>
            {
                try
                {
                    await sandbox.WriteFileTextAsync(path, content, ct).ConfigureAwait(false);
                    return $"Wrote {path} ({content.Length} chars).";
                }
                catch (SandboxException ex) { return $"ERROR ({ex.Code}): {ex.Message}"; }
            },
            name: "sandbox_write_file",
            description: "Write or overwrite a UTF-8 file inside the agent's portable sandbox workspace."));

        tools.Add(AIFunctionFactory.Create(
            async ([Description("Relative path inside /workspace to edit")] string path,
                   [Description("Exact substring to replace")] string old_text,
                   [Description("Replacement text")] string new_text,
                   CancellationToken ct) =>
            {
                try
                {
                    var ok = await sandbox.EditFileAsync(path, old_text, new_text, ct).ConfigureAwait(false);
                    return ok ? $"Edited {path}." : $"No match found for old_text in {path}.";
                }
                catch (SandboxException ex) { return $"ERROR ({ex.Code}): {ex.Message}"; }
            },
            name: "sandbox_edit_file",
            description: "Replace an exact substring inside a file in the agent's portable sandbox workspace."));

        tools.Add(AIFunctionFactory.Create(
            async ([Description("Relative path inside /workspace to delete")] string path, CancellationToken ct) =>
            {
                try
                {
                    var deleted = await sandbox.DeleteFileAsync(path, ct).ConfigureAwait(false);
                    return deleted ? $"Deleted {path}." : $"Not found: {path}.";
                }
                catch (SandboxException ex) { return $"ERROR ({ex.Code}): {ex.Message}"; }
            },
            name: "sandbox_delete_file",
            description: "Delete a file or directory inside the agent's portable sandbox workspace."));

        if (fileStore is not null)
        {
            tools.Add(AIFunctionFactory.Create(
                async ([Description("Relative path inside /workspace to publish into the org file store")] string path,
                       [Description("MIME media type (e.g. text/plain, application/json, image/png)")] string? media_type,
                       CancellationToken ct) =>
                {
                    try
                    {
                        var bytes = await sandbox.ReadFileBytesAsync(path, fileStore.MaxBytes, ct).ConfigureAwait(false);
                        var stored = await fileStore.PutBytesAsync(fileScope, bytes, media_type ?? "application/octet-stream", Path.GetFileName(path), ct).ConfigureAwait(false);
                        onFileCreated?.Invoke(stored);
                        return JsonSerializer.Serialize(stored);
                    }
                    catch (SandboxException ex) { return $"ERROR ({ex.Code}): {ex.Message}"; }
                },
                name: "sandbox_publish_file",
                description: "Publish a file from the sandbox workspace into the org's FileStore and return its File descriptor."));
        }

        return tools;
    }
}
