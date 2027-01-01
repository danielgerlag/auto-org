namespace AutoOrg.Server;

internal static class PluginCommands
{
    private const string Usage = """
        aorg-server plugin install <local.zip> --sha256 <trusted-hash> [--plugin-dir <root>]
        aorg-server plugin list [--plugin-dir <root>]
        aorg-server plugin remove <id> [--plugin-dir <root>]
        Set AORG_PLUGIN_DIR if --plugin-dir is omitted. Stop the server before changes.
        """;

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args is ["--help"] or ["-h"])
        {
            output.WriteLine(Usage);
            return 0;
        }
        try
        {
            var root = Environment.GetEnvironmentVariable("AORG_PLUGIN_DIR");
            if (args is [.. var rest, "--plugin-dir", var directory])
            {
                root = directory;
                args = rest;
            }
            if (string.IsNullOrWhiteSpace(root))
                throw new InvalidDataException("Specify --plugin-dir or AORG_PLUGIN_DIR.");
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            switch (args)
            {
                case ["install", var archive, "--sha256", var checksum]:
                    var installed = PluginPackages.Install(root, archive, checksum);
                    output.WriteLine($"Installed {installed.Id} {installed.Version}");
                    break;
                case ["list"]:
                    foreach (var plugin in PluginPackages.List(root))
                        output.WriteLine($"{plugin.Id}\t{plugin.Version}\t{plugin.EntryAssembly}");
                    break;
                case ["remove", var id]:
                    PluginPackages.Remove(root, id);
                    output.WriteLine($"Removed {id}");
                    break;
                default:
                    error.WriteLine(Usage);
                    return 1;
            }
            return 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
                                   or ArgumentException or NotSupportedException)
        {
            error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }
}
