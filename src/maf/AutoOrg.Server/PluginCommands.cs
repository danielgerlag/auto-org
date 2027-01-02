namespace AutoOrg.Server;

internal static class PluginCommands
{
    private const string Usage = """
        aorg-server plugin install <local.zip> --sha256 <trusted-hash> [--plugin-dir <root>]
        aorg-server plugin pull <id> <version> --sha256 <trusted-zip-hash> [--registry <host/path>] [--plugin-dir <root>]
        aorg-server plugin verify --all [--plugin-dir <root>]
        aorg-server plugin verify --bindings <file.toml> [--plugin-dir <root>]
        aorg-server plugin inspect <id> [--plugin-dir <root>]
        aorg-server plugin dependencies [--plugin-dir <root>]
        aorg-server plugin doctor [--plugin-dir <root>]
        aorg-server plugin lock --lock <file.json> <trusted.zip> ... [--registry <registry>]
        aorg-server plugin restore --lock <file.json> --plugin-dir <new-root>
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
            if (args is ["lock", "--lock", var file, .. var archives])
            {
                string? destinationRegistry = null;
                if (archives is [.. var inputs, "--registry", var prefix])
                {
                    destinationRegistry = prefix;
                    archives = inputs;
                }
                if (archives.Length == 0 || archives.Any(a => a.StartsWith("--", StringComparison.Ordinal)))
                    throw new InvalidDataException("Supply trusted plugin ZIPs and an optional trailing --registry.");
                PluginLockfile.Create(file, archives, destinationRegistry);
                output.WriteLine($"Wrote {file}");
                return 0;
            }
            if (args is ["verify", "--bindings", var bindings])
            {
                var parsed = AutoOrg.Core.OrgBindingsLoader.LoadFile(bindings);
                var config = AutoOrg.Runtime.OrgRuntimeConfig.FromBindings(parsed, Path.GetDirectoryName(Path.GetFullPath(bindings)));
                PluginRequirements.For(config).Verify(root, output);
                return 0;
            }
            if (args is ["inspect", var inspectId])
            {
                var packages = ServerPlugins.Catalog(root);
                PluginCatalog.Index(packages);
                var package = packages.SingleOrDefault(p => p.Id == inspectId)
                    ?? throw new InvalidDataException($"Unknown plugin '{inspectId}'.");
                output.WriteLine(System.Text.Json.JsonSerializer.Serialize(package,
                    new System.Text.Json.JsonSerializerOptions(PluginPackages.Json) { WriteIndented = true }));
                return 0;
            }
            if (args is ["dependencies"] or ["doctor"])
            {
                var packages = ServerPlugins.Catalog(root);
                var owners = PluginCatalog.Index(packages);
                var plan = PluginCatalog.Resolve(packages, null);
                foreach (var p in plan)
                {
                    var source = ServerPlugins.Bundled.Contains(p) ? "bundled" : "installed";
                    output.WriteLine($"{p.Id} {p.Version} ({source})");
                    if (p.Requires is { } requires)
                        foreach (var (export, needs) in requires)
                            foreach (var need in needs) output.WriteLine($"  {export} -> {need} ({owners[need].Id})");
                }
                if (args[0] == "doctor")
                {
                    var providers = ServerPlugins.LoadSelected(root, null, null, packages, plan);
                    foreach (var item in PluginDiagnostics.Snapshot(providers))
                        output.WriteLine($"{item.Id} registered in {item.RegistrationMs} ms");
                    output.WriteLine($"Verified {plan.Count} packages. Resources were not started.");
                }
                return 0;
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
                case ["restore", "--lock", var lockfile]:
                    foreach (var restored in PluginLockfile.Restore(root, lockfile))
                        output.WriteLine($"Installed {restored.Id} {restored.Version}");
                    break;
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
                                   or ArgumentException or FormatException or OverflowException or NotSupportedException or AutoOrg.Core.OrgBindingsValidationException
                                   or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or InvalidOperationException)
        {
            error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }
}
