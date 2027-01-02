using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public interface ISandboxAwareToolAdapter : IOrgToolAdapter
{
    void AttachSandboxManager(AgentSandboxManager sandboxes, OrgRuntimeConfig config);
}

internal static class ToolSandboxResolver
{
    public readonly record struct AcquiredToolSandbox(
        IAgentSandbox Sandbox,
        string Owner,
        string Key);

    public static async Task<T> ExecuteWithSandboxAsync<T>(
        string toolName,
        ToolBindingEntry binding,
        OrgCallContext ctx,
        AgentSandboxManager? sandboxes,
        OrgRuntimeConfig? config,
        Func<AcquiredToolSandbox, Task<T>> action,
        CancellationToken ct)
    {
        var scope = binding.EffectiveSandboxScope ?? "shared";
        if (scope == "caller")
        {
            var active = SandboxToolExecutionContext.Current
                ?? throw new InvalidOperationException(
                    $"Tool '{toolName}' is configured with sandbox_scope='caller' and requires an active calling agent sandbox (caller='{ctx.CallerPrincipal}').");
            return await action(new AcquiredToolSandbox(active.Sandbox, active.OwnerName, active.LeaseKey)).ConfigureAwait(false);
        }

        if (sandboxes is null)
            throw new InvalidOperationException(
                $"Tool '{toolName}' requires sandbox execution, but no AgentSandboxManager is configured on this runtime.");

        var profile = config?.ResolveToolSandboxProfile(binding)
            ?? (!string.IsNullOrWhiteSpace(binding.SandboxProfile) ? sandboxes.TryGetProfile(binding.SandboxProfile!) : null)
            ?? throw new InvalidOperationException(
                $"Tool '{toolName}' could not resolve sandbox_profile '{binding.SandboxProfile ?? "(inherited)"}' under [sandboxes.profiles.*].");

        var owner = !string.IsNullOrWhiteSpace(binding.SandboxWorkspace)
            ? binding.SandboxWorkspace!.Trim()
            : $"__tool__:{toolName}";

        var key = scope switch
        {
            "shared" => "default",
            "correlation" => !string.IsNullOrWhiteSpace(ctx.CorrelationId) ? ctx.CorrelationId : "default",
            "entity" => !string.IsNullOrWhiteSpace(ctx.CallerKey)
                ? ctx.CallerKey!
                : (!string.IsNullOrWhiteSpace(ctx.CorrelationId) ? ctx.CorrelationId : "default"),
            _ => throw new InvalidOperationException($"Unsupported sandbox_scope '{scope}' on tool '{toolName}'.")
        };

        return await sandboxes.WithWorkspaceLockAsync(owner, key, async () =>
        {
            sandboxes.BeginTurn(owner, key);
            try
            {
                var acq = await sandboxes.AcquireAsync(owner, key, profile, ct).ConfigureAwait(false);
                return await action(new AcquiredToolSandbox(acq.Sandbox, owner, key)).ConfigureAwait(false);
            }
            finally
            {
                await sandboxes.EndTurnAsync(owner, key, CancellationToken.None).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }
}

public sealed record McpToolAnnotations(
    bool? ReadOnlyHint = null,
    bool? DestructiveHint = null,
    bool? IdempotentHint = null,
    bool? OpenWorldHint = null);

public sealed record McpToolDescriptor(
    string Name,
    string? Description,
    JsonElement? InputSchema,
    McpToolAnnotations? Annotations = null);

public sealed record McpServerCatalog(
    string? ServerName,
    string? ServerVersion,
    IReadOnlyList<McpToolDescriptor> Tools);

/// <summary>
/// Generic declarative MCP (Model Context Protocol) tool adapter supporting stdio and Streamable HTTP JSON-RPC 2.0.
/// Enforces `.aorg` capability jailing: only ops declared on the `.aorg` tool and mapped via `[tools.&lt;Name&gt;]` can be called.
/// </summary>
public sealed class McpToolAdapter(
    string toolName,
    ToolBindingEntry binding,
    string? baseDirectory = null,
    AgentSandboxManager? sandboxes = null,
    OrgRuntimeConfig? config = null)
    : ISandboxAwareToolAdapter, IDisposable
{
    public string ToolName => toolName;
    public bool ReturnsText => true;

    private readonly record struct SandboxSessionKey(string Owner, string Key, string SandboxId);

    private AgentSandboxManager? _sandboxes = sandboxes;
    private OrgRuntimeConfig? _config = config;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<SandboxSessionKey, SandboxMcpSession> _sandboxSessions = new();
    private Process? _proc;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private HttpClient? _http;
    private string? _httpSessionId;
    private string? _serverName;
    private string? _serverVersion;
    private int _nextId;
    private bool _initialized;

    public void AttachSandboxManager(AgentSandboxManager manager, OrgRuntimeConfig runtimeConfig)
    {
        _sandboxes = manager;
        _config = runtimeConfig;
    }

    private sealed class SandboxMcpSession : IAsyncDisposable
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public ISandboxProcess? Process { get; set; }
        public bool Initialized { get; set; }
        public string? ServerName { get; set; }
        public string? ServerVersion { get; set; }
        public int NextId;

        public async ValueTask DisposeAsync()
        {
            Initialized = false;
            var p = Process;
            Process = null;
            if (p is not null)
            {
                try { await p.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }
    }

    public async Task<McpServerCatalog> ListToolsAsync(CancellationToken ct = default)
    {
        var transport = (binding.Transport ?? (string.IsNullOrWhiteSpace(binding.Url) ? "stdio" : "http")).ToLowerInvariant();
        if (binding.UsesSandbox)
        {
            if (transport != "stdio")
                throw new InvalidOperationException($"MCP tool '{toolName}' only supports sandbox execution with transport='stdio' (got '{transport}').");
            return await ListToolsSandboxedAsync(ct).ConfigureAwait(false);
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (transport == "http")
                await EnsureHttpInitializedAsync(ct).ConfigureAwait(false);
            else
                await EnsureStdioInitializedAsync(ct).ConfigureAwait(false);

            var tools = new List<McpToolDescriptor>();
            string? cursor = null;
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);

            for (int page = 0; page < 100; page++)
            {
                var id = Interlocked.Increment(ref _nextId);
                object payload = cursor is null
                    ? new { jsonrpc = "2.0", id, method = "tools/list", @params = new { } }
                    : new { jsonrpc = "2.0", id, method = "tools/list", @params = new { cursor } };

                var resp = transport == "http"
                    ? await SendHttpRpcAsync(payload, ctx: null, expectedId: id, ct).ConfigureAwait(false)
                    : await SendStdioRequestAsync(payload, id, ct).ConfigureAwait(false);

                if (resp.TryGetProperty("error", out var err))
                    throw new InvalidOperationException($"MCP server '{toolName}' tools/list error: {err}");

                if (!resp.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                    break;

                if (result.TryGetProperty("tools", out var toolsEl) && toolsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in toolsEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        if (!item.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String) continue;
                        var name = nameEl.GetString();
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        string? desc = item.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String
                            ? descEl.GetString()
                            : null;
                        JsonElement? schema = item.TryGetProperty("inputSchema", out var schemaEl) && schemaEl.ValueKind == JsonValueKind.Object
                            ? schemaEl.Clone()
                            : null;
                        McpToolAnnotations? annotations = null;
                        if (item.TryGetProperty("annotations", out var annEl) && annEl.ValueKind == JsonValueKind.Object)
                        {
                            annotations = new McpToolAnnotations(
                                ReadOnlyHint: ReadOptionalBool(annEl, "readOnlyHint"),
                                DestructiveHint: ReadOptionalBool(annEl, "destructiveHint"),
                                IdempotentHint: ReadOptionalBool(annEl, "idempotentHint"),
                                OpenWorldHint: ReadOptionalBool(annEl, "openWorldHint"));
                        }
                        tools.Add(new McpToolDescriptor(name, desc, schema, annotations));
                    }
                }

                if (result.TryGetProperty("nextCursor", out var nextEl) && nextEl.ValueKind == JsonValueKind.String)
                {
                    var next = nextEl.GetString();
                    if (string.IsNullOrWhiteSpace(next) || !seenCursors.Add(next))
                        break;
                    cursor = next;
                }
                else
                {
                    break;
                }
            }

            return new McpServerCatalog(_serverName, _serverVersion, tools);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool? ReadOptionalBool(JsonElement obj, string propName)
        => obj.TryGetProperty(propName, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : null;

    private void CaptureServerInfo(JsonElement initResp)
    {
        if (initResp.TryGetProperty("result", out var res)
            && res.ValueKind == JsonValueKind.Object
            && res.TryGetProperty("serverInfo", out var info)
            && info.ValueKind == JsonValueKind.Object)
        {
            if (info.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                _serverName = n.GetString();
            if (info.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                _serverVersion = v.GetString();
        }
    }

    public async Task<object?> InvokeAsync(
        string opName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct = default)
    {
        var remoteName = binding.OpMap is not null && binding.OpMap.TryGetValue(opName, out var mapped)
            ? mapped
            : opName;

        var transport = (binding.Transport ?? (string.IsNullOrWhiteSpace(binding.Url) ? "stdio" : "http")).ToLowerInvariant();
        if (binding.UsesSandbox)
        {
            if (transport != "stdio")
                throw new InvalidOperationException($"MCP tool '{toolName}' only supports sandbox execution with transport='stdio' (got '{transport}').");
            return await InvokeSandboxedStdioAsync(remoteName, ctx, args, ct).ConfigureAwait(false);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return transport == "http"
                ? await InvokeHttpAsync(remoteName, ctx, args, ct).ConfigureAwait(false)
                : await InvokeStdioAsync(remoteName, args, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task<McpServerCatalog> ListToolsSandboxedAsync(CancellationToken ct)
    {
        return ToolSandboxResolver.ExecuteWithSandboxAsync(
            toolName, binding, new OrgCallContext("list_tools", toolName), _sandboxes, _config, async acquired =>
        {
            if (acquired.Sandbox is not IInteractiveExecSandbox interactive)
                throw new InvalidOperationException(
                    $"MCP stdio tool '{toolName}' cannot execute inside sandbox backend '{acquired.Sandbox.Backend}' because it does not support persistent bidirectional stdio streams.");

            var sessionKey = new SandboxSessionKey(acquired.Owner, acquired.Key, acquired.Sandbox.SandboxId);
            PruneStaleSandboxSessions(sessionKey);
            var session = _sandboxSessions.GetOrAdd(sessionKey, _ => new SandboxMcpSession());

            await session.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await EnsureSandboxSessionInitializedAsync(session, interactive, ct).ConfigureAwait(false);
                var tools = new List<McpToolDescriptor>();
                string? cursor = null;
                var seenCursors = new HashSet<string>(StringComparer.Ordinal);
                for (int page = 0; page < 100; page++)
                {
                    var id = Interlocked.Increment(ref session.NextId);
                    object payload = cursor is null
                        ? new { jsonrpc = "2.0", id, method = "tools/list", @params = new { } }
                        : new { jsonrpc = "2.0", id, method = "tools/list", @params = new { cursor } };
                    JsonElement resp;
                    try
                    {
                        resp = await SendSandboxRequestAsync(session, payload, id, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        await ResetSandboxSessionAsync(session).ConfigureAwait(false);
                        throw;
                    }
                    if (resp.TryGetProperty("error", out var err))
                        throw new InvalidOperationException($"MCP server '{toolName}' tools/list error: {err}");
                    if (!resp.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                        break;
                    if (result.TryGetProperty("tools", out var toolsEl) && toolsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in toolsEl.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object) continue;
                            if (!item.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String) continue;
                            var name = nameEl.GetString();
                            if (string.IsNullOrWhiteSpace(name)) continue;
                            string? desc = item.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String ? descEl.GetString() : null;
                            JsonElement? schema = item.TryGetProperty("inputSchema", out var schemaEl) && schemaEl.ValueKind == JsonValueKind.Object ? schemaEl.Clone() : null;
                            McpToolAnnotations? annotations = null;
                            if (item.TryGetProperty("annotations", out var annEl) && annEl.ValueKind == JsonValueKind.Object)
                            {
                                annotations = new McpToolAnnotations(
                                    ReadOnlyHint: ReadOptionalBool(annEl, "readOnlyHint"),
                                    DestructiveHint: ReadOptionalBool(annEl, "destructiveHint"),
                                    IdempotentHint: ReadOptionalBool(annEl, "idempotentHint"),
                                    OpenWorldHint: ReadOptionalBool(annEl, "openWorldHint"));
                            }
                            tools.Add(new McpToolDescriptor(name, desc, schema, annotations));
                        }
                    }
                    if (result.TryGetProperty("nextCursor", out var nextEl) && nextEl.ValueKind == JsonValueKind.String)
                    {
                        var next = nextEl.GetString();
                        if (string.IsNullOrWhiteSpace(next) || !seenCursors.Add(next)) break;
                        cursor = next;
                    }
                    else break;
                }
                return new McpServerCatalog(session.ServerName, session.ServerVersion, tools);
            }
            finally
            {
                session.Gate.Release();
            }
        }, ct);
    }

    private Task<string> InvokeSandboxedStdioAsync(
        string remoteName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct)
    {
        return ToolSandboxResolver.ExecuteWithSandboxAsync(
            toolName, binding, ctx, _sandboxes, _config, async acquired =>
        {
            if (acquired.Sandbox is not IInteractiveExecSandbox interactive)
                throw new InvalidOperationException(
                    $"MCP stdio tool '{toolName}' cannot execute inside sandbox backend '{acquired.Sandbox.Backend}' because it does not support persistent bidirectional stdio streams. " +
                    "Use transport='http' or a streaming sandbox backend (docker, k8s_agent_sandbox, local_dir).");

            var sessionKey = new SandboxSessionKey(acquired.Owner, acquired.Key, acquired.Sandbox.SandboxId);
            PruneStaleSandboxSessions(sessionKey);
            var session = _sandboxSessions.GetOrAdd(sessionKey, _ => new SandboxMcpSession());

            await session.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await EnsureSandboxSessionInitializedAsync(session, interactive, ct).ConfigureAwait(false);
                var id = Interlocked.Increment(ref session.NextId);
                var req = new
                {
                    jsonrpc = "2.0",
                    id,
                    method = "tools/call",
                    @params = new { name = remoteName, arguments = CleanArgs(args) }
                };
                JsonElement resp;
                try
                {
                    resp = await SendSandboxRequestAsync(session, req, id, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Transport/timeout/framing failure may leave the stdio pipe desynchronized or wedged; reset cleanly.
                    await ResetSandboxSessionAsync(session).ConfigureAwait(false);
                    throw;
                }
                return ExtractToolResult(resp, remoteName);
            }
            finally
            {
                session.Gate.Release();
            }
        }, ct);
    }

    private void PruneStaleSandboxSessions(SandboxSessionKey keepKey)
    {
        foreach (var (k, s) in _sandboxSessions)
        {
            if (k == keepKey) continue;
            bool staleForLease = string.Equals(k.Owner, keepKey.Owner, StringComparison.Ordinal)
                && string.Equals(k.Key, keepKey.Key, StringComparison.Ordinal);
            bool idleExited = s.Process is { HasExited: true } && s.Gate.CurrentCount > 0;
            if ((staleForLease || idleExited) && _sandboxSessions.TryRemove(k, out var removed))
            {
                _ = Task.Run(async () =>
                {
                    await removed.Gate.WaitAsync().ConfigureAwait(false);
                    try { await removed.DisposeAsync().ConfigureAwait(false); }
                    catch { }
                    finally { removed.Gate.Release(); }
                });
            }
        }
    }

    private static async Task ResetSandboxSessionAsync(SandboxMcpSession session)
    {
        session.Initialized = false;
        var p = session.Process;
        session.Process = null;
        if (p is not null)
        {
            try { await p.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    private async Task EnsureSandboxSessionInitializedAsync(
        SandboxMcpSession session,
        IInteractiveExecSandbox sandbox,
        CancellationToken ct)
    {
        if (session.Initialized && session.Process is { HasExited: false }) return;
        await ResetSandboxSessionAsync(session).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(binding.Command))
            throw new InvalidOperationException($"MCP stdio tool '{toolName}' requires 'command' in bindings.");

        var expandedArgs = binding.Args?.Select(a => ExpandPathTokens(a, baseDirectory)).ToList();
        var procReq = new SandboxProcessRequest(
            Command: ExpandPathTokens(binding.Command, baseDirectory),
            Args: expandedArgs,
            WorkingDirectory: binding.WorkingDirectory,
            ExtraEnv: binding.Env);
        session.Process = await sandbox.StartProcessAsync(procReq, ct).ConfigureAwait(false);

        try
        {
            var initId = Interlocked.Increment(ref session.NextId);
            var initReq = new
            {
                jsonrpc = "2.0",
                id = initId,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2024-11-05",
                    capabilities = new { },
                    clientInfo = new { name = "auto-org-maf", version = "1.0.0" }
                }
            };
            var initResp = await SendSandboxRequestAsync(session, initReq, initId, ct).ConfigureAwait(false);
            if (initResp.TryGetProperty("error", out var initErr))
                throw new InvalidOperationException($"MCP stdio server '{toolName}' initialize error: {initErr}");
            if (initResp.TryGetProperty("result", out var res)
                && res.ValueKind == JsonValueKind.Object
                && res.TryGetProperty("serverInfo", out var info)
                && info.ValueKind == JsonValueKind.Object)
            {
                if (info.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                    session.ServerName = n.GetString();
                if (info.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                    session.ServerVersion = v.GetString();
            }
            using var notifyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            notifyCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, binding.TimeoutSeconds)));
            await session.Process.WriteLineAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                method = "notifications/initialized"
            }), notifyCts.Token).ConfigureAwait(false);
            session.Initialized = true;
        }
        catch
        {
            await ResetSandboxSessionAsync(session).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<JsonElement> SendSandboxRequestAsync(
        SandboxMcpSession session,
        object payload,
        int expectedId,
        CancellationToken ct)
    {
        var proc = session.Process
            ?? throw new InvalidOperationException($"MCP sandbox process for '{toolName}' is not running.");
        var line = JsonSerializer.Serialize(payload);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, binding.TimeoutSeconds)));

        await proc.WriteLineAsync(line, timeoutCts.Token).ConfigureAwait(false);
        while (true)
        {
            var respLine = await proc.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false)
                ?? throw new IOException($"Sandboxed MCP server for '{toolName}' closed stdout unexpectedly.");
            if (string.IsNullOrWhiteSpace(respLine)) continue;
            if (!respLine.TrimStart().StartsWith('{')) continue;

            using var doc = JsonDocument.Parse(respLine);
            if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number && idProp.GetInt32() == expectedId)
                return doc.RootElement.Clone();
        }
    }

    /// <summary>Calls a tool of a local program and returns the protocol's own result, with structured data and error flag.</summary>
    public async Task<JsonElement> CallProgramAsync(string remoteName, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var response = await RequestToolStdioAsync(remoteName, args, ct).ConfigureAwait(false);
            if (response.TryGetProperty("result", out var result)) return result;
            throw new InvalidOperationException($"MCP tool '{toolName}.{remoteName}' error: {(response.TryGetProperty("error", out var error) ? error : response)}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> InvokeStdioAsync(string remoteName, IReadOnlyDictionary<string, object?> args, CancellationToken ct)
        => ExtractToolResult(await RequestToolStdioAsync(remoteName, args, ct).ConfigureAwait(false), remoteName);

    private async Task<JsonElement> RequestToolStdioAsync(string remoteName, IReadOnlyDictionary<string, object?> args, CancellationToken ct)
    {
        await EnsureStdioInitializedAsync(ct).ConfigureAwait(false);
        var id = Interlocked.Increment(ref _nextId);
        var req = new
        {
            jsonrpc = "2.0",
            id,
            method = "tools/call",
            @params = new { name = remoteName, arguments = CleanArgs(args) }
        };
        return await SendStdioRequestAsync(req, id, ct).ConfigureAwait(false);
    }

    private async Task EnsureStdioInitializedAsync(CancellationToken ct)
    {
        if (_initialized && _proc is { HasExited: false }) return;
        DisposeStdio();

        if (string.IsNullOrWhiteSpace(binding.Command))
            throw new InvalidOperationException($"MCP stdio tool '{toolName}' requires 'command' in bindings.");

        var psi = new ProcessStartInfo(binding.Command)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = ResolveWorkingDir(binding.WorkingDirectory, baseDirectory)
        };
        if (binding.Args is not null)
            foreach (var a in binding.Args) psi.ArgumentList.Add(ExpandPathTokens(a, baseDirectory));
        if (binding.Env is not null)
            foreach (var (k, v) in binding.Env) psi.Environment[k] = v;

        _proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start MCP server '{binding.Command}'.");
        _stdin = new StreamWriter(_proc.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
        _stdout = _proc.StandardOutput;
        // Drain stderr asynchronously so child buffer never blocks
        _ = Task.Run(async () =>
        {
            try { while (await _proc.StandardError.ReadLineAsync().ConfigureAwait(false) is not null) { } } catch { }
        });

        var initId = Interlocked.Increment(ref _nextId);
        var initReq = new
        {
            jsonrpc = "2.0",
            id = initId,
            method = "initialize",
            @params = new
            {
                protocolVersion = "2024-11-05",
                capabilities = new { },
                clientInfo = new { name = "auto-org-maf", version = "1.0.0" }
            }
        };
        var initResp = await SendStdioRequestAsync(initReq, initId, ct).ConfigureAwait(false);
        if (initResp.TryGetProperty("error", out var initErr))
            throw new InvalidOperationException($"MCP stdio server '{toolName}' initialize error: {initErr}");
        CaptureServerInfo(initResp);
        await _stdin.WriteLineAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "notifications/initialized"
        })).ConfigureAwait(false);
        _initialized = true;
    }

    private async Task<JsonElement> SendStdioRequestAsync(object payload, int expectedId, CancellationToken ct)
    {
        var line = JsonSerializer.Serialize(payload);
        await _stdin!.WriteLineAsync(line).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, binding.TimeoutSeconds)));

        while (true)
        {
            var respLine = await _stdout!.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false)
                ?? throw new IOException($"MCP server for '{toolName}' closed stdout unexpectedly.");
            if (string.IsNullOrWhiteSpace(respLine)) continue;
            if (!respLine.TrimStart().StartsWith('{')) continue; // skip non-JSON startup banners

            using var doc = JsonDocument.Parse(respLine);
            if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number && idProp.GetInt32() == expectedId)
                return doc.RootElement.Clone();
        }
    }

    private async Task EnsureHttpInitializedAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(binding.Url))
            throw new InvalidOperationException($"MCP http tool '{toolName}' requires 'url' in bindings.");

        _http ??= NoRedirectHttp.CreateClient(TimeSpan.FromSeconds(Math.Max(5, binding.TimeoutSeconds)));

        if (_initialized) return;

        var initId = Interlocked.Increment(ref _nextId);
        var initResp = await SendHttpRpcAsync(new
        {
            jsonrpc = "2.0",
            id = initId,
            method = "initialize",
            @params = new
            {
                protocolVersion = "2024-11-05",
                capabilities = new { },
                clientInfo = new { name = "auto-org-maf", version = "1.0.0" }
            }
        }, ctx: null, expectedId: initId, ct).ConfigureAwait(false);
        if (initResp.TryGetProperty("error", out var initErr))
            throw new InvalidOperationException($"MCP http server '{toolName}' initialize error: {initErr}");
        CaptureServerInfo(initResp);

        await SendHttpNotificationBestEffortAsync(new
        {
            jsonrpc = "2.0",
            method = "notifications/initialized"
        }, ct).ConfigureAwait(false);

        _initialized = true;
    }

    private async Task<string> InvokeHttpAsync(string remoteName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct)
    {
        await EnsureHttpInitializedAsync(ct).ConfigureAwait(false);

        var id = Interlocked.Increment(ref _nextId);
        var resp = await SendHttpRpcAsync(new
        {
            jsonrpc = "2.0",
            id,
            method = "tools/call",
            @params = new { name = remoteName, arguments = CleanArgs(args) }
        }, ctx, expectedId: id, ct).ConfigureAwait(false);
        return ExtractToolResult(resp, remoteName);
    }

    private async Task SendHttpNotificationBestEffortAsync(object payload, CancellationToken ct)
    {
        try
        {
            using var req = BuildHttpRequest(payload, ctx: null);
            using var resp = await _http!.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.Headers.TryGetValues("Mcp-Session-Id", out var vals))
                _httpSessionId = vals.FirstOrDefault();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Older/minimal HTTP MCP servers may not implement notifications/initialized.
        }
    }

    private HttpRequestMessage BuildHttpRequest(object payload, OrgCallContext? ctx)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, binding.Url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrWhiteSpace(_httpSessionId))
            req.Headers.TryAddWithoutValidation("Mcp-Session-Id", _httpSessionId);
        if (ctx is not null)
        {
            req.Headers.TryAddWithoutValidation("X-AutoOrg-Correlation-Id", ctx.CorrelationId);
            if (!string.IsNullOrWhiteSpace(ctx.IdempotencyKey))
                req.Headers.TryAddWithoutValidation("Idempotency-Key", ctx.IdempotencyKey);
        }
        if (binding.Headers is not null)
            foreach (var (hk, hv) in binding.Headers)
                req.Headers.TryAddWithoutValidation(hk, hv);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        return req;
    }

    private async Task<JsonElement> SendHttpRpcAsync(object payload, OrgCallContext? ctx, int? expectedId, CancellationToken ct)
    {
        using var req = BuildHttpRequest(payload, ctx);
        using var resp = await _http!.SendAsync(req, ct).ConfigureAwait(false);
        NoRedirectHttp.ThrowIfRedirect(resp, $"MCP tool '{toolName}'");
        resp.EnsureSuccessStatusCode();
        if (resp.Headers.TryGetValues("Mcp-Session-Id", out var vals))
            _httpSessionId = vals.FirstOrDefault();

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseHttpRpcBody(body, expectedId);
    }

    private static JsonElement ParseHttpRpcBody(string body, int? expectedId)
    {
        var trimmed = body.TrimStart();
        if (trimmed.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(trimmed);
            return doc.RootElement.Clone();
        }

        // Streamable HTTP SSE: scan `data:` lines for the matching JSON-RPC response.
        JsonElement? fallback = null;
        foreach (var rawLine in body.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line["data:".Length..].Trim();
            if (!data.StartsWith('{')) continue;

            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (expectedId.HasValue
                    && root.TryGetProperty("id", out var idProp)
                    && idProp.ValueKind == JsonValueKind.Number
                    && idProp.TryGetInt32(out var gotId)
                    && gotId == expectedId.Value)
                {
                    return root.Clone();
                }
                fallback = root.Clone();
            }
            catch (JsonException)
            {
                // Ignore non-JSON SSE data payloads.
            }
        }

        if (fallback.HasValue)
            return fallback.Value;

        using var rawDoc = JsonDocument.Parse(body);
        return rawDoc.RootElement.Clone();
    }

    private static Dictionary<string, object?> CleanArgs(IReadOnlyDictionary<string, object?> args)
    {
        var clean = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in args)
            if (v is not null) clean[k] = v;
        return clean;
    }

    private string ExtractToolResult(JsonElement resp, string remoteName)
    {
        if (resp.TryGetProperty("error", out var err))
            throw new InvalidOperationException($"MCP tool '{toolName}.{remoteName}' error: {err}");

        if (!resp.TryGetProperty("result", out var result))
            return resp.ToString();

        var isErr = result.TryGetProperty("isError", out var ie) && ie.ValueKind == JsonValueKind.True;
        var sb = new StringBuilder();
        if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                if (item.TryGetProperty("text", out var txt))
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(txt.GetString());
                }
                else
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(item.ToString());
                }
            }
        }
        else
        {
            sb.Append(result.ToString());
        }

        if (isErr)
            throw new InvalidOperationException($"MCP tool '{toolName}.{remoteName}' returned error: {sb}");
        return sb.ToString();
    }

    public static string ResolveWorkingDir(string? cwd, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return baseDirectory ?? Directory.GetCurrentDirectory();
        var full = Path.IsPathRooted(cwd) ? cwd : Path.GetFullPath(Path.Combine(baseDirectory ?? Directory.GetCurrentDirectory(), cwd));
        Directory.CreateDirectory(full);
        return full;
    }

    public static string ExpandPathTokens(string token, string? baseDirectory)
        => string.IsNullOrWhiteSpace(baseDirectory) ? token : token.Replace("${BINDINGS_DIR}", baseDirectory, StringComparison.Ordinal);

    private void DisposeStdio()
    {
        _initialized = false;
        try { _stdin?.Dispose(); } catch { }
        try { if (_proc is { HasExited: false }) _proc.Kill(entireProcessTree: true); } catch { }
        try { _proc?.Dispose(); } catch { }
        _stdin = null;
        _stdout = null;
        _proc = null;
    }

    public void Dispose()
    {
        DisposeStdio();
        foreach (var (_, session) in _sandboxSessions)
        {
            try { session.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        }
        _sandboxSessions.Clear();
        _http?.Dispose();
        _gate.Dispose();
    }
}

/// <summary>
/// Generic safe-argv CLI tool adapter (`backend = "cli"` in `[tools.&lt;Name&gt;]`).
/// Uses `ProcessStartInfo.ArgumentList` directly (never invokes a shell) and maps `.aorg` ops via allowlisted `subcommand.&lt;op&gt;` templates.
/// Supports optional sandbox execution (`sandbox_profile` / `sandbox_workspace` / `sandbox_scope`) across all sandbox backends.
/// </summary>
public sealed class CliToolAdapter(
    string toolName,
    ToolBindingEntry binding,
    string? baseDirectory = null,
    AgentSandboxManager? sandboxes = null,
    OrgRuntimeConfig? config = null) : ISandboxAwareToolAdapter
{
    public string ToolName => toolName;
    public bool ReturnsText => true;
    private AgentSandboxManager? _sandboxes = sandboxes;
    private OrgRuntimeConfig? _config = config;

    public void AttachSandboxManager(AgentSandboxManager manager, OrgRuntimeConfig runtimeConfig)
    {
        _sandboxes = manager;
        _config = runtimeConfig;
    }

    public async Task<object?> InvokeAsync(
        string opName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(binding.Command))
            throw new InvalidOperationException($"CLI tool '{toolName}' requires 'command' in bindings.");

        var argv = new List<string> { McpToolAdapter.ExpandPathTokens(binding.Command, baseDirectory) };
        if (binding.Args is not null)
            foreach (var a in binding.Args)
                argv.Add(Substitute(McpToolAdapter.ExpandPathTokens(a, baseDirectory), ctx, args));

        if (binding.Subcommands is not null && binding.Subcommands.TryGetValue(opName, out var template))
        {
            foreach (var tok in SplitArgTemplate(template))
                argv.Add(Substitute(McpToolAdapter.ExpandPathTokens(tok, baseDirectory), ctx, args));
        }
        else
        {
            argv.Add(opName);
            foreach (var (k, v) in args)
            {
                if (v is null) continue;
                argv.Add($"--{k.Replace('_', '-')}");
                argv.Add(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "");
            }
        }

        if (binding.UsesSandbox)
        {
            return await ToolSandboxResolver.ExecuteWithSandboxAsync<object?>(
                toolName, binding, ctx, _sandboxes, _config, async acquired =>
            {
                var isLocalDir = string.Equals(acquired.Sandbox.Backend, "local_dir", StringComparison.OrdinalIgnoreCase);
                var quotedCmd = string.Join(" ", argv.Select(CloudSandboxHelpers.ShellQuote));
                var res = await acquired.Sandbox.ExecAsync(
                    new SandboxExecRequest(
                        Command: quotedCmd,
                        WorkingDirectory: binding.WorkingDirectory,
                        TimeoutSeconds: Math.Max(5, binding.TimeoutSeconds),
                        ExtraEnv: binding.Env,
                        Argv: isLocalDir ? argv : null),
                    ct).ConfigureAwait(false);
                if (res.TimedOut)
                    throw new TimeoutException($"Sandboxed CLI tool '{toolName}.{opName}' timed out after {binding.TimeoutSeconds}s.");
                if (res.ExitCode != 0)
                    throw new InvalidOperationException($"Sandboxed CLI tool '{toolName}.{opName}' exited {res.ExitCode}: {res.Stderr.Trim()}");
                return res.Stdout.Trim();
            }, ct).ConfigureAwait(false);
        }

        var psi = new ProcessStartInfo(argv[0])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = McpToolAdapter.ResolveWorkingDir(binding.WorkingDirectory, baseDirectory)
        };
        if (binding.Env is not null)
            foreach (var (k, v) in binding.Env) psi.Environment[k] = v;
        for (int i = 1; i < argv.Count; i++)
            psi.ArgumentList.Add(argv[i]);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch CLI '{binding.Command}'.");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, binding.TimeoutSeconds)));

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"CLI tool '{toolName}.{opName}' timed out after {binding.TimeoutSeconds}s.");
        }

        var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
        var stderr = (await stderrTask.ConfigureAwait(false)).Trim();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"CLI tool '{toolName}.{opName}' exited {proc.ExitCode}: {stderr}");

        return stdout;
    }

    private static string Substitute(string token, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args)
    {
        var result = token.Replace("{correlation_id}", ctx.CorrelationId, StringComparison.Ordinal)
                          .Replace("{caller}", ctx.CallerPrincipal, StringComparison.Ordinal);
        foreach (var (k, v) in args)
        {
            var str = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "";
            result = result.Replace($"{{{k}}}", str, StringComparison.Ordinal);
        }
        return result;
    }

    private static List<string> SplitArgTemplate(string template)
    {
        var list = new List<string>();
        var cur = new StringBuilder();
        char? quote = null;
        foreach (var ch in template)
        {
            if (quote is not null)
            {
                if (ch == quote) quote = null;
                else cur.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (cur.Length > 0) { list.Add(cur.ToString()); cur.Clear(); }
            }
            else
            {
                cur.Append(ch);
            }
        }
        if (cur.Length > 0) list.Add(cur.ToString());
        return list;
    }
}

/// <summary>
/// Generic declarative HTTP/REST tool adapter (`backend = "http"` in `[tools.&lt;Name&gt;]`).
/// Sends POST JSON `{ tool, op, correlationId, caller, idempotencyKey, args }` to `url` (or `url/{mappedOp}`)
/// with `Idempotency-Key` and `X-AutoOrg-Correlation-Id` headers and extracts JSON `result` scalar or text.
/// A redirect is an error. An injected client must not follow redirects either (see <see cref="NoRedirectHttp"/>).
/// </summary>
public sealed class HttpToolAdapter(string toolName, ToolBindingEntry binding, HttpClient? httpClient = null)
    : IOrgToolAdapter, IDisposable
{
    public string ToolName => toolName;
    private readonly HttpClient _http = httpClient ?? NoRedirectHttp.CreateClient(TimeSpan.FromSeconds(Math.Max(1, binding.TimeoutSeconds)));
    private readonly bool _ownsHttp = httpClient is null;

    public async Task<object?> InvokeAsync(
        string opName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(binding.Url))
            throw new InvalidOperationException($"HTTP tool '{toolName}' requires 'url' in bindings.");

        var baseUrl = binding.Url.TrimEnd('/');
        string targetUrl;
        if (binding.OpMap is not null && binding.OpMap.TryGetValue(opName, out var mapped) && !string.IsNullOrWhiteSpace(mapped))
            targetUrl = mapped.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || mapped.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? mapped
                : $"{baseUrl}/{mapped.TrimStart('/')}";
        else
            targetUrl = $"{baseUrl}/{opName}";

        using var req = new HttpRequestMessage(HttpMethod.Post, targetUrl);
        if (!string.IsNullOrWhiteSpace(ctx.IdempotencyKey))
            req.Headers.TryAddWithoutValidation("Idempotency-Key", ctx.IdempotencyKey);
        req.Headers.TryAddWithoutValidation("X-AutoOrg-Correlation-Id", ctx.CorrelationId);
        req.Headers.TryAddWithoutValidation("X-AutoOrg-Caller", ctx.CallerPrincipal);
        if (binding.Headers is not null)
            foreach (var (hk, hv) in binding.Headers)
                req.Headers.TryAddWithoutValidation(hk, hv);

        var body = JsonSerializer.Serialize(new
        {
            tool = toolName,
            op = opName,
            correlationId = ctx.CorrelationId,
            caller = ctx.CallerPrincipal,
            idempotencyKey = ctx.IdempotencyKey,
            args
        });
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        NoRedirectHttp.ThrowIfRedirect(resp, $"HTTP tool '{toolName}.{opName}'");
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP tool '{toolName}.{opName}' returned {(int)resp.StatusCode}: {text}", null, resp.StatusCode);

        return DeclarativeJsonHelpers.ExtractScalarResult(text);
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

/// <summary>
/// Declarative HTTP dispatcher for `.aorg` `extern` declarations (`[externs.&lt;name&gt;] backend = "http"`).
/// Preserves typed JSON scalar results (`bool`, `int`, `double`, `string`, `null`) so `.aorg` `ensures`
/// postconditions still validate and roll back violations cleanly.
/// A redirect is an error. An injected client must not follow redirects either (see <see cref="NoRedirectHttp"/>).
/// </summary>
public sealed class HttpExternDispatcher(
    IReadOnlyDictionary<string, ExternBindingEntry> bindings,
    HttpClient? httpClient = null) : IOrgExternDispatcher, IDisposable
{
    private readonly HttpClient _http = httpClient ?? NoRedirectHttp.CreateClient();
    private readonly bool _ownsHttp = httpClient is null;

    public async Task<object?> InvokeAsync(
        string externName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct = default)
    {
        if (!bindings.TryGetValue(externName, out var entry))
            throw new InvalidOperationException($"No [externs.{externName}] binding configured.");
        if (!string.Equals(entry.Backend, "http", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"Unsupported extern backend '{entry.Backend}' for '{externName}'. Expected 'http'.");
        if (string.IsNullOrWhiteSpace(entry.Url))
            throw new InvalidOperationException($"HTTP extern '{externName}' requires 'url' in bindings.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, entry.TimeoutSeconds)));

        using var req = new HttpRequestMessage(HttpMethod.Post, entry.Url);
        req.Headers.TryAddWithoutValidation("X-AutoOrg-Correlation-Id", ctx.CorrelationId);
        req.Headers.TryAddWithoutValidation("X-AutoOrg-Caller", ctx.CallerPrincipal);
        if (entry.Headers is not null)
            foreach (var (hk, hv) in entry.Headers)
                req.Headers.TryAddWithoutValidation(hk, hv);

        var body = JsonSerializer.Serialize(new
        {
            externName,
            correlationId = ctx.CorrelationId,
            caller = ctx.CallerPrincipal,
            args
        });
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        NoRedirectHttp.ThrowIfRedirect(resp, $"HTTP extern '{externName}'");
        var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP extern '{externName}' returned {(int)resp.StatusCode}: {text}", null, resp.StatusCode);

        return DeclarativeJsonHelpers.ExtractScalarResult(text);
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

internal static class DeclarativeJsonHelpers
{
    public static object? ExtractScalarResult(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        try
        {
            using var doc = JsonDocument.Parse(text);
            var el = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("result", out var r)
                ? r
                : doc.RootElement;
            return el.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => OrgValueTypes.FromJson(el),
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Null => null,
                _ => el.GetRawText()
            };
        }
        catch (JsonException)
        {
            return text;
        }
    }
}

public static class DeclarativeToolFactory
{
    public static IReadOnlyList<IOrgToolAdapter> CreateFromBindings(
        OrgRuntimeConfig config,
        AgentSandboxManager? sandboxes = null)
    {
        if (config.ToolBindings is null || config.ToolBindings.Count == 0) return [];
        var list = new List<IOrgToolAdapter>();
        foreach (var (name, entry) in config.ToolBindings)
        {
            var kind = (entry.Backend ?? "native").ToLowerInvariant();
            if (kind == "mcp") list.Add(new McpToolAdapter(name, entry, config.BaseDirectory, sandboxes, config));
            else if (kind == "cli") list.Add(new CliToolAdapter(name, entry, config.BaseDirectory, sandboxes, config));
            else if (kind == "http") list.Add(new HttpToolAdapter(name, entry));
        }
        return list;
    }
}

public static class DeclarativeExternFactory
{
    public static IOrgExternDispatcher? CreateFromBindings(OrgRuntimeConfig config)
    {
        if (config.ExternBindings is null || config.ExternBindings.Count == 0) return null;
        return new HttpExternDispatcher(config.ExternBindings);
    }
}
