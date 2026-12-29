using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Cli;

public static class McpImportCommand
{
    public const string Usage =
        "aorg mcp import (--url <http-mcp-url> | --cmd <command> [--arg <arg>]... | --stdio \"<cmd args...>\" | --bindings <file.toml> --tool <Name> | --mcp-json <file.json> [--server <name>] | -- <cmd> <args...>) [options]\n" +
        "  Introspect an MCP server via JSON-RPC `tools/list` and generate `.aorg` tool definitions (and optional TOML bindings).\n" +
        "  Connection options:\n" +
        "    --url <url>                 Streamable HTTP MCP endpoint\n" +
        "    --header \"Key: Value\"       HTTP header for --url (repeatable)\n" +
        "    --cmd <command>             Stdio MCP server executable (use --arg <v> or -- <args...> for arguments)\n" +
        "    --stdio \"<cmd args...>\"     Stdio MCP server command line\n" +
        "    --env \"KEY=VALUE\"           Environment variable for stdio server (repeatable)\n" +
        "    --cwd <dir>                 Working directory for stdio server\n" +
        "    --bindings <file.toml>      Load an existing `[tools.<Name>]` MCP entry from an aorg TOML file (requires --tool)\n" +
        "    --tool <Name>               Tool section name inside --bindings\n" +
        "    --mcp-json <file.json>      Load a server from a standard `mcp.json` (`mcpServers` or `servers`)\n" +
        "    --server <name>             Server key inside --mcp-json (optional if the file has only one server)\n" +
        "    --timeout <sec>             RPC timeout in seconds (default: 30)\n" +
        "  Generation options:\n" +
        "    --name <ToolName>           Base PascalCase tool name (default: derived from server/tool name)\n" +
        "    --lib-name <LibName>        Override `lib <LibName>` name (default: `<ToolName>Tools`)\n" +
        "    --version <semver>          Library version string (default: `1.0.0`)\n" +
        "    --snippet                   Emit tool declarations without a `lib` header\n" +
        "    --single                    Emit a single `tool <Name>` block instead of splitting by MCP annotations\n" +
        "    --effect <class>            Force all ops to one effect class (pure|readonly|sandboxed|irreversible)\n" +
        "    --default-effect <class>    Effect for unannotated ops (default: sandboxed)\n" +
        "    --include <pat,...>         Include only MCP tools matching exact name or `*` glob (repeatable)\n" +
        "    --exclude <pat,...>         Exclude MCP tools matching exact name or `*` glob (repeatable)\n" +
        "    -o, --out <file.aorg>       Write generated `.aorg` output to a file (default: stdout)\n" +
        "    --emit-bindings <file.toml> Write matching `[tools.<Name>]` TOML bindings to a file\n" +
        "    --json                      Emit structured JSON containing discovered tools, `.aorg`, and TOML bindings";

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            stdout.WriteLine(Usage);
            return 0;
        }

        if (!string.Equals(args[0], "import", StringComparison.OrdinalIgnoreCase))
        {
            stderr.WriteLine($"error: Unknown `aorg mcp` subcommand '{args[0]}'. Expected `import`.");
            stderr.WriteLine(Usage);
            return 1;
        }

        var rest = args[1..];
        int dashDash = Array.IndexOf(rest, "--");
        var cliFlags = dashDash >= 0 ? rest[..dashDash] : rest;
        if (rest.Length == 0 || cliFlags.Any(a => a is "-h" or "--help"))
        {
            stdout.WriteLine(Usage);
            return 0;
        }

        string? url = null;
        string? cmd = null;
        string? stdioLine = null;
        string? bindingsPath = null;
        string? bindingsTool = null;
        string? mcpJsonPath = null;
        string? mcpJsonServer = null;
        string? cwd = null;
        string? nameOverride = null;
        string? libNameOverride = null;
        string version = "1.0.0";
        string? outPath = null;
        string? emitBindingsPath = null;
        bool snippet = false;
        bool single = false;
        bool jsonOutput = false;
        int? timeoutOverride = null;
        EffectKind? forcedEffect = null;
        EffectKind defaultEffect = EffectKind.SandboxedMutating;

        var cmdArgs = new List<string>();
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var include = new List<string>();
        var exclude = new List<string>();

        for (int i = 0; i < rest.Length; i++)
        {
            var tok = rest[i];
            if (tok == "--")
            {
                var tail = rest[(i + 1)..];
                if (tail.Length == 0)
                    return Fail(stderr, "Expected a command or arguments after `--`.");
                if (url is not null || bindingsPath is not null || mcpJsonPath is not null)
                    return Fail(stderr, "`--` arguments can only be used with stdio commands (`--cmd`, `--stdio`, or standalone `-- <cmd> <args...>`).");
                if (cmd is null && stdioLine is null)
                {
                    cmd = tail[0];
                    cmdArgs.AddRange(tail[1..]);
                }
                else
                {
                    cmdArgs.AddRange(tail);
                }
                break;
            }

            string? NextVal(string flag)
            {
                if (i + 1 >= rest.Length)
                    throw new ArgumentException($"Option '{flag}' requires a value.");
                return rest[++i];
            }

            switch (tok)
            {
                case "--url": url = NextVal(tok); break;
                case "--cmd": cmd = NextVal(tok); break;
                case "--arg": cmdArgs.Add(NextVal(tok)!); break;
                case "--stdio": stdioLine = NextVal(tok); break;
                case "--bindings": bindingsPath = NextVal(tok); break;
                case "--tool": bindingsTool = NextVal(tok); break;
                case "--mcp-json": mcpJsonPath = NextVal(tok); break;
                case "--server": mcpJsonServer = NextVal(tok); break;
                case "--cwd": cwd = NextVal(tok); break;
                case "--name": nameOverride = NextVal(tok); break;
                case "--lib-name": libNameOverride = NextVal(tok); break;
                case "--version": version = NextVal(tok)!; break;
                case "-o":
                case "--out": outPath = NextVal(tok); break;
                case "--emit-bindings": emitBindingsPath = NextVal(tok); break;
                case "--snippet": snippet = true; break;
                case "--single": single = true; break;
                case "--json": jsonOutput = true; break;
                case "--timeout":
                    var tRaw = NextVal(tok);
                    if (!int.TryParse(tRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTimeout) || parsedTimeout <= 0)
                        return Fail(stderr, $"Invalid --timeout value '{tRaw}'. Must be a positive integer.");
                    timeoutOverride = parsedTimeout;
                    break;
                case "--effect":
                    if (!TryParseEffect(NextVal(tok)!, out var fe))
                        return Fail(stderr, "Invalid --effect. Expected one of: pure, readonly, sandboxed, irreversible.");
                    forcedEffect = fe;
                    break;
                case "--default-effect":
                    if (!TryParseEffect(NextVal(tok)!, out var de))
                        return Fail(stderr, "Invalid --default-effect. Expected one of: pure, readonly, sandboxed, irreversible.");
                    defaultEffect = de;
                    break;
                case "--header":
                    var h = NextVal(tok)!;
                    var colon = h.IndexOf(':');
                    if (colon <= 0)
                        return Fail(stderr, $"Invalid --header '{h}'. Expected 'Key: Value'.");
                    headers[h[..colon].Trim()] = h[(colon + 1)..].Trim();
                    break;
                case "--env":
                    var kv = NextVal(tok)!;
                    var eq = kv.IndexOf('=');
                    if (eq <= 0)
                        return Fail(stderr, $"Invalid --env '{kv}'. Expected 'KEY=VALUE'.");
                    env[kv[..eq].Trim()] = kv[(eq + 1)..];
                    break;
                case "--include":
                    include.AddRange(SplitCsv(NextVal(tok)!));
                    break;
                case "--exclude":
                    exclude.AddRange(SplitCsv(NextVal(tok)!));
                    break;
                default:
                    return Fail(stderr, $"Unknown option '{tok}'. Run `aorg mcp import --help` for usage.");
            }
        }

        int sourceCount =
            (url is not null ? 1 : 0) +
            (cmd is not null ? 1 : 0) +
            (stdioLine is not null ? 1 : 0) +
            (bindingsPath is not null ? 1 : 0) +
            (mcpJsonPath is not null ? 1 : 0);

        if (sourceCount == 0)
            return Fail(stderr, "Specify an MCP server via --url, --cmd, --stdio, --bindings, --mcp-json, or `-- <cmd> <args...>`.");
        if (sourceCount > 1)
            return Fail(stderr, "Specify only one MCP server source (--url, --cmd, --stdio, --bindings, or --mcp-json).");

        int effectiveTimeout = timeoutOverride ?? 30;
        ToolBindingEntry connectBinding;
        ToolBindingEntry emitBinding;
        string? baseDirectory = null;
        string? inferredName = null;

        if (url is not null)
        {
            connectBinding = new ToolBindingEntry(
                Backend: "mcp",
                Transport: "http",
                Url: url,
                TimeoutSeconds: effectiveTimeout,
                Headers: headers.Count > 0 ? headers : null);
            emitBinding = connectBinding;
            inferredName = InferNameFromUrl(url);
        }
        else if (cmd is not null)
        {
            connectBinding = new ToolBindingEntry(
                Backend: "mcp",
                Transport: "stdio",
                Command: cmd,
                Args: cmdArgs.Count > 0 ? cmdArgs : null,
                WorkingDirectory: cwd,
                TimeoutSeconds: effectiveTimeout,
                Env: env.Count > 0 ? env : null);
            emitBinding = connectBinding;
            inferredName = InferNameFromCommand(cmd, cmdArgs);
        }
        else if (stdioLine is not null)
        {
            var tokens = SplitCommandLine(stdioLine);
            if (tokens.Count == 0)
                return Fail(stderr, "--stdio command line is empty.");
            var sCmd = tokens[0];
            var sArgs = tokens.Skip(1).Concat(cmdArgs).ToList();
            connectBinding = new ToolBindingEntry(
                Backend: "mcp",
                Transport: "stdio",
                Command: sCmd,
                Args: sArgs.Count > 0 ? sArgs : null,
                WorkingDirectory: cwd,
                TimeoutSeconds: effectiveTimeout,
                Env: env.Count > 0 ? env : null);
            emitBinding = connectBinding;
            inferredName = InferNameFromCommand(sCmd, sArgs);
        }
        else if (bindingsPath is not null)
        {
            if (string.IsNullOrWhiteSpace(bindingsTool))
                return Fail(stderr, "--bindings requires --tool <ToolName>.");
            var fullBindings = Path.GetFullPath(bindingsPath);
            baseDirectory = Path.GetDirectoryName(fullBindings);
            var cfg = OrgBindingsLoader.LoadFile(fullBindings);
            if (!cfg.ToolBindings.TryGetValue(bindingsTool, out var found))
                return Fail(stderr, $"Tool '[tools.{bindingsTool}]' not found in '{bindingsPath}'.");
            if (!string.Equals(found.Backend, "mcp", StringComparison.OrdinalIgnoreCase))
                return Fail(stderr, $"Tool '[tools.{bindingsTool}]' has backend '{found.Backend}', expected 'mcp'.");

            var rawCfg = OrgBindingsLoader.ParseRaw(File.ReadAllText(fullBindings));
            var rawFound = rawCfg.ToolBindings.TryGetValue(bindingsTool, out var rf) ? rf : found;

            connectBinding = MergeOverrides(found, headers, env, cwd, timeoutOverride);
            emitBinding = MergeOverrides(rawFound, headers, env, cwd, timeoutOverride);
            inferredName = bindingsTool;
        }
        else
        {
            var fullJson = Path.GetFullPath(mcpJsonPath!);
            baseDirectory = Path.GetDirectoryName(fullJson);
            (connectBinding, emitBinding, inferredName) = LoadFromMcpJson(fullJson, mcpJsonServer, headers, env, cwd, effectiveTimeout);
        }

        McpServerCatalog catalog;
        using (var adapter = new McpToolAdapter(nameOverride ?? inferredName ?? "McpServer", connectBinding, baseDirectory))
        {
            catalog = await adapter.ListToolsAsync(ct).ConfigureAwait(false);
        }

        var baseName = McpAorgGenerator.ToPascalIdent(
            !string.IsNullOrWhiteSpace(nameOverride) ? nameOverride
            : !string.IsNullOrWhiteSpace(inferredName) ? inferredName
            : !string.IsNullOrWhiteSpace(catalog.ServerName) ? catalog.ServerName
            : "Mcp");

        var options = new McpImportOptions(
            BaseName: baseName,
            LibName: libNameOverride,
            Version: version,
            Snippet: snippet,
            SingleTool: single,
            ForcedEffect: forcedEffect,
            DefaultEffect: defaultEffect,
            Include: include.Count > 0 ? include : null,
            Exclude: exclude.Count > 0 ? exclude : null);

        var result = McpAorgGenerator.Generate(catalog, emitBinding, options);
        if (result.ImportedOps == 0)
            return Fail(stderr, catalog.Tools.Count == 0
                ? "MCP server returned 0 tools from `tools/list`."
                : $"All {catalog.Tools.Count} MCP tool(s) were filtered out by --include / --exclude.");

        if (!string.IsNullOrWhiteSpace(outPath))
        {
            var fullOut = Path.GetFullPath(outPath);
            var dir = Path.GetDirectoryName(fullOut);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(fullOut, result.AorgSource, new UTF8Encoding(false), ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(emitBindingsPath))
        {
            var fullB = Path.GetFullPath(emitBindingsPath);
            var dir = Path.GetDirectoryName(fullB);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(fullB, result.BindingsToml, new UTF8Encoding(false), ct).ConfigureAwait(false);
        }

        if (jsonOutput)
        {
            var payload = new
            {
                serverName = catalog.ServerName,
                serverVersion = catalog.ServerVersion,
                totalServerTools = result.TotalServerTools,
                importedOps = result.ImportedOps,
                tools = result.Tools.Select(t => new
                {
                    name = t.Name,
                    effect = McpAorgGenerator.FormatEffect(t.Effect),
                    ops = t.Ops.Select(o => new { aorgName = o.AorgName, remoteName = o.RemoteName, signature = o.Signature }),
                    opMap = t.OpMap
                }),
                aorg = result.AorgSource,
                bindingsToml = result.BindingsToml,
                outPath = outPath is not null ? Path.GetFullPath(outPath) : null,
                bindingsPath = emitBindingsPath is not null ? Path.GetFullPath(emitBindingsPath) : null
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        if (string.IsNullOrWhiteSpace(outPath))
        {
            stdout.Write(result.AorgSource);
        }
        else
        {
            var toolNames = string.Join(", ", result.Tools.Select(t => $"{t.Name} ({McpAorgGenerator.FormatEffect(t.Effect)}, {t.Ops.Count} op(s))"));
            stdout.WriteLine($"Generated {result.ImportedOps} op(s) across {result.Tools.Count} tool(s): {toolNames}");
            stdout.WriteLine($"  .aorg    -> {Path.GetFullPath(outPath)}");
            if (!string.IsNullOrWhiteSpace(emitBindingsPath))
                stdout.WriteLine($"  bindings -> {Path.GetFullPath(emitBindingsPath)}");
        }

        return 0;
    }

    internal static (ToolBindingEntry ConnectBinding, ToolBindingEntry EmitBinding, string ServerName) LoadFromMcpJson(
        string path,
        string? serverName,
        IReadOnlyDictionary<string, string> extraHeaders,
        IReadOnlyDictionary<string, string> extraEnv,
        string? cwdOverride,
        int timeoutSec)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"MCP config file not found: '{path}'", path);

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        JsonElement serversObj;
        if (root.TryGetProperty("mcpServers", out var ms) && ms.ValueKind == JsonValueKind.Object)
            serversObj = ms;
        else if (root.TryGetProperty("servers", out var vs) && vs.ValueKind == JsonValueKind.Object)
            serversObj = vs;
        else
            throw new FormatException($"'{path}' must contain a top-level 'mcpServers' or 'servers' object.");

        var entries = serversObj.EnumerateObject().ToList();
        if (entries.Count == 0)
            throw new FormatException($"No MCP servers defined in '{path}'.");

        JsonProperty chosen;
        if (string.IsNullOrWhiteSpace(serverName))
        {
            if (entries.Count == 1)
                chosen = entries[0];
            else
                throw new FormatException($"Multiple MCP servers found in '{path}' ({string.Join(", ", entries.Select(e => e.Name))}). Pass --server <name>.");
        }
        else
        {
            var match = entries.FirstOrDefault(e => string.Equals(e.Name, serverName, StringComparison.OrdinalIgnoreCase));
            if (match.Value.ValueKind == JsonValueKind.Undefined)
                throw new FormatException($"MCP server '{serverName}' not found in '{path}'. Available: {string.Join(", ", entries.Select(e => e.Name))}");
            chosen = match;
        }

        var cfg = chosen.Value;
        if (cfg.ValueKind != JsonValueKind.Object)
            throw new FormatException($"MCP server entry '{chosen.Name}' in '{path}' must be a JSON object.");

        string? rawUrl = cfg.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        string? rawCommand = cfg.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        string? rawCwd = cwdOverride ?? (cfg.TryGetProperty("cwd", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null);

        List<string>? rawArgs = null;
        if (cfg.TryGetProperty("args", out var aEl) && aEl.ValueKind == JsonValueKind.Array)
            rawArgs = aEl.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();

        var rawEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        if (cfg.TryGetProperty("env", out var eEl) && eEl.ValueKind == JsonValueKind.Object)
            foreach (var p in eEl.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) rawEnv[p.Name] = p.Value.GetString()!;
        foreach (var (k, v) in extraEnv) rawEnv[k] = v;

        var rawHeaders = new Dictionary<string, string>(StringComparer.Ordinal);
        if (cfg.TryGetProperty("headers", out var hEl) && hEl.ValueKind == JsonValueKind.Object)
            foreach (var p in hEl.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) rawHeaders[p.Name] = p.Value.GetString()!;
        foreach (var (k, v) in extraHeaders) rawHeaders[k] = v;

        if (!string.IsNullOrWhiteSpace(rawUrl))
        {
            var connect = new ToolBindingEntry(
                Backend: "mcp",
                Transport: "http",
                Url: ExpandMcpJsonEnv(rawUrl),
                TimeoutSeconds: timeoutSec,
                Headers: rawHeaders.Count > 0 ? rawHeaders.ToDictionary(kv => kv.Key, kv => ExpandMcpJsonEnv(kv.Value), StringComparer.Ordinal) : null);
            var emit = new ToolBindingEntry(
                Backend: "mcp",
                Transport: "http",
                Url: NormalizeMcpJsonEnvForToml(rawUrl),
                TimeoutSeconds: timeoutSec,
                Headers: rawHeaders.Count > 0 ? rawHeaders.ToDictionary(kv => kv.Key, kv => NormalizeMcpJsonEnvForToml(kv.Value), StringComparer.Ordinal) : null);
            return (connect, emit, chosen.Name);
        }

        if (!string.IsNullOrWhiteSpace(rawCommand))
        {
            var connect = new ToolBindingEntry(
                Backend: "mcp",
                Transport: "stdio",
                Command: ExpandMcpJsonEnv(rawCommand),
                Args: rawArgs is { Count: > 0 } ? rawArgs.Select(ExpandMcpJsonEnv).ToList() : null,
                WorkingDirectory: rawCwd is not null ? ExpandMcpJsonEnv(rawCwd) : null,
                TimeoutSeconds: timeoutSec,
                Env: rawEnv.Count > 0 ? rawEnv.ToDictionary(kv => kv.Key, kv => ExpandMcpJsonEnv(kv.Value), StringComparer.Ordinal) : null);
            var emit = new ToolBindingEntry(
                Backend: "mcp",
                Transport: "stdio",
                Command: NormalizeMcpJsonEnvForToml(rawCommand),
                Args: rawArgs is { Count: > 0 } ? rawArgs.Select(NormalizeMcpJsonEnvForToml).ToList() : null,
                WorkingDirectory: rawCwd is not null ? NormalizeMcpJsonEnvForToml(rawCwd) : null,
                TimeoutSeconds: timeoutSec,
                Env: rawEnv.Count > 0 ? rawEnv.ToDictionary(kv => kv.Key, kv => NormalizeMcpJsonEnvForToml(kv.Value), StringComparer.Ordinal) : null);
            return (connect, emit, chosen.Name);
        }

        throw new FormatException($"MCP server '{chosen.Name}' in '{path}' must specify either 'url' or 'command'.");
    }

    private static string ExpandMcpJsonEnv(string value)
    {
        if (!value.Contains("${", StringComparison.Ordinal)) return value;
        return Regex.Replace(value, @"\$\{(?:env:)?([A-Za-z_][A-Za-z0-9_]*)\}", m =>
        {
            var v = Environment.GetEnvironmentVariable(m.Groups[1].Value);
            return !string.IsNullOrEmpty(v) ? v : m.Value;
        });
    }

    private static string NormalizeMcpJsonEnvForToml(string value)
        => !value.Contains("${env:", StringComparison.Ordinal)
            ? value
            : Regex.Replace(value, @"\$\{env:([A-Za-z_][A-Za-z0-9_]*)\}", "${$1}");

    private static ToolBindingEntry MergeOverrides(
        ToolBindingEntry original,
        IReadOnlyDictionary<string, string> extraHeaders,
        IReadOnlyDictionary<string, string> extraEnv,
        string? cwdOverride,
        int? timeoutOverride)
    {
        var headers = original.Headers is not null
            ? new Dictionary<string, string>(original.Headers, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in extraHeaders) headers[k] = v;

        var env = original.Env is not null
            ? new Dictionary<string, string>(original.Env, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in extraEnv) env[k] = v;

        return original with
        {
            WorkingDirectory = cwdOverride ?? original.WorkingDirectory,
            TimeoutSeconds = timeoutOverride ?? original.TimeoutSeconds,
            Headers = headers.Count > 0 ? headers : null,
            Env = env.Count > 0 ? env : null
        };
    }

    private static bool TryParseEffect(string raw, out EffectKind effect)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "pure": effect = EffectKind.Pure; return true;
            case "readonly" or "read_only": effect = EffectKind.ReadOnly; return true;
            case "sandboxed" or "sandboxed_mutating": effect = EffectKind.SandboxedMutating; return true;
            case "irreversible" or "external_irreversible": effect = EffectKind.ExternalIrreversible; return true;
            default: effect = EffectKind.SandboxedMutating; return false;
        }
    }

    private static IEnumerable<string> SplitCsv(string raw)
        => raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static List<string> SplitCommandLine(string commandLine)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        char quoteChar = '\0';

        for (int i = 0; i < commandLine.Length; i++)
        {
            var ch = commandLine[i];
            if (inQuotes)
            {
                if (ch == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] == quoteChar)
                {
                    current.Append(quoteChar);
                    i++;
                }
                else if (ch == quoteChar)
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch is '"' or '\'')
            {
                inQuotes = true;
                quoteChar = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
            result.Add(current.ToString());
        return result;
    }

    private static string? InferNameFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Host is "localhost" or "127.0.0.1" or "::1") return null;
        var hostParts = uri.Host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var core = hostParts.FirstOrDefault(p => p is not ("www" or "api" or "mcp"));
        return core ?? hostParts.FirstOrDefault();
    }

    private static string? InferNameFromCommand(string command, IReadOnlyList<string> args)
    {
        var exe = Path.GetFileNameWithoutExtension(command);
        if (exe is "npx" or "uvx" or "node" or "python" or "python3" or "dotnet" or "docker")
        {
            var pkg = args.FirstOrDefault(a => !a.StartsWith('-') && !a.Contains('='));
            if (!string.IsNullOrWhiteSpace(pkg))
            {
                var leaf = pkg.Split('/', '\\').Last();
                leaf = Path.GetFileNameWithoutExtension(leaf);
                leaf = Regex.Replace(leaf, "^(server-|mcp-server-|mcp-)", "", RegexOptions.IgnoreCase);
                return leaf;
            }
        }
        return exe;
    }

    private static int Fail(TextWriter stderr, string message)
    {
        stderr.WriteLine($"error: {message}");
        return 1;
    }
}
