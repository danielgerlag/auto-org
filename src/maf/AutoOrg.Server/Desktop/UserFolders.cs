namespace AutoOrg.Server;

internal enum DesktopOs { MacOS, Linux, Windows }

/// <summary>Where this user's apps keep their settings. Read from the environment, so a test can point it somewhere else.</summary>
internal sealed record UserFolders(DesktopOs Os, string Home, string RoamingAppData, string LocalAppData, string XdgConfig, string? CodexHome = null, string? CopilotHome = null)
{
    public static UserFolders Current()
    {
        var os = OperatingSystem.IsWindows() ? DesktopOs.Windows : OperatingSystem.IsMacOS() ? DesktopOs.MacOS : DesktopOs.Linux;
        static string? Variable(string name) => Environment.GetEnvironmentVariable(name) is { } v && !string.IsNullOrWhiteSpace(v) ? v : null;
        var home = Variable(os == DesktopOs.Windows ? "USERPROFILE" : "HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new UserFolders(os, home,
            Variable("APPDATA") ?? Path.Combine(home, "AppData", "Roaming"),
            Variable("LOCALAPPDATA") ?? Path.Combine(home, "AppData", "Local"),
            Variable("XDG_CONFIG_HOME") ?? Path.Combine(home, ".config"),
            Variable("CODEX_HOME"), Variable("COPILOT_HOME"));
    }

    /// <summary>The per-user, roaming settings folder of a desktop app.</summary>
    public string AppSettings(params string[] parts) => Path.Combine([Os switch
    {
        DesktopOs.Windows => RoamingAppData,
        DesktopOs.MacOS => Path.Combine(Home, "Library", "Application Support"),
        _ => XdgConfig
    }, .. parts]);
}
