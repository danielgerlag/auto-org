using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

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
public sealed class McpToolAdapter(string toolName, ToolBindingEntry binding, string? baseDirectory = null)
    : IOrgToolAdapter, IDisposable
{
    public string ToolName => toolName;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _proc;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private HttpClient? _http;
    private string? _httpSessionId;
    private string? _serverName;
    private string? _serverVersion;
    private int _nextId;
    private bool _initialized;

    public async Task<McpServerCatalog> ListToolsAsync(CancellationToken ct = default)
    {
        var transport = (binding.Transport ?? (string.IsNullOrWhiteSpace(binding.Url) ? "stdio" : "http")).ToLowerInvariant();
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

    private async Task<string> InvokeStdioAsync(string remoteName, IReadOnlyDictionary<string, object?> args, CancellationToken ct)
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
        var resp = await SendStdioRequestAsync(req, id, ct).ConfigureAwait(false);
        return ExtractToolResult(resp, remoteName);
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
                ?? throw new InvalidOperationException($"MCP server for '{toolName}' closed stdout unexpectedly.");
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

        _http ??= new HttpClient { Timeout = TimeSpan.FromSeconds(Math.Max(5, binding.TimeoutSeconds)) };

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
        _http?.Dispose();
        _gate.Dispose();
    }
}

/// <summary>
/// Generic safe-argv CLI tool adapter (`backend = "cli"` in `[tools.&lt;Name&gt;]`).
/// Uses `ProcessStartInfo.ArgumentList` directly (never invokes a shell) and maps `.aorg` ops via allowlisted `subcommand.&lt;op&gt;` templates.
/// </summary>
public sealed class CliToolAdapter(string toolName, ToolBindingEntry binding, string? baseDirectory = null) : IOrgToolAdapter
{
    public string ToolName => toolName;

    public async Task<object?> InvokeAsync(
        string opName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(binding.Command))
            throw new InvalidOperationException($"CLI tool '{toolName}' requires 'command' in bindings.");

        var psi = new ProcessStartInfo(McpToolAdapter.ExpandPathTokens(binding.Command, baseDirectory))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = McpToolAdapter.ResolveWorkingDir(binding.WorkingDirectory, baseDirectory)
        };
        if (binding.Env is not null)
            foreach (var (k, v) in binding.Env) psi.Environment[k] = v;

        if (binding.Args is not null)
            foreach (var a in binding.Args)
                psi.ArgumentList.Add(Substitute(McpToolAdapter.ExpandPathTokens(a, baseDirectory), ctx, args));

        if (binding.Subcommands is not null && binding.Subcommands.TryGetValue(opName, out var template))
        {
            foreach (var tok in SplitArgTemplate(template))
                psi.ArgumentList.Add(Substitute(McpToolAdapter.ExpandPathTokens(tok, baseDirectory), ctx, args));
        }
        else
        {
            psi.ArgumentList.Add(opName);
            foreach (var (k, v) in args)
            {
                if (v is null) continue;
                psi.ArgumentList.Add($"--{k.Replace('_', '-')}");
                psi.ArgumentList.Add(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "");
            }
        }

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
/// </summary>
public sealed class HttpToolAdapter(string toolName, ToolBindingEntry binding, HttpClient? httpClient = null)
    : IOrgToolAdapter, IDisposable
{
    public string ToolName => toolName;
    private readonly HttpClient _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(Math.Max(1, binding.TimeoutSeconds)) };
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
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP tool '{toolName}.{opName}' returned {(int)resp.StatusCode}: {text}");

        return DeclarativeJsonHelpers.ExtractScalarResult(text);
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

/// <summary>
/// Declarative HTTP dispatcher for `.aorg` `extern fn` declarations (`[externs.&lt;name&gt;] backend = "http"`).
/// Preserves typed JSON scalar results (`bool`, `int`, `double`, `string`, `null`) so `.aorg` `ensures`
/// postconditions still validate and roll back violations cleanly.
/// </summary>
public sealed class HttpExternDispatcher(
    IReadOnlyDictionary<string, ExternBindingEntry> bindings,
    HttpClient? httpClient = null) : IOrgExternDispatcher, IDisposable
{
    private readonly HttpClient _http = httpClient ?? new HttpClient();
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
        var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP extern '{externName}' returned {(int)resp.StatusCode}: {text}");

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
                JsonValueKind.Number => el.TryGetInt32(out var iv) ? iv : el.TryGetInt64(out var lv) ? lv : el.GetDouble(),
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
    public static IReadOnlyList<IOrgToolAdapter> CreateFromBindings(OrgRuntimeConfig config)
    {
        if (config.ToolBindings is null || config.ToolBindings.Count == 0) return [];
        var list = new List<IOrgToolAdapter>();
        foreach (var (name, entry) in config.ToolBindings)
        {
            var kind = (entry.Backend ?? "native").ToLowerInvariant();
            if (kind == "mcp") list.Add(new McpToolAdapter(name, entry, config.BaseDirectory));
            else if (kind == "cli") list.Add(new CliToolAdapter(name, entry, config.BaseDirectory));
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
