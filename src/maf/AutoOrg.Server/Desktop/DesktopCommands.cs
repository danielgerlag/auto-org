using System.Net.Http.Json;
using System.Text.Json;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

/// <summary>`aorg-server` subcommands for desktop use. Everything else is parsed as server options.</summary>
internal static class DesktopCommands
{
    public const string Usage = """
        Desktop (for AI apps such as Claude, ChatGPT, Antigravity and VS Code):
          aorg-server mcp                  MCP server over stdio; starts the desktop host when needed
          aorg-server --profile desktop    Run the durable per-user desktop host in the foreground
          aorg-server open                 Open the approvals page in your browser
          aorg-server owner reset          Remove your approval passkey; every live organization returns to draft
          aorg-server connect [claude | vscode | antigravity | chatgpt | all] [--dry-run] [--undo]
                                           Add aorg to the AI apps on this computer, or remove it again
          aorg-server service install      Keep organizations running from login, with no AI app open
          aorg-server service status | uninstall [--keep-data | --delete-data]
          aorg-server notifications on | off
                                           Tell you when something needs your decision (on by default)
        """;

    public static async Task<int?> TryRunAsync(string[] args)
    {
        var home = DesktopFiles.ResolveHome();
        try
        {
            switch (args)
            {
                case ["--profile", "desktop", .. var rest] when rest is [] or [DesktopHost.DetachedFlag]:
                    return await DesktopHost.RunAsync(home, detached: rest.Length > 0);
                case [DesktopHost.LaunchFlag, var command, .. var rest]:
                    return DesktopHost.Launch(command, rest);
                case ["--profile", ..]:
                    Console.Error.WriteLine("error: --profile accepts only `desktop`, with no other options.");
                    return 1;
                case ["mcp"]:
                    return await McpStdioServer.RunAsync(home);
                case ["open"]:
                    return await OpenAsync(home);
                case ["owner", "reset", .. var flags]:
                    return await ResetOwnerAsync(home, flags is ["--yes"]);
                case ["service", .. var rest] when rest is not ["--help" or "-h"]:
                    return await DesktopService.RunAsync(home, rest);
                case ["connect", .. var rest] when rest is not ["--help" or "-h"]:
                    return ClientConnect.Run(rest);
                case ["notifications", "on" or "off"]:
                    return DesktopNotifier.Switch(home, args[1] == "on");
                case ["mcp" or "open" or "owner" or "notifications" or "service" or "connect", .. var other]:
                    if (other is ["--help" or "-h"])
                    {
                        Console.WriteLine(Usage);
                        return 0;
                    }
                    Console.Error.WriteLine(Usage);
                    return 1;
                default:
                    return null;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> OpenAsync(string home)
    {
        using var http = DesktopHost.CreateClient(await DesktopHost.EnsureAsync(home, CancellationToken.None));
        using var reply = await http.PostAsJsonAsync("/owner/api/ticket", new { next = "/owner/approvals" });
        reply.EnsureSuccessStatusCode();
        var url = (await reply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;
        Console.WriteLine(url);
        BrowserLauncher.TryOpen(url);
        return 0;
    }

    /// <summary>
    /// Removing the passkey must never approve anything: live orgs go back to draft, and whatever was waiting for the old
    /// owner is discarded, so a new passkey can't answer it.
    /// </summary>
    private static async Task<int> ResetOwnerAsync(string home, bool confirmed)
    {
        if (!confirmed)
        {
            Console.Error.WriteLine("This removes your approval passkey, returns every live organization to draft, and discards everything waiting for approval.");
            Console.Error.Write("Type RESET to continue: ");
            if (Console.ReadLine() != "RESET") return 1;
        }
        using var turn = await DesktopHost.TakeTurnAsync(home, CancellationToken.None);
        using (await DesktopHost.StopAndOwnAsync(home, CancellationToken.None))
        {
            var profile = new DesktopProfile(home, DesktopProfile.PreferredPort);
            using var registry = new JsonDirOrgRegistryStore(profile.RegistryDirectory);
            var tasks = new JsonFileDeferredRoleTaskStore(DesktopProfile.ActorsDirectoryIn(home));
            foreach (var org in await registry.ListAsync())
            {
                foreach (var mode in new[] { OrgDeploymentRecord.DraftMode, OrgDeploymentRecord.LiveMode })
                {
                    var scope = DesktopProfile.StateScope(org, mode);
                    foreach (var task in await tasks.ListAsync(scope, default)) await tasks.TryRemoveAsync(scope, task.TaskId, default);
                }
                if (org.ToolMode == OrgDeploymentRecord.LiveMode)
                    await registry.SaveAsync(org with { ToolMode = OrgDeploymentRecord.DraftMode }, "owner_reset");
            }
            var proposals = new ChangeProposalStore(profile.OwnerDirectory);
            foreach (var p in proposals.List()) proposals.Close(p.Id, ChangeProposal.Superseded, "The owner passkey was reset.");
            File.Delete(OwnerPasskey.PathIn(profile.OwnerDirectory));
        }
        await DesktopService.TryStartAsync(home);
        Console.WriteLine("Passkey removed. You'll set up a new one at the next approval.");
        return 0;
    }
}
