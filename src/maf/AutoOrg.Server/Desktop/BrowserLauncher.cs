using System.Diagnostics;

namespace AutoOrg.Server;

internal static class BrowserLauncher
{
    /// <summary>Opens the user's browser. `BROWSER` names another command, as it does for other command-line tools.</summary>
    public static bool TryOpen(string url)
    {
        try
        {
            var custom = Environment.GetEnvironmentVariable("BROWSER");
            var start = !string.IsNullOrWhiteSpace(custom) ? new ProcessStartInfo(custom, [url])
                : OperatingSystem.IsWindows() ? new ProcessStartInfo(url) { UseShellExecute = true }
                : new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open", [url]);
            using var process = Process.Start(start);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            Console.Error.WriteLine($"[aorg-server] could not open a browser: {ex.Message}");
            return false;
        }
    }
}
