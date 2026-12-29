using System.Diagnostics;
using System.Net;

namespace AutoOrg.Server;

/// <summary>
/// Shows one notification with what the operating system already has. The text can come from an organization an agent wrote,
/// so it is only ever passed as data (an argument or an environment variable), never placed in a script.
/// </summary>
internal static class OsNotification
{
    private const string OpenCommand = "aorg-server open";

    // AppleScript's own notifications can't open a page when clicked. That takes a signed helper app.
    public static ProcessStartInfo MacOS(string title, string body) => new("/usr/bin/osascript",
    [
        "-e", "on run argv",
        "-e", "display notification (item 2 of argv) with title (item 1 of argv)",
        "-e", "end run",
        "--", title, $"{body} To see it, run `{OpenCommand}` or ask your AI app for the link."
    ]);

    /// <summary>With an action, notify-send waits and prints the action's name when the notification is clicked.</summary>
    public static ProcessStartInfo Linux(string title, string body, bool clickable)
    {
        // The body is markup, and notify-send also expands backslash escapes in it.
        var text = WebUtility.HtmlEncode($"{body} {(clickable ? "Click to see it, or run" : "To see it, run")} `{OpenCommand}`.").Replace("\\", "\\\\");
        return new("notify-send", ["--app-name=aorg", .. clickable ? ["--action=default=Open"] : Array.Empty<string>(), "--", title, text]);
    }

    /// <summary>A toast that opens the page itself when clicked. It borrows PowerShell's identity, because a toast needs an installed app.</summary>
    public static ProcessStartInfo Windows(string title, string body, string url) => new("powershell.exe",
        ["-NoProfile", "-NonInteractive", "-Command", WindowsScript])
    {
        Environment = { ["AORG_NOTIFY_TITLE"] = title, ["AORG_NOTIFY_BODY"] = $"{body} Click to see it.", ["AORG_NOTIFY_URL"] = url }
    };

    private const string WindowsScript = """
        $ErrorActionPreference = 'Stop'
        $null = [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]
        $null = [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime]
        $xml = New-Object Windows.Data.Xml.Dom.XmlDocument
        $xml.LoadXml('<toast activationType="protocol"><visual><binding template="ToastGeneric"><text/><text/></binding></visual></toast>')
        $xml.DocumentElement.SetAttribute('launch', $env:AORG_NOTIFY_URL)
        $text = $xml.GetElementsByTagName('text')
        $null = $text.Item(0).AppendChild($xml.CreateTextNode($env:AORG_NOTIFY_TITLE))
        $null = $text.Item(1).AppendChild($xml.CreateTextNode($env:AORG_NOTIFY_BODY))
        $app = '{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe'
        [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($app).Show([Windows.UI.Notifications.ToastNotification]::new($xml))
        """;

    /// <summary>Returns once the notification is shown. `AORG_NOTIFY_COMMAND` names another program, called with the title, body and URL.</summary>
    public static async Task ShowAsync(string title, string body, string url)
    {
        var limit = TimeSpan.FromSeconds(20);
        CommandResult result;
        if (Environment.GetEnvironmentVariable("AORG_NOTIFY_COMMAND") is { } custom && !string.IsNullOrWhiteSpace(custom))
            result = await Commands.RunAsync(new ProcessStartInfo(custom, [title, body, url]), limit);
        else if (OperatingSystem.IsMacOS())
            result = await Commands.RunAsync(MacOS(title, body), limit);
        else if (OperatingSystem.IsWindows())
            result = await Commands.RunAsync(Windows(title, body, url), limit);
        else
        {
            _ = WaitForClickAsync(title, body, url);
            return;
        }
        if (result.ExitCode != 0) Console.Error.WriteLine($"[aorg-server] could not show a notification: {result.Output.Trim()}");
    }

    private static async Task WaitForClickAsync(string title, string body, string url)
    {
        try
        {
            var result = await Commands.RunAsync(Linux(title, body, clickable: true), TimeSpan.FromMinutes(30));
            if (result.ExitCode == 0 && result.Output.Trim() == "default") BrowserLauncher.TryOpen(url);
            // Versions of notify-send before 0.8 have no actions.
            else if (result.ExitCode > 0) await Commands.RunAsync(Linux(title, body, clickable: false), TimeSpan.FromSeconds(20));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { Console.Error.WriteLine($"[aorg-server] could not show a notification: {ex.Message}"); }
    }
}
