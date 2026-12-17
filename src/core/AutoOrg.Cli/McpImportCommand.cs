using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Cli;

public sealed record McpImportOptions(
    string BaseName,
    string? LibName = null,
    string Version = "1.0.0",
    bool Snippet = false,
    bool SingleTool = false,
    EffectKind? ForcedEffect = null,
    EffectKind DefaultEffect = EffectKind.SandboxedMutating,
    IReadOnlyList<string>? Include = null,
    IReadOnlyList<string>? Exclude = null);

public sealed record GeneratedToolOpSummary(
    string AorgName,
    string RemoteName,
    string Signature);

public sealed record GeneratedToolSummary(
    string Name,
    EffectKind Effect,
    IReadOnlyList<GeneratedToolOpSummary> Ops,
    IReadOnlyDictionary<string, string> OpMap);

public sealed record McpImportResult(
    string AorgSource,
    string BindingsToml,
    IReadOnlyList<GeneratedToolSummary> Tools,
    int TotalServerTools,
    int ImportedOps);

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
        "    --snippet                   Emit bare `tool { ... }` blocks instead of wrapping in `lib { ... }`\n" +
        "    --single                    Emit a single `tool <Name>` block instead of splitting by MCP annotations\n" +
        "    --effect <class>            Force all ops to one effect class (pure|read_only|sandboxed_mutating|external_irreversible)\n" +
        "    --default-effect <class>    Effect for unannotated ops (default: sandboxed_mutating)\n" +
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
                        return Fail(stderr, "Invalid --effect. Expected one of: pure, read_only, sandboxed_mutating, external_irreversible.");
                    forcedEffect = fe;
                    break;
                case "--default-effect":
                    if (!TryParseEffect(NextVal(tok)!, out var de))
                        return Fail(stderr, "Invalid --default-effect. Expected one of: pure, read_only, sandboxed_mutating, external_irreversible.");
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
            case "read_only": effect = EffectKind.ReadOnly; return true;
            case "sandboxed_mutating": effect = EffectKind.SandboxedMutating; return true;
            case "external_irreversible": effect = EffectKind.ExternalIrreversible; return true;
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

public static class McpAorgGenerator
{
    private static readonly HashSet<string> ReservedKeywords = new(StringComparer.Ordinal)
    {
        "actor", "agent", "always", "append", "as", "budget", "by", "call", "curate", "decide",
        "decision", "decreases", "deny", "domain", "drop", "effect", "else", "emit", "ensures",
        "enum", "escalate", "eventually", "extern", "fair_delivery", "false", "fn", "forall",
        "from", "if", "implies", "import", "in", "init", "invariant", "judge", "keyed_by",
        "learn", "let", "lib", "map", "matching", "memory", "memory_group", "migrate", "msg",
        "must_be_preceded_by", "on", "on_hash", "op", "ops", "org", "policy", "propose",
        "require", "assign", "return", "role", "role_task", "skill", "stash_until", "state",
        "steps", "temporal", "tool", "true", "tunable", "under", "verify", "version", "when",
        "whenever", "within", "world"
    };

    private static readonly EffectKind[] EffectOrder =
    [
        EffectKind.Pure,
        EffectKind.ReadOnly,
        EffectKind.SandboxedMutating,
        EffectKind.ExternalIrreversible
    ];

    public static McpImportResult Generate(
        McpServerCatalog catalog,
        ToolBindingEntry sourceBinding,
        McpImportOptions options)
    {
        var baseName = ToPascalIdent(options.BaseName);
        var libName = ToPascalIdent(string.IsNullOrWhiteSpace(options.LibName) ? $"{baseName}Tools" : options.LibName);

        var filtered = catalog.Tools
            .Where(t => MatchesFilters(t.Name, options.Include, options.Exclude))
            .ToList();

        var buckets = new Dictionary<EffectKind, List<McpToolDescriptor>>();
        foreach (var tool in filtered)
        {
            var eff = ClassifyEffect(tool, options);
            if (!buckets.TryGetValue(eff, out var list))
            {
                list = [];
                buckets[eff] = list;
            }
            list.Add(tool);
        }

        var generatedTools = new List<(string Name, EffectKind Effect, List<McpToolDescriptor> Tools)>();
        if (options.SingleTool || options.ForcedEffect is not null || buckets.Count <= 1)
        {
            if (filtered.Count > 0)
            {
                var eff = options.ForcedEffect
                    ?? (buckets.Count == 1 ? buckets.Keys.First() : options.DefaultEffect);
                generatedTools.Add((baseName, eff, filtered));
            }
        }
        else
        {
            foreach (var eff in EffectOrder)
            {
                if (!buckets.TryGetValue(eff, out var list) || list.Count == 0) continue;
                var suffix = eff switch
                {
                    EffectKind.Pure => "Pure",
                    EffectKind.ReadOnly => "Read",
                    EffectKind.SandboxedMutating => "Mutate",
                    EffectKind.ExternalIrreversible => "Irreversible",
                    _ => ""
                };
                generatedTools.Add(($"{baseName}{suffix}", eff, list));
            }
        }

        var aorg = new StringBuilder();
        var toml = new StringBuilder();
        var summaries = new List<GeneratedToolSummary>();
        var indent = options.Snippet ? "" : "  ";

        var serverLabel = !string.IsNullOrWhiteSpace(catalog.ServerName)
            ? $"{catalog.ServerName}{(string.IsNullOrWhiteSpace(catalog.ServerVersion) ? "" : $" v{catalog.ServerVersion}")}"
            : sourceBinding.Url ?? sourceBinding.Command ?? "mcp";
        aorg.AppendLine($"// Generated by `aorg mcp import` from MCP server: {SanitizeComment(serverLabel)}");
        toml.AppendLine($"# Generated by `aorg mcp import` for MCP server: {SanitizeComment(serverLabel)}");

        if (!options.Snippet)
        {
            aorg.AppendLine($"lib {libName} version \"{EscapeString(options.Version)}\" {{");
        }

        int totalImported = 0;
        for (int ti = 0; ti < generatedTools.Count; ti++)
        {
            var (toolName, effect, ops) = generatedTools[ti];
            if (ti > 0) aorg.AppendLine();

            aorg.AppendLine($"{indent}tool {toolName} {{");
            aorg.AppendLine($"{indent}  effect: {FormatEffect(effect)}");

            var usedOpNames = new HashSet<string>(StringComparer.Ordinal);
            var opMap = new Dictionary<string, string>(StringComparer.Ordinal);
            var opSummaries = new List<GeneratedToolOpSummary>();

            foreach (var desc in ops)
            {
                var aorgOp = MakeUniqueIdent(SanitizeIdent(desc.Name, "op"), usedOpNames);
                if (!string.Equals(aorgOp, desc.Name, StringComparison.Ordinal))
                    opMap[aorgOp] = desc.Name;

                if (!string.IsNullOrWhiteSpace(desc.Description))
                    aorg.AppendLine($"{indent}  // {SanitizeComment(desc.Description, 140)}");

                var (paramList, notes) = BuildParams(desc.InputSchema);
                if (notes.Count > 0)
                    aorg.AppendLine($"{indent}  // schema notes: {SanitizeComment(string.Join("; ", notes), 140)}");

                var sig = $"op {aorgOp}({paramList}) -> Str";
                aorg.AppendLine($"{indent}  {sig}");
                opSummaries.Add(new GeneratedToolOpSummary(aorgOp, desc.Name, sig));
                totalImported++;
            }

            aorg.AppendLine($"{indent}}}");

            summaries.Add(new GeneratedToolSummary(toolName, effect, opSummaries, opMap));

            if (ti > 0) toml.AppendLine();
            AppendToolBindingToml(toml, toolName, sourceBinding, opMap);
        }

        if (!options.Snippet)
            aorg.AppendLine("}");

        return new McpImportResult(
            AorgSource: aorg.ToString(),
            BindingsToml: toml.ToString(),
            Tools: summaries,
            TotalServerTools: catalog.Tools.Count,
            ImportedOps: totalImported);
    }

    private static EffectKind ClassifyEffect(McpToolDescriptor tool, McpImportOptions options)
    {
        if (options.ForcedEffect is not null)
            return options.ForcedEffect.Value;
        if (tool.Annotations?.ReadOnlyHint == true)
            return EffectKind.ReadOnly;
        if (tool.Annotations?.DestructiveHint == true)
            return EffectKind.ExternalIrreversible;
        return options.DefaultEffect;
    }

    private static (string ParamList, List<string> Notes) BuildParams(JsonElement? inputSchema)
    {
        var notes = new List<string>();
        if (inputSchema is null || inputSchema.Value.ValueKind != JsonValueKind.Object)
            return ("", notes);

        var schema = inputSchema.Value;
        if (!schema.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
            return ("", notes);

        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var reqEl) && reqEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in reqEl.EnumerateArray())
                if (r.ValueKind == JsonValueKind.String && r.GetString() is { } rs)
                    required.Add(rs);
        }

        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        var parts = new List<string>();

        foreach (var prop in props.EnumerateObject())
        {
            var rawName = prop.Name;
            var aorgParam = MakeUniqueIdent(SanitizeIdent(rawName, "arg"), usedNames);
            if (!string.Equals(aorgParam, rawName, StringComparison.Ordinal))
                notes.Add($"param `{aorgParam}` maps JSON field `{rawName}`");

            var (aorgType, note) = MapJsonSchemaType(prop.Value, isRequired: required.Contains(rawName));
            if (note is not null)
                notes.Add($"`{aorgParam}`: {note}");

            parts.Add($"{aorgParam}: {aorgType}");
        }

        return (string.Join(", ", parts), notes);
    }

    internal static (string AorgType, string? Note) MapJsonSchemaType(JsonElement schema, bool isRequired)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return (WrapOptional("Str", !isRequired), null);

        bool nullable = false;
        string? primaryType = null;
        JsonElement effective = schema;

        if (schema.TryGetProperty("type", out var typeEl))
        {
            if (typeEl.ValueKind == JsonValueKind.String)
            {
                primaryType = typeEl.GetString();
            }
            else if (typeEl.ValueKind == JsonValueKind.Array)
            {
                var types = typeEl.EnumerateArray()
                    .Where(t => t.ValueKind == JsonValueKind.String)
                    .Select(t => t.GetString()!)
                    .ToList();
                nullable = types.Contains("null", StringComparer.OrdinalIgnoreCase);
                var nonNull = types.Where(t => !string.Equals(t, "null", StringComparison.OrdinalIgnoreCase)).ToList();
                if (nonNull.Count == 1) primaryType = nonNull[0];
            }
        }
        else if (TryUnwrapNullableUnion(schema, out var innerBranch))
        {
            nullable = true;
            effective = innerBranch;
            if (effective.TryGetProperty("type", out var innerType) && innerType.ValueKind == JsonValueKind.String)
                primaryType = innerType.GetString();
        }

        string mapped;
        string? note = null;
        switch (primaryType?.ToLowerInvariant())
        {
            case "string":
                mapped = "Str";
                break;
            case "integer":
                mapped = "Int";
                break;
            case "number":
                mapped = "Float";
                break;
            case "boolean":
                mapped = "Bool";
                break;
            case "array":
                if (effective.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Object)
                {
                    var (itemType, _) = MapJsonSchemaType(itemsEl, isRequired: true);
                    mapped = itemType.StartsWith("List<", StringComparison.Ordinal) || itemType.StartsWith("Option<", StringComparison.Ordinal)
                        ? "List<Str>"
                        : $"List<{itemType}>";
                }
                else
                {
                    mapped = "List<Str>";
                }
                break;
            case "object":
                mapped = "Str";
                note = "JSON object encoded as Str";
                break;
            default:
                mapped = "Str";
                break;
        }

        return (WrapOptional(mapped, !isRequired || nullable), note);
    }

    private static bool TryUnwrapNullableUnion(JsonElement schema, out JsonElement nonNullBranch)
    {
        foreach (var key in new[] { "anyOf", "oneOf" })
        {
            if (!schema.TryGetProperty(key, out var unionEl) || unionEl.ValueKind != JsonValueKind.Array)
                continue;
            var branches = unionEl.EnumerateArray().Where(b => b.ValueKind == JsonValueKind.Object).ToList();
            bool hasNull = branches.Any(b => b.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == "null");
            var nonNull = branches.Where(b => !(b.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == "null")).ToList();
            if (hasNull && nonNull.Count == 1)
            {
                nonNullBranch = nonNull[0];
                return true;
            }
        }
        nonNullBranch = default;
        return false;
    }

    private static string WrapOptional(string typeName, bool optional)
        => optional && !typeName.StartsWith("Option<", StringComparison.Ordinal)
            ? $"Option<{typeName}>"
            : typeName;

    private static void AppendToolBindingToml(
        StringBuilder sb,
        string toolName,
        ToolBindingEntry source,
        IReadOnlyDictionary<string, string> opMap)
    {
        var transport = (source.Transport ?? (string.IsNullOrWhiteSpace(source.Url) ? "stdio" : "http")).ToLowerInvariant();
        sb.AppendLine($"[tools.{toolName}]");
        sb.AppendLine("backend = \"mcp\"");
        sb.AppendLine($"transport = \"{EscapeString(transport)}\"");

        if (transport == "http")
        {
            if (!string.IsNullOrWhiteSpace(source.Url))
                sb.AppendLine($"url = \"{EscapeString(source.Url)}\"");
            if (source.Headers is not null)
                foreach (var (k, v) in source.Headers.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    sb.AppendLine($"header.{FormatTomlKeySegment(k)} = \"{EscapeString(v)}\"");
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(source.Command))
                sb.AppendLine($"command = \"{EscapeString(source.Command)}\"");
            if (source.Args is { Count: > 0 })
            {
                var items = string.Join(", ", source.Args.Select(a => $"\"{EscapeString(a)}\""));
                sb.AppendLine($"args = [{items}]");
            }
            if (!string.IsNullOrWhiteSpace(source.WorkingDirectory))
                sb.AppendLine($"cwd = \"{EscapeString(source.WorkingDirectory)}\"");
            if (source.Env is not null)
                foreach (var (k, v) in source.Env.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    sb.AppendLine($"env.{FormatTomlKeySegment(k)} = \"{EscapeString(v)}\"");
        }

        sb.AppendLine($"timeout_sec = {source.TimeoutSeconds}");

        foreach (var (aorgOp, remoteOp) in opMap.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            sb.AppendLine($"map.{aorgOp} = \"{EscapeString(remoteOp)}\"");
    }

    private static string FormatTomlKeySegment(string key)
        => key.Length > 0 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? key
            : $"\"{EscapeString(key)}\"";

    public static string FormatEffect(EffectKind effect) => effect switch
    {
        EffectKind.Pure => "pure",
        EffectKind.ReadOnly => "read_only",
        EffectKind.SandboxedMutating => "sandboxed_mutating",
        EffectKind.ExternalIrreversible => "external_irreversible",
        _ => "sandboxed_mutating"
    };

    public static string ToPascalIdent(string raw)
    {
        var parts = Regex.Split(raw ?? "", "[^A-Za-z0-9]+")
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => char.ToUpperInvariant(p[0]) + (p.Length > 1 ? p[1..] : ""));
        var joined = string.Concat(parts);
        if (string.IsNullOrWhiteSpace(joined)) joined = "Mcp";
        if (char.IsDigit(joined[0])) joined = "T" + joined;
        if (ReservedKeywords.Contains(joined)) joined += "Tool";
        return joined;
    }

    internal static string SanitizeIdent(string raw, string keywordSuffix)
    {
        var sb = new StringBuilder(raw.Length);
        bool prevUnderscore = false;
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_')
            {
                if (ch == '_')
                {
                    if (!prevUnderscore) sb.Append('_');
                    prevUnderscore = true;
                }
                else
                {
                    sb.Append(ch);
                    prevUnderscore = false;
                }
            }
            else if (!prevUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                prevUnderscore = true;
            }
        }
        var ident = sb.ToString().Trim('_');
        if (string.IsNullOrWhiteSpace(ident)) ident = keywordSuffix;
        if (char.IsDigit(ident[0])) ident = "_" + ident;
        if (ReservedKeywords.Contains(ident)) ident = $"{ident}_{keywordSuffix}";
        return ident;
    }

    private static string MakeUniqueIdent(string candidate, HashSet<string> used)
    {
        if (used.Add(candidate)) return candidate;
        for (int n = 2; ; n++)
        {
            var next = $"{candidate}_{n}";
            if (used.Add(next)) return next;
        }
    }

    private static bool MatchesFilters(string name, IReadOnlyList<string>? include, IReadOnlyList<string>? exclude)
    {
        if (include is { Count: > 0 } && !include.Any(p => GlobMatch(name, p)))
            return false;
        if (exclude is { Count: > 0 } && exclude.Any(p => GlobMatch(name, p)))
            return false;
        return true;
    }

    private static bool GlobMatch(string input, string pattern)
    {
        if (!pattern.Contains('*'))
            return string.Equals(input, pattern, StringComparison.OrdinalIgnoreCase);
        var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$";
        return Regex.IsMatch(input, regex, RegexOptions.IgnoreCase);
    }

    private static string SanitizeComment(string text, int maxLen = 200)
    {
        var single = Regex.Replace(text.Replace('\r', ' ').Replace('\n', ' '), "\\s+", " ").Trim();
        return single.Length <= maxLen ? single : single[..(maxLen - 3)] + "...";
    }

    private static string EscapeString(string s)
        => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
}
