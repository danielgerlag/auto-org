namespace AutoOrg.Server;

internal static class PluginCommands
{
    private const string Usage = """
        aorg-server plugin install <local.zip> --sha256 <trusted-hash> [--plugin-dir <root>]
        aorg-server plugin pull <id> <version> --sha256 <trusted-zip-hash> [--registry <host/path>] [--plugin-dir <root>]
        aorg-server plugin verify --all [--plugin-dir <root>]
        aorg-server plugin schema <kind:name> [--plugin-dir <root>]
        aorg-server plugin list --bundled
        aorg-server plugin list [--plugin-dir <root>]
        aorg-server plugin remove <id> [--plugin-dir <root>]
        Pull uses ORAS and AORG_PLUGIN_REGISTRY (default ghcr.io/danielgerlag/auto-org/plugins).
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
            if (args is ["list", "--bundled"])
            {
                foreach (var package in ServerPlugins.Bundled)
                    output.WriteLine($"{package.Id}\t{package.Version}\t{string.Join(", ", package.Exports)}");
                return 0;
            }
            var registry = Environment.GetEnvironmentVariable("AORG_PLUGIN_REGISTRY") ?? PluginRegistry.Default;
            if (args is ["pull", .., "--registry", var value])
            {
                registry = value;
                args = args[..^2];
            }
            if (args is ["verify", "--all"])
            {
                ServerPlugins.Load(root, verified: (package, export) => output.WriteLine($"Verified {export} ({package})"));
                return 0;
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
                case ["pull", var id, var version, "--sha256", var pin]:
                    var pulled = PluginRegistry.Pull(root, registry, id, version, pin);
                    output.WriteLine($"Installed {pulled.Id} {pulled.Version}");
                    break;
                case ["schema", var export]:
                    var schemas = PluginPackages.List(root).Where(p => p.Schemas?.ContainsKey(export) == true).ToArray();
                    if (schemas.Length != 1) throw new InvalidDataException($"Expected one installed schema for '{export}'.");
                    output.WriteLine(schemas[0].Schemas![export].GetRawText());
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
                                   or ArgumentException or NotSupportedException or AutoOrg.Core.OrgBindingsValidationException
                                   or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or InvalidOperationException)
        {
            error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }
}
